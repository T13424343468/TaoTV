namespace TaoLive.Session;

/// <summary>会话层追踪出口（层向归位 2026-12-03：原误置 Shim 程序集，会话层自身空吞异常补落账需要它）。
/// 端壳接线 Sink → CrashNet；未接线时 Emit 静默（logcat 仍可见经端壳 Record 的镜像）。
/// 2026-12-12 日志瘦身令：详级标记机制——detail=true 的落账照常异步进台账（不丢证），
/// 但诊断页崩溃页签不显示，一键复制给全量；标记即行首 DetailTag，页面过滤按它识别。</summary>
public static class SessionTrace
{
    /// <summary>详级行标记（2026-12-12 日志瘦身令）：设计内降级/兜底路径的落账前缀，
    /// 端壳台账照写、诊断页过滤、复制全量。端壳 CrashNet 与 DiagLog 过滤均引用此常量。</summary>
    public const string DetailTag = "[详]";

    public static Action<string>? Sink { get; set; }

    /// <summary>发一条追踪账。detail=true 为详级（设计内降级/兜底），照常落账但页面不显示。</summary>
    public static void Emit(string message, bool detail = false)
    { try { Sink?.Invoke(detail ? DetailTag + message : message); } catch { } }

    // 2026-12-16 八刀之八（老板令）：同因 10 秒限频——同键 10 秒内只落首条，其余静默；
    // 详级口径同 Emit（默认详级）。失败重试风暴不再刷屏，证据不丢（首条照常落台账）。
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _throttleAt = new();

    /// <summary>发一条同因限频追踪账（默认详级）：同 cause 键 10 秒内只落首条。</summary>
    public static void EmitThrottled(string cause, string message, bool detail = true)
    {
        var now = System.Environment.TickCount64;
        if (_throttleAt.TryGetValue(cause, out var last) && now - last < 10_000) return;
        _throttleAt[cause] = now;
        Emit(message, detail);
    }
}
