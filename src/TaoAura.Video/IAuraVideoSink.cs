using Android.Views;

namespace TaoAura.Video;

/// <summary>
/// TaoAura 视频挂点（方案 02 图1 第四层）：内核解码出帧 → 挂点收帧 → GPU 着色器处理 → 输出面。
/// 内核只认接口不认引擎实现（依赖倒置：引擎包实现本口，壳层工厂注入）。
/// 挂点创建失败由内核降级直出（解码器直接配输出面），播放永不被引擎挡住。
/// </summary>
public interface IAuraVideoSink : IDisposable
{
    /// <summary>解码器应配置到的输入面（引擎自建中间面；内核把它当输出面配给解码器）。</summary>
    Surface InputSurface { get; }

    /// <summary>热态换面：输出目标面变化（挂真面/摘面）。null=暂停输出（保留最后帧，不崩不抛）。</summary>
    void SetOutputSurface(Surface? target);

    /// <summary>渲染线程是否已失活（B15）：内核据此摘引擎回直出，不再向死引擎出帧。</summary>
    bool IsFailed { get; }

    /// <summary>渲染线程心跳年龄毫秒（R1）：线程挂起（未抛异常）即持续增长，内核探针判据扩为 IsFailed||心跳超时。</summary>
    long HeartbeatAgeMs { get; }

    /// <summary>AI 推理在班旗（2138 班甲）：真=渲染线程正跑 AI 推理（整帧直进单帧可达秒级~数十秒），
    /// 属「忙」非「死」——内核探针据此放宽心跳判据，防慢帧被误判挂起摘引擎回直出（AI 标永不出现）。</summary>
    bool StageBusy { get; }

    /// <summary>帧到达沿（2026-12-09 真机病根修复）：解码器每出一帧即触发（SurfaceTexture 帧回调线程）——
    /// 引擎在班时 Media3 帧元数据回调失明（真机实锤），内核帧记账（帧判/帧活账）改吃本沿，防每秒误判停帧重连。</summary>
    event Action? FrameArrived;

    /// <summary>首帧出画沿（同批修复）：引擎渲染线程真出画第一帧即触发——内核据此进出画账、
    /// 壳层撤「正在连接」遮罩；引擎路径 Media3 OnRenderedFirstFrame 同样失明，改吃本沿。</summary>
    event Action? FirstFrameOut;


    /// <summary>HDR 直通旁路在班旗（2026-12-20 老板令「快点改出包」拍板）：真=解码器已被旁路直配输出面
    /// （PQ 扩展两口全缺，GL 直出 BT2020_PQ 无正规口），内核同面复挂时据此保持解码器在输出面不拽回。</summary>
    bool BypassActive { get; }

    /// <summary>HDR 直通旁路切换委托（旁路开=解码器直配输出面；关=回引擎中间面）。内核创建挂点时接线。</summary>
    Action<Surface?>? BypassSwitch { get; set; }

}
