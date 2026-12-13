using System.Text.Json;
using TaoLive.Contracts;

namespace TaoLive.Data;

/// <summary>
/// 内置频道种子灌库（SeedBuiltinAsync 实现）。种子文件为 JSON：
/// { "channels": [ { "name":"CCTV-1", "category":"央视", "sources":[ {"url":"...", "type":"hls"} ] } ] }
/// 幂等口径（4.1）：按名称归一（去空格、统一大小写）合并，同名频道不重复入库；已存在频道只补源不覆盖用户处置（停用保持停用）。
/// </summary>
public static class BuiltinSeed
{
    private sealed class SeedSource
    {
        public string Url { get; set; } = "";
        public string Type { get; set; } = "hls";
        /// <summary>取票方式（vc10 修「秒断」根子①）：内置台单的 Web 取票口（央视频 cKey/浙江/贵州/…）
        /// 必须随种子落库——此前种子不带票种，库内 NULL 被当直连放行，API 地址直喂内核秒断全线路。</summary>
        public string? TicketKind { get; set; }
        /// <summary>源名字（老板令 12-02 19:2x「源能不能取名字」）：官方源/湖南CDN 等，随种子落库。</summary>
        public string? Label { get; set; }
    }

    private sealed class SeedChannel
    {
        public string Name { get; set; } = "";
        public string Category { get; set; } = "其他";
        public string? Logo { get; set; }
        public int SortOrder { get; set; }
        /// <summary>定稿台号（老板 2026-12-13 令「台号就是台号」）：独立数据字段，不占列表序位。</summary>
        public int ChannelNo { get; set; }
        /// <summary>种子稳定键（整改 2026-12-13 令「逻辑主键与业务字段独立」）：静态表锚 Id
        /// （c_cctv1 形态）——内置台身份挂它，台名只是业务数据，改名不丢身份。</summary>
        public string? SeedKey { get; set; }
        public List<SeedSource> Sources { get; set; } = [];
    }

    private sealed class SeedFile
    {
        public List<SeedChannel> Channels { get; set; } = [];
    }

    public static string NormalizeName(string name)
        => name.Trim().ToUpperInvariant().Replace(" ", "");

    /// <summary>源名限长（老板令 12-02：源名限 8 字，界面不截断不变形）：种子与回补统一钳到 8 字。</summary>
    public const int LabelMaxLength = 8;
    public static string ClampLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return "";
        var t = label.Trim();
        return t.Length <= LabelMaxLength ? t : t[..LabelMaxLength];
    }

    public static async Task ApplyAsync(Db db, string seedJson, CancellationToken ct)
    {
        var seed = JsonSerializer.Deserialize<SeedFile>(seedJson,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (seed?.Channels is null) return;

        var channels = new ChannelRepository(db);
        var sources = new SourceRepository(db);
        var links = new ChannelSourceRepository(db);

        foreach (var sc in seed.Channels)
        {
            if (string.IsNullOrWhiteSpace(sc.Name)) continue;

            // 身份对号（整改 2026-12-13 令「逻辑主键与业务字段独立」）：优先按种子稳定键（seed_key）
            // 找台——台名是业务数据，用户改过名也不丢身份、不重号；旧库无 seed_key 时按归一台名
            // 过渡对号一次，对上即补种键，此后身份恒挂 seed_key。
            ChannelEntity? existing = null;
            if (!string.IsNullOrWhiteSpace(sc.SeedKey))
                existing = await channels.FindBySeedKeyAsync(sc.SeedKey, ct);
            bool migratedByName = false;
            if (existing is null)
            {
                existing = await channels.FindByNameAsync(NormalizeName(sc.Name), ct);
                migratedByName = existing is not null;
            }

            long channelId;
            if (existing is not null)
            {
                channelId = existing.ChannelId;
                // 用户处置优先：已停用的内置频道不复活。
                if (!existing.Enabled) continue;
                // 补种键（迁移一次性）：旧库台按名对上后落 seed_key，此后身份与台名脱钩。
                if (migratedByName && !string.IsNullOrWhiteSpace(sc.SeedKey)
                    && !string.Equals(existing.SeedKey, sc.SeedKey, StringComparison.Ordinal))
                {
                    existing.SeedKey = sc.SeedKey;
                    await channels.UpdateAsync(existing, ct);
                }
                // 分类归位（老板 2026-12-08 令「CCTV开头的全部都放央视分类下」）：内置台分类与种子
                // 不一致时随种子归位，升级装机同轮修正；订阅/手工台不动，停用/拉黑/改名原样保留。
                if (!string.IsNullOrWhiteSpace(sc.Category)
                    && existing.Origin == ChannelOrigin.Builtin
                    && !string.Equals(existing.Category, sc.Category, StringComparison.Ordinal))
                {
                    existing.Category = sc.Category;
                    await channels.UpdateAsync(existing, ct);
                }
                // 台号归位（老板 12-13 令「台号就是台号」）：升级装机保留用户库，旧库 channel_no 停在
                // 重排前的老号；种子带定稿台号时内置台随种子归位（1..269），订阅/手工台不动。
                // 台号落独立字段 channel_no，不占 sort_order（列表序另有其主）。
                if (sc.ChannelNo > 0
                    && existing.Origin == ChannelOrigin.Builtin
                    && existing.ChannelNo != sc.ChannelNo)
                {
                    existing.ChannelNo = sc.ChannelNo;
                    existing.SortOrder = sc.ChannelNo; // 内置台列表序随定稿台号同步（预置库同源生成）
                    await channels.UpdateAsync(existing, ct);
                }
            }
            else
            {
                channelId = await channels.InsertAsync(new ChannelEntity
                {
                    Name = sc.Name,
                    Category = sc.Category,
                    LogoPath = sc.Logo,
                    Origin = ChannelOrigin.Builtin,
                    SortOrder = sc.ChannelNo > 0 ? sc.ChannelNo : sc.SortOrder,
                    ChannelNo = sc.ChannelNo,
                    SeedKey = string.IsNullOrWhiteSpace(sc.SeedKey) ? null : sc.SeedKey,
                    Enabled = true,
                }, ct);
            }

            // 公开聚合降级（老板 2026-12-02 令「全部都要」第3项落码）：内置官方源一律排在
            // 订阅/公开聚合源前面。先解析/落库本台种子源，再把既有挂链（订阅先到占的前排）
            // 整体后移，种子源从 0 号位插队；订阅后到仍按既有链接数追加，天然排在内置之后。
            // 归并非覆盖：只动系统排序位次，不动用户处置（停用/拉黑/改名原样保留）。
            var seedSourceIds = new List<long>();
            foreach (var ss in sc.Sources)
            {
                if (string.IsNullOrWhiteSpace(ss.Url)) continue;
                // URL 合法性兜底（12-13 老板拍板）：种子整编只挡脏数据（控制字符/非 http(s)），
                // 不加单主机配额——内置种子是人工整编结果，不受订阅清单配额约束。
                if (!SourceIntakePolicy.IsLegalUrl(ss.Url)) continue;
                var src = await sources.FindByUrlAsync(ss.Url, ct);
                long sourceId;
                if (src is not null)
                {
                    sourceId = src.SourceId;
                    // 存量源票种回补（vc10 修「秒断」根子①续；2026-12-02 出包级缺陷修续）：
                    // 原「库内为空才回补」在升级路径永远不成立——旧库由 Fill 落的是 'direct' 字面量
                    // （非 NULL 非空），坏种子写出的 direct 永远补不进票种，vc10 修复对存量库形同虚设。
                    // 改为：种子带票种且库内为空或 direct 即回补。探活复核改判的 direct 是行为实锤
                    // 且自愈（下轮探活按内容类型重新改判），坏种子的 direct 不自愈——回补优先级更高；
                    // 已知取票方式（ysp_ckey 等）不被覆盖，探活改判结论不丢。
                    if (!string.IsNullOrWhiteSpace(ss.TicketKind)
                        && (string.IsNullOrWhiteSpace(src.TicketKind) || src.TicketKind == "direct"))
                        await sources.SetTicketKindAsync(sourceId, ss.TicketKind, ct);
                    // 源名字回补（老板令 12-02 19:2x）：种子带名且库内未取名才回补，用户改过名不覆盖；落库前钳 8 字。
                    if (!string.IsNullOrWhiteSpace(ss.Label) && string.IsNullOrWhiteSpace(src.Label))
                        await sources.SetLabelAsync(sourceId, ClampLabel(ss.Label), ct);
                }
                else
                {
                    sourceId = await sources.InsertAsync(new SourceEntity
                    {
                        Url = ss.Url,
                        SourceType = ss.Type,
                        Status = SourceStatus.Unknown,
                        TicketKind = string.IsNullOrWhiteSpace(ss.TicketKind) ? "direct" : ss.TicketKind,
                        Label = string.IsNullOrWhiteSpace(ss.Label) ? null : ClampLabel(ss.Label),
                    }, ct);
                }
                seedSourceIds.Add(sourceId);
            }
            if (seedSourceIds.Count > 0)
            {
                // 一次性重排（幂等不膨胀）：种子源固定 0..n-1 号位，其余挂链按原相对次序顺延其后；
                // 重复灌种结果不变，不逐次后移
                var existingLinks = await links.GetByChannelAsync(channelId, ct);
                var others = existingLinks.Where(l => !seedSourceIds.Contains(l.SourceId)).ToList();
                var priority = 0;
                foreach (var sourceId in seedSourceIds)
                    await links.LinkAsync(channelId, sourceId, priority++, ct);
                foreach (var l in others)
                    await links.SetPriorityAsync(channelId, l.SourceId, priority++, ct);
            }
        }
    }

    /// <summary>黑名单清退（vc17 修「广告清理不生效」，按老板铁令重做：只清真死源和广告源，
    /// 不搞「不在种子并集就删」的覆盖式对账——vc16 整族剔除误伤活源已实锤）。口径：仅剔除有
    /// 实测坐实证据的死源/广告源主机族，内置与订阅供给一律同口径处置；其余源一律保留，
    /// 由探活与订阅同步治理。2026-12-02 全量核验 1435 条（种子 54+订阅去重 1403）：
    /// 下列主机族全部条目实拉均返回网页而非直播流（打赏页/维护页/门户页，零一直播流实锤），
    /// 按假源/广告页坐实拉黑；仅超时/无响应的疑死源不进名单，交探活判死。</summary>
    public static readonly string[] BlockedSourceHosts =
    [
        // 真机/多轮实测坐实
        "101.35.240.114",      // live.php 族：探源班+清源双坐实全 404 死源
        "txmov2.a.kwimgs.com", // 静态 MP4 冒充直播（广东卫视假源）
        "63.141.230.178",      // 购物台广告族：vc17 真机实锤（老板截图热线购物画面，央1中招）
        // 2026-12-02 19:1x 主班亲测坐实（老板令「广告源还在出现 盘清楚」）：美国族 5 主机 28 源
        // 全数实测失败——22 条列表通分片全 404、3 条「频道没有配置任何服务」、1 条「content is not
        // available in your area」、2 条连接失败；与 63.141 同族同运营（Nocix/GTHost 预算机，
        // 63.141 前科=实测通过照样播购物广告）。广告复发根因即此族：内容不可信+濒死，整族收编黑名单。
        // 2026-12-03 21:4x 翻案（老板令「收录 57 条」+探源班两轮抽帧逐帧亲看坐实）：74.91.26.218:82
        // （央视主链 13 源）与 38.75.136.137:98（央视专版 11 源）画面正常出帧，两主机移出黑名单；
        // 同族 107.150.60.122 / 198.204.228.26 / 204.12.221.218 无翻案证据，维持拉黑。
        "107.150.60.122", "198.204.228.26", "204.12.221.218",
        // 全量核验坐实：整族返回网页非直播流（零一例外）
        "t.061899.xyz", "zby.130519.xyz", "112.27.235.94:8000", "php.jdshipin.com",
        "i.mjh.nz", "nn.7x9d.cn", "live4play.uk", "www.goodiptv.club",
        "www.cdnstv.com:6398", "cdn6.163189.xyz", "cdn8.163189.xyz", "p.ytelc.com",
        "hls.gstv.com.cn", "ali.hlspull.yximgs.com", "hls.ningxiahuangheyun.com",
        "iptv.4666888.xyz", "jmp2.uk", "tmpstream.hyrtv.cn", "bcovlive-a.akamaihd.net",
        "hsplay-360.v.btime.com", "143.244.60.30", "91.247.68.229:8000", "bxtv.3a.ink",
        "fl2.moveonjoy.com",
        // 2026-12-03 21:4x 翻案（探源班两轮抽帧亲看坐实）：p8.vzan.com 湖南经视源画面正常，移出黑名单
        // （原 12-02 拉黑依据为该主机其他源实测失败，本条目无翻案冲突）。
        "tvfile.swrmt.com:80", "webcast.hkstv.tv",
        "gcalic.v.myalicdn.com", "dikcfc9915kp8.cloudfront.net", "kbsworld-ott.akamaized.net",
        "pili-live-hls-sjxgz2024.sobeylive.com", "rt-glb.rttv.com", "test1.live.sdetv.com.cn",
        "tv-trtworld.live.trt.com.tr",
        // 2026-12-03 21:0x 老板拍板（多源全量核查 87 帧亲看坐实）：live1.gatv.com.cn 族 2 源
        // （169/170 广安公共）实播「文旅乡村」台标非广安公共——错挂内容不可信，整族拉黑。
        "live1.gatv.com.cn",
    ];

    public static async Task PurgeBlockedAsync(Db db, CancellationToken ct)
    {
        var sources = new SourceRepository(db);
        var links = new ChannelSourceRepository(db);

        const int pageSize = 200;
        for (int offset = 0; ; )
        {
            var rows = await sources.GetPageAsync(offset, pageSize, ct).ConfigureAwait(false);
            if (rows.Count == 0) break;
            int deleted = 0;
            foreach (var src in rows)
            {
                if (string.IsNullOrWhiteSpace(src.Url)) continue;
                if (!BlockedSourceHosts.Any(h => src.Url.Contains(h, StringComparison.Ordinal))) continue;
                foreach (var link in await links.GetBySourceAsync(src.SourceId, ct).ConfigureAwait(false))
                    await links.UnlinkAsync(link.ChannelId, src.SourceId, ct).ConfigureAwait(false);
                await sources.DeleteAsync(src.SourceId, ct).ConfigureAwait(false);
                deleted++;
            }
            // vc3 审查修 2026-12-02：删行使表整体前移，OFFSET 相对跳行会漏检（清退不彻底复发面）——
            // 本页有删行则原地重扫，无删行才进下一页
            if (deleted == 0) offset += pageSize;
        }
    }

    /// <summary>错挂备源清退（2026-12-02 vc17 归并回归实锤）：CGTN 西语台官方流
    /// （espanol-liveali.cgtn.com）被旧底账带回，挂到阿语/法语台当备源——主源一断就播西语画面
    /// （vc16 修过一次，归并时复发）。口径：只拆「该源 × 非西语台」的错挂链接，源本身保留
    /// （西语台在用的活源，铁令不删源）；种子同步删两条错挂，存量升级库由此清退兜底。</summary>
    public const string CgtnEspanolHost = "espanol-liveali.cgtn.com";
    public const string CgtnEspanolChannel = "CGTN西班牙语";

    public static async Task PurgeMismatchedLanguageLinksAsync(Db db, CancellationToken ct)
    {
        var channels = new ChannelRepository(db);
        var sources = new SourceRepository(db);
        var links = new ChannelSourceRepository(db);

        const int pageSize = 200;
        for (int offset = 0; ; offset += pageSize)
        {
            var rows = await sources.GetPageAsync(offset, pageSize, ct).ConfigureAwait(false);
            if (rows.Count == 0) break;
            foreach (var src in rows)
            {
                if (string.IsNullOrWhiteSpace(src.Url) ||
                    !src.Url.Contains(CgtnEspanolHost, StringComparison.Ordinal)) continue;
                foreach (var link in await links.GetBySourceAsync(src.SourceId, ct).ConfigureAwait(false))
                {
                    var ch = await channels.GetByIdAsync(link.ChannelId, ct).ConfigureAwait(false);
                    if (ch is null || NormalizeName(ch.Name) == NormalizeName(CgtnEspanolChannel)) continue;
                    await links.UnlinkAsync(link.ChannelId, src.SourceId, ct).ConfigureAwait(false); // 只拆错挂，不删源
                }
            }
            if (rows.Count < pageSize) break;
        }
    }

    /// <summary>央1错挂清退（老板 2026-12-03 00:4x 真机截图令）：清退批已把湖南移动CDN/东南广电/
    /// 吉林中转移出央1，但老板卸载重装后央1名下仍有这三路——根因=应用清单未关系统备份
    /// （allowBackup 默认开），卸载重装时旧库被系统备份还原，预置库根本没机会落位。
    /// 口径：只拆「这三源 × 央1」的错挂链接，源本身保留（湖南移动CDN挂花旦综合、吉林中转挂吉林卫视
    /// 均为在册活源，铁令不删源）；存量还原库由此自愈，新装库本就不含错挂。</summary>
    public static readonly string[] Cctv1MovedOutUrls =
    [
        "http://liveplay-srs.voc.com.cn/hls/tv/134_180adf.m3u8",                        // 湖南移动CDN（正挂花旦综合）
        "http://221.7.175.154:8445/tsfile/live/1014_1.m3u8?key=txiptv&playlive=1&authid=0", // 吉林中转（正挂吉林卫视）
        "http://live.zohi.tv/video/s10001-fztv-3/index.m3u8",                            // 东南广电（清退批已出清）
    ];
    public const string Cctv1ChannelName = "CCTV1综合";

    public static async Task PurgeCctv1MovedOutLinksAsync(Db db, CancellationToken ct)
    {
        var channels = new ChannelRepository(db);
        var sources = new SourceRepository(db);
        var links = new ChannelSourceRepository(db);

        var cctv1 = await channels.FindByNameAsync(NormalizeName(Cctv1ChannelName), ct).ConfigureAwait(false);
        if (cctv1 is null) return;

        foreach (var url in Cctv1MovedOutUrls)
        {
            var src = await sources.FindByUrlAsync(url, ct).ConfigureAwait(false);
            if (src is null) continue;
            await links.UnlinkAsync(cctv1.ChannelId, src.SourceId, ct).ConfigureAwait(false); // 只拆错挂，不删源
        }
    }

    /// <summary>错挂拆链清单（老板 2026-12-03 21:0x 拍板「95拆链」）：多源全量核查 87 帧亲看坐实——
    /// 源实播别台内容却挂在指定台名下。口径：只拆「该源 × 指定台」错挂链接，源本身保留（铁令不删源）；
    /// 种子重灌由此自愈（组合根内灌种在先、拆链在后，同轮自洽，重复执行幂等）。</summary>
    public static readonly (string Url, string ChannelName)[] MismatchedLinksToUnlink =
    [
        // 95：延边卫视 bfgd 源实播 CCTV1 内容（帧上台标 CCTV-1综合，非延边卫视）
        ("http://120.76.248.139/live/bfgd/4200000117.m3u8", "延边卫视"),
    ];

    public static async Task PurgeMismatchedLinksAsync(Db db, CancellationToken ct)
    {
        var channels = new ChannelRepository(db);
        var sources = new SourceRepository(db);
        var links = new ChannelSourceRepository(db);

        foreach (var (url, channelName) in MismatchedLinksToUnlink)
        {
            var src = await sources.FindByUrlAsync(url, ct).ConfigureAwait(false);
            if (src is null) continue;
            var ch = await channels.FindByNameAsync(NormalizeName(channelName), ct).ConfigureAwait(false);
            if (ch is null) continue;
            await links.UnlinkAsync(ch.ChannelId, src.SourceId, ct).ConfigureAwait(false); // 只拆错挂，不删源
        }
    }
}
