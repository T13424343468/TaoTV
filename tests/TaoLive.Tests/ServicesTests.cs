extern alias app;
using System.Net;
using System.Text;
using TaoLive.Contracts;
using TaoLive.Services;
using Xunit;
using PlaybackService = app::TaoLive.App.PlaybackService;

namespace TaoLive.Tests;

// ============ 假仓储（内存实现） ============

internal sealed class FakeChannelRepo : IChannelRepository
{
    public List<ChannelEntity> Rows = new();
    private long _id = 1;
    public Task<ChannelEntity?> GetByIdAsync(long id, CancellationToken ct) =>
        Task.FromResult(Rows.FirstOrDefault(c => c.ChannelId == id));
    public Task<IReadOnlyList<ChannelEntity>> GetByCategoryAsync(string cat, CancellationToken ct) =>
        Task.FromResult((IReadOnlyList<ChannelEntity>)Rows.Where(c => c.Category == cat).ToList());
    public Task<ChannelEntity?> FindByNameAsync(string key, CancellationToken ct) =>
        Task.FromResult(Rows.FirstOrDefault(c => ChannelNormalizer.NormalizeKey(c.Name) == key));
    public Task<IReadOnlyList<ChannelEntity>> GetPageAsync(int o, int l, CancellationToken ct) =>
        Task.FromResult((IReadOnlyList<ChannelEntity>)Rows.Skip(o).Take(l).ToList());
    public Task<long> InsertAsync(ChannelEntity e, CancellationToken ct)
    {
        e.ChannelId = _id++;
        Rows.Add(e);
        return Task.FromResult(e.ChannelId);
    }
    public Task UpdateAsync(ChannelEntity e, CancellationToken ct)
    {
        var i = Rows.FindIndex(c => c.ChannelId == e.ChannelId);
        if (i >= 0) Rows[i] = e;
        return Task.CompletedTask;
    }
    public Task SetEnabledAsync(long id, bool en, CancellationToken ct)
    {
        var c = Rows.FirstOrDefault(x => x.ChannelId == id);
        if (c is not null) c.Enabled = en;
        return Task.CompletedTask;
    }
}

internal sealed class FakeFeedRepo : IFeedRepository
{
    public List<FeedEntity> Rows = new();
    private long _id = 1;
    public Task<FeedEntity?> GetByIdAsync(long id, CancellationToken ct) => Task.FromResult(Rows.FirstOrDefault(f => f.FeedId == id));
    public Task<FeedEntity?> FindByUrlAsync(string url, CancellationToken ct) => Task.FromResult(Rows.FirstOrDefault(f => f.Url == url));
    public Task<IReadOnlyList<FeedEntity>> GetAllAsync(CancellationToken ct) => Task.FromResult((IReadOnlyList<FeedEntity>)Rows.ToList());
    public Task<IReadOnlyList<FeedEntity>> GetDueAsync(DateTime now, CancellationToken ct) => Task.FromResult((IReadOnlyList<FeedEntity>)Rows.ToList());
    public Task<long> InsertAsync(FeedEntity e, CancellationToken ct) { e.FeedId = _id++; Rows.Add(e); return Task.FromResult(e.FeedId); }
    public Task UpdateAsync(FeedEntity e, CancellationToken ct) { var i = Rows.FindIndex(f => f.FeedId == e.FeedId); if (i >= 0) Rows[i] = e; return Task.CompletedTask; }
    public Task DeleteAsync(long id, CancellationToken ct) { Rows.RemoveAll(f => f.FeedId == id); return Task.CompletedTask; }
}

internal sealed class FakeSourceRepo : ISourceRepository
{
    public List<SourceEntity> Rows = new();
    private long _id = 1;
    public Task<SourceEntity?> GetByIdAsync(long id, CancellationToken ct) => Task.FromResult(Rows.FirstOrDefault(s => s.SourceId == id));
    public Task<SourceEntity?> FindByUrlAsync(string url, CancellationToken ct) => Task.FromResult(Rows.FirstOrDefault(s => s.Url == url));
    public Task<IReadOnlyList<SourceEntity>> GetByChannelAsync(long ch, CancellationToken ct)
    {
        var ids = new FakeLinkRepo().GetByChannelAsync(ch, ct).Result.Select(l => l.SourceId);
        return Task.FromResult((IReadOnlyList<SourceEntity>)Rows.Where(s => ids.Contains(s.SourceId)).ToList());
    }
    public Task<IReadOnlyList<SourceEntity>> GetDueForProbeAsync(DateTime d, int l, CancellationToken ct) => Task.FromResult((IReadOnlyList<SourceEntity>)Rows.ToList());
    public Task<long> InsertAsync(SourceEntity e, CancellationToken ct) { e.SourceId = _id++; Rows.Add(e); return Task.FromResult(e.SourceId); }
    public Task UpdateStatusAsync(long id, string status, double score, CancellationToken ct)
    {
        var s = Rows.FirstOrDefault(x => x.SourceId == id);
        if (s is not null) { s.Status = status; s.QualityScore = score; s.LastCheckAt = DateTimeOffset.UtcNow.ToString("O"); }
        return Task.CompletedTask;
    }
    public Task SetBlacklistedAsync(long id, bool b, CancellationToken ct) { var s = Rows.FirstOrDefault(x => x.SourceId == id); if (s is not null) s.Blacklisted = b; return Task.CompletedTask; }
    public Task SetTicketKindAsync(long id, string kind, CancellationToken ct) { var s = Rows.FirstOrDefault(x => x.SourceId == id); if (s is not null) s.TicketKind = kind; return Task.CompletedTask; }
    public Task SetLabelAsync(long id, string label, CancellationToken ct) { var s = Rows.FirstOrDefault(x => x.SourceId == id); if (s is not null) s.Label = label; return Task.CompletedTask; }
    public Task DeleteAsync(long id, CancellationToken ct) { Rows.RemoveAll(s => s.SourceId == id); return Task.CompletedTask; }
}

internal sealed class FakeLinkRepo : IChannelSourceRepository
{
    public List<ChannelSourceEntity> Rows = new();
    public Task<IReadOnlyList<ChannelSourceEntity>> GetByChannelAsync(long ch, CancellationToken ct) =>
        Task.FromResult((IReadOnlyList<ChannelSourceEntity>)Rows.Where(l => l.ChannelId == ch).ToList());
    public Task<IReadOnlyList<ChannelSourceEntity>> GetBySourceAsync(long src, CancellationToken ct) =>
        Task.FromResult((IReadOnlyList<ChannelSourceEntity>)Rows.Where(l => l.SourceId == src).ToList());
    public Task LinkAsync(long ch, long src, int p, CancellationToken ct)
    {
        if (!Rows.Any(l => l.ChannelId == ch && l.SourceId == src))
            Rows.Add(new ChannelSourceEntity { ChannelId = ch, SourceId = src, Priority = p });
        return Task.CompletedTask;
    }
    public Task UnlinkAsync(long ch, long src, CancellationToken ct) { Rows.RemoveAll(l => l.ChannelId == ch && l.SourceId == src); return Task.CompletedTask; }
    public Task SetPriorityAsync(long ch, long src, int p, CancellationToken ct)
    {
        var l = Rows.FirstOrDefault(x => x.ChannelId == ch && x.SourceId == src);
        if (l is not null) l.Priority = p;
        return Task.CompletedTask;
    }
    public Task ReplaceChannelSourcesAsync(long ch, IReadOnlyList<(long, int)> links, CancellationToken ct)
    {
        Rows.RemoveAll(l => l.ChannelId == ch);
        foreach (var (src, p) in links) Rows.Add(new ChannelSourceEntity { ChannelId = ch, SourceId = src, Priority = p });
        return Task.CompletedTask;
    }
}

internal sealed class FakeStatsRepo : ISourceStatsRepository
{
    public Dictionary<long, List<SourceStatsEntity>> Rows = new();
    public Task InsertAsync(SourceStatsEntity e, CancellationToken ct)
    {
        if (!Rows.TryGetValue(e.SourceId, out var l)) Rows[e.SourceId] = l = new();
        l.Add(e);
        return Task.CompletedTask;
    }
    public Task<IReadOnlyList<SourceStatsEntity>> GetRecentAsync(long src, int n, CancellationToken ct) =>
        Task.FromResult((IReadOnlyList<SourceStatsEntity>)(Rows.TryGetValue(src, out var l) ? l.TakeLast(n).ToList() : new List<SourceStatsEntity>()));
    public Task TrimAsync(long src, int keep, CancellationToken ct)
    {
        if (Rows.TryGetValue(src, out var l) && l.Count > keep) l.RemoveRange(0, l.Count - keep);
        return Task.CompletedTask;
    }
}

internal sealed class FakeQueueRepo : ISourceProbeQueueRepository
{
    public Dictionary<long, SourceProbeQueueEntity> Rows = new();
    public Task<IReadOnlyList<SourceProbeQueueEntity>> GetDueAsync(DateTime now, int limit, CancellationToken ct)
    {
        var due = Rows.Values
            .Where(q => DateTimeOffset.TryParse(q.DueAt, out var d) && d <= now)
            .OrderBy(q => q.Priority)
            .Take(limit).ToList();
        return Task.FromResult((IReadOnlyList<SourceProbeQueueEntity>)due);
    }
    public Task EnqueueAsync(long src, string dueAt, int p, CancellationToken ct)
    {
        Rows[src] = new SourceProbeQueueEntity { SourceId = src, DueAt = dueAt, Priority = p };
        return Task.CompletedTask;
    }
    public Task DequeueAsync(long src, CancellationToken ct) { Rows.Remove(src); return Task.CompletedTask; }
    public Task SetFailStreakAsync(long src, int streak, CancellationToken ct)
    {
        if (Rows.TryGetValue(src, out var q)) q.FailStreak = streak;
        return Task.CompletedTask;
    }
}

internal sealed class FakeWatchStatsRepo : IWatchStatsRepository
{
    public Dictionary<long, WatchStatsEntity> Rows = new();
    public Task<WatchStatsEntity?> GetByChannelAsync(long ch, CancellationToken ct) =>
        Task.FromResult(Rows.TryGetValue(ch, out var s) ? s : null);
    public Task<IReadOnlyList<WatchStatsEntity>> GetTopHabitAsync(int n, CancellationToken ct) =>
        Task.FromResult((IReadOnlyList<WatchStatsEntity>)Rows.Values.Take(n).ToList());
    public Task RecordWatchAsync(long ch, int seconds, CancellationToken ct)
    {
        if (!Rows.TryGetValue(ch, out var s))
            Rows[ch] = s = new WatchStatsEntity { ChannelId = ch, UpdatedAt = DateTimeOffset.UtcNow.ToString("O") };
        s.WatchCount++;
        s.TotalSeconds += seconds;
        s.LastWatchedAt = DateTimeOffset.UtcNow.ToString("O");
        return Task.CompletedTask;
    }
    public Task UpdateHabitScoreAsync(long ch, double score, CancellationToken ct)
    {
        if (Rows.TryGetValue(ch, out var s)) s.HabitScore = score;
        return Task.CompletedTask;
    }
}

internal sealed class FakeSettingRepo : ISettingRepository
{
    public Dictionary<string, string?> Rows = new();
    public Task<string?> GetAsync(string key, CancellationToken ct) => Task.FromResult(Rows.TryGetValue(key, out var v) ? v : null);
    public Task SetAsync(string key, string? value, CancellationToken ct) { Rows[key] = value; return Task.CompletedTask; }
    public Task<IReadOnlyList<SettingEntity>> GetAllAsync(CancellationToken ct) =>
        Task.FromResult((IReadOnlyList<SettingEntity>)Rows.Select(kv => new SettingEntity { Key = kv.Key, Value = kv.Value }).ToList());
}

internal sealed class FakeEpgRepo : IEpgRepository
{
    public Dictionary<long, List<EpgEntity>> Rows = new();
    public Task<IReadOnlyList<EpgEntity>> GetByChannelAsync(long ch, DateTime from, DateTime to, CancellationToken ct) =>
        Task.FromResult((IReadOnlyList<EpgEntity>)(Rows.TryGetValue(ch, out var l) ? l : new List<EpgEntity>()));
    public Task<EpgEntity?> GetCurrentAsync(long ch, DateTime now, CancellationToken ct) =>
        Task.FromResult(Rows.TryGetValue(ch, out var l)
            ? l.FirstOrDefault(e => DateTimeOffset.Parse(e.StartTime) <= now && DateTimeOffset.Parse(e.EndTime) > now)
            : null);
    public Task ReplaceChannelAsync(long ch, IReadOnlyList<EpgEntity> programs, CancellationToken ct)
    {
        Rows[ch] = programs.ToList();
        return Task.CompletedTask;
    }
}

internal sealed class FakeResourceRepo : IResourceRepository
{
    public Dictionary<string, ResourceEntity> Rows = new();
    public Task<ResourceEntity?> GetByKeyAsync(string key, CancellationToken ct) => Task.FromResult(Rows.TryGetValue(key, out var r) ? r : null);
    public Task UpsertAsync(ResourceEntity e, CancellationToken ct) { Rows[e.ResKey] = e; return Task.CompletedTask; }
    public Task<IReadOnlyList<ResourceEntity>> GetAllAsync(CancellationToken ct) => Task.FromResult((IReadOnlyList<ResourceEntity>)Rows.Values.ToList());
}

internal sealed class FakeDbInit : IDatabaseInitializer
{
    public int SeedCalls;
    public Task<bool> EnsureDatabaseAsync(CancellationToken ct) => Task.FromResult(false);
    public Task SeedBuiltinAsync(CancellationToken ct) { SeedCalls++; return Task.CompletedTask; }
}

internal sealed class FakeGate : IResourceGate, ProbeScheduler.IProbeNetworkReporter
{
    public bool Allow = true;
    public bool PlaybackActive;
    public long WaterMs;
    public bool IsWeakNetwork => !Allow;
    public bool TryAcquire(string purpose, out IDisposable lease) { lease = new L(); return Allow; }
    private sealed class L : IDisposable { public void Dispose() { } }
    public void Report(bool success, int latencyMs) { }
    public void SetPlaybackActive(bool active) => PlaybackActive = active;
    public bool IsPlaybackActive => PlaybackActive;
    public void SetPlaybackWaterMs(long bufferedMs, long targetMs) { WaterMs = bufferedMs; TargetMs = targetMs; }
    public long TargetMs; // 2026-12-16 八刀之一（老板令）：接口新增只读水位/目标属性，测试桩按账直读
    public bool PlaybackHealthy => !PlaybackActive || WaterMs >= 1;
    public long PlaybackWaterMs => WaterMs;
    public long PlaybackTargetMs => TargetMs;
}

/// <summary>假 HTTP：按 URL 字典响应；支持 404 / 异常（超时）。</summary>
internal sealed class FakeHttpHandler : HttpMessageHandler
{
    public Dictionary<string, (HttpStatusCode Code, string Content)> Responses = new();
    public HashSet<string> TimeoutUrls = new();
    public int HeadCalls;
    public int GetCalls;
    public List<string> RequestedUrls = new();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.ToString();
        RequestedUrls.Add(url);
        if (request.Method == HttpMethod.Head) HeadCalls++; else GetCalls++;
        if (TimeoutUrls.Contains(url))
            throw new TaskCanceledException("timeout");
        var (code, content) = Responses.TryGetValue(url, out var r) ? r : (HttpStatusCode.NotFound, "");
        var resp = new HttpResponseMessage(code) { Content = new StringContent(content, Encoding.UTF8) };
        return Task.FromResult(resp);
    }
}

internal static class TestEnv
{
    public static (FeedSyncService Svc, FakeFeedRepo Feeds, FakeChannelRepo Channels, FakeSourceRepo Sources, FakeLinkRepo Links, FakeEpgRepo Epg)
        MakeFeedSync(FakeHttpHandler handler, FakeGate? gate = null)
    {
        var feeds = new FakeFeedRepo();
        var channels = new FakeChannelRepo();
        var sources = new FakeSourceRepo();
        var links = new FakeLinkRepo();
        var epg = new FakeEpgRepo();
        var svc = new FeedSyncService(feeds, channels, sources, links, epg, new FakeDbInit(),
            new HttpClient(handler), gate ?? new FakeGate());
        return (svc, feeds, channels, sources, links, epg);
    }
}

// ============ 测试 ============

public class FeedSyncTests
{
    [Fact]
    public async Task 归一合并去重_同名频道与同URL源不重复入库()
    {
        var handler = new FakeHttpHandler();
        var (svc, feeds, channels, sources, links, _) = TestEnv.MakeFeedSync(handler);
        var feedId = await svc.AddFeedAsync("测试源", "http://feed.example/list", "txt", CancellationToken.None);
        handler.Responses["http://feed.example/list"] = (HttpStatusCode.OK,
            "cctv-1,http://src.example/1\nCCTV1 ,http://src.example/1\ncctv1,http://src.example/2\n");

        await svc.SyncFeedAsync(feedId, CancellationToken.None);

        var channel = Assert.Single(channels.Rows);
        Assert.Equal("CCTV-1", channel.Name);           // 别名归位
        Assert.Equal(2, sources.Rows.Count);            // 同 URL 去重，不同 URL 各一条
        Assert.Equal(2, links.Rows.Count(l => l.ChannelId == channel.ChannelId));
        Assert.Equal(SyncStatus.Ok, feeds.Rows[0].LastSyncStatus);
    }

    [Fact]
    public async Task 用户停用频道不随源更新复活()
    {
        var handler = new FakeHttpHandler();
        var (svc, feeds, channels, _, _, _) = TestEnv.MakeFeedSync(handler);
        var feedId = await svc.AddFeedAsync("源", "http://feed.example/l", "txt", CancellationToken.None);
        await channels.InsertAsync(new ChannelEntity
        {
            Name = "CCTV-1", Origin = ChannelOrigin.Builtin, Enabled = false,
            CreatedAt = "2026-12-01T00:00:00Z", UpdatedAt = "2026-12-01T00:00:00Z",
        }, CancellationToken.None);
        handler.Responses["http://feed.example/l"] = (HttpStatusCode.OK, "CCTV-1,http://src.example/9\n");

        await svc.SyncFeedAsync(feedId, CancellationToken.None);

        Assert.True(channels.Rows.Single(c => c.Name == "CCTV-1").Enabled == false);
    }

    [Fact]
    public async Task 空清单不覆盖本地_状态仍记成功()
    {
        var handler = new FakeHttpHandler();
        var (svc, feeds, channels, _, _, _) = TestEnv.MakeFeedSync(handler);
        var feedId = await svc.AddFeedAsync("源", "http://feed.example/e", "txt", CancellationToken.None);
        handler.Responses["http://feed.example/e"] = (HttpStatusCode.OK, "# comment\n\n");

        await svc.SyncFeedAsync(feedId, CancellationToken.None);

        Assert.Empty(channels.Rows);
        Assert.Equal(SyncStatus.Ok, feeds.Rows[0].LastSyncStatus);
    }

    [Fact]
    public async Task 刷新失败记失败并指数退避()
    {
        var handler = new FakeHttpHandler();
        var (svc, feeds, _, _, _, _) = TestEnv.MakeFeedSync(handler);
        var feedId = await svc.AddFeedAsync("源", "http://feed.example/x", "txt", CancellationToken.None);
        handler.TimeoutUrls.Add("http://feed.example/x");

        await svc.SyncFeedAsync(feedId, CancellationToken.None);

        var feed = feeds.Rows[0];
        Assert.Equal(SyncStatus.Fail, feed.LastSyncStatus);
        Assert.Equal(1, feed.FailCount);
        var doubled = FeedSyncService.EffectiveInterval(feed);
        Assert.Equal(TimeSpan.FromHours(48), doubled);   // 24h × 2^1
    }

    [Fact]
    public async Task 内置源拒绝删除()
    {
        var handler = new FakeHttpHandler();
        var (svc, feeds, _, _, _, _) = TestEnv.MakeFeedSync(handler);
        await feeds.InsertAsync(new FeedEntity { Name = "内置官方源", Url = "http://builtin", Kind = FeedKind.Builtin }, CancellationToken.None);

        await Assert.ThrowsAsync<TaoLiveException>(() => svc.RemoveFeedAsync(feeds.Rows[0].FeedId, CancellationToken.None));
    }

    [Fact]
    public async Task M3U与JSON与XMLTV解析()
    {
        var m3u = FeedParser.Parse("#EXTM3U\n#EXTINF:-1 tvg-logo=\"http://l/1.png\",CCTV-1\nhttp://src.example/1.m3u8\n", "auto");
        Assert.Single(m3u.Channels);
        Assert.Equal("CCTV-1", m3u.Channels[0].Name);
        Assert.Equal("http://l/1.png", m3u.Channels[0].Logo);

        var json = FeedParser.Parse("""[{"name":"湖南卫视","url":"http://src.example/2.m3u8","logo":"http://l/2.png"}]""", "auto");
        Assert.Single(json.Channels);

        var xmltv = FeedParser.Parse("""
            <?xml version="1.0" encoding="UTF-8"?>
            <tv>
              <channel id="cctv1"><display-name>CCTV-1</display-name></channel>
              <programme channel="cctv1" start="20261201120000 +0800" stop="20261201130000 +0800">
                <title>新闻联播</title>
              </programme>
            </tv>
            """, "auto");
        var prog = Assert.Single(xmltv.Programs);
        Assert.Equal("CCTV-1", prog.ChannelName);
        Assert.Equal("新闻联播", prog.Program.Title);
        Assert.Equal(4, prog.Program.StartTime.Hour);   // +0800 → UTC 04:00
    }
}

public class ProbeSchedulerTests
{
    private static (ProbeScheduler Svc, FakeSourceRepo Sources, FakeQueueRepo Queue, FakeStatsRepo Stats, FakeHttpHandler Handler, FakeGate Gate)
        Make()
    {
        var sources = new FakeSourceRepo();
        var queue = new FakeQueueRepo();
        var stats = new FakeStatsRepo();
        var handler = new FakeHttpHandler();
        var gate = new FakeGate();
        var svc = new ProbeScheduler(sources, queue, stats, gate, new HttpClient(handler), reporter: (gate as ProbeScheduler.IProbeNetworkReporter));
        return (svc, sources, queue, stats, handler, gate);
    }

    private static async Task<SourceEntity> AddSourceAsync(FakeSourceRepo sources, FakeQueueRepo queue, string url)
    {
        var s = new SourceEntity { Url = url, SourceType = SourceType.Hls, CreatedAt = "2026-12-01T00:00:00Z" };
        s.SourceId = await sources.InsertAsync(s, CancellationToken.None);
        await queue.EnqueueAsync(s.SourceId, DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O"), 0, CancellationToken.None);
        return s;
    }

    [Fact]
    public async Task 永久类连续三次失败判死不拉黑_指数退避重探()
    {
        // 老板 2026-12-06 令「探活不拉黑」：失败只记 Dead+指数退避重探，永不写拉黑（原拉黑契约作废）
        var (svc, sources, queue, stats, handler, _) = Make();
        svc.MinGapPerOrigin = TimeSpan.Zero;   // 同源拉开不参与本用例（循环内连探同主机）
        var src = await AddSourceAsync(sources, queue, "http://src.example/dead");

        for (var i = 0; i < 3; i++)
        {
            await svc.RunDueAsync(CancellationToken.None);
            // 失败后重新入队（立即到期）模拟下轮
            if (queue.Rows.ContainsKey(src.SourceId))
                queue.Rows[src.SourceId].DueAt = DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O");
        }

        Assert.Equal(SourceStatus.Dead, src.Status);
        Assert.False(src.Blacklisted);                       // 探活不拉黑（新契约）
        Assert.True(queue.Rows.ContainsKey(src.SourceId));   // 指数退避重探在队
    }

    [Fact]
    public async Task 可自愈类失败不拉黑_降频重探()
    {
        var (svc, sources, queue, stats, handler, _) = Make();
        var src = await AddSourceAsync(sources, queue, "http://src.example/timeout");
        handler.TimeoutUrls.Add("http://src.example/timeout");

        await svc.RunDueAsync(CancellationToken.None);

        Assert.False(src.Blacklisted);
        Assert.Equal(SourceStatus.Dead, src.Status);
        Assert.Equal(1, queue.Rows[src.SourceId].FailStreak);
    }

    [Fact]
    public async Task 探活成功解黑并进复探队列()
    {
        var (svc, sources, queue, stats, handler, _) = Make();
        var src = await AddSourceAsync(sources, queue, "http://src.example/ok");
        src.Blacklisted = true;
        handler.Responses["http://src.example/ok"] = (HttpStatusCode.OK, "");

        await svc.RunDueAsync(CancellationToken.None);

        Assert.False(src.Blacklisted);
        Assert.Equal(SourceStatus.Ok, src.Status);
        Assert.True(src.QualityScore > 0);
        // 活源复探（老板 2026-12-02 令）：成功后重新入队，到期时刻≈5 分钟后（含抖动），不探一次就丢
        Assert.True(queue.Rows.ContainsKey(src.SourceId));
        Assert.True(DateTimeOffset.Parse(queue.Rows[src.SourceId].DueAt) > DateTimeOffset.UtcNow.AddMinutes(4));
    }

    [Fact]
    public async Task 同源探活拉开_同主机第二轮让路()
    {
        var (svc, sources, queue, stats, handler, _) = Make();
        handler.Responses["http://src.example/a"] = (HttpStatusCode.OK, "");
        handler.Responses["http://src.example/b"] = (HttpStatusCode.OK, "");
        var a = await AddSourceAsync(sources, queue, "http://src.example/a");
        var b = await AddSourceAsync(sources, queue, "http://src.example/b");

        await svc.RunDueAsync(CancellationToken.None);   // 一轮：同主机只探一个，另一个让路

        Assert.Equal(1, handler.HeadCalls);              // 只发一次探活
        Assert.True(queue.Rows.ContainsKey(b.SourceId)); // 同源第二个原样保留，下轮再探
    }

    [Fact]
    public async Task 播放高峰探活让路_队列原样保留()
    {
        var (svc, sources, queue, stats, handler, gate) = Make();
        var src = await AddSourceAsync(sources, queue, "http://src.example/busy");
        gate.Allow = false;

        await svc.RunDueAsync(CancellationToken.None);

        Assert.Equal(0, handler.HeadCalls);                  // 未发探活请求
        Assert.True(queue.Rows.ContainsKey(src.SourceId));   // 队列原样保留
    }

    // ---------- 分片实拉测速（老板 2026-12-02 令「4项马上铺开设计落码真接线」）----------

    [Fact]
    public async Task 探活成功实拉测速落库()
    {
        var (svc, sources, queue, stats, handler, _) = Make();
        var src = await AddSourceAsync(sources, queue, "http://src.example/live.ts");
        handler.Responses["http://src.example/live.ts"] = (HttpStatusCode.OK, new string('x', 4096));

        await svc.RunDueAsync(CancellationToken.None);

        var stat = Assert.Single(stats.Rows[src.SourceId]);
        Assert.True(stat.Success);
        Assert.NotNull(stat.SpeedKbps);          // 成功源必带速度样本
        Assert.True(stat.SpeedKbps > 0);
    }

    [Fact]
    public async Task HLS清单源测速实拉首分片()
    {
        var (svc, sources, queue, stats, handler, _) = Make();
        var src = await AddSourceAsync(sources, queue, "http://src.example/live.m3u8");
        handler.Responses["http://src.example/live.m3u8"] = (HttpStatusCode.OK, "#EXTM3U\n#EXTINF:-1,\nseg1.ts\n");
        handler.Responses["http://src.example/seg1.ts"] = (HttpStatusCode.OK, new string('y', 8192));

        await svc.RunDueAsync(CancellationToken.None);

        var stat = Assert.Single(stats.Rows[src.SourceId]);
        Assert.NotNull(stat.SpeedKbps);          // 清单只有几 KB，速度样本必须来自首分片
        Assert.Contains("http://src.example/seg1.ts", handler.RequestedUrls);   // 相对分片按清单地址归一
    }

    [Fact]
    public async Task 测速节流_复测窗口内不重复实拉()
    {
        var (svc, sources, queue, stats, handler, _) = Make();
        var src = await AddSourceAsync(sources, queue, "http://src.example/fresh.ts");
        handler.Responses["http://src.example/fresh.ts"] = (HttpStatusCode.OK, new string('z', 4096));

        await svc.RunDueAsync(CancellationToken.None);
        Assert.Equal(1, handler.GetCalls);       // 首轮：探活 HEAD + 测速 GET 各一
        queue.Rows[src.SourceId].DueAt = DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O");
        await svc.RunDueAsync(CancellationToken.None);
        Assert.Equal(1, handler.GetCalls);       // 复测窗口内有新鲜样本：只探活不再实拉
    }

    [Fact]
    public async Task 测速失败不改判死活_只缺速度样本()
    {
        var (svc, sources, queue, stats, handler, _) = Make();
        var src = await AddSourceAsync(sources, queue, "http://src.example/noseg.m3u8");
        handler.Responses["http://src.example/noseg.m3u8"] = (HttpStatusCode.OK, "#EXTM3U\n#EXTINF:-1,\n");   // 清单无分片行

        await svc.RunDueAsync(CancellationToken.None);

        var stat = Assert.Single(stats.Rows[src.SourceId]);
        Assert.True(stat.Success);               // 探活成功结论不被测速失败推翻
        Assert.Null(stat.SpeedKbps);             // 只缺速度样本
        Assert.Equal(SourceStatus.Ok, src.Status);
    }

    [Fact]
    public async Task 播放水位掉线测速开拉前让路_只缺样本()
    {
        var (svc, sources, queue, stats, handler, gate) = Make();
        var src = await AddSourceAsync(sources, queue, "http://src.example/busy.ts");
        handler.Responses["http://src.example/busy.ts"] = (HttpStatusCode.OK, new string('x', 4096));
        gate.PlaybackActive = true;   // 播放中
        gate.WaterMs = 0;             // 水位掉线 → 播放不健康

        await svc.RunDueAsync(CancellationToken.None);

        var stat = Assert.Single(stats.Rows[src.SourceId]);
        Assert.True(stat.Success);               // 探活结论不受影响
        Assert.Null(stat.SpeedKbps);             // 开拉前让路，只缺样本
        Assert.Equal(0, handler.GetCalls);       // 实拉一次都没发，带宽全归播放
        Assert.Equal(SourceStatus.Ok, src.Status);
    }

    [Fact]
    public async Task 测速实拉中途播放掉线立即收手让路()
    {
        var gate = new FakeGate();
        var sources = new FakeSourceRepo();
        var queue = new FakeQueueRepo();
        var stats = new FakeStatsRepo();
        var handler = new GateCutOnReadHandler(gate);
        var svc = new ProbeScheduler(sources, queue, stats, gate, new HttpClient(handler), reporter: gate);
        var src = await AddSourceAsync(sources, queue, "http://src.example/mid.ts");

        await svc.RunDueAsync(CancellationToken.None);

        var stat = Assert.Single(stats.Rows[src.SourceId]);
        Assert.True(stat.Success);               // 探活结论不受影响
        Assert.Null(stat.SpeedKbps);             // 中途收手，只缺样本
        Assert.Equal(SourceStatus.Ok, src.Status);
    }

    /// <summary>测速 GET 返回大内容流，流首次被读时模拟播放水位掉线——验证逐块核闸中途收手。</summary>
    private sealed class GateCutOnReadHandler : HttpMessageHandler
    {
        private readonly FakeGate _gate;
        public GateCutOnReadHandler(FakeGate gate) => _gate = gate;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Head)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("") });
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new GateCutStream(_gate, 64 * 1024)) };
            return Task.FromResult(resp);
        }
    }

    /// <summary>定长假分片流：首次 Read 时把播放水位打到掉线，后续读继续供数。</summary>
    private sealed class GateCutStream : Stream
    {
        private readonly FakeGate _gate;
        private long _left;
        public GateCutStream(FakeGate gate, long length) { _gate = gate; _left = length; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _left;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_left == 64 * 1024) { _gate.PlaybackActive = true; _gate.WaterMs = 0; }   // 首读即播放掉线
            if (_left <= 0) return 0;
            var n = (int)Math.Min(count, _left);
            _left -= n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public void 质量分_实测吞吐纳入评分()
    {
        var lat = new SourceStatsEntity { Success = true, LatencyMs = 100 };
        var noSpeed = ProbeScheduler.ComputeQualityScore([lat]);
        var fast = ProbeScheduler.ComputeQualityScore(
            [lat, new SourceStatsEntity { Success = true, LatencyMs = 100, SpeedKbps = 5000 }]);
        var slow = ProbeScheduler.ComputeQualityScore(
            [lat, new SourceStatsEntity { Success = true, LatencyMs = 100, SpeedKbps = 250 }]);

        Assert.True(fast > noSpeed);   // 满速样本抬分
        Assert.True(slow < noSpeed);   // 低速样本压分
        // 无样本维持原时延口径：成功率 60 + 时延分 40
        Assert.Equal(60 + Math.Clamp(1 - 100 / 3000.0, 0, 1) * 40, noSpeed, 6);
    }

    // ---------- 真直播判定（老板 2026-12-02 竞品机制拍板：ENDLIST 假直播清退）----------

    [Fact]
    public async Task ENDLIST假直播改判失败清退()
    {
        var (svc, sources, queue, stats, handler, _) = Make();
        svc.MinGapPerOrigin = TimeSpan.Zero;
        var src = await AddSourceAsync(sources, queue, "http://src.example/card.m3u8");
        handler.Responses["http://src.example/card.m3u8"] =
            (HttpStatusCode.OK, "#EXTM3U\n#EXTINF:-1,\ntestcard.ts\n#EXT-X-ENDLIST\n");

        await svc.RunDueAsync(CancellationToken.None);

        var stat = Assert.Single(stats.Rows[src.SourceId]);
        Assert.False(stat.Success);              // 连通再好也不算活源
        Assert.Equal(FailReason.FakeLive, stat.FailReason);
        Assert.Equal(SourceStatus.Dead, src.Status);
        Assert.Equal(1, queue.Rows[src.SourceId].FailStreak);   // 永久类，连着 3 轮即拉黑
        Assert.Null(stat.SpeedKbps);             // 假直播不测速
    }

    [Fact]
    public async Task ENDLIST假直播判永久类失败_不拉黑退避重探()
    {
        // 老板 2026-12-06 令「探活不拉黑」：假直播按永久类失败记 Dead，不拉黑（原清退契约作废）
        var (svc, sources, queue, stats, handler, _) = Make();
        svc.MinGapPerOrigin = TimeSpan.Zero;
        var src = await AddSourceAsync(sources, queue, "http://src.example/vod.m3u8");
        handler.Responses["http://src.example/vod.m3u8"] =
            (HttpStatusCode.OK, "#EXTM3U\n#EXT-X-ENDLIST\n");

        for (var i = 0; i < 3; i++)
        {
            await svc.RunDueAsync(CancellationToken.None);
            if (queue.Rows.ContainsKey(src.SourceId))
                queue.Rows[src.SourceId].DueAt = DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O");
        }

        Assert.Equal(SourceStatus.Dead, src.Status);
        Assert.False(src.Blacklisted);                       // 探活不拉黑（新契约）
        Assert.True(queue.Rows.ContainsKey(src.SourceId));   // 指数退避重探在队
    }

    [Fact]
    public async Task 无ENDLIST真直播清单不误杀()
    {
        var (svc, sources, queue, stats, handler, _) = Make();
        var src = await AddSourceAsync(sources, queue, "http://src.example/real.m3u8");
        handler.Responses["http://src.example/real.m3u8"] =
            (HttpStatusCode.OK, "#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:1024\n#EXTINF:-1,\nseg.ts\n");

        await svc.RunDueAsync(CancellationToken.None);

        var stat = Assert.Single(stats.Rows[src.SourceId]);
        Assert.True(stat.Success);               // 真直播清单照常活
        Assert.NotEqual(FailReason.FakeLive, stat.FailReason);
        Assert.Equal(SourceStatus.Ok, src.Status);
    }
}

public class WatchStatsTests
{
    [Fact]
    public async Task 习惯分计算与Top排序_异常窗口丢弃()
    {
        var repo = new FakeWatchStatsRepo();
        var svc = new WatchStatsService(repo);

        await svc.RecordAsync(1, 3600, CancellationToken.None);
        await svc.RecordAsync(1, 3600, CancellationToken.None);
        await svc.RecordAsync(2, 600, CancellationToken.None);
        await svc.RecordAsync(3, -5, CancellationToken.None);      // 负值丢弃
        await svc.RecordAsync(4, 999999, CancellationToken.None);  // 超上限丢弃

        var top = await svc.GetTopHabitChannelsAsync(10, CancellationToken.None);
        Assert.Equal(new long[] { 1, 2 }, top);                    // 3/4 未记账
        var s1 = repo.Rows[1];
        Assert.InRange(s1.HabitScore, 0, 100);
        Assert.True(s1.HabitScore > repo.Rows[2].HabitScore);      // 看得多分高
    }

    [Fact]
    public async Task 时间跳变钳制_未来时间按零衰减()
    {
        var repo = new FakeWatchStatsRepo();
        var svc = new WatchStatsService(repo);
        await repo.RecordWatchAsync(1, 1800, CancellationToken.None);
        repo.Rows[1].LastWatchedAt = DateTimeOffset.UtcNow.AddDays(3).ToString("O");   // 未来时间（时钟跳变）

        var score = svc.ComputeHabitScore(repo.Rows[1], DateTimeOffset.UtcNow);
        Assert.InRange(score, 0, 100);
    }
}

public class ResourceGateTests
{
    [Fact]
    public void 播放高峰非播放类动作让路()
    {
        var gate = new ResourceGate();
        gate.SetPlaybackActive(true);
        Assert.False(gate.TryAcquire("probe", out _));
        gate.SetPlaybackActive(false);
        Assert.True(gate.TryAcquire("probe", out var lease));
        lease.Dispose();
    }

    [Fact]
    public void 弱网档位按探活失败率判定()
    {
        var gate = new ResourceGate();
        for (var i = 0; i < 6; i++)
            gate.Report(i >= 4, 100);   // 4/6 失败 > 50%（i=0..3 为失败）
        Assert.True(gate.IsWeakNetwork);
        Assert.False(gate.TryAcquire("probe", out _));
    }

    [Fact]
    public void 串行化_同类动作同时只放一个()
    {
        var gate = new ResourceGate();
        Assert.True(gate.TryAcquire("probe", out var l1));
        Assert.False(gate.TryAcquire("probe", out _));
        l1.Dispose();
        Assert.True(gate.TryAcquire("probe", out _));
    }

    [Fact]
    public void 播放期水位中线以上放行后台()
    {
        var gate = new ResourceGate();
        gate.SetPlaybackActive(true);
        // 无水位读数：宁可不扰播放，按不健康拦
        Assert.False(gate.PlaybackHealthy);
        Assert.False(gate.TryAcquire("probe", out _));
        // 水位中线（目标一半）以下：拦
        gate.SetPlaybackWaterMs(10_000, 30_000);
        Assert.False(gate.PlaybackHealthy);
        Assert.False(gate.TryAcquire("probe", out _));
        // 水位中线以上：放行（老板 2026-12-02 令：不只探活，预取预热同样过闸）
        gate.SetPlaybackWaterMs(15_000, 30_000);
        Assert.True(gate.PlaybackHealthy);
        Assert.True(gate.TryAcquire("probe", out var lease));
        lease.Dispose();
    }

    [Fact]
    public void 停播清水位_资源闸回无播放口径()
    {
        var gate = new ResourceGate();
        gate.SetPlaybackActive(true);
        gate.SetPlaybackWaterMs(20_000, 30_000);
        gate.SetPlaybackActive(false);
        Assert.True(gate.PlaybackHealthy);   // 无播放放行
        Assert.True(gate.TryAcquire("probe", out _));
        // 再起播：旧水位已清，按无读数拦
        gate.SetPlaybackActive(true);
        Assert.False(gate.PlaybackHealthy);
    }
}

public class SettingsEpgTests
{
    [Fact]
    public async Task 设置非法值回默认_写入非法抛错()
    {
        var repo = new FakeSettingRepo();
        var svc = new SettingsService(repo);
        await repo.SetAsync("cache_quota_mb", "99999999", CancellationToken.None);   // 越界
        Assert.Equal("512", await svc.GetAsync("cache_quota_mb", CancellationToken.None));
        await Assert.ThrowsAsync<TaoLiveException>(() => svc.SetAsync("cache_quota_mb", "abc", CancellationToken.None));
    }

    [Fact]
    public async Task 节目单取当前正在播节目()
    {
        var repo = new FakeEpgRepo();
        var svc = new EpgService(repo);
        var now = DateTimeOffset.UtcNow;
        await repo.ReplaceChannelAsync(1, new List<EpgEntity>
        {
            new() { ChannelId = 1, StartTime = now.AddMinutes(-30).ToString("O"), EndTime = now.AddMinutes(30).ToString("O"), Title = "正在播", UpdatedAt = now.ToString("O") },
            new() { ChannelId = 1, StartTime = now.AddMinutes(30).ToString("O"), EndTime = now.AddMinutes(90).ToString("O"), Title = "下一档", UpdatedAt = now.ToString("O") },
        }, CancellationToken.None);

        var current = await svc.GetCurrentProgramAsync(1, CancellationToken.None);
        Assert.Equal("正在播", current!.Title);
        var all = await svc.GetProgramsAsync(1, CancellationToken.None);
        Assert.Equal(2, all.Count);
        Assert.True(all[0].StartTime <= all[1].StartTime);   // 按开始时间排序
    }
}

// ============ 点名源播放（老板令 12-02 19:2x 展开选源，PC 端同步批） ============

internal sealed class FakeSessionManagerForPin : ISessionManager
{
    public List<(long ChannelId, string? PinUrl)> Calls = new();
    public IPlaybackSession? Current { get; } = null;
#pragma warning disable CS0067 // 桩件不派发会话事件，仅记录调用
    public event EventHandler<SessionEventArgs>? SessionChanged;
#pragma warning restore CS0067
    public Task<IPlaybackSession> StartOrSwitchAsync(long channelId, CancellationToken ct, string? pinUrl = null)
    {
        Calls.Add((channelId, pinUrl));
        return Task.FromResult<IPlaybackSession>(new FakePinSession());
    }
    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;

    private sealed class FakePinSession : IPlaybackSession
    {
        public long ChannelId => 0;
        public PlaybackState State => PlaybackState.Idle;
        public SourceInfo? CurrentSource => null;
        public SourceInfo? OnScreenSource => null;
        public Task RequestRecoveryAsync(RecoveryReason reason, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

internal sealed class FakeSourceServiceForPin : ISourceService
{
    public List<SourceInfo> Rows = new();
    public Task<IReadOnlyList<SourceInfo>> GetSourcesAsync(long channelId, CancellationToken ct) =>
        Task.FromResult((IReadOnlyList<SourceInfo>)Rows.ToList());
    public Task<SourceInfo> AddSourceAsync(long channelId, string url, string sourceType, CancellationToken ct) =>
        Task.FromResult(Rows[0]);
    public Task RemoveSourceAsync(long channelId, long sourceId, CancellationToken ct) => Task.CompletedTask;
    public Task ProbeAsync(long sourceId, CancellationToken ct) => Task.CompletedTask;
    public Task SetPriorityAsync(long channelId, long sourceId, int priority, CancellationToken ct) => Task.CompletedTask;
}

public class PlaybackSourcePinTests
{
    private static (PlaybackService Svc, FakeSessionManagerForPin Sessions, FakeSourceServiceForPin Sources) Make()
    {
        var sessions = new FakeSessionManagerForPin();
        var sources = new FakeSourceServiceForPin
        {
            Rows =
            {
                new SourceInfo(11, "http://a/1.m3u8", "hls", null, "ok", 90, 1),
                new SourceInfo(12, "http://b/2.m3u8", "hls", null, "ok", 80, 2),
            }
        };
        return (new PlaybackService(sessions, sources), sessions, sources);
    }

    [Fact]
    public async Task 点名存在的源_钉该源URL起播()
    {
        var (svc, sessions, _) = Make();
        await svc.PlaySourceAsync(7, 12, CancellationToken.None);
        var call = Assert.Single(sessions.Calls);
        Assert.Equal(7, call.ChannelId);
        Assert.Equal("http://b/2.m3u8", call.PinUrl);   // 钉住点名线
    }

    [Fact]
    public async Task 点名不存在的源_回退自动选()
    {
        var (svc, sessions, _) = Make();
        await svc.PlaySourceAsync(7, 999, CancellationToken.None);
        var call = Assert.Single(sessions.Calls);
        Assert.Equal(7, call.ChannelId);
        Assert.Null(call.PinUrl);                        // 回退评分自动选，不抛给界面层
    }

    [Fact]
    public async Task 普通换台_不带钉()
    {
        var (svc, sessions, _) = Make();
        await svc.PlayAsync(7, CancellationToken.None);
        var call = Assert.Single(sessions.Calls);
        Assert.Null(call.PinUrl);
    }
}
