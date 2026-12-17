using System;
using System.Collections.Generic;
using System.Linq;
using Android.App;
using Android.Animation;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Runtime;
using Android.Text;
using Android.Views;
using Android.Widget;
using Microsoft.Extensions.DependencyInjection;
using TaoLive.App;
using TaoLive.Catalog;
using TaoLive.Foundation;
using TaoLive.Model;
using TaoLive.Players;
using TaoLive.Session;
using TaoLive.Session.Standby;
using TaoAura.Video;

namespace TaoLive.Tv;

/// <summary>
/// 电视端主入口（2.0 W5 接线 + vc53 界面整套搬运 2026-11-15 老板真机令）：
/// 界面视觉与交互照 vc53——全屏视频垫底、半透明水墨抽屉盖画面、亮度自适应、
/// 真实台标列表（无台标=首字占位）、五分类页签、底部节目单、顶部信息条、起播亮牌、水墨退出弹窗。
/// 底层保留 2.0 事件/会话架构（PlaybackSessionManager + ExoPlayer 内核 + SurfaceView 挂面），
/// 即「vc53 的皮，2.0 的骨」。操作逻辑：菜单键呼/收抽屉、上下换台、左右切页签、确认收藏、频道号直达。
/// </summary>
[Activity(Label = "TaoLive", MainLauncher = true, Exported = true,
    LaunchMode = LaunchMode.SingleTask,
    ScreenOrientation = ScreenOrientation.Landscape,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.KeyboardHidden)]
[IntentFilter(new[] { Intent.ActionMain },
    Categories = new[] { Intent.CategoryLauncher, Intent.CategoryLeanbackLauncher })]
public partial class MainActivity : Activity
{
    private IServiceProvider _services = default!;
    private MainPlaybackManager _manager = default!;
    private static MainPlaybackManager? _processManager;
    private static TaoLive.Contracts.IPlayerKernel? _processKernel;
    private IReadOnlyList<Channel> _channels = DbChannelCatalog.Snapshot; // 库灌快照优先（预置库随包毫秒级落位，点火完成即换表）；订阅新收录频道并入后整体替换（表尾追加，编号顺延不变号）

    private FrameLayout _root = default!;
    private LinearLayout _listPage = default!;
    private ListView _list = default!;
    private FrameLayout _playerPage = default!;
    private readonly List<TextView> _tabViews = new();
    private LinearLayout? _tabRow; // 页签行整行引用（老板 2026-12-04 真机照片令：估宽口径漂移致末签被截，改实测行宽兜底）
    private ListTabs.Tab _tab = ListTabs.Tab.All;
    private long _healthLastAtMs;
    private readonly SwitchDebouncer _debouncer = new();
    private SurfaceView _videoView = default!; // 视频载体（12-13 顿感根治令）：SurfaceView 独立硬件层直通显示，出画快节奏稳；半透明面板照常透出视频（高透不丢）
    // 读数空值根因修复（2026-12-11 排查令）：内核事件账随内核走（进程级静态账），壳只读——
    // 原实例字段被进程级 once-block 闭包钉死首个壳，Activity 重建后新壳账本恒零=读数恒「—」。
    private static int _videoW; // 视频真实宽高（老板 2026-12-02 令接线）：内核探得即记账，换台清零回落 16:9（账随内核走，重建不孤儿）
    private static int _videoH;
    private Surface? _textureSurface; // 自建 Surface（Holder 面就绪后创建，生命周期归壳层）
    private TextView _toast = default!;
    private TextView _emptyState = default!;
    private readonly TaoLive.Session.NetGuard _netGuard = new();
    private readonly Handler _main = new(Looper.MainLooper!);
    private bool _onPlayerPage;
    private static bool _surfaceAttachConfirmed; // 挂面守卫：本台输出面已确认出画（帧节拍/首帧沿置真，换台/换面清零；账随内核走，新壳对账置假待新面确认）
    private long _surfaceGuardSinceMs = System.Environment.TickCount64; // 挂面守卫：起算时刻（换台/换面重置，满窗未见出画即补挂）
    private int _attachTriesStateEdge, _attachTriesShowPlayer, _attachTriesTexture; // 挂面守卫取证：三挂面沿尝试计数（与手机同口径）
    private bool _listOpen; // vc53 抽屉口径：抽屉开着=列表键位，画面在面板下继续
    private int _currentIndex;
    private string _digits = "";
    private Java.Lang.Runnable? _digitCommit;
    private bool _watchdogRunning;
    private bool _watchdogStopped;
    private static long _lastVideoFrameAtMs;   // #75 音画同出兜底：最近一次视频帧单调时刻（0=尚未出过帧；账随内核走，重建不孤儿）
    private static int _stallRebuildCount;     // #75：同源快速重建连续计数（有帧即清账，2 次封顶切线路；账随内核走）
    private int _silentReviveCount;     // 断流终态静默续命计数（老板令 2026-12-03：出画后有水断流内部代点「立即重试」；Playing/换台清账，封顶对齐「断流重试次数」旋钮）
    private static int SilentReviveCap => MainPlaybackManager.SelfHealMaxAttempts; // 与判据/提示同账：断流重试次数旋钮（默认不限制，哨兵 0=不封顶）
    private long? _failoverAtMs; // 换源黑屏埋点账（黑屏镜黄④）：换源起点 → Playing 出画恢复时长落运行台账
    private string? _lastSwitchLoggedId; // 换台落账去重（同台连续 Playing 只记一笔）
    // —— 画质档位（接线4，老板 2026-12-02 令「按源设置」）：按源记账 + 智能档账本 ——
    private BitrateCapStore? _bitrateCaps;
    private string? _bitrateCapKey;                  // 当前已套上限的源键（换源即重查账，泵内对账）
    private static readonly Dictionary<string, SmartBitrate> _smartBitrates = new(StringComparer.Ordinal); // 智能账按源留存（回台续账；账随内核走，重建不孤儿）
    private static SmartBitrate? _smartBitrate;             // 当前源的智能账（手动档=null，手动优先；账随内核走）

    // —— 将死先知（老板 2026-12-06 令「没断就先动」，与 Phone 同步）：水位斜率持续走负且按当前斜率
    //    即将见底，先把下一条备线票焐热（走既有 WeakFill 同路：焐票+灌水，不切线不动画面）——
    //    重连从「死了再救」变「无缝换轨」。斜率回正或水位回升即收账，一集只发一班车。 ——
    private readonly long[] _slopeWater = new long[12]; // 斜率观测窗：12 拍 × 3 秒 ≈ 36 秒
    private long _slopeWaterCount;                      // 已落账拍数（环形未满前顺序填）
    private long _slopeHead;                            // 环形写指针
    private long _slopePrewarmAtMs;                     // 上一班预热发车时刻（一集只发一班）
    private bool _slopeEpisodeOpen;                     // 斜率预警episode在办（水位回正收账）
    private Java.Lang.Runnable _toastHide = default!;
    // 文案矩阵单点（方案书 v2.4 §25）：失败终态空态文案常量 + 长播无源退级提示账
    private const string EmptyStateText = "信号中断，正在自动重试\n按 OK 重试 · 菜单键选台";
    private Java.Lang.Runnable _emptyHintTick = default!; // 退级提示节拍（ShowEmptyState 起、HideEmptyState 撤）
    private long _emptyStateAtMs;               // 空态起点（单调钟，分钟级即可）
    private readonly CntvEpgClient _epg = new();
    private HashSet<string> _favorites = new();
    // 收藏账跨线程快照（vc84 首轮交叉审查修）：PrecheckQueue 在调度泵线程读收藏，
    // HashSet 非线程安全——主线程变更后重发布不可变快照，泵线程只读快照引用，不碰工作集。
    private volatile HashSet<string> _favoritesView = new();
    private readonly FavoriteStore _favStore = new(); // 收藏顺序（vc53 排序模式口径）
    private bool _sortMode;      // 收藏排序状态机（v1.0.8 第14项）：列表内长按确认进入，退出恢复默认键位
    private Channel? _sortChannel;
    private readonly List<string> _sortBackup = new(); // 整改：排序备份随顺序账挂 Id 主键
    private static bool _precheckEnabled = true; // vc105 老板令：以 93 为基线——预检握手+预热入口接回（vc101 拆除令被「以93为基线」覆盖），读盘持久化恢复；

    /// <summary>开机全表备货避让节拍（老板批 2026-11-16 第③条·避让）：先让预检探出默认台/收藏台首批绿点，备货再上路。</summary>
    private const int BootWarmAllGraceMs = 3 * 60 * 1000;
    private const int BootWarmLastGraceMs = 2 * 1000; // 刀四：上次台开机预热延后（先让首帧/首批绿点落，共车道让路）
    // #15 改静态：进程级 once-block 里的换台预取闭包读它，不能钉在首个壳上
    private ChannelPrecheck _precheck = default!;
    private QualityHealthStore _qualityBook = default!; // 实测账（vc85 两本账之二）：排序合成与微卡/盲区记账同源
    private TicketResolver _resolver = default!;
    private WatchTimeLedger _watchLedger = default!;         // 观看时长账本（刀三）：进程级实例，每壳接回
    private SwitchAffinityLedger _affinityLedger = default!; // 换台亲和账本（优化5）：进程级实例，每壳接回
    private static Task _watchLedgerLoad = Task.CompletedTask; // 账本后台载入任务（五项之3）：开机链取常看 TOP1 前必等
    private long? _watchSinceMs;                             // 在看起算点（TickCount64）：Playing 起算，封账即记
    private string? _watchEpgKey;                            // 在看台 EpgKey（账本一格一台）
    private System.Threading.CancellationTokenSource? _precheckCts;

    // ---- 真机反馈批#15：显示大小换档原地换皮 —— 服务图/会话/内核进程级常驻，Recreate 不再断流 ----
    // 换档旧路径 Recreate() 整个 Activity 推倒重建，播放会话跟着销毁重建、重新取流（真机实锤「切尺寸重连」）。
    // 改造：服务图只建一次（进程级），会话管理器/内核跨 Recreate 存活；新 Activity 只重挂界面与新 Surface，
    // 内核回调统一经静态壳引用（Shell）路由到当前实例。当前台、热备、健康账全都不动，画面不闪不断。
    private static IServiceProvider? _processServices;
    private static TicketResolver? _processResolver;
    private static WatchTimeLedger? _processWatchLedger; // 观看时长账本（刀三）：进程级一本账，跨 Recreate 存活
    private static SwitchAffinityLedger? _processAffinityLedger; // 换台亲和账本（优化5）：进程级一本账，预取按观看习惯加权
    private static int _prefetchSeq;                        // 邻台预取代数：换台即换代（进程级：预取任务可能跨 Recreate 存活）
    private static Channel? _prefetchPending;               // 邻台预取待办台：换台即换代换台，Work 执行时读最新（快速连切只取最后一代）
    internal static MainActivity? Shell;                    // 进程级壳引用：内核/会话回调统一指向当前实例
    private static EventHandler<FailoverEventArgs>? _failoverRelay; // 换源回调转接器：进程级唯一（幂等 -=/+=），换壳不双收
    private static EventHandler<SourceEndpoint>? _weakFillRelay; // 灌速探针转接器（vc89）：弱线起播期后台焐热备线票，换壳不双收
    // vc86 C 预检对齐（老板令 F4 拍板）：5s→8s——内核连接超时 12s/读超时 15s 已放宽，预检先行超时
    // 会把「慢而通」的源探成死票错标；8s 与死循环方案 F4 预检超时对齐，慢源不再被预检抢杀
    private static readonly HttpClient PrecheckHttp = new() { Timeout = TimeSpan.FromSeconds(8) };

    // ---- vc82 统一调度器（方案三，老板拍板单开工程）：后台各路活全部登记排班，自跑循环退役 ----
    // 排班归调度器（谁先谁后、轮次串行），车道纪律由各路活内部逐请求自过（绝不并发）——两层职责正交互为保险。
    private static TaoLive.Scheduler.BackgroundScheduler? _scheduler;

    // ---- vc53 界面搬运：亮牌 / 底部节目单 / 水墨退出弹窗 ----
    private FrameLayout _loadingPanel = default!;
    private TextView _loadingText = default!;
    private int _loadingSeq;                 // 亮牌代数：换台即换代，旧牌绝不再亮
    private bool _veilAwaitingReveal;        // 换台遮罩待真实出画（真机反馈批#11 续修：Ready≠出画）
    private int _veilSeq;                    // 遮罩代数：迟到的撤牌只撤自己那一代（快速连切防串）
    private Java.Lang.Runnable? _veilCountdown; // 真机反馈批#16：出画倒计时句柄（换台/出画即作废）
    private string? _veilChannelName = "";   // #16：倒计时文案台名（#73 修：失败终态清空可空）
    private long _switchAtMs;                // #16：本台切换起点（出画耗时账起点）
    private static double RevealEtaMs = 3000; // #16：出画耗时指数均值（进程级自校准，倒计时基准）
    private LinearLayout? _epgPanel;
    private TextView? _epgMarquee;   // 顶部单行跑马灯（2026-12-13 老板令·原型09：节目单条挪顶部）
    private string? _epgNextText;    // 接下来一档文案（HH:mm 节目名，原型09 改一档）
    private string? _epgChannelName; // 行首台名（换台台名顶条闪现退役并入行首）
    private TextView? _waterLevelText;       // 老板令 2026-11-16：列表页头「实时水位:XX秒」——当前会话内核攒着还没播的量
    private TextView? _countText;            // 库灌换表批（老板 2026-12-04 令）：页头「共N路」随换表刷新（初始表→库灌全量表）
    private bool _epgHasData;                // 当前台拉到过节目单（抽屉收起后据此重新亮出）
    private bool _epgBarActive;              // 跑马灯内容在班（换台清场置 false，数据到沿 ShowEpgBar 置 true）
    private int _epgSeq;                     // 节目单代数：换台即作废旧拉取
    private bool _epgMarqueeRunning;         // 滚动泵在班
    private float _epgScrollX;               // 当前滚动偏移（文本更新不动它=不重置滚动位置）
    private long _epgScrollLastMs;           // 滚动泵上一拍时刻
    private ValueAnimator? _epgScrollAnim;   // 滚动属性动画（性能优化 2026-12-16：16ms 自管 tick 改系统属性动画，vsync 对齐驱动）
    private const int EpgMarqueeTickMs = 16;
    private const float EpgMarqueeSpeedDp = 72f; // 匀速滚动速度（dp/秒）
    private const float EpgMarqueeGapDp = 48f;   // 滚出左边到从右边重进的间歇
    private string? _epgFlashText;               // 提示闪现占位（胶囊并入：闪现期文本归提示所有）
    private long _epgFlashUntilMs;               // 提示闪现到期时刻
    private AlertDialog? _exitDialog;        // 退出确认（v1.0.9 用户拍板，vc22 水墨浮层样式）
    private TextView? _exitNo;
    private TextView? _exitYes;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        // 持久化设置（vc53 口径）：UI 缩放档 + 后台预热开关 + 进阶调优旋钮，启动装载
        //（缩放档须在 BuildRoot 前就位，全套令牌按档位重算）
        _prefs = GetSharedPreferences("taolive_prefs", FileCreationMode.Private)!;
        // 精简版引擎装配（老板 2026-12-07 令「以最新常规版来做」，电视端同步手机）：音画质引擎接回播放链路，
        // 纯杜比/HDR 映射，零 AI 零 NPU；装配任何异常只落日志回直出，不挡启动。
        AuraWiring.Attach(this, _prefs!);
        UiScale.Factor = _prefs.GetFloat("ui_scale", 17f / 36f); // #77 档位重定：默认中档=17sp
        // #69 屏宽自适应令：以屏宽长边对 1920px 基准定标（老板 1080p 电视=1:1，中档 28/22/18 逐字一致）；
        // 更宽的屏整体放大、更窄的屏整体缩小，档位照常叠加——写死必有跨屏兼容问题（老板令）。
        UiScale.ScreenScale = Math.Max(Resources!.DisplayMetrics!.WidthPixels, Resources.DisplayMetrics.HeightPixels) / 1920f;
        // 收口批④开关合流：预热与预检共车道只留预检开关，预热（开机全量预热+换台邻台预取+开机默认台焐热）
        // 一律随 _precheckEnabled 同起同停——两个开关管同一条车道必出一个死开关（方案书收口批④原文）。
        // vc105 老板令：以 93 为基线——读盘复活恢复（默认开），vc101 硬关口径作废。
        _precheckEnabled = _prefs.GetBoolean("precheck_enabled", true);
        // 内置订阅源库（老板 2026-11-26 拍板「只做内置订阅」）：载入落盘档案；开关默认关，开了才拉合集
        SubscriptionSourceStore.Shared.Load(FilesDir!.AbsolutePath);
        SubscriptionSourceStore.Reporter = msg => Android.Util.Log.Info("TaoLive", msg);
        // 默认开令迁移（老板 2026-12-04 令「所有开关默认都开启的你要确认好」）：旧版默认关曾写档
        // false 的，升级后一次性纠正为开；迁移只跑一次，此后显式关闭照常尊重（与手机端一比一）
        if (!_prefs.GetBoolean("migrated_switches_default_on", false))
        {
            _prefs.Edit()?.PutBoolean("multisource_boost", true)?.Apply();
            _prefs.Edit()?.PutBoolean("sub_enabled", true)?.Apply();
            _prefs.Edit()?.PutBoolean("migrated_switches_default_on", true)?.Apply();
        }
        // 多源叠加加速总闸读档（定稿条 1，老板 2026-12-03 拍板；同日电视端同步令）：默认开
        // （默认开令 2026-12-04 重申）；电视无蜂窝，接 WiFi 内多源竞速（会话层 ResolveFeedUrlAsync 按总闸路由共享水代理）
        SharedSegmentLibrary.MasterEnabled = _prefs.GetBoolean("multisource_boost", true);
        // 双通道竞速（老板 2026-12-03 拍板「网线主路+WiFi 辅路」）：网线走系统默认路由不动，
        // WiFi 辅路套接字显式绑 WiFi 网，两条物理通道一起拉流；进程级一份，守卫泵喂水位账
        _wifiAssist = new WifiAssist(() => _manager.Current?.CurrentSource,
            SharedSegmentLibrary.Shared);   // 进程级共享库：主画面取水、三备进水、WiFi 辅路进水同吃一本账
        // 双网抢水端壳钩子（老板 12-10 深夜口述令 12「电视端双网常驻」）：三备池 net1 路接 WiFi
        // 绑定抓取器（以太走默认路由做主网，WiFi 做第二网），常驻放行不受 7 秒闸限（TV 无 CellularAssist）。
        // 票种源 net1 无第二取票口不起路（令 7 防盗链绑 IP，池侧口径）。
        TaoLive.Session.Standby.StandbyNetworkHooks.Provider = () => new TaoLive.Session.Standby.StandbyNetworkHooks
        {
            SecondNetFetcherFactory = _ => WifiAssist.CreateBoundFetcher().Fetcher,
            SecondNetAllowed = _ => WifiAssist.WifiNetworkOnline,
        };
        // 日志瘦身令 2026-12-06：换台耗时埋点撤线（正常流水不落账）
        _subEnabled = _prefs.GetBoolean("sub_enabled", true); // 默认开令 2026-12-04 重申：与手机端一比一
        // 引擎装配（电视版 AI 落地批 2026-12-04，老板令「电视版Ai版落地，功能全面对齐手机端」）：
        // 会话层台账出口先接再装配（2026-12-04 装载排查批，电视端同步手机）：
        // 出口后接会丢装载失败原因——真机日志只有「内核未装载」没有失败原因行，就是这条竞态
        TaoLive.Session.SessionTrace.Sink = m => CrashNet.Record(m);
        // 常规版回 vc26 口径（老板 2026-12-05 令「对比VC26」）：摘引擎装配——vc26 无引擎，解码器直出
        // 真机实证正常；引擎渲染链真机对角裁切实锤，且 [Aura] 日志被老板指为 AI 残留。
        // 内核 VideoSinkFactory 不注入=挂点工厂恒空=解码器直出，与 vc26 渲染路径同口径。
        // 启动错峰（老板令「拉源避开播放」）：开机先让预热/断点回看跑稳，90s 后再拉源；届时若在播照旧挂起
        if (_subEnabled)
            new Handler(Looper.MainLooper!).PostDelayed(
                () => { if (_subEnabled) KickSubscriptionRefresh(startup: true); }, SubStartupDelayMs);
        AdvancedTuning.Apply(
            _prefs.GetInt("adv_fail_gate", AdvancedTuning.DefaultFailGate),
            _prefs.GetInt("adv_reprobe_min", 5) * 60_000L,
            AdvancedTuning.DefaultListCacheSec, // 清单缓存旋钮已删（接线9）：固定出厂默认
            _prefs.GetInt("adv_retry_base_sec", 120) * 1000L,
            AdvancedTuning.DefaultRetryMaxMs, // 重试封顶残留键已清（接线9）：固定出厂默认
            _prefs.GetInt("adv_prefetch_sec", AdvancedTuning.DefaultPrefetchWindowSec), // #67 库存档旋钮
            _prefs.GetInt("adv_live_lag_sec", AdvancedTuning.DefaultLiveLagSec), // 落后目标旋钮（老板令 2026-11-16）
            _prefs.GetInt("adv_failover_cap", AdvancedTuning.DefaultFailoverCapPerMin), // 防快切闸第 7 旋钮（老板 2026-11-17 拍板接通）
            _prefs.GetInt("adv_starve_probe_s", AdvancedTuning.DefaultStarveProbeSec), // 统一发令处饥饿阈值（老板 2026-12-02 拍板加旋钮）
            _prefs.GetInt("adv_starve_preheat_s", AdvancedTuning.DefaultStarvePreheatSec),
            _prefs.GetInt("adv_state_loop_ms", AdvancedTuning.DefaultStateLoopTickMs), // 状态循环两判据读档（老板 12-11 令「有旋钮的必须用旋钮值」；装载推进线已按令摘除）
            _prefs.GetInt("adv_heal_ms", (int)AdvancedTuning.DefaultDrawnNoFrameHealMs));
        AdvancedTuning.ApplyBuffer( // 缓冲三档读档（老板令 2026-12-01）：起播/播放中/上限接进内核
            _prefs.GetInt("adv_buf_start_ms", (int)AdvancedTuning.DefaultStartWatermarkMs),
            _prefs.GetInt("adv_buf_ongoing_ms", (int)AdvancedTuning.DefaultOngoingWatermarkMs),
            _prefs.GetInt("adv_buf_max_ms", (int)AdvancedTuning.DefaultMaxBufferMs));
        PushTuningToRuntime(); // 旋钮下发 L3（老板 2026-12-02 令「没接线的全部接线」）：防快切闸/弱灌线/饥饿阈值/状态循环两判据
        CrashNet.Install(); // 未捕获异常先落日志再放行（崩溃日志页可查可清）

        // 真机反馈批#15：进程级壳引用先立（内核/会话回调经它路由到当前实例）
        Shell = this;
        _resolver = _processResolver ??= new TicketResolver(); // 取票缓存进程级共享，Recreate 不丢
        TicketResolver.CacheDirPath = FilesDir!.AbsolutePath; // 方案⑥：取票缓存落盘持久化（跨进程重启续用；惰性载入，未设=null 停用）
        // 观看时长账本（刀三）：进程级一本账跨 Recreate 存活；挂账即载入历史账（损坏按零账，画像不挡播放）
        // 秒开即用（2026-12-02 令·五项之3）：载入挪后台——OnCreate 主线程不再同步读盘，
        // 开机链取常看 TOP1 前先 await 载入完成（_watchLedgerLoad）
        _watchLedger = _processWatchLedger ??= new WatchTimeLedger(FilesDir!.AbsolutePath);
        _watchLedgerLoad = _watchLedger.LoadAsync();
        // 换台亲和账本（优化5）：进程级一本账跨 Recreate 存活，载入后台跑（预取不挡播放）
        _affinityLedger = _processAffinityLedger ??= new SwitchAffinityLedger(FilesDir!.AbsolutePath);
        _ = _affinityLedger.LoadAsync();
        var resolver = _resolver;
        // vc69 坏票不自焚：坏票轮换归 L3 取票闸（TicketGateAdapter→ReissueAsync），壳层静态委托退役
        // vc87 票据热轮换：内核级换票语义已收编缓存层 TicketManager（M3 删码，旧竞速/换票壳退场），
        // 换票走缓存层统一实现，壳层不再接静态委托

        // 服务图进程级只建一次：会话管理器/内核跨 Recreate 存活（#15 原地换皮的核心——
        // 换档旧路径 Recreate 把播放会话连带销毁，重新取流=真机「切尺寸重连」）
        if (_processServices is null)
        {
        // 新底层组合根点火（加速令 2026-12-01）：建库+灌内置台单+装配 L0~L4 服务图，后台跑不挡起播；
        // 内核工厂给新底层 IPlayerKernel（Kernel.Android 实现）——vc8 主链切换：内核进程级单实例，
        // 端壳埋点（帧节拍/故障/尺寸/取片/圆点/平稳）随工厂一次性挂上，会话层经 L3 驱动同一内核。
        // vc3 真机修 2026-12-02：原 fire-and-forget 裸调，建库/灌种子/清退任何异常被静默吞——
        // Initialized 永假、L3 永不接线、换台静默丢失，无日志无崩溃，界面永远「不连接」。
        // 包可诊断兜底落崩溃日志（不吞异常事实，失败原因可查）
        // 点火收尾即读库换表（老板 2026-12-04 令「数据提前备好，启动只读不准备」）：预置库随包
        // 圆点翻绿恢复账（六条拍板令②电视端同步）：声明须在内核工厂调用点之前（编译器定值分析）
        // 读数空值修复：原局部变量被闭包钉死首个壳，改静态账随内核走（重建不孤儿）
        gateDotRecoverStreak = 0;

        // 毫秒级拷贝落位（种子指纹随包落好，启动零灌种零清退零网络），点火完成立刻读本地库
        // 重建壳层频道表——255 台多源列表即出，不等订阅不等探活，主线程只做换表刷屏。
        _ = WireCatalogAfterBootAsync(InitAppHostSafe(
            () =>
            {
                var kernel = new TaoLive.Kernel.Android.ExoPlayerKernel(ApplicationContext!);
                // 缓冲三档下发（老板令 2026-12-01 拍板接线）：契约线接通——出厂 1.2s/30s/120s，进阶调优可调；
                // 内核装载（LoadCore）建播放器时读配置，首播前落值即全程生效
                kernel.SetBufferConfigAsync(new TaoLive.Contracts.BufferConfig
                {
                    StartPlaybackWatermarkMs = AdvancedTuning.StartWatermarkMs,
                    OngoingWatermarkMs = AdvancedTuning.OngoingWatermarkMs,
                    MaxBufferMs = AdvancedTuning.MaxBufferMs,
                }, System.Threading.CancellationToken.None);
                _processKernel = kernel; // 进程级内核引用：端壳守卫凭 ReferenceEquals 判当前会话内核
                WireFramePulse(kernel); // 画面平稳埋点（方案书 v76/v20：帧回调 10Hz → 滑窗 P95 断言）
                WireVeilReveal(kernel); // 换台遮罩真实出画撤除（真机反馈批#11 续修 2026-11-15）
                WireVideoFault(kernel); // vc66 审查修正：内核错误信号→零帧账判过期（根因上屏）
                WireVideoSize(kernel); // 视频真实宽高接线（老板 2026-12-02 令）：内核探得即重算画面比例
                WireGateDot(kernel); // 开画闸三色圆点接线（老板 2026-12-02 定稿）：首帧绿/报错红
                WireSegmentPulse(kernel); // 逐片爬升接线（老板 2026-12-02 令）：取片脉冲过智能闸升档
                // 内核错误码镜像进诊断日志流（老板 2026-12-06 令「先全落常规版」）：
                // 内核 OnPlayerError 错误码经静态出口镜像进 CrashNet 诊断流，真机日志可查内核侧归因
                TaoLive.Kernel.Android.ExoPlayerKernel.DiagSink = msg => CrashNet.Record(msg);
                // 正播让路接线（老板 2026-12-06 令「正播不判死」）：探活前查源 URL 是否属正播台，
                // 命中让路重排队缓判——正播实测即真相，探活不抢判死
                TaoLive.Services.ProbeScheduler.PlayingChannelUrlGuard = url =>
                {
                    var ch = _manager?.Current?.CurrentChannel;
                    if (ch is null) return false;
                    foreach (var s in ch.Sources)
                        if (string.Equals(s.Url, url, StringComparison.Ordinal)) return true;
                    return false;
                };
                return kernel;
            },
            FilesDir!.AbsolutePath));

        // 换台遮罩真实出画撤除（真机反馈批#11 续修 2026-11-15）：内核 Ready 即撤遮罩会露旧台冻结帧
        // （TextureView 停帧保留最后渲染内容，新流首帧渲染前那几秒「一直挂着上个台画面」实锤）。
        // 改挂待撤旗：本台第一帧真渲染的帧节拍才准撤——键位对账：只有「当前会话本内核」的帧节拍
        // 有资格（L3 单会话单内核，ReferenceEquals 即对账）；渲染线程回调落主线程执行，遮罩代数防快速连切串代。
        // #15：经 Shell 路由——内核跨 Recreate 存活，帧节拍必须打到当前壳，不钉死建内核时的那个壳
        void WireVeilReveal(TaoLive.Kernel.Android.ExoPlayerKernel kernel)
        {
            // vc72 审查清零 P1：帧回调在渲染线程，VeilFrameTick 写遮罩代/出画倒计时账与主线程
            // 遮罩倒计时并发——过 _main 归主线程（L162 注释「回调落主线程」自本修起为真）。
            // 2026-12-16 八刀之六（老板令）：逐帧分配清零——帧拍 10Hz 每拍新建闭包投主线程，
            // 改缓存委托只建一次（无载荷，行为不变）。
            var postVeil = (Action)(() => Shell?.VeilFrameTick(kernel));
            kernel.FrameTick += (_, _) => _main.Post(postVeil);
        }

        // vc66 审查修正（老板审批方案第三刀「根因上屏」）：内核报错即把零帧账直接判过期（回拨 60 秒），
        // 守卫 3 秒泵下一拍即走重建→切线路→强制换源递进，不再硬等 20 秒窗。只动账不动状态机：
        // 换线动作 L3 会话层自救统一执行（出过画升级换线/未出画报错收口），与内核错误沿天然竞速但方向一致。
        // 信号回调在内核播放线程：过 _main 回主线程，与守卫泵读写零帧账不并发。
        void WireVideoFault(TaoLive.Kernel.Android.ExoPlayerKernel kernel)
        {
            kernel.ErrorOccurred += (_, e) => _main.Post(() =>
            {
                if (_manager.Current is not { } c
                    || !ReferenceEquals(c.Kernel, kernel)
                    || c.State != PlaybackState.Playing)
                {
                    return; // 非当前会话本内核，或已不在播：账归守卫原口径管，不掺和
                }
                // 判死改真·分诊（老板 2026-12-06 令，与 Phone 同步）：内部渲染类错误不判零帧账过期、不进健康线——
                // 源没死有水，守卫按水位分诊兜底；真断联类错误照原口径递进
                if (e.IsInternalRender)
                {
                    CrashNet.Record($"[只出声兜底] 内核内部渲染类错误：{e.Message}——不判零帧账，守卫水位分诊兜底");
                    return;
                }
                CrashNet.Record($"[只出声兜底] 内核错误：{e.Message}——零帧账判过期，守卫下一拍递进");
                _lastVideoFrameAtMs = System.Environment.TickCount64 - 60_000;
                _smartBitrate?.OnFault(System.Environment.TickCount64); // 智能档事后兜底：报错降档记账（接线4，回台续账）
                c.NotifyVideoFault(e.Message); // vc85 两增强①⑥：坏帧信号进健康线（实测账降权+链路裕度负项）
            });
        }

        // 视频真实宽高接线（老板 2026-12-02 令）：内核探得流宽高即记账并重算画面比例——
        // 守卫 ReferenceEquals 当前会话内核，非当前内核的尺寸不掺和
        void WireVideoSize(TaoLive.Kernel.Android.ExoPlayerKernel kernel)
        {
            kernel.VideoSizeChanged += (_, e) => _main.Post(() =>
            {
                if (_manager.Current is not { } c || !ReferenceEquals(c.Kernel, kernel)) return;
                _videoW = e.Width;
                _videoH = e.Height;
                // 摘引擎（2026-12-05 令）：常规版无引擎装配，源尺寸只进壳层比例账
                ApplyVideoAspect(); // 真实比例到手即重算 cover
            });
        }

        // 逐片爬升接线（老板 2026-12-02 令「每一次爬升先过智能判断闸」）：内核每取完一片媒体块，
        // 端壳过闸尝试升一档——判据与智能档同一套（近期无快跌/断水/抖动/报错才放行），
        // 放行才套新上限（下一片生效）；封顶或冷静期未满保持当前。非当前内核的脉冲不掺和。
        void WireSegmentPulse(TaoLive.Kernel.Android.ExoPlayerKernel kernel)
        {
            kernel.SegmentLoaded += (_, _) => _main.Post(() =>
            {
                if (_manager.Current is not { } c || !ReferenceEquals(c.Kernel, kernel)) return;
                if (_smartBitrate is not { } smart) return;
                if (smart.OnSegmentLoaded(System.Environment.TickCount64))
                    ApplyKernelBitrateCap(smart.CurrentCap);
            });
        }

        // 开画闸圆点接线（老板 2026-12-02 定稿）：首帧已出=绿（救回也走这条变绿）；内核报错=红。
        // 2026-12-04 六条拍板令「圆点报错翻红后，画面恢复连续出帧自动翻回绿」（电视端同步手机）：
        // 红态下连续 3 拍有帧（≈画面恢复连续出帧）即自动翻绿，不等下次首帧事件；守卫 ReferenceEquals 当前会话内核
        void WireGateDot(TaoLive.Kernel.Android.ExoPlayerKernel kernel)
        {
            kernel.FirstFrameRendered += (_, _) => _main.Post(() =>
            {
                if (_manager.Current is not { } c || !ReferenceEquals(c.Kernel, kernel)) return;
                _gateDot = GateDotState.Opened;
                _surfaceAttachConfirmed = true; // 挂面守卫：首帧真渲染=输出面在班实锤（12-11 令与手机同口径）
                // 出画稳定窗（老板 2026-12-11 令「出画必须稳」，与手机同口径）：首帧起 5 秒冻结爬升——
                // 升档=硬解重配置卡画面。窗内画面先稳，画质晚几秒到位；降档兆头照判不受冻结影响
                _smartBitrate?.FreezeRamp(5_000, System.Environment.TickCount64);
            });
            kernel.ErrorOccurred += (_, _) => _main.Post(() =>
            {
                if (_manager.Current is not { } c || !ReferenceEquals(c.Kernel, kernel)) return;
                _gateDot = GateDotState.Faulted;
                gateDotRecoverStreak = 0; // 翻红即清恢复账，重新数连续出帧
            });
            // 2026-12-16 八刀之六（老板令）：逐帧分配清零——门灯恢复账每拍新建闭包投主线程，
            // 改缓存委托只建一次（无载荷，行为不变）。
            Action gateDotTick = () =>
            {
                if (_manager.Current is not { } c || !ReferenceEquals(c.Kernel, kernel)) return;
                if (_gateDot != GateDotState.Faulted) return;
                if (++gateDotRecoverStreak >= 3)
                {
                    _gateDot = GateDotState.Opened; // 画面恢复连续出帧，自动翻回绿（六条拍板令）
                    gateDotRecoverStreak = 0;
                }
            };
            kernel.FrameTick += (_, _) => _main.Post(gateDotTick);
        }

        // 画面平稳无感量化埋点（v20）：帧回调进滑窗，每 10 秒取数落 [画面平稳] 日志行；
        // P95≤250ms 且连续 3 窗超阈即写「疑似卡顿」——真机验收按此行核，不靠人工观感。
        // 内核进程级单实例（vc8 主链切换），闭包生命周期随内核，无跨会话账。
        void WireFramePulse(TaoLive.Kernel.Android.ExoPlayerKernel kernel)
        {
            var pulse = new FramePulse();
            DateTimeOffset lastReport = DateTimeOffset.UtcNow;
            DateTimeOffset? prevTickAt = null; // 零帧账：相邻两拍间隔（满 10 秒=中间确有 10 秒无帧）
            DateTimeOffset? startupFirstTick = null; // 起播流畅台账：本内核首个出帧时刻
            bool startupStallSeen = false;           // 起播稳定窗内卡顿疑点
            bool startupReported = false;            // 台账只记一次
            kernel.FrameTick += (_, atUtc) =>
            {
                // vc72 审查清零 P1：帧回调在内核渲染线程，零帧账/平稳账/起播账同时被
                // 主线程守卫泵读写——整处理器体过 _main 归主线程（与 WireVideoFault 同款），
                // List/Queue 并发读写即断；注释「渲染线程回调落主线程执行」自本修起为真（原注释与契约矛盾）。
                _main.Post(() =>
                {
                // vc66：帧账只认当前会话的内核——非当前内核的帧不替当前台续零帧账（只出声兜底不失明）；
                // 实测帧率账同口径清零（换内核/换台不留旧账，读数不串台）
                if (_manager.Current is not { } c || !ReferenceEquals(c.Kernel, kernel))
                {
                    _fpsWinStartMs = null; _fpsWinLastTotal = 0; _measuredFps = 0f;
                    _stableFpsCount = 0; _stableFpsValue = 0f;   // 换台清稳定账：新台帧率重判（防旧台账误切）
                    return;
                }
                _lastVideoFrameAtMs = System.Environment.TickCount64; // #75 音画同出兜底：视频帧活着，账随帧走
                _surfaceAttachConfirmed = true; // 挂面守卫：帧节拍在跳=输出面在班实锤（帧回调只认当前会话内核；12-11 令与手机同口径）
                pulse.Record(atUtc);
                // 实测帧率滑窗（老板 12-04 令「不要码率 要帧率FPS」，电视端同步手机）：2 秒窗实测出帧率。
                // 12-04 真机实锤（老板点破）：账必须数内核全量出帧（每帧自增），不能数本事件 10Hz 节流拍——
                // 数拍把 25 帧源记成 8，假低。拍只当采样钟，帧数取 RenderedFrames 差值。
                long fpsNowMs = System.Environment.TickCount64;
                long totalNow = kernel.RenderedFrames;
                if (_fpsWinStartMs is null || fpsNowMs - _fpsWinStartMs.Value >= 2000)
                {
                    if (_fpsWinStartMs is { } ws && fpsNowMs > ws && totalNow >= _fpsWinLastTotal)
                        _measuredFps = (float)((totalNow - _fpsWinLastTotal) / ((fpsNowMs - ws) / 1000.0));
                    _fpsWinStartMs = fpsNowMs;
                    _fpsWinLastTotal = totalNow;
                    TryAlignDisplayMode(_measuredFps);   // 帧率×屏刷新对齐（12-13 微卡定案：25FPS 源 60Hz 屏 2-2-3 拍顿挫）
                }
                // 起播流畅台账（真机反馈批#12 统计令 2026-11-15，统计不能少）：首帧出画到平稳的时长落
                // 运行台账，修复效果（门槛 12 秒+预取让路）真机验收按此行核。平稳判据=首帧满 20 秒且
                // 当前无疑点游程；窗内有疑点如实带出，不美化。
                if (startupFirstTick is { } t0 && !startupReported)
                {
                    if (pulse.StallSuspicion) startupStallSeen = true;
                    if (atUtc - t0 >= TimeSpan.FromSeconds(20) && !pulse.StallSuspicion)
                    {
                        startupReported = true;
                        // 日志瘦身令 2026-12-06：正常不落账，只记起播窗含卡顿疑点的
                        if (startupStallSeen)
                            CrashNet.Record($"[起播流畅] 首帧到平稳 {(atUtc - t0).TotalSeconds:F1}s（起播窗含卡顿疑点）");
                    }
                }
                else if (startupFirstTick is null)
                {
                    startupFirstTick = atUtc;
                }
                // 零帧账修正（老板 12-12 令「修」，与手机同口径）：原挂 10 秒报点沿查 P95 窗，窗未暖
                // （样本不足 5 个）即报「视频停滞」——首帧刚上屏就同秒误报假警报；且真停帧时帧拍停发，
                // 本处理器根本不跑，原判据只会误报不会真报。改记相邻两拍间隔：间隔满 10 秒=中间确有 10 秒无帧。
                if (prevTickAt is { } prevTick && atUtc - prevTick >= TimeSpan.FromSeconds(10))
                {
                    CrashNet.Record("[视频停滞] 出画中间隔 10 秒无视频帧（白屏只出声排查锚点）");
                    c.NotifyVideoStall(); // vc87 停滞信号接入：记账归会话预防泵，窗内满 2 次预防换线
                }
                prevTickAt = atUtc;
                if (atUtc - lastReport < TimeSpan.FromSeconds(10)) return;
                lastReport = atUtc;
                if (pulse.WindowP95Ms() is not { } ms) return; // 窗未暖不出数：不判停滞（见上）不判平稳
                // vc70 慢帧流接线：平稳疑点交会话记账（画面平稳优先令：壳层只埋点，攒满判线归预防泵）——
                // 台账三张定案「画面不停地抖」=慢帧流坏线，既有自救全不触发，靠平稳账单独定罪换源
                if (pulse.StallSuspicion)
                {
                    c.NotifySmoothnessSuspect();
                    _smartBitrate?.OnJitter(System.Environment.TickCount64); // 智能档事前兆头：抖动提前降档（接线4）
                }
                // 日志瘦身令 2026-12-06：正常帧间隔行不落账（每 10 秒一条刷屏），只记疑似卡顿
                if (pulse.StallSuspicion)
                    CrashNet.Record($"[画面平稳] {c.CurrentChannel?.Name ?? c.CurrentChannel?.Id ?? "?"} 疑似卡顿：连续 3 窗帧间隔 P95 {ms}ms 超阈 {FramePulse.P95ThresholdMs}ms");
                });
            };
        }

        // 换台邻台预取（vc53 任务8）：取票落 ChannelWarmer 既有 5 分钟缓存（归一纪律，不建第二本账），
        // DNS 预解析失败静默（取流链路自带兜底）；全程过 BackgroundLane 单车道 Standard 档让路播放。
        // 统一发令处（老板 2026-12-02 拍板）：预热拉流进 Preheat 道排队（逐端点取号，不嵌套占槽）
        var prefetcher = new ChannelPrefetcher(
            async ch =>
            {
                try { return await new ChannelWarmer(resolver, ct => AcquireOutboundAsync(TaoLive.Services.OutboundScheduler.Lane.Preheat)).WarmChannelAsync(ch, throughLane: false) ? new ResolvedStream { Channel = ch } : null; }
                catch { return null; }
            },
            async host => { try { await System.Net.Dns.GetHostAddressesAsync(host); } catch { /* 预解析失败不挡预取 */ } });

        // #15：换台预取闭包是进程级一次性的，频道表读库灌快照（DbChannelCatalog 进程级无状态），
        // 不引用实例 _channels——否则闭包把第一个壳连整个视图树钉死到进程结束（内存泄漏）；
        // 快照在 Work 执行时现读（库灌完成后即库账，预热/预取不再吃静态旧表）——与 Phone 同步（vc 漏同步修）
        // vc82 收编②：邻台预取自起 Task.Run 圈外飞退役，登记进统一调度器（常规档一次性活，跑完即退役）。
        // 15 秒起播稳定窗+换代校验留在 Work 内（外层不占车道，内层逐邻台自过车道）；再换台先重登记重置一次性旗标再触发
        var neighborPrefetchJob = new TaoLive.Scheduler.BackgroundScheduler.Job
        {
            Name = "neighbor-prefetch",
            Interval = TimeSpan.Zero,
            OneShot = true,
            Tier = TaoLive.Scheduler.BackgroundScheduler.ScheduleTier.Standard,
            Work = async _ =>
            {
                try
                {
                    var target = _prefetchPending;
                    int seq = System.Threading.Volatile.Read(ref _prefetchSeq);
                    await Task.Delay(TimeSpan.FromSeconds(15));
                    if (seq != System.Threading.Volatile.Read(ref _prefetchSeq)) return; // 已换台：旧代预取作废
                    if (target is null) return;
                    // 避让闸（老板 2026-12-02 令③，与 Phone 同步）：预取过资源闸——播放期水位中线以上才可开始/继续
                    await RunGatedAsync("neighbor-prefetch", async () =>
                    {
                        var table = DbChannelCatalog.Snapshot; // Work 执行时现读库灌快照（不吃静态旧表）
                        // 优化5：亲和账本快照喂预取——常一起看的台按转移频次先取票，邻台保底
                        var affinity = _processAffinityLedger?.SnapshotFor(target.EpgKey);
                        await prefetcher.PrefetchNeighborsAsync(target, table, affinity);
                        // 刀三（老板 2026-11-25 九件套定稿）：预取圈扩到「最近看过的台」——直接消费观看时长
                        // 账本快照（进程级一本账，读静态引用不钉壳）；邻台已覆盖者自动跳过
                        if (_processWatchLedger is { } ledger)
                            await prefetcher.PrefetchRecentAsync(target, table, ledger.Snapshot());
                    }).ConfigureAwait(false);
                }
                catch { /* 预取失败不影响播放 */ }
            },
        };
        // vc8 主链切换：会话管理器=L3 门面（MainPlaybackManager），Shim 适配层退役不留双链。
        // L3 会话管理器由组合根装配（AppHost.InitAsync 内核工厂触发建实例），就绪后 AttachL3 接事件流
        _services = _processServices = new ServiceCollection()
            .AddSingleton<IClock, global::TaoLive.Session.SystemClock>()
            .AddSingleton<IMainThreadDispatcher>(new AndroidMainThreadDispatcher(_main))
            .BuildServiceProvider();
        _manager = _processManager = new MainPlaybackManager(
            () => TaoLive.App.AppHost.Initialized
                ? TaoLive.App.AppHost.Services.GetRequiredService<SessionManager>()
                : null,
            _services.GetRequiredService<IMainThreadDispatcher>(),
            ch =>
            {
                // 换台即触发邻台预取（火车道让路：首帧未落地铁道自动门控，画面平稳优先）；
                // 真机反馈批#12 修 2026-11-15：预取原在首帧落地即排队上路——出画后内核正要抢带宽把
                // 水位从起播线填满，预取插队即抢网，起播期卡顿实锤之一。改延后 15 秒（起播稳定窗）
                // 再上路，换代作废旧延迟（快速连切只取最后一代）；预热随预检开关同起同停（收口批④开关合流）
                // vc82 收编②：这里只换代+触发，排班全归调度器
                if (_precheckEnabled)
                {
                    System.Threading.Volatile.Write(ref _prefetchPending, ch);
                    System.Threading.Interlocked.Increment(ref _prefetchSeq);
                    _scheduler?.Register(neighborPrefetchJob); // 重置一次性旗标（跑完即退役，再换台先重登记）
                    _scheduler?.TriggerNow("neighbor-prefetch");
                    KickPrecheckSoon(); // 优化6：换台沿踢预检（10 秒稳定窗后上路，事件驱动不再干等周期）
                }
            });
        // L3 就绪接线（vc8 主链切换）：组合根初始化完成后接会话事件流+装频道映射+冲账挂起换台
        _ = Task.Run(async () =>
        {
            try
            {
                while (!TaoLive.App.AppHost.Initialized) await Task.Delay(100);
                var l3 = TaoLive.App.AppHost.Services.GetRequiredService<SessionManager>();
                _manager.AttachL3(l3);
                await MainPlaybackManager.ChannelIdMap.LoadAsync(
                    TaoLive.App.AppHost.Hub.Channels, CancellationToken.None);
                // 频道解析器（CurrentChannel 读数链）：DB id → 台名 → 界面频道对象（静态快照，不钉壳）
                MainPlaybackManager.ChannelResolver = id =>
                {
                    var name = MainPlaybackManager.ChannelIdMap.ResolveName(id);
                    return name is null ? null : DbChannelCatalog.Snapshot.FirstOrDefault(c => c.Name == name);
                };
                _manager.Ready(); // 挂起换台冲账（L3 未就绪期间的换台请求补执行）
            }
            catch (Exception ex)
            {
                // vc3 真机修 2026-12-02：原静默吞——接线失败（解析会话/装映射/装解析器任一环）无痕迹，
                // 换台全丢查无第一手原因。落崩溃日志，不挡起播：换台时 L3 工厂再取
                CrashNet.Record($"[接线] L3 就绪接线失败：{ex}");
            }
        });
        // vc82 统一调度器接线：执行口子=直调（调度器只管排班先后——档位升序、同档最久未跑优先、轮次串行）；
        // 车道纪律在每路活内部逐请求自过（预检探活/预热取票/邻台预取全如此），执行口子绝不再包一层——
        // 整轮过闸=整轮占住全局并发1（播放链救助全堵死），且内部再进车道=嵌套等自己死锁。
        // 调度器进程级一个脑子，各路活 Register 登记，StopPrecheckLoop 等负责退役旧路
        _scheduler = new TaoLive.Scheduler.BackgroundScheduler((tier, work, ct) => work(ct));
        _ = Task.Run(() => _scheduler!.RunAsync(CancellationToken.None)); // 进程级常驻：随进程生死
        // 埋点补充（真机反馈批 2026-11-15）：会话/管理器/取票/预热/内核各层台账出口统一接 CrashNet——
        // 层向纪律由静态委托承接（Session/Catalog/Players 不反向依赖 Tv），未接线的层打点此前只进 logcat。
        // 会话层出口已提前至引擎装配前（2026-12-04 装载排查批），此处不再重复赋值
        TaoLive.Catalog.TicketResolver.Reporter = m => CrashNet.Record(m);
        TaoLive.Catalog.ChannelWarmer.Reporter = m => CrashNet.Record(m);
        TaoLive.Players.ExoPlayerPlayer.Reporter = m => CrashNet.Record(m); // 方案A首版：诊断出口随内核换装
        TaoLive.Session.ChannelPrecheck.Reporter = m => CrashNet.Record(m); // 预检既有 Reporter 此前未接线，一并接通
        // 备源耗尽提示（一期口径：全源不可达时明确提示，不静默装死；OK 键重试）
        // 只收当前会话事件（热备攒流/换台竞速不掺内部，画面不受热备起播影响——方案书 v5 口径）
        // #15：进程级只订阅一次，回调经静态壳路由到当前实例——每个壳重复订阅会让事件翻倍收
        _manager.SessionStateChanged += (_, e) => Shell?.HandleSessionStateChanged(e);
        // 方案②接线：补缺段备源清单解析——旧磁盘缓存器退役（M3 删码），备源清单解析归缓存层
        // SegmentFetcher/TicketManager 统一实现（M1 验收口径：备源全走缓存层），壳层不再接静态委托
        } // ← #15 once-block 闭合：以下为每壳（per-OnCreate）必跑段

        // 服务图已就位（once-block 已建、跨壳复用）：本壳字段接回进程级实例
        _services = _processServices!; // once-block 已跑过：进程级必非空
        _manager = _processManager!;   // vc8 主链切换：会话管理器进程级单实例，跨壳复用

        // 新壳对账（读数空值修复配套，2026-12-11 排查令）：内核事件账已改进程级静态（随内核走，重建不孤儿），
        // 本壳只做两件对账——①输出面确认账置假：新壳新面，待本壳帧节拍重新确认（防旧壳真账掩盖新面漏挂）；
        // ②帧率滑窗重置：新壳从零起窗，2 秒内读数自然恢复，不留旧窗毛刺。
        _surfaceAttachConfirmed = false;
        _fpsWinStartMs = null; _fpsWinLastTotal = 0; _measuredFps = 0f;
        _stableFpsCount = 0; _stableFpsValue = 0f;   // 新壳清稳定账：帧率重判（防旧壳台账误切）

        // —— per-OnCreate 段：引用本壳回调/账本/偏好的接线，每次壳重建都要重挂（闭包持 this 的全在这） ——

        // vc8 主链切换：备源补队/回主源/官方判绿全归 L3 会话层（读库快照+质量分排序），壳层委托退役
        // 收口批③：会话 LRU 按内存分档（memoryClass≤128MB 低配档 4、高配 8；定标后只调常量）；取不到按低配保守
        var activityManager = (ActivityManager?)GetSystemService(ActivityService);
        _manager.RetainedCapacity = MainPlaybackManager.CapacityFor(activityManager?.MemoryClass ?? 0);
        _favorites = GetSharedPreferences("favorites", FileCreationMode.Private)!
            .GetStringSet("ids", new List<string>())!.ToHashSet();
        _favoritesView = new HashSet<string>(_favorites); // 发布快照（跨线程读者只读此份）
        // 收藏顺序（vc53 v1.0.8 第14项：顺序跨启动记忆；逗号编号串，坏段忽略）
        _favStore.Restore(GetSharedPreferences("favorites", FileCreationMode.Private)!.GetString("order", null));
        // 探活调度器进统一调度（vc8 全量接线令 2026-12-02）：60 秒一拍消费到期探活队列，
        // 侦察档——探活动作内部自带资源闸避让（水位中线以上才放行）与同源 ≥30 秒拉开；
        // 不随预检开关走：探活是供血基建，开关只管预热备货
        _scheduler?.Register(new TaoLive.Scheduler.BackgroundScheduler.Job
        {
            Name = "probe-scheduler",
            Interval = TimeSpan.FromSeconds(60),
            Tier = TaoLive.Scheduler.BackgroundScheduler.ScheduleTier.Scout,
            Work = async ct =>
            {
                if (!TaoLive.App.AppHost.Initialized) return;
                var probe = TaoLive.App.AppHost.Services.GetService<TaoLive.Contracts.IProbeScheduler>();
                if (probe is TaoLive.Services.ProbeScheduler ps)
                {
                    HookFrameProbe(ps); // 进程级幂等订阅（Recreate 换皮重跑 OnCreate 不翻倍）
                    await probe.RunDueAsync(ct).ConfigureAwait(false);
                }
            },
        });
        // 订阅同步进统一调度（vc8 全量接线令 2026-12-02）：24 小时一拍刷新到期订阅源，
        // 常规档——供给侧动作，内部自带资源闸避让；同样不随预检开关走
        _scheduler?.Register(new TaoLive.Scheduler.BackgroundScheduler.Job
        {
            Name = "feed-sync",
            Interval = TimeSpan.FromHours(24),
            Tier = TaoLive.Scheduler.BackgroundScheduler.ScheduleTier.Standard,
            Work = async ct =>
            {
                if (!TaoLive.App.AppHost.Initialized) return;
                var feedSync = TaoLive.App.AppHost.Services.GetService<TaoLive.Contracts.IFeedSyncService>();
                if (feedSync is not null) await feedSync.SyncAllDueAsync(ct).ConfigureAwait(false);
            },
        });
        // 开机预热（W8：取票口预取进 5 分钟缓存，换台零等待；退避账挂账不烧请求）
        // 预热随预检开关同起同停（收口批④开关合流，不再单设开关）；#15：每壳重跑无妨——取票缓存进程级共享，焐热幂等
        if (_precheckEnabled)
        {
            // vc82 收编①：开机全表备货登记进统一调度器（常规档一次性）——不再自起 Task.Run 圈外飞
            _scheduler?.Register(new TaoLive.Scheduler.BackgroundScheduler.Job
            {
                Name = "boot-warm-all",
                Interval = TimeSpan.FromHours(1),
                OneShot = true,
                Tier = TaoLive.Scheduler.BackgroundScheduler.ScheduleTier.Standard,
                Work = async _ => { await new ChannelWarmer(resolver, ct => AcquireOutboundAsync(TaoLive.Services.OutboundScheduler.Lane.Preheat)).WarmAllAsync(DbChannelCatalog.Snapshot).ConfigureAwait(false); }, // 统一发令处：预热拉流进 Preheat 道（逐端点取号，读库灌快照替代旧静态表）
            });
            // 老板批 2026-11-16 第③条·避让（后半场）：备货延后 3 分钟再上路——备货取票与预检探活
            // 共用全局单车道，且调度器整轮串行（先跑的整轮占泵），开机即跑会把默认台/收藏台的
            // 首批绿点整个拖后。先让预检探出第一批绿点，备货随后补；取票缓存进程级共享，晚补无感。
            // 延后经 TriggerNow 实现（不占调度泵：未触发前调度器照常跑预检）；#15 每壳重跑注册/触发
            // 幂等（同名覆盖、TriggerNow 空操作），壳重建只重置计时，备货本就幂等。
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    await System.Threading.Tasks.Task.Delay(BootWarmAllGraceMs).ConfigureAwait(false);
                    _scheduler?.TriggerNow("boot-warm-all");
                }
                catch { /* 触发失败不挡启动：壳重建重登再补 */ }
            });
            // 刀四（老板 2026-11-25 九件套定稿）：冷启动同口径——上次看的台开机即预热（DNS 预解析+取票预取），
            // 用户回台起播少付一次取票时延；boot-warm-all（3 分钟全表备货）保留不动，本任务只焐热一台。
            // #15 每壳重跑注册/触发幂等（同名覆盖、TriggerNow 空操作）；预热失败静默（进台走既有起播链路兜底）
            _scheduler?.Register(new TaoLive.Scheduler.BackgroundScheduler.Job
            {
                Name = "boot-warm-last",
                Interval = TimeSpan.FromHours(1),
                OneShot = true,
                Tier = TaoLive.Scheduler.BackgroundScheduler.ScheduleTier.Standard,
                Work = async _ =>
                {
                    try
                    {
                        var lastId = _prefs.GetString("last_channel", null);
                        if (string.IsNullOrEmpty(lastId)) return;
                        var last = DbChannelCatalog.Snapshot.FirstOrDefault(c => string.Equals(c.Id, lastId, StringComparison.Ordinal));
                        if (last is null) return;
                        // DNS 预解析（首条流域名，IP 字面量免解析；失败静默——取流链路自带系统解析兜底）。
                        // 统一发令处（老板 2026-12-02 拍板）：DNS 预解析也进 Preheat 道排队，播放优先
                        var stream = last.Sources.FirstOrDefault()?.Url ?? last.EntryUrl;
                        if (Uri.TryCreate(stream, UriKind.Absolute, out var u)
                            && u.HostNameType != UriHostNameType.IPv4 && u.HostNameType != UriHostNameType.IPv6
                            && u.Host.Length > 0)
                        {
                            IDisposable? dnsLease = await AcquireOutboundAsync(TaoLive.Services.OutboundScheduler.Lane.Preheat).ConfigureAwait(false);
                            try
                            {
                                await System.Net.Dns.GetHostAddressesAsync(u.Host).ConfigureAwait(false);
                            }
                            catch { /* 预解析失败不挡预热 */ }
                            finally { dnsLease?.Dispose(); }
                        }
                        await new ChannelWarmer(resolver, ct => AcquireOutboundAsync(TaoLive.Services.OutboundScheduler.Lane.Preheat)).WarmChannelAsync(last).ConfigureAwait(false); // 统一发令处：预热拉流进 Preheat 道（逐端点取号）
                    }
                    catch { /* 上次台预热失败不挡启动 */ }
                },
            });
            // 短延迟（2 秒级）再触发：预热与起播共车道，先让首帧/首批绿点落，预热随后补
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    await System.Threading.Tasks.Task.Delay(BootWarmLastGraceMs).ConfigureAwait(false);
                    _scheduler?.TriggerNow("boot-warm-last");
                }
                catch { /* 触发失败不挡启动：壳重建重登再补 */ }
            });
        }

        // 开机预检握手（vc53 v1.0.8 一比一，常驻后台轮）：全台按序轻探——Web 取票口换票成功=服务器可达
        // （顺手焐热取票缓存，换台零等待）；直连源只取几 KB 头数据验证，不建视频传输。600ms/台限速
        // 防判异常流量；探测结果落健康账（持久化，跨启动可比）。开关关=循环同停，不留死旋钮。
        // #15：预检器随壳重建（重探一轮可接受），健康账落盘进程级共享，跨壳账不丢
        _precheck = new ChannelPrecheck(ProbeChannelAsync, 600);
        try { _precheck.AttachHealthStore(new SourceHealthStore(FilesDir!.AbsolutePath)); }
        catch { /* 账本初始化失败按账空跑，预检不挡启动 */ }
        // 实测账（vc85 蓝本 v2.1 健康账两本之二）：微卡上账/盲区标记/实测成功，管「好不好」；
        // 与探活账（管「通不通」）在排序里合成。vc8 主链切换：实测账/仲裁器/健康线/偷拉管道/
        // 竞速探针/队列排序全归 L3 会话层自带（读库快照+质量分排序），壳层委托退役
        _qualityBook = new QualityHealthStore();
        if (_precheckEnabled) StartPrecheckLoop();
        _precheck.StateChanged += OnPrecheckHealthChanged; // ④列表健康点：读账刷新展示（5 秒节流）

        Window!.AddFlags(WindowManagerFlags.KeepScreenOn);
        BuildRoot();
        SetContentView(_root);
        ShowList();
        MergeSubscriptionChannels(silent: true); // 启动并入落盘档案里的订阅新收录频道（_precheck/_list 此刻均已就绪）

        // #15 原地换皮：会话跨壳存活（换显示尺寸 Recreate 到此）——回播放页对准当前台即可，
        // 不重进不重取流（重进=「切尺寸重连」实锤复发）；进程首启无会话才走开机链路（#17：收藏第一个）
        if (_manager.Current is { } live)
        {
            var liveCh = live.CurrentChannel;
            int idx = liveCh is null ? -1 : IndexOfChannel(liveCh, _channels);
            _currentIndex = idx >= 0 ? idx : 0;
            ShowPlayer(); // 只重挂界面与新 Surface，播放不断流
        }
        else
        {
            _ = EnterByBootAsync();
        }
    }

    /// <summary>观看时长记账（刀三，账本口径=画面真实可见期间）：出画起算，同台续账不重开；
    /// 封账在换台/失败终态/退壳。纯本地零网络，账本自带节流落盘。</summary>
    private void WatchArm(Channel ch)
    {
        if (_watchEpgKey == ch.EpgKey && _watchSinceMs is not null) return; // 同台续账（重灌回 Playing 不重开）
        // 换台亲和记账（优化5）：真实观看转移沿（在看台→新台）落账，预取按此加权
        if (_watchEpgKey is { } from) { try { _affinityLedger.Record(from, ch.EpgKey); } catch { } }
        WatchSeal();
        _watchEpgKey = ch.EpgKey;
        _watchSinceMs = System.Environment.TickCount64;
    }

    /// <summary>封账：把当前观看段记进账本（非正段不入账，账本自拒脏数据）。</summary>
    private void WatchSeal()
    {
        if (_watchSinceMs is { } since && _watchEpgKey is { } epg)
        {
            var delta = System.Environment.TickCount64 - since;
            if (delta > 0) _watchLedger.Record(epg, delta, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        _watchSinceMs = null;
        _watchEpgKey = null;
    }

    /// <summary>
    /// failover 转接器摘旧挂新防双收，事件体读本壳界面状态（遮罩/空态/健康账回写）。
    /// </summary>
    private void HandleSessionStateChanged(SessionStateEventArgs e)
    {
        // 观看时长记账（刀三）：前台会话出画=起算（首帧后真实观看口径），封账在换台/失败终态/退壳
        if (e.Session == _manager.Current && e.State == PlaybackState.Playing && e.Session.CurrentChannel is { } playingCh)
        {
            WatchArm(playingCh);
        }
        else if (e.Session == _manager.Current && e.State == PlaybackState.Failed)
        {
            WatchSeal(); // 失败终态：观看段封账（账本口径=真实观看时长，空态不计）；vc96 第 6 轮：限前台会话——热备/让位会话失败不封前台账（事件对全部会话派发，原口径热备一失败就把前台观看段封掉，且前台保持 Playing 不再触发 Playing 重挂账，后续观看时长整段丢失）
        }
        // 逐次换源打点：所有会话（含热备）均落运行日志（自诊断/崩溃日志统计口径）
        // #15：转接器进程级唯一（静态字段首次赋值后恒等），对每个会话 -=/+= 幂等——换壳不双收
        _failoverRelay ??= (s, e2) => Shell?.OnSessionFailover(s, e2);
        e.Session.Failover -= _failoverRelay;
        e.Session.Failover += _failoverRelay;
        // 方案⑨胶囊静默化：慢连宽限「正在换信号」提示拆除（内部状态后台能摆平，一律静默；
        // vc86 F7 原口径废止，SlowGraceStarted 事件保留供埋点/未来消费）
        // vc89 灌速探针：弱线起播期后台焐热备线票（不切线不动画面，干库秒切零取票等待）
        _weakFillRelay ??= (s, ep) => Shell?.OnSessionWeakFill(s, ep);
        e.Session.WeakFillDetected -= _weakFillRelay;
        e.Session.WeakFillDetected += _weakFillRelay;
        if (e.Session != _manager.Current) return;
        if (e.State == PlaybackState.Playing) _backupPrefill?.Dispose(); // 灌水版：当前源出画即停灌水（与 Phone 包7 同步）
        // 出音不出画根治（12-11 老板令拍板，手机 vc11 同口径移植）：换台入口异步建会话（400ms 防抖+串行闸），
        // 壳层 ShowPlayer/OnSurfaceReady 两个挂面点都抢在会话存在之前挂空——新内核装载时
        // _surfaceHandle=0，纯音频渲染零帧，遮罩永挂。补挂点收口到状态沿：当前会话每次迁移
        // 都补挂一次（幂等，重复 SetVideoSurface 无害），会话一存在面就到位，
        // 先于装载则装载直接带上，后于装载则对在播播放器补挂即出画。
        AttachSurfaceIfShown();
        _attachTriesStateEdge++; // 挂面守卫取证：状态沿挂面尝试计数
        if (e.State == PlaybackState.Failed)
        {
            // 全量审核 2026-12-08（老板令「假性全线路不可达」）：打点从失败沿挪到终态沿——
            // 静默续命大多一跳就救活，失败沿落「全线路不可达」是假报；只有救不回的终态才配这个说法
            // 播放实测回写（真机反馈批#4 修 2026-11-15）：真实断流写健康账——
            // 此前 ReportSourceResult 生产零接线，播放正常的台健康账永远不涨（圆点全灰实锤之一）；
            // 时间戳=Unix 毫秒（真机日志镜修 2026-11-15：CheckedAtMs 契约为跨启动可比的 Unix 时基，
            // 误传单调钟会把账本时间戳写花，健康提示排序与落盘合并全错账）
            // 正播不判死（老板 2026-12-06 令「先全落常规版」）：播放失败终态撤健康账红叉回写——
            // 正播实测即真相，失败多为本机/瞬时问题，不冤标台；台死活归探活调度器统一落账
            // （探活线对正播中的台已让路缓判，见 ProbeScheduler.PlayingChannelUrlGuard；
            // 847 行成功回写保留：首帧真出画=强证据照旧点亮圆点）
            ReconcileCurrentIndex(); // 「正在看」对账（老板令 12-04）：失败沿以实播台回写索引，防高亮说谎
            // 断流终态静默续命·全场景化（老板令 2026-12-03 02:0x「静默重连把起播和切台也做了——所有会出现提示的场景都改静默重连」）：
            // 不再限「出过画+有水」——起播起不来、切台切不过去同样静默重试：不铺黑底不弹提示，
            // 内部直接触发「立即重试」同路（TryManualRetry=同源原样重连，接既有退避账）。
            // 已出过画=画面保持最后一帧；未出过画=维持 Loading/遮罩现状，不升级空态。
            // （TV 常驻前台无后台冻结概念，手机端同位改动另挂 _isBackgrounded 闸防后台出声后门。）
            // 静默续命连败达「断流重试次数」封顶（救不回），按原样铺底+空态；
            // 老板 12-04 令：档位含「不限制」（哨兵 0）——0=不封顶，一直静默续命。
            if (SilentReviveCap <= 0 || _silentReviveCount < SilentReviveCap)
            {
                _silentReviveCount++;
                if (_manager.TryManualRetry(e.Session.CurrentChannel?.Id ?? string.Empty, out _))
                    return; // 静默重连已发起：不铺遮罩不进空态，等状态机回 Playing（清账）或再败再判
            }
            _silentReviveCount = 0;
            CrashNet.Record($"[ConnectFailure] {e.Session.CurrentChannel?.Name ?? "未知频道"} 全线路不可达"); // 终态沿才落账（假性打点已挪，见上）
            // 失败终态静默化（老板令 2026-12-03 02:4x「中断重试/连接中 全部改静默 提示都可以不要」）：
            // 救不回不再铺「信号中断，正在自动重试」空态文案——出过画=画面保持最后一帧（对帧续水），
            // 未出过画=铺素底不弹字（旧台冻结帧不能露）。键位不变：OK 重试（退避账管节奏）· 菜单键选台。
            _loadingSeq++;
            _veilChannelName = null; // 终态不带「正在连接」字样（救不回≠连接中）
            if (!e.Session.StartupGateOpened) ShowSwitchVeil(); // 未出过画才铺底；出过画保持最后一帧
            _veilAwaitingReveal = false; // 终态遮罩不归帧节拍撤
        }
        else if (e.State == PlaybackState.Buffering)
        {
            HideEmptyState();
            _lastVideoFrameAtMs = System.Environment.TickCount64; // #75：进过渡即续账，恢复 Playing 后给出帧宽限
            // vc66 修（老板真机反馈「画一直黑几秒后全线路不可达」）：此处不再清零重建计数——
            // 只出声守卫的同源重建走的就是 Buffering 过渡，清了账就永远到不了「2 次封顶切线路」，原地打转烧队列。
            // 计数只在用户真实换台（SwitchToCurrent）与帧恢复（守卫内）归零。
            // 断流自救（FailoverCount>0）零提示（方案书「热切断流自救全程零提示」，四镜·黑屏镜 11-15 修）：
            // 不铺遮罩不弹 OSD，画面保持最后一帧直到新流就绪；换台过渡（FailoverCount=0）才走 SwitchRevealPolicy。
            // 静默续命补刀（老板令 2026-12-03「有水就不要黑屏」）：已出过画（StartupGateOpened）的同源重连
            // 走本过渡时也不铺——起播后未换过线就断流的台 FailoverCount=0，原判据会误铺遮罩黑屏。
            if (e.Session.FailoverCount == 0 && !e.Session.StartupGateOpened && SwitchRevealPolicy.ShouldVeilOnSwitch(_textureSurface is not null))
            {
                ShowSwitchVeil(); // 方案⑨胶囊静默化：换台过渡只铺遮罩，不再弹「正在连接」提示
            }
        }
        else if (e.State == PlaybackState.Playing)
        {
            HideEmptyState();
            _silentReviveCount = 0; // 静默续命成功（或正常播放）：清续命账，下次断流重新起算
            // 真机反馈批#16 修 2026-11-15：此前此处 HideLoading()——Playing=内核 Ready 但首帧未真渲染，
            // 提示先于画面消失（老板令：文字要亮到真出画）。改由 VeilFrameTick 真出画一并撤字撤底。
            // 真机反馈批#11 续修 2026-11-15：Playing=内核 Ready（音视频齐），但新流首帧尚未真渲染，
            // 此刻撤遮罩会露旧台冻结帧几秒（老板真机实锤「台已切过来但画面一直挂着上个台」）。
            // 遮罩改挂待撤旗：本台第一帧真出画（OnFrameTick）才撤（WireVeilReveal）。
            // vc66 修（老板真机反馈「过一会音出来画还是黑」）：10 秒安全网掀盖取消——零帧掀盖就是露黑屏本身；
            // 改挂 30 秒「帧活兜底网」：只有帧账活着（帧节拍在跳）但揭幕判定失灵的极端边角才掀盖，
            // 真零帧期间遮罩保持 Loading，只出声守卫递进（重建→切线路→换源）直至真出画或失败终态接管。
            _veilAwaitingReveal = true;
            int revealSeq = _veilSeq;
            _main.PostDelayed(() =>
            {
                if (!_veilAwaitingReveal || revealSeq != _veilSeq) return;
                bool framesAlive = _lastVideoFrameAtMs != 0
                    && System.Environment.TickCount64 - _lastVideoFrameAtMs < 5_000;
                if (!framesAlive) return; // 真零帧：遮罩不掀，守卫递进中，失败终态/真出画接管
                _veilAwaitingReveal = false;
                HideSwitchVeil();
            }, 30_000);
            // 换源黑屏埋点（黑屏镜黄④ 11-15）：换源起点到出画恢复的时长落运行台账（含 ≤500ms 快切段）
            if (_failoverAtMs is { } from)
            {
                _failoverAtMs = null;
                CrashNet.Record($"[换源黑屏] 恢复出画 {System.Environment.TickCount64 - from}ms（{e.Session.CurrentChannel?.Name ?? ""}）");
            }
            // 断点台落盘（方案书 v24，黑屏镜黄⑤ 11-15）：每次换台成功即同步写档，恢复读最近成功台
            if (e.Session.CurrentChannel is { } playingChannel)
            {
                // 换台落账（老板 2026-12-13 深夜令「运行台账一直是空的」）：瘦身令后正常播放零落账，
                // 台账只剩全 0 读数=看着像没接线。换台成功记一行（同台不重复记），台账有活气。
                if (playingChannel.Id != _lastSwitchLoggedId)
                {
                    _lastSwitchLoggedId = playingChannel.Id;
                    CrashNet.Record($"[换台] {playingChannel.Name}");
                }
                _prefs.Edit()!.PutString("last_channel", playingChannel.Id)!.Apply();
                // 播放实测回写（真机反馈批#4 修 2026-11-15）：首帧真出画=强证据直接点亮圆点——
                // 此前播放正常的台健康账零回写，圆点只能等预检慢慢滚（真机「看过的台也不绿」实锤）；
                // 时间戳=Unix 毫秒（真机日志镜修：时基契约同上）
                _precheck.ReportSourceResult(playingChannel, true, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), playback: true);
            }
            ReconcileCurrentIndex(); // 「正在看」对账（老板令 12-04）：Playing 沿以实播台回写索引，防高亮说谎
            // 首帧撤遮罩由 HideSwitchVeil 承担（真机反馈批#2 修），载体不再显隐切换
        }
        else
        {
            HideEmptyState();
            // vc89 换信号提示（老板拍板「一次平稳」③）：干库进入重灌=画面必黑——如实告知「正在换信号」，
            // 不再纯黑十来秒。仅前台会话且存货见底时亮条（软着陆对齐切/热备攒流不掺；有存货的瞬时抖动
            // 画面未黑，不弹防打扰）。
            // 方案⑨胶囊静默化：干库重灌不再弹「正在换信号」提示，画面反馈自证
        }
    }

    /// <summary>帧节拍遮罩撤除（真机反馈批#11 续修；#15 起内核跨壳存活，帧节拍经 Shell 打到当前壳）：
    /// 只有「当前会话本台」的真渲染帧有资格撤——热备攒流/自救尾帧不掺；遮罩代数防快速连切串代。
    /// 真机反馈批#16：真出画耗时进进程级指数均值，下一次「约还需X秒出画」倒计时拿它当基准。</summary>
    private void VeilFrameTick(TaoLive.Contracts.IPlayerKernel kernel)
    {
        if (!_veilAwaitingReveal) return;
        if (!ReferenceEquals(kernel, _processKernel)) return;
        _veilAwaitingReveal = false;
        var elapsedMs = System.Environment.TickCount64 - _switchAtMs;
        if (elapsedMs is > 200 and < 60_000)
            RevealEtaMs = RevealEtaMs * 0.7 + elapsedMs * 0.3; // 指数均值自校准（首启基线 3 秒，逐次逼近真值）
        int seq = _veilSeq;
        _main.Post(() => { if (seq == _veilSeq) HideSwitchVeil(); });
    }

    /// <summary>组合根点火可诊断包装（vc3 真机修 2026-12-02）：InitAsync 原为 fire-and-forget 裸调，
    /// 建库/灌种子/清退任何异常都被静默吞掉——Initialized 永假、L3 永不接线、换台静默丢失，
    /// 无日志无崩溃，界面永远「不连接」。包 try/catch 落崩溃日志，不吞异常事实。</summary>
    private static async Task InitAppHostSafe(Func<TaoLive.Contracts.IPlayerKernel> kernelFactory, string dbDir)
    {
        // 根因分辨修 2026-12-02（stage3/TV首启与默认台根因分辨.md）：InitAsync 同步段（建库+三路灌种+
        // 两路清退）原整段同步跑在调用线程（OnCreate 主线程）——首帧被锁几十秒=黑屏，一按键即 ANR=闪退；
        // 且灌种无条件执行，每次启动都锁。包 Task.Run 整体下放线程池，主线程只等完成不跑活。
        try { await Task.Run(async () => await TaoLive.App.AppHost.InitAsync(kernelFactory, dbDir)).ConfigureAwait(false); }
        catch (Exception ex) { CrashNet.Record($"[启动] 服务图点火失败：{ex}"); }
    }

    /// <summary>点火收尾即读库换表（老板 2026-12-04 令「数据内容提前备好，启动只读不准备」）：
    /// InitAsync 首装只做毫秒级预置库拷贝（种子指纹随包落好，启动零灌种零清退零网络），
    /// 点火完成立刻读本地库重建壳层频道表并换表刷屏——列表秒出全量台多源，不等订阅不等探活。
    /// 点火失败（CrashNet 已落账）保持初始表不挡起播；读库失败只落账，旧表继续在位。</summary>
    private static async Task WireCatalogAfterBootAsync(Task boot)
    {
        try
        {
            await boot.ConfigureAwait(true);
            if (!TaoLive.App.AppHost.Initialized) return; // 点火失败：账已落，保持初始表
            await TaoLive.App.DbChannelCatalog.ReloadAsync(TaoLive.App.AppHost.Hub, System.Threading.CancellationToken.None).ConfigureAwait(true);
            Shell?.ApplyDbChannelTable();
        }
        catch (Exception ex) { CrashNet.Record($"[启动] 库灌台单接线失败：{ex.Message}"); }
    }



    /// <summary>
    /// 开机链路（秒开即用 2026-12-02 令·五项之5）：等网与默认台预热并行——谁先好谁先走，
    /// 不再「等网 15 秒 → 预热 15 秒」串行最坏 30 秒黑屏；网就绪即进默认台（预热后台继续焐热，
    /// 不挡进台），断网时预热先败、等网照旧 ≤15 秒超时放行，起播走既有重试。
    /// </summary>
    private async Task EnterByBootAsync()
    {
        try
        {
            // 方案⑨胶囊静默化：开机等网不再弹「等待网络」提示
            await _watchLedgerLoad; // 五项之3：常看 TOP1 读账前等后台载入完成（毫秒级，只等一次）
            // 五项之5：预热与等网同时上路（预热内部自带失败静默，结果只焐热缓存不挡进台）
            // 优化7（冷启动秒开）：预热成功即网络已通（取票拉流实走 HTTP）——票落袋即进台，
            // 不再等等网探针窗满；等网探针只兜底预热失败/断网场景（≤15 秒照常放行）
            var warmTask = WarmDefaultChannelAsync();
            var netTask = NetReadiness.WaitAsync(report: m => CrashNet.Record(m)); // ≤15 秒，超时照常放行
            var first = await Task.WhenAny(netTask, warmTask); // 谁先好谁先走
            if (!(first == warmTask && warmTask.IsCompletedSuccessfully)) // 全量审核 2026-12-08：Result 改 IsCompletedSuccessfully，防预热故障沿原地炸
                await netTask; // 预热未成（断网/慢网）：照旧等网窗，就绪即过
            _main.Post(() =>
            {
                try
                {
                    if (!_onPlayerPage) PlayAt(DefaultChannelIndex()); // 用户已手动进台不抢
                }
                catch (Exception ex) { CrashNet.Record($"[Boot] 开机链路异常照常进默认台：{ex.Message}"); }
            });
        }
        catch (Exception ex)
        {
            CrashNet.Record($"[Boot] 开机链路异常照常进默认台：{ex.Message}");
            _main.Post(() => { if (!_onPlayerPage) PlayAt(DefaultChannelIndex()); });
        }
    }

    /// <summary>默认台焐热（老板令 2026-11-15「每次开机后台自动优先预热默认频道」）：
    /// 五项之5 改后台并行——失败静默不挡进台，结果只焐热取票缓存；预热拉流进 Preheat 道。
    /// 优化7：返回 true=票已落袋（网络已实证可通，冷启动据此提前进台）。</summary>
    private async Task<bool> WarmDefaultChannelAsync()
    {
        try
        {
            var idx = DefaultChannelIndex();
            return await new ChannelWarmer(_resolver, ct => AcquireOutboundAsync(TaoLive.Services.OutboundScheduler.Lane.Preheat))
                .WarmChannelAsync(_channels[idx]);
        }
        catch (Exception ex) { CrashNet.Record($"[Boot] 预热未完成照常进默认台：{ex.Message}"); return false; }
    }

    /// <summary>默认台来源（老板 2026-12-02 定稿：默认台=常看 TOP1）：观看账本总额第一的台优先；
    /// 无常看账（新装/账空）回落收藏第一个（老板令 2026-11-15 #17）；再无=全表第一个。断点台口径废止。</summary>
    private int DefaultChannelIndex() => DefaultChannelIndex(_favorites);

    /// <summary>带收藏集合入参：供泵线程快照口径复用（主线程读者用工作集重载即可）。</summary>
    private int DefaultChannelIndex(HashSet<string> favorites)
    {
        var top = _watchLedger.Snapshot().OrderByDescending(t => t.TotalMs).FirstOrDefault(); // 常看 TOP1
        if (!string.IsNullOrEmpty(top.EpgKey))
        {
            for (int i = 0; i < _channels.Count; i++)
                if (string.Equals(_channels[i].EpgKey, top.EpgKey, StringComparison.Ordinal)) return i;
        }
        for (int i = 0; i < _channels.Count; i++)
            if (favorites.Contains(_channels[i].Id)) return i;
        return 0; // 无常看账且无收藏=列表首位
    }

    // 生命周期打点（埋点补充 2026-11-15）：电视 ROM 杀后台/回前台黑屏排查锚点——
    // 此前 OnResume/OnPause 完全无账，真机「按主页再回来黑了」查无第一手证据。
    protected override void OnResume()
    {
        base.OnResume(); // 日志瘦身令 2026-12-03：生命周期流水打点删除
        TaoLive.Contracts.RunProfile.SetBackground(false);   // 前后台切档（老板 12-06 令）：回前台=前台档
        StandbyWaterOptions.MaintainDefaultStandby = true;   // 电视恒有线/家庭WiFi：保水默认开
    }

    protected override void OnPause()
    {
        base.OnPause(); // 日志瘦身令 2026-12-03：生命周期流水打点删除
        TaoLive.Contracts.RunProfile.SetBackground(true);   // 前后台切档（老板 12-06 令）：切后台=后台档
    }

    /// <summary>
    /// 内存压力缩编钩子（老板令 #25：低配机不等系统来杀，先自瘦身）：系统内存告警
    /// （RunningLow 及更重）即清让位会话释放内核，当前台/热备不动——
    /// 旧台缓存主动让路，防低配档被 ROM 直接整进程杀掉（预防于被杀之前）。
    /// </summary>
    public override void OnTrimMemory([GeneratedEnum] Android.Content.TrimMemory trimLevel)
    {
        base.OnTrimMemory(trimLevel);
        if (trimLevel >= Android.Content.TrimMemory.RunningLow)
        {
            var shrunk = _manager?.ShrinkForMemoryPressure() ?? 0;
            if (shrunk > 0)
            {
                CrashNet.Record($"[生命周期] OnTrimMemory({trimLevel}) 内存告警，缩编清让位会话 {shrunk} 个");
            }
        }
    }

    protected override void OnDestroy()
    {
        // 生命周期收尾（闪退镜黄⑦⑧⑨ 11-15）：停看门狗泵、清数字提交回调、停预检循环
        WatchSeal(); // 观看时长记账（刀三）：退壳封账
        _watchLedger.FlushNow(); // 立落（退出关键点口径）：有脏必落盘，防进程先死文件没写完
        _affinityLedger.FlushNow(); // 亲和账同口径立落（优化5）
        _watchdogStopped = true;
        _main.RemoveCallbacks(_digitCommit!);
        _digitCommit?.Dispose();
        _main.RemoveCallbacks(_emptyHintTick); // R1 审查红项修（闪退镜黄⑦同族）：Recreate 后旧壳退级提示节拍不得自续
        StopPrecheckLoop();
        StopVeilCountdown(); // #16：换壳必停倒计时（新壳起自己的）
        if (IsFinishing)
        {
            // 真机退场才让位会话（停内核解码）；#15 换尺寸 Recreate（IsFinishing=false）会话跨壳存活，绝不打断播放
            // vc68 退出令：全表清场——只让位 Current+Standby 时，vc67 下 Failed 漏停的孤儿内核
            // （会话表内其余会话）没人停，退软件后音频照放；渲染必须结束口径，退场一个内核不留。
            _manager.Shutdown();
            Shell = null;
        }
        base.OnDestroy();
    }

    // —— 视图（vc53 BuildUi 皮：视频垫底 + 半透明水墨抽屉 + 信息条 + 节目单 + 亮牌） ———

    private void BuildRoot()
    {
        // 水墨主题底（#65 老板令 2026-11-15：改水墨深底 #2B333B，与窗底/切台遮罩同色——
        // 开机到首帧之间露底不再白屏，跟切台一样黑底+延迟亮牌 Loading，首帧出画自动撤；
        // 原「暖宣浅底不露黑」口径废止：真机白屏几秒实锤比黑更难看）
        _root = new FrameLayout(this);
        _root.SetBackgroundColor(Color.ParseColor("#2B333B"));

        _toastHide = new Java.Lang.Runnable(() =>
            _toast.Visibility = ViewStates.Invisible);

        // 长播无源退级提示（老板 2026-11-17 拍板）：空态满 5 分钟起每分钟如实报已等时长并建议
        // 检查网络；自愈慢轮+重探仍在后台自动复活，提示只是让等待有交代。可见性判定兼停表：
        // 离开空态（HideEmptyState 撤回调）或空态已被复用改写即自然停摆。
        _emptyHintTick = new Java.Lang.Runnable(() =>
        {
            if (_emptyState.Visibility != ViewStates.Visible) return;
            var waitedMin = (int)((System.Environment.TickCount64 - _emptyStateAtMs) / 60_000);
            if (waitedMin >= 5)
                _emptyState.Text = $"{EmptyStateText}\n已 {waitedMin} 分钟未恢复，建议检查网络";
            _main.PostDelayed(_emptyHintTick, 60_000);
        });

        // 1. 全屏视频层（vc53：垫底；抽屉/信息条/节目单全盖其上）
        // 载体回 SurfaceView（12-13 顿感根治令，老板拍板「要动，高透必须保留」）：TextureView 绕 GPU
        // 合成多一拍延迟，SurfaceView 独立硬件层直通显示出画更快节奏更稳；面走窗口后置（默认 z-order），
        // 半透明面板照常透出视频（高透不丢）；当年「列表盖住黑屏」按层级方案重修——列表开着播放页保持
        // Visible（ShowList 同口径），面不被摘不重建，挂面仍走会话契约 AttachSurface(IntPtr of Surface)。
        _playerPage = new FrameLayout(this);
        _videoView = new SurfaceView(this);
        _playerPage.AddView(_videoView, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        _videoView.Holder!.AddCallback(new SurfaceHook(this));
        _videoView.LayoutChange += (_, _) => ApplyVideoAspect(); // 布局变化即重算比例（老板 2026-12-02 令接线）

        // 内容认证钩子装配（共享水源级认证+换屏终检，老板 12-06 令）：在屏取帧=SurfaceView 当前画面
        // 归一；源取帧=MediaMetadataRetriever 按源 URL 取帧归一（FrameProbeService 同范式）。
        // 未装配=认证放行（旧口径），装配后认证是闸不是墙，取帧失败照样放行
        ContentCertify.CaptureOnScreen = CaptureScreenFrame;
        ContentCertify.CaptureSource = CaptureSourceFrame;

        // 1.5 起播亮牌（雷二·延迟亮）+ 换台遮罩（真机反馈批#2 修：底固定不透明，盖住 GPU 残留旧画面）：
        // 换台后 0.8 秒内没出首帧才亮字，亮了带台名，首帧落地才撤（vc53 LoadingPanel 同款水墨深底）
        _loadingPanel = new FrameLayout(this);
        _loadingPanel.SetBackgroundColor(InkTranslucency.SwitchVeilColor());
        _loadingText = new TextView(this)
        {
            Gravity = GravityFlags.Center,
            TextSize = UiScale.Title,
        };
        _loadingText.SetTextColor(InkTranslucency.TextPrimary(this));
        InkTranslucency.ApplyReadabilityShadow(_loadingText);
        _loadingPanel.AddView(_loadingText, new FrameLayout.LayoutParams(-2, -2)
        {
            Gravity = GravityFlags.Center,
        });
        _loadingPanel.Visibility = ViewStates.Gone;
        _playerPage.AddView(_loadingPanel, new FrameLayout.LayoutParams(-1, -1));

        // 失败终态驻留空态（方案书 v77，白屏镜红②）：非瞬时，进失败态显示、离失败态即隐；
        // 样式照 vc53 水墨口径：固定加深水墨底（不跟亮度，失败文案必须醒目）+ 可读性投影
        _emptyState = new TextView(this) { Gravity = GravityFlags.Center };
        _emptyState.SetTextColor(InkTranslucency.TextPrimary(this));
        _emptyState.TextSize = UiScale.Title;
        _emptyState.SetBackgroundColor(InkTranslucency.PanelColorDeep(this));
        InkTranslucency.ApplyReadabilityShadow(_emptyState);
        _emptyState.SetPadding(UiScale.Px(40), UiScale.Px(24), UiScale.Px(40), UiScale.Px(24)); // #15 尺寸令：随档缩放
        _emptyState.Visibility = ViewStates.Invisible;
        _playerPage.AddView(_emptyState, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        { Gravity = GravityFlags.Center });

        _root.AddView(_playerPage, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        BuildOverlays();
    }

    /// <summary>根布局浮层三段（跑马灯条/切台信息条/频道抽屉）：BuildRoot 与原地换皮共用。
    /// 2026-12-16 八刀之七（老板令）：从 BuildRoot 抽出——显示档原地重建只重建这三段，
    /// 播放层 _playerPage 连同 SurfaceView 原样保留不拆不重挂。</summary>
    private void BuildOverlays()
    {
        // 2. 顶部节目单跑马灯（2026-12-13 老板令·原型09：节目单条挪顶部单行跑马灯——
        //    台名+正播节目名｜实时水位+画面时刻｜接下来一档；超宽匀速滚动、水位秒泵跟刷不重置滚动位置；
        //    设置面板打开保留，抽屉与全屏页打开照旧收起；换台台名顶条闪现退役并入行首。
        //    先入根布局，切台信息条压在其上不叠字）
        _epgPanel = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _epgPanel.SetBackgroundColor(InkTranslucency.PanelColor(this));
        _epgPanel.SetPadding(UiScale.Px(36), UiScale.Px(14), UiScale.Px(36), UiScale.Px(14)); // #15 尺寸令
        _epgPanel.Visibility = ViewStates.Gone;
        _epgMarquee = new TextView(this) { TextSize = UiScale.Item };
        _epgMarquee.SetSingleLine(true); // 超宽靠自管滚动泵，不折行不省略号
        _epgMarquee.SetTextColor(InkTranslucency.TextPrimary(this));
        InkTranslucency.ApplyReadabilityShadow(_epgMarquee);
        _epgPanel.AddView(_epgMarquee);
        _root.AddView(_epgPanel, new FrameLayout.LayoutParams(-1, -2)
        {
            Gravity = GravityFlags.Top | GravityFlags.Left,
        });

        // 3. 切台信息条（vc53：顶部居中，自动隐藏；亮度自适应水墨底；z 序压跑马灯条之上）
        _toast = new TextView(this)
        {
            Gravity = GravityFlags.Center,
            Visibility = ViewStates.Invisible,
        };
        _toast.SetTextColor(InkTranslucency.TextPrimary(this));
        _toast.Background = InkTranslucency.HintBackground(this); // #66 高透自适应水墨皮（亮屏深托字、暗房高透）
        InkTranslucency.ApplyReadabilityShadow(_toast);
        _toast.SetPadding(UiScale.Px(36), UiScale.Px(16), UiScale.Px(36), UiScale.Px(16)); // #15 尺寸令
        _toast.TextSize = UiScale.Item;
        _root.AddView(_toast, new FrameLayout.LayoutParams(-2, -2)
        {
            Gravity = GravityFlags.Top | GravityFlags.CenterHorizontal,
            TopMargin = UiScale.Px(48),
        });

        // 4. 频道抽屉（vc53：半透明水墨面板盖画面，宽度随内容、左贴、上下全高）
        _listPage = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _listPage.SetBackgroundColor(InkTranslucency.PanelColor(this));
        _listPage.Visibility = ViewStates.Gone;
        _root.AddView(_listPage, new FrameLayout.LayoutParams(-1, -1)); // 宽度在 ApplyListWidth 钳制

        // 抽屉页头（vc85 施工包5：横排三段挤一行改上下两排——第一行大标题「TaoLive 频道 共N路」，
        // 第二行小字「实时水位：XX秒 · 画面时刻：XX:XX:XX」；横向一个像素不动，外层宽度仍由 ApplyListWidth 钳制）
        var header = new LinearLayout(this) { Orientation = Orientation.Vertical };
        // 老板令 2026-11-17：列表整体上移让出台标——顶 padding 40→12，页头两行升到台标上方，
        // 台标横条不再与水位小字叠字；横向一个像素不动，宽度仍由 ApplyListWidth 钳制
        header.SetPadding(UiScale.Px(48), UiScale.Px(12), UiScale.Px(48), UiScale.Px(8)); // #15 尺寸令
        var titleRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var title = new TextView(this) { Text = "TaoLive 频道", TextSize = UiScale.Title };
        title.SetTextColor(InkTranslucency.TextPrimary(this));
        InkTranslucency.ApplyReadabilityShadow(title);
        titleRow.AddView(title);
        var count = new TextView(this) { Text = $"  共 {_channels.Count} 路", TextSize = UiScale.Caption };
        _countText = count; // 库灌换表批：换表后随新表刷新台数
        count.SetTextColor(Color.ParseColor(InkTranslucency.TextSecondary));
        InkTranslucency.ApplyReadabilityShadow(count);
        titleRow.AddView(count);
        header.AddView(titleRow);
        // 老板令 2026-11-16：共N路后面挂「实时水位」——内核当前攒着还没播的库存（BufferedMs 实时读数），
        // 1 秒独立泵跟刷，抽屉开着数字一直新鲜；vc85 施工包5 同行并入「画面时刻」（现在−水位换算，源头延迟可标定）
        _waterLevelText = new TextView(this) { TextSize = UiScale.Caption };
        _waterLevelText.SetSingleLine(true); // 老板令 2026-12-13：水位读数两位也不许折行——面板估宽按本行最坏读数算足（见 ApplyListWidth）
        _waterLevelText.SetTextColor(Color.ParseColor(InkTranslucency.TextSecondary));
        InkTranslucency.ApplyReadabilityShadow(_waterLevelText);
        UpdateWaterLevel();
        header.AddView(_waterLevelText);
        _listPage.AddView(header);

        // 五分类标签行（vc53：页签内容自适应宽度，首页签 LeftMargin=0 与页头文字严格对齐；
        // 当前标签朱砂底高亮，点击/左右键切换）
        _tabViews.Clear();
        var tabRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        _tabRow = tabRow; // 实测行宽兜底用：ApplyListWidth 直接量这行的真实宽度
        tabRow.SetPadding(UiScale.Px(48), UiScale.Px(24), UiScale.Px(48), UiScale.Px(12)); // #15 尺寸令
        int tabIndex = 0;
        foreach (ListTabs.Tab t in Enum.GetValues(typeof(ListTabs.Tab)))
        {
            var tv = new TextView(this) { Text = ListTabs.Label(t), TextSize = UiScale.Item };
            tv.SetSingleLine(true); // vc65 老板令：页签永不换行（「地方台」不再被挤折行），面板下限已并入页签行最小宽
            tv.SetPadding(UiScale.Px(12), UiScale.Px(10), UiScale.Px(12), UiScale.Px(10));
            InkTranslucency.ApplyReadabilityShadow(tv);
            tv.Click += (_, _) => SelectTab(t);
            tabRow.AddView(tv, new LinearLayout.LayoutParams(-2, -2) { LeftMargin = tabIndex == 0 ? 0 : UiScale.Px(8) });
            _tabViews.Add(tv);
            tabIndex++;
        }
        StyleTabs();
        _listPage.AddView(tabRow);

        // v23 第 1 条：折叠总开关行整行退场——标签行下直接铺频道（vc53 口径）。
        _list = new ListView(this) { Divider = null };
        // 全局透明化（v1.0.8 第15项）：焦点效果=低透明度细边框+极淡底色，不复用实色高亮
        _list.Selector = InkTranslucency.FocusDrawable();
        _list.Adapter = new ChannelListAdapter(this, _channels, _favorites, ch => _precheck.MarkOf(ch), () => _channels[_currentIndex].Id, favoriteOrder: _favStore.Ids,
            currentUrlOf: () => _manager.Current?.OnScreenEndpoint?.Url, playSource: PlayPinned);   // 整改红3：正播/高亮改挂真实上屏账（原装载账虚标）
        // 格光标焦点同步（老板 2026-12-04 令）：焦点导航选中行变化即记位并重绑（格光标框跟行走）
        _list.ItemSelected += (_, e) =>
        {
            if (_list.Adapter is ChannelListAdapter a && a.FocusedPosition != e.Position)
            {
                a.FocusedPosition = e.Position;
                a.NotifyDataSetChanged(); // 重绑可见行：旧焦点行撤框、新焦点行画格光标
            }
        };
        _list.ItemClick += (_, e) =>
        {
            // 展开选源批（老板令 12-02 电视版同步改）：按行型分流——源子行=按格光标列播当前格；
            // 台行首按=展开/收起源格，已展开再按确认=直接出画（老板令：首按展开、再按出画）
            var adapter = (ChannelListAdapter)_list.Adapter!;
            var row = adapter.RowAt(e.Position);
            if (row is null) return;
            if (row.SourceEp is { } ep)
            {
                // 格光标口径：确认=播当前格（右格空回左格，不落空）
                var (pickCh, pickEp) = adapter.SourceCursorCol == 1 && row.SourceEp2 is { } ep2 && row.Channel is { } chR
                    ? (chR, ep2)
                    : (row.Channel!, ep);
                if (pickCh is { } ch) PlayPinned(ch, pickEp);
                return;
            }
            var channel = row.Channel;
            if (channel is null) return; // 分组/空态行不响应
            // 连不上的台只能看不能切（v1.0.8，用户拍板）：确认键不发起播放
            // 方案⑨胶囊静默化：死台点击不再弹「暂无信号」提示，静默不发起
            if (_precheck.MarkOf(channel) == ChannelHealth.Dead)
            {
                return;
            }
            // 单源台按键直连（老板令 2026-12-03「列表页频道只有单源的情况下，单击直接连接而不是展开」）：
            // 只有一个源的台没有可展开的选源价值，确认键直接起播，不展开源格。
            if (channel.Sources.Count <= 1)
            {
                PlayUserAt(_channels.ToList().FindIndex(c => c.Id == channel.Id));
                return;
            }
            if (!adapter.IsExpanded(channel.Id))
            {
                adapter.ToggleExpand(channel.Id); // 首按：展开该台源格
                // 光标钉当前频道行（老板令 2026-12-08）：展开会收起上一台并增删上方行，行位置漂移
                // → 光标若按旧位停留会串到别的行。重算该台新位再落，光标框跟行不跟序号。
                var newPos = adapter.PositionOf(channel.Id);
                if (newPos >= 0 && newPos != e.Position)
                {
                    _list.SetSelection(newPos);
                    if (adapter.FocusedPosition != newPos)
                    {
                        adapter.FocusedPosition = newPos;
                        adapter.NotifyDataSetChanged(); // 重绑可见行：格光标框跟到当前频道行
                    }
                }
                return;
            }
            PlayUserAt(_channels.ToList().FindIndex(c => c.Id == channel.Id)); // 已展开再按：直接出画
        };
        _listPage.AddView(_list, new LinearLayout.LayoutParams(-1, 0, 1f));
    }

    /// <summary>显示档原地换皮（2026-12-16 八刀之七，老板令）：不再 Recreate 整个 Activity——
    /// 同页重建视图树：只重建跑马灯条/切台信息条/频道抽屉三段浮层，根布局与播放层
    /// _playerPage 连同 SurfaceView 原样保留不拆不重挂（零黑屏），会话/内核/画面全不动；
    /// 全套令牌按新档位重算（UiScale.Factor 重读，浮层重建即用新档）。</summary>
    private void RebuildInPlace()
    {
        UiScale.Factor = _prefs.GetFloat("ui_scale", 17f / 36f); // 新档位令牌重算（屏宽基准同屏不变）
        if (_settingsPanelOpen) CloseSettingsPanel(); // 在开浮层先收（设置面板随旧档作废）
        _settingsPanel = null;                        // 旧档位面板作废，下次打开按新档重建
        if (_epgPanel != null) { _root.RemoveView(_epgPanel); _epgPanel = null!; }
        if (_toast != null) { _root.RemoveView(_toast); _toast = null!; }
        if (_listPage != null) { _root.RemoveView(_listPage); _listPage = null!; }
        BuildOverlays(); // 三段浮层按新档重建（_playerPage 不碰，SurfaceView 面不丢）
        // 重挂当前页：列表开着回列表，否则回播放页（与 Recreate 后 OnCreate 的 ShowList+ShowPlayer 口径一致）
        if (_listOpen) ShowList(); else ShowPlayer();
    }

    /// <summary>频道抽屉呼出（vc53 口径）：半透明面板盖画面，播放不中断（不摘输出面，画面在面板下继续）。</summary>
    private void ShowList()
    {
        EnforceSingleWindow(); // #64 窗口唯一令：开新先关旧（抽屉与设置/弹窗/子页面板互斥）
        _listOpen = true;
        BackgroundLane.PlayingGapOverrideMs = 5000; // 老板令 2026-11-16 让路间隔：抽屉开着正盯绿点，压到 5 秒快变绿
        BackgroundLane.SetDrawerOpen(true); // vc86 放行口径边界③：抽屉开着单开一档，不受水位稳全停（仍受首帧门控+5 秒间隔）
        _playerPage.Visibility = ViewStates.Visible;
        _listPage.Visibility = ViewStates.Visible;
        _onPlayerPage = false;
        UpdateWaterLevel(); // 老板令 2026-11-16：呼出即刷实时水位，不等下一拍
        (_list.Adapter as ChannelListAdapter)?.RefreshHighlightIfNeeded(); // 打开即反选（老板 2026-12-04 令）：呼出瞬间先把在播源亮出来，不等下一拍
        SuppressEpgForDrawer(); // v22 第 13 项：抽屉打开先收节目单条，叠字从根上清掉
        // 焦点默认落当前台行（方案书收口批②）：呼出即定位到正在看的台
        var current = _channels[_currentIndex];
        if (_list.Adapter is ChannelListAdapter adapter)
        {
            adapter.Refresh(_favorites, _tab);
            // 呼出即展开当前台源列表（老板 2026-12-04 令：光标默认只反选到频道并展开对应源列表）：
            // 已展开不动（防呼出/收起反复横跳），未展开才展开；全局单展开口径由 ToggleExpand 自管
            if (!adapter.IsExpanded(current.Id)) adapter.ToggleExpand(current.Id);
            ApplyListWidth(_channels); // vc65：恒定估宽（全表+页签行兜底），打开宽度不再随页签/收藏漂移
        }
        // 焦点落当前台行：展开后行位置重算再落
        var pos = (_list.Adapter as ChannelListAdapter)?.PositionOf(current.Id) ?? -1;
        if (pos >= 0)
        {
            _list.SetSelection(pos);
            if (_list.Adapter is ChannelListAdapter a) a.FocusedPosition = pos; // 呼出即同步格光标锚（防 ItemSelected 未触发首帧无框）
        }
        _list.RequestFocus();
    }

    /// <summary>抽屉收起回播放（vc53 口径）：画面本就没停，撤面板+亮回节目单条即可。</summary>
    private void ShowPlayer()
    {
        _listOpen = false;
        BackgroundLane.PlayingGapOverrideMs = 0; // 抽屉收起回默认 10 秒：没人盯绿点，画面平稳优先
        BackgroundLane.SetDrawerOpen(false); // vc86：抽屉档随收起撤销，水位稳闸恢复全口径
        _listPage.Visibility = ViewStates.Gone;
        _playerPage.Visibility = ViewStates.Visible;
        _onPlayerPage = true;
        _attachTriesShowPlayer++; // 挂面守卫取证：显面沿挂面尝试计数
        EnsureWatchdog();
        EnsureWaterPump(); // vc85 水位跟手令：1 秒独立秒泵（抽屉开着才刷数字）
        // 播放页已就绪而 Surface 就绪（返回再进场景）：补挂输出面
        if (_textureSurface is { } surface)
            _manager.Current?.AttachSurface(surface.Handle);
        // v22 第 13 项：关抽屉后重新亮出节目单条（本台拉到过数据才亮），按 7 秒计时收起
        if (_epgHasData) ShowEpgBar();
    }

    /// <summary>vc53 口径：退出确认弹窗开着=取消继续播放；列表开着=先收抽屉回画面（不强制起播，
    /// 当前台死流才补播，绝不让用户关掉列表面对黑屏）；都收着才弹退出确认。</summary>
    private void ExitOrCollapseList()
    {
        if (_exitDialog != null)
        {
            _exitDialog.Dismiss();
            _exitDialog = null;
            return;
        }
        if (_listOpen)
        {
            var alive = _manager.Current is { State: PlaybackState.Playing or PlaybackState.Buffering or PlaybackState.Reconnecting };
            ShowPlayer();
            if (!alive) PlayAt(_currentIndex);
            return;
        }
        ConfirmExit();
    }

    /// <summary>vc53 口径：播放页左右键=列表翻页/呼出——列表没开就呼出，开了整页翻，长按连滚。</summary>
    private void ListNav(int dir)
    {
        if (!_listOpen) { ShowList(); return; }
        if (dir == 0) return;
        int first = _list.FirstVisiblePosition;
        int visible = Math.Max(1, _list.LastVisiblePosition - first + 1);
        int target = Math.Max(0, Math.Min(_list.Count - 1, first + dir * visible));
        _list.SmoothScrollToPosition(target);
    }

    // —— 播放接线 ————————————————————————————————————————————

    private void PlayAt(int index, string? pinUrl = null)
    {
        if (index < 0 || index >= _channels.Count) return;
        _currentIndex = index;
        _silentReviveCount = 0; // 换台清静默续命账（新台重新起算，旧台续命账不带入）
        SwitchToCurrent(pinUrl);
        ShowPlayer();
    }

    /// <summary>点名源播放（老板令 12-02 展开选源，电视版同步改 2026-12-03，与手机版一比一）：
    /// 点源格=手动选源。同台在播→原地切到该线（不重起会话）；否则按台起播并钉住该线。</summary>
    private void PlayPinned(Channel ch, SourceEndpoint ep)
    {
        if (_manager.Current is { } cur
            && cur.CurrentChannel?.Id == ch.Id
            && cur.State is PlaybackState.Playing or PlaybackState.Buffering)
        {
            cur.SwitchToUrl(ep.Url); // 同台在播：会话内切线，播放页即回
            ShowPlayer();
            return;
        }
        var idx = _channels.ToList().FindIndex(c => c.Id == ch.Id);
        if (idx < 0) return;
        PlayAt(idx, ep.Url);
    }

    /// <summary>用户发起的切台入口（vc151 对齐手机 vc146 老板令：切的就是当前台=不做任何处理——
    /// 不重起播、不亮牌、不刷信息条，只回播放页收列表）。会话已挂/在连该台才免动；
    /// 失败/空闲档放行走 PlayAt 重起播（=手动重试）。重连/重试等内部路径仍走 PlayAt（同台重起播口径不变）。</summary>
    private void PlayUserAt(int index)
    {
        if (index < 0 || index >= _channels.Count) return;
        if (_manager.Current is { } cur
            && cur.CurrentChannel?.Id == _channels[index].Id
            && cur.State is PlaybackState.Playing or PlaybackState.Buffering)
        {
            ShowPlayer();
            return;
        }
        PlayAt(index);
    }

    /// <summary>预检轻探（vc53 口径）：Web 取票口换票成功即服务器可达（结果落 5 分钟缓存）；直连源只取头数据验证，不建视频传输。
    /// 探测结果回灌断网监测（方案书 v82，白屏镜红①）：成功=网络可达；全源失败=一次失败回灌；
    /// 恢复沿触发当前台静默自动重连。</summary>
    /// <summary>统一发令处取号（老板 2026-12-02 拍板「预检收编」）：预检的取票、拉流动作按道排队——
    /// 播放优先、严格道序、饥饿提升。组合根未就绪（无发令处）返回 null 直通（测试桩兼容）。
    /// 弱网期四道挂起让路播放；弱网样本 10 分钟滑窗过期后 IsWeakNetwork 自动回正常、探测恢复，不会永久卡死。
    /// 断网守卫喂点（_netGuard）不进队列、不避让，保持直通。</summary>
    private static async Task<IDisposable?> AcquireOutboundAsync(TaoLive.Services.OutboundScheduler.Lane lane)
    {
        if (TaoLive.App.AppHost.Scheduler is not { } sched) return null;
        return await sched.AcquireAsync(lane, System.Threading.CancellationToken.None).ConfigureAwait(false);
    }

    // 轻量档取帧识别（老板 2026-12-04 令「轻量档先做」，手机端同款移植）：探活批次收尾喂活源，
    // 后台串行取帧匹配台标，确认只增挂链；未命中/失败一律不动，宁缺毋滥。
    // Recreate 换皮会重跑 OnCreate：进程级只订阅一次，防事件翻倍。
    private static bool _frameProbeHooked;
    private static void HookFrameProbe(TaoLive.Services.ProbeScheduler probe)
    {
        if (_frameProbeHooked) return;
        _frameProbeHooked = true;
        probe.BatchCompleted += () => FrameProbeService.EnqueueAliveSources();
    }

    private async Task<bool> ProbeChannelAsync(Channel ch)
    {
        var ok = await ProbeChannelCoreAsync(ch).ConfigureAwait(false);
        if (ok)
        {
            if (_netGuard.OnSuccess()) HandleNetRecovered();
        }
        else
        {
            _netGuard.OnFailure();
        }
        return ok;
    }

    private async Task<bool> ProbeChannelCoreAsync(Channel ch)
    {
        // 热备保温（老板 2026-11-25 九件套定稿·Top4-B）：探活首通后不急着收工，把同台备援取票口的票
        // 顺手焐热（ResolveAsync 自落 5 分钟缓存）——真断流切备援时票已在手，省一次完整换票来回。
        // 封顶 2 张备援票：够断流切换零等待，不把探活轮变成取票风暴；缓存命中轮零网络（5 分钟内复用）。
        // 探活降载（方案⑦）：频道账还热（Alive 且账龄<复探间隔）时首通即收，不做备援焐票——最小拉流量。
        var freshAlive = _precheck.SourceHealthOf(ch) is { State: ChannelHealth.Alive, CheckedAtMs: > 0 } hot
            && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - hot.CheckedAtMs < _precheck.AliveRecheckIntervalMs;
        var ok = false;
        var warmed = 0;
        foreach (var ep in ch.Sources)
        {
            if (!ep.IsValid) continue;
            try
            {
                if (ep.Ticket != SourceTicketKind.Direct)
                {
                    // 统一发令处（老板 2026-12-02 拍板「预检收编」）：预检索票进 Ticket 道、真拉流进 Probe 道排队；
                    // 播放优先、严格道序。弱网期四道挂起让路播放——弱网样本 10 分钟滑窗过期后
                    // IsWeakNetwork 自动回正常、探测恢复，不会永久卡死。守卫喂点在外层直通不进队列。
                    IDisposable? ticketLease = await AcquireOutboundAsync(TaoLive.Services.OutboundScheduler.Lane.Ticket).ConfigureAwait(false);
                    string? url;
                    try { url = await _resolver.ResolveAsync(ep, ch.Id, ch.Name).ConfigureAwait(false); }
                    finally { ticketLease?.Dispose(); }
                    if (!string.IsNullOrEmpty(url))
                    {
                        IDisposable? pullLease = await AcquireOutboundAsync(TaoLive.Services.OutboundScheduler.Lane.Probe).ConfigureAwait(false);
                        bool pulled;
                        try { pulled = await StreamProbe.PullAsync(url, Catalog.TicketResolver.ClientUserAgent).ConfigureAwait(false); }
                        finally { pullLease?.Dispose(); }
                        if (pulled)
                        {
                            if (!ok)
                            {
                                ok = true;
                                if (freshAlive) break; // 方案⑦最小拉流量：账还热的台首通即收，不做备援焐票
                                continue; // 首通：继续走剩余备援焐票
                            }
                            if (++warmed >= 2) break;         // 备援票封顶，焐够即收
                            continue;
                        }
                        CrashNet.Record($"[探活] {ch.Name} 取票成功但真拉流失败（{HostOf(ep)}），判死");
                    }
                    // 探活失败明细（埋点补充 2026-11-15）：此前单源失败静默落下一源，全断才判死——补失败源与原因明细
                    if (!ok) CrashNet.Record($"[探活] {ch.Name} 取票口失败（{HostOf(ep)}，返回空）");
                }
                else
                {
                    if (ok) break; // 已有通路：直连无票可焐，不再多连（保温只对取票口端点）
                    using var req = new HttpRequestMessage(HttpMethod.Get, ep.Url);
                    req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 8191);
                    // 统一发令处：直连探活进 Probe 道排队（同上口径；弱网挂起自愈，守卫喂点直通）
                    IDisposable? probeLease = await AcquireOutboundAsync(TaoLive.Services.OutboundScheduler.Lane.Probe).ConfigureAwait(false);
                    HttpResponseMessage res;
                    try { res = await PrecheckHttp.SendAsync(req).ConfigureAwait(false); }
                    finally { probeLease?.Dispose(); }
                    using (res)
                    {
                    if ((int)res.StatusCode < 400)
                    {
                        // vc86 老板令·广告源剔除（央六慢连跳广告源实锤）：内容校验——读分片首字节，
                        // 首个非空白字节是 '<' 即 HTML 广告壳（真源是 #EXTM3U/0x47 二进制），判死落下一源
                        var head = await res.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                        byte first = 0;
                        foreach (var b in head)
                        {
                            if (!char.IsWhiteSpace((char)b)) { first = b; break; }
                        }
                        if (first == (byte)'<')
                        {
                            CrashNet.Record($"[探活] {ch.Name} 直连探活命中 HTML 广告壳（{HostOf(ep)}），判死");
                        }
                        else
                        {
                            ok = true; // 首通：继续走剩余取票口备援焐票
                            continue;
                        }
                    }
                    // [日志瘦身 2026-12-12 令] 正常探活结果不落账：预检 5 分钟一轮扫全台表，
                    // 逐源落账=刷屏主犯；判死/异常沿（上方各条）保留，正常 HTTP 响应不写。
                    // CrashNet.Record($"[探活] {ch.Name} 直连探活 HTTP {(int)res.StatusCode}（{HostOf(ep)}）");
                    } // using(res)：响应体用完即弃
                }
            }
            catch (Exception ex)
            {
                if (!ok) CrashNet.Record($"[探活] {ch.Name} 源探活异常（{HostOf(ep)}）：{ex.Message}"); // 单源失败落下一源；全断才判死
            }
        }
        return ok;
    }

    /// <summary>台账端点主机（埋点补充 2026-11-15）：URL 原文太长不进台账，只记主机；解析失败记原串截尾。</summary>
    private static string HostOf(SourceEndpoint ep)
    {
        try { return new Uri(ep.Url, UriKind.Absolute).Host; }
        catch { return ep.Url.Length > 48 ? ep.Url[..48] : ep.Url; }
    }

    /// <summary>断网恢复沿（方案书 v82）：网络恢复自动重连失败终态的当前台，静默自愈不打断用户操作；
    /// 退避账窗内不抢跑（既有重试节奏不动），回主线程泵再动会话。</summary>
    private void HandleNetRecovered()
    {
        _main.Post(() =>
        {
            var cur = _manager.Current;
            if (cur is null || cur.State != PlaybackState.Failed) return;
            if (!_manager.TryManualRetry(cur.CurrentChannel?.Id ?? string.Empty, out _)) return;
            PlayAt(_currentIndex); // 静默重连：无 Toast，起播走既有状态机
        });
    }

    /// <summary>事件驱动预检（优化6，老板令「换台后/弱网才跑+周期兜底」）：常驻 20 秒一轮退役——
    /// 换台沿/弱线沿各踢一脚（KickPrecheckSoon，10 秒起播稳定窗后上路），周期兜底放宽到 5 分钟
    /// 保健康点新鲜。探活仍逐台自过全局单车道（ChannelPrecheck 内部口径不变），健康点账本照旧；
    /// 取消账（CTS）保留：停预检即在途轮收场。</summary>
    private void StartPrecheckLoop()
    {
        StopPrecheckLoop();
        _precheckCts = new System.Threading.CancellationTokenSource();
        var ct = _precheckCts.Token;
        _scheduler?.Register(new TaoLive.Scheduler.BackgroundScheduler.Job
        {
            Name = "precheck-round",
            Interval = TimeSpan.FromMinutes(5), // 优化6：周期兜底（事件驱动为主，周期只保鲜度）
            Tier = TaoLive.Scheduler.BackgroundScheduler.ScheduleTier.Scout,
            Work = async _ =>
            {
                try { await _precheck.RunAsync(PrecheckQueue(), ct, keepKnownState: true).ConfigureAwait(false); }
                catch (System.OperationCanceledException) { /* 停预检：在途轮收场 */ }
                catch { /* 单轮失败下轮再来 */ }
            },
        });
    }

    /// <summary>预检事件踢脚（优化6）：换台沿/弱线沿调用，10 秒起播稳定窗后插队跑一轮；
    /// 快速连切只取最后一代（换代作废旧踢脚），幂等不重入。</summary>
    private int _precheckKickSeq; // 踢脚代数：换台/弱线即换代
    private void KickPrecheckSoon()
    {
        int seq = System.Threading.Interlocked.Increment(ref _precheckKickSeq);
        _main.PostDelayed(new Java.Lang.Runnable(() =>
        {
            if (seq != System.Threading.Volatile.Read(ref _precheckKickSeq)) return; // 已换代：旧踢脚作废
            if (!_precheckEnabled) return;
            _scheduler?.TriggerNow("precheck-round");
        }), 10_000);
    }

    /// <summary>预检轮次序（老板批 2026-11-16 第③条：体检顺序重排）——默认台与收藏台排最前、其余原序垫后：
    /// 装上后第一批绿点先落在用户马上要看的台上，不再陪全表慢慢排队。同台变体由 RunAsync 按首现位置归组，
    /// 健康账按 SourceId:EpgKey 记账，归并重复变体不重复计账。
    /// 收藏走快照 _favoritesView（vc84 首轮交叉审查修）：本方法跑在调度泵线程，
    /// HashSet 工作集只许主线程摸——这里只读快照，不碰工作集。</summary>
    private List<Channel> PrecheckQueue()
    {
        var rest = new List<Channel>(_channels.Count);
        var favorites = new List<Channel>();
        Channel? def = null;
        var fav = _favoritesView; // 取一次快照引用，整轮口径一致
        int defIdx = DefaultChannelIndex(fav);
        for (int i = 0; i < _channels.Count; i++)
        {
            var ch = _channels[i];
            if (i == defIdx) def = ch; // 默认台（收藏第一个/列表首位）置顶
            else if (fav.Contains(ch.Id)) favorites.Add(ch); // 收藏台次之
            else rest.Add(ch);
        }
        var ordered = new List<Channel>(_channels.Count);
        if (def is { } d) ordered.Add(d);
        ordered.AddRange(favorites);
        ordered.AddRange(rest);
        return ordered;
    }

    private void StopPrecheckLoop()
    {
        _precheckCts?.Cancel();
        _precheckCts = null;
        _scheduler?.Unregister("precheck-round"); // 收编③：登记路一并退役（调度器跑完当前轮自然收口）
    }

    /// <summary>备援候选健康提示（收口批①轻排序只读账，不写账）：
    /// 候选 URL 对上台目录内来源变体（同址匹配），取健康账结论——活源带核验时间（账新者在前，越旧权重越低）；
    /// 无账/未探返回 null（保持注册表纪律序）。只动同台内排序，不改台间顺序（v28 条款）。</summary>
    private FallbackQueueSource.FallbackHealthHint? FallbackHealthHintOf(SourceEndpoint endpoint)
    {
        long bestAt = 0;
        var best = ChannelHealth.Unknown;
        foreach (var ch in _channels)
        {
            if (ch.Unavailable) continue;
            var hasUrl = false;
            foreach (var s in ch.Sources)
            {
                if (string.Equals(s.Url, endpoint.Url, StringComparison.Ordinal)) { hasUrl = true; break; }
            }
            if (!hasUrl) continue;
            var entry = _precheck.SourceHealthOf(ch);
            if (entry is null) continue;
            if (entry.CheckedAtMs > bestAt) { bestAt = entry.CheckedAtMs; best = entry.State; }
        }
        return best == ChannelHealth.Unknown ? null : new FallbackQueueSource.FallbackHealthHint(best == ChannelHealth.Alive, bestAt);
    }

    /// <summary>画面等比缩放铺满（老板 2026-12-02 令接线）：内核探得真实宽高按真实比例 cover（盖满裁切），
    /// 未知回落 16:9。电视屏主流 16:9，非 16:9 源不再拉伸变形。</summary>
    private void ApplyVideoAspect()
    {
        if (_videoView is null || _playerPage is null) return;
        int cw = _playerPage.Width, chh = _playerPage.Height;
        if (cw <= 0 || chh <= 0) return;
        double target = _videoW > 0 && _videoH > 0 ? (double)_videoW / _videoH : 16.0 / 9.0;
        double vw = Math.Max(cw, chh * target); // 等比放大到盖满：短边方向必满，另一向按真实比例外溢
        double vh = Math.Max(chh, cw / target);
        // 布局风暴断根（云测 47190309682 手机端 ANR 实锤，两端同款）：本方法挂 _videoView.LayoutChange，
        // 回调内无条件赋新 LayoutParameters=requestLayout during layout→置 LAYOUT_REQUIRED→下一拍
        // LayoutChange 必发→vsync 级无限 relayout，主线程被灌满、输入 5 秒超时 ANR。尺寸未变不赋参。
        int tw = (int)vw, th = (int)vh;
        if (!(_videoView.LayoutParameters is FrameLayout.LayoutParams clp
              && clp.Width == tw && clp.Height == th
              && clp.Gravity == GravityFlags.Center))
        {
            _videoView.LayoutParameters = new FrameLayout.LayoutParams(tw, th)
            { Gravity = GravityFlags.Center }; // 居中，FrameLayout 默认裁掉溢出（cover 裁切）
        }
    }

    private void SwitchToCurrent(string? pinUrl = null)
    {
        var ch = _channels[_currentIndex];
        WatchSeal(); // 观看时长记账（刀三）：换台即封上一段账（账本口径=真实观看时长）
        _lastVideoFrameAtMs = System.Environment.TickCount64; // #75：换台即续账，防旧台陈帧误触只出声兜底
        _surfaceAttachConfirmed = false; // 挂面守卫：换台清出画确认账，新台未见出画前守卫在班
        _surfaceGuardSinceMs = System.Environment.TickCount64;
        _attachTriesStateEdge = 0; _attachTriesShowPlayer = 0; _attachTriesTexture = 0; // 挂面守卫取证：换台重新计数
        _stallRebuildCount = 0;
        _videoW = 0; _videoH = 0; // 换台清视频宽高账（老板 2026-12-02 令）：新台探得前回落 16:9
        _gateDot = GateDotState.Accumulating; // 换台圆点回灰（攒流中），首帧到沿变绿
        // 频道上下文由内核 Play 自取（每会话独享内核，双实例不共用上下文）
        if (_manager.Current is { } cur && cur.CurrentChannel?.Id == ch.Id)
        {
            if (pinUrl is null) cur.RebuildSameSource("切回"); // 同频道原地重起播（切回口径）
            else cur.SwitchToUrl(pinUrl); // 点名源（展开选源批）：同台在播直接切线
        }
        else
        {
            _manager.SwitchTo(ch, pinUrl, OnSwitchRejected); // 静默丢弃补信号（老板令 12-04）：端壳对账回写
        }
        ShowLoading(ch);    // 亮牌（雷二·延迟亮）：0.8 秒没出首帧才亮，首帧落地即撤
        RefreshEpg(ch);     // 顶部跑马灯：换台先清场再拉，台名并入行首（台名顶条闪现退役·原型09）
    }

    /// <summary>切台被静默丢弃的端壳对账（老板令 12-04）：索引回实播台+刷列表+信息条如实告知，
    /// 不让「正在看」说谎。映射未挂起（待 Ready 冲账）与正常投递不走此路。</summary>
    private void OnSwitchRejected(Channel rejected, string _)
    {
        _main.Post(() =>
        {
            ReconcileCurrentIndex();
            var liveName = _manager?.Current?.CurrentChannel?.Name;
            ShowToast(liveName is null
                ? $"「{rejected.Name}」未收录"
                : $"「{rejected.Name}」未收录，仍在播 {liveName}");
        });
    }

    /// <summary>亮牌（雷二·延迟亮）：换台后 0.8 秒内没出首帧才亮，明确反馈「没死机」；
    /// 真机反馈批#16：文字亮到本台第一帧真出画才撤，期间带「约还需X秒出画」倒计时。</summary>
    private void ShowLoading(Channel ch)
    {
        int seq = ++_loadingSeq;
        _veilChannelName = ch.Name;                       // #16：倒计时文案台名
        _switchAtMs = System.Environment.TickCount64;     // #16：出画耗时账起点（进指数均值）
        _loadingText.Text = $"正在连接 {ch.Name}";
        _main.PostDelayed(() =>
        {
            if (seq != _loadingSeq) return; // 已换台/已出画：旧牌作废
            if (_manager.Current is { } s && s.State is PlaybackState.Buffering or PlaybackState.Idle or PlaybackState.Reconnecting)
            {
                ShowSwitchVeil(); // 文字带底亮（真机反馈批#2 修：遮罩底即时不透明水墨深底）
                _loadingText.Visibility = ViewStates.Visible;
                StartVeilCountdown(ch.Name); // #16：倒计时起跑，每秒刷新到真出画
            }
        }, 800);
    }

    /// <summary>换台遮罩（vc53 铺干净底色口径，真机反馈批#2/#8 修）：换台过渡即铺不透明水墨深底盖旧画面，
    /// 新流首帧到齐才撤。#73 Loading 全程在场修（2026-11-15 老板令）：内核反复上报缓冲会多次走到这里——
    /// 此前每次重铺都把字样藏掉、停掉倒计时，老板实锤「全程全黑屏没有 Loading」。改：字样跟遮罩同寿命，
    /// 有台名即亮字并重启倒计时（亮到真出画一并撤）；失败终态由调用方先清台名（空态接管）。</summary>
    private void ShowSwitchVeil()
    {
        _veilSeq++; // 遮罩换代：旧代迟到的撤牌/安全网全部作废（快速连切防串）
        StopVeilCountdown();
        if (_veilChannelName is { } name)
        {
            _loadingText.Text = $"正在连接 {name}";
            _loadingText.Visibility = ViewStates.Visible;
            StartVeilCountdown(name);
        }
        else
        {
            _loadingText.Visibility = ViewStates.Gone;
        }
        _loadingPanel.Visibility = ViewStates.Visible;
    }

    private void HideSwitchVeil()
    {
        StopVeilCountdown(); // #16：出画/兜底即停倒计时（真出画=VeilFrameTick 走这里，字与底一并撤）
        _loadingPanel.Visibility = ViewStates.Gone;
    }

    /// <summary>出画倒计时（真机反馈批#16）：亮牌文字不因内核 Ready 提前消失，亮到本台第一帧真出画；
    /// 「约还需X秒」按进程级出画耗时指数均值倒着算，每秒刷新，下限 1 秒——不吹精确，给得住预期。</summary>
    private void StartVeilCountdown(string channelName)
    {
        StopVeilCountdown();
        var runnable = new Java.Lang.Runnable(() =>
        {
            if (_loadingPanel.Visibility != ViewStates.Visible) return; // 遮罩已撤：倒计时随亡
            if (_veilAwaitingReveal)
            {
                // #73 修：等待出画才刷倒计时；未到 Playing 前只续拍（字样保持「正在连接 X」不闪断）
                var remainMs = RevealEtaMs - (System.Environment.TickCount64 - _switchAtMs);
                int remain = Math.Max(1, (int)Math.Round(remainMs / 1000.0));
                _loadingText.Text = $"正在连接 {channelName}\n约还需 {remain} 秒出画";
            }
            _main.PostDelayed(_veilCountdown!, 1000);
        });
        _veilCountdown = runnable;
        _main.PostDelayed(runnable, 1000);
    }

    private void StopVeilCountdown()
    {
        if (_veilCountdown is null) return;
        _main.RemoveCallbacks(_veilCountdown); // 先摘再释放（闪退镜黄⑨同款）：窗口内换台不提前触发
        _veilCountdown.Dispose();
        _veilCountdown = null;
    }

    // —— 底部节目单（vc53 B 包第 14 项：官方接口，没数据不硬造） ———

    /// <summary>换台即刷新：先清空+隐藏旧节目单条，后台拉官方节目单，有数据才亮底部节目区并按 7 秒计时收起；
    /// 失败/映射外/无数据静默隐藏（vc53 RefreshEpg 同口径）。
    /// vc82 收编评估（2026-11-16）：不进调度器不过车道——节目单是换台即显的界面直拉路（当前壳序号作废旧账、
    /// 结果回主线程泵），进调度器会被长轮次（预检轮 10 分钟级）压住晚到不可接受；请求自带 6 秒超时、
    /// 失败静默、单请求低频，不构成抢网面。开机默认台焐热同理保持内联（开机链路顺序定死，不是后台路）。</summary>
    private void RefreshEpg(Channel ch)
    {
        int seq = ++_epgSeq;
        _epgHasData = false;
        _epgBarActive = false;
        if (_epgPanel != null)
        {
            _epgMarquee!.Text = "";
            _epgPanel.Visibility = ViewStates.Gone;
        }
        StopEpgMarquee();
        _epgNowTitle = null;
        _epgChannelName = ch.Name; // 台名并入行首（换台台名顶条闪现退役）
        _epgNextText = null;
        _lastEpgClock = "";
        _ = Task.Run(() =>
        {
            (CntvEpgClient.Entry Now, List<CntvEpgClient.Entry> Next)? result = null;
            try { result = _epg.Fetch(ch.EpgKey); }
            catch { /* 官方接口失败按无数据，不硬造 */ }
            _main.Post(() =>
            {
                if (seq != _epgSeq || _epgPanel is null) return; // 换台后旧节目单作废
                if (result is null)
                {
                    // 老板令 2026-11-17 EPG 播放页联动：官方缺表降级出卡只显画面时刻（不再整条隐藏）；
                    // _epgHasData 维持 false——缺表卡是一次性提示，抽屉收起后不复活
                    _epgNowTitle = null;
                    UpdateEpgClock();
                    ShowEpgBar();
                    return;
                }
                var (now, next) = result.Value;
                string Clock(DateTime t) => t.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
                // 老板令 2026-11-17 EPG 播放页联动：节目单条改显「当前节目名 + 画面时刻」，画面时刻随水位秒泵跟刷
                _epgNowTitle = now.Title;
                _epgHasData = true;
                _epgNextText = next.Count > 0 ? $"{Clock(next[0].Start)} {next[0].Title}" : null; // 接下来一档（原型09）
                UpdateEpgClock();
                ShowEpgBar();
            });
        });
    }

    /// <summary>跑马灯亮出（2026-12-13 深夜老板令：恢复 7 秒自动收起，常驻退役——老板真机问「为什么不会消失了」）。</summary>
    private void ShowEpgBar()
    {
        _epgBarActive = true;
        UpdateEpgVisibility();
        ScheduleEpgAutoHide();
    }

    private long _epgHideSeq;   // 亮出账：每次亮出 +1
    private long _epgHideArmed; // 已挂表账：到点比对，期间有新亮出即作废
    private Java.Lang.Runnable? _epgHideTick;

    /// <summary>7 秒自动收起（老板 2026-12-13 深夜令恢复原口径）：期间换台/关抽屉重亮都会重置计时。</summary>
    private void ScheduleEpgAutoHide()
    {
        _epgHideSeq++;
        _epgHideArmed = _epgHideSeq;
        if (_epgHideTick is null)
            _epgHideTick = new Java.Lang.Runnable(() =>
            {
                if (_epgHideArmed != _epgHideSeq) return; // 期间有新亮出：本笔作废
                _epgBarActive = false;
                UpdateEpgVisibility();
            });
        _main.RemoveCallbacks(_epgHideTick);
        _main.PostDelayed(_epgHideTick, 7_000);
    }

    /// <summary>跑马灯显隐单点：内容在班且无遮挡页才亮——抽屉与全屏页（诊断/进阶/退出弹窗）打开收起，
    /// 设置面板打开保留（2026-12-13 老板令·原型09）。</summary>
    private void UpdateEpgVisibility()
    {
        if (_epgPanel is null) return;
        bool covered = _listOpen || _diagPageOverlay != null || _advOverlay != null
            || _licenseOverlay != null || _exitDialog != null;
        bool show = _epgBarActive && !covered;
        _epgPanel.Visibility = show ? ViewStates.Visible : ViewStates.Gone;
        if (show) StartEpgMarquee(); else StopEpgMarquee();
    }

    /// <summary>v22 第 13 项：抽屉打开收跑马灯（隐藏+停滚动泵），节目单条压在抽屉下且不叠字。</summary>
    private void SuppressEpgForDrawer() => UpdateEpgVisibility();

    // —— 顶部跑马灯滚动泵（2026-12-13 老板令·原型09）：translationX 匀速滚动，
    //    文本更新只换字不动偏移（水位秒泵跟刷不重置滚动位置）；放得下不滚。
    //    性能优化 2026-12-16：主线程 16ms 自管 tick 改 ValueAnimator 属性动画（vsync 对齐驱动，
    //    免 Handler 空转排队）；显隐单点 UpdateEpgVisibility 已按页面遮挡起停=页面不可见即暂停，视觉不变。 ——

    private void StartEpgMarquee()
    {
        if (_epgMarqueeRunning || _epgMarquee is null) return;
        _epgMarqueeRunning = true;
        _epgScrollLastMs = System.Environment.TickCount64;
        var anim = _epgScrollAnim;
        if (anim is null)
        {
            anim = ValueAnimator.OfFloat(0f, 1f)!;   // 绑定标注可空，实际不返回空（2026-12-16 电视编译 CS8602 修复）
            anim.SetDuration(EpgMarqueeTickMs);      // 16ms 一帧步进（与原 tick 同频，视觉不变）
            anim.RepeatCount = ValueAnimator.Infinite;
            anim.RepeatMode = ValueAnimatorRepeatMode.Restart;
            anim.Update += (_, _) => EpgMarqueeStep();
            _epgScrollAnim = anim;
        }
        anim.Start();
    }

    private void StopEpgMarquee()
    {
        if (!_epgMarqueeRunning) return;
        _epgMarqueeRunning = false;
        _epgScrollAnim?.Cancel();
        if (_epgFlashText is not null) { _epgFlashText = null; _lastEpgDrawn = null; } // 闪现中断：还账，下次亮出重画节目内容
    }

    private void EpgMarqueeStep()
    {
        if (!_epgMarqueeRunning || _epgMarquee is null) return;
        // 提示闪现到期：还节目内容（强制重画+还字色，防「没变不刷」跳过还原）
        if (_epgFlashText is not null && System.Environment.TickCount64 >= _epgFlashUntilMs)
        {
            _epgFlashText = null;
            _lastEpgDrawn = null;
            _epgMarquee.SetTextColor(InkTranslucency.TextPrimary(this));
            _epgMarquee.SetTypeface(_epgMarquee.Typeface, TypefaceStyle.Normal);
            UpdateEpgClock();
        }
        long now = System.Environment.TickCount64;
        float dt = (now - _epgScrollLastMs) / 1000f;
        _epgScrollLastMs = now;
        if (dt > 0)
        {
            // 闪现期文本归提示所有（含超宽滚动）；平时归节目内容
            var text = _epgFlashText ?? _epgMarquee.Text?.ToString() ?? "";
            float textW = _epgMarquee.Paint?.MeasureText(text) ?? 0f;
            int viewW = _epgMarquee.Width;
            if (viewW <= 0 || textW <= viewW)
            {
                if (_epgMarquee.Gravity != GravityFlags.Center) _epgMarquee.Gravity = GravityFlags.Center; // 放得下居中（老板 2026-12-13 令）
                if (_epgScrollX != 0) { _epgScrollX = 0; _epgMarquee.TranslationX = 0f; }
            }
            else
            {
                if (_epgMarquee.Gravity != GravityFlags.Left) _epgMarquee.Gravity = GravityFlags.Left; // 超宽左对齐开滚
                _epgScrollX -= UiScale.Px(EpgMarqueeSpeedDp) * dt;
                if (_epgScrollX < -(textW + UiScale.Px(EpgMarqueeGapDp))) _epgScrollX = viewW; // 滚出左边从右边重进
                _epgMarquee.TranslationX = _epgScrollX;
            }
        }

    }

    private void AttachSurfaceIfShown()
    {
        if (_onPlayerPage && _textureSurface is { } surface)
            _manager.Current?.AttachSurface(surface.Handle);
    }

    // —— 视频载体挂面（SurfaceView，12-13 顿感根治令） ——————————————————

    /// <summary>Holder 面就绪：直接挂 Holder 自有面并补挂当前会话（首帧创建/回前台重建同路径）。</summary>
    private void OnSurfaceReady(Surface surface)
    {
        _textureSurface = surface; // Holder 自有面：壳层不释放不重建，销毁沿统一走 OnSurfaceGone
        _attachTriesTexture++; // 挂面守卫取证：显面沿挂面尝试计数
        AttachSurfaceIfShown();
    }

    /// <summary>Holder 面销毁：摘会话面；面归 Holder 所有，不 Release 随其销毁。</summary>
    private void OnSurfaceGone()
    {
        _manager.Current?.DetachSurface();
        _textureSurface = null;
    }

    /// <summary>在屏取帧（内容认证钩子）：SurfaceView 无 GetBitmap，走 PixelCopy 异步抠当前帧归一；
    /// 主线程调用直接放行（不阻塞 UI），取不到/超时返回 null 放行（认证是闸不是墙）。</summary>
    private ContentCertify.GrayFrame? CaptureScreenFrame()
    {
        int w = _videoView.Width, h = _videoView.Height;
        if (w <= 0 || h <= 0) return null;
        if (_videoView.Holder?.Surface is not { } sf || !sf.IsValid) return null;
        if (Looper.MainLooper?.Thread == Looper.MyLooper()?.Thread) return null; // 主线程不阻塞：放行
        lock (_certifyLock)
        {
            // 位图/回发 Handler 复用（性能令）：认证低频但一帧全屏 ARGB 8MB 级，逐帧分配喂 GC 不划算
            if (_certifyBmp is null || _certifyBmp.Width != w || _certifyBmp.Height != h)
            {
                _certifyBmp?.Dispose();
                _certifyBmp = Bitmap.CreateBitmap(w, h, Bitmap.Config.Argb8888!);
            }
            if (_certifyBmp is null) return null;
            _certifyHandler ??= new Handler(Looper.MainLooper!);
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            PixelCopy.Request(sf, _certifyBmp,
                new OnCopyFinished(r => tcs.TrySetResult(r)), _certifyHandler);
            try
            {
                if (!tcs.Task.Wait(300)) return null; // 超时放行（认证是闸不是墙）
                return NormalizeCertifyFrame(tcs.Task.Result ? _certifyBmp : null);
            }
            catch { return null; }
        }
    }

    private readonly object _certifyLock = new();  // 在屏取帧账锁：认证与换屏终检可能并发进
    private Bitmap? _certifyBmp;                   // 复用位图（尺寸变化才重建）
    private Handler? _certifyHandler;              // 复用回发 Handler

    private sealed class OnCopyFinished(Action<bool> cb) : Java.Lang.Object, PixelCopy.IOnPixelCopyFinishedListener
    {
        public void OnPixelCopyFinished(int result) => cb(result == (int)PixelCopyResult.Success);
    }

    /// <summary>源取帧（内容认证钩子）：MediaMetadataRetriever 按源 URL 取帧归一（FrameProbeService 同范式）。
    /// 对齐口径（2026-12-09 换屏终检修）：offsetUs≥0 取流内偏移时刻（热备本地水代理窗口头+对准偏移
    /// ≈在屏时刻，同刻才比得出同画）；-1=取流头（入库认证旧口径）。</summary>
    private static ContentCertify.GrayFrame? CaptureSourceFrame(string url, long offsetUs)
    {
        var retriever = new Android.Media.MediaMetadataRetriever();
        try
        {
            retriever.SetDataSource(url, new Dictionary<string, string>
            {
                ["User-Agent"] = WebTicketDesk.ClientUserAgent,
            });
            using var bmp = retriever.GetFrameAtTime(offsetUs < 0 ? -1L : offsetUs);
            return NormalizeCertifyFrame(bmp);
        }
        catch { return null; }
        finally { retriever.Release(); }
    }

    /// <summary>归一帧（64 宽灰度账）：等比缩到 64 宽逐像素转灰度；空图/异常返回 null 放行。</summary>
    private static ContentCertify.GrayFrame? NormalizeCertifyFrame(Android.Graphics.Bitmap? bmp)
    {
        if (bmp is null || bmp.Width <= 0 || bmp.Height <= 0) return null;
        try
        {
            const int normW = 64;
            var normH = Math.Max(1, (int)Math.Round((double)bmp.Height * normW / bmp.Width));
            using var scaled = Android.Graphics.Bitmap.CreateScaledBitmap(bmp, normW, normH, true);
            if (scaled is null) return null;
            var pixels = new int[normW * normH];
            scaled.GetPixels(pixels, 0, normW, 0, 0, normW, normH);
            var gray = new int[pixels.Length];
            for (var i = 0; i < pixels.Length; i++)
            {
                var p = pixels[i];
                var r = (p >> 16) & 0xFF; var g = (p >> 8) & 0xFF; var b = p & 0xFF;
                gray[i] = (r * 299 + g * 587 + b * 114) / 1000;
            }
            return new ContentCertify.GrayFrame(normW, normH, gray);
        }
        catch { return null; }
    }

    private sealed class SurfaceHook(MainActivity owner) : Java.Lang.Object, ISurfaceHolderCallback
    {
        public void SurfaceCreated(ISurfaceHolder holder) => owner.OnSurfaceReady(holder.Surface!);

        public void SurfaceChanged(ISurfaceHolder holder, Format format, int width, int height) { }

        public void SurfaceDestroyed(ISurfaceHolder holder) => owner.OnSurfaceGone();
    }

    // —— 看门狗泵（会话层 Tick：缓冲超时/卡流自救） ——————————————————

    /// <summary>#75 音画同出兜底（2026-11-15 老板令，泵 3 秒节拍内调；vc66 重写治「画一直黑几秒后全线路不可达」）：
    /// 「音出画不出」=内核 READY 态视频断供/慢热。vc66 三修：
    /// ①零帧判定窗随真机出画耗时自校准（RevealEtaMs 指数均值×2，下限 20 秒）——慢热盒子不被死窗掐死重起，
    ///   画面在路上就被拦下重起是「画永远出不来」的第一根因（真机实锤：以前无守卫等得久但等得到）；
    /// ②遮罩挂起期（出画倒计时中）同样值守——音频先出视频死时立刻走递进，不再干等安全网掀盖露黑；
    /// ③计数只认用户换台与帧恢复归零（Buffering 过渡清账缺陷已修），2 次重建→切线路→线路走完强制进换源队列，
    ///   备源耗尽即全线路不可达终态（空态文案接管），全程递进不原地打转。</summary>
    /// <summary>挂面守卫（12-11 老板令拍板，手机 2026-12-09 反馈批同口径，3 秒泵节拍内调）：
    /// 会话在播、输出面在手、人在播放页，起播满 10 秒仍未见出画（帧节拍/首帧沿均未确认）→ 补挂输出面。
    /// 根因=挂面沿丢失（ShowPlayer/OnSurfaceReady 抢在会话存在之前挂空后无人补，12-10 查实）。
    /// 补挂幂等（AttachSurface 重复调无害），自愈+台账落账双收；补挂后重新起算，仍未出画 10 秒后再补，不连发；
    /// 真零帧断供仍交只出声兜底递进，本守卫不掺和。</summary>
    private void PumpSurfaceGuard()
    {
        if (_surfaceAttachConfirmed) return;
        if (!_onPlayerPage || _textureSurface is null) return;
        if (_manager.Current is not { } cur
            || cur.State is not (PlaybackState.Playing or PlaybackState.Buffering)
            || cur.CurrentChannel is null) return;
        if (System.Environment.TickCount64 - _surfaceGuardSinceMs < 10_000) return;
        _surfaceGuardSinceMs = System.Environment.TickCount64;
        CrashNet.Record($"[挂面守卫] 起播未见出画，补挂输出面（出音不出画自愈）台={cur.CurrentChannel?.Name} 会话={cur.State} 挂面沿计数 状态沿={_attachTriesStateEdge} 显面={_attachTriesShowPlayer} 纹理={_attachTriesTexture}");
        AttachSurfaceIfShown();
    }

    private void PumpAudioOnlyGuard()
    {
        if (_manager.Current is not { } cur
            || cur.State != PlaybackState.Playing
            || cur.CurrentChannel is not { } ch)
        {
            return;
        }
        // vc66 ①：判定窗=20 秒与「2×真机出画耗时均值」取大——老版本基线（12 秒水位+解码）出画就在 13-16 秒起，
        // 窗口必须给慢热让够路；真死的快速通道走内核视频故障信号（OnVideoFault→账直接判过期），不靠窗硬等
        var zeroWindowMs = (long)Math.Max(20_000, RevealEtaMs * 2);
        if (_lastVideoFrameAtMs != 0 && System.Environment.TickCount64 - _lastVideoFrameAtMs < zeroWindowMs)
        {
            _stallRebuildCount = 0; // 有帧即清账：画面健康，重建计数归零
            return;
        }
        if (_lastVideoFrameAtMs == 0) return; // 尚未出过帧：起播极早期，过窗后再判（起播期看门狗同窗兜底）
        _lastVideoFrameAtMs = System.Environment.TickCount64; // 介入即重置：3 秒泵不连发
        if (_stallRebuildCount < 2)
        {
            _stallRebuildCount++;
            CrashNet.Record($"[只出声兜底] 零视频帧满 {zeroWindowMs}ms，同源重建第 {_stallRebuildCount} 次（{ch.Name}）");
            cur.RebuildSameSource("零帧重建"); // 同源快速重建：FailoverCount 归零，先试原路
        }
        else if (cur.CurrentLineIndex + 1 < cur.LineCount)
        {
            CrashNet.Record($"[只出声兜底] 同源重建 2 次未救回，切线路 {cur.CurrentLineIndex + 2}/{cur.LineCount}（{ch.Name}）");
            _stallRebuildCount = 0;
            cur.SwitchLine(cur.CurrentLineIndex + 1);
        }
        else
        {
            // vc66 ③：线路走完仍零帧不再静默挂 Playing——强制转换源队列，备源耗尽即不可达终态（带原因上屏）
            CrashNet.Record($"[只出声兜底] 线路走完仍零帧，强制换源队列（{ch.Name}）");
            _stallRebuildCount = 0;
            cur.ForceFailover("audio-only zero-frame");
        }
    }

    private string _lastWaterText = ""; // 上一拍页头第二行文案（水位+画面时刻）：读数不可靠期间保持显示，不闪归零（vc85 水位跟手令）
    private static long? _fpsWinStartMs;      // 实测帧率滑窗起点（老板 12-04 令「不要码率 要帧率FPS」，电视端同步手机；账随内核走，重建不孤儿）
    private static long _fpsWinLastTotal;     // 滑窗起点时的内核全量出帧计数（12-04 实锤：数 10Hz 节流拍把 25 帧源记成 8，改数帧不数拍）
    private static float _measuredFps;        // 最近一窗实测帧率（换内核/会话清账，真实不虚标；账随内核走）

    // —— 帧率×屏刷新对齐（12-13 老板真机反馈「电视版画面微卡」定案：25FPS 源在 60Hz 屏 2-2-3 拍交替顿挫）——
    // 源帧率稳定且屏支持对应刷新模式时，窗口显示模式切到帧率整数倍刷新率（25/50FPS→50Hz、30/60→60Hz），
    // 25 帧在 50Hz 每帧整 2 拍=节奏完美匀。SurfaceView 硬件层直通跟屏刷新，窗口级模式切换全屏生效。
    // 防抖：连续 2 窗同值才动手；切换后 10 秒冷静期；帧率变了才重切；换台/新壳清稳定账重判。
    private static int _alignedModeId;        // 当前已切显示模式（0=未切，系统默认）
    private static float _alignedForFps;      // 已切模式对应的源帧率（帧率变了才重切）
    private static long _lastAlignAtMs;       // 上次切换时刻（冷静期防频繁闪切）
    private static int _stableFpsCount;       // 帧率稳定计数（连续同值窗数）
    private static float _stableFpsValue;     // 稳定帧率值（±0.5 视为同值）
    private void TryAlignDisplayMode(float fps)
    {
        try
        {
            if (fps <= 0) return;
            long now = System.Environment.TickCount64;
            if (System.Math.Abs(fps - _stableFpsValue) < 0.5f) _stableFpsCount++;
            else { _stableFpsValue = fps; _stableFpsCount = 1; }
            if (_stableFpsCount < 2) return;                    // 帧率未稳住不动（防换台过渡期误切）
            if (now - _lastAlignAtMs < 10_000) return;          // 冷静期：切换有黑闪，10 秒内不重复
            if (_alignedModeId != 0 && System.Math.Abs(fps - _alignedForFps) < 0.5f) return; // 已对齐同帧率
            var display = WindowManager?.DefaultDisplay;
            var modes = display?.GetSupportedModes();
            if (display is null || modes is null || modes.Length == 0) return;
            float cur = display.RefreshRate;
            // 目标刷新率：帧率的整数倍（1–4 倍）里找屏实有模式；当前刷新已是整数倍=已匹配不动
            float best = 0f; double bestDiff = double.MaxValue;
            for (int mult = 1; mult <= 4; mult++)
            {
                float target = fps * mult;
                if (System.Math.Abs(target - cur) < 0.5f) return;   // 当前刷新已是帧率整数倍：节奏已匀
                if (target < 23f || target > 200f) continue;
                foreach (var m in modes)
                {
                    float d = System.Math.Abs(m.RefreshRate - target);
                    if (d < 0.5f && d < bestDiff) { bestDiff = d; best = m.RefreshRate; }
                }
            }
            if (best <= 0f) return;                             // 屏没有帧率整数倍模式：切不了（不硬切）
            foreach (var m in modes)
            {
                if (System.Math.Abs(m.RefreshRate - best) < 0.5f)
                {
                    var lp = Window!.Attributes!;
                    lp.PreferredDisplayModeId = m.ModeId;
                    Window.Attributes = lp;
                    AuraVideoEngine.SetDisplayTarget(AuraVideoEngine.DisplayW, AuraVideoEngine.DisplayH, best); // 刷新率账跟切走（整倍匹配判据吃真值，老板 12-14 拍板）
                    _alignedModeId = m.ModeId;
                    _alignedForFps = fps;
                    _lastAlignAtMs = now;
                    CrashNet.Record($"[帧率对齐] {fps:F0}FPS 源切屏刷新 {best:F0}Hz（模式 {m.ModeId}），节奏匀化");
                    break;
                }
            }
        }
        catch (Exception ex) { CrashNet.Record($"[帧率对齐] 失败不挡播放：{ex.Message}"); }
    }

    // —— 开画闸三色圆点（老板 2026-12-02 定稿：接，列表页同款样式）——————
    // 灰=闸未开（攒流中）、绿=闸开（首帧已出）、红=异常（内核报错/会话失败，救回变绿）。
    // 挂所有显示实时水位的地方：页头水位行/节目单条（TV）；诊断快照页为纯文本，以「开画闸：绿/灰/红」文字态呈现。
    private enum GateDotState { Accumulating, Opened, Faulted }
    private static int gateDotRecoverStreak; // 圆点翻红恢复账（六条拍板令②；账随内核走，重建不孤儿）
    private static GateDotState _gateDot = GateDotState.Accumulating;
    private string GateDotColor() => _gateDot switch
    {
        GateDotState.Opened => "#7ED182",  // 列表页同款绿
        GateDotState.Faulted => "#E97F7F", // 列表页同款红
        _ => "#B5C4D0",                    // 列表页同款灰
    };

    /// <summary>水位文案挂圆点（列表页同款「●」+着色）：圆点占首字符，正文跟后。
    /// 画质小字常驻圆点旁（老板 2026-12-04 令「电视=开画闸圆点旁小字常驻」）：跟在圆点后、正文前，
    /// 小号灰字不抢主行；数据口径与手机同款（AI 后值优先→源数据→「—」），随秒泵同拍跟刷。</summary>
    private Android.Text.ISpannable GateDotLine(string body)
    {
        var q = QualityReadout();
        var sp = new Android.Text.SpannableString($"● {q}  {body}");
        sp.SetSpan(new Android.Text.Style.ForegroundColorSpan(Android.Graphics.Color.ParseColor(GateDotColor())),
            0, 1, Android.Text.SpanTypes.ExclusiveInclusive);
        // 画质小字（2026-12-10 老板令：色号字号全部对齐水位行——不再降灰、不再缩号，跟水位文字同色同大）
        return sp;
    }

    /// <summary>画质读数单点（老板 12-04 令「显示加工后画面」＋12-04 改口令「不要码率 要帧率FPS」，与手机同口径）：
    /// 加工站真在产出（近 3 秒真出过帧，装载≠产出，每帧失败不虚挂）=加工后值——
    /// 加工产出=站实际输出尺寸（内核回写实际值，不用目标值冒充）、
    /// 合成产出=源帧率×2；站空/关/异常/装载但无产出=源数据（解码器实际输出+源帧率，内核不报帧率时用 2 秒滑窗实测账，真实不虚标）；
    /// 真在产出带档位标记（文案由站侧给，六条拍板令电视端同步）；连源数据都拿不到才「—」。
    /// 随秒泵逐拍跟刷；任何异常不外溢（站口径）。</summary>
    private string QualityReadout()
    {
        try
        {
            // 摘引擎（2026-12-05 令）：常规版无引擎装配，读数恒走源数据口径（与手机同步）——
            // 解码器实际输出+源帧率（内核不报帧率时用 2 秒滑窗实测账，真实不虚标）
            float? srcFps = (_processKernel as TaoLive.Kernel.Android.ExoPlayerKernel)?.SrcFrameRate;
            int w = _videoW, h = _videoH;
            // 实测优先（12-04 真机实锤：CCTV1 源自报帧率 8，实播 25 稳——元数据假值不虚标，电视端同步手机）：
            // 2 秒滑窗有账用实测账；实测未成形（起播头几秒）才用解码器自报值过渡
            float fps = _measuredFps > 0 ? _measuredFps : (srcFps ?? 0f);
            if (w <= 0 && fps <= 0) return "—";
            // 2026-12-10 老板令改口径：K 制按短边定档（1080→1K、1440→2K、2160→4K、4320→8K）；
            // 短边 <1080 仍按 P 制（888P/720P）（电视端同步手机）
            string res = w > 0 ? ResLabel(Math.Max(w, h), Math.Min(w, h)) : "";
            // 软硬解标识（2026-12-15 选路令，晚改口：分隔符统一用圆点与读数其余段一致）：帧率段后追加 ·HW/·SW；解码器未初始化不加后缀
            bool? decSw = (_processKernel as TaoLive.Kernel.Android.ExoPlayerKernel)?.VideoDecoderIsSoftware;
            string decTag = decSw is null ? "" : (decSw.Value ? "·SW" : "·HW");
            string fr = fps > 0 ? ((int)Math.Round(fps)).ToString(System.Globalization.CultureInfo.InvariantCulture) + "FPS" + decTag : "";
            string core = res.Length == 0 ? fr : (fr.Length == 0 ? res : $"{res}·{fr}");
            return core.Length == 0 ? "—" : core;
        }
        catch { return "—"; }
    }

    /// <summary>分辨率档标签（2026-12-10 老板令改口径：K 制按短边定档、与 Win 端对齐——
    /// 1080→1K、1440→2K、2160→4K、4320→8K；短边 &lt;1080 仍按 P 制，1080 本身不显 1.08K）。
    /// 旧口径（12-05 长边÷1000，1920→1.9K）已废——1080p 误标 1.9K 即此根因。</summary>
    private static string ResLabel(int longSide, int shortSide)
        => shortSide >= 4320 ? "8K"
         : shortSide >= 2160 ? "4K"
         : shortSide >= 1440 ? "2K"
         : shortSide >= 1080 ? "1K"
         : $"{shortSide}P";

    private string _lastEpgClock = "";  // 上一拍节目单条画面时刻：读数不可靠期间保持显示（老板令 2026-11-17 EPG 播放页联动）
    private string? _epgNowTitle;       // 当前节目名：null=官方缺表降级（节目单条只显画面时刻）

    /// <summary>当前画面水位读数单点：无会话按 0 计；读数不可靠（重接/换票/准备期）返回 null，各显示点自行保持上一拍。</summary>
    private long? BufferedMsNow()
    {
        var session = _manager.Current;
        if (session is null) return 0;
        return session.BufferedStockMs > 0 ? session.BufferedStockMs : (long?)null;
    }

    /// <summary>保真水位读数单点（vc157 对齐手机 vc152 两截相加口径，老板 2026-11-29 13:24 令「可以 覆盖不允许有缺口」）：
    /// 实时水位=所有未播可播画面的秒数=内核能直接播的（PlaybackSession.BufferedStockMs）+ 磁盘落盘未进内核的
    /// （消费位之后已灌段账 MediaCache.CurrentAheadMs）。两截被消费位天然切开不重不漏，和=未播可播总数。
    /// vc151 只读磁盘半截，内核那几秒漏报。防护：内核读不出按 0 计；磁盘未换代（null）该半截按 0 计不回退；
    /// 两截全读不出返回 null（显示层保持上一拍）。仅显示点（页头/节目单条）改读此单点；
    /// 水位稳闸泵保留内核读数 BufferedMsNow 口径不动（对齐手机 vc152）。</summary>
    private long? FaithfulAheadMs()
    {
        var session = _manager.Current;
        if (session is null) return 0; // 无会话按 0 计（原口径）
        long kernel = Math.Max(0, session.BufferedStockMs); // 内核读不出按 0 计（IPlayer 契约：无数≠见底）
        long? disk = MediaCache.CurrentAheadMs; // null=清单未换代：该半截按 0 计，不回退上一拍账
        if (disk is null && kernel <= 0) return null; // 两截全读不出：保持上一拍，不闪归零
        return kernel + (disk ?? 0);
    }

    /// <summary>画面绝对时刻单点：现在−水位换算（源头延迟可标定），HH:mm:ss。</summary>
    private static string PictureClock(long bufferedMs) => DateTime.Now.AddMilliseconds(-bufferedMs).ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>列表页头第二行（vc85 施工包5；vc157 对齐手机 vc152 保真口径）：「实时水位：XX秒 · 画面时刻：XX:XX:XX」。
    /// 实时水位=保真读数（FaithfulAheadMs 两截相加：内核 BufferedMs+磁盘已灌段账，覆盖不允许有缺口）；
    /// 画面时刻=现在−水位换算的绝对时刻（源头延迟可标定），同一拍一并跟刷，两读数同源不错位。
    /// 读数不可靠（两截全读不出）保持上一拍显示，只有真没货才显 0。</summary>
    private void UpdateWaterLevel()
    {
        if (_waterLevelText is null) return;
        var session = _manager.Current;
        bool switched = !ReferenceEquals(session, _lastWaterSession); // 会话换代=切台（老板 2026-12-04 令：切台归零不算跳变，不吃「保持上一拍」的毛刺账）
        _lastWaterSession = session;
        long? aheadMs = FaithfulAheadMs();
        if (switched)
        {
            // 切台瞬间：水位归零从新台重新涨（旧台读数不再挂屏）；画面时刻同拍归位到当前
            _lastHeadlineAheadMs = 0;
            if (aheadMs is null) aheadMs = 0;
        }
        else if (aheadMs is { } a) _lastHeadlineAheadMs = a;
        // 读不出≠没货：保持上一拍数值继续刷（圆点跟当前闸色、画面时刻跟钟走）——与节目单条同口径
        // （vc3 手机真机实锤：中断态整行冻结，画面时刻与控制条/节目单条错位）；
        // 切台换代除外（上方归零口径）：新台从 0 起涨，不挂旧台账
        _lastWaterText = HeadlineLine(_lastHeadlineAheadMs ?? 0);
        // 性能刀⑦扩容（2026-12-11 令）：泵全家「文本没变不刷」——页头行含画面时刻（秒级变），
        // 250ms 泵每拍重建 SpannableString＋setText 大半白做；圆点色与文案都没变才跳过。
        var headlineDot = GateDotColor();
        if (_lastHeadlineDrawn != _lastWaterText || _lastHeadlineDot != headlineDot)
        {
            _lastHeadlineDrawn = _lastWaterText;
            _lastHeadlineDot = headlineDot;
            _waterLevelText.TextFormatted = GateDotLine(_lastWaterText);
        }
    }

    private string? _lastHeadlineDrawn; // 性能刀⑦扩容：页头行上一拍文案（没变不刷）
    private string? _lastHeadlineDot;   // 性能刀⑦扩容：页头行上一拍圆点色

    private long? _lastHeadlineAheadMs; // 页头读数上一拍（读不出续刷不归零；切台换代归零重涨）
    private object? _lastWaterSession;  // 水位显示上一拍所属会话（切台检测锚：会话引用换代即归零）

    /// <summary>页头第二行文案单点：实时水位（整秒）+ 画面时刻（现在−水位，HH:mm:ss）。</summary>
    private static string HeadlineLine(long bufferedMs) =>
        $"实时水位：{(int)Math.Round(bufferedMs / 1000.0)}秒 · 画面时刻：{PictureClock(bufferedMs)}";

    /// <summary>播放页跑马灯跟刷（老板令 2026-11-17 EPG 播放页联动 + 2026-12-13 原型09）：
    /// 台名+正播节目名｜实时水位+画面时刻｜接下来一档，两读数与抽屉页头同源同拍，不错位；
    /// 官方缺表降级行首只留台名。文本更新不动滚动偏移（不重置滚动位置）。</summary>
    private void UpdateEpgClock()
    {
        if (_epgMarquee is null) return;
        if (_epgFlashText is not null) return; // 提示闪现期：文本归提示所有，水位泵让路
        long? aheadMs = FaithfulAheadMs(); // 保真读数单点（vc157 对齐手机 vc152 两截相加）
        if (aheadMs is { } a) _lastEpgAheadMs = a;
        // 读不出≠没货：保持上一拍数值继续刷（画面时刻跟钟走）——与页头同口径
        //（vc3 手机真机实锤：中断态整行冻结错位）
        // 性能刀⑦扩容（2026-12-11 令）：没变不刷——换字不动 _epgScrollX，滚动位置不重置
        _lastEpgClock = PictureClock(_lastEpgAheadMs ?? 0);
        var line = EpgMarqueeLine();
        if (line == _lastEpgDrawn) return;
        _lastEpgDrawn = line;
        _epgMarquee.Text = line;
    }

    private string? _lastEpgDrawn; // 性能刀⑦扩容：跑马灯上一拍文案（没变不刷）

    private long? _lastEpgAheadMs; // 跑马灯读数上一拍（读不出续刷不归零）

    /// <summary>跑马灯整行文案单点（2026-12-13 原型09）：台名+正播节目名｜实时水位+画面时刻｜接下来一档。</summary>
    private string EpgMarqueeLine()
    {
        var parts = new List<string>();
        if (_epgNowTitle is { } title) parts.Add($"{_epgChannelName}  {title}");
        else if (!string.IsNullOrEmpty(_epgChannelName)) parts.Add(_epgChannelName); // 缺表降级：行首只留台名
        parts.Add($"实时水位：{(int)Math.Round((_lastEpgAheadMs ?? 0) / 1000.0)}秒 · 画面时刻：{_lastEpgClock}");
        if (_epgNextText is { } n && n.Length > 0) parts.Add($"接下来 {n}");
        return string.Join("  ｜  ", parts);
    }

    private bool _waterPumpRunning;
    private long? _stableSinceMs; // 水位连续高于 15 秒线的起算点（TickCount64 口径）

    /// <summary>水位稳判据（老板放行口径 2026-11-17 定稿）：连续 15 秒 &gt; 15 秒线——线与窗都是 15 秒，一把尺。</summary>
    private const long WaterStableLineMs = 15_000;
    private const long WaterStableWindowMs = 15_000;

    /// <summary>后台动作过资源闸（老板 2026-12-02 令③「所有后台行为无条件避让当前播放」，与 Phone 同步）：
    /// 闸放行才上路——无播放放行，播放期仅水位中线（目标一半）以上放行；弱网一律让路。
    /// 闸不放行即本轮弃做（预热/预取全幂等，错过等下轮/下次换台再补，不排队不等闸=不占车道）；
    /// 组合根未就绪（无闸可过）按直跑兜底，不挡启动。</summary>
    private static async Task RunGatedAsync(string purpose, Func<Task> work)
    {
        var gate = TaoLive.App.AppHost.Initialized
            ? TaoLive.App.AppHost.Services.GetService<TaoLive.Contracts.IResourceGate>()
            : null;
        if (gate is null)
        {
            await work().ConfigureAwait(false);
            return;
        }
        if (!gate.TryAcquire(purpose, out var lease)) return; // 播放优先：闸不放行即弃做
        try { await work().ConfigureAwait(false); }
        finally { lease.Dispose(); }
    }

    private TaoLive.Contracts.IResourceGate? _playbackGate;
    /// <summary>新底层资源闸（组合根进程级只建一次；InitAsync 后台点火，未就绪按 null 让旧口径走）。</summary>
    private TaoLive.Contracts.IResourceGate? PlaybackGate
    {
        get
        {
            if (_playbackGate is not null) return _playbackGate;
            if (TaoLive.App.AppHost.Initialized)
                _playbackGate = TaoLive.App.AppHost.Services.GetService<TaoLive.Contracts.IResourceGate>();
            return _playbackGate;
        }
    }

    /// <summary>水位稳驱动（vc86 放行口径，秒泵每拍驱动）：会话不在播=开机/空闲/失败档放行（边界①）并清账；
    /// 在播但读数不可靠=判稳窗冻结（边界④：不推进不清零）；读数连续 15 秒&gt;15 秒线才判稳，掉线即清账。
    /// 判稳期间偷拉主源由 StealthPipeline 让路闸同尺暂停（F3 修：防 15s 线振荡活锁）。</summary>
    private void UpdateWaterStable()
    {
        var session = _manager.Current;
        var gate = PlaybackGate;
        if (session is null || session.State != PlaybackState.Playing)
        {
            _stableSinceMs = null;
            BackgroundLane.SetWaterStable(true); // 无画面在播：后台不憋，开机档放行
            gate?.SetPlaybackActive(false); // 停播清水位：资源闸回无播放口径（老板 2026-12-02 令）
            return;
        }
        long? bufferedMs = BufferedMsNow();
        if (bufferedMs is null) return; // 判稳窗冻结：读数不可靠，不推进不清零
        // 水位回报（老板 2026-12-02 令）：播放期水位进资源闸，中线（持续水位目标一半）以上放行后台
        gate?.SetPlaybackActive(true);
        gate?.SetPlaybackWaterMs(bufferedMs.Value, AdvancedTuning.OngoingWatermarkMs);
        if (bufferedMs.Value > WaterStableLineMs)
        {
            _stableSinceMs ??= System.Environment.TickCount64;
            if (System.Environment.TickCount64 - _stableSinceMs.Value >= WaterStableWindowMs)
                BackgroundLane.SetWaterStable(true); // 满窗判稳：放行
        }
        else
        {
            _stableSinceMs = null;
            BackgroundLane.SetWaterStable(false); // 未稳：后台全停（抽屉档另行单开）
        }
    }

    /// <summary>水位独立泵（vc85 水位跟手令，老板拍板「每秒都能看到最新变化」）：
    /// 从 3 秒自救泵摘出跟刷水位；只在抽屉开着时干活，收抽屉空转一拍即歇。
    /// vc86：同一拍驱动水位稳闸（放行口径），UI 与车道读同一把尺。
    /// 停泵跟自救泵同一旗（OnDestroy 后不泄漏）。
    /// 老板令 12-02 21:57「读数跟 250ms 泵同步更新」：拍频 1 秒→250ms，读数（页头/节目单条）
    /// 每拍跟刷与手机同口径；稳闸账保留 1 秒拍（稳闸窗=15 秒，拍频不变口径不变）。</summary>
    private void EnsureWaterPump()
    {
        if (_waterPumpRunning) return;
        _waterPumpRunning = true;
        PumpWater();
        void PumpWater()
        {
            _main.PostDelayed(() =>
            {
                if (_watchdogStopped) return; // OnDestroy 后停泵：不泄漏 Activity
                _waterPumpBeats++;
                if (_listOpen)
                {
                    UpdateWaterLevel(); // 读数每拍跟刷（250ms，对齐手机）
                    (_list.Adapter as ChannelListAdapter)?.RefreshHighlightIfNeeded(); // 在播源高亮实时跟刷（老板 2026-12-04 令：列表开着必须实时反选并保持）
                }
                else UpdateEpgClock(); // EPG 播放页联动令：抽屉关着时节目单条画面时刻随拍跟刷（抽屉开着节目单条已收起，无需刷）
                if (_waterPumpBeats % 4 == 0) // 1 秒拍：稳闸账（非读数，拍频不变）
                    UpdateWaterStable(); // vc86：每拍驱动放行闸（在 UI 刷数之前，车道先知稳不稳）
                PumpWater();
            }, 250);
        }
    }

    private long _waterPumpBeats; // 老板令 12-02 21:57：拍计数（%4=1 秒稳闸拍）

    // —— 画质档位（接线4，老板 2026-12-02 令「按源设置」） ——————————————————

    /// <summary>按源记账存取（懒建）：同一份偏好落盘，键=源 URL 摘要，不落明文长 URL。</summary>
    private BitrateCapStore BitrateCaps => _bitrateCaps ??= new BitrateCapStore(
        key => _prefs.GetString(key, null),
        (key, val) => _prefs.Edit()?.PutString(key, val)?.Apply());

    /// <summary>内核套码率上限：当前会话内核在播才套（热备攒流不掺）。</summary>
    private void ApplyKernelBitrateCap(long? capBps)
    {
        if (_manager.Current is not { } cur) return;
        if (cur.Kernel is not TaoLive.Kernel.Android.ExoPlayerKernel player) return;
        player.ApplyMaxVideoBitrate(capBps);
        // 日志瘦身令 2026-12-06：套上限属正常操作流水，不落账
    }

    private string? _rampKey; // 已起爬源键（老板 2026-12-02 令「逐片爬升」）：同源换档不重爬，换源才归零重爬

    /// <summary>源实有码率台阶（画质九级台阶批）：内核轨道探账直读，空=未探得（单码率源/未就绪）。</summary>
    private long[]? SourceSteps()
        => _manager.Current?.Kernel is TaoLive.Kernel.Android.ExoPlayerKernel k ? k.SourceVideoBitrates : null;

    /// <summary>换源查账套上限（内核装载按当前源查账）：手动档与智能档同走逐片爬升（老板 2026-12-02 令
    /// 「手动/智能都算，第 1 片最低档」）——手动档封顶设定档、坏兆头只冻结爬升；智能档封顶顶档、兆头降档。
    /// 智能账按源留存——回台续账（冷静期不白降），档位归零重爬。
    /// 画质九级台阶批：封顶索引走锚点映射（AnchorStepIndexOf），源台阶探得即传（自适应锚点就近落）。</summary>
    private void ApplyBitrateCapForSource(string sourceUrl)
    {
        if (sourceUrl.Length == 0) { _smartBitrate = null; _rampKey = null; return; }
        var manual = BitrateCaps.GetCap(sourceUrl);
        int ceilingIdx = manual is { } cap
            ? BitrateCapLadder.AnchorStepIndexOf(cap)
            : BitrateCapLadder.Steps.Length - 1;
        if (!_smartBitrates.TryGetValue(sourceUrl, out var smart))
        {
            smart = new SmartBitrate(0, System.Environment.TickCount64); // 起步最低档（老板令「第一次最低」）
            _smartBitrates[sourceUrl] = smart;
            _rampKey = null; // 新账必起爬
        }
        _smartBitrate = smart;
        if (sourceUrl != _rampKey)
        {
            smart.ResetForSourceLoad(ceilingIdx, holdOnly: manual is not null, SourceSteps());
            _rampKey = sourceUrl;
            ApplyKernelBitrateCap(smart.CurrentCap);
            return;
        }
        smart.Retarget(ceilingIdx, holdOnly: manual is not null); // 同源换档：下调立即生效，上调保持当前继续爬
        ApplyKernelBitrateCap(smart.CurrentCap);
    }

    /// <summary>画质泵（守卫泵 3 秒一拍内调）：换源对账 + 智能档信号喂账。
    /// 事前兆头=水位快跌/间歇断水与抖动疑点（帧脉记账沿）；事后兜底=内核报错（WireVideoFault 沿）；
    /// 逐片爬升主沿=取片脉冲过智能闸（WireSegmentPulse），本泵 TickStable 只作脉冲缺失兜底（5 分钟一档）。</summary>
    private void PumpBitrateCap()
    {
        var cur = _manager.Current;
        var url = cur?.CurrentEndpoint?.Url ?? "";
        if (url != _bitrateCapKey)
        {
            _bitrateCapKey = url;
            ApplyBitrateCapForSource(url);
        }
        if (_smartBitrate is null || cur is null || cur.State != PlaybackState.Playing) return;
        long now = System.Environment.TickCount64;
        var water = FaithfulAheadMs();
        PumpWaterSlope(cur, water, now); // 将死先知：斜率预警先于兆头落账，见底前先把备线焐热
        if (_smartBitrate.OnWaterSample(water ?? long.MaxValue, now))
        {
            ApplyKernelBitrateCap(_smartBitrate.CurrentCap);
            return;
        }
        if (water is { } w && w >= 4_000 && _smartBitrate.TickStable(now))
            ApplyKernelBitrateCap(_smartBitrate.CurrentCap);
    }

    /// <summary>将死先知·水位斜率预警（老板 2026-12-06 令「没断就先动」）：守卫泵 3 秒一拍喂水位，
    /// 观测窗 12 拍≈36 秒；窗内首尾斜率持续走负且按当前斜率 90 秒内见底、水位尚未进弱线（&gt;8 秒，
    /// 不与起播攒流期 WeakFill 抢戏）——先把下一条备线票焐热（走既有 WeakFill 同路：焐票+灌水，
    /// 不切线不动画面）。斜率回正或水位回升即收账；一集只发一班车（2 分钟冷却防连发）。</summary>
    private void PumpWaterSlope(SessionView cur, long? water, long now)
    {
        if (water is not { } w)
        {
            _slopeWaterCount = 0; // 读数不可靠：清观测窗，不判斜率
            _slopeEpisodeOpen = false;
            return;
        }
        _slopeWater[_slopeHead] = w;
        _slopeHead = (_slopeHead + 1) % _slopeWater.Length;
        _slopeWaterCount = Math.Min(_slopeWaterCount + 1, _slopeWater.Length);
        if (_slopeWaterCount < _slopeWater.Length) return; // 窗未满：斜率不可信，先攒观测

        long oldest = _slopeWater[_slopeHead]; // 环形头=最老一拍
        long spanMs = (_slopeWater.Length - 1) * 3_000;
        long slope = (w - oldest) * 1000 / Math.Max(1, spanMs); // ms 水位 / s
        bool falling = slope < 0;
        long timeToEmptySec = falling ? w / -slope : long.MaxValue;
        // 布防区间：还在掉（斜率负）+ 水位仍高于弱线（还高但在掉的段，弱线以下归 WeakFill/守卫管）+
        // 按当前斜率 90 秒内见底（太远不动，太近救不及）。区间外一律收账。
        if (!falling || w <= WaterSlopeArmMs || timeToEmptySec > WaterSlopeHorizonSec)
        {
            _slopeEpisodeOpen = false; // 斜率回正/水位已进弱线/尚远：收账，下次告急重新发车
            return;
        }
        if (_slopeEpisodeOpen) return;      // 本集已发过车：等收账
        if (now - _slopePrewarmAtMs < 120_000) return; // 冷却：防斜率锯齿连发
        _slopeEpisodeOpen = true;
        _slopePrewarmAtMs = now;
        var ep = cur.CurrentEndpoint;
        if (ep is { } endpoint) OnSessionWeakFill(cur, endpoint); // 同路焐票+灌水（不切线不动画面）
    }

    /// <summary>斜率预警布防线：水位低于此值已属弱线口径（WeakFill 管），斜率预警只管「还高但在掉」的段。</summary>
    private const long WaterSlopeArmMs = 8_000;
    /// <summary>斜率预警前瞻：按当前斜率 90 秒内见底才发车（太远不动，太近救不及）。</summary>
    private const long WaterSlopeHorizonSec = 90;

    /// <summary>双通道竞速泵（守卫泵 3 秒一拍内调，老板 2026-12-03 拍板）：WiFi 辅路按水位档出手/退下
    /// （滞回口径对齐手机蜂窝辅助定稿条 3）；网线与 WiFi 只在线一条时辅助路惰性旁路，单通道不白拉。</summary>
    private void PumpWifiAssist()
    {
        if (_wifiAssist is null) return;
        var cur = _manager.Current;
        _wifiAssist.OnWaterSample(FaithfulAheadMs(), cur?.State == PlaybackState.Playing);
    }

    private WifiAssist? _wifiAssist; // WiFi 辅路（双通道竞速；OnCreate 建，进程级一份）

    private void EnsureWatchdog()
    {
        if (_watchdogRunning) return;
        _watchdogRunning = true;
        _watchdogStopped = false;
        Pump();
        PumpWeakGuard(); // 静默重连极致化（老板 12-03 拍板 D）：弱灌检测拍 3 秒并到 1 秒，介入提前
        void Pump()
        {
            _main.PostDelayed(() =>
            {
                if (_watchdogStopped) return; // OnDestroy 后停泵（闪退镜黄⑦）：不泄漏 Activity
                // 抽屉开着画面也在播：自救泵跟会话走，不跟面板键位走（vc53 画面常驻口径）
                PumpAudioOnlyGuard(); // #75 音画同出兜底：播放中 5 秒零视频帧即介入（内核 READY 态看门狗覆盖不到）
                PumpSurfaceGuard(); // 挂面守卫（12-11 老板令拍板，手机 2026-12-09 反馈批同口径）：起播满窗未见出画即补挂输出面
                PumpBitrateCap(); // 画质档位（接线4）：换源对账+智能档信号喂账（3 秒拍同口径）
                PumpWifiAssist(); // 双通道竞速（老板 2026-12-03 拍板）：WiFi 辅路按水位档出手/退下
                Pump();
            }, 3000);
        }
        void PumpWeakGuard()
        {
            _main.PostDelayed(() =>
            {
                if (_watchdogStopped) return;
                if (_manager.Current is not null) _manager.Tick(); // 弱灌检测+热备预热+变速追帧泵（1 秒拍）
                PumpWeakGuard();
            }, 1000);
        }
    }

    // —— 遥控器键位（vc53 交互口径 + 2.0 频道号直达：菜单呼/收抽屉、上下换台、左右切页签、确认收藏） ——

    public override bool OnKeyDown([GeneratedEnum] Keycode keyCode, KeyEvent? e)
    {
        // TCL 设置键厂商码（真机实测 4077）：单击呼出软件设置面板（老板令 2026-11-15 #18：长按直达系统设置已删）。
        // 单击在 KeyUp 分流，这里只消费按键。
        if ((int)keyCode == 4077)
        {
            return true;
        }

        // 退出确认弹窗开着时按键全接管：左右键在「取消/退出」间显式切换
        //（焦点切换不依赖系统焦点搜索，真机实测不可靠）；确认键=按当前焦点执行；返回键=取消继续播放（vc53 v1.0.9 口径）
        if (_exitDialog != null)
        {
            switch (keyCode)
            {
                case Keycode.Back:
                    _exitDialog?.Dismiss(); // vc53 v1.0.9 口径：返回键=取消弹窗，继续播放
                    _exitDialog = null;
                    return true;
                case Keycode.DpadLeft:
                    _exitNo?.RequestFocus();
                    return true;
                case Keycode.DpadRight:
                    _exitYes?.RequestFocus();
                    return true;
                case Keycode.DpadCenter or Keycode.Enter:
                    if (_exitDialog.Window?.CurrentFocus is TextView focused) focused.PerformClick();
                    else _exitNo?.PerformClick(); // 焦点异常兜底：落「取消」绝不误退
                    return true;
                default:
                    return true; // 其余按键弹窗期间不穿透，防止误触列表/换台
            }
        }

        // 进阶调优面板：返回/菜单=关闭；确认=点当前位；
        // 方向键显式接管（#61 同口径：系统焦点搜索在自实现布局上不可靠，且焦点顺带滚动不可控）——
        // 左右=行内 −/+ 切换，上下=跨一行，焦点落位即滚入可视区（内容超一屏也能逐行走到底）。
        // 其余键不穿透，防误触底层键位。
        if (_advOverlay != null)
        {
            switch (keyCode)
            {
                case Keycode.Back or Keycode.Menu:
                    CloseAdvancedPanel();
                    return true;
                case Keycode.DpadCenter or Keycode.Enter:
                    (CurrentFocus as View)?.PerformClick();
                    return true;
                case Keycode.DpadLeft or Keycode.DpadRight:
                    AdvFocusMove(keyCode == Keycode.DpadLeft ? -1 : 1, 0);
                    return true;
                case Keycode.DpadUp or Keycode.DpadDown:
                    AdvFocusMove(0, keyCode == Keycode.DpadUp ? -1 : 1);
                    return true;
                default:
                    return true; // 其余不穿透
            }
        }

        // 诊断页（三页签合并）：返回/菜单=关闭；左右=页签行内切页签（焦点在页签上）或两钮移焦点；
        // 上下=页签行与按钮行之间移焦点（其余滚动正文）；确认=点当前位；其余吞掉防误触
        if (_diagPageOverlay != null)
        {
            switch (keyCode)
            {
                case Keycode.Back or Keycode.Menu:
                    CloseDiagPage();
                    return true;
                case Keycode.DpadUp or Keycode.DpadDown:
                {
                    var focus = CurrentFocus;
                    bool onTabs = focus == _diagTab0 || focus == _diagTab1 || focus == _diagTab2;
                    if (keyCode == Keycode.DpadDown && onTabs) { (_diagPageBtnB ?? _diagPageBtnA)?.RequestFocus(); return true; } // 焦点下移进按钮行（单钮页签回退 BtnA）
                    if (keyCode == Keycode.DpadUp && !onTabs) { _diagTab0?.RequestFocus(); return true; } // 按上键回页签行
                    if (_diagPageScroll != null)
                    {
                        int dir = keyCode == Keycode.DpadUp ? -1 : 1;
                        if (e is { RepeatCount: 0 })
                            _diagPageScroll.SmoothScrollBy(0, dir * (int)(_diagPageScroll.Height * 0.8f));
                        else
                            _diagPageScroll.ScrollBy(0, dir * Dp(56));
                    }
                    return true;
                }
                case Keycode.DpadLeft or Keycode.DpadRight:
                {
                    var focus = CurrentFocus;
                    bool onTabs = focus == _diagTab0 || focus == _diagTab1 || focus == _diagTab2;
                    if (onTabs) { DiagTabMove(keyCode == Keycode.DpadRight ? 1 : -1); return true; } // 页签行内即时切换
                    if (_diagPageBtnA != null && _diagPageBtnB != null)
                        (focus == _diagPageBtnA ? _diagPageBtnB : _diagPageBtnA).RequestFocus();
                    return true;
                }
                case Keycode.DpadCenter or Keycode.Enter:
                {
                    // 页签上按 OK=焦点下移进按钮行（v20 操作逻辑账：页签已随左右键即时切换，OK 不重按页签）
                    var focusOk = CurrentFocus;
                    if (focusOk == _diagTab0 || focusOk == _diagTab1 || focusOk == _diagTab2)
                    { (_diagPageBtnB ?? _diagPageBtnA)?.RequestFocus(); return true; }
                    focusOk?.PerformClick();
                    return true;
                }
                default:
                    return true; // 不穿透，防误触底层键位
            }
        }

        // 关于面板（v47 开源合规）：键位同自诊断——上下滚许可文本、确认点「关闭」、其余吞掉；单钮无左右移焦
        if (_licenseOverlay != null)
        {
            switch (keyCode)
            {
                case Keycode.Back or Keycode.Menu:
                    CloseLicensePanel();
                    return true;
                case Keycode.DpadUp or Keycode.DpadDown when _licenseScroll != null:
                {
                    int dir = keyCode == Keycode.DpadUp ? -1 : 1;
                    if (e is { RepeatCount: 0 })
                        _licenseScroll.SmoothScrollBy(0, dir * (int)(_licenseScroll.Height * 0.8f));
                    else
                        _licenseScroll.ScrollBy(0, dir * Dp(56));
                    return true;
                }
                case Keycode.DpadCenter or Keycode.Enter:
                    (CurrentFocus as View)?.PerformClick();
                    return true;
                default:
                    return true; // 不穿透，防误触底层键位
            }
        }

        // 设置面板开着：返回/菜单收起（展开态先收选项再收面板，v20 操作逻辑账）；
        // #61 真机实锤——系统焦点搜索在自实现布局上失灵，方向键改显式焦点导航（SettingsFocusMove），
        // 确认键显式点当前格；不再依赖系统焦点导航
        if (_settingsPanelOpen)
        {
            switch (keyCode)
            {
                case Keycode.Back or Keycode.Menu:
                    if (!HandleSettingsBack()) CloseSettingsPanel();
                    return true;
                case Keycode.DpadLeft:
                    SettingsFocusMove(-1, 0);
                    return true;
                case Keycode.DpadRight:
                    SettingsFocusMove(1, 0);
                    return true;
                case Keycode.DpadUp:
                    SettingsFocusMove(0, -1);
                    return true;
                case Keycode.DpadDown:
                    SettingsFocusMove(0, 1);
                    return true;
                case Keycode.DpadCenter or Keycode.Enter:
                    (CurrentFocus as View)?.PerformClick();
                    return true;
                default:
                    return true; // 其余键不穿透，防误触底层键位
            }
        }

        // 收藏排序模式（v1.0.8 第14项）：独立状态机接管键位，退出恢复默认键位
        if (_sortMode)
        {
            HandleSortKey(keyCode);
            return true;
        }

        // 频道抽屉开着（vc53 抽屉键位；画面在面板下继续）：返回=退出确认、菜单=收抽屉、左右切页签、
        // 上下交列表焦点导航、数字键直达（2.0 保留）
        if (_listOpen)
        {
            switch (keyCode)
            {
                case Keycode.Back or Keycode.Escape or Keycode.Menu:
                    ExitOrCollapseList(); // vc53 口径：菜单/返回=先收抽屉回画面，收完再按返回才弹退出确认
                    return true;
                case Keycode.DpadLeft or Keycode.DpadRight:
                    // 格光标分流（老板 2026-12-04 令「电视端独立选源」）：焦点在源行=左右挪格光标（框只画当前格），
                    // 焦点在台行/分组行=照旧切页签（vc53 抽屉口径）
                    var focusedRow = (_list.Adapter as ChannelListAdapter)?.RowAt(_list.SelectedItemPosition);
                    if (focusedRow is { SourceEp: { } })
                    {
                        (_list.Adapter as ChannelListAdapter)?.MoveSourceCursor(keyCode == Keycode.DpadRight ? 1 : -1);
                        return true;
                    }
                    SelectTab(ListTabs.NextTab(_tab, keyCode == Keycode.DpadRight)); // 左右键切标签（vc53 抽屉口径）
                    return true;
                case >= Keycode.Num0 and <= Keycode.Num9:
                    FeedDigit((int)keyCode - (int)Keycode.Num0); // 频道号直达（2.0 保留：抽屉内也可直按）
                    return true;
            }
            return base.OnKeyDown(keyCode, e); // 上下键/确认交 ListView 原生焦点导航与点击
        }

        // 播放页（抽屉收起）
        switch (keyCode)
        {
            case Keycode.DpadUp:
                DebouncedSwitch(Neighbor(-1));
                return true;
            case Keycode.DpadDown:
                DebouncedSwitch(Neighbor(+1));
                return true;
            case Keycode.DpadCenter or Keycode.Enter:
                // 备源耗尽（Failed）时 OK=原地重试，接退避账（收口批③）：指数退避管重试节奏
                if (_manager.Current?.State == PlaybackState.Failed)
                {
                    // 方案⑨胶囊静默化：退避窗内不再弹节奏提示，静默等退避到期
                    if (_manager.TryManualRetry(_manager.Current.CurrentChannel?.Id ?? string.Empty, out _))
                        PlayAt(_currentIndex);
                }
                else
                {
                    ToggleFavoriteOnCurrent(); // vc53：确认键收藏当前台
                }
                return true;
            case Keycode.DpadLeft:
                ListNav(+1); // vc53 口径：列表没开就呼出到对应位置，开了就翻页
                return true;
            case Keycode.DpadRight:
                ListNav(-1);
                return true;
            case Keycode.Menu or Keycode.Settings or Keycode.Info:
                ShowList(); // 菜单键呼抽屉（vc53：呼出同步无延迟）
                return true;
            case Keycode.Back or Keycode.Escape:
                ExitOrCollapseList(); // vc53 口径：播放页返回=退出确认弹窗（返回管退出、菜单管呼列表）
                return true;
            case >= Keycode.Num0 and <= Keycode.Num9:
                FeedDigit((int)keyCode - (int)Keycode.Num0); // 频道号直达（W5 保留）
                return true;
        }
        return base.OnKeyDown(keyCode, e);
    }

    public override bool OnKeyUp([GeneratedEnum] Keycode keyCode, KeyEvent? e)
    {
        // 设置键单击在 KeyUp 分流（KeyDown 只消费键值；长按直达系统设置已删，真机反馈批#18）
        if ((int)keyCode == 4077)
        {
            // 铁律：任何时刻最多一个层——设置面板开着才允许收起；列表/弹窗/其他面板开着时设置键不生效
            if (_settingsPanelOpen) ToggleSettingsPanel();
            else if (_exitDialog == null && !_listOpen && _advOverlay == null && _diagPageOverlay == null
                     && _licenseOverlay == null)
                ToggleSettingsPanel();
            return true;
        }
        return base.OnKeyUp(keyCode, e);
    }

    public override bool OnKeyLongPress([GeneratedEnum] Keycode keyCode, KeyEvent? e)
    {
        // 老板令 2026-11-15 #18：设置键长按直达系统设置已删（整键位移除，单击呼设置不受影响）
        if (keyCode is Keycode.DpadCenter or Keycode.Enter)
        {
            if (!_onPlayerPage)
            {
                // 列表内长按确认=进入收藏排序（v1.0.8 第14项 vc53 口径；非收藏台亮牌说明不硬进）
                TryEnterSortMode();
                return true;
            }
            // 播放页长按 OK = 切下一线路（W8 换线路入口，环形轮转）
            if (_manager.Current is { LineCount: > 1 } session)
            {
                var next = (session.CurrentLineIndex + 1) % session.LineCount;
                session.SwitchLine(next); // 方案⑨胶囊静默化：切线不再弹提示，画面反馈自证
                // 源名显示（老板令 12-02 19:2x「源取名」）：切线后信息条报新线源名，遥控器上看得见切到哪路
                if (session.PeekQueueEndpoint(next) is { } ep)
                    ShowToast($"{SourceLabels.Of(ep)}（第 {next + 1} 路）");
            }
            return true;
        }
        return base.OnKeyLongPress(keyCode, e);
    }

    /// <summary>退出确认弹窗（v1.0.9 用户拍板；vc22 水墨浮层样式整套搬运）：窗底透明+半透明水墨面板，
    /// 「退出」=朱砂细边框+朱砂极淡底，「取消」=纸白细边框+极淡底；焦点导航、默认焦点落「取消」、
    /// 返回键=第二次返回直接退出（vc53 v1.0.12 口径）。</summary>
    private void ConfirmExit()
    {
        if (_exitDialog != null) return; // 弹窗已开着：不重复弹
        EnforceSingleWindow(); // #64 窗口唯一令：开新先关旧（退出弹窗也是窗口）
        var box = new LinearLayout(this) { Orientation = Orientation.Vertical };
        float density = Resources!.DisplayMetrics!.Density; // #68 语义字号令：浮层间距与文字同口径重定标
        // #71 退出弹窗重定基（老板真机反馈②：同尺寸下弹窗太大）——#68 把浮层 chrome 从旧观感放大了 1.8 倍（Factor→Scale），
        // 间距/最小宽按中档实值折回旧观感（旧值÷1.8）：pad≈11dp、最小宽≈267dp；字体 Title/Item/Caption 不动
        int pad = UiScale.Px(11 * density);
        box.SetPadding(pad * 2, pad * 2, pad * 2, pad);
        box.SetBackgroundColor(InkTranslucency.PanelColor(this)); // 半透明水墨底，与抽屉面板同源同号
        box.SetMinimumWidth(UiScale.Px(267 * density)); // 居中浮层不因文案缩成窄条

        var msg = new TextView(this) { Text = "确认退出 TaoLive？", TextSize = UiScale.Title };
        msg.SetTextColor(InkTranslucency.TextPrimary(this)); // 统一 Token，暗屏自动提白
        InkTranslucency.ApplyReadabilityShadow(msg);
        box.AddView(msg);

        var note = new TextView(this) { Text = "退出后开机自启仍可用，随时回来看", TextSize = UiScale.Caption };
        note.SetTextColor(Color.ParseColor(InkTranslucency.TextSecondary));
        InkTranslucency.ApplyReadabilityShadow(note);
        box.AddView(note, new LinearLayout.LayoutParams(-2, -2) { TopMargin = UiScale.Px(4 * density) }); // #71 重定基：旧观感 8÷1.8

        var buttons = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var lp = new LinearLayout.LayoutParams(0, -2, 1f) { TopMargin = pad, LeftMargin = pad / 2, RightMargin = pad / 2 };
        // vc22 第 11 项：按钮改 TextView 自绘——ROM Material 按钮的焦点高亮/系统着色从根上去掉
        var no = new TextView(this) { Text = "取消（继续看）", Gravity = GravityFlags.Center, TextSize = UiScale.SubTitle }; // 按钮=小标题档（老板 2026-12-13 统一字阶令）
        no.SetPadding(pad / 2, UiScale.Px(8 * density), pad / 2, UiScale.Px(8 * density)); // #71 重定基：旧观感 14÷1.8
        no.Click += (_, _) => { _exitDialog?.Dismiss(); _exitDialog = null; };
        var yes = new TextView(this) { Text = "退出", Gravity = GravityFlags.Center, TextSize = UiScale.SubTitle }; // 按钮=小标题档（老板 2026-12-13 统一字阶令）
        yes.SetPadding(pad / 2, UiScale.Px(8 * density), pad / 2, UiScale.Px(8 * density)); // #71 重定基：旧观感 14÷1.8
        yes.Click += (_, _) => { _exitDialog?.Dismiss(); _exitDialog = null; Finish(); };
        // v1.0.10 修复④：左右键在「退出」与「取消（继续看）」间切换——显式指路，不靠焦点搜索碰运气
        no.Id = View.GenerateViewId();
        yes.Id = View.GenerateViewId();
        no.NextFocusRightId = yes.Id;
        yes.NextFocusLeftId = no.Id;
        _exitNo = no;
        _exitYes = yes;

        // vc22 第 11 项统一按钮样式：聚焦=效果层（退出朱砂/取消纸白）+主色字；常驻=水墨深底+次色字
        var idleBg = new ColorDrawable(Color.Argb(96, InkTranslucency.InkR, InkTranslucency.InkG, InkTranslucency.InkB));
        void StyleDialogButton(TextView b, GradientDrawable focusDrawable)
        {
            b.Focusable = true;
            b.Clickable = true;
            b.Background = idleBg;
            b.SetTextColor(Color.ParseColor(InkTranslucency.TextSecondary));
            InkTranslucency.ApplyReadabilityShadow(b);
            b.FocusChange += (_, ev) =>
            {
                if (ev.HasFocus) { b.Background = focusDrawable; b.SetTextColor(InkTranslucency.TextPrimary(this)); }
                else if (b.Background == focusDrawable) { b.Background = idleBg; b.SetTextColor(Color.ParseColor(InkTranslucency.TextSecondary)); }
            };
        }
        StyleDialogButton(no, InkTranslucency.FocusDrawable());
        StyleDialogButton(yes, InkTranslucency.AccentFocusDrawable());
        buttons.AddView(no, lp);
        buttons.AddView(yes, lp);
        box.AddView(buttons);

        // 绑定契约 SetView/SetCancelable/Create 为可空返回：改语句式构造，窗口可空即放弃弹窗（实际不发生）
        var builder = new AlertDialog.Builder(this);
        builder.SetView(box);
        builder.SetCancelable(true);
        var dialog = builder.Create();
        if (dialog is null) return;
        _exitDialog = dialog;
        UpdateEpgVisibility(); // 全屏页打开收跑马灯（原型09）
        dialog.Show();
        // vc22 第 11 项：全屏自管——窗底透明+内容铺满，露出的是播放画面，与抽屉浮在画面上观感一致
        var win = dialog.Window!;
        win.SetBackgroundDrawable(new ColorDrawable(Color.Transparent));
        win.SetLayout(-1, -1);
        win.SetFlags(WindowManagerFlags.LayoutInScreen, WindowManagerFlags.LayoutInScreen);
        no.RequestFocus(); // 默认焦点落「取消（继续看）」——防误退更稳
        dialog.SetOnCancelListener(new DialogActionPeer(() => { _exitDialog = null; _exitNo = null; _exitYes = null; UpdateEpgVisibility(); }));
        dialog.SetOnDismissListener(new DismissActionPeer(() => { _exitDialog = null; _exitNo = null; _exitYes = null; UpdateEpgVisibility(); }));
    }

    /// <summary>标准监听器适配（vc53 v1.0.9）：把 Android 弹窗回调接成普通 C# 动作，避免匿名监听类散落。</summary>
    private sealed class DialogActionPeer : Java.Lang.Object, global::Android.Content.IDialogInterfaceOnCancelListener
    {
        private readonly Action _act;
        public DialogActionPeer(Action act) { _act = act; }
        public void OnCancel(global::Android.Content.IDialogInterface? dialog) => _act();
    }

    private sealed class DismissActionPeer : Java.Lang.Object, global::Android.Content.IDialogInterfaceOnDismissListener
    {
        private readonly Action _act;
        public DismissActionPeer(Action act) { _act = act; }
        public void OnDismiss(global::Android.Content.IDialogInterface? dialog) => _act();
    }

    // —— 收藏 ——

    /// <summary>收藏当前台（vc53 确认键收藏口径）：播放页按确认即收藏/取消，信息条给结果。
    /// 收藏账与顺序账同步写（11-15 通读修）：取消收藏同撤顺序账，重收藏不因顺序账残留把台序弄丢。</summary>
    private void ToggleFavoriteOnCurrent()
    {
        var ch = _channels[_currentIndex];
        SyncFavorite(ch);
        PersistFavorites();
        ShowToast(_favorites.Contains(ch.Id)
            ? $"{IndexOfChannel(ch, _channels)}  {ch.Name}  ★ 已收藏"
            : $"{IndexOfChannel(ch, _channels)}  {ch.Name}  已取消收藏");
        if (_listOpen && _list.Adapter is ChannelListAdapter adapter) adapter.Refresh(_favorites, _tab);
    }

    /// <summary>收藏账与顺序账一次写齐（11-15 通读修）：此前只有收藏动作写顺序账，取消收藏残留旧序号，
    /// 再收藏时 Toggle 反把顺序账条目顶掉——排序入口（按顺序账认台）对该台失效。两账同源同步。</summary>
    private void SyncFavorite(Channel ch)
    {
        bool nowFav;
        if (!_favorites.Add(ch.Id))
        {
            _favorites.Remove(ch.Id);
            nowFav = false;
        }
        else nowFav = true;
        _favoritesView = new HashSet<string>(_favorites); // 变更后重发布快照（跨线程读者只读此份）
        if (_favStore.IsFavorite(ch.Id) != nowFav) _favStore.Toggle(ch.Id); // 整改：顺序账挂 Id 主键，不挂台号
    }

    private static int IndexOfChannel(Channel target, IReadOnlyList<Channel> list)
    {
        for (var i = 0; i < list.Count; i++)
            if (list[i].Id == target.Id) return i;
        return -1;
    }

    /// <summary>「正在看」对账（老板令 12-04）：切台被静默丢弃或异常吞掉时索引失步——
    /// 会话仍在播旧台，列表高亮却停在目标台。以会话实播台为准回写索引并刷列表；
    /// 正常换台时索引已等于新台，本方法零动作（不出提示不抢焦点）。</summary>
    private void ReconcileCurrentIndex()
    {
        var live = _manager?.Current?.CurrentChannel;
        if (live is null || _currentIndex < 0 || _currentIndex >= _channels.Count) return;
        if (_channels[_currentIndex].Id == live.Id) return;
        var idx = IndexOfChannel(live, _channels);
        if (idx < 0) return;
        _currentIndex = idx;
        if (_list?.Adapter is ChannelListAdapter adapter)
            _main.Post(() => adapter.Refresh(_favorites, _tab, _favStore.Ids));
    }

    private void ToggleFavoriteSelected()
    {
        var pos = _list.SelectedItemPosition;
        if (pos < 0) return;
        if (_list.Adapter is not ChannelListAdapter adapter) return;
        var channel = adapter.ChannelAt(pos);
        if (channel is null) return;
        SyncFavorite(channel); // 两账同步（11-15 通读修，同 ToggleFavoriteOnCurrent 口径）
        PersistFavorites();
        adapter.Refresh(_favorites, _tab, _favStore.Ids);
    }

    /// <summary>收藏状态与顺序一并持久化（StringSet 管「是否收藏」；order 串管顺序，vc53 口径）。</summary>
    private void PersistFavorites()
    {
        GetSharedPreferences("favorites", FileCreationMode.Private)!.Edit()!
            .PutStringSet("ids", _favorites)!
            .PutString("order", _favStore.Serialize())!
            .Apply();
    }

    // —— 收藏排序模式（vc53 v1.0.8 第14项 逐成员对照基线原文） ——

    /// <summary>入口：列表内长按确认键且焦点在收藏台上；非收藏台亮牌说明，不硬进。</summary>
    private void TryEnterSortMode()
    {
        if (_list.Adapter is not ChannelListAdapter adapter) return;
        var pos = _list.SelectedItemPosition;
        if (pos < 0 || pos >= adapter.Count) return;
        var row = adapter.ChannelAt(pos);
        if (row is null || !_favorites.Contains(row.Id)) // 排序入口认收藏账（11-15 通读修）：顺序账只管次序，收藏与否以收藏账为准
        {
            ShowToast("请在收藏组内长按确认键排序");
            return;
        }
        _sortMode = true;
        _sortChannel = row;
        _sortBackup.Clear();
        _sortBackup.AddRange(_favStore.Ids);
        ShowToast("排序中：上下移动，确认放下");
        RefreshSortList();
    }

    /// <summary>排序键位（vc53 原文口径）：上下逐位挪、左右按屏快速挪、确认放下保存、返回取消复原、信息键一键置顶。</summary>
    private void HandleSortKey(Keycode keyCode)
    {
        if (_sortChannel is null) { _sortMode = false; return; }
        string sortId = _sortChannel.Id; // 整改：排序账挂 Id 主键
        switch (keyCode)
        {
            case Keycode.DpadUp: _favStore.MoveUp(sortId); RefreshSortList(); break;
            case Keycode.DpadDown: _favStore.MoveDown(sortId); RefreshSortList(); break;
            case Keycode.DpadLeft:
            case Keycode.DpadRight:
            {
                int page = Math.Max(1, _list.LastVisiblePosition - _list.FirstVisiblePosition + 1);
                int dir = keyCode == Keycode.DpadLeft ? +page : -page; // 左=向下按屏挪，右=向上（vc53 原文）
                _favStore.MoveBy(sortId, dir);
                RefreshSortList();
                break;
            }
            case Keycode.DpadCenter or Keycode.Enter: // 放下并立即保存（持久化）
                _sortMode = false;
                PersistFavorites();
                _sortChannel = null;
                ShowToast("排序已保存");
                RefreshSortList();
                break;
            case Keycode.Back or Keycode.Menu: // 取消复原
                _sortMode = false;
                _favStore.Restore(string.Join(",", _sortBackup));
                _sortChannel = null;
                ShowToast("已取消排序");
                RefreshSortList();
                break;
            case Keycode.Info: // 一键置顶
                _favStore.MoveToTop(sortId);
                RefreshSortList();
                break;
        }
    }

    /// <summary>排序中/排序后重建列表（焦点跟随被排序的台，vc53 RefreshSortList 口径）。</summary>
    private void RefreshSortList()
    {
        if (!_listOpen) return;
        if (_list.Adapter is not ChannelListAdapter adapter) return;
        adapter.Refresh(_favorites, _tab, _favStore.Ids);
        // 焦点跟随被排序的台，不落到底层
        var pos = PositionOfChannel(_sortChannel);
        if (pos >= 0) _list.SetSelection(pos);
    }

    private int PositionOfChannel(Channel? channel)
    {
        if (channel is null || _list.Adapter is not ChannelListAdapter adapter) return -1;
        for (var i = 0; i < adapter.Count; i++)
            if (adapter.ChannelAt(i)?.Id == channel.Id) return i;
        return -1;
    }

    private int Neighbor(int delta)
    {
        // 闸四修复（P1-8 同款）：频道表为空时 %0 抛 DivideByZeroException（遥控器上下键即崩），
        // 空表返回当前位不动，交上层空态兜底。
        if (_channels.Count == 0) return _currentIndex;
        var i = (_currentIndex + delta) % _channels.Count;
        return i < 0 ? i + _channels.Count : i;
    }

    // —— 六标签切换（vc53 抽屉口径：当前标签朱砂底高亮；并源批加「海外」第六签） ——

    private void SelectTab(ListTabs.Tab tab)
    {
        if (_tab == tab) return;
        _tab = tab;
        if (_list.Adapter is ChannelListAdapter adapter) adapter.Refresh(_favorites, tab);
        StyleTabs();
    }

    /// <summary>页签行着色（vc53 StyleTabs 同款）：当前标签朱砂底浅字，其余极淡底。</summary>
    private void StyleTabs()
    {
        for (int i = 0; i < _tabViews.Count; i++)
        {
            var active = (ListTabs.Tab)i == _tab;
            _tabViews[i].SetBackgroundColor(active
                ? Color.ParseColor("#8A3B34") // vc53 StyleTabs：朱砂底
                : Color.Transparent);
            _tabViews[i].SetTextColor(Color.ParseColor(active ? "#F7F5EE" : InkTranslucency.TextSecondary));
        }
    }

    /// <summary>壳层频道表从库灌入换表（对齐手机版 vc8 口径，老板 2026-12-04 令「数据提前备好，启动只读」）：
    /// 库灌快照整体替换初始表——收藏/断点台 ID 按台名归一保持原字符串（静态 ID 锚在 DbChannelCatalog），
    /// 收藏集与断点档无需迁移；当前播放台按名重定位（不在新表回列表首位）；页头台数随新表刷新；
    /// 换表后重跑订阅并入（落盘档案新收录频道照常表尾追加）。</summary>
    private void ApplyDbChannelTable()
    {
        _main.Post(() =>
        {
            try
            {
                var fresh = DbChannelCatalog.Snapshot;
                if (fresh.Count == 0) return; // 库空不换表：旧表继续在位（不挡起播）
                var liveName = _manager.Current?.CurrentChannel?.Name;
                _channels = fresh;
                MergeSubscriptionChannels(silent: true); // 落盘档案新收录频道重并入（表尾追加，编号顺延）
                // 当前台重定位：按台名对新表（ID 锚保证同名同 ID，索引随表序重排）
                int idx = liveName is null ? -1 : _channels.ToList().FindIndex(c => c.Name == liveName);
                _currentIndex = idx >= 0 ? idx : 0;
                if (_list?.Adapter is ChannelListAdapter adapter) adapter.ReplaceChannels(_channels);
                if (_countText is not null) _countText.Text = $"  共 {_channels.Count} 路";
                ApplyListWidth(_channels);
            }
            catch { /* 换表失败不挡播放：旧表继续在位 */ }
        });
    }

    /// <summary>订阅新收录频道并入频道列表（老板 2026-11-26 令「最好还能有新收录」）：
    /// 目录外主流台（省级卫视/CCTV/CGTN，IsMainstreamNewChannel 口径，订阅库已限额）接在表尾，编号顺延不变号；
    /// 列表已建则原适配器换表重建行（ItemClick 接线不动）。返回本次并入的新频道数。</summary>
    private int MergeSubscriptionChannels(bool silent)
    {
        var extra = SubscriptionSourceStore.Shared.GetNewChannels(_channels.Select(c => c.Name));
        if (extra.Count == 0) return 0;
        var merged = new List<Channel>(_channels);
        // vc122 审查修（P3 同款）：频道表为空时 Max() 对空表抛异常——空表从 0 起编
        int number = merged.Count > 0 ? merged.Max(c => c.Number) : 0;
        foreach (var (name, entries) in extra)
        {
            number++;
            merged.Add(new Channel($"sub_{name}", name, "自有源", entries.Select(e => new SourceEndpoint(
                e.Url,
                Uri.TryCreate(e.Url, UriKind.Absolute, out var u) && u.HostNameType == UriHostNameType.IPv4
                    ? SourceKind.PureIp : SourceKind.Cdn, 1)).ToList())
            { UserAgent = entries[0].Ua, Number = number });
        }
        _channels = merged;
        if (_list?.Adapter is ChannelListAdapter adapter) adapter.ReplaceChannels(_channels);
        ApplyListWidth(_channels);
        if (!silent) ShowToast($"源订阅：新收录频道 {extra.Count} 个");
        return extra.Count;
    }

    /// <summary>列表宽度恒定（vc65 老板令 2026-11-15：列表页每次打开宽度都一样，「地方台」页签不换行）。
    /// 根因（#72 口径的副作用）：宽度按当前页签 adapter.Rows 贴内容估——打开所在页签/收藏不同，面板就漂移；
    /// 面板窄于页签行自然宽时最后签被挤换行。修法：估宽改按<b>全表</b>最长频道行（含收藏星位），恒定公式不随页签/收藏变；
    /// 页签行最小宽并入下限兜底；上限半屏、下限 300dp 钳制不变。
    /// #15 尺寸令：估宽基准随档缩放；#72 列表贴内容口径保留（行宽计入台标+边距，无重复留白）。</summary>
    private void ApplyListWidth(IReadOnlyList<Channel> channels)
    {
        float density = Resources!.DisplayMetrics!.Density;
        float scale = UiScale.Scale;
        float Estimate(string s, float sizeDp)
        {
            float px = sizeDp * density * scale; // #15 尺寸令：字号随档，估宽同步
            float w = 0;
            foreach (var c in s) w += c > 127 ? px : px * 0.55f;
            return w;
        }
        // 频道行恒定公式（vc65：逐台估宽取最大，不再读当前页签的行集——页签/收藏变化不再带动面板漂移）
        // 行宽 = 左右 padding(48×2) + 台标+边距(40+16) + 号(3字符) + 间距(32) + 星(1字符) + 间距(24) + 台名(Item) + 状态标识(Caption) + 左距(24)
        float max = 0;
        foreach (var ch in channels)
        {
            var w = 96 * scale + 56 * scale + Estimate(new string('0', 3), UiScale.Item) + 32 * scale
                    + Estimate("★", UiScale.Item) + 24 * scale + Estimate(ch.Name, UiScale.Item)
                    + Estimate("●", UiScale.Caption) + 24 * scale;
            max = Math.Max(max, w);
        }
        // 空态提示行同为恒定文案，取最长一并兜进（单行不换行口径下不被截断）
        max = Math.Max(max, 96 * scale + Estimate("收藏夹是空的，对着频道按确认可收藏", UiScale.Caption));
        // 页头水位行单行不折行（老板 2026-12-13 令：读数两位也不许折行）——
        // 行宽=左右 padding(48×2)+圆点+画质读数+实时水位+画面时刻，按最坏读数估进下限再留一成余量，
        // 读数涨到几位面板跟着宽，宁宽不截
        max = Math.Max(max, (96 * scale
                             + Estimate("● 8K·60FPS  ", UiScale.Caption)
                             + Estimate("实时水位：8888秒 · 画面时刻：00:00:00", UiScale.Caption)) * 1.1f);
        // 页签行最小宽兜底（vc65：面板窄于页签行时末签被挤换行）——
        // 老板 2026-12-04 真机照片令：估宽口径与真实渲染有偏差（间距吃掉「海外」末签），
        // 改为实测页签行：Unspecified 量一遍真实宽度（文本+每签内边距+签间距+行 padding 全在内），
        // 零估算漂移；三档设置/屏宽缩放全在真实渲染里，量出来就是当前设备当前档的实宽；
        // 以后增删页签自动跟准，不再手维护签数与间距口径。
        float tabRowWidth = 0;
        if (_tabRow is { } tabRowView)
        {
            tabRowView.Measure(
                View.MeasureSpec.MakeMeasureSpec(0, MeasureSpecMode.Unspecified),
                View.MeasureSpec.MakeMeasureSpec(0, MeasureSpecMode.Unspecified));
            tabRowWidth = tabRowView.MeasuredWidth;
            max = Math.Max(max, tabRowWidth);
        }
        // ListMetrics（vc53 v1.0.8）：下限 300dp，上限半屏
        float total = max;
        float lo = 300f * density * scale;
        float hi = Resources.DisplayMetrics.WidthPixels / 2f;
        // 页签行实测宽优先于半屏上限（老板 2026-12-04 令）：再窄的屏六签也要完整显示，宁宽不截
        if (tabRowWidth > hi)
        {
            _listPage.LayoutParameters = new FrameLayout.LayoutParams((int)tabRowWidth, FrameLayout.LayoutParams.MatchParent, GravityFlags.Left);
            return;
        }
        int width = (int)Math.Clamp(total, Math.Min(lo, hi), Math.Max(lo, hi));
        _listPage.LayoutParameters = new FrameLayout.LayoutParams(width, FrameLayout.LayoutParams.MatchParent, GravityFlags.Left);
    }

    /// <summary>健康点刷新节流（方案书收口批②：更新节流 5 秒）。只读账刷新展示，不写账。
    /// 真机反馈批#4 打点（2026-11-15）：状态沿逐条落运行日志（不节流），圆点转绿口径按日志对账。</summary>
    private void OnPrecheckHealthChanged(string epgKey, ChannelHealth state)
    {
        // 日志瘦身令 2026-12-03：账变沿打点删除——高频流水，圆点状态由探活批次日志对账
        if (_onPlayerPage) return; // 抽屉未开不见列表
        var now = System.Environment.TickCount64;
        if (now - _healthLastAtMs < 5000) return;
        _healthLastAtMs = now;
        _main.Post(() =>
        {
            if (_list.Adapter is not ChannelListAdapter adapter) return;
            adapter.Refresh(_favorites, _tab);
            ApplyListWidth(_channels); // vc65：同上恒定口径（健康账刷新不再带动宽度漂移）
        });
    }

    /// <summary>换台去抖入口（W8 SwitchDebouncer 口径）：窗口内连按取末次按键，停稳才真切。</summary>
    private void DebouncedSwitch(int index)
    {
        if (index < 0 || index >= _channels.Count) return;
        var ch = _channels[index];
        // 换台竞速：去抖窗口内即备热备（攒流到起播门槛线，停稳时热切接管不露黑）；
        // 同病修（老板 2026-12-06 令，与 Phone 同步）：同台重复触发不重复发备热备——
        // 上一拍已为该台发车，会话层幂等但白耗一次建会话配额；换代（目标台变了）才重新发车
        var prevTarget = _debouncer.HasTarget ? _debouncer.Target : null;
        if (!string.Equals(prevTarget, ch.Id, System.StringComparison.Ordinal))
            _ = _manager.PrepareStandby(ch);
        _debouncer.Tap(System.Environment.TickCount64, ch.Id);
        ShowToast(ch.Name);
        _main.PostDelayed(() =>
        {
            if (!_debouncer.HasTarget || !_debouncer.IsDue(System.Environment.TickCount64)) return;
            var key = _debouncer.Target;
            _debouncer.Clear();
            var idx = _channels.ToList().FindIndex(c => c.Id == key);
            if (idx >= 0) PlayUserAt(idx);
        }, SwitchDebouncer.WindowMs + 20);
    }

    private void FeedDigit(int d)
    {
        if (_digits.Length >= 3) return; // 位数封顶（闪退镜红① 11-15）：连按不溢出，编号三位内直达
        _digits = (_digits + d.ToString()).TrimStart('0');
        ShowToast(_digits);
        _main.RemoveCallbacks(_digitCommit!); // 先摘旧回调再换新（闪退镜黄⑨）：已 Dispose 的 runnable 不再执行，窗口内连按不提前换台
        _digitCommit?.Dispose();
        _digitCommit = new Java.Lang.Runnable(() =>
        {
            if (string.IsNullOrEmpty(_digits)) return;
            var number = int.Parse(_digits);
            _digits = "";
            // 编号=列表顺序（一期口径：编号永久直达）
            if (number >= 1 && number <= _channels.Count) PlayUserAt(number - 1);
            else ShowToast($"无此频道 {number}");
        });
        _main.PostDelayed(_digitCommit, 1200);
    }

    /// <summary>信息条（vc53 InfoBar 口径）：顶部居中，自动隐藏；文案即给即显。
    /// #66：每次亮条重取自适应水墨皮——开关灯/调亮度后底色随之变化，不必等重建界面。
    /// 胶囊并入跑马灯（老板 2026-12-13 令「不能有互相遮盖」）：跑马灯在屏=提示占行首闪现（顶条只有一条），
    /// 收起（抽屉/全屏页）=胶囊照旧兜底，提示不能没人看见。</summary>
    private void ShowToast(string text)
    {
        if (_epgBarActive && _epgPanel is { Visibility: ViewStates.Visible } && _epgMarquee is { })
        {
            _epgFlashText = text;
            _epgFlashUntilMs = System.Environment.TickCount64 + 2200;
            _epgScrollX = 0; // 提示从行首起显
            _epgMarquee.TranslationX = 0f;
            _epgMarquee.Text = text;
            _epgMarquee.SetTextColor(Color.ParseColor(InkTranslucency.CurrentGold)); // 提示金色加粗，与节目信息一眼分开
            _epgMarquee.SetTypeface(_epgMarquee.Typeface, TypefaceStyle.Bold);
            return;
        }
        _toast.Text = text;
        _toast.Background = InkTranslucency.HintBackground(this);
        _toast.Visibility = ViewStates.Visible;
        _main.RemoveCallbacks(_toastHide);
        _main.PostDelayed(_toastHide, 2200);
    }

    /// <summary>失败终态驻留空态（v77）：显示至离开失败态；样式照 vc53 水墨面板口径。
    /// 文案矩阵（方案书 v2.4 §25）单点：空态文案=常量，退级提示按等待时长叠加，不另开文案源。</summary>
    private void ShowEmptyState(string text = EmptyStateText)
    {
        _emptyState.Text = text;
        _emptyState.Visibility = ViewStates.Visible;
        // 长播无源退级提示（老板 2026-11-17 拍板，归文案项一并落）：空态满 5 分钟起如实报已等
        // 时长并建议检查网络——自愈慢轮+重探在后台自动复活，不用用户盯屏干等；离开空态即停表撤字。
        _emptyStateAtMs = System.Environment.TickCount64;
        _main.PostDelayed(_emptyHintTick, 30_000);
    }

    private void HideEmptyState()
    {
        if (_emptyState.Visibility != ViewStates.Visible) return;
        _emptyState.Visibility = ViewStates.Invisible;
        _main.RemoveCallbacks(_emptyHintTick);
    }

    // —— 列表适配器（vc53 ChannelAdapter 皮整套搬运）：
    //      真实台标（无台标=首字占位）+ 编号 + 星标 + 台名 + 健康点；当前台整行强调底；
    //      分组行/空态行 vc53 同款着色。 ——

    private sealed class Row
    {
        public string? Header;      // 分组行显示文本（频道行 null）
        public bool IsNote;         // 空态行（次色平铺，不作分组标题渲染）
        public Channel? Channel;    // 频道行归属台
        public bool DeadOnly;       // 连不上置底组内台（只能看不能切）
        public SourceEndpoint? SourceEp; // 源子行左格（老板 2026-12-03 令电视版同步改：两列网格，一行两个源从左到右流式）
        public int SourceOrdinal;   // 左格序号（1 起，显示「第几路」用）
        public SourceEndpoint? SourceEp2; // 源子行右格（可空：奇数路末行只有左格）
        public int SourceOrdinal2;  // 右格序号
        public int SourceTotal;     // 该台源总路数（路数胶囊同口径）
    }

    private sealed class ChannelListAdapter : BaseAdapter
    {
        private Context _ctx;
        private IReadOnlyList<Channel> _channels;
        private readonly Func<Channel, ChannelHealth> _markOf; // ④健康点：只读账（预检 MarkOf 三态）
        private readonly Func<string?> _currentId;
        private readonly Func<string?> _currentUrlOf; // 源子行高亮探针（展开选源批）：当前会话在播 URL，空=无会话
        private HashSet<string> _favorites;
        private ListTabs.Tab _tab;
        private List<Row> _rows = new(); // 构造器经 RebuildRows 装配（编译器不跨方法追踪，先给非空初值）
        private IReadOnlyList<string> _favOrder = Array.Empty<string>(); // 收藏顺序（vc53 排序口径；整改挂 Id 主键）
        private readonly HashSet<string> _expanded = new(); // 展开台（老板 2026-12-03 令电视版同步改）：默认全隐藏
        private readonly Action<Channel, SourceEndpoint>? _playSource; // 源格确认=选该源出画（与手机版同口径）

        public ChannelListAdapter(Context ctx, IReadOnlyList<Channel> channels, HashSet<string> favorites,
            Func<Channel, ChannelHealth> markOf, Func<string?> currentId, ListTabs.Tab tab = ListTabs.Tab.All,
            IReadOnlyList<string>? favoriteOrder = null, Func<string?>? currentUrlOf = null,
            Action<Channel, SourceEndpoint>? playSource = null)
        {
            _ctx = ctx;
            _channels = channels;
            _favorites = favorites;
            _markOf = markOf;
            _currentId = currentId;
            _currentUrlOf = currentUrlOf ?? (() => null);
            _playSource = playSource;
            _tab = tab;
            _favOrder = favoriteOrder ?? Array.Empty<string>();
            RebuildRows();
        }

        /// <summary>行装配（含展开源子行，与手机版一比一）：BuildRows 装台行后，展开台在台行下按两列网格铺源子行
        /// （一行两个源，从左到右流式；3 源=两行 2+1，4 源=两行 2+2；默认全隐藏）。</summary>
        private void RebuildRows()
        {
            _rows = BuildRows(_channels, _favorites, _tab, _markOf, _favOrder);
            // 外层从尾向头扫（插行不影响未处理行下标）；台内源子行按行主序升装配
            // （一行两个源从左到右流式——3 源=[1,2]/[3] 即 2+1，4 源=[1,2]/[3,4] 即 2+2）；
            // SourceEp=左格（低序号）、SourceEp2=右格（可空），与 Row 注释同口径
            int pos = 0;
            for (int i = _rows.Count - 1; i >= 0; i--)
            {
                var ch = _rows[i].Channel;
                if (ch is null || !_expanded.Contains(ch.Id)) continue;
                var eps = ch.Sources;
                pos = i + 1;
                for (int j = 0; j < eps.Count; j += 2)
                {
                    var r = new Row { Channel = ch, SourceEp = eps[j], SourceOrdinal = j + 1, SourceTotal = eps.Count };
                    if (j + 1 < eps.Count) { r.SourceEp2 = eps[j + 1]; r.SourceOrdinal2 = j + 2; }
                    _rows.Insert(pos++, r);
                }
            }
        }

        /// <summary>指定位置的行（源子行判别用；越界返回 null）。</summary>
        public Row? RowAt(int position) => position >= 0 && position < _rows.Count ? _rows[position] : null;

        /// <summary>台行展开/收起（与手机版同口径）：确认键切换，展开态跨刷新保留；
        /// 全局单展开：展开新的自动收起上一个，页面永远只有一个展开。</summary>
        public void ToggleExpand(string channelId)
        {
            if (!_expanded.Remove(channelId))
            {
                _expanded.Clear(); // 全局单展开：先收起已展开的台
                _expanded.Add(channelId);
            }
            RebuildRows();
            NotifyDataSetChanged();
        }

        /// <summary>该台当前是否处于展开态（已展开台再按确认=直接出画播放）。</summary>
        public bool IsExpanded(string channelId) => _expanded.Contains(channelId);

        /// <summary>当前装配的行（宽度随内容重算用）。</summary>
        public IReadOnlyList<Row> Rows => _rows;

        /// <summary>行装配（vc53 DrawerSupport.BuildRows 口径一比一）：
        /// 收藏标签=收藏顺次铺开（按 favoriteOrder，未入册的按频道表序缀后）+空态行；其余标签=收藏成组置顶，无信号分组收口（全部标签），
        /// 装配完无任何频道行补空态行（不白屏）。</summary>
        private static List<Row> BuildRows(IReadOnlyList<Channel> channels, HashSet<string> favorites,
            ListTabs.Tab tab, Func<Channel, ChannelHealth> markOf, IReadOnlyList<string> favOrder)
        {
            var rows = new List<Row>();
            // 收藏顺序铺开（vc53 排序口径）：order 在前的在前，未入 order 的收藏台按频道表序缀后
            var favOrdered = new List<Channel>();
            foreach (var cid in favOrder)
            {
                var c = channels.FirstOrDefault(x => x.Id == cid); // 整改：顺序账挂 Id 主键对号
                if (c != null && favorites.Contains(c.Id) && favOrdered.All(x => x.Id != c.Id)) favOrdered.Add(c);
            }
            foreach (var c in channels)
                if (favorites.Contains(c.Id) && favOrdered.All(x => x.Id != c.Id)) favOrdered.Add(c);

            IEnumerable<Channel> baseList = tab switch
            {
                // 老板 2026-12-12 令：真实分类四类一一对应——央视/卫视/海外各归各，地方收编城市台与自有源。
                ListTabs.Tab.Cctv => channels.Where(c => c.Category == ChannelCategory.Cctv),
                ListTabs.Tab.Overseas => channels.Where(c => c.Category == ChannelCategory.Overseas),
                ListTabs.Tab.Satellite => channels.Where(c => c.Category == ChannelCategory.Satellite),
                ListTabs.Tab.Local => channels.Where(c => c.Category is ChannelCategory.Local or ChannelCategory.UserSource),
                _ => channels,
            };
            var baseL = baseList.Where(c => !c.Unavailable).ToList();

            if (tab == ListTabs.Tab.Favorite)
            {
                foreach (var c in favOrdered) rows.Add(new Row { Channel = c });
                if (favOrdered.Count == 0)
                    rows.Add(new Row { Header = "收藏夹是空的，对着频道按确认可收藏", IsNote = true }); // v22 第 6/15 项
                return rows;
            }

            // 收藏成组置顶（按收藏顺序结果）
            if (baseL.Any(c => favorites.Contains(c.Id)))
            {
                rows.Add(new Row { Header = "★ 收藏" });
                foreach (var c in baseL.Where(c => favorites.Contains(c.Id))) rows.Add(new Row { Channel = c });
            }
            foreach (var c in baseL.Where(c => !favorites.Contains(c.Id)))
                rows.Add(new Row { Channel = c });

            // 全部标签收口：无信号分组置底
            if (tab == ListTabs.Tab.All)
            {
                var off = baseL.Where(c => markOf(c) == ChannelHealth.Dead).ToList();
                if (off.Count > 0)
                {
                    rows.Add(new Row { Header = "── 无信号分组 ──" });
                    foreach (var c in off) rows.Add(new Row { Channel = c, DeadOnly = true });
                }
            }

            // v22 第 6/15 项：装配完没有任何频道行 → 空态提示
            if (!rows.Any(r => r.Channel != null))
                rows.Add(new Row { Header = "该分类暂无频道", IsNote = true });
            return rows;
        }

        /// <summary>行对应的频道；分组头行返回空。</summary>
        public Channel? ChannelAt(int position) =>
            position >= 0 && position < _rows.Count ? _rows[position].Channel : null;

        /// <summary>频道所在行位置（呼出列表焦点落当前台行用）；不在表内返回 -1。</summary>
        public int PositionOf(string channelId)
        {
            for (var i = 0; i < _rows.Count; i++)
                if (_rows[i].Channel?.Id == channelId) return i;
            return -1;
        }

        /// <summary>收藏/标签/健康账变化后重建行（保持选中位置不跳）；favoriteOrder 传排序后的收藏顺序。</summary>
        public void Refresh(HashSet<string> favorites, ListTabs.Tab? tab = null, IReadOnlyList<string>? favoriteOrder = null)
        {
            _favorites = favorites;
            _tab = tab ?? _tab;
            if (favoriteOrder != null) _favOrder = favoriteOrder;
            RebuildRows(); // 展开选源批：经 RebuildRows 装配，展开态跨刷新保留
            NotifyDataSetChanged();
        }

        /// <summary>订阅新收录频道并入后整体换表（订阅并入批）：重建行并刷新，ItemClick 等接线保持原适配器实例不动。</summary>
        public void ReplaceChannels(IReadOnlyList<Channel> channels)
        {
            _channels = channels;
            RebuildRows(); // 展开选源批：经 RebuildRows 装配，展开态跨刷新保留
            NotifyDataSetChanged();
        }

        public override int Count => _rows.Count;
        public override Java.Lang.Object GetItem(int position) => new Java.Lang.String(position.ToString());
        public override long GetItemId(int position) => position;

        /// <summary>行视图复用件（vc73 审查清零 P2）：行视图一次建齐挂 Tag，绑定只改文案/颜色/可见性/背景——
        /// 旧实现每次 GetView 都 RemoveAllViews 并 new 全套子视图，低配 TV 快速滚动 GC 压力大、掉帧。
        /// header 行与频道行同一张布局，按行型切可见性（GONE 不占位），视觉与旧逐项一致。
        /// 派生 Java.Lang.Object：View.Tag 收 Java 对象，普通 CLR 对象挂 Tag 会炸。</summary>
        private sealed class RowHolder : Java.Lang.Object
        {
            public LinearLayout Line = null!;
            public TextView Header = null!;
            public ImageView Logo = null!;
            public TextView Placeholder = null!;
            public View Spacer = null!;
            public TextView Num = null!;
            public TextView Star = null!;
            public TextView Name = null!;
            public TextView Dot = null!;
            public TextView Pill = null!; // 路源标（老板 2026-11-27 拍板「元素肯定都要」）：每台显示源路数
            public LinearLayout SourceGrid = null!; // 源两列网格（老板令 12-02 电视版同步改）：一行两个源格
            public SourceCell SrcA = null!;  // 左格：上行源名、下行第X路
            public SourceCell SrcB = null!;  // 右格：可空（奇数路末行只有左格）
            public (Channel ch, SourceEndpoint ep)? SrcAPayload; // 源格点击载荷（BindRow 只换账，Click 一次性挂）
            public (Channel ch, SourceEndpoint ep)? SrcBPayload;
        }

        /// <summary>源格子件（2026-12-03 两行化，与手机版一比一）：Root=竖排容器，Name=上行源名，Ord=下行第X路。</summary>
        private sealed class SourceCell
        {
            public LinearLayout Root = null!;
            public TextView Name = null!;
            public TextView Ord = null!;
        }

        private void Style(TextView tv, string color, float size)
        {
            tv.SetTextColor(Color.ParseColor(color));
            tv.TextSize = size;
            tv.SetSingleLine(true); // vc65 老板令：列表行永不换行——行内文本一律单行，超宽走省略号不折行
        }

        private RowHolder BuildRowHolder()
        {
            var ctx = _ctx;
            var density = ctx.Resources!.DisplayMetrics!.Density;
            var h = new RowHolder { Line = new LinearLayout(ctx) { Orientation = Orientation.Horizontal } };
            h.Line.SetPadding(UiScale.Px(48), UiScale.Px(20), UiScale.Px(48), UiScale.Px(20)); // #15 尺寸令：行高随档

            h.Header = new TextView(ctx);
            h.Header.Ellipsize = TextUtils.TruncateAt.End; // vc65：面板钳到半屏等极端场景走省略号，不折行
            InkTranslucency.ApplyReadabilityShadow(h.Header);
            h.Line.AddView(h.Header);

            h.Logo = new ImageView(ctx);
            // #61 尺寸令补漏：台标高度与首字占位块同框（40×28 基准×档位系数），ImageView 默认 FitCenter 框内等比不变形
            h.Line.AddView(h.Logo, new LinearLayout.LayoutParams((int)(40 * density * UiScale.Scale), (int)(28 * density * UiScale.Scale))
            { RightMargin = UiScale.Px(16), Gravity = GravityFlags.CenterVertical });

            h.Placeholder = new TextView(ctx);
            Style(h.Placeholder, InkTranslucency.TextSecondary, UiScale.Item);
            h.Placeholder.Gravity = GravityFlags.Center;
            h.Placeholder.SetBackgroundColor(Color.ParseColor("#3A4750"));
            h.Line.AddView(h.Placeholder, new LinearLayout.LayoutParams((int)(40 * density * UiScale.Scale), (int)(28 * density * UiScale.Scale)) // #15 尺寸令
            { RightMargin = UiScale.Px(16), Gravity = GravityFlags.CenterVertical });

            h.Spacer = new View(ctx);
            h.Line.AddView(h.Spacer, new LinearLayout.LayoutParams(0, 1) { RightMargin = UiScale.Px(16) }); // 无信号行行首不放台标（v4 定稿状态2）

            h.Num = new TextView(ctx) { Gravity = GravityFlags.Right };
            Style(h.Num, InkTranslucency.TextSecondary, UiScale.Item);
            InkTranslucency.ApplyReadabilityShadow(h.Num);
            h.Num.SetPadding(0, 0, UiScale.Px(32), 0);
            // 2026-12-04 老板令：所有端所有页面全部排查——行内文字元素补垂直居中（LayoutParams 缺 Gravity 默认顶对齐，与手机设置页行高错位同病）；手机端同构 RowHolder 已在 vc120 修过（Phone MainActivity.cs），电视端漏同步，此处补齐
            h.Line.AddView(h.Num, new LinearLayout.LayoutParams(-2, -2) { Gravity = GravityFlags.CenterVertical });

            h.Star = new TextView(ctx);
            Style(h.Star, InkTranslucency.CurrentGold, UiScale.Item); // 收藏星同金（令牌归一）
            InkTranslucency.ApplyReadabilityShadow(h.Star);
            h.Star.SetPadding(0, 0, UiScale.Px(24), 0);
            // 2026-12-04 老板令：所有端所有页面全部排查——行内文字元素补垂直居中（LayoutParams 缺 Gravity 默认顶对齐，与手机设置页行高错位同病）；手机端同构 RowHolder 已在 vc120 修过（Phone MainActivity.cs），电视端漏同步，此处补齐
            h.Line.AddView(h.Star, new LinearLayout.LayoutParams(-2, -2) { Gravity = GravityFlags.CenterVertical });

            h.Name = new TextView(ctx);
            h.Name.Ellipsize = TextUtils.TruncateAt.End; // vc65：半屏钳制兜底，宁省略不折行
            InkTranslucency.ApplyReadabilityShadow(h.Name);
            // 2026-12-04 老板令：所有端所有页面全部排查——行内文字元素补垂直居中（LayoutParams 缺 Gravity 默认顶对齐，与手机设置页行高错位同病）；手机端同构 RowHolder 已在 vc120 修过（Phone MainActivity.cs），电视端漏同步，此处补齐
            h.Line.AddView(h.Name, new LinearLayout.LayoutParams(-2, -2) { Gravity = GravityFlags.CenterVertical });

            h.Dot = new TextView(ctx);
            h.Dot.SetPadding(UiScale.Px(24), 0, 0, 0);
            InkTranslucency.ApplyReadabilityShadow(h.Dot);
            // 2026-12-04 老板令：所有端所有页面全部排查——行内文字元素补垂直居中（LayoutParams 缺 Gravity 默认顶对齐，与手机设置页行高错位同病）；手机端同构 RowHolder 已在 vc120 修过（Phone MainActivity.cs），电视端漏同步，此处补齐
            h.Line.AddView(h.Dot, new LinearLayout.LayoutParams(-2, -2) { Gravity = GravityFlags.CenterVertical });

            // 路源标（老板 2026-11-27 拍板「元素肯定都要」；电视版同步改 2026-12-03）：圆角小胶囊显示源路数，
            // 状态点之后；半透明浅底+次色字，不抢台名主视觉（样式照手机版）
            h.Pill = new TextView(ctx) { Gravity = GravityFlags.Center };
            Style(h.Pill, InkTranslucency.TextSecondary, UiScale.Caption);
            var pillBg = new Android.Graphics.Drawables.GradientDrawable();
            pillBg.SetShape(Android.Graphics.Drawables.ShapeType.Rectangle);
            pillBg.SetCornerRadius(UiScale.Px(10));
            pillBg.SetColor(Color.ParseColor("#33D8E2EC")); // 纸色 20% 透明底
            h.Pill.Background = pillBg;
            h.Pill.SetPadding(UiScale.Px(12), UiScale.Px(2), UiScale.Px(12), UiScale.Px(2));
            h.Line.AddView(h.Pill, new LinearLayout.LayoutParams(-2, -2) { LeftMargin = UiScale.Px(12), Gravity = GravityFlags.CenterVertical });

            // 源两列网格（老板令 12-02 电视版同步改；2026-12-03 两行化=上行源名、下行第X路）。
            // 两格各占半宽，点格=选该源出画；在播源格描边高亮（同当前台描边口径）。
            h.SourceGrid = new LinearLayout(ctx) { Orientation = Orientation.Horizontal };
            h.SrcA = BuildSourceCell(ctx);
            h.SrcB = BuildSourceCell(ctx);
            h.SourceGrid.AddView(h.SrcA.Root, new LinearLayout.LayoutParams(0, -2, 1f) { RightMargin = UiScale.Px(8) });
            h.SourceGrid.AddView(h.SrcB.Root, new LinearLayout.LayoutParams(0, -2, 1f) { LeftMargin = UiScale.Px(8) });
            h.SourceGrid.Visibility = ViewStates.Gone;
            h.Line.AddView(h.SourceGrid, new LinearLayout.LayoutParams(-1, -2));
            // 源格点击一次性挂（老板令 12-02 点格=选该源出画）：BindRow 只换 SrcA/SrcBPayload 账
            h.SrcA.Root.Click += (_, _) => { if (_playSource is { } play && h.SrcAPayload is { } p) play(p.ch, p.ep); };
            h.SrcB.Root.Click += (_, _) => { if (_playSource is { } play && h.SrcBPayload is { } p) play(p.ch, p.ep); };
            return h;
        }

        /// <summary>源格视图（电视版同步改 2026-12-03，与手机版一比一）：上行源名、下行「第X路」，
        /// 点击=选该源出画。样式照原来的两行样子（源名主视觉在上、路序次色在下）。</summary>
        private SourceCell BuildSourceCell(Context ctx)
        {
            var cell = new SourceCell { Root = new LinearLayout(ctx) { Orientation = Orientation.Vertical } };
            cell.Name = new TextView(ctx);
            cell.Name.Ellipsize = TextUtils.TruncateAt.End; // 仅极端场景安全网；取名环节已限长（老板令：界面不截断不变形）
            cell.Name.SetSingleLine(true);
            InkTranslucency.ApplyReadabilityShadow(cell.Name);
            cell.Ord = new TextView(ctx);
            cell.Ord.SetSingleLine(true);
            InkTranslucency.ApplyReadabilityShadow(cell.Ord);
            cell.Root.AddView(cell.Name, new LinearLayout.LayoutParams(-2, -2));
            cell.Root.AddView(cell.Ord, new LinearLayout.LayoutParams(-2, -2));
            cell.Root.SetPadding(UiScale.Px(12), UiScale.Px(8), UiScale.Px(12), UiScale.Px(8));
            return cell;
        }

        /// <summary>源格绑定（电视版同步改 2026-12-03，与手机版一比一）：上行源名、下行「第X路」；
        /// 在播源格白字加粗+格级描边（#3D6E9E 圆角12，画在 cell.Background 不占整行）；
        /// 空格 Invisible 占位保半宽。</summary>
        private string? _lastHighlightUrl; // 在播源高亮探针上一拍（老板 2026-12-04 令：列表开着高亮实时跟在播源）

        // 格光标（老板 2026-12-04 令「电视端独立选源」）：源行一行两格，光标进源行后左右键在格间挪，
        // 框只画当前格（半宽），确认键播当前格——替代旧整行框（两格被框一起、右格选不中）
        public int SourceCursorCol { get; private set; } // 格光标列：0=左格、1=右格（跨行保持，进源行不重置）
        public int FocusedPosition { get; set; } = -1;   // 焦点行位置（ItemSelected 同步，BindRow 画格光标用）

        /// <summary>左右挪格光标（dir=-1 左 / +1 右）：右格为空不越界，挪动即重绑刷框。</summary>
        public void MoveSourceCursor(int dir)
        {
            var next = SourceCursorCol + dir;
            if (next < 0 || next > 1) return;
            SourceCursorCol = next;
            NotifyDataSetChanged();
        }

        /// <summary>在播源高亮实时跟刷（老板 2026-12-04 令「列表开着必须实时反选并保持，内部怎么切源外部实时看到」）：
        /// 探针读当前会话在播 URL，变了才整表重绑（高亮格跟新 URL 走）；没变零开销。
        /// 列表打开瞬间先刷一拍（打开即反选），此后由水位秒泵每拍驱动（250ms 拍，实时跟手）。</summary>
        public void RefreshHighlightIfNeeded()
        {
            var cur = _currentUrlOf();
            if (cur == _lastHighlightUrl) return;
            _lastHighlightUrl = cur;
            NotifyDataSetChanged();
        }

        private void BindSourceCell(SourceCell cell, SourceEndpoint? ep, int ordinal, string? curUrl, bool cursor = false)
        {
            if (ep is null)
            {
                cell.Root.Visibility = ViewStates.Invisible; // 占位保半宽（右格空时左格仍居半宽）
                cell.Root.Background = null;
                return;
            }
            cell.Root.Visibility = ViewStates.Visible;
            bool epCur = curUrl is { } u && u == ep.Url;
            // 在播源标记改文字口径（老板 2026-12-04 令）：不再描边加粗抢光标视觉——
            // 光标选中=格光标框（半宽细边框+淡底，画在当前格），在播=源名旁「正播」金字，
            // 两套视觉各管各的，光标走到在播格也不叠框
            cell.Name.Text = SourceLabels.Of(ep);
            Style(cell.Name, InkTranslucency.TextSecondary, UiScale.Caption);
            cell.Name.Typeface = Typeface.Default!; // 复用件显式回置，防上一行粗体残留
            cell.Ord.Text = epCur ? $"正播 · 第 {ordinal} 路" : $"第 {ordinal} 路";
            Style(cell.Ord, epCur ? InkTranslucency.CurrentGold : InkTranslucency.TextSecondary, UiScale.Caption); // 当前选中统一金（老板 2026-12-13 令）
            cell.Ord.Typeface = epCur ? Typeface.DefaultBold! : Typeface.Default!; // 复用件显式回置
            if (cursor)
            {
                // 格光标框（半宽）：统一选中效果层（老板 2026-12-13 令：当前选中全软件一色——纸白描边＋极淡底）
                cell.Root.Background = InkTranslucency.FocusDrawable();
            }
            else
            {
                cell.Root.Background = null;
            }
        }

        private void BindRow(RowHolder h, Row row, int position)
        {
            var ctx = _ctx;
            if (row.Header != null)
            {
                // 分组/空态行：只有标题（vc53 v22 第 15 项：空态行次色平铺，不作分组标题渲染）
                bool isNote = row.IsNote;
                Style(h.Header, isNote ? InkTranslucency.TextSecondary : "#A9CFEC", UiScale.Caption);
                h.Header.Text = row.Header;
                h.Header.Visibility = ViewStates.Visible;
                h.Logo.Visibility = ViewStates.Gone;
                h.Placeholder.Visibility = ViewStates.Gone;
                h.Spacer.Visibility = ViewStates.Gone;
                h.Num.Visibility = ViewStates.Gone;
                h.Star.Visibility = ViewStates.Gone;
                h.Name.Visibility = ViewStates.Gone;
                h.Dot.Visibility = ViewStates.Gone;
                h.Pill.Visibility = ViewStates.Gone;
                h.SourceGrid.Visibility = ViewStates.Gone; // 复用回置：分组行不残留源格
                h.Line.SetBackgroundColor(Color.Transparent);
                return;
            }

            // 源子行（老板令 12-02 电视版同步改）：隐藏全部频道元素，显示 SourceGrid；
            // 格光标口径（老板 2026-12-04 令）：行底改不透明面板色盖住整行 Selector（两格不再被整行框一起），
            // 光标框只画当前格（半宽，BindSourceCell 内画）；在播源=「正播」金字（不画框，与光标分层）
            if (row.SourceEp is { } ep)
            {
                h.Header.Visibility = ViewStates.Gone;
                h.Logo.Visibility = ViewStates.Gone;
                h.Placeholder.Visibility = ViewStates.Gone;
                h.Spacer.Visibility = ViewStates.Gone;
                h.Num.Visibility = ViewStates.Gone;
                h.Star.Visibility = ViewStates.Gone;
                h.Pill.Visibility = ViewStates.Gone;
                h.Dot.Visibility = ViewStates.Gone;
                h.Name.Visibility = ViewStates.Gone;
                h.Line.SetBackgroundColor(InkTranslucency.PanelColor(_ctx)); // 不透明底遮整行 Selector，光标只画格上
                h.SourceGrid.Visibility = ViewStates.Visible;
                var curUrl = _currentUrlOf();
                bool focusedRow = position == FocusedPosition; // 焦点行才画格光标框
                BindSourceCell(h.SrcA, ep, row.SourceOrdinal, curUrl, focusedRow && SourceCursorCol == 0);
                BindSourceCell(h.SrcB, row.SourceEp2, row.SourceOrdinal2, curUrl, focusedRow && SourceCursorCol == 1);
                h.SrcAPayload = row.Channel is { } chA ? (chA, ep) : null;
                h.SrcBPayload = row.Channel is { } chB && row.SourceEp2 is { } ep2 ? (chB, ep2) : null;
                return;
            }

            var ch = row.Channel!;
            // vc75 审查清零 P1：ViewHolder 复用回置——频道行分支此前不收分组标题，
            // header 行复用进频道行时残留上一行标题叠字（旧实现逐行重建无此病，vc73 重构引入）。
            h.Header.Visibility = ViewStates.Gone;
            h.SourceGrid.Visibility = ViewStates.Gone; // 复用回置：频道行不残留源格（防叠字/误点）
            // B 包第 12 项：行首真实台标（vc53 同源内置资源）；无内置台标→首字占位；无信号行不放台标
            var logoRes = ChannelLogoMap.ResourceName(ch.Name);
            bool logoResolved = false;
            if (!row.DeadOnly && logoRes != null)
            {
                try
                {
                    var resId = ctx.Resources!.GetIdentifier(logoRes, "drawable", ctx.PackageName);
                    if (resId != 0)
                    {
                        h.Logo.SetImageResource(resId);
                        logoResolved = true;
                    }
                }
                catch { /* 台标渲染失败不碍选台 */ }
            }
            h.Logo.Visibility = logoResolved ? ViewStates.Visible : ViewStates.Gone;
            // 占位条件与旧口径一致：logoRes 无资源名才用首字占位（resId 查不到时旧行为首不放任何元素）
            h.Placeholder.Visibility = !row.DeadOnly && logoRes == null ? ViewStates.Visible : ViewStates.Gone;
            if (h.Placeholder.Visibility == ViewStates.Visible) h.Placeholder.Text = ch.Name.Substring(0, 1);
            h.Spacer.Visibility = row.DeadOnly ? ViewStates.Visible : ViewStates.Gone;

            h.Num.Text = $"{IndexInTable(ch),3}";
            h.Num.Visibility = ViewStates.Visible;
            h.Star.Text = _favorites.Contains(ch.Id) ? "★" : " ";
            h.Star.Visibility = ViewStates.Visible;

            var isCur = _currentId() == ch.Id;
            // 路源标（老板 2026-11-27 拍板「元素肯定都要」；电视版同步改 2026-12-03）：
            // 显示该台实际可用源路数=主源+备援注册表候选（与播放备援队列 FallbackQueueSource 同口径）；0 路（异常态）不显
            var srcCount = ch.SourceEndpoints.Count + FallbackQueueSource.FromRegistry(ch).Count;
            h.Name.Text = ch.Name;
            Style(h.Name, isCur ? InkTranslucency.CurrentGold : InkTranslucency.TextSecondary, UiScale.Item); // 当前选中统一金（老板 2026-12-13 令）
            h.Name.Typeface = isCur ? Typeface.DefaultBold! : Typeface.Default!; // 复用件必须显式回置，防上一行粗体残留
            // 当前台标记改文字口径（老板 2026-12-04 令，与源行「正播」同分层）：撤整行强调底——
            // 光标框（Selector）是唯一框，「正在看」金字表意，光标走到当前台行不再叠框
            h.Line.SetBackgroundColor(Color.Transparent);
            h.Pill.Text = isCur ? $"正在看 · {srcCount}路" : $"{srcCount}路";
            h.Pill.Visibility = srcCount > 0 || isCur ? ViewStates.Visible : ViewStates.Gone;
            Style(h.Pill, isCur ? InkTranslucency.CurrentGold : InkTranslucency.TextSecondary, UiScale.Caption); // 当前选中统一金（老板 2026-12-13 令）
            h.Pill.Typeface = isCur ? Typeface.DefaultBold! : Typeface.Default!; // 复用件显式回置
            h.Name.Visibility = ViewStates.Visible;

            // 可连状态标识（v1.0.8 预检握手）：绿点可用 · 灰点检测中/未探 · 红叉连不上
            var (mark, color) = _markOf(ch) switch
            {
                ChannelHealth.Alive => ("●", "#7ED182"),
                ChannelHealth.Dead => ("✕", "#E97F7F"),
                ChannelHealth.Checking => ("●", "#B5C4D0"),
                _ => ("●", "#8894A0"),
            };
            h.Dot.Text = mark;
            Style(h.Dot, color, UiScale.Caption);
            h.Dot.Visibility = ViewStates.Visible;
        }

        public override View GetView(int position, View? convertView, ViewGroup? parent)
        {
            var row = _rows[position];
            var holder = convertView?.Tag as RowHolder;
            if (holder is null)
            {
                holder = BuildRowHolder(); // 首次建齐整行，此后只绑定
                convertView = holder.Line;
                convertView.Tag = holder;
            }
            BindRow(holder, row, position);
            return holder.Line;
        }

        /// <summary>编号=整表顺序（一期口径：编号永久直达，FeedDigit 同款语义）。</summary>
        private int IndexInTable(Channel c)
        {
            for (var i = 0; i < _channels.Count; i++)
                if (_channels[i].Id == c.Id) return i + 1;
            return 0;
        }
    }
}
