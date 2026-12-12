// 适配层（新写，2026-12-01 加速令）：旧界面数据契约 → 新底层。
// 本文件只承载「数据形状」——界面层与适配层之间的契约类型，字段口径与 vc183 台单素材一致；
// 行为逻辑一律转调新 L4，不在适配层实现业务。
namespace TaoLive.Model;

/// <summary>频道分类：四大真实分类+自有源，顺序即列表分组顺序（收藏组动态置顶，不在此列）。
/// 老板 2026-12-12 令：页签=全部/收藏/央视/卫视/海外/地方——卫视只放真上星台，CGTN/教育台归央视，其余归地方。</summary>
public enum ChannelCategory
{
    Cctv = 0,      // 央视（CCTV/CGTN/中国教育电视台）
    Satellite = 1, // 卫视（真上星频道）
    Overseas = 2,  // 海外
    Local = 3,     // 地方（省市级非上星频道）
    UserSource = 4 // 自有源（接在最后顺次编号）
}

public enum SourceKind
{
    PureIp,
    Cdn,
    Web,
}

/// <summary>取票方式（老板令 12-01：取票方式落在源上）——每个源自带脾气，收录时按实测归类。</summary>
public enum SourceTicketKind
{
    /// <summary>直连：地址即流，无需取票。</summary>
    Direct,
    /// <summary>央视频 cKey 本地签名（TEA 封包）。</summary>
    YspCkey,
    /// <summary>浙江 cztv：入口页抓流 + CDN auth_key 签名。</summary>
    CztvPage,
    /// <summary>贵州 gzstv：Referer 防盗链取票。</summary>
    GzstvReferer,
    /// <summary>上海 kankan：MD5 排序参数请求签名。</summary>
    KankanSign,
    /// <summary>内蒙古：XXTEA 整表解密 + 行级定位。</summary>
    NmtvTable,
    /// <summary>广西：整表定位。</summary>
    GxtvTable,
    /// <summary>江苏 jstv：腾讯云防盗链签名补链。</summary>
    JstvSign,
    /// <summary>待修：探针无法归类（未知主机族且行为不像直连）——不放行取票也不直喂内核，等签名法逆向或替代源。</summary>
    PendingFix,
}

/// <summary>源端点：URL + 种类 + 权重 + 取票方式 + 源名字（数据契约，随台单素材固化）。
/// 源名字（老板令 12-02 19:2x）：官方源/湖南CDN 等人读标签；空=未取名（界面按主机族兜底推导）。</summary>
public sealed record SourceEndpoint(string Url, SourceKind Kind, int Weight, SourceTicketKind Ticket = SourceTicketKind.Direct, string? Label = null)
{
    public bool IsValid => !string.IsNullOrWhiteSpace(Url)
        && Uri.TryCreate(Url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}

/// <summary>频道：界面层数据单元。编号即列表顺序，随台单版本固化。</summary>
public class Channel
{
    public int Number { get; set; }             // 频道号（数字键直达用）
    public string Name { get; set; } = "";      // 台名
    public ChannelCategory Category { get; set; }
    public string SourceId { get; set; } = "";  // 归属适配器 ID
    public string EntryUrl { get; set; } = "";  // 官方入口页
    public string StreamUrl { get; set; } = ""; // 解析出的播放地址（可多档）
    public string Referer { get; set; } = "";   // 需适配源补头
    public string UserAgent { get; set; } = "";
    public List<string> QualityTiers { get; set; } = new();
    public string Verdict { get; set; } = "";
    public bool Unavailable { get; set; }
    public string EpgKey { get; set; } = "";

    /// <summary>库频道主键（channels.channel_id，整改 2026-12-13 令「业务字段不当主键」）：收藏/健康/换台
    /// 投递等逻辑键一律挂它；0=静态兜底表频道（库未灌入），此时换台走台名映射兜底。</summary>
    public long DbId { get; set; }

    // ---- 界面兼容面（vc183 口径）----
    public string Id { get => SourceId; set => SourceId = value; }
    public System.Collections.Generic.IReadOnlyList<SourceEndpoint> Sources => SourceEndpoints;
    public System.Collections.Generic.List<SourceEndpoint> SourceEndpoints { get; set; } = new();
    public bool IsValid => !string.IsNullOrWhiteSpace(SourceId) && !string.IsNullOrWhiteSpace(Name) && SourceEndpoints.Count > 0;

    public string CategoryName => Category switch
    {
        ChannelCategory.Cctv => "央视",
        ChannelCategory.Satellite => "卫视",
        ChannelCategory.Overseas => "海外",
        ChannelCategory.Local => "地方",
        _ => "自有源",
    };

    public Channel() { }
    public Channel(string id, string name, string category, System.Collections.Generic.IReadOnlyList<SourceEndpoint> sources)
    {
        SourceId = id;
        Name = name;
        Category = category switch
        {
            "央视" => ChannelCategory.Cctv,
            "卫视" => ChannelCategory.Satellite,
            "海外" => ChannelCategory.Overseas,
            "地方" => ChannelCategory.Local,
            "自有源" => ChannelCategory.UserSource,
            // 旧库/旧种子兼容：老分类名按真实归属落位
            "CGTN" => ChannelCategory.Cctv,
            "专项" => ChannelCategory.Cctv,
            "省台" => ChannelCategory.Satellite,
            "城市台" => ChannelCategory.Local,
            _ => ChannelCategory.UserSource,
        };
        SourceEndpoints = new System.Collections.Generic.List<SourceEndpoint>(sources);
    }
}

public class CategoryGroup
{
    public ChannelCategory Category { get; set; }
    public string Title { get; set; } = "";
    public List<Channel> Channels { get; set; } = new();
}

public class ResolvedStream
{
    public Channel Channel { get; set; } = new();
    public string Url { get; set; } = "";
    public List<(string Key, string Value)> Options { get; set; } = new();
}

public sealed record PlaybackParams(Channel Channel, SourceEndpoint Endpoint, bool PreferLowLatency);
