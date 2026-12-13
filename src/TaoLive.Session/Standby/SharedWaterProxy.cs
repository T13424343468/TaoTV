using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TaoLive.Session.Standby;

/// <summary>
/// 共享水代理（多源叠加加速定稿六条·条 6，老板 2026-12-03 拍板）：主画面的取水口。
/// 主装载地址改指本代理，代理把主源清单的分片地址改写到本地，段请求按序取水：
/// ① 本源池 URL 命中（同清单备道已拉=白得，几路进水叠起来）；
/// ② 本源池按 PROGRAM-DATE-TIME 精确对齐命中（同源不同 CDN 地址）；
/// ③ 跨源池按 PDT 精确对齐命中（按源分池后跨池取水，老板 12-10 令 2「按段地址/段序精确对齐」）；
/// ④ 缺号短候（令 2「缺号等到了再补，绝不跳段」）：跨源进水活跃时短暂等本段入池，绝不拿近似段顶数；
/// ⑤ 都未命中按需从原址拉（回单链路口径，绝不因叠加机制断粮）。
/// 码率口径（老板 12-10 令 3「换屏瞬间先低码率出画再爬升」）：主清单为多档变体时先按最低档
/// 改写喂入（出画快），上屏稳定后由会话层 RampUp 逐档爬升。
/// 总闸关=库不进不出，代理仍在但等价单链路；正在播的画面不打断，下一拍按新档位走。
/// 本地 HttpListener 反代模式与热备本地水服务同款（vc 换屏喂水验证过的路子），不动播放内核。
/// </summary>
public sealed class SharedWaterProxy : IAsyncDisposable
{
    /// <summary>缺号短候窗（毫秒，令 2「缺号等到了再补」；12-11 令「微卡顿：短候降窗」）：
    /// 跨源进水活跃时等本段入池的最长等待；超窗回源兜底，绝不因等水断粮。进水不活跃
    /// （跨源路死透）不候，直接回源。旧 1 秒口径废——直播边缘一次 1 秒阻塞直接吃掉库存，
    /// 收到 200 毫秒内。</summary>
    public const int AlignWaitMs = 200;
    /// <summary>跨源进水活跃窗（毫秒）：他池最近入库在此窗内才认定进水活跃、值得短候。</summary>
    public const int CrossFeedActiveMs = 10_000;
    /// <summary>主清单短缓存（毫秒，12-11 令「清单短缓存」）：内核每次直播刷新都等一个源往返，
    /// 缓存窗内复用上一份改写结果，砍掉大半回源。取 800 毫秒（直播刷新周期 2~6 秒的折半以下）。</summary>
    public const int ManifestCacheMs = 800;
    /// <summary>段序连续性容差（秒，老板 12-11 令「来源切换必须落在段边界上，±0.1 秒」）：
    /// 跨源命中段起点与上一喂水段终点差超此值=接缝不齐，判缺号回源，绝不硬凑。</summary>
    public const double SeamToleranceSec = 0.1;

    private string _manifestUrl;                                // 主清单地址（票后真实流地址；坏票轮换换新票后由会话层更新）
    private readonly IReadOnlyDictionary<string, string>? _headers;   // 装载请求头（UA/Referer 纪律同内核）
    private readonly SharedSegmentLibrary _library;
    private readonly SegmentFetcher _fetcher;
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<string, byte[]> _keyCache = new(StringComparer.Ordinal);   // 加密流密钥按需拉取缓存
    private readonly object _keyLock = new();
    private readonly object _variantLock = new();
    private List<string> _variantUrls = [];      // 变体清单按带宽升序（令 3：先低码率出画）
    private int _variantIndex;                   // 当前变体档（0=最低；RampUp 逐档升）
    private string? _currentResolution;          // 当前档画面参数账（清单 RESOLUTION，参数兼容闸）
    private string? _manifestCacheBody;          // 主清单短缓存（12-11 令）：窗内复用改写结果
    private long _manifestCacheAtMs;             // 缓存写入时刻（Environment.TickCount64 账）
    private long _lastMediaSequence = -1;        // 清单防回退账（12-11 令）：上次喂出的 MEDIA-SEQUENCE
    private double? _lastServedEndPdtSec;        // 段序连续性账（12-11 令）：上一喂水段终点绝对时刻（_seamLock 内读写）
    private readonly object _seamLock = new();   // 段序账锁（double? 非原子，锁内读写）
    private HttpListener? _listener;
    private bool _disposed;

    /// <summary>本代理地址（内核装载口）；未启动为 null。</summary>
    public string? ProxyUrl { get; private set; }

    /// <summary>当前变体档（诊断读数；0=最低码率）。</summary>
    public int VariantIndex => Volatile.Read(ref _variantIndex);

    /// <summary>码率爬升（双网抢水令 3「上屏后逐步爬升」）：变体档 +1 封顶最高档；不清缓冲——
    /// 新段从高档抓，旧窗照播，防水位归零引发弱灌误切。由会话层水位健康时定期调用。
    /// 升档沿清清单短缓存：下一拍清单请求立即按新档位改写（缓存不得跨档）。</summary>
    public void RampUp()
    {
        lock (_variantLock)
        {
            if (_variantIndex < _variantUrls.Count - 1) _variantIndex++;
        }
        Volatile.Write(ref _manifestCacheBody, null);
    }

    /// <summary>坏票轮换换新票（12-13 真机实锤 502 撞墙根因）：主装载改指本地代理后，内核报错
    /// 地址是代理地址，会话层换出的新票址必须回灌代理——代理继续拉旧票址＝换票换不出好票。
    /// 更新主清单地址并清清单短缓存（旧票改写结果不得跨票沿用），下一拍清单请求按新票址回源。</summary>
    public void UpdateManifestUrl(string manifestUrl)
    {
        _manifestUrl = manifestUrl;
        Volatile.Write(ref _manifestCacheBody, null);
        Volatile.Write(ref _manifestCacheAtMs, 0);
    }

    public SharedWaterProxy(string manifestUrl, IReadOnlyDictionary<string, string>? headers,
        SharedSegmentLibrary library, SegmentFetcher fetcher)
    {
        _manifestUrl = manifestUrl;
        _headers = headers;
        _library = library;
        _fetcher = fetcher;
    }

    /// <summary>启动本地反代；端口被占等异常上抛，调用方回退直连原址（叠加机制不挡起播）。</summary>
    public Task StartAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var port = GetFreePort();
        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        _listener.Start();
        ProxyUrl = $"http://127.0.0.1:{port}/shared.m3u8";
        _ = Task.Run(() => AcceptLoopAsync(_cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    private static int GetFreePort()
    {
        using var tmp = new TcpListener(IPAddress.Loopback, 0);
        tmp.Start();
        var port = ((IPEndPoint)tmp.LocalEndpoint).Port;
        tmp.Stop();
        return port;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        var listener = _listener;
        if (listener is null) return;
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
            catch (Exception) when (ct.IsCancellationRequested) { return; }
            catch (Exception) when (!ct.IsCancellationRequested) { continue; }
            _ = Task.Run(() => ServeAsync(ctx, ct), CancellationToken.None);
        }
    }

    private async Task ServeAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        try
        {
            var path = ctx.Request.Url?.AbsolutePath ?? "/";
            if (path.EndsWith("/shared.m3u8", StringComparison.Ordinal))
            {
                var manifest = await BuildRewrittenManifestAsync(ct).ConfigureAwait(false);
                if (manifest is null)
                {
                    await WriteResponseAsync(ctx, 502, "application/vnd.apple.mpegurl", [], ct).ConfigureAwait(false);
                    return;
                }
                await WriteResponseAsync(ctx, 200, "application/vnd.apple.mpegurl",
                    Encoding.UTF8.GetBytes(manifest), ct).ConfigureAwait(false);
                return;
            }
            if (path.Contains("/key/", StringComparison.Ordinal))
            {
                // 加密流密钥：按需拉取（清单改写指向本地，取到即缓存）
                var hex = Path.GetFileName(path);
                var originUrl = Encoding.UTF8.GetString(Convert.FromHexString(hex));
                byte[]? key;
                lock (_keyLock) _keyCache.TryGetValue(originUrl, out key);
                key ??= await _fetcher(new Uri(originUrl), _headers, ct)
                    .ConfigureAwait(false);
                lock (_keyLock) _keyCache[originUrl] = key;
                await WriteResponseAsync(ctx, 200, "application/octet-stream", key, ct).ConfigureAwait(false);
                return;
            }
            var segHex = Path.GetFileNameWithoutExtension(path);
            if (segHex.Length == 0 || segHex.Length % 2 != 0)
            {
                await WriteResponseAsync(ctx, 404, "application/octet-stream", [], ct).ConfigureAwait(false);
                return;
            }
            var segUrl = Encoding.UTF8.GetString(Convert.FromHexString(segHex));
            var payload = await ServeSegmentAsync(segUrl, ct).ConfigureAwait(false);
            if (payload is null)
            {
                await WriteResponseAsync(ctx, 404, "application/octet-stream", [], ct).ConfigureAwait(false);
                return;
            }
            await WriteResponseAsync(ctx, 200, "video/mp2t", payload, ct).ConfigureAwait(false);
        }
        catch { /* 单请求失败不断服务 */ }
        finally
        {
            try { ctx.Response.Close(); } catch { /* 已断开 */ }
        }
    }

    /// <summary>按序取水（定稿条 6＋双网抢水令 2＋12-11 无感知令）：本源池 URL 命中 → 本源池 PDT
    /// 精确对齐 → 跨源池 PDT 精确对齐（命中段 PTS/PCR 重写平移到主源时间基，参数兼容闸＋段序
    /// 连续性校验）→ 缺号短候（跨源进水活跃时等本段入池，等到了再补，绝不跳段）→ 按需原址拉
    /// （拉到顺手入库）。</summary>
    private async Task<byte[]?> ServeSegmentAsync(string segUrl, CancellationToken ct)
    {
        if (_library.TryTake(segUrl, out var hit)) { NoteServed(segUrl); return hit; }
        // 跨源对齐：主清单段记过 PDT 账才试（本源池先试——同源不同 CDN 地址；再跨源池）
        if (_library.TryGetPdt(segUrl, out var startSec, out var durMs))
        {
            var resolution = Volatile.Read(ref _currentResolution);
            if (_library.TryTakeByPdt(startSec, durMs, out var aligned, out _, out var alignedPdt, resolution))
                return await ServeAlignedAsync(aligned, segUrl, startSec, durMs, alignedPdt, ct).ConfigureAwait(false);
            if (TryTakeCrossSourcePdt(startSec, durMs, out var cross, out _, out var crossPdt, resolution))
                return await ServeAlignedAsync(cross, segUrl, startSec, durMs, crossPdt, ct).ConfigureAwait(false);
            // 缺号短候（令 2「缺号等到了再补，绝不跳段」）：跨源进水活跃才候——进水死透不白等
            if (CrossFeedActive() && await WaitForAlignedSegmentAsync(startSec, durMs, resolution, ct).ConfigureAwait(false))
            {
                if (_library.TryTakeByPdt(startSec, durMs, out var late, out _, out var latePdt, resolution))
                    return await ServeAlignedAsync(late, segUrl, startSec, durMs, latePdt, ct).ConfigureAwait(false);
                if (TryTakeCrossSourcePdt(startSec, durMs, out var lateCross, out _, out var lateCrossPdt, resolution))
                    return await ServeAlignedAsync(lateCross, segUrl, startSec, durMs, lateCrossPdt, ct).ConfigureAwait(false);
            }
        }
        var data = await _fetcher(new Uri(segUrl), _headers, ct).ConfigureAwait(false);
        _library.Deposit(segUrl, data, durMs, _library.TryGetPdt(segUrl, out var p, out var d) ? p : null,
            Volatile.Read(ref _currentResolution));   // 按需拉到的也入库：下拍备道/主画面互喂（参数账随段）
        NoteServed(segUrl);
        return data;
    }

    /// <summary>对齐命中喂水（12-11 无感知令）：命中段起点与上一喂水段终点差超接缝容差=来源切换
    /// 没落在段边界上，判缺号回源绝不硬凑；命中别源字节（URL 不同）先做 PTS/PCR 重写平移到主源
    /// 时间基（偏移=主源段 PDT−别源段 PDT），内核零感知。重写不确定=原样喂（不挡播放）。</summary>
    private async Task<byte[]> ServeAlignedAsync(byte[] data, string segUrl, double startSec, long durMs,
        double matchedPdtSec, CancellationToken ct)
    {
        double? lastEnd;
        lock (_seamLock) lastEnd = _lastServedEndPdtSec;
        if (lastEnd is { } end && Math.Abs(startSec - end) > SeamToleranceSec)
            return await FetchFallbackAsync(segUrl, ct).ConfigureAwait(false);   // 接缝不齐：回源，绝不硬凑
        byte[] payload = data;
        if (Math.Abs(matchedPdtSec - startSec) > 0.001)
        {
            // 别源时间基：PTS/PCR 统一平移（offset=主源段 PDT−别源段 PDT），时间轴与主源连续
            var rewritten = TsTimestampRewriter.Rewrite(data, startSec - matchedPdtSec);
            if (rewritten is not null) payload = rewritten;
        }
        NoteServed(segUrl);
        return payload;
    }

    /// <summary>接缝不齐/短候落空的回源兜底：拉到顺手入库（参数账随段），喂水账照记。</summary>
    private async Task<byte[]> FetchFallbackAsync(string segUrl, CancellationToken ct)
    {
        var data = await _fetcher(new Uri(segUrl), _headers, ct).ConfigureAwait(false);
        _library.Deposit(segUrl, data, _library.TryGetPdt(segUrl, out var p, out var d) ? d : 0,
            _library.TryGetPdt(segUrl, out var p2, out _) ? p2 : null,
            Volatile.Read(ref _currentResolution));
        NoteServed(segUrl);
        return data;
    }

    /// <summary>喂水段序账（12-11 令）：上一喂水段终点绝对时刻=段起点+时长（PDT 账有则用）。</summary>
    private void NoteServed(string segUrl)
    {
        if (_library.TryGetPdt(segUrl, out var p, out var d))
            lock (_seamLock) _lastServedEndPdtSec = p + d / 1000.0;
    }

    /// <summary>跨源池精确对齐取水（令 2/3：按源分池后跨池对齐——按源池＋全局辅助池都枚举，
    /// 本源池除外）。命中返回字节与来源 URL、命中段绝对时刻账（PTS 重写偏移用）。
    /// requestResolution=参数兼容闸（12-11 令）：非空时池内段分辨率必须一致才命中。</summary>
    private bool TryTakeCrossSourcePdt(double startSec, long durationMs, out byte[] data, out string? sourceUrl,
        out double matchedPdtSec, string? requestResolution)
    {
        data = [];
        sourceUrl = null;
        matchedPdtSec = 0;
        foreach (var pool in CrossPools())
        {
            if (pool.TryTakeByPdt(startSec, durationMs, out data, out sourceUrl, out matchedPdtSec, requestResolution))
                return true;
        }
        return false;
    }

    /// <summary>跨源池枚举：全部按源池（本源池除外）＋全局辅助池（蜂窝/WiFi 辅助路既有进水口）。</summary>
    private IEnumerable<SharedSegmentLibrary> CrossPools()
    {
        foreach (var pool in SharedSegmentLibrary.SourcePools)
            if (!ReferenceEquals(pool, _library)) yield return pool;
        yield return SharedSegmentLibrary.Shared;
    }

    /// <summary>跨源进水是否活跃：任一他池最近入库在活跃窗内（池内时钟同源口径；进水死透不短候，直接回源）。</summary>
    private bool CrossFeedActive()
    {
        foreach (var pool in CrossPools())
            if (pool.HasRecentDeposit(CrossFeedActiveMs)) return true;
        return false;
    }

    /// <summary>缺号短候（令 2；12-11 令短候降窗）：每 50ms 探一次本段是否已入池（本源池/跨源池），
    /// 最长 AlignWaitMs（200 毫秒）；等到返回 true（调用方重取），超窗返回 false 交回源兜底。</summary>
    private async Task<bool> WaitForAlignedSegmentAsync(double startSec, long durationMs,
        string? requestResolution, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + AlignWaitMs;
        while (Environment.TickCount64 < deadline)
        {
            await Task.Delay(50, ct).ConfigureAwait(false);
            if (_library.TryTakeByPdt(startSec, durationMs, out _, out _, out _, requestResolution)) return true;
            if (TryTakeCrossSourcePdt(startSec, durationMs, out _, out _, out _, requestResolution)) return true;
        }
        return false;
    }

    /// <summary>清单透传改写：非注释行（分片）与 KEY 行 URI 改指本地，其余标签原样保留
    /// （MEDIA-SEQUENCE/PROGRAM-DATE-TIME 等直播账不动）。主清单（多档变体，令 3）按当前档位
    /// （默认最低码率出画）抓变体清单再改写分片；解析不出分片/变体原样透传，
    /// 内核直连原址取分片——叠加机制不生效也不碍播放。</summary>
    private async Task<string?> BuildRewrittenManifestAsync(CancellationToken ct)
    {
        // 主清单短缓存（12-11 令）：窗内复用上一份改写结果，砍掉大半回源（内核刷新周期 2~6 秒）
        var cached = Volatile.Read(ref _manifestCacheBody);
        if (cached is not null && Environment.TickCount64 - Volatile.Read(ref _manifestCacheAtMs) < ManifestCacheMs)
            return cached;
        string body;
        try
        {
            var data = await _fetcher(new Uri(_manifestUrl), _headers, ct)
                .ConfigureAwait(false);
            body = Encoding.UTF8.GetString(data);
        }
        catch { return null; }
        if (body.Contains("#EXT-X-ENDLIST", StringComparison.Ordinal)) return body;   // 点播/回看：不改写直通
        var baseUri = new Uri(_manifestUrl);
        var segments = HlsParser.ParseSegments(body, baseUri);
        string? resolution = null;
        if (segments.Count == 0)
        {
            // 双网抢水令 3「换屏瞬间先低码率出画再爬升」：主清单（多档变体）→ 按当前档位
            // （默认 0=最低）抓变体清单，改写变体分片喂内核；RampUp 升档后新请求按高档走。
            var variants = HlsParser.ParseVariants(body, baseUri);
            if (variants.Count == 0) return body;   // 解析不出变体：透传，内核自取
            lock (_variantLock) _variantUrls = variants.Select(v => v.Url).ToList();
            var idx = Math.Clamp(VariantIndex, 0, variants.Count - 1);
            var variantUrl = variants[idx].Url;
            resolution = variants[idx].Resolution;   // 当前档分辨率账（参数兼容闸）
            string variantBody;
            try
            {
                var vdata = await _fetcher(new Uri(variantUrl), _headers, ct).ConfigureAwait(false);
                variantBody = Encoding.UTF8.GetString(vdata);
            }
            catch { return body; }   // 变体抓取失败：透传主清单，内核自取（不挡播放）
            baseUri = new Uri(variantUrl);
            segments = HlsParser.ParseSegments(variantBody, baseUri);
            if (segments.Count == 0) return variantBody;
            body = variantBody;
        }
        // 清单防回退（12-11 令）：新拉清单 MEDIA-SEQUENCE 倒退=CDN 滞后节点，沿用缓存旧清单，
        // 直播头绝不倒退（倒退=内核重取旧段重播=倒放）。无缓存账（首次/序号解析不出）放行。
        var seq = HlsParser.ParseMediaSequence(body);
        if (seq is { } s && Volatile.Read(ref _lastMediaSequence) is { } last && last >= 0 && s < last)
        {
            var cachedBody = Volatile.Read(ref _manifestCacheBody);
            if (cachedBody is not null) return cachedBody;
        }
        foreach (var seg in segments)
            _library.NotePdt(seg.OriginUrl, seg.PdtSec, seg.DurationMs);   // 主清单段 PDT 账（跨源对齐依据）
        Volatile.Write(ref _currentResolution, resolution);   // 当前档分辨率账（参数兼容闸）
        if (seq is { } ok) Volatile.Write(ref _lastMediaSequence, ok);
        var sb = new StringBuilder(body.Length + segments.Count * 24);
        foreach (var raw in body.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("#EXT-X-KEY", StringComparison.Ordinal))
            {
                sb.AppendLine(RewriteKeyLine(line, baseUri));
                continue;
            }
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
            {
                sb.AppendLine(line);
                continue;
            }
            var abs = new Uri(baseUri, line.Trim()).ToString();
            sb.AppendLine($"/seg/{Convert.ToHexString(Encoding.UTF8.GetBytes(abs))}");
        }
        var rewrittenBody = sb.ToString();
        Volatile.Write(ref _manifestCacheBody, rewrittenBody);   // 短缓存落账（防回退沿用也吃这份）
        Volatile.Write(ref _manifestCacheAtMs, Environment.TickCount64);
        return rewrittenBody;
    }

    private static string RewriteKeyLine(string line, Uri baseUri)
    {
        var m = System.Text.RegularExpressions.Regex.Match(line, "URI=\"(?<u>[^\"]+)\"");
        if (!m.Success) return line;
        var abs = new Uri(baseUri, m.Groups["u"].Value).ToString();
        return line.Replace(m.Groups["u"].Value,
            $"/key/{Convert.ToHexString(Encoding.UTF8.GetBytes(abs))}", StringComparison.Ordinal);
    }

    private static async Task WriteResponseAsync(HttpListenerContext ctx, int status, string contentType,
        byte[] body, CancellationToken ct)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = contentType;
        ctx.Response.ContentLength64 = body.Length;
        if (body.Length > 0)
            await ctx.Response.OutputStream.WriteAsync(body, ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _cts.CancelAsync().ConfigureAwait(false);
        try { _listener?.Stop(); } catch { /* 幂等无害 */ }
        _listener?.Close();
        _cts.Dispose();
    }
}
