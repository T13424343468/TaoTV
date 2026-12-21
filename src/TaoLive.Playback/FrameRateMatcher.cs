namespace TaoLive.Playback;

/// <summary>
/// 帧率匹配（线二，方案 v4）：解码输出实际帧间隔统计（不信容器标称）→ 防抖滞回 →
/// Surface.SetFrameRate 对屏要档（API 30+）。治「帧都在但显示节奏 2-2-3 交替」的帧节奏不匀
/// （judder），与插帧无关（插帧链已删）。手机端默认开、电视端按屏幕实测再定（端壳置位）。
/// 纯逻辑零平台依赖（对屏动作经回调注入），全测可达。
/// </summary>
public sealed class FrameRateMatcher
{
    // —— 旋钮（方案 v4 线二口径）——
    /// <summary>统计窗帧数：窗满才算档（48 帧 @25fps≈2 秒样本）。</summary>
    public const int WindowFrames = 48;
    /// <summary>有效帧间隔界（微秒）：1ms–500ms 之外=毛刺/停帧，不入窗。</summary>
    public const long MinIntervalUs = 1_000;
    public const long MaxIntervalUs = 500_000;
    /// <summary>滞回：候选档持续满此时长才切（数秒级，防瞬时波动误切）。</summary>
    public const float ChangePersistSeconds = 5f;
    /// <summary>切档间隔下限（秒）：两次切档最小间距，防反复横跳。</summary>
    public const float MinSwitchIntervalSeconds = 30f;
    /// <summary>同档容差（相对）：候选与现档差小于此=同档，不切。</summary>
    public const float RelTolerance = 0.04f;
    /// <summary>对屏要档下限（Hz）：算出档位低于此不对屏、不降档。2026-12-21 老板实机实锤——
    /// 对屏要 25Hz 把屏锁到 25Hz 低刷=源质档频闪病根；25 帧内容让屏留在 50/60 每帧两拍，
    /// 节奏不变不闪；24 帧片源同样不吃 25/24 低刷档。已对过 ≥50 的档保留不降。</summary>
    public const float MinApplyRateHz = 50f;

    private readonly Func<long> _nowMs;
    private readonly Action<float> _applyRate;

    private long _lastPtsUs;
    private bool _hasLastPts;
    private readonly long[] _intervals = new long[WindowFrames];
    private int _intervalCount;
    private int _intervalHead;

    private float _appliedRate;                 // 已对屏档（0=未对过）
    private float _candidateRate;               // 滞回候选档
    private long _candidateSinceMs = -1;        // 候选档起始时刻
    private long _lastSwitchMs = long.MinValue; // 上次切档时刻（间隔下限账）

    public FrameRateMatcher(Func<long> nowMs, Action<float> applyRate)
    {
        _nowMs = nowMs;
        _applyRate = applyRate;
    }

    /// <summary>已对屏档（诊断读数；0=未对过）。</summary>
    public float AppliedRate => _appliedRate;

    /// <summary>实测内容帧率（读数口径 2026-12-21 老板令「显示=真实源帧率×整数倍数」取数口）：
    /// 窗满评估沿更新（≈2 秒一拍），不受对屏下限/滞回影响——掉帧时实测值下降，读数上现形；0=未探得。</summary>
    public float LastMeasuredRate { get; private set; }

    /// <summary>源标称基准（读数倍数锁定取数口，2026-12-21 老板令：屏60、源25、只解出23→显示23×2=46）：
    /// 实测沿只升不降——掉帧只降实测不降基准，倍数不随掉帧重算，显示=实测×锁定倍数直接现形；
    /// 换源 ResetProbe 清账重立（同源真帧率不变，只升不降无漂移）。</summary>
    public float BaselineRate { get; private set; }

    /// <summary>最近一次对屏要档的窗内构成诊断（仅切档沿更新；空串=尚无）：
    /// 窗内同戳对（0 间隔）条数、有效间隔最小/最大（us）、算出档位。</summary>
    public string LastEvalDebug { get; private set; } = string.Empty;

    /// <summary>逐帧喂解码输出 PTS（微秒）：帧间隔入窗，窗满算档走滞回。</summary>
    public void OnFramePts(long ptsUs)
    {
        if (_hasLastPts)
        {
            var interval = ptsUs - _lastPtsUs;
            // 跨度口径（2026-12-21 老板拍板「全部一起修完」）：同戳对帧照常计数入窗，帧数÷有效跨度；
            // 旧中位口径把隔行 50 帧源的 0/40ms 交替当毛刺滤成中位 40ms 算出 25 对屏要 25Hz=半频病根。
            // 2026-12-21 老板实机复测 vc42 无效后放宽判据：真机解码器输出的同戳对帧带亚毫秒抖动
            // （0<间隔<1ms），旧判据把这类间隔整条丢弃（不计帧不计跨度），窗内只剩 ~40ms 间隔仍算 25。
            // 现口径：[0,1ms) 同戳对帧（含亚毫秒抖动）计帧不计跨度（窗内记 0）；[1ms,500ms] 有效间隔照旧；
            // PTS 回退（负值）、>500ms 停帧仍不入窗。
            if (interval >= 0 && interval <= MaxIntervalUs)
            {
                _intervals[_intervalHead] = interval < MinIntervalUs ? 0 : interval;
                _intervalHead = (_intervalHead + 1) % WindowFrames;
                if (_intervalCount < WindowFrames) _intervalCount++;
                if (_intervalCount == WindowFrames) Evaluate(RateOfSpan());
            }
        }
        _lastPtsUs = ptsUs;
        _hasLastPts = true;
    }

    /// <summary>换源/停机清探测账（保留已对屏档：新源档位不同由滞回重新判定）。</summary>
    public void ResetProbe()
    {
        _hasLastPts = false;
        _intervalCount = 0;
        _intervalHead = 0;
        _candidateRate = 0f;
        _candidateSinceMs = -1;
        BaselineRate = 0f;   // 换源重立基准：新源真帧率不同，旧基准不残留
    }

    /// <summary>挂面沿重放：新 Surface 不继承旧面档位，已对屏档立即重放（幂等）。</summary>
    public void Reapply() { if (_appliedRate > 0f) _applyRate(_appliedRate); }

    /// <summary>滞回判定（方案 v4 线二口径）：候选与现档差超容差才立候选账；候选持续满
    /// ChangePersistSeconds 且距上次切档满 MinSwitchIntervalSeconds 才真切。</summary>
    private void Evaluate(double rate)
    {
        if (rate <= 0 || double.IsNaN(rate) || double.IsInfinity(rate)) return;
        LastMeasuredRate = (float)rate; // 实测内容帧率（读数取数口）：评估沿即更新，不受对屏下限/滞回影响
        if (rate > BaselineRate) BaselineRate = (float)rate;   // 源标称基准只升不降（掉帧不降基准，倍数锁定不重算）
        // 对屏要档下限（2026-12-21 老板实机实锤）：低于 50Hz 的档不对屏不降档——
        // 对屏要 25Hz 把屏锁到 25Hz 低刷=频闪病根；候选账清掉，已对屏档保留。
        if (rate < MinApplyRateHz)
        {
            _candidateRate = 0f;
            _candidateSinceMs = -1;
            return;
        }
        var now = _nowMs();
        if (_appliedRate > 0f && Math.Abs(rate - _appliedRate) / _appliedRate < RelTolerance)
        {
            _candidateRate = 0f;   // 与现档同档：候选账清
            _candidateSinceMs = -1;
            return;
        }
        if (_candidateRate <= 0f || Math.Abs(rate - _candidateRate) / Math.Max(_candidateRate, 1f) >= RelTolerance)
        {
            _candidateRate = (float)rate;   // 新候选档：账重立
            _candidateSinceMs = now;
            return;
        }
        if (now - _candidateSinceMs < (long)(ChangePersistSeconds * 1000)) return;   // 候选未满滞回时长
        if (_lastSwitchMs != long.MinValue && now - _lastSwitchMs < (long)(MinSwitchIntervalSeconds * 1000)) return;   // 距上次切档未满下限（首切无冷却账）
        _appliedRate = (float)rate;
        _lastSwitchMs = now;
        _candidateRate = 0f;
        _candidateSinceMs = -1;
        LastEvalDebug = BuildEvalDebug(rate);   // 仅切档沿构建（回调零分配纪律：平时路径不分配）
        _applyRate(_appliedRate);
    }

    /// <summary>跨度口径档位：窗内帧数 ÷ 有效间隔跨度（秒）。同戳对帧计帧不加跨度；
    /// 整窗同戳（跨度=0）不评估沿用旧账。</summary>
    private double RateOfSpan()
    {
        long spanUs = 0;
        for (int i = 0; i < WindowFrames; i++) spanUs += _intervals[i];
        if (spanUs <= 0) return 0;
        return _intervalCount / (spanUs / 1_000_000.0);
    }

    /// <summary>对屏选档（纯逻辑，2026-12-21 老板拍板「根据屏幕实际刷新率选档」）：
    /// 内容帧率 R + 屏支持刷新率集合 → 选中档。
    /// ①屏支持且为 R 整倍数（|rate/R−round|<1%）的档里选最小且 ≥50（25→50、50→50、60→60、30→60）；
    /// ②无整倍数档：选「节奏最匀」的——|rate/R−round| 最小，平手取更高档（24 帧源在 120Hz 屏选 120；
    /// 在 60Hz 屏 60/24=2.5 不匀，与 120 里更匀者胜）；
    /// ③屏能力拿不到（空集合）：退化为 R 最小整倍数且 ≥50（vc44 原口径）。
    /// 返回值仍可能低于下限（屏只支持低档且无更匀者）——调用方据此跳过对屏，不硬要低刷档。</summary>
    public static float PickScreenRate(float contentRate, IEnumerable<float>? supportedRates)
    {
        if (contentRate <= 0f) return 0f;
        if (supportedRates is null) goto Fallback;
        float? bestMultiple = null;
        float bestEven = 0f; double bestDev = double.MaxValue; bool hasEven = false;
        foreach (var r in supportedRates)
        {
            if (r <= 0f) continue;
            double ratio = r / contentRate;
            double dev = Math.Abs(ratio - Math.Round(ratio));
            if (dev < 0.01 && r >= MinApplyRateHz && (bestMultiple is null || r < bestMultiple.Value))
                bestMultiple = r;
            if (!hasEven || dev < bestDev || (dev == bestDev && r > bestEven))
            {
                bestDev = dev; bestEven = r; hasEven = true;
            }
        }
        if (bestMultiple.HasValue) return bestMultiple.Value;
        if (hasEven) return bestEven;
        Fallback:
        var mult = Math.Max(1, (int)Math.Ceiling(MinApplyRateHz / contentRate));
        return contentRate * mult;
    }

    /// <summary>切档沿诊断串（仅切档时调用）：窗内同戳对条数、有效间隔最小/最大、算出档位。</summary>
    private string BuildEvalDebug(double rate)
    {
        int zeros = 0; long min = long.MaxValue, max = 0;
        for (int i = 0; i < _intervalCount; i++)
        {
            var v = _intervals[i];
            if (v == 0) { zeros++; continue; }
            if (v < min) min = v;
            if (v > max) max = v;
        }
        if (min == long.MaxValue) min = 0;
        return $"同戳对{zeros} 间隔{min}-{max}us 档{rate:0.###}";
    }
}
