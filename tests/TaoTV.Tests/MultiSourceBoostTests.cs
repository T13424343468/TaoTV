extern alias l3session;

using Xunit;
using Playback = TaoLive.Playback;
using L3Contracts = TaoLive.Contracts;
using L3Standby = l3session::TaoLive.Session.Standby;

namespace TaoTV.Tests;

/// <summary>
/// 多源叠加加速回归（定稿六条，老板 2026-12-03 拍板）：共享段库进水/取水/过期/总闸、
/// 跨源 PROGRAM-DATE-TIME 对齐取水、共享水代理清单改写与按序取水（URL 命中→PDT 对齐→按需回源）。
/// 抓取走脚本化假账（不真联网）；总闸账用 try/finally 还原，防串测试。
/// </summary>
public class MultiSourceBoostTests
{
    private static void UsingMaster(bool on, Action body)
    {
        var old = L3Standby.SharedSegmentLibrary.MasterEnabled;
        L3Standby.SharedSegmentLibrary.MasterEnabled = on;
        try { body(); }
        finally { L3Standby.SharedSegmentLibrary.MasterEnabled = old; L3Standby.SharedSegmentLibrary.Shared.Clear(); }
    }

    private static async Task UsingMasterAsync(bool on, Func<Task> body)
    {
        var old = L3Standby.SharedSegmentLibrary.MasterEnabled;
        L3Standby.SharedSegmentLibrary.MasterEnabled = on;
        try { await body(); }
        finally { L3Standby.SharedSegmentLibrary.MasterEnabled = old; L3Standby.SharedSegmentLibrary.Shared.Clear(); }
    }

    private static L3Contracts.SourceInfo Src(string url) => new(
        SourceId: Random.Shared.NextInt64(1, long.MaxValue),
        Url: url,
        SourceType: "hls",
        Headers: null,
        Status: "ok",
        QualityScore: 100,
        Priority: 1);

    [Fact]
    public void Deposit_Take_SameUrlHit()
    {
        UsingMaster(true, () =>
        {
            var lib = new L3Standby.SharedSegmentLibrary();
            lib.Deposit("http://x/seg1.ts", [1, 2, 3], 4_000);
            Assert.True(lib.TryTake("http://x/seg1.ts", out var data));
            Assert.Equal(3, data.Length);
            Assert.Equal(3, lib.ServedBytes);
            Assert.Equal(1, lib.ServedCount);
        });
    }

    [Fact]
    public void MasterOff_LibraryInert()
    {
        UsingMaster(false, () =>
        {
            var lib = new L3Standby.SharedSegmentLibrary();
            lib.Deposit("http://x/seg1.ts", [1, 2, 3], 4_000);
            Assert.False(lib.TryTake("http://x/seg1.ts", out _));
            Assert.Equal(0, lib.DepositedBytes);   // 关=不进不出，回单链路
        });
    }

    [Fact]
    public void ExpiredEntries_NotServed()
    {
        UsingMaster(true, () =>
        {
            // 假钟：入库后拨过存活窗（90 秒）
            var clock = new FakeClock();
            var lib = new L3Standby.SharedSegmentLibrary(clock);
            lib.Deposit("http://x/seg1.ts", [1], 4_000);
            clock.AdvanceMs(L3Standby.SharedSegmentLibrary.EntryTtlMs + 1);
            Assert.False(lib.TryTake("http://x/seg1.ts", out _));
        });
    }

    [Fact]
    public void PdtTake_ExactAligned_Serves()
    {
        UsingMaster(true, () =>
        {
            var lib = new L3Standby.SharedSegmentLibrary();
            // 备道段：绝对时刻 1000s 起、长 4 秒
            lib.Deposit("http://b/seg.ts", [7, 7, 7], 4_000, pdtStartSec: 1000.0);
            // 主画面请求段：绝对时刻 1000s 起、长 4 秒（同一段）→ 喂（令 2 精确对齐口径）
            Assert.True(lib.TryTakeByPdt(1000.0, 4_000, out var data, out var from));
            Assert.Equal("http://b/seg.ts", from);
            Assert.Equal(3, data.Length);
        });
    }

    [Fact]
    public void PdtTake_OffByOneSecond_NeverServes()
    {
        UsingMaster(true, () =>
        {
            var lib = new L3Standby.SharedSegmentLibrary();
            lib.Deposit("http://b/seg.ts", [7, 7, 7], 4_000, pdtStartSec: 1000.0);
            // 请求段 1001s 起（旧「重叠过半就喂」会喂）：精确对齐口径下=缺号，绝不硬凑（令 2）
            Assert.False(lib.TryTakeByPdt(1001.0, 4_000, out _, out _));
        });
    }

    [Fact]
    public void PdtTake_Misaligned_Skipped()
    {
        UsingMaster(true, () =>
        {
            var lib = new L3Standby.SharedSegmentLibrary();
            lib.Deposit("http://b/seg.ts", [7], 4_000, pdtStartSec: 1000.0);
            // 请求段与库内段完全不搭（对不上的跳过，绝不硬凑）
            Assert.False(lib.TryTakeByPdt(2000.0, 4_000, out _, out _));
        });
    }

    // ============ 双网抢水（老板 12-10 深夜口述令 2/3/8） ============

    [Fact]
    public void PdtTake_MissingSegment_ArrivesLater_Served()
    {
        UsingMaster(true, () =>
        {
            // 令 2「缺号等到了再补」：跨池入库后同段按 PDT 精确命中（绝不跳段）
            var lib = new L3Standby.SharedSegmentLibrary();
            lib.Deposit("http://b/seg.ts", [7], 4_000, pdtStartSec: 1000.0);
            Assert.False(lib.TryTakeByPdt(1004.0, 4_000, out _, out _));   // 缺号：未命中
            lib.Deposit("http://b/seg2.ts", [9], 4_000, pdtStartSec: 1004.0);   // 等到了：补上
            Assert.True(lib.TryTakeByPdt(1004.0, 4_000, out var data, out var from));
            Assert.Equal("http://b/seg2.ts", from);
            Assert.Single(data);
        });
    }

    [Fact]
    public void PerSourcePool_CapEightMb_EvictsOldest()
    {
        UsingMaster(true, () =>
        {
            // 令 3「共享水池按源分池，8MB/池」：按源池超限从最旧逐出
            var pool = L3Standby.SharedSegmentLibrary.ForSource("http://src.example/live.m3u8");
            var big = new byte[4 * 1024 * 1024];
            pool.Deposit("http://src.example/s1.ts", big, 4_000);
            pool.Deposit("http://src.example/s2.ts", big, 4_000);
            pool.Deposit("http://src.example/s3.ts", big, 4_000);   // 12MB > 8MB：最旧 s1 逐出
            Assert.False(pool.TryTake("http://src.example/s1.ts", out _));
            Assert.True(pool.TryTake("http://src.example/s3.ts", out _));
        });
    }

    [Fact]
    public void ForSource_SameUrlSamePool_IsolatedAcrossSources()
    {
        UsingMaster(true, () =>
        {
            // 令 3：同源同池（引用同实例），异源异池互不挤占
            var a1 = L3Standby.SharedSegmentLibrary.ForSource("http://a.example/live.m3u8");
            var a2 = L3Standby.SharedSegmentLibrary.ForSource("http://a.example/live.m3u8");
            var b = L3Standby.SharedSegmentLibrary.ForSource("http://b.example/live.m3u8");
            Assert.Same(a1, a2);
            Assert.NotSame(a1, b);
            Assert.Equal(8 * 1024 * 1024, L3Standby.SharedSegmentLibrary.PerSourceMaxBytes);   // 上限常量口径 8MB
        });
    }

    [Fact]
    public async Task SharedProxy_RampUp_ClampsAtTop()
    {
        await UsingMasterAsync(true, async () =>
        {
            // 令 3「上屏后逐步爬升」：RampUp 逐档升、封顶最高档（不清缓冲口径在会话层泵）
            var lib = L3Standby.SharedSegmentLibrary.Shared;
            var master = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=500000\nlow.m3u8\n" +
                         "#EXT-X-STREAM-INF:BANDWIDTH=900000\nmid.m3u8\n" +
                         "#EXT-X-STREAM-INF:BANDWIDTH=2000000\nhigh.m3u8\n";
            var fetch = new ScriptedFetch(master, [1]);
            await using var proxy = new L3Standby.SharedWaterProxy(
                "http://main.example/live.m3u8", null, lib, fetch.Delegate);
            await proxy.StartAsync(CancellationToken.None);
            using var http = new HttpClient();
            _ = await http.GetStringAsync(proxy.ProxyUrl!);   // 首次清单请求：装载变体表（3 档）
            Assert.Equal(0, proxy.VariantIndex);
            proxy.RampUp();
            Assert.Equal(1, proxy.VariantIndex);
            proxy.RampUp();
            proxy.RampUp();   // 封顶：不越界
            Assert.Equal(2, proxy.VariantIndex);
        });
    }

    [Fact]
    public async Task SharedProxy_MasterManifest_FollowsLowestVariantThenRamps()
    {
        var old = L3Standby.SharedSegmentLibrary.MasterEnabled;
        L3Standby.SharedSegmentLibrary.MasterEnabled = true;
        try
        {
            // 令 3「换屏瞬间先低码率出画再爬升」：主清单默认按最低档改写分片；RampUp 后按高档走
            var lib = L3Standby.SharedSegmentLibrary.Shared;
            var master = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=500000\nlow.m3u8\n" +
                         "#EXT-X-STREAM-INF:BANDWIDTH=2000000\nhigh.m3u8\n";
            var low = "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXTINF:4.0,\nlowseg.ts\n";
            var high = "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXTINF:4.0,\nhighseg.ts\n";
            var fetched = new List<string>();
            L3Standby.SegmentFetcher fetch = (url, headers, ct) =>
            {
                var raw = url.ToString();
                lock (fetched) fetched.Add(raw);
                var body = raw.EndsWith("low.m3u8") ? low : raw.EndsWith("high.m3u8") ? high : master;
                return Task.FromResult(System.Text.Encoding.UTF8.GetBytes(body));
            };
            await using var proxy = new L3Standby.SharedWaterProxy(
                "http://main.example/live.m3u8", null, lib, fetch);
            await proxy.StartAsync(CancellationToken.None);
            using var http = new HttpClient();
            // 分片行按代理路径改写（/seg/<hex>），按路径断言档位
            var lowPath = $"/seg/{Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes("http://main.example/lowseg.ts"))}";
            var highPath = $"/seg/{Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes("http://main.example/highseg.ts"))}";
            var body = await http.GetStringAsync(proxy.ProxyUrl!);
            Assert.Contains(lowPath, body);         // 默认最低档
            Assert.DoesNotContain(highPath, body);

            proxy.RampUp();                          // 爬一档：新清单按高档走
            var body2 = await http.GetStringAsync(proxy.ProxyUrl!);
            Assert.Contains(highPath, body2);
        }
        finally
        {
            L3Standby.SharedSegmentLibrary.MasterEnabled = old;
            L3Standby.SharedSegmentLibrary.Shared.Clear();
            L3Standby.SharedSegmentLibrary.ClearAllPools();
        }
    }

    [Fact]
    public async Task StandbyWater_FollowsLowestVariant_AndRampsUp()
    {
        // 令 3「备路一律最低码率，上屏后逐步爬升」：备路主清单默认跟最低档，RampUp 升档
        var master = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=500000\nlow.m3u8\n" +
                     "#EXT-X-STREAM-INF:BANDWIDTH=2000000\nhigh.m3u8\n";
        var low = "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXTINF:4.0,\nlowseg.ts\n";
        var high = "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXTINF:4.0,\nhighseg.ts\n";
        var fetched = new List<string>();
        L3Standby.SegmentFetcher fetch = (url, headers, ct) =>
        {
            var raw = url.ToString();
            lock (fetched) fetched.Add(raw);
            var body = raw.EndsWith("low.m3u8") ? low : raw.EndsWith("high.m3u8") ? high : master;
            return Task.FromResult(System.Text.Encoding.UTF8.GetBytes(body));
        };
        var water = new L3Standby.StandbyWater(Src("http://main.example/live.m3u8"), fetch,
            options: new L3Standby.StandbyWaterOptions { PollIntervalMs = 50, ReadyWaterMs = 1_200 });
        await water.StartAsync(CancellationToken.None);
        await WaitUntilPoolAsync(() => water.IsReady, 8000);

        Assert.Contains(fetched, u => u.EndsWith("low.m3u8", StringComparison.Ordinal));
        Assert.DoesNotContain(fetched, u => u.EndsWith("high.m3u8", StringComparison.Ordinal));
        Assert.Equal(0, water.VariantIndex);

        water.RampUp();
        await WaitUntilPoolAsync(() => water.VariantIndex >= 1, 2000);
        await WaitUntilPoolAsync(() =>
        {
            lock (fetched) return fetched.Any(u => u.EndsWith("high.m3u8", StringComparison.Ordinal));
        }, 8000);
        await water.DisposeAsync();
        L3Standby.SharedSegmentLibrary.ClearAllPools();
    }

    [Fact]
    public async Task StandbyWater_TicketSource_ResolvesPerNetworkTicket()
    {
        // 令 7「双网各自取票，每路一张票不共用」：票种源起跑先取本路票（按网序），取不到判死
        var resolved = new List<int>();
        L3Standby.SegmentFetcher fetch = (url, headers, ct) =>
            Task.FromResult(System.Text.Encoding.UTF8.GetBytes(
                "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXTINF:4.0,\nseg.ts\n"));
        var ticketSource = new L3Contracts.SourceInfo(1, "http://api.example/ticket", L3Contracts.SourceType.Hls,
            null, L3Contracts.SourceStatus.Ok, 50, 0, TicketKind: "ysp_ckey");
        var options = new L3Standby.StandbyWaterOptions
        {
            PollIntervalMs = 50,
            ReadyWaterMs = 1_200,
            RouteTicketResolver = (source, networkIndex, ct) =>
            {
                lock (resolved) resolved.Add(networkIndex);
                return Task.FromResult<string?>($"http://stream-{networkIndex}.example/live.m3u8");
            },
        };
        var net0 = new L3Standby.StandbyWater(ticketSource, fetch, options: options);
        await net0.StartAsync(CancellationToken.None);
        await WaitUntilPoolAsync(() => net0.IsReady, 8000);
        Assert.Contains(0, resolved);   // net0 取了本网卡票
        await net0.DisposeAsync();

        var net1 = new L3Standby.StandbyWater(ticketSource, fetch, options: options, networkIndex: 1);
        await net1.StartAsync(CancellationToken.None);
        await WaitUntilPoolAsync(() => net1.IsReady, 8000);
        Assert.Contains(1, resolved);   // net1 取了本网卡票（不共用）
        await net1.DisposeAsync();

        var noTicket = new L3Standby.StandbyWater(ticketSource, fetch, options: new L3Standby.StandbyWaterOptions
        {
            PollIntervalMs = 50,
            ReadyWaterMs = 1_200,
            RouteTicketResolver = (_, _, _) => Task.FromResult<string?>(null),
        });
        await noTicket.StartAsync(CancellationToken.None);
        Assert.True(noTicket.IsDead);   // 取不到票：第一时间判死（ticket_failed），不拿 API 地址硬撞
        await noTicket.DisposeAsync();
    }

    private static async Task WaitUntilPoolAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) return;
            await Task.Delay(10);
        }
    }

    [Fact]
    public void HlsParser_CapturesProgramDateTime()
    {
        var body = "#EXTM3U\n#EXT-X-TARGETDURATION:4\n" +
                   "#EXT-X-PROGRAM-DATE-TIME:2026-12-03T12:00:00.000+08:00\n#EXTINF:4.0,\nseg.ts\n";
        var segs = L3Standby.HlsParser.ParseSegments(body, new Uri("http://x/live.m3u8"));
        var seg = Assert.Single(segs);
        Assert.Equal(4_000, seg.DurationMs);
        Assert.NotNull(seg.PdtSec);
        var expected = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds() / 1000.0;
        Assert.Equal(expected, seg.PdtSec!.Value, 3);
    }

    [Fact]
    public async Task SharedProxy_RewritesManifest_ServesLibraryFirst()
    {
        var old = L3Standby.SharedSegmentLibrary.MasterEnabled;
        L3Standby.SharedSegmentLibrary.MasterEnabled = true;
        try
        {
            var lib = L3Standby.SharedSegmentLibrary.Shared;
            var manifest = "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXTINF:4.0,\nseg1.ts\n";
            var segBytes = new byte[] { 9, 9, 9 };
            var fetch = new ScriptedFetch(manifest, segBytes);
            var source = Src("http://main.example/live.m3u8");
            await using var proxy = new L3Standby.SharedWaterProxy(
                source.Url, null, lib, fetch.Delegate);
            await proxy.StartAsync(CancellationToken.None);
            Assert.NotNull(proxy.ProxyUrl);

            // 清单：分片地址改指本地，标签原样保留
            using var http = new HttpClient();
            var body = await http.GetStringAsync(proxy.ProxyUrl);
            Assert.Contains("#EXT-X-TARGETDURATION:4", body);
            Assert.DoesNotContain("seg1.ts", body);
            Assert.Contains("/seg/", body);

            // 备道先入库同清单段（URL 命中口径）：代理喂库内字节，不回源
            var segUrl = new Uri(new Uri(source.Url), "seg1.ts").ToString();
            lib.Deposit(segUrl, segBytes, 4_000);
            var seg = await http.GetByteArrayAsync(ProxiedSegUrl(proxy.ProxyUrl!, body));
            Assert.Equal(segBytes, seg);
            Assert.Equal(0, fetch.SegmentFetches);   // 库命中：零回源
        }
        finally
        {
            L3Standby.SharedSegmentLibrary.MasterEnabled = old;
            L3Standby.SharedSegmentLibrary.Shared.Clear();
        }
    }

    [Fact]
    public async Task SharedProxy_Miss_FallsBackToOrigin()
    {
        var old = L3Standby.SharedSegmentLibrary.MasterEnabled;
        L3Standby.SharedSegmentLibrary.MasterEnabled = true;
        try
        {
            var lib = L3Standby.SharedSegmentLibrary.Shared;
            var manifest = "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXTINF:4.0,\nseg1.ts\n";
            var segBytes = new byte[] { 5, 5 };
            var fetch = new ScriptedFetch(manifest, segBytes);
            var source = Src("http://main.example/live.m3u8");
            await using var proxy = new L3Standby.SharedWaterProxy(
                source.Url, null, lib, fetch.Delegate);
            await proxy.StartAsync(CancellationToken.None);
            using var http = new HttpClient();
            var body = await http.GetStringAsync(proxy.ProxyUrl!);
            var seg = await http.GetByteArrayAsync(ProxiedSegUrl(proxy.ProxyUrl!, body));
            Assert.Equal(segBytes, seg);
            Assert.Equal(1, fetch.SegmentFetches);   // 未命中：按需回源（单链路口径），拉到顺手入库
            Assert.True(lib.TryTake(new Uri(new Uri(source.Url), "seg1.ts").ToString(), out _));
        }
        finally
        {
            L3Standby.SharedSegmentLibrary.MasterEnabled = old;
            L3Standby.SharedSegmentLibrary.Shared.Clear();
        }
    }

    private static string ProxiedSegUrl(string proxyUrl, string manifestBody)
    {
        var authority = new Uri(proxyUrl).GetLeftPart(UriPartial.Authority);
        foreach (var raw in manifestBody.Split('\n'))
        {
            var line = raw.TrimEnd('\r').Trim();
            if (line.Length > 0 && !line.StartsWith('#')) return authority + line;
        }
        throw new InvalidOperationException("清单里没有分片行");
    }

    private sealed class FakeClock : TimeProvider
    {
        private long _ms;
        public void AdvanceMs(long ms) => Interlocked.Add(ref _ms, ms);
        public override long GetTimestamp() => Interlocked.Read(ref _ms) * 1_000_000;
    }

    /// <summary>脚本化抓取账：清单返回固定体，段返回固定字节并计数。</summary>
    private sealed class ScriptedFetch(string manifest, byte[] segment)
    {
        public int SegmentFetches;

        public L3Standby.SegmentFetcher Delegate => Fetch;

        private Task<byte[]> Fetch(Uri url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
        {
            if (url.ToString().EndsWith(".m3u8", StringComparison.Ordinal))
                return Task.FromResult(System.Text.Encoding.UTF8.GetBytes(manifest));
            Interlocked.Increment(ref SegmentFetches);
            return Task.FromResult(segment);
        }
    }
}
