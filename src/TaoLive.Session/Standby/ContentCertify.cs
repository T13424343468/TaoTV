using System;
using System.Collections.Generic;

namespace TaoLive.Session.Standby;

/// <summary>
/// 共享水源级内容认证（老板 2026-12-06 04:1x 令「同意」）：共享水现状只对时刻不对画面——
/// 同清单口径按段 URL 精确命中（同源天然一致）；跨源口径按广播绝对时刻对齐（重叠过半才喂），
/// 挡得住时间错位、挡不住「同刻不同内容」的源。本闸两道：
/// ①源级内容认证——备源的水第一次要进共享库前抽帧与在屏画面比对，同画才发「同内容」资格；
///   验不过的源只准自己播、不准进共享库；认证一次管一个源生命周期，不逐段验。
///   三帧两票：3 帧隔 1 秒、≥2 帧同画算过；未过隔 10 分钟有限重认证（最多 3 次），
///   超限终身拒绝只准自播；认证过终身有效。
/// ②换屏终检——热备接棒换屏前，目标路抽帧与在屏画面比对（PlaybackSession 调 VerifyFrame），
///   内容一致才换屏，不同内容不换屏（换屏低频，成本可忽略）。
/// 底线：端壳未装配钩子/取帧失败一律放行（不挡播放）——认证是闸不是墙，宁放不错杀。
/// </summary>
public static class ContentCertify
{
    /// <summary>归一灰度帧（64 宽灰度账）：端壳取帧后归一，本类只比对不碰位图。</summary>
    public sealed record GrayFrame(int Width, int Height, int[] Pixels);

    /// <summary>在屏取帧钩子（端壳装配：TextureView/Surface 取当前画面归一）；未装配=认证放行。</summary>
    public static Func<GrayFrame?>? CaptureOnScreen;

    /// <summary>源取帧钩子（端壳装配：MediaMetadataRetriever 按源 URL 取帧归一）；
    /// offsetUs≥0 取流内偏移时刻（换屏终检与入库认证对齐口径），-1 取流头（旧口径）；
    /// 未装配=认证放行。</summary>
    public static Func<string, long, GrayFrame?>? CaptureSource;

    /// <summary>同画阈值：平均绝对差归一相似度 ≥0.90 算同画（老板令口径）。</summary>
    public const double SimilarityThreshold = 0.90;

    /// <summary>换屏终检阈值（2026-12-10 老板令「只拦明显异内容」）：0.60 线仍系统性误杀热备换屏
    /// （对准偏移估偏/直播动态即掉线，热备水满不上岗、手动点源秒出画的不对称实锤）。放宽到 0.30——
    /// 只拦彩条/广告位等确认异内容（64 宽灰度相似度远低于 0.30），同频道不同时刻帧远高于此线；
    /// 入库认证闸（三帧两票带时序投票）维持 0.90 不动。</summary>
    public const double VerifyThreshold = 0.30;

    private const int CertifyFrameCount = 3;      // 三帧两票
    private const int CertifyPassVotes = 2;
    private const int MaxAttempts = 3;            // 有限重认证：最多 3 次
    private static readonly TimeSpan RetryGap = TimeSpan.FromMinutes(10);

    private static readonly object _lock = new();
    private static readonly HashSet<string> _certified = new(StringComparer.Ordinal);   // 认证过终身有效
    private static readonly HashSet<string> _rejected = new(StringComparer.Ordinal);    // 超限终身拒绝只准自播
    private static readonly Dictionary<string, (int Attempts, long NextAttemptMs)> _pending = new(StringComparer.Ordinal);

    /// <summary>源是否已发「同内容」资格（含钩子未装配放行账）：认证过或从未装配=可进共享库。</summary>
    public static bool IsCertified(string sourceUrl)
    {
        if (CaptureOnScreen is null || CaptureSource is null) return true;   // 未装配钩子：放行（旧口径）
        lock (_lock) return _certified.Contains(sourceUrl);
    }

    /// <summary>源是否被终身拒绝（超限只准自播，永不再验）。</summary>
    public static bool IsRejected(string sourceUrl)
    {
        lock (_lock) return _rejected.Contains(sourceUrl);
    }

    /// <summary>入库资格闸（StandbyWater 首次 Deposit 前调）：返回 (可入库, 是否已实际评判)。
    /// 已认证/钩子未装配→放行；已拒绝→挡；未认证→现场三帧两票认证（约 2 秒，一源一次），
    /// 过→记账放行；不过→记账挡（10 分钟后可重验，最多 3 次，超限终身拒绝）。
    /// 对齐口径（2026-12-16 同口径修，换屏终检 2026-12-09 同款）：alignOffsetUs≥0 时源帧按偏移取
    /// （调用方传本地水代理地址＋窗口对准偏移），与在屏同刻才比得出同画——原口径拿源清单流头帧
    /// （落后在屏几十秒）比在屏帧，直播内容常变，三帧两票系统性误杀。
    /// 在屏无画（起播竞速期首片先到）→返回 (true, false)：本轮不评判不消费一验，调用方延到
    /// 有画的首个分片再验；取帧失败→(true, true) 放行不挡播放（认证是闸不是墙）。</summary>
    public static async Task<(bool Allowed, bool Evaluated)> ShouldDepositAsync(string sourceUrl, long alignOffsetUs = -1)
    {
        if (CaptureOnScreen is null || CaptureSource is null) return (true, true);   // 未装配钩子：放行（旧口径）
        lock (_lock)
        {
            if (_certified.Contains(sourceUrl)) return (true, true);
            if (_rejected.Contains(sourceUrl)) return (false, true);
            // 重认证冷却内：本轮先挡（10 分钟后再验）
            if (_pending.TryGetValue(sourceUrl, out var p) && NowMs() < p.NextAttemptMs) return (false, true);
        }
        // 三帧两票（帧间隔 1 秒）：≥2 帧与在屏同画算过
        var votes = 0;
        for (int i = 0; i < CertifyFrameCount; i++)
        {
            if (i > 0)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
                catch { /* 等待异常按继续走 */ }
            }
            var onScreen = SafeCapture(CaptureOnScreen);
            if (onScreen is null)
                return (true, false);   // 在屏无画：时点不对评判必空转，延验不消费一验（调用方下个分片再来）
            var sourceFrame = SafeCaptureSource(CaptureSource, sourceUrl, alignOffsetUs);
            if (sourceFrame is null)
                return (true, true);   // 取帧失败：放行不挡播放（不记账不判死）
            if (IsSameContent(onScreen, sourceFrame)) votes++;
        }
        lock (_lock)
        {
            if (votes >= CertifyPassVotes)
            {
                _certified.Add(sourceUrl);   // 认证过终身有效
                _pending.Remove(sourceUrl);
                return (true, true);
            }
            var attempts = (_pending.TryGetValue(sourceUrl, out var q) ? q.Attempts : 0) + 1;
            if (attempts >= MaxAttempts)
            {
                _rejected.Add(sourceUrl);    // 超限终身拒绝：只准自播
                _pending.Remove(sourceUrl);
            }
            else
            {
                _pending[sourceUrl] = (attempts, NowMs() + (long)RetryGap.TotalMilliseconds);
            }
            return (false, true);
        }
    }

    /// <summary>换屏终检（PlaybackSession.SwitchToStandbyAsync 调）：目标路单帧与在屏画面比对，
    /// 同画 true；钩子未装配/取帧失败一律 true 放行（不挡换屏）。
    /// 对齐口径（2026-12-09 老板令「热备一直不上岗」实锤修）：sourceUrl 传热备本地水代理地址、
    /// offsetUs 传对准偏移（微秒）——取帧器把代理清单当点播从窗口头起播，偏移即对准到在屏时刻；
    /// 原口径拿源清单流头帧（落后在屏几十秒）比在屏帧，直播内容常变，终检系统性误杀热备换屏。</summary>
    public static bool VerifyFrame(string sourceUrl, long offsetUs = -1)
    {
        if (CaptureOnScreen is null || CaptureSource is null) return true;   // 未装配钩子：放行
        var onScreen = SafeCapture(CaptureOnScreen);
        var sourceFrame = SafeCaptureSource(CaptureSource, sourceUrl, offsetUs);
        if (onScreen is null || sourceFrame is null) return true;            // 取帧失败：放行
        return IsSameContent(onScreen, sourceFrame, VerifyThreshold);   // 整改红3：终检走时点容差阈值
    }

    /// <summary>同画判定：归一帧平均绝对差 → 相似度 = 1 - diff/255，≥阈值算同画（缺省 0.90 闸口径）。</summary>
    public static bool IsSameContent(GrayFrame a, GrayFrame b, double? threshold = null)
    {
        if (a.Width != b.Width || a.Height != b.Height || a.Pixels.Length != b.Pixels.Length)
            return false;   // 账不齐不硬凑（归一口径由端壳统一，尺寸不一致=异常帧放行前挡）
        long diff = 0;
        for (int i = 0; i < a.Pixels.Length; i++) diff += Math.Abs(a.Pixels[i] - b.Pixels[i]);
        var similarity = 1.0 - (double)diff / a.Pixels.Length / 255.0;
        return similarity >= (threshold ?? SimilarityThreshold);
    }

    private static GrayFrame? SafeCapture(Func<GrayFrame?> capture)
    {
        try { return capture(); }
        catch { return null; }   // 取帧失败放行（认证是闸不是墙）
    }

    private static GrayFrame? SafeCaptureSource(Func<string, long, GrayFrame?> capture, string url, long offsetUs)
    {
        try { return capture(url, offsetUs); }
        catch { return null; }
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
