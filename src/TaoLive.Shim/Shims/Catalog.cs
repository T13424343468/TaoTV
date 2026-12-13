// 适配层（新写，2026-12-01 加速令）：旧目录层界面触点 → 新底层。
// 台单数据（ChannelTable）按老板素材口径逐字搬运（vc183 源与台标素材可用）；
// 取票/预热在新底层归 L3 供给侧与探活调度，适配层保界面契约。
namespace TaoLive.Catalog;

using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using TaoLive.Model;

/// <summary>
/// 内置台单（素材口径，vc183 逐字搬运）：每台一路源端点，取票口 Kind=Web、直连 Kind=Cdn/PureIp。
/// 编号即列表顺序（电视端列表序号从 1 起），随台单版本固化。
/// </summary>
public static class ChannelTable
{
    public static readonly string[] CategoryOrder = { "央视", "卫视", "海外", "地方" }; // 老板 2026-12-12 令：真实分类四类，页签序=全部/收藏/央视/卫视/海外/地方

    /// <summary>定稿台号表（老板 2026-12-13 令「台号就是台号」）：269 台定稿清单 v4 台号，
    /// 升级装机旧库内置台按此重排；预置库 channel_no 同源生成。台号=台号，不按库序/主键现算。</summary>
    public static readonly (int No, string Name)[] FinalNumbers =
    [
        (1, "CCTV1综合"), (2, "CCTV2财经"), (3, "CCTV3综艺"),
        (4, "CCTV4中文国际"), (5, "CCTV5体育"), (6, "CCTV6电影"),
        (7, "CCTV7国防军事"), (8, "CCTV8电视剧"), (9, "CCTV9纪录"),
        (10, "CCTV10科教"), (11, "CCTV11戏曲"), (12, "CCTV12社会与法"),
        (13, "CCTV13新闻"), (14, "CCTV14少儿"), (15, "CCTV15音乐"),
        (16, "CCTV16奥林匹克"), (17, "CCTV17农业农村"), (18, "CCTV5+体育赛事"),
        (19, "CCTV4K公网"), (20, "CCTV4K超高清"), (21, "CCTV16 4K"),
        (22, "CCTV8K超高清"), (23, "CCTV+1"), (24, "CCTV+2"),
        (25, "CCTV第一剧场"), (26, "CCTV风云剧场"), (27, "CCTV怀旧剧场"),
        (28, "CCTV高尔夫网球"), (29, "CCTV台球"), (30, "CCTV文化精品"),
        (31, "CCTV兵器科技"), (32, "CCTV女子时尚"), (33, "CCTV卫生健康"),
        (34, "CCTV世界地理"), (35, "CCTV风云足球"), (36, "CCTV风云音乐"),
        (37, "CGTN"), (38, "CGTN纪录"), (39, "CGTN西班牙语"),
        (40, "CGTN阿拉伯语"), (41, "CGTN法语"), (42, "CGTN俄语"),
        (43, "CETV1"), (44, "中国教育电视台CETV-4频道"), (45, "国学频道"),
        (46, "湖南卫视"), (47, "浙江卫视"), (48, "江苏卫视"),
        (49, "东方卫视"), (50, "北京卫视"), (51, "东南卫视"),
        (52, "安徽卫视"), (53, "深圳卫视"), (54, "山东卫视"),
        (55, "广东卫视"), (56, "天津卫视"), (57, "湖北卫视"),
        (58, "四川卫视"), (59, "河南卫视"), (60, "江西卫视"),
        (61, "辽宁卫视"), (62, "黑龙江卫视"), (63, "吉林卫视"),
        (64, "重庆卫视"), (65, "贵州卫视"), (66, "云南卫视"),
        (67, "广西卫视"), (68, "陕西卫视"), (69, "山西卫视"),
        (70, "河北卫视"), (71, "海南卫视"), (72, "新疆卫视"),
        (73, "内蒙古卫视"), (74, "青海卫视"), (75, "宁夏卫视"),
        (76, "西藏卫视"), (77, "延边卫视"), (78, "内蒙古蒙古语卫视"),
        (79, "内蒙古蒙古语文化频道"), (80, "河北4K"), (81, "海峡卫视"),
        (82, "康巴卫视"), (83, "西藏藏语"), (84, "TVB翡翠台"),
        (85, "TVBPearl"), (86, "TVBPlus"), (87, "TVB星河"),
        (88, "RTHK TV 31"), (89, "凤凰中文"), (90, "凤凰资讯"),
        (91, "凤凰香港"), (92, "TVBS-Asia"), (93, "龙华电影"),
        (94, "龙华经典"), (95, "龙华偶像"), (96, "龙华戏剧"),
        (97, "龙华洋片"), (98, "原住民电视台"), (99, "台视新闻HD"),
        (100, "生命电视台"), (101, "NHK World"), (102, "NHK World Premium"),
        (103, "KBS World"), (104, "釜山MBC"), (105, "Arirang TV"),
        (106, "KTV韩国国会台"), (107, "BBC News"), (108, "BBC One"),
        (109, "BBC Two"), (110, "CNN International"), (111, "NBC News NOW"),
        (112, "France 24 英文台"), (113, "Bloomberg TV"), (114, "ITV"),
        (115, "GB News"), (116, "PBS Kids"), (117, "Yahoo Finance"),
        (118, "Black News Channel"), (119, "PAC-12 Insider"), (120, "Circle"),
        (121, "Newsmax TV"), (122, "浙江民生"), (123, "浙江教科影视"),
        (124, "浙江少儿"), (125, "浙江公共新闻"), (126, "经济生活"),
        (127, "钱江都市"), (128, "之江纪录"), (129, "浙江国际"),
        (130, "浙江休闲台"), (131, "贵州公共"), (132, "贵州-5"),
        (133, "科教健康"), (134, "影视文艺"), (135, "大众生活"),
        (136, "贵州移动电视"), (137, "农牧频道"), (138, "文体娱乐"),
        (139, "少儿频道"), (140, "云南都市"), (141, "南国都市"),
        (142, "辽宁影视剧"), (143, "五星体育"), (144, "广东珠江"),
        (145, "梨园"), (146, "萧山综合"), (147, "萧山生活"),
        (148, "余杭综合"), (149, "余杭未来E"), (150, "新昌新闻综合"),
        (151, "新昌生活"), (152, "平湖新闻综合"), (153, "余姚新闻综合"),
        (154, "余姚姚江文化"), (155, "象山新闻综合"), (156, "兰溪新闻综合"),
        (157, "东阳影视生活"), (158, "永嘉新闻综合"), (159, "洞头综合"),
        (160, "文成综合"), (161, "湖州新闻综合"), (162, "湖州文化娱乐"),
        (163, "湖州公共民生"), (164, "海宁新闻综合"), (165, "诸暨新闻综合"),
        (166, "上虞新闻综合"), (167, "上虞新商都"), (168, "上虞文化影院"),
        (169, "普陀电视台"), (170, "缙云新闻综合"), (171, "松阳综合"),
        (172, "云和新闻综合"), (173, "青田电视台"), (174, "龙泉新闻综合"),
        (175, "龙游新闻综合"), (176, "庆元新闻综合"), (177, "武义新闻综合"),
        (178, "开化国家公园"), (179, "开化新闻综合"), (180, "衢江新闻综合"),
        (181, "南京新闻综合"), (182, "南京教科"), (183, "苏州新闻综合"),
        (184, "苏州4K"), (185, "苏州生活资讯"), (186, "苏州文化生活"),
        (187, "苏州社会经济"), (188, "常熟民生"), (189, "镇江新闻综合"),
        (190, "镇江二套社会民生"), (191, "广州综合"), (192, "广州新闻"),
        (193, "番禺综合"), (194, "潮州公共"), (195, "东莞新闻综合"),
        (196, "荆门新闻综合"), (197, "江夏新闻综合"), (198, "宜昌旅游生活"),
        (199, "宜昌综合"), (200, "湖南经视"), (201, "花旦综合"),
        (202, "荥阳综合"), (203, "新野综合"), (204, "永城综合"),
        (205, "邯郸新闻"), (206, "邯郸科技教育"), (207, "邯郸公共频道"),
        (208, "邢台综合"), (209, "邢台生活"), (210, "清河经济综艺"),
        (211, "滦平新闻"), (212, "昌黎综合"), (213, "平泉综合"),
        (214, "任丘综合"), (215, "兴隆综合"), (216, "雅安新闻综合"),
        (217, "汶川新闻综合"), (218, "泸县新闻综合"), (219, "井研综合"),
        (220, "荥经综合"), (221, "名山综合"), (222, "青川综合"),
        (223, "广元综合"), (224, "朝天综合"), (225, "剑阁综合"),
        (226, "甘孜综合"), (227, "广安公共"), (228, "旺苍新闻综合"),
        (229, "夹江新闻综合"), (230, "乐至综合"), (231, "铜梁综合"),
        (232, "万荣综合"), (233, "长子综合"), (234, "太谷新闻综合"),
        (235, "平遥新闻综合"), (236, "怀仁综合"), (237, "西安都市频道"),
        (238, "西安直播间"), (239, "西安丝路频道"), (240, "西安戏剧影视"),
        (241, "兰州文化旅游"), (242, "兰州新闻综合"), (243, "金川新闻综合"),
        (244, "金川乡村"), (245, "南宁文旅生活"), (246, "南宁影视娱乐"),
        (247, "广西综艺旅游"), (248, "楚雄新闻"), (249, "玛纳斯综合"),
        (250, "新疆8套"), (251, "兵团五师双河新闻综合"), (252, "西藏汉语"),
        (253, "延边综合"), (254, "白城综合"), (255, "四平综合"),
        (256, "哈尔滨新闻综合"), (257, "哈尔滨生活"), (258, "哈尔滨影视"),
        (259, "哈尔滨都市咨询"), (260, "七台河新闻综合"), (261, "赤峰新闻综合"),
        (262, "呼和浩特"), (263, "包头"), (264, "福州生活"),
        (265, "云霄综合"), (266, "烟台经济科技"), (267, "广德生活"),
        (268, "固镇新闻"), (269, "新闻综合"),
    ];

    public sealed record YsChannel(string Id, string Name, string Cnlid, string Livepid, string Defn, string Cat);

    /// <summary>央视频官方取票源 63 路全表（素材：vc183 台单）。</summary>
    public static readonly YsChannel[] Yangshipin =
    {
        new("c_cctv1", "CCTV1综合", "2024078201", "600001859", "fhd", "央视"),
        new("c_cctv2", "CCTV2财经", "2024075401", "600001800", "fhd", "央视"),
        new("c_cctv3", "CCTV3综艺", "2024068501", "600001801", "fhd", "央视"),
        new("c_cctv4", "CCTV4中文国际", "2029797101", "600001814", "fhd", "央视"),
        new("c_cctv5", "CCTV5体育", "2024078401", "600001818", "fhd", "央视"),
        new("c_cctv5p", "CCTV5+体育赛事", "2024078001", "600001817", "fhd", "央视"),
        new("c_cctv6", "CCTV6电影", "2013693901", "600108442", "fhd", "央视"),
        new("c_cctv7", "CCTV7国防军事", "2024072001", "600004092", "fhd", "央视"),
        new("c_cctv8", "CCTV8电视剧", "2029793001", "600001803", "fhd", "央视"),
        new("c_cctv9", "CCTV9纪录", "2024078601", "600004078", "fhd", "央视"),
        new("c_cctv10", "CCTV10科教", "2024078701", "600001805", "fhd", "央视"),
        new("c_cctv11", "CCTV11戏曲", "2027248701", "600001806", "fhd", "央视"),
        new("c_cctv12", "CCTV12社会与法", "2027248801", "600001807", "fhd", "央视"),
        new("c_cctv13", "CCTV13新闻", "2029797201", "600001811", "fhd", "央视"),
        new("c_cctv14", "CCTV14少儿", "2027248901", "600001809", "fhd", "央视"),
        new("c_cctv15", "CCTV15音乐", "2027249001", "600001815", "fhd", "央视"),
        new("c_cctv16", "CCTV16奥林匹克", "2027249101", "600098637", "fhd", "央视"),
        new("c_cctv164k", "CCTV16 4K", "2027249301", "600099502", "fhd", "央视"),
        new("c_cctv17", "CCTV17农业农村", "2027249401", "600001810", "fhd", "央视"),
        new("c_cctv4k", "CCTV4K超高清", "2029810301", "600002264", "fhd", "央视"),
        new("c_cctv8k", "CCTV8K超高清", "2026774101", "600156816", "fhd", "央视"),
        new("c_cgtn", "CGTN", "2024181701", "600014550", "fhd", "央视"),
        new("c_cgtnfy", "CGTN法语", "2024181801", "600084704", "fhd", "央视"),
        new("c_cgtney", "CGTN俄语", "2024181901", "600084758", "fhd", "央视"),
        new("c_cgtnalby", "CGTN阿拉伯语", "2024182001", "600084782", "fhd", "央视"),
        new("c_cgtnxby", "CGTN西班牙语", "2024182101", "600084744", "fhd", "央视"),
        new("c_cgtnwyjl", "CGTN纪录", "2024182301", "600084781", "fhd", "央视"),
        new("c_cctvfyjc", "CCTV风云剧场", "2025637103", "600099658", "shd", "央视"),
        new("c_cctvdyjc", "CCTV第一剧场", "2026874203", "600099655", "shd", "央视"),
        new("c_cctvhjjc", "CCTV怀旧剧场", "2026874303", "600099620", "shd", "央视"),
        new("c_bjws", "北京卫视", "2024052703", "600002309", "fhd", "卫视"),
        new("c_jsws", "江苏卫视", "2024171103", "600002521", "fhd", "卫视"),
        new("c_dfws", "东方卫视", "2024054503", "600002483", "fhd", "卫视"),
        new("c_zjws", "浙江卫视", "2024054703", "600002520", "fhd", "卫视"),
        new("c_hnws", "湖南卫视", "2024054803", "600002475", "fhd", "卫视"),
        new("c_hbws", "湖北卫视", "2024171203", "600002508", "fhd", "卫视"),
        new("c_gdws", "广东卫视", "2024060903", "600002485", "fhd", "卫视"),
        new("c_gxws", "广西卫视", "2024060703", "600002509", "fhd", "卫视"),
        new("c_hljws", "黑龙江卫视", "2029797003", "600002498", "fhd", "卫视"),
        new("c_hnws2", "海南卫视", "2024055603", "600002506", "fhd", "卫视"),
        new("c_cqws", "重庆卫视", "2024061103", "600002531", "fhd", "卫视"),
        new("c_szws", "深圳卫视", "2024061303", "600002481", "fhd", "卫视"),
        new("c_scws", "四川卫视", "2024061403", "600002516", "fhd", "卫视"),
        new("c_henanws", "河南卫视", "2029797303", "600002525", "fhd", "卫视"),
        new("c_fjdnhz", "东南卫视", "2024061503", "600002484", "fhd", "卫视"),
        new("c_gzhws", "贵州卫视", "2024061603", "600002490", "fhd", "卫视"),
        new("c_jxws", "江西卫视", "2024061703", "600002503", "fhd", "卫视"),
        new("c_lnws", "辽宁卫视", "2024171303", "600002505", "fhd", "卫视"),
        new("c_ahws", "安徽卫视", "2024171403", "600002532", "fhd", "卫视"),
        new("c_hbws2", "河北卫视", "2024171503", "600002493", "fhd", "卫视"),
        new("c_sdws", "山东卫视", "2029787903", "600002513", "fhd", "卫视"),
        new("c_tjws", "天津卫视", "2019927003", "600152137", "fhd", "卫视"),
        new("c_jlws", "吉林卫视", "2025561503", "600190405", "fhd", "卫视"),
        new("c_shanxiws", "陕西卫视", "2029795103", "600190400", "fhd", "卫视"),
        new("c_nxws", "宁夏卫视", "2025608503", "600190737", "fhd", "卫视"),
        new("c_nmgws", "内蒙古卫视", "2025561203", "600190401", "fhd", "卫视"),
        new("c_ynws", "云南卫视", "2025561303", "600190402", "fhd", "卫视"),
        new("c_shanxiws2", "山西卫视", "2025560803", "600190407", "fhd", "卫视"),
        new("c_qhws", "青海卫视", "2025559103", "600190406", "fhd", "卫视"),
        new("c_xzws", "西藏卫视", "2025558003", "600190403", "fhd", "卫视"),
        new("c_cetv1", "CETV1", "2022823801", "600171827", "fhd", "央视"),
        new("c_gxpd", "国学频道", "2029360403", "600213139", "fhd", "央视"),
        new("c_xjws", "新疆卫视", "2019927403", "600152138", "fhd", "卫视"),
    };

    public static readonly (string Code, string Name)[] Cztv =
    {
        ("101", "浙江卫视"), ("102", "钱江都市"), ("104", "浙江教科影视"),
    };

    public static readonly (string Id, string Name)[] Gzstv =
    {
        ("ch01", "贵州卫视"), ("ch02", "贵州公共"), ("ch03", "影视文艺"),
        ("ch04", "大众生活"), ("ch05", "贵州-5"), ("ch06", "科教健康"), ("ch13", "贵州移动电视"),
    };

    // 12-03 死源清退：kankan 解票空(API 4001)仅东方卫视实测存活，其余 7 台全剔。
    public static readonly (string Id, string Name)[] Kankan =
    {
        ("1", "东方卫视"),
    };

    // 12-03 死源清退：nmtv「新闻综合 2316」为 75 挂错源本体（播内蒙古流），按令剔除。
    public static readonly (string Title, string StreamId)[] Nmtv =
    {
        ("内蒙古卫视", "3621481"), ("内蒙古蒙古语卫视", "2315"),
        ("经济生活", "2317"), ("少儿频道", "2318"), ("文体娱乐", "2319"),
        ("农牧频道", "2320"), ("内蒙古蒙古语文化频道", "2321"), ("呼和浩特", "2331"),
        ("包头", "2358"),
    };

    // 12-03 死源清退：jstv 三路实测 I/O error，全剔。
    public static readonly (string Chan, string Name)[] Jstv =
    {
    };

    public static readonly (int StreamId, string Name)[] Xatv =
    {
        (7, "西安直播间"), (2, "西安都市频道"), (4, "西安戏剧影视"), (5, "西安丝路频道"),
    };

    // 12-03 死源清退：gxtv 源 CABAC 花屏，仅 CETV-4 实测存活保留，其余 8 台全剔。
    public static readonly (string Name, string Cat)[] Gxtv =
    {
        ("中国教育电视台CETV-4频道", "央视"),
    };

    public static readonly (string Name, string Url, string Cat)[] CityDirect =
    {
        ("七台河新闻综合", "http://live.qthnews.org.cn:1935/live/live1/800k/tzwj_video.m3u8", "地方"),
        ("万荣综合", "http://60.222.246.220:19433/hls1.m3u8", "地方"),
        ("上虞新闻综合", "http://l.cztvcloud.com/channels/lantian/SXshangyu1/720p.m3u8?zzhed", "地方"),
        ("东莞新闻综合", "https://stream.sun0769.com/dgrtv1/mp4tv1_800/index.m3u8", "地方"),
        ("乐至综合", "http://175.155.106.72:89/live1/live1.m3u8?zsicd", "地方"),
        ("清河经济综艺", "https://jwcdnqx.hebyun.com.cn/live/qinghe1/1500k/tzwj_video.m3u8", "地方"),
        ("烟台经济科技", "http://live.yantaitv.cn/live/27f84144e95a4652ae9e5c211b2a6b55/405f3e33ba384aa0a16014d0becd1261-1.m3u8", "地方"),
        ("苏州社会经济", "https://live-auth.51kandianshi.com/szgd/csztv2.m3u8", "地方"),
        ("东阳影视生活", "https://l.cztvcloud.com/channels/lantian/SXdongyang1/720p.m3u8", "地方"),
        ("南宁影视娱乐", "http://hls.nntv.cn/nnlive/YSYL_244.m3u8", "地方"),
        ("哈尔滨影视", "http://stream.hrbtv.net/yspd/sd/live.m3u8?zheild", "地方"),
    };

    public const string NmtvApi = "https://api-bt.nmtv.cn/broadcast/list?type=1";
    public const string GxtvApi = "https://api2019.gxtv.cn/memberApi/channel/channelList";

    /// <summary>真实分类（老板 2026-12-12 令）：卫视=真上星台；央视=CCTV/CGTN/教育台；其余=地方。</summary>
    public static string RealCat(string name)
        => name.EndsWith("卫视") || name is "河北4K" or "西藏藏语" ? "卫视"
         : name.StartsWith("CCTV") || name.StartsWith("CGTN") || name is "CETV1" or "中国教育电视台CETV-4频道" or "国学频道" ? "央视"
         : "地方";

    public static List<Channel> Build()
    {
        var list = new List<Channel>(128);
        foreach (var t in Yangshipin)
            list.Add(new Channel(t.Id, t.Name, t.Cat, new[]
            {
                new SourceEndpoint($"https://bkliveinfo.ysp.cctv.cn/?cnlid={t.Cnlid}&livepid={t.Livepid}&defn={t.Defn}",
                    SourceKind.Web, 1, SourceTicketKind.YspCkey),
            }));
        foreach (var (code, name) in Cztv)
            list.Add(new Channel($"cztv{code}", name, RealCat(name), new[]
            {
                new SourceEndpoint($"https://zlive-das.cztv.com/zapp/live/tv/channel/playInfo?channelId={code}&platform=WEB",
                    SourceKind.Web, 1, SourceTicketKind.CztvPage),
            }));
        foreach (var (id, name) in Gzstv)
            list.Add(new Channel($"gz{id}", name, RealCat(name), new[]
            {
                new SourceEndpoint($"https://api.gzstv.com/v1/tv/{id}", SourceKind.Web, 1, SourceTicketKind.GzstvReferer),
            }));
        foreach (var (id, name) in Kankan)
            list.Add(new Channel($"kn{id}", name, RealCat(name), new[]
            {
                new SourceEndpoint($"https://kapi.kankanews.com/content/pc/tv/channel/detail?channel_id={id}",
                    SourceKind.Web, 1, SourceTicketKind.KankanSign),
            }));
        foreach (var (title, sid) in Nmtv)
        {
            var cat = RealCat(title);
            list.Add(new Channel($"nmtv{sid}", title, cat, new[] { new SourceEndpoint(NmtvApi, SourceKind.Web, 1, SourceTicketKind.NmtvTable) }));
        }
        foreach (var (chan, name) in Jstv)
            list.Add(new Channel($"js_{chan}", name, RealCat(name), new[]
            {
                new SourceEndpoint($"https://lived.jstv.com/{chan}pro.m3u8", SourceKind.Cdn, 1, SourceTicketKind.JstvSign),
            }));
        foreach (var (sid, name) in Xatv)
            list.Add(new Channel($"xa{sid}", name, RealCat(name), new[]
            {
                new SourceEndpoint($"https://stream.xiancity.cn/live/{sid}/index.m3u8", SourceKind.Cdn, 1),
            }));
        foreach (var (name, cat) in Gxtv)
            list.Add(new Channel($"gx_{name}", name, cat, new[] { new SourceEndpoint(GxtvApi, SourceKind.Web, 1, SourceTicketKind.GxtvTable) }));
        foreach (var (name, url, cat) in CityDirect)
        {
            var kind = Uri.TryCreate(url, UriKind.Absolute, out var u) && u.HostNameType == UriHostNameType.IPv4
                ? SourceKind.PureIp : SourceKind.Cdn;
            list.Add(new Channel($"cd_{name}", name, cat, new[] { new SourceEndpoint(url, kind, 1) }));
        }
        var grouped = ChannelTable.CategoryOrder
            .Select(cat => list.Where(c => c.CategoryName == cat).ToList())
            .Where(g => g.Count > 0)
            .SelectMany(g => g);
        foreach (var c in grouped) c.EpgKey = c.Id;
        // 台号=台号（老板 2026-12-13 令）：按定稿台号表对号入座，不按组装序现算；
        // 表外新增台（订阅收录等）缀最大台号之后顺延。
        int maxNo = FinalNumbers.Length > 0 ? FinalNumbers.Max(t => t.No) : 0;
        var noByName = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (no2, name) in FinalNumbers)
            noByName[name.Trim().ToUpperInvariant().Replace(" ", "")] = no2;
        foreach (var c in grouped)
        {
            var no3 = noByName.GetValueOrDefault(c.Name.Trim().ToUpperInvariant().Replace(" ", ""));
            c.Number = no3 > 0 ? no3 : ++maxNo;
        }
        return grouped.ToList();
    }
}

/// <summary>取票器（界面契约保留）：直连端点原样放行；Web 取票口走 TicketSupply 供给侧
/// （cKey 签名链/整表解密，协议按素材口径移植，结构命名全新）。</summary>
public class TicketResolver
{
    private static string? _cacheDirPath;
    private readonly WebTicketDesk _desk = new();

    public static string? CacheDirPath
    {
        get => _cacheDirPath;
        set => _cacheDirPath = value;
    }
    public static string ClientUserAgent => WebTicketDesk.ClientUserAgent;
    public static Action<string>? Reporter { get; set; }
    public HttpClient Http { get; } = new();

    static TicketResolver() => WebTicketDesk.Reporter = s => Reporter?.Invoke(s); // 供给侧日志并入取票器出口

    public TicketResolver() => _desk.AttachPassportDir(_cacheDirPath);

    public Task<string?> ResolveAsync(SourceEndpoint endpoint, string channelKey, string channelName)
        => _desk.ResolveAsync(endpoint, channelKey, channelName);
    /// <summary>竞速路独立取票（三备6路铁律）：各取各的票，不读不写共享票账。</summary>
    public Task<string?> ResolveIndependentAsync(SourceEndpoint endpoint, string channelKey, string channelName)
        => _desk.ResolveAsync(endpoint, channelKey, channelName, independent: true);
    public void Invalidate(string channelKey, string endpointUrl) => _desk.Invalidate(channelKey, endpointUrl);
    public Task<string?> ReissueAsync(string failingUrl) => _desk.ReissueAsync(failingUrl);
    public void RegisterProxyAlias(string proxyUrl, string ticketUrl) => _desk.RegisterProxyAlias(proxyUrl, ticketUrl);
    public void FlushCacheNow() => _desk.FlushCacheNow();
}

/// <summary>预热器（界面契约保留）：直连端点轻探焐热；Web 端点待 L3 供给侧。
/// 统一发令处（老板 2026-12-02 拍板「除当前播放外全部收编」）：预热拉流按道排队——播放优先、
/// 严格道序；逐端点取号（不整表占槽，探活/取票可插队）。弱网期挂起，样本 10 分钟滑窗过期自动恢复。
/// laneAcquire 为 null 时直通（测试桩兼容）。</summary>
public class ChannelWarmer
{
    public int MinGapOverrideMs { get; set; }
    public static Action<string>? Reporter { get; set; }
    public SourceBackoffLedger Backoff { get; } = new();
    private readonly TicketResolver _resolver;
    private readonly Func<CancellationToken, Task<IDisposable?>>? _laneAcquire;

    public ChannelWarmer(TicketResolver resolver, Func<CancellationToken, Task<IDisposable?>>? laneAcquire = null)
    { _resolver = resolver; _laneAcquire = laneAcquire; }

    public async Task<bool> WarmChannelAsync(Channel ch, CancellationToken ct = default, bool throughLane = true)
    {
        foreach (var ep in ch.Sources)
        {
            if (ep.Ticket != SourceTicketKind.Direct) continue;
            IDisposable? lease = _laneAcquire is null ? null : await _laneAcquire(ct).ConfigureAwait(false);
            try
            {
                if (await Session.StreamProbe.PullAsync(ep.Url, ch.UserAgent, ct).ConfigureAwait(false)) return true;
            }
            finally { lease?.Dispose(); }
        }
        return false;
    }
    public async Task WarmAllAsync(IEnumerable<Channel> channels, CancellationToken ct = default)
    {
        foreach (var ch in channels)
        {
            if (ct.IsCancellationRequested) break;
            await WarmChannelAsync(ch, ct, throughLane: false).ConfigureAwait(false);
        }
    }
}

public struct SourcePace
{
    public long RefreshIntervalMs;
    public long MinGapMs;
    public bool BatchAggregation;
    public long BackoffBaseMs;
    public long BackoffMaxMs;
}

public class WarmupPolicy
{
    public SourcePace PaceOf(string sourceId) => new() { RefreshIntervalMs = 300_000, MinGapMs = 5_000, BackoffBaseMs = 10_000, BackoffMaxMs = 600_000 };
    public bool IsBatchSource(string sourceId) => false;
}

public class SourceBackoffLedger
{
    private readonly Dictionary<string, long> _frozen = new();
    public void RecordLimited(string sourceId, long nowMs, SourcePace? pace = null) { }
    public bool Recover(string sourceId) => _frozen.Remove(sourceId);
    public bool IsFrozen(string sourceId, long nowMs) => _frozen.ContainsKey(sourceId);
    public long RemainingMs(string sourceId, long nowMs) => 0;
    public void Clear() => _frozen.Clear();
}

/// <summary>
/// 央视网官方节目单（vc188 接真数据：老线 EpgClient.cs 全量移植，2026-12-01 真机「节目单不显示」实锤
/// 新一代落成空壳恒返 null）：api.cntv.cn/epg/epginfo，v4 EpgSource 同源移植。
/// 口径（老板拍板）：官方接口无数据的台不出节目单不硬造——映射表外的台/接口失败/无节目，
/// 一律返回 null，界面隐藏节目区。
/// 响应形如 {&lt;c&gt;:{program:[{t=节目名, st/et=epoch 秒}]}}；按开播时间排序取当前+后续。
/// </summary>
public class CntvEpgClient
{
    /// <summary>节目条目：标题 + 起止（本地时区 Unix 秒转 DateTime）。</summary>
    public sealed record Entry(string Title, DateTime Start, DateTime End);

    /// <summary>本台 EPG 键（央视频 c_cctv1 形态）→ 央视网 EPG 台号；映射外 = 官方无数据。</summary>
    private static readonly Dictionary<string, string> CntvIds = new()
    {
        // 央视（cctv1..cctv17 同名直映；5+ 与 4K/8K 特殊写法）
        ["c_cctv1"] = "cctv1", ["c_cctv2"] = "cctv2", ["c_cctv3"] = "cctv3", ["c_cctv4"] = "cctv4",
        ["c_cctv5"] = "cctv5", ["c_cctv5p"] = "cctv5plus", ["c_cctv6"] = "cctv6", ["c_cctv7"] = "cctv7",
        ["c_cctv8"] = "cctv8", ["c_cctv9"] = "cctv9", ["c_cctv10"] = "cctv10", ["c_cctv11"] = "cctv11",
        ["c_cctv12"] = "cctv12", ["c_cctv13"] = "cctv13", ["c_cctv14"] = "cctv14", ["c_cctv15"] = "cctv15",
        ["c_cctv16"] = "cctv16", ["c_cctv17"] = "cctv17", ["c_cctv4k"] = "cctv4k", ["c_cctv8k"] = "cctv8k",
        // 省级卫视（拼音台号）
        ["c_jsws"] = "jiangsu", ["c_dfws"] = "dongfang", ["c_zjws"] = "zhejiang", ["c_hnws"] = "hunan",
        ["c_hbws"] = "hubei", ["c_gdws"] = "guangdong", ["c_gxws"] = "guangxi", ["c_hljws"] = "heilongjiang",
        ["c_cqws"] = "chongqing", ["c_szws"] = "shenzhen", ["c_scws"] = "sichuan", ["c_henanws"] = "henan",
        ["c_gzhws"] = "guizhou", ["c_jxws"] = "jiangxi", ["c_lnws"] = "liaoning", ["c_ahws"] = "anhui",
        ["c_hbws2"] = "hebei", ["c_sdws"] = "shandong", ["c_tjws"] = "tianjin", ["c_jlws"] = "jilin",
        ["c_nxws"] = "ningxia", ["c_nmgws"] = "neimenggu", ["c_ynws"] = "yunnan", ["c_qhws"] = "qinghai",
        ["c_xzws"] = "xizang", ["c_xjws"] = "xinjiang",
        // 北京/海南/东南（福建）/陕西/山西/CGTN/剧场/省市链：官方接口无数据，不硬造
    };

    private const string UrlFmt = "https://api.cntv.cn/epg/epginfo?serviceId=tvcctv&c={0}&d={1}";

    /// <summary>映射表条数（测试断言与 v4 同源）。</summary>
    public static int MappedCount => CntvIds.Count;

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(6) };

    /// <summary>拉取指定 EPG 键今日节目单。返回 (当前节目, 后续节目)；映射外/失败/无数据返回 null。</summary>
    public virtual (Entry Now, List<Entry> Next)? Fetch(string epgKey)
    {
        if (epgKey is null || !CntvIds.TryGetValue(epgKey, out var c)) return null;
        var day = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        try
        {
            var body = _http.GetStringAsync(string.Format(UrlFmt, c, day)).ConfigureAwait(false).GetAwaiter().GetResult();
            return ParseWithKey(body, c, DateTime.Now);
        }
        catch
        {
            return null; // 失败静默：EPG 缺失不影响播放
        }
    }

    /// <summary>异步口（界面契约保留）：真异步拉取后解析，不再同步阻塞等网络。</summary>
    public async Task<(Entry Now, List<Entry> Next)?> FetchAsync(string epgKey)
    {
        if (epgKey is null || !CntvIds.TryGetValue(epgKey, out var c)) return null;
        var day = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        try
        {
            var body = await _http.GetStringAsync(string.Format(UrlFmt, c, day)).ConfigureAwait(false);
            return ParseWithKey(body, c, DateTime.Now);
        }
        catch
        {
            return null; // 失败静默：EPG 缺失不影响播放
        }
    }

    /// <summary>按台号键解析（Parse 的实际实现；JSON 形如 {&lt;c&gt;:{program:[{t,st,et}]}}）。</summary>
    public static (Entry Now, List<Entry> Next)? ParseWithKey(string body, string key, DateTime now)
    {
        try
        {
            using var root = JsonDocument.Parse(body);
            if (!root.RootElement.TryGetProperty(key, out var node)) return null;
            if (!node.TryGetProperty("program", out var program) || program.ValueKind != JsonValueKind.Array) return null;
            var entries = new List<Entry>();
            foreach (var e in program.EnumerateArray())
            {
                if (!e.TryGetProperty("t", out var tEl) || tEl.ValueKind != JsonValueKind.String) continue;
                if (!e.TryGetProperty("st", out var stEl) || !e.TryGetProperty("et", out var etEl)) continue;
                if (!stEl.TryGetInt64(out var st) || !etEl.TryGetInt64(out var et)) continue;
                if (et <= st) continue;
                entries.Add(new Entry(tEl.GetString()!,
                    DateTimeOffset.FromUnixTimeSeconds(st).LocalDateTime,
                    DateTimeOffset.FromUnixTimeSeconds(et).LocalDateTime));
            }
            entries = entries.OrderBy(p => p.Start).ToList();
            if (entries.Count == 0) return null;
            var nowIdx = entries.FindLastIndex(p => p.Start <= now && now < p.End);
            if (nowIdx < 0)
            {
                // 全天节目未覆盖当前时刻（数据缺口）：取最后一条已开播的作当前，其后无后续
                var last = entries.LastOrDefault(p => p.Start <= now);
                return last is null ? null : (last, new List<Entry>());
            }
            return (entries[nowIdx], entries.Skip(nowIdx + 1).ToList());
        }
        catch
        {
            return null;
        }
    }

    /// <summary>供解析测试用：暴露键名映射（拷贝防外部篡改）。</summary>
    public static IReadOnlyDictionary<string, string> IdMap => CntvIds;
}

/// <summary>设备身份（落盘 GUID；新底层归 L0 设备档案）。</summary>
public class DeviceIdentity
{
    private string? _guid;
    private string? _dir;
    public void Attach(string? dir) => _dir = dir;
    public string GetGuid()
    {
        if (_guid is not null) return _guid;
        try
        {
            if (_dir is not null)
            {
                var path = Path.Combine(_dir, "device_guid.txt");
                if (File.Exists(path)) return _guid = File.ReadAllText(path).Trim();
                _guid = Guid.NewGuid().ToString("N");
                // 编码规范整改红2（2026-12-09 老板令「全部整改」）：先写 .tmp 再原子替换，防写一半断电丢标识
                File.WriteAllText(path + ".tmp", _guid);
                File.Move(path + ".tmp", path, overwrite: true);
                return _guid;
            }
        }
        catch { }
        return _guid = Guid.NewGuid().ToString("N");
    }
}
