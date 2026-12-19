extern alias app;
using Xunit;
using RecTrim = app::TaoLive.App.RecTrim;

namespace TaoTV.Tests;

/// <summary>
/// 裁剪混合账不丢片（Run#49497554063 S8 整档实锤定因）：有票源吐 PDT、中转源不吐，
/// 原口径账里 ≥2 片带 PDT 时无 PDT 片整账丢弃——中转源续录 37 片全被裁掉，
/// 0/40 入产物合成失败误标已停止。混合账下无 PDT 片改按落盘墙钟落窗。
/// </summary>
public class RecTrimMixedAccountTests
{
    // 节目窗 09:07:00–09:37:00（本地时区，与 S8 短档同口径）
    private static readonly DateTime WinSt = new(2026, 12, 15, 9, 7, 0);
    private static readonly DateTime WinEt = new(2026, 12, 15, 9, 37, 0);
    private static long StEpoch => new DateTimeOffset(WinSt).ToUnixTimeSeconds();
    private static long EtEpoch => new DateTimeOffset(WinEt).ToUnixTimeSeconds();

    private static List<int> Invoke(List<RecTrim.SegTrim> segs) =>
        RecTrim.SelectInWindow(segs, StEpoch, EtEpoch);

    private static RecTrim.SegTrim Seg(double dur, DateTime? pdt, DateTime wall) => new(dur, pdt, wall);

    private static readonly DateTime PdtBase = new(2026, 12, 15, 9, 6, 30);   // ysp 直播头 PDT（本地 Kind）
    private static readonly DateTime WallBase = new(2026, 12, 15, 9, 12, 54); // 中转源落盘墙钟

    [Fact]
    public void 混合账_无PDT片按墙钟落窗不整账丢弃()
    {
        // 3 片 ysp（PDT 在窗前提前量里，应被裁掉）+ 3 片中转源（无 PDT，墙钟在窗内，必须保留）
        var segs = new List<RecTrim.SegTrim>
        {
            Seg(10, PdtBase, PdtBase),
            Seg(10, PdtBase.AddSeconds(10), PdtBase.AddSeconds(10)),
            Seg(10, PdtBase.AddSeconds(20), PdtBase.AddSeconds(20)),
            Seg(10, null, WallBase),
            Seg(10, null, WallBase.AddSeconds(40)),
            Seg(10, null, WallBase.AddSeconds(80)),
        };
        var kept = Invoke(segs);
        Assert.Equal(new[] { 3, 4, 5 }, kept);   // 原口径=[]（PDT 分支整账丢弃无 PDT 片）
    }

    [Fact]
    public void 混合账_PDT片仍按PDT落窗()
    {
        // 2 片 PDT 在窗内 + 2 片无 PDT 墙钟在窗外（提前量里）→ 只留 PDT 片
        var segs = new List<RecTrim.SegTrim>
        {
            Seg(10, WinSt.AddSeconds(30), WinSt.AddSeconds(5)),
            Seg(10, WinSt.AddSeconds(40), WinSt.AddSeconds(6)),
            Seg(10, null, WinSt.AddSeconds(-40)),
            Seg(10, null, WinSt.AddSeconds(-30)),
        };
        Assert.Equal(new[] { 0, 1 }, Invoke(segs));
    }

    [Fact]
    public void 全PDT账_口径不变()
    {
        var segs = new List<RecTrim.SegTrim>
        {
            Seg(10, WinSt.AddMinutes(5), WinSt),
            Seg(10, WinSt.AddMinutes(6), WinSt.AddSeconds(1)),
            Seg(10, WinEt.AddMinutes(5), WinEt),   // 窗外
        };
        Assert.Equal(new[] { 0, 1 }, Invoke(segs));
    }

    [Fact]
    public void 全无PDT账_首片墙钟回推口径不变()
    {
        // 首片墙钟 09:12:54，回推起点后逐片 +10s：全部落在窗内
        var segs = Enumerable.Range(0, 5)
            .Select(i => Seg(10, null, WallBase.AddSeconds(i)))
            .ToList();
        Assert.Equal(new[] { 0, 1, 2, 3, 4 }, Invoke(segs));
    }

    [Fact]
    public void 空账_返回空()
    {
        Assert.Empty(Invoke(new List<RecTrim.SegTrim>()));
    }

    // ---- PDT 不可信回落（Run#50040675846 S8 整档实锤：PDT 时区错读 716 片全判窗外）----

    [Fact]
    public void PDT时区错读_0片入窗_回落墙钟口径()
    {
        // PDT 整体 +8h（错读形态）：PDT 中点全在窗外，墙钟在窗内 → 回落墙钟口径救回
        var segs = Enumerable.Range(0, 5)
            .Select(i => Seg(10, WinSt.AddHours(8).AddSeconds(i * 10), WinSt.AddSeconds(i * 10)))
            .ToList();
        Assert.Equal(new[] { 1, 2, 3, 4 }, Invoke(segs));
    }

    [Fact]
    public void PDT系统性偏离超15分钟_回落墙钟()
    {
        // PDT 口径能选出片但 PDT 与墙钟中位偏离 8 小时（时区错读但部分片碰巧落窗）→ 仍回落
        var segs = new List<RecTrim.SegTrim>
        {
            Seg(10, WinSt.AddHours(8).AddSeconds(30), WinSt.AddSeconds(30)),
            Seg(10, WinSt.AddHours(8).AddSeconds(40), WinSt.AddSeconds(40)),
        };
        Assert.Equal(new[] { 0, 1 }, Invoke(segs));
    }

    [Fact]
    public void PDT可信_偏差秒级_不触发回落()
    {
        // PDT 与墙钟偏差秒级（正常源）：PDT 口径结果保持权威，窗外的墙钟片不因回落混入
        var segs = new List<RecTrim.SegTrim>
        {
            Seg(10, WinSt.AddSeconds(30), WinSt.AddSeconds(29)),
            Seg(10, WinSt.AddSeconds(40), WinSt.AddSeconds(39)),
            Seg(10, WinEt.AddHours(2), WinEt.AddHours(2)),   // 墙钟窗外
        };
        Assert.Equal(new[] { 0, 1 }, Invoke(segs));
    }

    [Fact]
    public void PDT错读但墙钟也全窗外_不硬造产物()
    {
        // 两口径都 0 片：如实返回空，不硬选
        var segs = Enumerable.Range(0, 3)
            .Select(i => Seg(10, WinEt.AddHours(8).AddSeconds(i * 10), WinEt.AddHours(2).AddSeconds(i * 10)))
            .ToList();
        Assert.Empty(Invoke(segs));
    }

    // ---- 文件名毫秒纪元锚（Run#50065617467 S8 实锤：浙江 ali 源 380 片全判窗外，
    // 纪元=源站绝对 UTC 时刻，壳层转设备本地后作片账首选锚传入 PDT 位，直测落窗）----

    [Fact]
    public void 纪元锚_与墙钟秒级吻合_落窗不触发回落()
    {
        // 纪元锚（设备本地绝对时刻）与落盘墙钟偏差秒级：正常落窗，不触发回落
        var segs = new List<RecTrim.SegTrim>
        {
            Seg(10, WinSt.AddSeconds(-30), WinSt.AddSeconds(-31)),   // 提前量里，裁掉
            Seg(10, WinSt.AddSeconds(30), WinSt.AddSeconds(29)),
            Seg(10, WinSt.AddSeconds(40), WinSt.AddSeconds(39)),
            Seg(10, WinEt.AddSeconds(-5), WinEt.AddSeconds(-6)),
        };
        Assert.Equal(new[] { 1, 2, 3 }, Invoke(segs));
    }

    [Fact]
    public void 纪元锚_与墙钟系统性偏离超15分钟_仍回落墙钟兜底()
    {
        // 锚与墙钟偏离小时级（设备时钟错乱等）：回落机制对纪元锚同样生效
        var segs = Enumerable.Range(0, 4)
            .Select(i => Seg(10, WinSt.AddHours(-8).AddSeconds(i * 10), WinSt.AddSeconds(i * 10)))
            .ToList();
        Assert.Equal(new[] { 1, 2, 3 }, Invoke(segs));
    }
}
