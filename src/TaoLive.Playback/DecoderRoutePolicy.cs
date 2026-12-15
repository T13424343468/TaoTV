namespace TaoLive.Playback;

/// <summary>
/// 软硬解选路纯判据（2026-12-15 软硬解选路令，老板拍板）：
/// - 硬解可达帧率 ≥ 源帧率×1.2（两成余量）→ 硬解；
/// - 不够且设备有软解 → 软解；软解也没有 → 退回硬解稳跑（宁降帧不断流）；
/// - 切换加防抖滞回：进软解门槛=可达&lt;申报×1.2，回硬解门槛=可达≥申报×1.4，临界不来回摆。
/// 判据纯函数落播放层（沙箱可测）；平台探测（可达帧率）与选路执行（解码器过滤）在端内核。
/// </summary>
public static class DecoderRoutePolicy
{
    /// <summary>硬解余量系数（老板拍板「留两成余量」）：可达帧率须 ≥ 源帧率×1.2 才走硬解。</summary>
    public const double HeadroomFactor = 1.2;

    /// <summary>滞回退出系数：已强制软解时，可达帧率须 ≥ 源帧率×1.4 才回硬解（进 1.2 出 1.4，防临界摆动）。</summary>
    public const double HysteresisExitFactor = 1.4;

    /// <summary>软解判定（与能力探测/解码器初始化回调同口径）：名称含 omx.google / c2.android / c2.google / .sw = 软解。</summary>
    public static bool IsSoftwareDecoderName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        string n = name.ToLowerInvariant();
        return n.Contains("omx.google") || n.Contains("c2.android") || n.Contains("c2.google") || n.Contains(".sw");
    }

    /// <summary>选路判据（带滞回）：真=该格式应强制软解。
    /// 申报帧率≤0（未知）或硬解可达≤0（探不到）不放逐——保守走硬解原样，不因探测缺口误伤。
    /// currentlySoftware=该格式当前已在软解（滞回状态）：退出软解须达更高门槛（×1.4）。</summary>
    public static bool ForceSoftware(double declaredFps, double hwAchievableFps, bool currentlySoftware = false)
    {
        if (declaredFps <= 0 || hwAchievableFps <= 0) return false;
        double exitLine = declaredFps * HysteresisExitFactor;
        if (currentlySoftware) return hwAchievableFps < exitLine; // 滞回：已软解，达退出线才回硬解
        return hwAchievableFps < declaredFps * HeadroomFactor;    // 进软解：不足两成余量即软解
    }
}
