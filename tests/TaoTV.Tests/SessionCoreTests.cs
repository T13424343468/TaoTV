extern alias l3session;

using TaoLive.Contracts;
using Playback = TaoLive.Playback;
using Xunit;
using L3PlaybackSession = l3session::TaoLive.Session.PlaybackSession;

namespace TaoTV.Tests;

/// <summary>
/// L3 会话层实战口径测试（vc8 主链切换令 2026-12-02，Shim 验证过逻辑归位配套）：
/// 出画账（起播错误收口 vs 出画后换线）、防快切闸、备源补队、手动重试。
/// L3 会话程序集经 extern alias 引入（与适配层同名命名空间并存期隔离，Shim 退役后收编）。
/// </summary>
public class SessionCoreTests
{
    /// <summary>测试替身内核：手动触发首帧/错误事件，记录装载次数。</summary>
    private sealed class FakeKernel : IPlayerKernel
    {
        public int LoadCount;
        public int StopCount;
        public BufferStats Stats = new();   // 水位读数可设：弱灌/健康场景构造
        public event EventHandler<FirstFrameEventArgs>? FirstFrameRendered;
        public event EventHandler<KernelErrorEventArgs>? ErrorOccurred;
#pragma warning disable CS0067 // 测试替身不触发：缓冲事件保契约形状
        public event EventHandler<BufferingEventArgs>? BufferingChanged;
#pragma warning restore CS0067

        public Task LoadAsync(string url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
        { LoadCount++; return Task.CompletedTask; }
        public Task PlayAsync(CancellationToken ct) => Task.CompletedTask;
        public Task PauseAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) { StopCount++; return Task.CompletedTask; }
        public Task<KernelState> GetStateAsync(CancellationToken ct) => Task.FromResult(KernelState.Idle);
        public Task<BufferStats> GetBufferStatsAsync(CancellationToken ct) => Task.FromResult(Stats);

        public void EmitFirstFrame() => FirstFrameRendered?.Invoke(this, new FirstFrameEventArgs { RenderLatencyMs = 100 });
        public void EmitError(string message) => ErrorOccurred?.Invoke(this, new KernelErrorEventArgs { Code = ErrorCode.Internal, Message = message });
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

    private sealed class FakeWatchStats : IWatchStatsService
    {
        public Task RecordAsync(long channelId, int watchSeconds, CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<long>> GetTopHabitChannelsAsync(int topN, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<long>>([]);
    }

    private static SourceInfo Src(long id, string url) =>
        new(id, url, SourceType.Hls, null, SourceStatus.Ok, 50, 0);

    private static SourceInfo Src(long id, string url, double score) =>
        new(id, url, SourceType.Hls, null, SourceStatus.Ok, score, 0);

    /// <summary>轮询等待条件成立（换线走后台任务，固定 Delay 在全测负载下时序不稳）。</summary>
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

    private static (L3PlaybackSession Session, FakeKernel Kernel, FakeSourceService Sources) MakeSession(params string[] urls)
    {
        var kernel = new FakeKernel();
        var sources = new FakeSourceService();
        for (var i = 0; i < urls.Length; i++)
            sources.Rows.Add(Src(i + 1, urls[i]));
        var session = new L3PlaybackSession(42, kernel, sources, new FakeWatchStats(), TimeProvider.System);
        return (session, kernel, sources);
    }

    [Fact]
    public async Task 起播阶段错误_换下一线_备源试尽才收口()
    {
        var (session, kernel, _) = MakeSession("http://s.example/a", "http://s.example/b");
        // 三备竞速起播后旧断言走顺序装载口径：点名源起播（生产=手动选源路径）保持确定性
        await session.StartAsync(CancellationToken.None, "http://s.example/a");

        kernel.EmitError("起播失败");
        await WaitUntilAsync(() => kernel.LoadCount >= 2);   // 换线走后台任务，轮询等到位

        Assert.Equal(2, kernel.LoadCount);   // vc10 修「秒断」根子②：起播一错换下一线，不整台收口（老板 12-02 真机令「问题大概率在链接过程和判断」）
        Assert.Equal("http://s.example/b", session.CurrentSource?.Url);
    }

    [Fact]
    public async Task 起播阶段错误_无备源仍收口()
    {
        var (session, kernel, _) = MakeSession("http://s.example/a");
        await session.StartAsync(CancellationToken.None);

        kernel.EmitError("起播失败");
        await WaitUntilAsync(() => session.State == PlaybackState.Error);

        Assert.Equal(PlaybackState.Error, session.State);   // 无备源：仍报错收口，不空转
        Assert.Equal(1, kernel.LoadCount);
    }

    [Fact]
    public async Task 出画后错误_升级换线不断链()
    {
        var (session, kernel, _) = MakeSession("http://s.example/a", "http://s.example/b");
        await session.StartAsync(CancellationToken.None, "http://s.example/a");
        kernel.EmitFirstFrame();
        Assert.Equal(PlaybackState.Playing, session.State);

        kernel.EmitError("断流");
        await WaitUntilAsync(() => kernel.LoadCount >= 2);

        Assert.Equal(2, kernel.LoadCount);   // 备源接续
        Assert.Equal("http://s.example/b", session.CurrentSource?.Url);
    }

    [Fact]
    public async Task 防快切闸_滑窗内达上限按住不切()
    {
        var (session, kernel, _) = MakeSession(
            "http://s.example/a", "http://s.example/b", "http://s.example/c",
            "http://s.example/d", "http://s.example/e", "http://s.example/f",
            "http://s.example/g", "http://s.example/h");
        session.FailoverCapPerMin = 3;   // 测试口径收紧
        await session.StartAsync(CancellationToken.None, "http://s.example/a");
        kernel.EmitFirstFrame();

        for (var i = 0; i < 5; i++)
            kernel.EmitError("断流");
        await WaitUntilAsync(() => kernel.LoadCount >= 2);   // 换线走后台 Task.Run，轮询等至少一线切换到位

        Assert.True(kernel.LoadCount <= 1 + 3);   // 起播 1 次 + 闸内最多 3 次真实换线
    }

    [Fact]
    public async Task 备源试尽_收口报错不冻帧假活()
    {
        var (session, kernel, _) = MakeSession("http://s.example/a");
        var reasons = new List<string>();
        session.StateChanged += (_, e) => { if (e.NewState == PlaybackState.Error) reasons.Add(e.Reason); };
        await session.StartAsync(CancellationToken.None);
        kernel.EmitFirstFrame();

        kernel.EmitError("断流");
        await WaitUntilAsync(() => session.State == PlaybackState.Error);

        Assert.Equal(PlaybackState.Error, session.State);
        Assert.Contains(reasons, r => r.Contains("last_error=Internal:断流"));   // 错误提示带码（老板 12-02 拍板②）
    }

    [Fact]
    public async Task 断流硬上限_出画连击5次收口带码不再换线()
    {
        // 老板 12-02 拍板③：出画后连续致命错误达上限停止重试，终态收口提示，不走 ForceFailover 空转
        // 老板 12-03 令：上限接「断流重试次数」旋钮（判据与提示同账）——本用例显式设 6 验证判死机制
        // （老板 12-04 令：出厂改「不限制」，判死档须显式下发才收口，见下条不限制用例）
        L3PlaybackSession.FatalErrorStreakCapOverride = 6;
        try
        {
            var (session, kernel, _) = MakeSession(
                "http://s.example/a", "http://s.example/b", "http://s.example/c",
                "http://s.example/d", "http://s.example/e", "http://s.example/f",
                "http://s.example/g");
            var reasons = new List<string>();
            session.StateChanged += (_, e) => { if (e.NewState == PlaybackState.Error) reasons.Add(e.Reason); };
            await session.StartAsync(CancellationToken.None, "http://s.example/a");
            kernel.EmitFirstFrame();

            for (var i = 2; i <= 6; i++)   // 前 5 错各换一线，第 6 错触发硬上限
            {
                kernel.EmitError("断流");
                await WaitUntilAsync(() => kernel.LoadCount >= i);
                await Task.Delay(50);   // 等换线任务收尾放守卫，避免第 6 错与在途换线交叉
            }

            kernel.EmitError("断流");
            await WaitUntilAsync(() => session.State == PlaybackState.Error);

            Assert.Equal(PlaybackState.Error, session.State);
            Assert.Contains(reasons, r => r.StartsWith("fatal_error_cap"));   // 硬上限收口原因
            Assert.Contains(reasons, r => r.Contains("last_error=Internal:断流"));   // 错误提示带码（拍板②）
            Assert.Equal(6, kernel.LoadCount);   // 第 6 错收口，不再装载换线
        }
        finally { L3PlaybackSession.FatalErrorStreakCapOverride = null; }   // 静态覆盖档还原：不污染同班用例
    }

    [Fact]
    public async Task 断流硬上限_不限制档永不收口()
    {
        // 老板 12-04 令：档位含「不限制」（哨兵 0）且默认不限制——未下发覆盖档时连击再多也不判死，
        // 只计数不收口，一直走换线自救（备源试尽另有收口，不在本用例口径）。
        var (session, kernel, _) = MakeSession(Enumerable.Range(0, 12)
            .Select(i => $"http://s.example/{(char)('a' + i)}").ToArray());
        session.FailoverCapPerMin = 20;   // 测试口径放开：连击换线不触闸
        await session.StartAsync(CancellationToken.None, "http://s.example/a");
        kernel.EmitFirstFrame();

        for (var i = 2; i <= 10; i++)   // 连击 9（远超旧出厂 6）
        {
            kernel.EmitError("断流");
            await WaitUntilAsync(() => kernel.LoadCount >= i);
            await Task.Delay(50);
        }

        Assert.NotEqual(PlaybackState.Error, session.State);   // 不限制档：不判死收口
        Assert.Equal(10, kernel.LoadCount);   // 第 10 错仍换线自救
    }

    [Fact]
    public async Task 断流硬上限_首帧恢复清零重计()
    {
        // 拍板③口径：恢复出画即清连击账重新计，不累积历史断流
        var (session, kernel, _) = MakeSession(Enumerable.Range(0, 12)
            .Select(i => $"http://s.example/{(char)('a' + i)}").ToArray());
        session.FailoverCapPerMin = 20;   // 测试口径放开：8 次换线不触闸
        await session.StartAsync(CancellationToken.None, "http://s.example/a");
        kernel.EmitFirstFrame();

        for (var i = 2; i <= 5; i++)   // 连击 4（未达上限 6）
        {
            kernel.EmitError("断流");
            await WaitUntilAsync(() => kernel.LoadCount >= i);
            await Task.Delay(50);
        }
        kernel.EmitFirstFrame();   // 恢复出画：清零重计
        for (var i = 6; i <= 9; i++)   // 再连击 4，仍未达上限
        {
            kernel.EmitError("断流");
            await WaitUntilAsync(() => kernel.LoadCount >= i);
            await Task.Delay(50);
        }

        Assert.NotEqual(PlaybackState.Error, session.State);   // 未收口：连击账已清
        Assert.Equal(9, kernel.LoadCount);
    }

    [Fact]
    public async Task 弱灌_上报真实0判弱灌()
    {
        // 三备弱灌判定口径（老板 12-02 令）：上报真实 0 判弱灌（半死源不报错但没水）
        var kernel = new FakeKernel();
        var sources = new FakeSourceService();
        sources.Rows.Add(Src(1, "http://s.example/a", 90));
        var session = new L3PlaybackSession(42, kernel, sources, new FakeWatchStats(), TimeProvider.System);
        await session.StartAsync(CancellationToken.None);
        kernel.EmitFirstFrame();

        SourceInfo? weakSource = null;
        session.WeakFillDetected += (_, s) => weakSource = s;
        kernel.Stats = new BufferStats { BufferedDurationMs = 0, HasReading = true };   // 上报真实 0
        await session.CheckProactiveFailoverAsync();

        Assert.NotNull(weakSource);   // 判弱灌
        Assert.Equal("http://s.example/a", weakSource?.Url);
    }

    [Fact]
    public async Task 弱灌_未上报不判弱灌()
    {
        // 三备弱灌判定口径：未上报（HasReading=false）不判，防坏数据误报
        var kernel = new FakeKernel();
        var sources = new FakeSourceService();
        sources.Rows.Add(Src(1, "http://s.example/a", 90));
        var session = new L3PlaybackSession(42, kernel, sources, new FakeWatchStats(), TimeProvider.System);
        await session.StartAsync(CancellationToken.None);
        kernel.EmitFirstFrame();

        var fired = false;
        session.WeakFillDetected += (_, _) => fired = true;
        kernel.Stats = new BufferStats { BufferedDurationMs = 0, HasReading = false };   // 未上报
        await session.CheckProactiveFailoverAsync();

        Assert.False(fired);   // 不判弱灌
    }

    [Fact]
    public async Task 手动重试_当前源原样重连不推进队列()
    {
        var (session, kernel, _) = MakeSession("http://s.example/a", "http://s.example/b");
        await session.StartAsync(CancellationToken.None, "http://s.example/a");
        kernel.EmitFirstFrame();

        await session.RebuildSameSourceAsync(CancellationToken.None);

        Assert.Equal(2, kernel.LoadCount);
        Assert.Equal("http://s.example/a", session.CurrentSource?.Url);   // 队列未推进
    }

    /// <summary>装载挂起内核：LoadAsync 挂起直到放行，用于构造「换线在途」的确定性并发窗口。</summary>
    private sealed class GatedKernel : IPlayerKernel
    {
        public int LoadCount;
        private readonly TaskCompletionSource<bool> _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable CS0067 // 测试替身不触发：事件保契约形状
        public event EventHandler<FirstFrameEventArgs>? FirstFrameRendered;
        public event EventHandler<KernelErrorEventArgs>? ErrorOccurred;
        public event EventHandler<BufferingEventArgs>? BufferingChanged;
#pragma warning restore CS0067

        public Task LoadAsync(string url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
        { LoadCount++; return _gate.Task; }
        public Task PlayAsync(CancellationToken ct) => Task.CompletedTask;
        public Task PauseAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<KernelState> GetStateAsync(CancellationToken ct) => Task.FromResult(KernelState.Idle);
        public Task<BufferStats> GetBufferStatsAsync(CancellationToken ct) => Task.FromResult(new BufferStats());

        public void Release() => _gate.TrySetResult(true);
        public void EmitError(string message) => ErrorOccurred?.Invoke(this, new KernelErrorEventArgs { Code = ErrorCode.Internal, Message = message });
    }

    [Fact]
    public async Task 状态迁移事件_前态如实不等于新态()
    {
        // 红-1 回归（vc3 审查修 2026-12-02）：SetState 锁外读 _state 构造事件致 OldState 恒等于 NewState，
        // L4 SourceSwitched 判前态永假（换源打点全断）——断言迁移沿前态如实。
        var kernel = new GatedKernel();
        var sources = new FakeSourceService();
        sources.Rows.Add(Src(1, "http://s.example/a"));
        var session = new L3PlaybackSession(42, kernel, sources, new FakeWatchStats(), TimeProvider.System);
        var events = new List<(PlaybackState Old, PlaybackState New)>();
        session.StateChanged += (_, e) => events.Add((e.OldState, e.NewState));

        var start = session.StartAsync(CancellationToken.None);   // 装载挂起：Idle→Loading 沿先落
        await WaitUntilAsync(() => kernel.LoadCount >= 1);
        kernel.Release();
        await start;

        Assert.Contains(events, e => e.Old == PlaybackState.Idle && e.New == PlaybackState.Loading);
        Assert.All(events, e => Assert.NotEqual(e.Old, e.New));
    }

    [Fact]
    public async Task 起播并发错误_单飞守卫只推进一条换线()
    {
        // 红-2 回归（vc3 审查修 2026-12-02）：起播错误路径原直调 AdvanceToNextSourceAsync 绕过单飞守卫，
        // 换线在途时第二错并发推进 _sourceIndex 致账目交叉——断言守卫按住第二错，只换一线。
        var kernel = new GatedKernel();
        var sources = new FakeSourceService();
        sources.Rows.Add(Src(1, "http://s.example/a"));
        sources.Rows.Add(Src(2, "http://s.example/b"));
        sources.Rows.Add(Src(3, "http://s.example/c"));
        var session = new L3PlaybackSession(42, kernel, sources, new FakeWatchStats(), TimeProvider.System);

        var start = session.StartAsync(CancellationToken.None, "http://s.example/a");   // 点名源起播：装载 a 挂起
        await WaitUntilAsync(() => kernel.LoadCount >= 1);
        kernel.EmitError("第一错");   // 换线任务拿守卫→装载 b 挂起（守卫在途）
        await WaitUntilAsync(() => kernel.LoadCount >= 2);
        kernel.EmitError("第二错");   // 守卫在途：被按住，不交叉推进
        await Task.Delay(100);   // 给第二错一拍处理窗口（守卫按住与否由断言判定）
        kernel.Release();
        await start;

        Assert.Equal(2, kernel.LoadCount);   // 起播 a + 换线 b，第二错未推进
        Assert.Equal("http://s.example/b", session.CurrentSource?.Url);
    }
}
