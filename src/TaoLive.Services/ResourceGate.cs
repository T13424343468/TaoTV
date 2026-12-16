using System.Collections.Concurrent;
using TaoLive.Contracts;

namespace TaoLive.Services;

/// <summary>
/// 播放优先资源闸（设计书 4.2/4.3/4.9）：
/// 探活/预热/台标下载等非播放类网络动作串行化且让路播放；弱网自动收紧。
/// 弱网判定：近期探活失败率 &gt; 50% 或平均时延 &gt; 2.5s（滑动窗口 10 样本）。
/// </summary>
public sealed class ResourceGate : IResourceGate, ProbeScheduler.IProbeNetworkReporter
{
    private readonly SemaphoreSlim _slots = new(1, 1);
    private readonly ConcurrentQueue<(bool Success, int LatencyMs, DateTimeOffset At)> _samples = new();
    private readonly TimeProvider _clock;

    private const int WindowSize = 10;
    private const double WeakFailureRate = 0.5;
    private const double WeakAvgLatencyMs = 2500;

    /// <summary>播放进行中标志：播放期后台动作过水位闸，不再一律让路。</summary>
    private volatile bool _playbackActive;
    private long _waterMs;
    private long _targetMs;

    public ResourceGate(TimeProvider? clock = null) => _clock = clock ?? TimeProvider.System;

    public bool IsWeakNetwork
    {
        get
        {
            TrimWindow();
            var snapshot = _samples.ToArray();
            if (snapshot.Length < 3)
                return false;   // 样本不足按正常网
            var failureRate = snapshot.Count(s => !s.Success) / (double)snapshot.Length;
            var avgLatency = snapshot.Where(s => s.Success).Select(s => (double)s.LatencyMs).DefaultIfEmpty(0).Average();
            return failureRate > WeakFailureRate || avgLatency > WeakAvgLatencyMs;
        }
    }

    public bool TryAcquire(string purpose, out IDisposable lease)
    {
        lease = NullLease.Instance;
        // 弱网让路；播放期按水位放行——水位中线（目标一半）以上才可开始/继续后台动作
        if (IsWeakNetwork)
            return false;
        if (_playbackActive && !PlaybackHealthy)
            return false;
        if (!_slots.Wait(0))
            return false;   // 已有同类动作在跑，串行化
        lease = new Lease(_slots);
        return true;
    }

    /// <summary>播放状态回报：起播置 true，停止/出错置 false 并清水位（L2 会话层调用）。</summary>
    public void SetPlaybackActive(bool active)
    {
        _playbackActive = active;
        if (!active)
        {
            _waterMs = 0;
            _targetMs = 0;
        }
    }

    /// <summary>当前是否播放期（性能刀③「备路候而不跑」探针输入）。</summary>
    public bool IsPlaybackActive => _playbackActive;

    /// <summary>播放水位回报：会话层随缓冲回调上报当前缓冲与目标时长（毫秒）。</summary>
    public void SetPlaybackWaterMs(long bufferedMs, long targetMs)
    {
        _waterMs = Math.Max(0, bufferedMs);
        _targetMs = Math.Max(0, targetMs);
    }

    /// <summary>播放健康度：无播放视为健康；有播放仅水位达中线（目标一半）以上放行后台。</summary>
    public bool PlaybackHealthy
    {
        get
        {
            if (!_playbackActive)
                return true;
            if (_targetMs <= 0)
                return false;   // 无水位读数按不健康，宁可不扰播放
            return _waterMs >= _targetMs / 2;
        }
    }

    /// <summary>2026-12-16 八刀之一（老板令）：备路升全量触发水位线提前——只读水位账，供备路探针
    /// 用比中线更高的提前线（3/4 目标）判定，水位往下走先升备路；探活/外发闸口径不动。</summary>
    public long PlaybackWaterMs => _waterMs;
    public long PlaybackTargetMs => _targetMs;

    /// <summary>探活结果回报（ProbeScheduler 自动回传），驱动弱网档位。</summary>
    public void Report(bool success, int latencyMs)
    {
        _samples.Enqueue((success, latencyMs, Now()));
        TrimWindow();
    }

    private void TrimWindow()
    {
        var cutoff = Now().AddMinutes(-10);
        while (_samples.TryPeek(out var head) && head.At < cutoff && _samples.Count > WindowSize)
            _samples.TryDequeue(out _);
        while (_samples.Count > WindowSize * 4)
            _samples.TryDequeue(out _);
    }

    private DateTimeOffset Now() => _clock.GetUtcNow();

    private sealed class Lease : IDisposable
    {
        private SemaphoreSlim? _s;
        public Lease(SemaphoreSlim s) => _s = s;
        public void Dispose() => Interlocked.Exchange(ref _s, null)?.Release();
    }

    private sealed class NullLease : IDisposable
    {
        public static readonly NullLease Instance = new();
        public void Dispose() { }
    }
}
