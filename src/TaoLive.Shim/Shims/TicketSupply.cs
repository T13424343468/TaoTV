// Web 端点取票供给侧（新写 2026-12-01，老板加速令）：新线适配版此前 Web 取票口直接返回 null，
// 央视频全表（央视/CGTN/省台主力 63 路）的 cKey 签名链断供，端点 API 地址被当流媒体直喂内核，
// 嗅探失败报「容器格式不支持」→ 会话误判全线路不可达（云测 run 46631458862 证据实锤）。
// 本模块按素材口径移植取票协议（签名算法逐字节一致，否则取票失败），结构/命名全新：
//   TicketMath    —— TEA 分组加密/校验和/八字节反馈封包/自定义 Base64（纯数学，无状态）
//   CkeyMinter    —— 央视频 cKey 本地签名 + 取票 URL 拼装（cKey 本地生成零网络）
//   XxteaBox      —— 内蒙古腾格里网 XXTEA 整表解密
//   TableLocators —— 内蒙古/广西整表行级流定位
//   WebTicketDesk —— 主编排：主机分流、票据缓存新政（服务端依据寿命+落盘持久化+过期前续票+LRU 封顶）、
//                    403/失败指数退避账、设备身份 guid 落盘
// UA 纪律（旧线 2026-11-27 真机实锤）：取票与内核请求统一洗过指纹的普通移动浏览器 UA，
// 自报家门的 TaoLive/1.0 已清除；内核侧兜底 UA 由适配层统一注入。
namespace TaoLive.Catalog;

using System.Buffers.Binary;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using TaoLive.Foundation;
using TaoLive.Model;

/// <summary>取票协议纯数学件（TEA/校验和/封包），协议口径与素材侧逐字节一致。</summary>
internal static class TicketMath
{
    internal static readonly byte[] CkeyTeaKey = Hex("59b2f7cf725ef43c34fdd7c123411ed3");
    internal static readonly byte[] GuardTeaKey = Hex("110DBEC10C23E7D2E56A1CAD6914EF1B");
    internal static readonly byte[] CkeyXor =
        { 0x84, 0x2e, 0xed, 0x08, 0xf0, 0x66, 0xe6, 0xea, 0x48, 0xb4, 0xca, 0xa9, 0x91, 0xed, 0x6f, 0xf3 };
    internal static readonly byte[] GuardXor = { 0xb3, 0xc9, 0x53, 0xa0, 0x69, 0x13, 0xad, 0x4d };

    internal static byte[] Hex(string s)
    {
        var b = new byte[s.Length / 2];
        for (int i = 0; i < b.Length; i++) b[i] = Convert.ToByte(s.Substring(i * 2, 2), 16);
        return b;
    }

    internal static void TeaBlock(ReadOnlySpan<byte> block, byte[] key, Span<byte> outBlock)
    {
        uint y = (uint)(block[0] << 24 | block[1] << 16 | block[2] << 8 | block[3]);
        uint z = (uint)(block[4] << 24 | block[5] << 16 | block[6] << 8 | block[7]);
        uint k0 = (uint)(key[0] << 24 | key[1] << 16 | key[2] << 8 | key[3]);
        uint k1 = (uint)(key[4] << 24 | key[5] << 16 | key[6] << 8 | key[7]);
        uint k2 = (uint)(key[8] << 24 | key[9] << 16 | key[10] << 8 | key[11]);
        uint k3 = (uint)(key[12] << 24 | key[13] << 16 | key[14] << 8 | key[15]);
        uint sum = 0;
        for (int i = 0; i < 16; i++)
        {
            sum += 0x9e3779b9;
            y += ((z << 4) + k0) ^ (z + sum) ^ ((z >> 5) + k1);
            z += ((y << 4) + k2) ^ (y + sum) ^ ((y >> 5) + k3);
        }
        outBlock[0] = (byte)(y >> 24); outBlock[1] = (byte)(y >> 16);
        outBlock[2] = (byte)(y >> 8); outBlock[3] = (byte)y;
        outBlock[4] = (byte)(z >> 24); outBlock[5] = (byte)(z >> 16);
        outBlock[6] = (byte)(z >> 8); outBlock[7] = (byte)z;
    }

    internal static uint Checksum(ReadOnlySpan<byte> b)
    {
        uint v = 0;
        foreach (var t in b) v = (0x83 * v + t) & 0x7fffffff;
        return v;
    }

    /// <summary>腾讯系 TEA 八字节反馈模式封包（明文补位→逐块链式加密）。</summary>
    internal static byte[] TeaPacket(byte[] input, byte[] key, Func<int, byte[]> randomBytes)
    {
        int padLen = (8 - ((input.Length + 10) % 8)) % 8;
        var plain = new byte[1 + padLen + 2 + input.Length + 7];
        plain[0] = (byte)((randomBytes(1)[0] & 0xf8) | padLen);
        randomBytes(padLen + 2).CopyTo(plain, 1);
        input.CopyTo(plain, 1 + padLen + 2);
        var outBuf = new byte[plain.Length];
        var prevPlain = new byte[8];
        var prevCipher = new byte[8];
        for (int off = 0; off < plain.Length; off += 8)
        {
            var mixed = new byte[8];
            for (int i = 0; i < 8; i++) mixed[i] = (byte)(plain[off + i] ^ prevCipher[i]);
            var enc = new byte[8];
            TeaBlock(mixed, key, enc);
            for (int i = 0; i < 8; i++) outBuf[off + i] = (byte)(enc[i] ^ prevPlain[i]);
            mixed.CopyTo(prevPlain, 0);
            Array.Copy(outBuf, off, prevCipher, 0, 8);
        }
        return outBuf;
    }

    internal static string CustomBase64(byte[] b) =>
        Convert.ToBase64String(b).Replace('+', '_').Replace('/', '-').TrimEnd('=');

    internal static byte[] U32(uint v)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        return b;
    }

    internal static byte[] Lp(string s)
    {
        var d = Encoding.UTF8.GetBytes(s);
        var b = new byte[2 + d.Length];
        b[0] = (byte)(d.Length >> 8); b[1] = (byte)d.Length;
        d.CopyTo(b, 2);
        return b;
    }
}

/// <summary>央视频 cKey 本地签名与取票 URL 拼装（cKey 生成零网络；guid 同设备固定，服务端按设备画像下发清晰度）。</summary>
public static class CkeyMinter
{
    public const uint Platform = 4330403;
    public const string AppVersion = "V8.22.1035.3031";

    private static byte[] GuardBody(long ts, string guid)
    {
        using var ms = new MemoryStream();
        ms.Write(TicketMath.U32((uint)ts));
        ms.Write(TicketMath.Lp(guid.Length >= 5 ? guid[^5..] : ""));
        ms.Write(TicketMath.Lp("")); // 素材口径：GuardTail("null") 对短串返回空
        ms.Write(TicketMath.Lp(""));
        ms.Write(TicketMath.Lp("-1"));
        // 包体是原始字节：必须按字节封长，不能经字符串转码（高位字节会被 UTF-8 重编码）
        var body = ms.ToArray();
        var wrapped = new byte[2 + body.Length];
        wrapped[0] = (byte)(body.Length >> 8); wrapped[1] = (byte)body.Length;
        body.CopyTo(wrapped, 2);
        return wrapped;
    }

    private static string CreateGuard(long ts, string guid, Func<int, byte[]> randomBytes)
    {
        var body = GuardBody(ts, guid);
        var cipher = TicketMath.TeaPacket(body, TicketMath.GuardTeaKey, randomBytes);
        var enc = new byte[cipher.Length + 4];
        cipher.CopyTo(enc, 0);
        TicketMath.U32(TicketMath.Checksum(body)).CopyTo(enc, cipher.Length);
        for (int i = 0; i < enc.Length; i++) enc[i] ^= TicketMath.GuardXor[i & 7];
        return Convert.ToHexString(enc);
    }

    private static byte[] BuildPacket(string channelId, long ts, string guid, string guard, string uid)
    {
        using var ms = new MemoryStream();
        ms.Write(TicketMath.Hex("0000004200000004000004d2"));
        ms.Write(TicketMath.U32(Platform));
        ms.Write(TicketMath.U32(0));
        ms.Write(TicketMath.U32((uint)ts));
        ms.Write(TicketMath.Lp("dcgh"));
        ms.Write(TicketMath.Lp("_zj1A5Gh6QYcxWjIUGos2w=="));
        ms.Write(TicketMath.Lp(AppVersion));
        ms.Write(TicketMath.Lp(channelId));
        ms.Write(TicketMath.Lp(guid));
        ms.Write(TicketMath.U32(1));
        ms.Write(TicketMath.U32(1));
        ms.Write(TicketMath.Lp(uid));
        ms.Write(TicketMath.Lp("nil"));
        ms.Write(TicketMath.Lp("57eab0c4-2c58-44c6-8ae9-dd2757525dc5"));
        ms.Write(TicketMath.Lp("nil"));
        ms.Write(TicketMath.Lp("v0.1.000"));
        ms.Write(TicketMath.Lp("com.cctv.yangshipin.app.iphone"));
        ms.Write(TicketMath.Lp(Platform.ToString()));
        ms.Write(TicketMath.Lp("ex_json_bus"));
        ms.Write(TicketMath.Lp("ex_json_vs"));
        ms.Write(TicketMath.Lp(guard));
        var body = ms.ToArray();
        var packet = new byte[body.Length + 2];
        packet[0] = (byte)(body.Length >> 8); packet[1] = (byte)body.Length;
        body.CopyTo(packet, 2);
        var sum = TicketMath.U32(TicketMath.Checksum(packet)); // U32 已是大端：MSB→LSB 顺位落 18..21
        packet[18] = sum[0]; packet[19] = sum[1]; packet[20] = sum[2]; packet[21] = sum[3];
        return packet;
    }

    public static string Create(string channelId, long ts, string guid, Func<int, byte[]>? randomBytes = null)
    {
        randomBytes ??= b => { var a = new byte[b]; Random.Shared.NextBytes(a); return a; };
        var guard = CreateGuard(ts, guid, randomBytes);
        var uid = Convert.ToHexString(randomBytes(4));
        var packet = BuildPacket(channelId, ts, guid, guard, uid);
        var cipher = TicketMath.TeaPacket(packet, TicketMath.CkeyTeaKey, randomBytes);
        var full = new byte[cipher.Length + 4];
        cipher.CopyTo(full, 0);
        TicketMath.U32(TicketMath.Checksum(packet)).CopyTo(full, cipher.Length);
        for (int i = 0; i < full.Length; i++) full[i] ^= TicketMath.CkeyXor[i & 15];
        return "--01" + TicketMath.CustomBase64(full);
    }

    public static string BuildTicketUrl(string cnlid, string livepid, string defn, long tsUnix, string guid)
    {
        var cKey = Create(cnlid, tsUnix, guid);
        return
            $"https://bkliveinfo.ysp.cctv.cn/?cnlid={cnlid}&livepid={livepid}&cKey={Uri.EscapeDataString(cKey)}" +
            $"&guid={guid}&platform={Platform}&appVer={AppVersion}&defn={defn}&defnsrc=1" +
            $"&stream=2&encryptVer=4.2&cmd=2&otype=json&refer_pageId=page_launch&pageId=page_launch" +
            $"&playbacktime=0&logintype=0&vip_status=0&newnettype=1";
    }
}

/// <summary>内蒙古腾格里网 XXTEA 整表解密（16 字节密钥小端字组，明文末 4 字节小端长度）。</summary>
internal static class XxteaBox
{
    private const uint Delta = 0x9E3779B9;
    public const string Key = "5b28bae827e651b3";

    public static byte[] Decrypt(byte[] data)
    {
        if (data.Length < 8) return data;
        var words = new uint[data.Length / 4];
        Buffer.BlockCopy(data, 0, words, 0, words.Length * 4);
        var dec = Crypt(words, encrypt: false);
        var p = (int)(dec[dec.Length - 4] | (uint)dec[dec.Length - 3] << 8
            | (uint)dec[dec.Length - 2] << 16 | (uint)dec[dec.Length - 1] << 24);
        if (p < 0 || p > dec.Length - 4) return dec; // 长度不合法全量输出（服务端老版本口径）
        var plain = new byte[p];
        Buffer.BlockCopy(dec, 0, plain, 0, p);
        return plain;
    }

    private static uint[] BuildKey()
    {
        var kb = new byte[16];
        var k = Encoding.UTF8.GetBytes(Key);
        Buffer.BlockCopy(k, 0, kb, 0, Math.Min(16, k.Length));
        var r = new uint[4];
        for (var i = 0; i < 4; i++)
            r[i] = (uint)(kb[i * 4] | kb[i * 4 + 1] << 8 | kb[i * 4 + 2] << 16 | kb[i * 4 + 3] << 24);
        return r;
    }

    private static uint Mx(uint sum, uint y, uint z, int p, int e, uint[] k)
        => (((z >> 5) ^ (y << 2)) + ((y >> 3) ^ (z << 4))) ^ ((sum ^ y) + (k[(p & 3) ^ e] ^ z));

    private static byte[] ToBytes(uint[] v)
    {
        var outp = new byte[v.Length * 4];
        Buffer.BlockCopy(v, 0, outp, 0, outp.Length);
        return outp;
    }

    private static byte[] Crypt(uint[] v, bool encrypt)
    {
        var k = BuildKey();
        var L = v.Length;
        if (L < 2) return ToBytes(v);
        var n = L - 1;
        if (!encrypt)
        {
            var vv = (uint[])v.Clone();
            var y = vv[0];
            var q = 6 + 52 / L;
            var sum = (uint)((ulong)q * Delta & 0xFFFFFFFF);
            while (sum != 0)
            {
                var e = (int)((sum >> 2) & 3);
                for (var p = n; p > 0; p--)
                {
                    var z = vv[p - 1];
                    y = vv[p] = vv[p] - Mx(sum, y, z, p, e, k);
                }
                var zn = vv[n];
                y = vv[0] = vv[0] - Mx(sum, y, zn, 0, e, k);
                sum -= Delta;
            }
            return ToBytes(vv);
        }
        var v2 = (uint[])v.Clone();
        var z2 = v2[n];
        var q2 = 6 + 52 / L;
        var s = 0u;
        while (q2-- > 0)
        {
            s += Delta;
            var e2 = (int)((s >> 2) & 3);
            for (var p2 = 0; p2 < n; p2++)
            {
                var y2 = v2[p2 + 1];
                z2 = v2[p2] = v2[p2] + Mx(s, y2, z2, p2, e2, k);
            }
            var y3 = v2[0];
            z2 = v2[n] = v2[n] + Mx(s, y3, z2, n, e2, k);
        }
        return ToBytes(v2);
    }
}

/// <summary>整表流定位：内蒙古行级间隙匹配（流 URL 在 title 之前）+ 广西行内 encodeM3u8 匹配。</summary>
internal static class TableLocators
{
    private const string M3u8Pattern = "https?://[^\"\\\\\\s]+\\.m3u8[^\"\\\\\\s]*";

    public static string? NmtvLocate(string json, string title)
    {
        if (string.IsNullOrEmpty(json) || string.IsNullOrEmpty(title)) return null;
        var token = $"\"title\":\"{title}\"";
        var rx = new Regex(M3u8Pattern, RegexOptions.Compiled);
        var t = json.IndexOf(token, StringComparison.Ordinal);
        if (t >= 0)
        {
            var ms = rx.Matches(json);
            for (var i = ms.Count - 1; i >= 0; i--)
            {
                if (ms[i].Index >= t) continue;
                var between = json.Substring(ms[i].Index, t - ms[i].Index);
                if (!between.Contains("{\"aiGene\"")) return ms[i].Value.Replace("\\/", "/");
                break; // 最近 m3u8 已跨行界 → 本行名前无流，走兜底
            }
            var m = rx.Match(json[t..]);
            if (m.Success) return m.Value.Replace("\\/", "/");
        }
        return null;
    }

    public static string? GxtvLocate(string json, string name)
    {
        if (string.IsNullOrEmpty(json) || string.IsNullOrEmpty(name)) return null;
        var rowsStart = json.IndexOf("\"rows\":[", StringComparison.Ordinal);
        if (rowsStart < 0) return null;
        var i = json.IndexOf('{', rowsStart);
        while (i >= 0)
        {
            var end = JsonBlockEnd(json, i);
            if (end < 0) break;
            var row = json.Substring(i, end - i + 1);
            if (row.Contains($"\"name\":\"{name}\""))
            {
                var u = Regex.Match(row, "\"encodeM3u8\":\"(https?://[^\"]+)\"");
                if (u.Success) return u.Groups[1].Value.Replace("\\/", "/");
            }
            i = json.IndexOf('{', end + 1);
        }
        return null;
    }

    private static int JsonBlockEnd(string s, int open)
    {
        var depth = 0; var inStr = false;
        for (var i = open; i < s.Length; i++)
        {
            var c = s[i];
            if (inStr)
            {
                if (c == '\\') i++;
                else if (c == '"') inStr = false;
            }
            else if (c == '"') inStr = true;
            else if (c == '{') depth++;
            else if (c == '}' && --depth == 0) return i;
        }
        return -1;
    }
}

/// <summary>
/// Web 端点取票主编排：主机分流（央视频 cKey / 内蒙古 XXTEA 整表 / 广西整表）、
/// 5 分钟换票缓存（快速切台零等待）、失败指数退避账（2/4/8 分钟 ×2 步进封顶 2 小时，
/// 取票成功全额恢复）、明文票据 https 升级白名单（运营商拦明文视频流实锤口径）。
/// </summary>
public sealed class WebTicketDesk
{
    private sealed class Ticket
    {
        public string PlayUrl = "";
        public long FetchedAt;
        public long LifetimeSec;   // 服务端依据寿命（老板 2026-12-06 令：有字段按字段算账；0=未知不主动作废）
        public long LastHit;       // LRU 摸底时刻（容量封顶清冷票用）
        public bool Renewing;      // 过期前续票在途（每周期只触发一次）
        public long NextRenewTryAt; // 续票失败后的再试最早时刻（接退避旋钮，防连环打）
    }

    private sealed class CacheDto
    {
        public string U = "";   // playurl
        public string C = "";   // channelKey
        public string N = "";   // channelName（闸四修复 P1-7：整表源坏票轮换/续票按台名查表必带）
        public string E = "";   // endpoint url
        public string K = "direct"; // ticket kind
        public long F;          // fetchedAt
        public long L;          // lifetimeSec
        public long H;          // lastHit
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Ticket> _cache = new();
    private readonly Dictionary<string, (string PlayUrl, string ChannelKey, string ChannelName, SourceEndpoint Endpoint)> _byPlayUrl = new();
    // 共享水代理别名账（12-13 真机实锤 502 撞墙根因）：主装载改指本地代理后，内核报错地址是
    // 代理地址（127.0.0.1），坏票轮换按票址反查必落空＝坏票永远换不出去。装载沿登记
    // 「代理地址→端点」别名，轮换主反查落空后按别名兜底换新票；别名不随旧票作废（端点不变）。
    private readonly Dictionary<string, (string ChannelKey, string ChannelName, SourceEndpoint Endpoint)> _proxyAlias = new();
    private readonly Dictionary<string, (DateTime Until, int Streak)> _cooldown = new();
    // 403 专属冷却账（ysp 风控自愈，2026-12-20 老板拍板）：同票址短窗内第二次坏票轮换＝换票后
    // 仍全 403——不是票死是 IP/风控，冷却 30 秒不再打官方。依据共享实例两天 1487 次 403 实测：
    // 相邻失败 54% 间隔 <1 秒，30 秒挡掉 65% 无效上游请求。与指数退避账（_cooldown）分开：
    // 退避账只挡共享预热沿，403 冷却各沿统一生效（403 实锤下打也白打，30 秒短冷却不违背
    // 「到点必须干活」——到期自动恢复照常取票）；录制「断流不限制次数」口径不变（清单重试
    // 不走取票口，只有换票这一枪歇 30 秒）。
    private readonly Dictionary<string, long> _forbidCooldownUntil = new();
    private readonly Dictionary<string, long> _reissueLastUtc = new();
    private const int ForbidCooldownSec = 30;   // 403 专属冷却时长
    private const int ReissueWindowSec = 120;   // 判定「换票后仍 403」的短窗（票寿 ~30s，二次轮换间隔通常 15–60s）
    private readonly Dictionary<string, (string Json, long FetchedAt)> _tables = new();
    private readonly Dictionary<string, Task<string?>> _tableFlights = new();
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly DeviceIdentity _passport = new();
    private string? _cacheDir;   // 落盘目录（AttachPassportDir 注入；null=不落盘）
    private bool _loaded;

    /// <summary>缓存容量封顶（老板 2026-12-06 令：LRU 清冷票防膨胀；全表频道数远小于此，正常不挤一台）。</summary>
    public static int CacheCap { get; set; } = 400;

    // 退避起步走「重试节奏」旋钮（老板 2026-12-02 令接线，总纲「旋钮写活不写死」）：出厂 120 秒与
    // 端壳旋钮默认档同源（AdvancedTuning.RetryBaseMs），用户调档取票冷却同步跟手；
    // 后台运行档（老板 2026-12-06 令）：后台档冷却基础压半（120s→60s，封顶 2h 不变），
    // 由 AppHost 经 RunProfile.Subscribe 推档（Shim 不引 Contracts，档位经静态口下发零重启）
    private static TimeSpan CooldownBase => TimeSpan.FromMilliseconds(
        BackgroundMode ? Math.Min(AdvancedTuning.RetryBaseMs, 60_000) : AdvancedTuning.RetryBaseMs);

    /// <summary>后台运行档账（AppHost 经 SetBackgroundMode 推档）：true=后台档，取票冷却基础压半。</summary>
    public static bool BackgroundMode { get; private set; }

    /// <summary>后台运行档推档口（AppHost 经 RunProfile.Subscribe 装配）：前后台切换零重启。</summary>
    public static void SetBackgroundMode(bool background) => BackgroundMode = background;
    private static readonly TimeSpan CooldownMax = TimeSpan.FromHours(2);
    private static readonly TimeSpan TableTtl = TimeSpan.FromSeconds(60);

    /// <summary>洗过指纹的普通移动浏览器 UA（App 全局统一出口；自报家门的旧常量已清除）。</summary>
    public const string ClientUserAgent =
        "Mozilla/5.0 (Linux; Android 12; TCL 50V8G) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Mobile Safari/537.36";

    /// <summary>已实测支持 https 的视频主机后缀：明文票据升级 https，其余不动（防无 https 主机被改坏）。</summary>
    private static readonly string[] HttpsUpgradableSuffixes =
    {
        ".ysp.cctv.cn", "ali-m-l.cztv.com", "ali-xwl.cztv.com",
        "l.cztvcloud.com", "satellitepull.cnr.cn", "bp-resource-dfl.bestv.cn",
    };

    public static Action<string>? Reporter { get; set; }

    // —— 日志降级（性能批 2026-12-16 老板令）：异常路径失败重试行改详级＋同因限频——
    // [详] 前缀与会话层 SessionTrace.DetailTag 同值（适配层不依赖会话层故用字面量，同内核层口径），
    // 照常落台账、诊断页不显示、一键复制给全量；同因 10 秒只记一条，失败重试风暴不再刷屏、证据不丢。
    private const int FailLogThrottleMs = 10_000;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> FailLogAtMs = new();

    private static void EmitFailLog(string cause, string message)
    {
        var now = System.Environment.TickCount64;
        if (FailLogAtMs.TryGetValue(cause, out var last) && now - last < FailLogThrottleMs) return;
        FailLogAtMs[cause] = now;
        Reporter?.Invoke("[详]" + message);
    }

    private string Guid
    {
        get
        {
            if (!_passportAttached)
            {
                _passportAttached = true;
                _passport.Attach(TicketResolver.CacheDirPath); // 惰性注入：MainActivity 先建取票器后设目录
            }
            return _passport.GetGuid();
        }
    }

    private bool _passportAttached;

    /// <summary>设备身份落盘目录注入（应用私有目录；null=不落盘退化为随机）。
    /// 票据缓存落盘同目录（老板 2026-12-06 令：缓存不跟退出走，跨启动保留——被系统杀也算退出，
    /// 盘上缓存原封不动，下次启动读回接着用）。</summary>
    public void AttachPassportDir(string? dir)
    {
        lock (_gate)
        {
            _cacheDir = dir;
            LoadCacheFromDiskLocked();
        }
        _passport.Attach(dir);
    }

    public async Task<string?> ResolveAsync(SourceEndpoint endpoint, string channelKey, string channelName)
        => await ResolveAsync(endpoint, channelKey, channelName, independent: false).ConfigureAwait(false);

    /// <summary>取票（independent=竞速路独立口径，三备6路铁律 2026-12-13 老板令）：独立口径不读
    /// 共享票缓存、取到不回写共享账——一张票只喂一路，坏票该路自己重取，死一路不牵连别路。
    /// 冷却账仍共享（端点级退避保护，防全局故障期各路打爆取票 API，非票共享）。</summary>
    public async Task<string?> ResolveAsync(SourceEndpoint endpoint, string channelKey, string channelName, bool independent)
    {
        if (endpoint.Ticket == SourceTicketKind.Direct)
            return endpoint.Url; // 直连端点原样放行（取票方式落在源上，不靠主机名猜）

        var key = $"{channelKey}|{endpoint.Url}";
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (!independent && TryGet(key, now, out var cached)) return cached;

        // 闸四修复（P2）：坏 URL 不再直接抛——TryCreate 失败按「未知主机」记账走失败路径，交自救
        var host = Uri.TryCreate(endpoint.Url, UriKind.Absolute, out var parsedUri) ? parsedUri.Host : "(bad-url)";
        // 冷却账只挡共享预热沿（2026-12-15 老板真机实锤：录制 25 秒一枪换票把接口打限频一次，
        // 冷却翻倍滚到小时级，独立取票被快速失败挡死——竞速「取票空出局」整场循环，播放有缓存票
        // 不查冷却账照常好使，同源不同命）。独立口径=竞速/录制换票的「到点必须干活」沿：
        // 不再被冷却账快速失败挡死，照常打接口；失败仍记账（共享沿保护口径不变）。
        var cooled = independent ? false : InCooldown(endpoint.Url, DateTime.UtcNow);
        if (cooled)
        {
            EmitFailLog($"cooldown|{host}", $"[取票] {host} 退避冷却中，快速失败交自救");
            return null;
        }

        // 403 专属冷却（各沿统一，含独立口径）：换票未治愈实锤期内打官方也是白打且加重限频，
        // 快速失败交上层既有重试节奏，30 秒到期自动恢复
        bool forbidCooled;
        lock (_gate) { forbidCooled = InForbidCooldownLocked(key, now); }
        if (forbidCooled)
        {
            EmitFailLog($"forbid-cooldown|{host}", $"[取票] {host} 403 冷却中（换票后仍全 403），快速失败不打官方");
            return null;
        }

        string? url;
        long lifetimeSec = 0;
        switch (endpoint.Ticket)
        {
            case SourceTicketKind.YspCkey:
                (url, lifetimeSec) = await ResolveYspAsync(endpoint.Url).ConfigureAwait(false);
                break;
            case SourceTicketKind.NmtvTable:
                url = await ResolveTableAsync("nmtv", channelName, FetchNmtvTableAsync).ConfigureAwait(false);
                break;
            case SourceTicketKind.GxtvTable:
                url = await ResolveTableAsync("gxtv", channelName, FetchGxtvTableAsync).ConfigureAwait(false);
                break;
            case SourceTicketKind.CztvPage:
                url = await ResolveCztvAsync(endpoint.Url).ConfigureAwait(false);
                break;
            case SourceTicketKind.GzstvReferer:
                url = await ResolveByRefererAsync(endpoint.Url, "https://www.gzstv.com/").ConfigureAwait(false);
                break;
            case SourceTicketKind.KankanSign:
                url = await ResolveKankanAsync(endpoint.Url).ConfigureAwait(false);
                break;
            case SourceTicketKind.JstvSign:
                url = ResolveJstvAsync(endpoint.Url);
                break;
            case SourceTicketKind.PendingFix:
                url = null; // 待修：探活复核改判的 API 地址，不放行取票也不直喂内核
                break;
            default:
                url = null; // Ticket 未登记：不放行 API 地址直喂内核
                break;
        }
        if (string.IsNullOrEmpty(url))
        {
            EmitFailLog($"empty|{host}", $"[取票] {host} 失败（返回空）");
            return null;
        }
        if (independent) return url;   // 独立口径不回写共享账：这张票只喂竞速路自己，坏了自己重取
        PutCache(key, url, channelKey, channelName, endpoint, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), lifetimeSec);
        return url;
    }

    /// <summary>共享水代理别名登记（12-13 真机实锤 502 撞墙根因）：装载沿把「代理地址→票址端点」
    /// 记入别名账，坏票轮换按代理地址反查兜底。同源重装复用代理换新票时重复登记按最新票址覆盖
    /// （字典赋值天然幂等），代理地址不变别名持续有效。</summary>
    public void RegisterProxyAlias(string proxyUrl, string ticketUrl)
    {
        lock (_gate)
        {
            if (_byPlayUrl.TryGetValue(ticketUrl, out var hit))
                _proxyAlias[proxyUrl] = (hit.ChannelKey, hit.ChannelName, hit.Endpoint);
        }
    }

    /// <summary>坏票轮换：按 playurl 反查端点，作废旧票并重取（清单 403 换新票口径）。
    /// 服务端拒绝即重取（老板 2026-12-06 令）：不加频控不等待，重取成功 PutCache 马上回填缓存。</summary>
    public async Task<string?> ReissueAsync(string failingUrl)
    {
        string? channelKey;
        string? channelName;
        SourceEndpoint? endpoint = null;
        lock (_gate)
        {
            (string PlayUrl, string ChannelKey, string ChannelName, SourceEndpoint Endpoint)? found = null;
            if (_byPlayUrl.TryGetValue(failingUrl, out var hit))
                found = hit;
            else
            {
                // 取片轮取改写沿（老板 2026-12-08 令）：坏票 URL 主机可能已被取片轮取改写过，
                // 按池内域名逐一换回再反查，反查账不断链
                foreach (var host in CdnHostPool.Hosts)
                {
                    var candidate = CdnHostPool.WithHost(failingUrl, host);
                    if (candidate is not null && _byPlayUrl.TryGetValue(candidate, out hit))
                    {
                        found = hit;
                        failingUrl = candidate;   // 登记键=实际命中的票址，作废按它删
                        break;
                    }
                }
                // 共享水代理别名兜底（12-13 真机实锤）：主装载改指本地代理后内核报错地址是代理地址，
                // 上面两路按票址反查必落空——按别名账换端点重取。别名不删（端点不变，下轮还靠它），
                // 只作废旧票缓存让重取拿新票。
                if (found is null && _proxyAlias.TryGetValue(failingUrl, out var alias))
                {
                    found = (failingUrl, alias.ChannelKey, alias.ChannelName, alias.Endpoint);
                    _cache.Remove($"{alias.ChannelKey}|{alias.Endpoint.Url}");
                    SaveCacheToDiskLocked();
                }
            }
            if (found is null) return null;
            channelKey = found.Value.ChannelKey;
            channelName = found.Value.ChannelName;
            endpoint = found.Value.Endpoint;
            // 403 专属冷却（2026-12-20 老板拍板）：冷却中直接快速失败，不作废不动账不打官方
            var forbidKey = $"{channelKey}|{endpoint.Url}";
            var nowUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (InForbidCooldownLocked(forbidKey, nowUtc))
            {
                EmitFailLog("forbid-cooldown", "[取票] 坏票轮换遇 403 冷却中（换票后仍全 403），快速失败不打官方");
                return null;
            }
            // 二次轮换判定：短窗内同票址第二次轮换＝上次换的新票又 403，换票未治愈（IP/风控）——
            // 记 30 秒冷却，本次轮换也快速失败（这一枪同样省掉，原票反正已 403）
            if (NoteReissueLocked(forbidKey, nowUtc))
            {
                _cache.Remove($"{channelKey}|{endpoint.Url}");   // 旧票已 403，作废防共享沿再吃到死票
                SaveCacheToDiskLocked();
                EmitFailLog("forbid-cooldown", $"[取票] {ReissueWindowSec}s 内二次坏票轮换＝换票后仍全 403，403 冷却 {ForbidCooldownSec}s 不打官方");
                return null;
            }
            if (!_proxyAlias.ContainsKey(failingUrl))   // 别名沿不重复作废（上面已清）
            {
                _cache.Remove($"{channelKey}|{endpoint.Url}");
                _byPlayUrl.Remove(failingUrl);
                SaveCacheToDiskLocked();
            }
        }
        EmitFailLog("reissue", "[取票] 坏票轮换：旧票作废重取");
        // 闸四修复（P1-7）：换票查表用台名——原口径把 channelKey（数字台 ID）当台名传，
        // 整表源（Nmtv/Gxtv）坏票轮换按 ID 查表必失灵；旧缓存无台名时退回 channelKey 兜底。
        return await ResolveAsync(endpoint!, channelKey!, string.IsNullOrEmpty(channelName) ? channelKey! : channelName!).ConfigureAwait(false);
    }

    public void Invalidate(string channelKey, string endpointUrl)
    {
        lock (_gate)
        {
            if (_cache.Remove($"{channelKey}|{endpointUrl}")) SaveCacheToDiskLocked();
        }
    }

    public void FlushCacheNow()
    {
        lock (_gate)
        {
            _cache.Clear();
            _byPlayUrl.Clear();
            SaveCacheToDiskLocked(); // 全清同步落盘（空档覆盖），防下次启动读回已清票
        }
    }

    // ---- 央视频：cKey 取票（iretcode=0 → playurl；失败入退避账） -------------------
    // 服务端依据寿命（老板 2026-12-06 令）：应答带 vkey_renew_interval 字段则按它算账
    // （社区实测常提前 403，只当预期寿命不当真——真失效由坏票轮换马上重取兜住）

    private async Task<(string? Ticket, long LifetimeSec)> ResolveYspAsync(string entryUrl)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string? Get(string k)
        {
            var m = Regex.Match(entryUrl, $"[?&]{k}=([^&]+)");
            return m.Success ? Uri.UnescapeDataString(m.Groups[1].Value) : null;
        }
        var (cnlid, livepid, defn) = (Get("cnlid"), Get("livepid"), Get("defn"));
        if (cnlid is null || livepid is null) return (null, 0);

        // 设备时钟偏差账（Run#49014121953 实锤：云测拨钟到预约档起时刻，设备时钟与真实时间差
        // 11 小时，cKey 内嵌时间戳被服务端拒 iretcode=32「权限验证失败」→ 源1 取票空 → 录制零落账）。
        // 已校偏差直接按服务器时间签发；未校时首次被拒后按响应 svrtick（服务器 unix 秒）重签一次并记账。
        long mintTs = now + Interlocked.Read(ref ServerClockSkewSec);
        var (url1, life1, code1, tick1) = await MintYspTicketAsync(cnlid, livepid, defn ?? "hd", mintTs).ConfigureAwait(false);
        // 坏票校时（老板 2026-12-13 令「票有问题第一时间换」）：取票成功也可能带坏时间——设备钟不准时
        // 票内时间戳旧，CDN 拒分片 403；坏票轮换重取若仍按设备钟签发＝换汤不换药，撞墙循环
        // （真机实锤：票址鉴权参数全空 ?from=&svrtime=&pid=&cdn= → 403 → 轮换重取同款坏票）。
        // 成功应答带 svrtick（服务器 unix 秒，沙箱实锤），偏差>120s 即记账并按服务器时间重签一次，
        // 换出的票直接是对的；记账后后续签发天然走校后时间，不重复重签。
        if (url1 is not null)
        {
            if (tick1 is { } svr && svr > 1_000_000_000)
            {
                var skew = svr - now;
                if (Math.Abs(skew) > 120)
                {
                    Interlocked.Exchange(ref ServerClockSkewSec, skew);
                    Reporter?.Invoke($"[取票] ysp 设备时钟偏差 {skew}s（成功票校时），按服务器时间重签");
                    var (url2, life2, _, _) = await MintYspTicketAsync(cnlid, livepid, defn ?? "hd", svr).ConfigureAwait(false);
                    if (url2 is not null) return (url2, life2);
                }
            }
            return (url1, life1);
        }
        if (code1 == 32 && tick1 is { } svr2 && svr2 > 1_000_000_000)
        {
            var skew = svr2 - now;
            if (Math.Abs(skew) > 120)
            {
                Interlocked.Exchange(ref ServerClockSkewSec, skew);
                Reporter?.Invoke($"[取票] ysp 设备时钟偏差 {skew}s，按服务器时间重签");
                var (url2, life2, _, _) = await MintYspTicketAsync(cnlid, livepid, defn ?? "hd", svr2).ConfigureAwait(false);
                if (url2 is not null) return (url2, life2);
            }
        }
        MarkCooldown(entryUrl, DateTime.UtcNow);
        return (null, 0);
    }

    /// <summary>设备时钟与 ysp 服务器的秒差账（0=未校；Interlocked 读改，进程级共享）。</summary>
    private static long ServerClockSkewSec;

    /// <summary>签一张 ysp 票并解析；返回（票址, 寿命, iretcode, svrtick）。网络级失败不进冷却
    /// （2026-12-09 老板真机实锤：无网络权限时套接字全拒，吞异常只剩「返回空」查不了因）。</summary>
    private async Task<(string? Url, long LifetimeSec, int? Code, long? SvrTick)> MintYspTicketAsync(
        string cnlid, string livepid, string defn, long ts)
    {
        string? body;
        try
        {
            var ticketUrl = CkeyMinter.BuildTicketUrl(cnlid, livepid, defn, ts, Guid);
            using var req = new HttpRequestMessage(HttpMethod.Get, ticketUrl);
            // UA 标随机（老板 2026-12-08 令）：取票请求现挑一个真实 UA，不落固定指纹
            req.Headers.TryAddWithoutValidation("User-Agent", CdnHostPool.RandomUa());
            using var resp = await _http.SendAsync(req).ConfigureAwait(false);
            body = await ReadCappedAsync(resp).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 网络级失败不进冷却，返回 null 走会话自救；但必须落账
            EmitFailLog("ysp:net", $"[取票] ysp 网络级失败：{ex.Message}"); // 八刀之八：同因 10 秒限频+详级
            return (null, 0, null, null);
        }
        if (body is null) return (null, 0, null, null);
        var code = Regex.Match(body, "\"iretcode\"\\s*:\\s*(\\d+)");
        var raw = Regex.Match(body, "\"playurl\"\\s*:\\s*\"([^\"]+)\"");
        var tick = Regex.Match(body, "\"svrtick\"\\s*:\\s*(\\d+)");
        int? codeVal = code.Success ? int.Parse(code.Groups[1].Value) : null;
        long? tickVal = tick.Success && long.TryParse(tick.Groups[1].Value, out var tv) ? tv : null;
        if (codeVal == 0 && raw.Success)
        {
            // \u0026 清洗（2026-12-03 探针实锤）：ysp playurl JSON 转义的 & 未解码会让内核当普通
            // 字符拼进 query，鉴权参数断裂 403。与探针同款清洗，\/ 转义同口处理。
            var playurl = UpgradeHttps(raw.Groups[1].Value.Replace("\\/", "/").Replace("\\u0026", "&"));
            // CDN 域名池轮取（老板 2026-12-08 令「每次请求在CDN域名池内抽取」）：票址主机在池内
            // 即轮取改写，每张票落不同域名；池外主机原样放行
            playurl = CdnHostPool.Rewrite(playurl);
            long lifetimeSec = 0;
            var renew = Regex.Match(body, "\"vkey_renew_interval\"\\s*:\\s*(\\d+)");
            if (renew.Success && long.TryParse(renew.Groups[1].Value, out var v) && v > 0)
                lifetimeSec = v; // 服务端给的预期寿命（秒）
            // 日志瘦身令 2026-12-06：取票成功属正常进展，不落账（失败/退避/坏票仍落账）
            return (playurl, lifetimeSec, codeVal, tickVal);
        }
        return (null, 0, codeVal, tickVal);
    }

    // ---- 浙江 cztv：入口页抓 m3u8 → CDN auth_key 签名（旧线逐字移植） ----------------

    private static readonly Regex M3u8Regex = new(
        "https?://[^\"\\\\\\s]+\\.m3u8[^\"\\\\\\s]*", RegexOptions.Compiled);

    private async Task<string?> ResolveCztvAsync(string api)
    {
        var body = await HttpGetStringAsync(api, "https://www.cztv.com/").ConfigureAwait(false);
        if (body is null) return null;
        var urls = M3u8Regex.Matches(body).Select(m => m.Value.Replace("\\/", "/")).Distinct().ToList();
        if (urls.Count == 0) return null;
        var pick = urls.FirstOrDefault(u => u.Contains("1080")) ?? urls[0];
        pick = UpgradeHttps(pick);
        // 设备钟偏差账同源（12-13 排查令）：auth_key 签名内嵌时间戳，钟不准=签名票被拒同款坑，
        // 按进程级偏差账（ysp svrtick 校得）签发
        return CztvSign.SignPlayUrl(pick, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + Interlocked.Read(ref ServerClockSkewSec), RandomToken());
    }

    // ---- 贵州 gzstv：Referer 防盗链取票 → 首个 m3u8（旧线逐字移植） ------------------

    private async Task<string?> ResolveByRefererAsync(string api, string referer)
    {
        var body = await HttpGetStringAsync(api, referer).ConfigureAwait(false);
        if (body is null) return null;
        var m = M3u8Regex.Match(body);
        return m.Success ? m.Value.Replace("\\/", "/") : null;
    }

    // ---- 上海 kankan：MD5 排序签名（旧线逐字移植；取流与取票同 UA） ------------------

    private async Task<string?> ResolveKankanAsync(string api)
    {
        var channelId = Regex.Match(api, "channel_id=([^&]+)").Groups[1].Value;
        if (string.IsNullOrEmpty(channelId)) return null;

        var nonce = RandomToken();
        // 设备钟偏差账同源（12-13 排查令）：签名内嵌 timestamp，钟不准=签名被拒同款坑
        var ts = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() + Interlocked.Read(ref ServerClockSkewSec)).ToString();
        var pars = new SortedDictionary<string, string>
        {
            ["platform"] = "mobile", ["version"] = "2.46.0", ["nonce"] = nonce,
            ["timestamp"] = ts, ["Api-Version"] = "v1", ["channelId"] = channelId,
        };
        var sign = KankanSign.Sign(pars, long.Parse(ts), nonce);
        var qs = string.Join("&", pars.Select(kv => $"{kv.Key}={kv.Value}"));

        using var req = new HttpRequestMessage(HttpMethod.Get,
            $"https://kapi.kankanews.com/content/pc/tv/channel/detail?{qs}");
        req.Headers.TryAddWithoutValidation("sign", sign);
        req.Headers.TryAddWithoutValidation("User-Agent", ClientUserAgent);
        req.Headers.TryAddWithoutValidation("Referer", "https://live.kankanews.com/");
        req.Headers.TryAddWithoutValidation("M-Uuid", "taolive-tv-01");
        string body;
        try
        {
            using var resp = await _http.SendAsync(req).ConfigureAwait(false);
            body = await ReadCappedAsync(resp).ConfigureAwait(false) ?? "";
        }
        catch (Exception ex) { EmitFailLog("kankan:net", $"[取票] kankan 网络级失败：{ex.Message}"); return null; } // 八刀之八：限频+详级
        var m = M3u8Regex.Match(body.Replace("\\/", "/"));
        // 日志瘦身令 2026-12-06：取票成功不落账
        return m.Success ? m.Value : null;
    }

    // ---- 江苏 jstv：腾讯云防盗链签名（旧线逐字移植；直链补 txSecret/txTime） --------

    private static string? ResolveJstvAsync(string url)
    {
        var m = Regex.Match(url, "lived\\.jstv\\.com/([a-z0-9]+)pro\\.m3u8", RegexOptions.IgnoreCase);
        if (!m.Success) return url;
        // 设备钟偏差账同源（12-13 排查令）：txTime 防盗链按设备钟算有效期，钟不准=票过早过期同款坑
        var signed = JstvSign.PlayUrl(m.Groups[1].Value, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + Interlocked.Read(ref ServerClockSkewSec));
        // 日志瘦身令 2026-12-06：签名补链属正常进展，不落账
        return signed;
    }

    private async Task<string?> HttpGetStringAsync(string url, string? referer)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", ClientUserAgent);
            if (!string.IsNullOrEmpty(referer)) req.Headers.TryAddWithoutValidation("Referer", referer);
            using var resp = await _http.SendAsync(req).ConfigureAwait(false);
            return await ReadCappedAsync(resp).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 网络级失败落账（2026-12-09 老板真机实锤：吞异常只剩「返回空」查不了因）
            EmitFailLog($"net|{(Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : "(bad-url)")}", $"[取票] {(Uri.TryCreate(url, UriKind.Absolute, out var u2) ? u2.Host : "(bad-url)")} 网络级失败：{ex.Message}"); // 八刀之八：限频+详级
            return null;
        }
    }

    private static string RandomToken()
    {
        const string chars = "abcdefghijklmnopqrstuvwxyz0123456789";
        var r = new byte[10];
        Random.Shared.NextBytes(r);
        return new string(r.Select(b => chars[b % chars.Length]).ToArray());
    }

    // ---- 整表源（内蒙古/广西）：TTL 内同源只发 1 次，并发首查单飞 -------------------

    private async Task<string?> ResolveTableAsync(string sourceKey, string channelName, Func<Task<string?>> fetch)
    {
        var json = await FetchTableCachedAsync(sourceKey, fetch).ConfigureAwait(false);
        if (string.IsNullOrEmpty(json)) return null;
        var url = sourceKey == "nmtv" ? TableLocators.NmtvLocate(json, channelName) : TableLocators.GxtvLocate(json, channelName);
        // 日志瘦身令 2026-12-06：整表命中属正常进展，不落账
        return url;
    }

    private async Task<string?> FetchTableCachedAsync(string sourceKey, Func<Task<string?>> fetch)
    {
        Task<string?> flight;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_gate)
        {
            if (_tables.TryGetValue(sourceKey, out var t) && now - t.FetchedAt < (long)TableTtl.TotalSeconds)
                return t.Json;
            if (!_tableFlights.TryGetValue(sourceKey, out flight!))
            {
                flight = fetch();
                _tableFlights[sourceKey] = flight;
            }
        }
        try
        {
            var json = await flight.ConfigureAwait(false);
            lock (_gate)
            {
                if (!string.IsNullOrEmpty(json))
                    _tables[sourceKey] = (json, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            }
            return json;
        }
        finally
        {
            lock (_gate) _tableFlights.Remove(sourceKey); // 首查人收账：飞完必摘牌（含失败）
        }
    }

    private async Task<string?> FetchNmtvTableAsync()
    {
        string body;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, ChannelTable.NmtvApi);
            req.Headers.TryAddWithoutValidation("Client-Type", "web");
            req.Headers.TryAddWithoutValidation("Referer", "https://www.nmtv.cn/");
            req.Headers.TryAddWithoutValidation("User-Agent", ClientUserAgent);
            using var resp = await _http.SendAsync(req).ConfigureAwait(false);
            body = await ReadCappedAsync(resp).ConfigureAwait(false) ?? "";
        }
        catch (Exception ex) { EmitFailLog("nmtv:net", $"[取票] nmtv 网络级失败：{ex.Message}"); return null; } // 八刀之八：限频+详级
        try
        {
            var raw = Convert.FromBase64String(body.Trim().Trim('"'));
            return Encoding.UTF8.GetString(XxteaBox.Decrypt(raw));
        }
        catch (Exception ex) { EmitFailLog("nmtv:decrypt", $"[取票] nmtv 整表解密失败：{ex.Message}"); return null; } // 八刀之八：限频+详级
    }

    private async Task<string?> FetchGxtvTableAsync()
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, ChannelTable.GxtvApi);
            req.Headers.TryAddWithoutValidation("Referer", "https://tv.gxtv.cn/");
            req.Headers.TryAddWithoutValidation("User-Agent", ClientUserAgent);
            req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["pageNo"] = "1", ["pageSize"] = "1000", ["liveMethod"] = "0",
            });
            using var resp = await _http.SendAsync(req).ConfigureAwait(false);
            return await ReadCappedAsync(resp).ConfigureAwait(false);
        }
        catch (Exception ex) { EmitFailLog("gxtv:net", $"[取票] gxtv 网络级失败：{ex.Message}"); return null; } // 八刀之八：限频+详级
    }

    // ---- 缓存 / 退避账 ----------------------------------------------------------------
    // 票据缓存新政（老板 2026-12-06 令）：客户端永不主动作废票——废除 5 分钟到期弃票，
    // 命中不看年龄；有服务端依据寿命的按字段算账，没字段的一直用；真失效（403/流提前结束）
    // 走坏票轮换马上重取；有寿命的票到期前触发一次静默续票；落盘持久化跨启动保留；
    // LRU 容量封顶清冷票；正播中的票不受过期限（服务端不死一直用）。

    private bool TryGet(string key, long nowEpoch, out string? url)
    {
        lock (_gate)
        {
            url = null;
            if (!_cache.TryGetValue(key, out var t) || string.IsNullOrEmpty(t.PlayUrl)) return false;
            // 有服务端依据寿命的票：过了预期寿命按过期走（重取回填）；没依据的永不过期
            if (t.LifetimeSec > 0 && nowEpoch - t.FetchedAt >= t.LifetimeSec) return false;
            t.LastHit = nowEpoch; // LRU 摸底
            url = t.PlayUrl;
            MaybeTriggerRenewalLocked(t, key, nowEpoch); // 过期前触发续票（有寿命依据的源）
            return true;
        }
    }

    private void PutCache(string key, string playUrl, string channelKey, string channelName, SourceEndpoint endpoint, long nowEpoch,
        long lifetimeSec = 0)
    {
        lock (_gate)
        {
            var old = _cache.TryGetValue(key, out var t) ? t.PlayUrl : null;
            if (!string.IsNullOrEmpty(old)) _byPlayUrl.Remove(old!);
            _cache[key] = new Ticket
            {
                PlayUrl = playUrl,
                FetchedAt = nowEpoch,
                LifetimeSec = lifetimeSec,
                LastHit = nowEpoch,
                Renewing = false,
            };
            _byPlayUrl[playUrl] = (playUrl, channelKey, channelName, endpoint);
            _cooldown.Remove(key); // 取票成功=退避全额恢复
            EvictLruLocked();      // 容量封顶：超限清最冷票
            SaveCacheToDiskLocked();
        }
    }

    /// <summary>LRU 容量封顶：超限清 LastHit 最旧的票（冷票先走，热票不动）。</summary>
    private void EvictLruLocked()
    {
        while (_cache.Count > CacheCap)
        {
            string? coldest = null;
            long coldestHit = long.MaxValue;
            string? coldestUrl = null;
            foreach (var (k, v) in _cache)
            {
                if (v.LastHit < coldestHit)
                {
                    coldestHit = v.LastHit;
                    coldest = k;
                    coldestUrl = v.PlayUrl;
                }
            }
            if (coldest is null || coldestUrl is null) break;
            if (!string.IsNullOrEmpty(coldestUrl)) _byPlayUrl.Remove(coldestUrl);
            _cache.Remove(coldest);
        }
    }

    /// <summary>过期前触发续票（老板 2026-12-06 令）：有服务端寿命依据的票，走到预期寿命 2/3
    /// 由后台静默换新票回填缓存，换台永远拿新鲜票；每张票一个续票周期只触发一次，不循环轰炸；
    /// 续票失败接退避旋钮再试，不打连环。须在 _gate 锁内调用。</summary>
    private void MaybeTriggerRenewalLocked(Ticket t, string key, long nowEpoch)
    {
        if (t.LifetimeSec <= 0 || t.Renewing) return;
        long age = nowEpoch - t.FetchedAt;
        if (age < t.LifetimeSec * 2 / 3) return;          // 未到续票窗口
        if (nowEpoch < t.NextRenewTryAt) return;           // 上次续票失败，退避中
        if (!_byPlayUrl.TryGetValue(t.PlayUrl, out var hit)) return;
        t.Renewing = true;
        var (channelKey, channelName, endpoint) = (hit.ChannelKey, hit.ChannelName, hit.Endpoint);
        _ = Task.Run(async () =>
        {
            try
            {
                // 闸四修复（P1-7）：续票查表同口径用台名（旧账无台名退回 channelKey 兜底）
                var fresh = await ResolveAsync(endpoint, channelKey,
                    string.IsNullOrEmpty(channelName) ? channelKey : channelName).ConfigureAwait(false);
                if (string.IsNullOrEmpty(fresh))
                {
                    // 续票失败：旧票保留继续用（真失效由坏票轮换兜住），退避后再试
                    lock (_gate)
                    {
                        if (_cache.TryGetValue(key, out var cur) && cur.Renewing)
                        {
                            cur.Renewing = false;
                            cur.NextRenewTryAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                                + (long)CooldownBase.TotalSeconds;
                        }
                    }
                }
                // 成功路径：PutCache 已换新票重置周期，无需再记账
            }
            catch
            {
                lock (_gate)
                {
                    if (_cache.TryGetValue(key, out var cur) && cur.Renewing)
                    {
                        cur.Renewing = false;
                        cur.NextRenewTryAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                            + (long)CooldownBase.TotalSeconds;
                    }
                }
            }
        });
    }

    // ---- 票据缓存落盘（老板 2026-12-06 令：不跟退出走，跨启动保留；随取随写，被杀最多丢最后一张） ----

    private string CacheFilePath => Path.Combine(_cacheDir ?? "", "ticket-cache.json");

    private void SaveCacheToDiskLocked()
    {
        if (string.IsNullOrEmpty(_cacheDir)) return; // 未注入目录（测试桩）不落盘
        try
        {
            var dto = new Dictionary<string, CacheDto>(_cache.Count, StringComparer.Ordinal);
            foreach (var (k, v) in _cache)
            {
                if (!_byPlayUrl.TryGetValue(v.PlayUrl, out var hit)) continue;
                dto[k] = new CacheDto
                {
                    U = v.PlayUrl,
                    C = hit.ChannelKey,
                    N = hit.ChannelName,
                    E = hit.Endpoint.Url,
                    K = hit.Endpoint.Ticket.ToString(),
                    F = v.FetchedAt,
                    L = v.LifetimeSec,
                    H = v.LastHit,
                };
            }
            var json = System.Text.Json.JsonSerializer.Serialize(dto,
                new System.Text.Json.JsonSerializerOptions { WriteIndented = false });
            // 编码规范整改红2（2026-12-09 老板令「全部整改」）：先写 .tmp 再原子替换，防写一半断电留截断账
            File.WriteAllText(CacheFilePath + ".tmp", json);
            File.Move(CacheFilePath + ".tmp", CacheFilePath, overwrite: true);
        }
        catch { /* 落盘不致命：失败保留内存账，下次变更再写 */ }
    }

    private void LoadCacheFromDiskLocked()
    {
        if (_loaded || string.IsNullOrEmpty(_cacheDir)) return;
        _loaded = true;
        try
        {
            var path = CacheFilePath;
            if (!File.Exists(path)) return;
            var json = File.ReadAllText(path);
            var dto = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, CacheDto>>(json,
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (dto is null) return;
            foreach (var (k, d) in dto)
            {
                if (string.IsNullOrEmpty(d.U) || string.IsNullOrEmpty(d.C) || string.IsNullOrEmpty(d.E)) continue;
                var endpoint = new SourceEndpoint(d.E, SourceKind.Web, 1, ParseKind(d.K));
                _cache[k] = new Ticket
                {
                    PlayUrl = d.U,
                    FetchedAt = d.F,
                    LifetimeSec = d.L,
                    LastHit = d.H > 0 ? d.H : d.F,
                };
                _byPlayUrl[d.U] = (d.U, d.C, d.N, endpoint);
            }
        }
        catch { /* 读回不致命：坏档当空缓存，照常取票 */ }
    }

    /// <summary>落盘票种字符串 → 端点枚举（口径同 SessionView.ParseTicketKind，未登记按 direct）。</summary>
    private static SourceTicketKind ParseKind(string? kind) => kind?.ToLowerInvariant() switch
    {
        "yspckey" => SourceTicketKind.YspCkey,
        "cztvpage" => SourceTicketKind.CztvPage,
        "gzstvreferer" => SourceTicketKind.GzstvReferer,
        "kankansign" => SourceTicketKind.KankanSign,
        "nmtvtable" => SourceTicketKind.NmtvTable,
        "gxtvtable" => SourceTicketKind.GxtvTable,
        "jstvsign" => SourceTicketKind.JstvSign,
        "pendingfix" => SourceTicketKind.PendingFix,
        _ => SourceTicketKind.Direct,
    };

    private void MarkCooldown(string channelId, DateTime now)
    {
        lock (_gate)
        {
            int streak = _cooldown.TryGetValue(channelId, out var cur) ? cur.Streak + 1 : 1;
            long ms = (long)CooldownBase.TotalMilliseconds;
            // 解法3（老板 2026-12-06 令）：同因连续 3 次内维持基础冷却，第 4 次起才逐次翻倍
            // （封顶 2h 不动；取票成功=退避全额恢复，口径不变）
            for (int i = 3; i < streak; i++)
            {
                ms *= 2;
                if (ms >= (long)CooldownMax.TotalMilliseconds) { ms = (long)CooldownMax.TotalMilliseconds; break; }
            }
            _cooldown[channelId] = (now.AddMilliseconds(ms), streak);
        }
    }

    private bool InCooldown(string channelId, DateTime now)
    {
        lock (_gate) return _cooldown.TryGetValue(channelId, out var u) && now < u.Until;
    }

    // —— 403 专属冷却账（ysp 风控自愈，2026-12-20 老板拍板）——
    /// <summary>冷却检查（须持 _gate）：冷却中返回 true；到期顺手清账防字典膨胀。</summary>
    internal bool InForbidCooldownLocked(string key, long nowUtc)
    {
        if (!_forbidCooldownUntil.TryGetValue(key, out var until)) return false;
        if (nowUtc < until) return true;
        _forbidCooldownUntil.Remove(key);
        _reissueLastUtc.Remove(key);
        return false;
    }

    /// <summary>坏票轮换记账（须持 _gate）：短窗内同票址第二次轮换＝换票后仍全 403（换票未治愈），
    /// 记 403 冷却并返回 true；首次轮换只记时刻返回 false。窗口外轮换重置基点。</summary>
    internal bool NoteReissueLocked(string key, long nowUtc)
    {
        var triggered = _reissueLastUtc.TryGetValue(key, out var last)
                        && nowUtc - last <= ReissueWindowSec;
        if (triggered) _forbidCooldownUntil[key] = nowUtc + ForbidCooldownSec;
        _reissueLastUtc[key] = nowUtc;
        return triggered;
    }

    private static string UpgradeHttps(string url)
    {
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return url;
        foreach (var suffix in HttpsUpgradableSuffixes)
        {
            if (!u.Host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
            return "https://" + url["http://".Length..];
        }
        return url;
    }

    private static async Task<string?> ReadCappedAsync(HttpResponseMessage resp)
    {
        if (!resp.IsSuccessStatusCode) return null;
        var buf = new byte[1 << 20]; // 1MB 上限：清单/取票响应远小于此
        int n = 0, read;
        using var s = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
        while (n < buf.Length && (read = await s.ReadAsync(buf.AsMemory(n)).ConfigureAwait(false)) > 0) n += read;
        return Encoding.UTF8.GetString(buf, 0, n);
    }
}

// ---- 浙江 cztv CDN auth_key 签名（旧线逐字移植） ------------------------------------

public static class CztvSign
{
    public static readonly Dictionary<string, string> CdnKeys = new()
    {
        ["zwebl01.cztv.com"] = "CHWr9VybUeBZE1VB", ["zwebl02.cztv.com"] = "CHWr9VybUeBZE1VB",
        ["zwebl03.cztv.com"] = "CHWr9VybUeBZE1VB", ["zwebl04.cztv.com"] = "CHWr9VybUeBZE1VB",
        ["zwebl05.cztv.com"] = "CHWr9VybUeBZE1VB", ["zwebl06.cztv.com"] = "CHWr9VybUeBZE1VB",
        ["zwebl07.cztv.com"] = "CHWr9VybUeBZE1VB", ["zhfivel01.cztv.com"] = "9T08yiAoqM4eeCwV",
        ["zhfivel02.cztv.com"] = "9T08yiAoqM4eeCwV", ["zhfivel03.cztv.com"] = "9T08yiAoqM4eeCwV",
        ["zhfivel04.cztv.com"] = "9T08yiAoqM4eeCwV", ["zhfivel05.cztv.com"] = "9T08yiAoqM4eeCwV",
        ["zhfivel06.cztv.com"] = "9T08yiAoqM4eeCwV",
    };

    /// <summary>auth_key 签名（摸底实测算法：md5(path-ts-rand-0-key)）。</summary>
    public static string BuildAuthKey(string path, long ts, string rand, string key)
    {
        using var md5 = System.Security.Cryptography.MD5.Create();
        var raw = $"{path}-{ts}-{rand}-0-{key}";
        var h = md5.ComputeHash(Encoding.UTF8.GetBytes(raw));
        return $"{ts}-{rand}-0-{Convert.ToHexString(h).ToLowerInvariant()}";
    }

    public static string SignPlayUrl(string url, long ts, string rand)
    {
        var uri = new Uri(url);
        if (!CdnKeys.TryGetValue(uri.Host, out var key)) return url;
        return $"{url}?auth_key={BuildAuthKey(uri.AbsolutePath, ts, rand, key)}";
    }
}

// ---- 上海 kankan 请求签名（旧线逐字移植） --------------------------------------------

public static class KankanSign
{
    public const string Secret = "28c8edde3d61a0411511d3b1866f0636";

    public static string Sign(SortedDictionary<string, string> pars, long ts, string nonce)
    {
        var merged = new SortedDictionary<string, string> { ["timestamp"] = ts.ToString(), ["nonce"] = nonce };
        foreach (var kv in pars) merged[kv.Key] = kv.Value;
        var qs = string.Join("&", merged.Select(kv => $"{kv.Key}={kv.Value}"));
        using var md5 = System.Security.Cryptography.MD5.Create();
        var h = md5.ComputeHash(Encoding.UTF8.GetBytes(qs + Secret));
        return Convert.ToHexString(h).ToLowerInvariant();
    }
}

// ---- 江苏 jstv 腾讯云防盗链签名（旧线逐字移植） --------------------------------------

public static class JstvSign
{
    public const string OriginKey = "7cSrbhisZe2tF3N3ZGPN";

    public static string DecodedKey()
    {
        var sliced = OriginKey[6..^3];
        var padded = sliced.PadRight(sliced.Length + (4 - sliced.Length % 4) % 4, '=');
        return Encoding.UTF8.GetString(Convert.FromBase64String(padded));
    }

    public static (string TxSecret, string TxTime) Sign(string decodedKey, string chan, long epoch)
    {
        var txTime = epoch.ToString("x8");
        using var md5 = System.Security.Cryptography.MD5.Create();
        var raw = $"{decodedKey}{chan}{txTime}";
        var h = md5.ComputeHash(Encoding.UTF8.GetBytes(raw));
        return (Convert.ToHexString(h).ToLowerInvariant(), txTime);
    }

    public static string PlayUrl(string chan, long epoch)
    {
        var (secret, txTime) = Sign(DecodedKey(), chan, epoch);
        return $"https://lived.jstv.com/{chan}pro.m3u8?txSecret={secret}&txTime={txTime}";
    }
}

