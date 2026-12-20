extern alias l3session;

using Xunit;
using Playback = TaoLive.Playback;
using L3Standby = l3session::TaoLive.Session.Standby;

namespace TaoTV.Tests;

/// <summary>
/// 共享水接缝 ±0.1 秒与无感知喂水回归（老板 2026-12-11 令「接缝 ±0.1 秒」「无感知」）：
/// PDT 对齐容差收到 ±0.1 秒、参数兼容闸（分辨率不一致不直喂）、TS 时间戳重写（PTS/PCR 平移
/// 往返一致）、清单 MEDIA-SEQUENCE 防回退解析。总闸账 try/finally 还原防串测试。
/// </summary>
public class SharedWaterSeamTests
{
    private static void UsingMaster(bool on, Action body)
    {
        var old = L3Standby.SharedSegmentLibrary.MasterEnabled;
        L3Standby.SharedSegmentLibrary.MasterEnabled = on;
        try { body(); }
        finally { L3Standby.SharedSegmentLibrary.MasterEnabled = old; L3Standby.SharedSegmentLibrary.Shared.Clear(); }
    }

    // ============ PDT 对齐容差 ±0.1 秒 ============

    [Fact]
    public void PdtTake_WithinTenthSecond_Serves()
    {
        UsingMaster(true, () =>
        {
            var lib = new L3Standby.SharedSegmentLibrary();
            lib.Deposit("http://b/seg.ts", [7], 4_000, pdtStartSec: 1000.0);
            // 差 0.09 秒（容差内）：同一段，喂
            Assert.True(lib.TryTakeByPdt(1000.09, 4_000, out _, out _));
        });
    }

    [Fact]
    public void PdtTake_OverTenthSecond_NeverServes()
    {
        UsingMaster(true, () =>
        {
            var lib = new L3Standby.SharedSegmentLibrary();
            lib.Deposit("http://b/seg.ts", [7], 4_000, pdtStartSec: 1000.0);
            // 差 0.11 秒（旧 0.5 秒口径会喂）：接缝 ±0.1 秒口径下=缺号，绝不硬凑
            Assert.False(lib.TryTakeByPdt(1000.11, 4_000, out _, out _));
        });
    }

    // ============ 参数兼容闸（分辨率账） ============

    [Fact]
    public void ResolutionGate_MismatchedResolution_NeverServes()
    {
        UsingMaster(true, () =>
        {
            var lib = new L3Standby.SharedSegmentLibrary();
            lib.Deposit("http://b/seg.ts", [7], 4_000, pdtStartSec: 1000.0, resolution: "640x360");
            // 请求方 1080 档：池内段 360 档，参数不兼容不直喂（回源，不让解码器重配出顿）
            Assert.False(lib.TryTakeByPdt(1000.0, 4_000, out _, out _, out _, "1920x1080"));
            // 同档：照常命中
            Assert.True(lib.TryTakeByPdt(1000.0, 4_000, out _, out _, out _, "640x360"));
        });
    }

    [Fact]
    public void ResolutionGate_UnknownResolutionOnEitherSide_Serves()
    {
        UsingMaster(true, () =>
        {
            var lib = new L3Standby.SharedSegmentLibrary();
            lib.Deposit("http://b/seg.ts", [7], 4_000, pdtStartSec: 1000.0);   // 入池无分辨率账
            // 任一侧账缺失：不硬拦（放行，兼容旧源）
            Assert.True(lib.TryTakeByPdt(1000.0, 4_000, out _, out _, out _, "1920x1080"));
        });
    }

    // ============ TS 时间戳重写（PTS/PCR 平移） ============

    private static (byte[] Ts, long Pts) BuildPesPacket(long pts, bool withPcr)
    {
        // 最小 PES 包：TS 头(4) + 可选 adaptation(PCR) + PES 头(9) + PTS(5)
        var buf = new byte[188];
        buf[0] = 0x47;
        buf[1] = 0x50; buf[2] = 0x00;   // PUSI=1, PID=0x1000（非 PSI 保留 PID）
        buf[3] = 0x10;                  // payload only
        var pesPos = 4;
        if (withPcr)
        {
            buf[3] = 0x30;              // adaptation + payload
            buf[4] = 0x07;              // adaptation 长度 7
            buf[5] = 0x10;              // PCR flag
            // PCR base=500000（约 5.56s），ext=0
            var pcrBase = 500_000L;
            buf[6] = (byte)((pcrBase >> 25) & 0xFF);
            buf[7] = (byte)((pcrBase >> 17) & 0xFF);
            buf[8] = (byte)((pcrBase >> 9) & 0xFF);
            buf[9] = (byte)((pcrBase >> 1) & 0xFF);
            buf[10] = (byte)(((pcrBase & 1) << 7));
            pesPos = 4 + 1 + 7;
        }
        // PES 头：00 00 01 E0（视频）+ PES 长度 + flags(PTS only=0x80) + 头数据长 5
        buf[pesPos] = 0x00; buf[pesPos + 1] = 0x00; buf[pesPos + 2] = 0x01; buf[pesPos + 3] = 0xE0;
        buf[pesPos + 4] = 0x00; buf[pesPos + 5] = 0x0D;   // PES packet_length
        buf[pesPos + 6] = 0x80; buf[pesPos + 7] = 0x00;   // PTS DTS flags
        buf[pesPos + 8] = 0x05;                            // header_data_length
        WritePts(buf, pesPos + 9, pts);
        return (buf, pts);
    }

    private static void WritePts(byte[] buf, int pos, long pts)
    {
        buf[pos] = (byte)(0x20 | ((pts >> 29) & 0x0E) | 0x01);
        buf[pos + 1] = (byte)((pts >> 22) & 0xFF);
        buf[pos + 2] = (byte)(((pts >> 15) & 0x7F) << 1 | 0x01);
        buf[pos + 3] = (byte)((pts >> 7) & 0xFF);
        buf[pos + 4] = (byte)(((pts & 0x7F) << 1) | 0x01);
    }

    private static long ReadPts(ReadOnlySpan<byte> buf, int pos)
    {
        return ((long)(buf[pos] & 0x0E) << 29) | ((long)buf[pos + 1] << 22)
            | ((long)(buf[pos + 2] >> 1) << 15) | ((long)buf[pos + 3] << 7)
            | (long)(buf[pos + 4] >> 1);
    }

    [Fact]
    public void TsRewrite_PtsShifts_RoundTrip()
    {
        var (ts, pts) = BuildPesPacket(pts: 90_000 * 100, withPcr: false);   // 100 秒
        var shifted = L3Standby.TsTimestampRewriter.Rewrite(ts, 3.5);        // +3.5 秒
        Assert.NotNull(shifted);
        Assert.Equal(90_000L * 103 + 45_000, ReadPts(shifted!, 13));         // 103.5 秒
        // 原数组不被改写
        Assert.Equal(pts, ReadPts(ts, 13));
    }

    [Fact]
    public void TsRewrite_PcrShifts_RoundTrip()
    {
        var (ts, _) = BuildPesPacket(pts: 90_000, withPcr: true);
        var shifted = L3Standby.TsTimestampRewriter.Rewrite(ts, -2.0);       // −2 秒
        Assert.NotNull(shifted);
        // PCR base=500000−180000=320000
        var pcrBase = ((long)shifted![6] << 25) | ((long)shifted[7] << 17) | ((long)shifted[8] << 9)
            | ((long)shifted[9] << 1) | (long)(shifted[10] >> 7);
        Assert.Equal(320_000L, pcrBase);
        // PTS 同步平移（PES 头在 adaptation 后：pesPos=12，PTS 在 21）：90000−180000=负数回绕（33bit 模）
        var pts = ReadPts(shifted, 21);
        Assert.Equal((90_000L - 180_000L) % (1L << 33) + (1L << 33), pts);
    }

    [Fact]
    public void TsRewrite_ZeroOffset_ReturnsOriginal()
    {
        var (ts, _) = BuildPesPacket(pts: 90_000, withPcr: false);
        Assert.Same(ts, L3Standby.TsTimestampRewriter.Rewrite(ts, 0));
    }

    [Fact]
    public void TsRewrite_BadSyncByte_ReturnsNull_NeverHalfRewritten()
    {
        var (ts, pts) = BuildPesPacket(pts: 90_000, withPcr: false);
        var two = new byte[376];
        Buffer.BlockCopy(ts, 0, two, 0, 188);
        two[188] = 0x00;   // 第二包同步字节坏
        Assert.Null(L3Standby.TsTimestampRewriter.Rewrite(two, 1.0));
        Assert.Equal(pts, ReadPts(ts, 13));   // 原包未动（绝不半改）
    }

    // ============ 清单 MEDIA-SEQUENCE 防回退解析 ============

    [Fact]
    public void ParseMediaSequence_ReadsAndDefaultsNull()
    {
        Assert.Equal(1234L, L3Standby.HlsParser.ParseMediaSequence("#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:1234\nseg.ts"));
        Assert.Null(L3Standby.HlsParser.ParseMediaSequence("#EXTM3U\nseg.ts"));
    }

    [Fact]
    public void ParseVariants_RecordsResolution()
    {
        var variants = L3Standby.HlsParser.ParseVariants(
            "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=500000,RESOLUTION=640x360\nlow.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=2000000,RESOLUTION=1920x1080\nhigh.m3u8",
            new Uri("http://x/master.m3u8"));
        Assert.Equal(2, variants.Count);
        Assert.Equal("640x360", variants[0].Resolution);     // 带宽升序：低档在前
        Assert.Equal("1920x1080", variants[1].Resolution);
    }
}
