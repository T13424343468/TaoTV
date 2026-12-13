using System;

namespace TaoAura.Video;

/// <summary>
/// 设备自适应批纯逻辑（2026-12-08 老板令「所有依赖设备能力的都自适应」）：
/// ⑮帧率 pacing 门 / ⑳纯 GPU 超分介入判据 / ㉑GPU MEMC 启停判据与帧预算 / ⑬真 HDR 通路判定。
/// 纯计算零平台依赖，全测可达；管线（安卓半边）逐帧消费。
/// </summary>
public static class AuraAdaptivePolicy
{
    // —— ⑮ 帧率自适应 pacing（老板令「帧率拉到最高 设备上自适应」）——

    /// <summary>pacing 门比例：出画间隔达到 1/刷新率 × 0.8 才出画（留 20% 余量防抖动误拦）。</summary>
    public const float GateRatio = 0.8f;

    /// <summary>本拍是否出画（⑮）：刷新率无效或无上次出画账=放行；间隔不足=消费帧不画（OES 保留最新，下拍补上）。</summary>
    public static bool ShouldDraw(long nowMs, long lastDrawMs, float refreshHz)
    {
        if (refreshHz <= 0f) return true;
        if (lastDrawMs <= 0) return true;
        return nowMs - lastDrawMs >= GateRatio * 1000.0 / refreshHz;
    }

    /// <summary>
    /// 渲染循环等待预算（⑮/㉑）：顿感根治改口径（2026-12-13 老板令「改」）——必须盖过一整个刷新周期+余量，
    /// 有拍必等得到拍（原 0.8×周期比下一拍早到，处理轻就超时自由出画=出画相位漂移=毫秒级顿感）；
    /// 拍源失灵靠超时兜底出画不冻死。刷新率无效 100ms 兜底。
    /// </summary>
    public static int WaitBudgetMs(float refreshHz)
    {
        if (refreshHz <= 0f) return 100;
        return Math.Clamp((int)(1000f / refreshHz) + 10, 1, 100);
    }

    // —— ⑳ 纯 GPU 超分介入判据（老板令「超分走纯 GPU 非 AI 路线」）——

    /// <summary>超分介入倍率：出口长边超源 1.25 倍才介入（1:1 显示零开销，轻微放大不值得多两趟全屏 pass）。</summary>
    public const double SrEngageRatio = 1.25;

    /// <summary>超分是否介入（⑳）：出口尺寸相对源尺寸的放大需求判定；源尺寸未到账（≤0）不介入。</summary>
    public static bool ShouldEngageSr(int outW, int outH, int srcW, int srcH)
    {
        if (outW <= 0 || outH <= 0 || srcW <= 0 || srcH <= 0) return false;
        return Math.Max(outW, outH) > Math.Max(srcW, srcH) * SrEngageRatio;
    }

    // —— ㉑ GPU MEMC 启停判据与帧预算（老板令「GPU插帧拉满设备能力」）——

    /// <summary>MEMC 介入判据：增强档（直出档不建管线）+ GPU 机（CPU 回退机算力给 AI 不给插帧）+ 加工档（源质档直出）。</summary>
    public static bool ShouldEngageMemc(AuraTier tier, bool gpuMachine, AuraQualityPreset preset)
        => tier != AuraTier.DirectOut && gpuMachine && preset != AuraQualityPreset.Source;

    /// <summary>低码率停插帧线（Mbps，马赛克定罪第一刀，2026-12-08 老板令）：源码率低于此线插帧让路——
    /// 低码率源块纹重，插值帧两帧块纹叠加放大马赛克感；先停插帧装包对比，在→再动降噪（每轮只动一个变量）。</summary>
    public const float MemcLowBitrateMbps = 4f;

    /// <summary>源码率是否低码率（马赛克第一刀判据）：无读数（≤0）不判低（防误停），有读数且低于线=低码率。</summary>
    public static bool SourceBitrateLow(float bitrateMbps) => bitrateMbps > 0f && bitrateMbps < MemcLowBitrateMbps;

    /// <summary>MEMC 单帧预算（毫秒，按档）：超预算连续达限降级（ReportOverBudget），增强档让路播放流畅度。</summary>
    public static float MemcFrameBudgetMs(AuraTier tier) => tier switch
    {
        AuraTier.HdrFull => 8f,
        AuraTier.HdrGlobal => 10f,
        AuraTier.SdrEnhance => 12f,
        _ => 16f,
    };

    /// <summary>超预算连击达限次数：连续 N 帧超预算才降级（瞬时毛刺不误伤）。</summary>
    public const int OverBudgetStrikes = 3;

    /// <summary>运动估计块边长（像素）：长边约 120 块（1080p→16px 块，4K→32px 块），ME 开销与源分辨率解耦。</summary>
    public static int MemcBlockSize(int srcW, int srcH)
    {
        int longSide = Math.Max(srcW, srcH);
        return Math.Max(16, (int)MathF.Ceiling(longSide / 120f));
    }

    /// <summary>运动估计搜索范围（像素，与着色器编码端一致）：±8。</summary>
    public const float MemcSearchRange = 8f;

    // —— ⑱ 缓冲水位联动（老板令 21 项）——

    /// <summary>缓冲低水位阈值（毫秒）：存货低于此值=网络吃紧，插帧让路播放流畅度。</summary>
    public const int BufferLowMs = 1500;

    /// <summary>缓冲是否低水位（⑱）：无读数（≤0）不判低（防误降），有读数且低于阈值=低水位。</summary>
    public static bool BufferLow(long bufferMs) => bufferMs > 0 && bufferMs < BufferLowMs;

    // —— ⑬ 真 HDR 通路判定（老板令「拉到最高 设备上自适应」）——

    /// <summary>框架 MediaFormat 色彩传输常量：PQ=ST2084=6（Media3 C.ColorTransferSt2084 同值镜像）。</summary>
    public const int TransferPq = 6;
    /// <summary>框架 MediaFormat 色彩传输常量：HLG=7（Media3 C.ColorTransferHlg 同值镜像）。</summary>
    public const int TransferHlg = 7;

    /// <summary>源是否 HDR（⑬）：色彩传输为 PQ/HLG 任一；0/未知/SDR=非 HDR。</summary>
    public static bool IsHdrSource(int sourceTransfer) => sourceTransfer == TransferPq || sourceTransfer == TransferHlg;

    /// <summary>是否走真 HDR 输出（⑬）：源 HDR + 判档为真 HDR 档（HDR 屏）；SDR 源或 SDR 屏维持现状直出。</summary>
    public static bool ShouldOutputHdr(int sourceTransfer, AuraTier tier)
        => IsHdrSource(sourceTransfer) && AuraTierPolicy.IsRealHdr(tier);
}
