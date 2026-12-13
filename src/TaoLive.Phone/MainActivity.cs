using System;
using System.Collections.Generic;
using System.Linq;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Runtime;
using Android.Text;
using Android.Util;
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

namespace TaoLive.Phone;

/// <summary>
/// 电视端主入口（2.0 W5 接线 + vc53 界面整套搬运 2026-11-15 老板真机令）：
/// 界面视觉与交互照 vc53——全屏视频垫底、半透明水墨抽屉盖画面、亮度自适应、
/// 真实台标列表（无台标=首字占位）、五分类页签、底部节目单、顶部信息条、起播亮牌、水墨退出弹窗。
/// 底层保留 2.0 事件/会话架构（PlaybackSessionManager + ExoPlayer 内核 + TextureView 挂面），
/// 即「vc53 的皮，2.0 的骨」。操作逻辑：菜单键呼/收抽屉、上下换台、左右切页签、确认收藏、频道号直达。
/// </summary>
// 2.0 接线（2026-12-08 老板令）：本界面层整体作为直播播放页及其子页面，由壳（TaoLive2.Shell）唯一入口跳转挂入；
// MainLauncher 摘除（壳层已注册唯一启动器，双入口=桌面双图标，真机 11-15 实锤），Exported 保留供壳跳转。
[Activity(Label = "TaoTV", Exported = true,
    LaunchMode = LaunchMode.SingleTask,
    ScreenOrientation = ScreenOrientation.FullUser,
    SupportsPictureInPicture = true,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.KeyboardHidden |
        ConfigChanges.SmallestScreenSize | ConfigChanges.ScreenLayout)]
public partial class MainActivity : Activity
{
    private IServiceProvider _services = default!;
    private MainPlaybackManager _manager = default!;
    private static MainPlaybackManager? _processManager;
    private static TaoLive.Contracts.IPlayerKernel? _processKernel;
    private IReadOnlyList<Channel> _channels = DbChannelCatalog.Snapshot; // 库灌快照优先；库未就绪回落静态表（订阅新收录频道并入后整体替换，表尾追加，编号顺延不变号）

    private FrameLayout _root = default!;
    private LinearLayout _listPage = default!;
    private FrameLayout? _scrim; // 手机版整改令 2026-11-27：浮层遮罩（点外关闭）
    private ListView _list = default!;
    private FrameLayout _playerPage = default!;
    private readonly List<TextView> _tabViews = new();
    private ListTabs.Tab _tab = ListTabs.Tab.All;
    private long _healthLastAtMs;
    private readonly SwitchDebouncer _debouncer = new();
    private TextureView _videoView = default!; // 视频载体（真机反馈批#6 修）：TextureView 在视图树内可被盖，SurfaceView 独立窗口层被盖即整层不渲染
    private Surface? _textureSurface; // 自建 Surface（SurfaceTexture 就绪后创建，生命周期归壳层）
    private LinearLayout _toast = default!;      // 提示胶囊（v28 老板令：灵动岛式，胶囊包住摄像头孔、孔上无字、文字两侧）
    private TextView _toastLeft = default!;       // 胶囊左段文字（主文案）
    private TextView _toastRight = default!;      // 胶囊右段文字（副文案/图标位，默认空）
    private View _toastGap = default!;            // 胶囊中段空档（宽度=挖孔宽，孔上不画字）
    private View _toastBalL = default!;           // vc121 包孔扶正：左侧平衡占位（右段更宽时补差值，默认 0 宽）
    private View _toastBalR = default!;           // vc121 包孔扶正：右侧平衡占位（左段更宽时补差值，默认 0 宽）
    private int _cutoutHoleW;                     // 挖孔宽（px，0=无挖孔信息走兜底居中）
    private int _cutoutHoleCenterX;               // 挖孔中心 X（px）
    private int _pillGeoRetries;                  // vc133：挖孔几何未就绪时的等帧重试计数（首颗胶囊 insets 未挂上踩空）
    private int _cutoutHoleCenterY;               // 挖孔中心 Y（px）
    // vc124 老板令（真机「胶囊从来没包住孔」实锤）：空态胶囊重构成系统胶囊同款三段式——
    // 左状态行 + 中段孔位空档 + 右可点链接行，孔落在胶囊正中、内容分两侧（系统状态栏胶囊口径）
    private LinearLayout _emptyPill = default!;
    private TextView _emptyLeft = default!;       // 空态胶囊左段：状态行
    private TextView _emptyRight = default!;      // 空态胶囊右段：可点链接行（立即重试/打开列表）
    private View _emptyGap = default!;            // 空态胶囊中段空档（宽度=挖孔宽）
    private View _emptyBalL = default!;           // 空态胶囊左侧平衡占位
    private View _emptyBalR = default!;           // 空态胶囊右侧平衡占位
    private readonly TaoLive.Session.NetGuard _netGuard = new();
    private readonly Handler _main = new(Looper.MainLooper!);
    private bool _onPlayerPage;
    private bool _listOpen; // vc53 抽屉口径：抽屉开着=列表键位，画面在面板下继续
    private int _currentIndex;
    private string _digits = "";
    private Java.Lang.Runnable? _digitCommit;
    private bool _watchdogRunning;
    private bool _watchdogStopped;
    private long _lastVideoFrameAtMs;   // #75 音画同出兜底：最近一次视频帧单调时刻（0=尚未出过帧）
    private bool _surfaceAttachConfirmed; // 挂面守卫：本台输出面已确认出画（帧节拍/首帧沿置真，换台/换面清零）
    private long _surfaceGuardSinceMs = System.Environment.TickCount64; // 挂面守卫：起算时刻（换台/换面重置，满窗未见出画即补挂）
    // 纹理出画账（2026-12-09 老板令「出画了才算正播明白吗」）：TextureView 合成器新帧就绪=画面真出画的
    // 端上最终事实源——不依赖内核帧沿（引擎在班/直出任何一沿失明都不再连坐遮罩、圆点与正播标记）。
    private long _textureMarkAtMs;                 // 纹理出画沿节流拍（合成器每帧都喊，账 10Hz 足够）
    private string? _drawnObserveUrl;              // 出画观察中的会话当前源 URL（换源沿判别）
    private long _drawnObserveAtMs;                // 换源沿时刻（新源持续出画满窗才记正播，防旧源残帧冒领）
    private string? _drawnSourceUrl;               // 真出画的源 URL（正播标记唯一事实源；null=未出画不撒谎）
    private int _gateDotRecoverStreak; // 圆点翻绿恢复账（六条拍板令②）：红态下连续出帧计数，满 3 拍翻绿（帧节拍/纹理沿共账）
    // 挂面守卫取证（2026-12-09 老板令「常规版是好的，原因找到了吗」）：换台以来三个挂面点各触发几次——
    // 守卫开火时随台账落账，一次真机复现即可指认漏挂的沿（状态沿/显面沿/纹理沿），源头收口不再靠猜
    private int _attachTriesStateEdge, _attachTriesShowPlayer, _attachTriesTexture;
    private int _stallRebuildCount;     // #75：同源快速重建连续计数（有帧即清账，2 次封顶切线路）
    private int _silentReviveCount;     // 断流终态静默续命计数（老板令 2026-12-03：出画后有水断流内部代点「立即重试」；Playing/换台清账，封顶对齐「断流重试次数」旋钮）
    private static int SilentReviveCap => MainPlaybackManager.SelfHealMaxAttempts; // 与判据/提示同账：断流重试次数旋钮（默认不限制，哨兵 0=不封顶）
    private long? _zeroFrameSinceMs;    // vc160 刀②⑤：开画放行后从未出帧的首帧宽限账起点（有帧/递进/换台/过渡/挂面即清）
    private readonly FrameStopJudge _frameJudge = new(); // vc160 刀④：帧停/卡顿分判器（基线静态账跨壳存活）
    private long? _failoverAtMs; // 换源黑屏埋点账（黑屏镜黄④）：换源起点 → Playing 出画恢复时长落运行台账
    // —— 画质档位（接线4，老板 2026-12-02 令「按源设置」）：按源记账 + 智能档账本 ——
    private BitrateCapStore? _bitrateCaps;
    private string? _bitrateCapKey;                  // 当前已套上限的源键（换源即重查账，泵内对账）
    private readonly Dictionary<string, SmartBitrate> _smartBitrates = new(StringComparer.Ordinal); // 智能账按源留存（回台续账）
    private SmartBitrate? _smartBitrate;             // 当前源的智能账（手动档=null，手动优先）

    // —— 将死先知（老板 2026-12-06 令「没断就先动」）：水位斜率持续走负且按当前斜率即将见底，
    //    先把下一条备线票焐热（走既有 WeakFill 同路：焐票+灌水，不切线不动画面）——
    //    重连从「死了再救」变「无缝换轨」。斜率回正或水位回升即收账，一集只发一班车。 ——
    private readonly long[] _slopeWater = new long[12]; // 斜率观测窗：12 拍 × 3 秒 ≈ 36 秒
    private long _slopeWaterCount;                      // 已落账拍数（环形未满前顺序填）
    private long _slopeHead;                            // 环形写指针
    private long _slopePrewarmAtMs;                     // 上一班预热发车时刻（一集只发一班）
    private bool _slopeEpisodeOpen;                     // 斜率预警episode在办（水位回正收账）
    private Java.Lang.Runnable _toastHide = default!;
    // 文案矩阵单点（方案书 v2.4 §25 + vc113 原型对照令）：失败终态三件套文案——
    // 发生了什么（信号中断，正在自动重试·第 X/6 次）+ 为什么（已自动换线尝试）+ 能怎么办（等 / 立即重试 / 打开频道列表）；
    // 禁裸错误码；长播无源退级提示按等待时长叠加（SetEmptyPillText 单点装配，含可点链接）。
    private const string EmptyStateLead = "信号中断，正在自动重试";
    private Java.Lang.Runnable _emptyHintTick = default!; // 退级提示节拍（ShowEmptyState 起、HideEmptyState 撤）
    private long _emptyStateAtMs;               // 空态起点（单调钟，分钟级即可）
    private readonly CntvEpgClient _epg = new();
    private HashSet<string> _favorites = new();
    private readonly FavoriteStore _favStore = new(); // 收藏顺序（vc53 排序模式口径）
    private bool _sortMode;      // 收藏排序状态机（v1.0.8 第14项）：列表内长按确认进入，退出恢复默认键位
    private Channel? _sortChannel;
    private readonly List<string> _sortBackup = new(); // 整改：排序备份随顺序账挂 Id 主键
    // vc146 收藏拖动排序（老板 2026-11-28 令「像安卓原生拖软件图标那种感觉」）：长按浮起、跟手、
    // 压到哪行把哪行挤下去（丝滑过渡）、边缘自滚、松手落位保存
    private Channel? _dragChannel;      // 被拖的台（null=未在拖）
    private ImageView? _dragGhost;      // 浮起的行截图
    private float _dragGrabDy;          // 起手时触点相对行顶的偏移（跟手不跳）
    private GestureDetector? _sortDragDetector;
    private float _lastListTouchY;      // 最近一次按下在列表内的纵坐标（长按拿起算抓取偏移用）
    // 展开选源批（老板令 12-02 19:2x）：台行单击延迟展开的挂起账（双击窗口内被第二击取消）
    private (string chId, long atMs, Java.Lang.Runnable action)? _pendingListTap;
    private bool _dragScrolling;        // 边缘自滚循环在跑
    private int _dragScrollDx;          // 边缘自滚步长（0=停）
    private readonly Handler _edgeScrollHandler = new(Looper.MainLooper!);
    private Java.Lang.Runnable? _edgeScrollRunnable;
    private static bool _precheckEnabled = true; // vc105 老板令：以 93 为基线——预检握手+预热入口接回（vc101 拆除令被「以93为基线」覆盖），读盘持久化恢复；

    /// <summary>开机全表备货避让节拍（老板批 2026-11-16 第③条·避让）：先让预检探出默认台/收藏台首批绿点，备货再上路。</summary>
    private const int BootWarmAllGraceMs = 3 * 60 * 1000;
    private const int BootWarmLastGraceMs = 2 * 1000; // 刀四：上次台开机预热延后（先让首帧/首批绿点落，共车道让路）
    // #15 改静态：进程级 once-block 里的换台预取闭包读它，不能钉在首个壳上
    // vc8 旧预检链退役（老板令 2026-12-02：主链切 L3、Shim 预检不留双链）：健康点唯一事实源=库内源状态
    // （L3 探活调度器写入），端上健康板只做读数缓存（进程级订阅见 once-block），板不发起任何网络请求。
    private readonly ChannelHealthBoard _healthBoard = ChannelHealthBoard.Shared;
    private QualityHealthStore _qualityBook = default!; // 实测账（vc85 两本账之二）：排序合成与微卡/盲区记账同源
    private TicketResolver _resolver = default!;
    private WatchTimeLedger _watchLedger = default!;         // 观看时长账本（刀三）：进程级实例，每壳接回
    private SwitchAffinityLedger _affinityLedger = default!; // 换台亲和账本（优化5）：进程级实例，每壳接回
    private static Task _watchLedgerLoad = Task.CompletedTask; // 账本后台载入任务（五项之3）：开机链取常看 TOP1 前必等
    private long? _watchSinceMs;                             // 在看起算点（TickCount64）：Playing 起算，封账即记
    private string? _watchEpgKey;                            // 在看台 EpgKey（账本一格一台）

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
    // vc142 真拉流令：预检 HttpClient 退役——探活改走 StreamProbe（拉清单+拉一片分片，自带 8 秒预算与 UA 对齐），
    // 原「只测取票口/只取头」的假绿口径随壳退场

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
    private TextView? _waterLevelText;       // 老板令 2026-11-16：列表页头「实时水位:XX秒」——当前会话内核攒着还没播的量
    private int _epgSeq;                     // 节目单代数：换台即作废旧拉取
    // vc112 老板拍板：退出确认弹窗整删（v1.0.9 防误退口径退役）——返回=停播攒流退后台，回前台即播

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        // 取证批 v17（老板 2026-12-08 令「一次性搞好，不要有盲区」）：崩溃网安装挪到 OnCreate 最顶，
        // base.OnCreate 之后第一件事——启动早期（装配/采集/接线之前）的崩溃也要有网兜，不留无网窗口
        CrashNet.Install(); // 未捕获异常先落日志再放行（崩溃日志页可查可清）

        // 双主题（2026-12-09 老板令「播放页也要都跟着统一，不要外面是白的里面是黑的」）：
        // 与壳层同读一份主题账，先于 BuildRoot 装载——播放页建树取色即随主题（深=水墨白字/浅=瓷釉黑字）
        InkTranslucency.LoadTheme(this);

        // 持久化设置（vc53 口径）：UI 缩放档 + 后台预热开关 + 进阶调优旋钮，启动装载
        //（缩放档须在 BuildRoot 前就位，全套令牌按档位重算）
        _prefs = GetSharedPreferences("taolive_prefs", FileCreationMode.Private)!;
        // 精简版引擎装配（老板 2026-12-07 令「以最新常规版来做」）：音画质引擎接回播放链路，
        // 纯杜比/HDR 映射，零 AI 零 NPU；装配任何异常只落日志回直出，不挡启动。
        AuraWiring.Attach(this, _prefs!);
        // 设备能力表（vc6 老板令 2026-12-01「能拿的全拿，首装拿一次直接持久化」）：首启采集落盘，
        // 之后每次启动只读这一次盘灌静态类，整个生命周期用内存份，铺屏/解码/布局随处可用
        DeviceCaps.EnsureLoaded(this);
        // 尺寸跟系统（老板 2026-11-27 拍板「跟着系统显示大小做三套，不单独给设置项」）：
        // vc135 双跟随令（2026-11-28 老板拍板「全落」）：字体滑条 5 档归并三档——相对首启 fontScale
        // 比值 ≤1.05→小(1.0)、≤1.2→中(+10%)、>1.2→大(+20%)（步距「中10% 高20」）；
        // 首启 fontScale 拍板存档（ui_fontscale_ref，仿 ui_density_ref），首启所见=小档基准
        // （老板系统字体/显示大小均停最小档，新版装上所见不变）。文字 sp 渲染层自乘的 fontScale
        // 在 T()/Scale 里归一除掉，滑条只切档不重复放大；间距/图标/盒子跟同一套 TierRatio，
        // 文字与间距永远同比例。字体变更走 Activity 重建（清单无 configChanges），OnCreate 重读重算。
        // 显示大小维持现状：密度等比跟随（SystemScale=当前密度/首启密度）。
        UiScale.Factor = 17f / 36f;
        // vc117 全元素比例换算令（2026-11-28 老板拍板）：所有界面元素统一按屏幕比例换算——
        // 分辨率比例项=短边px/(390×首启密度)；系统显示大小跟随项=当前密度/首启密度。
        // 首启密度拍板存档（ui_density_ref）：首启时的系统档=「中」基准（老板「目前这个作为中」口径），
        // 此后系统改显示大小（密度变）→ 界面等比跟随；换设备/分辨率 → 比例项跟随短边。
        var dm = Resources!.DisplayMetrics!;
        float densRef = _prefs.GetFloat("ui_density_ref", 0f);
        if (densRef <= 0f)
        {
            densRef = dm.Density; // 首启拍板：当前系统档=「中」
            _prefs.Edit()!.PutFloat("ui_density_ref", densRef)!.Apply();
        }
        UiScale.DensityRef = densRef;
        UiScale.SystemScale = dm.Density / densRef;
        UiScale.ScreenScale = Math.Min(dm.WidthPixels, dm.HeightPixels) / (390f * densRef);
        UiScale.PxScale = UiScale.ScreenScale * UiScale.SystemScale; // 令17：间距/线框盒/图标与文字同一套比例
        // vc135 双跟随：首启 fontScale 拍板存档（ui_fontscale_ref），首启所见=小档基准；
        // Factor=中档基准 17/36 × 首启 fontScale，滑条切档走 TierRatio（见 UiScale.UpdateFontScale）。
        float fsRef = _prefs.GetFloat("ui_fontscale_ref", 0f);
        float fsNow = Resources!.Configuration!.FontScale;
        if (fsRef <= 0f)
        {
            fsRef = fsNow > 0f ? fsNow : 1f; // 首启拍板：当前所见=小档基准
            _prefs.Edit()!.PutFloat("ui_fontscale_ref", fsRef)!.Apply();
        }
        UiScale.FontScaleRef = fsRef;
        UiScale.Factor = 17f / 36f * fsRef;
        UiScale.UpdateFontScale(fsNow);
        // 收口批④开关合流：预热与预检共车道只留预检开关，预热（开机全量预热+换台邻台预取+开机默认台焐热）
        // 一律随 _precheckEnabled 同起同停——两个开关管同一条车道必出一个死开关（方案书收口批④原文）。
        // vc105 老板令：以 93 为基线——读盘复活恢复（默认开），vc101 硬关口径作废。
        _precheckEnabled = _prefs.GetBoolean("precheck_enabled", true);
        // 内置订阅源库（老板 2026-11-26 拍板「只做内置订阅」）：载入落盘档案；AI 版 vc27 老板 2026-12-03 令「所有开关都默认开」
        SubscriptionSourceStore.Shared.Load(FilesDir!.AbsolutePath);
        SubscriptionSourceStore.Reporter = msg => Android.Util.Log.Info("TaoLive", msg);
        // 日志瘦身令 2026-12-06：换台耗时埋点撤线（正常流水不落账，logcat 同静音）
        _subEnabled = _prefs.GetBoolean("sub_enabled", true); // AI 版 vc27（老板 2026-12-03 令「所有开关都默认开」）：默认开
        // 会话层台账出口先接再装配（2026-12-04 装载排查批）：AI 内核装载走后台线程，出口后接会丢装载失败原因——
        // 老板真机日志只有「内核未装载」没有失败原因行，就是这条竞态
        TaoLive.Session.SessionTrace.Sink = m => CrashNet.Record(m);
        // 常规版回 vc26 口径（老板 2026-12-05 令「对比VC26」）：摘引擎装配——vc26 无引擎，解码器直出
        // TextureView 真机实证正常；引擎渲染链真机对角裁切实锤，且 [Aura] 日志被老板指为 AI 残留。
        // 内核 VideoSinkFactory 不注入=挂点工厂恒空=解码器直出，与 vc26 渲染路径逐字节同口径。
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
        // 默认开令迁移（老板 2026-12-04 令「所有开关默认都开启的你要确认好」+ 真机截图令）：
        // 旧版默认关曾写档 false 的，升级后一次性纠正为开；迁移只跑一次，此后显式关闭照常尊重
        if (!_prefs.GetBoolean("migrated_switches_default_on", false))
        {
            _prefs.Edit()?.PutBoolean("multisource_boost", true)?.Apply();
            _prefs.Edit()?.PutBoolean("sub_enabled", true)?.Apply();
            _prefs.Edit()?.PutBoolean("migrated_switches_default_on", true)?.Apply();
        }
        // 多源叠加加速总闸读档（定稿条 1，老板 2026-12-03 拍板）：默认开（默认开令 2026-12-04 重申）；
        // 蜂窝辅助手机专属，无蜂窝能力（平板/电视 ROM）整条链路惰性旁路（兼容性：电视/电脑端没有蜂窝）
        SharedSegmentLibrary.MasterEnabled = _prefs.GetBoolean("multisource_boost", true);
        _cellularAssist = new CellularAssist(() => _manager.Current?.CurrentSource,
            SharedSegmentLibrary.Shared);   // 进程级共享库：主画面取水、三备进水、蜂窝进水同吃一本账
        // 双网抢水端壳钩子（老板 12-10 深夜口述令 11「蜂窝总闸＋7 秒闸」；12-11 令总闸唯一=「双网协同」开关）：
        // 三备池 net1 路接蜂窝绑定抓取器；放行=总闸开（MasterEnabled）且蜂窝在线且水位低于 7 秒闸
        // （GateWaterMs=AdvancedTuning.StartWatermarkMs），起播期无读数（null）放行抢起播。
        // 票种源 net1 无第二取票口不起路（令 7 防盗链绑 IP，池侧口径）。
        TaoLive.Session.Standby.StandbyNetworkHooks.Provider = () => new TaoLive.Session.Standby.StandbyNetworkHooks
        {
            SecondNetFetcherFactory = _ => CellularSegmentFetcher.Fetch,
            SecondNetAllowed = water => SharedSegmentLibrary.MasterEnabled && CellularAssist.HasCellular
                && CellularAssist.CellularNetworkOnline
                && (water is not { } w || w < CellularAssist.GateWaterMs),
        };

        // vc180 重建（vc161 基线）：TaoAura 换装期挂线整体剥离，启动路径纯 ExoPlayer 直出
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
        // 圆点翻绿恢复账（六条拍板令②）：已提升为实例字段 _gateDotRecoverStreak（纹理出画沿共账，2026-12-09）
        if (_processServices is null)
        {
        // 新底层组合根点火（加速令 2026-12-01）：建库+灌内置台单+装配 L0~L4 服务图，后台跑不挡起播；
        // 内核工厂给新底层 IPlayerKernel（Kernel.Android 实现）——vc8 主链切换：内核进程级单实例，
        // 端壳埋点（帧节拍/故障/尺寸/取片/圆点/平稳）随工厂一次性挂上，会话层经 L3 驱动同一内核。
        // vc3 真机修 2026-12-02（与 TV 同口径）：原 fire-and-forget 裸调，建库/灌种子/清退任何异常被
        // 静默吞——Initialized 永假、L3 永不接线、换台静默丢失。包可诊断兜底落崩溃日志（不吞异常事实）
        // 内核埋点接线收口（2026-12-09 卡死批根因修复）：接线从工厂挪到就绪任务（WireKernel，
        // L3 就绪接线处统一调用）。根因：壳层录制调度器（RecScheduler.RecoverAsync）自带一份
        // AppHost.InitAsync（裸内核工厂），壳 OnCreate 即点火、先于播放页——谁先过 Initialized
        // 闸谁赢，播放页这份带接线的工厂从此永不被调（InitAsync 幂等直返），会话拿到的是
        // 裸内核：帧节拍/首帧/故障/尺寸/取片/圆点全部无人订阅，壳层帧账失明→只出声兜底每
        // 20 秒重建、挂面守卫每 12 秒补挂=老板「出画有水仍卡死」。改内核诞生处（就绪任务解析
        // SessionManager 时）统一接线，与初始化竞速谁赢无关；工厂只管造内核。
        _ = InitAppHostSafe(
            () => new TaoLive.Kernel.Android.ExoPlayerKernel(ApplicationContext!),
            FilesDir!.AbsolutePath);

        // 内核埋点统一接线（进程级一次）：缓冲三档+帧节拍/遮罩/故障/尺寸/取片/圆点+诊断镜像。
        // 调用点在就绪任务：解析出会话管理器（内核随之诞生）后、AttachL3/Ready 放行播放前——
        // 首帧/帧节拍等沿只可能发生在播放开始后，晚订阅不丢沿。
        void WireKernel(TaoLive.Kernel.Android.ExoPlayerKernel kernel)
        {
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
            // 音轨诊断打点（老板 2026-12-03 23:3x 令「部分源出画不出音找软件自身问题」）：
            // 内核音轨盘点落日志，真机复现时按「声明/选中」归因（源无音轨/解码器不支持/软件正常）
            kernel.AudioTrackDiag += msg => Android.Util.Log.Info("TaoLiveAudio", msg);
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
            CrashNet.Record("[接线] 内核埋点接线完成（帧节拍/首帧/故障/尺寸/取片/圆点/缓冲三档）", detail: true); // 2026-12-12 日志瘦身令：一次性装配确认非事件沿，详级
        }

        // 换台遮罩真实出画撤除（真机反馈批#11 续修 2026-11-15）：内核 Ready 即撤遮罩会露旧台冻结帧
        // （TextureView 停帧保留最后渲染内容，新流首帧渲染前那几秒「一直挂着上个台画面」实锤）。
        // 改挂待撤旗：本台第一帧真渲染的帧节拍才准撤——键位对账：只有「当前会话本内核」的帧节拍
        // 有资格（L3 单会话单内核，ReferenceEquals 即对账）；渲染线程回调落主线程执行，遮罩代数防快速连切串代。
        // #15：经 Shell 路由——内核跨 Recreate 存活，帧节拍必须打到当前壳，不钉死建内核时的那个壳
        void WireVeilReveal(TaoLive.Kernel.Android.ExoPlayerKernel kernel)
        {
            // vc72 审查清零 P1：帧回调在渲染线程，VeilFrameTick 写遮罩代/出画倒计时账与主线程
            // 遮罩倒计时并发——过 _main 归主线程（L162 注释「回调落主线程」自本修起为真）。
            kernel.FrameTick += (_, _) => _main.Post(() => Shell?.VeilFrameTick(kernel));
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
                // 判死分诊拆除（老板 2026-12-10 令）：内核报错不再分内部/外部豁免零帧账，报错就照常判过期递进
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
                ApplyVideoAspect(); // 真实比例到手即重算
            });
        }

        // 逐片爬升接线（老板 2026-12-02 令「每一次爬升先过智能判断闸」）：内核每取完一片媒体块，
        // 端壳过闸尝试升一档——判据与智能档同一套（近期无快跌/断水/抖动/报错才放行），
        // 放行才套新上限（下一片生效）；封顶或冷静期未满保持当前。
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
        // 2026-12-04 六条拍板令「圆点报错翻红后，画面恢复连续出帧自动翻回绿」：帧脉冲 10Hz 节流，
        // 红态下连续 3 拍有帧（≈画面恢复连续出帧）即自动翻绿，不等下次首帧事件；守卫 ReferenceEquals 当前会话内核
        void WireGateDot(TaoLive.Kernel.Android.ExoPlayerKernel kernel)
        {
            kernel.FirstFrameRendered += (_, _) => _main.Post(() =>
            {
                if (_manager.Current is not { } c || !ReferenceEquals(c.Kernel, kernel)) return;
                _gateDot = GateDotState.Opened;
                _surfaceAttachConfirmed = true; // 挂面守卫：首帧真渲染=输出面在班实锤
                // 出画稳定窗（老板 2026-12-11 令「出画必须稳」）：首帧起 5 秒冻结爬升——升档=硬解重配置卡画面，
                // 出画后 1 秒内连升即卡。窗内画面先稳，画质晚几秒到位；降档兆头照判不受冻结影响
                _smartBitrate?.FreezeRamp(5_000, System.Environment.TickCount64);
            });
            kernel.ErrorOccurred += (_, _) => _main.Post(() =>
            {
                if (_manager.Current is not { } c || !ReferenceEquals(c.Kernel, kernel)) return;
                _gateDot = GateDotState.Faulted;
                _gateDotRecoverStreak = 0; // 翻红即清恢复账，重新数连续出帧
            });
            kernel.FrameTick += (_, _) => _main.Post(() =>
            {
                if (_manager.Current is not { } c || !ReferenceEquals(c.Kernel, kernel)) return;
                if (_gateDot == GateDotState.Faulted)
                {
                    if (++_gateDotRecoverStreak >= 3)
                    {
                        _gateDot = GateDotState.Opened; // 画面恢复连续出帧，自动翻回绿（六条拍板令）
                        _gateDotRecoverStreak = 0;
                    }
                    return;
                }
                // 帧节拍在跳=真出画实锤（与遮罩撤牌 VeilFrameTick 同一事实源），攒流灰即翻绿——
                // 2026-12-09 老板令「播放页的点没绿」实锤：首帧沿与纹理沿在个别真机全哑而帧节拍活着，
                // 画面已出、水位25秒、圆点滞灰；攒流灰不再只等首帧沿。
                // 换台残拍抑制（Run#91 S7 实锤 2026-12-10：重进台「正在连接」圆点已绿）：换台防抖窗
                // 400ms 内旧会话仍在播（SessionManager.SwitchCoreAsync 先防抖后停旧建新），内核进程级
                // 单实例 ReferenceEquals 闸拦不住旧会话残拍，把刚复位的攒流灰抢翻绿=连接中亮绿点说谎。
                // 复位后 1.5 秒内的帧节拍不认（新会话最快也要水满才出画，1.5 秒内的拍只可能来自旧台）；
                // 首帧沿/像素探针不受此闸，真出画照常翻绿。
                if (_gateDot == GateDotState.Accumulating
                    && System.Environment.TickCount64 - _gateDotResetAtMs < 1500)
                {
                    return;
                }
                _gateDot = GateDotState.Opened;
                _gateDotRecoverStreak = 0;
            });
        }

        // 画面平稳无感量化埋点（v20）：帧回调进滑窗，每 10 秒取数落 [画面平稳] 日志行；
        // P95≤250ms 且连续 3 窗超阈即写「疑似卡顿」——真机验收按此行核，不靠人工观感。
        // 内核进程级单实例（vc8 主链切换），闭包生命周期随内核，无跨会话账。
        void WireFramePulse(TaoLive.Kernel.Android.ExoPlayerKernel kernel)
        {
            var pulse = new FramePulse();
            DateTimeOffset lastReport = DateTimeOffset.UtcNow;
            DateTimeOffset? startupFirstTick = null; // 起播流畅台账：本内核首个出帧时刻
            bool startupStallSeen = false;           // 起播稳定窗内卡顿疑点
            bool startupReported = false;            // 台账只记一次
            DateTimeOffset? prevTickAt = null; // 零帧账：相邻两拍间隔（满 10 秒=中间确有 10 秒无帧）
            kernel.FrameTick += (_, atUtc) =>
            {
                // vc72 审查清零 P1：帧回调在内核渲染线程，零帧账/平稳账/起播账同时被
                // 主线程守卫泵读写——整处理器体过 _main 归主线程（与 WireVideoFault 同款），
                // List/Queue 并发读写即断；注释「渲染线程回调落主线程执行」自本修起为真。
                _main.Post(() =>
                {
                // vc66：帧账只认当前会话的内核——非当前内核的帧不替当前台续零帧账（只出声兜底不失明）；
                // 实测帧率账同口径清零（换内核/换台不留旧账，读数不串台）
                if (_manager.Current is not { } c || !ReferenceEquals(c.Kernel, kernel))
                {
                    _fpsWinStartMs = null; _fpsWinLastTotal = 0; _measuredFps = 0f;
                    return;
                }
                _lastVideoFrameAtMs = System.Environment.TickCount64; // #75 音画同出兜底：视频帧活着，账随帧走
                _surfaceAttachConfirmed = true; // 挂面守卫：帧节拍在跳=输出面在班实锤（帧回调只认当前会话内核）
                _zeroFrameSinceMs = null; // vc160 刀②⑤：帧活着，首帧宽限账清
                _stallRebuildCount = 0; // vc178：真帧到达才清重建递进账（原在守卫窗口分支清，被「介入即重置」自清死锁，递进永远「第 1 次」）
                // vc160 刀④：帧判器事件驱动记账（换台/换线清零在 SwitchToCurrent/换线钩子）
                _frameJudge.Reset(c.CurrentChannel?.Id ?? "", c.CurrentLineIndex);
                _frameJudge.RecordFrame(atUtc);
                pulse.Record(atUtc);
                // 实测帧率滑窗（老板 12-04 令「不要码率 要帧率FPS」）：2 秒窗实测出帧率。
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
                // 零帧账修正（老板 12-12 令「修」，自 TaoLive f6b7911e 同步）：原挂 10 秒报点沿查 P95 窗，
                // 窗未暖（样本不足 5 个）即报「视频停滞」——首帧刚上屏就同秒误报假警报；且真停帧时帧拍
                // 停发，本处理器根本不跑，原判据只会误报不会真报。改记相邻两拍间隔：间隔满 10 秒=中间
                // 确有 10 秒无帧，才是真停滞沿。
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
                if (pulse.StallSuspicion) c.NotifySmoothnessSuspect();
                // 日志瘦身令 2026-12-06：正常帧间隔行不落账（每 10 秒一条刷屏），只记疑似卡顿
                if (pulse.StallSuspicion)
                    CrashNet.Record($"[画面平稳] {c.CurrentChannel?.Name ?? c.CurrentChannel?.Id ?? "?"} 疑似卡顿：连续 3 窗帧间隔 P95 {ms}ms 超阈 {FramePulse.P95ThresholdMs}ms");
                });
            };
        }

        // 换台邻台预取（vc53 任务8）：取票落 ChannelWarmer 既有 5 分钟缓存（归一纪律，不建第二本账），
        // DNS 预解析失败静默（取流链路自带兜底）；全程过 BackgroundLane 单车道 Standard 档让路播放
        var prefetcher = new ChannelPrefetcher(
            async ch =>
            {
                try { return await new ChannelWarmer(resolver, ct => AcquireOutboundAsync(TaoLive.Services.OutboundScheduler.Lane.Preheat)).WarmChannelAsync(ch, throughLane: false) ? new ResolvedStream { Channel = ch } : null; } // 统一发令处：预热拉流进 Preheat 道（逐端点取号，不嵌套占槽）
                catch { return null; }
            },
            async host => { try { await System.Net.Dns.GetHostAddressesAsync(host); } catch { /* 预解析失败不挡预取 */ } });

        // #15：换台预取闭包是进程级一次性的，频道表读库灌快照（DbChannelCatalog 进程级无状态），
        // 不引用实例 _channels——否则闭包把第一个壳连整个视图树钉死到进程结束（内存泄漏）；
        // 快照在 Work 执行时现读（库灌完成后即库账，预热/预取不再吃静态旧表）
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
                    // 避让闸（老板 2026-12-02 令③）：预取过资源闸——播放期水位中线以上才可开始/继续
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
                }
            });
        // L3 就绪接线（vc8 主链切换）：组合根初始化完成后接会话事件流+装频道映射+冲账挂起换台
        _ = Task.Run(async () =>
        {
            try
            {
                while (!TaoLive.App.AppHost.Initialized) await Task.Delay(100);
                var l3 = TaoLive.App.AppHost.Services.GetRequiredService<SessionManager>();
                // 内核埋点统一接线（2026-12-09 卡死批根因修复）：内核随本解析诞生（进程级单实例），
                // 在此接线与「谁赢了 AppHost 初始化竞速」无关——壳层录制调度器自带裸工厂初始化
                // （RecScheduler.RecoverAsync），原工厂接线在那种时序下永不执行=壳层帧账失明。
                // 接线在 AttachL3/Ready 放行播放之前，首帧/帧节拍沿不会先到。
                if (l3.Kernel is TaoLive.Kernel.Android.ExoPlayerKernel wiredKernel)
                    WireKernel(wiredKernel);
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
                // 换台静默丢失、界面永远「不连接」。落崩溃日志可诊断（不吞异常事实）。
                CrashNet.Record($"[接线] L3 就绪接线失败：{ex}");
            }
        });
        // vc82 统一调度器接线：执行口子=直调（调度器只管排班先后——档位升序、同档最久未跑优先、轮次串行）；
        // 车道纪律在每路活内部逐请求自过（预检探活/预热取票/邻台预取全如此），执行口子绝不再包一层——
        // 整轮过闸=整轮占住全局并发1（播放链救助全堵死），且内部再进车道=嵌套等自己死锁。
        // 调度器进程级一个脑子，各路活 Register 登记，各登记路自带退役口（Unregister 同名覆盖）
        _scheduler = new TaoLive.Scheduler.BackgroundScheduler((tier, work, ct) => work(ct));
        _ = Task.Run(() => _scheduler!.RunAsync(CancellationToken.None)); // 进程级常驻：随进程生死
        // 埋点补充（真机反馈批 2026-11-15）：会话/管理器/取票/预热/内核各层台账出口统一接 CrashNet——
        // 层向纪律由静态委托承接（Session/Catalog/Players 不反向依赖 Tv），未接线的层打点此前只进 logcat。
        // 会话层出口已提前至引擎装配前（2026-12-04 装载排查批），此处不再重复赋值
        TaoLive.Cache.CacheTrace.Sink = m => CrashNet.Record(m); // vc164 诊断刀：缓存层台账同出口
        TaoLive.Catalog.TicketResolver.Reporter = m => CrashNet.Record(m);
        TaoLive.Catalog.ChannelWarmer.Reporter = m => CrashNet.Record(m);
        TaoLive.Players.ExoPlayerPlayer.Reporter = m => CrashNet.Record(m); // 方案A首版：诊断出口随内核换装
        // vc8 旧预检链退役（老板令 2026-12-02：主链切 L3、Shim 预检不留双链）：健康点唯一事实源=库内源状态
        // （L3 探活调度器写入：同源 ≥30 秒拉开、活源 5 分钟复探、播放优先让路），端上 ChannelHealthBoard
        // 只做读数缓存。进程级订阅一次（#15 口径：每壳重复订阅会让事件翻倍收），回调经静态壳路由当前实例：
        // 启动/探活批次完成→从库重灌板；探活网络采样→喂断网守卫（替代退役的壳层探活喂点）；板账变→节流刷新列表。
        ChannelHealthBoard.Shared.Changed += () => Shell?.OnHealthBoardChanged();
        _ = Task.Run(async () =>
        {
            try
            {
                while (!TaoLive.App.AppHost.Initialized) await Task.Delay(100);
                var hub = TaoLive.App.AppHost.Hub;
                // 壳层频道表从库灌入（vc8 数据层进主链收尾）：库账即台单，静态表只作首启兜底；
                // 灌完即换壳层表（主线程换，当前台按名重定位，收藏/断点 ID 按台名归一保持不变）
                await DbChannelCatalog.ReloadAsync(hub, CancellationToken.None).ConfigureAwait(false);
                Shell?.ApplyDbChannelTable();
                await ChannelHealthBoard.Shared.LoadFromDbAsync(hub.Channels, hub.ChannelSources, hub.Sources,
                    CancellationToken.None).ConfigureAwait(false);
                if (TaoLive.App.AppHost.Services.GetService<TaoLive.Contracts.IProbeScheduler>()
                    is TaoLive.Services.ProbeScheduler probe)
                {
                    probe.BatchCompleted += () =>
                    {
                        // 批次收尾重灌板（板内 Changed 自带壳层节流刷新）；失败下批次再灌，不挡探活
                        _ = ChannelHealthBoard.Shared.LoadFromDbAsync(hub.Channels, hub.ChannelSources, hub.Sources,
                            CancellationToken.None);
                        // 轻量档取帧识别（老板 2026-12-04 令「轻量档先做」）：批次收尾喂活源，
                        // 后台串行取帧匹配台标，确认只增挂链；未命中/失败一律不动，宁缺毋滥
                        FrameProbeService.EnqueueAliveSources();
                    };
                    probe.NetworkSample += (ok, _) => Shell?.OnProbeNetworkSample(ok);
                }
            }
            catch { /* 健康板接线失败不挡起播：读数回落 Unknown */ }
        });
        // 备源耗尽提示（一期口径：全源不可达时明确提示，不静默装死；OK 键重试）
        // 只收当前会话事件（热备攒流/换台竞速不掺内部，画面不受热备起播影响——方案书 v5 口径）
        // #15：进程级只订阅一次，回调经静态壳路由到当前实例——每个壳重复订阅会让事件翻倍收
        _manager.SessionStateChanged += (_, e) => Shell?.HandleSessionStateChanged(e);
        // 方案②接线：补缺段备源清单解析——旧磁盘缓存器退役（M3 删码），备源清单解析归缓存层
        // SegmentFetcher/TicketManager 统一实现（M1 验收口径：备源全走缓存层），壳层不再接静态委托
        } // ← #15 once-block 闭合：以下为每壳（per-OnCreate）必跑段

        // 服务图已就位（once-block 首建、跨壳复用）：本壳字段接回进程级实例
        _services = _processServices!; // once-block 已跑过：进程级必非空
        _manager = _processManager!;   // vc8 主链切换：会话管理器进程级单实例，跨壳复用

        // 绿点重建恢复（2026-12-09 老板令「播放页得出画闸绿点依然有问题」）：圆点账是每壳字段，
        // 壳重建（切主题/切字号档等 Recreate）后内核在播、首帧沿不会重发——圆点永滞攒流灰实锤。
        // 重建即对账：当前会话已出过画且在播，圆点直接翻绿（与首帧沿同一事实源，不凭空报绿）。
        if (_manager.Current is { } curRestore && curRestore.EverDrawn
            && curRestore.State == PlaybackState.Playing)
        {
            _gateDot = GateDotState.Opened; // 只翻点不动挂面账：新壳输出面另行挂接，守卫照常盯到帧节拍确认
        }

        // —— per-OnCreate 段：引用本壳回调/账本/偏好的接线，每次壳重建都要重挂（闭包持 this 的全在这） ——

        // vc8 主链切换：备源补队/回主源/官方判绿全归 L3 会话层（读库快照+质量分排序），壳层委托退役
        // 收口批③：会话 LRU 按内存分档（memoryClass≤128MB 低配档 4、高配 8；定标后只调常量）；取不到按低配保守
        var activityManager = (ActivityManager?)GetSystemService(ActivityService);
        _manager.RetainedCapacity = MainPlaybackManager.CapacityFor(activityManager?.MemoryClass ?? 0);
        _favorites = GetSharedPreferences("favorites", FileCreationMode.Private)!
            .GetStringSet("ids", new List<string>())!.ToHashSet();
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
                if (probe is not null) await probe.RunDueAsync(ct).ConfigureAwait(false);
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
                Work = async _ => { await new ChannelWarmer(resolver, ct => AcquireOutboundAsync(TaoLive.Services.OutboundScheduler.Lane.Preheat)).WarmAllAsync(DbChannelCatalog.Snapshot).ConfigureAwait(false); }, // 统一发令处：预热拉流进 Preheat 道（逐端点取号，替代旧避让闸）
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
                        // 统一发令处：预热拉流进 Preheat 道排队（逐端点取号，替代旧避让闸）
                        await new ChannelWarmer(resolver, ct => AcquireOutboundAsync(TaoLive.Services.OutboundScheduler.Lane.Preheat)).WarmChannelAsync(last).ConfigureAwait(false);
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

        // vc8 旧预检链退役（老板令 2026-12-02：主链切 L3、Shim 预检不留双链）：壳层 20 秒一轮逐台真拉流
        // 预检整体退役（真机日志实锤一秒一台齐射取票口=断流根子）——健康点唯一事实源=库内源状态，
        // L3 探活调度器统一供血（同源 ≥30 秒拉开、活源 5 分钟复探、播放优先让路），端上健康板读数缓存
        // 进程级订阅见 once-block。实测账（vc85 蓝本 v2.1 健康账两本之二）保留：微卡上账/盲区标记/实测成功，
        // 管「好不好」；与探活账（管「通不通」）在排序里合成。vc8 主链切换：实测账/仲裁器/健康线/偷拉管道/
        // 竞速探针/队列排序全归 L3 会话层自带（读库快照+质量分排序），壳层委托退役
        _qualityBook = new QualityHealthStore();

        Window!.AddFlags(WindowManagerFlags.KeepScreenOn);
        // vc113 第④单：允许绘制延伸进挖孔区（shortEdges）——提示胶囊要包住摄像头孔，不申请则孔区被系统留白、胶囊包不上
        if (OperatingSystem.IsAndroidVersionAtLeast(28))
            Window!.Attributes!.LayoutInDisplayCutoutMode = LayoutInDisplayCutoutMode.ShortEdges;
        BuildRoot();
        SetContentView(_root);
        ApplyImmersive(); // 手机版整改令 2026-11-27：沉浸式全屏（收状态栏/导航栏）
        // vc145 老板令（2026-11-28「关闭顶级和返回上一级为什么要画两次」）：预测式返回注册摘除——
        // Android 15/16 上系统预测式返回动画首滑先吃动画不派发，关层要画两次；清单已关
        // enableOnBackInvokedCallback，手势回落 OnBackPressed/KEYCODE_BACK 原路，滑一次=关层/回上级。
        // vc124 老板令（2026-11-28「进软件第一屏要么默认不开列表页」）：首屏直接进播放画面，
        // 开机链路照常自动进默认台；列表页只在用户主动呼出时出现
        // 2.0 接线令（2026-12-08 老板令「原项目有打算软件马上打开默认台的逻辑，现在可以去掉了，
        // 现在开软件只打开壳首页」）：开机自动进默认台链路停用——本界面层由壳跳转挂入，
        // 带台名（extra "channel"）按名进台（用户主动点入），无参不自动播，停在播放页空画面。
        ShowPlayer();
        MergeSubscriptionChannels(silent: true); // 启动并入落盘档案里的订阅新收录频道（_channels/_list 此刻均已就绪）

        // #15 原地换皮：会话跨壳存活（换显示尺寸 Recreate 到此）——回播放页对准当前台即可，
        // 不重进不重取流（重进=「切尺寸重连」实锤复发）
        var reqChannel = Intent?.GetStringExtra("channel");
        if (!string.IsNullOrEmpty(reqChannel))
        {
            int reqIdx = -1;
            for (int i = 0; i < _channels.Count; i++)
                if (string.Equals(_channels[i].Name, reqChannel, StringComparison.Ordinal)) { reqIdx = i; break; }
            if (reqIdx >= 0) PlayAt(reqIdx); // 壳主动点入：进指定台
        }
        else if (_manager.Current is { } live)
        {
            var liveCh = live.CurrentChannel;
            int idx = liveCh is null ? -1 : IndexOfChannel(liveCh, _channels);
            _currentIndex = idx >= 0 ? idx : 0;
            ShowPlayer(); // 只重挂界面与新 Surface，播放不断流
        }
        // 无 extra 且无会话：不自动进台（原 EnterByBootAsync 开机链路停用，2.0 接线令 2026-12-08）
    }

    /// <summary>壳重复进台（2026-12-09 老板真机「进播放页无法正常播放，内部逻辑完全错乱」实锤收口）：
    /// 本页 SingleTask——壳再点频道时实例常驻，系统走 OnNewIntent 不走 OnCreate，旧代码把进台指令
    /// 整单丢掉（停在旧台/空画面=「点台没反应」）。与 OnCreate 同一口径：带台名按名进台，无参不动。</summary>
    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        Intent = intent; // SingleTask 复用实例：换 Intent 即换当前进台凭据
        var reqChannel = intent?.GetStringExtra("channel");
        if (string.IsNullOrEmpty(reqChannel)) return;
        int reqIdx = -1;
        for (int i = 0; i < _channels.Count; i++)
            if (string.Equals(_channels[i].Name, reqChannel, StringComparison.Ordinal)) { reqIdx = i; break; }
        if (reqIdx >= 0) PlayAt(reqIdx); // 壳主动点入：进指定台（_channels 字段级快照，OnNewIntent 时已就绪）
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
        // 后台闸兜底（老板 12-03 23:2x 反馈「半切回又切后台一直出声」实锤归因）：OnResume 触发的
        // 重接/续播可能在已回后台后才完成——OnPause 那一拍状态是 Connecting 时暂停不到（只暂停
        // Playing/Buffering），重连在后台走完就开播出声。修法：状态机任何时刻进 Playing/Buffering，
        // 只要还在后台就立即冻结并记后台暂停账，回前台 OnResume 统一续播——幂等闸，不依赖 OnPause 快照。
        if (_isBackgrounded && e.Session == _manager?.Current
            && (e.State == PlaybackState.Playing || e.State == PlaybackState.Buffering))
        {
            try
            {
                e.Session.PausePlayback();
                _pausedForBackground = true;
                _pausedAtMs ??= System.Environment.TickCount64;
            }
            catch (Exception ex) { CrashNet.Record($"[生命周期] 后台闸兜底暂停失败：{ex.Message}", detail: true); }
            return; // 后台不铺 UI 账，回前台统一续播
        }
        if (e.State == PlaybackState.Playing) _backupPrefill?.Dispose(); // 包7 灌水版：当前源出画即停灌水
        // 观看时长记账（刀三）：前台会话出画=起算（首帧后真实观看口径），封账在换台/失败终态/退壳
        if (e.Session == _manager?.Current && e.State == PlaybackState.Playing && e.Session.CurrentChannel is { } playingCh)
        {
            WatchArm(playingCh);
        }
        else if (e.Session == _manager?.Current && e.State == PlaybackState.Failed)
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
        if (e.Session != _manager?.Current) return;
        // 圆点回灰续篇（Run#92 S7 实锤 2026-12-10）：站内重连/换线不回灰的绿点说谎——长重连
        // （取票退避+交换线，实测 90 秒+）期间某次尝试真出过画翻绿，流死后会话回 Loading 重连，
        // 而圆点只有 SwitchToCurrent 才回灰，「正在连接」顶着绿点说谎（08c 截图实锤：水位 0 秒、绿点）。
        // 修：当前会话任何回到连接中/换线中的状态沿（Buffering/Reconnecting），圆点一律回攒流灰并
        // 重挂 1.5 秒残拍抑制闸；真出画由首帧沿/帧节拍/像素探针重新翻绿——圆点只认「画面此刻在流」，
        // 不认「曾经出过画」。L3 状态机只在真实（重）装载落 Loading，常规播放不经过，无 flicker。
        if (_gateDot == GateDotState.Opened
            && (e.State == PlaybackState.Buffering || e.State == PlaybackState.Reconnecting))
        {
            _gateDot = GateDotState.Accumulating;
            _gateDotResetAtMs = System.Environment.TickCount64;
        }
        // 出音不出画根治（vc11，归因 2026-12-02）：换台入口异步建会话（400ms 防抖+串行闸），
        // 壳层 ShowPlayer/OnTextureAvailable 两个挂面点都抢在会话存在之前挂空——新内核装载时
        // _surfaceHandle=0，纯音频渲染零帧，遮罩永挂。补挂点收口到状态沿：当前会话每次迁移
        // 都补挂一次（幂等，AttachSurfaceAsync 重复 SetVideoSurface 无害），会话一存在面就到位，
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
            // 判死改真（老板 2026-12-06 令）：健康账红叉只认真断联——最近错误为内部渲染类的收口
            // 不写红叉（台没死，是本机内部问题，不冤标台；真断联照原口径写穿）
            // 正播不判死（老板 2026-12-06 令「先全落常规版」）：播放失败终态撤健康账红叉回写——
            // 正播实测即真相，失败多为本机/瞬时问题，不冤标台；台死活归探活调度器统一落账
            // （探活线对正播中的台已让路缓判，见 ProbeScheduler.PlayingChannelUrlGuard）
            ReconcileCurrentIndex(); // 「正在看」对账（老板令 12-04）：失败沿以实播台回写索引，防高亮说谎
            // 断流终态静默续命·全场景化（老板令 2026-12-03 02:0x「静默重连把起播和切台也做了——所有会出现提示的场景都改静默重连」）：
            // 不再限「出过画+有水」——起播起不来、切台切不过去同样静默重试：不铺黑底不弹提示，
            // 内部直接触发「立即重试」同路（TryManualRetry=同源原样重连，接既有退避账）。
            // 已出过画=画面保持最后一帧；未出过画=维持 Loading/遮罩现状，不升级空态。
            // 后台闸（vc117 口径沿用）：后台冻结期静默重连不发起——重连=重播内核=后台出声后门
            // （切后台偶发音频残留实锤归因：后台断流被静默续命救活继续出声），回前台 OnResume 统一续播/重接。
            // 静默续命连败达「断流重试次数」封顶（救不回），按原样铺底+空态；
            // 老板 12-04 令：档位含「不限制」（哨兵 0）——0=不封顶，一直静默续命。
            if (!_isBackgrounded && (SilentReviveCap <= 0 || _silentReviveCount < SilentReviveCap))
            {
                _silentReviveCount++;
                ResetQualityRampForRebuild(); // 静默重连归零重爬（老板 12-03 令）：从最低档重走升档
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
            _zeroFrameSinceMs = null; // vc160 刀②⑤：Buffering 过渡清首帧宽限账（同源重建走本过渡，不叠加宽限）
            // vc66 修（老板真机反馈「画一直黑几秒后全线路不可达」）：此处不再清零重建计数——
            // 只出声守卫的同源重建走的就是 Buffering 过渡，清了账就永远到不了「2 次封顶切线路」，原地打转烧队列。
            // 计数只在用户真实换台（SwitchToCurrent）与帧恢复（守卫内）归零。
            // 断流自救（FailoverCount>0）零提示（方案书「热切断流自救全程零提示」，四镜·黑屏镜 11-15 修）：
            // 不铺遮罩不弹 OSD，画面保持最后一帧直到新流就绪；换台过渡（FailoverCount=0）才走 SwitchRevealPolicy。
            // 静默续命补刀（老板令 2026-12-03「有水就不要黑屏」）：已出过画（StartupGateOpened）的同源重连
            // 走本过渡时也不铺——起播后未换过线就断流的台 FailoverCount=0，原判据会误铺遮罩黑屏。
            if (e.Session.FailoverCount == 0 && !e.Session.StartupGateOpened && SwitchRevealPolicy.ShouldVeilOnSwitch(_textureSurface is not null))
            {
                ShowSwitchVeil();
                // 方案⑨胶囊静默化：「正在连接」提示胶囊拆掉（内部状态不出声），遮罩照铺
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
                _prefs.Edit()!.PutString("last_channel", playingChannel.Id)!.Apply();
                // 播放实测回写（真机反馈批#4 修 2026-11-15）：首帧真出画=强证据直接点亮圆点——
                // 写穿端上健康板（仅内存读数；库账归 L3 探活调度器统一落，不留双写链）
                _healthBoard.ReportPlayback(playingChannel.DbId, true); // 整改：健康账挂库主键，不挂台名
            }
            ReconcileCurrentIndex(); // 「正在看」对账（老板令 12-04）：Playing 沿以实播台回写索引，防高亮说谎
            // 首帧撤遮罩由 HideSwitchVeil 承担（真机反馈批#2 修），载体不再显隐切换
        }
        else
        {
            HideEmptyState();
            // 方案⑨胶囊静默化：干库重灌「正在换信号」提示胶囊拆掉（内部状态不出声）——
            // 画面该黑还是黑，但不再弹条；重灌期自救由看门狗/硬顶/跳段三道保险接管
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

    /// <summary>组合根点火可诊断包装（vc3 真机修 2026-12-02，与 TV 同口径）：InitAsync 原为
    /// fire-and-forget 裸调，建库/灌种子/清退任何异常都被静默吞掉——Initialized 永假、L3 永不接线、
    /// 换台静默丢失。包 try/catch 落崩溃日志，不吞异常事实。</summary>
    private static async Task InitAppHostSafe(Func<TaoLive.Contracts.IPlayerKernel> kernelFactory, string dbDir)
    {
        // 根因分辨修 2026-12-02（stage3/TV首启与默认台根因分辨.md）：InitAsync 同步段（建库+三路灌种+
        // 两路清退）原整段同步跑在调用线程（OnCreate 主线程）——首帧被锁几十秒=黑屏，一按键即 ANR=闪退；
        // 且灌种无条件执行，每次启动都锁。包 Task.Run 整体下放线程池，主线程只等完成不跑活。
        try { await Task.Run(async () => await TaoLive.App.AppHost.InitAsync(kernelFactory, dbDir)).ConfigureAwait(false); }
        catch (Exception ex) { CrashNet.Record($"[启动] 服务图点火失败：{ex}"); }
    }



    /// <summary>
    /// 开机链路（秒开即用 2026-12-02 令·五项之5）：等网与默认台预热并行——谁先好谁先走，
    /// 不再「等网 15 秒 → 预热 15 秒」串行最坏 30 秒黑屏；网就绪即进默认台（预热后台继续焐热，
    /// 不挡进台），断网时预热先败、等网照旧 ≤15 秒超时放行，起播走既有重试。
    /// 2.0 接线令（2026-12-08 老板令「开软件只打开壳首页」）：本链路停用不再被调用，方法体保留可回溯。
    /// </summary>
    private async Task EnterByBootAsync()
    {
        try
        {
            // 方案⑨胶囊静默化：「等待网络…」「正在打开 X」提示胶囊拆掉（内部状态不出声）
            NetGuard.ControlProbe = NetReadiness.ProbeOnceAsync; // 包4 断网对照包：判断网后对照复核，不冤枉网络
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
                    if (_manager.Current is null) PlayAt(DefaultChannelIndex()); // vc124 首屏改播放页：会话仍空才进默认台（用户已手动进台不抢）
                }
                catch (Exception ex) { CrashNet.Record($"[Boot] 开机链路异常照常进默认台：{ex.Message}"); }
            });
        }
        catch (Exception ex)
        {
            CrashNet.Record($"[Boot] 开机链路异常照常进默认台：{ex.Message}");
            _main.Post(() => { if (_manager.Current is null) PlayAt(DefaultChannelIndex()); });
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
        base.OnResume();
        TaoLive.Contracts.RunProfile.SetBackground(false);   // 前后台切档（老板 12-06 令）：回前台=前台档
        StandbyWaterOptions.MaintainDefaultStandby = !IsMeteredNetwork();   // 保水按网络类型：计量网不保水
        _pipExitPending = false; // 真机反馈②：展开回全屏先于此清退出账，OnStop 不误杀
        _isBackgrounded = false; // vc117：泵与静默重连同闸回前台撤
        _frameJudge.Suspended = false; // vc160 刀④：回前台帧判器复岗（账保留，纯音频挂起撤）
        UpdateWaterStable(); // vc148（老板拍板 2026-11-28）：后台稳闸账冻结在切后台那拍，回前台立即用真实读数重判——该闸断闸断、该放行放行，不吃旧账
        StartKeepAlive(); // 老板令 #20：会话期长驻（起停相撞会触发系统违规闪退，v7 走查实锤），只在退出时撤
        // 切后台音画即停（2026-11-27 真机反馈第8条）：只恢复自己暂停的会话——用户手动暂停的不抢
        if (_pausedForBackground)
        {
            _pausedForBackground = false;
            long pausedMs = _pausedAtMs is { } t0 ? System.Environment.TickCount64 - t0 : 0;
            try
            {
                // vc148 回前台重接（2026-11-28 真机实锤）：暂停超 10 秒直播窗口已滚走，原地续播会卡死
                // （水位 0 不回爬），改走既有重接路径回直播边缘；短暂停仍原地续播（原口径）。
                _manager?.Current?.ResumeAfterBackground(pausedMs);
                // 日志瘦身令 2026-12-06：回前台续播属正常流程，不落账（恢复失败仍落账）
            }
            catch (Exception ex) { CrashNet.Record($"[生命周期] 回前台恢复失败：{ex.Message}", detail: true); }
        }
    }

    protected override void OnPause()
    {
        base.OnPause();
        if (InPipMode) return; // 画中画模式：进小窗不冻结音画（画面续播口径，定稿条目 5），OnPause 只服务真后台
        TaoLive.Contracts.RunProfile.SetBackground(true);   // 前后台切档（老板 12-06 令）：真后台=后台档（画中画不算后台，早退分支之后才切）
        _isBackgrounded = true; // vc117：泵与静默重连同闸置位
        _frameJudge.Suspended = true; // vc160 刀④：后台纯音频模式帧判器挂起（账保留，回前台复岗）
        // 切后台音画即停（2026-11-27 真机反馈第8条）：静音冻结出声出画，内核照常灌水位，切回续播。
        // vc112 口径放宽：Buffering（攒流期）也冻结——防「返回=退后台」后门开在后台自动出声；回前台 OnResume 统一续播。
        // 23:2x 后台闸兜底续刀：不再按状态快照挑着暂停——半切回又切后台时状态是 Connecting，
        // 旧口径这一拍暂停不到，重连后台走完就出声（老板复现实锤）。有会话就暂停（幂等），
        // 后台账照记；状态机侧另有兜底闸（HandleSessionStateChanged 入口），双保险。
        var cur = _manager?.Current;
        if (cur is not null)
        {
            try { cur.PausePlayback(); _pausedForBackground = true; _pausedAtMs ??= System.Environment.TickCount64; }
            catch (Exception ex) { CrashNet.Record($"[生命周期] 切后台暂停失败：{ex.Message}", detail: true); }
        }
        StartKeepAlive(); // 老板令 #20：切后台保活（已在跑则幂等跳过）
    }

    /// <summary>画中画模式切换（老板 12-03 画中画批定稿条目 5）：进小窗收全部 UI 浮层画面续播，
    /// 退出小窗恢复 UI。OnPause/OnResume 的后台冻结闸在画中画模式不生效（小窗=前台续播）。</summary>
    public override void OnPictureInPictureModeChanged(bool isInPipMode, Android.Content.Res.Configuration? newConfig)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26)) return; // 画中画系 API 26+ 口，低版本回调不触发（编译器平台门）
        base.OnPictureInPictureModeChanged(isInPipMode, newConfig);
        SetPipMode(isInPipMode);
        if (isInPipMode)
        {
            RegisterPipReceiverOnce();
            var builder = new PictureInPictureParams.Builder();
            builder.SetAspectRatio(new Rational(16, 9));
            builder.SetActions(BuildPipActions());
            try { SetPictureInPictureParams(builder.Build()!); }
            catch (Exception ex) { CrashNet.Record($"[画中画] 动作挂载失败：{ex.Message}"); }
        }
        else
        {
            // 真机反馈②（老板 12-03）：退出小窗先置退出账——展开回全屏随后 OnResume 清账；
            // 点 X 关小窗不会回 OnResume，直接落 OnStop，由 OnStop 判账 Finish 彻底退出。
            _pipExitPending = true;
        }
    }

    // 真机反馈②：点 X 关小窗后 Activity 只落 OnStop 不销毁（后台仍占进程与音频焦点），
    // 用退出账区分「展开回全屏」与「点 X 关闭」：OnResume 清账放行，OnStop 判账 Finish。
    private bool _pipExitPending;

    protected override void OnStop()
    {
        base.OnStop();
        if (_pipExitPending || _inPipMode) // 双账兜底：个别 ROM 先落 OnStop 后派发小窗模式回调，单靠退出账会放过（真机反馈②二修）
        {
            // 日志瘦身令 2026-12-06：小窗关闭判退出属正常流程，不落账
            _pipExitPending = false;
            _inPipMode = false;
            Finish(); // IsFinishing=true 进 OnDestroy → _manager.Shutdown() 完整清场（幂等）
        }
    }

    private bool _pausedForBackground; // 切后台由本类暂停（区别于用户手动暂停），回前台只恢复这种
    private long? _pausedAtMs; // vc148：切后台暂停时刻（单调钟），回前台判暂停时长决定原地续播或重接
    private bool _isBackgrounded; // vc117 后台出声根治：后台冻结旗（OnPause 置/OnResume 撤），泵与静默重连同闸

    // —— 后台保活（老板令 2026-11-27 #20「切后台要保活+满水位+切回续播」）——————
    // 前台服务只负责持有进程优先级：播放内核与看门狗泵在 Activity 里照常运转，
    // 后台继续拉流灌水位；服务不碰播放器，切回时画面从水位接续点原样续播。
    // 长驻口径：播放期一直跑，只在 OnDestroy 撤——OnPause 起/OnResume 撤的短命模式
    // 存在起停竞态（StopService 先于服务报到 → ForegroundServiceDidNotStartInTime 闪退）。

    private bool _keepAliveOn; // 保活服务在跑（防重复起/撤）

    private void StartKeepAlive()
    {
        if (_keepAliveOn || _manager?.Current?.CurrentChannel is null) return; // 没在播不起
        var intent = new Intent(this, typeof(KeepAliveService));
        intent.PutExtra(KeepAliveService.ExtraChannel, _manager.Current.CurrentChannel!.Name);
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(26)) StartForegroundService(intent);
            else StartService(intent);
            _keepAliveOn = true;
        }
        catch (Exception ex)
        {
            _keepAliveOn = false;
            CrashNet.Record($"[生命周期] 后台保活服务起失败（不挡播放）：{ex.GetType().Name}", detail: true);
        }
    }

    private void StopKeepAlive()
    {
        if (!_keepAliveOn) return;
        try { StopService(new Intent(this, typeof(KeepAliveService))); } catch { }
        _keepAliveOn = false;
        // 日志瘦身令 2026-12-06：保活服务撤属正常流程，不落账（起失败仍落账）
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
        StopKeepAlive(); // 老板令 #20：退出应用保活服务必撤，不留常驻通知
        WatchSeal(); // 观看时长记账（刀三）：退壳封账
        _watchLedger.FlushNow(); // 立落（退出关键点口径）：有脏必落盘，防进程先死文件没写完
        _affinityLedger.FlushNow(); // 亲和账同口径立落（优化5）
        _watchdogStopped = true;
        _main.RemoveCallbacks(_digitCommit!);
        _digitCommit?.Dispose();
        _main.RemoveCallbacks(_emptyHintTick); // R1 审查红项修（闪退镜黄⑦同族）：Recreate 后旧壳退级提示节拍不得自续
        StopVeilCountdown(); // #16：换壳必停倒计时（新壳起自己的）
        if (_pipReceiver is not null) // 画中画批：小窗动作接收器随壳注销（幂等无害）
        {
            try { UnregisterReceiver(_pipReceiver); } catch { /* 已注销无害 */ }
            _pipReceiver = null;
        }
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

    /// <summary>vc116⑦ 统一靠边对齐边距（dp）：列表页头/水位行/筛选框统一 24dp 贴边（vc119 老板令：左右统一设置页口径），行内容经 ListView 16dp 内距对齐同一边线。</summary>
    private const int ListEdgePad = (int)UiScale.EdgePadDp;

    private void BuildRoot()
    {
        // 水墨主题底（#65 老板令 2026-11-15：改水墨深底 #2B333B，与窗底/切台遮罩同色——
        // 开机到首帧之间露底不再白屏，跟切台一样黑底+延迟亮牌 Loading，首帧出画自动撤；
        // 原「暖宣浅底不露黑」口径废止：真机白屏几秒实锤比黑更难看）
        _root = new FrameLayout(this);
        _root.SetBackgroundColor(Color.ParseColor(InkTranslucency.RootBackdrop)); // 双主题随动（2026-12-09 老板令「播放页也要跟着统一」）

        _toastHide = new Java.Lang.Runnable(() =>
        {
            _toast.Visibility = ViewStates.Invisible;
            UpdatePersistentReadoutVisibility(); // vc153：提示胶囊收起=常驻读数回场重判
            // vc124 老板令：提示胶囊收起后，被让位的空态胶囊原位回场（失败态仍在且无浮层在位）；
            // 浮层在位则记账交 UpdateEmptyPillSuppression 收浮层时回场，不在此硬亮
            if (_emptyPillDeferredByToast)
            {
                _emptyPillDeferredByToast = false;
                bool windowOpen = _listOpen || _settingsPanelOpen
                    || _diagOverlay is not null || _statsOverlay is not null
                    || _advOverlay is not null || _advGearOverlay is not null || _licenseOverlay is not null;
                if (windowOpen) _emptyPillSuppressed = true;
                else if (_manager.Current?.State == PlaybackState.Failed) _emptyPill.Visibility = ViewStates.Visible;
            }
        });

        // 长播无源退级提示（老板 2026-11-17 拍板）：空态满 5 分钟起每分钟如实报已等时长并建议
        // 检查网络；自愈慢轮+重探仍在后台自动复活，提示只是让等待有交代。可见性判定兼停表：
        // 离开空态（HideEmptyState 撤回调）或空态已被复用改写即自然停摆。
        _emptyHintTick = new Java.Lang.Runnable(() =>
        {
            if (_emptyPill.Visibility != ViewStates.Visible) return;
            var waitedMin = (int)((System.Environment.TickCount64 - _emptyStateAtMs) / 60_000);
            if (waitedMin >= 5)
                SetEmptyPillText($"已 {waitedMin} 分钟未恢复，建议检查网络");
            _main.PostDelayed(_emptyHintTick, 60_000);
        });

        // 1. 全屏视频层（vc53：垫底；抽屉/信息条/节目单全盖其上）
        // 载体改 TextureView（真机反馈批#6 修 2026-11-15）：SurfaceView 独立窗口层被列表盖住即整层
        // 不渲染（列表开着换台画面黑的根因，vc53 LiveTextureView 优先同口径）；Surface 经
        // SurfaceTexture 自建，挂面仍走会话契约 AttachSurface(IntPtr of Surface)。
        _playerPage = new FrameLayout(this);
        // 留边底随主题（2026-12-09 老板令「白色主题下播放页出画播放状态，废画面区还是黑色底」）：
        // 深色保持纯黑与视频黑边融合（2026-11-27 截图令口径不变），浅色改瓷釉浅底不再垫黑；
        // 常驻读数文字色随主题（TextPrimary），浅底深字可读；亮度条黑区（PositionHud）是另一码事不动
        _playerPage.SetBackgroundColor(Color.ParseColor(InkTranslucency.PlayerBackdrop));
        _videoView = new TextureView(this);
        _playerPage.AddView(_videoView, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        // 手机版整改令 2026-11-27：画面等比适配——视频区按 16:9 contain 居中（竖屏上下留边、横屏左右留边），
        // 根治「竖屏黑边巨大/横屏上下被裁」（电视端 MatchParent 直铺在手机屏上两头不讨好的根因）
        _videoView.LayoutChange += (_, _) => { ApplyVideoAspect(); PositionHud(); }; // vc120：画面区域变化即重算亮度条黑区落位
        // 走查令 2026-11-27（D4 根治）：转屏瞬间 OnConfigurationChanged 里播放页尺寸还是旧值，算出的竖屏口径被原样带回横屏
        //（v4 走查实锤：横屏视频带 1079×607 = 竖屏 16:9 尺寸）——挂播放页布局变化，尺寸真落地后再重算
        _playerPage.LayoutChange += (_, _) => ApplyVideoAspect();
        _videoView.SurfaceTextureListener = new TextureHook(this);

        // 内容认证钩子装配（共享水源级认证+换屏终检，老板 12-06 令）：在屏取帧=TextureView 当前画面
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

        // 失败终态驻留空态（方案书 v77，白屏镜红②）：非瞬时，进失败态显示、离失败态即隐。
        // vc126 老板令（2026-11-28「他就不用胶囊了吧 它按照屏幕中间的样式去显示」）：胶囊皮退场，
        // 改屏幕正中纯文字样式（与「正在连接×××」加载文案同位同款）——状态行居中 + 可点链接行居中在下。
        _emptyPill = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _emptyPill.SetGravity(GravityFlags.Center);
        _emptyLeft = new TextView(this) { TextSize = UiScale.Title, Gravity = GravityFlags.Center }; // 与加载文案同字号
        _emptyLeft.SetTextColor(InkTranslucency.TextPrimary(this));
        InkTranslucency.ApplyReadabilityShadow(_emptyLeft);
        _emptyLeft.SetMaxLines(2); // 退级提示附加行进第二行，常态单行
        _emptyLeft.Ellipsize = TextUtils.TruncateAt.End;
        _emptyPill.AddView(_emptyLeft, new LinearLayout.LayoutParams(-2, -2));
        _emptyGap = new View(this); // vc126 居中样式无孔位空档，占位保留零尺寸（兼容既有引用）
        _emptyPill.AddView(_emptyGap, new LinearLayout.LayoutParams(0, 0));
        _emptyRight = new TextView(this) { TextSize = UiScale.Item, Gravity = GravityFlags.Center };
        _emptyRight.SetTextColor(Color.ParseColor(InkTranslucency.TextSecondary));
        InkTranslucency.ApplyReadabilityShadow(_emptyRight);
        // vc152 兼容适配（v15 四档实拍实锤 14/16 号）：SetSingleLine(true)+LinkMovementMethod 是
        // Android 已知怪癖组合——单行（内部 horizontallyScrolling）叠滚动型 MovementMethod 后文本
        // 整行不渲染（视图在、占位一行高、uiautomator dump 文本在、像素零绘制），ace5/base/flag
        // 三档复现、entry 侥幸幸免；全仓仅此一处踩组合。改 MaxLines(1) 不走 horizontallyScrolling，
        // 链接文案短恒单行，点击能力不变。
        _emptyRight.SetMaxLines(1);
        _emptyRight.MovementMethod = Android.Text.Method.LinkMovementMethod.Instance; // 可点链接（立即重试/打开列表）
        _emptyRight.SetHighlightColor(Color.Transparent); // 链接按压不糊底（绑定 HighlightColor 只读，走 Setter）
        _emptyPill.AddView(_emptyRight, new LinearLayout.LayoutParams(-2, -2) { TopMargin = UiScale.Px(12) });
        _emptyBalL = new View(this); // 平衡占位退场，保留零尺寸字段兼容既有引用
        _emptyPill.AddView(_emptyBalL, 0, new LinearLayout.LayoutParams(0, 0));
        _emptyBalR = new View(this);
        _emptyPill.AddView(_emptyBalR, new LinearLayout.LayoutParams(0, 0));
        _emptyPill.Visibility = ViewStates.Invisible;
        _playerPage.AddView(_emptyPill, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        { Gravity = GravityFlags.Center }); // 与加载文案同位：屏幕正中

        // 常驻读数（vc153 老板 2026-11-29 拍板定稿版6）：沉浸播放页黑区常驻「实时水位·X秒｜画面时刻·X时X分X秒」。
        // 挂 _playerPage 内、_emptyPill 之后——层级在视频上、控制条/HUD 下；竖屏顶部黑区居中一行
        // （挖孔下方安全区），横屏左侧黑区逐字竖排（数字两位一行成组），显隐见 UpdatePersistentReadoutVisibility
        BuildPersistentReadout();

        _root.AddView(_playerPage, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        // 2. 切台信息条（vc53：顶部居中，自动隐藏）——vc113 第④单改胶囊：结构见 BuildToastPill，挂载移到列表页之上（最顶层）

        // 3. 底部节目单条已拆（2026-11-27 真机反馈第10条：手机端只留控制条节目名行，节目信息走 RefreshControlBarInfo）

        // 4. 频道抽屉（vc53：水墨面板盖画面，宽度随内容、左贴、上下全高）
        // 手机版整改令 2026-11-27：抽屉底改近实色水墨（原 PanelColor 透明度 76 在亮台标上叠字不可读）；
        // 抽屉/设置面板下加全屏遮罩层——点遮罩空白处即关（老板令 2026-11-27：所有浮层点外关闭）
        _scrim = new FrameLayout(this);
        _scrim.SetBackgroundColor(Color.Argb(96, 0, 0, 0));
        _scrim.Visibility = ViewStates.Gone;
        _scrim.Click += (_, _) =>
        {
            if (_settingsPanelOpen) CloseSettingsPanel();
            else if (_listOpen) ShowPlayer();
            UpdateScrim();
        };
        _root.AddView(_scrim, new FrameLayout.LayoutParams(-1, -1));

        _listPage = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _listPage.SetBackgroundColor(InkTranslucency.PanelColor(this)); // vc111 老板令：全页面统一电视端水墨透光（原近实色 232 闷画面）
        _listPage.Visibility = ViewStates.Gone;
        _root.AddView(_listPage, new FrameLayout.LayoutParams(-1, -1)); // 宽度在 ApplyListWidth 钳制

        // 5. 提示胶囊（vc113 第④单，v28 老板令定稿：灵动岛式——胶囊包住摄像头孔、孔上无字、文字两侧；
        // 挂载在列表页之上=根布局最顶层，治「Toast 垫在列表页下透字叠字」根因）
        BuildToastPill();
        _root.AddView(_toast, new FrameLayout.LayoutParams(-2, -2)
        { Gravity = GravityFlags.Top | GravityFlags.CenterHorizontal, TopMargin = UiScale.Px(24) });

        // 抽屉页头（vc113 原型对照令 02 节）：标题行=「频道列表」+⟳ 刷新+✕ 关闭（原型无台数，随原型口径）；
        // 页面顺序=标题行→页签→水位行→筛选框→列表（v31 原型 topbar→tabs→water-line→search-row）
        var header = new LinearLayout(this) { Orientation = Orientation.Vertical };
        // 老板令 2026-11-17：列表整体上移让出台标——顶 padding 40→12，页头升到台标上方，
        // 台标横条不再与水位小字叠字；横向一个像素不动，宽度仍由 ApplyListWidth 钳制
        // vc116⑦ 统一靠边对齐：页头 padding 顶 20/左右 16/底 16（顶部加高+与水位行/筛选框同边线）
        header.SetPadding(UiScale.Dp(ListEdgePad), UiScale.Px(20), UiScale.Dp(ListEdgePad), UiScale.Px(16)); // vc139：列表页左右切物理 dp 口径——Px 出裸像素（vc127 同源坑，20 仅≈12dp 观感），「一律20」没效果根因
        var titleRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var title = new TextView(this) { Text = "频道列表", TextSize = UiScale.Title };
        title.SetTextColor(InkTranslucency.TextPrimary(this));
        InkTranslucency.ApplyReadabilityShadow(title);
        titleRow.AddView(title);
        // 关闭 ×（老板 2026-11-27 20:2x 拍板「元素肯定都要」）：竖屏抽屉全屏后无面板外可点，
        // 页头右侧常驻 ✕ 关闭（与设置面板同款），返回键口径不变
        var titleStretch = new Space(this); // 标题与右侧钮之间弹性撑开，钮顶到右缘
        titleRow.AddView(titleStretch, new LinearLayout.LayoutParams(0, 1, 1f));
        // vc116⑧ 页头钮统一皮：⟳ 刷新/✕ 关闭改定尺寸线框钮——定尺寸、图标居中、OutlineBox 描边、
        // 垂直居中、间距 8dp（旧纯文字加 padding 撑热区退场）。
        // vc119 老板令（2026-11-28「改小不是改这么小」）：字形钮（⟳✕ 字符跟字体度量，真机缩成一点沉底）
        // 整体退场，改 BarIconView 几何自绘（Refresh/Close），与控制条图标同风格同盒径 44dp，字形病根根除。
        Android.Graphics.Drawables.Drawable HeaderBtnBg() =>
            InkTranslucency.OutlineBox(this, 10, InkTranslucency.HairlineAlpha);
        var listRefresh = new BarIconView(this) { Kind = BarIconView.IconKind.Refresh, Clickable = true, ContentDescription = "刷新频道列表", BoxTextSize = UiScale.Title }; // vc120 肉眼对齐令：跟「频道列表」标题渲染高；vc151：补语义描述
        listRefresh.Background = new Android.Graphics.Drawables.InsetDrawable(HeaderBtnBg(), UiScale.Px(UiScale.BtnTouchPadDp)); // vc120：背景内缩对齐可见盒
        listRefresh.Click += (_, _) => RefreshChannelList();
        titleRow.AddView(listRefresh, new LinearLayout.LayoutParams(-2, -2)
        { Gravity = GravityFlags.CenterVertical, LeftMargin = UiScale.Px(UiScale.BtnGapDp) });
        var drawerClose = new BarIconView(this) { Kind = BarIconView.IconKind.Close, Clickable = true, ContentDescription = "关闭列表", BoxTextSize = UiScale.Title }; // vc120：同上；vc151：补语义描述
        drawerClose.Background = new Android.Graphics.Drawables.InsetDrawable(HeaderBtnBg(), UiScale.Px(UiScale.BtnTouchPadDp));
        drawerClose.Click += (_, _) => ShowPlayer();
        titleRow.AddView(drawerClose, new LinearLayout.LayoutParams(-2, -2)
        { Gravity = GravityFlags.CenterVertical, LeftMargin = UiScale.Px(UiScale.BtnGapDp) });
        header.AddView(titleRow);
        _listPage.AddView(header);

        // 五分类标签行（vc53：页签内容自适应宽度，首页签 LeftMargin=0 与页头文字严格对齐；
        // 当前标签朱砂底高亮，点击/左右键切换）
        // vc111 老板令（系统显示大小三档都要一页放全）：页签行宽随屏等比（字号与间距同比例），
        // 原实需≈116% 屏宽三档全裁「地方台」——收边距到≈93%屏宽，再布局后实测兜底（FitTabsOnePage）
        _tabViews.Clear();
        var tabRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        tabRow.SetPadding(UiScale.Dp(ListEdgePad), UiScale.Px(24), UiScale.Dp(ListEdgePad), UiScale.Px(12)); // #15 尺寸令；vc119 左右统一边线；vc139 左右切物理 dp 口径
        int tabIndex = 0;
        foreach (ListTabs.Tab t in Enum.GetValues(typeof(ListTabs.Tab)))
        {
            var tv = new TextView(this) { Text = ListTabs.Label(t), TextSize = UiScale.Item };
            tv.SetSingleLine(true); // vc65 老板令：页签永不换行（「地方台」不再被挤折行），面板下限已并入页签行最小宽
            tv.SetPadding(UiScale.Px(10), UiScale.Px(10), UiScale.Px(10), UiScale.Px(10)); // vc111 左右 12→10
            InkTranslucency.ApplyReadabilityShadow(tv);
            tv.Click += (_, _) => SelectTab(t);
            tabRow.AddView(tv, new LinearLayout.LayoutParams(-2, -2) { LeftMargin = tabIndex == 0 ? 0 : UiScale.Px(6) }); // vc111 8→6
            _tabViews.Add(tv);
            tabIndex++;
        }
        StyleTabs();
        _listPage.AddView(tabRow);
        tabRow.Post(() => FitTabsOnePage(tabRow)); // vc111：布局后实测，超屏自动再收（兜系统字体放大等 ROM 差异）

        // 老板令 2026-11-16：页头挂「实时水位」——vc146 刀④起改读磁盘缓存层真实库存（灌水器已落盘领先量，
        // 内核贴边播时 BufferedMs 常年 0 的假象根除），1 秒独立泵跟刷，抽屉开着数字一直新鲜；vc85 施工包5 同行并入「画面时刻」（现在−水位换算，源头延迟可标定）；
        // vc113 原型对照令：水位行在页签行之后、筛选框之前（v31 原型 topbar→tabs→water-line→search-row）
        _waterLevelText = new TextView(this) { TextSize = UiScale.Caption };
        _waterLevelText.SetTextColor(Color.ParseColor(InkTranslucency.TextSecondary));
        InkTranslucency.ApplyReadabilityShadow(_waterLevelText);
        _waterLevelText.SetSingleLine(true); // 走查令 2026-11-27：水位行不竖排换行（宽度由 ApplyListWidth 页头项兜底，极端钳制走省略号）
        _waterLevelText.Ellipsize = TextUtils.TruncateAt.End;
        UpdateWaterLevel();
        _listPage.AddView(_waterLevelText, new LinearLayout.LayoutParams(-1, -2)
        { LeftMargin = UiScale.Dp(ListEdgePad), RightMargin = UiScale.Dp(ListEdgePad) }); // vc116⑦ 统一靠边；vc139 左右切物理 dp 口径

        // 筛选输入框（老板 2026-11-27 20:2x 拍板「元素肯定都要」；v11 设计稿口径）：数字=频道号前缀、文字=台名包含，
        // 系统输入法；空串恢复全量。过滤只动行装配，不碰频道表与编号语义
        var filterBox = new EditText(this)
        {
            Hint = "筛选：数字=频道号 · 文字=台名",
            TextSize = UiScale.Caption,
        };
        filterBox.SetSingleLine(true);
        filterBox.SetTextColor(InkTranslucency.TextPrimary(this));
        filterBox.SetHintTextColor(Color.ParseColor(InkTranslucency.HintColor));
        filterBox.SetBackgroundResource(0); // 去系统下划线底
        filterBox.Background = InkTranslucency.OutlineBox(this, 10, InkTranslucency.HairlineAlpha); // vc116⑨：全透明+圆角线框（界面元素统一皮）
        filterBox.SetPadding(UiScale.Px(8), UiScale.Px(12), UiScale.Px(8), UiScale.Px(12)); // vc117 令6：内距 8dp 呼吸边（框边 24dp 与全页边线对齐，vc119）
        filterBox.Gravity = GravityFlags.CenterVertical; // 加高后文字垂直居中
        // vc120 老板令（2026-11-28 真机截图拍板「高度对齐+间距放宽」）：筛选框最低高度=列表行高——
        // 行高=上下 12dp 内距+台名行（Item）+副标题行（Caption），同字体度量实测取线高，档位/字体缩放自动跟
        int LineHeight(float size)
        {
            var tv = new TextView(this) { TextSize = size, Text = "测" };
            tv.SetSingleLine(true);
            tv.Measure(Android.Views.View.MeasureSpec.MakeMeasureSpec(0, Android.Views.MeasureSpecMode.Unspecified), Android.Views.View.MeasureSpec.MakeMeasureSpec(0, Android.Views.MeasureSpecMode.Unspecified));
            return tv.MeasuredHeight;
        }
        filterBox.SetMinHeight(UiScale.Px(12) * 2 + LineHeight(UiScale.Item) + LineHeight(UiScale.Caption));
        filterBox.TextChanged += (_, e) =>
        {
            if (_list?.Adapter is ChannelListAdapter adapter)
                adapter.SetFilter(e.Text?.ToString() ?? "");
        };
        _listPage.AddView(filterBox, new LinearLayout.LayoutParams(-1, -2)
        { LeftMargin = UiScale.Dp(ListEdgePad), RightMargin = UiScale.Dp(ListEdgePad), TopMargin = UiScale.Px(12), BottomMargin = UiScale.Px(12) }); // vc120 老板令：上下间距 4/8→12/12 放宽；vc139 左右切物理 dp 口径

        // v23 第 1 条：折叠总开关行整行退场——标签行下直接铺频道（vc53 口径）。
        _list = new ListView(this) { Divider = null };
        // vc124 老板令（2026-11-28 真机「滚动条压住小圆点」）：列表滚动条贴右缘画，正好横穿行尾状态点列——
        // 滚动条整体退场（拇指透明），行尾圆点不再被压；滚动位置反馈由行内容自身可见性兜底
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
            _list.VerticalScrollbarThumbDrawable = new Android.Graphics.Drawables.ColorDrawable(Color.Transparent);
        // vc119 老板令：列表左右内距+不裁内距——选中态描边不被屏缘裁，行内容（+行内 8dp）对齐统一边线（vc138 起 20dp）
        // vc121 同类排查：底部内距=圆角让位——滚到底最后一行能滚出系统圆角弧区，不贴底被削
        // vc142 老板令（2026-11-28 晚「边距以上半区为准 列表页去对齐」）：列表左右内距 12→20dp——
        // 行卡片描边与页头/页签/水位行/筛选框同落 20dp 边线（实测旧 12dp 描边比上半区探出 8dp）；
        // 行内 8dp 呼吸边保留，行文字与筛选框文字同口径内缩
        _list.SetPadding(UiScale.Dp(ListEdgePad), 0, UiScale.Dp(ListEdgePad), Math.Min(BottomCornerClearPx(), UiScale.Dp(30))); // vc139 左右切物理 dp 口径；vc157 老板令（12-08「避让距离一致」）：底部圆角让位封顶 30dp，与控制条 vc142/设置页 vc137 同口径
        _list.SetClipToPadding(false);
        // 全局透明化（v1.0.8 第15项）：焦点效果=低透明度细边框+极淡底色，不复用实色高亮
        _list.Selector = InkTranslucency.FocusDrawable();
        _list.Adapter = new ChannelListAdapter(this, _channels, _favorites, ch => _healthBoard.MarkOf(ch.DbId), () => _channels[_currentIndex].Id, favoriteOrder: _favStore.Ids, currentUrlOf: () => _manager.Current?.CurrentEndpoint?.Url, playSource: PlayPinned, drawnUrlOf: () => _drawnSourceUrl);
        _list.ItemClick += (_, e) =>
        {
            var row = ((ChannelListAdapter)_list.Adapter!).RowAt(e.Position);
            if (row is null) return;
            // 源子行（老板令 12-02 19:2x 展开选源）：点源=手动选源，源级手动兜底不设死活限
            if (row.SourceEp is { } ep && row.Channel is { } srcCh)
            {
                CancelPendingListTap();
                PlayPinned(srcCh, ep);
                return;
            }
            var channel = row.Channel;
            if (channel is null) return;
            // 已展开台再点频道行=直接出画播放（老板令 12-02：不收起、不进双击窗口）；死台不发播（v1.0.8 口径不变）
            if (((ChannelListAdapter)_list.Adapter!).IsExpanded(channel.Id))
            {
                CancelPendingListTap();
                if (_healthBoard.MarkOf(channel.DbId) == ChannelHealth.Dead) return;
                PlayUserAt(_channels.ToList().FindIndex(c => c.Id == channel.Id));
                return;
            }
            // 单源台单击直连（老板令 2026-12-03「列表页频道只有单源的情况下，单击直接连接而不是展开」）：
            // 只有一个源的台没有可展开的选源价值，单击直接起播，不进双击窗口不展开。
            if (channel.Sources.Count <= 1)
            {
                CancelPendingListTap();
                if (_healthBoard.MarkOf(channel.DbId) == ChannelHealth.Dead) return; // 死台不发播（v1.0.8 口径不变）
                PlayUserAt(_channels.ToList().FindIndex(c => c.Id == channel.Id));
                return;
            }
            // 台行（老板令 12-02 19:2x）：双击=选台，单击=展开/收起源列表；死台双击不发播、单击可展开
            long now = System.Environment.TickCount64;
            if (_pendingListTap is { } p && p.chId == channel.Id && now - p.atMs <= 400)
            {
                CancelPendingListTap(); // 双击第二击：取消单击展开，选台
                if (_healthBoard.MarkOf(channel.DbId) == ChannelHealth.Dead) return; // 死台不发播（v1.0.8 口径不变）
                PlayUserAt(_channels.ToList().FindIndex(c => c.Id == channel.Id));
                return;
            }
            CancelPendingListTap();
            var chId = channel.Id;
            var action = new Java.Lang.Runnable(() => ((ChannelListAdapter)_list.Adapter!).ToggleExpand(chId));
            _pendingListTap = (chId, now, action);
            _main.PostDelayed(action, 320); // 单击延迟执行：双击窗口内被第二击取消
        };
        // vc146 收藏全套+拖动排序（老板 2026-11-28 令）：长按未收藏台=收藏；长按收藏台=拿起拖动
        // （原生拖图标手感：浮起跟手、压位挤行、松手落位）
        _list.ItemLongClick += (_, e) =>
        {
            var row = ((ChannelListAdapter)_list.Adapter!).RowAt(e.Position);
            if (row is null || row.SourceEp is not null) return; // 源子行不响应收藏/拖动（展开选源批）
            var channel = row.Channel;
            if (channel is null) return;
            if (_favorites.Contains(channel.Id))
            {
                EnterSortMode(channel, silent: true);
                if (e.View is not null) StartDrag(channel, e.View, _lastListTouchY);
            }
            else ToggleFavoriteSelected(channel);
        };
        // vc124 老板令（2026-11-28「左右滑动不能切换分类吗」）：列表横滑切页签——横向位移累计过
        // 60dp 且横向主导即切上一/下一页签（循环）；触摸监听只旁路手势识别不拦截事件，
        // 行点击、纵向滚动、筛选框输入一概不受影响
        var tabSwipe = new GestureDetector(this, new TabSwipeGesture(this));
        _list.SetOnTouchListener(new SortDragTouchListener(new TabSwipeTouchListener(tabSwipe), this));
        _listPage.AddView(_list, new LinearLayout.LayoutParams(-1, 0, 1f));

        // 手机版触屏层（界面岗 2026-11-27）：手势+控制条+方向锁，遥控键位保留兼容
        BuildTouchLayer();
        StartupForcePortrait(); // vc6 老板令 2026-12-01「无论是什么时候打开，都应该是竖屏」：启动清锁钉竖屏（会话内锁按钮仍可用）
    }

    /// <summary>取消挂起的台行单击展开（展开选源批）：双击第二击或新点击前清账，防延迟展开误触发。</summary>
    private void CancelPendingListTap()
    {
        if (_pendingListTap is { } p) _main.RemoveCallbacks(p.action);
        _pendingListTap = null;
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
        UpdatePersistentReadoutVisibility(); // vc153：抽屉开=常驻读数藏
        UpdateScrim(); // 手机版整改令：抽屉开着亮遮罩（点外关闭）
        ApplyListTopInset(); // 2026-11-27 真机反馈：列表页文字避开挖孔/状态栏（顶部安全区留白）
        UpdateWaterLevel(); // 老板令 2026-11-16：呼出即刷实时水位，不等下一拍
        var current = _channels[_currentIndex];
        if (_list.Adapter is ChannelListAdapter adapter)
        {
            adapter.Refresh(_favorites, _tab);
            // 呼出即展开当前台源列表（老板 2026-12-04 令，与电视版统一）：已展开不动，未展开才展开
            if (!adapter.IsExpanded(current.Id)) adapter.ToggleExpand(current.Id);
            adapter.RefreshHighlightIfNeeded(); // 打开即反选（老板 2026-12-04 令）：呼出瞬间先把在播源亮出来，不等下一拍
            ApplyListWidth(_channels); // vc65：恒定估宽（全表+页签行兜底），打开宽度不再随页签/收藏漂移
        }
        // 焦点默认落当前台行（方案书收口批②）：呼出即定位到正在看的台（展开后行位置重算再落）
        var pos = (_list.Adapter as ChannelListAdapter)?.PositionOf(current.Id) ?? -1;
        if (pos >= 0) _list.SetSelection(pos);
        _list.RequestFocus();
    }

    /// <summary>列表页头 ⟳ 刷新（vc113 对照原型 02 节）：重拉订阅、重绘列表、刷新当前台节目单。</summary>
    private void RefreshChannelList()
    {
        if (_subEnabled) KickSubscriptionRefresh(startup: false);
        (_list.Adapter as ChannelListAdapter)?.Refresh(_favorites, _tab);
        if (_channels.Count > 0 && _currentIndex >= 0 && _currentIndex < _channels.Count) RefreshEpg(_channels[_currentIndex]);
        ShowToast("已刷新");
    }

    /// <summary>抽屉收起回播放（vc53 口径）：画面本就没停，撤面板+亮回节目单条即可。</summary>
    private void ShowPlayer()
    {
        if (_dragChannel is not null) EndDrag(); // 拖拽中收抽屉：先落位收浮块，残影不留屏
        _listOpen = false;
        BackgroundLane.PlayingGapOverrideMs = 0; // 抽屉收起回默认 10 秒：没人盯绿点，画面平稳优先
        BackgroundLane.SetDrawerOpen(false); // vc86：抽屉档随收起撤销，水位稳闸恢复全口径
        _listPage.Visibility = ViewStates.Gone;
        _playerPage.Visibility = ViewStates.Visible;
        _onPlayerPage = true;
        UpdatePersistentReadoutVisibility(); // vc153：回沉浸播放=常驻读数再显示
        UpdateScrim(); // 手机版整改令：抽屉收起撤遮罩
        EnsureWatchdog();
        EnsureWaterPump(); // vc85 水位跟手令：1 秒独立秒泵（抽屉开着才刷数字）
        // 播放页已就绪而 Surface 就绪（返回再进场景）：补挂输出面
        if (_textureSurface is { } surface)
        {
            _attachTriesShowPlayer++; // 挂面守卫取证：显面沿挂面尝试计数
            _manager.Current?.AttachSurface(surface.Handle);
        }
    }

    /// <summary>vc112 口径：列表开着=先收抽屉回画面（不强制起播，当前台死流才补播，绝不让用户
    /// 关掉列表面对黑屏）；收着=停播攒流退后台（退出确认弹窗已整删，回前台自动续播）。</summary>
    private void ExitOrCollapseList()
    {
        if (_listOpen)
        {
            var alive = _manager.Current is { State: PlaybackState.Playing or PlaybackState.Buffering or PlaybackState.Reconnecting };
            ShowPlayer();
            if (!alive) PlayAt(_currentIndex);
            return;
        }
        // vc112 老板拍板：返回=停播攒流退后台（询问框去除）——OnPause 统一冻结音画、内核照常灌水位，回前台即播
        // 方案⑨胶囊静默化：退后台不再弹「回来自动续播」提示
        // 2.0 壳挂入（2026-12-09 老板真机「返回直接整个软件退出去」实锤收口）：本页由壳跳转挂入时
        // 不是任务根——返回=停播收页回壳首页（Finish 弹回壳）；仅独立根场景（兜底）保留退后台口径。
        if (!IsTaskRoot) { Finish(); return; }
        MoveTaskToBack(true);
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
        SwitchToCurrent(pinUrl);
        ShowPlayer();
    }

    /// <summary>点名源播放（老板令 12-02 19:2x 展开选源）：点源行=手动选源。
    /// 同台在播→原地切到该线（不重起会话）；否则按台起播并钉住该线。</summary>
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

    /// <summary>用户发起的切台入口（vc146 老板令：切的就是当前台=不做任何处理——不重起播、不亮牌、
    /// 不刷信息条，只回播放页收抽屉）。会话已挂/在连该台才免动；失败/空闲档放行走 PlayAt 重起播（=手动重试）。
    /// 重连/重试等内部路径仍走 PlayAt（同台重起播口径不变，静默重连不受此闸）。</summary>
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

    /// <summary>台账端点主机（埋点补充 2026-11-15）：URL 原文太长不进台账，只记主机；解析失败记原串截尾。</summary>
    private static string HostOf(SourceEndpoint ep)
    {
        try { return new Uri(ep.Url, UriKind.Absolute).Host; }
        catch { return ep.Url.Length > 48 ? ep.Url[..48] : ep.Url; }
    }

    /// <summary>台账备源 URL 主机（vc146 刀①）：与端点版同口径，吃裸 URL。</summary>
    private static string HostOf(string url)
    {
        try { return new Uri(url, UriKind.Absolute).Host; }
        catch { return url.Length > 48 ? url[..48] : url; }
    }

    /// <summary>断网恢复沿（方案书 v82）：网络恢复自动重连失败终态的当前台，静默自愈不打断用户操作；
    /// 退避账窗内不抢跑（既有重试节奏不动），回主线程泵再动会话。</summary>
    private void HandleNetRecovered()
    {
        _main.Post(() =>
        {
            // vc117 后台出声根治令：后台冻结期静默重连不发起（重连=重播内核=后台出声后门），回前台再续
            if (_isBackgrounded) return;
            var cur = _manager.Current;
            if (cur is null || cur.State != PlaybackState.Failed) return;
            if (!_manager.TryManualRetry(cur.CurrentChannel?.Id ?? string.Empty, out _)) return;
            PlayAt(_currentIndex); // 静默重连：无 Toast，起播走既有状态机
        });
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
            var entry = _healthBoard.HealthOf(ch.DbId); // vc8 旧预检链退役：读端上健康板（库账聚合+播放写穿，整改挂库主键）
            if (entry is null) continue;
            if (entry.Value.CheckedAtMs > bestAt) { bestAt = entry.Value.CheckedAtMs; best = entry.Value.State; }
        }
        return best == ChannelHealth.Unknown ? null : new FallbackQueueSource.FallbackHealthHint(best == ChannelHealth.Alive, bestAt);
    }

    private void SwitchToCurrent(string? pinUrl = null)
    {
        var ch = _channels[_currentIndex];
        WatchSeal(); // 观看时长记账（刀三）：换台即封上一段账（账本口径=真实观看时长）
        _lastVideoFrameAtMs = System.Environment.TickCount64; // #75：换台即续账，防旧台陈帧误触只出声兜底
        _surfaceAttachConfirmed = false; // 挂面守卫：换台清出画确认账，新台未见出画前守卫在班
        _surfaceGuardSinceMs = System.Environment.TickCount64;
        _attachTriesStateEdge = 0; _attachTriesShowPlayer = 0; _attachTriesTexture = 0; // 挂面守卫取证：换台重新计数
        _zeroFrameSinceMs = null; // vc160 刀②⑤：换台清首帧宽限账，新台重新起算
        _stallRebuildCount = 0;
        _silentReviveCount = 0; // 换台清静默续命账（新台重新起算，旧台续命账不带入）
        _videoW = 0; _videoH = 0; // 换台清视频宽高账（老板 2026-12-02 令）：新台探得前回落 16:9
        _gateDot = GateDotState.Accumulating; // 换台圆点回灰（攒流中），首帧到沿变绿
        _gateDotResetAtMs = System.Environment.TickCount64; // 残拍抑制闸起算（防抖窗内旧台残拍不翻绿）
        _drawnSourceUrl = null; _drawnObserveUrl = null; // 出画账换台清零（2026-12-09 老板令）：新台真出画实锤才回正播
        // 频道上下文由内核 Play 自取（每会话独享内核，双实例不共用上下文）
        if (_manager.Current is { } cur && cur.CurrentChannel?.Id == ch.Id)
        {
            // 同频道原地重起播（切回/点名源）静默口径（老板 2026-12-10 令）：多数时候有未播水，
            // 不铺遮罩不亮牌——画面保持最后一帧对帧续水，新流就绪回 Playing 自然接上；
            // 失败由失败终态沿接管（出过画保持最后一帧，未出画铺素底），不在此处抢铺
            if (pinUrl is null) cur.RebuildSameSource("切回"); // 同频道原地重起播（切回口径）
            else cur.SwitchToUrl(pinUrl); // 点名源（展开选源批）：同台在播直接切线
        }
        else
        {
            _manager.SwitchTo(ch, pinUrl, OnSwitchRejected); // 静默丢弃补信号（老板令 12-04）：端壳对账回写
            ShowLoading(ch);    // 真换台才亮牌（老板 2026-12-10 令）：切台瞬间同步铺遮罩，新台第一帧真出画才撤
        }
        ShowToast(ch.Name); // 信息条：台名顶条闪现（vc53 口径；节目单走底部节目条）
        // 节目单延后（老板 2026-12-11 令「出画必须稳」）：清场即时（旧台节目名不挂着说谎），
        // 拉取回调+回填渲染挪到 2.5 秒后——出画稳定窗内主线程减负，不与出画沿收尾动作抢主线程
        _epgSeq++;
        _epgNowTitle = null;
        _epgNextText = null;
        RefreshControlBarInfo();
        _main.PostDelayed(() =>
        {
            if (_currentIndex >= 0 && _channels.Count > 0 && _channels[_currentIndex].Id == ch.Id)
                RefreshEpg(ch); // 仍在原台才拉（快速连切旧台节目单作废）
        }, 2_500);
    }

    /// <summary>切台被静默丢弃的端壳对账（老板令 12-04）：索引回实播台+刷列表+信息条如实告知，
    /// 不让「正在看」说谎。映射未挂起（待 Ready 冲账）与正常投递不走此路。</summary>
    private void OnSwitchRejected(Channel rejected, string _)
    {
        _main.Post(() =>
        {
            // 切台被拒补收遮罩（老板 2026-12-10 令）：遮罩已切台瞬间同步铺，被拒即原台继续播，
            // 不收会空盖正播画面；换代作废旧牌，待撤旗一并清（终态遮罩不归帧节拍撤）
            _loadingSeq++;
            HideSwitchVeil();
            _veilAwaitingReveal = false;
            ReconcileCurrentIndex();
            var liveName = _manager?.Current?.CurrentChannel?.Name;
            ShowToast(liveName is null
                ? $"「{rejected.Name}」未收录"
                : $"「{rejected.Name}」未收录，仍在播 {liveName}");
        });
    }

    /// <summary>亮牌（老板 2026-12-10 令「切台瞬间同步铺」）：换台即铺遮罩，不再走 0.8 秒延迟亮——
    /// 三备修快后 0.8 秒窗口露残帧实锤；新台第一帧真出画才撤（VeilFrameTick 帧节拍）。
    /// 真机反馈批#16：文字亮到本台第一帧真出画才撤，期间带「约还需X秒出画」倒计时。</summary>
    private void ShowLoading(Channel ch)
    {
        _loadingSeq++;
        _veilChannelName = ch.Name;                       // #16：倒计时文案台名
        _switchAtMs = System.Environment.TickCount64;     // #16：出画耗时账起点（进指数均值）
        ShowSwitchVeil(); // 切台瞬间同步铺（老板令）：遮罩底即时不透明水墨深底，字样与倒计时随铺起跑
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
        UpdateVeilSuppression(); // 浮层透字治理（2026-12-09 反馈批）：抽屉开着切台时遮罩立即让位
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
            if (_loadingPanel.Visibility == ViewStates.Gone) return; // 遮罩已撤：倒计时随亡（让位隐形不撤账，倒计时照走）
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

    // —— 节目信息（2026-11-27 真机反馈第10条：底部节目单条已拆，只留控制条节目名行）———

    /// <summary>换台即刷新：后台拉官方节目单，只喂控制条节目名行（RefreshControlBarInfo）；
    /// 失败/映射外/无数据静默降级为只显画面时刻（vc53 RefreshEpg 同口径）。</summary>
    private void RefreshEpg(Channel ch)
    {
        int seq = ++_epgSeq;
        _epgNowTitle = null;
        _epgNextText = null;
        RefreshControlBarInfo();
        _ = Task.Run(() =>
        {
            (CntvEpgClient.Entry Now, List<CntvEpgClient.Entry> Next)? result = null;
            try { result = _epg.Fetch(ch.EpgKey); }
            catch { /* 官方接口失败按无数据，不硬造 */ }
            _main.Post(() =>
            {
                if (seq != _epgSeq) return; // 换台后旧节目单作废
                _epgNowTitle = result?.Now.Title;
                // vc113 对照原型（v24–v26 节目单口径）：接下来两条「HH:mm 节目名」，缺表降级不显
                // vc129 老板令（真机「换行断点切进节目名，生命树第8集被拆生/命树」实锤）：条目间改
                // 显式换行——每条节目独占一行，换行只落在条目边界，不再靠自然换行拆开节目名
                _epgNextText = result is { } r && r.Next.Count > 0
                    ? string.Join("\n", r.Next.Take(2).Select(e => $"{e.Start:HH:mm} {e.Title}"))
                    : null;
                RefreshControlBarInfo();
            });
        });
    }

    private void AttachSurfaceIfShown()
    {
        if (_onPlayerPage && _textureSurface is { } surface)
            _manager.Current?.AttachSurface(surface.Handle);
    }

    // —— 视频载体挂面（TextureView，真机反馈批#6 修） ————————————————

    // —— 手机版整改批（2026-11-27 真机令）：沉浸式/遮罩/画面等比 ————————————
    // 老板真机四图+口头反馈 19 条问题清单（projects/1967083/mobile-build/build/真机问题清单-手机版v1.md）。

    /// <summary>沉浸式全屏：收状态栏/导航栏，手势呼出（API 30+ InsetsController；低版本退 legacy 口径）。</summary>
    private void ApplyImmersive()
    {
        var win = Window;
        if (win is null) return;
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            var ctl = win.InsetsController;
            if (ctl is not null)
            {
                ctl.Hide(WindowInsets.Type.SystemBars());
                ctl.SystemBarsBehavior = (int)WindowInsetsControllerBehavior.ShowTransientBarsBySwipe;
            }
        }
        else
        {
            // legacy：SystemUiVisibility 已弃用但 minSdk 24 路径仍需
            var decor = win.DecorView;
            decor.SystemUiFlags = SystemUiFlags.HideNavigation | SystemUiFlags.ImmersiveSticky
                | SystemUiFlags.Fullscreen | SystemUiFlags.LayoutHideNavigation
                | SystemUiFlags.LayoutFullscreen;
        }
    }

    /// <summary>遮罩显收单点：抽屉或设置面板任一开着即亮（点遮罩空白处关闭，见 _scrim.Click）。</summary>
    private void UpdateScrim()
    {
        if (_scrim is null) return;
        bool need = _listOpen || _settingsPanelOpen;
        _scrim.Visibility = need ? ViewStates.Visible : ViewStates.Gone;
        UpdateEmptyPillSuppression(); // vc122 审查修（轻微）：有浮层在位时空态胶囊让位，不再透底压面板标题
        UpdatePersistentReadoutVisibility(); // vc153：列表/设置面板开关即重判常驻读数显隐
        UpdateVeilSuppression(); // 浮层透字治理（2026-12-09 反馈批）：抽屉/面板开合即重判换台遮罩让位
    }

    /// <summary>浮层透字治理（2026-12-09 反馈批「遮罩文字透过抽屉成重影」）＋残帧治理（2026-12-11 老板令
    /// 「打开列表页或设置页遮罩被顶掉，残留帧又会出现」）：换台遮罩底是不透明水墨，让位只藏文字——
    /// 底保留挡住 SurfaceView 旧帧（浮层透光水墨透出深底而非残帧），文字不透过面板成重影；
    /// 全收后仍在待出画则字回场；遮罩账与倒计时全程不动。</summary>
    private bool _veilSuppressed;
    private void UpdateVeilSuppression()
    {
        if (_loadingPanel is null) return;
        bool windowOpen = _listOpen || _settingsPanelOpen;
        if (windowOpen)
        {
            if (_loadingPanel.Visibility == ViewStates.Visible)
            {
                _loadingText.Visibility = ViewStates.Invisible; // 让位不撤账：底保留挡残帧，只藏文字
                _veilSuppressed = true;
            }
        }
        else if (_veilSuppressed)
        {
            _veilSuppressed = false;
            if (_veilAwaitingReveal)
                _loadingText.Visibility = _veilChannelName is null ? ViewStates.Gone : ViewStates.Visible; // 仍在待出画：字回场
        }
    }

    /// <summary>空态胶囊让位（vc122 审查修）：面板/抽屉/子页是透底水墨，空态胶囊垫在下面会透出来
    /// 压住面板标题——任一浮层在位即隐形让位，全收后若仍在失败态再按原口径亮相。</summary>
    private bool _emptyPillSuppressed;
    private bool _emptyPillDeferredByToast; // vc124：空态胶囊为提示胶囊让位中（提示胶囊收起后回场）
    private void UpdateEmptyPillSuppression()
    {
        bool windowOpen = _listOpen || _settingsPanelOpen
            || _diagOverlay is not null || _statsOverlay is not null
            || _advOverlay is not null || _advGearOverlay is not null || _licenseOverlay is not null;
        if (windowOpen)
        {
            if (_emptyPill.Visibility == ViewStates.Visible)
            {
                _emptyPill.Visibility = ViewStates.Invisible;
                _emptyPillSuppressed = true;
            }
        }
        else if (_emptyPillSuppressed)
        {
            _emptyPillSuppressed = false;
            // 失败终态静默化（老板令 2026-12-03 02:4x）：空态文案已拆，浮层收起不再回铺提示，
            // 终态画面口径与 Failed 分支一致（出过画保持最后一帧，未出过画维持素底）。
        }
    }

    private int _videoW; // 视频真实宽高（老板 2026-12-02 令接线）：内核探得即记账，换台清零回落 16:9
    private int _videoH;

    /// <summary>画面等比适配（vc183 口径对齐，老板 2026-12-02 令「看 183 源码对比清楚」）：竖屏满宽
    /// （高按比例，上下留边）、横屏满高（宽按比例外溢裁切）。底账用播放页实测尺寸（LayoutChange
    /// 落地即重算，vc183 同款治「启动早期无确定屏幕数据」）；真实比例优先（内核探得流宽高按真实比例），
    /// 未知回落 16:9。</summary>
    private void ApplyVideoAspect()
    {
        if (_videoView is null || _playerPage is null) return;
        ApplyVideoAspectCore(_playerPage.Width, _playerPage.Height);
    }

    /// <summary>转屏令 2026-12-04（去 1 秒延迟）：转屏回调瞬间播放页宽高仍是旧值，按显式视口立即定
    /// 画面几何，不等布局落地；布局落地后 LayoutChange 精修（幂等守卫防重复赋参）。</summary>
    private void ApplyVideoAspectCore(int w, int h)
    {
        if (_videoView is null || w <= 0 || h <= 0) return;
        double target = _videoW > 0 && _videoH > 0 ? (double)_videoW / _videoH : 16.0 / 9.0;
        double vw, vh;
        if (w >= h) { vh = h; vw = h * target; }   // 横屏：满高，宽按比例外溢（左右裁切）
        else { vw = w; vh = w / target; }          // 竖屏：满宽，高按比例（上下留边）
        // 布局风暴断根（云测 47190309682 ANR 实锤）：本方法挂 LayoutChange 回调，回调内无条件赋新
        // LayoutParameters=requestLayout during layout→置 LAYOUT_REQUIRED→下一拍 LayoutChange 必发
        // →vsync 级无限 relayout，主线程被灌满、输入 5 秒超时 ANR。尺寸未变不赋参，风暴断根。
        int tw = (int)vw, th = (int)vh;
        if (!(_videoView.LayoutParameters is FrameLayout.LayoutParams clp
              && clp.Width == tw && clp.Height == th
              && clp.Gravity == GravityFlags.Center))
        {
            _videoView.LayoutParameters = new FrameLayout.LayoutParams(tw, th)
            { Gravity = GravityFlags.Center };
        }
        PositionPersistentReadout(); // vc153：常驻读数黑区落位随画面区域变化重算（竖屏顶黑区/横屏左黑区）
    }

    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);
        if (hasFocus)
        {
            ApplyImmersive(); // 焦点回归（弹窗/切后台回来）重收系统栏
            ApplyVideoAspect();
        }
    }

    /// <summary>转屏不重启（v16 口径）：尺寸/方向变化时重排画面等比 + 重建控制条（竖横布局不同）。
    /// 走查令 2026-11-27：回调瞬间布局未完成（读到旧尺寸），布局落地后再兜底重算一次（D4）。</summary>
    public override void OnConfigurationChanged(Android.Content.Res.Configuration? newConfig)
    {
        base.OnConfigurationChanged(newConfig!);
        // 转屏令 2026-12-04（去 1 秒延迟）：回调瞬间 _playerPage 宽高还是旧值，旧口径会原样带回新方向。
        // DisplayMetrics 在转屏回调时已是新方向值，立即按新方向全屏视口定画面几何；布局落地后
        // LayoutChange 精修（幂等守卫防重复），Post 一拍保留作兜底。
        var dm = Resources!.DisplayMetrics!;
        ApplyVideoAspectCore(dm.WidthPixels, dm.HeightPixels);
        RebuildControlBar();
        ApplyListWidth(_channels); // 定宽令 2026-11-27：竖屏全屏/横屏 480dp，转屏即定（不依赖内容）
        if (_listOpen) ApplyListTopInset(); // vc124：转屏横竖胶囊挂法不同，列表开着即按新方向重算顶距
        PositionHud(); // vc110：指示条落位随转屏重算（竖屏顶部黑区/横屏右侧黑区）
        _main.Post(ApplyVideoAspect);
    }

    /// <summary>SurfaceTexture 就绪：自建 Surface 并补挂当前会话（首帧创建/回前台重建同路径）。</summary>
    private void OnTextureAvailable(SurfaceTexture texture)
    {
        _textureSurface?.Release();
        _textureSurface = new Surface(texture);
        _zeroFrameSinceMs = null; // vc160 刀②⑤：挂面清首帧宽限账（surface 重建宽限，出画重新起算）
        _surfaceAttachConfirmed = false; // 挂面守卫：新面未见出画，重新起算
        _surfaceGuardSinceMs = System.Environment.TickCount64;
        _attachTriesTexture++; // 挂面守卫取证：纹理沿挂面尝试计数
        AttachSurfaceIfShown();
    }

    /// <summary>SurfaceTexture 销毁：摘会话面并释放自建 Surface；返回 true 纹理随销毁释放。</summary>
    private bool OnTextureDestroyed()
    {
        _manager.Current?.DetachSurface();
        _textureSurface?.Release();
        _textureSurface = null;
        _surfaceAttachConfirmed = false; // 挂面守卫：面已不在，出画确认账清零
        return true;
    }

    /// <summary>纹理出画沿（2026-12-09 老板令「出画了才算正播明白吗」）：TextureView 合成器新帧就绪=
    /// 画面真出画的端上最终事实源。内核帧沿（帧节拍/首帧沿）在引擎在班、直出、预装接棒等路径上任何一环
    /// 失明，遮罩永挂、圆点滞灰、正播撒谎（真机 22:39 实锤：画面在渲染、水在涨、两沿全哑）——本沿在
    /// 合成器层兜底，三件事不再被内核沿绑架：①遮罩待撤即撤（真出画撤牌，与 VeilFrameTick 同口径）；
    /// ②出画闸圆点翻绿（红态走三拍恢复，与帧节拍同口径）；③在播源出画账（正播标记唯一事实源）。
    /// 回调在主线程（View 回调），账直接读写不落 Post。</summary>
    private void OnTextureFrameUpdated()
    {
        var now = System.Environment.TickCount64;
        if (now - _textureMarkAtMs < 100) return; // 节流：合成器每帧都喊，账 10Hz 足够
        _textureMarkAtMs = now;
        // ①遮罩撤牌：待撤旗在班=本台等真出画，纹理新帧即真出画（终态遮罩 _veilAwaitingReveal=false 不归此撤）
        if (_veilAwaitingReveal)
        {
            _veilAwaitingReveal = false;
            var elapsedMs = now - _switchAtMs;
            if (elapsedMs is > 200 and < 60_000)
                RevealEtaMs = RevealEtaMs * 0.7 + elapsedMs * 0.3; // 指数均值自校准（与 VeilFrameTick 同口径）
            HideSwitchVeil();
        }
        // ②圆点：真出画=输出面在班实锤。红态走连续三拍恢复（六条拍板令：画面恢复连续出帧自动翻回绿），
        //   非红态直接翻绿（与首帧沿同一事实源）
        if (_gateDot == GateDotState.Faulted)
        {
            if (++_gateDotRecoverStreak >= 3) { _gateDot = GateDotState.Opened; _gateDotRecoverStreak = 0; }
        }
        else
        {
            _gateDot = GateDotState.Opened;
            _gateDotRecoverStreak = 0;
        }
        _surfaceAttachConfirmed = true; // 挂面守卫：纹理在更新=输出面在班实锤
        // ③在播源出画账：会话当前源变了先摘正播（换源未出画期间不撒谎）；新源纹理持续出画满窗才记
        //   正播——防换源瞬间旧源残帧冒领（无缝接棒旧帧在途窗口）
        var url = _manager.Current?.CurrentEndpoint?.Url;
        if (url is null)
        {
            _drawnSourceUrl = null;
            _drawnObserveUrl = null;
            return;
        }
        if (url != _drawnObserveUrl)
        {
            _drawnObserveUrl = url;
            _drawnObserveAtMs = now;
            _drawnSourceUrl = null; // 换源沿：正播先摘，出画实锤再记（老板令：出画了才算正播）
        }
        else if (_drawnSourceUrl is null && now - _drawnObserveAtMs >= 800)
        {
            _drawnSourceUrl = url; // 新源持续出画 800ms=真出画实锤
        }
    }

    private sealed class TextureHook(MainActivity owner) : Java.Lang.Object, TextureView.ISurfaceTextureListener
    {
        public void OnSurfaceTextureAvailable(SurfaceTexture surface, int width, int height)
            => owner.OnTextureAvailable(surface);

        public bool OnSurfaceTextureDestroyed(SurfaceTexture surface) => owner.OnTextureDestroyed();

        public void OnSurfaceTextureSizeChanged(SurfaceTexture surface, int width, int height) { }

        public void OnSurfaceTextureUpdated(SurfaceTexture surface) => owner.OnTextureFrameUpdated();
    }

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

    /// <summary>静默重连归零重爬（老板 12-03 令「静默重连所有档位从最低画质开始，按各自档位逻辑重走升档」）：
    /// 重连=重装载=播放器实例重建。智能账档位归零（封顶/手动口径随源保留，冷静期账不白降），
    /// 并立即套最低档上限——内核记账跨实例重放，新播放器装载即有上限不裸奔；此后逐片爬升照旧过闸。</summary>
    private void ResetQualityRampForRebuild()
    {
        var url = _manager.Current?.CurrentEndpoint?.Url ?? "";
        if (url.Length == 0) return;
        if (_smartBitrates.TryGetValue(url, out var smart))
        {
            var manual = BitrateCaps.GetCap(url);
            int ceilingIdx = manual is { } cap
                ? BitrateCapLadder.AnchorStepIndexOf(cap)
                : BitrateCapLadder.Steps.Length - 1;
            smart.ResetForSourceLoad(ceilingIdx, holdOnly: manual is not null, SourceSteps());
        }
        _rampKey = null;         // 下次对账走归零重爬沿
        _bitrateCapKey = null;   // 泵强制重套
        ApplyKernelBitrateCap(BitrateCapLadder.Caps[0]);
    }

    /// <summary>画质泵（守卫泵 3 秒一拍内调）：换源对账 + 智能档信号喂账。
    /// 事前兆头=水位快跌/间歇断水（水位读数）与抖动疑点（帧判记账）；事后兜底=内核报错（WireVideoFault 沿）；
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

    /// <summary>画质档位弹层（操作栏入口，老板 2026-12-02 令）：智能+五档，点当前档反选回智能。</summary>
    private void ShowQualitySheet()
    {
        CloseQualitySheet(); // 窗口唯一令同口径：先收旧层
        try
        {
            var url = _manager.Current?.CurrentEndpoint?.Url ?? "";
            long? manual = url.Length > 0 ? BitrateCaps.GetCap(url) : null;
            var overlay = new FrameLayout(this) { Clickable = true };
            overlay.SetBackgroundColor(Color.Argb(140, 0, 0, 0)); // 遮罩：点即收层
            overlay.Click += (_, _) => CloseQualitySheet();

            var sheet = new LinearLayout(this) { Orientation = Orientation.Vertical };
            var sheetBg = new GradientDrawable();
            sheetBg.SetColor(InkTranslucency.PanelColor(this));
            sheetBg.SetCornerRadius(Dp(14));
            sheet.Background = sheetBg;
            int padSheet = Dp(20);
            sheet.SetPadding(padSheet, Dp(14), padSheet, Dp(18));

            var head = new TextView(this)
            {
                Text = manual is null ? $"画质：{BitrateCapLadder.SmartName}" : $"画质：{BitrateCapLadder.NameOf(manual)}",
                TextSize = UiScale.Item,
            };
            head.SetTextColor(InkTranslucency.TextPrimary(this));
            InkTranslucency.ApplyReadabilityShadow(head);
            sheet.AddView(head, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(6) });

            // 本源一路说明（画质九级台阶批）：源台阶探得≤1=该源只有一档画质，选档不改变画质
            var steps = SourceSteps();
            if (steps is { Length: <= 1 })
            {
                var lane = new TextView(this)
                {
                    Text = $"{BitrateCapLadder.SingleLaneName}：该源只有一档画质，选档不改变画质",
                    TextSize = UiScale.Item,
                };
                lane.SetTextColor(Color.ParseColor(InkTranslucency.TextSecondary));
                InkTranslucency.ApplyReadabilityShadow(lane);
                sheet.AddView(lane, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(2) });
            }

            View OptLine() => new View(this) { Background = new Android.Graphics.Drawables.ColorDrawable(Color.ParseColor(InkTranslucency.LineColor)) };
            sheet.AddView(OptLine(), new LinearLayout.LayoutParams(-1, Dp(1)) { TopMargin = Dp(6) });
            // 2026-12-02 老板令「全部落实：高度不够滚动条自动出现」：选项区包进封顶滚动容器——
            // 横屏矮高度时选项可滚可达、滚动条溢出期间常驻；封顶 55% 屏高（进阶调优档位弹层同口径），
            // 高度够不出现滚动、不够自动可滚，绝不允许选项显示不出来或点不到。
            int sheetMaxH = (int)(Resources!.DisplayMetrics!.HeightPixels * 0.55f);
            var optsScroll = new MaxHeightScrollView(this, sheetMaxH);
            var optsCol = new LinearLayout(this) { Orientation = Orientation.Vertical };
            // 选项：智能 + 五档；点当前档=反选回智能（老板令）
            var options = new List<(string Label, long? Cap, bool Selected)>();
            if (manual is null)
                options.Add(($"{BitrateCapLadder.SmartName}（当前）", null, true));
            else
                options.Add((BitrateCapLadder.SmartName, null, false));
            foreach (var cap in BitrateCapLadder.Caps)
                options.Add((manual == cap ? $"{BitrateCapLadder.NameOf(cap)}（当前）" : BitrateCapLadder.NameOf(cap), cap, manual == cap));
            foreach (var (label, cap, selected) in options)
            {
                var opt = new TextView(this) { Text = label, TextSize = UiScale.Item, Gravity = GravityFlags.CenterVertical };
                opt.SetPadding(Dp(16), Dp(14), Dp(16), Dp(14));
                opt.SetTextColor(selected
                    ? InkTranslucency.TextPrimary(this)
                    : Color.ParseColor(InkTranslucency.TextSecondary));
                var pill = new GradientDrawable();
                pill.SetCornerRadius(Dp(10));
                pill.SetColor(Color.Transparent);
                pill.SetStroke(Math.Max(1, UiScale.Px(1)), Color.Argb(selected ? 255 : InkTranslucency.HairlineAlpha,
                    InkTranslucency.StrokeR, InkTranslucency.StrokeG, InkTranslucency.StrokeB));
                opt.Background = pill;
                long? capVal = cap;
                opt.Click += (_, _) =>
                {
                    if (url.Length > 0)
                    {
                        bool deselect = manual == capVal; // 点当前档=反选回智能
                        BitrateCaps.SetCap(url, deselect ? null : capVal);
                        _bitrateCapKey = null; // 强制下一拍重查账套上限
                        ShowToast(deselect ? "画质：智能（默认）" : $"画质：{BitrateCapLadder.NameOf(capVal)}");
                    }
                    CloseQualitySheet();
                };
                optsCol.AddView(opt, new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(6) });
                optsCol.AddView(OptLine(), new LinearLayout.LayoutParams(-1, Dp(1)) { TopMargin = Dp(6) });
            }

            // 选项滚动区入弹层：标题钉顶，选项区封顶可滚（2026-12-02 老板令）
            optsScroll.AddView(optsCol, new FrameLayout.LayoutParams(-1, -2));
            sheet.AddView(optsScroll, new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(6) });

            overlay.AddView(sheet, new FrameLayout.LayoutParams(-1, -2)
            { Gravity = GravityFlags.Bottom, LeftMargin = Dp(12), RightMargin = Dp(12), BottomMargin = Dp(12) });
            _qualityOverlay = overlay;
            UpdatePersistentReadoutVisibility(); // 浮层开=常驻读数藏（vc153 同口径）
            _root.AddView(overlay, new FrameLayout.LayoutParams(-1, -1));
        }
        catch (Exception ex) { CrashNet.Record($"[画质] 档位弹层打开失败：{ex.Message}", detail: true); }
    }

    private FrameLayout? _qualityOverlay; // 画质档位弹层（窗口唯一令：独立层，返回键逐层收口）

    /// <summary>画质弹层纯关闭（幂等，重复调无害）。</summary>
    private void CloseQualitySheet()
    {
        if (_qualityOverlay is null) return;
        _root.RemoveView(_qualityOverlay);
        _qualityOverlay.Dispose();
        _qualityOverlay = null;
        UpdatePersistentReadoutVisibility(); // 浮层收=常驻读数回场重判
    }

    // —— 看门狗泵（会话层 Tick：缓冲超时/卡流自救） ——————————————————

    /// <summary>#75 音画同出兜底（2026-11-15 老板令，泵 3 秒节拍内调；vc66 重写治「画一直黑几秒后全线路不可达」）：
    /// 「音出画不出」=内核 READY 态视频断供/慢热。vc66 三修：
    /// ①零帧判定窗随真机出画耗时自校准（RevealEtaMs 指数均值×2，下限 20 秒）——慢热盒子不被死窗掐死重起，
    ///   画面在路上就被拦下重起是「画永远出不来」的第一根因（真机实锤：以前无守卫等得久但等得到）；
    /// ②遮罩挂起期（出画倒计时中）同样值守——音频先出视频死时立刻走递进，不再干等安全网掀盖露黑；
    /// ③计数只认用户换台与帧恢复归零（Buffering 过渡清账缺陷已修），2 次重建→切线路→线路走完强制进换源队列，
    ///   备源耗尽即全线路不可达终态（空态文案接管），全程递进不原地打转。
    /// vc160 刀②零帧守卫独立（老板 2026-11-29 20:31 拍板，真机「水位 20 秒不出画」修法）：
    /// ④开画闸未放行（StartupGateOpened=false）期间静默——攒流期黑屏是攒流本意，守卫不与开画闸赛跑，
    ///   修掉「守卫把攒流期黑屏当零帧断供抢跑重建」的口径脱节；
    /// ⑤从未出帧（_lastVideoFrameAtMs==0）不再无限静默——开画放行后起算首帧宽限窗（同 zeroWindowMs），
    ///   满窗才递进（原口径起播极早期直接 return=零帧盲区，真死源无人递进）；换台/Buffering 过渡/挂面三处清账。</summary>
    private void PumpAudioOnlyGuard()
    {
        // vc117 后台出声根治令（2026-11-28 老板拍板）：后台冻结期只出声兜底不发起——
        // 它的三条出路（同源重建/切线/换源）全都会重播内核，后台发起=后台出声后门。
        if (_isBackgrounded) return;
        // R2（两路评审·乙路）：内核 Dispose/重建竞态下会话可能停 Buffering/Reconnecting——
        // 原口径只认 Playing，此窗口守卫失明、「正在连接」蒙层常驻无人递进。放行两态，
        // 攒流期仍由开画闸让路（StartupGateOpened=false 静默），放行后走首帧宽限窗照常递进。
        if (_manager.Current is not { } cur
            || cur.State is not (PlaybackState.Playing or PlaybackState.Buffering or PlaybackState.Reconnecting)
            || cur.CurrentChannel is not { } ch)
        {
            return;
        }
        // vc160 刀②④：开画闸未放行=攒流期，黑屏是本意——守卫静默让路（开关关=回原口径）
        if (AdvancedTuning.KnifeZeroFrameGuard && !cur.StartupGateOpened) return;
        // 即时重连口径（老板 2026-12-10 令「不用等，即时静默重连，就重连当前源」）：零帧判定窗
        // 从 20 秒硬等改为 5 秒实锤窗（3 秒泵下一拍即动，重连本身静默、共享水照常叠）——
        // 原窗口给慢热让路的职责由开画闸（StartupGateOpened）与共享水叠水承担，不再用窗硬扛
        var zeroWindowMs = 5_000L;
        if (_lastVideoFrameAtMs != 0 && System.Environment.TickCount64 - _lastVideoFrameAtMs < zeroWindowMs)
        {
            // vc178 递进死锁根治：计数清账移到真帧到达处（WireFramePulse）——本守卫开火时「介入即重置」
            // _lastVideoFrameAtMs，此后 20 秒窗内每拍（3 秒泵）都命中本分支，vc176 基线场实锤把
            // 重建/水位闸计数自清回 0，「同源重建第 1 次」永远循环、永不升级切线路/换源
            // （备源只出声视频死被无限卡死 05:06–05:09 八连「第 1 次」）。
            return;
        }
        if (_lastVideoFrameAtMs == 0)
        {
            // vc160 刀②⑤：从未出帧=开画放行后的首帧宽限窗——满窗才递进，不再无限静默（零帧盲区根治）；
            // 开关关=回原口径（起播极早期直接 return，交起播期看门狗同窗兜底）
            if (!AdvancedTuning.KnifeZeroFrameGuard) return;
            _zeroFrameSinceMs ??= System.Environment.TickCount64;
            if (System.Environment.TickCount64 - _zeroFrameSinceMs.Value < zeroWindowMs) return;
        }
        _lastVideoFrameAtMs = System.Environment.TickCount64; // 介入即重置：3 秒泵不连发
        _zeroFrameSinceMs = null; // vc160 刀②⑤：递进即清宽限账，下一轮重新起算
        // 断粮快切刀整个摘除（12-11 老板令「不要冷却 等就是白等」）：冷却账已拆，
        // 零帧递进走既有即时静默重连→封顶强制换源链，源好不好判活说了算。
        // 水位闸摘引擎退场（老板 2026-12-04 拍板「无论水多水少必须过 AI 出」）：vc172 口径作废——
        // 零帧不再因「有货」摘引擎回直出；AI 在班让路（下两行），AI 不在班仍零帧交回源侧递进（重建/切线/换源）。
        // AI 推理在班让路（2138 班甲同源口径）：忙非死，宽限窗内静默等首帧/预热，不递进不清账。
        if (cur.Kernel is IVideoSinkDiagnostics diag && diag.EngineStageBusy) return;
        // 即时静默重连口径（老板 2026-12-10 令）：零帧实锤即重连当前源，不等窗不切线——
        // 重连期间共享水代理照常叠水，画面保持最后一帧对帧续水；重连 2 次仍零帧→强制换源队列
        // （热备存水整包对帧喂入，无缝换屏），备源耗尽即不可达终态（带原因上屏）。
        // 原递进链（重建 2 次封顶→切线路→强制换源）与 vc179 二刀随「即时重连」令整体退役。
        if (_stallRebuildCount < 2)
        {
            _stallRebuildCount++;
            CrashNet.Record($"[只出声兜底] 零帧实锤，立即静默重连当前源第 {_stallRebuildCount} 次（{ch.Name}）——即时重连口径");
            cur.RebuildSameSource("zero-frame instant");
        }
        else
        {
            CrashNet.Record($"[只出声兜底] 静默重连 2 次未救回，强制换源队列（{ch.Name}）——热备存水整包对帧喂入");
            _stallRebuildCount = 0;
            cur.ForceFailover("audio-only zero-frame");
        }
    }

    private string _lastWaterText = ""; // 上一拍页头第二行文案（水位+画面时刻）：读数不可靠期间保持显示，不闪归零（vc85 水位跟手令）

    // —— 开画闸三色圆点（老板 2026-12-02 定稿：接，列表页同款样式）——————
    // 灰=闸未开（攒流中）、绿=闸开（首帧已出）、红=异常（内核报错/会话失败，救回变绿）。
    // 挂所有显示实时水位的地方：页头水位行/沉浸常驻读数/控制条行3（Phone）、页头水位行/节目单条（TV）；
    // 诊断快照页为纯文本，以「开画闸：绿/灰/红」文字态呈现，不挂色点。
    private enum GateDotState { Accumulating, Opened, Faulted }
    private GateDotState _gateDot = GateDotState.Accumulating;
    // 换台圆点复位时刻（TickCount64）：防抖窗内旧会话残拍抑制闸的计时基准（0=从未换台，闸不生效）
    private long _gateDotResetAtMs;
    private string GateDotColor() => _gateDot switch
    {
        GateDotState.Opened => "#7ED182",  // 列表页同款绿
        GateDotState.Faulted => "#E97F7F", // 列表页同款红
        _ => InkTranslucency.DotIdleColor,   // 12-11 看不清令：改主题随动（列表页 2026-12-09 看得清令同口径，浅色白底浅灰点看不清）
    };

    /// <summary>水位文案挂圆点（列表页同款「●」+着色）：圆点占首字符，正文跟后（竖屏横排口径）。
    /// 横屏竖排不用此法——圆点改独立小圆点视图摆两列正中间（老板 12-02 令「放在两行中间」）。</summary>
    private Android.Text.ISpannable GateDotLine(string body)
    {
        var sp = new Android.Text.SpannableString($"● {body}");
        sp.SetSpan(new Android.Text.Style.ForegroundColorSpan(Android.Graphics.Color.ParseColor(GateDotColor())),
            0, 1, Android.Text.SpanTypes.ExclusiveInclusive);
        return sp;
    }
    private string? _epgNowTitle;       // 当前节目名：null=官方缺表降级（控制条只显画面时刻）
    private string? _epgNextText;       // 接下来两条「HH:mm 节目名 · …」（vc113 对照原型 v24–v26 节目单口径）

    /// <summary>当前画面水位读数单点（vc146 刀④起为车道/统计参考读数）：无会话按 0 计；读数不可靠（重接/换票/准备期）返回 null，各显示点自行保持上一拍。
    /// vc146 刀④起页头水位不再读此数（改读缓存层真实库存 MediaCache.CurrentAheadMs），本读数保留给水位稳闸与统计页。</summary>
    private long? BufferedMsNow()
    {
        var session = _manager.Current;
        if (session is null) return 0;
        return session.BufferedStockMs > 0 ? session.BufferedStockMs : (long?)null;
    }

    /// <summary>画面绝对时刻单点：现在−水位换算（源头延迟可标定），HH:mm:ss。</summary>
    private static string PictureClock(long bufferedMs) => DateTime.Now.AddMilliseconds(-bufferedMs).ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>保真水位读数单点（vc152 老板 2026-11-29 13:24 令「可以 覆盖不允许有缺口」——两截相加）：
    /// vc172 断粮白扔定案·刀一修正：本地内核无磁盘半截（DiskAheadMs 恒 null，IPlayer 契约），
    /// 旧实现把 WatermarkMs 当磁盘账与 BufferedMs 同源加两遍，水位虚高一倍、掩盖真实存货。
    /// 现只读内核窗口一截：实时水位=内核能直接播的秒数（BufferedStockMs）。防护：内核读不出
    /// （≤0）返回 null（显示层保持上一拍，不闪归零）。仅三处显示点（常驻读数/控制条/页头）读
    /// 此单点；水满判据/开画闸/补库存/水位稳闸/统计页内核参考读数口径一律不动。</summary>
    private long? FaithfulAheadMs()
    {
        var session = _manager.Current;
        if (session is null) return 0; // 无会话按 0 计（原口径）
        long kernel = Math.Max(0, session.BufferedStockMs); // 内核读不出按 0 计（IPlayer 契约：无数≠见底）
        if (kernel <= 0) return null; // 内核读不出：保持上一拍，不闪归零
        return SmoothAheadMs(session, kernel); // vc172 刀一：磁盘半截废除，不再同源加两遍
    }

    // 轻量滑动平均（老板令 12-02 21:57）：4 拍≈1 秒窗压毛刺，跳变不直接上屏；换会话（换台）清账重计
    private readonly long[] _aheadSmooth = new long[4];
    private int _aheadSmoothIdx;
    private int _aheadSmoothFill;
    private object? _aheadSmoothSession;

    private long SmoothAheadMs(object session, long kernelMs)
    {
        if (!ReferenceEquals(session, _aheadSmoothSession))
        {
            _aheadSmoothSession = session;
            _aheadSmoothIdx = 0;
            _aheadSmoothFill = 0;
        }
        _aheadSmooth[_aheadSmoothIdx] = kernelMs;
        _aheadSmoothIdx = (_aheadSmoothIdx + 1) % _aheadSmooth.Length;
        if (_aheadSmoothFill < _aheadSmooth.Length) _aheadSmoothFill++;
        long sum = 0;
        for (var i = 0; i < _aheadSmoothFill; i++) sum += _aheadSmooth[i];
        return sum / _aheadSmoothFill;
    }

    /// <summary>列表页头第二行（vc85 施工包5；vc146 刀④ 老板 2026-11-28 20:23 批「可以」）：「实时水位：XX秒 · 画面时刻：XX:XX:XX」。
    /// 实时水位=保真读数（vc152 两截相加：内核 BufferedMs+磁盘已灌段账，覆盖不允许有缺口）——
    /// 内核贴直播边缘播时 BufferedMs 常年 0、磁盘账才是大头，只读单截必漏报；vc146 刀④单读磁盘账
    /// 同样漏掉内核几秒，vc152 起三处显示点统一改读 FaithfulAheadMs 单点。
    /// 画面时刻=现在−水位换算的绝对时刻（源头延迟可标定），同一拍一并跟刷，两读数同源不错位。
    /// 读数不可靠（两截全读不出）保持上一拍显示，只有真没货才显 0。</summary>
    private void UpdateWaterLevel()
    {
        if (_waterLevelText is null) return;
        var session = _manager.Current;
        bool switched = !ReferenceEquals(session, _lastWaterSession); // 会话换代=切台（老板 2026-12-04 令：切台归零不算跳变，不吃「保持上一拍」的毛刺账）
        _lastWaterSession = session;
        long? aheadMs = FaithfulAheadMs(); // 保真读数单点（vc152 两截相加）
        if (switched)
        {
            // 切台瞬间：水位归零从新台重新涨（旧台读数不再挂屏）；画面时刻同拍归位到当前
            _lastHeadlineAheadMs = 0;
            if (aheadMs is null) aheadMs = 0;
        }
        else if (aheadMs is { } a) _lastHeadlineAheadMs = a;
        // 读不出≠没货：保持上一拍数值继续刷（圆点跟当前闸色、画面时刻跟钟走）——与控制条/常驻
        // 读数同口径（vc3 真机实锤：中断态页头整行冻结，画面时刻与控制条错位）；
        // 切台换代除外（上方归零口径）：新台从 0 起涨，不挂旧台账
        _lastWaterText = HeadlineLine(_lastHeadlineAheadMs ?? 0);
        _waterLevelText.TextFormatted = GateDotLine(_lastWaterText);
    }

    private long? _lastHeadlineAheadMs; // 页头读数上一拍（读不出续刷不归零；切台换代归零重涨）
    private object? _lastWaterSession;  // 水位显示上一拍所属会话（切台检测锚：会话引用换代即归零）

    /// <summary>页头第二行文案单点：实时水位（整秒）+ 画面时刻（现在−水位，HH:mm:ss）。</summary>
    private static string HeadlineLine(long bufferedMs) =>
        $"实时水位：{(int)Math.Round(bufferedMs / 1000.0)}秒 · 画面时刻：{PictureClock(bufferedMs)}";

    // —— 常驻读数（vc153 老板 2026-11-29 拍板定稿版6） ————————————————————
    // 沉浸播放页黑区常驻读数：文案「实时水位·23秒｜画面时刻·20时15分33秒」（「·」表标签与值、
    // 「｜」分隔两组、时间用时分秒汉字单位、不用全角冒号）；竖屏=顶部黑区水平居中一行、挖孔下方
    // 安全区；横屏=左侧黑区逐字竖排从上往下读（每字正向、数字两位一行成组）、垂直居中、全收黑区
    // 不压画面，字号自适应放不下缩字号/省略；显隐=仅沉浸播放显示，其它任何页面/浮层/胶囊/控制条
    // 唤起即隐藏，回到沉浸播放再显示；读数与页头/控制条同源同拍（vc152 起同读保真读数单点
    // FaithfulAheadMs 两截相加），读不出保持上一拍。

    private FrameLayout? _persistentReadout;  // 常驻读数容器（占黑区，挂 _playerPage，层级在视频上/控制条下）
    private TextView? _persistentReadoutText; // 读数文本（竖屏单行横排；横屏逐字竖排）
    private LinearLayout? _readoutColumns;    // 横屏两列容器（vc154 老板令：缩小字体+两列显示，竖排太长太挤）
    private LinearLayout? _readoutStack;      // vc15：外层竖排栈（圆点行+两列），圆点相对两列整体居中
    private TextView? _persistentReadoutText2; // 横屏第二列（竖屏隐藏；两列均分竖排行数）
    private View? _readoutDot;                // 横屏独立圆点（老板 12-04 令：绿点不挪留左侧黑区，色跟闸色；竖屏隐藏走行内字符点）
    private LinearLayout? _readoutLeft;       // 横屏左侧黑区容器（老板 12-04 令：绿点+画质；读数两列搬右侧后圆点留左）
    private TextView? _readoutQualityText;    // 横屏画质文本（孔区横排；竖屏走行内组）
    private View? _readoutHoleSpacer;         // 横屏挖孔占位（老板 12-05 令「孔作分隔符」：高度=挖孔径）
    private TextView? _readoutFpsText;        // 横屏帧率文本（孔区挖孔下方一行，带 FPS 后缀）
    private string _lastQuality = "";         // 画质上一拍（转屏重建用）
    private long? _lastReadoutAheadMs;        // 读数上一拍：读不出保持上一拍，不闪归零
    private bool _readoutLandscape;           // 当前竖排/横排模式（转屏切换重建文本）
    private long? _fpsWinStartMs;             // 实测帧率滑窗起点（老板 12-04 令「不要码率 要帧率FPS」：内核不报帧率时用实测账）
    private long _fpsWinLastTotal;            // 滑窗起点时的内核全量出帧计数（12-04 实锤：数 10Hz 节流拍把 25 帧源记成 8，改数帧不数拍）
    private float _measuredFps;               // 最近一窗实测帧率（换内核/会话清账，真实不虚标）

    /// <summary>常驻读数文案单点（定稿版6）：时间用时分秒汉字单位，不用全角冒号。</summary>
    private static string PersistentReadoutLine(long aheadMs) =>
        $"实时水位·{(int)Math.Round(aheadMs / 1000.0)}秒｜画面时刻·{DateTime.Now.AddMilliseconds(-aheadMs).ToString("HH'时'mm'分'ss'秒'", System.Globalization.CultureInfo.InvariantCulture)}";

    /// <summary>画质读数单点（老板 12-04 令「显示加工后画面」＋12-04 改口令「不要码率 要帧率FPS」）：
    /// 加工站真在产出（近 3 秒真出过帧，装载≠产出，每帧失败不虚挂）=加工后值——
    /// 加工产出=站实际输出尺寸（内核回写实际值，不用目标值冒充）、
    /// 合成产出=屏幕真实刷新率（「目标跟屏走，8K/165 也照追」）；
    /// 站空/关/异常/装载但无产出=源数据（解码器实际输出+源帧率，内核不报帧率时用 2 秒滑窗实测账，真实不虚标）；
    /// 真在产出带档位标记（文案由站侧给，如 1080P·25·S）；连源数据都拿不到才「—」。
    /// 逐秒跟刷由秒泵驱动，本函数只算当前一拍；任何异常不外溢（站口径）。</summary>
    private string QualityReadout()
    {
        try
        {
            // 摘引擎（2026-12-05 令）：常规版无引擎装配，读数恒走源数据口径——
            // 解码器实际输出+源帧率（内核不报帧率时用 2 秒滑窗实测账，真实不虚标）
            float? srcFps = (_processKernel as TaoLive.Kernel.Android.ExoPlayerKernel)?.SrcFrameRate;
            int w = _videoW, h = _videoH;
            // 实测优先（12-04 真机实锤：CCTV1 源自报帧率 8，实播 25 稳如水位 14 秒——元数据假值不虚标）：
            // 2 秒滑窗有账用实测账；实测未成形（起播头几秒）才用解码器自报值过渡
            float fps = _measuredFps > 0 ? _measuredFps : (srcFps ?? 0f);
            if (w <= 0 && fps <= 0) return "—";
            // 分辨率档按短边计（竖屏屏高 2400 不误标 4K；横竖屏同值，1080 屏恒 1080P）
            // 2026-12-10 老板令改口径：K 制按短边定档（1080→1K、1440→2K、2160→4K、4320→8K）；
            // 短边 <1080 仍按 P 制（888P/720P）
            string res = w > 0 ? ResLabel(Math.Max(w, h), Math.Min(w, h)) : "";
            string fr = fps > 0 ? ((int)Math.Round(fps)).ToString(System.Globalization.CultureInfo.InvariantCulture) + "FPS" : "";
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

    /// <summary>横屏竖排文本（定稿版6）：汉字/符号逐字一行、数字两位一行成组（23/20/15/33）；
    /// 空文案返回空串。</summary>
    private static string VerticalReadoutText(string line)
    {
        if (line.Length == 0) return "";
        var sb = new System.Text.StringBuilder();
        var digits = new System.Text.StringBuilder();
        void FlushDigits()
        {
            if (digits.Length == 0) return;
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(digits);
            digits.Clear();
        }
        foreach (var c in line)
        {
            if (char.IsAsciiDigit(c)) { digits.Append(c); continue; }
            FlushDigits();
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(c);
        }
        FlushDigits();
        return sb.ToString();
    }

    /// <summary>常驻读数构建：容器占黑区（几何见 PositionPersistentReadout），文本居中其内；
    /// 初始隐藏（仅沉浸播放显示）。</summary>
    private void BuildPersistentReadout()
    {
        _persistentReadout = new FrameLayout(this);
        // vc154 老板令（2026-11-29 真机「横屏太长、字体也没必要这么大」）：横屏改两列竖排——
        // 两列均分行数，列高减半；字号定档缩小不再撑满黑区。竖屏仍单列单行。
        _readoutColumns = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal,
        };
        _readoutColumns.SetGravity(GravityFlags.Center);
        _persistentReadoutText = new TextView(this)
        {
            Gravity = GravityFlags.Center,
        };
        _persistentReadoutText.SetTextColor(InkTranslucency.TextPrimary(this));
        InkTranslucency.ApplyReadabilityShadow(_persistentReadoutText);
        _readoutColumns.AddView(_persistentReadoutText, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        _persistentReadoutText2 = new TextView(this)
        {
            Gravity = GravityFlags.Center,
        };
        _persistentReadoutText2.SetTextColor(InkTranslucency.TextPrimary(this));
        InkTranslucency.ApplyReadabilityShadow(_persistentReadoutText2);
        var col2Lp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        col2Lp.LeftMargin = UiScale.Px(4); // 两列间距收窄（老板 12-02 令：横屏黑区窄，10dp→4dp 保两列都进黑区）
        // 老板 12-02 令「在两列的上面的中间」：圆点独立一行摆两列整体正上方、相对两列居中（vc15 纠偏，
        // 原误对齐第一列）；色跟闸色每拍同刷（SetReadoutText 横屏分支）。
        // vc15 尺寸对齐令（老板真机双截图实锤「大小一致吗」）：Px(10) 横屏只出 ~10 裸像素（PxScale 按
        // 首启短边计、横竖屏同值），竖屏「●」字符 Caption 墨迹实测 ~34 真机像素——差 3.4 倍。
        // 改 Dp(12) 物理 dp 直读（≈33px@2.75 密度），与竖屏绿点观感一致，随系统显示档跟缩。
        var dotBg = new Android.Graphics.Drawables.GradientDrawable();
        dotBg.SetShape(Android.Graphics.Drawables.ShapeType.Oval);
        dotBg.SetColor(Android.Graphics.Color.ParseColor(GateDotColor()));
        _readoutDot = new View(this) { Background = dotBg, Visibility = ViewStates.Gone };
        // 外层竖排栈：两列横排（圆点已挪左侧容器，老板 12-04 令「绿点不挪」）
        _readoutStack = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _readoutStack.SetGravity(GravityFlags.CenterHorizontal);
        // 横屏左侧黑区：绿点+画质竖排栈独立成块挂 _playerPage——读数两列整体搬右侧后，圆点留左侧
        //（老板 12-04 令「横屏把水位挪到右侧，但是绿点不挪」）；竖屏整块隐藏（圆点走行内字符点）。
        _readoutLeft = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _readoutLeft.SetGravity(GravityFlags.Center); // 横屏左黑区内水平+垂直居中（2026-12-04 六条拍板令「各自居中」，与右侧同款对称口径）
        var dotLp = new LinearLayout.LayoutParams(UiScale.Dp(12), UiScale.Dp(12));
        dotLp.BottomMargin = UiScale.Dp(3);
        _readoutLeft.AddView(_readoutDot, dotLp);
        _readoutQualityText = new TextView(this) { Gravity = GravityFlags.Center };
        _readoutQualityText.SetTextColor(InkTranslucency.TextPrimary(this));
        InkTranslucency.ApplyReadabilityShadow(_readoutQualityText);
        _readoutLeft.AddView(_readoutQualityText, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        // 挖孔占位（老板 2026-12-05 15:1x 令拍板「孔作分隔符」）：横屏左黑区=绿点行+画质行+挖孔+帧率行，
        // 占位高度=挖孔径（落位时灌，PositionPersistentReadout 横屏分支），竖屏随容器整块隐藏
        _readoutHoleSpacer = new View(this) { Visibility = ViewStates.Gone };
        _readoutLeft.AddView(_readoutHoleSpacer, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, 0));
        _readoutFpsText = new TextView(this) { Gravity = GravityFlags.Center };
        _readoutFpsText.SetTextColor(InkTranslucency.TextPrimary(this));
        InkTranslucency.ApplyReadabilityShadow(_readoutFpsText);
        _readoutLeft.AddView(_readoutFpsText, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        _readoutLeft.Visibility = ViewStates.Gone;
        _playerPage.AddView(_readoutLeft, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        _readoutStack.AddView(_readoutColumns, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        _readoutColumns.AddView(_persistentReadoutText2, col2Lp);
        _persistentReadoutText2.Visibility = ViewStates.Gone; // 竖屏单列
        _persistentReadout.AddView(_readoutStack, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        { Gravity = GravityFlags.Center });
        _persistentReadout.Visibility = ViewStates.Gone;
        _playerPage.AddView(_persistentReadout, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
    }

    /// <summary>常驻读数落位（挂 ApplyVideoAspect 同一钩子：画面区域变化/转屏即重算黑区几何）：
    /// 竖屏=顶部黑区（屏顶到画面上沿）水平居中一行，容器顶距让挖孔/状态栏安全区；横屏=左侧黑区
    /// （屏左到画面左沿）逐字竖排垂直居中，全收黑区不压画面。</summary>
    private void PositionPersistentReadout()
    {
        if (_persistentReadout is null || _playerPage is null) return;
        if (InPipMode && _pipReadoutPinnedWidth > 0) return; // 小窗期钉宽生效：不按小窗几何重设（防文字重排，真机反馈①二修）
        int w = _playerPage.Width, h = _playerPage.Height;
        if (w <= 0 || h <= 0) return;
        bool landscape = Resources!.Configuration!.Orientation == Android.Content.Res.Orientation.Landscape;
        if (landscape != _readoutLandscape)
        {
            _readoutLandscape = landscape;
            RebuildPersistentReadoutText(); // 竖排/横排文本随方向重建（上一拍读数保持，不闪空）
        }
        var lp = _persistentReadout.LayoutParameters as FrameLayout.LayoutParams
            ?? new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        float baseSp = UiScale.Item; // 基准字号走全应用文字档口径（sp），与控制条/页头同一套
        float baseLinePx = UiScale.TextLineHeight(this, baseSp); // 基准字号实测线高（px），缩放基准
        if (landscape)
        {
            // 横屏：容器=左侧黑区整条，文本垂直居中；无黑区兜底窄条贴屏左（不压画面）。
            // vc154 老板令「避开区域」：左内距让开挖孔/状态栏安全区（vc154 +8dp 呼吸边收窄 2dp——
            // 老板 12-02 令「水位显示往左一点」：横屏黑区窄，呼吸边挤占可视宽）。
            int videoLeft = _videoView is { } vv && vv.Left > 0 ? vv.Left : UiScale.Px(48);
            int safeLeft = 0;
            if (OperatingSystem.IsAndroidVersionAtLeast(30) && Window!.DecorView!.RootWindowInsets is { } insL)
                safeLeft = Math.Max(0, insL.GetInsets(WindowInsets.Type.DisplayCutout()).Left + UiScale.Px(2));
            // 右侧黑区（老板 12-04 令「水位挪到右侧」）：读数两列容器=画面右沿到屏右，贴右安全边
            int videoRight = _videoView is { } vvR && vvR.Right > 0 && vvR.Right < w ? vvR.Right : w - UiScale.Px(48);
            int safeRight = 0;
            if (OperatingSystem.IsAndroidVersionAtLeast(30) && Window!.DecorView!.RootWindowInsets is { } insR)
                safeRight = Math.Max(0, insR.GetInsets(WindowInsets.Type.DisplayCutout()).Right + UiScale.Px(2));
            lp.Width = Math.Max(0, w - videoRight);
            lp.Height = ViewGroup.LayoutParams.MatchParent;
            lp.Gravity = GravityFlags.Right;
            lp.LeftMargin = 0; lp.TopMargin = 0;
            // 布局风暴断根（同 ApplyVideoAspect）：SetPadding 恒发 requestLayout，值未变不调
            if (_persistentReadout.PaddingLeft != 0 || _persistentReadout.PaddingTop != 0
                || _persistentReadout.PaddingRight != safeRight || _persistentReadout.PaddingBottom != 0)
                _persistentReadout.SetPadding(0, 0, safeRight, 0);
            // 两列居右黑区正中（2026-12-04 六条拍板令「横屏左右黑区读数各自居中、两列配平，看着对称」：
            // 原贴右安全边改黑区内水平居中，与左侧圆点+画质同款居中口径，左右对称）
            if (_readoutStack is { } stackL && stackL.LayoutParameters is FrameLayout.LayoutParams stackLpL)
            {
                if (stackLpL.Gravity != (GravityFlags.CenterHorizontal | GravityFlags.CenterVertical))
                {
                    stackLpL.Gravity = GravityFlags.CenterHorizontal | GravityFlags.CenterVertical;
                    stackL.LayoutParameters = stackLpL;
                }
            }
            // 转屏回横屏：两行栈转回两列横排（竖屏两行竖排，老板 2026-12-05 令）；方向未变不动（防布局风暴）
            if (_readoutColumns is { } colsL && colsL.Orientation != Orientation.Horizontal)
                colsL.Orientation = Orientation.Horizontal;
            // 左侧黑区容器（绿点+画质，老板 12-04 令「绿点不挪」）：几何沿用原读数容器口径
            //（宽=画面左沿、贴左安全边、垂直居中）——样式效果原样保留，只换住客
            if (_readoutLeft is { } leftL && leftL.LayoutParameters is FrameLayout.LayoutParams llp)
            {
                if (llp.Width != videoLeft || llp.Gravity != GravityFlags.Left)
                {
                    llp.Width = videoLeft;
                    llp.Height = ViewGroup.LayoutParams.MatchParent;
                    llp.Gravity = GravityFlags.Left;
                    llp.LeftMargin = 0; llp.TopMargin = 0;
                    leftL.LayoutParameters = llp;
                }
                if (leftL.PaddingLeft != safeLeft || leftL.PaddingTop != 0
                    || leftL.PaddingRight != 0 || leftL.PaddingBottom != 0)
                    leftL.SetPadding(safeLeft, 0, 0, 0);
            }
            // 字号定档缩小（vc154 老板令「字体没必要这么大」）：0.7×基准，两列后仍放不下再缩，下限 9dp 物理字号
            if (_persistentReadoutText is { } tv)
            {
                int lines1 = string.IsNullOrEmpty(tv.Text) ? 1 : tv.Text.Split('\n').Length;
                int lines2 = _persistentReadoutText2 is { } t2 && !string.IsNullOrEmpty(t2.Text)
                    ? t2.Text.Split('\n').Length : 0;
                int linesPerCol = Math.Max(lines1, lines2);
                int availH = h - UiScale.Px(24);
                float fitScale = Math.Min(1f, (float)availH / Math.Max(linesPerCol, 1) / baseLinePx);
                float minScale = (float)UiScale.Dp(9) / baseLinePx;
                float targetScale = 0.7f; // 定档缩小：不再按行数撑满黑区
                float scale = Math.Max(Math.Min(targetScale, fitScale), minScale);
                float readoutSp = baseSp * scale; // 两列同值：TextSize 读出是 px、写入按 sp，禁止属性互拷（密度翻倍坑）
                tv.TextSize = readoutSp;
                if (_persistentReadoutText2 is { } t22) t22.TextSize = readoutSp;
                if (_readoutQualityText is { } qt) qt.TextSize = readoutSp; // 左侧画质同档（视觉一致）
                if (_readoutFpsText is { } ft) ft.TextSize = readoutSp; // 帧率行同档（孔区上下对称口径）
                // 挖孔占位灌高（老板 12-05 令「孔作分隔符」）：高度=挖孔径+上下呼吸边，无挖孔账=0（行距自然分隔）
                if (_readoutHoleSpacer is { } spL)
                {
                    var (_, _, holeD) = ReadHoleRect();
                    int spacerH = holeD > 0 ? holeD + UiScale.Px(8) : 0;
                    var slp = spL.LayoutParameters as LinearLayout.LayoutParams;
                    if (slp is { } && slp.Height != spacerH)
                    {
                        slp.Height = spacerH;
                        spL.LayoutParameters = slp;
                    }
                    spL.Visibility = spacerH > 0 ? ViewStates.Visible : ViewStates.Gone;
                    // 对孔对齐（老板 12-05 16:1x 令「读数跟胶囊同位、孔在正中」）：整栈平移——
                    // 竖向让占位正中落在挖孔中心（栈内容上下不等高，居中重力对不齐孔）；
                    // 横向让内容水平中心落在挖孔中心（原口径在左黑区内居中，黑区比孔带宽，
                    // 读数整体偏右、孔不在中间），贴屏钳 2dp 防宽行出屏（与胶囊包孔同款钳位）。
                    var leftStack = _readoutLeft;
                    if (leftStack is { } ls)
                        ls.Post(() =>
                        {
                            try
                            {
                                var (holeCx, holeCy, _) = ReadHoleRect();
                                if (holeCy <= 0 || spL.Visibility != ViewStates.Visible)
                                {
                                    if (ls.TranslationY != 0f) ls.TranslationY = 0;
                                    if (ls.TranslationX != 0f) ls.TranslationX = 0; // 无孔位账回容器内居中
                                    return;
                                }
                                int[] loc = new int[2];
                                spL.GetLocationOnScreen(loc);
                                int[] selfLoc = new int[2];
                                ls.GetLocationOnScreen(selfLoc);
                                float spacerCenter = loc[1] - selfLoc[1] + spL.Height / 2f; // 占位中心相对容器
                                float ty = holeCy - spacerCenter;
                                if (Math.Abs(ls.TranslationY - ty) >= 1f) ls.TranslationY = ty;
                                float contentW = 0; // 实际内容宽=最宽子行（钳位用真宽，不用容器宽）
                                for (int i = 0; i < ls.ChildCount; i++) contentW = Math.Max(contentW, ls.GetChildAt(i)!.Width);
                                float contentCxRel = ls.PaddingLeft + (ls.Width - ls.PaddingLeft - ls.PaddingRight) / 2f; // 内容中心相对容器左沿
                                float tx = holeCx - (selfLoc[0] - ls.TranslationX) - contentCxRel; // 内容中心平移到孔心
                                float minTx = UiScale.Px(2) - (contentCxRel - contentW / 2f); // 内容左沿钳 2dp
                                if (tx < minTx) tx = minTx;
                                if (Math.Abs(ls.TranslationX - tx) >= 1f) ls.TranslationX = tx;
                            }
                            catch { }
                        });
                }
            }
        }
        else
        {
            // 竖屏：容器=顶部黑区整条，两行读数水平垂直居中（老板 2026-12-05 令：画质上行、水位+时刻下行），
            // 顶距让挖孔/状态栏安全区（定稿：不碰挖孔）；列栈转竖排（横屏两列横排，转屏回位）
            int videoTop = _videoView is { } vv2 && vv2.Top > 0 ? vv2.Top : 0;
            int safeTop = SafeTopInset(0);
            lp.Width = ViewGroup.LayoutParams.MatchParent;
            lp.Height = videoTop > 0 ? videoTop : ViewGroup.LayoutParams.WrapContent;
            lp.Gravity = GravityFlags.Top | GravityFlags.CenterHorizontal;
            lp.LeftMargin = 0; lp.TopMargin = 0;
            // 布局风暴断根（同 ApplyVideoAspect）：SetPadding 恒发 requestLayout，值未变不调
            if (_persistentReadout.PaddingLeft != 0 || _persistentReadout.PaddingTop != safeTop
                || _persistentReadout.PaddingRight != 0 || _persistentReadout.PaddingBottom != 0)
                _persistentReadout.SetPadding(0, safeTop, 0, 0);
            // 竖屏两行：列栈内两行竖排（横屏两列横排，转屏回位）；_orientation 未变不动（防布局风暴）
            if (_readoutColumns is { } colsP && colsP.Orientation != Orientation.Vertical)
                colsP.Orientation = Orientation.Vertical;
            // 转回竖屏：两列恢复水平居中（横屏改贴左，转屏回位）；vc15 同步改外层栈
            if (_readoutStack is { } stackP && stackP.LayoutParameters is FrameLayout.LayoutParams stackLpP)
            {
                if (stackLpP.Gravity != (GravityFlags.CenterHorizontal | GravityFlags.CenterVertical))
                {
                    stackLpP.Gravity = GravityFlags.CenterHorizontal | GravityFlags.CenterVertical;
                    stackP.LayoutParameters = stackLpP;
                }
            }
            if (_persistentReadoutText is { } tv)
            {
                // 两行同档字号：按下行（水位+时刻，较长）测宽等比缩，下限 9dp，不换行不截断（老板 12-04 令口径）
                tv.TextSize = baseSp;
                if (_persistentReadoutText2 is { } t2p) t2p.TextSize = baseSp;
                string line1 = tv.Text ?? string.Empty;
                string line2 = _persistentReadoutText2 is { } t2m ? t2m.Text ?? string.Empty : string.Empty;
                string longLine = line2.Length > line1.Length ? line2 : line1;
                int availW = w - UiScale.Px(16); // 左右呼吸边
                if (availW > 0 && !string.IsNullOrEmpty(longLine))
                {
                    float textW = tv.Paint!.MeasureText(longLine);
                    if (textW > availW)
                    {
                        float minScaleP = (float)UiScale.Dp(9) / baseLinePx;
                        float fit = baseSp * Math.Max(minScaleP, availW / textW);
                        tv.TextSize = fit;
                        if (_persistentReadoutText2 is { } t2f) t2f.TextSize = fit;
                    }
                }
            }
        }
        // 布局风暴断根（同 ApplyVideoAspect）：参数逐项比对，未变不赋（赋新/重赋同对象均发 requestLayout）
        if (_persistentReadout.LayoutParameters is not FrameLayout.LayoutParams olp
            || olp.Width != lp.Width || olp.Height != lp.Height
            || olp.Gravity != lp.Gravity || olp.LeftMargin != lp.LeftMargin || olp.TopMargin != lp.TopMargin)
        {
            _persistentReadout.LayoutParameters = lp;
        }
        // vc156 挖孔覆盖可判定证据（老板令「不能计算判断有没有覆盖到」）：落位后实测读数列屏上左缘
        // vs 挖孔左安全区，重叠打 covered=true，走查脚本按此硬断言（无挖孔设备 cutout=0 恒不重叠）
        if (landscape && _readoutColumns is { } cols)
        {
            cols.Post(() =>
            {
                int[] loc = new int[2];
                cols.GetLocationOnScreen(loc);
                int cutL = 0;
                if (OperatingSystem.IsAndroidVersionAtLeast(30) && Window!.DecorView!.RootWindowInsets is { } insC)
                    cutL = Math.Max(0, insC.GetInsets(WindowInsets.Type.DisplayCutout()).Left);
                bool covered = loc[0] < cutL;
                Android.Util.Log.Info("TaoLiveReadout",
                    $"landscape colScreenLeft={loc[0]} cutoutLeftInset={cutL} covered={covered}");
            });
        }
    }

    /// <summary>常驻读数秒级跟刷（挂水位秒泵同一拍）：读保真读数单点 FaithfulAheadMs（vc152 两截相加，
    /// 页头/控制条同源同拍），读不出保持上一拍文案。</summary>
    private void UpdatePersistentReadout()
    {
        if (_persistentReadoutText is null) return;
        long? aheadMs = FaithfulAheadMs(); // 保真读数单点（vc152 两截相加，页头同口径）
        if (aheadMs is { } a) _lastReadoutAheadMs = a;
        // 读不出≠没货：保持上一拍数值继续刷（圆点跟当前闸色、画面时刻跟钟走）——与控制条
        // _lastCbAheadMs ?? 0 同口径（vc3 真机实锤：中断态常驻读数早退不重绘，圆点滞留绿、
        // 画面时刻冻结，控制条同拍已红，两处读数不一致）
        _lastQuality = QualityReadout(); // 画质逐拍算（老板 12-04 令：当前一秒是多少就多少）
        SetReadoutText(_lastQuality, PersistentReadoutLine(_lastReadoutAheadMs ?? 0));
    }

    /// <summary>读数文本单点（vc154 两列口径）：竖屏单行横排；横屏逐字竖排后按行数对半拆两列
    /// （前半列一、后半列二），单列够短时第二列隐藏。</summary>
    private void SetReadoutText(string quality, string line)
    {
        if (_persistentReadoutText is null) return;
        // 开画闸圆点（老板 2026-12-02 定稿）：常驻读数也挂——首字符圆点着三色，正文跟后
        if (!_readoutLandscape)
        {
            // 竖屏两行（老板 2026-12-05 令）：上行=画质（带闸色圆点），下行=实时水位+画面时刻；
            // 两行在顶部黑区水平垂直居中（落位见 PositionPersistentReadout 竖屏分支：列栈转竖排）
            _persistentReadoutText.TextFormatted = GateDotLine(quality);
            if (_persistentReadoutText2 is { } t2)
            {
                t2.TextFormatted = new Java.Lang.String(line); // 下行不带圆点（圆点跟画质行走）
                t2.Visibility = ViewStates.Visible;
            }
            if (_readoutDot is { } dotP) dotP.Visibility = ViewStates.Gone; // 竖屏走行内字符点，独立圆点隐藏
            if (_readoutLeft is { } leftP) leftP.Visibility = ViewStates.Gone; // 竖屏左侧容器整块隐藏
            return;
        }
        // 横屏（老板 12-05 15:1x 令拍板）：左黑区孔区=绿点行（上一行）+画质行（如 1.5K）+挖孔（分隔符）+
        // 帧率行（如 25FPS，全帧率带字样）；右黑区水位/画面时刻两列照旧（老板令「留着啊 那是在右侧的又不影响」）。
        // 画质串口径「分辨率·帧率FPS·档位」，按「·」拆：首段=画质行、次段=帧率行（已带 FPS）、档位由绿点色承载。
        if (_readoutLeft is { } leftL)
        {
            leftL.Visibility = ViewStates.Visible;
            if (_readoutDot is { } dot)
            {
                if (dot.Background is Android.Graphics.Drawables.GradientDrawable bg)
                    bg.SetColor(Android.Graphics.Color.ParseColor(GateDotColor()));
                dot.Visibility = ViewStates.Visible;
            }
            string[] qParts = quality.Split('·');
            if (_readoutQualityText is { } qt) qt.Text = qParts.Length > 0 ? qParts[0] : "";
            if (_readoutFpsText is { } ft) ft.Text = qParts.Length > 1 ? qParts[1] : "";
        }
        string[] groups = line.Split('｜');
        _persistentReadoutText.Text = VerticalReadoutText(groups.Length > 0 ? groups[0] : "");
        if (_persistentReadoutText2 is { } col2)
        {
            col2.Text = groups.Length > 1 ? VerticalReadoutText(groups[1]) : "";
            col2.Visibility = groups.Length > 1 ? ViewStates.Visible : ViewStates.Gone;
        }
    }

    /// <summary>常驻读数竖排/横排文本重建（转屏切换点）：按当前模式重排上一拍读数。</summary>
    private void RebuildPersistentReadoutText()
    {
        if (_persistentReadoutText is null) return;
        string line = _lastReadoutAheadMs is { } ms ? PersistentReadoutLine(ms) : "";
        SetReadoutText(_lastQuality, line);
    }

    /// <summary>常驻读数显隐单点（vc153 定稿口径）：仅沉浸播放显示——列表/设置面板/各浮层/提示胶囊/
    /// 控制条任一在位即藏，回到沉浸播放再显示。各显隐钩子处调用（ShowList/ShowPlayer/控制条显收/
    /// 胶囊显收/浮层开关），秒泵每拍兜底重判。</summary>
    private void UpdatePersistentReadoutVisibility()
    {
        if (_persistentReadout is null) return;
        bool toastUp = _toast is { } t && t.Visibility == ViewStates.Visible;
        bool immersive = _onPlayerPage && !_listOpen && !_settingsPanelOpen
            && _diagOverlay is null && _statsOverlay is null
            && _advOverlay is null && _advGearOverlay is null && _licenseOverlay is null
            && _confirmOverlay is null
            && !_controlBarShown && !toastUp
            && !InPipMode // 老板 2026-12-05 17:4x 令：读数跟随画中画按钮——进小窗按钮随控制条收起，左右读数（左画质/右水位）全藏，退出小窗回场；全屏口径不变
            && !_pipReadoutHidden; // 过小即隐（老板 2026-12-05 拍板）：小窗窄到看不清整块藏，退出小窗回场
        _persistentReadout.Visibility = immersive ? ViewStates.Visible : ViewStates.Gone;
        // 左侧容器（绿点+画质）跟读数同显隐，且仅横屏（竖屏圆点走行内字符点，容器整块隐藏）
        if (_readoutLeft is { } rl) rl.Visibility = immersive && _readoutLandscape ? ViewStates.Visible : ViewStates.Gone;
    }


    /// <summary>控制条节目名行跟刷（2026-11-27 真机反馈第10条：底部节目单条已拆，节目名+画面时刻走控制条）。</summary>
    private void UpdateEpgClock() => RefreshControlBarInfo();

    private bool _waterPumpRunning;
    private long? _stableSinceMs; // 水位连续高于 15 秒线的起算点（TickCount64 口径）

    /// <summary>水位稳判据（老板放行口径 2026-11-17 定稿）：连续 15 秒 &gt; 15 秒线——线与窗都是 15 秒，一把尺。</summary>
    private const long WaterStableLineMs = 15_000;
    private const long WaterStableWindowMs = 15_000;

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

    /// <summary>水位独立秒泵（vc85 水位跟手令，老板拍板「每秒都能看到最新变化」）：
    /// 从 3 秒自救泵摘出，1 秒一拍跟刷水位；只在抽屉开着时干活，收抽屉空转一拍即歇。
    /// vc86：同一拍驱动水位稳闸（放行口径），UI 与车道读同一把尺。
    /// 停泵跟自救泵同一旗（OnDestroy 后不泄漏）。
    /// vc160 刀③水位监听常驻（老板 2026-11-29 20:31 拍板）：拍频 1 秒→250ms——帧判器（刀④）按
    /// 250ms 拍评估帧停/卡顿，水位读数随拍常驻；UI 刷新仍 1 秒节流（_waterPumpBeats 计数 %4），
    /// 读写分离：读（DiskAheadMs 无锁快照/帧判评估）每拍走，写（UI 文案/稳闸账）1 秒拍不动。
    /// UpdateWaterStable 保留 1 秒拍口径（稳闸窗=15 秒，拍频不变口径不变）。</summary>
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
                PumpFrameJudge(); // vc160 刀④：250ms 拍评估帧停/卡顿（开关关=静默）
                // 老板令 12-02 21:57「读数跟 250ms 泵同步更新」：页头/常驻读数每拍跟刷，
                // 1 秒节流（vc160 刀③ %4）废除；轻量滑动平均压毛刺（FaithfulAheadMs 单点）。
                if (_listOpen)
                {
                    UpdateWaterLevel();
                    (_list.Adapter as ChannelListAdapter)?.RefreshHighlightIfNeeded(); // 在播源高亮实时跟刷（老板 2026-12-04 令：列表开着必须实时反选并保持）
                }
                UpdatePersistentReadout(); // 常驻读数随拍跟刷（与页头同源同拍）
                UpdatePersistentReadoutVisibility(); // 显隐每拍兜底重判（浮层开关漏钩时一拍内回正）
                if (_waterPumpBeats % 4 == 0) // 1 秒拍：稳闸账/节目钟/热备打点（非读数，拍频不变）
                {
                    UpdateWaterStable(); // vc86：每拍驱动放行闸（在 UI 刷数之前，车道先知稳不稳）
                    if (!_listOpen) UpdateEpgClock(); // 控制条节目名行秒级跟刷（2026-11-27 第10条：底部节目单条已拆）
                    PumpStandbyWater(); // vc160 刀③：热备 1 秒拍读数（状态变化才打点）
                    PumpCellularAssist(); // 多源叠加加速：蜂窝辅助按水位档出手/退下（定稿条 3，手机专属）
                    ProbeGateDot(); // 出画像素探针：三条沿全哑的最后事实源（2026-12-09 老板令「播放页的点没绿」）
                }
                PumpWater();
            }, 250);
        }
    }

    private long _waterPumpBeats; // vc160 刀③：水位泵拍计数（%4=1 秒节流拍）

    // —— 出画像素探针（2026-12-09 老板令「播放页的点没绿」）——————————————————
    // 首帧沿/纹理沿/帧节拍沿在个别真机上可能全哑而画面在走（22:52 实锤：画面已出、水位25秒、圆点滞灰）。
    // 探针是端上最终事实源：闸未开（攒流灰）期间每秒取一帧在屏位图降采样签名，连续两拍内容不同=
    // 帧在流=真出画，圆点翻绿停探；遮罩待撤一并撤牌（与 VeilFrameTick 同口径）。画面冻结不误翻：
    // 内容不变签名相同，攒流灰保持，交给守卫/失败终态接管。取帧失败放行（探针是兜底不是闸）。
    private long? _probeLastSig;
    private int _probeDiffStreak;

    private void ProbeGateDot()
    {
        if (_gateDot != GateDotState.Accumulating) { _probeLastSig = null; _probeDiffStreak = 0; return; }
        long? sig = SampleScreenSignature();
        if (sig is null) return;
        bool changed = _probeLastSig is { } prev && prev != sig;
        _probeDiffStreak = changed ? _probeDiffStreak + 1 : 0;
        _probeLastSig = sig;
        if (_probeDiffStreak < 2) return;
        _gateDot = GateDotState.Opened; // 连续两拍画面在变=帧在流=真出画实锤
        _probeLastSig = null;
        _probeDiffStreak = 0;
        if (!_veilAwaitingReveal) return;
        _veilAwaitingReveal = false;
        var elapsedMs = System.Environment.TickCount64 - _switchAtMs;
        if (elapsedMs is > 200 and < 60_000)
            RevealEtaMs = RevealEtaMs * 0.7 + elapsedMs * 0.3; // 指数均值自校准（与 VeilFrameTick 同口径）
        HideSwitchVeil();
    }

    /// <summary>在屏帧签名（探针用）：取 TextureView 当前帧缩到 16×16 逐像素折 FNV 签名
    /// （ContentCertify 在屏取帧同款像素访问）。空图/异常返回 null 放行。</summary>
    private long? SampleScreenSignature()
    {
        try
        {
            using var bmp = _videoView.Bitmap;
            if (bmp is null || bmp.Width <= 0 || bmp.Height <= 0) return null;
            using var small = Android.Graphics.Bitmap.CreateScaledBitmap(bmp, 16, 16, false);
            if (small is null) return null;
            var pixels = new int[256];
            small.GetPixels(pixels, 0, 16, 0, 0, 16, 16);
            long h = 1469598103934665603L;
            foreach (var p in pixels)
            {
                int gray = (((p >> 16) & 0xFF) * 299 + ((p >> 8) & 0xFF) * 587 + (p & 0xFF) * 114) / 1000;
                h = (h ^ gray) * 1099511628211L;
            }
            return h;
        }
        catch { return null; }
    }

    /// <summary>蜂窝辅助泵（多源叠加加速定稿条 3，手机专属）：水位秒泵同一拍喂水位账，
    /// 按「供水不足出手 / WiFi 缓过来退下」滞回口径驱动。无蜂窝能力整条链路旁路（兼容性）。</summary>
    private void PumpCellularAssist()
    {
        if (_cellularAssist is null) return;
        var session = _manager.Current;
        _cellularAssist.OnWaterSample(FaithfulAheadMs(), session?.State == PlaybackState.Playing);
    }

    private CellularAssist? _cellularAssist; // 蜂窝辅助（手机专属；OnCreate 建，进程级一份）

    /// <summary>计量网判定（保水按网络类型，老板 12-06 令）：ConnectivityManager 判按流量计费网络；
    /// 读不出按计量走——宁可不保水，不偷跑用户流量。</summary>
    private bool IsMeteredNetwork()
    {
        try
        {
            var cm = (Android.Net.ConnectivityManager?)GetSystemService(Context.ConnectivityService);
            return cm?.IsActiveNetworkMetered ?? true;
        }
        catch { return true; }
    }

    /// <summary>在屏取帧（内容认证钩子）：TextureView 当前画面归一 64 宽灰度账；取不到返回 null 放行。</summary>
    private ContentCertify.GrayFrame? CaptureScreenFrame()
    {
        using var bmp = _videoView.Bitmap;   // GetBitmap 拷贝帧，用完即弃
        return NormalizeCertifyFrame(bmp);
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

    /// <summary>热备水位读数（vc160 刀③每会话读数；vc172 刀一连带改口）：热备攒流内核的窗口存货快照，
    /// 1 秒拍读一次；只在状态变化（null→有值/有值→null/跨热切就绪线）时打点，不刷屏。读数本身
    /// 无副作用（无锁快照），攒流进度对账走运行台账。DiskAheadMs 改 null 后改读 BufferedMs——
    /// 热备攒水攒的就是内核窗口，语义等价。</summary>
    private long? _lastStandbyBufferedMs;

    private void PumpStandbyWater()
    {
        var standby = _manager.Standby;
        long? stock = standby?.BufferedStockMs; // vc172 刀一：热备攒水=攒内核窗口（DiskAheadMs 已按契约恒 null）
        if (stock == _lastStandbyBufferedMs) return;
        bool wasReady = _lastStandbyBufferedMs is { } v && v >= 7_000; // 热切就绪线=开画闸 7 秒口径
        bool nowReady = stock is { } d && d >= 7_000;
        _lastStandbyBufferedMs = stock;
        if (standby is not { } s) return; // 热备撤位：账已更新，不打点
        // 日志瘦身令 2026-12-03/2026-12-06：只保留「跌出热切就绪线」异常沿，跨线正常进展不落账
        if (wasReady && !nowReady)
            CrashNet.Record($"[热备水位] {s.CurrentChannel?.Name ?? "?"} 内核窗口 {(stock is { } d2 ? $"{d2 / 1000}s" : "未换代")}，跌出热切就绪线");
    }

    /// <summary>帧判器泵内评估（vc160 刀④）：250ms 拍驱动，判停/卡顿走预防性介入通道。</summary>
    private void PumpFrameJudge()
    {
        if (!AdvancedTuning.KnifeFrameJudge) return;
        if (_frameJudge is not { } judge || judge.Suspended) return;
        var verdict = judge.Evaluate();
        if (verdict == FrameStopJudge.Verdict.None) return;
        var cur = _manager.Current;
        if (cur is null || cur.State != PlaybackState.Playing) return;
        if (verdict == FrameStopJudge.Verdict.FrameStop)
        {
            // 介入判据（宁拖勿黑）：当前台水位 ≥ 处理耗时+2 秒余量才动手，估不准按不够——
            // 水不够=介入也黑，交既有看门狗/只出声兜底按原口径走
            long? water = FaithfulAheadMs();
            if (!FrameStopJudge.WaterOk(water, FrameStopJudge.ProcessingMs)) return;
            CrashNet.Record($"[帧判] 帧停坐实（水位 {water / 1000}s 够介入），停滞记账+唤醒灌水器补货（{cur.CurrentChannel?.Name ?? "?"}）");
            cur.NotifyVideoStall(); // 复用预防性介入通道：窗内满 2 次预防换线
            judge.Latch(); // 2026-12-13 卡死定因修复：介入真正执行才落闩（被水位闸拦下不闩，下拍重评）
            // 补货唤醒口随旧缓存器退役（M3 删码）：灌水节奏归缓存层 CacheFiller 自主调度
        }
        else // Stutter：慢帧流记账（90 秒窗满 3 次预防换线，既有口径）
        {
            CrashNet.Record($"[帧判] 卡顿坐实（2 秒窗×3 连续偏离），平稳疑点记账（{cur.CurrentChannel?.Name ?? "?"}）");
            cur.NotifySmoothnessSuspect();
            _smartBitrate?.OnJitter(System.Environment.TickCount64); // 智能档事前兆头：抖动提前降档（接线4）
        }
    }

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
                PumpSurfaceGuard(); // 挂面守卫（2026-12-09 反馈批「出音不出画」自愈）：起播满窗未见出画即补挂输出面
                PumpBitrateCap(); // 画质档位（接线4）：换源对账+智能档信号喂账（3 秒拍同口径）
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

    /// <summary>挂面守卫（2026-12-09 反馈批「出音不出画」自愈兜底，3 秒泵节拍内调）：
    /// 会话在播、输出面在手、人在播放页，起播满 10 秒仍未见出画（帧节拍/首帧沿均未确认）→ 补挂输出面。
    /// 两树渲染路径逐字节一致、静态对比无法定位根因——真机最可疑=挂面沿丢失（ShowPlayer/OnTextureAvailable
    /// 两个挂面点抢在会话存在之前挂空后无人补）。补挂幂等（AttachSurface 重复调无害），自愈+台账落账双收；
    /// 补挂后重新起算，仍未出画 10 秒后再补，不连发；真零帧断供仍交只出声兜底递进，本守卫不掺和。</summary>
    private void PumpSurfaceGuard()
    {
        if (_surfaceAttachConfirmed) return;
        if (_isBackgrounded) return;
        if (!_onPlayerPage || _textureSurface is null) return;
        if (_manager.Current is not { } cur
            || cur.State is not (PlaybackState.Playing or PlaybackState.Buffering)
            || cur.CurrentChannel is null) return;
        if (System.Environment.TickCount64 - _surfaceGuardSinceMs < 10_000) return;
        _surfaceGuardSinceMs = System.Environment.TickCount64;
        CrashNet.Record($"[挂面守卫] 起播未见出画，补挂输出面（出音不出画自愈）台={cur.CurrentChannel?.Name} 会话={cur.State} 挂面沿计数 状态沿={_attachTriesStateEdge} 显面={_attachTriesShowPlayer} 纹理={_attachTriesTexture}");
        AttachSurfaceIfShown();
    }

    // —— 系统返回手势兜底（vc142 老板令「任何页面 系统的返回手势都应该可以回到上一级或者关闭」：
    //    子级回上一级、顶级关闭。按浮层栈从上到下逐级收口，与 OnKeyDown 遥控器口径同构） ——
    // vc145 老板令（2026-11-28「关闭顶级和返回上一级为什么要画两次」）：预测式返回已整体摘除
    // （清单 enableOnBackInvokedCallback=false），手势返回回落 OnBackPressed/KEYCODE_BACK 原路——
    // 滑一次=关层/回上级，画两次只留给系统退出。逐层收口统一走 HandleBackLayered。

    /// <summary>返回逐层收口（浮层栈从上到下）：有子级接住返回并回上一级=true；顶级=false 落横竖屏口径。</summary>
    private bool HandleBackLayered()
    {
        // ① 自绘确认框（最上层小浮层）：返回=取消收框
        if (_confirmOverlay is not null) { CloseConfirmOverlay(); return true; }
        // ①' 画质档位弹层：返回=收层回播放（接线4 操作栏入口）
        if (_qualityOverlay is not null) { CloseQualitySheet(); return true; }
        // ② 进阶调优档位弹层：子级回上一级（收弹层回进阶调优页）
        if (_advGearOverlay is not null) { CloseAdvGearSheetOnly(); ShowAdvancedTuningPanel(); return true; }
        // ③~⑥ 各全屏子页：回设置页（关闭即上一级）
        if (_advOverlay is not null) { CloseAdvancedPanel(); return true; }
        if (_diagOverlay is not null) { CloseDiagPanel(); return true; }
        if (_statsOverlay is not null) { CloseStatsPanel(); return true; }
        if (_licenseOverlay is not null) { CloseLicensePanel(); return true; }
        // ⑦ 设置面板：收面板回播放页
        if (_settingsPanelOpen) { CloseSettingsPanel(); return true; }
        // ⑧ 频道抽屉：排序中=取消复原；普通=收抽屉
        if (_sortMode) { HandleSortKey(Keycode.Back); return true; }
        if (_listOpen) { ExitOrCollapseList(); return true; }
        return false;
    }

    // CA1422：OnBackPressed 在 API 33+ 标记过时（预测性返回手势），本项目 minSdk<33 且未接
    // OnBackPressedDispatcher，override 仍是全机型统一兜底口径——显式压警（零警告出包硬门禁）。
    // vc145：清单已关 enableOnBackInvokedCallback，系统忽略 OnBackInvokedCallback、不跑预测式
    // 返回动画，手势回落本 override 原路——滑一次=关层/回上级，画两次只留给系统退出。
#pragma warning disable CA1422
    public override void OnBackPressed()
    {
        if (HandleBackLayered()) return;
        bool landscape = Resources!.Configuration!.Orientation == Android.Content.Res.Orientation.Landscape;
        if (landscape)
        {
            if (_orientationLocked) return; // vc136 修（老板 15:45 报「锁定没起作用」）：锁定时返回键不退竖屏——锁优先于返回转向，翻向即破锁
            RequestedOrientation = ScreenOrientation.SensorPortrait; // 横屏退全屏回竖屏（vc116⑭ 去提示弹条）
        }
        else
        {
            ExitOrCollapseList(); // 竖屏顶级：停播攒流退后台
        }
    }
#pragma warning restore CA1422

    // —— 遥控器键位（vc53 交互口径 + 2.0 频道号直达：菜单呼/收抽屉、上下换台、左右切页签、确认收藏） ——

    public override bool OnKeyDown([GeneratedEnum] Keycode keyCode, KeyEvent? e)
    {
        // TCL 设置键厂商码（真机实测 4077）：单击呼出软件设置面板（老板令 2026-11-15 #18：长按直达系统设置已删）。
        // 单击在 KeyUp 分流，这里只消费按键。
        if ((int)keyCode == 4077)
        {
            return true;
        }

        // vc112：退出确认弹窗已整删（返回=停播攒流退后台），无弹窗按键接管

        // vc142 老板令：自绘确认框开着时，返回/菜单=取消收框；其余键不穿透，防误触底层键位
        if (_confirmOverlay is not null)
        {
            if (keyCode is Keycode.Back or Keycode.Menu or Keycode.Escape) CloseConfirmOverlay();
            return true;
        }

        // vc117 令12：档位弹层与底层页互斥——弹层开着时底层进阶调优页已收，须独立接住：
        // 返回/菜单=收弹层回进阶调优页；其余键不穿透，防误触底层键位
        if (_advGearOverlay != null)
        {
            if (keyCode is Keycode.Back or Keycode.Menu)
            {
                CloseAdvGearSheetOnly();
                ShowAdvancedTuningPanel();
            }
            return true;
        }

        // 进阶调优面板：返回/菜单=关闭；确认=点当前行；
        // 方向键必须放行（return false）——系统焦点导航在 Activity 消费之后才走，这里吞掉光标就冻结（真机实锤 1.0.9）；
        // 其余键不穿透，防误触底层键位。
        if (_advOverlay != null)
        {
            switch (keyCode)
            {
                case Keycode.Back or Keycode.Menu:
                    CloseAdvancedPanel();
                    return true;
                case Keycode.DpadCenter or Keycode.Enter:
                    (CurrentFocus as TextView)?.PerformClick();
                    return true;
                case Keycode.DpadUp or Keycode.DpadDown or Keycode.DpadLeft or Keycode.DpadRight:
                    return false; // 交还系统走焦点导航（含面板内行间移动与光标行滚入可视区）
                default:
                    return true; // 其余不穿透
            }
        }

        // 自诊断/崩溃日志独立弹层已撤（v26 原型重做：并进设置页诊断卡片三页签，键位走设置面板分支）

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
                    (CurrentFocus as TextView)?.PerformClick();
                    return true;
                default:
                    return true; // 不穿透，防误触底层键位
            }
        }

        // vc113：诊断日志/运行统计子页开着——返回回设置页（原型 04/05 节「系统返回返回设置页」口径）
        if (_diagOverlay is not null) { CloseDiagPanel(); return true; }
        if (_statsOverlay is not null) { CloseStatsPanel(); return true; }

        // 设置面板开着：返回/菜单收起；#61 真机实锤——面板改流式一行多项后系统焦点搜索失灵，
        // 方向键改显式焦点导航（SettingsFocusMove），确认键显式点当前行；不再依赖系统焦点导航
        if (_settingsPanelOpen)
        {
            switch (keyCode)
            {
                case Keycode.Back or Keycode.Menu:
                    CloseSettingsPanel();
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
                    (CurrentFocus as TextView)?.PerformClick();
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
                    ResetQualityRampForRebuild(); // 重连归零重爬（老板 12-03 令）：同静默重连口径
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
            // 铁律：任何时刻最多一个层——设置面板开着才允许收起；列表/其他面板开着时设置键不生效
            if (_settingsPanelOpen) ToggleSettingsPanel();
            else if (!_listOpen && _advOverlay == null && _advGearOverlay == null && _licenseOverlay == null)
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
            }
            return true;
        }
        return base.OnKeyLongPress(keyCode, e);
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

    /// <summary>列表内收藏/取消当前选中台（vc146 收藏全套，老板 2026-11-28 令「收藏的全套操作都落」）：
    /// 触屏长按行与遥控器长按确认共走此口；两账同步写，星标即时刷新即效果（列表可见不弹胶囊，画面收藏才弹）。</summary>
    private void ToggleFavoriteSelected(Channel? channel = null)
    {
        if (_list.Adapter is not ChannelListAdapter adapter) return;
        if (channel is null)
        {
            var pos = _list.SelectedItemPosition;
            if (pos < 0) return;
            channel = adapter.ChannelAt(pos);
        }
        if (channel is null) return;
        SyncFavorite(channel); // 两账同步（11-15 通读修，同 ToggleFavoriteOnCurrent 口径）
        PersistFavorites();
        // 老板 2026-11-28 令：列表里星标即时可见（能看到效果就不弹），画面收藏无星标才需要胶囊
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

    /// <summary>进入排序模式（v1.0.8 第14项 vc53 口径）：记顺序账备份；遥控器长按确认与触屏长按共口。</summary>
    private void EnterSortMode(Channel row, bool silent = false)
    {
        if (_sortMode) return;
        _sortMode = true;
        _sortChannel = row;
        _sortBackup.Clear();
        _sortBackup.AddRange(_favStore.Ids);
        if (!silent) ShowToast("排序中：上下移动，确认放下");
        RefreshSortList();
    }

    private void TryEnterSortMode()
    {
        if (_list.Adapter is not ChannelListAdapter adapter) return;
        var pos = _list.SelectedItemPosition;
        if (pos < 0 || pos >= adapter.Count) return;
        var row = adapter.ChannelAt(pos);
        if (row is null) return;
        if (!_favorites.Contains(row.Id)) // 排序入口认收藏账（11-15 通读修）：顺序账只管次序，收藏与否以收藏账为准
        {
            ToggleFavoriteSelected(row); // vc146 收藏全套：未收藏台长按确认=先收藏（星标亮起即效果）
            return;
        }
        EnterSortMode(row);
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
                RefreshSortList(); // 老板 2026-11-28 令：不弹胶囊，列表归位即效果
                break;
            case Keycode.Back or Keycode.Menu: // 取消复原
                if (_dragChannel is not null) EndDrag(); // 拖拽中按返回：先落位收浮块，残影不留屏
                _sortMode = false;
                _favStore.Restore(string.Join(",", _sortBackup));
                PersistFavorites(); // 拖拽落位已写盘，复原后回写，防盘上残留拖后顺序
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

    /// <summary>排序列表刷新（vc146 丝滑令）：换位前后记各行顶坐标，刷新后从旧位滑到新位（180ms 减速曲线），
    /// 「压到哪行把哪行挤下去」不生硬跳变；拖动中不抢焦点（focusFollow=false）。</summary>
    private void RefreshSortList(bool focusFollow = true)
    {
        if (!_listOpen) return;
        if (_list.Adapter is not ChannelListAdapter adapter) return;
        var oldTops = new Dictionary<string, int>();
        for (int i = 0; i < _list.ChildCount; i++)
        {
            var c = _list.GetChildAt(i);
            if (c is null) continue;
            var pos = _list.GetPositionForView(c);
            if (pos < 0) continue;
            var id = adapter.ChannelAt(pos)?.Id;
            if (id != null) oldTops[id] = c.Top;
        }
        adapter.Refresh(_favorites, _tab, _favStore.Ids);
        _list.Post(() =>
        {
            for (int i = 0; i < _list.ChildCount; i++)
            {
                var c = _list.GetChildAt(i);
                if (c is null) continue;
                var pos = _list.GetPositionForView(c);
                if (pos < 0) continue;
                var id = adapter.ChannelAt(pos)?.Id;
                if (id != null && oldTops.TryGetValue(id, out int oldTop) && oldTop != c.Top)
                {
                    c.TranslationY = oldTop - c.Top;
                    c.Animate()!.TranslationY(0).SetDuration(180)
                        .SetInterpolator(new Android.Views.Animations.DecelerateInterpolator());
                }
            }
        });
        if (focusFollow)
        {
            var pos2 = PositionOfChannel(_sortChannel);
            if (pos2 >= 0) _list.SetSelection(pos2);
        }
    }

    // —— 收藏拖动排序（vc146，老板 2026-11-28 令：原生拖图标手感——长按浮起、跟手、压位挤行、松手落位） ——

    /// <summary>排序模式触控分流：拖动中全吞自管；未拿起时长按识别开拖，滚动/点击让位列表。</summary>
    private bool OnSortDragTouch(View? v, MotionEvent? e)
    {
        if (e is null) return false;
        if (_dragChannel is not null)
        {
            switch (e.Action)
            {
                case MotionEventActions.Move: DragMove(e); return true;
                case MotionEventActions.Up or MotionEventActions.Cancel: EndDrag(); return true;
                default: return true; // 拖动中其余事件全吞，防底层误触
            }
        }
        _sortDragDetector ??= new GestureDetector(this, new SortDragGesture(this));
        return _sortDragDetector.OnTouchEvent(e);
    }

    private sealed class SortDragGesture : GestureDetector.SimpleOnGestureListener
    {
        private readonly MainActivity _act;
        public SortDragGesture(MainActivity act) { _act = act; }
        public override bool OnDown(MotionEvent e) => false; // 让位列表滚动
        public override bool OnScroll(MotionEvent? e1, MotionEvent e2, float distanceX, float distanceY) => false; // 未拿起前纵向滚列表
        public override void OnLongPress(MotionEvent e) => _act.TryStartDragAtY(e.GetY()); // 长按拿起（原生拖图标手感）
    }

    /// <summary>按触点纵坐标找行拿起：排序模式内长按收藏台即浮起开拖。</summary>
    private void TryStartDragAtY(float yInList)
    {
        if (!_sortMode || _dragChannel is not null) return;
        var child = FindChildAtY(yInList);
        if (child is null) return;
        var pos = _list.GetPositionForView(child);
        if (pos < 0 || _list.Adapter is not ChannelListAdapter adapter) return;
        var ch = adapter.ChannelAt(pos);
        if (ch is null || !_favorites.Contains(ch.Id)) return;
        StartDrag(ch, child, yInList);
    }

    private View? FindChildAtY(float yInList)
    {
        for (int i = 0; i < _list.ChildCount; i++)
        {
            var c = _list.GetChildAt(i);
            if (c is null) continue;
            if (yInList >= c.Top && yInList <= c.Bottom) return c;
        }
        return null;
    }

    private View? FindChildByChannel(Channel ch)
    {
        if (_list.Adapter is not ChannelListAdapter adapter) return null;
        for (int i = 0; i < _list.ChildCount; i++)
        {
            var c = _list.GetChildAt(i);
            if (c is null) continue;
            var pos = _list.GetPositionForView(c);
            if (pos >= 0 && adapter.ChannelAt(pos)?.Id == ch.Id) return c;
        }
        return null;
    }

    private float ListTopInRoot()
    {
        int[] rloc = new int[2]; _root.GetLocationOnScreen(rloc);
        int[] lloc = new int[2]; _list.GetLocationOnScreen(lloc);
        return lloc[1] - rloc[1];
    }

    /// <summary>收藏顺序账查位（Ids 为 IReadOnlyList，无 IndexOf 扩展；整改挂 Id 主键）。</summary>
    private static int OrderIndexOf(IReadOnlyList<string> order, string channelId)
    {
        for (int i = 0; i < order.Count; i++)
            if (order[i] == channelId) return i;
        return -1;
    }

    /// <summary>拿起：行截图浮起（放大 6%+投影+触感），原行留淡缺口，随后压位挤行。</summary>
    private void StartDrag(Channel ch, View rowView, float touchYInList)
    {
        if (_dragChannel is not null || rowView.Width <= 0 || rowView.Height <= 0) return;
        _dragChannel = ch;
        _dragGrabDy = Math.Max(0, touchYInList - rowView.Top);
        if (_list.Adapter is ChannelListAdapter adapter)
            adapter.DragChannel = ch; // 原行留缺口（淡显占位），其余行让位（setter 内已刷行）
        var bmp = Bitmap.CreateBitmap(rowView.Width, rowView.Height, Bitmap.Config.Argb8888!);
        rowView.Draw(new Canvas(bmp));
        var ghost = new ImageView(this);
        ghost.SetImageBitmap(bmp);
        ghost.Alpha = 0.96f;
        ghost.Elevation = UiScale.Px(12);
        int[] rloc = new int[2]; _root.GetLocationOnScreen(rloc);
        int[] lloc = new int[2]; rowView.GetLocationOnScreen(lloc);
        _root.AddView(ghost, new FrameLayout.LayoutParams(-2, -2)
        {
            Gravity = GravityFlags.Top | GravityFlags.Left,
            LeftMargin = lloc[0] - rloc[0],
            TopMargin = lloc[1] - rloc[1],
        });
        ghost.Animate()!.ScaleX(1.06f).ScaleY(1.06f).SetDuration(120)
            .SetInterpolator(new Android.Views.Animations.DecelerateInterpolator());
        rowView.PerformHapticFeedback(FeedbackConstants.LongPress); // 拿起触感
        _dragGhost = ghost;
    }

    /// <summary>拖动：浮块跟手；浮块中线压到哪行，收藏顺序账实时换位把那行挤下去；贴上下缘自滚。</summary>
    private void DragMove(MotionEvent e)
    {
        if (_dragGhost is null || _dragChannel is null) return;
        int[] rloc = new int[2]; _root.GetLocationOnScreen(rloc);
        float touchYInRoot = e.RawY - rloc[1];
        var lp = (FrameLayout.LayoutParams)_dragGhost.LayoutParameters!;
        lp.TopMargin = (int)(touchYInRoot - _dragGrabDy);
        _dragGhost.LayoutParameters = lp;

        float ghostTopInList = e.GetY() - _dragGrabDy; // 浮块顶在列表坐标
        float centerYInList = ghostTopInList + _dragGhost.Height / 2f;
        var targetChild = FindChildAtY(centerYInList);
        if (targetChild is not null && _list.Adapter is ChannelListAdapter adapter)
        {
            var pos = _list.GetPositionForView(targetChild);
            if (pos >= 0)
            {
                var over = adapter.ChannelAt(pos);
                if (over is not null && over.Id != _dragChannel.Id)
                {
                    int targetIdx = OrderIndexOf(_favStore.Ids, over.Id);
                    int cur = OrderIndexOf(_favStore.Ids, _dragChannel.Id);
                    if (targetIdx >= 0 && targetIdx != cur)
                    {
                        _favStore.MoveBy(_dragChannel.Id, targetIdx - cur); // 压位换位：那行被挤下去（整改挂 Id 主键）
                        RefreshSortList(focusFollow: false); // 让位丝滑动画在刷新器内做
                    }
                }
            }
        }

        float edge = UiScale.Px(48);
        int dx = centerYInList < edge ? -(int)UiScale.Px(14)
            : centerYInList > _list.Height - edge ? (int)UiScale.Px(14) : 0;
        if (dx != _dragScrollDx)
        {
            _dragScrollDx = dx;
            if (dx != 0 && !_dragScrolling)
            {
                _dragScrolling = true;
                PumpEdgeScroll();
            }
        }
    }

    private void PumpEdgeScroll()
    {
        if (_dragChannel is null || _dragScrollDx == 0) { _dragScrolling = false; return; }
        _list.SmoothScrollBy(0, _dragScrollDx); // vc147 刀⑧：ListView 纵向列表 SmoothScrollBy 只认 dy（dx 被忽略），原 (量,0) 贴边自滚恒为 0 整个失效
        _edgeScrollRunnable ??= new Java.Lang.Runnable(PumpEdgeScroll);
        _edgeScrollHandler.PostDelayed(_edgeScrollRunnable, 16);
    }

    /// <summary>松手落位：浮块滑回缺口当前位置（140ms）后收掉，真行现身，顺序账落盘。</summary>
    private void EndDrag()
    {
        if (_dragChannel is null) return;
        _dragScrollDx = 0; _dragScrolling = false;
        var ghost = _dragGhost; _dragGhost = null;
        var ch = _dragChannel; _dragChannel = null;
        if (ghost is not null)
        {
            float targetY = ListTopInRoot();
            var gapChild = FindChildByChannel(ch);
            if (gapChild is not null)
            {
                int[] rloc = new int[2]; _root.GetLocationOnScreen(rloc);
                int[] cloc = new int[2]; gapChild.GetLocationOnScreen(cloc);
                targetY = cloc[1] - rloc[1];
            }
            var lp = (FrameLayout.LayoutParams)ghost.LayoutParameters!;
            float dy = targetY - lp.TopMargin;
            var endCb = new Java.Lang.Runnable(() =>
            {
                _root.RemoveView(ghost);
            });
            ghost.Animate()!.ScaleX(1f).ScaleY(1f).TranslationY(dy).SetDuration(140)
                .SetInterpolator(new Android.Views.Animations.DecelerateInterpolator())
                .WithEndAction(endCb);
        }
        if (_list.Adapter is ChannelListAdapter ad)
        {
            ad.DragChannel = null;
            ad.Refresh(_favorites, _tab, _favStore.Ids);
        }
        PersistFavorites();
        // 老板 2026-11-28 令：不弹胶囊，浮块落位即效果
        _sortMode = false;
        _sortChannel = null;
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
        // 闸四修复（P1-8）：频道表为空时 %0 抛 DivideByZeroException（订阅拉取失败/清空后按上下键即崩），
        // 空表返回当前位不动，交上层空态兜底。
        if (_channels.Count == 0) return _currentIndex;
        var i = (_currentIndex + delta) % _channels.Count;
        return i < 0 ? i + _channels.Count : i;
    }

    // —— 五标签切换（vc53 抽屉口径：当前标签朱砂底高亮） ——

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
            // 2026-12-09 看得清令：激活页签朱砂底（深强调色）上白字两主题同口径——原 PaperToken
            // 浅色取墨黑，黑字落朱砂底对比不足
            _tabViews[i].SetTextColor(Color.ParseColor(active ? "#F7F5EE" : InkTranslucency.TextSecondary));
        }
    }

    /// <summary>列表横滑切页签（vc124 老板令）：next=true 左滑到下一页签，false 右滑到上一页签，首尾循环。</summary>
    private void SwipeSwitchTab(bool next)
    {
        var tabs = (ListTabs.Tab[])Enum.GetValues(typeof(ListTabs.Tab));
        int idx = Array.IndexOf(tabs, _tab);
        if (idx < 0 || tabs.Length == 0) return;
        int n = tabs.Length;
        SelectTab(tabs[((idx + (next ? 1 : n - 1)) % n + n) % n]);
    }

    /// <summary>排序拖动触控壳（vc146）：排序模式接管触摸做拖动排序（长按拿起/跟手/松手落位），
    /// 其余场景原样让位横滑监听；按下纵坐标随手记，长按拿起算抓取偏移用。</summary>
    private sealed class SortDragTouchListener : Java.Lang.Object, View.IOnTouchListener
    {
        private readonly View.IOnTouchListener _wrapped;
        private readonly MainActivity _act;
        public SortDragTouchListener(View.IOnTouchListener wrapped, MainActivity act) { _wrapped = wrapped; _act = act; }
        public bool OnTouch(View? v, MotionEvent? e)
        {
            if (e is null) return false;
            if (e.Action == MotionEventActions.Down) _act._lastListTouchY = e.GetY();
            if (_act._sortMode) return _act.OnSortDragTouch(v, e);
            return _wrapped.OnTouch(v, e);
        }
    }

    /// <summary>列表横滑手势（vc124 老板令）：横向位移自按下点累计过 60dp 且横向主导即触发一次切签；
    /// 一次手势只切一档，纵向滚动（|dx|&lt;|dy|）全程让位，不碰列表滚动与行点击。</summary>
    private sealed class TabSwipeTouchListener : Java.Lang.Object, View.IOnTouchListener
    {
        private readonly GestureDetector _detector;
        private float _downX, _downY;
        private bool _consumed; // vc138 老板令（「左右滑切换分类后选中样式会错乱」「左右滑有时会识别为点击切台」）：
                                // 横向主导位移过 24dp 即判定横滑，吞掉本手势后续事件（含 UP）——
                                // 行按压态不再卡灰底（42台样式实锤），UP 也不再误触行点击切台；纵向滚动全程让位不动
        public TabSwipeTouchListener(GestureDetector detector) { _detector = detector; }
        public bool OnTouch(View? v, MotionEvent? e)
        {
            if (e is null) return false;
            switch (e.Action)
            {
                case MotionEventActions.Down:
                    _downX = e.GetX();
                    _downY = e.GetY();
                    _consumed = false;
                    break;
                case MotionEventActions.Move when !_consumed:
                    float dx = e.GetX() - _downX, dy = e.GetY() - _downY;
                    if (Math.Abs(dx) > UiScale.Px(24) && Math.Abs(dx) > Math.Abs(dy) * 1.2f)
                    {
                        _consumed = true;
                        if (v is AbsListView lv) // 清行按压态：UP 被吞后行不卡灰底
                            for (int i = 0; i < lv.ChildCount; i++)
                                lv.GetChildAt(i)?.Pressed = false;
                        v!.Pressed = false;
                    }
                    break;
            }
            _detector.OnTouchEvent(e); // 手势识别照常喂入，切签逻辑不受影响
            return _consumed;
        }
    }

    private sealed class TabSwipeGesture : GestureDetector.SimpleOnGestureListener
    {
        private readonly MainActivity _act;
        private bool _locked;
        public TabSwipeGesture(MainActivity act) { _act = act; }
        public override bool OnDown(MotionEvent e) { _locked = false; return false; }
        public override bool OnScroll(MotionEvent? e1, MotionEvent e2, float distanceX, float distanceY)
        {
            if (_locked || e1 is null) return false;
            float dx = e2.GetX() - e1.GetX(), dy = e2.GetY() - e1.GetY();
            if (Math.Abs(dx) < Math.Abs(dy)) return false; // 纵向主导：让位列表滚动
            if (Math.Abs(dx) >= UiScale.Px(60))
            {
                _locked = true;
                _act.SwipeSwitchTab(dx < 0); // 左滑=下一页签，右滑=上一页签
            }
            return false;
        }
    }

    /// <summary>壳层频道表从库灌入换表（vc8 数据层进主链收尾）：库灌快照整体替换静态表——
    /// 收藏/断点台 ID 按台名归一保持原字符串（静态 ID 锚在 DbChannelCatalog），收藏集与断点档无需迁移；
    /// 当前播放台按名重定位（不在新表回列表首位）；换表后重跑订阅并入（落盘档案新收录频道照常表尾追加）。</summary>
    private void ApplyDbChannelTable()
    {
        _main.Post(() =>
        {
            try
            {
                var fresh = DbChannelCatalog.Snapshot;
                if (fresh.Count == 0) return; // 库空不换表：静态兜底仍在位（首启库未灌完不挡起播）
                var liveName = _manager.Current?.CurrentChannel?.Name;
                _channels = fresh;
                MergeSubscriptionChannels(silent: true); // 落盘档案新收录频道重并入（表尾追加，编号顺延）
                // 当前台重定位：按台名对新表（ID 锚保证同名同 ID，索引随表序重排）
                int idx = liveName is null ? -1 : _channels.ToList().FindIndex(c => c.Name == liveName);
                _currentIndex = idx >= 0 ? idx : 0;
                if (_list?.Adapter is ChannelListAdapter adapter) adapter.ReplaceChannels(_channels);
                ApplyListWidth(_channels);
            }
            catch { /* 换表失败不挡播放：静态表/旧表继续在位 */ }
        });
    }

    /// <summary>后台动作过资源闸（老板 2026-12-02 令③「所有后台行为无条件避让当前播放」）：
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

    /// <summary>订阅新收录频道并入频道列表（老板 2026-11-26 令「最好还能有新收录」）：
    /// 目录外主流台（省级卫视/CCTV/CGTN，IsMainstreamNewChannel 口径，订阅库已限额）接在表尾，编号顺延不变号；
    /// 列表已建则原适配器换表重建行（ItemClick 接线不动）。返回本次并入的新频道数。</summary>
    private int MergeSubscriptionChannels(bool silent)
    {
        var extra = SubscriptionSourceStore.Shared.GetNewChannels(_channels.Select(c => c.Name));
        if (extra.Count == 0) return 0;
        var merged = new List<Channel>(_channels);
        // vc122 审查修（P3）：频道表为空（订阅先于内置表就绪并入）时 Max() 对空表抛异常——空表从 0 起编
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

    /// <summary>列表宽度定宽（v27 老板令定稿，对齐真机 vc113 拍板）：竖屏固定全屏、横屏 45% 屏宽，
    /// vc116⑩ 老板令：横屏列表改左侧贴边出现（原右侧贴边退场），不随内容/页签/收藏变。
    /// 沿革：vc65 恒定估宽→走查令改实式估宽+上限 0.98 屏→定宽 480dp（真机被钳到满屏，2026-11-27 三单③根因）→45% 比例宽。
    /// 转屏在 OnConfigurationChanged 重算（定宽不依赖内容，转屏即定）。</summary>
    private void ApplyListWidth(IReadOnlyList<Channel> channels)
    {
        bool landscape = Resources!.Configuration!.Orientation == Android.Content.Res.Orientation.Landscape;
        int screenW = Resources.DisplayMetrics!.WidthPixels;
        int width = landscape
            ? Math.Max((int)(screenW * 0.45f), 1) // 横屏 45% 屏宽（原型 .landscape .overlay-list{width:45%}）
            : screenW; // 竖屏固定全屏
        _listPage.LayoutParameters = new FrameLayout.LayoutParams(width, FrameLayout.LayoutParams.MatchParent,
            GravityFlags.Left); // vc116⑩：横竖屏统一左侧贴边
    }

    /// <summary>vc111 页签一页放全兜底（老板令：系统显示大小三档都要一屏显全）：布局后实测总宽，
    /// 超屏先收页签左右内边距到 4dp，仍超再按 0.92 缩字号（最多五步）。字号与间距本就随屏等比，
    /// 常态三档显示大小比例相同必然放得下；此兜底只防 ROM 连动放大系统字体等比例外情况。</summary>
    private float _tabFontScale = 1f;

    private void FitTabsOnePage(LinearLayout row)
    {
        try
        {
            if (row.Parent is not View parent || parent.Width <= 0) return;
            if (row.MeasuredWidth <= parent.Width) return;
            bool shrunkPad = false;
            foreach (var tv in _tabViews)
            {
                if (tv.PaddingLeft > UiScale.Px(4))
                {
                    tv.SetPadding(UiScale.Px(4), UiScale.Px(10), UiScale.Px(4), UiScale.Px(10));
                    shrunkPad = true;
                }
            }
            if (shrunkPad) { row.Post(() => FitTabsOnePage(row)); return; }
            if (_tabFontScale <= 0.6f) return; // 极端兜底上限：再缩伤可读性，到此为止
            _tabFontScale *= 0.92f;
            foreach (var tv in _tabViews)
                tv.SetTextSize(ComplexUnitType.Sp, UiScale.Item * _tabFontScale);
            row.Post(() => FitTabsOnePage(row));
        }
        catch { /* 兜底失败不挡列表主链路 */ }
    }

    /// <summary>列表页顶部安全区避让（vc113 第④单修订：不再按挖孔/状态栏整页下顶，只避让提示胶囊显示区——
    /// 胶囊包孔，页内元素让到胶囊底缘之下即可，至少留 12dp 呼吸边）。每次呼出重算（转屏/分屏后 inset 会变）。</summary>
    private void ApplyListTopInset()
    {
        ReadCutoutGeometry(); // vc117 老板令：避让前先取准孔位，不拿旧几何算胶囊底缘
        bool landscape = Resources!.Configuration!.Orientation == Android.Content.Res.Orientation.Landscape;
        int top = UiScale.Px(12);
        bool insetsReady = false;
        if (OperatingSystem.IsAndroidVersionAtLeast(30) && Window!.DecorView!.RootWindowInsets is { } insets)
        {
            insetsReady = true;
            int cutout = insets.GetInsets(WindowInsets.Type.DisplayCutout()).Top;
            int status = insets.GetInsets(WindowInsets.Type.StatusBars()).Top;
            if (landscape)
            {
                // vc124 老板令（2026-11-28 真机「横屏列表页跑哪儿去了」）：横屏胶囊挂左上角（令6），
                // 不包顶孔——孔在左侧中部，孔心纵坐标≈半屏高，按竖屏包孔口径算顶距会把页头压到屏幕中间。
                // 横屏只让安全区顶距（挖孔/状态栏上沿+8dp 呼吸边），提示胶囊短暂盖页头左上与播放页同口径
                top = Math.Max(top, Math.Max(cutout, status) + UiScale.Px(8));
            }
            else
            {
                // 竖屏：胶囊显示区底缘=孔底 + 半个胶囊高（胶囊垂直居中包孔）+ 呼吸边；无孔信息退回状态栏口径。
                // vc117 令13（2026-11-28 老板拍板）：无孔兜底再吃胶囊自身高度（顶距 24+半高），状态胶囊
                // 不再压进页头 ⟳/✕ 按钮——此前 status=0 时页头只让 20dp，胶囊正好叠上按钮。
                int pillBottom = _cutoutHoleW > 0
                    ? Math.Max(cutout, _cutoutHoleCenterY + UiScale.Px(24))
                    : Math.Max(Math.Max(cutout, status), UiScale.Px(24) + UiScale.Px(28));
                top = Math.Max(top, pillBottom + UiScale.Px(8));
            }
        }
        if (!insetsReady)
        {
            // vc124 老板令（2026-11-28 真机「首屏标题贴边被盖」）：首帧 RootWindowInsets 未就绪
            // 不再只让 12dp 裸贴顶边——走无孔兜底口径（胶囊区 24+28dp+8dp 呼吸边），与重开位置一致；
            // 并挂一次性附型回调：窗口附型 inset 晚到即按真值回正，首屏/重开不再两副面孔
            top = UiScale.Px(24) + UiScale.Px(28) + UiScale.Px(8);
            if (!_listTopInsetAttachHooked)
            {
                _listTopInsetAttachHooked = true;
                _listPage.AddOnAttachStateChangeListener(new ListTopInsetReinset(this));
            }
        }
        // vc127 老板令（2026-11-28 真机「横屏列表页左侧边距还是不够，标题被覆盖到了」）：横屏抽屉贴左，
        // 挖孔在左缘——整页左内距补挖孔左安全区+呼吸边，「频道列表」标题/页签/列表全让开；
        // 竖屏孔在顶部，左距不动。转屏/重开即重算，与顶距同一口径。
        // vc157 老板令（2026-12-08「不止设置页，所有页面需要避让的是否避让，避让距离一致」）：
        // 呼吸边 8dp→2dp，与设置页 SafeEdgePadPx/控制条/HUD 条/常驻读数全端统一「挖孔+2dp」口径。
        int leftSafe = 0;
        if (landscape && OperatingSystem.IsAndroidVersionAtLeast(30) && Window!.DecorView!.RootWindowInsets is { } insLeft)
            leftSafe = Math.Max(0, insLeft.GetInsets(WindowInsets.Type.DisplayCutout()).Left + UiScale.Px(2));
        _listPage.SetPadding(leftSafe, top, 0, 0);
        // vc157 老板令（12-08「避让距离一致」）：列表底部圆角让位随呼出重算——首建时圆角几何未就绪
        // 读兜底值，真值晚到即回正；封顶 30dp 与控制条/设置页同口径，值未变不调（requestLayout 断根）。
        int bottomClear = Math.Min(BottomCornerClearPx(), UiScale.Dp(30));
        if (_list.PaddingBottom != bottomClear)
            _list.SetPadding(_list.PaddingLeft, _list.PaddingTop, _list.PaddingRight, bottomClear);
    }

    /// <summary>vc124：列表页附型后重算顶部避让（首帧 inset 未就绪的回正钩子，一次性）。</summary>
    private bool _listTopInsetAttachHooked;

    private sealed class ListTopInsetReinset : Java.Lang.Object, View.IOnAttachStateChangeListener
    {
        private readonly MainActivity _act;
        public ListTopInsetReinset(MainActivity act) { _act = act; }
        public void OnViewAttachedToWindow(View v) => _act.ApplyListTopInset();
        public void OnViewDetachedFromWindow(View v) { }
    }

    /// <summary>vc116⑬ 子页面顶部安全区避让：挖孔/状态栏高度 + 8dp 呼吸边，与列表页同口径——
    /// 设置面板/诊断/统计/进阶调优/关于页统一调用，子页面标题不再顶到挖孔里。</summary>
    private int SafeTopInset(int basePx)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(30) && Window!.DecorView!.RootWindowInsets is { } insets)
        {
            int cutout = insets.GetInsets(WindowInsets.Type.DisplayCutout()).Top;
            int status = insets.GetInsets(WindowInsets.Type.StatusBars()).Top;
            return Math.Max(basePx, Math.Max(cutout, status) + UiScale.Px(8));
        }
        return basePx;
    }

    /// <summary>vc155 老板令（2026-12-08「设置页全部避开挖孔区，左右留白保持一致」）：横屏挖孔在左右两侧，
    /// 设置各页左右内距统一取 max(基准边距, 挖孔左右安全区最大值+2dp 呼吸边)——有孔一侧让开孔位，
    /// 无孔一侧补齐同宽留白，两侧对称不偏斜。无挖孔信息时退回基准边距。</summary>
    private int SafeEdgePadPx(float baseDp)
    {
        int basePad = Dp(baseDp);
        if (!OperatingSystem.IsAndroidVersionAtLeast(30) || Window!.DecorView!.RootWindowInsets is not { } insets)
            return basePad;
        var cut = insets.GetInsets(WindowInsets.Type.DisplayCutout());
        int hole = Math.Max(cut.Left, cut.Right);
        return hole <= 0 ? basePad : Math.Max(basePad, hole + UiScale.Px(2));
    }

    /// <summary>vc156 老板令（2026-12-08「不允许元素闪烁」+挖孔避让复查）：设置各页左右/顶部安全区改实时监听——
    /// 面板构建一次缓存复用，旧口径只在构建时读一次 insets，横竖屏切换后不重算导致边距探进孔区；
    /// 改挂 OnApplyWindowInsetsListener 每次布局实时重算，值未变不调 SetPadding（requestLayout 断根），
    /// 不重建视图、不重放动画，元素零闪烁。</summary>
    private sealed class SafeInsetListener : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        private readonly Action<WindowInsets> _apply;
        public SafeInsetListener(Action<WindowInsets> apply) { _apply = apply; }
        public WindowInsets OnApplyWindowInsets(View v, WindowInsets insets) { _apply(insets); return insets; }
    }

    /// <summary>vc156：容器左右/顶部安全区实时应用（内距版）。初始先落一次当前值，之后随 insets 变化重算。</summary>
    internal void AttachSafeInsetListener(View target, float edgeDp, int topBasePx, int bottomPx)
    {
        void Apply(WindowInsets ins)
        {
            int basePad = Dp(edgeDp);
            int left = basePad, right = basePad, top = topBasePx;
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                var cut = ins.GetInsets(WindowInsets.Type.DisplayCutout());
                int hole = Math.Max(cut.Left, cut.Right);
                if (hole > 0) { int pad = hole + UiScale.Px(2); left = Math.Max(left, pad); right = Math.Max(right, pad); }
                int status = ins.GetInsets(WindowInsets.Type.StatusBars()).Top;
                top = Math.Max(topBasePx, Math.Max(cut.Top, status) + UiScale.Px(8));
            }
            if (target.PaddingLeft != left || target.PaddingTop != top
                || target.PaddingRight != right || target.PaddingBottom != bottomPx)
                target.SetPadding(left, top, right, bottomPx); // 值未变不调：requestLayout 断根，零闪烁
        }
        target.SetOnApplyWindowInsetsListener(new SafeInsetListener(Apply));
        if (Window!.DecorView!.RootWindowInsets is { } ri) Apply(ri); // 附着即算，首帧就位不错位
    }

    /// <summary>vc156：容器左右安全区实时应用（边距版，供贴底弹层 LeftMargin/RightMargin 口径）。</summary>
    internal void AttachSafeInsetMarginListener(View target, float edgeDp, int bottomPx)
    {
        void Apply(WindowInsets ins)
        {
            int basePad = Dp(edgeDp);
            int left = basePad, right = basePad;
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                var cut = ins.GetInsets(WindowInsets.Type.DisplayCutout());
                int hole = Math.Max(cut.Left, cut.Right);
                if (hole > 0) { int pad = hole + UiScale.Px(2); left = Math.Max(left, pad); right = Math.Max(right, pad); }
            }
            if (target.LayoutParameters is FrameLayout.LayoutParams lp
                && (lp.LeftMargin != left || lp.RightMargin != right || lp.BottomMargin != bottomPx))
            {
                lp.LeftMargin = left; lp.RightMargin = right; lp.BottomMargin = bottomPx;
                target.LayoutParameters = lp; // 值未变不动：零闪烁
            }
        }
        target.SetOnApplyWindowInsetsListener(new SafeInsetListener(Apply));
        if (Window!.DecorView!.RootWindowInsets is { } ri) Apply(ri);
    }

    /// <summary>vc119 丝滑过渡令：底部系统圆角半径（px）——API 31+ 实时读四角几何取底部两角最大值；
    /// 拿不到走 24dp 兜底。供贴底面板背景自长底部圆角用（内容不再整体上移避让）。</summary>
    internal int BottomCornerRadiusPx()
    {
        int fallback = UiScale.Px(24);
        if (!OperatingSystem.IsAndroidVersionAtLeast(31)) return fallback;
        try
        {
            var insets = Window!.DecorView!.RootWindowInsets;
            if (insets is null) return fallback;
            int maxR = 0;
            foreach (var pos in new[] { Android.Views.RoundedCornerPosition.BottomLeft, Android.Views.RoundedCornerPosition.BottomRight })
            {
                var rc = insets.GetRoundedCorner((int)pos);
                if (rc is { } c) maxR = Math.Max(maxR, c.Radius);
            }
            return maxR > 0 ? maxR : fallback;
        }
        catch { return fallback; }
    }

    /// <summary>vc121 同类排查收口（老板 2026-11-28 05:45 令「同类问题全部进清单」）：贴底面板底部内距的
    /// 圆角让位（px）——同控制条口径：让位=底部圆角半径−16dp，半径≤16dp 时为 0。
    /// vc124 老板令（2026-11-28 真机「横屏关闭按钮下面留白太多」「边距都统一」）：让位封顶 24dp——
    /// 系统圆角半径是物理值不随横屏变小，横屏面板矮、叠加后留白过大；封顶后横竖屏同口径，
    /// 关闭行居中且两端有 24dp+ 边距，38dp 底距远在弧区之上，不会被削角。
    /// 设置/诊断/统计/关于/许可/进阶调优/列表页统一走此口径，底部关闭行不再落进系统圆角弧区被削角。</summary>
    internal int BottomCornerClearPx() => BottomCornerSafePx(); // vc126 老板令（真机三处「按钮被圆角盖住」实锤）：24dp 封顶小于真机圆角弧区，退场——直读系统圆角真值+8dp 间距，拿不到走 32dp 大值兜底（宁多让不压钮）

    /// <summary>vc117 令19/20（2026-11-28 老板拍板）：底部圆角安全边（px）——API 31+ 实时读系统圆角几何
    /// （四角半径+圆心坐标），取底部两角半径最大值 + 8dp 间距；拿不到走 24dp 兜底。
    /// 令20 全局口径：所有贴底界面（控制条/列表页/设置面板/子页面）一开始就避让圆角区并留间距，
    /// 不是哪个页面被裁了再单独补。转屏后 insets 变化由调用点重算。</summary>
    internal int BottomCornerSafePx()
    {
        int fallback = UiScale.Px(32); // vc126 老板令：兜底从 24dp 提到 32dp——真机实锤 24dp 挡不住高圆角机型，宁多让不压钮
        if (!OperatingSystem.IsAndroidVersionAtLeast(31)) return fallback;
        try
        {
            var insets = Window!.DecorView!.RootWindowInsets;
            if (insets is null) return fallback;
            int maxR = 0;
            foreach (var pos in new[] { Android.Views.RoundedCornerPosition.BottomLeft, Android.Views.RoundedCornerPosition.BottomRight })
            {
                var rc = insets.GetRoundedCorner((int)pos);
                if (rc is { } c) maxR = Math.Max(maxR, c.Radius);
            }
            return maxR > 0 ? maxR + UiScale.Px(8) : fallback;
        }
        catch { return fallback; }
    }

    // —— 预测式返回（2026-11-27 真机反馈第7条引入，vc145 老板令 2026-11-28「关闭顶级和返回上一级
    //    为什么要画两次」整体摘除）———
    // 病根：Android 15/16 + targetSdk 36 上系统预测式返回动画默认强开，首滑先吃动画不派发，
    // 关层要画两次。修法：清单 enableOnBackInvokedCallback=false（官方认可的拦截返回的退出方式），
    // 系统忽略 OnBackInvokedCallback、停预测式动画，手势回落 OnBackPressed/KEYCODE_BACK 原路——
    // 滑一次=关层/回上级，画两次只留给系统退出。收口逻辑并入 OnBackPressed（见上方）。

    /// <summary>健康板账变刷新节流（方案书收口批②：更新节流 5 秒）。只读账刷新展示，不写账。
    /// vc8 旧预检链退役接位：账变源=端上健康板 Changed（探活批次重灌/播放写穿触发），进程级订阅经 Shell 路由。
    /// 打点（2026-11-15 口径保留）：账变沿落运行日志（不节流），圆点转绿口径按日志对账。</summary>
    private void OnHealthBoardChanged()
    {
        // 日志瘦身令 2026-12-03：账变沿打点删除——高频流水，圆点状态由探活批次与播放实测日志对账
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

    /// <summary>探活网络采样喂点（vc8 旧预检链退役接位，方案书 v82 断网监测）：L3 探活回执经
    /// ProbeScheduler.NetworkSample 进程级事件路由到当前壳——成功沿喂断网守卫，恢复沿自动重连失败终态台；
    /// 替代退役的壳层探活喂点（ProbeChannelAsync 内 _netGuard 喂点）。</summary>
    private void OnProbeNetworkSample(bool ok)
    {
        if (ok)
        {
            if (_netGuard.OnSuccess()) HandleNetRecovered();
        }
        else
        {
            _netGuard.OnFailure();
        }
    }

    /// <summary>统一发令处取号（老板 2026-12-02 拍板「预检收编/除当前播放外全部收编」）：后台出网动作按道排队——
    /// 播放优先、严格道序、饥饿提升。组合根未就绪（无发令处）返回 null 直通（测试桩兼容）。
    /// 弱网期四道挂起让路播放；弱网样本 10 分钟滑窗过期后 IsWeakNetwork 自动回正常、探测恢复，不会永久卡死。
    /// 断网守卫喂点（_netGuard）不进队列、不避让，保持直通。</summary>
    private static async Task<IDisposable?> AcquireOutboundAsync(TaoLive.Services.OutboundScheduler.Lane lane)
    {
        if (TaoLive.App.AppHost.Scheduler is not { } sched) return null;
        return await sched.AcquireAsync(lane, System.Threading.CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>换台去抖入口（W8 SwitchDebouncer 口径）：窗口内连按取末次按键，停稳才真切。</summary>
    private void DebouncedSwitch(int index)
    {
        if (index < 0 || index >= _channels.Count) return;
        var ch = _channels[index];
        // 换台竞速：去抖窗口内即备热备（攒流到起播门槛线，停稳时热切接管不露黑）；
        // 同病修（老板 2026-12-06 令）：同台重复触发不重复发备热备——上一拍已为该台发车，
        // 会话层幂等但白耗一次建会话配额；换代（目标台变了）才重新发车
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
        ShowToast(string.IsNullOrEmpty(_digits) ? "0" : _digits); // 盲测修：首位按 0 不再出空信息条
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

    /// <summary>提示胶囊（vc113 第④单，v28 老板令定稿：灵动岛式）——胶囊包住摄像头孔、孔上不画字、
    /// 文字显示在孔两侧；主文案走左段，右段留副文案位。无挖孔信息时退化为顶部居中胶囊。</summary>
    private void BuildToastPill()
    {
        _toast = new LinearLayout(this) { Orientation = Orientation.Horizontal }; // Gravity 只读，SetGravity 落后置
        _toast.SetGravity(GravityFlags.CenterVertical);
        _toast.Background = InkTranslucency.PillBackground(this); // vc116：全透明+胶囊描边（界面元素统一皮）
        _toast.SetPadding(UiScale.Dp(16), UiScale.Dp(8), UiScale.Dp(16), UiScale.Dp(8)); // vc127 老板令：左内边距偏窄根因=Px 口径出裸像素（实测≈7dp），改物理 dp 直读 16dp
        _toast.Visibility = ViewStates.Invisible;

        _toastLeft = new TextView(this) { TextSize = UiScale.Item };
        _toastLeft.SetTextColor(InkTranslucency.TextPrimary(this));
        InkTranslucency.ApplyReadabilityShadow(_toastLeft);
        _toastLeft.SetMaxLines(2); // vc116⑫：胶囊最多两行自适应（单行截断退场），超长仍走省略号
        _toastLeft.Ellipsize = TextUtils.TruncateAt.End;
        _toast.AddView(_toastLeft, new LinearLayout.LayoutParams(-2, -2));

        _toastGap = new View(this); // 中段空档=挖孔宽（孔上无字），无挖孔时宽 0
        _toast.AddView(_toastGap, new LinearLayout.LayoutParams(0, 1));

        _toastRight = new TextView(this) { TextSize = UiScale.Item, Visibility = ViewStates.Gone }; // vc138 老板令：绕孔拆段后左右同句文案，样式必须完全一致（字号/颜色跟左段）
        _toastRight.SetTextColor(InkTranslucency.TextPrimary(this));
        InkTranslucency.ApplyReadabilityShadow(_toastRight);
        _toastRight.SetMaxLines(2); // vc126 老板令：绕孔排布后右段也吃两行（长文案加高变两行）
        _toastRight.Ellipsize = TextUtils.TruncateAt.End;
        _toast.AddView(_toastRight, new LinearLayout.LayoutParams(-2, -2));

        // vc121 包孔扶正（老板 05:3x 真机截图实锤：右段无字时孔不在胶囊正中、压在文字下面）：
        // 左右各挂一个平衡占位（默认 0 宽）——竖屏包孔分支按左右两段文字宽度差补占位，
        // 孔两侧总宽相等 → 孔永远落在胶囊正中、孔上无字；横屏/无孔分支占位归零不影响。
        // vc127 老板令（「孔还是不在胶囊正中间」）：左占位原挂在右段之后=补错边——右段比左段宽时
        // 差值补在右端，孔反而左偏半个差值。改插到最左（下标 0），左右各归各位，孔心必居中。
        _toastBalL = new View(this);
        _toast.AddView(_toastBalL, 0, new LinearLayout.LayoutParams(0, 1));
        _toastBalR = new View(this);
        _toast.AddView(_toastBalR, new LinearLayout.LayoutParams(0, 1));
    }

    /// <summary>孔区几何统一读取（vc128 老板令「孔区提出来全处复用」）：找准孔中心点与直径，
    /// 孔区范围随之确定——胶囊包孔、绕孔排布、横屏指示条避让全走同一份口径，不再各写各的。
    /// 按当前屏幕方向取数：系统报孔位矩形用真值；不报的机型按「孔带内距+状态栏高度≈孔径」推。</summary>
    private (int Cx, int Cy, int Diameter) ReadHoleRect()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(28)) return (0, 0, 0);
        try
        {
            var cutout = Window!.DecorView!.RootWindowInsets?.DisplayCutout;
            var rect = cutout?.BoundingRects?.FirstOrDefault();
            if (rect is { } r && r.Width() > 0)
                return (r.CenterX(), r.CenterY(), r.Width());
            if (cutout is { } c)
            {
                bool landscape = Resources!.Configuration!.Orientation == Android.Content.Res.Orientation.Landscape;
                if (landscape)
                {
                    // 横屏：孔落左缘垂直居中——X=左缘孔带一半，Y=屏高/2，直径≈左缘孔带宽
                    if (c.SafeInsetLeft > 0)
                        return (c.SafeInsetLeft / 2, Resources.DisplayMetrics!.HeightPixels / 2, c.SafeInsetLeft);
                }
                else if (c.SafeInsetTop > 0)
                {
                    // 竖屏（vc124~vc128 口径）：X=屏宽/2；直径按状态栏高度推（挖孔机状态栏高度≈孔径，
                    // 含孔上下留白），孔心=孔带底缘−半径；状态栏读不到退 28dp。直径不超孔带高度。
                    int holeD = StatusBarHeightPx();
                    if (holeD <= 0) holeD = UiScale.Dp(28);
                    holeD = Math.Min(holeD, c.SafeInsetTop);
                    return (Resources.DisplayMetrics!.WidthPixels / 2,
                            Math.Max(c.SafeInsetTop - holeD / 2, UiScale.Dp(14)), holeD);
                }
            }
        }
        catch { }
        return (0, 0, 0);
    }

    /// <summary>挖孔几何读取（vc113 第④单）：统一走 ReadHoleRect，供胶囊包孔与列表页避让。</summary>
    private void ReadCutoutGeometry()
    {
        var (cx, cy, d) = ReadHoleRect();
        _cutoutHoleCenterX = cx;
        _cutoutHoleCenterY = cy;
        _cutoutHoleW = d;
    }

    /// <summary>状态栏高度（物理 px，vc128 孔径推算用）：读系统 status_bar_height 尺寸；
    /// 读不到返回 0，由调用方走兜底口径。</summary>
    private int StatusBarHeightPx()
    {
        try
        {
            int id = Resources!.GetIdentifier("status_bar_height", "dimen", "android");
            if (id > 0) return Resources.GetDimensionPixelSize(id);
        }
        catch { }
        return 0;
    }

    /// <summary>胶囊包孔定位（v28 定稿：胶囊包住摄像头孔）：孔中心对齐胶囊中心，孔宽=中段空档；
    /// 无挖孔信息走顶部居中兜底。每次亮条重算（转屏/分屏后孔位会变）。
    /// vc117 令6（2026-11-28 老板拍板）：横屏改挂左侧挖孔区——文字靠左、往下换行（竖排两行），
    /// 不再横着盖画面；竖屏维持包孔口径。令14：亮胶囊前按当前开着的页面避让——列表/设置面板
    /// 已把内容顶到胶囊区之下（ApplyListTopInset/SafeTopInset），播放页横屏左上无元素，互不遮挡。
    /// vc117 老板令（2026-11-28）：避让定位不许闪烁——onPositioned 在终位落定后回调
    /// （竖屏包孔分支在 Post 对齐后回调，其余分支定位即终位同步回调），亮相时机由调用方掌握。</summary>
    private void PositionToastPill(Action? onPositioned = null)
    {
        ReadCutoutGeometry();
        bool landscape = Resources!.Configuration!.Orientation == Android.Content.Res.Orientation.Landscape;
        var lp = _toast.LayoutParameters as FrameLayout.LayoutParams;
        if (lp is null) { onPositioned?.Invoke(); return; }
        if (landscape)
        {
            // vc131 老板令（14:06/14:07）：横屏=竖放胶囊（竖长条）包孔——孔在左缘垂直居中，胶囊竖排：
            // 上段文字→孔位空档→下段文字，文字从上往下换行，孔永远在胶囊竖向正中；原左上角挂放（未包孔）退场。
            _toast.Orientation = Orientation.Vertical;
            _toast.SetGravity(GravityFlags.Top | GravityFlags.Left);
            // vc132 老板令（14:29「不用那么宽 圆角弧度也不用那么大」）：竖放胶囊收窄内距（16/8→10/6），
            // 最小宽从孔带全宽收窄 12dp（孔带含系统留白，实际孔径更小，仍完整包住孔圆）
            _toast.SetPadding(UiScale.Dp(10), UiScale.Dp(6), UiScale.Dp(10), UiScale.Dp(6));
            _toastGap.LayoutParameters = new LinearLayout.LayoutParams(1, Math.Max(1, _cutoutHoleW)); // 竖排中段空档高=孔径（孔上无字）
            ((LinearLayout.LayoutParams)_toastBalL.LayoutParameters!).Width = 0; // 竖排占位走高度，宽度归零
            ((LinearLayout.LayoutParams)_toastBalR.LayoutParameters!).Width = 0;
            _toast.SetMinimumHeight(Math.Max(UiScale.Dp(44), _cutoutHoleW + UiScale.Dp(8))); // 包孔高度容差（vc126 同源口径转 90°）
            _toast.SetMinimumWidth(Math.Max(UiScale.Dp(24), _cutoutHoleW - UiScale.Dp(12))); // vc132：收窄 12dp，左弧不再贴屏缘
            _toastLeft.SetMaxLines(6); // 松上限：真实容量由 LayoutToastTextAroundHole 按几何分行钳制
            _toastRight.SetMaxLines(6);
            // 文字限宽：竖长条口径——不出半屏、不超 100dp
            int segW = Math.Max(UiScale.Px(60), Math.Min((int)(Resources.DisplayMetrics!.WidthPixels / 2f - UiScale.Dp(24)), UiScale.Dp(100)));
            _toastLeft.SetMaxWidth(segW);
            _toastRight.SetMaxWidth(segW);
            lp.Gravity = GravityFlags.Top | GravityFlags.Left;
            lp.LeftMargin = 0;
            lp.TopMargin = 0;
            _toast.Post(() =>
            {
                _toast.Measure(
                    Android.Views.View.MeasureSpec.MakeMeasureSpec(Resources.DisplayMetrics!.WidthPixels, Android.Views.MeasureSpecMode.AtMost),
                    Android.Views.View.MeasureSpec.MakeMeasureSpec(0, Android.Views.MeasureSpecMode.Unspecified));
                int topW = _toastLeft.Visibility == ViewStates.Gone ? 0 : _toastLeft.Width;
                int botW = _toastRight.Visibility == ViewStates.Gone ? 0 : _toastRight.Width;
                int topH = _toastLeft.Visibility == ViewStates.Gone ? 0 : _toastLeft.Height;
                int botH = _toastRight.Visibility == ViewStates.Gone ? 0 : _toastRight.Height;
                if (topH <= 0 && botH <= 0) { onPositioned?.Invoke(); return; }
                // 竖向平衡占位（vc121 同源口径转 90°）：上下两段文字高度差补占位——孔两侧总高相等，
                // 孔永远落在胶囊竖向正中、孔上无字；占位改动后不赌布局帧，按已知量解析算终尺寸。
                int diff = topH - botH;
                ((LinearLayout.LayoutParams)_toastBalR.LayoutParameters!).Height = diff > 0 ? diff : 0;
                ((LinearLayout.LayoutParams)_toastBalL.LayoutParameters!).Height = diff < 0 ? -diff : 0;
                _toastBalL.RequestLayout();
                _toastBalR.RequestLayout();
                int pw = _toast.PaddingLeft + _toast.PaddingRight + Math.Max(topW, botW);
                int ph = _toast.PaddingTop + _toast.PaddingBottom + Math.Max(topH, botH) * 2 + Math.Max(1, _cutoutHoleW);
                ph = Math.Max(ph, _toast.MinimumHeight);
                // vc133 老板令（15:07 拍板方案A）：横屏撤「向下拉高」补足——横屏孔心在屏竖向正中，
                // minPh=2×(Cy−8dp) 会把胶囊拉到近全屏高（真机实锤 583px≈96%），文字挤顶、空档脱离
                // 真孔、下段盖控制条。恢复内容高+孔居竖向正中（vc131 口径），胶囊只包住孔和文字。
                lp.Height = ViewGroup.LayoutParams.WrapContent;
                _toast.LayoutParameters = lp;
                // vc133 老板令（15:07 拍板方案B项）：左缘钳 8dp——孔贴左缘机型 tx=max(0,…) 恒 0，
                // 左弧贴屏缘被裁（真机实锤 x=0）；钳 8dp 后左弧完整，孔心右偏 8dp 仍完整包住
                //（胶囊内距 10dp/侧 > 8dp 偏移，孔不会出胶囊）。
                // vc6 老板令（12-02 02:09「改它是为了两边宽度一致对称」）：胶囊严格按孔心横向居中——
                // tx=孔心−半宽，孔左右两边宽度恒相等；仅当几何放不下（孔心太贴屏缘、胶囊半宽超出孔心
                // 到屏边距离）才贴左 0dp 兜底，3dp 微弧贴边也不显裁切。
                float tx = Math.Max(0f, _cutoutHoleCenterX - pw / 2f);
                _toast.TranslationX = tx;
                float ty = Math.Max(UiScale.Dp(8), _cutoutHoleCenterY - ph / 2f); // 尽量孔居竖向正中；孔贴顶机型钳 8dp
                _toast.TranslationY = ty;
                onPositioned?.Invoke(); // 终位落定再亮相，杜绝先现身后跳位
            });
        }
        else if (_cutoutHoleCenterY > 0) // vc124：兜底几何（无孔位矩形时按安全区推孔心）同样走包孔分支
        {
            _toast.Orientation = Orientation.Horizontal; // 竖屏回横排包孔
            _toast.SetGravity(GravityFlags.CenterVertical);
            _toastLeft.SetMaxLines(2);
            _toast.SetPadding(UiScale.Dp(16), UiScale.Dp(8), UiScale.Dp(16), UiScale.Dp(8)); // vc150 兼容适配：竖屏维持全胶囊形（vc132 拍板），清横屏收窄内距（10/6）残留
            _toastGap.LayoutParameters = new LinearLayout.LayoutParams(_cutoutHoleW, 1);
            // vc126 老板令「胶囊必须完整包住孔」：兜底孔心有估计误差——胶囊高度给足容差
            // （≥44dp，或孔宽+8dp），孔心即使偏几个 dp 孔仍被完整包住；文字限宽不出孔位。
            // vc127：容差改物理 dp 直读（Px 口径出裸像素，44 实为≈16dp，包不住高孔带）。
            _toast.SetMinimumHeight(Math.Max(UiScale.Dp(44), _cutoutHoleW + UiScale.Dp(8)));
            _toast.SetMinimumWidth(0); // vc131：解除横屏竖排的最小宽钳制，防互切残留
            // vc132 老板令（14:33 断点定案）：竖屏文字限宽改定数口径——左段每行≤3字、右段恒 2 字/行，
            // 右缘=孔心+2字宽+内距定数，不进状态栏；容量不足由两行兜底。
            // vc126/128/131 的 statusSafeW 动态钳宽口径退场。
            float cw = Math.Max(1f, _toastLeft.Paint!.MeasureText("字"));
            int availL = Math.Max(UiScale.Px(12), (int)(_cutoutHoleCenterX - UiScale.Dp(24) - _cutoutHoleW / 2f));
            int availR = Math.Max(0, (int)(Resources.DisplayMetrics!.WidthPixels - UiScale.Dp(90)
                - _cutoutHoleCenterX - UiScale.Dp(16) - _cutoutHoleW / 2f));
            _toastLeft.SetMaxWidth(Math.Min((int)(cw * 3 + UiScale.Px(2)), availL));
            _toastRight.SetMaxWidth(Math.Min((int)(cw * 2 + UiScale.Px(2)), availR));
            lp.Gravity = GravityFlags.Top; // 左上起摆，TranslationX 精确对孔心
            lp.LeftMargin = 0;
            lp.TopMargin = 0;
            _toast.Post(() =>
            {
                // vc128 老板令（「上方不能被覆盖」）：高度解析取值——先强制量一轮再取数。首建时序
                // _toast.Height 可能读到旧帧 0/旧值，顶弧被推出屏顶的根因；实测、旧值与最小高取大，
                // 不赌布局帧。ty 钳制保顶弧完整（压回孔带后 ty≥0 恒成立）。
                _toast.Measure(
                    Android.Views.View.MeasureSpec.MakeMeasureSpec(Resources.DisplayMetrics!.WidthPixels, Android.Views.MeasureSpecMode.AtMost),
                    Android.Views.View.MeasureSpec.MakeMeasureSpec(0, Android.Views.MeasureSpecMode.Unspecified));
                int ph = Math.Max(Math.Max(_toast.Height, _toast.MeasuredHeight), _toast.MinimumHeight);
                if (ph <= 0) { onPositioned?.Invoke(); return; }
                // vc121 包孔扶正（老板 05:3x 真机截图实锤）：右段无字时孔不在胶囊正中、压在文字下面——
                // 几何根因：孔（中段空档）跟在左段文字后，胶囊对孔心居中后孔落在文字下方（偏移=textW/2）。
                // 改法：按左右两段文字宽度差补平衡占位（左宽>右宽右侧补差值，反之左侧补），
                // 孔两侧总宽相等 → 孔永远居中、孔上无字。
                int leftW = _toastLeft.Visibility == ViewStates.Gone ? 0 : _toastLeft.Width;
                int rightW = _toastRight.Visibility == ViewStates.Gone ? 0 : _toastRight.Width;
                int diff = leftW - rightW;
                ((LinearLayout.LayoutParams)_toastBalR.LayoutParameters!).Width = diff > 0 ? diff : 0;
                ((LinearLayout.LayoutParams)_toastBalL.LayoutParameters!).Width = diff < 0 ? -diff : 0;
                ((LinearLayout.LayoutParams)_toastBalR.LayoutParameters!).Height = 0; // vc131：竖排占位残留清零（横竖互切）
                ((LinearLayout.LayoutParams)_toastBalL.LayoutParameters!).Height = 0;
                _toastBalL.RequestLayout();
                _toastBalR.RequestLayout();
                // vc127 老板令（「孔还是不在胶囊正中间」+真机截图实锤）：平衡占位改动后 _toast.Width
                // 仍是旧一帧的值，TranslationX 拿旧宽对中=胶囊被占位撑宽后整体右偏半个差值
                // （截图量得孔偏左≈66px，与新旧宽差 117px 的一半吻合）。改按已知量解析算终宽：
                // 左右内距 + 左右占位 + 左右文字 + 孔宽，不再赌布局时机，一步对中。
                // vc120 老板令（2026-11-28「所有胶囊必须包裹住孔 并保证孔在最中间」）：包孔居中 + 安全钳制
                // vc132 老板令（14:32「向下拉高」）：高度不足孔正中所需时拉高补足（孔居正中），
                // 超出时向下加高不裁字；vc126/131 的「宁裁字不偏心」钳制造场
                int minPh = Math.Max(1, (_cutoutHoleCenterY - UiScale.Dp(8)) * 2);
                if (ph < minPh) { ph = minPh; lp.Height = ph; }
                else lp.Height = ViewGroup.LayoutParams.WrapContent; // 解除上一帧钳制，防陈旧高度裁字
                _toast.LayoutParameters = lp;
                int pw = _toast.PaddingLeft + _toast.PaddingRight + Math.Max(leftW, rightW) * 2 + _cutoutHoleW;
                _toast.TranslationX = _cutoutHoleCenterX - pw / 2f;
                float ty = Math.Max(UiScale.Dp(8), _cutoutHoleCenterY - ph / 2f); // 尽量孔居正中；孔贴顶机型钳 8dp 向下拉高（vc132）
                _toast.TranslationY = ty;
                onPositioned?.Invoke(); // 终位落定（含兜底原位）再亮相，杜绝先现身后跳位
            });
        }
        else
        {
            // vc133 老板令（15:06 拍板方案A）：首颗胶囊在 OnCreate 连接流程亮起时 DecorView 未完成
            // 首次布局，挖孔几何读到 (0,0,0)——直接落兜底位=顶部居中，位置不对（真机实锤仅首次错）。
            // 改为等帧重读几何，拿到孔位即转包孔定位亮相；仍拿不到才落兜底位。
            // vc135 老板令（15:20「首启动胶囊还是有问题」）：vc133 的 3 帧重试在冷启时全部跑在
            // 首次 traversal 之前——Post 队列在视图挂载后立即出队，几何仍是 (0,0,0)，3 次用尽
            // 照样落兜底（真机复现）。改两处：①兜底门槛改「窗口布局完成」（DecorView.IsLaidOut）——
            // 布局没完成前只等不落，无孔机型首帧布局完立即兜底不多等；②重试上限 3→30（16ms 步进
            // ≈0.5s），几何一到即转包孔，首颗亮相即在终位。
            bool decorReady = Window!.DecorView!.IsLaidOut;
            if (!decorReady && _pillGeoRetries < 30)
            {
                _pillGeoRetries++;
                _toast.PostDelayed(() =>
                {
                    if (_cutoutHoleCenterY > 0) _pillGeoRetries = 0;
                    PositionToastPill(onPositioned); // 重读几何再判：就绪转包孔，未就绪继续等，布局完仍无孔落兜底
                }, 16);
                return; // 兜底 lp 不落，防闪现兜底位
            }
            _pillGeoRetries = 0;
            _toast.Orientation = Orientation.Horizontal;
            _toast.SetGravity(GravityFlags.CenterVertical);
            _toastLeft.SetMaxLines(2);
            _toast.SetPadding(UiScale.Dp(16), UiScale.Dp(8), UiScale.Dp(16), UiScale.Dp(8)); // vc150 兼容适配：竖屏维持全胶囊形（vc132 拍板），清横屏收窄内距（10/6）残留
            // vc150 兼容适配（ACE5 四档实拍实锤）：兜底是唯一不重置限宽的分支——横屏竖排分支的
            // segW=Dp(100) 限宽残留到竖屏，ACE5 档 ScreenScale 最大（字宽 61px×5=305px>281px 限宽）
            // 「正在换信号」折成 4+1 两行；其余三档余量仅 3~5px 属侥幸不折。兜底整段进左段，
            // 限宽清到屏宽（与父容器约束等效，恢复无残留首态）。
            int pillFullW = Resources.DisplayMetrics!.WidthPixels;
            _toastLeft.SetMaxWidth(pillFullW);
            _toastRight.SetMaxWidth(pillFullW);
            _toastGap.LayoutParameters = new LinearLayout.LayoutParams(0, 1);
            ((LinearLayout.LayoutParams)_toastBalL.LayoutParameters!).Width = 0; // 非包孔分支占位归零
            ((LinearLayout.LayoutParams)_toastBalR.LayoutParameters!).Width = 0;
            ((LinearLayout.LayoutParams)_toastBalL.LayoutParameters!).Height = 0; // vc131：竖排占位残留清零（横竖互切）
            ((LinearLayout.LayoutParams)_toastBalR.LayoutParameters!).Height = 0;
            _toast.SetMinimumWidth(0); // vc131：解除包孔分支最小尺寸残留
            _toast.SetMinimumHeight(0);
            lp.Gravity = GravityFlags.Top | GravityFlags.CenterHorizontal;
            lp.LeftMargin = 0;
            lp.TopMargin = SafeTopInset(0); // vc120 老板令：兜底分支不再贴死顶边，给安全区顶距
            _toast.TranslationX = 0;
            _toast.TranslationY = 0;
            onPositioned?.Invoke();
        }
        _toast.LayoutParameters = lp;
    }

    /// <summary>vc126 老板令（2026-11-28 口述定稿）：提示文案绕孔排布——孔占中间一位，文字从左到右流。
    /// vc132 老板令（14:33 断点定案）：竖屏文案封顶 10 字，右段恒 2 字/行（len≤8 右 2 字、9-10 右 4 字两行），
    /// 左段每行≤3字限宽；横屏竖排绕孔与无孔兜底维持原口径。</summary>
    private void LayoutToastTextAroundHole(string text)
    {
        ReadCutoutGeometry();
        bool landscape = Resources!.Configuration!.Orientation == Android.Content.Res.Orientation.Landscape;
        if (landscape)
        {
            // vc131 老板令（14:06/14:07）：横屏竖排绕孔——文字从上往下流：上段放满再进下段（孔占中间一位）；
            // 未满一段容量时按「行数差最小、再按宽度差最小」（vc130 同源）找断点，上下贴孔、孔上无字。
            _toastLeft.TextSize = UiScale.Item;
            if (_cutoutHoleCenterY <= 0)
            {
                _toastLeft.Text = text; // 无孔兜底：整段进上段
                _toastRight.Visibility = ViewStates.Gone;
                return;
            }
            float cwLand = Math.Max(1f, _toastLeft.Paint!.MeasureText("字"));
            int segW = Math.Max(UiScale.Px(60), Math.Min((int)(Resources.DisplayMetrics!.WidthPixels / 2f - UiScale.Dp(24)), UiScale.Dp(100)));
            float lineH = _toastLeft.Paint!.TextSize * 1.4f; // 行高（含行距保守估计）
            int screenH = Resources.DisplayMetrics!.HeightPixels;
            int capTopLines = Math.Max(1, (int)((_cutoutHoleCenterY - UiScale.Dp(16)) / lineH));
            int capBotLines = Math.Max(0, (int)((screenH - _cutoutHoleCenterY - UiScale.Dp(16)) / lineH));
            int cpl = Math.Max(1, (int)(segW / cwLand));
            int capTop = cpl * capTopLines;
            int capBot = cpl * Math.Max(1, capBotLines);
            string topText, botText;
            if (text.Length <= capTop + capBot)
            {
                int lo = Math.Max(0, text.Length - capBot), hi = Math.Min(capTop, text.Length);
                int nTop = lo, bestLines = int.MaxValue;
                long bestDiff = long.MaxValue;
                for (int n = lo; n <= hi; n++)
                {
                    int lt = (n + cpl - 1) / cpl, lb = (text.Length - n + cpl - 1) / cpl;
                    int ld = Math.Abs(lt - lb);
                    long wd = Math.Abs((long)_toastLeft.Paint!.MeasureText(text[..n]) - (long)_toastLeft.Paint!.MeasureText(text[n..]));
                    if (ld < bestLines || (ld == bestLines && wd < bestDiff)) { bestLines = ld; bestDiff = wd; nTop = n; }
                }
                topText = text[..nTop];
                botText = text[nTop..];
            }
            else
            {
                topText = text[..capTop]; // 超长：上段放满，余量进下段（MaxLines+省略兜底）
                botText = text[capTop..];
            }
            _toastLeft.SetMaxLines(capTopLines);
            _toastRight.SetMaxLines(Math.Max(1, capBotLines));
            _toastLeft.Text = topText;
            if (string.IsNullOrEmpty(botText)) { _toastRight.Visibility = ViewStates.Gone; _toastRight.Text = ""; }
            else { _toastRight.Text = botText; _toastRight.Visibility = ViewStates.Visible; }
            return;
        }
        if (_cutoutHoleCenterY <= 0)
        {
            _toastLeft.TextSize = UiScale.Item; // vc128：缩字号只作用于竖屏包孔长文案分支，他分支恢复标准档
            _toastLeft.Text = text;
            _toastRight.Visibility = ViewStates.Gone;
            return;
        }
        // vc132 老板令（14:33 断点定案）：文案封顶 10 字；右段恒 2 字/行——len≤8 右 2 字单行、
        // len 9-10 右 4 字两行；左段每行≤3字限宽（限宽定数在 PositionToastPill）。
        // vc127/130「像素宽差最小」断点循环与 >8 长文案缩字号分支退场。
        _toastLeft.TextSize = UiScale.Item;
        if (text.Length > 10) text = text[..10];
        int len = text.Length;
        string leftText, rightText;
        if (len <= 2)
        {
            leftText = text; // 一两个字全放左段，右侧留空
            rightText = "";
        }
        else
        {
            int rc = len <= 8 ? 2 : 4; // 右段字数：≤8 字右 2 字单行；9-10 字右 4 字两行
            leftText = text[..(len - rc)];
            rightText = text[(len - rc)..];
        }
        _toastLeft.Text = leftText;
        if (string.IsNullOrEmpty(rightText)) { _toastRight.Visibility = ViewStates.Gone; _toastRight.Text = ""; }
        else { _toastRight.Text = rightText; _toastRight.Visibility = ViewStates.Visible; }
    }

    /// <summary>信息条（vc53 InfoBar 口径）：顶部居中，自动隐藏；文案即给即显。
    /// vc113 第④单改胶囊：主文案进左段，胶囊包孔重定位；#66 每次亮条重取自适应水墨皮。</summary>
    private void ShowToast(string text)
    {
        UpdatePersistentReadoutVisibility(); // vc153：提示胶囊亮相=常驻读数让位（定稿显隐口径）
        LayoutToastTextAroundHole(text);
        // vc132 老板令（14:29「圆角弧度也不用那么大」）：横屏竖放胶囊圆角收小 14dp，竖屏维持全胶囊形
        // vc6 老板令（12-02 02:08「能收多小收多小 只要不是直线 微弧就行 但要处理圆角」+02:10「横竖屏
        // 都一样的要求」）：横竖屏圆角统一收 3dp 微弧——GradientDrawable 圆角描边正常出弧、四角不出
        // 直角毛边；竖屏包孔定位本就严格孔心居中（tx=孔心−半宽），横屏同口径对齐。
        bool landscape = Resources!.Configuration!.Orientation == Android.Content.Res.Orientation.Landscape;
        _toast.Background = InkTranslucency.PillBackground(this, 3f);
        // vc132 老板令（14:37 总口径）：亮度条与提示胶囊互斥——提示胶囊亮相即收亮度条，不同屏
        if (_hudBright is { } hb && hb.Visibility == ViewStates.Visible)
        {
            hb.Visibility = ViewStates.Gone;
            if (_hudBrightHide is { } h) _main.RemoveCallbacks(h);
        }
        // vc124 老板令（2026-11-28 真机「两个胶囊重叠了」）：空态胶囊与提示胶囊都按包孔定位，同屏必叠——
        // 提示胶囊亮相前空态胶囊临时让位（隐形不撤账），提示胶囊收起后失败态仍在即原位回场。
        if (_emptyPill.Visibility == ViewStates.Visible)
        {
            _emptyPill.Visibility = ViewStates.Invisible;
            _emptyPillDeferredByToast = true;
        }
        // vc117 老板令（2026-11-28）：避让定位不许闪烁——要么不出现，出现就在终位。
        // 先隐形定位，竖屏包孔在 Post 对齐后、其余定位即终位，落定才亮相。
        _toast.Visibility = ViewStates.Invisible;
        // 老板 12-02 令「浮动胶囊和水位显示没有互斥」：亮相前判早了（_toast 还 Invisible，
        // toastUp=false 读数没让位），横屏竖放胶囊与左缘读数同位必叠——亮相即重判让位。
        PositionToastPill(() =>
        {
            _toast.Visibility = ViewStates.Visible;
            UpdatePersistentReadoutVisibility();
        });
        _main.RemoveCallbacks(_toastHide);
        _main.PostDelayed(_toastHide, 2200);
    }

    /// <summary>失败终态驻留空态（v77）：显示至离开失败态；vc113 原型对照令（v31 retry-tag）——
    /// 三件套文案+可点链接，警示橙框横幅（样式见 BuildRoot 装配点）。</summary>
    private void ShowEmptyState()
    {
        // vc126 老板令（2026-11-28「决不允许出现两个胶囊」）：同一时刻只许一颗——空态亮相先顶掉
        // 在亮的提示胶囊（新的顶旧的），并清让位回场账防陈旧恢复；反向（提示顶空态）ShowToast 已有。
        if (_toast.Visibility == ViewStates.Visible)
        {
            _main.RemoveCallbacks(_toastHide);
            _toast.Visibility = ViewStates.Invisible;
            _emptyPillDeferredByToast = false;
        }
        HideControlBar(); // vc115 A1：失败横幅与控制条互斥，横幅出场先收控制条
        SetEmptyPillText();
        // 长播无源退级提示（老板 2026-11-17 拍板）：空态满 5 分钟起如实报已等时长并建议检查网络；
        // vc122 审查修（P2）：记账+起拍提到亮相前，防分支提前 return 跳过。
        _emptyStateAtMs = System.Environment.TickCount64;
        _main.RemoveCallbacks(_emptyHintTick); // 重复亮相不叠拍
        _main.PostDelayed(_emptyHintTick, 30_000);
        // vc126 老板令（2026-11-28「他就不用胶囊了吧 它按照屏幕中间的样式去显示」）：空态退掉胶囊皮，
        // 改屏幕正中纯文字样式（与「正在连接×××」加载文案同位同款）——无包孔定位、无平衡占位，直接亮相。
        if (_emptyPill.LayoutParameters is FrameLayout.LayoutParams lp)
        {
            lp.Gravity = GravityFlags.Center;
            lp.LeftMargin = 0;
            lp.TopMargin = 0;
            _emptyPill.LayoutParameters = lp;
        }
        _emptyPill.TranslationX = 0;
        _emptyPill.TranslationY = 0;
        _emptyPill.Visibility = ViewStates.Visible;
        UpdateEmptyPillSuppression(); // vc122 审查修：亮相后若浮层在位即让位（失败态可能在面板开着时到来）
    }

    /// <summary>空态胶囊文案装配单点（vc124 三段式重构）：左段=状态行（信号中断 · 自动重试中（X/6），
    /// extra=退级提示附加行进第二行），右段=可点链接行（立即重试 · 打开列表）。</summary>
    private void SetEmptyPillText(string? extra = null)
    {
        var session = _manager.Current;
        int attempts = session?.SelfHealAttempts ?? 0;
        // 老板 12-04 令：断流重试次数档含「不限制」（哨兵 0）——分母显 ∞，不显 0 误导
        string capText = MainPlaybackManager.SelfHealMaxAttempts <= 0 ? "∞" : $"{MainPlaybackManager.SelfHealMaxAttempts}";
        _emptyLeft.Text = $"信号中断 · 自动重试中（{attempts}/{capText}）"
            + (string.IsNullOrEmpty(extra) ? "" : $"\n{extra}");
        var right = new SpannableStringBuilder();
        AppendEmptyLink(right, "立即重试", RetryFromEmptyState);
        right.Append(" · ");
        AppendEmptyLink(right, "打开列表", () => { HideEmptyState(); ShowList(); });
        _emptyRight.TextFormatted = right;
        _emptyRight.Visibility = ViewStates.Visible;
    }

    /// <summary>空态链接段装配（原型 azure 蓝 #5E9EDE，无下划线；点击走既有重试/呼列表路径）。</summary>
    private static void AppendEmptyLink(SpannableStringBuilder ssb, string label, Action onClick)
    {
        int start = ssb.Length();
        ssb.Append(label);
        ssb.SetSpan(new EmptyLinkSpan(onClick), start, ssb.Length(), SpanTypes.ExclusiveExclusive);
    }

    /// <summary>空态「立即重试」（接退避账，与 OK 键重试同路：TryManualRetry 成功即原地重放；
    /// 方案⑨胶囊静默化：退避窗内不再弹节奏提示，静默等退避到期）。</summary>
    private void RetryFromEmptyState()
    {
        if (_manager.Current?.State == PlaybackState.Failed
            && _manager.TryManualRetry(_manager.Current.CurrentChannel?.Id ?? string.Empty, out _))
        {
            PlayAt(_currentIndex);
        }
    }

    /// <summary>空态可点链接段（原型 azure 蓝，无下划线；匿名子类持动作不持视图）。</summary>
    private sealed class EmptyLinkSpan : Android.Text.Style.ClickableSpan
    {
        private readonly Action _onClick;
        public EmptyLinkSpan(Action onClick) => _onClick = onClick;
        public override void OnClick(View widget) => _onClick();
        public override void UpdateDrawState(Android.Text.TextPaint paint)
        {
            paint.Color = Color.ParseColor("#5E9EDE"); // 原型 --azure：强调/链接
            paint.UnderlineText = false;
        }
    }

    private void HideEmptyState()
    {
        if (_emptyPill.Visibility != ViewStates.Visible) { _emptyPillSuppressed = false; return; }
        _emptyPill.Visibility = ViewStates.Invisible;
        _main.RemoveCallbacks(_emptyHintTick);
        _emptyPillSuppressed = false; // vc122 审查修：状态离开失败态即清让位账，防陈旧恢复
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
        public SourceEndpoint? SourceEp; // 源子行左格（老板令 12-02：两列网格，一行两个源从左到右流式）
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
        private readonly Func<string?> _drawnUrlOf;   // 正播探针（老板 2026-12-09 令「出画了才算正播」）：真出画的源 URL，null=未出画不撒谎
        private HashSet<string> _favorites;
        private ListTabs.Tab _tab;
        private string _filter = ""; // 筛选令（老板 2026-11-27 20:2x 拍板）：数字=频道号前缀、文字=台名包含
        private List<Row> _rows = new(); // 构造器经 RebuildRows 装配（编译器不跨方法追踪，先给非空初值）
        private IReadOnlyList<string> _favOrder = Array.Empty<string>(); // 收藏顺序（vc53 排序口径；整改挂 Id 主键）
        private Channel? _dragChannel; // vc146 拖动排序：被拖台的原行淡显留缺口，其余行让位
        private readonly HashSet<string> _expanded = new(); // 展开台（老板令 12-02 19:2x 展开选源）：默认全隐藏
        private readonly Action<Channel, SourceEndpoint>? _playSource; // 源格点击=选该源出画（老板令 12-02 两列网格）

        /// <summary>拖动中的台（vc146 拖动排序）：其行淡显占位；null=无拖动。</summary>
        public Channel? DragChannel { get => _dragChannel; set { _dragChannel = value; NotifyDataSetChanged(); } }

        private string? _lastHighlightUrl; // 在播源高亮探针上一拍（老板 2026-12-04 令：列表开着高亮实时跟在播源）
        private string? _lastDrawnUrl;     // 正播探针上一拍（2026-12-09 老板令）：出画账变了也要整表重绑

        /// <summary>在播源高亮实时跟刷（老板 2026-12-04 令「列表开着必须实时反选并保持，内部怎么切源外部实时看到」）：
        /// 探针读当前会话在播 URL 与真出画 URL，任一变了才整表重绑（高亮格跟新 URL 走、正播标记跟出画账走）；
        /// 没变零开销。列表打开瞬间先刷一拍（打开即反选），此后由水位秒泵每拍驱动（250ms 拍，实时跟手）。</summary>
        public void RefreshHighlightIfNeeded()
        {
            var cur = _currentUrlOf();
            var drawn = _drawnUrlOf();
            if (cur == _lastHighlightUrl && drawn == _lastDrawnUrl) return;
            _lastHighlightUrl = cur;
            _lastDrawnUrl = drawn;
            NotifyDataSetChanged();
        }

        public ChannelListAdapter(Context ctx, IReadOnlyList<Channel> channels, HashSet<string> favorites,
            Func<Channel, ChannelHealth> markOf, Func<string?> currentId, ListTabs.Tab tab = ListTabs.Tab.All,
            IReadOnlyList<string>? favoriteOrder = null, Func<string?>? currentUrlOf = null,
            Action<Channel, SourceEndpoint>? playSource = null, Func<string?>? drawnUrlOf = null)
        {
            _ctx = ctx;
            _channels = channels;
            _favorites = favorites;
            _markOf = markOf;
            _currentId = currentId;
            _currentUrlOf = currentUrlOf ?? (() => null);
            _drawnUrlOf = drawnUrlOf ?? (() => null);
            _playSource = playSource;
            _tab = tab;
            _favOrder = favoriteOrder ?? Array.Empty<string>();
            RebuildRows();
        }

        /// <summary>行装配（含展开源子行）：BuildRows 装台行后，展开台在台行下按两列网格铺源子行
        /// （老板令 12-02：一行两个源，从左到右流式；3 源=两行 2+1，4 源=两行 2+2；默认全隐藏）。</summary>
        private void RebuildRows()
        {
            _rows = BuildRows(_channels, _favorites, _tab, _markOf, _favOrder, _filter);
            // 外层从尾向头扫（插行不影响未处理行下标）；台内源子行按行主序升装配（老板令 12-02：
            // 一行两个源从左到右流式——3 源=[1,2]/[3] 即 2+1，4 源=[1,2]/[3,4] 即 2+2）；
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

        /// <summary>台行展开/收起（老板令 12-02 19:2x）：单击切换，展开态跨刷新保留；
        /// 全局单展开（老板令 12-02）：展开新的自动收起上一个，页面永远只有一个展开。</summary>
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

        /// <summary>该台当前是否处于展开态（老板令 12-02：已展开台再点频道行=直接出画播放）。</summary>
        public bool IsExpanded(string channelId) => _expanded.Contains(channelId);

        /// <summary>当前装配的行（宽度随内容重算用）。</summary>
        public IReadOnlyList<Row> Rows => _rows;

        /// <summary>行装配（vc53 DrawerSupport.BuildRows 口径一比一）：
        /// 收藏标签=收藏顺次铺开（按 favoriteOrder，未入册的按频道表序缀后）+空态行；其余标签=收藏成组置顶，无信号分组收口（全部标签），
        /// 装配完无任何频道行补空态行（不白屏）。
        /// 筛选令（老板 2026-11-27 20:2x 拍板）：纯数字=频道号前缀；含非数字=台名包含（不区分大小写）；空=不过滤。</summary>
        private static List<Row> BuildRows(IReadOnlyList<Channel> channels, HashSet<string> favorites,
            ListTabs.Tab tab, Func<Channel, ChannelHealth> markOf, IReadOnlyList<string> favOrder, string filter = "")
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
            IEnumerable<Channel> filtered = baseList.Where(c => !c.Unavailable);
            // 筛选令：纯数字=频道号前缀；含非数字=台名包含（不区分大小写）；空=不过滤
            if (!string.IsNullOrWhiteSpace(filter))
            {
                var f = filter.Trim();
                filtered = f.All(char.IsDigit)
                    ? filtered.Where(c => c.Number.ToString().StartsWith(f, StringComparison.Ordinal))
                    : filtered.Where(c => c.Name.Contains(f, StringComparison.OrdinalIgnoreCase));
            }
            var baseL = filtered.ToList();

            if (tab == ListTabs.Tab.Favorite)
            {
                foreach (var c in favOrdered) rows.Add(new Row { Channel = c });
                if (favOrdered.Count == 0)
                    rows.Add(new Row { Header = "收藏夹是空的，长按频道可收藏", IsNote = true }); // vc113 原型对照令（02 节空态规格）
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

            // v22 第 6/15 项 + vc113 原型对照令（02 节空态规格）：装配完没有任何频道行 → 空态提示；
            // 整表无频道=「还没有可看的频道 / 点右上角 ⟳ 重新获取」（两行）；筛选无命中=「没有匹配」；分类无频道=「该分类暂无频道」
            if (!rows.Any(r => r.Channel != null))
            {
                if (channels.Count == 0)
                {
                    rows.Add(new Row { Header = "还没有可看的频道", IsNote = true });
                    rows.Add(new Row { Header = "点右上角 ⟳ 重新获取", IsNote = true });
                }
                else if (!string.IsNullOrWhiteSpace(filter))
                {
                    rows.Add(new Row { Header = "没有匹配", IsNote = true });
                }
                else
                {
                    rows.Add(new Row { Header = "该分类暂无频道", IsNote = true });
                }
            }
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
            RebuildRows(); // 展开选源批：走统一装配，展开台的源子行不因刷新丢失
            NotifyDataSetChanged();
        }

        /// <summary>筛选令变化（老板 2026-11-27 20:2x 拍板）：重建行装配；空串恢复全量。</summary>
        public void SetFilter(string filter)
        {
            if (_filter == filter) return;
            _filter = filter;
            RebuildRows(); // 展开选源批：走统一装配
            NotifyDataSetChanged();
        }

        /// <summary>订阅新收录频道并入后整体换表（订阅并入批）：重建行并刷新，ItemClick 等接线保持原适配器实例不动。</summary>
        public void ReplaceChannels(IReadOnlyList<Channel> channels)
        {
            _channels = channels;
            RebuildRows(); // 展开选源批：走统一装配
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
            public LinearLayout Meta = null!; // 台名+副标题两行块（vc113 对照原型 02 节 chan-meta）
            public TextView Name = null!;
            public TextView Sub = null!;  // 行副标题：当前台「正在看」/其余「直播频道」
            public TextView Pill = null!; // 路源标（老板 2026-11-27 20:2x 拍板「元素肯定都要」）：每台显示源路数
            public TextView Dot = null!;
            public LinearLayout SourceGrid = null!; // 源两列网格（老板令 12-02）：一行两个源格
            // 源格两行化（老板 2026-12-03 00:5x 令「原来的那种两行的样子」）：上行源名、下行「第X路」，
            // 一行两个的网格排法不变；格子高度随两行内容自然加高（原单行太矮不好点）
            public SourceCell SrcA = null!;  // 左格：上行源名、下行第X路
            public SourceCell SrcB = null!;  // 右格：可空（奇数路末行只有左格）
            // 源格点击载荷（老板令 12-02 点格=选该源出画）：BindRow 只换账，Click 接线在 BuildRowHolder 一次性挂
            // （复用件 BindRow 里 Click += 会逐次叠handler，旧端点残留误播——载荷走 holder 字段不走 View.Tag，Tag 只收 Java 对象）
            public (Channel ch, SourceEndpoint ep)? SrcAPayload;
            public (Channel ch, SourceEndpoint ep)? SrcBPayload;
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
            var h = new RowHolder { Line = new LinearLayout(ctx) { Orientation = Orientation.Horizontal } };
            // vc116⑦：行内左右 8dp（叠加 ListView 8dp 内距=内容对齐 16dp 边线）、垂直 20→12 降行高
            h.Line.SetPadding(UiScale.Dp(8), UiScale.Px(12), UiScale.Dp(8), UiScale.Px(12)); // vc139：行内左右切物理 dp 口径，与列表内距同口径对齐 20dp 边线

            h.Header = new TextView(ctx);
            h.Header.Ellipsize = TextUtils.TruncateAt.End; // vc65：面板钳到半屏等极端场景走省略号，不折行
            InkTranslucency.ApplyReadabilityShadow(h.Header);
            h.Line.AddView(h.Header);

            h.Logo = new ImageView(ctx);
            // 白底可读衬底（2026-12-09 老板令「白色主题下看不清频道图标」）：播放页频道列表此前没垫衬底
            //（壳层列表 7481be4 已垫），白底台标贴白瓷面板即糊——与壳层同口径垫水墨墨色小圆角衬底，
            // 不换主题大方向，浅深两主题下都看得清（台标多为白底设计，深衬底双向可读）
            var logoChip = new Android.Graphics.Drawables.GradientDrawable();
            logoChip.SetShape(Android.Graphics.Drawables.ShapeType.Rectangle);
            logoChip.SetColor(Color.Argb(235, 30, 34, 42)); // 与壳层 InkChip 同源：墨色 92%
            logoChip.SetCornerRadius(UiScale.Dp(6));
            h.Logo.Background = logoChip;
            // vc146 尺寸令（老板 2026-11-28 真机「台标尺寸小了点，肉眼应该跟字体一样大」）：
            // 台标高度=台名（UiScale.Item）实测线高（vc120 肉眼对齐口径），宽按 40:28 原比例放大——
            // 原 40×28 基准是裸像素口径（PxScale≈1 时仅 ≈14dp 物理高），比台名字号矮一截，肉眼偏小；
            // 改跟台名文字同高，随字号档/系统缩放自动走。只动台标与首字占位两处，行内其余元素不碰。
            int logoH = UiScale.TextLineHeight(ctx, UiScale.Item);
            int logoW = (int)(logoH * 40f / 28f + 0.5f);
            h.Line.AddView(h.Logo, new LinearLayout.LayoutParams(logoW, logoH)
            { RightMargin = UiScale.Px(16), Gravity = GravityFlags.CenterVertical });

            h.Placeholder = new TextView(ctx);
            Style(h.Placeholder, InkTranslucency.TextSecondary, UiScale.Item);
            h.Placeholder.Gravity = GravityFlags.Center;
            h.Placeholder.SetBackgroundColor(Color.ParseColor(InkTranslucency.PlaceholderColor));
            h.Line.AddView(h.Placeholder, new LinearLayout.LayoutParams(logoW, logoH) // vc146：与台标同框（#61 尺寸令补漏口径不变）
            { RightMargin = UiScale.Px(16), Gravity = GravityFlags.CenterVertical });

            h.Spacer = new View(ctx);
            h.Line.AddView(h.Spacer, new LinearLayout.LayoutParams(0, 1) { RightMargin = UiScale.Px(16) }); // 无信号行行首不放台标（v4 定稿状态2）

            h.Num = new TextView(ctx) { Gravity = GravityFlags.Right };
            Style(h.Num, InkTranslucency.TextSecondary, UiScale.Item);
            InkTranslucency.ApplyReadabilityShadow(h.Num);
            h.Num.SetPadding(0, 0, UiScale.Px(32), 0);
            // vc120 老板令（2026-11-28「列表页的行元素也没有对齐」）：编号跟台名块同一垂直居中基准
            h.Line.AddView(h.Num, new LinearLayout.LayoutParams(-2, -2) { Gravity = GravityFlags.CenterVertical });

            h.Star = new TextView(ctx) { Gravity = GravityFlags.CenterVertical }; // vc117 令6：收藏点垂直居中
            Style(h.Star, InkTranslucency.StarColor, UiScale.Item);
            InkTranslucency.ApplyReadabilityShadow(h.Star);
            h.Star.SetPadding(0, 0, UiScale.Px(24), 0);
            h.Line.AddView(h.Star, new LinearLayout.LayoutParams(-2, -2) { Gravity = GravityFlags.CenterVertical }); // vc120：布局重力修正（原误挂视图重力仍顶对齐）

            // 台名+副标题两行块（vc113 对照原型 02 节 chan-meta：chan-name 上、chan-sub 下）
            h.Meta = new LinearLayout(ctx) { Orientation = Orientation.Vertical };
            h.Name = new TextView(ctx);
            h.Name.Ellipsize = TextUtils.TruncateAt.End; // vc65：半屏钳制兜底，宁省略不折行
            InkTranslucency.ApplyReadabilityShadow(h.Name);
            h.Meta.AddView(h.Name, new LinearLayout.LayoutParams(-2, -2));
            h.Sub = new TextView(ctx);
            Style(h.Sub, InkTranslucency.TextSecondary, UiScale.Caption);
            InkTranslucency.ApplyReadabilityShadow(h.Sub);
            h.Meta.AddView(h.Sub, new LinearLayout.LayoutParams(-2, -2));
            h.Line.AddView(h.Meta, new LinearLayout.LayoutParams(0, -2, 1f) { Gravity = GravityFlags.CenterVertical }); // vc115 D1：weight=1 占余宽，修 vc113 宽 0 不可见

            // 路源标（老板 2026-11-27 20:2x 拍板「元素肯定都要」；v26 olist 口径）：圆角小胶囊显示源路数，
            // 紧跟台名，状态点之前；半透明浅底+次色字，不抢台名主视觉
            h.Pill = new TextView(ctx) { Gravity = GravityFlags.Center };
            Style(h.Pill, InkTranslucency.TextSecondary, UiScale.Caption);
            var pillBg = new Android.Graphics.Drawables.GradientDrawable();
            pillBg.SetShape(Android.Graphics.Drawables.ShapeType.Rectangle);
            pillBg.SetCornerRadius(UiScale.Px(10));
            pillBg.SetColor(Color.ParseColor(InkTranslucency.PaperPillBg)); // 纸色 20% 透明底
            h.Pill.Background = pillBg;
            h.Pill.SetPadding(UiScale.Px(12), UiScale.Px(2), UiScale.Px(12), UiScale.Px(2));
            var pillLp = new LinearLayout.LayoutParams(-2, -2) { LeftMargin = UiScale.Px(12), Gravity = GravityFlags.CenterVertical };
            h.Line.AddView(h.Pill, pillLp);

            h.Dot = new TextView(ctx) { Gravity = GravityFlags.CenterVertical }; // vc117 令6：状态点垂直居中
            h.Dot.SetPadding(UiScale.Px(24), 0, 0, 0);
            InkTranslucency.ApplyReadabilityShadow(h.Dot);
            h.Line.AddView(h.Dot, new LinearLayout.LayoutParams(-2, -2) { Gravity = GravityFlags.CenterVertical }); // vc120：布局重力修正（原误挂视图重力仍顶对齐）

            // 源两列网格（老板令 12-02：一行两个源，从左到右流式；2026-12-03 两行化=上行源名、下行第X路）。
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

        /// <summary>源格视图（老板令 12-02 两列网格；2026-12-03 两行化）：上行源名、下行「第X路」，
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

        /// <summary>源格绑定（老板令 12-02 两列网格；2026-12-03 两行化）：上行源名、下行「第X路」
        /// （删「共Y路」）；在播源标记改文字口径（老板 2026-12-04 令，与电视版统一）：源名旁「正播」金字，
        /// 不再描边加粗抢选中视觉；空格 Invisible 占位保半宽。
        /// 正播口径（2026-12-09 老板令「出画了才算正播明白吗」）：drawnUrl=真出画的源 URL（纹理出画账），
        /// 不再吃「会话在播 URL」——未出画=null=不撒谎。</summary>
        private void BindSourceCell(SourceCell cell, SourceEndpoint? ep, int ordinal, string? drawnUrl)
        {
            if (ep is null)
            {
                cell.Root.Visibility = ViewStates.Invisible; // 占位保半宽（右格空时左格仍居半宽）
                cell.Root.Background = null;
                return;
            }
            cell.Root.Visibility = ViewStates.Visible;
            bool epCur = drawnUrl is { } u && u == ep.Url;
            cell.Name.Text = SourceLabels.Of(ep);
            Style(cell.Name, InkTranslucency.TextSecondary, UiScale.Caption);
            cell.Name.Typeface = Typeface.Default!; // 复用件显式回置，防上一行粗体残留
            cell.Ord.Text = epCur ? $"正播 · 第 {ordinal} 路" : $"第 {ordinal} 路";
            Style(cell.Ord, epCur ? InkTranslucency.StarColor : InkTranslucency.TextSecondary, UiScale.Caption);
            cell.Ord.Typeface = epCur ? Typeface.DefaultBold! : Typeface.Default!; // 复用件显式回置
            cell.Root.Background = null; // 在播不画格级描边（与选中效果分层，双端统一）
        }

        /// <summary>源格子件（2026-12-03 两行化）：Root=竖排容器，Name=上行源名，Ord=下行第X路。</summary>
        private sealed class SourceCell
        {
            public LinearLayout Root = null!;
            public TextView Name = null!;
            public TextView Ord = null!;
        }

        private void BindRow(RowHolder h, Row row)
        {
            var ctx = _ctx;
            // vc146 拖动排序：被拖台原行淡显留缺口（原生拖图标手感），其余行回置不透明
            h.Line.Alpha = row.Channel is not null && _dragChannel?.Id == row.Channel.Id ? 0.15f : 1f;
            if (row.Header != null)
            {
                // 分组/空态行：只有标题（vc53 v22 第 15 项：空态行次色平铺，不作分组标题渲染）
                bool isNote = row.IsNote;
                Style(h.Header, isNote ? InkTranslucency.TextSecondary : InkTranslucency.IsDark ? "#A9CFEC" : "#3D6E9E", UiScale.Caption);
                h.Header.Text = row.Header;
                h.Header.Visibility = ViewStates.Visible;
                h.Logo.Visibility = ViewStates.Gone;
                h.Placeholder.Visibility = ViewStates.Gone;
                h.Spacer.Visibility = ViewStates.Gone;
                h.Num.Visibility = ViewStates.Gone;
                h.Star.Visibility = ViewStates.Gone;
                h.Meta.Visibility = ViewStates.Gone;
                h.SourceGrid.Visibility = ViewStates.Gone; // 复用回置：分组行不残留源格
                h.Line.SetBackgroundColor(Color.Transparent);
                return;
            }

            // 源子行（老板令 12-02 两列网格）：隐藏 Meta 等全部频道元素，显示 SourceGrid；
            // 左格=SourceEp（低序号）、右格=SourceEp2（可空）；在播源格白字加粗+格级描边（不占整行）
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
                h.Meta.Visibility = ViewStates.Gone;
                h.Line.SetBackgroundColor(Color.Transparent); // 源子行不画整行描边，高亮改画在格上
                h.SourceGrid.Visibility = ViewStates.Visible;
                var drawnUrl = _drawnUrlOf(); // 正播标记改吃出画账（老板 2026-12-09 令「出画了才算正播」）：
                                              // 探针只在会话当前源真出画后记 URL，未出画=null=不撒谎
                BindSourceCell(h.SrcA, ep, row.SourceOrdinal, drawnUrl);
                BindSourceCell(h.SrcB, row.SourceEp2, row.SourceOrdinal2, drawnUrl);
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
            h.Name.Text = ch.Name;
            Style(h.Name, isCur ? InkTranslucency.PaperToken : InkTranslucency.TextSecondary, UiScale.Item);
            h.Name.Typeface = isCur ? Typeface.DefaultBold! : Typeface.Default!; // 复用件必须显式回置，防上一行粗体残留
            // vc115 D2：当前台改 deep #3D6E9E 描边（原型 .chan-row.current），去棕色 Accent 填充。
            // vc117 令6：描边内收与行内容同边线；vc121 老板拍板方案A（2026-11-28 真机「框线盖到台标」）：
            // 描边盒内缩改 4dp——vc124 老板令（2026-11-28 真机「框线还是压台标」实锤：低缩放档 4dp≈2px，
            // 描边与台标视觉压线）内缩 4dp 退场，改 0 内缩——vc142 起描边随列表内距画在 20dp 边线上
            //（与页头/筛选框同线），行内容再内缩 8dp 呼吸边，行内元素位置一概不动
            if (isCur)
            {
                var curBg = new Android.Graphics.Drawables.GradientDrawable();
                curBg.SetShape(Android.Graphics.Drawables.ShapeType.Rectangle);
                curBg.SetColor(Color.Transparent);
                curBg.SetStroke(UiScale.Px(1), Color.ParseColor("#3D6E9E"));
                curBg.SetCornerRadius(UiScale.Px(12));
                h.Line.Background = curBg;
            }
            else
            {
                h.Line.SetBackgroundColor(Color.Transparent);
            }
            h.Meta.Visibility = ViewStates.Visible;
            // 行副标题（vc113 对照原型 02 节 chan-sub）：当前台「正在看」、其余「直播频道」
            h.Sub.Text = isCur ? "正在看" : "直播频道";
            Style(h.Sub, isCur ? InkTranslucency.StarColor : InkTranslucency.TextSecondary, UiScale.Caption);

            // 路源标（老板 2026-11-27 20:2x 拍板「元素肯定都要」；vc121 实数令 2026-11-28 05:4x 拍板）：
            // 显示该台实际可用源路数=主源+备援注册表候选+订阅同台源（与播放备援队列 FallbackQueueSource 同口径，
            // 不再只数主源恒显 1 路）；0 路（异常态）不显
            var srcCount = ch.SourceEndpoints.Count + FallbackQueueSource.FromRegistry(ch).Count;
            h.Pill.Text = $"{srcCount}路";
            h.Pill.Visibility = srcCount > 0 ? ViewStates.Visible : ViewStates.Gone;

            // 可连状态标识（v1.0.8 预检握手）：绿点可用 · 灰点检测中/未探 · 红叉连不上；
            // 未探态提亮 #8894A0→#A9B7C5（走查令 2026-11-27：深底对比度 4.4:1→6.6:1，CCTV4/CCTV7 状态点看不清）
            var (mark, color) = _markOf(ch) switch
            {
                ChannelHealth.Alive => ("●", "#7ED182"),
                ChannelHealth.Dead => ("✕", "#E97F7F"),
                ChannelHealth.Checking => ("●", InkTranslucency.DotIdleColor),
                _ => ("●", InkTranslucency.DotIdleColor),
            }; // 2026-12-09 看得清令：检测中/未探灰改主题随动（浅色白底浅灰点看不清）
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
            BindRow(holder, row);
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
