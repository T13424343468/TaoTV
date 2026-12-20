using System;
using System.Reflection;
using Android.App;
using Android.Media;
using Android.OS;
using TaoAura.Video;

namespace TaoAura.Video;

/// <summary>
/// 设备能力探测（方案 07-2：启动时探测三项能力——屏幕是否 HDR、GPU 档位、硬解能力，
/// 按探测结果落档，运行中不反复探测；探测到不支持的项直接跳过，不做无效计算）。
/// 探测失败按不支持计，不猜。GPU 精确档位在管线建 GL 上下文时回读 GL_RENDERER 复核（真机定标后细化）。
/// </summary>
public static class AuraDeviceProbe
{
    // android.view.Display.HdrCapabilities 原生常量（用原始值避开绑定名差异）
    private const int HdrTypeDolbyVision = 1;
    private const int HdrTypeHdr10 = 2;
    private const int HdrTypeHlg = 3;
    private const int HdrTypeHdr10Plus = 4; // 官方常量值=4（ApiSince=29 绑定文档实锤），此前漏认

    /// <summary>探测一次（主线程调用）。</summary>
    public static AuraDeviceCapabilities Probe(Activity activity)
    {
        bool hdr = false, gpuHigh = false, decode = false;
        try { hdr = ProbeHdrScreen(activity); } catch { hdr = false; }
        try { gpuHigh = ProbeGpuTierHeuristic(); } catch { gpuHigh = false; }
        try { decode = ProbeDecoder(); } catch { decode = false; }
        return new AuraDeviceCapabilities(hdr, gpuHigh, decode, ProbeCompleted: true);
    }

    /// <summary>
    /// 屏幕 HDR 能力：HdrCapabilities 含 HLG/HDR10/杜比视界任一即认为 HDR 屏。
    /// 走 Java 反射取（探测仅启动一次，反射开销可忽略；绑定名差异不赌）。
    /// </summary>
    private static bool ProbeHdrScreen(Activity activity)
    {
        var display = activity.WindowManager?.DefaultDisplay;
        if (display is null) return false;
        var caps = InvokeGetter(display, "getHdrCapabilities");
        if (caps is not null)
        {
            var types = InvokeGetter(caps, "getHdrTypes") as int[];
            if (types is not null)
            {
                foreach (int t in types)
                {
                    if (t == HdrTypeDolbyVision || t == HdrTypeHdr10 || t == HdrTypeHlg || t == HdrTypeHdr10Plus)
                        return true;
                }
            }
        }
        // Display.isHdr 兜底（2026-12-20 Ace 5 实锤：硬件 HDR10+/杜比视界在班，getHdrCapabilities 却落空——
        // 厂商定制层报告口径不一，isHdr 是系统判定口，任一命中即算）。isHdr 官方口径 ApiSince=26，
        // 绑定属性直接取，不走反射；运行前按 API 26 闸住，低版本跳过。
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            try
            {
                var isHdr = display.IsHdr;
                if (isHdr) return true;
            }
            catch { }
        }
        return false;
    }

    private static object? InvokeGetter(object target, string method)
    {
        try
        {
            if (target is not Java.Lang.Object jo) return null;
            return jo.Class?.GetMethod(method)?.Invoke(jo);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>GPU 档位初判（启发式：大内存设备按高档计；精确档位由管线建上下文时回读 GL_RENDERER 复核降档）。</summary>
    private static bool ProbeGpuTierHeuristic()
    {
        var mi = new ActivityManager.MemoryInfo();
        var am = Application.Context.GetSystemService(Android.Content.Context.ActivityService) as ActivityManager;
        am?.GetMemoryInfo(mi);
        return mi.TotalMem >= 5L * 1024 * 1024 * 1024; // ≥5GB 按高档初判
    }

    /// <summary>硬解能力：真建一次 H.264 硬解器验证（直播主流编码；建不出按不支持）。</summary>
    private static bool ProbeDecoder()
    {
        try
        {
            var codec = MediaCodec.CreateDecoderByType("video/avc");
            codec.Release();
            return true;
        }
        catch
        {
            return false;
        }
    }
}
