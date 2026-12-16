// 适配层（新写，2026-12-01 加速令）：旧界面契约 → 新底层。
// IPlayer 及事件参数为界面层与内核的契约形状；实现一律转调新内核（Phone 班 KernelAdapter）。
namespace TaoLive.Foundation;

using TaoLive.Model;

/// <summary>播放内核统一契约（界面层口径）。新底层经 KernelAdapter 适配到本接口。</summary>
public interface IPlayer : IDisposable
{
    void Play(PlaybackParams params_);
    void Pause();
    void Resume();
    void Stop();
    void AttachSurface(IntPtr surfaceHandle);
    void DetachSurface();
    long BufferedMs { get; }
    long BufferedBytes => 0;
    bool BufferedMsKnown => true;

    /// <summary>开画闸是否已放行（vc160 刀②零帧守卫独立口径）：攒流闸开画或本轮起播未挂闸即 true。
    /// 默认 true：无闸概念的内核/测试替身不改变既有守卫口径。</summary>
    bool StartupGateOpened => true;

    void SeekBack(long backMs) { }
    void SeekForward(long forwardMs) { }
    event EventHandler<PlayerFirstFrameEventArgs>? OnFirstFrame;
    event EventHandler<PlayerBufferingEventArgs>? OnBufferingStart;
    event EventHandler<PlayerBufferingEventArgs>? OnBufferingEnd;
    event EventHandler<PlayerErrorEventArgs>? OnError;
    event EventHandler<PlayerFrameTickEventArgs>? OnFrameTick;
    event EventHandler<string>? OnVideoFault;
    /// <summary>视频真实宽高回调（老板 2026-12-02 令接线）：内核探得即报，端壳按真实比例适配画面。</summary>
    event EventHandler<PlayerVideoSizeEventArgs>? OnVideoSizeChanged;
}

public sealed class PlayerVideoSizeEventArgs : EventArgs
{
    public required int Width { get; init; }
    public required int Height { get; init; }
}

public sealed class PlayerFirstFrameEventArgs : EventArgs
{
    public required DateTimeOffset AtUtc { get; init; }
}

public sealed class PlayerBufferingEventArgs : EventArgs
{
    public required bool IsSeeking { get; init; }
}

public sealed class PlayerErrorEventArgs : EventArgs
{
    public required string Code { get; init; }
    public required string Message { get; init; }
}

public sealed class PlayerFrameTickEventArgs : EventArgs
{
    public required DateTimeOffset AtUtc { get; init; }
}

/// <summary>渲染出口健康分诊能力（可选能力，未实现=无此分诊通道）。</summary>
public interface IVideoSinkDiagnostics
{
    event EventHandler<string>? VideoSinkUnhealthy;
    void DetachVideoSink();

    /// <summary>引擎挂点是否在班（老板 2026-12-04 拍板「必须过 AI 出」口径：诊断读数+壳层守卫让路判据）。</summary>
    bool IsEngineAttached { get; }

    /// <summary>AI 推理在班读数（真=渲染线程正跑推理，忙非死——壳层零帧守卫据此让路不递进）。</summary>
    bool EngineStageBusy { get; }

    /// <summary>最近一次摘引擎原因（诊断读数；null=从未摘过）。</summary>
    string? LastEngineDetachReason { get; }
}

/// <summary>起播水位档位（界面层传给内核的闸门口径）。</summary>
public static class BufferInventory
{
    public enum Mode { Normal, SilentRefetch, FastStart }

    public const long MB = 1024L * 1024;
    public const int TargetMs = 7000;
    public const int FillWindowMs = 30_000;
    public const int SilentRefetchOpenMs = TargetMs;
    public static Mode Default => Mode.SilentRefetch;
    public static int MaxWatermarkSeconds(long totalMemBytes) => 12;
    public static int FirstFrameOpenMs(Mode mode) => mode switch
    {
        Mode.SilentRefetch => SilentRefetchOpenMs,
        Mode.FastStart => 1500,
        _ => 4000,
    };
    public static int StartCachingMs(Mode mode, int ladderMs) => FirstFrameOpenMs(mode);
    public static int FillWindowCachingMs(int ladderMs) => FillWindowMs;
}

public enum BufferAction { Keep, Fill, Drain }

/// <summary>缓冲策略（界面层读水位档位用）。</summary>
public static class BufferPolicy
{
    /// <summary>安全水位上限（秒）：走 AdvancedTuning.PrefetchWindowSec 旋钮（总纲「旋钮写活不写死」；
    /// totalMemBytes 参数保留兼容既有调用口径，不再参与分档）。</summary>
    public static int MaxWatermarkSeconds(long totalMemBytes) => AdvancedTuning.PrefetchWindowSec;

    public static BufferAction Observe(double bufferedSeconds, bool networkSteady, long totalMemBytes)
        => bufferedSeconds < 4 ? BufferAction.Fill : BufferAction.Keep;
}

/// <summary>进阶调参（界面层设置页旋钮落点；出厂值即口径）。</summary>
public static class AdvancedTuning
{
    public const int FailGateUnlimitedSentinel = 0; // 断流重试次数「不限制」档哨兵：0=永不判死（老板 12-04 令：加 30/不限制两档，默认不限制）
    public const int DefaultFailGate = FailGateUnlimitedSentinel; // 断流重试次数出厂改「不限制」（老板 12-04 令；原 6 对齐空态提示口径，提示分母随哨兵改 ∞）
    public const long DefaultReprobeMs = 30_000;
    public const int DefaultListCacheSec = 300;
    public const long DefaultRetryBaseMs = 120_000; // 出厂 120 秒：与端壳旋钮默认档（adv_retry_base_sec=120）同源
    public const long DefaultRetryMaxMs = 60_000;
    public const int DefaultPrefetchWindowSec = 12;
    // 出厂默认固化（老板 2026-12-03 令「设置页当前选中值固化为出厂默认，所有端统一」）：
    // 灵敏度 0 / 防快切 10 次/分 / 起播 7s / 播放中 60s / 上限不限制；断流不限制（老板 12-04 令：加 30/不限制两档且默认不限制）、探活 60、预热 120 维持原档（起播 7s：老板 12-04 令加 7 秒档并设为默认）
    public const int DefaultLiveLagSec = 0;
    public const int DefaultFailoverCapPerMin = 10;
    // 缓冲三档（上限档含「不限制」哨兵 0，下发走 SetBufferConfigAsync）
    public const long DefaultStartWatermarkMs = 7_000; // 老板 12-04 令：起播出画加 7 秒档并设为默认选中
    public const long DefaultOngoingWatermarkMs = 60_000;
    public const long DefaultMaxBufferMs = MaxBufferUnlimitedSentinelMs;
    // 统一发令处饥饿提升阈值（老板 2026-12-02 拍板「60s/120s 同意且要加旋钮」；
    // 2026-12-06 道序调整令对调：预取道 60 秒、探活道 120 秒；
    // 2026-12-16 旋钮重排令：出厂默认固化真机当前值——探活 300 秒、预热 60 秒）
    public const int DefaultStarveProbeSec = 300;
    public const int DefaultStarvePreheatSec = 60;
    /// <summary>缓冲上限「不限制」档哨兵：0=不设上限（内核转 int.MaxValue + 内存软顶兜底）。</summary>
    public const long MaxBufferUnlimitedSentinelMs = 0;
    // 状态循环两判据（老板 2026-12-11 令「状态＋循环判定」+「有旋钮的必须用旋钮值，而不是写死」；
    // 12-11 追令「首帧定胜负」：装载推进线数值判据整个摘除，界面与代码不再有此机制）：
    // 进阶调优页可调（老板 12-02 令「没接线的全部接线」），毫秒存档、界面按秒展示（对齐缓冲三档口径）
    public const int DefaultStateLoopTickMs = 250;          // 状态循环拍间隔（2026-12-16 旋钮重排令：出厂固化真机当前值 250ms）
    public const long DefaultDrawnNoFrameHealMs = 2_000;    // 出画后无帧自愈线（2026-12-16 旋钮重排令：出厂固化真机当前值 2 秒；装载期判假活观察窗同吃此线）

    public static int SelfHealFailGate { get; private set; } = DefaultFailGate;
    public static long SelfHealReprobeMs { get; private set; } = DefaultReprobeMs;
    public static int ListCacheSec { get; private set; } = DefaultListCacheSec;
    public static long RetryBaseMs { get; private set; } = DefaultRetryBaseMs;
    public static long RetryMaxMs { get; private set; } = DefaultRetryMaxMs;
    public static int FailoverCapPerMin { get; private set; } = DefaultFailoverCapPerMin;
    public static int PrefetchWindowSec { get; private set; } = DefaultPrefetchWindowSec;
    public static int LiveLagSec { get; private set; } = DefaultLiveLagSec;
    public static long StartWatermarkMs { get; private set; } = DefaultStartWatermarkMs;
    public static long OngoingWatermarkMs { get; private set; } = DefaultOngoingWatermarkMs;
    public static long MaxBufferMs { get; private set; } = DefaultMaxBufferMs;
    public static int StarveProbeSec { get; private set; } = DefaultStarveProbeSec;
    public static int StarvePreheatSec { get; private set; } = DefaultStarvePreheatSec;
    public static int StateLoopTickMs { get; private set; } = DefaultStateLoopTickMs;
    public static long DrawnNoFrameHealMs { get; private set; } = DefaultDrawnNoFrameHealMs;

    // 刀开关（vc160 刀②④ / vc160 刀④；默认开，诊断时可关回原口径）
    private static volatile bool _knifeZeroFrameGuard = true;
    private static volatile bool _knifeFrameJudge = true;
    public static bool KnifeZeroFrameGuard { get => _knifeZeroFrameGuard; set => _knifeZeroFrameGuard = value; }
    public static bool KnifeFrameJudge { get => _knifeFrameJudge; set => _knifeFrameJudge = value; }

    // 短参重载一律「未提及的旋钮保持现值」——原链路落出厂默认，改 A 旋钮悄悄重置 C/D 旋钮
    // （老板 12-03 真机排查令同类：调预防换源灵敏度/防快切闸，探活/预热插队阈值被静默回出厂）。
    public static void Apply(int failGate, long reprobeMs, int listCacheSec,
        long retryBaseMs, long retryMaxMs)
        => Apply(failGate, reprobeMs, listCacheSec, retryBaseMs, retryMaxMs, PrefetchWindowSec);
    public static void Apply(int failGate, long reprobeMs, int listCacheSec,
        long retryBaseMs, long retryMaxMs, int prefetchWindowSec)
        => Apply(failGate, reprobeMs, listCacheSec, retryBaseMs, retryMaxMs, prefetchWindowSec, LiveLagSec);
    public static void Apply(int failGate, long reprobeMs, int listCacheSec,
        long retryBaseMs, long retryMaxMs, int prefetchWindowSec, int liveLagSec)
        => Apply(failGate, reprobeMs, listCacheSec, retryBaseMs, retryMaxMs, prefetchWindowSec, liveLagSec, FailoverCapPerMin);
    public static void Apply(int failGate, long reprobeMs, int listCacheSec,
        long retryBaseMs, long retryMaxMs, int prefetchWindowSec, int liveLagSec, int failoverCapPerMin)
        => Apply(failGate, reprobeMs, listCacheSec, retryBaseMs, retryMaxMs, prefetchWindowSec, liveLagSec, failoverCapPerMin,
            StarveProbeSec, StarvePreheatSec);
    public static void Apply(int failGate, long reprobeMs, int listCacheSec,
        long retryBaseMs, long retryMaxMs, int prefetchWindowSec, int liveLagSec, int failoverCapPerMin,
        int starveProbeSec, int starvePreheatSec)
        => Apply(failGate, reprobeMs, listCacheSec, retryBaseMs, retryMaxMs, prefetchWindowSec, liveLagSec, failoverCapPerMin,
            starveProbeSec, starvePreheatSec, StateLoopTickMs, DrawnNoFrameHealMs);
    public static void Apply(int failGate, long reprobeMs, int listCacheSec,
        long retryBaseMs, long retryMaxMs, int prefetchWindowSec, int liveLagSec, int failoverCapPerMin,
        int starveProbeSec, int starvePreheatSec, int stateLoopTickMs, long drawnNoFrameHealMs)
    {
        SelfHealFailGate = failGate; SelfHealReprobeMs = reprobeMs; ListCacheSec = listCacheSec;
        RetryBaseMs = retryBaseMs; RetryMaxMs = retryMaxMs;
        PrefetchWindowSec = prefetchWindowSec; LiveLagSec = liveLagSec;
        FailoverCapPerMin = failoverCapPerMin;
        StarveProbeSec = starveProbeSec; StarvePreheatSec = starvePreheatSec;
        StateLoopTickMs = stateLoopTickMs; DrawnNoFrameHealMs = drawnNoFrameHealMs;
    }
    /// <summary>缓冲三档落值（端壳旋钮与启动读档共用）：顺序钳制 起播 ≤ 播放中 ≤ 上限——
    /// Media3 LoadControl 口径要求 min ≤ max 单调，乱序档位在此归位，端壳不必各自防。
    /// 上限「不限制」档=哨兵 0，不参与钳制（0 会被钳成 ongoing，哨兵语义即毁）。</summary>
    public static void ApplyBuffer(long startMs, long ongoingMs, long maxMs)
    {
        if (ongoingMs < startMs) ongoingMs = startMs;
        if (maxMs != MaxBufferUnlimitedSentinelMs && maxMs < ongoingMs) maxMs = ongoingMs;
        StartWatermarkMs = startMs; OngoingWatermarkMs = ongoingMs; MaxBufferMs = maxMs;
    }
    public static void ResetToDefaults()
    {
        Apply(DefaultFailGate, DefaultReprobeMs, DefaultListCacheSec, DefaultRetryBaseMs, DefaultRetryMaxMs,
            DefaultPrefetchWindowSec, DefaultLiveLagSec, DefaultFailoverCapPerMin,
            DefaultStarveProbeSec, DefaultStarvePreheatSec,
            DefaultStateLoopTickMs, DefaultDrawnNoFrameHealMs); // 状态循环两判据随还原回出厂
        ApplyBuffer(DefaultStartWatermarkMs, DefaultOngoingWatermarkMs, DefaultMaxBufferMs); // 缓冲三档随还原回出厂
    }
}

/// <summary>备援源登记表（界面层读兜底源；新底层暂空表，订阅源并入走 L3）。</summary>
public static class FallbackSourceRegistry
{
    public sealed record FallbackEntry(string Name, string Url, string Referer = "", string UserAgent = "", bool ObservationRank = false);
    private static readonly Dictionary<string, List<FallbackEntry>> _entries = new(StringComparer.OrdinalIgnoreCase);
    public static bool ContainsUrl(string url) => _entries.Values.Any(l => l.Any(e => e.Url == url));
    public static bool Has(string channelName) => _entries.ContainsKey(channelName);
    public static IReadOnlyList<FallbackEntry> GetAll(string channelName)
        => _entries.TryGetValue(channelName, out var l) ? l : [];
    public static void Register(string channelName, FallbackEntry entry)
    {
        if (!_entries.TryGetValue(channelName, out var l)) _entries[channelName] = l = new List<FallbackEntry>();
        l.Add(entry);
    }
}

/// <summary>订阅源档案（界面层订阅并入与刷新；落盘口径不变，合并走 L3 供给侧）。</summary>
public class SubscriptionSourceStore
{
    public sealed record SubEntry(string Name, string Url, string Ua = "", long ProbedUtcMs = 0, bool Alive = false);

    public static SubscriptionSourceStore Shared { get; } = new();
    public static Action<string>? Reporter { get; set; }
    public DateTime? LastRefreshedAt { get; private set; }

    private Dictionary<string, List<SubEntry>> _byChannel = new(StringComparer.OrdinalIgnoreCase);
    private string _dir = "";

    public void Load(string dir)
    {
        _dir = dir;
        try
        {
            var path = Path.Combine(dir, "subscription_sources.json");
            if (!File.Exists(path)) return;
            var json = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, List<SubEntry>>>(File.ReadAllText(path));
            if (json is not null) _byChannel = json;
        }
        catch (Exception ex) { Reporter?.Invoke($"[订阅档案] 载入失败：{ex.Message}"); }
    }
    public bool Has(string channelName) => _byChannel.ContainsKey(channelName);
    public IReadOnlyList<SubEntry> GetAll(string channelName)
        => _byChannel.TryGetValue(channelName, out var l) ? l : [];
    public bool ContainsUrl(string url) => _byChannel.Values.Any(l => l.Any(e => e.Url == url));
    public List<(string Name, string Url)> ParseM3U(string text)
    {
        var result = new List<(string, string)>();
        string? name = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("#EXTINF", StringComparison.OrdinalIgnoreCase))
            {
                int idx = line.LastIndexOf(',');
                name = idx >= 0 ? line[(idx + 1)..].Trim() : null;
            }
            else if (line.Length > 0 && !line.StartsWith("#"))
            {
                result.Add((name ?? line, line));
                name = null;
            }
        }
        return result;
    }
    public async Task<int> RefreshAsync(IEnumerable<string> knownChannelNames, string ua,
        CancellationToken ct = default, Func<bool>? abortWhenBusy = null)
    {
        if (abortWhenBusy?.Invoke() == true) return 0; // 拉源避开播放（老板令 2026-11-26）：忙即停手
        await Task.CompletedTask.ConfigureAwait(false);
        LastRefreshedAt = DateTime.UtcNow;
        return 0; // 新底层供给侧归 L3 FeedSync（订阅刷新通道），壳层刷新仅记账
    }
    public async Task<bool> ProbeAsync(string url, string ua, CancellationToken ct = default)
    {
        try
        {
            // 闸四修复（P2）：共享 HttpClient——原每次探活新建实例，socket 端口 churn 累积有耗尽风险
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrWhiteSpace(ua)) req.Headers.TryAddWithoutValidation("User-Agent", ua);
            using var res = await ProbeHttp.SendAsync(req, ct).ConfigureAwait(false);
            return res.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    /// <summary>闸四修复（P2）：探活共享客户端（4 秒超时口径不变），全进程复用不再逐次新建。</summary>
    private static readonly HttpClient ProbeHttp = new() { Timeout = TimeSpan.FromMilliseconds(4000) };
    public string NormalizeName(string name) => name.Trim();
    public Dictionary<string, string> BuildAliasMap(IEnumerable<string> knownNames) => new();
    public bool IsMainstreamNewChannel(string name) => false;
    public IReadOnlyList<(string Name, IReadOnlyList<SubEntry> Entries)> GetNewChannels(IEnumerable<string> knownNames)
    {
        var known = new HashSet<string>(knownNames.Select(NormalizeName), StringComparer.OrdinalIgnoreCase);
        return _byChannel
            .Where(kv => !known.Contains(NormalizeName(kv.Key)) && kv.Value.Count > 0)
            .Select(kv => ((string Name, IReadOnlyList<SubEntry> Entries))(kv.Key, kv.Value))
            .ToList();
    }
}

/// <summary>观看时长账本（进程级一本账；落盘口径不变，聚合入 L3 watch_stats）。
/// 秒开即用 2026-12-02 令（五项之3）：载入挪后台——LoadAsync 异步读盘，账本内部全程加锁，
/// 载入未完成时记账/快照按空账跑（画像不挡播放）；开机链取常看 TOP1 前先 await 载入完成。</summary>
public class WatchTimeLedger
{
    private readonly object _gate = new();
    private Dictionary<string, long> _totals = new();
    private readonly string _dir;
    private bool _dirty;

    public WatchTimeLedger(string dir) => _dir = dir;
    public async Task LoadAsync()
    {
        try
        {
            var path = Path.Combine(_dir, "watch_time.json");
            if (!File.Exists(path)) return;
            var json = await File.ReadAllTextAsync(path).ConfigureAwait(false);
            var data = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, long>>(json);
            if (data is null) return;
            lock (_gate) _totals = data;
        }
        catch { /* 账本坏按空账跑 */ }
    }
    public void Record(string epgKey, long deltaMs, long nowMs)
    {
        if (deltaMs <= 0) return;
        lock (_gate)
        {
            _totals[epgKey] = _totals.TryGetValue(epgKey, out var v) ? v + deltaMs : deltaMs;
            _dirty = true;
        }
    }
    public long TotalMs(string epgKey) { lock (_gate) return _totals.TryGetValue(epgKey, out var v) ? v : 0; }
    public List<(string EpgKey, long TotalMs)> Snapshot()
    {
        lock (_gate) return _totals.Select(kv => (kv.Key, kv.Value)).ToList();
    }
    public void Flush(long nowMs) { if (_dirty) FlushNow(); }
    public void FlushNow()
    {
        try
        {
            Dictionary<string, long> copy;
            lock (_gate)
            {
                if (!_dirty) return;
                copy = new Dictionary<string, long>(_totals);
                _dirty = false;
            }
            // 编码规范整改红2（2026-12-09 老板令「全部整改」）：先写 .tmp 再原子替换，防写一半断电留截断账
            var tmpPath = Path.Combine(_dir, "watch_time.json.tmp");
            File.WriteAllText(tmpPath, System.Text.Json.JsonSerializer.Serialize(copy));
            File.Move(tmpPath, Path.Combine(_dir, "watch_time.json"), overwrite: true);
        }
        catch { /* 落盘失败下轮再试 */ }
    }
}

/// <summary>换台亲和账本（优化5，老板令「预取按亲和性加权」）：进程级一本账，记 from→to 换台转移
/// 计数并落盘（switch_affinity.json）；邻台预取消费此账——常一起看的台按转移频次加权先取票，
/// 观看习惯决定预取次序。记账点=WatchArm 换台沿（真实观看转移，非空态跳转）。</summary>
public class SwitchAffinityLedger
{
    private readonly object _gate = new();
    private Dictionary<string, Dictionary<string, int>> _edges = new();  // from → (to → 次数)
    private readonly string _dir;
    private bool _dirty;

    public SwitchAffinityLedger(string dir) => _dir = dir;

    public async Task LoadAsync()
    {
        try
        {
            var path = Path.Combine(_dir, "switch_affinity.json");
            if (!File.Exists(path)) return;
            var json = await File.ReadAllTextAsync(path).ConfigureAwait(false);
            var data = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, int>>>(json);
            if (data is null) return;
            lock (_gate) _edges = data;
        }
        catch { /* 账本坏按空账跑 */ }
    }

    public void Record(string fromEpgKey, string toEpgKey)
    {
        if (string.IsNullOrEmpty(fromEpgKey) || string.IsNullOrEmpty(toEpgKey) || fromEpgKey == toEpgKey) return;
        lock (_gate)
        {
            if (!_edges.TryGetValue(fromEpgKey, out var targets))
                _edges[fromEpgKey] = targets = new Dictionary<string, int>();
            targets[toEpgKey] = targets.TryGetValue(toEpgKey, out var v) ? v + 1 : 1;
            _dirty = true;
        }
    }

    /// <summary>取某台的亲和目标快照（按转移频次降序，最多 take 条）：预取按此排序加权。</summary>
    public List<(string ToEpgKey, int Count)> SnapshotFor(string fromEpgKey, int take = 4)
    {
        lock (_gate)
        {
            if (string.IsNullOrEmpty(fromEpgKey) || !_edges.TryGetValue(fromEpgKey, out var targets)) return new();
            return targets.OrderByDescending(kv => kv.Value).Take(take)
                .Select(kv => (kv.Key, kv.Value)).ToList();
        }
    }

    public void Flush(long nowMs) { if (_dirty) FlushNow(); }
    public void FlushNow()
    {
        try
        {
            Dictionary<string, Dictionary<string, int>> copy;
            lock (_gate)
            {
                if (!_dirty) return;
                copy = new Dictionary<string, Dictionary<string, int>>(_edges);
                _dirty = false;
            }
            // 编码规范整改红2（2026-12-09 老板令「全部整改」）：先写 .tmp 再原子替换，防写一半断电留截断账
            var tmpPath = Path.Combine(_dir, "switch_affinity.json.tmp");
            File.WriteAllText(tmpPath, System.Text.Json.JsonSerializer.Serialize(copy));
            File.Move(tmpPath, Path.Combine(_dir, "switch_affinity.json"), overwrite: true);
        }
        catch { /* 落盘失败下轮再试 */ }
    }
}
