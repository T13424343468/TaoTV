// 端上播放门面（vc8 主链切换）：端壳（Phone/TV）唯一播放入口，主链全走 L3 会话层
// （SessionManager+PlaybackSession，Shim 适配层退役不留双链）。
// 端壳界面契约（vc183 口径的状态枚举/事件参数/成员面）原样保留——本门面做 L3 五态 →
// 界面三态词汇的映射，端壳界面层零改动换骨。
using TaoLive.Contracts;
using TaoLive.Model;
using L3FailoverArgs = TaoLive.Session.FailoverEventArgs;      // 端壳词汇：换线事件载荷（Shim 保留类型）
using L3FailoverNotice = TaoLive.Session.FailoverNoticeEventArgs;   // L3 换线通知载荷
using L3Manager = TaoLive.Session.SessionManager;
using L3Session = TaoLive.Session.PlaybackSession;
using UiState = TaoLive.Session.PlaybackState;                 // 端壳词汇：五态矩阵（Buffering/Reconnecting/Failed）
using L3Dispatcher = TaoLive.Session.IMainThreadDispatcher;

namespace TaoLive.App;

public sealed class MainPlaybackManager
{
    /// <summary>回主源最小连续健康数（端壳预检读数口径，Shim 常量归位）。</summary>
    public const int ReturnToPrimaryMinConsecutiveOks = 3;
    /// <summary>自愈尝试上限（端壳守卫递进读数口径）：老板 12-03 令「判据与提示同吃一个真实设置变量」——
    /// 不再写死，读会话层断流硬上限（端壳「断流重试次数」旋钮经 PushTuningToRuntime 下发，出厂 6）。</summary>
    public static int SelfHealMaxAttempts => L3Session.FatalErrorStreakCap;
    /// <summary>后台恢复重接阈值（毫秒）：后台超过此时长重接直播边缘（Shim 口径）。</summary>
    public const int BackgroundResyncThresholdMs = 10_000;
    public const int MaxRetainedSessions = 8;

    private readonly Func<L3Manager?> _l3;                 // L3 会话管理器（AppHost 就绪后非空）
    private readonly L3Dispatcher? _dispatcher;            // 事件回主线程（端壳口径）
    private readonly Action<Channel>? _onSwitchingChannel; // 换台钩子（邻台预取等端壳行为）
    private Channel? _pendingSwitch;                       // L3 未就绪期间的挂起换台
    private string? _pendingPinUrl;                        // 挂起换台的指定源（随冲账一起执行）
    private readonly Dictionary<IPlaybackSession, SessionView> _views = new();
    private readonly object _viewLock = new();

    public MainPlaybackManager(Func<L3Manager?> l3, L3Dispatcher? dispatcher = null,
        Action<Channel>? onSwitchingChannel = null)
    {
        _l3 = l3;
        _dispatcher = dispatcher;
        _onSwitchingChannel = onSwitchingChannel;
    }

    /// <summary>频道 id → 界面频道对象解析器（端壳装配：CurrentChannel 读数用；未装配返回 null）。</summary>
    public static Func<long, Channel?>? ChannelResolver { get; set; }

    /// <summary>当前会话端上视图（无在播会话返回 null，端壳按空判走默认台逻辑）。</summary>
    public SessionView? Current
    {
        get
        {
            var l3 = _l3();
            var session = l3?.Current;
            if (session is null) return null;
            lock (_viewLock)
            {
                if (!_views.TryGetValue(session, out var view))
                    view = _views[session] = new SessionView(session, l3!);
                return view;
            }
        }
    }

    /// <summary>换台/起播唯一入口（端壳口径同步签名）：L3 未就绪先挂起，就绪后由 Ready 冲账。
    /// pinUrl 指定源起播（老板令 12-02 19:2x 手动选源）：点名源行起播用，空=评分自动选。
    /// onRejected（老板令 12-04「正在看」对账）：映射已加载仍查无此台、切台被静默丢弃时回调，
    /// 端壳据此回写索引并提示；映射未挂起与正常投递不回调。</summary>
    public void SwitchTo(Channel channel, string? pinUrl = null, Action<Channel, string>? onRejected = null)
    {
        _onSwitchingChannel?.Invoke(channel);
        var l3 = _l3();
        if (l3 is null)
        {
            _pendingSwitch = channel;
            _pendingPinUrl = pinUrl;
            return;
        }
        // 整改（老板 2026-12-13 令「业务字段不当主键」）：换台投递优先挂库频道主键（DbId），
        // 台名映射只作静态兜底表频道（DbId=0，库未灌入）的过渡通道。
        var id = channel.DbId > 0 ? channel.DbId : ChannelIdMap.ResolveId(channel.Name);
        if (id is null)
        {
            // vc3 真机修 2026-12-02：映射未加载（启动早期/InitAsync 未完成）不静默丢——挂起待 Ready 冲账；
            // 映射已加载仍查无此台（订阅未同步完）：维持原口径不误投旧台
            if (channel.DbId <= 0 && !ChannelIdMap.Loaded) { _pendingSwitch = channel; _pendingPinUrl = pinUrl; }
            else onRejected?.Invoke(channel, channel.Name); // 静默丢弃补信号（老板令 12-04）：端壳对账回写，不让高亮说谎
            return;
        }
        _ = Task.Run(async () =>
        {
            try { await l3.StartOrSwitchAsync(id.Value, CancellationToken.None, pinUrl).ConfigureAwait(false); }
            catch (TaoLiveException) { /* 收口已走 Error 态事件，端壳按状态提示 */ }
            catch (Exception ex)
            {
                // 进台异常不再无声吞（Run#137 排障实锤：异常无声吞=僵尸 Loading 会话+亮牌永挂零日志），
                // 落会话日志交诊断账，端壳状态循环按失败终态收口
                TaoLive.Session.SessionTrace.Emit($"[换台] 进台异常交状态机：{ex.Message}");
            }
        });
    }

    /// <summary>手动重试（端壳口径同步签名）：当前会话当前源原样重连。</summary>
    public bool TryManualRetry(string channelId, out long retryAfterMs)
    {
        retryAfterMs = 0;
        var l3 = _l3();
        if (l3?.Current is null) return false;
        _ = Task.Run(async () =>
        {
            try { await l3.TryManualRetryAsync(CancellationToken.None).ConfigureAwait(false); }
            catch { /* 重试失败交状态机 */ }
        });
        return true;
    }

    /// <summary>守卫泵（端壳周期泵驱动）：弱灌检测等周期账。</summary>
    public void Tick() => _l3()?.Tick();

    /// <summary>强制换线（端壳只出声守卫/卡流口径）：出过画的会话升级换线不断链。</summary>
    public void ForceFailover(string reason)
    {
        var l3 = _l3();
        if (l3 is null) return;
        _ = Task.Run(async () =>
        {
            try { await l3.ForceFailoverAsync(reason, CancellationToken.None).ConfigureAwait(false); }
            catch { /* 换线失败交状态机 */ }
        });
    }

    /// <summary>后台恢复（端壳 OnResume 口径）：短后台续播，长后台重接直播边缘。</summary>
    public void ResumeAfterBackground(long pausedMs)
    {
        var l3 = _l3();
        if (l3 is null) return;
        _ = Task.Run(async () =>
        {
            try { await l3.ResumeAfterBackgroundAsync(pausedMs, CancellationToken.None).ConfigureAwait(false); }
            catch { /* 恢复失败交守卫泵 */ }
        });
    }

    /// <summary>热备（L3 单会话口径，端壳签名保留 no-op）。</summary>
    public SessionView? PrepareStandby(Channel channel) => null;
    public SessionView? Standby => null;
    public int RetainedCapacity { get; set; } = MaxRetainedSessions;
    public int ShrinkForMemoryPressure() => 0;
    public static int CapacityFor(int memoryClassMb) => memoryClassMb > 0 && memoryClassMb < 128 ? 4 : 8;
    public void Shutdown()
    {
        var l3 = _l3();
        if (l3 is null) return;
        // 定点停机（Run#137 实锤修）：退场点名「此刻在播的会话」，不交 StopAsync 停 _current——
        // 迟到的退场停机与重进台换台竞速并发时，_current 已是换台新会话，原口径把它当旧台误杀
        //（状态循环随停、竞速池随弃，界面永挂「正在连接」且全程零日志）。
        var dying = l3.Current;
        _ = Task.Run(async () =>
        {
            try { await l3.StopSessionAsync(dying, CancellationToken.None).ConfigureAwait(false); }
            catch { /* 停止失败随进程收口 */ }
        });
    }

    /// <summary>L3 就绪冲账：挂起换台补执行（AppHost 初始化完成后端壳调用一次）。</summary>
    public void Ready()
    {
        if (_pendingSwitch is { } pending)
        {
            _pendingSwitch = null;
            SwitchTo(pending, _pendingPinUrl);
            _pendingPinUrl = null;
        }
    }

    /// <summary>状态迁移事件（端壳口径：主线程派发）。</summary>
    public event EventHandler<SessionStateEventArgs>? SessionStateChanged;

    /// <summary>组合根调用：把 L3 会话事件接到端壳事件流（主线程派发，会话视图身份对齐 Current）。</summary>
    public void AttachL3(L3Manager l3)
    {
        l3.SessionChanged += (_, e) =>
        {
            void Raise()
            {
                var view = Current;   // 端壳凭视图身份对齐 Current 判当前会话
                if (view is null) return;
                SessionStateChanged?.Invoke(this, new SessionStateEventArgs(view, MapState(e.NewState)));
            }
            if (_dispatcher is { } d) d.Post(Raise);
            else Raise();
        };
    }

    /// <summary>L3 五态 → 界面五态词汇（vc183 口径）：Loading↔Buffering、Recovering↔Reconnecting、Error↔Failed。</summary>
    internal static UiState MapState(PlaybackState state) => state switch
    {
        PlaybackState.Loading => UiState.Buffering,
        PlaybackState.Recovering => UiState.Reconnecting,
        PlaybackState.Error => UiState.Failed,
        _ => (UiState)(int)state,
    };

    /// <summary>频道名 ↔ DB 频道 id 映射（种子按名灌库，界面频道对象按名解析；启动后加载缓存）。</summary>
    public static class ChannelIdMap
    {
        private static System.Collections.Generic.Dictionary<string, long> _byName = new(System.StringComparer.Ordinal);
        private static System.Collections.Generic.Dictionary<long, string> _nameById = new();
        private static bool _loaded;

        /// <summary>映射是否已加载（端壳装配读数：未加载前换台不误投）。</summary>
        public static bool Loaded => _loaded;

        /// <summary>启动后加载名→id 映射（AppHost 就绪后调用一次；失败不挡播放，换台时再试）。</summary>
        public static async System.Threading.Tasks.Task LoadAsync(TaoLive.Contracts.IChannelRepository channels, CancellationToken ct)
        {
            try
            {
                var byName = new System.Collections.Generic.Dictionary<string, long>(System.StringComparer.Ordinal);
                var nameById = new System.Collections.Generic.Dictionary<long, string>();
                int offset = 0;
                while (true)
                {
                    var page = await channels.GetPageAsync(offset, 500, ct).ConfigureAwait(false);
                    if (page.Count == 0) break;
                    foreach (var c in page)
                    {
                        var key = ChannelKey.Of(c.Name); // 全量审核 2026-12-08：三现归一口径合并提 ChannelKey
                        byName[key] = c.ChannelId;
                        nameById[c.ChannelId] = c.Name;
                    }
                    offset += page.Count;
                    if (page.Count < 500) break;
                }
                _byName = byName;
                _nameById = nameById;
                _loaded = true;
            }
            catch (Exception ex)
            {
                // vc3 真机修 2026-12-02：原静默吞——映射加载失败无任何痕迹，换台全丢查无第一手原因。
                // 落会话日志（端壳 Sink 接崩溃日志页），失败后按未加载走，换台时挂起待冲账
                TaoLive.Session.SessionTrace.Emit($"[映射] 频道映射加载失败：{ex.Message}", detail: true);
            }
        }

        /// <summary>按界面频道名解析 DB 频道 id（归一口径同种子：去空格大写）；未加载返回 null。</summary>
        public static long? ResolveId(string name)
        {
            if (!_loaded) return null;
            return _byName.TryGetValue(ChannelKey.Of(name), out var id) ? id : null; // 全量审核 2026-12-08：归一口径合并提 ChannelKey
        }

        /// <summary>按 DB 频道 id 反查台名（CurrentChannel 解析链第一环）；未加载返回 null。</summary>
        public static string? ResolveName(long id)
            => _loaded && _nameById.TryGetValue(id, out var name) ? name : null;
    }
}

/// <summary>端壳版状态事件载荷（Shim 同名类型退役后由门面供给，签名逐字口径）。</summary>
public sealed class SessionStateEventArgs(SessionView session, UiState state) : EventArgs
{
    public SessionView Session { get; } = session;
    public UiState State { get; } = state;
}

/// <summary>
/// 会话端上视图：L3 会话 → 端壳消费成员面（CurrentChannel/CurrentEndpoint/挂面/换线/读数）。
/// 身份对齐：同一 L3 会话返回同一视图实例（端壳凭引用判当前会话）。
/// </summary>
public sealed class SessionView
{
    private readonly IPlaybackSession _session;
    private readonly L3Manager _l3;

    internal SessionView(IPlaybackSession session, L3Manager l3)
    {
        _session = session;
        _l3 = l3;
        if (session is L3Session p)
        {
            p.LineAdvanced += OnLineAdvanced;
            p.WeakFillDetected += OnWeakFill;
        }
    }

    /// <summary>底层 L3 会话（门面身份对账用）。</summary>
    internal IPlaybackSession Session => _session;

    public long ChannelId => _session.ChannelId;
    public UiState State => MainPlaybackManager.MapState(_session.State);
    /// <summary>当前界面频道对象（经频道解析器装配；未装配或库中无此台返回 null）。</summary>
    public Channel? CurrentChannel => MainPlaybackManager.ChannelResolver?.Invoke(_session.ChannelId);
    /// <summary>当前线源端点（端壳读数/归因口径）：L3 源快照 → 界面端点模型映射。</summary>
    public SourceEndpoint? CurrentEndpoint => _session.CurrentSource is { } s ? ToEndpoint(s) : null;
    public SourceInfo? CurrentSource => _session.CurrentSource;

    /// <summary>真实上屏端点（整改红3，2026-12-09 老板令）：首帧沿记、停装沿清——正播金字/列表高亮读此账，装载不虚标。</summary>
    public SourceEndpoint? OnScreenEndpoint => _session.OnScreenSource is { } s ? ToEndpoint(s) : null;
    public int LineCount => _session is L3Session p ? p.LineCount : 0;
    public int CurrentLineIndex => _session is L3Session p ? p.CurrentLineIndex : 0;
    /// <summary>最近一次内核缓冲水位读数（毫秒；读数泵直读，边沿更新与 Shim 同口径）。</summary>
    public long BufferedStockMs => _session is L3Session p ? p.BufferedStockMs : 0;
    /// <summary>自愈尝试读数（端壳守卫递进口径）：L3 记真实换线次数。</summary>
    public int SelfHealAttempts => _session is L3Session p ? p.FailoverCount : 0;
    public int FailoverCount => _session is L3Session p ? p.FailoverCount : 0;
    /// <summary>开画闸放行读数（vc160 刀②④口径）：出过画或已有水位读数=攒流期已过。</summary>
    public bool StartupGateOpened => _session is L3Session p && p.StartupGateOpened;
    /// <summary>出画账透传（绿点重建恢复 2026-12-09）：壳重建后圆点对账用——出过画且在播即翻绿。</summary>
    public bool EverDrawn => _session is L3Session p && p.EverDrawn;
    /// <summary>最近内核错误是否内部渲染类（判死改真）：失败终态沿健康账红叉分诊读数。</summary>
    public bool LastFaultInternal => _session is L3Session p && p.LastFaultInternal;
    /// <summary>底层播放内核（端壳诊断口：类型判别/扩展能力经此取用）。</summary>
    public IPlayerKernel? Kernel => _session is L3Session p ? p.Kernel : null;

    /// <summary>换线通知（端壳词汇：Shim Failover 事件口径归位，载荷经端点模型映射）。</summary>
    public event EventHandler<L3FailoverArgs>? Failover;
    /// <summary>弱灌检测（端壳词汇：Shim WeakFillDetected 事件口径归位）。</summary>
    public event EventHandler<SourceEndpoint>? WeakFillDetected;

    private void OnLineAdvanced(object? sender, L3FailoverNotice e)
    {
        try
        {
            Failover?.Invoke(this, new L3FailoverArgs(
                e.From is { } from ? ToEndpoint(from) : null!,
                ToEndpoint(e.To), e.Attempt, e.Reason));
        }
        catch { /* 通知失败不拖垮换线 */ }
    }

    private void OnWeakFill(object? sender, SourceInfo source)
    {
        try { WeakFillDetected?.Invoke(this, ToEndpoint(source)); }
        catch { /* 通知失败不拖垮守卫泵 */ }
    }

    /// <summary>L3 源快照 → 界面端点模型（Url/Kind=web?Web:Cdn/Weight=质量分/Ticket=取票方式映射/Label=源名字）。</summary>
    internal static SourceEndpoint ToEndpoint(SourceInfo s) => new(
        s.Url,
        string.Equals(s.SourceType, "web", StringComparison.OrdinalIgnoreCase) ? SourceKind.Web : SourceKind.Cdn,
        (int)s.QualityScore,
        ParseTicketKind(s.TicketKind),
        s.Label);

    /// <summary>ticket_kind 字符串 → 端点取票方式枚举（与 TicketGateAdapter 同口径，未登记按 direct）。</summary>
    internal static SourceTicketKind ParseTicketKind(string? kind) => kind?.ToLowerInvariant() switch
    {
        "ysp_ckey" => SourceTicketKind.YspCkey,
        "cztv_page" => SourceTicketKind.CztvPage,
        "gzstv_referer" => SourceTicketKind.GzstvReferer,
        "kankan_sign" => SourceTicketKind.KankanSign,
        "nmtv_table" => SourceTicketKind.NmtvTable,
        "gxtv_table" => SourceTicketKind.GxtvTable,
        "jstv_sign" => SourceTicketKind.JstvSign,
        "pending_fix" => SourceTicketKind.PendingFix,
        _ => SourceTicketKind.Direct,
    };

    /// <summary>挂面（端壳 TextureView/SurfaceHolder 出画口）：走内核 AttachSurface。</summary>
    public void AttachSurface(IntPtr surfaceHandle)
    {
        if (_session is L3Session p) _ = p.AttachSurfaceAsync(surfaceHandle);
    }

    /// <summary>摘面：走内核 DetachSurface。</summary>
    public void DetachSurface(bool clearHandle = true)
    {
        if (_session is L3Session p) _ = p.DetachSurfaceAsync();
    }

    /// <summary>强制换线（端壳只出声守卫/卡流口径）：出过画的会话升级换线不断链。</summary>
    public void ForceFailover(string reason)
        => _ = Task.Run(async () =>
        {
            try { await _l3.ForceFailoverAsync(reason, CancellationToken.None).ConfigureAwait(false); }
            catch { /* 换线失败交状态机 */ }
        });

    /// <summary>指定线序号的源端点（端壳备源列表/换线预览读数；越界返回 null）。</summary>
    public SourceEndpoint? PeekQueueEndpoint(int index)
        => _session is L3Session p && p.PeekSourceAt(index) is { } s ? ToEndpoint(s) : null;

    /// <summary>手动换线（端壳备源列表点选/只出声守卫递进）。</summary>
    public void SwitchLine(int endpointIndex)
        => _ = Task.Run(async () =>
        {
            try { await _l3.SwitchLineAsync(endpointIndex, CancellationToken.None).ConfigureAwait(false); }
            catch { /* 换线失败交状态机 */ }
        });

    /// <summary>按 URL 换线（老板令 12-02 19:2x 手动选源）：列表点选源行按地址定位，找不到不动。</summary>
    public void SwitchToUrl(string url)
        => _ = Task.Run(async () =>
        {
            try
            {
                if (_session is L3Session p) await p.SwitchToUrlAsync(url, CancellationToken.None).ConfigureAwait(false);
            }
            catch { /* 换线失败交状态机 */ }
        });

    /// <summary>同源重建（端壳零帧守卫/手动重试口径）：当前源原样重连不推进队列。</summary>
    public void RebuildSameSource(string reason)
        => _ = Task.Run(async () =>
        {
            try { await _l3.TryManualRetryAsync(CancellationToken.None).ConfigureAwait(false); }
            catch { /* 重建失败交状态机 */ }
        });

    /// <summary>画面故障（端壳只出声守卫口径）：升级换线不断链。</summary>
    public void NotifyVideoFault(string detail)
        => _ = Task.Run(async () =>
        {
            try { await _l3.ForceFailoverAsync($"画面故障：{detail}", CancellationToken.None).ConfigureAwait(false); }
            catch { /* 换线失败交状态机 */ }
        });

    /// <summary>卡流（端壳停滞信号口径）：断流提前静默重连（老板 2026-12-08 令）——帧停沿同源换票
    /// 重连不换线，重连后统一闸攒满 7 秒再上屏；封顶 2 次升级换线（会话层既有口径）。</summary>
    public void NotifyVideoStall()
        => _ = Task.Run(async () =>
        {
            try { await _l3.StallSilentRebuildAsync("卡流", CancellationToken.None).ConfigureAwait(false); }
            catch { /* 重连失败交状态机 */ }
        });

    /// <summary>平滑可疑（实测账打点，L3 不主动换线——Shim 口径保留）。</summary>
    public void NotifySmoothnessSuspect() { }

    /// <summary>暂停音画（端壳切后台口径）：内核暂停，缓冲照常攒。</summary>
    public void PausePlayback()
    {
        if (_session is L3Session p) _ = p.Kernel.PauseAsync(CancellationToken.None);
    }

    /// <summary>后台恢复（端壳 OnResume 口径）：短后台续播，长后台重接直播边缘。</summary>
    public void ResumeAfterBackground(long pausedMs)
        => _ = Task.Run(async () =>
        {
            try { await _l3.ResumeAfterBackgroundAsync(pausedMs, CancellationToken.None).ConfigureAwait(false); }
            catch { /* 恢复失败交守卫泵 */ }
        });

    public bool IsForeground { get; set; } = true;
    public System.TimeSpan OpenTimeout { get; set; } = System.TimeSpan.FromSeconds(12);
    public void ReorderQueueWinnerFirst(int winnerIndex) { /* L3 队列序由质量分排序，端壳重排钩子退役 */ }
    public void NotifyBackupWaterReady(SourceEndpoint endpoint) { /* 热备水备口径随单会话退役 */ }
}
