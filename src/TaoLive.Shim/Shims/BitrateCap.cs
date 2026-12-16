// 画质档位（新写，2026-12-02 接线4 落码；2026-12-06 九级台阶改版，老板定稿）：按源码率上限记账 + 智能档账本。
// 老板 2026-12-06 定稿口径：五档名不加不变（流畅/标清/高清/超清/蓝光）；台阶九级 1/2/4/8/10/12/14/16/32；
// 锚点均布=流畅1M/标清4M/高清10M/超清16M/蓝光32M；中间 2/8/12/14 是细步；
// 智能爬升水好跳台阶（锚点间跳）、吃紧走细步、坏兆头先退细步再退档；按源自适应（锚点就近落），
// 单码率源实说「本源一路」；手动档选档封顶到该档锚点，按源记账照旧。
// 老板 2026-12-16 令：顶档（蓝光）改「不限」、智能档也要不限制爬升——爬到顶档台阶即撤上限，
// 内核选源实有最高档；单码率源探得即不限。源最高码率高于 32M（4K/8K 源）从此可选到顶。
namespace TaoLive.Session;

/// <summary>画质档位表：智能=无固定上限（交智能账自适应），手动档按档钳码率（封顶到该档锚点）。</summary>
public static class BitrateCapLadder
{
    // —— 九级台阶（智能账内部爬升刻度） ——
    public static readonly long[] Steps =
        [1_000_000, 2_000_000, 4_000_000, 8_000_000, 10_000_000, 12_000_000, 14_000_000, 16_000_000, 32_000_000];

    // —— 五档锚点（档名不加不变，老板定稿）：锚点均布 ——
    public const long Fluent = 1_000_000;    // 流畅 1M
    public const long Sd = 4_000_000;        // 标清 4M
    public const long Hd = 10_000_000;       // 高清 10M
    public const long Fhd = 16_000_000;      // 超清 16M
    public const long Bluray = 32_000_000;   // 蓝光 32M

    /// <summary>手动档锚点值（界面/记账口径，五档）。</summary>
    public static readonly long[] Caps = [Fluent, Sd, Hd, Fhd, Bluray];
    /// <summary>各档锚点在九级台阶中的索引（手动档封顶落点）。</summary>
    public static readonly int[] AnchorStepIndexes = [0, 2, 4, 7, 8];
    public static readonly string[] Names = ["流畅 1M", "标清 4M", "高清 10M", "超清 16M", "蓝光 不限"];
    public const string SmartName = "智能（默认）";
    /// <summary>单码率源实说（老板定稿）：源只探得一档码率时如实说，不装多档。</summary>
    public const string SingleLaneName = "本源一路";

    /// <summary>手动档名（越界按智能兜底，不抛）。</summary>
    public static string NameOf(long? capBps)
        => capBps is { } cap && Array.FindIndex(Caps, c => c == cap) is { } i && i >= 0 ? Names[i] : SmartName;

    /// <summary>手动档锚点→九级台阶封顶索引（越界按顶档兜底，不抛）。</summary>
    public static int AnchorStepIndexOf(long? capBps)
        => capBps is { } cap && Array.FindIndex(Caps, c => c == cap) is { } i && i >= 0
            ? AnchorStepIndexes[i]
            : Steps.Length - 1;
}

/// <summary>按源画质记账（源键持久化）：手动档落 bps，智能档不落值（删键=回智能）。
/// 读写委托由端壳注入（SharedPreferences 同一份偏好），键=源 URL 的 FNV-1a 摘要（不落明文长 URL）。</summary>
public sealed class BitrateCapStore
{
    private const string Prefix = "brcap_";
    private readonly Func<string, string?> _read;
    private readonly Action<string, string?> _write;
    private readonly Dictionary<string, long?> _cache = new(StringComparer.Ordinal);

    public BitrateCapStore(Func<string, string?> read, Action<string, string?> write)
    {
        _read = read; _write = write;
    }

    public static string KeyOf(string sourceUrl)
        => Prefix + Fnv1a64(sourceUrl ?? "").ToString("x16");

    private static ulong Fnv1a64(string s)
    {
        unchecked
        {
            ulong h = 0xcbf29ce484222325UL;
            foreach (var c in s) { h ^= c; h *= 0x100000001b3UL; }
            return h;
        }
    }

    /// <summary>取源上限：null=智能（无记账或记账为智能）。</summary>
    public long? GetCap(string sourceUrl)
    {
        if (_cache.TryGetValue(sourceUrl, out var v)) return v;
        var raw = _read(KeyOf(sourceUrl));
        v = long.TryParse(raw, out var bps) && bps > 0 ? bps : null;
        _cache[sourceUrl] = v;
        return v;
    }

    /// <summary>落源上限：null=回智能（删键）。同源重复落同值幂等。</summary>
    public void SetCap(string sourceUrl, long? capBps)
    {
        _cache[sourceUrl] = capBps;
        _write(KeyOf(sourceUrl), capBps is { } c && c > 0 ? c.ToString() : null);
    }
}

/// <summary>智能档账本（接线4 智能档真智能 + 老板 2026-12-02 令「逐片爬升过智能闸」）：单源单实例，随源换新。
/// 出画取片逐片爬档：第 1 片最低档，此后每取完一片过一道智能判断闸——判据与智能档同一套
/// （水位快跌/间歇断水/抖动疑点/内核报错），近期无坏兆头才放行升一档，不放行保持当前，爬到设定档位封顶。
/// 降档沿：坏兆头立即降（智能档）；手动档只冻结爬升不降档（手动优先）。降快升慢有冷静期。</summary>
public sealed class SmartBitrate
{
    /// <summary>升档冷静期：降档后至少静默 2 分钟才准回升，回升间隔 5 分钟（降快升慢）。</summary>
    public const long SettleToRaiseMs = 120_000;
    public const long RaiseIntervalMs = 300_000;
    /// <summary>快跌判据：3 秒窗（FastDrainWindow 口径）内水位跌去 2/3 即记快跌兆头。</summary>
    public const long FastDrainWindowMs = 3_000;
    public const long FastDrainDropRatioNum = 1; // 快跌=现存 < 峰值×1/3
    public const long FastDrainDropRatioDen = 3;
    /// <summary>水位满格线（自适应步长，老板 2026-12-06 定稿「水好跳台阶」）：
    /// 水位≥30 秒（稳判线 15 秒的两倍）=水源充沛，爬升从当前位跳到上一锚点（锚点间跳）；吃紧走细步，退得稳。</summary>
    public const long WaterAbundantMs = 30_000;

    private long[] _caps = BitrateCapLadder.Steps;
    private long[]? _sourceSteps;   // 源实有台阶（源自适应，老板定稿）：内核探得的视频码率集合；null=未探得按全台阶走
    private int _index;
    private long _lastDropAtMs;
    private long _lastRaiseAtMs;
    private long _waterPeakMs;   // 快跌窗峰值水位
    private long _waterPeakAtMs;
    private bool _waterAbundant; // 水位满格（自适应步长账）：最近一拍水位≥满格线，爬升跳台阶
    private long _freezeUntilMs; // 出画稳定窗（老板 2026-12-11 令「出画必须稳」）：出画沿起冻结爬升——
                                 // 升档=画质档位跳变=硬解重配置，出画后 1 秒内连升即卡。窗内画面先稳，画质晚几秒到位

    /// <summary>爬升封顶台阶索引（手动档=该档锚点；智能档=顶档；顶档台阶=不限，老板 12-16 令）。</summary>
    public int CeilingIndex { get; private set; }

    /// <summary>出画稳定窗冻结（老板 2026-12-11 令「出画必须稳」）：首帧出画沿起窗内爬升全停——
    /// 升档致硬解重配置卡画面；窗满自解，降档兆头照判（冻结只停升不停降）。</summary>
    public void FreezeRamp(long durationMs, long nowMs) => _freezeUntilMs = nowMs + durationMs;

    /// <summary>手动档=true：坏兆头只冻结爬升不降档（手动优先，档位归老板定）。</summary>
    public bool HoldOnly { get; private set; }

    /// <summary>单码率源读数（老板定稿「单码率源实说本源一路」）：源实有台阶≤1 且探得为真。</summary>
    public bool SingleLane => _sourceSteps is { Length: <= 1 };

    public SmartBitrate(int startIndex, long nowMs)
    {
        _index = Math.Clamp(startIndex, 0, _caps.Length - 1);
        CeilingIndex = _caps.Length - 1;
        _lastDropAtMs = 0; // 起爬闸开放（老板令「第 1 片最低，第 2 片升」）：坏兆头入账后才进冷静期
        _lastRaiseAtMs = nowMs;
        _waterPeakAtMs = nowMs;
    }

    /// <summary>当前生效码率上限（老板 2026-12-16 令「顶档不限、智能档也要不限制爬升」）：
    /// 爬到顶档台阶（蓝光锚点位）=null 不限，内核选源实有最高档；单码率源探得即不限（只有一档，
    /// 压上限无意义且有踢空风险）；其余台阶按台阶值封顶。</summary>
    public long? CurrentCap
        => SingleLane ? null
         : _index >= _caps.Length - 1 ? null
         : _caps[_index];
    public int Index => _index;

    /// <summary>换源起爬（老板令「第 1 片=最低档」）：档位归零重爬，封顶/手动口径随源设定；
    /// 源实有台阶随源更新（源自适应）；冷静期账保留——刚降过档的源回台不立刻放开爬升（降档不白降）。</summary>
    public void ResetForSourceLoad(int ceilingIndex, bool holdOnly, long[]? sourceSteps = null)
    {
        _index = 0;
        CeilingIndex = Math.Clamp(ceilingIndex, 0, _caps.Length - 1);
        HoldOnly = holdOnly;
        _sourceSteps = sourceSteps is { Length: > 0 } ? sourceSteps : null;
        _waterPeakMs = 0;
    }

    /// <summary>同源换档（画质弹层）：封顶与手动口径即时生效；目标下调立即降到位，上调保持当前继续爬。</summary>
    public void Retarget(int ceilingIndex, bool holdOnly)
    {
        CeilingIndex = Math.Clamp(ceilingIndex, 0, _caps.Length - 1);
        HoldOnly = holdOnly;
        if (_index > CeilingIndex) _index = CeilingIndex;
    }

    /// <summary>锚点就近落（源自适应，老板定稿）：目标台阶码率按源实有台阶就近取——优先不超目标的
    /// 最近实有台阶，没有再取超目标侧最近；源未探得按原值走。</summary>
    private long SnapToSource(long targetBps)
    {
        if (_sourceSteps is not { Length: > 0 }) return targetBps;
        long best = _sourceSteps[0];
        long bestDiff = long.MaxValue;
        foreach (var s in _sourceSteps)
        {
            long diff = s <= targetBps ? targetBps - s : s - targetBps + (1L << 62); // 不超目标优先（同距取低）
            if (diff < bestDiff) { bestDiff = diff; best = s; }
        }
        return best;
    }

    /// <summary>逐片爬升闸（老板 2026-12-02 令「每一次爬升先过智能判断闸」；2026-12-06 九级台阶改版）：
    /// 水好跳台阶——满格水位从当前锚点间跳到上一锚点（锚点就近落）；吃紧走细步——单步爬升；
    /// 单码率源不爬（本源一路，爬了也不变画质）；封顶或冷静期未满保持当前。</summary>
    public bool OnSegmentLoaded(long nowMs)
    {
        if (SingleLane) return false;                              // 本源一路：无台阶可爬
        if (_index >= CeilingIndex) return false;                  // 已到设定档位：停升
        if (nowMs < _freezeUntilMs) return false;                  // 出画稳定窗：爬升冻结，画面先稳（老板 12-11 令）
        if (nowMs - _lastDropAtMs < SettleToRaiseMs) return false; // 智能闸：近期有坏兆头，保持当前
        if (_waterAbundant)
        {
            // 水好跳台阶：从当前位跳到上一锚点（锚点间跳，老板定稿），锚点就近落；
            // 顶档=不限（老板 12-16 令）：目标即顶档台阶时不就近落，直达不限选源最高档
            int target = CeilingIndex;
            foreach (var anchor in BitrateCapLadder.AnchorStepIndexes)
                if (anchor > _index) { target = Math.Min(anchor, CeilingIndex); break; }
            if (target >= _caps.Length - 1)
            {
                _index = _caps.Length - 1;
                _lastRaiseAtMs = nowMs;
                return true;
            }
            long snapped = SnapToSource(_caps[target]);
            int snappedIdx = Array.FindIndex(_caps, c => c == snapped);
            int next = snappedIdx > _index ? snappedIdx : Math.Min(_index + 1, CeilingIndex);
            if (next <= _index) return false;
            _index = next;
            _lastRaiseAtMs = nowMs;
            return true;
        }
        // 吃紧走细步：单步爬升
        _index = Math.Min(_index + 1, CeilingIndex);
        _lastRaiseAtMs = nowMs;
        return true;
    }

    /// <summary>水位读数喂账（守卫泵 3 秒一拍）：窗内快跌/间歇断水在此判。</summary>
    /// <returns>true=本拍判出降档且已降一档（手动档只冻结爬升，返回 false）。</returns>
    public bool OnWaterSample(long waterMs, long nowMs)
    {
        _waterAbundant = waterMs >= WaterAbundantMs; // 自适应步长账：满格=爬升加倍，吃紧=回单步
        // 间歇断水：水位见底（<1 秒）即兆头，不等快跌窗
        if (waterMs < 1_000) return Drop(nowMs);
        // 快跌：3 秒窗内水位跌去 2/3
        if (nowMs - _waterPeakAtMs > FastDrainWindowMs) { _waterPeakMs = waterMs; _waterPeakAtMs = nowMs; }
        else if (waterMs * FastDrainDropRatioDen < _waterPeakMs * FastDrainDropRatioNum && _waterPeakMs >= 4_000)
        {
            _waterPeakMs = waterMs; _waterPeakAtMs = nowMs; // 兆头记后重立峰，防同峰连发
            return Drop(nowMs);
        }
        return false;
    }

    /// <summary>抖动疑点（帧判 Stutter/帧脉 P95 超阈）——事前兆头提前降档。</summary>
    public void OnJitter(long nowMs) => Drop(nowMs);

    /// <summary>内核报错（事后兜底降档）。</summary>
    public void OnFault(long nowMs) => Drop(nowMs);

    /// <summary>稳定喂账兜底（守卫泵每拍）：取片脉冲缺失时的慢速回升沿（5 分钟一档），同样封顶过闸。</summary>
    /// <returns>true=本拍回升一档。</returns>
    public bool TickStable(long nowMs)
    {
        if (SingleLane) return false;                                       // 本源一路：无台阶可爬
        if (_index >= CeilingIndex) return false;                           // 已到设定档位
        if (nowMs < _freezeUntilMs) return false;                           // 出画稳定窗：爬升冻结（老板 12-11 令）
        if (nowMs - _lastDropAtMs < SettleToRaiseMs) return false;          // 降档后冷静期未满
        if (nowMs - _lastRaiseAtMs < RaiseIntervalMs) return false;         // 距上次回升未满间隔
        _index++;
        _lastRaiseAtMs = nowMs;
        return true;
    }

    /// <summary>坏兆头入账：智能档降一档，手动档只冻结爬升（冷静期重起算）。</summary>
    private bool Drop(long nowMs)
    {
        _lastDropAtMs = nowMs;
        if (HoldOnly || _index <= 0) return false;
        _index--;
        return true;
    }
}
