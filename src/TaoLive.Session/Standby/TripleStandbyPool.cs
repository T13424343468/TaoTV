using TaoLive.Contracts;

namespace TaoLive.Session.Standby;

/// <summary>
/// 三备池（铁律 1/4/5）：候选族互斥选 ≤cap 路（cap 来自 IDecoderCapacity，钳 1..6）；
/// 全员竞速（全部起跑，就绪判据=攒水就绪/探活就绪，谁先就绪谁上画面——质量分只定参赛资格）；
/// 换屏目标=水最多的就绪热备；补位（死槽先同源同网静默重连（令 6），超封顶从剩余候选族互斥晋升，
/// 耗尽→上抛会话立即重装载死源（12-11 令退避摘除））；Dispose 幂等弃装全部（切台清理，方案档五.5）。
/// 双网抢水（老板 12-10 深夜口述令 3/6/7/11/12）：三备阶段最多 6 路——双网放行时同源
/// 主网/第二网各一路（源数×2），net1 用第二网绑定抓取器、票种源经第二取票口取本网卡票
/// （防盗链绑 IP 不共用）；SetSecondNetAllowed 闸沿进退（收闸弃装 net1 路，放行补装）。
/// </summary>
public sealed class TripleStandbyPool : IAsyncDisposable
{
    /// <summary>池容量下限（单路）。</summary>
    public const int MinCap = 1;
    /// <summary>池容量上限（双网抢水令 3「三备阶段最多 6 路」：2 源 4 路、3 源 6 路）。</summary>
    public const int MaxCap = 6;
    /// <summary>竞速超时封顶（方案档五.2；12-11 老板令改水位账判活后仅作极端收口——
    /// 冠军未宣布全池零增长提前判死，冠军宣布后真活一直装不上才吃满窗）：报「频道暂不可用」+后台继续攒水重试。</summary>
    public static readonly TimeSpan RaceTimeout = TimeSpan.FromSeconds(15);

    private readonly Func<SourceInfo, SegmentFetcher> _fetcherFactory;
    private readonly TimeProvider _clock;
    private readonly StandbyWaterOptions _options;
    private readonly object _lock = new();
    private readonly List<StandbyWater> _routes = [];
    private readonly List<SourceInfo> _remainingCandidates = [];
    private readonly List<string> _occupiedFamilies = [];   // 含在屏路族：三路不同服务器全靠这条约束
    private int _cap;
    private int _secondNetAllowed;   // 双网抢水令 11/12：第二网放行闸（ctor 按端壳钩子初值起算；Interlocked 口径）
    // 闸四修复（P1-5）：冠军宣布账改 int 走 Interlocked CAS——原 bool 检查+置位两步非原子，
    // 两路同时就绪可双冠军双装载。0=未宣布，1=已宣布。
    private int _winnerAnnounced;
    private bool _winnerLoadConfirmed;   // 冠军装载确认账（会话 Load+Play 成功才置位；防「宣布了没装上」全池哑火）
    private bool _disposed;

    /// <summary>竞速冠军沿（首个就绪路）：起播/切台喂内核出画。</summary>
    public event EventHandler<StandbyWater>? WinnerReady;
    /// <summary>单路死亡沿：会话/诊断读数输入（补位由池内自驱）。</summary>
    public event EventHandler<StandbyWater>? RouteDied;
    /// <summary>竞速超时沿（15 秒无路就绪）：会话报「频道暂不可用」，池后台继续攒水重试。</summary>
    public event EventHandler<EventArgs>? RaceTimedOut;
    /// <summary>补位池耗尽沿：会话重装载死源带退避（方案档五.3）。</summary>
    public event EventHandler<EventArgs>? PoolExhausted;

    public TripleStandbyPool(IReadOnlyList<SourceInfo> orderedCandidates,
        IEnumerable<string> occupiedFamilies, int cap,
        Func<SourceInfo, SegmentFetcher> fetcherFactory,
        TimeProvider? clock = null, StandbyWaterOptions? options = null)
    {
        _fetcherFactory = fetcherFactory;
        _clock = clock ?? TimeProvider.System;
        _options = options ?? new StandbyWaterOptions();
        _cap = Math.Clamp(cap, MinCap, MaxCap);
        _secondNetAllowed = _options.SecondNetAllowed is not null
            && _options.SecondNetAllowed(null) ? 1 : 0;   // 令 11/12：起播期无读数按 null 闸口径起算
        _occupiedFamilies.AddRange(occupiedFamilies);
        _remainingCandidates.AddRange(orderedCandidates);
    }

    /// <summary>在役路（诊断/读数口）。</summary>
    public IReadOnlyList<StandbyWater> Routes { get { lock (_lock) return _routes.ToList(); } }
    /// <summary>在用主机族（含在屏路）：会话选源时传入防同族。</summary>
    public IReadOnlyList<string> OccupiedFamilies { get { lock (_lock) return _occupiedFamilies.ToList(); } }
    /// <summary>当前池容量（机型降级会递减）。</summary>
    public int Cap { get { lock (_lock) return _cap; } }
    /// <summary>第二网放行闸（令 11/12 诊断读数）：true=双网路在池（源数×2），false=单网口径。</summary>
    public bool SecondNetActive => Volatile.Read(ref _secondNetAllowed) != 0;

    /// <summary>起跑：族互斥选 ≤cap 路全部起跑（铁律 5 全员竞速，没有主源优先级）。
    /// 双网抢水令 1/3：双网放行时同源主网/第二网各一路（源数×2，cap 内），每源按源数分摊容量；
    /// net1 票种源须第二取票口在位（令 7 防盗链绑 IP，票不共用主网卡票）。
    /// 起跑即返回不等探活/攒水完成（直连探活最长吃满请求超时，不能堵住换台串行闸）；
    /// 就绪沿经 Ready 事件上抛，起跑失败交死亡账与竞速超时兜底。</summary>
    public Task StartAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        List<SourceInfo> picked;
        lock (_lock)
        {
            // 令 3「多源=源数×2」：双网放行时每源占两路（net0+net1），容量按源数分摊
            var netCount = SecondNetActive ? 2 : 1;
            var sourceCap = Math.Max(1, _cap / netCount);
            picked = SourceHostFamily.PickDistinct(_remainingCandidates, s => SourceHostFamily.Of(s.Url),
                _occupiedFamilies, sourceCap).ToList();
            foreach (var p in picked) _remainingCandidates.Remove(p);
        }
        foreach (var source in picked)
        {
            if (!StartRoute(source, 0, ct)) break;   // net0 主网路：必起
            // 令 6/7：net1 第二网路——放行且（直连源或第二取票口在位，票种源防盗链绑 IP 不共用主网卡票）
            if (SecondNetActive && IsNet1Eligible(source) && !StartRoute(source, 1, ct)) break;
        }
        _ = WatchRaceTimeoutAsync();
        return Task.CompletedTask;
    }

    /// <summary>net1 路资格（令 7 防盗链绑 IP）：直连源直接起；票种源须第二取票口在位。</summary>
    private bool IsNet1Eligible(SourceInfo source)
        => string.IsNullOrWhiteSpace(source.TicketKind)
           || source.TicketKind.Equals("direct", StringComparison.OrdinalIgnoreCase)
           || _options.SecondNetTicketResolver is not null;

    /// <summary>起单路（建路入池即异步起跑；池已弃装返回 false 断循环）。</summary>
    private bool StartRoute(SourceInfo source, int networkIndex, CancellationToken ct)
    {
        var route = CreateRoute(source, networkIndex);
        bool disposed;
        lock (_lock)
        {
            disposed = _disposed;
            if (!disposed) _routes.Add(route);
        }
        if (disposed)
        {
            _ = route.DisposeAsync().AsTask();
            return false;
        }
        _ = Task.Run(async () =>
        {
            try { await route.StartAsync(ct).ConfigureAwait(false); }
            catch { /* 起跑失败交死亡账/竞速超时兜底 */ }
        }, CancellationToken.None);
        return true;
    }

    /// <summary>竞速冠军：首个就绪路（就绪即可喂内核出画，判据对齐「首帧时间」）。</summary>
    public StandbyWater? RaceWinner
    {
        get { lock (_lock) return _routes.FirstOrDefault(r => r.IsReady); }
    }

    /// <summary>换屏目标：水最多的就绪热备（铁律「换屏目标=水最多的就绪热备」）；
    /// excludeSourceId=排除在屏路（在屏路自身水满也不算换屏目标，防换回刚错之源）。</summary>
    public StandbyWater? BestReadyStandby(long? excludeSourceId = null)
    {
        lock (_lock)
            return _routes.Where(r => r.IsReady && r.Source.SourceId != excludeSourceId)
                          .OrderByDescending(r => r.WaterMs).FirstOrDefault();
    }

    /// <summary>运行时降级（方案档五.4）：解码实例创建失败自动再降一级——池容量减一并弃装水位最少的路；
    /// excludeSourceId=排除在屏路（在屏路正出画必保，只弃热备）。</summary>
    public void Degrade(long? excludeSourceId = null)
    {
        lock (_lock)
        {
            if (_disposed || _cap <= MinCap) return;
            _cap--;
            while (_routes.Count > _cap)
            {
                var victim = _routes.Where(r => r.Source.SourceId != excludeSourceId)
                                    .OrderBy(r => r.WaterMs).FirstOrDefault()
                                    ?? _routes.OrderBy(r => r.WaterMs).First();
                victim.Ready -= OnRouteReady;
                victim.Died -= OnRouteDied;
                _routes.Remove(victim);
                _occupiedFamilies.Remove(SourceHostFamily.Of(victim.Source.Url));
                _ = victim.DisposeAsync().AsTask();
            }
        }
    }

    /// <summary>旧源转热备（铁律 9）：换屏后旧在屏源还活着→建攒水路收编入池继续攒水（可能恢复）。
    /// 已在池或超容按幂等不动；确认死了走 RouteDied→补位口径。</summary>
    public void AdoptStandby(SourceInfo source)
    {
        lock (_lock)
        {
            if (_disposed) return;
            if (_routes.Any(r => r.Source.SourceId == source.SourceId)) return;   // 幂等：已在池
            // 查重与入池同锁（全量审核 2026-12-10）：原查重在锁内、入池在另一锁段，并发收编同源
            // 可各建一条攒水路双双入池白占槽；合并后同源并发收编只放一条。
            var route = CreateRoute(source);
            _routes.Add(route);
            _ = Task.Run(async () =>
            {
                try { await route.StartAsync(CancellationToken.None).ConfigureAwait(false); }
                catch { /* 起跑失败交死亡账走补位 */ }
            });
        }
    }

    private StandbyWater CreateRoute(SourceInfo source, int networkIndex = 0)
    {
        // 双网抢水令 6「双网各自独立重连」：net1 路用第二网绑定抓取器（同源同网各连各的）；
        // net0 与单网口径走既有工厂不变。
        var fetcher = networkIndex == 1 && _options.SecondNetFetcherFactory is not null
            ? _options.SecondNetFetcherFactory(source)
            : _fetcherFactory(source);
        var route = new StandbyWater(source, fetcher, _clock, _options, networkIndex);
        route.Ready += OnRouteReady;
        route.Died += OnRouteDied;
        return route;
    }

    private void OnRouteReady(object? sender, StandbyWater route)
    {
        // 连死账清零（首死重连令 12-12）：路就绪=真缓过来，之后再死算新一轮首死
        lock (DeadStreakByUrl) DeadStreakByUrl[route.Source.Url] = 0;
        // 闸四修复（P1-5）：检查+置位合并为一次 CAS，双路同时就绪只放一条宣布冠军
        if (Interlocked.CompareExchange(ref _winnerAnnounced, 1, 0) != 0) return;
        try { WinnerReady?.Invoke(this, route); }
        catch
        {
            // 通知失败等同冠军没装上：退账放行后续就绪路（防宣布账置死全池哑火）
            Volatile.Write(ref _winnerAnnounced, 0);
        }
    }

    /// <summary>冠军装载确认（会话 Load+Play 成功后调用）：竞速超时看护据此判「已出画」。</summary>
    public void ConfirmWinnerLoaded() => Volatile.Write(ref _winnerLoadConfirmed, true);

    /// <summary>冠军装载失败（会话装载沿异常时调用）：退冠军账并让已在池的就绪路重新竞选；
    /// 无就绪路则等后续就绪沿（OnRouteReady 放行）或竞速超时兜底。</summary>
    public void NotifyWinnerLoadFailed()
    {
        Volatile.Write(ref _winnerAnnounced, 0);
        var retry = RaceWinner;
        if (retry is not null)
        {
            if (Interlocked.CompareExchange(ref _winnerAnnounced, 1, 0) != 0) return;
            try { WinnerReady?.Invoke(this, retry); } catch { Volatile.Write(ref _winnerAnnounced, 0); }
        }
    }

    private void OnRouteDied(object? sender, StandbyWater route)
    {
        try { RouteDied?.Invoke(this, route); } catch { /* 通知失败不拖垮补位 */ }
        PromoteReplacement(route);
    }

    // ============ 死源处置（2026-12-12 令改「首死重连、连死冷却」） ============
    // 首次判死：立即同源同网静默重连——瞬时抖动不罚 5 分钟白等；重连后再死（连死）才入 5 分钟
    // 冷却（进程级，跨池重建存活）：期内同源同网静默重连不回池——防双源台另一源死时两条路撞墙
    // 空转；期满轻量探针试活（3 秒封顶），活才回池，探死重记冷却。连死账挂路就绪沿清零
    // （Ready=真缓过来，之后再死算新一轮首死）。晋升其他候选不受冷却管；主路会话重装载口径不动。
    private static readonly TimeSpan DeadCooldown = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);
    private static readonly Dictionary<string, long> DeadCooldownUntilMs = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, int> DeadStreakByUrl = new(StringComparer.Ordinal); // 连死账（进程级）

    /// <summary>冷却期满回池任务：期满探活，活才重建死源路（池已弃装/容量满则放弃）。</summary>
    private async Task CooldownRebuildAsync(StandbyWater deadRoute)
    {
        var url = deadRoute.Source.Url;
        while (true)
        {
            long until;
            lock (DeadCooldownUntilMs) until = DeadCooldownUntilMs.TryGetValue(url, out var u) ? u : 0;
            var remainMs = until - _clock.GetTimestampMs();
            if (remainMs <= 0) break;
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(remainMs, 1_000))).ConfigureAwait(false);
            lock (_lock) if (_disposed) return;
        }
        bool alive;
        try
        {
            using var probeCt = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
            probeCt.CancelAfter(ProbeTimeout);
            await StandbyHttpFetcher.Fetch(new Uri(url), StandbyWater.ParseHeaders(deadRoute.Source.Headers), probeCt.Token)
                .ConfigureAwait(false);
            alive = true;
        }
        catch { alive = false; }
        if (!alive)
        {
            lock (DeadCooldownUntilMs)
                DeadCooldownUntilMs[url] = _clock.GetTimestampMs() + (long)DeadCooldown.TotalMilliseconds;
            return;
        }
        await RebuildDeadRouteAsync(deadRoute).ConfigureAwait(false);
    }

    /// <summary>首死立即重连（同源同网）：池未弃装且有余位才回，满位交晋升补槽。</summary>
    private async Task RebuildDeadRouteAsync(StandbyWater deadRoute)
    {
        lock (_lock)
        {
            if (_disposed || _routes.Count >= _cap) return;   // 池已弃装或容量满：不回池
        }
        await StartReplacementAsync(deadRoute.Source, deadRoute.NetworkIndex).ConfigureAwait(false);
    }

    /// <summary>补位（铁律 9＋双网抢水令 5/6/7）：死槽处置按「首死重连、连死冷却」口径（令 6
    /// 「哪张网断了重连哪张」；首死立即同源同网重连顶槽不烧候选，连死入 5 分钟冷却并晋升新候选
    /// 补槽）——死路即时除账弃装；族释放改判「无存活同族路才释放」（双网同源两路不误放族，防外族
    /// 源挤进同族，首死重连沿族账不动）；晋升路保持死路网序（net1 候选须直连源或第二取票口在位，
    /// 令 7 防盗链绑 IP）；耗尽→上抛（会话重装载死源带退避）。</summary>
    private void PromoteReplacement(StandbyWater deadRoute)
    {
        lock (_lock)
        {
            if (_disposed) return;
            _routes.Remove(deadRoute);                                            // 死路除账
        }
        _ = deadRoute.DisposeAsync().AsTask();   // 死路弃装（幂等，事件已发不再重复）

        // 死源处置（2026-12-12 令「首死重连、连死冷却」）：首死立即同源同网静默重连顶槽——槽位由
        // 重连路自己补上，不烧新候选；连死才入 5 分钟冷却（期满探针试活，活才回池）并晋升新候选补槽。
        // 主路会话重装载口径不动。
        int deadStreak;
        lock (DeadStreakByUrl)
        {
            DeadStreakByUrl.TryGetValue(deadRoute.Source.Url, out deadStreak);
            DeadStreakByUrl[deadRoute.Source.Url] = deadStreak + 1;
        }
        if (deadStreak == 0)
        {
            _ = Task.Run(() => RebuildDeadRouteAsync(deadRoute));   // 首死：立即重连，不罚白等
            return;
        }
        lock (DeadCooldownUntilMs)
            DeadCooldownUntilMs[deadRoute.Source.Url] = _clock.GetTimestampMs() + (long)DeadCooldown.TotalMilliseconds;
        _ = Task.Run(() => CooldownRebuildAsync(deadRoute));    // 连死：入冷却，期满探活回池

        SourceInfo? promoted;
        lock (_lock)
        {
            // 族释放改判（令 6 双网同源两路）：同族还有存活路（另一网同源路）不释放族
            var family = SourceHostFamily.Of(deadRoute.Source.Url);
            if (!_routes.Any(r => SourceHostFamily.Of(r.Source.Url) == family))
                _occupiedFamilies.Remove(family);
            // 令 7：net1 晋升候选过滤——第二网无取票口的票种源不起路（防盗链绑 IP）
            promoted = SourceHostFamily.PickDistinct(
                    deadRoute.NetworkIndex == 0
                        ? _remainingCandidates
                        : _remainingCandidates.Where(IsNet1Eligible),
                    s => SourceHostFamily.Of(s.Url), _occupiedFamilies, 1)
                .FirstOrDefault();
            if (promoted is not null) _remainingCandidates.Remove(promoted);
        }
        if (promoted is null)
        {
            try { PoolExhausted?.Invoke(this, EventArgs.Empty); } catch { /* 通知失败不拖垮收口 */ }
            return;
        }
        _ = Task.Run(() => StartReplacementAsync(promoted, deadRoute.NetworkIndex));   // 晋升路保持死路网序
    }

    /// <summary>补位路起跑（静默重连与晋升共用）：建路入池即异步起跑，起跑失败交死亡账走再补位。</summary>
    private async Task StartReplacementAsync(SourceInfo source, int networkIndex)
    {
        var route = CreateRoute(source, networkIndex);
        bool disposed;
        lock (_lock)
        {
            disposed = _disposed;
            if (!disposed) _routes.Add(route);
        }
        if (disposed)
        {
            await route.DisposeAsync().ConfigureAwait(false);
            return;
        }
        try { await route.StartAsync(CancellationToken.None).ConfigureAwait(false); }
        catch { /* 起跑失败交死亡账走再补位 */ }
    }

    /// <summary>第二网闸沿（双网抢水令 11「蜂窝总闸」/令 12「电视端双网常驻」）：收闸弃装全部
    /// net1 路（连接路照收，令 4；同源 net0 不动）；放行为在池各源补 net1 路（≤cap、幂等，
    /// 票种源须第二取票口在位）。幂等：同值重复调不动。</summary>
    public void SetSecondNetAllowed(bool allowed)
    {
        List<StandbyWater> retired = [];
        lock (_lock)
        {
            if (_disposed || _secondNetAllowed == (allowed ? 1 : 0)) return;   // 幂等
            _secondNetAllowed = allowed ? 1 : 0;
            if (!allowed)
            {
                // 收闸：弃装全部 net1 路（连接照收；族不释放——同源 net0 还在池）
                foreach (var route in _routes.Where(r => r.NetworkIndex == 1).ToList())
                {
                    route.Ready -= OnRouteReady;
                    route.Died -= OnRouteDied;
                    _routes.Remove(route);
                    retired.Add(route);
                }
            }
        }
        foreach (var route in retired)
            _ = route.DisposeAsync().AsTask();
        if (!allowed) return;
        // 放行：为在池各源补 net1 路（≤cap、幂等；闸外起跑不堵调用方）
        List<SourceInfo> present;
        lock (_lock) present = _routes.Select(r => r.Source).DistinctBy(s => s.SourceId).ToList();
        foreach (var source in present)
        {
            lock (_lock)
            {
                if (_disposed || _routes.Count >= _cap) return;   // 满容停补
                if (_routes.Any(r => r.Source.SourceId == source.SourceId && r.NetworkIndex == 1)) continue;   // 幂等：已在
                if (!IsNet1Eligible(source)) continue;   // 令 7：票种源无第二取票口不起路
                var route = CreateRoute(source, 1);
                _routes.Add(route);
                _ = Task.Run(async () =>
                {
                    try { await route.StartAsync(CancellationToken.None).ConfigureAwait(false); }
                    catch { /* 起跑失败交死亡账走补位 */ }
                });
            }
        }
    }

    /// <summary>竞速超时看护（12-11 老板令「状态+循环判定」「等就是白等」）：不再一次性干等满窗——
    /// 循环每拍（状态巡检间隔旋钮）读全池水位账：任一路水位在涨/就绪路数在涨/补位进路=真活，刷新观察锚点；
    /// 冠军未宣布且全池零增长超过观察窗（同吃帧停自愈线旋钮，不另立数值）→提前报超时沿判死重建。
    /// 冠军已宣布后竞速已定，剩余问题交会话层帧账判活，本看护只留竞速超时封顶收口
    /// （真活一直装不上的极端场景）。池不散，后台继续攒水重试（方案档五.2）。
    /// 判据用装载确认账而非宣布账：冠军宣布了但没装上（装载失败未退账的旧缺陷）也照报，不哑火。</summary>
    private async Task WatchRaceTimeoutAsync()
    {
        long capMs = (long)_options.RaceTimeout.TotalMilliseconds;
        long tickMs = Math.Max(1, _options.StateLoopTickMs);
        long windowMs = _options.DrawnNoFrameHealMs;
        long elapsedMs = 0, staleMs = 0;
        long lastWaterSum = -1;
        int lastReadyCount = -1, lastRouteCount = -1;
        while (!_disposed && !Volatile.Read(ref _winnerLoadConfirmed) && elapsedMs < capMs)
        {
            await Task.Delay((int)tickMs).ConfigureAwait(false);
            if (_disposed || Volatile.Read(ref _winnerLoadConfirmed)) return;
            elapsedMs += tickMs;
            staleMs += tickMs;
            List<StandbyWater> routes;
            lock (_lock) routes = _routes.ToList();
            int readyCount = routes.Count(r => r.IsReady);
            long waterSum = routes.Sum(r => r.WaterMs);
            // 真活判据：进路（补位）/就绪沿/水位在涨，任一即刷新锚点（首拍必刷，账从首拍起算）
            if (routes.Count > lastRouteCount || readyCount > lastReadyCount || waterSum > lastWaterSum)
                staleMs = 0;
            lastWaterSum = waterSum;
            lastReadyCount = readyCount;
            lastRouteCount = routes.Count;
            // 冠军未宣布（竞速未定）才吃水位判活；已宣布交会话帧账，只吃封顶
            if (Volatile.Read(ref _winnerAnnounced) == 0 && staleMs >= windowMs)
            {
                try { RaceTimedOut?.Invoke(this, EventArgs.Empty); } catch { /* 通知失败不拖垮重试 */ }
                return;
            }
        }
        if (_disposed || Volatile.Read(ref _winnerLoadConfirmed)) return;
        try { RaceTimedOut?.Invoke(this, EventArgs.Empty); } catch { /* 通知失败不拖垮重试 */ }
    }

    public async ValueTask DisposeAsync()
    {
        List<StandbyWater> routes;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            routes = _routes.ToList();
            _routes.Clear();
        }
        foreach (var r in routes)
        {
            r.Ready -= OnRouteReady;
            r.Died -= OnRouteDied;
            await r.DisposeAsync().ConfigureAwait(false);
        }
    }
}
