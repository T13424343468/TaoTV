using TaoLive.Catalog;
using TaoLive.Contracts;
using TaoLive.Data;
using TaoLive.Model;

namespace TaoLive.App;

/// <summary>
/// 壳层频道表从库灌入（vc8 数据层进主链收尾，2026-12-02）。
/// 唯一事实源=库内频道+源（内置种子/订阅同步/探活账全在库）；静态 ChannelTable 只作
/// 首启兜底与 ID 连续性锚——收藏/断点台 ID（"c_cctv1" 等）按台名归一保持原字符串不变，
/// 库内新增台（订阅同步收录等）落 "db_{ChannelId}" 新 ID。
/// 加载零网络：只读库；探活/订阅同步各自落库后由端壳重灌本表。
/// </summary>
public static class DbChannelCatalog
{
    private static volatile Channel[]? _snapshot;

    /// <summary>当前壳层频道表：库灌快照优先；库未就绪/灌入失败回落静态表（首启兜底，不挡起播）。</summary>
    public static IReadOnlyList<Channel> Snapshot => _snapshot ?? (IReadOnlyList<Channel>)ChannelTable.Build();

    private static string Key(string name) => ChannelKey.Of(name); // 全量审核 2026-12-08：三现归一口径合并提 ChannelKey

    /// <summary>从库重建壳层频道表（启动/订阅同步/探活批量落账后调用）：台号读库内 channel_no 定稿台号
    /// （老板 2026-12-13 令「台号就是台号」——独立数据字段，不按位次现算）；无定稿台号（订阅/手工台）按
    /// 现有最大台号顺延缀尾。列表序=库序（sort_order）。</summary>
    public static async Task ReloadAsync(DataHub hub, CancellationToken ct)
    {
        // 静态表 ID 锚：台名归一 → 原字符串 ID（收藏/断点/节目单键全按它连续）
        var staticIds = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var c in ChannelTable.Build())
            staticIds[Key(c.Name)] = c.Id;

        var list = new List<Channel>(128);
        int offset = 0;
        while (true)
        {
            var page = await hub.Channels.GetPageAsync(offset, 500, ct).ConfigureAwait(false);
            if (page.Count == 0) break;
            foreach (var e in page)
            {
                if (!e.Enabled) continue;
                var links = await hub.ChannelSources.GetByChannelAsync(e.ChannelId, ct).ConfigureAwait(false);
                if (links.Count == 0) continue;
                var loaded = new List<(ChannelSourceEntity Link, SourceEntity Src)>(links.Count);
                foreach (var link in links)
                {
                    var src = await hub.Sources.GetByIdAsync(link.SourceId, ct).ConfigureAwait(false);
                    if (src is null || string.IsNullOrWhiteSpace(src.Url)) continue;
                    loaded.Add((link, src));
                }
                // 排序三键（老板令 12-02「源列表排序三键」）：①健康档——死源/不可用源沉底；②优先级；
                // ③收录先后（source_id 递增=入库次序）。与 SourceService.GetSourcesAsync 同口径，
                // 界面「第X路」序号稳定，不随测速抖动。
                var endpoints = new List<SourceEndpoint>(loaded.Count);
                foreach (var (link, src) in loaded
                    .OrderBy(x => x.Src.Status is SourceStatus.Dead or SourceStatus.Unsupported ? 1 : 0)
                    .ThenBy(x => x.Link.Priority)
                    .ThenBy(x => x.Src.SourceId))
                {
                    if (!Uri.TryCreate(src.Url, UriKind.Absolute, out var u)
                        || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps)) continue;
                    endpoints.Add(new SourceEndpoint(
                        src.Url,
                        u.HostNameType == UriHostNameType.IPv4 ? SourceKind.PureIp
                            : (src.TicketKind == "direct" ? SourceKind.Cdn : SourceKind.Web),
                        link.Priority + 1,
                        TicketOf(src.TicketKind),
                        src.Label));
                }
                if (endpoints.Count == 0) continue;
                var id = staticIds.TryGetValue(Key(e.Name), out var sid) ? sid : $"db_{e.ChannelId}";
                list.Add(new Channel(id, e.Name, e.Category, endpoints) { EpgKey = id, DbId = e.ChannelId, Number = e.ChannelNo });
            }
            offset += page.Count;
            if (page.Count < 500) break;
        }
        // 台号收口（老板 2026-12-13 令）：库序即列表序；无定稿台号（channel_no=0，订阅/手工台）按
        // 现有最大台号顺延缀尾，不挤占定稿号、不按位次重排。
        int maxNo = list.Count > 0 ? list.Max(c => c.Number) : 0;
        foreach (var ch in list)
            if (ch.Number <= 0) ch.Number = ++maxNo;
        _snapshot = list.ToArray();
    }

    /// <summary>取票方式字符串 → 壳层枚举（口径同 TicketGateAdapter.ParseTicketKind）：
    /// 空=直连（探源班直连源落库即空，口径同供给侧「未登记按 direct」）；登记外字符串一律 PendingFix 不放行。</summary>
    private static SourceTicketKind TicketOf(string? kind) => kind switch
    {
        null or "" => SourceTicketKind.Direct,
        "direct" => SourceTicketKind.Direct,
        "ysp_ckey" => SourceTicketKind.YspCkey,
        "cztv_page" => SourceTicketKind.CztvPage,
        "gzstv_referer" => SourceTicketKind.GzstvReferer,
        "kankan_sign" => SourceTicketKind.KankanSign,
        "nmtv_table" => SourceTicketKind.NmtvTable,
        "gxtv_table" => SourceTicketKind.GxtvTable,
        "jstv_sign" => SourceTicketKind.JstvSign,
        _ => SourceTicketKind.PendingFix,
    };
}
