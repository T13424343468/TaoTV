using Xunit;
using TaoLive.Playback;

namespace TaoTV.Tests;

/// <summary>
/// 帧率匹配回归（线二，方案 v4）：解码输出实际帧间隔统计（不信容器标称）→ 防抖滞回 →
/// 对屏要档。纯逻辑用例：窗满算档、首档与换档均满滞回才切、切档间隔下限、同档容差不切、
/// 毛刺不入窗、换源清账保留已对屏档、挂面重放。
/// </summary>
public class FrameRateMatcherTests
{
    private sealed class Harness
    {
        public long NowMs;
        public float Applied;
        public int ApplyCount;
        public long Pts = 1_000_000_000L;   // 帧时间戳跨调用连续（间隔=相邻两帧差，断点即毛刺）
        public FrameRateMatcher Matcher;

        public Harness()
        {
            Matcher = new FrameRateMatcher(() => NowMs, rate => { Applied = rate; ApplyCount++; });
        }
    }

    private static long PersistMs => (long)(FrameRateMatcher.ChangePersistSeconds * 1000);
    private static long CooldownMs => (long)(FrameRateMatcher.MinSwitchIntervalSeconds * 1000);

    /// <summary>按目标帧率喂帧（帧间隔微秒；PTS 跨调用连续）。</summary>
    private static void FeedFrames(Harness h, double fps, int frames)
    {
        var stepUs = (long)(1_000_000 / fps);
        for (int i = 0; i < frames; i++)
        {
            h.Matcher.OnFramePts(h.Pts);
            h.Pts += stepUs;
        }
    }

    [Fact]
    public void WindowNotFull_NoApply()
    {
        var h = new Harness();
        FeedFrames(h, 25, FrameRateMatcher.WindowFrames - 1);
        Assert.Equal(0f, h.Applied);   // 窗未满不算档不对屏
        Assert.Equal(0, h.ApplyCount);
    }

    [Fact]
    public void FirstTier_PersistsBeforeApply()
    {
        var h = new Harness();
        h.NowMs = 0;
        FeedFrames(h, 50, FrameRateMatcher.WindowFrames + 1);   // 窗满：候选立账（50fps）
        Assert.Equal(0, h.ApplyCount);   // 滞回未满不对屏
        h.NowMs = PersistMs + 1;
        FeedFrames(h, 50, 1);            // 滞回满 → 对屏
        Assert.Equal(1, h.ApplyCount);
        Assert.InRange(h.Applied, 49.9f, 50.1f);
    }

    [Fact]
    public void BelowFloor_NeverApplied()
    {
        var h = new Harness();
        h.NowMs = 0;
        // 25fps 源：算出档位低于对屏下限 50Hz——不对屏不降档（2026-12-21 老板实机实锤：
        // 对屏要 25Hz 把屏锁到 25Hz 低刷=源质档频闪病根；25 帧内容让屏留在 50/60 每帧两拍）
        FeedFrames(h, 25, FrameRateMatcher.WindowFrames + 1);
        h.NowMs = PersistMs + 1;
        FeedFrames(h, 25, 1);
        Assert.Equal(0, h.ApplyCount);
        Assert.Equal(0f, h.Applied);
    }

    [Fact]
    public void NoDowngrade_BelowFloorKeepsApplied()
    {
        var h = new Harness();
        h.NowMs = 0;
        FeedFrames(h, 50, FrameRateMatcher.WindowFrames + 1);
        h.NowMs = PersistMs + 1;
        FeedFrames(h, 50, 1);
        Assert.Equal(1, h.ApplyCount);
        Assert.InRange(h.Applied, 49.9f, 50.1f);
        // 源变 25fps：低于下限不对屏，已对屏的 50 档保留（保留比降档好）
        h.NowMs += CooldownMs;
        FeedFrames(h, 25, FrameRateMatcher.WindowFrames + 1);
        h.NowMs += PersistMs;
        FeedFrames(h, 25, 1);
        Assert.Equal(1, h.ApplyCount);
        Assert.InRange(h.Applied, 49.9f, 50.1f);
    }

    [Fact]
    public void GlitchIntervals_NotCounted()
    {
        var h = new Harness();
        h.NowMs = 0;
        // 50fps 正常帧 + 1s 停帧：停帧不入窗，档位照常算出。
        // 判据变更注（2026-12-21 vc43）：0.1ms 亚毫秒间隔按新口径=同戳对帧抖动（计帧不计跨度），
        // 不再算毛刺——亚毫秒场景由 JitteredPairs_CountAsFrames 覆盖，本用例只验停帧界。
        // 跨度口径注：停帧后恢复喂帧从停帧点起算一整步（FeedFrames 喂后步进，h.Pts 是下一帧落点），
        // 不与手动喂帧重复（重复喂同 PTS=同戳对帧，跨度口径会照常计帧）。
        FeedFrames(h, 50, 20);
        long lastFed = h.Pts - 20_000;                       // 最后实喂帧
        h.Matcher.OnFramePts(lastFed + 1_000_000);           // 1s 停帧（>500ms 界，不入窗）
        h.Pts = lastFed + 1_000_000 + 20_000;                // 停帧后恢复 50fps 节奏（距停帧点一整步，防重复喂同 PTS）
        FeedFrames(h, 50, FrameRateMatcher.WindowFrames - 18);  // 补满窗：19+1+30=50 个有效间隔≥48
        h.NowMs = PersistMs + 1;
        h.Matcher.OnFramePts(h.Pts);
        Assert.Equal(1, h.ApplyCount);
        Assert.InRange(h.Applied, 49.9f, 50.1f);
    }

    [Fact]
    public void RateChange_PersistsBeforeSwitch()
    {
        var h = new Harness();
        h.NowMs = 0;
        FeedFrames(h, 50, FrameRateMatcher.WindowFrames + 1);
        h.NowMs = PersistMs + 1;
        FeedFrames(h, 50, 1);
        Assert.Equal(1, h.ApplyCount);   // 50fps 档已对屏
        // 换 60fps 源：候选随窗滑动重锚，最终 60fps 候选；滞回差 1ms 不切
        h.NowMs = CooldownMs + PersistMs;   // 距上次切档已满下限
        FeedFrames(h, 60, FrameRateMatcher.WindowFrames + 1);
        h.NowMs += PersistMs - 1;
        FeedFrames(h, 60, 1);
        Assert.Equal(1, h.ApplyCount);   // 滞回未满不切
        h.NowMs += 2;
        FeedFrames(h, 60, 1);
        Assert.Equal(2, h.ApplyCount);   // 滞回满真切
        Assert.InRange(h.Applied, 59.9f, 60.1f);
    }

    [Fact]
    public void SwitchCooldown_BlocksSecondSwitch()
    {
        var h = new Harness();
        h.NowMs = 0;
        FeedFrames(h, 50, FrameRateMatcher.WindowFrames + 1);
        h.NowMs = PersistMs + 1;
        FeedFrames(h, 50, 1);
        Assert.Equal(1, h.ApplyCount);
        // 换 60fps：滞回满（候选立账久）但切档间隔未满下限=拦住（上次切档在 PersistMs+1）
        FeedFrames(h, 60, FrameRateMatcher.WindowFrames + 1);
        h.NowMs = PersistMs + CooldownMs;
        FeedFrames(h, 60, 1);
        Assert.Equal(1, h.ApplyCount);   // 间隔下限拦住（距上次切档差 1ms）
        h.NowMs = PersistMs + CooldownMs + 2;
        FeedFrames(h, 60, 1);
        Assert.Equal(2, h.ApplyCount);   // 冷却满放行
        Assert.InRange(h.Applied, 59.9f, 60.1f);
    }

    [Fact]
    public void SameRateWithinTolerance_NoSwitch()
    {
        var h = new Harness();
        h.NowMs = 0;
        FeedFrames(h, 50, FrameRateMatcher.WindowFrames + 1);
        h.NowMs = PersistMs + 1;
        FeedFrames(h, 50, 1);
        Assert.Equal(1, h.ApplyCount);
        // 51fps 与 50fps 差 2% < 4% 容差=同档不切
        h.NowMs = 60_000;
        FeedFrames(h, 51, FrameRateMatcher.WindowFrames + 1);
        FeedFrames(h, 51, 1);
        Assert.Equal(1, h.ApplyCount);
    }

    [Fact]
    public void ResetProbe_KeepsApplied_ClearsCandidate()
    {
        var h = new Harness();
        h.NowMs = 0;
        FeedFrames(h, 50, FrameRateMatcher.WindowFrames + 1);
        h.NowMs = PersistMs + 1;
        FeedFrames(h, 50, 1);
        Assert.Equal(1, h.ApplyCount);
        h.Matcher.ResetProbe();   // 换源清账
        FeedFrames(h, 50, FrameRateMatcher.WindowFrames + 1);   // 新源同档：窗满后同档不切
        Assert.Equal(1, h.ApplyCount);   // 已对屏档保留，无第二次对屏
    }

    [Fact]
    public void PairedPtsFrames_CountAsFrames()
    {
        var h = new Harness();
        h.NowMs = 0;
        // 隔行 50 帧源：PTS 成对同戳（0/40ms 交替）——跨度口径应算出 50fps，不再半频 25
        for (int i = 0; i < FrameRateMatcher.WindowFrames + 1; i++)
        {
            h.Matcher.OnFramePts(h.Pts);
            if (i % 2 == 1) h.Pts += 40_000;
        }
        h.NowMs = PersistMs + 1;
        h.Matcher.OnFramePts(h.Pts);
        Assert.Equal(1, h.ApplyCount);
        Assert.InRange(h.Applied, 49.9f, 50.1f);
    }

    [Fact]
    public void JitteredPairs_CountAsFrames()
    {
        var h = new Harness();
        h.NowMs = 0;
        // 真机同戳对帧带亚毫秒抖动（对内 300us、对间 ~39.7ms，周期仍 40ms=50 帧/秒）——
        // vc42 旧判据把 300us 间隔整条丢弃（不计帧不计跨度），窗内只剩 40ms 级间隔仍算 25；
        // vc43 放宽后计帧不计跨度，应算出 ~50fps。
        // 注：跨度口径对亚毫秒抖动有轻微高估（对内抖动不计跨度），300us 抖动实算 48/(24×39.7ms)=50.38，
        // 断言按 49.9–50.5 收口（意图=50 档，非 25 半频）。
        for (int i = 0; i < FrameRateMatcher.WindowFrames + 1; i++)
        {
            h.Matcher.OnFramePts(h.Pts);
            h.Pts += 300;                                // 对内亚毫秒抖动（计帧不计跨度）
            h.Matcher.OnFramePts(h.Pts);
            h.Pts += 39_700;                             // 对间 ~39.7ms（有效间隔）
        }
        h.NowMs = PersistMs + 1;
        h.Matcher.OnFramePts(h.Pts);
        Assert.Equal(1, h.ApplyCount);
        Assert.InRange(h.Applied, 49.9f, 50.5f);
    }

    [Fact]
    public void PickScreenRate_MultiplePreferred()
    {
        // 25 帧源在 [24,30,50,60,90,120] 屏：整倍数档里 ≥50 的只有 50（60/25=2.4、90/25=3.6、120/25=4.8 非整倍数）→ 50
        Assert.Equal(50f, FrameRateMatcher.PickScreenRate(25f, new[] { 24f, 30f, 50f, 60f, 90f, 120f }));
        // 50 帧源 → 50；60 帧源 → 60
        Assert.Equal(50f, FrameRateMatcher.PickScreenRate(50f, new[] { 24f, 30f, 50f, 60f, 90f, 120f }));
        Assert.Equal(60f, FrameRateMatcher.PickScreenRate(60f, new[] { 24f, 30f, 50f, 60f, 90f, 120f }));
        // 24 帧源在 [60,120]：120/24=5.0 整倍数胜（60/24=2.5 不匀）→ 120
        Assert.Equal(120f, FrameRateMatcher.PickScreenRate(24f, new[] { 60f, 120f }));
    }

    [Fact]
    public void PickScreenRate_MostEvenWhenNoMultiple()
    {
        // 无整倍数档：节奏最匀者胜（|rate/R−round| 最小，平手取更高档）
        // 50 帧源在 [24,30]：30/50=0.6（偏差 0.4）比 24/50=0.48（偏差 0.52）更匀 → 30（低于下限，调用方跳过对屏）
        Assert.Equal(30f, FrameRateMatcher.PickScreenRate(50f, new[] { 24f, 30f }));
        // 30 帧源在 [52,90]：90/30=3.0 整倍数 → 90（整倍数优先于最匀）
        Assert.Equal(90f, FrameRateMatcher.PickScreenRate(30f, new[] { 52f, 90f }));
    }

    [Fact]
    public void PickScreenRate_FallbackWhenNoCapability()
    {
        // 屏能力拿不到（null/空）：内容帧率最小整倍数且 ≥50
        Assert.Equal(50f, FrameRateMatcher.PickScreenRate(25f, null));
        Assert.Equal(60f, FrameRateMatcher.PickScreenRate(30f, null));
        Assert.Equal(50f, FrameRateMatcher.PickScreenRate(50f, System.Array.Empty<float>()));
        Assert.Equal(0f, FrameRateMatcher.PickScreenRate(0f, null));   // 无内容帧率不对屏
    }

    [Fact]
    public void Reapply_RestatesAppliedRate()
    {
        var h = new Harness();
        h.NowMs = 0;
        FeedFrames(h, 50, FrameRateMatcher.WindowFrames + 1);
        h.NowMs = PersistMs + 1;
        FeedFrames(h, 50, 1);
        Assert.Equal(1, h.ApplyCount);
        h.Matcher.Reapply();   // 挂面沿重放
        Assert.Equal(2, h.ApplyCount);
        Assert.InRange(h.Applied, 49.9f, 50.1f);
    }
}
