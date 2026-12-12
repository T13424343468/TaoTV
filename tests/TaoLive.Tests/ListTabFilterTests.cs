using TaoLive.Session;
using TaoLive.Model;
using Xunit;

namespace TaoLive.Tests;

/// <summary>
/// 页签口径批（老板 2026-12-12 令）回归护栏：
/// 真实分类四类一一对应——央视/卫视/海外各归各；地方收编城市台与自有源；CGTN/教育台归央视。
/// 断言先行（编码规范一.10）：什么输入、什么预期，逐条落明。
/// </summary>
public class ListTabFilterTests
{
    private static Channel Ch(int n, string name, ChannelCategory cat) => new()
    {
        Number = n, Name = name, Category = cat, SourceId = $"src{n}",
        SourceEndpoints = { new SourceEndpoint($"http://s{n}/live.m3u8", SourceKind.Cdn, 0) },
    };

    private static readonly Channel[] Sample =
    {
        Ch(1, "CCTV1综合", ChannelCategory.Cctv),
        Ch(2, "CGTN纪录", ChannelCategory.Cctv),   // 老板 12-12 令：CGTN 归央视
        Ch(3, "CETV1", ChannelCategory.Cctv),      // 老板 12-12 令：教育台归央视
        Ch(4, "浙江卫视", ChannelCategory.Satellite),
        Ch(5, "杭州综合", ChannelCategory.Local),
        Ch(6, "我的自有台", ChannelCategory.UserSource),
        Ch(7, "TVBS", ChannelCategory.Overseas),
        Ch(8, "VoA TV China", ChannelCategory.Overseas),
    };

    private static bool Always(Channel _) => true;

    [Fact]
    public void Overseas_Tab_OverseasOnly()
    {
        var got = ListTabs.Filter(ListTabs.Tab.Overseas, Sample, Always);
        // 断言：海外页签只放海外台（真实分类一一对应，央视/卫视/地方不混入）。
        Assert.Equal(["TVBS", "VoA TV China"], got.Select(c => c.Name));
    }

    [Fact]
    public void Cctv_Tab_IncludesCgtnAndEtv()
    {
        // 断言：央视页签含 CGTN 与教育台（老板 12-12 令），按频道表原序。
        var cctv = ListTabs.Filter(ListTabs.Tab.Cctv, Sample, Always);
        Assert.Equal(["CCTV1综合", "CGTN纪录", "CETV1"], cctv.Select(c => c.Name));
    }

    [Fact]
    public void Satellite_Tab_TrueSatelliteOnly()
    {
        // 断言：卫视页签只放真上星台。
        var sat = ListTabs.Filter(ListTabs.Tab.Satellite, Sample, Always);
        Assert.Equal(["浙江卫视"], sat.Select(c => c.Name));
    }

    [Fact]
    public void Local_Tab_CityAndUserSource()
    {
        // 断言：地方页签收编城市台与自有源（自有源接最后）。
        var local = ListTabs.Filter(ListTabs.Tab.Local, Sample, Always);
        Assert.Equal(["杭州综合", "我的自有台"], local.Select(c => c.Name));
    }

    [Fact]
    public void All_Tab_ReturnsEverything()
    {
        // 断言：全部页签原序全量返回。
        var all = ListTabs.Filter(ListTabs.Tab.All, Sample, Always);
        Assert.Equal(Sample.Length, all.Count);
    }

    [Fact]
    public void NextTab_Cycle_All_Favorite_Cctv_Satellite_Overseas_Local()
    {
        // 断言：页签循环顺序 全部→收藏→央视→卫视→海外→地方（枚举序即行序），地方后回全部。
        Assert.Equal(ListTabs.Tab.Favorite, ListTabs.NextTab(ListTabs.Tab.All, rightward: true));
        Assert.Equal(ListTabs.Tab.Cctv, ListTabs.NextTab(ListTabs.Tab.Favorite, rightward: true));
        Assert.Equal(ListTabs.Tab.Satellite, ListTabs.NextTab(ListTabs.Tab.Cctv, rightward: true));
        Assert.Equal(ListTabs.Tab.Overseas, ListTabs.NextTab(ListTabs.Tab.Satellite, rightward: true));
        Assert.Equal(ListTabs.Tab.Local, ListTabs.NextTab(ListTabs.Tab.Overseas, rightward: true));
        Assert.Equal(ListTabs.Tab.All, ListTabs.NextTab(ListTabs.Tab.Local, rightward: true));
    }
}
