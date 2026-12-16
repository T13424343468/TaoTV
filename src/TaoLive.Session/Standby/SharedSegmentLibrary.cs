using System.Collections.Concurrent;

namespace TaoLive.Session.Standby;

/// <summary>
/// 共享段库（多源叠加加速定稿六条·条 6，老板 2026-12-03 拍板）：三备与蜂窝辅助拉到的分片按
/// 频道入库，主画面经共享水代理按段序取水——几路进水叠起来喂主画面。
/// 一期务实口径（方案书定稿）：同清单 URL 的段直接按 URL 命中；跨源按 PROGRAM-DATE-TIME 对齐。
/// 双网抢水修订（老板 12-10 深夜口述令 2/3）：跨源对齐改「按段地址/段序精确对齐，缺号等到了
/// 再补，绝不跳段」（旧「重叠过半就喂」近似口径废——近似段喂进主画面=花屏）；共享水池按源
/// 分池（同源一个池，8MB/池），全局 Shared 池保留给蜂窝/WiFi 辅助路既有进水口。
/// 总闸关=库不进不出，回单链路。直播口径：段是滚动的，过期账（超存活窗）即弃；字节顶到上限从最旧逐出。
/// </summary>
public sealed class SharedSegmentLibrary
{
    /// <summary>段存活窗（毫秒）：直播段滚出窗口即无喂水价值，读账时顺带清。</summary>
    public const long EntryTtlMs = 90_000;
    /// <summary>字节上限（出厂 48MB）：约两路热备 30 秒窗口的两倍余量，超限从最旧逐出。
    /// 仅全局 Shared 池（蜂窝/WiFi 辅助路既有进水口）用；按源池上限见 PerSourceMaxBytes。</summary>
    public const long MaxBytes = 48 * 1024 * 1024;
    /// <summary>按源分池字节上限（老板 12-10 深夜口述令 3「共享水池按源分池，8MB/池」拍板）：
    /// 三备/双网抢水路进水按源各立一本账，同源一个池互不挤占；换台不清水（令 4「备好的水不收」），
    /// 切回白得（令 8「切回立即从池接着播」）。</summary>
    public const long PerSourceMaxBytes = 8 * 1024 * 1024;
    /// <summary>跨源对齐容差（秒，老板 12-11 令「接缝 ±0.1 秒」）：请求段与库内段
    /// 绝对时刻差在此内才算同一段——对不上=缺号，等到了再补，绝不拿近似段顶数。
    /// （旧 0.5 秒口径废：接缝重复帧上限随容差走，收到 ±0.1 秒杜绝可感知回跳。）</summary>
    public const double PdtAlignToleranceSec = 0.1;

    private sealed record Entry(byte[] Data, long DurationMs, double? PdtStartSec, long DepositedAtMs, string? Resolution, long? Bandwidth);

    private readonly object _lock = new();
    private readonly object _waitLock = new();     // 入库信号账锁（性能优化 2026-12-16：缺号短候事件驱动）
    private List<TaskCompletionSource<bool>> _depositWaiters = [];   // 等下次入库的短候方（一次性广播）
    private readonly long _maxBytes;
    private readonly Dictionary<string, Entry> _segments = new(StringComparer.Ordinal);   // 段 URL → 账
    private readonly Dictionary<string, (double StartSec, long DurationMs)> _pdtMap = new(StringComparer.Ordinal); // 段 URL → 绝对时刻账（清单观察）
    private readonly TimeProvider _clock;
    private long _bytes;
    private long _depositedBytes;                                  // 用量可见（定稿条 3）：累计入库字节
    private long _servedBytes;                                     // 用量可见：库喂给主画面的累计字节
    private long _servedCount;                                     // 命中笔数（诊断读数）
    private long _lastDepositAtMs;                                 // 最近入库时刻（代理「缺号等到再补」判据：跨源进水是否活跃）

    /// <summary>总闸（设置页「多源叠加加速」开关，即时生效）：关=不进不出，读账一律未命中。</summary>
    public static bool MasterEnabled { get; set; }

    /// <summary>累计入库字节（用量读数）。</summary>
    public long DepositedBytes => Interlocked.Read(ref _depositedBytes);
    /// <summary>库喂给主画面的累计字节（用量读数）。</summary>
    public long ServedBytes => Interlocked.Read(ref _servedBytes);
    /// <summary>库命中笔数（诊断读数）。</summary>
    public long ServedCount => Interlocked.Read(ref _servedCount);
    /// <summary>最近入库时刻（TimeProvider 毫秒账；0=从未入库）：共享水代理「缺号等到了再补」
    /// 只在跨源进水活跃时短候，进水死透不白等。</summary>
    public long LastDepositAtMs => Interlocked.Read(ref _lastDepositAtMs);

    /// <summary>最近是否有过入库（代理「缺号等到了再补」判据，池内时钟同源口径）：
    /// 入库发生在 withinMs 内算进水活跃。</summary>
    public bool HasRecentDeposit(long withinMs)
    {
        var last = Interlocked.Read(ref _lastDepositAtMs);
        return last != 0 && _clock.GetTimestampMs() - last < withinMs;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SharedSegmentLibrary> SourcePoolRegistry = new(StringComparer.Ordinal);

    /// <summary>按源分池（老板 12-10 令 3「同源一个池」）：同源抢水路进水与主画面取水同吃本源池，
    /// 池账按源 URL 存续、90 秒存活窗自然过期——换台不清水（令 4），切回白得（令 8）。</summary>
    public static SharedSegmentLibrary ForSource(string sourceUrl)
        => SourcePoolRegistry.GetOrAdd(sourceUrl, _ => new SharedSegmentLibrary(maxBytes: PerSourceMaxBytes));

    /// <summary>全部按源池快照（共享水代理跨源对齐取水枚举口）。</summary>
    public static IReadOnlyList<SharedSegmentLibrary> SourcePools => SourcePoolRegistry.Values.ToList();

    /// <summary>清全部池（总闸关沿：设置页回单链路一点不多拉；含全局池与全部按源池）。</summary>
    public static void ClearAllPools()
    {
        Shared.Clear();
        foreach (var pool in SourcePoolRegistry.Values) pool.Clear();
        SourcePoolRegistry.Clear();
    }

    public SharedSegmentLibrary(TimeProvider? clock = null, long? maxBytes = null)
    {
        _clock = clock ?? TimeProvider.System;
        _maxBytes = maxBytes ?? MaxBytes;
    }

    /// <summary>进程级共享库（主画面取水、三备进水、蜂窝辅助进水同吃一本账）：段按 URL 记账
    /// 跨频道不串水（URL 全局唯一），过期账 90 秒自清。</summary>
    public static SharedSegmentLibrary Shared { get; } = new();

    /// <summary>入库（备道/蜂窝辅助抓到段即入）：总闸关或空账不进；超限从最旧逐出。
    /// resolution=入池段画面参数账（清单 RESOLUTION，老板 12-11 令「参数兼容闸」）：
    /// 跨源命中仅同档兼容直喂，不兼容回源——宁可这一段不白得，不让解码器重配出顿。</summary>
    public void Deposit(string url, byte[] data, long durationMs, double? pdtStartSec = null, string? resolution = null, long? bandwidth = null)
    {
        if (!MasterEnabled || data.Length == 0) return;
        var nowMs = _clock.GetTimestampMs();
        lock (_lock)
        {
            if (_segments.TryGetValue(url, out var old))
            {
                _bytes -= old.Data.Length;   // 同段重抓（直播头重叠）：覆盖旧账不重复计
                _bytes += data.Length;
                _segments[url] = new Entry(data, durationMs, pdtStartSec ?? old.PdtStartSec, nowMs, resolution ?? old.Resolution, bandwidth ?? old.Bandwidth);
            }
            else
            {
                _segments[url] = new Entry(data, durationMs, pdtStartSec, nowMs, resolution, bandwidth);
                _bytes += data.Length;
            }
            Interlocked.Add(ref _depositedBytes, data.Length);
            Interlocked.Exchange(ref _lastDepositAtMs, nowMs);
            EvictLocked(nowMs);
        }
        SignalDeposit();   // 入库即唤醒短候方（事件驱动，性能优化 2026-12-16）
    }

    /// <summary>等下一次入库信号（性能优化 2026-12-16：缺号短候从每 50ms 轮询改事件驱动——
    /// 段入库即唤醒重查，不再空转轮询）。返回 true=窗内有入库（调用方重查取水）；
    /// 超时返回 false；ct 取消抛 OperationCanceledException（口径与原轮询一致）。</summary>
    public async Task<bool> WaitForDepositAsync(int waitMs, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_waitLock) _depositWaiters.Add(tcs);
        try
        {
            var completed = await Task.WhenAny(tcs.Task, Task.Delay(waitMs, ct)).ConfigureAwait(false);
            if (completed == tcs.Task) return true;
            ct.ThrowIfCancellationRequested();
            return false;
        }
        finally
        {
            lock (_waitLock) _depositWaiters.Remove(tcs);
        }
    }

    private void SignalDeposit()
    {
        List<TaskCompletionSource<bool>>? toSignal;
        lock (_waitLock)
        {
            if (_depositWaiters.Count == 0) return;
            toSignal = _depositWaiters;
            _depositWaiters = [];   // 换新账：本次唤醒后旧等待方不再收新信号
        }
        foreach (var w in toSignal) w.TrySetResult(true);
    }

    /// <summary>清单观察（共享水代理解析主清单时记 URL→绝对时刻账）：跨源对齐的取水依据。</summary>
    public void NotePdt(string url, double? pdtStartSec, long durationMs)
    {
        if (pdtStartSec is not { } pdt) return;
        lock (_lock) _pdtMap[url] = (pdt, durationMs);
    }

    /// <summary>按 URL 取水（同清单命中口径）：命中返回字节；总闸关/未命中/过期=未命中。</summary>
    public bool TryTake(string url, out byte[] data)
    {
        data = [];
        if (!MasterEnabled) return false;
        var nowMs = _clock.GetTimestampMs();
        lock (_lock)
        {
            if (!_segments.TryGetValue(url, out var e)) return false;
            if (nowMs - e.DepositedAtMs > EntryTtlMs) { DropLocked(url); return false; }
            data = e.Data;
            Interlocked.Add(ref _servedBytes, data.Length);
            Interlocked.Increment(ref _servedCount);
            return true;
        }
    }

    /// <summary>按绝对时刻精确取水（老板 12-10 令 2「按段地址/段序精确对齐，缺号等到了再补，
    /// 绝不跳段」；12-11 令接缝 ±0.1 秒）：请求段 [start,start+dur) 只与库内同一段对上（绝对时刻差
    /// 在容差内、时长相当）才喂——废除旧「重叠过半就喂」近似口径（近似段喂进主画面=花屏，老板令
    /// 「必须保证对齐啊！！！」）。对不上=缺号，返回未命中交调用方等到了再补（代理侧短候＋回源兜底），
    /// 绝不拿别的段顶数。requestResolution=请求方画面参数账（非空时池内段分辨率必须一致才命中，
    /// 老板 12-11 令「参数兼容闸」：不兼容回源，不让解码器重配出顿）。</summary>
    public bool TryTakeByPdt(double startSec, long durationMs, out byte[] data, out string? sourceUrl)
        => TryTakeByPdt(startSec, durationMs, out data, out sourceUrl, out _, requestResolution: null, requestBandwidth: null);

    /// <summary>精确取水全参版：matchedPdtSec=命中段绝对时刻账（代理 PTS 重写算偏移用）。
    /// requestBandwidth=请求方码率账（老板 12-14 令「共享水必须同一码率」）：非空时段内码率必须同值才命中，
    /// 码率账缺失或不等一律不喂（回源）——宁可这一段不白得，不让解码器换档出顿。</summary>
    public bool TryTakeByPdt(double startSec, long durationMs, out byte[] data, out string? sourceUrl,
        out double matchedPdtSec, string? requestResolution, long? requestBandwidth = null)
    {
        data = [];
        sourceUrl = null;
        matchedPdtSec = 0;
        if (!MasterEnabled || durationMs <= 0) return false;
        var nowMs = _clock.GetTimestampMs();
        lock (_lock)
        {
            string? best = null;
            double bestSkew = double.MaxValue;
            foreach (var (url, e) in _segments)
            {
                if (e.PdtStartSec is not { } pdt) continue;
                if (nowMs - e.DepositedAtMs > EntryTtlMs) continue;
                var skew = Math.Abs(pdt - startSec);
                if (skew > PdtAlignToleranceSec) continue;   // 段序对不上：缺号，绝不硬凑
                if (Math.Abs(e.DurationMs - durationMs) > 1_500) continue;   // 时长不相当：不是同一段
                if (requestResolution is not null && e.Resolution is not null
                    && !string.Equals(e.Resolution, requestResolution, StringComparison.Ordinal))
                    continue;   // 参数兼容闸：画面参数不一致不直喂（回源，不让解码器重配出顿）
                if (requestBandwidth is { } reqBw && (e.Bandwidth is not { } entryBw || entryBw != reqBw))
                    continue;   // 码率闸（老板 12-14 令「必须是同一码率」）：码率账缺失或不等一律不喂
                if (skew < bestSkew) { bestSkew = skew; best = url; }
            }
            if (best is null) return false;
            var entry = _segments[best];
            if (nowMs - entry.DepositedAtMs > EntryTtlMs) { DropLocked(best); return false; }
            data = entry.Data;
            sourceUrl = best;
            matchedPdtSec = entry.PdtStartSec ?? startSec;
            Interlocked.Add(ref _servedBytes, data.Length);
            Interlocked.Increment(ref _servedCount);
            return true;
        }
    }

    /// <summary>查段绝对时刻账（共享水代理用：主清单段的 URL→PDT）。</summary>
    public bool TryGetPdt(string url, out double startSec, out long durationMs)
    {
        startSec = 0;
        durationMs = 0;
        lock (_lock)
        {
            if (!_pdtMap.TryGetValue(url, out var m)) return false;
            startSec = m.StartSec;
            durationMs = m.DurationMs;
            return true;
        }
    }

    /// <summary>独占取水（性能优化 2026-12-16，配 TS 就地改写）：命中判定与 TryTakeByPdt 全参版
    /// 完全一致，差别只在命中即把该段从池中收走——交出的字节数组从此只归调用方所有（池内不再留账），
    /// 调用方可安全就地改写（跨源喂水 PTS/PCR 平移），不再整段拷贝。探路查询（短候等到了没）仍走
    /// TryTakeByPdt 非收走口径，只有真取水走本口。</summary>
    public bool TryTakeByPdtExclusive(double startSec, long durationMs, out byte[] data, out string? sourceUrl,
        out double matchedPdtSec, string? requestResolution, long? requestBandwidth = null)
    {
        data = [];
        sourceUrl = null;
        matchedPdtSec = 0;
        if (!MasterEnabled || durationMs <= 0) return false;
        var nowMs = _clock.GetTimestampMs();
        lock (_lock)
        {
            string? best = null;
            double bestSkew = double.MaxValue;
            foreach (var (url, e) in _segments)
            {
                if (e.PdtStartSec is not { } pdt) continue;
                if (nowMs - e.DepositedAtMs > EntryTtlMs) continue;
                var skew = Math.Abs(pdt - startSec);
                if (skew > PdtAlignToleranceSec) continue;   // 段序对不上：缺号，绝不硬凑
                if (Math.Abs(e.DurationMs - durationMs) > 1_500) continue;   // 时长不相当：不是同一段
                if (requestResolution is not null && e.Resolution is not null
                    && !string.Equals(e.Resolution, requestResolution, StringComparison.Ordinal))
                    continue;   // 参数兼容闸：画面参数不一致不直喂（回源，不让解码器重配出顿）
                if (requestBandwidth is { } reqBw && (e.Bandwidth is not { } entryBw || entryBw != reqBw))
                    continue;   // 码率闸（老板 12-14 令「必须是同一码率」）：码率账缺失或不等一律不喂
                if (skew < bestSkew) { bestSkew = skew; best = url; }
            }
            if (best is null) return false;
            var entry = _segments[best];
            if (nowMs - entry.DepositedAtMs > EntryTtlMs) { DropLocked(best); return false; }
            data = entry.Data;
            sourceUrl = best;
            matchedPdtSec = entry.PdtStartSec ?? startSec;
            Interlocked.Add(ref _servedBytes, data.Length);
            Interlocked.Increment(ref _servedCount);
            DropLocked(best);   // 收走：字节独占交调用方（就地改写安全），池内不再留账
            return true;
        }
    }

    /// <summary>清库（总闸关沿/换台沿）：账清零，回单链路一点不多拉。</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _segments.Clear();
            _pdtMap.Clear();
            _bytes = 0;
        }
    }

    /// <summary>逐出（锁内）：字节超限从最旧逐出（上限=实例档：全局池 48MB、按源池 8MB）。</summary>
    private void EvictLocked(long nowMs)
    {
        while (_bytes > _maxBytes)
        {
            string? oldest = null;
            var oldestAt = long.MaxValue;
            foreach (var (url, e) in _segments)
                if (e.DepositedAtMs < oldestAt) { oldestAt = e.DepositedAtMs; oldest = url; }
            if (oldest is null) break;
            DropLocked(oldest);
        }
        // 过期账顺带清（直播段滚出窗口即无喂水价值）
        foreach (var url in _segments.Where(kv => nowMs - kv.Value.DepositedAtMs > EntryTtlMs).Select(kv => kv.Key).ToList())
            DropLocked(url);
    }

    private void DropLocked(string url)
    {
        if (!_segments.Remove(url, out var e)) return;
        _bytes -= e.Data.Length;
        _pdtMap.Remove(url);
    }
}
