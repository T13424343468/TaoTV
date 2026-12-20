using Android.Views;

namespace TaoLive.Kernel.Android;

/// <summary>
/// 引擎视频挂点适配口（AI 版基线纠偏批 2026-12-03，老板令「拿历史版本去做」）：
/// 内核只认本口不认引擎实现（依赖倒置，同 TaoAura IAuraVideoSink 口径）——
/// 解码器出帧 → 挂点（引擎管线：AI 优化 → 音画质收尾）→ 输出面。
/// 实现由宿主经 <see cref="ExoPlayerKernel.VideoSinkFactory"/> 注入；未注入=直出（现状口径）。
/// 自旧仓 TaoLive.Players/EngineVideoSink.cs 一比一移植，命名空间随新内核。
/// </summary>
public interface IEngineVideoSink : IDisposable
{
    /// <summary>解码器应配置到的输入面（引擎自建中间面）。</summary>
    Surface InputSurface { get; }

    /// <summary>热态换面：输出目标面变化。null=暂停输出（保留最后帧，不崩不抛）。</summary>
    void SetOutputSurface(Surface? target);

    /// <summary>渲染线程是否已失活（B15）：内核据此摘引擎回直出，不再向死引擎出帧。</summary>
    bool IsFailed { get; }

    /// <summary>渲染线程心跳年龄毫秒（R1）：挂起（未抛异常）即持续增长，探针判据 IsFailed||心跳超时。</summary>
    long HeartbeatAgeMs { get; }

    /// <summary>AI 推理在班旗（2138 班甲）：真=渲染线程正跑 AI 推理（忙非死），探针放宽心跳判据防慢帧误摘。</summary>
    bool StageBusy { get; }


    /// <summary>HDR 直通旁路在班旗（2026-12-20 老板令拍板）：真=解码器已被旁路直配输出面，
    /// 内核同面复挂时据此保持解码器在输出面不拽回（防旁路期被复挂拽回中间面黑屏）。</summary>
    bool BypassActive { get; }

    /// <summary>HDR 直通旁路切换委托（旁路开=解码器直配输出面；关=回引擎中间面）。内核创建挂点时接线。</summary>
    Action<Surface?>? BypassSwitch { get; set; }


    /// <summary>帧到达沿（2026-12-09 病根修复）：解码器每出一帧即触发——引擎在班时 Media3 帧元数据
    /// 回调失明（真机实锤），内核帧记账改吃本沿，防每秒误判停帧重连。</summary>
    event Action? FrameArrived;

    /// <summary>首帧出画沿（同批修复）：引擎真出画第一帧即触发——内核进出画账、壳层撤遮罩改吃本沿。</summary>
    event Action? FirstFrameOut;
}
