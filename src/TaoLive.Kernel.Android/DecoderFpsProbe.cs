using Android.Media;
using TaoLive.Playback;

namespace TaoLive.Kernel.Android;

/// <summary>
/// 硬解可达帧率探测（2026-12-15 软硬解选路令）：逐硬解码器查指定分辨率下可达帧率上限
/// （Android VideoCapabilities.GetAchievableFrameRatesForSizeSupported，API 23+）。
/// 进程内缓存（设备出厂即定，读一次管终身）；探测失败=0（未知），选路判据对 0 保守放行硬解。
/// 手机端能力表（DeviceCaps）与本探针同源同口径，探测账进能力日志。
/// </summary>
public static class DecoderFpsProbe
{
    private static readonly object _lock = new();
    private static readonly Dictionary<string, double> _cache = new();

    /// <summary>指定_mime 在 width×height 下全部硬解码器可达帧率上限；0=未探到（不支持/探测失败）。</summary>
    public static double HardwareAchievableFps(string mime, int width, int height)
    {
        if (string.IsNullOrEmpty(mime) || width <= 0 || height <= 0) return 0;
        string key = mime + "|" + width + "x" + height;
        lock (_lock)
        {
            if (_cache.TryGetValue(key, out double v)) return v;
        }
        double best = 0;
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(23))
            {
                var list = new MediaCodecList(MediaCodecListKind.AllCodecs);
                foreach (var info in list.GetCodecInfos() ?? Array.Empty<MediaCodecInfo>())
                {
                    if (info.IsEncoder) continue;
                    if (DecoderRoutePolicy.IsSoftwareDecoderName(info.Name)) continue; // 软解不进硬解可达账
                    var types = info.GetSupportedTypes() ?? Array.Empty<string>();
                    if (!Array.Exists(types, t => t == mime)) continue;
                    var caps = info.GetCapabilitiesForType(mime)?.VideoCapabilities;
                    if (caps is null) continue;
                    best = Math.Max(best, AchievableUpper(caps, width, height));
                }
            }
        }
        catch { /* 个别厂商清单读失败不致命：按未知处理，选路保守放行硬解 */ }
        lock (_lock) { _cache[key] = best; }
        return best;
    }

    /// <summary>单解码器可达帧率上限：区间 API 取上限；区间拿不到（个别厂商抛异常）退档位阶梯试支持。</summary>
    private static double AchievableUpper(MediaCodecInfo.VideoCapabilities caps, int w, int h)
    {
        try
        {
            var range = caps.GetAchievableFrameRatesFor(w, h);
            if (range?.Upper is not null && double.TryParse(range.Upper.ToString(), out double up) && up > 0)
                return up;
        }
        catch { /* 区间 API 个别厂商抛异常：退阶梯兜底 */ }
        foreach (double fps in new double[] { 480, 240, 120, 90, 60, 50, 30, 25 })
        {
            try { if (caps.AreSizeAndRateSupported(w, h, fps)) return fps; }
            catch { /* 单档试探失败继续下一档 */ }
        }
        return 0;
    }
}
