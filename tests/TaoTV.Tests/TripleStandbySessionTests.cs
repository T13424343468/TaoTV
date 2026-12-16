extern alias l3session;

using TaoLive.Contracts;
using Xunit;
using L3Session = l3session::TaoLive.Session;
using L3PlaybackSession = l3session::TaoLive.Session.PlaybackSession;
using L3TripleStandbyPool = l3session::TaoLive.Session.Standby.TripleStandbyPool;
using L3StandbyWaterOptions = l3session::TaoLive.Session.Standby.StandbyWaterOptions;
using L3SegmentFetcher = l3session::TaoLive.Session.Standby.SegmentFetcher;
using L3ContentCertify = l3session::TaoLive.Session.Standby.ContentCertify;

namespace TaoTV.Tests;

/// <summary>
/// 三备热备回归（方案档八口径，2026-12-02 落码班）：起播竞速、对帧换屏、补位、保水、
/// 弱灌双触发、旧源转热备、单源台重装载、竞速超时、补位池耗尽、机型降级、切台清理、主机族选源。
/// 热备抓取走脚本化假账（不真联网）；攒水旋钮注入短窗（50ms 轮询）保测试时序稳定。
/// </summary>
public class TripleStandbySessionTests
{
    private sealed class FakeWatchStats : IWatchStatsService
    {
        public Task RecordAsync(long channelId, int watchSeconds, CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<long>> GetTopHabitChannelsAsync(int topN, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<long>>([]);
    }

    private sealed class FakeSourceService : ISourceService
    {
        public List<SourceInfo> Rows = [];
        public Task<IReadOnlyList<SourceInfo>> GetSourcesAsync(long channelId, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<SourceInfo>>(Rows);
        public Task<SourceInfo> AddSourceAsync(long channelId, string url, string sourceType, CancellationToken ct)
            => throw new NotImplementedException();
        public Task RemoveSourceAsync(long channelId, long sourceId, CancellationToken ct) => Task.CompletedTask;
        public Task ProbeAsync(long sourceId, CancellationToken ct) => Task.CompletedTask;
        public Task SetPriorityAsync(long channelId, long sourceId, int priority, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>脚本化抓取账：按 URL 前缀放行/判死/断水；HLS 清单给 4 秒分片（一片即达就绪线 1200ms）。</summary>
    private sealed class ScriptedFetcher
    {
        public readonly HashSet<string> DeadPrefixes = new(StringComparer.Ordinal);
        public readonly HashSet<string> WaterlessPrefixes = new(StringComparer.Ordinal);   // 清单通但无分片：不死也不出水
        public int ManifestHits;

        public L3SegmentFetcher Delegate => Fetch;

        private Task<byte[]> Fetch(Uri url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
        {
            var raw = url.ToString();
            if (DeadPrefixes.Any(raw.StartsWith))
                throw new IOException($"scripted dead: {raw}");
            if (raw.EndsWith(".m3u8", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref ManifestHits);
                var body = WaterlessPrefixes.Any(raw.StartsWith)
                    ? "#EXTM3U\n#EXT-X-TARGETDURATION:4\n"
                    : GrowingManifest ? GrowingManifestBody()
                    : "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXTINF:4.0,\nseg.ts\n";
                return Task.FromResult(System.Text.Encoding.UTF8.GetBytes(body));
            }
            return Task.FromResult(new byte[] { 1, 2, 3 });
        }

        /// <summary>动态清单：每次刷新追加新段（累积最近 3 段防追边重置）——模拟水位持续在涨的真活源。</summary>
        public bool GrowingManifest;
        private int _manifestSeq;
        private string GrowingManifestBody()
        {
            var seq = Interlocked.Increment(ref _manifestSeq);
            var sb = new System.Text.StringBuilder("#EXTM3U\n#EXT-X-TARGETDURATION:4\n");
            for (var i = Math.Max(1, seq - 2); i <= seq; i++)
                sb.Append($"#EXTINF:4.0,\nseg{i}.ts\n");
            return sb.ToString();
        }
    }

    private static SourceInfo Src(long id, string host) =>
        new(id, $"http://{host}/live.m3u8", SourceType.Hls, null, SourceStatus.Ok, 50, 0);

    /// <summary>票种源构造（老板 12-12 终态令测试夹具）：web 型源带票种，取票后落 HLS 清单。</summary>
    private static SourceInfo SrcTicket(long id, string host) =>
        new(id, $"http://{host}/tv/api", SourceType.Other, null, SourceStatus.Ok, 50, 0, "ysp_ckey");

    /// <summary>假取票口（会话级注入）：按源可编程返回票址；net1 走钩子第二取票口不经此。
    /// 独立取票口径同共享（测试桩无票账可共享）；代理别名登记空实现。</summary>
    private sealed class FakeTicketGate : ITicketGate
    {
        public Func<SourceInfo, string?>? Resolver { get; set; }
        public string FallbackUserAgent => "test-ua";
        public Task<string?> ResolveAsync(SourceInfo source, long channelId, CancellationToken ct)
            => Task.FromResult(Resolver?.Invoke(source));
        public Task<string?> ReissueAsync(string failingUrl, CancellationToken ct)
            => Task.FromResult<string?>(null);
        public void RegisterProxyAlias(string proxyUrl, string ticketUrl) { }
    }

    private static L3StandbyWaterOptions FastOptions(TimeSpan? raceTimeout = null) => new()
    {
        PollIntervalMs = 50,
        ReadyWaterMs = 1_200,
        RaceTimeout = raceTimeout ?? TimeSpan.FromSeconds(15),
    };

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                return;   // 超时放行，交给断言给出实际值
            await Task.Delay(10);
        }
    }

    private static (L3PlaybackSession Session, TaoLive.Playback.FakeKernel Kernel, FakeSourceService Sources, ScriptedFetcher Fetcher)
        MakeSession(long channelId, FakeWatchStats stats, params SourceInfo[] sources)
    {
        var kernel = new TaoLive.Playback.FakeKernel();
        var sources_ = new FakeSourceService { Rows = [.. sources] };
        var fetcher = new ScriptedFetcher();
        var session = new L3PlaybackSession(channelId, kernel, sources_, stats, TimeProvider.System,
            fetcherFactory: _ => fetcher.Delegate, standbyOptions: FastOptions());
        return (session, kernel, sources_, fetcher);
    }

    private static string ReasonOf(L3PlaybackSession session, List<string> reasons) => reasons.Count > 0 ? reasons[^1] : "";

    // ============ 1. 起播竞速：冠军就绪即上屏，本地水整包喂内核 ============

    [Fact]
    public async Task 起播竞速_冠军就绪装载本地水上屏()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"), Src(2, "b.example"));
        await session.StartAsync(CancellationToken.None);

        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);
        Assert.Equal(PlaybackState.Playing, session.State);
        Assert.StartsWith("http://127.0.0.1:", kernel.LastLoadedUrl);   // 本地水服务整包喂入
        Assert.NotNull(session.CurrentSource);
        Assert.NotNull(session.Pool);
        Assert.Equal(2, session.Pool!.Routes.Count);                    // 两路全起跑（cap=3）
    }

    // ============ 2. 对帧换屏：弱灌触发，装载水最多就绪热备 ============

    [Fact]
    public async Task 弱灌_换屏到水最多的就绪热备()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"), Src(2, "b.example"));
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);
        var before = session.CurrentSource!.SourceId;

        // 先等热备攒够就绪水再触发（铁律 8「热备没出画不换」是生产前置条件，全量并发下热备抓取有延迟）
        await WaitUntilAsync(() => session.Pool!.Routes.Any(r => r.IsReady && r.Source.SourceId != before));
        kernel.Stats = new BufferStats { BufferedDurationMs = 0, HasReading = true };   // 上报真实 0
        await session.CheckProactiveFailoverAsync();
        await WaitUntilAsync(() => kernel.LoadCount >= 2);

        Assert.Equal(2, kernel.LoadCount);
        Assert.StartsWith("http://127.0.0.1:", kernel.LastLoadedUrl);   // 换屏装载热备本地水
        Assert.NotEqual(before, session.CurrentSource!.SourceId);
        Assert.Equal(1, session.FailoverCount);                         // 换屏计真实换线账
    }

    // ============ 3. 热备掉线静默补位：死槽从剩余候选晋升 ============

    [Fact]
    public async Task 热备掉线_静默补位晋升剩余候选()
    {
        var (session, kernel, _, fetcher) = MakeSession(1, new FakeWatchStats(),
            Src(1, "a.example"), Src(2, "b.example"), Src(3, "c.example"), Src(4, "d.example"));
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);
        Assert.Equal(3, session.Pool!.Routes.Count);                    // 三路全起跑

        fetcher.DeadPrefixes.Add("http://b.example/");                  // 杀一路热备
        await WaitUntilAsync(() => session.Pool.Routes.Any(r => r.Source.SourceId == 4), 8000);

        Assert.Equal(3, session.Pool.Routes.Count);                     // 补位后池仍满编
        Assert.DoesNotContain(session.Pool.Routes, r => r.Source.SourceId == 2);
    }

    // ============ 4. 保水：在屏播放期热备持续攒水 ============

    [Fact]
    public async Task 在屏播放_热备路持续攒水()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"), Src(2, "b.example"));
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);

        await WaitUntilAsync(() => session.Pool!.Routes.Any(r => r.Source.SourceId != session.CurrentSource!.SourceId && r.WaterMs > 0));
        var standby = session.Pool!.Routes.First(r => r.Source.SourceId != session.CurrentSource!.SourceId);
        Assert.True(standby.WaterMs >= 1_200);   // 就绪线以上（对齐主路起播水位）
        Assert.True(standby.IsReady);
    }

    // ============ 5. 弱灌双触发①：在屏路掉线→换屏到就绪热备 ============

    [Fact]
    public async Task 在屏路掉线_优先换屏就绪热备不冷换线()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"), Src(2, "b.example"));
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);
        var before = session.CurrentSource!.SourceId;

        kernel.SimulateError("stream broken");   // 在屏路掉线（出过画）
        await WaitUntilAsync(() => kernel.LoadCount >= 2);

        Assert.StartsWith("http://127.0.0.1:", kernel.LastLoadedUrl);   // 换屏装载热备水，非冷换线原址
        Assert.NotEqual(before, session.CurrentSource!.SourceId);
        Assert.Equal(PlaybackState.Playing, session.State);
    }

    // ============ 6. 旧源转热备：手动换线后弱灌换屏，旧在屏源收编入池 ============

    [Fact]
    public async Task 换屏后_旧在屏源转热备收编入池()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"), Src(2, "b.example"));
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);

        await session.SwitchLineAsync(1, CancellationToken.None);       // 手动换到线 2（直连装载，非池路）
        await WaitUntilAsync(() => kernel.LoadCount >= 2);
        Assert.Equal(2, session.CurrentSource!.SourceId);

        kernel.Stats = new BufferStats { BufferedDurationMs = 0, HasReading = true };
        await session.CheckProactiveFailoverAsync();
        await WaitUntilAsync(() => kernel.LoadCount >= 3);

        // 旧在屏源（线 2，非池路）活着→转热备收编入池（铁律 9）
        await WaitUntilAsync(() => session.Pool!.Routes.Any(r => r.Source.SourceId == 2));
        Assert.Contains(session.Pool!.Routes, r => r.Source.SourceId == 2);
    }

    // ============ 7. 单源台重装载：弱灌重装载自己兜底（铁律 2） ============

    [Fact]
    public async Task 单源台弱灌_重装载自己兜底()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"));
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);
        Assert.Null(session.Pool);   // 单源台不建池

        kernel.Stats = new BufferStats { BufferedDurationMs = 0, HasReading = true };
        await session.CheckProactiveFailoverAsync();
        await WaitUntilAsync(() => kernel.LoadCount >= 2);

        Assert.Equal(2, kernel.LoadCount);                              // 重装载自己
        Assert.Equal(1, session.CurrentSource!.SourceId);               // 不推进队列
    }

    // ============ 8. 竞速超时：报「频道暂不可用」，池后台继续，补就绪仍可上屏 ============

    [Fact]
    public async Task 竞速超时_报频道暂不可用_后台补就绪仍上屏()
    {
        var kernel = new TaoLive.Playback.FakeKernel();
        var sources = new FakeSourceService { Rows = [Src(1, "a.example"), Src(2, "b.example")] };
        var fetcher = new ScriptedFetcher();
        fetcher.WaterlessPrefixes.Add("http://a.example/");   // 断水：三路 300ms 均未就绪→竞速超时
        fetcher.WaterlessPrefixes.Add("http://b.example/");
        var session = new L3PlaybackSession(1, kernel, sources, new FakeWatchStats(), TimeProvider.System,
            fetcherFactory: _ => fetcher.Delegate,
            standbyOptions: new L3StandbyWaterOptions { PollIntervalMs = 50, ReadyWaterMs = 1_200, RaceTimeout = TimeSpan.FromMilliseconds(300) });
        var reasons = new List<string>();
        session.StateChanged += (_, e) => reasons.Add(e.Reason);

        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => session.State == PlaybackState.Error, 3000);

        Assert.Contains("race_timeout", ReasonOf(session, reasons), StringComparison.Ordinal);
        Assert.Equal(0, kernel.LoadCount);                              // 超时未装载任何冠军

        fetcher.WaterlessPrefixes.Clear();                              // 后台恢复：网络回来，水攒起来
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing, 8000);
        Assert.StartsWith("http://127.0.0.1:", kernel.LastLoadedUrl);   // 补就绪冠军仍可上屏
    }

    // ============ 9. 补位池耗尽：竞速未出画回退顺序装载，不空转等死 ============

    [Fact]
    public async Task 补位池耗尽_竞速未出画回退顺序装载()
    {
        var kernel = new TaoLive.Playback.FakeKernel { DecoderInstanceCap = 1 };   // 单路档：池只装 1 路
        var sources = new FakeSourceService { Rows = [Src(1, "a.example"), Src(2, "b.example")] };
        var fetcher = new ScriptedFetcher();
        fetcher.DeadPrefixes.Add("http://a.example/");
        fetcher.DeadPrefixes.Add("http://b.example/");
        var session = new L3PlaybackSession(1, kernel, sources, new FakeWatchStats(), TimeProvider.System,
            fetcherFactory: _ => fetcher.Delegate, standbyOptions: FastOptions());

        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing, 15000);

        Assert.Equal(1, kernel.LoadCount);
        Assert.Equal("http://a.example/live.m3u8", kernel.LastLoadedUrl);   // 回退顺序装载第一线（直连原址）
        Assert.Equal(PlaybackState.Playing, session.State);
    }

    // ============ 10. 机型降级：解码实例失败自动再降一级 ============

    [Fact]
    public async Task 解码实例失败_池自动降级弃装最弱路()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"), Src(2, "b.example"), Src(3, "c.example"));
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);
        Assert.Equal(3, session.Pool!.Cap);

        kernel.SimulateError("decoder init failed", decoderIssue: true);
        await WaitUntilAsync(() => session.Pool!.Cap == 2);

        Assert.Equal(2, session.Pool!.Cap);
        Assert.Equal(2, session.Pool!.Routes.Count);                    // 弃装水位最少的路
    }

    // ============ 11. 切台清理：旧会话停机幂等弃装三路 ============

    [Fact]
    public async Task 切台_旧会话弃装三路新台竞速()
    {
        var kernel = new TaoLive.Playback.FakeKernel();
        var sources = new FakeSourceService { Rows = [Src(1, "a.example"), Src(2, "b.example")] };
        var fetcher = new ScriptedFetcher();
        var manager = new L3Session.SessionManager(sources, kernel, new FakeWatchStats(),
            fetcherFactory: _ => fetcher.Delegate, standbyOptions: FastOptions());
        var old = await manager.StartOrSwitchAsync(1, CancellationToken.None);
        await WaitUntilAsync(() => old.State == PlaybackState.Playing);
        Assert.NotNull(((L3PlaybackSession)old).Pool);

        var next = await manager.StartOrSwitchAsync(2, CancellationToken.None);
        await WaitUntilAsync(() => next.State == PlaybackState.Playing);

        Assert.Null(((L3PlaybackSession)old).Pool);                     // 旧会话三路已弃装
        Assert.NotSame(old, next);
        Assert.StartsWith("http://127.0.0.1:", kernel.LastLoadedUrl);   // 新台竞速冠军上屏
    }

    // ============ 12. 主机族选源：同族候选只取一路（铁律 4 不同服务器） ============

    [Fact]
    public async Task 同主机族候选_池只取一路()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(),
            Src(1, "a.example"), Src(2, "a.example"), Src(3, "a.example"));
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);

        Assert.Single(session.Pool!.Routes);                    // 同族互斥：三候选只装一路
        Assert.StartsWith("http://127.0.0.1:", kernel.LastLoadedUrl);
    }

    // ============ 13. 防快切闸：滑窗内换屏达上限按住不切（方案四计换屏） ============

    [Fact]
    public async Task 防快切闸_滑窗内换屏达上限按住()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"), Src(2, "b.example"));
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);

        // 闸上限 6：串行直呼换屏 6 次（两路来回换），第 7 次被按住（弱灌→换屏接线另测，此处专验闸）
        for (var i = 0; i < 6; i++)
            Assert.True(await session.SwitchToStandbyAsync("weak_fill", CancellationToken.None));
        var loadsAtCap = kernel.LoadCount;

        Assert.False(await session.SwitchToStandbyAsync("weak_fill", CancellationToken.None));   // 闸按住不切
        Assert.Equal(loadsAtCap, kernel.LoadCount);   // 第 7 次换屏被闸按住，不再装载
        Assert.Equal(6, session.FailoverCount);       // 被按住的尝试不计换线账
    }

    // ============ 14. 对帧原子切换（拍板 A）：预装载激活零停装，旧画面播到激活沿 ============

    [Fact]
    public async Task 弱灌换屏_预装载激活走原子切换不停装()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"), Src(2, "b.example"));
        kernel.PreloadCapable = true;
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);
        var before = session.CurrentSource!.SourceId;

        kernel.Stats = new BufferStats { BufferedDurationMs = 0, HasReading = true };
        await session.CheckProactiveFailoverAsync();
        await WaitUntilAsync(() => kernel.ActivateCount >= 1);

        Assert.Equal(1, kernel.ActivateCount);                          // 激活换屏
        Assert.Equal(1, kernel.LoadCount);                              // 不走先停后建（Load 不涨）
        Assert.Equal(0, kernel.StopCount);                              // 不停旧实例（旧画面播到激活沿）
        Assert.StartsWith("http://127.0.0.1:", kernel.LastLoadedUrl);   // 激活的是预装载的本地水
        Assert.NotEqual(before, session.CurrentSource!.SourceId);
        Assert.Equal(1, session.FailoverCount);
    }

    // ============ 15. 降级路（拍板 A）：内核不支持预装载走先停后建 ============

    [Fact]
    public async Task 弱灌换屏_内核不支持预装载走先停后建降级()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"), Src(2, "b.example"));
        await session.StartAsync(CancellationToken.None);   // PreloadCapable 默认 false=不支持
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);

        kernel.Stats = new BufferStats { BufferedDurationMs = 0, HasReading = true };
        await session.CheckProactiveFailoverAsync();
        await WaitUntilAsync(() => kernel.LoadCount >= 2);

        Assert.Equal(2, kernel.LoadCount);                              // 降级：先停后建
        Assert.Equal(0, kernel.ActivateCount);                          // 未走激活
        Assert.Equal(1, kernel.DiscardCount);                           // 预装载失败即弃
        Assert.StartsWith("http://127.0.0.1:", kernel.LastLoadedUrl);
    }

    // ============ 16. 预热命中（拍板 D）：预警带预热，真弱灌激活零预装载等待 ============

    [Fact]
    public async Task 预警带预热_真弱灌激活零预装载等待()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"), Src(2, "b.example"));
        kernel.PreloadCapable = true;
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);
        await WaitUntilAsync(() => session.Pool!.Routes.Any(r => r.IsReady && r.Source.SourceId != session.CurrentSource!.SourceId));

        kernel.Stats = new BufferStats { BufferedDurationMs = 2_000, HasReading = true };   // 预警带
        await session.CheckProactiveFailoverAsync();
        await WaitUntilAsync(() => kernel.PreloadCount >= 1);
        await Task.Delay(50);                                           // 预热账落定（fire-and-forget 收尾）

        Assert.Equal(1, kernel.PreloadCount);                           // 预热一次
        Assert.Equal(0, kernel.ActivateCount);                          // 未换屏
        Assert.Equal(1, kernel.LoadCount);                              // 在屏路不动

        kernel.Stats = new BufferStats { BufferedDurationMs = 0, HasReading = true };       // 真弱灌
        await session.CheckProactiveFailoverAsync();
        await WaitUntilAsync(() => kernel.ActivateCount >= 1);

        Assert.Equal(1, kernel.ActivateCount);                          // 预热命中直接激活
        Assert.Equal(1, kernel.PreloadCount);                           // 不再现场预装载
        Assert.Equal(1, kernel.LoadCount);                              // 不走降级
    }

    // ============ 17. 变速追帧（拍板 C）：深落后升速，回带内降速，不支持记账不重试 ============

    [Fact]
    public async Task 变速追帧_深落后升速回带内降速()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"));
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);

        kernel.Stats = new BufferStats { BufferedDurationMs = 25_000, HasReading = true };  // 深落后
        await session.CheckProactiveFailoverAsync();
        Assert.Contains(L3PlaybackSession.ChaseSpeed, kernel.SpeedLog);

        kernel.Stats = new BufferStats { BufferedDurationMs = 5_000, HasReading = true };   // 回带内
        await session.CheckProactiveFailoverAsync();
        Assert.Contains(1.0f, kernel.SpeedLog);
    }

    [Fact]
    public async Task 变速不支持_记一次账后不再尝试()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"));
        kernel.SpeedSupported = false;
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);

        kernel.Stats = new BufferStats { BufferedDurationMs = 25_000, HasReading = true };
        await session.CheckProactiveFailoverAsync();
        kernel.Stats = new BufferStats { BufferedDurationMs = 30_000, HasReading = true };
        await session.CheckProactiveFailoverAsync();

        Assert.Empty(kernel.SpeedLog);                                  // 不支持：不产生调用流水
        Assert.Equal(30_000, session.BufferedStockMs);                  // 深度账照常随每拍刷新（跳边兜底仍在）
    }

    // ============ 18. 喂水滑动窗口（拍板 B）：清单按窗口重建，起播位置可控 ============

    /// <summary>滚动清单账：每次清单命中滚出新分片（10 秒/片），窗口裁剪断言用确定性分片长。</summary>
    private sealed class RollingFetcher
    {
        private int _manifestHits;
        public L3SegmentFetcher Delegate => Fetch;
        private Task<byte[]> Fetch(Uri url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
        {
            if (url.ToString().EndsWith(".m3u8", StringComparison.Ordinal))
            {
                var n = Interlocked.Increment(ref _manifestHits);
                var sb = new System.Text.StringBuilder("#EXTM3U\n#EXT-X-TARGETDURATION:10\n");
                for (var i = 0; i < n; i++) sb.Append("#EXTINF:10.0,\n").Append("seg").Append(i).Append(".ts\n");
                return Task.FromResult(System.Text.Encoding.UTF8.GetBytes(sb.ToString()));
            }
            return Task.FromResult(new byte[] { 1, 2, 3 });
        }
    }

    private static async Task<string> FetchManifestAsync(string url)
    {
        using var http = new HttpClient();
        return await http.GetStringAsync(url);
    }

    private static int CountExtinf(string manifest) => manifest.Split('\n').Count(l => l.StartsWith("#EXTINF", StringComparison.Ordinal));

    [Fact]
    public async Task 喂水清单_出厂窗口恒收窄到窗口内()
    {
        var fetcher = new RollingFetcher();
        var water = new L3Session.Standby.StandbyWater(Src(1, "a.example"), fetcher.Delegate,
            options: new L3StandbyWaterOptions { PollIntervalMs = 50, ReadyWaterMs = 1_200 });
        await water.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => water.IsReady && water.WaterMs >= 30_000, 8000);

        var manifest = await FetchManifestAsync(water.ProxyUrl!);
        Assert.StartsWith("#EXTM3U", manifest.TrimStart());            // 清单重建口径
        Assert.Contains("#EXT-X-MEDIA-SEQUENCE:", manifest, StringComparison.Ordinal);
        Assert.Equal(1, CountExtinf(manifest));                        // 10 秒片+8 秒窗：恒 1 片在窗
        Assert.Contains("/standby/seg", manifest, StringComparison.Ordinal);   // 分片指向本地代理
    }

    [Fact]
    public async Task 喂水清单_窗口放宽多片在窗()
    {
        var fetcher = new RollingFetcher();
        var water = new L3Session.Standby.StandbyWater(Src(1, "a.example"), fetcher.Delegate,
            options: new L3StandbyWaterOptions { PollIntervalMs = 50, ReadyWaterMs = 1_200 });
        water.SetFeedWindowMs(15_000);                                  // 夹到上限 12 秒：恒 2 片在窗
        await water.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => water.IsReady && water.WaterMs >= 30_000, 8000);

        var manifest = await FetchManifestAsync(water.ProxyUrl!);
        Assert.Equal(2, CountExtinf(manifest));
        var seqLine = manifest.Split('\n').First(l => l.StartsWith("#EXT-X-MEDIA-SEQUENCE", StringComparison.Ordinal));
        Assert.True(long.TryParse(seqLine.Split(':')[1], out var seq) && seq >= 1, seqLine);   // 窗口头已淘汰至少一片
        Assert.Contains("/standby/seg", manifest, StringComparison.Ordinal);
    }

    // ============ 19. 起播竞争上岗修复：冠军装载失败退账重竞选，超时判据改装载确认账 ============

    [Fact]
    public async Task 冠军装载失败_就绪路重新竞选再宣布()
    {
        var fetcher = new ScriptedFetcher();
        var pool = new L3TripleStandbyPool([Src(1, "a.example"), Src(2, "b.example")], [], 3,
            _ => fetcher.Delegate, options: FastOptions());
        var winners = new List<L3Session.Standby.StandbyWater>();
        pool.WinnerReady += (_, r) => winners.Add(r);

        await pool.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => winners.Count >= 1);
        Assert.Single(winners);                                     // 冠军宣布一次

        pool.NotifyWinnerLoadFailed();                              // 冠军装载失败：退宣布账重竞选
        await WaitUntilAsync(() => winners.Count >= 2);

        Assert.Equal(2, winners.Count);                             // 就绪路重新宣布，不全池哑火
    }

    [Fact]
    public async Task 冠军装载失败_无就绪路_后续就绪沿放行()
    {
        var fetcher = new ScriptedFetcher();
        fetcher.WaterlessPrefixes.Add("http://b.example/");         // b 暂时断水：失败沿无就绪路可重宣布
        var pool = new L3TripleStandbyPool([Src(1, "a.example"), Src(2, "b.example")], [], 3,
            _ => fetcher.Delegate, options: FastOptions());
        var winners = new List<L3Session.Standby.StandbyWater>();
        pool.WinnerReady += (_, r) => winners.Add(r);

        await pool.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => winners.Count >= 1);
        Assert.Equal(1, winners[0].Source.SourceId);                // 冠军=a

        fetcher.DeadPrefixes.Add("http://a.example/");              // 冠军路死：池内再无就绪路
        await WaitUntilAsync(() => pool.Routes.All(r => r.Source.SourceId != 1), 8000);

        pool.NotifyWinnerLoadFailed();                              // 无就绪路：只退账不重宣布
        Assert.Single(winners);

        fetcher.WaterlessPrefixes.Clear();                          // b 水回来：就绪沿必须放行（不被旧宣布账挡死）
        await WaitUntilAsync(() => winners.Count >= 2, 8000);

        Assert.Equal(2, winners[1].Source.SourceId);                // 后续就绪路照常上岗
    }

    // ============ 19'. 竞速水位账判活（12-11 老板令「状态+循环判定」「等就是白等」） ============

    [Fact]
    public async Task 竞速全池零水增长_观察窗提前判死不等满封顶()
    {
        var fetcher = new ScriptedFetcher();
        // 封顶 10 秒远未到；观察窗 200ms（帧停自愈线旋钮注入）、拍间隔 50ms——
        // 全池零水增长应在观察窗内提前报超时，而不是干等 10 秒封顶
        var pool = new L3TripleStandbyPool([Src(1, "a.example")], [], 3,
            _ => fetcher.Delegate,
            options: new L3StandbyWaterOptions
            {
                PollIntervalMs = 50,
                ReadyWaterMs = 1_200,
                RaceTimeout = TimeSpan.FromSeconds(10),
                StateLoopTickMs = 50,
                DrawnNoFrameHealMs = 200,
            });
        fetcher.WaterlessPrefixes.Add("http://a.example/");   // 断水：无水无就绪，全池零增长
        var timedOut = false;
        pool.RaceTimedOut += (_, _) => timedOut = true;

        await pool.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => timedOut, 3000);

        Assert.True(timedOut);   // 提前判死：远小于 10 秒封顶即报（旧口径一次性干等满窗）
    }

    [Fact]
    public async Task 竞速水位在涨_不提前判死_封顶收口()
    {
        var fetcher = new ScriptedFetcher();
        // 就绪线抬高到永远够不着：水位持续在涨（真活）但永不就绪、冠军不宣布——
        // 水位账判活不得误报，只吃竞速超时封顶（1 秒）
        fetcher.GrowingManifest = true;
        var pool = new L3TripleStandbyPool([Src(1, "a.example")], [], 3,
            _ => fetcher.Delegate,
            options: new L3StandbyWaterOptions
            {
                PollIntervalMs = 50,
                ReadyWaterMs = 500_000,
                RaceTimeout = TimeSpan.FromSeconds(1),
                StateLoopTickMs = 50,
                DrawnNoFrameHealMs = 200,
            });
        var timedOutAt = (DateTime.MinValue, false);
        pool.RaceTimedOut += (_, _) => timedOutAt = (DateTime.UtcNow, true);

        var start = DateTime.UtcNow;
        await pool.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => timedOutAt.Item2, 5000);

        Assert.True(timedOutAt.Item2);
        var elapsed = timedOutAt.Item1 - start;
        Assert.True(elapsed.TotalMilliseconds >= 600,
            $"水位在涨不得提前判死：实际 {elapsed.TotalMilliseconds}ms（观察窗 200ms 若误判会更早）");   // 封顶收口而非观察窗判死
    }

    [Fact]
    public async Task 竞速全员就绪无可涨账_只吃封顶不吃观察窗()
    {
        var fetcher = new ScriptedFetcher();
        // 水到就绪线即停涨（全员就绪后无可涨账）：冠军宣布后竞速已定，
        // 剩余问题交会话帧账——池看护不得拿水位观察窗误杀，只吃封顶（1 秒）
        var pool = new L3TripleStandbyPool([Src(1, "a.example")], [], 3,
            _ => fetcher.Delegate,
            options: new L3StandbyWaterOptions
            {
                PollIntervalMs = 50,
                ReadyWaterMs = 1_200,
                RaceTimeout = TimeSpan.FromSeconds(1),
                StateLoopTickMs = 50,
                DrawnNoFrameHealMs = 200,
            });
        var winnerFired = false;
        var timedOutAt = (DateTime.MinValue, false);
        pool.WinnerReady += (_, _) => winnerFired = true;
        pool.RaceTimedOut += (_, _) => timedOutAt = (DateTime.UtcNow, true);

        var start = DateTime.UtcNow;
        await pool.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => winnerFired, 3000);
        await WaitUntilAsync(() => timedOutAt.Item2, 5000);

        Assert.True(winnerFired);
        Assert.True(timedOutAt.Item2);
        var elapsed = timedOutAt.Item1 - start;
        Assert.True(elapsed.TotalMilliseconds >= 600,
            $"全员就绪只吃封顶：实际 {elapsed.TotalMilliseconds}ms（观察窗 200ms 若误杀会更早）");
    }

    [Fact]
    public async Task 竞速超时判据_冠军宣布未确认装载照报超时()
    {
        var fetcher = new ScriptedFetcher();
        var pool = new L3TripleStandbyPool([Src(1, "a.example")], [], 3,
            _ => fetcher.Delegate,
            options: new L3StandbyWaterOptions { PollIntervalMs = 50, ReadyWaterMs = 1_200, RaceTimeout = TimeSpan.FromMilliseconds(300) });
        var winnerFired = false;
        var timedOut = false;
        pool.WinnerReady += (_, _) => winnerFired = true;
        pool.RaceTimedOut += (_, _) => timedOut = true;

        await pool.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => winnerFired);
        await WaitUntilAsync(() => timedOut, 3000);

        Assert.True(timedOut);   // 宣布了没确认装载：超时照报不哑火（旧缺陷判宣布账会静默）
    }

    // ============ 20. 深度账对齐（拍板 B 输入口）：换屏前旧播放深度喂窗口 ============

    [Fact]
    public async Task 弱灌泵_深度账随每拍读数刷新()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"));
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);

        kernel.Stats = new BufferStats { BufferedDurationMs = 7_500, HasReading = true };
        await session.CheckProactiveFailoverAsync();

        Assert.Equal(7_500, session.BufferedStockMs);                   // 换屏窗口对齐吃最新读数
    }

    // ============ 21. 卡流沿热备优先（2026-12-09 老板令「热备一直不上岗，非要手动点一下源才秒出画」）：
    // 帧停坐实沿原口径只知同源重连+顺序换线，热备攒着水永不上岗；修后先问热备（三备优先，铁律 1/8） ============

    [Fact]
    public async Task 卡流沿_就绪热备优先上岗不走同源重连()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"), Src(2, "b.example"));
        kernel.PreloadCapable = true;
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);
        var before = session.CurrentSource!.SourceId;
        await WaitUntilAsync(() => session.Pool!.Routes.Any(r => r.IsReady && r.Source.SourceId != before));

        await session.StallSilentRebuildAsync("卡流", CancellationToken.None);   // 帧停坐实沿（钩子未装配=终检放行）
        await WaitUntilAsync(() => kernel.ActivateCount >= 1);

        Assert.Equal(1, kernel.ActivateCount);                          // 热备原子切换上岗
        Assert.Equal(1, kernel.LoadCount);                              // 不走同源重连（Load 不涨）
        Assert.Equal(0, kernel.StopCount);                              // 不停旧实例（对帧切换）
        Assert.NotEqual(before, session.CurrentSource!.SourceId);       // 已换到热备
        Assert.Equal(1, session.FailoverCount);                         // 换屏计真实换线账
    }

    // ============ 22. 换屏终检对齐口径（2026-12-09 修「终检时点错位系统性误杀」）：
    // 原口径拿源清单流头帧（落后在屏几十秒）比在屏帧，直播内容常变→终检系统性 false→热备换屏全被拒；
    // 修后源帧按对准偏移取自热备本地水代理（窗口头≈在屏时刻），同刻才比得出同画 ============

    [Fact]
    public async Task 换屏终检_源帧按对准偏移取自热备本地水代理()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"), Src(2, "b.example"));
        kernel.PreloadCapable = true;
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);
        var before = session.CurrentSource!.SourceId;
        await WaitUntilAsync(() => session.Pool!.Routes.Any(r => r.IsReady && r.Source.SourceId != before));

        // 装配钩子：在屏帧与代理源帧同画（对齐口径放行）；origin URL 返回 null
        // （入库认证取帧失败即放行，避开三帧两票 2 秒等待拖慢测试）
        var frame = new L3ContentCertify.GrayFrame(8, 2, new int[16]);
        var calls = new System.Collections.Concurrent.ConcurrentQueue<(string Url, long OffsetUs)>();
        L3ContentCertify.CaptureOnScreen = () => frame;
        L3ContentCertify.CaptureSource = (url, offsetUs) =>
        {
            calls.Enqueue((url, offsetUs));
            return url.StartsWith("http://127.0.0.1:", StringComparison.Ordinal) ? frame : null;
        };
        try
        {
            kernel.Stats = new BufferStats { BufferedDurationMs = 0, HasReading = true };
            await session.CheckProactiveFailoverAsync();
            await WaitUntilAsync(() => kernel.ActivateCount >= 1);

            Assert.Equal(1, kernel.ActivateCount);                      // 终检过闸换屏成功（不再系统性误杀）
            Assert.NotEqual(before, session.CurrentSource!.SourceId);
            Assert.Contains(calls, c => c.Url.StartsWith("http://127.0.0.1:", StringComparison.Ordinal)
                && c.OffsetUs >= 0);                                    // 对齐口径：代理 URL + 偏移≥0
        }
        finally
        {
            L3ContentCertify.CaptureOnScreen = null;                    // 静态钩子还原（xUnit 并行防泄漏）
            L3ContentCertify.CaptureSource = null;
        }
    }

    [Fact]
    public async Task 假活源装载成功不出画_竞速超时照报并静默重建()
    {
        var kernel = new TaoLive.Playback.FakeKernel { AutoFirstFrame = false };   // 假活源：装载成功不出画
        var sources = new FakeSourceService { Rows = [Src(1, "a.example"), Src(2, "b.example")] };
        var fetcher = new ScriptedFetcher();
        var session = new L3PlaybackSession(1, kernel, sources, new FakeWatchStats(), TimeProvider.System,
            fetcherFactory: _ => fetcher.Delegate,
            standbyOptions: new L3StandbyWaterOptions { PollIntervalMs = 50, ReadyWaterMs = 1_200, RaceTimeout = TimeSpan.FromMilliseconds(500) });
        var reasons = new List<string>();
        session.StateChanged += (_, e) => reasons.Add(e.Reason);
        var trace = new List<string>();
        l3session::TaoLive.Session.SessionTrace.Sink = msg => trace.Add(msg);

        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1, 3000);        // 冠军装载成功（旧缺陷：装载账置真骗过看护）
        await WaitUntilAsync(() => session.State == PlaybackState.Error, 3000);

        // 旧缺陷：出画判据挂装载账，假活源装载即置真→超时看护被假账骗过放弃看护→黑屏挂死不报错
        Assert.Contains("race_timeout", ReasonOf(session, reasons), StringComparison.Ordinal);

        await WaitUntilAsync(() => kernel.LoadCount >= 2, 10000);       // 3 秒后静默重建：弃旧池重竞速再装载
        Assert.True(kernel.LoadCount >= 2 && reasons.Any(r => r.Contains("race_silent_rebuild", StringComparison.Ordinal)),
            $"diag: state={session.State} loads={kernel.LoadCount} reasons=[{string.Join(",", reasons)}] trace=[{string.Join(" | ", trace)}]");
    }

    [Fact]
    public async Task 首帧沿确认装载账_出画后竞速不误报超时()
    {
        var kernel = new TaoLive.Playback.FakeKernel();
        var sources = new FakeSourceService { Rows = [Src(1, "a.example"), Src(2, "b.example")] };
        var fetcher = new ScriptedFetcher();
        var session = new L3PlaybackSession(1, kernel, sources, new FakeWatchStats(), TimeProvider.System,
            fetcherFactory: _ => fetcher.Delegate,
            standbyOptions: new L3StandbyWaterOptions { PollIntervalMs = 50, ReadyWaterMs = 1_200, RaceTimeout = TimeSpan.FromMilliseconds(500) });
        var reasons = new List<string>();
        session.StateChanged += (_, e) => reasons.Add(e.Reason);

        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing, 3000);
        await Task.Delay(1000);                                         // 越过竞速超时窗：确认账已在首帧沿落定

        Assert.Equal(PlaybackState.Playing, session.State);             // 真出画后不误报超时（确认账挂首帧沿的正面口径）
        Assert.DoesNotContain(reasons, r => r.Contains("race_timeout", StringComparison.Ordinal));
    }

    // ============ 24. 水位读数账（2026-12-09 老板令核水位账）：换源沿清账，旧源读数不挂账到新源 ============

    [Fact]
    public async Task 换屏沿_水位读数账随清不吃旧源假读数()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"), Src(2, "b.example"));
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);
        await WaitUntilAsync(() => session.Pool!.Routes.Any(r => r.IsReady && r.Source.SourceId != session.CurrentSource!.SourceId));

        kernel.Stats = new BufferStats { BufferedDurationMs = 9_000, HasReading = true };
        await session.CheckProactiveFailoverAsync();                    // 旧源读数挂账（9 秒）
        Assert.Equal(9_000, session.BufferedStockMs);

        await session.SwitchToStandbyAsync("weak_fill", CancellationToken.None);   // 换屏（读数泵不再刷新）
        await WaitUntilAsync(() => kernel.LoadCount >= 2);

        Assert.Equal(0, session.BufferedStockMs);                       // 换屏沿清账（旧缺陷：旧源 9 秒假读数一直挂到新源首个读数沿）
    }

    // ============ 23. 双网抢水（老板 12-10 深夜口述令 1/3/4/6/11/12） ============

    /// <summary>双网钩子：第二网抓取器与放行闸可编程（测试注入）。</summary>
    private sealed class FakeHooks
    {
        public bool Allowed = true;
        public Func<long?, bool> SecondNetAllowed { get; set; } = _ => true;
        public List<int> Net1Fetches = [];
        public List<int> Net1Tickets = [];

        public L3Session.Standby.StandbyNetworkHooks ToHooks() => new()
        {
            SecondNetFetcherFactory = _ => { lock (Net1Fetches) Net1Fetches.Add(1); return FetcherOf("net1"); },
            SecondNetAllowed = water => Allowed && SecondNetAllowed(water),
            // 令 7 第二取票口（票种源 net1 各取各票）：返回可拉清单的票址，测试断言经此计数
            SecondNetTicketResolver = (_, net, ct) =>
            {
                lock (Net1Tickets) Net1Tickets.Add(net);
                return Task.FromResult<string?>("http://ticket-net1.example/live.m3u8");
            },
        };
    }

    private static L3SegmentFetcher FetcherOf(string tag) => (url, headers, ct) =>
        Task.FromResult(System.Text.Encoding.UTF8.GetBytes(
            "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXTINF:4.0,\nseg.ts\n")) is { } body
            ? Task.FromResult(System.Text.Encoding.UTF8.GetBytes(
                "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXTINF:4.0,\nseg.ts\n"))
            : throw new InvalidOperationException();

    [Fact]
    public async Task 双网钩子_两源四路_每源主网第二网各一路()
    {
        // 令 1/3「单源=2 路，多源=源数×2」：双网放行时 2 源 4 路（net0+net1 同源成对）
        var kernel = new TaoLive.Playback.FakeKernel();
        var sources = new FakeSourceService { Rows = [Src(1, "a.example"), Src(2, "b.example")] };
        var fetcher = new ScriptedFetcher();
        var hooks = new FakeHooks();
        var session = new L3PlaybackSession(1, kernel, sources, new FakeWatchStats(), TimeProvider.System,
            fetcherFactory: _ => fetcher.Delegate, standbyOptions: FastOptions(), networkHooks: hooks.ToHooks());
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);

        Assert.NotNull(session.Pool);
        Assert.True(session.Pool!.SecondNetActive);
        Assert.Equal(4, session.Pool.Routes.Count);                     // 2 源 × 2 网 = 4 路
        foreach (var group in session.Pool.Routes.GroupBy(r => r.Source.SourceId))
            Assert.Equal([0, 1], group.Select(r => r.NetworkIndex).OrderBy(i => i));   // 同源两路各挂各的网
    }

    [Fact]
    public async Task 指定源_双网钩子_池内只放点名源两路()
    {
        // 老板 12-11 令「所有源都应该是双网，取决于旋钮」：点名命中 → 建池只放点名源，
        // net0/net1 各一路（cap=min(1×2,6)=2），不把别的源抬上来（尊重点名语义，断流不漂移）
        var kernel = new TaoLive.Playback.FakeKernel();
        var sources = new FakeSourceService { Rows = [Src(1, "a.example"), Src(2, "b.example"), Src(3, "c.example")] };
        var fetcher = new ScriptedFetcher();
        var hooks = new FakeHooks();
        var session = new L3PlaybackSession(1, kernel, sources, new FakeWatchStats(), TimeProvider.System,
            fetcherFactory: _ => fetcher.Delegate, standbyOptions: FastOptions(), networkHooks: hooks.ToHooks());
        await session.StartAsync(CancellationToken.None, "http://c.example/live.m3u8");   // 点名第 3 路
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);

        Assert.NotNull(session.Pool);
        Assert.Equal(2, session.Pool!.Routes.Count);                    // 点名源 ×2 网
        Assert.All(session.Pool.Routes, r => Assert.Equal(3, r.Source.SourceId));
        Assert.Equal([0, 1], session.Pool.Routes.Select(r => r.NetworkIndex).OrderBy(i => i));
    }

    /// <summary>假取票口（会话级注入）：按源可编程返回票址；net1 走钩子第二取票口不经此。
    /// 独立取票口径同共享（测试桩无票账可共享）；代理别名登记空实现。</summary>
    private sealed class FakeTicketGate : ITicketGate
    {
        public Func<SourceInfo, string?>? Resolver { get; set; }
        public string FallbackUserAgent => "test-ua";
        public Task<string?> ResolveAsync(SourceInfo source, long channelId, CancellationToken ct)
            => Task.FromResult(Resolver?.Invoke(source));
        public Task<string?> ReissueAsync(string failingUrl, CancellationToken ct)
            => Task.FromResult<string?>(null);
        public void RegisterProxyAlias(string proxyUrl, string ticketUrl) { }
    }

    private static SourceInfo SrcTicket(long id, string host) =>
        new(id, $"http://{host}/tv/api", SourceType.Other, null, SourceStatus.Ok, 50, 0, "ysp_ckey");

    // ============ 24. 票种源进池竞速（老板 12-12 终态令「双网跟源走，只要 是源就可以双网，取决于用户开关」） ============

    [Fact]
    public async Task 票种源进池_取票即拉流就绪参竞()
    {
        // 池侧终态：票种源=水路，起跑先取票，取到的清单与 HLS 同口径攒水，就绪即参竞
        var fetcher = new ScriptedFetcher();
        var options = FastOptions();
        options.RouteTicketResolver = (_, _, _) => Task.FromResult<string?>("http://ticket.example/live.m3u8");
        var pool = new L3TripleStandbyPool([SrcTicket(1, "api.example")], [], 2,
            _ => fetcher.Delegate, options: options);

        await pool.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => pool.Routes.Any(r => r.IsReady));

        var route = pool.Routes.Single();
        Assert.True(route.IsReady);
        Assert.True(route.WaterMs >= 1_200);                            // 取票后真攒水，非探活假就绪
        Assert.StartsWith("http://127.0.0.1:", route.ProxyUrl!);        // 本地水服务在位（换屏喂水口）
    }

    [Fact]
    public async Task 票种源取票失败_判死交补位不空转()
    {
        // 取不到票=取票失败口径（令 7）：快速判死除账，不拿 API 地址当清单空转三败
        var fetcher = new ScriptedFetcher();
        var options = FastOptions();
        options.RouteTicketResolver = (_, _, _) => Task.FromResult<string?>(null);
        var pool = new L3TripleStandbyPool([SrcTicket(1, "api.example")], [], 2,
            _ => fetcher.Delegate, options: options);
        var died = new TaskCompletionSource();
        pool.RouteDied += (_, r) => died.TrySetResult();

        await pool.StartAsync(CancellationToken.None);
        await died.Task.WaitAsync(TimeSpan.FromSeconds(8));
        await WaitUntilAsync(() => pool.Routes.Count == 0, 8000);       // 死沿除账异步收尾
        Assert.Empty(pool.Routes);                                      // 死路除账（无候选可晋升→耗尽上抛）
    }

    [Fact]
    public async Task 多票种源台_单网池_取票竞速上屏()
    {
        // 单网口径（无钩子）票种源也进池：net0 走主取票口，不再被闸在池外空转
        var kernel = new TaoLive.Playback.FakeKernel();
        var sources = new FakeSourceService { Rows = [SrcTicket(1, "api1.example"), SrcTicket(2, "api2.example")] };
        var fetcher = new ScriptedFetcher();
        var tickets = new FakeTicketGate { Resolver = s => $"http://ticket{s.SourceId}.example/live.m3u8" };
        var session = new L3PlaybackSession(1, kernel, sources, new FakeWatchStats(), TimeProvider.System,
            tickets: tickets, fetcherFactory: _ => fetcher.Delegate, standbyOptions: FastOptions());

        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);

        Assert.NotNull(session.Pool);                                   // 票种台进池竞速（止血闸已拆）
        Assert.StartsWith("http://127.0.0.1:", kernel.LastLoadedUrl);   // 冠军本地水整包喂入
    }

    [Fact]
    public async Task 单票种源台_双网钩子_两路各取各票()
    {
        // 老板 12-12 终态令：单源走双网（令 1「单源=2 路」），票种源 net0/net1 各取各票（令 7）
        var kernel = new TaoLive.Playback.FakeKernel();
        var sources = new FakeSourceService { Rows = [SrcTicket(1, "api.example")] };
        var fetcher = new ScriptedFetcher();
        var hooks = new FakeHooks();
        var tickets = new FakeTicketGate { Resolver = _ => "http://ticket-net0.example/live.m3u8" };
        var session = new L3PlaybackSession(1, kernel, sources, new FakeWatchStats(), TimeProvider.System,
            tickets: tickets, fetcherFactory: _ => fetcher.Delegate, standbyOptions: FastOptions(), networkHooks: hooks.ToHooks());
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);

        Assert.NotNull(session.Pool);
        Assert.Equal(2, session.Pool!.Routes.Count);                    // 单源 ×2 网
        Assert.All(session.Pool.Routes, r => Assert.Equal(1, r.Source.SourceId));
        Assert.Equal([0, 1], session.Pool.Routes.Select(r => r.NetworkIndex).OrderBy(i => i));
        lock (hooks.Net1Tickets) Assert.NotEmpty(hooks.Net1Tickets);    // net1 走第二取票口各取各票
        Assert.StartsWith("http://127.0.0.1:", kernel.LastLoadedUrl);   // 冠军本地水整包喂入
    }

    [Fact]
    public async Task 零源台_带钩子不建空池_快速收口()
    {
        // 空候选守卫（终态复查补）：零源台（目录层 endpoints.Count==0 已 continue，理论上 UI 不可达）
        // 拆闸后若带钩子建空池会白吃满段竞速超时——直接顺序装载越界 AllSourcesFailed 快速收口
        var kernel = new TaoLive.Playback.FakeKernel();
        var sources = new FakeSourceService { Rows = [] };
        var fetcher = new ScriptedFetcher();
        var hooks = new FakeHooks();
        var session = new L3PlaybackSession(1, kernel, sources, new FakeWatchStats(), TimeProvider.System,
            fetcherFactory: _ => fetcher.Delegate, standbyOptions: FastOptions(), networkHooks: hooks.ToHooks());
        var reasons = new List<string>();
        session.StateChanged += (_, e) => reasons.Add(e.Reason);

        await Assert.ThrowsAsync<TaoLiveException>(() => session.StartAsync(CancellationToken.None));
        await WaitUntilAsync(() => session.State == PlaybackState.Error, 3000);

        Assert.Null(session.Pool);                                      // 未建空池
        Assert.Contains("all_sources_failed", ReasonOf(session, reasons), StringComparison.Ordinal);
        Assert.Equal(0, kernel.LoadCount);
    }

    [Fact]
    public async Task 第二网闸沿_收闸弃装net1路_放行补装()
    {
        // 令 11/12：SetSecondNetAllowed 闸沿进退——收闸弃装全部 net1 路（net0 不动），放行补装（幂等）
        var fetcher = new ScriptedFetcher();
        var options = FastOptions();
        options.SecondNetFetcherFactory = _ => fetcher.Delegate;
        options.SecondNetAllowed = _ => false;                          // 初始收闸
        var pool = new L3TripleStandbyPool([Src(1, "a.example"), Src(2, "b.example")], [], 6,
            _ => fetcher.Delegate, options: options);
        await pool.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => pool.Routes.Count >= 2);
        Assert.False(pool.SecondNetActive);
        Assert.Equal(2, pool.Routes.Count);                             // 单网口径：2 路

        pool.SetSecondNetAllowed(true);                                 // 放行：补装 net1
        await WaitUntilAsync(() => pool.Routes.Count >= 4);
        Assert.Equal(4, pool.Routes.Count);
        pool.SetSecondNetAllowed(true);                                 // 幂等：不动
        Assert.Equal(4, pool.Routes.Count);

        pool.SetSecondNetAllowed(false);                                // 收闸：net1 全弃装
        await WaitUntilAsync(() => pool.Routes.Count == 2);
        Assert.All(pool.Routes, r => Assert.Equal(0, r.NetworkIndex));  // 只剩 net0 路
    }

    [Fact]
    public async Task 备路掉线_首死立即重连_连死才入冷却()
    {
        // 首死重连、连死冷却（老板 12-12 令）：首次判死立即同源同网静默重连顶槽（不烧新候选、
        // 不罚 5 分钟白等）；重连后再死（连死）才入 5 分钟冷却并晋升新候选补槽。
        // 期满探活回池由冷却任务自驱（5 分钟窗测试不等，进程级冷却账跨池存活）。
        var fetcher = new ScriptedFetcher();
        // 杀独立源 sk1.example（不与别用例共 URL）：连死账是进程级静态，独享源免用例间串账
        var pool = new L3TripleStandbyPool(
            [Src(1, "a.example"), Src(2, "sk1.example"), Src(3, "c.example"), Src(4, "d.example")], [], 3,
            _ => fetcher.Delegate, options: FastOptions());
        await pool.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => pool.Routes.Count >= 3);

        var bDied = new TaskCompletionSource();
        pool.RouteDied += (_, r) => { if (r.Source.SourceId == 2) bDied.TrySetResult(); };
        fetcher.DeadPrefixes.Add("http://sk1.example/");                // 杀热备 sk1（第 1 次死）
        await bDied.Task.WaitAsync(TimeSpan.FromSeconds(8));            // 死沿除账

        // 首死口径：sk1 立即同源同网重连回池（不等冷却、不烧候选 4）
        await WaitUntilAsync(() => pool.Routes.Any(r => r.Source.SourceId == 2), 8000);
        Assert.Contains(pool.Routes, r => r.Source.SourceId == 2);

        // 连死口径：重连路仍取死源再死，入冷却除账，候选 4 晋升补槽
        await WaitUntilAsync(() => !pool.Routes.Any(r => r.Source.SourceId == 2), 8000);
        await WaitUntilAsync(() => pool.Routes.Any(r => r.Source.SourceId == 4 && r.IsReady), 8000);
        Assert.DoesNotContain(pool.Routes, r => r.Source.SourceId == 2);
    }

    [Fact]
    public async Task 换台清场_连接路照收_备好的水留池切回白得()
    {
        // 令 4「换台清场：连接路/票路照收，备好的水不收」＋令 8「切回立即从池接着播不重攒」：
        // 停机弃装池路与代理，共享池不 Clear——留池按 90 秒存活窗自然过期，切回直接命中
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"), Src(2, "b.example"));
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);

        var poolUrl = "http://a.example/live.m3u8";
        var pool = L3Session.Standby.SharedSegmentLibrary.ForSource(poolUrl);
        var old = L3Session.Standby.SharedSegmentLibrary.MasterEnabled;
        L3Session.Standby.SharedSegmentLibrary.MasterEnabled = true;
        try
        {
            pool.Deposit("http://a.example/seg1.ts", [1, 2, 3], 4_000, pdtStartSec: 1000.0);   // 备好的水
            await session.StopInternalAsync();                              // 换台清场：连接路照收

            Assert.Null(session.Pool);                                      // 连接路已弃装
            Assert.True(pool.TryTake("http://a.example/seg1.ts", out _));   // 备好的水不收：留池白得
        }
        finally
        {
            L3Session.Standby.SharedSegmentLibrary.MasterEnabled = old;
            L3Session.Standby.SharedSegmentLibrary.ClearAllPools();
        }
    }

    // ============ 24. 票种源进池竞速（老板 12-12 终态令「双网跟源走，只要 是源就可以双网，取决于用户开关」） ============

    [Fact]
    public async Task 票种源进池_取票即拉流就绪参竞()
    {
        // 池侧终态：票种源=水路，起跑先取票，取到的清单与 HLS 同口径攒水，就绪即参竞
        var fetcher = new ScriptedFetcher();
        var options = FastOptions();
        options.RouteTicketResolver = (_, _, _) => Task.FromResult<string?>("http://ticket.example/live.m3u8");
        var pool = new L3TripleStandbyPool([SrcTicket(1, "api.example")], [], 2,
            _ => fetcher.Delegate, options: options);

        await pool.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => pool.Routes.Any(r => r.IsReady));

        var route = pool.Routes.Single();
        Assert.True(route.IsReady);
        Assert.True(route.WaterMs >= 1_200);                            // 取票后真攒水，非探活假就绪
        Assert.StartsWith("http://127.0.0.1:", route.ProxyUrl!);        // 本地水服务在位（换屏喂水口）
    }

    [Fact]
    public async Task 票种源取票失败_判死交补位不空转()
    {
        // 取不到票=取票失败口径（令 7）：快速判死除账，不拿 API 地址当清单空转三败
        var fetcher = new ScriptedFetcher();
        var options = FastOptions();
        options.RouteTicketResolver = (_, _, _) => Task.FromResult<string?>(null);
        var pool = new L3TripleStandbyPool([SrcTicket(1, "api.example")], [], 2,
            _ => fetcher.Delegate, options: options);
        var died = new TaskCompletionSource();
        pool.RouteDied += (_, r) => died.TrySetResult();

        await pool.StartAsync(CancellationToken.None);
        await died.Task.WaitAsync(TimeSpan.FromSeconds(8));
        await WaitUntilAsync(() => pool.Routes.Count == 0, 8000);       // 死沿除账异步收尾
        Assert.Empty(pool.Routes);                                      // 死路除账（无候选可晋升→耗尽上抛）
    }

    [Fact]
    public async Task 多票种源台_单网池_取票竞速上屏()
    {
        // 单网口径（无钩子）票种源也进池：net0 走主取票口，不再被闸在池外空转
        var kernel = new Playback.FakeKernel();
        var sources = new FakeSourceService { Rows = [SrcTicket(1, "api1.example"), SrcTicket(2, "api2.example")] };
        var fetcher = new ScriptedFetcher();
        var tickets = new FakeTicketGate { Resolver = s => $"http://ticket{s.SourceId}.example/live.m3u8" };
        var session = new L3PlaybackSession(1, kernel, sources, new FakeWatchStats(), TimeProvider.System,
            tickets: tickets, fetcherFactory: _ => fetcher.Delegate, standbyOptions: FastOptions());

        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);

        Assert.NotNull(session.Pool);                                   // 票种台进池竞速（止血闸已拆）
        Assert.StartsWith("http://127.0.0.1:", kernel.LastLoadedUrl);   // 冠军本地水整包喂入
    }

    [Fact]
    public async Task 单票种源台_双网钩子_两路各取各票()
    {
        // 老板 12-12 终态令：单源走双网（令 1「单源=2 路」），票种源 net0/net1 各取各票（令 7）
        var kernel = new Playback.FakeKernel();
        var sources = new FakeSourceService { Rows = [SrcTicket(1, "api.example")] };
        var fetcher = new ScriptedFetcher();
        var hooks = new FakeHooks();
        var tickets = new FakeTicketGate { Resolver = _ => "http://ticket-net0.example/live.m3u8" };
        var session = new L3PlaybackSession(1, kernel, sources, new FakeWatchStats(), TimeProvider.System,
            tickets: tickets, fetcherFactory: _ => fetcher.Delegate, standbyOptions: FastOptions(), networkHooks: hooks.ToHooks());
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);

        Assert.NotNull(session.Pool);
        Assert.Equal(2, session.Pool!.Routes.Count);                    // 单源 ×2 网
        Assert.All(session.Pool.Routes, r => Assert.Equal(1, r.Source.SourceId));
        Assert.Equal([0, 1], session.Pool.Routes.Select(r => r.NetworkIndex).OrderBy(i => i));
        lock (hooks.Net1Tickets) Assert.NotEmpty(hooks.Net1Tickets);    // net1 走第二取票口各取各票
        Assert.StartsWith("http://127.0.0.1:", kernel.LastLoadedUrl);   // 冠军本地水整包喂入
    }

    [Fact]
    public async Task 零源台_带钩子不建空池_快速收口()
    {
        // 空候选守卫（终态复查补）：零源台（目录层 endpoints.Count==0 已 continue，理论上 UI 不可达）
        // 拆闸后若带钩子建空池会白吃满段竞速超时——直接顺序装载越界 AllSourcesFailed 快速收口
        var kernel = new Playback.FakeKernel();
        var sources = new FakeSourceService { Rows = [] };
        var fetcher = new ScriptedFetcher();
        var hooks = new FakeHooks();
        var session = new L3PlaybackSession(1, kernel, sources, new FakeWatchStats(), TimeProvider.System,
            fetcherFactory: _ => fetcher.Delegate, standbyOptions: FastOptions(), networkHooks: hooks.ToHooks());
        var reasons = new List<string>();
        session.StateChanged += (_, e) => reasons.Add(e.Reason);

        await Assert.ThrowsAsync<TaoLiveException>(() => session.StartAsync(CancellationToken.None));
        await WaitUntilAsync(() => session.State == PlaybackState.Error, 3000);

        Assert.Null(session.Pool);                                      // 未建空池
        Assert.Contains("all_sources_failed", ReasonOf(session, reasons), StringComparison.Ordinal);
        Assert.Equal(0, kernel.LoadCount);
    }
}
