using TaoAura.Video;
using Xunit;

namespace TaoAura.Video.Tests;

/// <summary>
/// 设备自适应批纯逻辑用例（2026-12-08 老板令「所有依赖设备能力的都自适应」）：
/// ⑮帧率 pacing 门 / ⑳超分介入判据 / ㉑MEMC 启停与帧预算 / ⑬真 HDR 通路判定。
/// </summary>
public class AuraAdaptivePolicyTests
{
    // —— ⑮ 帧率自适应 pacing ——

    [Theory]
    [InlineData(16, true)]   // 60Hz：16ms 间隔 ≥ 0.8×16.7=13.3ms，过
    [InlineData(10, false)]  // 60Hz：10ms < 13.3ms，拦（消费帧不画）
    [InlineData(13, false)]  // 60Hz：13ms < 13.3ms，拦
    [InlineData(14, true)]   // 60Hz：14ms ≥ 13.3ms，过
    public void ShouldDraw_60HzGate(long deltaMs, bool expected)
    {
        Assert.Equal(expected, AuraAdaptivePolicy.ShouldDraw(1000 + deltaMs, 1000, 60f));
    }

    [Fact]
    public void ShouldDraw_InvalidRefresh_Passes()
    {
        Assert.True(AuraAdaptivePolicy.ShouldDraw(1100, 1000, 0f));  // 刷新率无效放行
        Assert.True(AuraAdaptivePolicy.ShouldDraw(1000, 1000, -5f)); // 负值同上
    }

    [Fact]
    public void ShouldDraw_NoLastDraw_Passes()
    {
        Assert.True(AuraAdaptivePolicy.ShouldDraw(1000, 0, 60f));    // 无上次出画账放行
        Assert.True(AuraAdaptivePolicy.ShouldDraw(1000, -1, 60f));   // 账未初始化放行
    }

    [Fact]
    public void WaitBudgetMs_60HzCoversFullInterval()
    {
        // 顿感根治口径（2026-12-13 老板令「改」）：预算必须盖过一整个刷新周期+余量——
        // 有拍必等得到拍，出画相位锁死刷新沿；原 0.8×周期=13 比下一拍早到 3.7ms，处理轻就超时自由出画
        Assert.Equal(26, AuraAdaptivePolicy.WaitBudgetMs(60f));  // 1000/60+10=26.67 → 26
        Assert.Equal(30, AuraAdaptivePolicy.WaitBudgetMs(50f));  // 1000/50+10=30
        Assert.Equal(18, AuraAdaptivePolicy.WaitBudgetMs(120f)); // 1000/120+10=18.33 → 18（盖过 8.3ms 周期）
    }

    [Fact]
    public void WaitBudgetMs_InvalidRefresh_Returns100()
    {
        Assert.Equal(100, AuraAdaptivePolicy.WaitBudgetMs(0f));
        Assert.Equal(100, AuraAdaptivePolicy.WaitBudgetMs(-1f));
    }

    // —— ⑳ 纯 GPU 超分介入判据 ——

    [Fact]
    public void ShouldEngageSr_OutExceedsSourceRatio()
    {
        Assert.True(AuraAdaptivePolicy.ShouldEngageSr(1920, 1080, 1280, 720));  // 长边 1920 > 1280×1.25=1600
        Assert.False(AuraAdaptivePolicy.ShouldEngageSr(1920, 1080, 1536, 864)); // 1920 ≤ 1920，1:1 零开销
        Assert.False(AuraAdaptivePolicy.ShouldEngageSr(1920, 1080, 1600, 900)); // 恰好等于阈值不介入
    }

    [Theory]
    [InlineData(0, 1080, 1280, 720)]
    [InlineData(1920, 0, 1280, 720)]
    [InlineData(1920, 1080, 0, 720)]
    [InlineData(1920, 1080, 1280, 0)]
    public void ShouldEngageSr_InvalidSizes_False(int outW, int outH, int srcW, int srcH)
    {
        Assert.False(AuraAdaptivePolicy.ShouldEngageSr(outW, outH, srcW, srcH)); // 尺寸未到账不介入
    }

    // —— ㉑ GPU MEMC 启停判据与帧预算 ——

    [Fact]
    public void ShouldEngageMemc_EnhanceGpuStandard_True()
    {
        Assert.True(AuraAdaptivePolicy.ShouldEngageMemc(AuraTier.SdrEnhance, gpuMachine: true, AuraQualityPreset.Standard));
        Assert.True(AuraAdaptivePolicy.ShouldEngageMemc(AuraTier.HdrFull, gpuMachine: true, AuraQualityPreset.Cinema));
    }

    [Fact]
    public void ShouldEngageMemc_Gates()
    {
        Assert.False(AuraAdaptivePolicy.ShouldEngageMemc(AuraTier.DirectOut, true, AuraQualityPreset.Standard)); // 直出档不建管线
        Assert.False(AuraAdaptivePolicy.ShouldEngageMemc(AuraTier.SdrEnhance, false, AuraQualityPreset.Standard)); // CPU 机算力给 AI 不给插帧
        Assert.False(AuraAdaptivePolicy.ShouldEngageMemc(AuraTier.SdrEnhance, true, AuraQualityPreset.Source));    // 源质档直出
    }

    [Theory]
    [InlineData(AuraTier.HdrFull, 8f)]
    [InlineData(AuraTier.HdrGlobal, 10f)]
    [InlineData(AuraTier.SdrEnhance, 12f)]
    [InlineData(AuraTier.DirectOut, 16f)]
    public void MemcFrameBudgetMs_ByTier(AuraTier tier, float expected)
    {
        Assert.Equal(expected, AuraAdaptivePolicy.MemcFrameBudgetMs(tier));
    }

    [Theory]
    [InlineData(1920, 1080, 16)]  // 1080p：长边 1920/120=16 → 16px 块
    [InlineData(3840, 2160, 32)]  // 4K：长边 3840/120=32 → 32px 块
    [InlineData(640, 480, 16)]    // 小源：下限 16px
    public void MemcBlockSize_LongSideAbout120(int srcW, int srcH, int expected)
    {
        Assert.Equal(expected, AuraAdaptivePolicy.MemcBlockSize(srcW, srcH));
    }

    // —— ⑱ 缓冲水位联动 ——

    [Theory]
    [InlineData(0, false)]     // 无读数不判低（防误降）
    [InlineData(1499, true)]   // 低于阈值=低水位
    [InlineData(1500, false)]  // 恰在阈值不判低
    [InlineData(5000, false)]  // 存货充足
    public void BufferLow_Watermark(long bufferMs, bool expected)
    {
        Assert.Equal(expected, AuraAdaptivePolicy.BufferLow(bufferMs));
    }

    // —— ⑬ 真 HDR 通路判定 ——

    [Theory]
    [InlineData(6, true)]   // PQ/ST2084
    [InlineData(7, true)]   // HLG
    [InlineData(0, false)]  // 未知
    [InlineData(1, false)]  // SDR sRGB
    [InlineData(5, false)]  // 其他传输特征
    public void IsHdrSource_ByTransfer(int transfer, bool expected)
    {
        Assert.Equal(expected, AuraAdaptivePolicy.IsHdrSource(transfer));
    }

    [Theory]
    [InlineData(6, AuraTier.HdrFull, true)]       // HDR 源 + 真 HDR 档 → HDR 输出
    [InlineData(7, AuraTier.HdrGlobal, true)]    // HLG 源 + 真 HDR 档 → HDR 输出
    [InlineData(6, AuraTier.SdrEnhance, false)]  // SDR 屏档维持现状直出
    [InlineData(1, AuraTier.HdrFull, false)]     // SDR 源不进 HDR 输出
    [InlineData(0, AuraTier.HdrGlobal, false)]   // 未知传输按非 HDR
    public void ShouldOutputHdr_SourceAndTier(int transfer, AuraTier tier, bool expected)
    {
        Assert.Equal(expected, AuraAdaptivePolicy.ShouldOutputHdr(transfer, tier));
    }
}
