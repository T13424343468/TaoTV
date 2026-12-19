using Android.App;
using Android.Content;
using Microsoft.Extensions.DependencyInjection;
using TaoLive.App;
using TaoLive.Contracts;
using TaoLive.Session;

namespace TaoLive2.Shell.Rec;

/// <summary>
/// 录制调度引擎（PRD 4.1/4.6/4.7）：进程级单例定时泵——扫描账本，到点（st−提前量）起录，
/// 录中记账，到点（et+滞后量）停录裁剪；并发上限 1 路；重启恢复扫描；失败处置表落账。
/// 取流链路与播放同源同票种（ISourceService 源清单 + ITicketGate 取票，PRD 2.2 第一档）。
/// </summary>
public sealed class RecScheduler
{
    private static readonly Lazy<RecScheduler> _lazy = new(() => new RecScheduler());
    public static RecScheduler I => _lazy.Value;

    private readonly System.Threading.Timer? _timer;
    private readonly object _pumpGate = new();
    private int _pumping;
    private RecLedger? _ledger;
    private Context _ctx = null!;
    private readonly Dictionary<string, CancellationTokenSource> _active = new();   // 任务 id → 会话取消账
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _remuxRunning = new();     // 合成单飞护栏
    private int _recovered;   // 重启恢复扫描每进程一次（Run#49217868424 实锤：前台服务每次 OnStartCommand
                              // 都重入恢复扫描，扫描期录制已起会话被误判「进程被杀」回退预约中）

    private RecScheduler()
    {
        // 10 秒泵：到点起录/停录/进度记账（PRD 4.3 录中检测 30 秒粒度在录制会话内）
        _timer = new System.Threading.Timer(_ => Pump(), null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10));
    }

    /// <summary>引擎就绪（账本+上下文装配；App 启动与开机恢复入口共用）。</summary>
    public void EnsureStarted(Context ctx, RecLedger ledger)
    {
        _ctx = ctx;
        _ledger = ledger;
        // 恢复扫描每进程一次：前台服务每次点火（泵拍 Sync 刷通知也会重入 OnStartCommand）
        // 都重跑扫描会误伤本进程活会话（Run#49217868424 实锤）
        if (Interlocked.CompareExchange(ref _recovered, 1, 0) == 0)
            _ = RecoverAsync();
    }

    /// <summary>外部唤醒拍泵（闹钟到点进程解冻后立即起录，不等下一拍；Run#48770084754 实锤补）。</summary>
    public void Poke() => Pump();

    /// <summary>重启恢复（PRD 4.1）：开机扫描「预约中/录制中」——未过期重新调度（保持预约中），
    /// 已错过标记失败原因；录制中被杀的会话清取消账回预约中。</summary>
    private async Task RecoverAsync()
    {
        var ledger = _ledger;
        if (ledger is null) return;
        try
        {
            await Task.Run(async () =>
            {
                if (!AppHost.Initialized)
                    // 裸工厂初始化（2026-12-09 卡死批收口）：录制侧只需源清单/取票服务，不播不放帧，
                    // 工厂只管造内核。内核埋点接线统一在播放页就绪任务做（Phone.MainActivity.WireKernel）——
                    // 此处先赢初始化竞速也不再断壳层帧沿（原病根：播放页带接线工厂被幂等闸挡死永不执行）
                    await AppHost.InitAsync(() => new TaoLive.Kernel.Android.ExoPlayerKernel(_ctx),
                        Application.Context.FilesDir!.AbsolutePath).ConfigureAwait(false);
                // 频道映射装配（Run#48740250174 实锤「频道未收录」根因）：LoadAsync 只在旧 Phone/TV 工程
                // MainActivity 调过，TaoTV 新壳从未装配——录制侧到点必败。此处自装（幂等，Loaded 即跳过），
                // 不再依赖播放侧先行；播放侧装配后 Loaded 同样幂等不重复拉。
                if (!TaoLive.App.MainPlaybackManager.ChannelIdMap.Loaded)
                    await TaoLive.App.MainPlaybackManager.ChannelIdMap.LoadAsync(
                        TaoLive.App.AppHost.Hub.Channels, System.Threading.CancellationToken.None).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        catch (Exception ex) { Trace($"[录制] 恢复扫描前置失败：{ex.Message}"); }
        var now = DateTimeOffset.Now.ToUnixTimeSeconds();
        // 抢救先于清扫（铁令「无论如何都要录制成功完整」Run#50447068886 实锤：进程被杀后原口径
        // 直接清扫临时会话，已录 64 分钟整批丢失）——录制中任务的临时分片还在的，先抢救合成出
        // MP4 再清扫剩余孤儿，已录内容一分不丢
        foreach (var t in ledger.All.Where(t => t.State == RecTaskEntity.Recording && !string.IsNullOrEmpty(t.SessionTag)))
        {
            if (_active.ContainsKey(t.Id)) continue;
            TrySalvageCrashedSession(t, ledger);
        }
        // 临时分片必清（2026-12-15 老板令）：启动先扫掉进程被杀留下的临时会话孤儿
        try
        {
            RecStorage.Open(_ctx!)?.SweepTempSessions();
        }
        catch (Exception sweepEx) { Trace($"[录制] 临时目录清扫失败不阻断：{sweepEx.Message}"); }
        foreach (var t in ledger.All)
        {
            if (t.State == RecTaskEntity.Recording)
            {
                // 本进程会话还活着（EnsureStarted 与起录竞态：扫描跑在起录后）不回退，
                // 只回退真被杀的会话（Run#49217868424 实锤：无差别回退把活会话打回预约中）
                if (_active.ContainsKey(t.Id)) continue;
                if (t.State == RecTaskEntity.Done) continue;   // 抢救合成成功，不再回退预约中
                t.State = RecTaskEntity.Booked;   // 进程被杀：会话已不在，回预约中待重调度
                ledger.Persist();
            }
            if (t.State == RecTaskEntity.Trimming)
            {
                // 进程被杀于裁剪期：临时分片已随启动清扫删除（2026-12-15 老板令「临时文件必须清理」），
                // 不可续裁如实记账；历史遗留任务若合集里还有旧版分片+清单，交合成口单次重试后必清
                if (!string.IsNullOrEmpty(t.FilePath)
                    && t.FilePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
                    && TryRemuxLegacyOnce(t, ledger))
                    continue;
                t.State = RecTaskEntity.Stopped;
                t.FilePath = "";
                t.FailReason = "进程重启中断裁剪（临时分片已清理）";
                ledger.Persist();
                Trace($"[录制] 重启恢复：裁剪中断 {t.Program}");
            }
            if (t.State == RecTaskEntity.Booked && t.EndEpoch + RecPrefs.LagSec < now)
            {
                t.State = RecTaskEntity.Stopped;
                t.FailReason = "设备重启错过录制";
                ledger.Persist();
                Trace($"[录制] 重启恢复：错过录制 {t.Program}");
            }
        }
        RecForegroundService.Sync(_ctx, ledger);
        // 闹钟跟随账本重排（Run#49217868424 补）：进程重启恢复后精确闹钟须重新武装，
        // 否则到点起录只靠 10 秒泵——进程被缓存冻结时泵不跑（Run#48770084754 同款风险）
        try { RecAlarm.Reschedule(_ctx, ledger); } catch { /* 闹钟失败不挡恢复 */ }
    }

    /// <summary>泵拍：到点起录、录中推进、到点停录（单飞护栏防重入）。</summary>
    private void Pump()
    {
        if (_ledger is null || _ctx is null) return;
        if (Interlocked.CompareExchange(ref _pumping, 1, 0) != 0) return;
        try
        {
            lock (_pumpGate)
            {
                var now = DateTimeOffset.Now.ToUnixTimeSeconds();
                var ledger = _ledger;

                // 录制中/裁剪中任务推进（进度/到点停录由会话自身收口，这里只对账卡死会话）
                foreach (var t in ledger.All.Where(t => t.State == RecTaskEntity.Recording || t.State == RecTaskEntity.Trimming))
                {
                    if (_active.ContainsKey(t.Id)) continue;
                    if (t.State == RecTaskEntity.Trimming
                        && !string.IsNullOrEmpty(t.FilePath)
                        && t.FilePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
                    {
                        // 裁剪中且产物仍是清单（历史遗留任务）：单次重试合成，成不成临时分片都清
                        // （2026-12-15 老板令「失败也要清理」）；新版录制临时分片已随会话收口清掉，走不到这
                        TryRemuxLegacyOnce(t, ledger);
                        continue;
                    }
                    // 会话账不在（进程重启恢复漏网）：录制中先抢救临时分片（铁令「已录内容一分不丢」），
                    // 救不回再回预约中；裁剪中不可续裁如实记账
                    if (t.State == RecTaskEntity.Recording && !string.IsNullOrEmpty(t.SessionTag))
                    {
                        TrySalvageCrashedSession(t, ledger);
                        if (t.State == RecTaskEntity.Done) continue;
                    }
                    t.State = t.State == RecTaskEntity.Trimming ? RecTaskEntity.Stopped : RecTaskEntity.Booked;
                    if (t.State == RecTaskEntity.Stopped) t.FailReason = "裁剪会话丢失（临时分片已清理）";
                    ledger.Persist();
                }

                // 到点起录（提前量口径）：并发上限内取最早到点任务
                var booked = ledger.All
                    .Where(t => t.State == RecTaskEntity.Booked && now >= t.StartEpoch - RecPrefs.LeadSec)
                    .OrderBy(t => t.StartEpoch)
                    .ToList();
                foreach (var t in booked)
                {
                    if (_active.Count >= RecConst.MaxConcurrent) break;   // 排队（PRD 4.6）
                    if (t.EndEpoch + RecPrefs.LagSec < now)
                    {
                        t.State = RecTaskEntity.Stopped;
                        t.FailReason = "排队超时错过录制";
                        ledger.Persist();
                        continue;
                    }
                    StartRecording(t);
                }

                RecForegroundService.Sync(_ctx, ledger);
            }
        }
        finally { Interlocked.Exchange(ref _pumping, 0); }
    }

    /// <summary>起录（PRD 4.7 失败处置：取流失败重试换源 3 次降档，仍败标记失败注明原因）。</summary>
    private void StartRecording(RecTaskEntity t)
    {
        var ledger = _ledger!;
        var cts = new CancellationTokenSource();
        _active[t.Id] = cts;
        t.State = RecTaskEntity.Recording;
        // 会话标记先落账再起录（进程中断抢救合成用）：起录后任何时刻被杀，恢复口都能按标记
        // 找到临时分片抢救成片，已录内容不再随清扫丢掉（Run#50447068886 实锤 64 分钟整批丢）
        t.SessionTag = $"rec_{DateTime.Now:yyyyMMdd_HHmmss}";
        ledger.Persist();
        RecForegroundService.Sync(_ctx, ledger);

        _ = Task.Run(async () =>
        {
            try
            {
                var storage = RecStorage.Open(_ctx) ?? throw new IOException("录制总目录未设置");
                var albumHandle = storage.EnsureAlbum(t.Album);
                // 竞速起录（老板 2026-12-11 令「录制能用的好机制可以直接用：双网协同、三备竞速，
                // 但最终留片必须单源」）：每批 ≤3 源并行试连（取票→钉档→清单就绪），谁先就绪谁独占
                // 录制，其余路即撤；冠军锁源录到停，任一时刻留片只来自单源不混片。
                // 批次换源两处：「一帧未录」阶段批次全败或冠军起录即败换下一批；录制中途锚定源持续
                // 无新分片由 reraceAsync 重竞速整段切换（Run#49486260860 实锤，已录部分保留缺口如实）。
                var tickets = AppHost.Services.GetRequiredService<ITicketGate>();
                Exception? last = null;
                // 断流不限制次数（老板 2026-12-11 令「不管是播放还是录制」）：全部批次试尽不放弃——
                // 歇一口气从头再试（竞速换源机制不变），直到节目结束时间收口；期间任务保持录制中，
                // 前台服务不撤（Run#48792501005 实锤：起录即败→任务判败→撤服务→进程冻结，换源无机会跑）
                while (DateTimeOffset.Now.ToUnixTimeSeconds() < t.EndEpoch + RecPrefs.LagSec)
                {
                    // 源解析随重试循环（闭环审查缺口三）：原口径 ResolveSourcesAsync 在循环外一次性解析，
                    // 频道映射未就绪/清单服务抖动/瞬时无源等失败直接一枪毙任务——与「断流不限制次数」
                    // 精神相悖。挪进循环内：解析失败歇 10 秒重试到节目窗收口；每轮重解析还顺带拾取
                    // 新增源（源清单是活的，首轮全死不代表整场死）
                    IReadOnlyList<SourceInfo> ordered;
                    long channelId;
                    try
                    {
                        (ordered, channelId) = await ResolveSourcesAsync(t, cts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cts.Token.IsCancellationRequested) { throw; }
                    catch (Exception resolveEx)
                    {
                        last = resolveEx;
                        Trace($"[录制] 源解析失败重试（断流不限制次数）：{resolveEx.Message}");
                        await Task.Delay(TimeSpan.FromSeconds(10), cts.Token).ConfigureAwait(false);
                        continue;
                    }
                    for (int batchStart = 0; batchStart < ordered.Count; batchStart += RecRaceStart.BatchSize)
                    {
                        var batchNo = batchStart / RecRaceStart.BatchSize + 1;
                        var batch = ordered.Skip(batchStart).Take(RecRaceStart.BatchSize).ToList();
                        Trace($"[录制] 竞速起录：第{batchNo}批 {batch.Count} 源并行试连");
                        var winner = await RecRaceStart.RaceAsync(batch, tickets, channelId, cts.Token, Trace)
                            .ConfigureAwait(false);
                        if (winner is null) { last = new IOException($"第{batchNo}批竞速全败"); continue; }
                        try
                        {
                            var headers = ParseHeaders(winner.Source.Headers);
                            // 冠军探活 UA 移交录制会话（Run#49522339354 实锤 UA 继承根因：探活 UA 与
                            // 会话 UA 不同则 ysp 签名票会话侧清单永远 403，整档 0 片——会话继承冠军
                            // 探活 UA 不再另挑；源头自带 UA 时冠军 RacerUa=null，会话沿用源头 UA）
                            var recorder = new HlsRecorder(storage, albumHandle, headers, Trace, winner.RacerUa);
                            // 同源重取票口按源绑定（Run#49328000895 实锤：svrtime 签名票约 5 分钟过期，冠军锁源后
                            // 死磕同一票址 403 到节目窗收口，50 分钟节目只录 342 秒——录制中清单连续拉不到
                            // 时同源重取新票续录，换票不换源，留片单源铁律不变；独立取票不读共享账口径不变；
                            // 中途换源后重取票口随新冠军重绑，防旧源票口把会话拉回死源）
                            Func<Task<string>> MakeRefresher(SourceInfo src) => () => RefreshTicketForAsync(src);
                            async Task<string> RefreshTicketForAsync(SourceInfo src)
                            {
                                // 换票双轨（2026-12-15 老板令「无论如何都要录制成功」）：独立优先（三备铁律口径），
                                // 独立空/败退共享票兜底——独立口被限频时共享缓存票仍新鲜可用，录制不断粮；
                                // 兜底票由录制会话锁域锚定＋分片验证把关，坏票走既有换票重试口径
                                string? fresh = null;
                                try
                                {
                                    fresh = await tickets.ResolveIndependentAsync(src, channelId, cts.Token)
                                        .ConfigureAwait(false);
                                }
                                catch (OperationCanceledException) when (cts.Token.IsCancellationRequested) { throw; }
                                catch { fresh = null; }
                                if (string.IsNullOrEmpty(fresh))
                                {
                                    try
                                    {
                                        fresh = await tickets.ResolveAsync(src, channelId, cts.Token).ConfigureAwait(false);
                                    }
                                    catch (OperationCanceledException) when (cts.Token.IsCancellationRequested) { throw; }
                                    catch { fresh = null; }
                                    if (!string.IsNullOrEmpty(fresh))
                                        Trace("[录制] 同源重取票：独立口空，共享票兜底");
                                }
                                if (string.IsNullOrEmpty(fresh)) throw new IOException("同源重取票空地址");
                                return fresh;
                            }
                            // 中途重竞速口（Run#49486260860 实锤：中转源录 13.5 分钟后分片死，原口径
                            // 「换票不换源」干等 37 分钟到收口只录 27%——锚定源持续无新分片时重竞速换健康源
                            // 整段切换；竞速分片级验证天然淘汰死源，池先剔除当前源防原样选回）
                            async Task<(string, IReadOnlyDictionary<string, string>?, Func<Task<string>>, string?)?> ReraceAsync(CancellationToken rct)
                            {
                                var pool = ordered.Where(s => !ReferenceEquals(s, winner.Source)).ToList();
                                if (pool.Count == 0) pool = ordered.ToList();
                                for (int batchStart = 0; batchStart < pool.Count; batchStart += RecRaceStart.BatchSize)
                                {
                                    var batch = pool.Skip(batchStart).Take(RecRaceStart.BatchSize).ToList();
                                    Trace("[录制] 中途重竞速：换一批源并行试连（锚定源持续无新分片）");
                                    var w = await RecRaceStart.RaceAsync(batch, tickets, channelId, rct, Trace)
                                        .ConfigureAwait(false);
                                    if (w is not null)
                                        return (w.MediaUrl, ParseHeaders(w.Source.Headers), MakeRefresher(w.Source), w.RacerUa);
                                }
                                return null;
                            }
                            var lastPersistedMin = -1L;   // 实时进度落账节流游标（显示分钟粒度）
                            var (product, bitrate, recordedSec, remuxOk, remuxErr) = await recorder.RecordAsync(winner.MediaUrl, t.StartEpoch, t.EndEpoch, cts.Token,
                                sessionTagIn: t.SessionTag,
                                onTrimStart: () =>
                                {
                                    // 进裁剪沿（2026-12-09 反馈批）：任务页「裁剪中」态亮出，停录到出产物不再黑箱
                                    t.State = RecTaskEntity.Trimming;
                                    ledger.Persist();
                                },
                                onRemuxProgress: sec =>
                                {
                                    // MP4 重封装进度（PRD 4.4 老板令修订）：任务页进度条随片推进
                                    t.TrimProgressSec = sec;
                                    ledger.Persist();
                                },
                                onProgress: sec =>
                                {
                                    // 录制中实时已录落账（Run#49217868424 实锤：RecordedSec 停录才写，
                                    // 任务页录制中恒显「已录 0 分钟」，云测「已录分片>0」断言永假）。
                                    // 按显示分钟粒度节流：逐片改内存，跨分钟才落盘——账实同步又不逐片重设精确闹钟
                                    t.RecordedSec = sec;
                                    if (sec / 60 != lastPersistedMin)
                                    {
                                        lastPersistedMin = sec / 60;
                                        ledger.Persist();
                                    }
                                },
                                refreshMediaUrl: MakeRefresher(winner.Source),
                                reraceAsync: ReraceAsync).ConfigureAwait(false);
                            if (remuxOk)
                            {
                                t.State = RecTaskEntity.Done;
                                t.FilePath = product;
                                t.FilePathIsSaf = storage.IsSaf;
                                t.BitrateBps = bitrate;
                                t.RecordedSec = recordedSec;
                                ledger.Persist();
                                Trace($"[录制] 完成：{t.Program}（{recordedSec / 60} 分钟，{bitrate / 1_000_000.0:F1}Mbps）");
                                if (RecPrefs.NotifyOnDone) RecForegroundService.NotifyDone(_ctx, t);
                            }
                            else
                            {
                                // 账实相符＋临时分片必清（2026-12-15 老板令「失败也要清理，总之临时文件必须清理」）：
                                // 合成失败如实记「已停止+失败原因」，临时分片已随会话收口删除，不再保留待重试
                                t.State = RecTaskEntity.Stopped;
                                t.FilePath = "";
                                t.BitrateBps = bitrate;
                                t.RecordedSec = recordedSec;
                                t.FailReason = $"MP4合成失败：{remuxErr}（临时分片已清理）";
                                ledger.Persist();
                                Trace($"[录制] 合成失败记失败：{t.Program} — {remuxErr}");
                            }
                            return;
                        }
                        catch (OperationCanceledException) when (cts.Token.IsCancellationRequested) { throw; }
                        catch (SourceUnavailableException ex) { last = ex; Trace($"[录制] 冠军源起录即败换下一批：{ex.Message}"); }
                    }
                    // 全部源试尽：不放弃（断流不限制次数），10 秒后回头从第一批再试
                    Trace($"[录制] 全部源试尽，10 秒后从头再试（断流不限制次数）：{last?.Message}");
                    await Task.Delay(TimeSpan.FromSeconds(10), cts.Token).ConfigureAwait(false);
                }
                throw last ?? new IOException("到节目结束未能录到任何分片");
            }
            catch (OperationCanceledException) when (cts.Token.IsCancellationRequested)
            {
                t.State = RecTaskEntity.Stopped;
                t.FailReason = "用户停止录制";
                ledger.Persist();
            }
            catch (OperationCanceledException oce)
            {
                // 非会话取消的 OCE＝HTTP 超时（TaskCanceledException 是其子类，Run#50480725243 实锤：
                // 换源后首拍超时被误标「用户停止录制」整档归零）——如实记取流失败，不冒充用户停止
                t.State = RecTaskEntity.Stopped;
                t.FailReason = $"取流失败：{oce.Message}";
                ledger.Persist();
                Trace($"[录制] 失败：{t.Program} — 取流超时（非用户停止）：{oce.Message}");
            }
            catch (Exception ex)
            {
                t.State = RecTaskEntity.Stopped;
                t.FailReason = ex.Message switch
                {
                    "空间不足" => "空间不足，录制已停止（已录部分保留）",
                    _ => $"取流失败：{ex.Message}",
                };
                ledger.Persist();
                Trace($"[录制] 失败：{t.Program} — {ex.Message}");
            }
            finally
            {
                _active.Remove(t.Id);
                cts.Dispose();
                RecForegroundService.Sync(_ctx, ledger);
            }
        }, cts.Token);
    }

    /// <summary>用户停止录制（任务管理页「停止」钮）：取消会话，已录部分保留。</summary>
    public void StopTask(string taskId)
    {
        if (_active.TryGetValue(taskId, out var cts)) cts.Cancel();
    }

    /// <summary>
    /// 进程中断抢救合成（铁令「无论如何都要录制成功完整」Run#50447068886 实锤：进程被杀后
    /// 原口径临时分片随启动清扫整批丢失，已录 64 分钟救不回）。按账本会话标记找到临时分片目录，
    /// 分片按序无损重封装出 MP4（含节目窗前后少量先连后录内容，如实注明）；救回即记完成，
    /// 救不回（无分片/合成失败）原样交回调用方走既有回退/清扫口径，临时目录照令必清。
    /// </summary>
    private void TrySalvageCrashedSession(RecTaskEntity t, RecLedger ledger)
    {
        try
        {
            var storage = RecStorage.Open(_ctx!);
            if (storage is null || string.IsNullOrEmpty(t.SessionTag)) return;
            var dir = Path.Combine(storage.TempRootPath, t.SessionTag);
            if (!Directory.Exists(dir)) return;   // 会话没落过分片：交回既有回退口径
            var segs = Directory.EnumerateFiles(dir, "*.ts").OrderBy(f => f, StringComparer.Ordinal).ToList();
            if (segs.Count == 0) return;
            var albumHandle = storage.EnsureAlbum(t.Album);
            var mp4Name = $"{t.SessionTag}.mp4";
            TsRemuxer.Remux(storage, albumHandle, dir,
                [.. segs.Select(p => (Path.GetFileName(p), 0.0))], mp4Name, null, CancellationToken.None,
                msg => Trace(msg));
            t.State = RecTaskEntity.Done;
            t.FilePath = mp4Name;
            t.FilePathIsSaf = storage.IsSaf;
            t.FailReason = $"进程中断，已抢救已录部分（{segs.Count} 片，含节目窗前后少量内容）";
            ledger.Persist();
            Trace($"[录制] 抢救合成：{t.Program} — 进程中断后从临时分片救回 {segs.Count} 片 → {mp4Name}");
        }
        catch (Exception ex)
        {
            // 抢救失败不掩盖原回退口径：分片随启动清扫收口（临时文件必清令），失败如实留痕
            Trace($"[录制] 抢救合成失败（临时分片随清扫收口）：{t.Program} — {ex.Message}");
        }
    }

    /// <summary>
    /// 历史遗留任务单次合成（2026-12-15 老板令「失败也要清理，总之临时文件必须清理」）：
    /// 旧版录制把分片+清单留在合集目录的任务，单次重跑无损重封装——成功标完成，失败如实记停止；
    /// 无论成败，分片与清单一律删除（用户可见处只留最终 MP4 或失败记录，不再留 TS）。
    /// 返回 true=清单在、已交后台处理（任务态稍后落定）；false=清单已不在（调用方按中断记账）。
    /// </summary>
    private bool TryRemuxLegacyOnce(RecTaskEntity t, RecLedger ledger)
    {
        if (!_remuxRunning.TryAdd(t.Id, 0)) return true;   // 在途：视为已接管
        var ctx = _ctx!;
        _ = Task.Run(async () =>
        {
            try
            {
                var storage = RecStorage.Open(ctx) ?? throw new IOException("录制总目录未设置");
                var albumHandle = storage.EnsureAlbum(t.Album);
                var manifestHandle = storage.FindFileHandle(albumHandle, t.FilePath)
                    ?? throw new IOException("清单已不存在（可能被删除）");
                var segs = storage.ReadM3u8Segs(albumHandle, manifestHandle);
                if (segs.Count == 0) throw new IOException("清单无分片可合成");
                var mp4Name = Path.ChangeExtension(t.FilePath, ".mp4");
                TsRemuxer.Remux(storage, albumHandle, null,
                    [.. segs.Select(s => (s.Name, s.DurSec))], mp4Name,
                    onProgressSec: sec => { t.TrimProgressSec = sec; ledger.Persist(); },
                    onTrace: Trace);
                foreach (var (name, _) in segs)
                {
                    try { var h = storage.FindFileHandle(albumHandle, name); if (h is not null) storage.DeleteFile(h); }
                    catch { /* 单分片删除失败不阻断收口（孤儿分片有管理入口兜底） */ }
                }
                try { storage.DeleteFile(manifestHandle); } catch { }
                t.FilePath = mp4Name;
                t.FilePathIsSaf = storage.IsSaf;
                t.State = RecTaskEntity.Done;
                t.FailReason = "";
                ledger.Persist();
                Trace($"[录制] 遗留合成完成：{t.Program} → {mp4Name}（分片与清单已清）");
                if (RecPrefs.NotifyOnDone) RecForegroundService.NotifyDone(ctx, t);
            }
            catch (Exception ex)
            {
                // 失败也清（2026-12-15 老板令）：分片与清单尽力删净，任务如实记停止
                try
                {
                    var storage = RecStorage.Open(ctx);
                    if (storage is not null)
                    {
                        var albumHandle = storage.EnsureAlbum(t.Album);
                        if (storage.FindFileHandle(albumHandle, t.FilePath) is { } mh) storage.DeleteFile(mh);
                        foreach (var (name, _) in storage.ReadM3u8Segs(albumHandle, t.FilePath)
                                     .Select(s => (s.Name, s.DurSec)).ToList())
                        {
                            try { var h = storage.FindFileHandle(albumHandle, name); if (h is not null) storage.DeleteFile(h); }
                            catch { }
                        }
                    }
                }
                catch { /* 清理失败不掩盖原异常：目录在用户合集，管理入口可手删 */ }
                t.State = RecTaskEntity.Stopped;
                t.FilePath = "";
                t.FailReason = $"MP4合成失败：{ex.Message}（分片与清单已清理）";
                ledger.Persist();
                Trace($"[录制] 遗留合成失败记停止：{t.Program} — {ex.Message}");
            }
            finally { _remuxRunning.TryRemove(t.Id, out _); }
        });
        return true;
    }

    /// <summary>源清单解析（与播放同源同票种）：频道名→DB id→按质量排序的源列表。
    /// 取票移到会话换源循环内（Run#48748056915 实锤：录制中源死需换源，取票须逐源重试）。</summary>
    private static async Task<(IReadOnlyList<SourceInfo> Ordered, long ChannelId)> ResolveSourcesAsync(
        RecTaskEntity t, CancellationToken ct)
    {
        if (!AppHost.Initialized) throw new IOException("服务未就绪");
        var channelId = MainPlaybackManagerChannelId(t.ChannelName) ?? throw new IOException("频道未收录");
        var sources = await AppHost.Services.GetRequiredService<ISourceService>()
            .GetSourcesAsync(channelId, ct).ConfigureAwait(false);
        // 录制自有选源排序（老板 12-11 令「播放和录制各走各的」：不与播放共用，录制保障机制独立落码）：
        // 判死源沉底（Run#48751095779 实锤：盗播死源清单 200 分片全 404，探活只看清单看不出分片死活）、
        // 质量分降序、链路序升序；分片级死活由竞速起录+冠军锁源实锤
        var ordered = sources
            .OrderBy(s => s.Status == SourceStatus.Dead ? 1 : 0)
            .ThenByDescending(s => s.QualityScore)
            .ThenBy(s => s.Priority)
            .ToList();
        if (ordered.Count == 0) throw new IOException("频道无可用源");
        return (ordered, channelId);
    }

    private static long? MainPlaybackManagerChannelId(string channelName)
    {
        // 频道名→DB id：走播放侧同款映射（ChannelIdMap），未加载时按未收录处理
        return TaoLive.App.MainPlaybackManager.ChannelIdMap.ResolveId(channelName);
    }

    private static IReadOnlyDictionary<string, string>? ParseHeaders(string? json) => HlsRecorder.ParseSourceHeaders(json);

    private static void Trace(string msg) => SessionTrace.Emit(msg);
}
