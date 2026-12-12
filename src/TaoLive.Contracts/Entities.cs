namespace TaoLive.Contracts;

// ============ 数据实体（设计书第二部分 13 张表，逐字段对应） ============
// 约定：时间字段统一 ISO8601 文本（带 UTC 偏移）；布尔统一 0/1 整数，实体层用 bool。

public sealed class ChannelEntity
{
    public long ChannelId { get; set; }
    public string Name { get; set; } = "";
    public string? ShortName { get; set; }
    public string Category { get; set; } = "其他";
    public string? LogoPath { get; set; }
    public string Origin { get; set; } = ChannelOrigin.Builtin;
    public int SortOrder { get; set; }
    /// <summary>台号（老板 2026-12-13 令「台号就是台号」）：定稿清单号，独立数据字段；
    /// 0=无定稿台号（订阅/手工台）。收藏/设置一律挂 ChannelId 主键，不挂台号。</summary>
    public int ChannelNo { get; set; }
    /// <summary>种子稳定键（整改 2026-12-13 令）：内置台身份挂它（静态表锚 c_cctv1 形态），
    /// 台名是业务数据——改名不丢身份、灌种不重号；订阅/手工台为空。</summary>
    public string? SeedKey { get; set; }
    public bool Enabled { get; set; } = true;
    public string CreatedAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
}

public sealed class FeedEntity
{
    public long FeedId { get; set; }
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public string Kind { get; set; } = FeedKind.User;
    public string Format { get; set; } = "auto";
    public int SyncIntervalHours { get; set; } = 24;
    public string? LastSyncAt { get; set; }
    public string LastSyncStatus { get; set; } = SyncStatus.Pending;
    public int FailCount { get; set; }
    public bool Enabled { get; set; } = true;
}

public sealed class SourceEntity
{
    public long SourceId { get; set; }
    public string Url { get; set; } = "";
    public string SourceType { get; set; } = "hls";
    public string? Headers { get; set; }               // JSON，探活与播放同头
    public long? OriginFeedId { get; set; }
    public string Status { get; set; } = SourceStatus.Unknown;
    public double QualityScore { get; set; }
    public bool Blacklisted { get; set; }
    public string? LastCheckAt { get; set; }
    public string CreatedAt { get; set; } = "";
    /// <summary>取票方式（老板令 12-01 落源）：direct/ysp_ckey/cztv_page/gzstv_referer/kankan_sign/nmtv_table/gxtv_table/jstv_sign/pending_fix；收录时按主机族归类，探活按行为复核。</summary>
    public string TicketKind { get; set; } = "direct";
    /// <summary>源名字（老板令 12-02 19:2x「源能不能取名字」）：官方源/湖南CDN 等人读标签；空=未取名（界面按主机族兜底推导显示）。</summary>
    public string? Label { get; set; }
}

public sealed class ChannelSourceEntity
{
    public long ChannelId { get; set; }
    public long SourceId { get; set; }
    public int Priority { get; set; }                  // 0=主源，1/2/3…=备源顺序
}

public sealed class SourceStatsEntity
{
    public long StatId { get; set; }
    public long SourceId { get; set; }
    public string CheckAt { get; set; } = "";
    public bool Success { get; set; }
    public int? LatencyMs { get; set; }
    public string? FailReason { get; set; }
    public string NetClass { get; set; } = "normal";
    /// <summary>实测吞吐（KB/s，老板 2026-12-02 令「4项马上铺开设计落码真接线」）：
    /// 探活成功后抽样实拉首分片计速；null=本轮未测或测速失败（只缺样本，不改判死活）。</summary>
    public double? SpeedKbps { get; set; }
}

public sealed class WatchStatsEntity
{
    public long ChannelId { get; set; }
    public long WatchCount { get; set; }
    public long TotalSeconds { get; set; }
    public string? LastWatchedAt { get; set; }
    public double HabitScore { get; set; }             // 0~100，频次×时长×时间衰减
    public string UpdatedAt { get; set; } = "";
}

public sealed class FavoriteEntity
{
    public long ChannelId { get; set; }
    public string AddedAt { get; set; } = "";
}

public sealed class PlayHistoryEntity
{
    public long RecordId { get; set; }
    public long ChannelId { get; set; }
    public string PlayedAt { get; set; } = "";
    public long PositionSeconds { get; set; }
}

public sealed class SettingEntity
{
    public string Key { get; set; } = "";
    public string? Value { get; set; }
    public string UpdatedAt { get; set; } = "";
}

public sealed class SourceProbeQueueEntity
{
    public long SourceId { get; set; }
    public string DueAt { get; set; } = "";
    public int Priority { get; set; }                  // 0=常规 1=插队
    public int FailStreak { get; set; }
}

public sealed class UserPrefEntity
{
    public string PrefKey { get; set; } = "";
    public string PrefValue { get; set; } = "";        // JSON
    public string UpdatedAt { get; set; } = "";
}

public sealed class ResourceEntity
{
    public string ResKey { get; set; } = "";           // 如 logo:cctv1
    public string ResPath { get; set; } = "";          // 相对路径，各端壳解析
    public string ResKind { get; set; } = "logo";      // logo / icon / font
}

public sealed class EpgEntity
{
    public long EpgId { get; set; }
    public long ChannelId { get; set; }
    public string StartTime { get; set; } = "";
    public string EndTime { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    public string UpdatedAt { get; set; } = "";
}
