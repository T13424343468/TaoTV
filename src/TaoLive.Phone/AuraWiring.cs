using Android.Content;
using TaoAura.Video;
using TaoLive.Kernel.Android;

namespace TaoLive.Phone;

/// <summary>
/// 精简版引擎装配（老板 2026-12-07 令「以最新常规版来做」+「NPU 等应该都不要，不要留一点多余的东西」）：
/// TaoAura.Video 音画质引擎接回手机版播放链路的壳层侧装配点。管线次序=取流标配→解码→音画质引擎收尾→上屏。
/// 精简口径：零 AI、零 NPU、零 QNN、零 ncnn、零降噪——包内只有杜比/HDR 音画质映射（GPU 着色器，纯引擎），
/// 无帧加工站（FrameStage 恒空=逐帧判空直出，零开销）。
/// 引擎关（默认）=现状零差异：不建挂点、不判档、零开销。引擎/任何异常只跳过，帧照常走完管线，播放永不被挡。
/// </summary>
public static class AuraWiring
{
    /// <summary>偏好键：音画质增强开关（默认开；老板 2026-12-03 令「所有开关都默认开」）。</summary>
    public const string PrefKey = "aura_enabled";

    /// <summary>偏好键：画质档位（2026-12-08 老板定稿令：三档 自然/标准/影院，默认标准，无开关无自定义）。</summary>
    public const string PresetPrefKey = "aura_quality_preset";

    /// <summary>引擎是否启用（壳层偏好读数；引擎上岗证 Certified 未过时读数不生效）。</summary>
    public static bool Enabled { get; private set; }

    /// <summary>启动装配（OnCreate 服务图建立后调用一次）：读偏好、初始化引擎总控、
    /// 注入视频挂点工厂。引擎初始化任何异常只落日志，不挡启动——播放稳定性红线。</summary>
    public static void Attach(Context context, ISharedPreferences prefs)
    {
        try
        {
            // 帧率匹配（线二，方案 v4）：手机端默认开——解码输出实际帧间隔统计→滞回→对屏要档
            //（API 30+），治帧节奏 2-2-3 交替的显示不匀；电视端不置位（TCL 档位实测后再定）
            ExoPlayerKernel.FrameRateMatchEnabled = true;
            // 装载证据接线：引擎 [Aura] 日志出口落诊断日志（CrashNet.Record 同缓存层台账出口口径），
            // 诊断页日志页签直接可查判档结果。
            AuraLog.Sink ??= message =>
            {
                Android.Util.Log.Info("TaoLiveAura", message);
                CrashNet.Record(message);
            };
            // 屏幕目标首装账直灌（老板 2026-12-04 令「首装读设备能力的边直接用」）：
            // DeviceCaps 首装采一次落盘，这里取长短边+刷新率灌引擎（按当前方向取对应边），
            // 引擎不再读设备；首装账未装载才走引擎兜底直读（ProbeDisplay）
            DeviceCaps.EnsureLoaded(context);
            if (DeviceCaps.Loaded && DeviceCaps.ScreenShortSide > 0 && DeviceCaps.ScreenLongSide > 0)
            {
                bool landscape = context.Resources?.Configuration?.Orientation == Android.Content.Res.Orientation.Landscape;
                int dw = landscape ? DeviceCaps.ScreenLongSide : DeviceCaps.ScreenShortSide;
                int dh = landscape ? DeviceCaps.ScreenShortSide : DeviceCaps.ScreenLongSide;
                AuraVideoEngine.SetDisplayTarget(dw, dh, DeviceCaps.RefreshRate);
            }
            // 默认开 + 上岗证门放行（老板 2026-12-03 令「所有开关都默认开」）
            AuraVideoEngine.Certified = true;
            Enabled = prefs.GetBoolean(PrefKey, true);
            // 引擎总闸启动同步：HdrEnabled 只在 SetEnabled 切换路径置位，冷启动装配路径漏置
            // → 引擎直出、映射永无产出（管线不建）。读开关后立即同步引擎总闸，与 SetEnabled 口径一致。
            AuraVideoEngine.Current.HdrEnabled = Enabled;
            // 云测排除法单点轮（老板令 2026-12-07）：预置档 aura_force_tier 强制判档，
            // 模拟器无 HDR 屏/高档 GPU 也能单开杜比映射逐项排除；预置档不在=自动判档，产品路径零影响。
            var forcedTier = prefs.GetString("aura_force_tier", null);
            if (Enum.TryParse<AuraTier>(forcedTier, out var forced) && forced != AuraTier.DirectOut)
                AuraVideoEngine.TierOverride = forced;
            // 显示峰值亮度覆盖（短板补齐批六刀 2026-12-07）：aura_peak_nits 偏好（真机定标口）>0 即灌引擎，
            // 映射展开与软滚降按真机峰值缩放；未定标=0，用标准值（HLG 1000 / PQ 4000）
            var peakNits = prefs.GetFloat("aura_peak_nits", 0f);
            if (peakNits > 0) AuraDisplayProfile.PeakNitsOverride = peakNits;
            // 画质档位回灌（2026-12-08 老板定稿令）：启动读偏好灌引擎，默认标准；不选=零差异
            AuraVideoEngine.SetQualityPreset(LoadPreset(prefs));
            // 能力表全量上诊断页（老板 2026-12-04 令「写完了就要用上，不要漏」）
            TaoLive.Session.SessionTrace.Sink?.Invoke(
                $"[Aura] 能力账：SoC={DeviceCaps.SoC} GPU={DeviceCaps.GpuRenderer} 核={DeviceCaps.Cores} " +
                $"内存={DeviceCaps.RamTotalMb}MB 硬解avc={DeviceCaps.HwAvc} hevc={DeviceCaps.HwHevc} av1={DeviceCaps.HwAv1} " +
                $"刷新={DeviceCaps.RefreshRate} 网络={DeviceCaps.NetworkType} 加工线程={DeviceCaps.FxThreads}");
            // 内核日志双通道接线（2026-12-05 17:0x 埋点令）：内核原走 logcat，会话日志流看不见。
            // 接在开关判前：直出态（引擎关）内核挂面/闸门沿同样要进日志流，时间线才串得起来。
            ExoPlayerKernel.TraceSink = msg => TaoLive.Session.SessionTrace.Emit(msg);
            // ⑬源色彩传输接线（2026-12-08 老板令「拉到最高 设备上自适应」）：帧元数据回调灌引擎，
            // 管线据此判 BT2020_PQ 输出面与 PQ 解码；接在开关判前——直出态也记账
            ExoPlayerKernel.SourceColorTransferSink = v => AuraVideoEngine.SetSourceColorTransfer(v);
            // ⑭色彩空间标记接线（2026-12-08 老板令 21 项）：标记灌引擎供管线核对配对一致性
            ExoPlayerKernel.SourceColorSpaceSink = v => AuraVideoEngine.SetSourceColorSpace(v);
            // ⑱缓冲水位接线（2026-12-08 老板令 21 项）：缓冲存货灌引擎作水位读数
            ExoPlayerKernel.BufferLevelSink = v => AuraVideoEngine.SetBufferLevelMs(v);
            // 马赛克第一刀接线（2026-12-08 老板令）：内核轨码率灌引擎作码率读数（超分插帧链已删，出口保留作通用挂账口）；
            // 未探得灌 0 清旧账。接在开关判前：直出态也记账
            ExoPlayerKernel.SourceBitrateSink = v => AuraVideoEngine.SetSourceBitrateMbps(v / 1_000_000f);
            // 屏幕亮度自适应接线（2026-12-09 老板令「设备最低亮度画面观感也必须保证，应该自适应屏幕亮度」）：
            // 启动读当前亮度灌引擎，系统亮度变化沿（观察者）与手势调亮沿同步跟；
            // 接在开关判前：直出态也记账
            WireScreenBrightness(context);
            if (!Enabled) return;
            if (context is Android.App.Activity activity)
                AuraVideoEngine.Current.Initialize(activity);
            WireSinkFactory();
            // 音画同出闸门接线（老板 2026-12-05 15:0x 令）：内核闸门放行查询接引擎首帧上屏账——
            // 画面首帧上屏前音频出静音，上屏即同出；引擎关（直出）时查询返回真不扣音。
            // 源质=全关（2026-12-13 老板令）：闸门随档位判，源质档启动=摘除。
            SyncAudioGate();
            TaoLive.Session.SessionTrace.Sink?.Invoke(TaoLive.Session.SessionTrace.DetailTag + "[Aura] 引擎装配完成（精简版：纯杜比/HDR 映射，零 AI 零 NPU）"); // 2026-12-12 日志瘦身令：一次性装配确认，详级
        }
        catch (System.Exception ex)
        {
            Enabled = false;
            WireSinkFactory(); // 装配失败回直出
            TaoLive.Session.SessionTrace.Sink?.Invoke($"[Aura] 引擎装配失败回直出：{ex.Message}");
        }
    }

    /// <summary>屏幕亮度接线（2026-12-09 老板令「自适应屏幕亮度」）：启动读当前亮度灌引擎 +
    /// 注册系统亮度观察者跟变化沿；手势调亮沿由 TouchUi.SetBrightness 调 NotifyScreenBrightness 跟账。
    /// 观察者异常只落日志不挡装配（自适应降级为启动值）。</summary>
    private static void WireScreenBrightness(Context context)
    {
        NotifyScreenBrightness(ReadScreenBrightness(context));
        try
        {
            var resolver = context.ApplicationContext?.ContentResolver ?? context.ContentResolver;
            var brightnessUri = Android.Provider.Settings.System.GetUriFor(Android.Provider.Settings.System.ScreenBrightness);
            if (resolver != null && brightnessUri != null)
            {
                resolver.RegisterContentObserver(
                    brightnessUri,
                    true,
                    new ScreenBrightnessObserver(() =>
                        NotifyScreenBrightness(ReadScreenBrightness(context))));
            }
        }
        catch (System.Exception ex)
        {
            TaoLive.Session.SessionTrace.Sink?.Invoke($"[Aura] 亮度观察者装配失败（自适应降级为启动值）：{ex.Message}");
        }
    }

    /// <summary>读当前实际亮度（TouchUi 同构口径）：窗口覆写→系统亮度→兜底 0.5；只读不改。</summary>
    public static float ReadScreenBrightness(Context context)
    {
        try
        {
            if (context is Android.App.Activity activity &&
                activity.Window?.Attributes is { } attr && attr.ScreenBrightness >= 0f)
                return Math.Clamp(attr.ScreenBrightness, 0.05f, 1f);
            int v = Android.Provider.Settings.System.GetInt(
                context.ContentResolver!, Android.Provider.Settings.System.ScreenBrightness, 128);
            return Math.Clamp(v / 255f, 0.05f, 1f);
        }
        catch
        {
            return 0.5f;
        }
    }

    /// <summary>亮度沿灌引擎（手势与系统观察者共用）：钳 0.05–1 后灌，引擎侧低亮度自适应即时生效。</summary>
    public static void NotifyScreenBrightness(float brightness)
        => AuraVideoEngine.SetScreenBrightness(Math.Clamp(brightness, 0.05f, 1f));

    /// <summary>系统亮度观察者：变化沿回调宿主重读灌引擎（auto-brightness 与设置页改动都走这条沿）。</summary>
    private sealed class ScreenBrightnessObserver(Action onChange) : Android.Database.ContentObserver(null)
    {
        public override void OnChange(bool selfChange) => onChange();
    }

    /// <summary>
    /// 视频挂点工厂注入（内核只认接口不认引擎实现，依赖倒置）：引擎开=解码输出经引擎管线
    /// （音画质引擎收尾→上屏）；关=工厂置空=直出（现状口径）。挂点创建失败由内核降级直出。
    /// </summary>
    private static void WireSinkFactory()
    {
        // 源质档=全关引擎（老板 2026-12-13 令）：工厂置空=不建挂点，帧走历史直出原路，零 GL 加工。
        // 判据读引擎现值（Attach 启动灌 + SetQualityPreset 切换沿同步），与总开关同一条路。
        bool engineActive = Enabled && AuraVideoEngine.QualityPreset != AuraQualityPreset.Source;
        ExoPlayerKernel.VideoSinkFactory = engineActive
            ? target => AuraVideoEngine.Current.CreateVideoSink(target) is { } sink
                ? new AuraSinkAdapter(sink)
                : null
            : null;
    }

    /// <summary>音画同出闸门查询同步（引擎在班=挂首帧账；关=摘除，否则音频白扣）。
    /// 引擎在班判据与 WireSinkFactory 同口径：总开关开 且 档位非源质。</summary>
    private static void SyncAudioGate()
    {
        bool engineActive = Enabled && AuraVideoEngine.QualityPreset != AuraQualityPreset.Source;
        ExoPlayerKernel.AudioGateQuery = engineActive
            ? (Func<bool>?)(() => AuraVideoEngine.FirstFrameOnScreen)
            : null;
    }

    /// <summary>开关切换（设置页调）：持久化 + 引擎开关同步；异常只落日志。</summary>
    public static void SetEnabled(ISharedPreferences prefs, bool value)
    {
        try
        {
            prefs.Edit()?.PutBoolean(PrefKey, value)?.Apply();
            // 未认证时开关只存偏好不生效（上岗证口径，防真机残留旧开关把病引擎接回画面）
            Enabled = value && AuraVideoEngine.Certified;
            AuraVideoEngine.Current.HdrEnabled = Enabled;
            // 音画同出闸门查询随引擎开关同步（引擎关=无首帧账，查询必须摘除，否则音频白扣）
            SyncAudioGate();
            WireSinkFactory();
        }
        catch (System.Exception ex)
        {
            TaoLive.Session.SessionTrace.Sink?.Invoke($"[Aura] 开关切换异常：{ex.Message}");
        }
    }

    /// <summary>画质档位切换（设置页调，2026-12-08 老板定稿令）：持久化 + 引擎即时同步；异常只落日志。</summary>
    public static void SetQualityPreset(ISharedPreferences prefs, AuraQualityPreset preset)
    {
        try
        {
            prefs.Edit()?.PutString(PresetPrefKey, preset.ToString())?.Apply();
            bool wasActive = Enabled && AuraVideoEngine.QualityPreset != AuraQualityPreset.Source;
            AuraVideoEngine.SetQualityPreset(preset);
            // 源质档=全关引擎（老板 2026-12-13 令）：工厂与音画闸门随档位同步；在班内核按切换方向摘/挂——
            // 切到源质=立即摘挂点回直出（当前画面生效）；切离源质=直出态按新工厂重挂引擎。
            WireSinkFactory();
            SyncAudioGate();
            bool nowActive = Enabled && preset != AuraQualityPreset.Source;
            if (nowActive && !wasActive)
                ExoPlayerKernel.ForEachLiveKernel(k => k.ReattachVideoSink());
            else if (!nowActive && wasActive)
                ExoPlayerKernel.ForEachLiveKernel(k => k.DetachVideoSink());
        }
        catch (System.Exception ex)
        {
            TaoLive.Session.SessionTrace.Sink?.Invoke($"[Aura] 画质档位切换异常：{ex.Message}");
        }
    }

    /// <summary>读档位偏好（默认标准；脏值回标准，不外溢）。</summary>
    public static AuraQualityPreset LoadPreset(ISharedPreferences prefs)
        => System.Enum.TryParse<AuraQualityPreset>(prefs.GetString(PresetPrefKey, null), out var p)
            ? p : AuraQualityPreset.Standard;
}

/// <summary>引擎挂点适配器：IAuraVideoSink → IEngineVideoSink（内核只认接口不认引擎实现，依赖倒置）。</summary>
internal sealed class AuraSinkAdapter(IAuraVideoSink sink) : IEngineVideoSink
{
    public Android.Views.Surface InputSurface => sink.InputSurface;
    public void SetOutputSurface(Android.Views.Surface? target) => sink.SetOutputSurface(target);
    public bool IsFailed => sink.IsFailed;
    public long HeartbeatAgeMs => sink.HeartbeatAgeMs;

    public bool StageBusy => sink.StageBusy;
    public bool BypassActive => sink.BypassActive;
    public Action<global::Android.Views.Surface?>? BypassSwitch
    {
        get => sink.BypassSwitch;
        set => sink.BypassSwitch = value;
    } // 2138 班甲：忙≠死，内核探针据此放宽心跳判据

    public event Action? FrameArrived
    {
        add => sink.FrameArrived += value;
        remove => sink.FrameArrived -= value;
    }
    public event Action? FirstFrameOut
    {
        add => sink.FirstFrameOut += value;
        remove => sink.FirstFrameOut -= value;
    }
    public void Dispose() => sink.Dispose();
}
