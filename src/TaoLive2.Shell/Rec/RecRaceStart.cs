using TaoLive.Contracts;

namespace TaoLive2.Shell.Rec;

/// <summary>
/// 竞速起录（老板 2026-12-11 令「录制能用的好机制可以直接用：双网协同、三备竞速，但最终留片必须单源」）：
/// 起录阶段对一批 ≤3 备源并行试连——每路独立取票→钉码率档→媒体清单就绪，谁先就绪谁独占录制，
/// 其余路即撤。串行换源的「源2取票空地址干等」被竞速天然消解（Run#48751095779 实锤）。
/// 留片单源铁律：冠军宣布后锁源录制，任一时刻留片只来自单源不混片；中途源死保留已录部分。
/// 换源发生在两处：①「一帧未录」阶段——竞速批次全败或冠军起录即败换下一批（≤3 源/批，与播放三备同口径）；
/// ②录制中途——锚定源持续无新分片（Run#49486260860 实锤：中转源录 13.5 分钟后分片死，原口径
/// 「换票不换源」干等 37 分钟到收口只录 27%）由录制器经 reraceAsync 重竞速整段切换健康源，
/// 已录部分保留、缺口如实留痕，切换后仍单源独占。
/// 双网协同缝：SecondTicketResolver 端壳接线后同源第二网并行取本网卡票（防盗链绑 IP 不共用，
/// 与播放双网抢水同口径）；未接线按单网跑（模拟器/单网设备口径，机制不空转）。
/// </summary>
public static class RecRaceStart
{
    /// <summary>每批竞速路数上限（三备竞速录制版）。</summary>
    public const int BatchSize = 3;

    /// <summary>双网协同缝（端壳接线；null=单网）：同源第二网取票口，返回本网流地址或 null。</summary>
    public static Func<SourceInfo, long, CancellationToken, Task<string?>>? SecondTicketResolver { get; set; }

    /// <summary>竞速冠军：获胜源、其就绪媒体清单地址与探活 UA（留片单源，录制全程只用这一路）。
    /// RacerUa=该路探活所用的单一 UA（源头自带 UA 时为 null，录制会话沿用源头 UA）——
    /// Run#49522339354 实锤：ysp 签名票绑 UA，探活 UA 与录制会话 UA 不同则探活 200、
    /// 会话清单永远 403（703 次清单全 403、141 次换票全成功仍 403，整档 0 片）；
    /// 冠军必须把探活 UA 移交录制会话，会话不再另挑（UA 继承，根因修复）。</summary>
    public sealed record Winner(SourceInfo Source, string MediaUrl, string? RacerUa);

    /// <summary>一批源并行竞速；全败返回 null（各路败因已落 trace）。外层 ct 取消直接上抛。</summary>
    public static async Task<Winner?> RaceAsync(IReadOnlyList<SourceInfo> batch, ITicketGate tickets,
        long channelId, CancellationToken ct, Action<string> trace)
    {
        if (batch.Count == 0) return null;
        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var raceCt = raceCts.Token;
        var pending = new List<Task<Winner?>>();
        for (int i = 0; i < batch.Count; i++)
        {
            var label = $"源{i + 1}";
            pending.Add(RacerAsync(batch[i], label, tickets, channelId, raceCt, trace));
            if (SecondTicketResolver is not null)
                pending.Add(SecondNetRacerAsync(batch[i], label, raceCt, trace));   // 双网协同：同源第二网并行
        }

        Exception? last = null;
        while (pending.Count > 0)
        {
            var done = await Task.WhenAny(pending).ConfigureAwait(false);
            pending.Remove(done);
            Winner? w;
            try
            {
                w = await done.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (raceCt.IsCancellationRequested && !ct.IsCancellationRequested)
            { continue; }   // 败者被撤，不计败因
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }   // 外层取消：整场竞速收口
            catch (Exception ex) { last = ex; trace($"[竞速] 一路出局：{ex.Message}"); continue; }
            if (w is not null)
            {
                raceCts.Cancel();   // 冠军宣布，败者即撤
                try { await Task.WhenAll(pending).ConfigureAwait(false); }
                catch { /* 败者撤销异常一律忽略，防未观察异常账 */ }
                return w;
            }
        }
        _ = last;   // 全败：败因已逐路落 trace，上层按批次换源记账
        return null;
    }

    private static async Task<Winner?> RacerAsync(SourceInfo src, string label, ITicketGate tickets,
        long channelId, CancellationToken ct, Action<string> trace)
    {
        // 独立取票（2026-12-14 云测 run 49201339751 实锤：竞速走共享口径命中播放会话旧票——
        // S7 播放 03:03 取的票 svrtime 原样出现在 13 分钟后 S8 起录，CDN 按 svrtime 验签拒分片
        // 403，录制 100 秒零落账；缓存新政「命中不看年龄」对无寿命字段票永不过期，旧票一直放行）。
        // 竞速路一律独立取票不读共享账：各取各的新鲜票，坏票该路自己重取，死一路不牵连别路。
        // 共享票兜底（2026-12-15 老板令「无论如何都要录制成功」闭环审查缺口）：独立口被限频/抖动
        // 整场全败而播放好使（Run#49497554063 同场实锤：独立口打限频时共享缓存票仍新鲜）——
        // 独立空/败退共享票兜底，兜底票照样过分片级探活验证，坏票探活即出局，不会引狼入室
        var srcHeaders = HlsRecorder.ParseSourceHeaders(src.Headers);
        var url = await tickets.ResolveIndependentAsync(src, channelId, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(url))
        {
            try
            {
                url = await tickets.ResolveAsync(src, channelId, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { url = null; }
            if (string.IsNullOrEmpty(url)) { trace($"[竞速] {label} 独立+共享取票空，出局"); return null; }
            trace($"[竞速] {label} 独立取票空，共享票兜底（探活验证把关）");
        }
        // 探活锁域锁 UA（Run#49223586240 实锤签名票绑域绑指纹）：原口径探活逐请求轮取池域＋
        // 逐请求轮换 UA，签名票在轮取域/轮换 UA 上 403 → 竞速整场全败而播放（自愈+重试）好使。
        // 对齐录制会话锚定口径：锁票址自身域名（池内），UA 每路一枚不逐请求轮换
        var hostInPool = Uri.TryCreate(url, UriKind.Absolute, out var ticketUri)
            && Array.IndexOf(global::TaoLive.Catalog.CdnHostPool.Hosts, ticketUri.Host) >= 0;
        var pinnedHost = hostInPool ? ticketUri!.Host : null;
        var racerUa = srcHeaders is not null && srcHeaders.ContainsKey("User-Agent") ? null
            : global::TaoLive.Catalog.CdnHostPool.RandomUa();
        // 钉档就绪检查（口径不变：主清单可达且变体可解析才算就绪）；冠军带原始地址——
        // 录制端按变体阶梯起录（Run#49003662736 实锤：钉档分片 404 时可同源降档，钉档≠唯一档）
        var pinned = await HlsRecorder.PinVariantAsync(url, ct, RecTestParams.BitrateBps, trace,
            srcHeaders, pinnedHost, racerUa).ConfigureAwait(false);
        // 分片级验证（Run#49265099195 实锤：清单可达≠分片可取，坏源靠清单就绪白当冠军跑满节目窗）
        await HlsRecorder.ProbeSegmentAsync(pinned, ct, srcHeaders, trace, pinnedHost, racerUa).ConfigureAwait(false);
        trace($"[竞速] {label} 就绪，宣布冠军（留片单源锁 {label}）");
        return new Winner(src, url, racerUa);
    }

    private static async Task<Winner?> SecondNetRacerAsync(SourceInfo src, string label,
        CancellationToken ct, Action<string> trace)
    {
        var resolver = SecondTicketResolver!;
        var url = await resolver(src, 0, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(url)) { trace($"[竞速] {label} 第二网取票空，出局"); return null; }
        // 探活锁域锁 UA（同 RacerAsync 口径：签名票绑域绑指纹，探活不轮取不轮换）
        var srcHeaders = HlsRecorder.ParseSourceHeaders(src.Headers);
        var hostInPool = Uri.TryCreate(url, UriKind.Absolute, out var ticketUri)
            && Array.IndexOf(global::TaoLive.Catalog.CdnHostPool.Hosts, ticketUri.Host) >= 0;
        var pinnedHost = hostInPool ? ticketUri!.Host : null;
        var racerUa = srcHeaders is not null && srcHeaders.ContainsKey("User-Agent") ? null
            : global::TaoLive.Catalog.CdnHostPool.RandomUa();
        var pinned = await HlsRecorder.PinVariantAsync(url, ct, RecTestParams.BitrateBps, trace,
            srcHeaders, pinnedHost, racerUa).ConfigureAwait(false);
        // 分片级验证（同上：第二网冠军也须验到分片级）
        await HlsRecorder.ProbeSegmentAsync(pinned, ct, srcHeaders, trace, pinnedHost, racerUa).ConfigureAwait(false);
        trace($"[竞速] {label} 第二网就绪，宣布冠军（留片单源锁 {label}）");
        return new Winner(src, url, racerUa);
    }
}
