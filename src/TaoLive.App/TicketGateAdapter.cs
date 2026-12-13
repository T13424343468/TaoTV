using TaoLive.Contracts;
using TaoLive.Session;

namespace TaoLive.App;

/// <summary>
/// 取票闸适配（vc8 主链切换致命项，对账清单#1）：L3 装载路径接取票供给侧——
/// 央视频 cKey / 浙江 / 贵州 / 上海 / 内蒙古 / 广西 / 江苏 取票协议与坏票轮换账全在供给侧
/// （WebTicketDesk，签名算法逐字口径），本适配只做契约桥：SourceInfo+ticket_kind 字符串 → 端点模型。
/// </summary>
public sealed class TicketGateAdapter : ITicketGate
{
    private readonly global::TaoLive.Catalog.TicketResolver _resolver;
    private readonly IChannelRepository _channels;
    private readonly System.Collections.Generic.Dictionary<long, string> _nameCache = new();
    private readonly object _nameLock = new();

    public TicketGateAdapter(global::TaoLive.Catalog.TicketResolver resolver, IChannelRepository channels)
    {
        _resolver = resolver;
        _channels = channels;
    }

    /// <summary>洗过指纹的普通浏览器 UA（App 全局统一出口，自报家门的旧常量已清除）。</summary>
    public string FallbackUserAgent => global::TaoLive.Catalog.TicketResolver.ClientUserAgent;

    public async Task<string?> ResolveAsync(SourceInfo source, long channelId, CancellationToken ct)
    {
        // 直连端点原样放行（取票方式落在源上，不靠主机名猜）；直连也走供给侧（缓存/退避账统一）
        var endpoint = new global::TaoLive.Model.SourceEndpoint(
            source.Url, global::TaoLive.Model.SourceKind.Web, 0, ParseTicketKind(source.TicketKind));
        return await _resolver.ResolveAsync(endpoint, channelId.ToString(),
            await ChannelNameOfAsync(channelId, ct).ConfigureAwait(false)).ConfigureAwait(false);
    }

    /// <summary>竞速路独立取票（三备6路铁律 2026-12-13 老板令）：各取各的票，不读不写共享票账——
    /// 一张票只喂一路，坏票该路自己重取，死一路不牵连别路。</summary>
    public async Task<string?> ResolveIndependentAsync(SourceInfo source, long channelId, CancellationToken ct)
    {
        var endpoint = new global::TaoLive.Model.SourceEndpoint(
            source.Url, global::TaoLive.Model.SourceKind.Web, 0, ParseTicketKind(source.TicketKind));
        return await _resolver.ResolveIndependentAsync(endpoint, channelId.ToString(),
            await ChannelNameOfAsync(channelId, ct).ConfigureAwait(false)).ConfigureAwait(false);
    }

    /// <summary>坏票轮换：按 playurl 反查端点，作废旧票并重取（清单 403 换新票口径，频控由供给侧自管）。</summary>
    public Task<string?> ReissueAsync(string failingUrl, CancellationToken ct)
        => _resolver.ReissueAsync(failingUrl);

    /// <summary>共享水代理别名登记（12-13 真机实锤 502 撞墙根因）：装载沿转供给侧别名账。</summary>
    public void RegisterProxyAlias(string proxyUrl, string ticketUrl)
        => _resolver.RegisterProxyAlias(proxyUrl, ticketUrl);

    /// <summary>整表源（内蒙古/广西）按频道名定位流，频道名惰性查库缓存。
    /// 全量审核 2026-12-08：查库失败也缓存兜底值（channelId 文本），防库抖动期反复打库。</summary>
    private async Task<string> ChannelNameOfAsync(long channelId, CancellationToken ct)
    {
        lock (_nameLock) { if (_nameCache.TryGetValue(channelId, out var cached)) return cached; }
        string name;
        try
        {
            name = (await _channels.GetByIdAsync(channelId, ct).ConfigureAwait(false))?.Name ?? channelId.ToString();
        }
        catch (Exception lookupEx)
        {
            SessionTrace.Emit($"[票闸] 台名查库失败先缓存兜底值：{lookupEx.Message}", detail: true);
            name = channelId.ToString();
        }
        lock (_nameLock) _nameCache[channelId] = name;
        return name;
    }

    /// <summary>ticket_kind 字符串 → 端点取票方式枚举（口径见 TicketKindClassifier 注释，未登记按 direct）。</summary>
    private static global::TaoLive.Model.SourceTicketKind ParseTicketKind(string? kind) => kind?.ToLowerInvariant() switch
    {
        "ysp_ckey" => global::TaoLive.Model.SourceTicketKind.YspCkey,
        "cztv_page" => global::TaoLive.Model.SourceTicketKind.CztvPage,
        "gzstv_referer" => global::TaoLive.Model.SourceTicketKind.GzstvReferer,
        "kankan_sign" => global::TaoLive.Model.SourceTicketKind.KankanSign,
        "nmtv_table" => global::TaoLive.Model.SourceTicketKind.NmtvTable,
        "gxtv_table" => global::TaoLive.Model.SourceTicketKind.GxtvTable,
        "jstv_sign" => global::TaoLive.Model.SourceTicketKind.JstvSign,
        "pending_fix" => global::TaoLive.Model.SourceTicketKind.PendingFix,
        _ => global::TaoLive.Model.SourceTicketKind.Direct,
    };
}
