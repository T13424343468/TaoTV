using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace TaoLive2.Shell.Rec;

/// <summary>源不可用（一帧未录的源级失败，Run#48748056915 实锤第三方死源清单 200 分片全 404）：
/// 调度器捕获后换下一源重试；已录到分片的中途失败不抛此型（已录部分保留口径不变）。
/// 全源试尽不放弃——调度器外层循环回头再试（老板 2026-12-11 令「断流不限制次数」）。</summary>
public sealed class SourceUnavailableException : IOException
{
    public SourceUnavailableException(string message) : base(message) { }
}

/// <summary>
/// HLS 录制会话（PRD 4.2/4.4：先连后录、直落不转码、事后裁剪）。
/// 纯拉流写盘不经解码：清单轮询 → 新分片逐片落盘（TS 原样）→ 停录后按 EPG [st, et]
/// 裁剪分片区间重写本地 m3u8（PDT 对齐优先，无 PDT 按分片落盘时刻推算）。
/// 裁剪是无损操作：原始分片全保留，产物=裁剪后清单（PRD 4.4 裁剪失败不删原始录制）。
/// </summary>
public sealed class HlsRecorder
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = true,
        ConnectTimeout = TimeSpan.FromSeconds(20),
    })
    {
        Timeout = TimeSpan.FromSeconds(20),
    };

    private const string FallbackUserAgent =
        "Mozilla/5.0 (Linux; Android 12) AppleWebKit/537.36 Chrome/124.0.0.0 Mobile Safari/537.36";

    /// <summary>单分片账：序号、文件名、PDT 绝对时刻（可空）、落盘墙钟、文件名毫秒纪元（可空）。</summary>
    private sealed record Seg(long Seq, string File, double DurSec, DateTime? Pdt, DateTime Wall, DateTime? FileEpoch);

    private IReadOnlyDictionary<string, string>? _headers;   // 中途换源可重锚（Run#49486260860 实锤：换源后新源头请求头随新冠军走）
    private string? _pinnedHost;   // 录制锁域（Run#49223586240 实锤：同一冠军票址竞速验证可达、起录 7 秒起连续 403——域名池每请求轮取换域，签名票疑绑域；录制会话锁冠军域名不轮取）
    private string? _pinnedUa;     // 录制锁 UA（同实锤：UA 每请求轮换疑触指纹风控；录制会话单一 UA 不轮换）
    private string? _sessionUa;    // 冠军探活 UA 继承账（Run#49522339354 实锤：探活 UA 与会话 UA 不同，
                                   // ysp 签名票绑 UA——探活 200、会话清单永远 403 整档 0 片；
                                   // 会话继承竞速冠军探活 UA，不再另挑，锚定与换票全程沿用）
    private Func<Task<string>>? _refresh;   // 当前源的同源重取票口（中途换源随新冠军重绑，防旧源票口把会话拉回死源）
    private readonly string _albumHandle;      // 合集目录句柄
    private readonly RecStorage _storage;
    private readonly Action<string> _trace;
    private bool _urlDiagDone;   // 取流诊断一次性开关（分片全 404 取证用）

    /// <param name="racerUa">竞速冠军探活所用 UA（Run#49522339354 实锤 UA 继承根因：探活与
    /// 会话 UA 不同则签名票会话侧永远 403；null=源头自带 UA 或历史调用方口径）。</param>
    public HlsRecorder(RecStorage storage, string albumHandle, IReadOnlyDictionary<string, string>? headers, Action<string> trace, string? racerUa = null)
    {
        _storage = storage;
        _albumHandle = albumHandle;
        _headers = headers;
        _trace = trace;
        _sessionUa = racerUa;
    }

    /// <summary>源锚定（起录与中途换源共用）：锁域/锁 UA 按冠军票址与源头请求头重算并落对账日志
    /// （Run#49223586240 实锤锁域；Run#49313726262 实锤池外冠军 UA 与探针同口径；
    /// Run#49522339354 实锤 UA 继承——冠军探活 UA 优先于另挑，签名票会话侧不再换指纹）。</summary>
    private void AnchorSource(string playlistUrl, IReadOnlyDictionary<string, string>? headers, string? racerUa = null)
    {
        _headers = headers;
        if (racerUa is not null) _sessionUa = racerUa;
        Uri? champUri = null;
        var champInPool = Uri.TryCreate(playlistUrl, UriKind.Absolute, out var champUriParsed)
            && (champUri = champUriParsed) is not null
            && Array.IndexOf(global::TaoLive.Catalog.CdnHostPool.Hosts, champUri.Host) >= 0;
        _pinnedHost = champInPool && champUri is not null ? champUri.Host : null;
        _pinnedUa = _headers is not null && _headers.ContainsKey("User-Agent") ? null
            : _sessionUa ?? (champInPool ? global::TaoLive.Catalog.CdnHostPool.RandomUa() : FallbackUserAgent);
        _trace($"[录制] 对账锚定：冠军票址={playlistUrl}｜锁域={_pinnedHost ?? "池外原样"}｜锁UA={(_pinnedUa is null ? "源头自带" : _sessionUa is not null ? "冠军探活继承" : "会话单一")}");
    }

    /// <summary>
    /// 录制主流程：连流（重试 3 次换源交调用方）→ 循环抓新分片落盘 → 到点停录 → 裁剪出产物。
    /// 返回（产物句柄, 实际码率 bps, 已录秒数）；取消/异常上抛交调度器记账。
    /// refreshMediaUrl：同源重取票口（Run#49328000895 实锤：ysp 票 svrtime 签名约 5 分钟过期，
    /// 冠军锁源后死磕同一票址 403 重试 682 次到节目窗收口，50 分钟节目只录 342 秒——
    /// 清单连续拉不到即同源重取新票换地址续录，换票不换源，留片单源铁律不变）。
    /// reraceAsync：中途重竞速口（Run#49486260860 实锤：中转源录 13.5 分钟后分片死，原口径
    /// 「换票不换源」干等 37 分钟到收口只录 27%——锚定源持续无新分片时重竞速换健康源整段切换，
    /// 已录部分保留、缺口如实留痕；切换后仍单源独占不混片，重取票口随新冠军重绑）。
    /// onTrimStart：进裁剪沿回调（任务页「裁剪中」态亮出，2026-12-09 反馈批：停录到出产物之间不再黑箱）。
    /// onRemuxProgress：MP4 重封装进度回调（已合成秒数，任务页进度条）。
    /// 产物形态（PRD 4.4 老板令 2026-12-10 修订）：裁剪后无损重封装成单个 MP4，合成成功删分片与中间清单，
    /// 一个节目最终留一个视频文件、站内播放走该 MP4；合成失败保留分片与清单交调度器重试
    /// （2026-12-14 老板真机实锤：合成失败原口径照标「已完成」+FilePath=m3u8，账实不符——
    /// 现改回传 RemuxOk/RemuxError，由调度器如实记「裁剪中+失败原因」并自动重试，重试成功才标完成）。
    /// </summary>
    public async Task<(string ProductName, long BitrateBps, long RecordedSec, bool RemuxOk, string? RemuxError)> RecordAsync(
        string playlistUrl, long startEpoch, long endEpoch, CancellationToken ct, Action? onTrimStart = null,
        Action<long>? onRemuxProgress = null, Action<long>? onProgress = null, Func<Task<string>>? refreshMediaUrl = null,
        Func<CancellationToken, Task<(string MediaUrl, IReadOnlyDictionary<string, string>? Headers, Func<Task<string>> Refresh, string? RacerUa)?>>? reraceAsync = null,
        string? sessionTagIn = null)
    {
        _refresh = refreshMediaUrl;
        // 会话标记由调度器下发并落账（进程中断抢救合成用，Run#50447068886 实锤：进程被杀后
        // 临时分片随启动清扫整批丢失，已录 64 分钟救不回——账本记下标记，恢复口按标记找到分片抢救）
        var sessionTag = sessionTagIn ?? $"rec_{DateTime.Now:yyyyMMdd_HHmmss}";
        // 临时分片隔离（2026-12-15 老板令）：分片与中间清单只落应用专属临时目录（文件管理器/图库不可见），
        // 用户可见合集目录只在合成成功后出现最终 MP4；成功失败都清临时目录（「临时文件必须清理」令）
        var tmpDir = _storage.CreateTempSessionDir(sessionTag);
        try
        {
        // 全路径必清（2026-12-15 老板令「临时文件必须清理」闭环审查缺口一）：原口径只有合成段
        // try/finally 清临时目录——起录连流全档全源失败、录中空间不足、用户停止、意外异常等
        // 中途上抛路径全部绕过清理，临时分片留到下次启动才被清扫。整段包进 try/finally，
        // 任何出口（正常返回/异常/取消）都删临时会话目录；与合成段内层 finally 双删无害。
        // 录制锁域对账（Run#49223586240 实锤：同一冠军票址竞速验证可达、起录 7 秒起连续 403——
        // 域名池每请求轮取换域＋UA 每请求轮换，签名票疑绑域/绑指纹。录制会话锁冠军域名与单一 UA，
        // 403 时探另一池域自愈并切换锁域；池外域名原样放行不锁）。
        AnchorSource(playlistUrl, _headers);
        // 测试码率参数（老板令 2026-12-11：云真机带宽受限，选合适码率做测试参数，出包恢复满档）
        if (RecTestParams.BitrateBps is long tb)
            _trace($"[录制] 测试码率参数生效：{tb / 1_000_000.0:F1}Mbps（云测钩子，交付包无此文件=满档）");
        // 先连后录（PRD 4.2）：宁可早连多录——调用方在 st−提前量即进本流程
        // 连流期失败（403/404/超时等）=源级失败交调度器换源（断流不限制次数：全源试尽 10 秒回头再试）——
        // 2026-12-12 真机实锤：连流 403 Forbidden 原口径直接一枪毙任务停录，违背「不管是播放还是录制」令
        List<string> variantLadder;
        try
        {
            variantLadder = await VariantLadderAsync(playlistUrl, ct, RecTestParams.BitrateBps, _trace, _headers, _pinnedHost, _pinnedUa).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (SourceUnavailableException) { throw; }
        catch (Exception ex)
        {
            throw new SourceUnavailableException($"起录连流失败：{ex.Message}");
        }
        var segs = new List<Seg>();
        long bytesTotal = 0;
        double liveSec = 0;   // 录制中实时已录秒数（Run#49217868424 实锤：RecordedSec 停录才落账，
                              // 任务页录制中恒显「已录 0 分钟」，云测「已录分片>0」断言永假——逐片回调实时落账）
        var nextSeq = -1L;
        var lastSpaceCheck = DateTime.MinValue;
        var segFailStreak = 0;   // 连续分片失败计数（Run#48748056915 实锤：第三方死源清单 200 但分片全 404，
                                 // 原口径只在清单拉不到时换源，坏源被死磕到录完——连续失败即快速换源；
                                 // 全源试尽由调度器外层循环回头再试，不放弃）
        var genSeqs = new HashSet<long>();   // 本代源已见分片序号（中途换源后新源序号空间独立，去重只在本代内）
        var lastCaptureUtc = DateTime.UtcNow;   // 最近一次分片落盘时刻（中途重竞速触发基点）
        var lastReraceUtc = DateTime.MinValue;  // 中途重竞速节流基点

        // 单片原地重试（不允许丢口径）：退避重试到拿上为止；分片被直播窗口滑出（404/410）
        // 或重试超窗返回 true——调用方记缺口继续录（断流不限制次数：不停录），拿上返回 false
        // 空壳/半截分片即删（Run#49014121953 实锤：分片先建文件后抓取，抓取失败留下的空壳不入账，
        // 留盘即成「盘上有 rec_*.ts 账面已录=0」的账实脱节，ModernMediaScanner 扫空壳报噪音）
        void DeleteSegFile(string fileName)
        {
            try { File.Delete(Path.Combine(tmpDir, fileName)); }
            catch { /* 删除失败不阻断录制：未入账文件不进产物，留盘无害（临时目录收口统一清） */ }
        }

        async Task<bool> RetrySegmentAsync(MediaSeg seg, Exception first, CancellationToken rct)
        {
            var segSw = System.Diagnostics.Stopwatch.StartNew();
            var delay = TimeSpan.FromSeconds(2);
            var ex = first;
            var segFile = $"{sessionTag}_{seg.Seq:D6}.ts";
            int forbidStreak = 0;   // 连续 403 计数（票址疑失效速断，不干耗超窗）
            while (true)
            {
                if (ex is HttpRequestException hre && hre.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                {
                    DeleteSegFile(segFile);   // 滑出窗口：半截文件不入账，即删防账实脱节
                    return true;   // 分片已被服务器滑出直播窗口，等不来
                }
                if (segSw.Elapsed > RecConst.ReconnectWindow)
                {
                    DeleteSegFile(segFile);   // 超窗同口径
                    return true;   // 超窗：分片必然已滑出窗口，永久丢失
                }
                // 连续 403＝票址疑失效（Run#49451162641 实锤：票 ~30 秒失効，原地重试等不来，
                // 干耗到超窗拖住主循环追不上直播边缘）：速记缺口回主循环换票续录
                if (ex is HttpRequestException hreF && hreF.StatusCode == HttpStatusCode.Forbidden)
                {
                    if (++forbidStreak >= 3)
                    {
                        DeleteSegFile(segFile);
                        _trace($"[录制] 分片 {seg.Seq} 连续 403（票址疑失效），记缺口交主循环换票回直播边缘");
                        return true;
                    }
                }
                else
                {
                    forbidStreak = 0;
                }
                _trace($"[录制] 分片 {seg.Seq} 原地重试（不允许丢）：{ex.Message}");
                await Task.Delay(delay, rct).ConfigureAwait(false);
                delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 10_000));
                try
                {
                    var file = $"{sessionTag}_{seg.Seq:D6}.ts";
                    using var stream = File.Create(Path.Combine(tmpDir, file));
                    var bytes = await FetchBytesPinnedAsync(seg.Url, stream, rct).ConfigureAwait(false);
                    bytesTotal += bytes;
                    segs.Add(new Seg(seg.Seq, file, seg.DurSec, seg.Pdt, DateTime.Now, seg.FileEpoch));
                    liveSec += seg.DurSec;
                    onProgress?.Invoke((long)liveSec);
                    nextSeq = seg.Seq + 1;
                    lastCaptureUtc = DateTime.UtcNow;   // 原地重试拿到片也算落盘（重竞速触发基点）
                    return false;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex2) { ex = ex2; }
            }
        }

        // 主循环（单档一轮）：到点停录正常返回；起录阶段分片连败抛 SourceUnavailableException
        // currentMediaUrl/ladderIndex 提为捕获变量：票址过期同源重取票后在循环内换地址续录（账本 segs/nextSeq 全保留）
        string currentMediaUrl = variantLadder[0];
        int ladderIndex = 0;
        int playlistFailStreak = 0;   // 清单连续失败计数（≥2 连败≈票址失效，触发同源重取票）
        var lastRefreshAttempt = DateTime.UtcNow;   // 重取票节流基点（主动 25 秒/被动 15 秒），防对票务口密集打票

        // 同源重取票续录（换票不换源，留片单源铁律不变；重取失败退回原票重试口径，行为不劣于修复前；
        // 走 _refresh 字段：中途换源后随新冠军重绑，防旧源票口把会话拉回死源）
        async Task RefreshTicketInlineAsync(string reason)
        {
            lastRefreshAttempt = DateTime.UtcNow;
            try
            {
                var freshUrl = await _refresh!().ConfigureAwait(false);
                if (string.IsNullOrEmpty(freshUrl)) throw new IOException("重取票空地址");
                // 新票锁新域：票签疑绑域（Run#49223586240 同实锤），池内票锁其自身域名，池外原样
                var freshInPool = Uri.TryCreate(freshUrl, UriKind.Absolute, out var fu)
                    && Array.IndexOf(global::TaoLive.Catalog.CdnHostPool.Hosts, fu.Host) >= 0;
                var freshLadder = await VariantLadderAsync(freshUrl, ct, RecTestParams.BitrateBps, _trace, _headers,
                    freshInPool ? fu!.Host : null, _pinnedUa).ConfigureAwait(false);
                ladderIndex = Math.Min(ladderIndex, freshLadder.Count - 1);
                currentMediaUrl = freshLadder[ladderIndex];
                _pinnedHost = freshInPool ? fu!.Host : null;
                _trace($"[录制] {reason}已同源重取新票续录（换票不换源）：{currentMediaUrl}");
                // 新票即过期探测（Run#50040675846 S8 实锤：续票 auth_key 内嵌 ts=取票时刻，清单随即 403
                // 至收口；沙箱复测签名 ts 语义宽松 ±1h 均 200，排除请求构造——定性 CDN 对云机 IP 风控）。
                // 票内 ts 与取票墙钟差 ≤30 秒即打探测账留证，不改重试口径（断流不限制次数不变）
                if (Uri.TryCreate(currentMediaUrl, UriKind.Absolute, out var freshUri))
                {
                    var m = Regex.Match(freshUri.Query, @"auth_key=(\d+)-");
                    if (m.Success && long.TryParse(m.Groups[1].Value, out var ticketTs))
                    {
                        var drift = Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - ticketTs);
                        if (drift <= 30)
                            _trace($"[录制] 新票即过期探测：票内 ts 与取票时刻仅差 {drift}s（即取即过期形态，留证不改口径）");
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception rex) { _trace($"[录制] 同源重取票未成，继续原票重试：{rex.Message}"); }
        }

        // 中途重竞速换源（原内联块提取：清单级连败升级与 120 秒无新分片两路触发共用）。
        // 返回 true=已切换新冠军源（账本清零复位）；false=无源可用或竞速失败（退回原源换票重试口径）。
        async Task<bool> TryReraceAsync(string reason)
        {
            lastReraceUtc = DateTime.UtcNow;
            _trace($"[录制] {reason}（已录 {segs.Count} 片保留）");
            try
            {
                var rer = await reraceAsync!(ct).ConfigureAwait(false);
                if (rer is null)
                {
                    _trace("[录制] 中途重竞速无源可用，继续原源换票重试（断流不限制次数口径不变）");
                    return false;
                }
                // 先建阶梯后锚定：阶梯建不成保持原锚原源，行为不劣于修复前。
                // 新冠军锁域锁 UA 与起录同口径（Run#49522339354 实锤 UA 继承）：
                // 阶梯请求锁新票自身域名＋新冠军探活 UA，不逐请求轮取轮换
                var rerHostInPool = Uri.TryCreate(rer.Value.MediaUrl, UriKind.Absolute, out var rerUri)
                    && Array.IndexOf(global::TaoLive.Catalog.CdnHostPool.Hosts, rerUri!.Host) >= 0;
                var newLadder = await VariantLadderAsync(rer.Value.MediaUrl, ct, RecTestParams.BitrateBps, _trace, rer.Value.Headers,
                    rerHostInPool ? rerUri!.Host : null, rer.Value.RacerUa).ConfigureAwait(false);
                AnchorSource(rer.Value.MediaUrl, rer.Value.Headers, rer.Value.RacerUa);
                _refresh = rer.Value.Refresh;
                variantLadder = newLadder;
                ladderIndex = 0;
                currentMediaUrl = newLadder[0];
                nextSeq = -1;          // 新源序号空间独立，旧 nextSeq 不适用
                genSeqs.Clear();       // 跨源序号不比对，去重只在本代内
                playlistFailStreak = 0;
                segFailStreak = 0;
                lastCaptureUtc = DateTime.UtcNow;
                _trace($"[录制] 中途换源成功：整段切换新冠军续录（已录 {segs.Count} 片/{liveSec:F0}s 保留，缺口如实）");
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception rex) { _trace($"[录制] 中途重竞速失败，继续原源重试：{rex.Message}"); return false; }
        }

        async Task RecordLoopAsync()
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var now = DateTimeOffset.Now.ToUnixTimeSeconds();
                if (now >= endEpoch + RecPrefs.LagSec) return;   // 到点停录（滞后量口径）

                // 录制中空间检测（PRD 4.3：每 30 秒；不足保留已录部分停止任务）
                if (DateTime.UtcNow - lastSpaceCheck > RecConst.SpaceCheckInterval)
                {
                    lastSpaceCheck = DateTime.UtcNow;
                    if (_storage.FreeBytes() < 256L * 1024 * 1024)
                        throw new IOException("空间不足");
                }

                // 主动换票（Run#49451162641 实锤：ysp 票 ~30 秒失効，被动等连败每轮空转 ~30 秒，
                // 整档录录断断只攒 170/300 秒）：票龄到限主动换新票，录制不留缝。
                // 节流 25→60 秒（2026-12-15 老板真机实锤：25 秒一枪把接口打限频，冷却账翻倍
                // 滚到小时级反锁死录制；60 秒仍在票寿内，密度减半消掉限频诱因）
                if (playlistFailStreak == 0 && _refresh is not null
                    && DateTime.UtcNow - lastRefreshAttempt >= TimeSpan.FromSeconds(60))
                {
                    await RefreshTicketInlineAsync("票龄到限主动").ConfigureAwait(false);
                }

                // 中途重竞速（Run#49486260860 实锤：中转源录 13.5 分钟后分片死，原口径「换票不换源」
                // 干等 37 分钟到收口只录 27%——锚定源持续无新分片即重竞速换健康源整段切换，已录部分
                // 保留、缺口如实留痕；留片单源铁律不变：切换后仍单源独占，不混片。
                // 触发口径：起录后或已录到分片后，120 秒无新分片落盘（正常直播 2–6 秒一片，120 秒=源实质断供）。
                // 不要求「已录到分片」：Run#49522339354 实锤清单级 403 风暴（703 次清单全 403、141 次换票全成功、
                // 全程 0 片），原口径 segs.Count>0 把重竞速挡死——一帧未录时清单死磕分支永远升不了级，
                // 干等整档收口录 0 片。lastCaptureUtc 起录即置基点，0 片同样计满 120 秒即换源。
                // 重试节流 90 秒防对票务口连环打票；重竞速失败退回原源换票重试口径不变）
                if (reraceAsync is not null
                    && DateTime.UtcNow - lastCaptureUtc >= TimeSpan.FromSeconds(120)
                    && DateTime.UtcNow - lastReraceUtc >= TimeSpan.FromSeconds(90))
                {
                    await TryReraceAsync($"锚定源 {(DateTime.UtcNow - lastCaptureUtc).TotalSeconds:F0} 秒无新分片，中途重竞速换源").ConfigureAwait(false);
                }

                List<MediaSeg> playlist;
                try
                {
                    var body = await FetchTextPinnedAsync(currentMediaUrl, ct).ConfigureAwait(false);
                    playlist = ParseMediaPlaylist(body, currentMediaUrl);
                    playlistFailStreak = 0;
                }
                catch (Exception ex)
                {
                    // 断流不限制次数（老板 2026-12-11 令「不管是播放还是录制」）：清单拉不到一直重试到
                    // 节目结束，不设 60 秒窗上限——主循环自身按 endEpoch 收口，网络恢复即无缝续录
                    _trace($"[录制] 清单拉取失败重试（断流不限制次数）：{ex.Message}");
                    // 票址失效同源重取票续录（Run#49328000895 实锤：svrtime 签名票过期后原口径死磕
                    // 同一票址 403 到节目窗收口；Run#49451162641 补实锤：票 ~30 秒失効，被动等 3 连败
                    // 节流 30 秒每轮空转——现连败 2 次且距上次重取 >15 秒即换，主动换票见循环顶部；
                    // 重取失败退回原票重试口径，行为不劣于修复前）
                    playlistFailStreak++;
                    if (playlistFailStreak >= 2 && _refresh is not null
                        && DateTime.UtcNow - lastRefreshAttempt > TimeSpan.FromSeconds(15))
                    {
                        await RefreshTicketInlineAsync("票址失效").ConfigureAwait(false);
                    }
                    // 清单级快速升级（Run#49522339354 实锤收口）：一帧未录时清单连败 ~10 次（约 30 秒）
                    // 抛源不可用交变体降档/调度器换源，不再像分片级（连败 8 次抛）之外永远升不了级——
                    // 该场清单 403 风暴 703 次死磕到整档收口 0 片。已录到片后维持「断流不限制次数」
                    // 口径不变：不抛、一直重试到节目收口，网络恢复即无缝续录
                    if (segs.Count == 0 && playlistFailStreak >= 10)
                        throw new SourceUnavailableException($"清单连续{playlistFailStreak}次拉取失败（一帧未录），源不可用：{ex.Message}");
                    // 清单级连败升级（对齐播放自救阶梯「同源重试上限→切备源」，PlaybackSession.MaxRetryPerSource
                    // 同一机制账）：已录到片后原口径只有固定 3 秒硬拉，升级只认「120 秒无新分片」——
                    // 403 风暴实锤 703 次清单全 403 仍每 3 秒死磕同一封禁地址整档收口。清单连败本身就是
                    // 断供实证（判活说了算，不等 120 秒）：连败 10 次（与一帧未录档同口径，约 30 秒）即触发
                    // 重竞速换健康源；90 秒节流沿用防对票务口连环打票。换源成功直接进下一轮抓新分片
                    if (segs.Count > 0 && playlistFailStreak >= 10 && reraceAsync is not null
                        && DateTime.UtcNow - lastReraceUtc >= TimeSpan.FromSeconds(90))
                    {
                        if (await TryReraceAsync($"清单连续{playlistFailStreak}次拉取失败（已录到片），清单级断供实证即重竞速换源").ConfigureAwait(false))
                            continue;
                    }
                    // 重试密度封顶（对齐播放「防空转由封顶管着」机制——不是退避认输，断流不限次口径不变，
                    // 一直重试到节目收口）：连败头几轮保持 3 秒快拉（网络抖动秒级恢复不误事），升级后仍无源
                    // 可用（如 IP 被封、换票换源全试尽）按 3→6→12→30→60 秒封顶拉长轮询间隔，清单拉到或
                    // 换源成功即复位。固定 3 秒对同一封禁地址死磕 703 次正是风控升级诱因（Run#49522339354）
                    var failWait = playlistFailStreak switch
                    {
                        <= 3 => 3,
                        <= 5 => 6,
                        <= 7 => 12,
                        <= 9 => 30,
                        _ => 60,
                    };
                    await Task.Delay(TimeSpan.FromSeconds(failWait), ct).ConfigureAwait(false);
                    continue;
                }

                foreach (var seg in playlist)
                {
                    if (nextSeq >= 0 && seg.Seq < nextSeq) continue;   // 旧分片跳过
                    if (!genSeqs.Add(seg.Seq)) continue;   // 本代已见序号去重（跨源序号不比对）
                    // 换源首清单只取直播边缘（闭环审查缺口二）：重竞速触发口径=120 秒无新分片，
                    // 新源首张清单的滑动窗（一般 3–6 片≈10–30 秒）正常情况全在旧代末片之后、无重叠；
                    // 但窗口超长的源（≥120 秒）或触发沿竞态会让新代头部与旧代尾部内容重叠——
                    // 跨源序号空间不同无法按序号去重，换源后的第一张清单只捕最后一片（直播边缘），
                    // 更早的内容旧代已录或属缺口，如实不重录
                    if (nextSeq < 0 && segs.Count > 0 && !ReferenceEquals(seg, playlist[playlist.Count - 1]))
                        continue;
                    var file = $"{sessionTag}_{seg.Seq:D6}.ts";
                    try
                    {
                        using var stream = File.Create(Path.Combine(tmpDir, file));
                        var bytes = await FetchBytesPinnedAsync(seg.Url, stream, ct).ConfigureAwait(false);
                        bytesTotal += bytes;
                        segs.Add(new Seg(seg.Seq, file, seg.DurSec, seg.Pdt, DateTime.Now, seg.FileEpoch));
                        liveSec += seg.DurSec;
                        onProgress?.Invoke((long)liveSec);
                        nextSeq = seg.Seq + 1;
                        segFailStreak = 0;
                        lastCaptureUtc = DateTime.UtcNow;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        // 空壳即删（Run#49014121953 实锤）：先建文件后抓取，失败留下的空壳不入账，
                        // 留盘即成账实脱节——盘上分片连续编号、账面已录=0
                        DeleteSegFile(file);
                        // 首片失败打一次全量取证（Run#48745273065 实锤：分片全 404 但清单 200，
                        // 需媒体清单地址与分片地址定位是鉴权、域名还是窗口旋转问题）
                        if (!_urlDiagDone)
                        {
                            _urlDiagDone = true;
                            _trace($"[录制] 取流诊断：media={currentMediaUrl}");
                            _trace($"[录制] 取流诊断：seg[{seg.Seq}]={seg.Url}");
                        }
                        // 一帧未录（起录阶段）：快速失败交竞速换下一源，不为死源空耗（口径不变）
                        if (segs.Count == 0)
                        {
                            segFailStreak++;
                            if (segFailStreak >= 8)
                                throw new SourceUnavailableException($"分片连续{segFailStreak}片抓取失败，源不可用：{ex.Message}");
                            _trace($"[录制] 分片 {seg.Seq} 抓取失败跳过（起录阶段）：{ex.Message}");
                            continue;
                        }
                        // 不允许丢（老板 2026-12-11 令）：已录到分片后单片失败不跳过——原地退避重试到拿上为止；
                        // 分片被直播窗口滑出（404/410）或重试超窗=记缺口继续录（断流不限制次数：不停录，
                        // 从直播边缘续录新分片，缺口如实留痕）
                        if (await RetrySegmentAsync(seg, ex, ct).ConfigureAwait(false))
                            _trace($"[录制] 分片 {seg.Seq} 滑出窗口记缺口（断流不限制次数，从直播边缘续录）：{ex.Message}");
                        else
                            segFailStreak = 0;
                    }
                }

                // 起录节奏：清单 targetduration 量级轮询（秒级直播清单 2–6 秒）
                var wait = playlist.Count > 0 ? Math.Clamp(playlist.Average(p => p.DurSec), 2, 6) : 4;
                await Task.Delay(TimeSpan.FromSeconds(wait), ct).ConfigureAwait(false);
            }
        }

        // 变体阶梯降档（Run#49003662736 实锤：钉档分片服务端 404 而同源其他档活着）：
        // 钉档一帧未录判死时降同源下一档重试；已录到分片后的失败不降档（留片单源铁律，保留已录部分原口径）；
        // 全档试尽仍一帧未录，末档异常原样上抛交调度器换源（口径不变）
        for (int vi = 0; ; vi++)
        {
            ladderIndex = vi;
            currentMediaUrl = variantLadder[vi];
            try
            {
                await RecordLoopAsync().ConfigureAwait(false);
                break;
            }
            catch (SourceUnavailableException ex) when (segs.Count == 0 && vi < variantLadder.Count - 1)
            {
                _urlDiagDone = false;   // 换档重开取证窗，每档各留一次诊断
                _trace($"[录制] 钉档分片全败（一帧未录），同源降档重试（{vi + 2}/{variantLadder.Count} 档）：{ex.Message}");
            }
        }

        if (segs.Count == 0) throw new IOException("未录到任何分片");
        var recordedSec = (long)segs.Sum(s => s.DurSec);
        var bitrate = recordedSec > 0 ? bytesTotal * 8 / recordedSec : RecConst.DefaultBitrateBps;

        // 事后裁剪（PRD 4.4）：按 EPG [st, et] 截取分片区间重写清单；PDT 对齐优先，
        // 无 PDT 按分片落盘墙钟推算（±数秒误差，PRD 精度声明口径）
        onTrimStart?.Invoke(); // 进裁剪沿：任务页「裁剪中」态亮出（反馈批：停录到出产物不再黑箱）
        // 裁剪口径在共享层（TaoLive.App.RecTrim，测试直测）：PDT 片按 PDT 中点落窗，无 PDT 片按
        // 落盘墙钟落窗（Run#49497554063 实锤：混合账原口径把无 PDT 片整账丢弃，0/40 入产物）
        // 时间锚优先级（Run#50065617467 S8 实锤）：文件名毫秒纪元 > PDT > 落盘墙钟——
        // 文件名纪元=源站绝对 UTC 时刻，与设备时区、PDT 形态全解耦；PDT 形态随源变（naive/带偏移），
        // 墙钟依赖设备时区一致性，两锚在云测环境已两趟整账判窗外。
        var withPdt = segs.Count(s => s.Pdt is not null);
        var withFileEpoch = segs.Count(s => s.FileEpoch is not null);
        var first = segs.Count > 0 ? segs[0] : null;
        var last = segs.Count > 0 ? segs[^1] : null;
        _trace($"[录制] 裁剪诊断：tz={TimeZoneInfo.Local.Id} off={TimeZoneInfo.Local.GetUtcOffset(DateTime.Now).TotalHours:F1}h " +
               $"窗=[{DateTimeOffset.FromUnixTimeSeconds(startEpoch).LocalDateTime:o},{DateTimeOffset.FromUnixTimeSeconds(endEpoch).LocalDateTime:o}] " +
               $"片账=[{segs.Count}片 PDT={withPdt} 纪元={withFileEpoch}] " +
               $"首Wall={first?.Wall:o} 末Wall={last?.Wall:o} 首纪元={first?.FileEpoch:o} 首PDT={first?.Pdt:o}");
        var trimAccount = segs.Select(s => new global::TaoLive.App.RecTrim.SegTrim(s.DurSec, s.FileEpoch ?? s.Pdt, s.Wall)).ToList();
        var keepIdx = global::TaoLive.App.RecTrim.SelectInWindow(trimAccount, startEpoch, endEpoch);
        var trimmed = keepIdx.Select(i => segs[i]).ToList();
        var manifestName = $"{sessionTag}.m3u8";
        if (trimmed.Count == 0)
        {
            // 账实相符（闭环审查补）：录到了片但全在节目窗外（源时间锚与 EPG 窗严重偏离），
            // 失败原因写明「窗外」而非冒充合成失败，临时分片照令必清
            _trace($"[录制] 裁剪 0 片入窗（已录 {segs.Count} 片全在节目窗外），如实记失败");
            return (manifestName, bitrate, recordedSec, false, $"节目窗内无分片（已录{segs.Count}片均在窗外）");
        }
        WriteManifest(tmpDir, manifestName, trimmed);
        _trace($"[录制] 裁剪完成：{trimmed.Count}/{segs.Count} 片入产物，码率 {bitrate / 1_000_000.0:F1}Mbps");

        // 无损重封装成 MP4（PRD 4.4 老板令 2026-12-10 修订）：合成成功合集目录只留最终 MP4。
        // 临时分片隔离＋必清（2026-12-15 老板令）：分片与清单全程只在应用专属临时目录，
        // 合成成功失败都删临时目录——用户可见处永远只有合成成功的 MP4，失败如实记失败
        var mp4Name = $"{sessionTag}.mp4";
        try
        {
            TsRemuxer.Remux(_storage, _albumHandle, tmpDir,
                [.. trimmed.Select(s => (s.File, s.DurSec))], mp4Name, onRemuxProgress, ct, _trace);
            _trace($"[录制] MP4 合成完成：{mp4Name}（无损重封装，临时分片与清单已清）");
            return (mp4Name, bitrate, recordedSec, true, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            // 账实相符（2026-12-14 老板令）：合成失败如实上交调度器，不冒充完成；
            // 临时分片与清单一并清（2026-12-15 老板令「失败也要清理」），不保留待重试
            _trace($"[录制] MP4 合成失败（临时分片与清单已清）：{ex.Message}");
            return (manifestName, bitrate, recordedSec, false, ex.Message);
        }
        finally
        {
            _storage.DeleteTempSessionDir(sessionTag);
        }
        }
        finally
        {
            // 全路径必清（缺口一收口）：中途上抛路径也删临时会话目录，不留到下次启动清扫
            _storage.DeleteTempSessionDir(sessionTag);
        }
    }

    /// <summary>
    /// 主清单 → 钉码率变体：无测试参数钉最高档（PRD 4.2：可达源中钉最高码率）；
    /// 有测试码率（老板令 2026-12-11 云测带宽受限）钉「不超测试码率的最大档」，全超则钉最低档（受限带宽下低档最稳）；
    /// 单清单原样返回。竞速就绪检查用；录制端走 <see cref="VariantLadderAsync"/> 全阶梯。
    /// </summary>
    internal static async Task<string> PinVariantAsync(string url, CancellationToken ct, long? maxBitrate = null, Action<string>? trace = null,
        IReadOnlyDictionary<string, string>? headers = null, string? pinnedHost = null, string? pinnedUa = null)
        => (await VariantLadderAsync(url, ct, maxBitrate, trace, headers, pinnedHost, pinnedUa).ConfigureAwait(false))[0];

    /// <summary>
    /// 竞速分片试抓（Run#49265099195 实锤：中转源清单可达但分片全 404，竞速按「清单可达＋变体可解析」
    /// 放行冠军，录制全程 8 连败换源循环跑满节目窗，rec=0 如实记败）。冠军必须验到分片级：
    /// 取媒体清单最新一片实抓，抓不到即抛——竞速路出局，让能真出分片的源当冠军。
    /// pinnedHost/pinnedUa（2026-12-15 闭环审查补）：探活与录制会话同口径锁域锁 UA——
    /// Run#49223586240 实锤签名票绑域绑指纹，探活逐请求轮取池域＋轮换 UA 会在轮取域上 403，
    /// 竞速整场全败而播放（自愈+重试）好使。
    /// </summary>
    internal static async Task ProbeSegmentAsync(string mediaUrl, CancellationToken ct,
        IReadOnlyDictionary<string, string>? headers = null, Action<string>? trace = null,
        string? pinnedHost = null, string? pinnedUa = null)
    {
        var body = await FetchTextAsync(mediaUrl, ct, headers, pinnedHost, pinnedUa).ConfigureAwait(false);
        var lastSeg = body.Split('\n')
            .Select(l => l.Trim())
            .LastOrDefault(l => l.Length > 0 && !l.StartsWith('#'));
        if (lastSeg is null) throw new IOException("分片试抓失败：媒体清单无分片");
        var segUrl = AbsoluteUrl(mediaUrl, lastSeg);
        try
        {
            using var sink = Stream.Null;
            var n = await FetchBytesAsync(segUrl, sink, ct, headers, pinnedHost, pinnedUa).ConfigureAwait(false);
            if (n <= 0) throw new IOException("分片 0 字节");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            trace?.Invoke($"[竞速] 分片试抓 {segUrl} 失败：{ex.Message}");
            throw new IOException($"分片试抓失败：{ex.Message}", ex);
        }
    }

    /// <summary>
    /// 主清单 → 变体阶梯（Run#49003662736 实锤：测试码率钉中的低档分片在源服务端 404，满档档活着——
    /// 钉档≠唯一档，钉档分片全败（一帧未录）时按同源下一档降档重试，全档试尽才交竞速换源）。
    /// 阶梯序：钉档最先，其余按「不超上限降序 → 超上限升序」跟随（受限带宽下低档最稳口径不变）；
    /// 单清单返回单元素（无档可降，原口径不变）。
    /// </summary>
    internal static async Task<List<string>> VariantLadderAsync(string url, CancellationToken ct, long? maxBitrate = null, Action<string>? trace = null,
        IReadOnlyDictionary<string, string>? headers = null, string? pinnedHost = null, string? pinnedUa = null)
    {
        var body = await FetchTextAsync(url, ct, headers, pinnedHost, pinnedUa).ConfigureAwait(false);
        if (!body.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal)) return [url];   // 直接是媒体清单
        var variants = new List<(string Url, long Bandwidth)>();
        var lines = body.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (!line.StartsWith("#EXT-X-STREAM-INF", StringComparison.Ordinal)) continue;
            var bwText = ParseAttr(line, "BANDWIDTH");
            var next = lines.Skip(i + 1).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && !l.StartsWith('#'));
            if (next is null) continue;
            var abs = AbsoluteUrl(url, next);
            if (bwText is not null && long.TryParse(bwText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
                variants.Add((abs, v));
        }
        if (variants.Count == 0) throw new IOException("主清单无变体");
        List<(string Url, long Bandwidth)> ladder;
        if (maxBitrate is long cap)
        {
            var under = variants.Where(v => v.Bandwidth <= cap).OrderByDescending(v => v.Bandwidth).ToList();
            var over = variants.Where(v => v.Bandwidth > cap).OrderBy(v => v.Bandwidth).ToList();
            ladder = under.Concat(over).ToList();
            trace?.Invoke($"[录制] 测试码率选档：钉 {ladder[0].Bandwidth / 1_000_000.0:F1}Mbps 档（上限 {cap / 1_000_000.0:F1}Mbps），共 {ladder.Count} 档可降");
        }
        else
        {
            ladder = variants.OrderByDescending(v => v.Bandwidth).ToList();
            trace?.Invoke($"[录制] 钉最高码率变体：{ladder[0].Bandwidth / 1_000_000.0:F1}Mbps，共 {ladder.Count} 档可降");
        }
        return ladder.Select(v => v.Url).ToList();
    }

    /// <summary>写本地 m3u8（产物形态：本地清单+分片引用，站内播放走本地清单，PRD 4.4）。</summary>
    private void WriteManifest(string tmpDir, string name, List<Seg> segs)
    {
        var sb = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:10\n#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-PLAYLIST-TYPE:VOD\n");
        foreach (var s in segs)
            sb.Append(CultureInfo.InvariantCulture, $"#EXTINF:{s.DurSec:F3},\n{s.File}\n");
        sb.Append("#EXT-X-ENDLIST\n");
        using var stream = File.Create(Path.Combine(tmpDir, name));
        using var writer = new StreamWriter(stream, Encoding.UTF8);
        writer.Write(sb.ToString());
    }

    // ---------- 清单解析 ----------

    private sealed record MediaSeg(long Seq, string Url, double DurSec, DateTime? Pdt, DateTime? FileEpoch);

    private static List<MediaSeg> ParseMediaPlaylist(string body, string baseUrl)
    {
        var segs = new List<MediaSeg>();
        long seq = 0;
        double dur = 0;
        DateTime? pdt = null;
        foreach (var raw in body.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal))
                long.TryParse(line["#EXT-X-MEDIA-SEQUENCE:".Length..], out seq);
            else if (line.StartsWith("#EXT-X-PROGRAM-DATE-TIME:", StringComparison.Ordinal)
                && TryParsePdt(line["#EXT-X-PROGRAM-DATE-TIME:".Length..], out var parsed))
                pdt = parsed;
            else if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                // EXTINF 时长取首个逗号前（Run#50194311190 前夜本地实锤：cztv 源吐「8.000, no desc」，
                // 原口径整串 TrimEnd(',') 解析恒败 dur=0，无 PDT 源裁剪游标走不动 0 片入窗）
                var durText = line["#EXTINF:".Length..];
                var comma = durText.IndexOf(',');
                if (comma >= 0) durText = durText[..comma];
                double.TryParse(durText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out dur);
            }
            else if (line.Length > 0 && !line.StartsWith('#'))
            {
                segs.Add(new MediaSeg(seq, AbsoluteUrl(baseUrl, line), dur, pdt, TryParseFileEpoch(line)));
                seq++;
                pdt = null;
                dur = 0;
            }
        }
        return segs;
    }

    // 文件名毫秒纪元（Run#50065617467 S8 实锤：浙江 ali 源分片名=13 位毫秒 UTC 纪元，
    // 1797517233550 与取流诊断时刻秒级吻合——源站生成的绝对时刻，与设备时区、PDT 形态全解耦，
    // 比 PDT（形态随源变）与落盘墙钟（设备时区依赖）都可靠，裁剪落窗首选锚）。
    internal static DateTime? TryParseFileEpoch(string urlOrFile)
    {
        var m = System.Text.RegularExpressions.Regex.Match(urlOrFile, @"(\d{13})(?:\.ts)?\s*$");
        if (!m.Success || !long.TryParse(m.Groups[1].Value, out var ms)) return null;
        var epoch = DateTimeOffset.FromUnixTimeMilliseconds(ms);
        // 合理窗（2020–2030）防误匹配：非纪元数字串直接弃用
        if (epoch.Year is < 2020 or > 2030) return null;
        return epoch.LocalDateTime;
    }

    private static string? ParseAttr(string line, string key)
    {
        var idx = line.IndexOf($"{key}=", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;
        var rest = line[(idx + key.Length + 1)..];
        var end = rest.IndexOf(',');
        var val = end < 0 ? rest : rest[..end];
        return val.Trim('"');
    }

    // PDT 解析（Run#50040675846 S8 整档实锤定因：浙江源吐 naive 北京时间 PDT，原口径 AssumeUniversal
    // 当 UTC 解析整体 +8h，裁剪 716 片全判窗外 0 片入窗）。解析口径：
    // 字符串带显式时区（Z 或 ±HH:mm 后缀）按原值解析；naive（无偏移）必须先于 DateTimeOffset 解析
    // 判定——DateTimeOffset 对 naive 串按机器本地时区解释（UTC 云机上=错读 UTC），不能让它短路。
    internal static bool TryParsePdt(string text, out DateTime pdt)
    {
        pdt = default;
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return false;
        var hasExplicitOffset = trimmed.EndsWith("Z", StringComparison.OrdinalIgnoreCase)
            || System.Text.RegularExpressions.Regex.IsMatch(trimmed, @"[+-]\d{2}:\d{2}$");
        if (!hasExplicitOffset)
        {
            // naive：无时区后缀按北京时间解释（大陆直播源口径）
            if (DateTime.TryParse(trimmed, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var naive))
            {
                pdt = TimeZoneInfo.ConvertTime(
                    DateTime.SpecifyKind(naive, DateTimeKind.Unspecified),
                    TimeZoneInfo.FindSystemTimeZoneById("China Standard Time"),
                    TimeZoneInfo.Local);
                return true;
            }
            return false;
        }
        if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var dto))
        {
            pdt = dto.LocalDateTime;
            return true;
        }
        return false;
    }

    private static string AbsoluteUrl(string baseUrl, string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var abs)) return abs.ToString();
        var baseUri = new Uri(baseUrl, UriKind.Absolute);
        return new Uri(baseUri, url).ToString();
    }

    // ---------- HTTP ----------

    /// <summary>源头请求头解析（JSON→字典，竞速起录与调度器共用；坏 JSON 原样放弃不挡录制）。</summary>
    internal static IReadOnlyDictionary<string, string>? ParseSourceHeaders(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(json); }
        catch { return null; }
    }

    private static async Task<string> FetchTextAsync(string url, CancellationToken ct,
        IReadOnlyDictionary<string, string>? headers = null, string? pinnedHost = null, string? pinnedUa = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        PrepareRequest(req, headers, pinnedHost, pinnedUa);
        using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    private static async Task<long> FetchBytesAsync(string url, Stream output, CancellationToken ct,
        IReadOnlyDictionary<string, string>? headers = null, string? pinnedHost = null, string? pinnedUa = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        PrepareRequest(req, headers, pinnedHost, pinnedUa);
        using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buf = new byte[64 * 1024];
        long total = 0;
        while (true)
        {
            var n = await src.ReadAsync(buf, ct).ConfigureAwait(false);
            if (n <= 0) break;
            await output.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
            total += n;
        }
        return total;
    }

    private void ApplyHeaders(HttpRequestMessage req)
    {
        PrepareRequest(req, _headers, _pinnedHost, _pinnedUa);
    }

    /// <summary>录制会话取流（锁域锁 UA 口径）：锁域 403 时探另一池域一次，探通即切换锁域自愈；
    /// 探不通原异常上抛交上层换源。对账日志落实际请求沿。</summary>
    private async Task<string> FetchTextPinnedAsync(string url, CancellationToken ct)
    {
        try
        {
            return await FetchTextAsync(url, ct, _headers, _pinnedHost, _pinnedUa).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Forbidden && _pinnedHost is not null)
        {
            var alt = Array.Find(global::TaoLive.Catalog.CdnHostPool.Hosts, h => h != _pinnedHost);
            if (alt is null) throw;   // 单池域无备选：原异常上抛交上层换源
            _trace($"[录制] 对账：锁域 {_pinnedHost} 拉流 403（url={url}），探另一池域 {alt} 自愈");
            var altUrl = global::TaoLive.Catalog.CdnHostPool.WithHost(url, alt) ?? url;
            var body = await FetchTextAsync(altUrl, ct, _headers, alt, _pinnedUa).ConfigureAwait(false);
            _pinnedHost = alt;   // 探通即锁：后续请求全走新域
            _trace($"[录制] 对账：另一池域 {alt} 可达，录制锁域切换为 {alt}");
            return body;
        }
    }

    private async Task<long> FetchBytesPinnedAsync(string url, Stream output, CancellationToken ct)
    {
        try
        {
            return await FetchBytesAsync(url, output, ct, _headers, _pinnedHost, _pinnedUa).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Forbidden && _pinnedHost is not null)
        {
            var alt = Array.Find(global::TaoLive.Catalog.CdnHostPool.Hosts, h => h != _pinnedHost);
            if (alt is null) throw;   // 单池域无备选：原异常上抛交上层换源
            _trace($"[录制] 对账：锁域 {_pinnedHost} 分片 403（url={url}），探另一池域 {alt} 自愈");
            var altUrl = global::TaoLive.Catalog.CdnHostPool.WithHost(url, alt) ?? url;
            var bytes = await FetchBytesAsync(altUrl, output, ct, _headers, alt, _pinnedUa).ConfigureAwait(false);
            _pinnedHost = alt;
            _trace($"[录制] 对账：另一池域 {alt} 可达，录制锁域切换为 {alt}");
            return bytes;
        }
    }

    /// <summary>对外请求装配（对齐播放侧 CdnRotateResolver 口径，2026-12-12 真机实锤录制侧 403 Forbidden）：
    /// 录制会话锁域口径（Run#49223586240 实锤）：pinnedHost 非空时池内 URL 一律锁该域名不轮取，
    /// UA 用 pinnedUa（会话单一，不逐请求轮换）；pinnedHost 为空保持原口径——池内主机每请求轮取
    /// CDN 域名＋现挑随机 UA（竞速验证沿保持轮取，与播放侧同口径）；Referer 随源头原样带上；
    /// 池外主机原样放行（源头 UA/兜底 UA 口径不变）。装配异常不致命：退回原请求。</summary>
    private static void PrepareRequest(HttpRequestMessage req, IReadOnlyDictionary<string, string>? headers,
        string? pinnedHost = null, string? pinnedUa = null)
    {
        try
        {
            var url = req.RequestUri?.ToString();
            if (!string.IsNullOrEmpty(url))
            {
                string? rewritten = null;
                var hostInPool = Uri.TryCreate(url, UriKind.Absolute, out var u)
                    && Array.IndexOf(global::TaoLive.Catalog.CdnHostPool.Hosts, u.Host) >= 0;
                if (pinnedHost is not null && hostInPool)
                {
                    rewritten = global::TaoLive.Catalog.CdnHostPool.WithHost(url, pinnedHost);   // 锁域：恒指同一池域名
                }
                else if (hostInPool)
                {
                    rewritten = global::TaoLive.Catalog.CdnHostPool.Rewrite(url);
                }
                if (rewritten is not null && rewritten != url)
                {
                    req.RequestUri = new Uri(rewritten);
                    req.Headers.TryAddWithoutValidation("User-Agent", pinnedUa ?? global::TaoLive.Catalog.CdnHostPool.RandomUa());
                }
                else if (pinnedUa is not null && !req.Headers.Contains("User-Agent"))
                {
                    req.Headers.TryAddWithoutValidation("User-Agent", pinnedUa);   // 池外原样但会话 UA 仍单一
                }
            }
            if (headers is not null)
                foreach (var kv in headers)
                {
                    if (req.Headers.Contains(kv.Key)) continue;   // 池内已带 UA 不被源头覆盖
                    req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                }
        }
        catch { /* 装配失败原样放行：录制永不被挡在本地 */ }
        ApplyFallbackUa(req);
    }

    private static void ApplyFallbackUa(HttpRequestMessage req)
    {
        if (!req.Headers.Contains("User-Agent"))
            req.Headers.TryAddWithoutValidation("User-Agent", FallbackUserAgent);
    }
}
