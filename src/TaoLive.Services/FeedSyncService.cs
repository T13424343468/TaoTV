using TaoLive.Contracts;
using TaoLive.Data;

namespace TaoLive.Services;

/// <summary>
/// 订阅源与内置数据同步（设计书 4.1/4.2 供给侧）。
/// 合并口径：只增不删、空清单不覆盖、用户停用频道不复活、名称归一去重。
/// </summary>
public sealed class FeedSyncService : IFeedSyncService
{
    private readonly IFeedRepository _feeds;
    private readonly IChannelRepository _channels;
    private readonly ISourceRepository _sources;
    private readonly IChannelSourceRepository _links;
    private readonly IEpgRepository _epg;
    private readonly IDatabaseInitializer _db;
    private readonly HttpClient _http;
    private readonly IResourceGate _gate;
    private readonly OutboundScheduler? _scheduler;
    private readonly TimeProvider _clock;

    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(15);

    public FeedSyncService(
        IFeedRepository feeds,
        IChannelRepository channels,
        ISourceRepository sources,
        IChannelSourceRepository links,
        IEpgRepository epg,
        IDatabaseInitializer db,
        HttpClient http,
        IResourceGate gate,
        TimeProvider? clock = null,
        OutboundScheduler? scheduler = null)
    {
        _feeds = feeds;
        _channels = channels;
        _sources = sources;
        _links = links;
        _epg = epg;
        _db = db;
        _http = http;
        _gate = gate;
        _clock = clock ?? TimeProvider.System;
        _scheduler = scheduler;
    }

    public async Task SyncFeedAsync(long feedId, CancellationToken ct)
    {
        var feed = await _feeds.GetByIdAsync(feedId, ct);
        if (feed is null)
            throw new TaoLiveException(ErrorCode.ChannelNotFound, $"订阅源不存在: {feedId}");

        try
        {
            // 统一发令处（老板 2026-12-02 拍板）：订阅进 Feed 道排队，播放优先、严格道序；
            // 同源锁按订阅源主机排队（并发量定稿，老板 2026-12-06 令「道内同服务器排队」）；
            // 未装配发令处按旧闸走（测试桩兼容）：拿不到闸本轮跳过，下轮再刷（状态不动，不算失败）
            IDisposable lease;
            if (_scheduler is { } sched)
                lease = await sched.AcquireAsync(OutboundScheduler.Lane.Feed, ct,
                    ProbeScheduler.OriginKey(feed.Url)).ConfigureAwait(false);
            else if (!_gate.TryAcquire("feed_sync", out var l))
                return;
            else lease = l;
            using (lease)
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(FetchTimeout);
                var content = await _http.GetStringAsync(feed.Url, cts.Token);
                var parsed = FeedParser.Parse(content, feed.Format);
                await MergeAsync(feed, parsed, ct);
                feed.LastSyncAt = NowText();
                feed.LastSyncStatus = SyncStatus.Ok;
                feed.FailCount = 0;
                await _feeds.UpdateAsync(feed, ct);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested == false)
        {
            // 刷新失败：连续失败降频重试，不清空本地数据（SRC-13/14）
            feed.LastSyncAt = NowText();
            feed.LastSyncStatus = SyncStatus.Fail;
            feed.FailCount++;
            await _feeds.UpdateAsync(feed, ct);
            if (ct.IsCancellationRequested)
                throw;
        }
    }

    public async Task SyncAllDueAsync(CancellationToken ct)
    {
        var now = Now();
        foreach (var feed in await _feeds.GetAllAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            if (!feed.Enabled || feed.Kind != FeedKind.User && feed.Kind != FeedKind.Builtin)
                continue;
            if (!IsDue(feed, now))
                continue;
            await SyncFeedAsync(feed.FeedId, ct);
        }
    }

    /// <summary>连续失败指数退避：基准周期 × 2^连续失败次数，上限 7 天。</summary>
    public static TimeSpan EffectiveInterval(FeedEntity feed)
    {
        var baseHours = Math.Max(1, feed.SyncIntervalHours);
        var backoff = baseHours * Math.Pow(2, Math.Min(feed.FailCount, 5));
        return TimeSpan.FromHours(Math.Min(backoff, 24 * 7));
    }

    private bool IsDue(FeedEntity feed, DateTimeOffset now)
    {
        if (feed.LastSyncAt is null)
            return true;
        if (!DateTimeOffset.TryParse(feed.LastSyncAt, out var last))
            return true;
        return last + EffectiveInterval(feed) <= now;
    }

    public async Task SeedBuiltinAsync(CancellationToken ct)
    {
        // 灌内置频道种子（随包资源，幂等）；库重建后同样走这里
        await _db.SeedBuiltinAsync(ct);
    }

    public async Task<IReadOnlyList<FeedInfo>> GetFeedsAsync(CancellationToken ct)
    {
        var list = new List<FeedInfo>();
        foreach (var f in await _feeds.GetAllAsync(ct))
            list.Add(new FeedInfo(f.FeedId, f.Name, f.Url, f.Kind, f.Format, f.SyncIntervalHours,
                f.LastSyncAt, f.LastSyncStatus, f.FailCount, f.Enabled));
        return list;
    }

    public async Task<long> AddFeedAsync(string name, string url, string format, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out _))
            throw new TaoLiveException(ErrorCode.Internal, "订阅地址无效");
        var existing = await _feeds.FindByUrlAsync(url, ct);
        if (existing is not null)
            return existing.FeedId;
        var feed = new FeedEntity
        {
            Name = string.IsNullOrWhiteSpace(name) ? url : name.Trim(),
            Url = url,
            Kind = FeedKind.User,
            Format = string.IsNullOrWhiteSpace(format) ? "auto" : format,
        };
        return await _feeds.InsertAsync(feed, ct);
    }

    public async Task RemoveFeedAsync(long feedId, CancellationToken ct)
    {
        var feed = await _feeds.GetByIdAsync(feedId, ct);
        if (feed is null)
            return;
        if (feed.Kind == FeedKind.Builtin)
            throw new TaoLiveException(ErrorCode.Internal, "内置更新源不可删除");
        // 契约缺口说明：ISourceRepository 无按 feed 查源方法，此处仅删订阅源行；
        // 其供给的源由探活判死自然出清（不死源仍可被其他频道共用，不误删）。
        await _feeds.DeleteAsync(feedId, ct);
    }

    private async Task MergeAsync(FeedEntity feed, FeedParseResult parsed, CancellationToken ct)
    {
        // 单主机批次配额（12-13 老板拍板）：订阅清单批量入库逐条过闸，超配额主机快速失败，
        // 防止单一主机批次（如 dsdqpub）整批灌入拖垮库存；内置种子人工整编不受限。
        var quota = new TaoLive.Data.SourceIntakePolicy.HostBatchQuotaGate();

        // 频道条目合并（只增不删）
        foreach (var entry in parsed.Channels)
        {
            ct.ThrowIfCancellationRequested();
            var key = ChannelNormalizer.NormalizeKey(entry.Name);
            if (key.Length == 0)
                continue;
            var channel = await _channels.FindByNameAsync(key, ct);
            if (channel is null)
            {
                channel = new ChannelEntity
                {
                    Name = ChannelNormalizer.CanonicalName(entry.Name),
                    Category = ChannelNormalizer.GuessCategory(entry.Name),
                    Origin = ChannelOrigin.Feed,
                    CreatedAt = NowText(),
                    UpdatedAt = NowText(),
                };
                channel.ChannelId = await _channels.InsertAsync(channel, ct);
            }
            else
            {
                // 用户停用的频道不随源更新复活（用户处置优先于上游清单）
                if (entry.Logo is not null && channel.LogoPath is null)
                {
                    channel.LogoPath = entry.Logo;
                    channel.UpdatedAt = NowText();
                    await _channels.UpdateAsync(channel, ct);
                }
            }

            // 黑名单入库过滤（vc17 按老板铁令落码）：实测坐实的死源/广告源主机族，
            // 订阅清单条目一律不入库不挂链（与启动清退同口径，双保险）。
            if (BuiltinSeed.BlockedSourceHosts.Any(h => entry.Url.Contains(h, StringComparison.Ordinal)))
                continue;

            // URL 合法性 + 单主机批次配额过闸（12-13 老板拍板）：脏 URL 与超配额主机不入库不挂链
            if (!quota.TryAdmit(entry.Url))
                continue;

            var source = await _sources.FindByUrlAsync(entry.Url, ct);
            if (source is null)
            {
                source = new SourceEntity
                {
                    Url = entry.Url,
                    SourceType = GuessSourceType(entry.Url),
                    OriginFeedId = feed.FeedId,
                    // 收录归类（2026-12-01 落码）：按主机族判取票方式，未命中 direct，探活按行为复核
                    TicketKind = TicketKindClassifier.Classify(entry.Url),
                    CreatedAt = NowText(),
                };
                source.SourceId = await _sources.InsertAsync(source, ct);
            }

            var existingLinks = await _links.GetByChannelAsync(channel.ChannelId, ct);
            if (!existingLinks.Any(l => l.SourceId == source.SourceId))
                await _links.LinkAsync(channel.ChannelId, source.SourceId, existingLinks.Count, ct);
        }

        // XMLTV 节目单随清单合并：按频道名归一匹配本地频道，整频道替换写入（无节目单数据不调用）
        var byChannel = new Dictionary<string, List<EpgEntity>>();
        foreach (var xp in parsed.Programs)
        {
            var key = ChannelNormalizer.NormalizeKey(xp.ChannelName);
            if (!byChannel.TryGetValue(key, out var bucket))
                byChannel[key] = bucket = new List<EpgEntity>();
            bucket.Add(new EpgEntity
            {
                StartTime = xp.Program.StartTime.ToString("O"),
                EndTime = xp.Program.EndTime.ToString("O"),
                Title = xp.Program.Title,
                Description = xp.Program.Description,
                UpdatedAt = NowText(),
            });
        }
        foreach (var (key, entities) in byChannel)
        {
            var channel = await _channels.FindByNameAsync(key, ct);
            if (channel is null)
                continue;
            foreach (var e in entities)
                e.ChannelId = channel.ChannelId;
            await _epg.ReplaceChannelAsync(channel.ChannelId, entities, ct);
        }
    }

    internal static string GuessSourceType(string url)
    {
        var path = url.Split('?')[0].ToLowerInvariant();
        if (path.EndsWith(".m3u8"))
            return SourceType.Hls;
        if (path.EndsWith(".ts"))
            return SourceType.Ts;
        if (path.EndsWith(".mp4"))
            return SourceType.Mp4;
        return SourceType.Other;
    }

    private DateTimeOffset Now() => _clock.GetUtcNow();
    private string NowText() => Now().ToString("O");
}
