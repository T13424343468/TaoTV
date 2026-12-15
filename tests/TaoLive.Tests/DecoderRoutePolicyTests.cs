using TaoLive.Playback;
using Xunit;

namespace TaoLive.Tests;

/// <summary>
/// 软硬解选路判据回归（2026-12-15 软硬解选路令，老板拍板）：
/// 余量（硬解可达≥源×1.2 才硬解）、滞回（进 1.2 出 1.4 防临界摆动）、
/// 软解名单判定（omx.google/c2.android/c2.google/.sw）与未知保守放行。
/// </summary>
public class DecoderRoutePolicyTests
{
    // —— 余量判据：硬解可达帧率 vs 源帧率×1.2 ——

    [Theory]
    [InlineData(50.0, 60.0, false)] // 可达60 ≥ 50×1.2=60 → 硬解（贴线不逐）
    [InlineData(50.0, 61.0, false)] // 可达61 > 60 → 硬解
    [InlineData(50.0, 59.9, true)]  // 可达59.9 < 60 → 软解（T982 病根场景）
    [InlineData(25.0, 30.0, false)] // 可达30 ≥ 25×1.2=30 → 硬解
    [InlineData(25.0, 29.0, true)]  // 可达29 < 30 → 软解
    [InlineData(30.0, 120.0, false)]// 富余远超 → 硬解
    public void ForceSoftware_HeadroomRule(double declaredFps, double achievableFps, bool expectSw)
    {
        Assert.Equal(expectSw, DecoderRoutePolicy.ForceSoftware(declaredFps, achievableFps, currentlySoftware: false));
    }

    // —— 滞回：已软解时退出线抬到 ×1.4，临界不来回摆 ——

    [Fact]
    public void ForceSoftware_Hysteresis_KeepsSoftwareUntilExitLine()
    {
        // 已在软解：可达 60（≥进线60 但 <出线70）→ 维持软解，不摆回硬解
        Assert.True(DecoderRoutePolicy.ForceSoftware(50.0, 60.0, currentlySoftware: true));
        // 已在软解：可达 70（=50×1.4 出线）→ 回硬解
        Assert.False(DecoderRoutePolicy.ForceSoftware(50.0, 70.0, currentlySoftware: true));
        // 已在软解：可达 69.9（<出线）→ 维持软解
        Assert.True(DecoderRoutePolicy.ForceSoftware(50.0, 69.9, currentlySoftware: true));
    }

    // —— 未知保守放行：申报帧率或可达帧率探不到（≤0）不逐软解 ——

    [Theory]
    [InlineData(0.0, 60.0)]   // 申报帧率未知
    [InlineData(-1.0, 60.0)]  // 申报帧率无效
    [InlineData(50.0, 0.0)]   // 可达帧率探不到
    [InlineData(0.0, 0.0)]    // 双未知
    public void ForceSoftware_UnknownStaysHardware(double declaredFps, double achievableFps)
    {
        Assert.False(DecoderRoutePolicy.ForceSoftware(declaredFps, achievableFps, currentlySoftware: false));
        Assert.False(DecoderRoutePolicy.ForceSoftware(declaredFps, achievableFps, currentlySoftware: true));
    }

    // —— 软解名单判定（与能力探测/解码器回调同口径） ——

    [Theory]
    [InlineData("OMX.google.h264.decoder", true)]
    [InlineData("c2.android.avc.decoder", true)]
    [InlineData("c2.google.h264.decoder", true)]
    [InlineData("OMX.MTK.VIDEO.DECODER.sw", true)]   // 名称含 .sw（大小写不敏感）
    [InlineData("c2.amlogic.avc.decoder", false)]    // 硬解
    [InlineData("OMX.qcom.video.decoder.avc", false)]// 硬解
    [InlineData("c2.mtk.avc.decoder", false)]        // 硬解（c2. 后非 android/google 前缀）
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsSoftwareDecoderName_RecognizesSoftwarePrefixes(string? name, bool expectSw)
    {
        Assert.Equal(expectSw, DecoderRoutePolicy.IsSoftwareDecoderName(name));
    }

    [Fact]
    public void HeadroomFactor_IsApprovedValue()
    {
        // 老板拍板「留两成余量」：系数 1.2 定死，不许悄悄改口径
        Assert.Equal(1.2, DecoderRoutePolicy.HeadroomFactor);
        Assert.Equal(1.4, DecoderRoutePolicy.HysteresisExitFactor);
    }
}
