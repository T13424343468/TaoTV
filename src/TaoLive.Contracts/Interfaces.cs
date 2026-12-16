namespace TaoLive.Contracts;

// ============ L1 内核接口（最小公共能力集 + 缓冲控制） ============
// 主契约只含三端公共能力；ExoPlayer 与 Win 内核能力差异全部走 IPlayerKernelExtensions。
// 内核不懂频道、备源等业务概念。

public interface IPlayerKernel
{
    Task LoadAsync(string url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct);
    Task PlayAsync(CancellationToken ct);
    Task PauseAsync(CancellationToken ct);
    Task StopAsync(CancellationToken ct);
    Task<KernelState> GetStateAsync(CancellationToken ct);
    Task<BufferStats> GetBufferStatsAsync(CancellationToken ct);

    /// <summary>出画时刻（出画快度量点）。主线程派发。</summary>
    event EventHandler<FirstFrameEventArgs> FirstFrameRendered;
    /// <summary>错误（含错误分类与 HEVC 解码归因）。主线程派发。</summary>
    event EventHandler<KernelErrorEventArgs> ErrorOccurred;
    /// <summary>缓冲状态变化（抖动检测输入）。后台线程。</summary>
    event EventHandler<BufferingEventArgs> BufferingChanged;
}

/// <summary>端特有能力走扩展，不进主契约，防止 Win 适配层膨胀成假内核。</summary>
public interface IPlayerKernelExtensions
{
    /// <summary>起播水位/持续播放水位（毫秒）——「播放稳」的内核抓手，4.4 抖动应对经此下发。</summary>
    Task SetBufferConfigAsync(BufferConfig config, CancellationToken ct);
    /// <summary>字幕/音轨（端特有）。</summary>
    Task SetTrackAsync(TrackSelection selection, CancellationToken ct);
    /// <summary>接输出面（vc8 主链切换）：传入 Surface 句柄；起播前挂面，换台重挂不重建设置。</summary>
    Task AttachSurfaceAsync(IntPtr surfaceHandle);
    /// <summary>摘输出面：换源/换台/退出前必调，防黑屏花屏。重复 detach 无害。</summary>
    Task DetachSurfaceAsync();
}

/// <summary>
/// 预装载能力（对帧切回，老板 2026-12-02 拍板①口径）：主源在后台第二实例装载到
/// 「已取到画」（解码器热、首帧已解码），激活时才对帧换屏——不黑屏不转圈。
/// 内核不支持此能力时会话层走降级路径（探活+同步换线）。
/// </summary>
public interface IPreloadCapableKernel
{
    /// <summary>后台预装载：第二实例离屏解码到首帧即返回 true；装载失败/流不可用返回 false。
    /// 预装载期间不占真输出面、不向会话层报事件（首帧/错误都改道预装载账）。</summary>
    Task<bool> PreloadAsync(string url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct);
    /// <summary>激活预装载实例：对帧换屏（新实例接真输出面接棒，旧实例随后退）。
    /// 无在途预装载或激活失败返回 false。</summary>
    Task<bool> ActivatePreloadedAsync(CancellationToken ct);
    /// <summary>弃预装载：切回取消/超时/换台时释放第二实例，幂等无害。</summary>
    Task DiscardPreloadedAsync();
}

/// <summary>
/// 对帧对音指纹能力（老板 2026-12-06 终版口径）：主实例与预装载实例的音/帧指纹窗口。
/// 内核不支持此能力时会话层跳过比对直接走兜底（现状口径），播放永不被挡。
/// </summary>
public interface IFingerprintCapableKernel
{
    /// <summary>取主实例与预装载实例的指纹窗口（音指纹旧→新序；帧指纹随附）。
    /// 任一侧未就绪返回 false（会话层走兜底）。</summary>
    bool TryGetFingerprints(out long[] mainAudio, out long[] preAudio, out long[] preFrame, out double audioBlockMs);
    /// <summary>预装载首帧是否疑似黑帧/静帧（帧指纹健康校验；指纹缺位返回 false=不作数）。</summary>
    bool IsPreloadFrameSuspicious { get; }
}

/// <summary>
/// 解码器并发能力（三备机型降级判据，方案档五.4）：按系统解码器并发上限定档（三备/双备/单路）。
/// 内核不支持此能力时会话层按三备起步，运行时创建解码实例失败自动再降一级。
/// </summary>
public interface IDecoderCapacity
{
    /// <summary>视频解码器并发实例上限（系统探得；探不到按 3 兜底）。</summary>
    int DecoderInstanceCap { get; }
}

/// <summary>
/// 变速追帧能力（静默重连极致化批，老板 2026-12-03 拍板 C）：内核播放速率口。
/// 追帧口径：深落后 1.1x 慢追、追平回 1.0，音调不变（时间拉伸不改音高）；
/// 内核不支持时会话层跳边兜底，不重复尝试。
/// </summary>
public interface IPlaybackSpeedKernel
{
    /// <summary>设置播放速率（1.0=原速）。返回 false=内核不支持或当前不可用，会话层记账后不再尝试。</summary>
    Task<bool> SetSpeedAsync(float speed, CancellationToken ct);
}

/// <summary>
/// 对帧寻位能力（对帧精度批，老板 2026-12-04 令「进来对准，秒内」）：换屏/重连/换线后按旧播放
/// 位置寻位续播，消除「出过画又倒回两秒再出」与重连跳直播头的内容跳变。内核不支持此能力时
/// 会话层跳过对准（现状口径），不挡换线不挡起播。
/// </summary>
public interface IPositionSeekKernel
{
    /// <summary>窗口内绝对寻位（毫秒，相对当前清单窗口头）。时间轴未就绪挂账，就绪沿自动落位；
    /// 越界由内核按可寻窗口钳制。喂水窗口头已按 PDT 裁到目标段时，偏移即段内微调（亚秒级）。</summary>
    Task SeekToWindowOffsetAsync(long offsetMs, CancellationToken ct);
    /// <summary>从当前播放位置回退（毫秒）。未就绪挂账，就绪沿自动落位；直播窗口头钳制。</summary>
    Task SeekBackAsync(long backMs, CancellationToken ct);
}

/// <summary>
/// 预装寻位就绪等待（激活沿空窗修复批 2026-12-14，老板拍板）：寻位提前到激活前落位，
/// 等新位置首帧解出来再换屏——旧画面撑到新画面就绪，激活沿零空窗。内核不支持此能力时
/// 会话层沿现状口径（挂账激活沿落位，激活沿解码空窗兜底），不挡换屏。
/// </summary>
public interface IPreloadSeekReadyKernel
{
    /// <summary>挂就绪闩（寻位前调，防就绪沿抢跑）。幂等：重复挂覆盖旧闩。</summary>
    void ArmPreloadSeekReady();
    /// <summary>等预装在新位置解出首帧；超时/未挂闩返回 false（交激活沿兜底，不挡换屏）。</summary>
    Task<bool> WaitForPreloadSeekReadyAsync(int timeoutMs, CancellationToken ct);
}

/// <summary>
/// 解码帧账能力（状态循环判定输入，老板 2026-12-11 令「状态＋循环判定」）：内核累计出帧数。
/// 会话层状态循环每拍读差值判「帧在不在跳」。安卓内核逐帧自增；Win 内核 MF 无逐帧回调，
/// 以播放位置推进拍代账（12-11 令「Win 补帧账」落口径，差值判活语义一致）。
/// </summary>
public interface IFrameAccountKernel
{
    /// <summary>累计出帧数（每帧自增；跨装载不清零，会话层按差值判帧活）。</summary>
    long RenderedFrames { get; }
}

/// <summary>
/// 源码率台阶能力（画质档位九级台阶·源自适应，老板 2026-12-06 定稿）：内核探得的当前流
/// 可选视频码率集合（升序）。内核不支持此能力或未探得返回 null（端壳按全台阶口径走）。
/// </summary>
public interface ISourceLadderKernel
{
    /// <summary>源实有视频码率集合（bps，升序去重）；未探得/单值流返回原值或 null。</summary>
    long[]? SourceVideoBitrates { get; }
}

/// <summary>
/// 预装解码按需控制（备路按需解码，老板 2026-12-06 拍板）：预热实例备到首帧即停手
/// （解码器占住、首帧留着）；进预警带才开解攒指纹；水位回健康带停解。内核不支持此能力时
/// 会话层走现状口径（预热常开），播放不受影响。
/// </summary>
public interface IPreloadDecodeControlKernel
{
    /// <summary>重新开解：先对准直播边（SeekToDefaultPosition）再续解攒指纹（指纹环账先清后攒）。
    /// 无在途预装载返回 false。</summary>
    Task<bool> ResumePreloadDecodeAsync(CancellationToken ct);
    /// <summary>停解：解码器占住、首帧留着，指纹停攒。幂等无害。</summary>
    Task PausePreloadDecodeAsync(CancellationToken ct);
    /// <summary>当前是否在解（会话层状态账对账用）。</summary>
    bool IsPreloadDecodeActive { get; }
}

// ============ L2 会话层接口（内部层接口，不对界面暴露） ============
// L2 只经 L3 只读快照拿源列表，紧急换源走申请（由 L3 执行写），杜绝两处写竞争。

public interface ISessionManager
{
    /// <summary>换台/起播唯一入口；防抖合并（窗口期内只执行最后一次）；幂等（连按同一频道只执行一次）。
    /// pinUrl 指定源起播（老板令 12-02 19:2x 手动选源）：点名源行起播用，空=评分自动选。</summary>
    Task<IPlaybackSession> StartOrSwitchAsync(long channelId, CancellationToken ct, string? pinUrl = null);
    Task StopAsync(CancellationToken ct);
    IPlaybackSession? Current { get; }
    /// <summary>状态迁移通知（转 L4 事件）。主线程派发。</summary>
    event EventHandler<SessionEventArgs> SessionChanged;
}

public interface IPlaybackSession : IAsyncDisposable
{
    long ChannelId { get; }
    PlaybackState State { get; }
    SourceInfo? CurrentSource { get; }
    /// <summary>真实上屏账（整改红3，2026-12-09 老板令）：当前画面真实在屏的源——首帧上屏沿记，
    /// 全停重装沿清；与 CurrentSource（装载账）区分，端壳探针/金字挂此账不挂装载账。</summary>
    SourceInfo? OnScreenSource { get; }
    /// <summary>断流自救入口。换台请求与自救竞争时换台优先，自救随旧会话取消。</summary>
    Task RequestRecoveryAsync(RecoveryReason reason, CancellationToken ct);
}

/// <summary>习惯预热（4.3）：常看 Top N 优先，邻台只作次级候选；预热不抢播放（受播放优先资源闸约束）。</summary>
public interface IPreheatService
{
    Task WarmupAsync(IReadOnlyList<long> channelIds, CancellationToken ct);
    Task InvalidateAsync(long channelId, CancellationToken ct);
}

// ============ L3 服务层接口（内部服务） ============
// 源池维护归 L3（唯一写 sources 状态的地方）；不碰播放画面与内核。

public interface IFeedSyncService          // 订阅源与内置数据同步（4.1/4.2 供给侧）
{
    Task SyncFeedAsync(long feedId, CancellationToken ct);       // 拉取单个订阅源并合并
    Task SyncAllDueAsync(CancellationToken ct);                  // 刷新所有到期订阅源（后台定时调）
    Task SeedBuiltinAsync(CancellationToken ct);                 // 首启/库重建时灌内置频道数据
    Task<IReadOnlyList<FeedInfo>> GetFeedsAsync(CancellationToken ct);
    Task<long> AddFeedAsync(string name, string url, string format, CancellationToken ct);
    Task RemoveFeedAsync(long feedId, CancellationToken ct);     // 内置源拒绝删除
}

public interface IProbeScheduler           // 探活调度（4.2/4.3 供血）
{
    Task RunDueAsync(CancellationToken ct);                      // 处理到期探活任务（后台循环调）
    Task EnqueueAsync(long sourceId, bool priority, CancellationToken ct);   // 插队重探
    Task ResurrectAsync(long sourceId, CancellationToken ct);    // 拉黑源复活重探
}

public interface IWatchStatsService        // 观看习惯统计（4.3）
{
    Task RecordAsync(long channelId, int watchSeconds, CancellationToken ct);
    Task<IReadOnlyList<long>> GetTopHabitChannelsAsync(int topN, CancellationToken ct);
}

public interface IResourceService          // 台标等资源
{
    Task<string?> ResolveAsync(string resKey, CancellationToken ct);  // 相对路径→端内绝对路径
}

public interface ISettingsService          // 设置读写（内部实现，L4 同名契约转调）
{
    Task<string?> GetAsync(string key, CancellationToken ct);
    Task SetAsync(string key, string? value, CancellationToken ct);
}

public interface IEpgService               // 节目单（2.13，随订阅刷新合并）
{
    Task<IReadOnlyList<EpgProgram>> GetProgramsAsync(long channelId, CancellationToken ct);
    Task<EpgProgram?> GetCurrentProgramAsync(long channelId, CancellationToken ct);
    /// <summary>订阅刷新时合并（无节目单数据不调用）。</summary>
    Task MergeAsync(long channelId, IReadOnlyList<EpgProgram> programs, CancellationToken ct);
}

/// <summary>播放优先资源闸（4.2/4.3/4.9）：探活与预热抢带宽时播放优先，弱网自动让路。</summary>
public interface IResourceGate
{
    /// <summary>申请非播放类网络动作（探活/预热/台标下载）；播放高峰或弱网时返回 false 等待。</summary>
    bool TryAcquire(string purpose, out IDisposable lease);
    /// <summary>当前是否弱网档位。</summary>
    bool IsWeakNetwork { get; }
    /// <summary>播放状态回报：起播置 true，停止/出错置 false（L2 会话层调用）。</summary>
    void SetPlaybackActive(bool active);
    /// <summary>当前是否播放期（性能刀③「备路候而不跑」探针输入：在播且健康才让备路歇）。</summary>
    bool IsPlaybackActive { get; }
    /// <summary>播放水位回报（毫秒）：会话层随缓冲回调上报；目标水位=当前缓冲档位满水位。</summary>
    void SetPlaybackWaterMs(long bufferedMs, long targetMs);
    /// <summary>后台动作放行判定（老板 2026-12-02 令）：无播放放行；有播放仅水位中线（目标一半）以上放行。</summary>
    bool PlaybackHealthy { get; }
    /// <summary>2026-12-16 八刀之一（老板令）：只读水位账（毫秒）——备路探针用比中线更高的提前线判定
    /// 升全量时机；探活/外发闸口径不动。</summary>
    long PlaybackWaterMs { get; }
    /// <summary>当前缓冲档位满水位（毫秒）：八刀之一提前线的分母。</summary>
    long PlaybackTargetMs { get; }
}

/// <summary>
/// 取票闸（vc8 主链切换致命项下沉，对账清单#1）：Web 取票口先换真实流地址再喂内核，
/// API 取票地址直喂内核=「容器格式不支持」根因（云测 run 46631458862 实锤）。
/// L3 装载路径可选依赖；实现由组合根装配（包取票协议与坏票轮换账）。
/// </summary>
public interface ITicketGate
{
    /// <summary>洗过指纹的普通浏览器 UA（频道未带 UA 时内核请求统一兜底，防 CDN 4xx 指纹——旧线 2026-11-27 真机实锤口径）。</summary>
    string FallbackUserAgent { get; }
    /// <summary>装载前取票：返回真实流地址；null=取票失败（会话按错误口径收口/换线，不吃死票硬撞）。</summary>
    Task<string?> ResolveAsync(SourceInfo source, long channelId, CancellationToken ct);
    /// <summary>坏票轮换：按最近喂内核的播放地址反查换新票；null=换不到（上抛会话自救）。</summary>
    Task<string?> ReissueAsync(string failingUrl, CancellationToken ct);
    /// <summary>共享水代理别名登记（12-13 真机实锤 502 撞墙根因）：主装载改指本地代理后，内核报错
    /// 地址是代理地址（127.0.0.1），坏票轮换按票址反查必落空＝坏票永远换不出去。装载沿登记
    /// 「代理地址→端点」别名，轮换按别名反查换新票。</summary>
    void RegisterProxyAlias(string proxyUrl, string ticketUrl);
    /// <summary>竞速路独立取票（三备6路铁律 2026-12-13 老板令「没一路从头到尾都是单独的」）：
    /// 每路各取各的票——不读共享票缓存、不回写共享账，一张票只喂一路；坏票该路自己重取，
    /// 死一路不牵连别路。默认退化为共享口径（测试桩兼容），组合根实现覆盖。</summary>
    Task<string?> ResolveIndependentAsync(SourceInfo source, long channelId, CancellationToken ct)
        => ResolveAsync(source, channelId, ct);
}

// ============ L4 契约层接口（三端唯一调用面） ============

public interface IChannelService
{
    /// <summary>分页渐进渲染：数千频道大列表不卡界面，界面按批加载。</summary>
    Task<IReadOnlyList<ChannelInfo>> GetChannelsAsync(string? category, int offset, int limit, CancellationToken ct);
    Task<IReadOnlyList<ChannelInfo>> SearchChannelsAsync(string keyword, CancellationToken ct);
    Task<ChannelDetail> GetChannelDetailAsync(long channelId, CancellationToken ct);
    Task RefreshChannelsAsync(CancellationToken ct);   // 手动触发全量刷新（内置+订阅）
}

public interface IPlaybackService
{
    Task PlayAsync(long channelId, CancellationToken ct);        // 换台/起播唯一入口
    /// <summary>点名源播放（老板令 12-02 19:2x 展开选源）：点源行=手动选源，同台在播原地切线，否则钉住该线起播；源不存在回退自动选。</summary>
    Task PlaySourceAsync(long channelId, long sourceId, CancellationToken ct);
    Task StopAsync(CancellationToken ct);
    Task<PlaybackState> GetStateAsync(CancellationToken ct);     // 状态可查
    /// <summary>主线程派发。</summary>
    event EventHandler<PlaybackStateChangedEventArgs> StateChanged;
    /// <summary>主线程派发。</summary>
    event EventHandler<SourceSwitchedEventArgs> SourceSwitched;
    /// <summary>主线程派发。</summary>
    event EventHandler<PlaybackErrorEventArgs> ErrorOccurred;
}

public interface ISourceService
{
    Task<IReadOnlyList<SourceInfo>> GetSourcesAsync(long channelId, CancellationToken ct);
    Task<SourceInfo> AddSourceAsync(long channelId, string url, string sourceType, CancellationToken ct);
    Task RemoveSourceAsync(long channelId, long sourceId, CancellationToken ct);
    Task ProbeAsync(long sourceId, CancellationToken ct);        // 手动触发单源探活
    Task SetPriorityAsync(long channelId, long sourceId, int priority, CancellationToken ct);
}

public interface IFavoriteService
{
    Task<IReadOnlyList<ChannelInfo>> GetAllFavoritesAsync(CancellationToken ct);
    Task AddFavoriteAsync(long channelId, CancellationToken ct);      // 幂等
    Task RemoveFavoriteAsync(long channelId, CancellationToken ct);
}

public interface IUserSettingsService     // L4 对外契约（与 L3 ISettingsService 同形，内部转调）
{
    Task<string?> GetSettingAsync(string key, CancellationToken ct);
    Task SetSettingAsync(string key, string? value, CancellationToken ct);
}

public interface IUserEpgService          // L4 对外契约（内部转调 L3 IEpgService）
{
    Task<IReadOnlyList<EpgProgram>> GetProgramsAsync(long channelId, CancellationToken ct);  // 无节目单返回空列表
    Task<EpgProgram?> GetCurrentProgramAsync(long channelId, CancellationToken ct);
}
