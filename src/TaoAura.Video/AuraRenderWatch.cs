using System;

namespace TaoAura.Video;

/// <summary>
/// 渲染出口断账器（vc167 刀⑤抽出，纯逻辑可控制台模拟）：
/// 把「EGL 出口静默失败」与「摘面后无人复挂」两种冻结模式做成可单测的计账——
/// 断因在真机 GPU 驱动里（模拟器 SwiftShader 宽容验不出，vc166 刀②注释在案），
/// 但断了的后果与自愈触发条件在控制台即可验证：连续失败达限必置失活旗，
/// 内核看门狗摘引擎回直出，画面 5 秒内恢复。
/// </summary>
internal sealed class AuraRenderWatch
{
    /// <summary>EGL 出口连续失败达限次数：渲染循环 ≤100ms/轮，50 次≈5 秒黑屏即降级，与内核心跳失活线同尺。</summary>
    public const int FailLimit = 50;

    /// <summary>摘面期上报阈值：300 轮≈30 秒未复挂即记账（「摘了没人再挂」的冻结排查账）。</summary>
    public const int NullReportLoops = 300;

    private int _failStreak;
    private int _nullLoops;

    /// <summary>记一次出口失败。返回是否已达限（达限即应置失活旗交看门狗）。</summary>
    public bool RecordFailure()
    {
        _failStreak++;
        return _failStreak == FailLimit; // 恰达限报一次（原 >= 达限后每帧重报=刷屏，2026-12-20 TCL 实锤）
    }

    /// <summary>出口恢复（换面成功/上屏成功）：清失败账，间歇性失败不误伤。</summary>
    public void RecordSuccess() => _failStreak = 0;

    /// <summary>摘面期空转一轮。返回是否恰达上报阈值（只报一次，不刷屏）。</summary>
    public bool RecordNullLoop()
    {
        _nullLoops++;
        return _nullLoops == NullReportLoops;
    }

    /// <summary>复挂成功：清摘面账。</summary>
    public void RecordTargetRestored() => _nullLoops = 0;

    /// <summary>当前连续失败数（诊断读数）。</summary>
    public int FailStreak => _failStreak;
}
