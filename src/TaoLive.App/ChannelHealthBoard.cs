using TaoLive.Contracts;
using TaoLive.Session;

namespace TaoLive.App;

/// <summary>
/// 频道健康板（vc8 旧预检链退役接位，2026-12-02）。
/// 唯一事实源=库内源状态（L3 探活调度器写入：Status/LastCheckAt/质量分）；本板只做端上读数缓存——
/// 启动从库灌入、探活批次完成事件刷新、播放首帧/失败即时写穿（仅内存，库账由探活调度器统一落）。
/// 板不发起任何网络请求：探活链路全归 L3 ProbeScheduler（同源 ≥30 秒拉开、活源 5 分钟复探、播放优先让路）。
/// </summary>
public sealed class ChannelHealthBoard
{
    /// <summary>进程级单例（端壳各壳共享一本账，#15 口径）。</summary>
    public static ChannelHealthBoard Shared { get; } = new();

    /// <summary>活源读数保鲜窗（毫秒）：对齐老板令「活源 5 分钟复探」——账龄超窗按冷账处理。</summary>
    public const long FreshWindowMs = 300_000L;

    private readonly object _lock = new();
    /// <summary>库频道主键 → (健康态， 最近实证时刻 Unix ms)。整改（老板 2026-12-13 令「业务字段不当主键」）：
    /// 键改挂 channel_id 主键——台名是业务数据会改会重，不再当逻辑键。</summary>
    private readonly Dictionary<long, (ChannelHealth State, long CheckedAtMs)> _byId = new();

    /// <summary>账目变化通知（探活批次完成/播放写穿后触发）：端壳节流刷新列表健康点。</summary>
    public event Action? Changed;

    private ChannelHealthBoard() { }

    /// <summary>从库灌入（启动/探活批次完成调用）：按台聚合源状态——
    /// 任一源 Ok/Slow=Alive；全部 Dead=Dead；无源无账=Unknown；实证时刻取各源 LastCheckAt 最新。</summary>
    public async Task LoadFromDbAsync(IChannelRepository channels, IChannelSourceRepository links, ISourceRepository sources, CancellationToken ct)
    {
        var snapshot = new Dictionary<long, (ChannelHealth, long)>();
        int offset = 0;
        while (true)
        {
            var page = await channels.GetPageAsync(offset, 500, ct).ConfigureAwait(false);
            if (page.Count == 0) break;
            foreach (var c in page)
            {
                var entries = await links.GetByChannelAsync(c.ChannelId, ct).ConfigureAwait(false);
                if (entries.Count == 0) continue;
                var state = ChannelHealth.Unknown;
                long checkedAt = 0;
                var anyAlive = false;
                var anySource = false;
                var allDead = true;
                foreach (var link in entries)
                {
                    var src = await sources.GetByIdAsync(link.SourceId, ct).ConfigureAwait(false);
                    if (src is null) continue;
                    anySource = true;
                    var at = ParseUnixMs(src.LastCheckAt);
                    if (at > checkedAt) checkedAt = at;
                    if (src.Status == SourceStatus.Dead || src.Blacklisted) { /* 计入 allDead */ }
                    else { allDead = false; if (src.Status == SourceStatus.Ok || src.Status == SourceStatus.Slow) anyAlive = true; }
                }
                if (anySource)
                    state = anyAlive ? ChannelHealth.Alive : (allDead ? ChannelHealth.Dead : ChannelHealth.Unknown);
                snapshot[c.ChannelId] = (state, checkedAt);
            }
            offset += page.Count;
            if (page.Count < 500) break;
        }
        lock (_lock) { _byId.Clear(); foreach (var kv in snapshot) _byId[kv.Key] = kv.Value; }
        Changed?.Invoke();
    }

    /// <summary>播放实测写穿（仅内存即时读数）：首帧真出画=Alive 强证据；失败终态=Dead。
    /// 库账不在此写——探活调度器是库状态唯一写手，避免双链。键=库频道主键（channelId&gt;0 才记账）。</summary>
    public void ReportPlayback(long channelId, bool ok)
    {
        if (channelId <= 0) return;
        lock (_lock)
        {
            _byId[channelId] = (ok ? ChannelHealth.Alive : ChannelHealth.Dead,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        Changed?.Invoke();
    }

    /// <summary>列表健康点读数（端壳适配器逐行调）：无主键（静态兜底表 DbId=0）按无账 Unknown。</summary>
    public ChannelHealth MarkOf(long channelId)
    {
        lock (_lock)
            return channelId > 0 && _byId.TryGetValue(channelId, out var e) ? e.State : ChannelHealth.Unknown;
    }

    /// <summary>带实证时刻读数（备源健康提示等）：无账返回 null。</summary>
    public (ChannelHealth State, long CheckedAtMs)? HealthOf(long channelId)
    {
        lock (_lock)
            return channelId > 0 && _byId.TryGetValue(channelId, out var e) ? e : null;
    }

    /// <summary>账是否新鲜（Alive 且账龄&lt;保鲜窗）：热账判据，口径对齐旧预检 AliveRecheckIntervalMs。</summary>
    public bool IsFreshAlive(long channelId, long nowUnixMs)
        => HealthOf(channelId) is { State: ChannelHealth.Alive, CheckedAtMs: > 0 } hot
           && nowUnixMs - hot.CheckedAtMs < FreshWindowMs;

    private static long ParseUnixMs(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        try { return DateTimeOffset.Parse(text).ToUnixTimeMilliseconds(); }
        catch { return 0; }
    }
}
