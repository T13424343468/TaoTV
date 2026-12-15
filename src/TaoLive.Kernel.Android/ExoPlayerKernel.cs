using Android.Content;
using Android.OS;
using Android.Runtime;
using Android.Views;
using AndroidX.Media3.Common;
using AndroidX.Media3.Common.Audio;
using AndroidX.Media3.DataSource;
using AndroidX.Media3.ExoPlayer;
using AndroidX.Media3.ExoPlayer.Analytics;
using AndroidX.Media3.ExoPlayer.Audio;
using AndroidX.Media3.ExoPlayer.MediaCodec;
using AndroidX.Media3.ExoPlayer.Source;
using AndroidX.Media3.ExoPlayer.Video;
using Java.Lang;
using Java.Nio;
using TaoLive.Contracts;
using TaoLive.Foundation;
using TaoLive.Playback;
using MediaItemLiveConfiguration = AndroidX.Media3.Common.MediaItem.LiveConfiguration;

namespace TaoLive.Kernel.Android;

/// <summary>
/// 安卓内核适配：Media3/ExoPlayer 实现（老板 2026-12-01 令「ExoPlayer 回归任发动机」）。
/// 本地 NuGet 缓存实有 Xamarin.AndroidX.Media3.* 1.11.1（此前「无货」系包名误记，正确包名 Xamarin.AndroidX.Media3.*）。
/// 新写不复用 vc183 内核代码（加速令「不要用代码」）；HEVC 走设备硬解（ExoPlayer 由 MediaCodec 选路），
/// 解码失败经 OnPlayerError 归因（解码类错误名归为解码能力问题，不与网络故障混报）。
/// 自定义请求头（Referer/UA）经 DefaultHttpDataSource.Factory 落地——MediaPlayer 的头通道缺口在此补齐。
/// 线程口径（真机 2026-12-01 实锤）：ExoPlayer 全部操作必须在创建线程（主 Looper）调用，
/// 会话层从后台线程进 LoadAsync——内核统一投递主线程执行，读数经主线程快照回传。
/// 对帧切换（老板 12-02 令「所有内部机制切换都按对帧口径」）：第二实例离屏解码到首帧
/// （解码器热、帧已到手）才激活换屏接棒——自动换备源与无感切回同走此路，不黑屏不转圈。
/// 引擎挂点（AI 版基线纠偏批 2026-12-03，老板令「拿历史版本去做」）：宿主注入 VideoSinkFactory 时，
/// 解码输出经引擎管线（AI 优化→音画质收尾→上屏）；工厂未注入/挂点失败/失活=直出，播放永不被引擎挡住。
/// </summary>
public sealed class ExoPlayerKernel : KernelBase, IPlayerKernel, IPlayerKernelExtensions, IPreloadCapableKernel, IPlaybackSpeedKernel, IPositionSeekKernel, IDecoderCapacity, IVideoSinkDiagnostics, IFingerprintCapableKernel, IPreloadDecodeControlKernel, ISourceLadderKernel, IFrameAccountKernel, IPreloadSeekReadyKernel, IDisposable
{
    private readonly Context _context;
    private readonly Handler _main = new Handler(Looper.MainLooper!);
    private IExoPlayer? _player;
    private readonly object _lock = new();
    private KernelState _state = KernelState.Idle;
    private BufferConfig _config = new();
    private Forwarder? _forwarder;
    private SegmentLoadForwarder? _segmentForwarder; // 取片监听桥随源装配（老板 2026-12-02 令「逐片爬升」），换源重建
    private readonly FrameTickForwarder _frameTickForwarder; // 帧脉冲桥随内核装配一次（vc189，老线 vc76 口径），Play 全程复用
    private DateTimeOffset _lastTickRaised; // 10Hz 节流账（渲染线程顺序回调，免锁）
    private IntPtr _surfaceHandle;
    /// <summary>统一闸在班账：装载期真，StateReady 沿挂面后置假——期间 AttachSurfaceAsync 只记账不挂面。</summary>
    private bool _deferSurfaceUntilReady;
    private IReadOnlyDictionary<string, string>? _headers;
    private long _bufferedMsSnapshot; // 主线程快照：读数经主线程刷新，后台线程读缓存值
    private bool _hasReadingSnapshot = true; // 读数通道账（三备弱灌判定口径）：快照是否来自真实读数
    private long _positionPdtMsSnapshot; // 播放位置绝对时刻快照（历元毫秒；0=无 PDT 或未就绪）——对帧对准锚点
    private int _pendingSeekMode; // 对帧寻位挂账（对帧精度批）：0=无 1=窗口偏移 2=位置回退
    private long _pendingSeekMs;  // 对帧寻位挂账数值（毫秒）

    // 对帧切换预装载账（老板 12-02 令）：第二实例离屏解码，首帧到手才激活换屏
    private IExoPlayer? _prePlayer;
    private Forwarder? _preForwarder;
    private global::Android.Graphics.SurfaceTexture? _preTexture;
    private global::Android.Views.Surface? _preSurface;
    private TaskCompletionSource<bool>? _preReadyTcs;   // 预装载就绪账：首帧=true / 失败=false
    private bool _preDecodeActive;   // 备路按需解码账（卡屏审查高危批）：预装实例是否在解（true=持续解码攒指纹）
    private bool _preFirstFrameSeen; // 预装首帧实锤账（绿点接线修复 2026-12-09）：预装期首帧被 IsPreload 改道吃掉，
                                     // ExoPlayer 对同一实例不再补发 onRenderedFirstFrame——激活转正后凭此账补发首帧沿

    // 源码率台阶探账（画质九级台阶批）：主实例轨道变化时收集视频轨实有码率（去重升序），
    // 端壳按此自适应锚点；空=未探得（单码率源/未就绪）。跨线程读走 Volatile 快照。
    private long[]? _sourceVideoBitrates;

    /// <summary>源实有码率台阶（端壳画质自适应口径）：去重升序，空=未探得或单码率。</summary>
    public long[]? SourceVideoBitrates => Volatile.Read(ref _sourceVideoBitrates);

    public ExoPlayerKernel(Context context)
    {
        _context = context;
        _frameTickForwarder = new FrameTickForwarder(this);
        lock (LiveKernelsLock) { LiveKernels.Add(this); } // 活内核登记（源质=全关 2026-12-13 令）：壳层切档沿静态遍历用
    }

    // —— 活内核登记（源质档=全关引擎 2026-12-13 老板令）：内核实例由 KernelAdapter 持有，壳层无引用——
    // 档位切换沿需对在班内核摘/挂引擎，登记表提供静态遍历口。预载内核同登记；摘挂对无挂点内核是
    // 空操作（DetachVideoSink/ReattachVideoSink 自带判空），无害。
    private static readonly System.Collections.Generic.List<ExoPlayerKernel> LiveKernels = new();
    private static readonly object LiveKernelsLock = new();

    /// <summary>遍历在班内核（倒序，防遍历中释放）：单实例异常不挡其余。</summary>
    public static void ForEachLiveKernel(Action<ExoPlayerKernel> action)
    {
        if (action is null) return;
        lock (LiveKernelsLock)
        {
            for (int i = LiveKernels.Count - 1; i >= 0; i--)
            {
                try { action(LiveKernels[i]); }
                catch { /* 单实例异常不挡其余 */ }
            }
        }
    }

    /// <summary>音轨诊断打点（老板 2026-12-03 23:3x 令「部分源出画不出音找软件自身问题」）：
    /// 轨道变化即上报音轨状态——声明了几路音轨、编码是什么、是否选中。归因口径：
    /// 声明 0 路=源本身无音轨；声明≥1 路但选中 0 路=本机解码器不支持（Media3 静默跳过不报错，
    /// 表现即出画不出音）；选中 1 路=软件侧正常，问题在源/网络。</summary>
    public event Action<string>? AudioTrackDiag;

    /// <summary>内核错误码镜像出口（老板 2026-12-06 令②）：内核错误进诊断日志流，
    /// 端壳装配时接到运行台账（CrashNet），真机日志直接见死因。无订阅者零开销。</summary>
    public static Action<string>? DiagSink;

    /// <summary>源色彩传输特征出口（⑬真 HDR 通路，2026-12-08 老板令）：帧元数据回调把
    /// MediaFormat.ColorTransfer 原值（6=PQ/ST2084、7=HLG）灌给引擎（SetSourceColorTransfer），
    /// 管线据此判 HDR 输出面；直出态也记账（接线在 Enabled 判前）。无订阅者零开销。</summary>
    public static Action<int>? SourceColorTransferSink;

    /// <summary>源色彩空间标记出口（⑭色彩空间标记核对，2026-12-08 老板令 21 项）：帧元数据回调把
    /// MediaFormat.ColorStandard 原值（1=BT709、6=BT2020）灌给引擎（SetSourceColorSpace），
    /// 管线核对标记配对一致性。无订阅者零开销。</summary>
    public static Action<int>? SourceColorSpaceSink;

    /// <summary>缓冲存货出口（⑱缓冲水位联动，2026-12-08 老板令 21 项）：帧回调把缓冲快照毫秒
    /// 灌给引擎（SetBufferLevelMs），管线据此判插帧让路。内核不依赖引擎（依赖倒置），经出口由壳层接线。
    /// 无订阅者零开销。</summary>
    public static Action<long>? BufferLevelSink;

    /// <summary>源码率读数出口（马赛克第一刀接线，vc36 换读数）：灌实测取片吞吐量（bps，
    /// CountingDataSource 每 ≥10 秒窗口结算）或探得的轨码率；装载沿灌 0=引擎账清零（跨源防串台，
    /// 清账窗口内无读数不判低防误停）。内核不依赖引擎（依赖倒置），经出口由壳层接线。
    /// 无订阅者零开销。</summary>
    public static Action<long>? SourceBitrateSink;

    internal void RaiseAudioTrackDiag(string status)
    {
        try { AudioTrackDiag?.Invoke(status); } catch { /* 打点不致命 */ }
    }

    /// <summary>地址打码（v24 探针批）：保留协议+主机+路径，查询串只留键不留值——
    /// 取证看得出地址形状与票据键，票据值不进日志。</summary>
    internal static string RedactUrl(string? url)
    {
        if (string.IsNullOrEmpty(url)) return "(空)";
        int q = url.IndexOf('?');
        if (q < 0) return url;
        var sb = new System.Text.StringBuilder(url.Substring(0, q + 1));
        foreach (var part in url.Substring(q + 1).Split('&'))
        {
            if (part.Length == 0) continue;
            int eq = part.IndexOf('=');
            sb.Append(eq < 0 ? part : part.Substring(0, eq + 1));
            sb.Append('&');
        }
        if (sb.Length > 0 && sb[sb.Length - 1] == '&') sb.Length--;
        sb.Append("…");
        return sb.ToString();
    }

    public override Task LoadCoreAsync(string url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        _headers = headers;
        // 全量审核 2026-12-08（老板令「无用刷屏日志去掉」）：装载整条 URL+头键落日志太刷屏（长 URL 一条占三行），
        // 撤掉；装载地址取证走既有错误沿（PARSING/BAD_HTTP 对账时 RedactUrl 仍在错误日志里带出）
        // 全程主线程：释放旧实例→建新实例→挂面→挂 MediaItem→Prepare（真机 IllegalStateException 修法）
        _main.Post(() =>
        {
            try
            {
                ReleasePreload();   // 换台/重装优先弃预装载：新装载取代在途切回，防双实例打架
                ReleasePlayer();
                ClearPendingSeek();   // 新装载清旧寻位账（对帧精度批）：对准装载在装载后再挂新账
                var forwarder = new Forwarder(this);
                _forwarder = forwarder;

                var player = BuildConfiguredPlayer(headers);
                player.AddListener(forwarder);
                // 逐片爬升接线（老板 2026-12-02 令「每一次爬升先过智能判断闸」）：媒体块取完即上报端壳，
                // 端壳过闸尝试升一档（下一片生效）；清单/密钥等非媒体装载不上报
                _segmentForwarder = new SegmentLoadForwarder(this);
                player.AddAnalyticsListener(_segmentForwarder);
                // 帧脉冲接线（vc189，真机「出音不出画」根因）：视频帧真上屏才有节拍，
                // 遮罩撤牌/零帧守卫/帧活账全靠它——漏接则画面在播而遮罩永挂
                player.SetVideoFrameMetadataListener(_frameTickForwarder);
                // 统一闸（老板 2026-12-08 令「起播+所有静默重连，攒满 7 秒才上屏首帧」）：装载期不挂真面——
                // ExoPlayer 无面不渲染，海报帧/坏票首帧无从上屏（PPT 感根因：7 秒闸只管播放起跑，
                // 管不住 OnRenderedFirstFrame 抢跑）；StateReady 沿（水已过起播闸）再挂真面出画。
                // 直出与引擎挂点一并延迟；预装载激活（ActivatePreloadedAsync）为无缝接棒不经此闸。
                _deferSurfaceUntilReady = true;
                _player = player;

                // 码率上限跨实例重放（老板 12-03 令「静默重连从最低档重走升档」）：装载=重建播放器实例，
                // 端壳此前套的上限随旧实例丢失——这里把最近一次套用的上限重放到新实例，重连不裸奔
                ApplyMaxVideoBitrateCore(player, _appliedMaxBitrateBps);

                // 码率账装载沿清零（vc36 马赛克刀换读数）：跨源串台防线——旧源实测读数不得带进新源；
                // 吞吐读数 5-10 秒内回灌，清账窗口内引擎无读数不判低（防误停）
                SourceBitrateSink?.Invoke(0);

                player.SetMediaItem(BuildMediaItem(url));
                player.Prepare();
                SetState(KernelState.Buffering);
            }
            catch (System.Exception ex)
            {
                SetState(KernelState.Error);
                RaiseError(Contracts.ErrorCode.Internal, $"ExoPlayer load failed: {ex.Message}");
            }
        });
        return Task.CompletedTask;
    }

    /// <summary>按当前配置建播放器实例（主实例/预装载第二实例共用一套口径）：
    /// 请求头通道+缓冲三档+内存软顶，与 LoadCoreAsync 原实现逐行同口径。</summary>
    private IExoPlayer BuildConfiguredPlayer(IReadOnlyDictionary<string, string>? headers, bool isPreload = false)
    {
        // 步进式 setter（绑定空性标注下链式触发 CS8602，拆步落局部变量消除，同旧口径）
        var httpFactory = new DefaultHttpDataSource.Factory();
        httpFactory.SetAllowCrossProtocolRedirects(true);
        string? referer = null;
        if (headers is not null)
        {
            if (headers.TryGetValue("User-Agent", out var ua) && !string.IsNullOrWhiteSpace(ua))
                httpFactory.SetUserAgent(ua);
            if (headers.TryGetValue("Referer", out var r) && !string.IsNullOrWhiteSpace(r))
            {
                referer = r;
                httpFactory.SetDefaultRequestProperties(new Dictionary<string, string> { ["Referer"] = r });
            }
        }

        var loadBuilder = new DefaultLoadControl.Builder();
        // 「不限制」档（老板 2026-12-02 定稿）：上限哨兵 0 → LoadControl 上限放开 int.MaxValue，
        // 另设内存软顶（约可用内存 1/4，setTargetBufferBytes）兜底防内存无界
        var maxBufferMs = _config.MaxBufferMs == 0
            ? int.MaxValue
            : (int)System.Math.Min(_config.MaxBufferMs, int.MaxValue);
        loadBuilder.SetBufferDurationsMs(
            /* minBufferMs */ (int)System.Math.Min(_config.OngoingWatermarkMs, int.MaxValue),
            /* maxBufferMs */ maxBufferMs,
            /* bufferForPlaybackMs */ (int)System.Math.Min(_config.StartPlaybackWatermarkMs, int.MaxValue),
            // 恢复闸改接（老板 2026-12-08 令）：重缓冲恢复水位不再复用「播放中水位」OngoingWatermarkMs=60000
            // （旋钮错位根因），改接起播 7 秒档——重缓冲恢复与起播同一水位口径
            /* bufferForPlaybackAfterRebufferMs */ (int)System.Math.Min(_config.StartPlaybackWatermarkMs, int.MaxValue));
        if (_config.MaxBufferMs == 0)
        {
            var am = (global::Android.App.ActivityManager?)_context.GetSystemService(global::Android.Content.Context.ActivityService);
            if (am is not null)
            {
                var mi = new global::Android.App.ActivityManager.MemoryInfo();
                am.GetMemoryInfo(mi);
                var softCapBytes = (int)System.Math.Min(mi.TotalMem / 4, int.MaxValue); // 内存软顶：约可用内存 1/4
                loadBuilder.SetTargetBufferBytes(softCapBytes);
            }
        }

        var builder = new ExoPlayerBuilder(_context);
        // 解码器回退兜底（老板 2026-12-03 23:3x 令「出画不出音找软件自身问题」）：
        // 设备有多个可用解码器时允许回退，减少硬解不支持导致的静默无声
        var fp = new FingerprintAudioProcessor();   // 对帧对音（老板 12-06 终版口径）：音频链旁路指纹
        var renderers = new FingerprintRenderersFactory(_context, fp);
        renderers.SetEnableDecoderFallback(true);
        // 帧率感知选路（2026-12-15 软硬解选路令）：硬解可达帧率不够源帧率×1.2 的格式只放软解码器，
        // 软解也没有=原样放行硬解稳跑；判据与滞回在 DecoderRoutePolicy，探测在 DecoderFpsProbe，
        // 执行在 FingerprintRenderersFactory 覆写的视频渲染器（选路器接口拿不到格式账，渲染器子类才有）。
        if (isPreload) _preFp = fp; else _mainFp = fp;
        builder.SetRenderersFactory(renderers);
        builder.SetLoadControl(loadBuilder.Build()!);
        // 音频属性声明（音质打磨线第 1 轮，老板 2026-12-09 22:1x 令「另一路去打磨音质 也是杜比」）：
        // 主内核此前未声明 AudioAttributes，系统侧按默认策略处理（音效引擎不激活/路由次优风险）。
        // 口径与备用内核 MediaPlayerKernel 统一：Usage=Media + ContentType=Movie；
        // handleAudioFocus=false：直播场景不抢焦不打断，属性仅声明路由与音效意图。
        try
        {
            builder.SetAudioAttributes(new AndroidX.Media3.Common.AudioAttributes.Builder()!
                .SetUsage(AndroidX.Media3.Common.C.UsageMedia)!
                .SetContentType(AndroidX.Media3.Common.C.AudioContentTypeMovie)!
                .Build()!, /* handleAudioFocus */ false);
        }
        catch { /* 属性声明失败不致命：走系统默认策略 */ }
        // CDN 域名池轮取+UA 随机（老板 2026-12-08 令「所有对外请求 包括取片和取票」「UA标也要随机」）：
        // 取片每个请求（清单+分片）经改写口轮取池内域名、现挑随机 UA；池外主机原样放行
        // 取片字节计数（vc36 马赛克刀换读数）：仅主实例包计数源——预装载实例不灌，防串台
        IDataSourceFactory dsFactory = httpFactory;
        if (!isPreload) dsFactory = new CountingDataSourceFactory(this, httpFactory);
        builder.SetMediaSourceFactory(new DefaultMediaSourceFactory(
            new ResolvingDataSource.Factory(dsFactory, new CdnRotateResolver(referer))));
        return builder.Build()!;
    }

    /// <summary>取片字节计数工厂（vc36 马赛克刀换读数）：把底层工厂造出的源包一层计数源，
    /// 工厂接口原样实现——ResolvingDataSource.Factory 只认工厂，计数在源内完成。</summary>
    private sealed class CountingDataSourceFactory : Java.Lang.Object, IDataSourceFactory
    {
        private readonly ExoPlayerKernel _owner;
        private readonly IDataSourceFactory _inner;
        public CountingDataSourceFactory(ExoPlayerKernel owner, IDataSourceFactory inner) : base()
        {
            _owner = owner;
            _inner = inner;
        }

        public IDataSource CreateDataSource() => new CountingDataSource(_owner, _inner.CreateDataSource()!);
    }

    /// <summary>取片字节计数源（vc36 马赛克刀换读数，老板令「码率读数拿不到就实测」）：
    /// 包住底层取片源，Read 累计字节数；每 ≥10 秒窗口且字节数&gt;0 灌实测吞吐量（bps）给
    /// SourceBitrateSink——不依赖清单声明，任何源都能判低码率。首个窗口作热身不灌
    /// （起播突发灌水会高估）；读数只灌引擎不落 Trace（2026-12-08 老板令「无用刷屏日志去掉」，
    /// 每 10 秒一条太刷屏）。计数不致命：任何异常不外抛。</summary>
    private sealed class CountingDataSource : Java.Lang.Object, IDataSource
    {
        private const long WindowMs = 10_000;
        private readonly IDataSource _inner;
        private readonly ExoPlayerKernel _owner;
        private long _windowBytes;
        private long _windowStartMs;
        private bool _warmupDone;

        public CountingDataSource(ExoPlayerKernel owner, IDataSource inner) : base()
        {
            _owner = owner;
            _inner = inner;
            _windowStartMs = NowMs();
        }

        public long Open(DataSpec? dataSpec) => _inner.Open(dataSpec);

        public int Read(byte[]? buffer, int offset, int length)
        {
            int n = _inner.Read(buffer, offset, length);
            if (n > 0) OnBytes(n);
            return n;
        }

        public global::Android.Net.Uri? Uri => _inner.Uri;
        public void Close() => _inner.Close();
        public void AddTransferListener(ITransferListener? transferListener) => _inner.AddTransferListener(transferListener);

        private static long NowMs() => global::Android.OS.SystemClock.ElapsedRealtime();

        private void OnBytes(int n)
        {
            try
            {
                System.Threading.Interlocked.Add(ref _windowBytes, n);
                long elapsed = NowMs() - System.Threading.Interlocked.Read(ref _windowStartMs);
                if (elapsed < WindowMs) return;
                long bytes = System.Threading.Interlocked.Exchange(ref _windowBytes, 0);
                System.Threading.Interlocked.Exchange(ref _windowStartMs, NowMs());
                if (bytes <= 0) return;
                if (!_warmupDone) { _warmupDone = true; return; }   // 首窗口热身不灌
                long bps = bytes * 8 * 1000 / elapsed;
                // 全量审核 2026-12-08（老板令「无用刷屏日志去掉」）：每 10 秒一条的实测读数不再落 Trace，
                // 读数照常灌 SourceBitrateSink（引擎判低码率不受影响）
                ExoPlayerKernel.SourceBitrateSink?.Invoke(bps);
            }
            catch { /* 计数不致命：读数失败不挡播放 */ }
        }
    }

    /// <summary>取片请求改写口（CDN 域名池轮取+UA 随机，老板 2026-12-08 令）：每个对外请求
    /// （清单+分片）主机在池内即轮取下一域名（相邻请求必不同，403 从根上避开），并现挑随机 UA；
    /// Referer 随请求原样带上（DataSpec 自带头与工厂头不混用口径）；池外主机原样放行。
    /// 改写任何异常=原样放行，播放永不被挡。</summary>
    private sealed class CdnRotateResolver : Java.Lang.Object, ResolvingDataSource.IResolver
    {
        private readonly string? _referer;
        public CdnRotateResolver(string? referer) : base() => _referer = referer;

        public DataSpec? ResolveDataSpec(DataSpec? dataSpec)
        {
            if (dataSpec is null) return dataSpec;
            var spec = dataSpec;   // 非空局部量（绑定空性下链式触发 CS8602，拆步消除，同旧口径）
            try
            {
                var url = spec.Uri?.ToString();
                if (string.IsNullOrEmpty(url)) return spec;
                var rewritten = global::TaoLive.Catalog.CdnHostPool.Rewrite(url);
                if (rewritten == url) return spec;   // 池外主机：原样放行（含原 UA 口径）
                var headers = new System.Collections.Generic.Dictionary<string, string>
                {
                    ["User-Agent"] = global::TaoLive.Catalog.CdnHostPool.RandomUa(),
                };
                if (!string.IsNullOrWhiteSpace(_referer)) headers["Referer"] = _referer;
                var builder = spec.BuildUpon();
                builder = builder!.SetUri(global::Android.Net.Uri.Parse(rewritten));
                builder = builder!.SetHttpRequestHeaders(headers);
                return builder!.Build()!;
            }
            catch { return spec; }   // 改写不致命：原样放行
        }
    }

    /// <summary>渲染器工厂（对帧对音）：覆写音频出口构造，挂指纹旁路处理器（透传+抽样，不改声音）。
    /// 参数透传硬校验（卡屏审查低危覆盖，老板 2026-12-06 令）：浮点输出/变速参数显式落 builder
    /// 不靠隐含默认；任一环节异常=放弃覆写走原生出口，绝不带病运行。</summary>
    private sealed class FingerprintRenderersFactory : DefaultRenderersFactory
    {
        private readonly FingerprintAudioProcessor _fp;
        public FingerprintRenderersFactory(Context context, FingerprintAudioProcessor fp) : base(context) => _fp = fp;

        protected override IAudioSink? BuildAudioSink(Context? context, bool enableFloatOutput, bool enableAudioTrackPlaybackParams)
        {
            try
            {
                var sinkBuilder = new DefaultAudioSink.Builder(context!);
                sinkBuilder.SetEnableFloatOutput(enableFloatOutput);
#pragma warning disable CS0618   // 变速参数显式落 builder（令③口径）：绑定层仍暴露此方法，废弃告警按零警口径压掉
                sinkBuilder.SetEnableAudioTrackPlaybackParams(enableAudioTrackPlaybackParams);
#pragma warning restore CS0618
                // 音画同出闸门（老板 2026-12-05 15:0x 令「音画要同出，先出的就等着」）：闸门恒在班——
                // 画面首帧上屏前音频出静音（时间线照走，画面就绪即同出）。直出态（引擎挂点不在班）
                // 无人回写首帧上屏账，宿主查询恒假=音频被永久扣死；直出=画面本就不经引擎，音频必须放行。
                var chain = new System.Collections.Generic.List<IAudioProcessor>
                {
                    new AudioGateProcessor(() => !EngineSinkAttached || (AudioGateQuery?.Invoke() ?? true))
                };
                chain.Add(new BandRecoveryProcessor()); // 频带重建级（音质线第 3 轮，先补频带后归一响度后抽样）
                chain.Add(new LoudnessProcessor()); // 响度归一级（音质线第 2 轮，先闸后归一后抽样）
                chain.Add(_fp); // 指纹旁路在闸门后级（先闸后抽样）
                sinkBuilder.SetAudioProcessors(chain.ToArray());
                return sinkBuilder.Build();
            }
            catch
            {
                return base.BuildAudioSink(context, enableFloatOutput, enableAudioTrackPlaybackParams);
            }
        }

        /// <summary>视频出口覆写（2026-12-15 软硬解选路令）：视频渲染器换帧率感知子类，取解码器清单时
        /// 按格式账判路。扩展渲染器模式恒 OFF（内核从未启用扩展渲染器），不复刻扩展分支。</summary>
        protected override void BuildVideoRenderers(Context? context, int extensionRendererMode,
            IMediaCodecSelector? mediaCodecSelector, bool enableDecoderFallback, Handler? eventHandler,
            IVideoRendererEventListener? eventListener, long allowedVideoJoiningTimeMs, IList<IRenderer>? @out)
        {
            @out!.Add(new FpsAwareVideoRenderer(context!, CodecAdapterFactory, mediaCodecSelector!,
                allowedVideoJoiningTimeMs, enableDecoderFallback, eventHandler, eventListener, extensionRendererMode));
        }
    }

    /// <summary>帧率感知视频渲染器（2026-12-15 软硬解选路令）：包默认视频渲染器，取解码器清单时按
    /// 格式账判路——硬解可达帧率不足源帧率×1.2（滞回退出×1.4）只放软解码器；软解也没有=原样放行
    /// 硬解稳跑（宁降帧不断流）。选路器接口只有 mime 拿不到格式账，渲染器子类的 GetDecoderInfos
    /// 才带完整 Format——探测失败/记账异常一律原样放行，绝不因选路带病断流。</summary>
    private sealed class FpsAwareVideoRenderer : MediaCodecVideoRenderer
    {
        private readonly Dictionary<string, bool> _forceSwByMime = new(); // mime → 当前是否强制软解（滞回状态）

        public FpsAwareVideoRenderer(Context? context, IMediaCodecAdapterFactory? codecAdapterFactory,
            IMediaCodecSelector? mediaCodecSelector, long allowedVideoJoiningTimeMs, bool enableDecoderFallback,
            Handler? eventHandler, IVideoRendererEventListener? eventListener, int extensionRendererMode)
#pragma warning disable CS0618 // 绑定层标废弃但 DefaultRenderersFactory 内部同款装配在用（8 参口径），告警按零警口径压掉
            : base(context, codecAdapterFactory, mediaCodecSelector, allowedVideoJoiningTimeMs, enableDecoderFallback,
                  eventHandler, eventListener, extensionRendererMode)
#pragma warning restore CS0618
        { }

        protected override IList<MediaCodecInfo> GetDecoderInfos(IMediaCodecSelector? mediaCodecSelector,
            Format? format, bool requiresSecureDecoder)
        {
            var list = base.GetDecoderInfos(mediaCodecSelector, format, requiresSecureDecoder);
            try
            {
                string? mime = format?.SampleMimeType;
                if (mime != null && mime.StartsWith("video/", StringComparison.Ordinal))
                {
                    double declared = format!.FrameRate > 0 ? format.FrameRate : 0;
                    int w = format.Width > 0 ? format.Width : 1920;
                    int h = format.Height > 0 ? format.Height : 1080;
                    double achievable = DecoderFpsProbe.HardwareAchievableFps(mime, w, h);
                    bool cur = _forceSwByMime.TryGetValue(mime, out bool v) && v;
                    bool force = DecoderRoutePolicy.ForceSoftware(declared, achievable, cur);
                    _forceSwByMime[mime] = force;
                    if (force)
                    {
                        // 软解判定优先绑定层 SoftwareOnly 位，名字口径兜底（与能力探测同口径）
                        var sw = list?.Where(d => d is not null && (d.SoftwareOnly || DecoderRoutePolicy.IsSoftwareDecoderName(d.Name))).ToList();
                        if (sw is { Count: > 0 }) return sw; // 软解也没有=原样放行（退回硬解稳跑）
                    }
                }
            }
            catch { /* 过滤失败不致命：原样放行 */ }
            return list!;
        }
    }

    /// <summary>音频闸门处理器（12-05 音画同出令）：画面首帧上屏前输出静音（等长 PCM 全零，
    /// 时间线照走不堵解码），上屏后原样直通。放行条件=AudioGateQuery 返回真（宿主接引擎首帧账），
    /// 无上限无旋钮（12-05 15:2x 老板令「不用加旋钮 实际上也不需要上限 如果单出毫无意义 必须同出」）：
    /// 画面不出音频就一直静音等，单出即哑。
    /// 实例随播放器走：新会话新实例=闸门重新关（换台音画重新同出）。
    /// 放行查询构造期注入（2026-12-05 16:5x）：内核实例侧组合「直出放行 + 宿主首帧账」，
    /// 直出态（引擎挂点不在班）不扣音——首帧账只有引擎挂点会回写，直出等它=永久哑音。</summary>
    private sealed class AudioGateProcessor(Func<bool> gateOpen) : BaseAudioProcessor
    {
        private bool _opened;
        private readonly long _bornMs = System.Environment.TickCount64;

        protected override AudioProcessorAudioFormat OnConfigure(AudioProcessorAudioFormat? inputAudioFormat)
            => inputAudioFormat ?? throw new ArgumentNullException(nameof(inputAudioFormat)); // 同规格进出（闸门不改格式）

        public override void QueueInput(ByteBuffer? input)
        {
            if (input is null) throw new ArgumentNullException(nameof(input));
            int shorts = input.AsShortBuffer().Remaining();
            if (shorts == 0)
            {
                // 空轮询早退（12-07 崩溃根因修复）：EMPTY 哨兵进账只交回空出，不拷贝不写零——
                // ReplaceOutputBuffer(0) 返回同一 EMPTY 哨兵，Put 自身即 IllegalArgumentException 自拷崩溃。
                // Flip 强制 limit=position=0，任何状态下 remaining=0，空轮询必交空出。
                ReplaceOutputBuffer(0)!.Flip();
                return;
            }
            bool open = gateOpen(); // 直出放行 + 宿主首帧账（构造期注入，见类注）
            if (open && !_opened)
            {
                _opened = true;
                Trace($"[Kernel] 音频闸门开：等 {System.Environment.TickCount64 - _bornMs}ms（音画同出放行）");
            }
            var outBuf = ReplaceOutputBuffer(shorts * 2)!;
            if (open)
            {
                outBuf.Put(input); // 直通：原样拷出（Put 推进父 position，input 被消费，契约口径）
                outBuf.Flip(); // 写完 Flip（媒体库契约）：不 Flip 则 getOutput 读不到=静音
                return;
            }
            // 闸关：输出等长静音（时间线照走，画面就绪即同出）；输入必须吃干（AudioProcessor 契约：
            // 处理器返回时输入须消费完，不消费=下游缓冲错位/异常）
            if (_zeros.Length < shorts) _zeros = new short[shorts];
            outBuf.Order(Java.Nio.ByteOrder.NativeOrder()!)!.AsShortBuffer().Put(_zeros, 0, shorts);
            outBuf.Position(shorts * 2); // 视图写只推进视图 position，先同步父 position 再 Flip
            outBuf.Flip();
            input.Position(input.Limit());
        }

        private short[] _zeros = new short[4096]; // 静音吐出暂存（按需扩）
    }

    /// <summary>响度归一级处理器（音质打磨线第 2 轮，老板 12-09 22:1x 令「另一路去打磨音质 也是杜比」+
    /// 22:16 智能化令「不同内容不同的调教」+22:18 源头优化令）：直播源响度参差（实测 CCTV-15 -18 LUFS），
    /// 换台音量跳变。本级做轻量实时响度归一：短时 RMS 估响度（无 K 计权的工程近似，够直播分型用）、
    /// 非对称平滑（快跟落慢抬升，防泵感）、输出限幅 -1dBTP 防削波。
    /// 内容分型口径（老板 22:16 令）：默认型参数先落，Profile 切换口预留——分型判别器落码后按识别
    /// 结果切换音乐/影视/综艺参数，置信度低回退默认，不硬猜。
    /// 安全边界：增益钳位 ±12dB 防静音段爆拉；实例随播放器走，新会话新实例=增益账重新起算。</summary>
    private sealed class LoudnessProcessor : BaseAudioProcessor
    {
        // —— 分型参数（默认型；分型判别器落码后经 ApplyProfile 切换） ——
        private double _targetDb = -16.0;  // 归一目标（流媒体口径，CCTV-15 实测 -18 贴近）
        private const double MaxGainDb = 12.0;  // 增益上限：防静音段爆拉出呼吸噪声
        private const double MinGainDb = -12.0; // 增益下限：防响段压死动态
        private const double AttackCoef = 0.30; // 增益需下降时快跟（防过冲削波）
        private const double ReleaseCoef = 0.05; // 增益需抬升时慢放（防泵感）
        private const double SilenceFloorDb = -60.0; // 低于此视为静音，增益冻结不抬
        private const double LimiterLin = 29202.0;   // -1dBTP 限幅（32767×0.891）

        private double _gainDb; // 当前平滑增益（0dB 起，首块起按快落系数逐块收敛到目标，不突跳过冲）
        private double _lastGainLin = 1.0; // 上一块末线性增益（块内过渡起点，2026-12-10 块间跳变修复）

        protected override AudioProcessorAudioFormat OnConfigure(AudioProcessorAudioFormat? inputAudioFormat)
            => inputAudioFormat ?? throw new ArgumentNullException(nameof(inputAudioFormat)); // 同规格进出

        /// <summary>内容分型切换口（老板 22:16 智能化令）：判别器落码后按内容传目标响度；
        /// 置信度低不调用=维持当前型，不硬猜。</summary>
        public void ApplyProfile(double targetDb) => _targetDb = targetDb;

        public override void QueueInput(ByteBuffer? input)
        {
            if (input is null) throw new ArgumentNullException(nameof(input));
            int shorts = input.AsShortBuffer().Remaining();
            if (shorts == 0)
            {
                // 空轮询早退（对齐闸门口径）：EMPTY 哨兵交回空出，不拷贝不写零
                ReplaceOutputBuffer(0)!.Flip();
                return;
            }
            var outBuf = ReplaceOutputBuffer(shorts * 2)!;
            // 热路径修复（2026-12-10 老板令「纯缺陷修」）：原逐样本 src.Get(i)/dst.Put(i,..) 每样本各跨
            // JNI 桥一次，48kHz 双声道 ≈19 万次/秒压在音频播放线程——指纹旁路 12-06 同款已定罪反模式
            // （「拖慢音频钟→视频跟钟一帧一帧卡」）。改整块一次跨桥搬进托管数组，算完一次搬回。
            var inSmp = new short[shorts];
            input.AsShortBuffer().Get(inSmp, 0, shorts); // 整块一次跨桥读
            // 短时 RMS 估响度（工程近似：无 K 计权，直播分型够用；精确 LUFS 账由离线工具链出）
            double sumSq = 0;
            for (int i = 0; i < shorts; i++)
            {
                double x = inSmp[i] / 32768.0;
                sumSq += x * x;
            }
            double rmsLin = System.Math.Sqrt(sumSq / shorts);
            double measuredDb = rmsLin > 0 ? 20.0 * System.Math.Log10(rmsLin) : SilenceFloorDb - 1;
            if (measuredDb > SilenceFloorDb) // 静音段增益冻结，不抬（防呼吸噪声）
            {
                double wantDb = System.Math.Clamp(_targetDb - measuredDb, MinGainDb, MaxGainDb);
                double coef = wantDb < _gainDb ? AttackCoef : ReleaseCoef; // 落快抬慢
                _gainDb += (wantDb - _gainDb) * coef;
            }
            double curGainLin = System.Math.Pow(10, _gainDb / 20.0);
            // 块内增益线性过渡（2026-12-10 老板令「纯缺陷修」）：原整块恒定增益、块间跳变=块率波形
            // 断续（咔哒声连成片=噪声感）。本块从上一块末增益线性 ramp 到本块目标，块边界连续。
            double prevGainLin = _lastGainLin;
            var outSmp = new short[shorts];
            double inv = 1.0 / shorts;
            for (int i = 0; i < shorts; i++)
            {
                double g = prevGainLin + (curGainLin - prevGainLin) * ((i + 1) * inv);
                double y = inSmp[i] * g;
                outSmp[i] = (short)System.Math.Clamp(y, -LimiterLin, LimiterLin);
            }
            _lastGainLin = curGainLin;
            input.Position(input.Limit()); // 输入吃干（AudioProcessor 契约）
            outBuf.Order(Java.Nio.ByteOrder.NativeOrder()!)!.AsShortBuffer().Put(outSmp, 0, shorts); // 整块一次跨桥写（视图相对写不推进父 position）
            outBuf.Position(shorts * 2); // 视图写只推进视图 position，先同步父 position 再 Flip
            outBuf.Flip();
        }
    }

    /// <summary>频带重建级（音质线第 3 轮，老板 12-09 22:3x 令「引擎补偿」拍板；2026-12-10 老板令
    /// 「处理好而不是关掉」整形重做）：低码率广播源（实测源池 95~134kbps AAC）高频被编码器截断
    /// （~14kHz@96k），听感发闷。本级做轻量实时频带补偿：一阶差分估高频能量占比，缺口超阈值
    /// （源被截）时按缺口比例混入带通整形的一阶差分成分。原二阶差分（+12dB/oct）把编码量化噪声
    /// 整段放大混入（截断点以上噪声堆积，听感发毛发刺=「优化后更差」实锤），且检测/混入两轮循环
    /// 共用差分历史存在块首混叠伪影；改一阶差分（+6dB/oct）+一阶低通（截止 ~10kHz，压掉截断点以上
    /// 噪声堆积区）带通整形，只补中高频亮度缺口不灌最高频噪声，混入上限 0.5→0.2，检测与混入
    /// 分轮各用各的历史（消混叠）。工程近似口径：补的是中高频能量缺口，不是真谐波重建
    /// （真重建需 FFT 建模，实时成本高，直播场景本近似听感收益/成本比最优）。
    /// 安全边界：混入增益钳位、后级响度级 -1dBTP 限幅兜底；实例随播放器走，新会话新实例账重起。</summary>
    private sealed class BandRecoveryProcessor : BaseAudioProcessor
    {
        private const double HfHealthyRatio = 0.05; // 低于此判定源被截断（健康源差分能量占比经验值）
        private const double MixGainMax = 0.2;      // 混入增益上限（2026-12-10 整形重做 0.5→0.2）：带通成分仍含差分斜率，上限收紧防过度补偿
        private const double AttackCoef = 0.30;     // 缺口变大快跟
        private const double ReleaseCoef = 0.05;    // 缺口收窄慢放（防抽吸）
        private const double BpCutoffHz = 10_000;   // 带通上边（一阶低通截止）：截断点以上量化噪声堆积区不混

        private double _mixGain; // 当前平滑混入增益（0 起，无声段不抬）
        private int _channels = 1; // 声道数（onConfigure 记，差分按声道独立防交错串扰）
        private double _bpCoef = 0.7; // 低通系数（OnConfigure 按采样率算，缺省 48kHz 口径近似值）
        // 差分/带通历史样本跨块保持（全量审核 2026-12-10）：块边界重置会在接缝帧产生伪影，
        // 改实例字段按声道持久化，跨块差分连续无缝
        private double[] _diffPrev1 = new double[1];
        private double[] _bpState = new double[1];

        protected override AudioProcessorAudioFormat OnConfigure(AudioProcessorAudioFormat? inputAudioFormat)
        {
            _channels = System.Math.Max(1, inputAudioFormat?.ChannelCount ?? 1);
            var fs = inputAudioFormat?.SampleRate ?? 0;
            _bpCoef = fs > 0 ? 1.0 - System.Math.Exp(-2.0 * System.Math.PI * BpCutoffHz / fs) : 0.7;
            // 声道数变化即重置历史（旧账按旧声道数存，跨格式沿用会串声道）
            if (_diffPrev1.Length != _channels) { _diffPrev1 = new double[_channels]; _bpState = new double[_channels]; }
            return inputAudioFormat ?? throw new ArgumentNullException(nameof(inputAudioFormat)); // 同规格进出
        }

        public override void QueueInput(ByteBuffer? input)
        {
            if (input is null) throw new ArgumentNullException(nameof(input));
            int shorts = input.AsShortBuffer().Remaining();
            if (shorts == 0)
            {
                ReplaceOutputBuffer(0)!.Flip(); // 空轮询早退（对齐闸门口径）
                return;
            }
            var outBuf = ReplaceOutputBuffer(shorts * 2)!;
            // 热路径修复（2026-12-10 老板令「纯缺陷修」）：整块一次跨桥搬运，消逐样本 JNI（同响度级口径）
            var inSmp = new short[shorts];
            input.AsShortBuffer().Get(inSmp, 0, shorts);
            // 一阶差分=高通（+6dB/oct）估高频能量；全带 RMS 做归一分母。按声道独立（交错 PCM 差分跨声道会串）。
            // 检测轮只读不动历史（2026-12-10 混叠修复：原检测轮先写历史、混入轮再读同账，块首差分被污染）
            int frames = shorts / _channels;
            double hfSq = 0, fullSq = 0;
            var p1 = _diffPrev1;
            for (int f = 0; f < frames; f++)
            {
                for (int ch = 0; ch < _channels; ch++)
                {
                    double x = inSmp[f * _channels + ch] / 32768.0;
                    double d = x - p1[ch];
                    hfSq += d * d;
                    fullSq += x * x;
                }
            }
            double hfRms = System.Math.Sqrt(hfSq / shorts);
            double fullRms = System.Math.Sqrt(fullSq / shorts);
            if (fullRms > 1e-5) // 静音段不抬增益（防呼吸噪声，对齐响度级口径）
            {
                double ratio = hfRms / fullRms;
                if (ratio < HfHealthyRatio) // 源被截：按缺口比例定目标混入量
                {
                    double want = System.Math.Min((HfHealthyRatio - ratio) / HfHealthyRatio, 1.0) * MixGainMax;
                    double coef = want > _mixGain ? AttackCoef : ReleaseCoef;
                    _mixGain += (want - _mixGain) * coef;
                }
                else // 高频健康：混入量收零（慢放防抽吸）
                {
                    _mixGain += (0.0 - _mixGain) * ReleaseCoef;
                }
            }
            // 混入轮：带通整形一阶差分（差分→一阶低通），历史本轮推进；后级限幅兜底，本级钳位防溢出
            var outSmp = new short[shorts];
            var bp = _bpState;
            for (int f = 0; f < frames; f++)
            {
                for (int ch = 0; ch < _channels; ch++)
                {
                    int i = f * _channels + ch;
                    double x = inSmp[i] / 32768.0;
                    double d1 = x - p1[ch];                          // 一阶差分（+6dB/oct）
                    double band = bp[ch] + _bpCoef * (d1 - bp[ch]);  // 一阶低通整形（截止 ~10kHz）
                    bp[ch] = band;
                    double y = x + _mixGain * band;
                    outSmp[i] = (short)System.Math.Clamp(y * 32768.0, -32767.0, 32767.0);
                    p1[ch] = x;
                }
            }
            input.Position(input.Limit()); // 输入吃干（AudioProcessor 契约）
            outBuf.Order(Java.Nio.ByteOrder.NativeOrder()!)!.AsShortBuffer().Put(outSmp, 0, shorts); // 整块一次跨桥写（视图相对写不推进父 position）
            outBuf.Position(shorts * 2); // 视图写只推进视图 position，先同步父 position 再 Flip
            outBuf.Flip();
        }
    }

    /// <summary>按流地址建 MediaItem（HLS 显式 MIME，旧线 vc183 纪律）：主装载/预装载共用。</summary>
    private static MediaItem BuildMediaItem(string url)
    {
        var mediaItemBuilder = new MediaItem.Builder();
        mediaItemBuilder.SetUri(url);
        mediaItemBuilder.SetLiveConfiguration(new MediaItemLiveConfiguration.Builder().Build());
        // HLS 显式 MIME（旧线 vc183 纪律）：清单地址以 .m3u8 结尾时不再依赖嗅探，
        // 避免 CDN 返回非典型 Content-Type 时误判容器格式
        if (url.EndsWith(".m3u8", System.StringComparison.OrdinalIgnoreCase))
            mediaItemBuilder.SetMimeType(MimeTypes.ApplicationM3u8);
        return mediaItemBuilder.Build() ?? throw new InvalidOperationException("MediaItem build returned null");
    }

    // ============ 对帧切换预装载（老板 12-02 令「所有内部机制切换都按对帧口径」） ============

    // —— 静音过渡（优化3，老板对帧对音终版口径）：换源/停机统一出口，音频无咔哒声 ——
    private volatile bool _audioRestorePending;   // 新源哑着起播，等出声沿恢复音量

    // —— 对帧对音指纹（老板 12-06 终版口径）：主/预装两实例各自的音指纹旁路 + 预装帧指纹管线 ——
    private FingerprintAudioProcessor? _mainFp;   // 主实例音指纹（随主实例重建换新）
    private FingerprintAudioProcessor? _preFp;    // 预装实例音指纹（激活时转正为主）
    private FrameFingerprint? _preFrameFp;        // 预装帧指纹管线（激活/弃装即撤）

    /// <summary>旧源退场前先哑（停机/换源共出口）：音量归零后音频断点无爆音。</summary>
    private void MuteForHandoff()
    {
        try { if (_player is { } p) p.Volume = 0f; } catch { }
    }

    /// <summary>静音过渡收尾：新源出声（StateReady 沿或 800ms 超时兜底）恢复音量，幂等。
    /// 恢复确认账（卡屏审查低危覆盖，老板 2026-12-06 令）：写后读回核验，没坐实就重试
    /// （300ms 一拍，上限 3 次）——单发兜底失败=哑场，重试到坐实为止。</summary>
    internal void RestoreAudioVolume()
    {
        if (!_audioRestorePending) return;
        try
        {
            if (_player is not { } p)
            {
                _audioRestorePending = false;   // 实例已退：新实例默认满音量，账随清
                _audioRestoreAttempts = 0;
                return;
            }
            p.Volume = 1f;
            if (p.Volume > 0.99f)
            {
                _audioRestorePending = false;   // 恢复坐实
                _audioRestoreAttempts = 0;
                return;
            }
        }
        catch { /* 读回异常按未坐实走重试 */ }
        if (++_audioRestoreAttempts >= 3)
        {
            _audioRestorePending = false;       // 重试封顶：交后续装载沿自然复位，不空转
            _audioRestoreAttempts = 0;
            return;
        }
        _main.PostDelayed(RestoreAudioVolume, 300);
    }

    private int _audioRestoreAttempts;   // 恢复重试账（卡屏审查低危覆盖）

    /// <summary>后台预装载：第二实例挂离屏解码面（SurfaceTexture）装载到首帧——解码器热、帧已到手，
    /// 不占真输出面、不向会话层报事件（Forwarder.IsPreload 改道）。返回 true=已取到画可激活。</summary>
    public Task<bool> PreloadAsync(string url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ct.Register(() => tcs.TrySetResult(false));
        _main.Post(() =>
        {
            try
            {
                ReleasePreload();   // 幂等：在途预装载先弃
                _preFirstFrameSeen = false;   // 新装一单：首帧实锤账先清（激活补发只认本单实锤）
                _preReadyTcs = tcs;
                var forwarder = new Forwarder(this) { IsPreload = true };
                _preForwarder = forwarder;

                // 对帧对音（老板 12-06 终版口径）：预装面升级为帧指纹管线（GL 取帧算 pHash），
                // 管线起不来=降级现状口径（裸 SurfaceTexture 只报首帧），预装照常
                _preFrameFp = new FrameFingerprint();
                _preFrameFp.Start();
                var player = BuildConfiguredPlayer(headers, isPreload: true);
                player.AddListener(forwarder);
                if (_preFrameFp.Texture is { } fpTexture)
                {
                    // GL 管线就绪：帧渲染进指纹面（首帧/指纹同源）
                    var fps = new global::Android.Views.Surface(fpTexture);
                    player.SetVideoSurface(fps);
                    _preSurface = fps;
                }
                else
                {
                    // 降级现状口径：离屏解码面（SurfaceTexture 0），帧渲染进 SurfaceTexture 证明「已取到画」
                    var texture = new global::Android.Graphics.SurfaceTexture(0);
                    var surface = new global::Android.Views.Surface(texture);
                    player.SetVideoSurface(surface);
                    _preTexture = texture;
                    _preSurface = surface;
                }
                player.SetMediaItem(BuildMediaItem(url));
                player.Prepare();
                // 对帧对音前置（优化2，老板 12-06 终版口径）：预热期静音离屏解码——帧/音指纹随解码
                // 持续积累，激活前硬比对才有料；只 Prepare 不 Play=指纹空窗，比对永远落兜底。
                // 喂水地址是本地水服务直播清单（追直播头），静音跟播不会播到头
                player.Volume = 0f;
                player.Play();
                _prePlayer = player;
                _preDecodeActive = true;   // 备路按需解码：预热期默认在解（首帧沿即停手，见 OnPreloadFirstFrame）
            }
            catch (System.Exception)
            {
                tcs.TrySetResult(false);   // 建实例失败：预装载不成立，交会话层降级
            }
        });
        return tcs.Task;
    }

    /// <summary>激活预装载实例（对帧换屏）：新实例接真输出面接棒，旧实例随后退——
    /// 解码器已热，画面无缝续上。无在途预装载返回 false。</summary>
    public Task<bool> ActivatePreloadedAsync(CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _main.Post(() =>
        {
            try
            {
                var pre = _prePlayer;
                if (pre is null) { tcs.TrySetResult(false); return; }
                // 静音过渡（优化3，老板对帧对音终版口径）：旧源先哑再退、新源哑着起播，
                // 新源出声沿（StateReady）或超时兜底恢复音量——换源音频无咔哒声。
                try { if (_player is { } old) old.Volume = 0f; } catch { }
                try { pre.Volume = 0f; _audioRestorePending = true; } catch { }
                // 备路按需解码（卡屏审查高危批）：停解态激活先对准直播边再播——预热首帧后已停解，
                // 直播窗口已前移，直接续播=从旧窗口头放旧画面；SeekToDefaultPosition 跳回直播头
                if (!_preDecodeActive) { try { pre.SeekToDefaultPosition(); } catch { } }
                // 先对后播（先对后播批 2026-12-09，老板令「播几秒又突然退回去播」）：激活沿先落挂账
                // 寻位再出画——旧口径激活即出画、会话层寻位后到，画面先露直播头内容再倒回重播；
                // 现口径预装实例已就绪（预热期在播），挂账在此同步落位，画面在对准位置才出画
                ApplyPendingSeek(pre);
                // 旧实例先退场（摘面→释放，防旧实例错误沿进会话）；随后新实例接真面
                ReleasePlayer();
                if (_surfaceHandle != IntPtr.Zero)
                {
                    var surface = Java.Lang.Object.GetObject<global::Android.Views.Surface>(_surfaceHandle, JniHandleOwnership.DoNotTransfer);
                    // 引擎挂点（AI 版基线纠偏批）：换屏接棒同走引擎判断，挂不上=直出
                    try { if (surface is not null && !AttachViaEngine(pre, surface)) pre.SetVideoSurface(surface); }
                    catch { if (surface is not null) pre.SetVideoSurface(surface); }
                }
                pre.Play();
                // 静音过渡兜底（优化3）：Ready 沿迟迟不来（源卡住）也限时恢复，不哑场
                _main.PostDelayed(RestoreAudioVolume, 800);
                _player = pre;
                // 对帧对音（老板 12-06 终版口径）：预装指纹转正为主实例账，帧指纹管线随激活撤
                _mainFp = _preFp;
                _preFp = null;
                try { _preFrameFp?.Release(); } catch { }
                _preFrameFp = null;
                _forwarder = _preForwarder;
                if (_preForwarder is { } f) f.IsPreload = false;   // 转正：事件恢复进会话
                // 首帧补发（绿点接线修复 2026-12-09，老板令「出画闸的点出画就绿」）：预装期首帧被
                // IsPreload 改道吃掉（OnPreloadFirstFrame 只记就绪账不进会话），且换屏 SetVideoSurface
                // 在转正前——ExoPlayer 若沿换面重发首帧也仍被改道二次吃掉。激活前提=帧已到手
                // （PreloadAsync 就绪账只认首帧），转正即出画实锤：显式补发首帧沿，
                // 端壳开画闸圆点/挂面守卫凭此翻绿，不再滞留攒流灰
                if (_preFirstFrameSeen) RaiseFirstFrame();
                _prePlayer = null;
                _preForwarder = null;
                _preReadyTcs = null;
                _preDecodeActive = false;   // 转正：预装账随清（主实例接管解码）
                DisposePreSurface();
                SetState(KernelState.Playing);
                tcs.TrySetResult(true);
            }
            catch (System.Exception)
            {
                tcs.TrySetResult(false);
            }
        });
        return tcs.Task;
    }

    /// <summary>弃预装载：切回取消/超时/换台时释放第二实例，幂等无害。</summary>
    public Task DiscardPreloadedAsync()
    {
        _main.Post(() => { try { ReleasePreload(); } catch { } });
        return Task.CompletedTask;
    }

    // —— 对帧对音指纹能力（老板 12-06 终版口径）：会话层激活前比对用 ———

    /// <summary>取主/预装两实例指纹窗口：音指纹各取最近 128 块，帧指纹取预装最近 64 帧。
    /// 任一侧未就绪返回 false（会话层走兜底）。</summary>
    public bool TryGetFingerprints(out long[] mainAudio, out long[] preAudio, out long[] preFrame, out double audioBlockMs)
    {
        mainAudio = Array.Empty<long>();
        preAudio = Array.Empty<long>();
        preFrame = Array.Empty<long>();
        audioBlockMs = 5.3;
        try
        {
            var main = _mainFp;
            var pre = _preFp;
            if (main is null || pre is null) return false;
            if (!main.HasEnough(128) || !pre.HasEnough(128)) return false;
            mainAudio = main.SnapshotRecent(512);
            preAudio = pre.SnapshotRecent(512);
            audioBlockMs = pre.BlockMs;
            var frame = _preFrameFp;
            preFrame = frame is { } f && f.HasEnough(8) ? f.SnapshotRecent(64) : Array.Empty<long>();
            return true;
        }
        catch { return false; }
    }

    /// <summary>预装首帧是否疑似黑帧/静帧：帧指纹在班才作数（缺位返回 false=不作数，交音指纹硬比对）。</summary>
    public bool IsPreloadFrameSuspicious => _preFrameFp is { } f && f.HasEnough(8) && f.LooksBlankOrFrozen();

    /// <summary>变速追帧口（静默重连极致化批，老板 2026-12-03 拍板 C）：Media3 PlaybackParameters
    /// 落地，音调固定 1.0（时间拉伸不改音高，直播追帧不尖声）。无实例返回 false，会话层记账降级。</summary>
    public Task<bool> SetSpeedAsync(float speed, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _main.Post(() =>
        {
            try
            {
                var p = _player;
                if (p is null) { tcs.TrySetResult(false); return; }
                p.PlaybackParameters = new PlaybackParameters(speed, 1.0f);
                tcs.TrySetResult(true);
            }
            catch { tcs.TrySetResult(false); }
        });
        return tcs.Task;
    }

    /// <summary>预装载首帧沿（Forwarder 改道入口）：帧已到手，就绪账置真；
    /// 备路按需解码（卡屏审查高危批）：首帧即停手——解码器占住、首帧留着，
    /// 进预警带前不空耗解码器（会话层进预警带再 Resume 攒指纹）。</summary>
    internal void OnPreloadFirstFrame()
    {
        _preFirstFrameSeen = true;   // 首帧实锤（绿点接线修复 2026-12-09）：激活转正后凭此补发首帧沿
        _preReadyTcs?.TrySetResult(true);
        PausePreloadDecodeCore();
    }

    // —— 备路按需解码（卡屏审查高危批，老板 2026-12-06 令④）：预热备到首帧就停手 ————————
    // 预热期只备到首帧（解码器热、首帧在手）；进预警带才开解攒指纹；真切时零等待激活；
    // 水位回健康带停解；重新开解先对准直播边（SeekToDefaultPosition）再攒指纹。

    /// <summary>停解核心（主线程）：预装实例在解才 Pause，幂等。</summary>
    private void PausePreloadDecodeCore()
    {
        if (_prePlayer is { } p && _preDecodeActive)
        {
            try { p.Pause(); } catch { /* 停解失败保持现状，激活沿有对准兜底 */ }
            _preDecodeActive = false;
        }
    }

    /// <summary>开解预装实例（会话层进预警带调用）：对准直播边（SeekToDefaultPosition）后 Play，
    /// 指纹环账先清后攒（旧窗口指纹已过期，不清会污染比对）。无在途预装载返回 false。</summary>
    public Task<bool> ResumePreloadDecodeAsync(CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _main.Post(() =>
        {
            try
            {
                if (_prePlayer is null) { tcs.TrySetResult(false); return; }   // 预装已弃：会话层走兜底
                if (_preDecodeActive) { tcs.TrySetResult(true); return; }      // 已在解：幂等
                try { _prePlayer.SeekToDefaultPosition(); } catch { /* 对准失败按现状位置攒 */ }
                _preFp?.Clear();          // 指纹环账先清后攒：旧窗口指纹不污染比对
                _preFrameFp?.Reset();
                _prePlayer.Play();
                _preDecodeActive = true;
                tcs.TrySetResult(true);
            }
            catch { tcs.TrySetResult(false); }
        });
        return tcs.Task;
    }

    /// <summary>停解预装实例（会话层水位回健康带调用）：解码器占住、首帧留着，幂等。</summary>
    public Task PausePreloadDecodeAsync(CancellationToken ct)
    {
        _main.Post(() => { try { PausePreloadDecodeCore(); } catch { } });
        return Task.CompletedTask;
    }

    /// <summary>预装实例是否在解（会话层水位判定用）。</summary>
    public bool IsPreloadDecodeActive => _preDecodeActive;

    // —— 对帧寻位（对帧精度批 2026-12-04，老板令「进来对准，秒内」）———————————————————
    // 换屏/重连/换线后按旧播放位置寻位：时间轴未就绪先挂账，就绪沿自动落位，落位失败不致命。

    /// <summary>窗口内绝对寻位：偏移相对当前清单窗口头。喂水窗口头已按 PDT 裁到目标段时，
    /// 偏移即段内微调（亚秒级）；未就绪挂账等就绪沿。</summary>
    public Task SeekToWindowOffsetAsync(long offsetMs, CancellationToken ct)
    {
        _pendingSeekMode = 1;
        _pendingSeekMs = System.Math.Max(0, offsetMs);
        _main.Post(() => { try { ApplyPendingSeek(); } catch { /* 寻位失败保持现状位置 */ } });
        return Task.CompletedTask;
    }

    /// <summary>从当前播放位置回退：未就绪挂账，就绪沿按当时位置落位（直播窗口头钳制）。</summary>
    public Task SeekBackAsync(long backMs, CancellationToken ct)
    {
        _pendingSeekMode = 2;
        _pendingSeekMs = System.Math.Max(0, backMs);
        _main.Post(() => { try { ApplyPendingSeek(); } catch { /* 寻位失败保持现状位置 */ } });
        return Task.CompletedTask;
    }

    /// <summary>清对帧寻位挂账（新装载/停机沿调用）：换台等非对准装载不带旧寻位账。</summary>
    private void ClearPendingSeek()
    {
        _pendingSeekMode = 0;
        _pendingSeekMs = 0;
    }

    // —— 预装寻位就绪等待（激活沿空窗修复批 2026-12-14，老板拍板）———————————————————
    // 寻位提前到激活前落位：等新位置首帧解出来（Ready 沿或帧闩）再换屏，旧画面撑到新画面就绪，
    // 激活沿零空窗。超时/管线缺位交激活沿兜底（现状口径），不挡换屏。

    private TaskCompletionSource<bool>? _preSeekReadyTcs;   // 寻位就绪等待账（挂闩到触发/超时）

    /// <summary>挂就绪闩（寻位前调，防就绪沿抢跑）：Ready 沿与帧闩双信号任一先到即算就绪。</summary>
    public void ArmPreloadSeekReady()
    {
        _preSeekReadyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try { _preFrameFp?.ArmNextFrameLatch(OnPreloadSeekReady); } catch { }
    }

    /// <summary>就绪沿（Forwarder Ready 沿/帧闩）：触发等待账，幂等。</summary>
    internal void OnPreloadSeekReady() => _preSeekReadyTcs?.TrySetResult(true);

    /// <summary>等预装在新位置解出首帧；超时/未挂闩返回 false（交激活沿兜底，不挡换屏）。</summary>
    public async Task<bool> WaitForPreloadSeekReadyAsync(int timeoutMs, CancellationToken ct)
    {
        var tcs = _preSeekReadyTcs;
        if (tcs is null) return false;
        try
        {
            var done = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs, ct)).ConfigureAwait(false);
            return done == tcs.Task && tcs.Task.Result;
        }
        finally { if (ReferenceEquals(_preSeekReadyTcs, tcs)) _preSeekReadyTcs = null; }
    }

    /// <summary>落位挂账寻位（主线程）：窗口偏移按清单窗口头直接落；位置回退按当时播放位置落。
    /// 位置未就绪（TIME_UNSET）保留挂账等下次就绪沿；落位即清账，失败也清账不重试（现状位置兜底）。
    /// 目标实例（先对后播批 2026-12-09，老板令「播几秒又突然退回去播」）：显式指定打指定实例；
    /// 缺省时预装实例在班打预装实例——对帧寻位语义=对准即将上屏的新源，激活前挂账不许落到旧实例上
    /// （旧口径落旧实例=旧画面倒回重播）；无预装打主实例。</summary>
    private void ApplyPendingSeek(IExoPlayer? target = null)
    {
        var p = target ?? _prePlayer ?? _player;
        var mode = _pendingSeekMode;
        var val = _pendingSeekMs;
        if (p is null || mode == 0) return;
        try
        {
            if (mode == 1)
            {
                p.SeekTo(System.Math.Max(0, val));   // 越界由播放器按可寻窗口钳制
            }
            else
            {
                var pos = p.CurrentPosition;
                if (pos < 0) return;   // 未就绪：保留挂账等就绪沿
                p.SeekTo(System.Math.Max(0, pos - val));
            }
        }
        catch { /* 寻位失败保持现状位置 */ }
        ClearPendingSeek();
    }


    /// <summary>预装载失败沿（Forwarder 改道入口）：装载/解码失败，就绪账置假，会话层降级。</summary>
    internal void OnPreloadFailed() => _preReadyTcs?.TrySetResult(false);

    private void DisposePreSurface()
    {
        try { _preSurface?.Release(); } catch { }
        try { _preTexture?.Release(); } catch { }
        _preSurface = null;
        _preTexture = null;
    }

    /// <summary>释放预装载实例（幂等）：预装载期事件已改道，释放不进会话。</summary>
    private void ReleasePreload()
    {
        if (_prePlayer is null) return;
        try { _prePlayer.Release(); } catch { }
        _prePlayer = null;
        _preForwarder = null;
        _preReadyTcs = null;
        _preDecodeActive = false;   // 弃装：按需解码账随清
        _preFirstFrameSeen = false; // 弃装：首帧实锤账随清（补发只认在途预装实锤）
        _preFp = null;
        try { _preFrameFp?.Release(); } catch { }
        _preFrameFp = null;
        DisposePreSurface();
    }

    public override Task PlayAsync(CancellationToken ct)
    {
        _main.Post(() => { try { _player?.Play(); SetState(KernelState.Playing); } catch { } });
        return Task.CompletedTask;
    }

    public override Task PauseAsync(CancellationToken ct)
    {
        _main.Post(() => { try { _player?.Pause(); SetState(KernelState.Paused); } catch { } });
        return Task.CompletedTask;
    }

    public override Task StopAsync(CancellationToken ct)
    {
        _main.Post(() =>
        {
            try { MuteForHandoff(); } catch { }   // 静音过渡（优化3）：停机先哑后放，防音频断点咔哒声
            try { ReleasePlayer(); SetState(KernelState.Idle); } catch { }
        });
        return Task.CompletedTask;
    }

    /// <summary>终局释放（闸四修复 P1-3 配套）：适配器/壳层退场调用，播放器实例主线程释放。</summary>
    public void Dispose()
    {
        lock (LiveKernelsLock) { LiveKernels.Remove(this); } // 登记退场：释放后不再参与摘挂遍历
        _main.Post(() =>
        {
            try { ReleasePlayer(); SetState(KernelState.Idle); } catch { }
        });
        GC.SuppressFinalize(this);
    }

    public override Task<KernelState> GetStateAsync(CancellationToken ct) => Task.FromResult(_state);

    public override Task<BufferStats> GetBufferStatsAsync(CancellationToken ct)
    {
        // 老板令 12-02 21:52「读数要真的」：快照每次取数实时刷新，稳态播放不再冻结旧值。
        // Player 须主线程访问：派主线程同步刷新后回读快照（超时按旧快照走，不阻塞取数）。
        if (!ct.IsCancellationRequested)
        {
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _main.Post(() =>
            {
                try { RefreshBufferedSnapshot(); }
                catch { /* 刷新失败按旧快照走 */ }
                finally { done.TrySetResult(true); }
            });
            try { done.Task.Wait(TimeSpan.FromMilliseconds(50)); }
            catch { /* 等待失败按旧快照走 */ }
        }
        return Task.FromResult(SnapshotStats());
    }

    private BufferStats SnapshotStats()
    {
        var pdt = Volatile.Read(ref _positionPdtMsSnapshot);
        return new BufferStats()
        {
            BufferedDurationMs = Volatile.Read(ref _bufferedMsSnapshot),
            BufferedBytes = 0, // Media3 不直接给字节数；抖动检测走毫秒水位
            ThroughputBytesPerSecond = -1,
            HasReading = Volatile.Read(ref _hasReadingSnapshot),   // 三备弱灌判定：未上报不判，上报真实 0 判
            PositionPdtMs = pdt > 0 ? pdt : null,   // 对帧对准锚点：0=清单无 PDT 或未就绪
        };
    }

    /// <summary>解码器并发上限（三备机型降级判据）：系统视频解码器 maxSupportedInstances 探得；
    /// 探不到按 3 兜底（方案档五.4 口径）。</summary>
    public int DecoderInstanceCap
    {
        get
        {
            try
            {
                var list = new global::Android.Media.MediaCodecList(global::Android.Media.MediaCodecListKind.RegularCodecs);
                int cap = 0;
                foreach (var info in list.GetCodecInfos() ?? Array.Empty<global::Android.Media.MediaCodecInfo>())
                {
                    if (info.IsEncoder) continue;
                    var types = info.GetSupportedTypes() ?? Array.Empty<string>();
                    var key = types.FirstOrDefault(t => string.Equals(t, "video/avc", StringComparison.OrdinalIgnoreCase))
                        ?? types.FirstOrDefault(t => string.Equals(t, "video/hevc", StringComparison.OrdinalIgnoreCase));
                    if (key is null) continue;
                    var c = info.GetCapabilitiesForType(key)?.MaxSupportedInstances ?? 0;
                    if (c > cap) cap = c;
                }
                return cap > 0 ? cap : 3;
            }
            catch { return 3; }   // 探不到按三备兜底，运行时创建失败再降级
        }
    }

    public Task SetBufferConfigAsync(BufferConfig config, CancellationToken ct)
    {
        _config = config; // 生效于下次 LoadCore 重建（LoadControl 不可热改，口径如实记账）
        return Task.CompletedTask;
    }

    public Task SetTrackAsync(TrackSelection selection, CancellationToken ct)
    {
        // 字幕/音轨选路真实现（老板 2026-12-02 令接线）：Media3 TrackSelectionParameters 落地；
        // 界面侧暂隐藏（多数直播源无可选轨），预留通道先接通
        _main.Post(() =>
        {
            try
            {
                if (_player is null) return;
                var p = _player.TrackSelectionParameters?.BuildUpon() ?? new TrackSelectionParameters.Builder();
                // 音轨/字幕偏好经参数面表达（Media3 无按 id 直选原语，走偏好通道）
                if (!string.IsNullOrEmpty(selection.AudioTrackId)) p.SetPreferredAudioLanguage(selection.AudioTrackId);
                if (!string.IsNullOrEmpty(selection.SubtitleTrackId)) p.SetPreferredTextLanguage(selection.SubtitleTrackId);
                _player.TrackSelectionParameters = p.Build();
            }
            catch { /* 选路失败不致命，保持原轨 */ }
        });
        return Task.CompletedTask;
    }

    /// <summary>码率上限落内核（老板 2026-12-02 令「按源设置」）：TrackSelectionParameters.setMaxVideoBitrate；
    /// null=回智能（清上限）。生效于下次轨道重选，装载后调用即全程有效。
    /// 上限同时记账（_appliedMaxBitrateBps），装载重建播放器实例时重放（老板 12-03 令）。</summary>
    public void ApplyMaxVideoBitrate(long? maxVideoBitrate)
    {
        _appliedMaxBitrateBps = maxVideoBitrate;   // 记账：跨播放器实例重建重放
        _main.Post(() =>
        {
            try
            {
                if (_player is null) return;
                ApplyMaxVideoBitrateCore(_player, maxVideoBitrate);
            }
            catch { /* 参数面失败保持原状 */ }
        });
    }

    private long? _appliedMaxBitrateBps;   // 最近一次套用的码率上限（跨实例重放账）

    private static void ApplyMaxVideoBitrateCore(IExoPlayer player, long? maxVideoBitrate)
    {
        var p = player.TrackSelectionParameters?.BuildUpon() ?? new TrackSelectionParameters.Builder();
        if (maxVideoBitrate is { } cap) p.SetMaxVideoBitrate((int)System.Math.Min(cap, int.MaxValue));
        else p.SetMaxVideoBitrate(int.MaxValue); // 智能=不设上限，降档逻辑交智能账
        player.TrackSelectionParameters = p.Build();
    }

    /// <summary>首帧兜底查询（老板 2026-12-02 令）：OnVideoSizeChanged 漏报时首帧沿直接读播放器宽高补报。</summary>
    internal void RaiseVideoSizeFallback()
    {
        try
        {
            var vs = _player?.VideoSize;
            if (vs is { } size && size.Width > 0 && size.Height > 0) RaiseVideoSize(size.Width, size.Height);
        }
        catch { /* 读不到即不报，端壳按 16:9 回落 */ }
    }

    /// <summary>接输出面：传入 Surface 句柄（壳层持有所有权，不转移）；起播前挂面，换台重挂不重建设置。
    /// 统一闸（老板 2026-12-08 令）：装载未过 StateReady 沿只记账不挂面，StateReady 沿统一挂（防海报帧抢跑）。</summary>
    public Task AttachSurfaceAsync(IntPtr surfaceHandle)
    {
        _surfaceHandle = surfaceHandle;
        _main.Post(() =>
        {
            try
            {
                if (_deferSurfaceUntilReady) return;   // 统一闸：水未满不挂面，StateReady 沿 AttachDeferredSurface 统一出画
                if (_player is not null && surfaceHandle != IntPtr.Zero)
                {
                    var surface = Java.Lang.Object.GetObject<global::Android.Views.Surface>(surfaceHandle, JniHandleOwnership.DoNotTransfer);
                    // 引擎挂点（AI 版基线纠偏批）：引擎开=解码输出经引擎管线；关/挂不上=直出（现状口径）
                    if (surface is not null && !AttachViaEngine(_player, surface))
                        _player.SetVideoSurface(surface);
                }
            }
            catch { /* 挂面失败走错误沿自救 */ }
        });
        return Task.CompletedTask;
    }

    /// <summary>统一闸放行沿（老板 2026-12-08 令）：StateReady=水已过起播闸，此刻挂真面出画。
    /// 幂等；直出与引擎挂点同路；挂面后 ExoPlayer 渲染首帧，OnRenderedFirstFrame 沿才进出画账。</summary>
    private void AttachDeferredSurface()
    {
        if (!_deferSurfaceUntilReady) return;
        _deferSurfaceUntilReady = false;
        if (_surfaceHandle == IntPtr.Zero || _player is null) return;
        try
        {
            var surface = Java.Lang.Object.GetObject<global::Android.Views.Surface>(_surfaceHandle, JniHandleOwnership.DoNotTransfer);
            if (surface is not null && !AttachViaEngine(_player, surface)) _player.SetVideoSurface(surface);
            Trace("[统一闸] 水满挂面出画（StateReady 沿）");
        }
        catch { /* 挂面失败走错误沿自救 */ }
    }

    /// <summary>摘输出面：换源/换台/退出前必调，防黑屏花屏。重复 detach 无害。</summary>
    public Task DetachSurfaceAsync()
    {
        _surfaceHandle = IntPtr.Zero;
        _main.Post(() =>
        {
            try { _engineSink?.SetOutputSurface(null); } catch { } // 引擎挂点：暂停输出保留最后帧（不拆挂点待复挂）
            try { _player?.ClearVideoSurface(); } catch { }
        });
        return Task.CompletedTask;
    }

    private void SetState(KernelState s) => _state = s;

    private void ReleasePlayer()
    {
        if (_player is null) return;
        RetireEngineSink("内核释放"); // 引擎挂点（AI 版基线纠偏批）：停机拆挂点（GL 线程退场），下次挂面按新面重建
        ClearPendingSeek();   // 对帧寻位挂账随实例退场清账（对帧精度批）：停机不带旧寻位
        try { _player.ClearVideoFrameMetadataListener(null); } catch { }
        try { _player.ClearVideoSurface(); } catch { }
        try { _player.Release(); } catch { }
        _player = null;
        _forwarder = null;
    }

    // —— 引擎挂点（AI 版基线纠偏批 2026-12-03，老板令「拿历史版本去做」）———————————————————
    // 管线次序（老板 2026-12-03 拍板）：解码 → AI 优化（引擎内）→ 音画质引擎收尾 → 上屏；
    // 引擎开=解码器配引擎中间面（不允许直出必须走引擎）；引擎/AI 任何异常只跳站，
    // 帧照常走完管线，播放永不被挡（稳定性红线）。自旧仓 ExoPlayerPlayer 同口径移植。

    /// <summary>视频挂点工厂（宿主注入；null=引擎关=直出，现状口径）。工厂返回 null 或抛异常=直出，播放永不被引擎挡住。</summary>
    public static Func<global::Android.Views.Surface, IEngineVideoSink?>? VideoSinkFactory { get; set; }

    /// <summary>音频闸门放行查询（12-05 音画同出令）：宿主接线层注入——返回真=画面首帧已上屏，音频放行；
    /// 空=无画面账（引擎关/直出），不扣音。闸门处理器随取。</summary>
    public static Func<bool>? AudioGateQuery;

    /// <summary>内核日志镜像口（2026-12-05 17:0x 埋点令）：端壳接线到会话日志流——内核原走 logcat，
    /// 老板贴的日志流里看不见=埋点白埋。接线后内核关键沿（挂面/闸门）与 [Aura] 同流可串时间线。</summary>
    public static Action<string>? TraceSink;

    private static void Trace(string msg)
    {
        global::Android.Util.Log.Info("TaoLive", msg);
        try { TraceSink?.Invoke(msg); } catch { }
    }

    /// <summary>引擎挂点在班镜像（2026-12-05 16:5x 埋点批）：挂上沿置真、摘除沿置假。
    /// 音频闸门据此判直出态——直出无人回写首帧账，闸门必须放行（防「能出画但不出音」）。</summary>
    private static bool EngineSinkAttached;

    /// <summary>挂点心跳失明阈值（毫秒）：渲染线程活着每轮 ≤100ms 必刷心跳；超此值=线程挂起，摘引擎回直出（R1）。</summary>
    private const long EngineSinkStaleMs = 5000;

    /// <summary>AI 推理在班期心跳失明阈值（毫秒）（2138 班甲）：整帧直进后单帧推理可达秒级（首帧含 Vulkan
    /// 编译+大分配，CPU 回退机达数十秒），属「忙」非「死」——在班期按放宽线判挂起，仍保留真挂起兜底。</summary>
    private const long EngineSinkStaleStageMs = 120000;

    /// <summary>挂点探针轮询节拍（毫秒），与失明阈值同量级。</summary>
    private const long EngineProbeIntervalMs = 5000;

    private IEngineVideoSink? _engineSink;   // 引擎挂点：开=解码输出经引擎管线
    private global::Android.Views.Surface? _engineSinkTarget; // 挂点当前目标面（同面复用，避免换台反复拆建 GL 管线）
    private bool _engineProbeScheduled;      // 探针在班账（自终止轮询）
    private string? _lastDetachReason;       // 最近摘引擎原因（诊断读数，老板 2026-12-04 拍板口径）
    private bool _engineRetryScheduled;      // 直出态重试在班账（帧恢复沿重挂：兜底直出后周期重试回归）

    /// <summary>经引擎挂解码输出：成功=true（解码器配引擎中间面）；false=直出。任何异常只落台账不外抛。</summary>
    private bool AttachViaEngine(IExoPlayer player, global::Android.Views.Surface target)
    {
        var factory = VideoSinkFactory;
        if (factory is null) return false;
        try
        {
            if (_engineSink is { } existing)
            {
                bool sameFace = _engineSinkTarget is not null && target.Equals(_engineSinkTarget);
                bool alive = !existing.IsFailed && existing.HeartbeatAgeMs <= (existing.StageBusy ? EngineSinkStaleStageMs : EngineSinkStaleMs);
                if (sameFace && alive)
                {
                    player.SetVideoSurface(existing.InputSurface);
                    return true;
                }
                RetireEngineSink("换面重建"); // 失活/换面：旧挂点退场，按新面重建
            }
            var created = factory(target);
            if (created is null) { Trace("[引擎挂点] 直出（工厂判关）"); return false; } // 引擎判直出（关/直出档/创建失败），现状口径
            _engineSink = created;
            EngineSinkAttached = true; // 在班镜像置真（音频闸门直出放行判据）
            _engineSinkTarget = target;
            // 帧记账接线（2026-12-09 病根修复）：引擎在班时 Media3 帧元数据回调失明（真机实锤：帧判每秒
            // 误判停帧→静默重连→渲染引擎每秒重建=卡顿+遮罩不退），帧活账与首帧出画账改吃引擎沿
            created.FrameArrived += OnEngineFrameArrived;
            created.FirstFrameOut += OnEngineFirstFrameOut;
            player.SetVideoSurface(created.InputSurface);
            Trace("[引擎挂点] 在班（解码经引擎）"); // 挂点在班账（v24 探针批）：挂没挂上，日志流直接读
            EnsureEngineProbe(); // 挂点在班即起探针（B15/R1：失活或心跳超时摘引擎回直出）
            return true;
        }
        catch (System.Exception ex)
        {
            RetireEngineSink($"挂接失败：{ex.Message}");
            global::Android.Util.Log.Info("TaoLive", $"[引擎挂点] 挂接失败降级直出：{ex.Message}");
            return false;
        }
    }

    /// <summary>引擎帧沿入账（2026-12-09 病根修复）：引擎在班时 Media3 帧元数据回调失明，
    /// 帧活账改吃引擎沿——复用 HandleFrameAboutToBeRendered 的全量帧计数与 10Hz 节流口径（线程安全）。</summary>
    private void OnEngineFrameArrived()
    {
        HandleFrameAboutToBeRendered(null); // 引擎沿不带格式帧率，源帧率账仍由 Media3 回调补
    }

    /// <summary>引擎首帧出画沿（2026-12-09 病根修复）：首帧账改吃引擎沿，遮罩退场不再等失明的 Media3 回调。</summary>
    private void OnEngineFirstFrameOut()
    {
        Trace("[首帧] 引擎出画沿");
        RaiseFirstFrame();
    }

    /// <summary>摘引擎挂点回直出：挂点自释放（GL 线程退场，后台线程做防主线程卡顿），解码器输出面由调用方重配。重复调无害。</summary>
    private void RetireEngineSink(string reason)
    {
        if (_engineSink is not { } sink) return;
        sink.FrameArrived -= OnEngineFrameArrived; // 退订先于置空（2026-12-09 病根修复）：防退场挂点残沿误入账
        sink.FirstFrameOut -= OnEngineFirstFrameOut;
        _lastDetachReason = reason; // 摘因落账（诊断读数，老板 2026-12-04 拍板口径）
        _engineSink = null;
        EngineSinkAttached = false; // 在班镜像置假（音频闸门直出放行判据）
        _engineSinkTarget = null;
        var retire = new System.Threading.Thread(() => { try { sink.Dispose(); } catch { /* 退场竞态无害 */ } })
            { IsBackground = true, Name = "EngineSinkRetire" };
        retire.Start();
    }

    /// <summary>探针排班：自终止轮询——挂点在班续探，摘完（直出态）即停，下次挂点重挂时再起。</summary>
    private void EnsureEngineProbe()
    {
        if (_engineProbeScheduled) return;
        _engineProbeScheduled = true;
        _main.PostDelayed(() =>
        {
            _engineProbeScheduled = false;
            if (_engineSink is null) return; // 直出态不续探
            try
            {
                if (_engineSink is { } sink && (sink.IsFailed || sink.HeartbeatAgeMs > (sink.StageBusy ? EngineSinkStaleStageMs : EngineSinkStaleMs)))
                {
                    RetireEngineSink(sink.IsFailed ? "渲染线程失活" : "心跳超时（挂起）");
                    global::Android.Util.Log.Info("TaoLive", "[引擎挂点] 探针判失活，摘引擎回直出（B15/R1）");
                    RaiseVideoSinkUnhealthy("engine sink stale or failed");
                    if (_surfaceHandle != IntPtr.Zero) _ = AttachSurfaceAsync(_surfaceHandle); // 重挂：探针再判，工厂不可用即直出
                    EnsureEngineRetry(); // 兜底直出起周期重试（老板 2026-12-04 拍板：兜底不是终态，AI 缓过来自动回归）
                    return;
                }
            }
            catch { /* 探针异常不致命，下轮再判 */ }
            EnsureEngineProbe();
        }, EngineProbeIntervalMs);
    }

    /// <summary>分诊口（IVideoSinkDiagnostics）：外部请求摘引擎回直出。重复调无害；
    /// 摘后起周期重试（兜底不是终态，老板 2026-12-04 拍板口径）。</summary>
    public void DetachVideoSink()
    {
        _main.Post(() =>
        {
            if (_engineSink is not { } sink) return;
            RetireEngineSink("外部分诊请求");
            global::Android.Util.Log.Info("TaoLive", "[引擎挂点] 分诊口摘引擎回直出");
            if (_surfaceHandle != IntPtr.Zero && _player is not null)
            {
                try
                {
                    var surface = Java.Lang.Object.GetObject<global::Android.Views.Surface>(_surfaceHandle, JniHandleOwnership.DoNotTransfer);
                    if (surface is not null) _player.SetVideoSurface(surface); // 直出重挂真面
                }
                catch { /* 挂面失败走错误沿自救 */ }
            }
            EnsureEngineRetry(); // 兜底直出起周期重试（AI 缓过来自动回归，不靠换台）
        });
    }

    /// <summary>重挂请求（源质档=全关引擎 2026-12-13 老板令）：档位切离源质沿，直出态内核按新工厂重挂引擎。
    /// 已在班=空操作；无面/无播放器=等下次挂面沿；工厂不在（引擎总关）=直出是本意不重挂。重复调无害。</summary>
    public void ReattachVideoSink()
    {
        _main.Post(() =>
        {
            if (_engineSink is not null) return;                 // 在班：无需重挂
            if (_player is null || _surfaceHandle == IntPtr.Zero) return; // 等下次挂面沿
            if (VideoSinkFactory is null) return;                // 引擎总关：直出是本意
            global::Android.Util.Log.Info("TaoLive", "[引擎挂点] 档位切离源质，重挂引擎");
            _ = AttachSurfaceAsync(_surfaceHandle);
        });
    }

    /// <summary>引擎挂点在班读数（IVideoSinkDiagnostics）：诊断与壳层守卫让路判据用。</summary>
    public bool IsEngineAttached => _engineSink is not null;

    /// <summary>AI 推理在班读数（IVideoSinkDiagnostics）：真=渲染线程正跑推理（忙非死）。</summary>
    public bool EngineStageBusy => _engineSink is { } s && s.StageBusy;

    /// <summary>最近一次摘引擎原因（IVideoSinkDiagnostics 诊断读数；null=从未摘过）。</summary>
    public string? LastEngineDetachReason => _lastDetachReason;

    /// <summary>直出态周期重试（自终止轮询）：兜底直出后每 30 秒试一次重挂，挂回即停——
    /// 老板 2026-12-04 拍板「兜底不是终态，AI 缓过来自动回归」。工厂不在（引擎关）不重试。</summary>
    private void EnsureEngineRetry()
    {
        if (_engineRetryScheduled) return;
        if (VideoSinkFactory is null) return; // 引擎关（设置开关/未认证）：直出是本意，不重试
        _engineRetryScheduled = true;
        _main.PostDelayed(() =>
        {
            _engineRetryScheduled = false;
            if (_player is null || _engineSink is not null) return; // 已释放/已重挂：重试终局
            if (_surfaceHandle == IntPtr.Zero) return;        // 无面可挂：等下次挂面沿
            global::Android.Util.Log.Info("TaoLive", "[引擎挂点] 直出态周期重试重挂（帧恢复沿回归口径）");
            _ = AttachSurfaceAsync(_surfaceHandle); // 挂回成功=探针自然续班；再失败=下轮再试
            EnsureEngineRetry(); // 未挂回前续排（AttachViaEngine 成功后 _engineSink 非空，下轮自终止）
        }, EngineRetryIntervalMs);
    }

    /// <summary>直出态重试间隔（毫秒）：30 秒一试，代价有界（一次解码器换面）。</summary>
    private const long EngineRetryIntervalMs = 30_000;

    /// <summary>分诊事件（IVideoSinkDiagnostics）：挂点失活沿，端壳据此对账。</summary>
    public event EventHandler<string>? VideoSinkUnhealthy;

    private void RaiseVideoSinkUnhealthy(string reason)
    {
        try { VideoSinkUnhealthy?.Invoke(this, reason); } catch { /* 分诊订阅方异常不外溢 */ }
    }

    private float? _srcFrameRate; // 源帧率账（画质读数取数口，老板 12-04 令）：逐帧回调格式参数带出，AI 加工前的解码器值

    /// <summary>源帧率读数（画质显示用）：逐帧回调格式参数，未探得 null。</summary>
    public float? SrcFrameRate => _srcFrameRate;

    private bool? _videoDecoderIsSoftware; // 视频解码器软硬解账（画质读数 -HW/-SW 标识取数口，2026-12-15 选路令）

    /// <summary>当前视频解码器软硬解账：真=软解、假=硬解；解码器未初始化 null（读数不加后缀）。</summary>
    public bool? VideoDecoderIsSoftware => _videoDecoderIsSoftware;

    private long _renderedFrames; // 全量出帧账（12-04 真机实锤：10Hz 节流拍把 25 帧源数成 8——实测帧率必须数帧不数拍）

    /// <summary>全量出帧计数（每帧自增，不受 10Hz 节流限制）：实测帧率滑窗取差值用。</summary>
    public long RenderedFrames => System.Threading.Volatile.Read(ref _renderedFrames);

    /// <summary>帧回调上报（vc189 接线，老线 vc76 口径 10Hz 节流）：渲染线程高频回调按 100ms 拍合并；
    /// 内核已释放（_player 为空）后的在途回调即弃。帧率先记账再节流（每帧都更新，不受拍限制）。</summary>
    internal void HandleFrameAboutToBeRendered(float? frameRate)
    {
        System.Threading.Interlocked.Increment(ref _renderedFrames); // 全量出帧账先行（每帧都记，节流只限事件拍）
        if (frameRate is { } fr && fr > 0) _srcFrameRate = fr;
        // ⑱缓冲水位联动（2026-12-08 老板令 21 项）：缓冲存货随帧灌引擎（有读数才灌，0=无读数不判低），
        // 管线据此判插帧让路——网络吃紧时算力优先保播放流畅度
        if (_hasReadingSnapshot) ExoPlayerKernel.BufferLevelSink?.Invoke(Volatile.Read(ref _bufferedMsSnapshot));
        if (_player is null) return;
        var now = DateTimeOffset.UtcNow;
        if (_lastTickRaised != default && now - _lastTickRaised < TimeSpan.FromMilliseconds(100)) return;
        _lastTickRaised = now;
        RaiseFrameTick(now);
    }

    /// <summary>播放点之后的存货毫秒（主线程刷新快照）：未就绪/位置异常按 0=无读数，防误判趋势。
    /// 三备弱灌判定口径：无读数（player 空/TIME_UNSET/异常）置 HasReading=false，与上报真实 0 区分。</summary>
    private void RefreshBufferedSnapshot()
    {
        try
        {
            if (_player is null)
            {
                Volatile.Write(ref _bufferedMsSnapshot, 0L);
                Volatile.Write(ref _hasReadingSnapshot, false);
                return;
            }
            long buffered = _player.BufferedPosition;
            long position = _player.CurrentPosition;
            if (buffered < 0 || position < 0)
            {
                Volatile.Write(ref _bufferedMsSnapshot, 0L);
                Volatile.Write(ref _hasReadingSnapshot, false);   // TIME_UNSET=未就绪：无读数
                return;
            }
            Volatile.Write(ref _bufferedMsSnapshot, System.Math.Max(0, buffered - position));
            Volatile.Write(ref _hasReadingSnapshot, true);
            // 播放位置绝对时刻（对帧精度批）：窗口头 PDT + 窗口内偏移=内容绝对时刻；无 PDT 清单按 0（无锚点）
            long pdtMs = 0;
            try
            {
                // Media3 绑定口径（1.11.1 实核）：Timeline 无 Window 实例属性，getWindow(int, Window) 为填充式——
                // 先建空 Window 再 GetWindow(当前媒体项序号, window) 回填，读窗口头 PDT（对帧精度批）
                if (_player.CurrentTimeline is { } timeline)
                {
                    var window = new Timeline.Window();
                    timeline.GetWindow(_player.CurrentMediaItemIndex, window);
                    var startMs = window.WindowStartTimeMs;
                    if (startMs > 0) pdtMs = startMs + position;
                }
            }
            catch { /* 时间轴未就绪按无锚点 */ }
            Volatile.Write(ref _positionPdtMsSnapshot, pdtMs);
        }
        catch
        {
            Volatile.Write(ref _bufferedMsSnapshot, 0L);   // 内核已释放等边界：按无读数
            Volatile.Write(ref _hasReadingSnapshot, false);
            Volatile.Write(ref _positionPdtMsSnapshot, 0L);
        }
    }

    /// <summary>内核事件桥：Media3 Player.Listener 绑定接口（全默认方法，只重写契约需要的回调）。
    /// 回调在主线程到达；OnPlaybackStateChanged 映射 Buffering/Ready/Ended 三态；OnRenderedFirstFrame=出画量点；
    /// OnPlayerError 归因（错误名含解码类字样归为解码能力问题，HEVC 场景不与网络故障混报）。
    /// IsPreload=预装载实例桥：首帧/错误改道预装载账，不进会话（激活时转正恢复直通）。</summary>
    private sealed class Forwarder : Java.Lang.Object, IPlayerListener
    {
        private readonly ExoPlayerKernel _owner;
        public bool IsPreload;   // 预装载期改道账：首帧→OnPreloadFirstFrame，错误→OnPreloadFailed
        public Forwarder(ExoPlayerKernel owner) => _owner = owner;

        public void OnPlaybackStateChanged(int playbackState)
        {
            if (IsPreload)
            {
                // 预装寻位就绪沿（激活沿空窗修复批 2026-12-14）：寻位后回到 Ready=新位置可解，
                // 交会话层等待账；状态本身照旧不进会话
                if (playbackState == BasePlayer.InterfaceConsts.StateReady)
                    _owner.OnPreloadSeekReady();
                return;   // 预装载期状态不进会话：主实例状态机不受第二实例扰动
            }
            _owner.RefreshBufferedSnapshot();
            switch (playbackState)
            {
                case BasePlayer.InterfaceConsts.StateBuffering:
                    _owner.SetState(KernelState.Buffering);
                    _owner.RaiseBuffering(new BufferStats { BufferedDurationMs = Volatile.Read(ref _owner._bufferedMsSnapshot) }, true);
                    break;
                case BasePlayer.InterfaceConsts.StateReady:
                    _owner.SetState(KernelState.Playing);
                    _owner.AttachDeferredSurface();   // 统一闸放行沿（老板 2026-12-08 令）：水满挂面出画，海报帧无从抢跑
                    _owner.RestoreAudioVolume();   // 静音过渡出声沿（优化3）：新源就绪即恢复音量
                    _owner.RaiseBuffering(new BufferStats { BufferedDurationMs = Volatile.Read(ref _owner._bufferedMsSnapshot) }, false);
                    _owner.ApplyPendingSeek();   // 对帧寻位落位沿（对帧精度批）：时间轴就绪即按挂账寻位
                    break;
                case BasePlayer.InterfaceConsts.StateEnded:
                    _owner.SetState(KernelState.Ended);
                    // 直播流 Ended 视为断流信号，交会话层自救
                    _owner.RaiseError(Contracts.ErrorCode.Internal, "live stream ended unexpectedly");
                    break;
            }
        }

        public void OnRenderedFirstFrame()
        {
            if (IsPreload) { _owner.OnPreloadFirstFrame(); return; }   // 预装载首帧=就绪信号，不进出画账
            // 首帧账落日志流（v24 探针批）：首帧到底来没来、来了几轮，黑屏归因不再靠猜
            ExoPlayerKernel.DiagSink?.Invoke("[首帧] 上屏（出画量点）");
            _owner.RaiseFirstFrame();
            _owner.RaiseVideoSizeFallback(); // 首帧兜底查询（老板 2026-12-02 令）：防 OnVideoSizeChanged 漏报
        }

        /// <summary>视频真实宽高回调（老板 2026-12-02 令接线）：Media3 探得流宽高即上报端壳。</summary>
        public void OnVideoSizeChanged(VideoSize? videoSize)
        {
            if (IsPreload) return;
            if (videoSize is null) return;
            var w = videoSize.Width;
            var h = videoSize.Height;
            if (w > 0 && h > 0) _owner.RaiseVideoSize(w, h);
        }

        /// <summary>音轨诊断（老板 2026-12-03 23:3x 令）：轨道变化即盘点音轨声明/选中状态，
        /// 出画不出音时按此归因（源无音轨 / 本机解码器不支持 / 软件侧正常）。</summary>
        public void OnTracksChanged(Tracks? tracks)
        {
            if (IsPreload || tracks is null) return;
            // 源码率台阶探账（画质九级台阶批）：视频轨实有码率去重升序落账，端壳按此自适应锚点；
            // 与音轨盘点互不干扰，各自 try 包裹
            try
            {
                var groups = tracks.Groups;
                if (groups is not null)
                {
                    long[]? found = null;
                    for (int g = 0; g < groups.Size(); g++)
                    {
                        var group = (Tracks.Group)groups.Get(g)!;
                        if (group.Type != C.TrackTypeVideo) continue;
                        for (int t = 0; t < group.Length; t++)
                        {
                            var br = group.GetTrackFormat(t)?.Bitrate ?? 0;
                            if (br <= 0) continue;
                            if (found is null) found = new long[1] { br };
                            else if (System.Array.IndexOf(found, br) < 0) { var grown = new long[found.Length + 1]; found.CopyTo(grown, 0); grown[found.Length] = br; found = grown; }
                        }
                    }
                    if (found is not null) System.Array.Sort(found);
                    Volatile.Write(ref _owner._sourceVideoBitrates, found);   // 空=未探得（单码率源/未就绪）
                    // 马赛克第一刀接线（vc36 换读数）：轨码率仅探得才灌（HLS 媒体清单普遍不声明码率，
                    // 声明值不可靠）；未探得不灌 0——清账职责移交装载沿+取片实测吞吐量，此处灌 0 会把
                    // 实测读数冲掉（vc35 刀没切根因）
                    if (found is { Length: > 0 } f) ExoPlayerKernel.SourceBitrateSink?.Invoke(f[0]);
                    else ExoPlayerKernel.Trace("[轨盘点] 码率未探得（HLS 媒体清单无声明）");
                }
            }
            catch { /* 探账不致命 */ }
            try
            {
                int declared = 0, selected = 0;
                string codecs = "";
                var groups = tracks.Groups;
                if (groups is null) return;
                for (int g = 0; g < groups.Size(); g++)
                {
                    var group = (Tracks.Group)groups.Get(g)!;
                    if (group.Type != C.TrackTypeAudio) continue;
                    declared++;
                    bool sel = false;
                    for (int t = 0; t < group.Length; t++)
                        if (group.IsTrackSelected(t)) sel = true;
                    if (sel) selected++;
                    var fmt = group.Length > 0 ? group.GetTrackFormat(0) : null;
                    string mime = fmt?.SampleMimeType ?? "?";
                    string label = fmt?.Label ?? fmt?.Language ?? "";
                    codecs += $" [{mime}{(string.IsNullOrEmpty(label) ? "" : "|" + label)}{(sel ? "|选中" : "|未选")}]";
                }
                string verdict = declared == 0
                    ? "源无音轨"
                    : selected == 0
                        ? "音轨未选中（疑本机解码器不支持，Media3 静默跳过）"
                        : "音轨正常选中";
                _owner.RaiseAudioTrackDiag($"音轨盘点: 声明{declared}路 选中{selected}路 {verdict}{codecs}");
            }
            catch { /* 打点不致命 */ }
            // 视频轨盘点（v24 探针批）：与音轨盘点同口径——视频轨声明/选中状态落日志流，
            // 「解码器零真帧输出」先分清是没喂进（未选中）还是喂了不出（解码/渲染侧）
            try
            {
                int vDeclared = 0, vSelected = 0;
                string vCodecs = "";
                var groups = tracks.Groups;
                if (groups is not null)
                {
                    for (int g = 0; g < groups.Size(); g++)
                    {
                        var group = (Tracks.Group)groups.Get(g)!;
                        if (group.Type != C.TrackTypeVideo) continue;
                        vDeclared++;
                        bool sel = false;
                        for (int t = 0; t < group.Length; t++)
                            if (group.IsTrackSelected(t)) sel = true;
                        if (sel) vSelected++;
                        var fmt = group.Length > 0 ? group.GetTrackFormat(0) : null;
                        string mime = fmt?.SampleMimeType ?? "?";
                        vCodecs += $" [{mime}{(sel ? "|选中" : "|未选")}]";
                    }
                }
                string vVerdict = vDeclared == 0
                    ? "源无视频轨"
                    : vSelected == 0
                        ? "视频轨未选中（疑本机解码器不支持，Media3 静默跳过）"
                        : "视频轨正常选中";
                // [日志瘦身 2026-12-12 令] 轨盘点属每次装载的正常进展，非事件沿非异常：详级落账
                // （前缀 [详] 与会话层 SessionTrace.DetailTag 同值，内核层不依赖会话层故用字面量）
                ExoPlayerKernel.DiagSink?.Invoke("[详][视频轨盘点] 声明" + vDeclared + "路 选中" + vSelected + "路 " + vVerdict + vCodecs);
            }
            catch { /* 打点不致命 */ }
        }

        public void OnPlayerError(PlaybackException? error)
        {
            var code = error?.ErrorCodeName ?? "UNKNOWN";
            // 错误码镜像进诊断日志流（老板 2026-12-06 令②）：此前内核错误只进 logcat 不进诊断流，
            // 真机日志只见 ConnectFailure 不见死因——补一行镜像，死因现形
            ExoPlayerKernel.DiagSink?.Invoke($"[KernelError] {code} {error?.Message}");
            // HTTP 死因取证（v24 探针批）：沿 cause 链摸响应码异常，落真实状态码+打码地址——
            // 403=我们的请求头/票据被拒，404=地址构造错，302=跳转没跟上；不再靠猜
            try
            {
                var cause = error?.Cause;
                int hop = 0;
                while (cause is not null && hop++ < 8)
                {
                    if (cause is AndroidX.Media3.DataSource.HttpDataSourceInvalidResponseCodeException irc)
                    {
                        string url = "";
                        try { url = RedactUrl(irc.DataSpec?.Uri?.ToString()); } catch { }
                        ExoPlayerKernel.DiagSink?.Invoke($"[Http死因] 状态={irc.ResponseCode} url={url}");
                        break;
                    }
                    cause = cause.Cause;
                }
            }
            catch { /* 取证不致命 */ }
            // 解码类错误归因：错误名含解码字样归为解码能力问题（HEVC 场景），不与网络故障混报
            bool decoderIssue = code.Contains("DECODING", StringComparison.OrdinalIgnoreCase)
                || code.Contains("CODEC", StringComparison.OrdinalIgnoreCase);
            // 判死改真·错误分家（老板 2026-12-06 令）：解码/渲染/音轨/DRM 类=本机内部渲染问题，
            // 不与源/网络断联混报；IO/网络/超时/直播窗口落后=真断联。未知错误保守按真断联走（不漏救）。
            // 音频链异常归内部渲染类（老板 2026-12-06 令①）：AUDIO 系错误（音轨/音频解码/音频汇点等）
            // 全归内部渲染，不进断联链——音频的病不拆挂点不换线，重连随之自停
            bool internalRender = decoderIssue
                || code.Contains("AUDIO", StringComparison.OrdinalIgnoreCase)
                || code.Contains("VIDEO_FRAME_PROCESSOR", StringComparison.OrdinalIgnoreCase)
                || code.Contains("RENDERER", StringComparison.OrdinalIgnoreCase)
                || code.Contains("DRM", StringComparison.OrdinalIgnoreCase);
            if (IsPreload) { _owner.OnPreloadFailed(); return; }   // 预装载失败只记账，不进会话自救
            _owner.SetState(KernelState.Error);
            _owner.RaiseError(Contracts.ErrorCode.Internal, $"ExoPlayer error: {code}", decoderIssue, internalRender);
        }
    }

    /// <summary>帧元数据监听桥（vc189 接线，老线同款）：Media3 渲染线程回调 → 帧脉冲。</summary>
    private sealed class FrameTickForwarder : Java.Lang.Object, AndroidX.Media3.ExoPlayer.Video.IVideoFrameMetadataListener
    {
        private readonly ExoPlayerKernel _owner;
        public FrameTickForwarder(ExoPlayerKernel owner) : base() => _owner = owner;

        public void OnVideoFrameAboutToBeRendered(long presentationTimeUs, long eventTimeMs,
            AndroidX.Media3.Common.Format? format, global::Android.Media.MediaFormat? mediaFormat)
        {
            // ⑬真 HDR 通路（2026-12-08 老板令）：源色彩传输特征随帧元数据灌引擎（6=PQ/7=HLG，>0 才转发），
            // 管线据此判 BT2020_PQ 输出面与 PQ 解码；直出态也记账
            int transfer = format?.ColorInfo?.ColorTransfer ?? 0;
            if (transfer > 0) ExoPlayerKernel.SourceColorTransferSink?.Invoke(transfer);
            // ⑭色彩空间标记核对（2026-12-08 老板令 21 项）：色彩空间标记随帧元数据灌引擎（>0 才转发），
            // 管线核对与传输特征的配对一致性
            int colorSpace = format?.ColorInfo?.ColorSpace ?? 0;
            if (colorSpace > 0) ExoPlayerKernel.SourceColorSpaceSink?.Invoke(colorSpace);
            _owner.HandleFrameAboutToBeRendered(format?.FrameRate is { } fr && fr > 0 ? fr : null);
        }
    }

    /// <summary>取片监听桥（老板 2026-12-02 令「逐片爬升」）：媒体块（DATA_TYPE_MEDIA）装载完成即上报，
    /// 清单/密钥等非媒体装载不掺和。回调在主线程到达。</summary>
    private sealed class SegmentLoadForwarder : Java.Lang.Object, IAnalyticsListener
    {
        private readonly ExoPlayerKernel _owner;
        public SegmentLoadForwarder(ExoPlayerKernel owner) => _owner = owner;

        public void OnLoadCompleted(AnalyticsListenerEventTime? eventTime, LoadEventInfo? loadEventInfo, MediaLoadData? mediaLoadData)
        {
            if (mediaLoadData is null || mediaLoadData.DataType != C.DataTypeMedia) return;
            _owner.RaiseSegmentLoaded();
        }

        /// <summary>⑯解码器诊断（2026-12-08 老板令）：解码器初始化回调落诊断日志——解码器名+软硬解判定
        /// （OMX.google 前缀或 c2.android 开头=软解）+初始化耗时，真机日志据此读出实际解码器。</summary>
        public void OnVideoDecoderInitialized(AnalyticsListenerEventTime? eventTime, string? decoderName,
            long initialisationDurationMs, long initializationDurationMs)
        {
            try
            {
                string name = decoderName ?? "未知";
                bool software = name.StartsWith("OMX.google", StringComparison.Ordinal)
                    || name.StartsWith("c2.android", StringComparison.Ordinal);
                _owner._videoDecoderIsSoftware = software; // 软硬解账落内核（画质读数 -HW/-SW 标识取数）
                // [日志瘦身 2026-12-12 令] 解码器初始化属每次装载的正常进展：详级落账（[详] 同 DetailTag）
                ExoPlayerKernel.DiagSink?.Invoke(
                    "[详][DecoderInit] " + name + "（" + (software ? "软解" : "硬解") + "，初始化 " + initializationDurationMs + "ms）");
            }
            catch { /* 打点不致命 */ }
        }

        /// <summary>音频断供打点（老板 2026-12-11 令「出画必须稳」三嫌疑定罪用）：AudioTrack underrun
        /// =音频时钟卡实锤——播放时钟跟音频走，音频断供画面跟着冻。只落账不改行为，真机日志据此定罪。</summary>
        public void OnAudioUnderrun(AnalyticsListenerEventTime? eventTime, int underrunCount,
            long audioBufferDurationUs, bool isRecoveringAfterUnderRun)
        {
            try
            {
                ExoPlayerKernel.DiagSink?.Invoke(
                    $"[AudioUnderrun] 第{underrunCount}次断供，音频缓冲 {audioBufferDurationUs / 1000}ms，恢复中={isRecoveringAfterUnderRun}");
            }
            catch { /* 打点不致命 */ }
        }
    }
}
