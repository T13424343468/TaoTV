// 内核适配器（新写，2026-12-01 加速令）：旧 IPlayer 契约 → 新 IPlayerKernel（ExoPlayer 内核）。
// 老板 2026-12-01 令「ExoPlayer 回归任发动机」：Media3 绑定包本地实有（此前「无货」系包名误记），
// 内核换 ExoPlayerKernel（真机 IllegalStateException 已修：内核全操作投递主线程）。
// 界面层契约（ExoPlayerPlayer 名字与事件）逐字保留，实现全走新内核，旧 ExoPlayer 代码零复用。
// 请求头（Referer/UA）经 DefaultHttpDataSource.Factory 落地，MediaPlayer 时代缺口已补。
namespace TaoLive.Players;

using Android.Content;
using Android.Views;
using TaoLive.Catalog;
using TaoLive.Contracts;
using TaoLive.Foundation;
using TaoLive.Kernel.Android;
using TaoLive.Model;

public sealed class ExoPlayerPlayer : IPlayer
{
    private readonly ExoPlayerKernel _kernel; // 播放路唯一内核（老板令 ExoPlayer 回归任发动机）
    private Func<SourceEndpoint, Task<string?>>? _streamResolver; // 取票回调（MainActivity 装配注入）
    private Func<string, Task<string?>>? _reissue; // 坏票轮换回调（vc165：清单 4xx/断流换新票重试同源）
    private string? _lastLoadedUrl; // 最近喂内核的流地址（轮换按它反查作废旧票）
    private IReadOnlyDictionary<string, string>? _lastHeaders; // 装载时请求头（轮换重装同头）
    private int _reissueCount; // 本次播放已轮换次数（封顶防循环）
    private const int MaxReissuePerPlay = 2;
    private string? _channelKey;
    private string? _channelName;
    private IntPtr _surface;
    private long _bufferedMs;
    private bool _bufferedKnown = true;

    public static Action<string>? Reporter { get; set; }

    // —— 日志降级（性能批 2026-12-16 老板令）：异常路径失败重试行改详级＋同因限频——
    // [详] 前缀与会话层 SessionTrace.DetailTag 同值（适配层不依赖会话层故用字面量，同内核层口径），
    // 照常落台账、诊断页不显示、一键复制给全量；同因 10 秒只记一条，失败重试风暴不再刷屏、证据不丢。
    private const int FailLogThrottleMs = 10_000;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> FailLogAtMs = new();

    private static void EmitFailLog(string cause, string message)
    {
        var now = System.Environment.TickCount64;
        if (FailLogAtMs.TryGetValue(cause, out var last) && now - last < FailLogThrottleMs) return;
        FailLogAtMs[cause] = now;
        Reporter?.Invoke("[详]" + message);
    }

    public ExoPlayerPlayer(Context context)
    {
        _kernel = new ExoPlayerKernel(context);
        _kernel.FirstFrameRendered += (_, _) =>
            OnFirstFrame?.Invoke(this, new PlayerFirstFrameEventArgs { AtUtc = DateTimeOffset.UtcNow });
        _kernel.ErrorOccurred += (_, e) =>
        {
            // 2026-12-16 八刀之八（老板令）：内核错误行同因 10 秒限频+详级（复用 EmitFailLog 口径）；
            // OnVideoFault 快速信号照常每发必达，行为不变。
            EmitFailLog("kernel:" + e.Code, $"[内核] {e.Code}: {e.Message}");
            OnVideoFault?.Invoke(this, $"{e.Code}: {e.Message}"); // 视频故障快速信号（老板 2026-12-02 令接线）：坏线秒级递进
            // 坏票轮换（vc165 口径，云测 46639412160 实锤补线）：清单 4xx（票失效/防盗链拒绝）或直播流
            // 提前结束，先按播放地址反查换新票重装同源——换不动或超封顶才上抛交自救，不吃缓存死票硬撞
            if (IsReissueEligible(e.Message) && _reissue is not null && _lastLoadedUrl is not null)
            {
                var attempt = Interlocked.Increment(ref _reissueCount);
                if (attempt <= MaxReissuePerPlay)
                {
                    EmitFailLog("reissue", $"[内核] 坏票轮换：换新票重试（第 {attempt} 次）");
                    _ = ReissueAndReloadAsync();
                    return; // 轮换中不上抛：自救让路
                }
                // 封顶上抛（vc187 口径）：消息带「坏票轮换封顶」明确标记，会话层凭出画账决定换线还是收口；
                // 同时附 403 目标 URL，云测日志直接归因打在清单还是分片
                Reporter?.Invoke($"[内核] 坏票轮换封顶（{MaxReissuePerPlay} 次）：上抛换线");
                OnError?.Invoke(this, new PlayerErrorEventArgs
                {
                    Code = e.Code.ToString(),
                    Message = $"坏票轮换封顶（{e.Message}）@ {_lastLoadedUrl}",
                });
                return;
            }
            // 非轮换资格错误：原样上抛，附最近装载地址归因（403 打在清单还是分片，云测日志可见）
            OnError?.Invoke(this, new PlayerErrorEventArgs
            {
                Code = e.Code.ToString(),
                Message = _lastLoadedUrl is null ? e.Message : $"{e.Message} @ {_lastLoadedUrl}",
            });
        };
        _kernel.BufferingChanged += (_, e) =>
        {
            _bufferedMs = e.Stats.BufferedDurationMs;
            _bufferedKnown = true;
            if (e.IsBuffering) OnBufferingStart?.Invoke(this, new PlayerBufferingEventArgs { IsSeeking = false });
            else OnBufferingEnd?.Invoke(this, new PlayerBufferingEventArgs { IsSeeking = false });
        };
        // 帧脉冲接线（vc189，真机「出音不出画」根因）：内核帧元数据回调 → 契约 OnFrameTick。
        // 壳层遮罩撤牌（VeilFrameTick）、零帧守卫、帧活账全挂此信号——漏接则画面在播而遮罩永挂
        _kernel.FrameTick += (_, atUtc) =>
            OnFrameTick?.Invoke(this, new PlayerFrameTickEventArgs { AtUtc = atUtc });
        // 视频真实宽高回调（老板 2026-12-02 令接线）：内核探得即上抛，端壳按真实比例适配画面
        _kernel.VideoSizeChanged += (_, e) =>
            OnVideoSizeChanged?.Invoke(this, new PlayerVideoSizeEventArgs { Width = e.Width, Height = e.Height });
        // 取片完成脉冲（老板 2026-12-02 令「逐片爬升」）：内核媒体块装载完成即上抛，端壳过智能闸升档
        _kernel.SegmentLoaded += (_, _) => OnSegmentLoaded?.Invoke(this, EventArgs.Empty);
    }

    public string? CurrentChannelKey => _channelKey;
    public string? CurrentChannelName => _channelName;
    public long BufferedMs => _bufferedMs;
    public bool BufferedMsKnown => _bufferedKnown;
    public long? DiskAheadMs => null;
    public bool StartupGateAccumulating => false;
    public bool StartupGateOpened => true;
    // 换源冷却读数整个摘除（12-11 老板令「不要冷却 等就是白等」）：源好不好判活说了算

    public event EventHandler<PlayerFirstFrameEventArgs>? OnFirstFrame;
    public event EventHandler<PlayerBufferingEventArgs>? OnBufferingStart;
    public event EventHandler<PlayerBufferingEventArgs>? OnBufferingEnd;
    public event EventHandler<PlayerErrorEventArgs>? OnError;
    public event EventHandler<PlayerFrameTickEventArgs>? OnFrameTick; // vc189 接线：内核帧元数据回调 10Hz 节流上抛
    public event EventHandler<string>? OnVideoFault; // 视频故障快速信号（老板 2026-12-02 令接线）：内核报错即上抛，坏线秒级递进
    public event EventHandler<PlayerVideoSizeEventArgs>? OnVideoSizeChanged; // 视频真实宽高（老板 2026-12-02 令接线）
    public event EventHandler? OnSegmentLoaded; // 取片完成脉冲（老板 2026-12-02 令「逐片爬升」）

    public ExoPlayerPlayer WithStreamResolver(Func<SourceEndpoint, Task<string?>> resolver)
    {
        _streamResolver = resolver; // 真存回调：Web 取票口先取票再喂内核（API 地址直喂内核=「容器格式不支持」根因）
        return this;
    }
    public ExoPlayerPlayer WithManifestReissue(Func<string, Task<string?>> reissue)
    {
        _reissue = reissue; // 真存回调：坏票轮换按播放地址反查换新票（此前空壳致 403 后吃缓存死票全灭）
        return this;
    }

    public void Play(PlaybackParams params_)
    {
        _channelKey = params_.Channel.Id;
        _channelName = params_.Channel.Name;
        var headers = new Dictionary<string, string>();
        if (!string.IsNullOrWhiteSpace(params_.Channel.Referer)) headers["Referer"] = params_.Channel.Referer;
        // UA 纪律（旧线 2026-11-27 真机实锤）：频道未带 UA 时统一兜底洗过指纹的浏览器 UA，
        // 不让内核以缺省身份发请求（Dalvik UA 被 CDN 4xx 指纹放行口径）
        headers["User-Agent"] = !string.IsNullOrWhiteSpace(params_.Channel.UserAgent)
            ? params_.Channel.UserAgent : TicketResolver.ClientUserAgent;
        _ = PlayAsync(params_.Endpoint, headers);
    }

    private async Task PlayAsync(SourceEndpoint endpoint, Dictionary<string, string> headers)
    {
        try
        {
            // 取票闸：Web 取票口先换真实流地址；取不到票报错收口（老板令「不用了 直接报错」），
            // 不把 API 取票地址当流媒体直喂内核（云测 run 46631458862 实锤的嗅探失败根因）
            var url = endpoint.Url;
            if (_streamResolver is not null)
            {
                var resolved = await _streamResolver(endpoint).ConfigureAwait(false);
                if (string.IsNullOrEmpty(resolved))
                {
                    EmitFailLog("ticketfail", $"[内核] 取票失败，报错收口：{_channelName}");
                    OnError?.Invoke(this, new PlayerErrorEventArgs { Code = "TicketFailed", Message = $"取票失败：{_channelName}" });
                    return;
                }
                url = resolved;
            }
            if (_surface != IntPtr.Zero) await _kernel.AttachSurfaceAsync(_surface).ConfigureAwait(false);
            _lastLoadedUrl = url; // 轮换反查锚点
            _lastHeaders = headers;
            _reissueCount = 0; // 新一次播放重置轮换账
            await _kernel.LoadAsync(url, headers, CancellationToken.None).ConfigureAwait(false);
            await _kernel.PlayAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Reporter?.Invoke($"[内核] 起播失败：{ex.Message}");
            OnError?.Invoke(this, new PlayerErrorEventArgs { Code = "Internal", Message = ex.Message });
        }
    }

    public void Pause() => _ = _kernel.PauseAsync(CancellationToken.None);

    /// <summary>坏票轮换资格：清单 4xx（票失效/防盗链拒绝）或直播流提前结束——都按「票死了」处理换新票。</summary>
    private static bool IsReissueEligible(string message)
        => message.Contains("BAD_HTTP_STATUS", StringComparison.OrdinalIgnoreCase)
           || message.Contains("live stream ended", StringComparison.OrdinalIgnoreCase);

    /// <summary>换新票重装同源：换不到新票或重装再败则上抛交自救，绝不无限轮换。</summary>
    private async Task ReissueAndReloadAsync()
    {
        try
        {
            var fresh = _reissue!(_lastLoadedUrl!);
            var newUrl = await fresh.ConfigureAwait(false);
            if (string.IsNullOrEmpty(newUrl))
            {
                EmitFailLog("reissue-dry", "[内核] 坏票轮换：换不到新票，上抛自救");
                OnError?.Invoke(this, new PlayerErrorEventArgs { Code = "Internal", Message = "坏票轮换失败" });
                return;
            }
            _lastLoadedUrl = newUrl;
            if (_surface != IntPtr.Zero) await _kernel.AttachSurfaceAsync(_surface).ConfigureAwait(false);
            await _kernel.LoadAsync(newUrl!, _lastHeaders, CancellationToken.None).ConfigureAwait(false);
            await _kernel.PlayAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            EmitFailLog("reissue-reload", $"[内核] 坏票轮换重装失败：{ex.Message}");
            OnError?.Invoke(this, new PlayerErrorEventArgs { Code = "Internal", Message = ex.Message });
        }
    }
    public void Resume() => _ = _kernel.PlayAsync(CancellationToken.None);
    public void Stop() => _ = _kernel.StopAsync(CancellationToken.None);
    public void AttachSurface(IntPtr surfaceHandle)
    {
        _surface = surfaceHandle;
        _ = _kernel.AttachSurfaceAsync(surfaceHandle).ConfigureAwait(false);
    }
    public void DetachSurface()
    {
        _surface = IntPtr.Zero;
        _ = _kernel.DetachSurfaceAsync().ConfigureAwait(false);
    }
    public void SeekBack(long backMs) { /* MediaPlayer 无回退跳原语，适配版空实现 */ }
    public void SeekForward(long forwardMs) { }
    public void SetStartupGateMode(BufferInventory.Mode mode) { /* 缓冲闸经 SetBufferConfigAsync 下发 */ }
    public void ApplyBitrateCeiling(long? maxVideoBitrate)
        => _kernel.ApplyMaxVideoBitrate(maxVideoBitrate); // 码率上限落内核（老板 2026-12-02 令接线）：TrackSelectionParameters.setMaxVideoBitrate
    /// <summary>终局释放（闸四修复 P1-3）：先停机再释放内核实例——原口径只 Stop 不 Dispose，
    /// Win 端内核无任何释放路径，原生资源悬挂累积。</summary>
    public void Dispose()
    {
        try { _kernel.StopAsync(CancellationToken.None).Wait(TimeSpan.FromSeconds(2)); }
        catch { /* 停机失败照旧释放，不留双份资源 */ }
        if (_kernel is IDisposable d)
        {
            try { d.Dispose(); } catch { }
        }
    }
}

/// <summary>分片传输（界面契约保留；新底层探活走 L3，此处保灌水器构造签名）。</summary>
public sealed class SegmentHttpTransport
{
    public async Task<byte[]> GetAsync(string url, string? token, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        return await http.GetByteArrayAsync(url, ct).ConfigureAwait(false);
    }
}
