namespace TaoLive.Session.Standby;

/// <summary>
/// TS 时间戳重写（老板 2026-12-11 令「跨源喂水无感知」核心件）：跨源/跨路命中的分片字节自带
/// 别源编码器时钟（PTS 与主源差一个任意偏移），直接混喂=时间轴断裂=倒放/顿。本件把整段 TS 的
/// PTS/DTS/PCR 按偏移统一平移到主源时间基——喂出去的字节时间轴与主源完全连续，内核零感知，
/// 清单一个标签不动、不插 DISCONTINUITY。纯内存字节操作不转码，每段毫秒级。
/// 安全边界：任何解析不确定（包长非 188 整数倍、同步字节丢失、PES 结构不认识）=整段原样返回，
/// 绝不半改（半改=时间轴更乱）；重写失败不挡播放（调用方原样喂）。
/// </summary>
public static class TsTimestampRewriter
{
    private const int PacketSize = 188;
    private const byte SyncByte = 0x47;
    private const long TicksPerSec = 90_000;          // PTS/PCR 时钟：90kHz
    private const long PtsModulo = 1L << 33;          // PTS 33bit 回绕
    private const long PcrModulo = 1L << 33;          // PCR base 同 33bit

    /// <summary>整段 TS 按 offsetSec 平移时间戳（正=后移）。返回新数组（不改入参）；
    /// 解析不确定=返回 null（调用方原样喂，绝不半改）。</summary>
    public static byte[]? Rewrite(byte[] ts, double offsetSec)
    {
        if (ts.Length == 0 || ts.Length % PacketSize != 0) return null;
        var offsetTicks = (long)Math.Round(offsetSec * TicksPerSec);
        if (offsetTicks == 0) return ts;   // 无偏移：原样（同源同账）
        var output = new byte[ts.Length];
        Buffer.BlockCopy(ts, 0, output, 0, ts.Length);
        return RewriteInPlace(output, offsetSec) ? output : null;   // 传原始秒：RewriteInPlace 内部自行换算 ticks（勿传已换算的 offsetTicks=二次缩放）
    }

    /// <summary>就地改写（性能优化 2026-12-16：喂水热路径省整段拷贝——调用方持独占缓冲时直接原数组
    /// 改写，输出字节与拷贝版逐字节一致）。返回 true=改写完成；解析不确定=返回 false 且缓冲整段还原
    /// 未动（回滚账保证绝不半改，调用方原样喂）。offsetTicks=0 视为无偏移直接成功。</summary>
    public static bool RewriteInPlace(byte[] ts, double offsetSec)
    {
        if (ts.Length == 0 || ts.Length % PacketSize != 0) return false;
        var offsetTicks = (long)Math.Round(offsetSec * TicksPerSec);
        if (offsetTicks == 0) return true;   // 无偏移：原样（同源同账）
        // 回滚账（绝不半改）：记下已改字节原值，任一包解析不确定即整段还原，缓冲与进账前逐字节一致
        var journal = new List<(int Pos, byte Val)>(64);
        for (var pos = 0; pos + PacketSize <= ts.Length; pos += PacketSize)
        {
            if (ts[pos] != SyncByte) { Restore(ts, journal); return false; }   // 同步字节丢：整段放弃，绝不半改
            if (!RewritePacket(ts, pos, offsetTicks, journal)) { Restore(ts, journal); return false; }
        }
        return true;
    }

    private static void Restore(byte[] buf, List<(int Pos, byte Val)> journal)
    {
        for (var i = journal.Count - 1; i >= 0; i--) buf[journal[i].Pos] = journal[i].Val;
    }

    /// <summary>单包改写：adaptation field 的 PCR/OPCR 与 PES 头的 PTS/DTS。返回 false=结构不认识。
    /// journal 非空时（就地版）每次写前记原值，供失败整段还原。</summary>
    private static bool RewritePacket(byte[] buf, int pos, long offsetTicks, List<(int Pos, byte Val)>? journal)
    {
        // 头 4 字节：sync(1) + TEI/PUSI/priority(1) + PID(13bit) + 控制位(2+2+4)
        var pid = ((buf[pos + 1] & 0x1F) << 8) | buf[pos + 2];
        var adaptationControl = (buf[pos + 3] >> 4) & 0x3;   // 2bit：10=payload only 01=payload 无适配场 11=都有 00=保留
        var payloadStart = (buf[pos + 1] & 0x40) != 0;

        // PSI 包（PAT/CAT/NIT/SDT 等）与空包不动时间戳
        if (pid == 0x0000 || pid == 0x0001 || pid == 0x0010 || pid == 0x0011 || pid == 0x1FFF)
            return true;

        var cursor = pos + 4;
        if (adaptationControl == 0x2 || adaptationControl == 0x3)
        {
            // 有 adaptation field：先改 PCR/OPCR，再跳过
            if (cursor >= buf.Length) return false;
            var adaptLen = buf[cursor];
            cursor++;
            var adaptEnd = cursor + adaptLen;
            if (adaptEnd > buf.Length) return false;
            if (adaptLen >= 7 && (buf[cursor] & 0x10) != 0)   // PCR flag
            {
                if (!RewritePcr(buf, cursor + 1, offsetTicks, journal)) return false;
            }
            if (adaptLen >= 7 && (buf[cursor] & 0x08) != 0 && cursor + 7 + 6 <= adaptEnd)   // OPCR flag
            {
                if (!RewritePcr(buf, cursor + 7 + 1, offsetTicks, journal)) return false;
            }
            cursor = adaptEnd;
        }
        else if (adaptationControl == 0x0)
        {
            return false;   // 保留值：不认识
        }

        // 无 payload 起始（续包）：无 PES 头可改
        if (!payloadStart) return true;

        // payload 起始包：PES 头改 PTS/DTS（PSI 起始包 stream_id 不在音视频区间，原样）
        if (cursor + 3 > buf.Length) return true;
        if (buf[cursor] != 0x00 || buf[cursor + 1] != 0x00 || buf[cursor + 2] != 0x01)
            return true;   // 非 PES 起始（如 DSM-CC）：不动
        if (cursor + 9 > buf.Length) return false;
        var streamId = buf[cursor + 3];
        var isAudioVideo = streamId >= 0xC0 && streamId != 0xBE && streamId != 0xBF && streamId != 0xF0 && streamId != 0xF1
            && streamId != 0xFF && streamId != 0xF2 && streamId != 0xF8;
        if (!isAudioVideo) return true;   // 私制流/填充：不动时间戳
        var pesHeaderDataLen = buf[cursor + 8];
        var flags = ((buf[cursor + 6] & 0x80) != 0, (buf[cursor + 6] & 0x40) != 0);   // (PTS, DTS)
        var ptsPos = cursor + 9;
        if (flags.Item1)
        {
            if (ptsPos + 5 > buf.Length || pesHeaderDataLen < 5) return false;
            RewriteTimestamp(buf, ptsPos, offsetTicks, journal);
            if (flags.Item2)
            {
                if (ptsPos + 10 > buf.Length || pesHeaderDataLen < 10) return false;
                RewriteTimestamp(buf, ptsPos + 5, offsetTicks, journal);
            }
        }
        return true;
    }

    /// <summary>写前记账（就地版回滚账）：记原值再落笔，失败整段还原用。</summary>
    private static void WriteByte(byte[] buf, int pos, byte val, List<(int Pos, byte Val)>? journal)
    {
        if (journal is not null) journal.Add((pos, buf[pos]));
        buf[pos] = val;
    }

    /// <summary>PCR 改写：6 字节 base(33bit)+reserved(6)+ext(9)+extension。base 平移，extension 原样。</summary>
    private static bool RewritePcr(byte[] buf, int pos, long offsetTicks, List<(int Pos, byte Val)>? journal)
    {
        if (pos + 6 > buf.Length) return false;
        var baseVal = ((long)buf[pos] << 25) | ((long)buf[pos + 1] << 17) | ((long)buf[pos + 2] << 9)
            | ((long)buf[pos + 3] << 1) | (long)(buf[pos + 4] >> 7);
        baseVal = ((baseVal + offsetTicks) % PcrModulo + PcrModulo) % PcrModulo;
        WriteByte(buf, pos, (byte)((baseVal >> 25) & 0xFF), journal);
        WriteByte(buf, pos + 1, (byte)((baseVal >> 17) & 0xFF), journal);
        WriteByte(buf, pos + 2, (byte)((baseVal >> 9) & 0xFF), journal);
        WriteByte(buf, pos + 3, (byte)((baseVal >> 1) & 0xFF), journal);
        WriteByte(buf, pos + 4, (byte)(((long)(buf[pos + 4] & 0x7F)) | ((baseVal & 0x1) << 7)), journal);
        return true;
    }

    /// <summary>PTS/DTS 改写（5 字节编码：4 前缀/标志位 + 33bit 值分三段）：值平移，标志位原样。</summary>
    private static void RewriteTimestamp(byte[] buf, int pos, long offsetTicks, List<(int Pos, byte Val)>? journal)
    {
        var value = ((long)(buf[pos] & 0x0E) << 29) | ((long)buf[pos + 1] << 22)
            | ((long)(buf[pos + 2] >> 1) << 15) | ((long)buf[pos + 3] << 7)
            | (long)(buf[pos + 4] >> 1);
        value = ((value + offsetTicks) % PtsModulo + PtsModulo) % PtsModulo;
        WriteByte(buf, pos, (byte)(((long)(buf[pos] & 0xF0)) | ((value >> 29) & 0x0E) | 0x1L), journal);
        WriteByte(buf, pos + 1, (byte)((value >> 22) & 0xFF), journal);
        WriteByte(buf, pos + 2, (byte)(((value >> 15) & 0x7FL) << 1 | 0x1L), journal);
        WriteByte(buf, pos + 3, (byte)((value >> 7) & 0xFF), journal);
        WriteByte(buf, pos + 4, (byte)(((value & 0x7F) << 1) | 0x1L), journal);
    }
}
