using TaoAura.Video;
using Xunit;

namespace TaoAura.Video.Tests;

/// <summary>
/// 渲染出口断账器模拟测试（vc167 刀⑤，老板令：冻住要在控制台测，不押真机日志）：
/// 模拟三种断法——出口连续失败、间歇失败、摘面不复挂——验证自愈触发条件全部按尺触发。
/// </summary>
public class AuraRenderWatchTests
{
    [Fact]
    public void 连续失败49次不触发_第50次达限置失活()
    {
        var watch = new AuraRenderWatch();
        for (int i = 0; i < AuraRenderWatch.FailLimit - 1; i++)
            Assert.False(watch.RecordFailure(), $"第 {i + 1} 次失败不应达限");
        Assert.True(watch.RecordFailure(), "第 50 次连续失败应达限置失活旗");
    }

    [Fact]
    public void 间歇性失败被成功清账_不误触发降级()
    {
        var watch = new AuraRenderWatch();
        for (int i = 0; i < AuraRenderWatch.FailLimit - 1; i++)
            watch.RecordFailure();
        watch.RecordSuccess(); // 出口恢复一次
        Assert.Equal(0, watch.FailStreak);
        for (int i = 0; i < AuraRenderWatch.FailLimit - 1; i++)
            Assert.False(watch.RecordFailure(), "清账后重新计，不应达限");
    }

    [Fact]
    public void 摘面期第300轮恰报一次_复挂清账()
    {
        var watch = new AuraRenderWatch();
        for (int i = 0; i < AuraRenderWatch.NullReportLoops - 1; i++)
            Assert.False(watch.RecordNullLoop(), $"第 {i + 1} 轮不应上报");
        Assert.True(watch.RecordNullLoop(), "第 300 轮应恰达上报阈值");
        Assert.False(watch.RecordNullLoop(), "超阈值后不重复上报（只报一次不刷屏）");
        watch.RecordTargetRestored();
        for (int i = 0; i < AuraRenderWatch.NullReportLoops - 1; i++)
            Assert.False(watch.RecordNullLoop(), "复挂清账后重新计，不应上报");
    }

    [Fact]
    public void 失败与摘面两本账互不干扰()
    {
        var watch = new AuraRenderWatch();
        for (int i = 0; i < AuraRenderWatch.FailLimit; i++) watch.RecordFailure();
        for (int i = 0; i < AuraRenderWatch.NullReportLoops; i++) watch.RecordNullLoop();
        Assert.False(watch.RecordFailure(), "摘面账满不影响失败账已达限的判定；且达限后不重复上报（只报一次不刷屏，2026-12-20 TCL 实锤口径）");
    }
}
