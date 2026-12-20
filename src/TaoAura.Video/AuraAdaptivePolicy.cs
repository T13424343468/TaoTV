using System;

namespace TaoAura.Video;

/// <summary>
/// 设备自适应批纯逻辑（2026-12-08 老板令「所有依赖设备能力的都自适应」）：
/// ⑮帧率 pacing 门 / ⑱缓冲水位判据 / ⑬真 HDR 通路判定。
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
    /// 渲染循环等待预算（⑮）：顿感根治改口径（2026-12-13 老板令「改」）——必须盖过一整个刷新周期+余量，
    /// 有拍必等得到拍（原 0.8×周期比下一拍早到，处理轻就超时自由出画=出画相位漂移=毫秒级顿感）；
    /// 拍源失灵靠超时兜底出画不冻死。刷新率无效 100ms 兜底。
    /// </summary>
    public static int WaitBudgetMs(float refreshHz)
    {
        if (refreshHz <= 0f) return 100;
        return Math.Clamp((int)(1000f / refreshHz) + 10, 1, 100);
    }

    // —— ⑱ 缓冲水位联动（老板令 21 项）——

    /// <summary>缓冲低水位阈值（毫秒）：存货低于此值=网络吃紧信号（超分插帧链已删，留作水位联动判据）。</summary>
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

    /// <summary>
    /// 是否走真 HDR 输出（含 HDR 输出档，2026-12-20 老板令「像系统那样 SDR 转 HDR」）：
    /// HDR 档选中时 SDR 源也走真 HDR 输出面（前提仍是真 HDR 档=HDR 屏，SDR 屏不硬上）；
    /// 非 HDR 档维持原口径（源 HDR 才出）。输出面切换由管线逐帧消费，切档即时生效。
    /// </summary>
    public static bool ShouldOutputHdr(int sourceTransfer, AuraTier tier, bool hdrPreset)
        => hdrPreset ? AuraTierPolicy.IsRealHdr(tier) : ShouldOutputHdr(sourceTransfer, tier);
}
