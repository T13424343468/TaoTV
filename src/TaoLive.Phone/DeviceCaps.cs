using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Media;
using Android.Net;
using Android.OS;
using Android.Util;

namespace TaoLive.Phone;

/// <summary>
/// 设备能力表（vc6 老板令 2026-12-01「能拿的全拿，首装拿一次直接持久化」）：
/// - 首装首启采集一次落盘（taolive_prefs: caps_* 键组），以后每次启动只读这一次盘灌进本静态类，
///   整个打开-关闭生命周期用内存这份，随处可用不再读设备；
/// - 网络档位是活字段：启动刷一次、运行中可 RefreshNetwork 重刷（其余字段设备出厂即定，读一次管终身）；
/// - 铺屏裁剪以 ScreenShortSide/ScreenLongSide 为底账（不赌布局现场读数，治真机「画面视图停在
///   撑满父容器」的病根：启动早期就有确定的屏幕数据）；
/// - 存档走逐字段偏好键（不走 JSON 反射序列化：裁剪环境下反射元数据不可靠）。
/// </summary>
public static class DeviceCaps
{
    // —— 屏幕（整屏，含挖孔/刘海完整屏；存档记设备屏本身，用时按当前方向取对应边） ——
    public static int ScreenShortSide { get; private set; }
    public static int ScreenLongSide { get; private set; }
    public static float Density { get; private set; }
    public static int DensityDpi { get; private set; }
    public static float RefreshRate { get; private set; }
    public static bool HdrSupported { get; private set; }

    // —— 系统与芯片 ——
    public static int SdkInt { get; private set; }
    public static string AndroidRelease { get; private set; } = "";
    public static string Manufacturer { get; private set; } = "";
    public static string Model { get; private set; } = "";
    public static string SoC { get; private set; } = "";
    public static int Cores { get; private set; }
    public static long RamTotalMb { get; private set; }
    public static string GpuRenderer { get; private set; } = "";

    /// <summary>AI 推理线程数（老板 2026-12-04 令「线程自适应偏激进，默认可以跑到6成以上，只要不会卡设备」）：
    /// 按核数六成向上取整，2~6 封顶；扛不住由调速器降档兜底。派生自 Cores，不单独落盘。</summary>
    public static int FxThreads => Math.Clamp((int)Math.Ceiling(Math.Max(1, Cores) * 0.6), 2, 6);

    // —— 硬件解码（直播流主流口径：H.264 必备、H.265/AV1 决定高清档路径） ——
    public static bool HwAvc { get; private set; }
    public static bool HwHevc { get; private set; }
    public static bool HwAv1 { get; private set; }

    // —— 硬解可达帧率（2026-12-15 软硬解选路令）：指定分辨率下硬解可达帧率上限，0=未探到；
    //    与内核 DecoderFpsProbe 同源同口径，选路判据与探测账共用 ——
    public static int HwAvcFps1080 { get; private set; }
    public static int HwHevcFps1080 { get; private set; }
    public static int HwAvcFps2160 { get; private set; }
    public static int HwHevcFps2160 { get; private set; }

    // —— 窗口形态 ——
    public static bool PipSupported { get; private set; }
    public static bool FreeformSupported { get; private set; }

    // —— 网络（活字段：wifi/cellular/other/none/unknown） ——
    public static string NetworkType { get; private set; } = "unknown";

    public static bool Loaded { get; private set; }

    /// <summary>启动装载（整个生命周期只此一次盘读）：存档在→灌静态类；不在→现采一次落盘再灌。</summary>
    public static void EnsureLoaded(Context ctx)
    {
        if (Loaded) return;
        var prefs = ctx.GetSharedPreferences("taolive_prefs", FileCreationMode.Private);
        if (prefs!.GetBoolean("caps_saved", false))
        {
            // 存档在：逐字段读进静态类（同一偏好文件，进程内只装一次）
            ScreenShortSide = prefs.GetInt("caps_screen_short", 0);
            ScreenLongSide = prefs.GetInt("caps_screen_long", 0);
            Density = prefs.GetFloat("caps_density", 0f);
            DensityDpi = prefs.GetInt("caps_density_dpi", 0);
            RefreshRate = prefs.GetFloat("caps_refresh", 0f);
            HdrSupported = prefs.GetBoolean("caps_hdr", false);
            SdkInt = prefs.GetInt("caps_sdk", 0);
            AndroidRelease = prefs.GetString("caps_release", "") ?? "";
            Manufacturer = prefs.GetString("caps_mfr", "") ?? "";
            Model = prefs.GetString("caps_model", "") ?? "";
            SoC = prefs.GetString("caps_soc", "") ?? "";
            Cores = prefs.GetInt("caps_cores", 0);
            RamTotalMb = prefs.GetLong("caps_ram", 0);
            GpuRenderer = prefs.GetString("caps_gpu", "") ?? "";
            HwAvc = prefs.GetBoolean("caps_hw_avc", false);
            HwHevc = prefs.GetBoolean("caps_hw_hevc", false);
            HwAv1 = prefs.GetBoolean("caps_hw_av1", false);
            HwAvcFps1080 = prefs.GetInt("caps_hw_avc_fps1080", 0);
            HwHevcFps1080 = prefs.GetInt("caps_hw_hevc_fps1080", 0);
            HwAvcFps2160 = prefs.GetInt("caps_hw_avc_fps2160", 0);
            HwHevcFps2160 = prefs.GetInt("caps_hw_hevc_fps2160", 0);
            PipSupported = prefs.GetBoolean("caps_pip", false);
            FreeformSupported = prefs.GetBoolean("caps_freeform", false);
            // 屏幕存档损坏（0 值）回落现采补档：能力表是铺屏底账，宁可补也不带病用
            if (ScreenShortSide <= 0 || ScreenLongSide <= 0)
            {
                var fix = Capture(ctx);
                ScreenShortSide = fix.ScreenShortSide;
                ScreenLongSide = fix.ScreenLongSide;
                Persist(prefs, fix);
            }
            // 芯片/GPU 字段空缺（旧存档无此键）回落现采补档：AI 判档底账，宁可补也不带病用
            if (string.IsNullOrEmpty(SoC) || string.IsNullOrEmpty(GpuRenderer))
            {
                var fix = Capture(ctx);
                if (string.IsNullOrEmpty(SoC)) SoC = fix.SoC;
                if (string.IsNullOrEmpty(GpuRenderer)) GpuRenderer = fix.GpuRenderer;
                Persist(prefs, fix);
            }
            // 硬解可达帧率空缺（2026-12-15 选路令新增维度，旧存档无此键）回落现采补档：选路判据底账，宁可补也不带病用
            if ((HwAvc && HwAvcFps1080 == 0) || (HwHevc && HwHevcFps1080 == 0))
            {
                var fix = Capture(ctx);
                if (HwAvc && HwAvcFps1080 == 0) { HwAvcFps1080 = fix.HwAvcFps1080; HwAvcFps2160 = fix.HwAvcFps2160; }
                if (HwHevc && HwHevcFps1080 == 0) { HwHevcFps1080 = fix.HwHevcFps1080; HwHevcFps2160 = fix.HwHevcFps2160; }
                PersistCurrent(prefs);
            }
            // 存档偏小补正（2026-12-05 令「全部用设备能力表」）：旧存档可能采到智能切换降档后的当前档位，
            // 比面板物理档小；补采物理档取大者落盘一次（能力表只认面板真值，宁可补也不带病用）
            if (ctx is Activity actCaps && ProbePhysicalScreen(actCaps) is { } phys)
            {
                bool fixScreen = phys.ShortSide > ScreenShortSide || phys.LongSide > ScreenLongSide;
                bool fixRefresh = phys.RefreshRate > RefreshRate;
                if (fixScreen || fixRefresh)
                {
                    if (fixScreen) { ScreenShortSide = phys.ShortSide; ScreenLongSide = phys.LongSide; }
                    if (fixRefresh) RefreshRate = phys.RefreshRate;
                    PersistCurrent(prefs);
                }
            }
        }
        else
        {
            var dto = Capture(ctx); // 首装首启：采集一次直接持久化
            Apply(dto);
            Persist(prefs, dto);
        }
        RefreshNetwork(ctx); // 活字段启动刷一次
        Loaded = true;
    }

    /// <summary>网络档位运行中刷新（唯一活字段；其余能力读一次管终身）。</summary>
    public static void RefreshNetwork(Context ctx)
    {
        try
        {
            var cm = (ConnectivityManager?)ctx.GetSystemService(Context.ConnectivityService);
            var caps = cm?.ActiveNetwork is { } net ? cm.GetNetworkCapabilities(net) : null;
            NetworkType = caps is null ? "none"
                : caps.HasTransport(TransportType.Wifi) ? "wifi"
                : caps.HasTransport(TransportType.Cellular) ? "cellular"
                : "other";
        }
        catch { NetworkType = "unknown"; }
    }

    /// <summary>面板物理档探测（2026-12-05 令「全部用设备能力表」）：系统支持档位里取像素数最高的模式
    /// 与最大刷新率（智能切换只动当前档，物理档不变）；拿不到支持档位退回整屏度量旧口径。</summary>
    private static (int ShortSide, int LongSide, float RefreshRate)? ProbePhysicalScreen(Activity act)
    {
        try
        {
            var disp = OperatingSystem.IsAndroidVersionAtLeast(30) ? act.Display : act.WindowManager?.DefaultDisplay;
            int w = 0, h = 0;
            float refresh = 0f;
            if (OperatingSystem.IsAndroidVersionAtLeast(23) && disp?.GetSupportedModes() is { Length: > 0 } modes)
            {
                foreach (var m in modes)
                {
                    if ((long)m.PhysicalWidth * m.PhysicalHeight > (long)w * h)
                    {
                        w = m.PhysicalWidth;
                        h = m.PhysicalHeight;
                    }
                    if (m.RefreshRate > refresh) refresh = m.RefreshRate;
                }
            }
            if (w <= 0)
            {
#pragma warning disable CS0618, CA1422 // GetRealMetrics/DefaultDisplay：支持档位拿不到时的整屏兜底（唯一旧口径）
                var dm = new DisplayMetrics();
                (act.WindowManager?.DefaultDisplay ?? disp)?.GetRealMetrics(dm);
#pragma warning restore CS0618
                if (dm.WidthPixels > 0) { w = dm.WidthPixels; h = dm.HeightPixels; }
                refresh = disp?.RefreshRate ?? 0f;
            }
            return w > 0 ? (Math.Min(w, h), Math.Max(w, h), refresh) : null;
        }
        catch { return null; }
    }

    /// <summary>按当前静态类状态落盘（存档偏小补正用：不重采，账里有什么存什么）。</summary>
    private static void PersistCurrent(ISharedPreferences prefs)
    {
        Persist(prefs, new CapsDto
        {
            ScreenShortSide = ScreenShortSide,
            ScreenLongSide = ScreenLongSide,
            Density = Density,
            DensityDpi = DensityDpi,
            RefreshRate = RefreshRate,
            HdrSupported = HdrSupported,
            SdkInt = SdkInt,
            AndroidRelease = AndroidRelease,
            Manufacturer = Manufacturer,
            Model = Model,
            SoC = SoC,
            Cores = Cores,
            RamTotalMb = RamTotalMb,
            GpuRenderer = GpuRenderer,
            HwAvc = HwAvc,
            HwHevc = HwHevc,
            HwAv1 = HwAv1,
            HwAvcFps1080 = HwAvcFps1080,
            HwHevcFps1080 = HwHevcFps1080,
            HwAvcFps2160 = HwAvcFps2160,
            HwHevcFps2160 = HwHevcFps2160,
            PipSupported = PipSupported,
            FreeformSupported = FreeformSupported,
        });
    }

    private static CapsDto Capture(Context ctx)
    {
        var dto = new CapsDto
        {
            SdkInt = (int)Build.VERSION.SdkInt,
            AndroidRelease = Build.VERSION.Release ?? "",
            Manufacturer = Build.Manufacturer ?? "",
            Model = Build.Model ?? "",
            SoC = OperatingSystem.IsAndroidVersionAtLeast(31) && !string.IsNullOrEmpty(Build.SocModel)
                ? Build.SocModel
                : (!string.IsNullOrEmpty(Build.Hardware) ? Build.Hardware : (Build.Board ?? "")),
            Cores = System.Environment.ProcessorCount,
        };
        try { dto.GpuRenderer = Android.Opengl.GLES10.GlGetString(0x1F01) ?? ""; } // 0x1F01=GL_RENDERER（Xamarin 未绑常量，用原值）
        catch { dto.GpuRenderer = ""; }
        var appDm = ctx.Resources!.DisplayMetrics!;
        dto.Density = appDm.Density;
        dto.DensityDpi = (int)appDm.DensityDpi; // 绑定枚举 DisplayMetricsDensity 显式转 int 存档

        if (ctx is Activity act)
        {
            // 整屏口径（含挖孔完整屏）：首装账取面板物理档（2026-12-05 令「全部用设备能力表」：
            // 智能切换降档时当前档位偏小，物理档才是面板真值，落盘终身用不受系统档位摆布）
            if (ProbePhysicalScreen(act) is { } p)
            {
                dto.ScreenShortSide = p.ShortSide;
                dto.ScreenLongSide = p.LongSide;
                dto.RefreshRate = p.RefreshRate;
            }
            try
            {
                var dispHdr = OperatingSystem.IsAndroidVersionAtLeast(30) ? act.Display : act.WindowManager?.DefaultDisplay;
#pragma warning disable CS0618, CA1422 // GetHdrCapabilities：判 HDR 支持唯一口径
                dto.HdrSupported = dispHdr?.GetHdrCapabilities()?.GetSupportedHdrTypes()?.Length > 0;
#pragma warning restore CS0618
            }
            catch { dto.HdrSupported = false; }
        }

        try
        {
            var am = (ActivityManager?)ctx.GetSystemService(Context.ActivityService);
            var mi = new ActivityManager.MemoryInfo();
            am?.GetMemoryInfo(mi);
            dto.RamTotalMb = mi.TotalMem / (1024 * 1024);
        }
        catch { dto.RamTotalMb = 0; }

        try
        {
            // 硬解清单：软解（omx.google / c2.android / c2.google）不算硬解
            var list = new MediaCodecList(MediaCodecListKind.AllCodecs);
            foreach (var info in list.GetCodecInfos() ?? Array.Empty<MediaCodecInfo>())
            {
                if (info.IsEncoder) continue;
                string n = info.Name.ToLowerInvariant();
                bool hw = !n.Contains("omx.google") && !n.Contains("c2.android") && !n.Contains("c2.google") && !n.Contains(".sw");
                if (!hw) continue;
                foreach (var t in info.GetSupportedTypes() ?? Array.Empty<string>())
                {
                    if (t == "video/avc") dto.HwAvc = true;
                    else if (t == "video/hevc") dto.HwHevc = true;
                    else if (t == "video/av01") dto.HwAv1 = true;
                }
            }
        }
        catch { /* 解码清单个别厂商读失败不致命：三硬解位保持 false，播放链路自有软解兜底 */ }

        // 硬解可达帧率（2026-12-15 软硬解选路令）：与内核 DecoderFpsProbe 同源同口径，取各硬解码器上限
        try
        {
            dto.HwAvcFps1080 = (int)Kernel.Android.DecoderFpsProbe.HardwareAchievableFps("video/avc", 1920, 1080);
            dto.HwHevcFps1080 = (int)Kernel.Android.DecoderFpsProbe.HardwareAchievableFps("video/hevc", 1920, 1080);
            dto.HwAvcFps2160 = (int)Kernel.Android.DecoderFpsProbe.HardwareAchievableFps("video/avc", 3840, 2160);
            dto.HwHevcFps2160 = (int)Kernel.Android.DecoderFpsProbe.HardwareAchievableFps("video/hevc", 3840, 2160);
        }
        catch { /* 探测失败不致命：四帧率位保持 0（未知），选路判据对 0 保守放行硬解 */ }

        try
        {
            var pm = ctx.PackageManager!;
            dto.PipSupported = pm.HasSystemFeature(PackageManager.FeaturePictureInPicture);
            dto.FreeformSupported = pm.HasSystemFeature(PackageManager.FeatureFreeformWindowManagement);
        }
        catch { /* 包管理器异常不致命：窗口形态位保持 false */ }

        return dto;
    }

    private static void Persist(ISharedPreferences prefs, CapsDto d)
    {
        var e = prefs.Edit()!;
        e.PutBoolean("caps_saved", true);
        e.PutInt("caps_screen_short", d.ScreenShortSide);
        e.PutInt("caps_screen_long", d.ScreenLongSide);
        e.PutFloat("caps_density", d.Density);
        e.PutInt("caps_density_dpi", d.DensityDpi);
        e.PutFloat("caps_refresh", d.RefreshRate);
        e.PutBoolean("caps_hdr", d.HdrSupported);
        e.PutInt("caps_sdk", d.SdkInt);
        e.PutString("caps_release", d.AndroidRelease);
        e.PutString("caps_mfr", d.Manufacturer);
        e.PutString("caps_model", d.Model);
        e.PutString("caps_soc", d.SoC);
        e.PutInt("caps_cores", d.Cores);
        e.PutLong("caps_ram", d.RamTotalMb);
        e.PutString("caps_gpu", d.GpuRenderer);
        e.PutBoolean("caps_hw_avc", d.HwAvc);
        e.PutBoolean("caps_hw_hevc", d.HwHevc);
        e.PutBoolean("caps_hw_av1", d.HwAv1);
        e.PutInt("caps_hw_avc_fps1080", d.HwAvcFps1080);
        e.PutInt("caps_hw_hevc_fps1080", d.HwHevcFps1080);
        e.PutInt("caps_hw_avc_fps2160", d.HwAvcFps2160);
        e.PutInt("caps_hw_hevc_fps2160", d.HwHevcFps2160);
        e.PutBoolean("caps_pip", d.PipSupported);
        e.PutBoolean("caps_freeform", d.FreeformSupported);
        e.Apply();
    }

    private static void Apply(CapsDto d)
    {
        ScreenShortSide = d.ScreenShortSide;
        ScreenLongSide = d.ScreenLongSide;
        Density = d.Density;
        DensityDpi = d.DensityDpi;
        RefreshRate = d.RefreshRate;
        HdrSupported = d.HdrSupported;
        SdkInt = d.SdkInt;
        AndroidRelease = d.AndroidRelease;
        Manufacturer = d.Manufacturer;
        Model = d.Model;
        SoC = d.SoC;
        Cores = d.Cores;
        RamTotalMb = d.RamTotalMb;
        GpuRenderer = d.GpuRenderer;
        HwAvc = d.HwAvc;
        HwHevc = d.HwHevc;
        HwAv1 = d.HwAv1;
        HwAvcFps1080 = d.HwAvcFps1080;
        HwHevcFps1080 = d.HwHevcFps1080;
        HwAvcFps2160 = d.HwAvcFps2160;
        HwHevcFps2160 = d.HwHevcFps2160;
        PipSupported = d.PipSupported;
        FreeformSupported = d.FreeformSupported;
    }

    private sealed class CapsDto
    {
        public int ScreenShortSide;
        public int ScreenLongSide;
        public float Density;
        public int DensityDpi;
        public float RefreshRate;
        public bool HdrSupported;
        public int SdkInt;
        public string AndroidRelease = "";
        public string Manufacturer = "";
        public string Model = "";
        public string SoC = "";
        public int Cores;
        public long RamTotalMb;
        public string GpuRenderer = "";
        public bool HwAvc;
        public bool HwHevc;
        public bool HwAv1;
        public int HwAvcFps1080;
        public int HwHevcFps1080;
        public int HwAvcFps2160;
        public int HwHevcFps2160;
        public bool PipSupported;
        public bool FreeformSupported;
    }
}
