using System;
using Android.App;
using Android.OS;
using Android.Views;

namespace TaoAura.Video;

/// <summary>
/// TaoAura 画质引擎总控（方案 02 图1 第四层·视频半边）：探测判档一次、独立开关、
/// 按档位创建视频挂点（HDR/画质增强）。不参与取流、不参与换台决策；
/// 创建失败一律降级直出，播放永不被引擎挡住。
/// </summary>
public sealed class AuraVideoEngine
{
    public static AuraVideoEngine Current { get; } = new();

    private AuraTier _tier = AuraTier.DirectOut;
    private AuraDeviceCapabilities _caps = default;

    /// <summary>帧加工站（分树改造 2026-12-05，老板令「共享底层只留中性缝」）：解码后先过站加工、
    /// 再走音画质引擎收尾；站内任何异常只跳过加工，帧照常走引擎管线——不允许直出，必须走引擎。
    /// 共享底层只认 IAuraFrameStage 中性接缝，实现全在版本侧模块；
    /// 不装配=FrameStage=null，管线逐帧判空直出，包内零版本特有代码。</summary>
    public IAuraFrameStage? FrameStage { get; private set; }

    /// <summary>宿主注入帧加工站（有站版本装配时调；不装配=站恒空=直出）。</summary>
    public void AttachFrameStage(IAuraFrameStage stage) => FrameStage = stage;

    /// <summary>画质引擎独立开关（方案 09-M4：可独立开关；持久化由宿主偏好管）。默认关=直出（老板 2026-12-01 令：引擎稳定前不接用户画面）。</summary>
    public bool HdrEnabled { get; set; } = false;

    /// <summary>引擎上岗证（老板 2026-12-01 令：引擎测试做透做通、全测通过前不接用户画面）。
    /// 未认证=false：宿主偏好即使存了「开」也强制直出，防真机残留旧开关把病引擎接回画面。</summary>
    public static bool Certified { get; set; } = false;

    /// <summary>云测判档强制（排除法单点轮专用，2026-12-07）：非空=跳过自动判档直接用指定档位。
    /// 模拟器无 HDR 屏/高档 GPU，自动判档恒直出，单点轮靠宿主预置档指定档位逐项排除。</summary>
    public static AuraTier? TierOverride { get; set; }

    /// <summary>画质档位（2026-12-08 老板定稿令：自然/标准/影院+源质，无自定义无开关，默认标准）。
    /// 静态注入（仿 SetDisplayTarget 风格）：管线逐帧套用，Standard=映射产出原样直出，不调=零差异。</summary>
    public static AuraQualityPreset QualityPreset { get; private set; } = AuraQualityPreset.Standard;

    /// <summary>HDR 屏探测值（2026-12-20 老板令「SDR转HDR常开底座」直连口）：常开底座只认
    /// 驱动 PQ 输出支持+HDR 屏两项探测，不再经旧判档阶梯转手——判档哪环落假都不拖累底座。</summary>
    public static bool HdrScreenDetected => Current._caps.HdrScreen;

    /// <summary>档位变更通知（2026-12-08 老板令「档位旋钮必须即时生效」）：管线订阅，
    /// 切档下一帧立即换参数（源质=立即直出；加工档=立即重算），不等统计周期。</summary>
    public static event Action<AuraQualityPreset>? PresetChanged;

    /// <summary>宿主灌画质档位（设置页选档/启动回灌路径）：置位即广播，管线下一帧生效。</summary>
    public static void SetQualityPreset(AuraQualityPreset preset)
    {
        QualityPreset = preset;
        PresetChanged?.Invoke(preset);
    }

    /// <summary>源码率（Mbps，⑲按源码率自适应力度，2026-12-08 老板令 21 项）：宿主灌入薄转发口，
    /// 逻辑本体在 AuraQualityPresets（纯逻辑文件，全测可达；引擎文件只在安卓目标编译）。</summary>
    public static float SourceBitrateMbps => AuraQualityPresets.SourceBitrateMbps;

    /// <summary>宿主灌源码率（Mbps，⑲）：转发纯逻辑口，非正值忽略。</summary>
    public static void SetSourceBitrateMbps(float mbps) => AuraQualityPresets.SetSourceBitrateMbps(mbps);

    /// <summary>宿主灌设备屏幕亮度（0–1，2026-12-09 老板令「自适应屏幕亮度」）：转发纯逻辑口，
    /// 低亮度下引擎自动收敛对比、增强曝光纠偏保暗部观感；负值忽略，0=未灌入不联动。</summary>
    public static void SetScreenBrightness(float brightness) => AuraQualityPresets.SetScreenBrightness(brightness);

    /// <summary>源色彩传输特征（⑬真 HDR 通路，2026-12-08 老板令「拉到最高 设备上自适应」）：
    /// MediaFormat.ColorTransfer 原值（6=PQ/ST2084、7=HLG、1=SDR sRGB、0=未知），内核解码回调灌入，
    /// 管线逐帧消费判 HDR 输出面；直出态也记账（接线在 Enabled 判前）。</summary>
    private static int _sourceColorTransfer;
    public static int SourceColorTransfer => System.Threading.Volatile.Read(ref _sourceColorTransfer);
    public static void SetSourceColorTransfer(int transfer) => System.Threading.Volatile.Write(ref _sourceColorTransfer, transfer);

    /// <summary>源色彩空间标记（⑭色彩空间标记核对，2026-12-08 老板令 21 项）：MediaFormat.ColorStandard 原值
    /// （1=BT709、6=BT2020），内核帧元数据回调灌入，管线核对与传输特征标记的配对一致性（一次性落账）。</summary>
    private static int _sourceColorSpace;
    public static int SourceColorSpace => System.Threading.Volatile.Read(ref _sourceColorSpace);
    public static void SetSourceColorSpace(int colorSpace) => System.Threading.Volatile.Write(ref _sourceColorSpace, colorSpace);

    /// <summary>播放缓冲存货（毫秒，⑱缓冲水位联动，2026-12-08 老板令 21 项）：内核缓冲快照灌入，
    /// 留作水位联动判据（超分插帧链已删）；0=无读数（不判低水位，防误降）。</summary>
    private static long _bufferLevelMs;
    public static long BufferLevelMs => System.Threading.Volatile.Read(ref _bufferLevelMs);
    public static void SetBufferLevelMs(long ms) => System.Threading.Volatile.Write(ref _bufferLevelMs, ms);

    /// <summary>当前档位（诊断页读数用）。</summary>
    public AuraTier Tier => _tier;

    /// <summary>设备屏幕真实分辨率（系统实读，无人为上限；加工输出目标与画质读数取数口，
    /// 老板 2026-12-04 六条拍板令「加工目标跟设备屏幕真实分辨率走，8K 也照追」）。</summary>
    public static int DisplayW { get; private set; } = 1280;
    public static int DisplayH { get; private set; } = 720;

    /// <summary>设备屏幕真实刷新率（系统实读支持档最大值，无人为上限，165Hz 也照追；
    /// 画质读数取数口，同令）。</summary>
    public static float DisplayRefresh { get; private set; } = 60f;

    /// <summary>屏幕目标已由宿主首装账灌入（DeviceCaps 首装读一次落盘口径，老板 2026-12-04 令
    /// 「首装读设备能力的边可以直接用，没必要每次去读」）：true=ProbeDisplay 直读兜底不再重复跑。</summary>
    public static bool DisplayProbed { get; private set; }

    /// <summary>宿主灌屏幕目标（首装账优先路径）：端壳从 DeviceCaps 取长短边+刷新率灌入，
    /// 引擎不再读设备；灌入即视为已探测。</summary>
    public static void SetDisplayTarget(int width, int height, float refresh)
    {
        if (width > 0 && height > 0)
        {
            DisplayW = width; DisplayH = height;
            AuraVideoPipeline.StageOutW = width; AuraVideoPipeline.StageOutH = height;
            SetSrCap(width, height);
        }
        if (refresh > 0) DisplayRefresh = refresh;
        DisplayProbed = true;
    }

    /// <summary>加工输出封顶（老板 2026-12-08 03:5x 令「分辨率 8K 封顶」+「全部设备自适应」）：
    /// 封顶盒=8K（7680x4320），输出保持源宽高比等比放大，钳在封顶盒内；
    /// 帧率跟设备最大刷新率走（DisplayRefresh 自适应 pacing），无人为上限。</summary>
    public static int SrCapW { get; private set; }
    public static int SrCapH { get; private set; }

    /// <summary>8K 封顶盒常量（老板 2026-12-08 令）：分辨率上限不随屏幕走，统一 7680x4320。</summary>
    public const int Cap8KW = 7680;
    public const int Cap8KH = 4320;

    private static void SetSrCap(int width, int height)
    {
        // 8K 封顶（老板令）：不再用「屏+0.5K」口径，统一 8K 盒；width/height 参数保留兼容旧调用签名
        _ = width; _ = height;
        SrCapW = Cap8KW;
        SrCapH = Cap8KH;
    }

    /// <summary>探测与判档（启动时一次，主线程；运行中不反复探测）。</summary>
    public void Initialize(Activity activity)
    {
        _caps = AuraDeviceProbe.Probe(activity);
        _tier = TierOverride ?? AuraTierPolicy.Decide(_caps);
        ProbeDisplay(activity);
        // 加工站判档（分树 2026-12-05）：判档随站实现走（版本侧宿主装配时经站 Initialize 完成），
        // 共享底层不摸站内部——不装配版本此处零引用零分支。
        // 日志瘦身令 2026-12-06：判档/屏幕实读属启动正常进展，不落账（实读失败保底仍落账）
    }

    /// <summary>屏幕实读（兜底路径，老板 2026-12-04 令「首装账直接用，没必要每次去读」）：
    /// 宿主已灌首装账（DisplayProbed=true）即跳过；未灌才直读——分辨率取窗口真实度量
    /// （API30+ CurrentWindowMetrics，兜底 Display.GetRealMetrics），刷新率取当前值直读；任何异常保底值不外溢。
    /// 读数落 AuraVideoPipeline.StageOutW/H（加工输出目标）。</summary>
    private static void ProbeDisplay(Activity activity)
    {
        if (DisplayProbed) return; // 首装账已灌，不重复读设备
        try
        {
            int w = 0, h = 0;
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                var metrics = activity.WindowManager?.CurrentWindowMetrics;
                if (metrics is { } wm) { w = wm.Bounds.Width(); h = wm.Bounds.Height(); }
            }
            else
            {
                var dm = new Android.Util.DisplayMetrics();
                activity.WindowManager?.DefaultDisplay?.GetRealMetrics(dm);
                if (dm.WidthPixels > 0) { w = dm.WidthPixels; h = dm.HeightPixels; }
            }
            if (w > 0) { DisplayW = w; DisplayH = h; SetSrCap(DisplayW, DisplayH); }
            float maxRefresh = 0f;
            var disp = activity.WindowManager?.DefaultDisplay;
            if (disp is { } d) maxRefresh = d.RefreshRate; // 兜底=当前刷新率（主路径走宿主首装账直灌）
            if (maxRefresh > 0) DisplayRefresh = maxRefresh;
            // 输出目标=屏幕真实分辨率（无人为上限，8K 屏也照追）
            AuraVideoPipeline.StageOutW = DisplayW;
            AuraVideoPipeline.StageOutH = DisplayH;
        }
        catch (Exception ex)
        {
            AuraLog.Info($"[Aura] 屏幕实读失败保底 1280x720@60：{ex.Message}");
        }
    }

    /// <summary>视频挂点工厂（宿主接给内核 VideoSinkFactory）。关闭/直出档/创建失败 → null=直出。</summary>
    private AuraVideoPipeline? _currentPipeline; // 当前挂点（源尺寸账转发口）

    /// <summary>首帧上屏账（12-05 音画同出令）：任一挂点首次成功上屏后置真，音频闸门据此放行；
    /// 新挂点创建时重置（换台/重连=音画重新同出）。宿主经查询委托读（内核不依赖引擎，依赖倒置）。</summary>
    public static bool FirstFrameOnScreen;

    /// <summary>管线首次成功上屏回写（幂等，渲染线程串行调用）。</summary>
    internal static void NoteFirstFrameOnScreen() => System.Threading.Volatile.Write(ref FirstFrameOnScreen, true);

    /// <summary>最近一次视频真实宽高（内核 VideoSizeChanged 账；管线创建时灌入，换源即更新）。</summary>
    public static int LastVideoW { get; private set; }
    public static int LastVideoH { get; private set; }

    /// <summary>灌源视频尺寸（宿主从内核 VideoSizeChanged 转接；老板 2026-12-04 令「源是多少就以多少输入」）：
    /// 记账 + 转发当前挂点（挂点未建时先记账，创建时灌入）。CPU 回退机按 StageInputCap 等比压档（丙令）。</summary>
    public void SetVideoSize(int width, int height)
    {
        if (width < 1 || height < 1) return;
        LastVideoW = width;
        LastVideoH = height;
        (width, height) = ApplyStageInputCap(width, height);
        _currentPipeline?.SetStageSourceSize(width, height);
    }

    /// <summary>加工输入档封顶（丙令数据账）：null=不封顶（GPU 机）；CPU 回退机=(640,360)。宿主装载内核后按 is_gpu 置。</summary>
    public static (int W, int H)? StageInputCap { get; private set; }

    /// <summary>按封顶档等比压输入尺寸（丙令）：GPU 机不设限（源是多少就以多少输入）。</summary>
    private static (int, int) ApplyStageInputCap(int width, int height)
    {
        if (StageInputCap is { } cap && (width > cap.W || height > cap.H))
        {
            double scale = Math.Min((double)cap.W / width, (double)cap.H / height);
            width = Math.Max(1, (int)(width * scale));
            height = Math.Max(1, (int)(height * scale));
        }
        return (width, height);
    }

    /// <summary>置加工输入档封顶（丙令）：置账后按最近源尺寸重推当前挂点（已建挂点也立即生效）。</summary>
    public void SetStageInputCap(int w, int h)
    {
        StageInputCap = (w, h);
        AuraLog.Info($"[Aura] 加工输入档封顶 {w}x{h}（CPU 回退机，丙令）");
        if (LastVideoW > 0 && LastVideoH > 0)
            SetVideoSize(LastVideoW, LastVideoH); // 重推：已建挂点按封顶档重建
    }

    public IAuraVideoSink? CreateVideoSink(Surface target)
    {
        if (!HdrEnabled || !AuraTierPolicy.IsEnhancing(_tier)) return null;
        try
        {
            // 首帧账重置（12-05 音画同出令）：新挂点=新会话，音频闸门重新等首帧上屏
            System.Threading.Volatile.Write(ref FirstFrameOnScreen, false);
            var pipeline = new AuraVideoPipeline(target, _tier, FrameStage);
            _currentPipeline = pipeline;
            if (LastVideoW > 0 && LastVideoH > 0)
            {
                // 会话中途建挂点也带上源尺寸账；直灌同样过封顶档（丙令：CPU 回退机不绕道）
                (var w, var h) = ApplyStageInputCap(LastVideoW, LastVideoH);
                pipeline.SetStageSourceSize(w, h);
            }
            return pipeline;
        }
        catch (Exception ex)
        {
            AuraLog.Info($"[Aura] 视频挂点创建失败降级直出：{ex.Message}");
            return null;
        }
    }
}
