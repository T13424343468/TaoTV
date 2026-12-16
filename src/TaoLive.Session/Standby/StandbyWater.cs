using System.Net;
using System.Net.Sockets;
using System.Text;
using TaoLive.Contracts;

namespace TaoLive.Session.Standby;

/// <summary>分片抓取口（测试注入）：GET 全文返回字节；失败抛异常。生产走 HTTP，测试注入假账。</summary>
public delegate Task<byte[]> SegmentFetcher(Uri url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct);

/// <summary>
/// 热备攒水器（三备铁律 3「热备只攒水不解码」）：纯网络活，维持直播窗口缓冲，不占解码器。
/// - HLS：清单轮询 + 分片下载环形缓冲 + 水位账 + 追直播头 + 死亡判定（连续 3 败）；
///   本地水服务（127.0.0.1 缓存反代 + 清单改写），换屏时内核直接装载 ProxyUrl，存水整包喂入（老板令「第一时间灌」）。
/// - 票种源（老板 12-12 终态令「双网跟源走」）：起跑先经本路取票口取票（令 5/7 各取各票），
///   取到的 HLS 清单与 HLS 同口径攒水参竞；取不到票判死交补位。
/// - 非 HLS 直连流：只探活无水（ProxyUrl=null，WaterMs 恒 0）。
/// - 水位旋钮对齐主路（铁律 7）：就绪线=主路起播水位，不另设独立线（废 vc160 刀③ 7 秒线）。
/// </summary>
public sealed class StandbyWater : IAsyncDisposable
{
    /// <summary>死亡判定：连续抓取失败达此数判死（方案档：连续 3 败）。</summary>
    public const int DeathStreakCap = 3;
    /// <summary>追直播头：缓冲尾落后直播头超过此分片数即弃旧账跳边（铁律 10）。</summary>
    public const int ChaseLagSegments = 6;
    /// <summary>喂水窗口出厂值（毫秒）：起播位置=直播头减窗口长，留安全余量不贴头（拍板 B）。</summary>
    public const long DefaultFeedWindowMs = 8_000;
    /// <summary>喂水窗口下限（毫秒）：低于此值贴头易反复缓冲，不再收窄。</summary>
    public const long MinFeedWindowMs = 4_000;
    /// <summary>喂水窗口上限（毫秒）：攒水 24MB 口径内安全值，超出部分起播对不齐。</summary>
    public const long MaxFeedWindowMs = 12_000;

    private readonly SourceInfo _source;
    private readonly SegmentFetcher _fetcher;
    private readonly TimeProvider _clock;
    private readonly StandbyWaterOptions _options;
    private readonly int _networkIndex;                 // 双网抢水令 6/7：本路网序（0=主网，1=第二网）
    private readonly SharedSegmentLibrary? _library;    // 双网抢水令 3：进水按源分池（ctor 定账，显式注入保持全局池）
    private string _manifestUrl;                        // 双网抢水令 5/7：清单地址（票种源取票后换址；默认源 URL）
    private Uri? _manifestBase;                         // 清单基准（票种源取票后与源 URL 异主机）：密钥行改写解析基准
    private readonly CancellationTokenSource _cts = new();
    private readonly object _lock = new();
    private readonly Queue<BufferedSegment> _buffer = new();
    private readonly Dictionary<string, byte[]> _segmentBytes = new(StringComparer.Ordinal);    // 环形缓冲字节账（按代理 id）
    private readonly Dictionary<string, string> _originByProxyId = new(StringComparer.Ordinal); // 代理 id → 原始分片地址
    private readonly HashSet<string> _seenOrigins = new(StringComparer.Ordinal); // 性能刀⑨：已入账原始地址（哈希查重，替代逐段线性扫字典；账随 _originByProxyId 同口径终身保留）
    private readonly Dictionary<string, byte[]> _keyCache = new(StringComparer.Ordinal);        // 加密流密钥按需拉取缓存
    private Task? _loop;
    private HttpListener? _listener;
    private int _port;
    private long _waterMs;
    private long _bufferedBytes;
    private int _proxySeq;
    private int _failStreak;
    private bool _ready;
    private bool _dead;
    private bool _disposed;
    private string? _lastKeyLine;                       // 最近清单里的加密头（喂水清单重建用，改写指向本地）
    private int _targetDurationSec;                     // 喂水清单 TARGETDURATION（见过的最大分片秒数）
    private int _variantIndex;                          // 当前变体档（令 3：0=最低码率；RampUp 逐档升，不清缓冲）
    private List<string> _variantUrls = [];             // 主清单变体按带宽升序（令 3）
    private string? _currentResolution;                 // 当前档画面参数账（清单 RESOLUTION，老板 12-11 令「参数兼容闸」）：入池段随账
    private long _currentBandwidth = -1;                // 当前档码率账（清单 BANDWIDTH，老板 12-14 令「共享水必须同一码率」）：入池段随账；-1=未入账
    private bool _depositChecked;                       // 共享水认证账：本路由是否已过源级认证闸（一源一验）
    private bool _depositBlocked;                       // 认证未过：该路由终身不 Deposit（只准自播）
    private readonly List<BufferedSegment> _window = new();  // 喂水滑动窗口（拍板 B）：暴露给内核的分片账
    private long _mediaSequence;                        // 喂水清单 MEDIA-SEQUENCE（窗口头淘汰递增）
    private long _feedWindowMs = DefaultFeedWindowMs;   // 喂水窗口毫秒（换屏前由会话层按旧播放深度对齐）
    private long _alignTargetPdtMs;                     // 对帧对准目标（历元毫秒，对帧精度批）：0=未设；窗口头裁剪基准

    /// <summary>窗口头段绝对时刻（历元毫秒；null=窗口空或头段无 PDT 账）。对帧寻位基准（对帧精度批）。</summary>
    public long? HeadPdtMs
    {
        get
        {
            lock (_lock)
            {
                if (_window.Count == 0 || _window[0].PdtSec is not { } pdt) return null;
                return (long)(pdt * 1000.0);
            }
        }
    }

    /// <summary>窗口总时长（毫秒）：对帧寻位越界钳制用。</summary>
    public long WindowDurationMs
    {
        get
        {
            lock (_lock)
            {
                long total = 0;
                foreach (var seg in _window) total += seg.DurationMs;
                return total;
            }
        }
    }

    /// <summary>热备源。</summary>
    public SourceInfo Source => _source;
    /// <summary>本路网序（双网抢水令 6/7）：0=主网，1=第二网——同源双网两路各挂各的网，重连各归各。</summary>
    public int NetworkIndex => _networkIndex;
    /// <summary>当前变体档（诊断读数；0=最低码率，令 3「备路一律最低码率」）。</summary>
    public int VariantIndex => Volatile.Read(ref _variantIndex);
    /// <summary>是否 HLS（有水）；false=直连流只探活。</summary>
    public bool IsWaterCarrier { get; }
    /// <summary>本地水服务地址（内核换屏装载口）；非 HLS 或未启动为 null。</summary>
    public string? ProxyUrl { get; private set; }
    /// <summary>当前水位（毫秒）：缓冲中已取到分片的时长和（真实已取未播口径）。</summary>
    public long WaterMs => Interlocked.Read(ref _waterMs);
    /// <summary>就绪：水位达到就绪线（对齐主路起播水位），可喂换屏。</summary>
    public bool IsReady => Volatile.Read(ref _ready);
    /// <summary>判死：连续抓取失败达上限。</summary>
    public bool IsDead => Volatile.Read(ref _dead);

    /// <summary>就绪沿（首次水位达就绪线）：竞速判据输入。</summary>
    public event EventHandler<StandbyWater>? Ready;
    /// <summary>死亡沿（连续 3 败）：补位输入。</summary>
    public event EventHandler<StandbyWater>? Died;

    /// <summary>主路忙闲探针（性能刀③「备路候而不跑」，2026-12-11 老板令全部落码）：true=主路在播且水位健康，
    /// 备路只轮清单不拉分片（省带宽省算力）；水位掉档/竞速期/无播放探针返回 false，备路升全量拉片。
    /// 会话层装配（挂资源闸播放健康口径）；null=无探针（旧口径全量拉，测试兜底）。</summary>
    public static Func<bool>? MainBusyHealthy;

    public StandbyWater(SourceInfo source, SegmentFetcher fetcher, TimeProvider? clock = null,
        StandbyWaterOptions? options = null, int networkIndex = 0)
    {
        _source = source;
        _fetcher = fetcher;
        _clock = clock ?? TimeProvider.System;
        _options = options ?? new StandbyWaterOptions();
        _networkIndex = networkIndex;
        // 双网抢水令 3「共享水池按源分池，8MB/池」：备路进水默认入本源池（ForSource(源 URL)，
        // 与主画面取水同键）；显式注入 Library 的辅助路（蜂窝/WiFi 辅助）保持全局池口径不变。
        _library = _options.Library ?? SharedSegmentLibrary.ForSource(_source.Url);
        _manifestUrl = _source.Url;
        // 票种源进池竞速（老板 12-12 终态令「双网跟源走，只要 是源就可以双网，取决于用户开关」）：
        // 票种源取票后落的是 HLS 清单，与 HLS 同为水路——取票即拉流攒水、就绪可判，
        // 不再「留池不参竞」（原口径是 12-12 单源票种台恒建池空转死的根因之一）。
        IsWaterCarrier = source.SourceType.Equals(SourceType.Hls, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(source.TicketKind)
                && !source.TicketKind.Equals("direct", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>启动攒水：HLS 起清单轮询循环与本地水服务；非 HLS 只探活一次（活着即就绪）。</summary>
    public async Task StartAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsWaterCarrier)
        {
            // 非 HLS 直连源探活口径不变：活着即就绪（票种源已并入水路，不走探活——
            // 云测 48278880284 实锤：票种 API 探活只证明 API 活着，拿它当就绪=原始地址直喂内核）。
            if (await ProbeAliveAsync(ct).ConfigureAwait(false)) MarkReady();
            else MarkDead("probe_failed");
            return;
        }
        StartProxy();
        // 票种源起跑先取本路票（双网抢水令 5/7「双网各自取票，每路一张票不共用」）：按本路网序
        // 经本路取票口取票，取不到票按取票失败判死（MarkDead("ticket_failed")），不拿 API 地址硬撞。
        if (IsTicketSource)
        {
            if (_options.RouteTicketResolver is null)
            {
                // 无取票口=取票失败口径（令 7）：快速判死交补位，不拿 API 地址当清单空转三败
                MarkDead("ticket_failed");
                return;
            }
            try
            {
                var resolved = await _options.RouteTicketResolver(_source, _networkIndex, _cts.Token)
                    .ConfigureAwait(false);
                if (string.IsNullOrEmpty(resolved)) { MarkDead("ticket_failed"); return; }
                _manifestUrl = resolved;
                _manifestBase = new Uri(resolved);
            }
            catch (OperationCanceledException) { return; }
            catch { MarkDead("ticket_failed"); return; }
        }
        _loop = Task.Run(() => RunLoopAsync(_cts.Token), CancellationToken.None);
    }

    /// <summary>票种源判据（TicketKind 非空且非 direct）：起跑先取票、断流先换票（令 5/7）。</summary>
    private bool IsTicketSource
        => !string.IsNullOrWhiteSpace(_source.TicketKind)
           && !_source.TicketKind.Equals("direct", StringComparison.OrdinalIgnoreCase);

    // ============ 攒水主循环 ============

    /// <summary>性能刀②「一眼死快判」：连接拒绝/DNS 解析失败/TLS 握手失败——重试同结果，一次判死。
    /// 慢/超时/中断类返回 false，保留三败口径。</summary>
    internal static bool IsFastFail(Exception ex)
    {
        for (var cur = (Exception?)ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is SocketException se)
            {
                return se.SocketErrorCode is SocketError.ConnectionRefused
                    or SocketError.HostNotFound
                    or SocketError.HostUnreachable
                    or SocketError.NetworkUnreachable
                    or SocketError.NetworkDown;
            }
            if (cur is System.Security.Authentication.AuthenticationException) return true;   // TLS 握手失败
        }
        return false;
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        // 备路全线降优先级（老板 2026-12-14 拍板）：备路线程压到低优先级，主路解码渲染永远先跑——
        // 就算 CPU 真忙，卡的也是备路，不是画面
        try { Thread.CurrentThread.Priority = ThreadPriority.BelowNormal; } catch { }
        // 攒水自适应轮询（老板 2026-12-06 04:4x 令「同意」）：有新片→马上拉下一轮（追头不停）；
        // 无新片→空转间隔 500ms 起步逐次翻倍、封顶 8 秒（性能刀④ 2026-12-11 令：追头封顶 2 秒→8 秒降频，
        // 防 CDN 风控，最坏每路每 8 秒 1 次清单请求）。封顶取 PollIntervalMs 与 8 秒的较小值：测试注入短窗照常生效。
        var idleCapMs = Math.Min(_options.PollIntervalMs, 8_000);
        var idleDelayMs = Math.Min(500, idleCapMs);
        while (!ct.IsCancellationRequested && !_dead)
        {
            var hasNew = false;
            try
            {
                hasNew = await PollManifestAsync(ct).ConfigureAwait(false);
                Interlocked.Exchange(ref _failStreak, 0);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 双网抢水令 5「票失效=第一时间换票」：票种源抓取失败先换本路票重试——换到新址
                // 清连击继续攒水；换不到/同址照旧计连击走三败判死（不无限换票空转）。
                if (IsTicketSource && await TryReissueTicketAsync().ConfigureAwait(false))
                {
                    Interlocked.Exchange(ref _failStreak, 0);
                    continue;
                }
                var streak = Interlocked.Increment(ref _failStreak);
                // 性能刀②「一眼死快判」（2026-12-11 令）：连接拒绝/DNS 解析失败/TLS 握手失败一次判死——
                // 这类错误重试也是同样结果，三败口径白等两轮（约 40 秒）。慢/超时类保留三败口径。
                if (streak >= DeathStreakCap || IsFastFail(ex))
                {
                    MarkDead(IsFastFail(ex) ? $"fast_fail:{ex.Message}" : ex.Message);
                    return;
                }
            }
            if (hasNew)
            {
                idleDelayMs = Math.Min(500, idleCapMs);   // 有新片：空转账归位，下一轮立即拉
                continue;
            }
            try { await Task.Delay(TimeSpan.FromMilliseconds(idleDelayMs), _clock, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            if (idleDelayMs < idleCapMs) idleDelayMs = Math.Min(idleCapMs, idleDelayMs * 2);   // 无新片：逐次翻倍封顶
        }
    }

    /// <summary>清单轮询：返回本轮是否有新分片入账（自适应轮询判据）。</summary>
    private async Task<bool> PollManifestAsync(CancellationToken ct)
    {
        var body = await FetchTextAsync(new Uri(_manifestUrl), ct).ConfigureAwait(false);
        if (body.Contains("#EXT-X-ENDLIST", StringComparison.Ordinal))
            throw new InvalidOperationException("standby manifest ended (not live)");
        // 非清单体判死（云测 48278880284 实锤补刀）：票种 API 地址当清单轮询只会拉回 JSON——
        // 永不就绪也永不死，白占池槽。清单必带 #EXTM3U（规范强约），缺即按抓取失败走三败判死补位。
        if (!body.Contains("#EXTM3U", StringComparison.Ordinal))
            throw new InvalidOperationException("standby manifest not m3u8 (ticket api url)");
        var baseUri = new Uri(_manifestUrl);
        // 双网抢水令 3「备路一律最低码率」：主清单（多级清单）→ 按当前档位（默认最低）跟进变体清单。
        // 性能刀⑧（2026-12-11 令）：解析一次复用——原口径先探后用各解析一遍（各做整单切串），白费一遍。
        var segments = HlsParser.ParseSegments(body, baseUri);
        if (segments.Count == 0)
        {
            (body, baseUri) = await FollowVariantAsync(body, baseUri, ct).ConfigureAwait(false);
            segments = HlsParser.ParseSegments(body, baseUri);
        }
        if (segments.Count == 0) return false;
        var hasNew = false;

        lock (_lock)
        {
            // 追直播头（铁律 10）：缓冲尾已滚出最新清单或落后过多→弃旧账跳边，保证随时有新鲜料
            var lastOrigin = _buffer.Count > 0 ? _buffer.Last().OriginUrl : null;
            var lastIdx = lastOrigin is null ? -1 : segments.FindIndex(s => s.OriginUrl == lastOrigin);
            if (_buffer.Count > 0 && (lastIdx < 0 || segments.Count - 1 - lastIdx > ChaseLagSegments))
                ResetBufferLocked();
            // 加密头记账（喂水清单重建用）：最近一次清单的 KEY 行原样存，喂水时改写指向本地。
            // 性能刀⑧：按行扫描不切串（原 body.Split('\n') 每拍整单分配字符串数组）。
            ReadOnlySpan<char> rest = body;
            while (!rest.IsEmpty)
            {
                int nl = rest.IndexOf('\n');
                ReadOnlySpan<char> line = nl >= 0 ? rest[..nl] : rest;
                rest = nl >= 0 ? rest[(nl + 1)..] : default;
                line = line.TrimEnd('\r');
                if (line.StartsWith("#EXT-X-KEY", StringComparison.Ordinal)) _lastKeyLine = line.ToString();
            }
            foreach (var seg in segments)
            {
                if (!_seenOrigins.Add(seg.OriginUrl)) continue;   // 已在账（性能刀⑨：哈希查重，原 ContainsValue 线性扫全字典）
                var proxyId = $"seg{Interlocked.Increment(ref _proxySeq)}";
                _originByProxyId[proxyId] = seg.OriginUrl;
                var buffered = new BufferedSegment(proxyId, seg.DurationMs, seg.OriginUrl, seg.PdtSec);
                _buffer.Enqueue(buffered);
                AppendWindowLocked(buffered);
                _library?.NotePdt(seg.OriginUrl, seg.PdtSec, seg.DurationMs);   // 跨源对齐账（定稿条 6；令 3 按源分池）
                hasNew = true;
            }
        }
        // 性能刀③「备路候而不跑」（2026-12-11 老板令全部落码）：主路在播且水位健康时只轮清单不拉分片
        // （清单照追、段账照记，主路掉档/竞速期探针放行即升全量拉片）——省带宽省算力，接缝口径不动。
        if (MainBusyHealthy?.Invoke() != true)
            await FillBufferAsync(ct).ConfigureAwait(false);
        UpdateWater();
        CheckReady();
        TrimToMaintain();   // 保水维持档（老板 12-06 令）：就绪判定后裁旧，水位维持起播线不追 24MB 全满
        return hasNew;
    }

    /// <summary>喂水窗口入账+裁剪（拍板 B）：窗口暴露给内核，超窗从头淘汰并递增 MEDIA-SEQUENCE，
    /// 起播位置恒=直播头减窗口长，对帧位置可控。</summary>
    private void AppendWindowLocked(BufferedSegment seg)
    {
        _window.Add(seg);
        var secs = (int)Math.Ceiling(seg.DurationMs / 1000.0);
        if (secs > _targetDurationSec) _targetDurationSec = secs;
        long total = 0;
        for (var i = 0; i < _window.Count; i++) total += _window[i].DurationMs;
        while (_window.Count > 1 && total - _window[0].DurationMs >= _feedWindowMs)
        {
            total -= _window[0].DurationMs;
            _window.RemoveAt(0);
            _mediaSequence++;
        }
    }

    /// <summary>按序抓分片入环形缓冲：字节顶到上限即停（有多少灌多少，全速不设慢速档——老板令 21:52）。
    /// 共享水认证闸（老板 2026-12-06 令）：首次入库前源级内容认证（三帧两票），验不过该路由终身
    /// 不入库只准自播；未装配钩子/取帧失败一律放行（不挡播放）。</summary>
    private async Task FillBufferAsync(CancellationToken ct)
    {
        List<BufferedSegment> pending;
        lock (_lock)
            pending = _buffer.Where(b => !_segmentBytes.ContainsKey(b.ProxyId)).ToList();
        foreach (var seg in pending)
        {
            long buffered;
            lock (_lock) buffered = _bufferedBytes;
            if (buffered >= _options.MaxBufferBytes) break;
            ct.ThrowIfCancellationRequested();
            var data = await _fetcher(new Uri(seg.OriginUrl), StandbyWater.ParseHeaders(_source.Headers), ct)
                .ConfigureAwait(false);
            if (_library is not null && !_depositBlocked && !_depositChecked)
            {
                // 入库认证对齐口径（2026-12-16 同口径修，换屏终检 2026-12-09 同款）：原口径拿源清单
                // 流头帧（落后在屏几十秒）比在屏帧，直播内容常变，三帧两票系统性误杀——改从本地水
                // 代理按对准偏移取帧（偏移=窗口长−在屏播放深度，窗口头≈直播头）。在屏无画（起播
                // 竞速期首片先到）本轮不消费一验，延到有画的首个分片再验；认证是闸不是墙，口径不变。
                var stockMs = _options.PlaybackStockMs?.Invoke() ?? 0;
                var checkOffsetMs = Math.Max(0, WindowDurationMs - stockMs);
                var (allowed, evaluated) = await ContentCertify.ShouldDepositAsync(
                    ProxyUrl ?? _source.Url, checkOffsetMs * 1000).ConfigureAwait(false);
                if (evaluated)
                {
                    _depositChecked = true;   // 一源一验：认证一次管一个源生命周期，不逐段验
                    _depositBlocked = !allowed;
                    if (_depositBlocked)
                        SessionTrace.EmitThrottled("共享水认证|" + _source.Url, $"[共享水] 源级认证未过，该路由只准自播不入共享库：{_source.Url}"); // 八刀之八：同因 10 秒限频+详级
                }
            }
            if (_library is not null && !_depositBlocked)
            {
                var bw = Interlocked.Read(ref _currentBandwidth);
                _library.Deposit(seg.OriginUrl, data, seg.DurationMs, seg.PdtSec, Volatile.Read(ref _currentResolution), bw < 0 ? null : bw);   // 共享段库（定稿条 6；令 3 按源分池；12-11 令参数账随段；12-14 令码率账随段）：备道进水喂主画面
            }
            lock (_lock)
            {
                if (!_segmentBytes.TryAdd(seg.ProxyId, data)) continue;
                _bufferedBytes += data.Length;
                EvictOldestLocked();
            }
        }
    }

    /// <summary>保水维持档裁旧（老板 2026-12-06 04:3x 令「保水按水位」）：WaterMaintainMs&gt;0 时启用——
    /// 抓新照常贴头，抓后从缓冲头逐出已抓旧段（字节回账）直至已抓水位 ≤ 维持线；未抓旧段一并逐账
    /// 防无限积压（_originByProxyId 保留，内核按需拉取兜底）。就绪判定在先（CheckReady），裁旧不撤就绪账。</summary>
    private void TrimToMaintain()
    {
        if (_options.WaterMaintainMs <= 0) return;
        lock (_lock)
        {
            while (_buffer.Count > 1)
            {
                long water = 0;
                foreach (var b in _buffer)
                    if (_segmentBytes.ContainsKey(b.ProxyId)) water += b.DurationMs;
                if (water <= _options.WaterMaintainMs) break;
                var head = _buffer.Peek();
                if (_segmentBytes.TryGetValue(head.ProxyId, out var data))
                {
                    _bufferedBytes -= data.Length;
                    _segmentBytes.Remove(head.ProxyId);
                }
                _buffer.Dequeue();   // _originByProxyId 保留：按需拉取兜底
            }
        }
    }

    /// <summary>环形缓冲淘汰：字节超限从最旧开始逐出（逐出段内核要时走按需拉取兜底）。</summary>
    private void EvictOldestLocked()
    {
        while (_bufferedBytes > _options.MaxBufferBytes && _buffer.Count > 0)
        {
            var oldest = _buffer.Peek();
            if (!_segmentBytes.ContainsKey(oldest.ProxyId)) { _buffer.Dequeue(); continue; }
            _bufferedBytes -= _segmentBytes[oldest.ProxyId].Length;
            _segmentBytes.Remove(oldest.ProxyId);
            _buffer.Dequeue();
        }
    }

    private void UpdateWater()
    {
        lock (_lock)
        {
            var water = _buffer.Where(b => _segmentBytes.ContainsKey(b.ProxyId)).Sum(b => b.DurationMs);
            Interlocked.Exchange(ref _waterMs, water);
        }
    }

    private void CheckReady()
    {
        if (Volatile.Read(ref _ready)) return;
        if (WaterMs >= _options.ReadyWaterMs) MarkReady();
    }

    private void MarkReady()
    {
        Volatile.Write(ref _ready, true);
        try { Ready?.Invoke(this, this); } catch { /* 通知失败不拖垮攒水 */ }
    }

    private void MarkDead(string reason)
    {
        Volatile.Write(ref _dead, true);
        try { Died?.Invoke(this, this); } catch { /* 通知失败不拖垮攒水 */ }
    }

    private void ResetBufferLocked()
    {
        _buffer.Clear();
        _segmentBytes.Clear();
        _bufferedBytes = 0;
        _window.Clear();            // 喂水窗口随缓冲清账（MEDIA-SEQUENCE 保持单调，防回退）
        Interlocked.Exchange(ref _waterMs, 0);
        Volatile.Write(ref _ready, false);
    }

    // ============ 本地水服务（127.0.0.1 缓存反代 + 清单改写） ============

    private void StartProxy()
    {
        _port = _options.ProxyPort ?? GetFreePort();
        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
        _listener.Start();
        ProxyUrl = $"http://127.0.0.1:{_port}/standby.m3u8";
        _ = Task.Run(() => AcceptLoopAsync(_cts.Token), CancellationToken.None);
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
        // 备路降优先级（老板 2026-12-14 拍板）：本地水服务同压低，主路解码渲染永远先跑
        try { Thread.CurrentThread.Priority = ThreadPriority.BelowNormal; } catch { }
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
            if (path.EndsWith("/standby.m3u8", StringComparison.Ordinal))
            {
                var manifest = BuildRewrittenManifest();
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
                lock (_lock) _keyCache.TryGetValue(originUrl, out key);
                key ??= await _fetcher(new Uri(originUrl), StandbyWater.ParseHeaders(_source.Headers), ct)
                    .ConfigureAwait(false);
                lock (_lock) _keyCache[originUrl] = key;
                await WriteResponseAsync(ctx, 200, "application/octet-stream", key, ct).ConfigureAwait(false);
                return;
            }
            var segId = Path.GetFileNameWithoutExtension(path);
            byte[]? payload;
            lock (_lock) _segmentBytes.TryGetValue(segId, out payload);
            payload ??= await FetchOnDemandAsync(segId, ct).ConfigureAwait(false);   // 被逐出/未及抓取：按需拉取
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

    /// <summary>清单改写（拍板 B 滑动窗口）：按喂水窗口账重建清单——MEDIA-SEQUENCE 递进、
    /// 分片与密钥 URI 全部指向本地代理，起播位置=窗口头（直播头减窗口长），对帧位置可控。
    /// 旧实现原样改写最近一次清单，起播位置播放器自决、攒水大半不可见，已废。</summary>
    private string BuildRewrittenManifest()
    {
        var sb = new StringBuilder();
        List<BufferedSegment> window;
        long sequence;
        int targetSec;
        string? keyLine;
        lock (_lock)
        {
            window = new List<BufferedSegment>(_window);
            sequence = _mediaSequence;
            targetSec = _targetDurationSec > 0 ? _targetDurationSec : 10;
            keyLine = _lastKeyLine;
        }
        sb.AppendLine("#EXTM3U");
        sb.AppendLine("#EXT-X-VERSION:3");
        sb.AppendLine($"#EXT-X-TARGETDURATION:{targetSec}");
        sb.AppendLine($"#EXT-X-MEDIA-SEQUENCE:{sequence}");
        if (keyLine is not null) sb.AppendLine(RewriteKeyLine(keyLine, _manifestBase ?? new Uri(_source.Url)));
        foreach (var seg in window)
        {
            sb.AppendLine($"#EXTINF:{seg.DurationMs / 1000.0:0.000},");
            sb.AppendLine($"{_options.ProxyBase}{seg.ProxyId}");
        }
        return sb.ToString();
    }

    private string RewriteKeyLine(string line, Uri baseUri)
    {
        var m = System.Text.RegularExpressions.Regex.Match(line, "URI=\"(?<u>[^\"]+)\"");
        if (!m.Success) return line;
        var abs = new Uri(baseUri, m.Groups["u"].Value).ToString();
        var hex = Convert.ToHexString(Encoding.UTF8.GetBytes(abs));
        return line.Replace(m.Groups["u"].Value, $"{_options.ProxyBase}key/{hex}", StringComparison.Ordinal);
    }

    private async Task<byte[]?> FetchOnDemandAsync(string segId, CancellationToken ct)
    {
        string? origin;
        lock (_lock) _originByProxyId.TryGetValue(segId, out origin);
        if (origin is null) return null;
        var data = await _fetcher(new Uri(origin), StandbyWater.ParseHeaders(_source.Headers), ct).ConfigureAwait(false);
        lock (_lock)
        {
            _segmentBytes[segId] = data;
            _bufferedBytes += data.Length;
            EvictOldestLocked();
        }
        return data;
    }

    private async Task WriteResponseAsync(HttpListenerContext ctx, int status, string contentType,
        byte[] body, CancellationToken ct)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = contentType;
        ctx.Response.ContentLength64 = body.Length;
        if (body.Length > 0)
            await ctx.Response.OutputStream.WriteAsync(body, ct).ConfigureAwait(false);
    }

    // ============ 探活（非 HLS 直连流：只探活无水） ============

    private async Task<bool> ProbeAliveAsync(CancellationToken ct)
    {
        try
        {
            var data = await _fetcher(new Uri(_source.Url), StandbyWater.ParseHeaders(_source.Headers), ct)
                .ConfigureAwait(false);
            return data.Length > 0;
        }
        catch { return false; }
    }

    // ============ 工具 ============

    /// <summary>主清单跟进变体（双网抢水令 3「备路一律最低码率」）：变体按带宽升序，按当前档位
    /// （默认 0=最低）抓变体清单体；返回体与变体 baseUri（分片相对地址解析基准）。
    /// 解析不出变体=媒体清单（直播空窗断水）：照原体返回，零分片走「无新片」口径，不计连击。</summary>
    private async Task<(string Body, Uri BaseUri)> FollowVariantAsync(string masterBody, Uri baseUri, CancellationToken ct)
    {
        var variants = HlsParser.ParseVariants(masterBody, baseUri);
        if (variants.Count == 0)
            return (masterBody, baseUri);   // 媒体清单空窗：不硬凑变体也不判死（假断水走零帧守卫分诊）
        lock (_lock) _variantUrls = variants.Select(v => v.Url).ToList();
        var idx = Math.Clamp(Volatile.Read(ref _variantIndex), 0, variants.Count - 1);
        var variantUrl = variants[idx].Url;
        Volatile.Write(ref _currentResolution, variants[idx].Resolution);   // 当前档分辨率账（参数兼容闸）
        Interlocked.Exchange(ref _currentBandwidth, variants[idx].Bandwidth);     // 当前档码率账（同码率闸，老板 12-14 令）
        var body = await FetchTextAsync(new Uri(variantUrl), ct).ConfigureAwait(false);
        return (body, new Uri(variantUrl));
    }

    /// <summary>码率爬升（双网抢水令 3「上屏后逐步爬升」）：变体档 +1 封顶最高档；不清缓冲——
    /// 新段从高档抓，旧窗照播，防水位归零引发弱灌误切。</summary>
    public void RampUp()
    {
        lock (_lock)
        {
            if (_variantIndex < _variantUrls.Count - 1) _variantIndex++;
        }
    }

    /// <summary>换票重试（双网抢水令 5「票失效=第一时间换票」）：经本路取票口重取票；换到新址
    /// 返回 true（调用方清连击继续），换不到/同址返回 false（照旧计连击，不无限换票空转）。</summary>
    private async Task<bool> TryReissueTicketAsync()
    {
        var resolver = _options.RouteTicketResolver;
        if (resolver is null) return false;
        try
        {
            var resolved = await resolver(_source, _networkIndex, CancellationToken.None).ConfigureAwait(false);
            if (string.IsNullOrEmpty(resolved)) return false;
            if (string.Equals(resolved, _manifestUrl, StringComparison.Ordinal)) return false;   // 同址：照旧计连击
            _manifestUrl = resolved;
            _manifestBase = new Uri(resolved);
            return true;
        }
        catch { return false; }
    }

    private async Task<string> FetchTextAsync(Uri url, CancellationToken ct)
    {
        var data = await _fetcher(url, StandbyWater.ParseHeaders(_source.Headers), ct).ConfigureAwait(false);
        return Encoding.UTF8.GetString(data);
    }

    internal static IReadOnlyDictionary<string, string>? ParseHeaders(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            var parsed = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(raw);
            return parsed is null ? null : new Dictionary<string, string>(parsed);
        }
        catch { return null; }
    }

    /// <summary>换屏喂水口：交出本地水服务地址（内核装载即得窗口内全部存水）；非 HLS 或未就绪返回 null。</summary>
    public string? TakeFeedUrl() => IsReady ? ProxyUrl : null;

    /// <summary>喂水窗口对齐（拍板 B）：换屏前由会话层按旧播放深度设定，新会话起播位置≈旧播放位置，
    /// 消除内容跳变。夹在上下限之间，防贴头反复缓冲或超出攒水账。
    /// 审查黄项修（2026-12-03 码审）：写侧进锁与读侧同口径，根除 32 位端 long 撕裂。</summary>
    public void SetFeedWindowMs(long windowMs)
    {
        lock (_lock)
        {
            _feedWindowMs = Math.Clamp(windowMs, MinFeedWindowMs, MaxFeedWindowMs);
        }
    }

    /// <summary>对帧对准（对帧精度批，老板 2026-12-04 令「进来对准，秒内」）：窗口头裁到目标时刻所在段，
    /// 起播位置≈旧播放位置；头段无 PDT 账不动（尽力对齐，绝不硬凑）。目标早于窗口头（旧位置已滚出
    /// 攒水账）不裁不追，交内核寻位沿窗口头钳制。</summary>
    public void AlignToPdtMs(long targetPdtMs)
    {
        if (targetPdtMs <= 0) return;
        lock (_lock)
        {
            _alignTargetPdtMs = targetPdtMs;
            TrimWindowHeadLocked();
        }
    }

    /// <summary>窗口头裁剪（锁内）：头段完整落在目标时刻之前才裁（保留与目标重叠的段作头），
    /// MEDIA-SEQUENCE 同步递增防清单回退。</summary>
    private void TrimWindowHeadLocked()
    {
        if (_alignTargetPdtMs <= 0) return;
        var targetSec = _alignTargetPdtMs / 1000.0;
        while (_window.Count > 1)
        {
            var head = _window[0];
            if (head.PdtSec is not { } pdt) break;   // 头段无 PDT 账：停裁（绝不硬凑）
            if (pdt + head.DurationMs / 1000.0 > targetSec) break;   // 头段与目标重叠：保留作头
            _window.RemoveAt(0);
            _mediaSequence++;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _cts.CancelAsync().ConfigureAwait(false);
        try { if (_loop is not null) await _loop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch { /* 收尾超时不阻断弃装 */ }
        try { _listener?.Stop(); } catch { /* 幂等无害 */ }
        _listener?.Close();
        _cts.Dispose();
    }

    private sealed record BufferedSegment(string ProxyId, long DurationMs, string OriginUrl, double? PdtSec = null);
}

/// <summary>攒水器旋钮（对齐主路水位旋钮，铁律 7；端壳下发覆盖由会话层换算后传入）。</summary>
public sealed class StandbyWaterOptions
{
    /// <summary>清单轮询间隔（毫秒）。</summary>
    public int PollIntervalMs { get; init; } = 2_000;
    /// <summary>就绪水位线（毫秒）：对齐主路起播水位（出厂 1200）。</summary>
    public long ReadyWaterMs { get; init; } = 1_200;
    /// <summary>环形缓冲字节上限（热备稳态增量每秒不足 1MB，方案档七；24MB≈两路热备 30 秒窗口）。</summary>
    public long MaxBufferBytes { get; init; } = 24 * 1024 * 1024;
    /// <summary>本地水服务端口（null=系统分配）。</summary>
    public int? ProxyPort { get; init; }
    /// <summary>代理分片/密钥路径前缀。</summary>
    public string ProxyBase { get; init; } = "/standby/";
    /// <summary>竞速超时（方案档五.2，出厂 15 秒；测试注入短窗）。</summary>
    public TimeSpan RaceTimeout { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>状态循环拍间隔（毫秒，老板 2026-12-11 令「状态＋循环判定」；出厂 500）。</summary>
    public int StateLoopTickMs { get; init; } = 500;
    /// <summary>出画后无帧自愈线（毫秒，老板 2026-12-11 令「白屏停滞判据 10s→4s」；出厂 4 秒）：出画后无帧超此线帧停自愈。
    /// 装载期帧账零增长判假活的观察窗同吃此线（老板 12-11 令「首帧定胜负」，会话层同口径）。</summary>
    public long DrawnNoFrameHealMs { get; init; } = 4_000;
    /// <summary>共享段库（多源叠加加速定稿条 6）：备道拉到的段入库喂主画面；null=不入库（旧口径）。
    /// 可写：会话层建池时按频道注入（共享段库实例由库注册表按频道发放）。</summary>
    public SharedSegmentLibrary? Library { get; set; }
    /// <summary>保水维持线（毫秒，老板 2026-12-06 令「保水按水位」）：&gt;0 启用维持档——设备开启期间
    /// 水位不低于此线（=起播水位线），低于即续拉、贴头不裁旧追新，不追 24MB 全满；0=关（旧口径）。</summary>
    public long WaterMaintainMs { get; set; }
    /// <summary>保水维持档总开关（端壳按网络类型置位：手机非计量网开、电视网线/WiFi 恒开；
    /// 蜂窝计量网不适用省流量口径不变）。会话层建池时据此把 WaterMaintainMs 置为起播水位线。</summary>
    public static bool MaintainDefaultStandby { get; set; }
    /// <summary>本路取票口（双网抢水令 7「双网各自取票，每路一张票不共用，防盗链绑 IP」）：
    /// 票种源起跑/断流换票经此按网取票；int=网序（0=主网，1=第二网）。null=不取票（旧口径）。</summary>
    public Func<SourceInfo, int, CancellationToken, Task<string?>>? RouteTicketResolver { get; set; }
    /// <summary>第二网抓取器工厂（双网抢水令 6「双网各自独立重连」）：net1 路经此拿第二网绑定
    /// 抓取器（同源同网各连各的）；null=无第二网（旧口径）。</summary>
    public Func<SourceInfo, SegmentFetcher>? SecondNetFetcherFactory { get; set; }
    /// <summary>第二网放行闸（双网抢水令 11/12）：参数=主路水位毫秒（起播期无读数为 null）；
    /// false=收第二网路。蜂窝两层闸（总闸＋7 秒闸）与电视常驻口径都由端壳在此收口。</summary>
    public Func<long?, bool>? SecondNetAllowed { get; set; }
    /// <summary>第二网取票口（双网抢水令 7 防盗链绑 IP）：net1 票种源经此取本网卡票；
    /// null=net1 票种源不起路（票不共用主网卡票）。</summary>
    public Func<SourceInfo, int, CancellationToken, Task<string?>>? SecondNetTicketResolver { get; set; }
    /// <summary>在屏播放深度读数（毫秒，会话注入）：入库认证对准偏移推算用（取帧偏移=窗口长−播放深度，
    /// 与换屏终检同口径）；null=按 0 深度取窗口头（尽力对齐）。</summary>
    public Func<long>? PlaybackStockMs { get; set; }
}

/// <summary>HLS 媒体清单极简解析（媒体清单口径，主清单另择路）。</summary>
public static class HlsParser
{
    public sealed record HlsSegment(long DurationMs, string OriginUrl, double? PdtSec = null);

    public static List<HlsSegment> ParseSegments(string body, Uri baseUri)
    {
        var result = new List<HlsSegment>();
        double pendingDuration = 0;
        double? pendingPdt = null;   // PROGRAM-DATE-TIME 账（多源叠加加速：跨源按绝对时刻对齐）
        foreach (var raw in body.Split('\n'))
        {
            var line = raw.TrimEnd('\r').Trim();
            if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                var v = line["#EXTINF:".Length..].Split(',')[0];
                double.TryParse(v, System.Globalization.CultureInfo.InvariantCulture, out pendingDuration);
                continue;
            }
            if (line.StartsWith("#EXT-X-PROGRAM-DATE-TIME:", StringComparison.Ordinal))
            {
                var v = line["#EXT-X-PROGRAM-DATE-TIME:".Length..].Trim();
                if (DateTimeOffset.TryParse(v, System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal, out var pdt))
                    pendingPdt = pdt.ToUnixTimeMilliseconds() / 1000.0;
                continue;
            }
            if (line.StartsWith("#EXT-X-KEY", StringComparison.Ordinal)) continue;
            if (line.StartsWith("#", StringComparison.Ordinal) || line.Length == 0) continue;
            if (pendingDuration > 0)
            {
                result.Add(new HlsSegment((long)(pendingDuration * 1000), new Uri(baseUri, line).ToString(), pendingPdt));
                pendingDuration = 0;
                pendingPdt = null;   // PDT 只修饰紧跟的一段（HLS 规范口径）
            }
        }
        return result;
    }

    /// <summary>主清单变体行（双网抢水令 3 码率口径）。</summary>
    public sealed record HlsVariant(long Bandwidth, string Url, string? Resolution = null);

    /// <summary>主清单变体解析（双网抢水令 3「备路一律最低码率」）：#EXT-X-STREAM-INF 的
    /// BANDWIDTH 升序排列（同带宽按出现序稳定）；RESOLUTION=WxH 一并记（老板 12-11 令
    /// 「参数兼容闸」：跨源命中仅同档分辨率兼容直喂）。主清单里非注释行即变体 URI。
    /// 无变体返回空表。</summary>
    public static List<HlsVariant> ParseVariants(string body, Uri baseUri)
    {
        var result = new List<HlsVariant>();
        long pendingBandwidth = 0;
        string? pendingResolution = null;
        foreach (var raw in body.Split('\n'))
        {
            var line = raw.TrimEnd('\r').Trim();
            if (line.StartsWith("#EXT-X-STREAM-INF", StringComparison.Ordinal))
            {
                var m = System.Text.RegularExpressions.Regex.Match(line, "BANDWIDTH=(?<b>\\d+)");
                long.TryParse(m.Success ? m.Groups["b"].Value : "0",
                    System.Globalization.CultureInfo.InvariantCulture, out pendingBandwidth);
                var r = System.Text.RegularExpressions.Regex.Match(line, "RESOLUTION=(?<r>\\d+x\\d+)");
                pendingResolution = r.Success ? r.Groups["r"].Value : null;
                continue;
            }
            if (line.StartsWith("#", StringComparison.Ordinal) || line.Length == 0) continue;
            result.Add(new HlsVariant(pendingBandwidth, new Uri(baseUri, line).ToString(), pendingResolution));
            pendingBandwidth = 0;
            pendingResolution = null;
        }
        return result.OrderBy(v => v.Bandwidth).ToList();
    }

    /// <summary>清单 MEDIA-SEQUENCE 账（老板 12-11 令「清单防回退」）：代理记上次序号，
    /// 新拉清单序号倒退=CDN 滞后节点，沿用旧清单不喂旧段。解析不出返回 null。</summary>
    public static long? ParseMediaSequence(string body)
    {
        foreach (var raw in body.Split('\n'))
        {
            var line = raw.TrimEnd('\r').Trim();
            if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal))
            {
                var v = line["#EXT-X-MEDIA-SEQUENCE:".Length..].Trim();
                return long.TryParse(v, System.Globalization.CultureInfo.InvariantCulture, out var seq) ? seq : null;
            }
        }
        return null;
    }
}
