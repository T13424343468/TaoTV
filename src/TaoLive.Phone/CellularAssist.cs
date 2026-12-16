using Android.Content;
using Android.Net;
using TaoLive.Contracts;
using TaoLive.Foundation;
using TaoLive.Session.Standby;

namespace TaoLive.Phone;

/// <summary>
/// 蜂窝辅助泵（双网抢水·蜂窝退勤统一口径，老板 2026-12-10 深夜令＋12-11 增补令）：手机专属。
/// - 7 秒闸唯一口径：以起播水位（设置项「缓冲攒几秒才出画面」，AdvancedTuning.StartWatermarkMs，
///   出厂 7 秒）为唯一闸——水位低于该线＝双网齐上（蜂窝出手）；高于该线＝蜂窝退后台。
///   全阶段统一：起播、续水、播放中同一口径。废止旧「出手线 8s/退下线 15s」独立锚点（12-11 令）。
/// - 总闸唯一（老板 12-11 令「只要多源叠加加速一个开关」）：设置页「双网协同」开关
///   （SharedSegmentLibrary.MasterEnabled）关＝蜂窝完全不参与；开＝按 7 秒闸进退。
/// - 断流重连独立（12-11 令）：蜂窝路断流按自己那条静默重连，不依赖 WiFi 路状态，无唤醒花活——
///   攒水路（StandbyWater）自带失败自判重连，退勤后网恢复由下一拍水位采样重新起路。
/// - 用量可见：蜂窝拉流字节记账，设置页读数。
/// - 兼容性（老板令）：电视/电脑端没有蜂窝——本类只在手机工程存在，无蜂窝能力的设备
///   （平板/电视 ROM）HasCellular 探测为假，整条链路惰性旁路，绝不触发流量相关逻辑。
///   电视端双网（以太＋WiFi）常驻不退勤，不走本类（TV 分支无蜂窝概念，天然不受 7 秒闸限）。
/// 蜂窝道是一条独立的攒水路（StandbyWater + 蜂窝绑定抓取器），拉到的段进共享段库喂主画面，
/// 不进三备池、不当换屏目标（蜂窝只做辅助）。
/// </summary>
public sealed class CellularAssist : IAsyncDisposable
{
    /// <summary>7 秒闸（毫秒）：读设置项「缓冲攒几秒才出画面」实时值（出厂 7 秒）。
    /// 唯一闸口径（老板 2026-12-11 令）：低于＝双网齐上；高于＝蜂窝退后台。全阶段统一。</summary>
    public static long GateWaterMs => AdvancedTuning.StartWatermarkMs;

    private readonly Func<SourceInfo?> _sourceReader;      // 当前源（会话层读数）
    private readonly SharedSegmentLibrary _library;
    private readonly object _lock = new();
    private StandbyWater? _route;                          // 蜂窝攒水路（0 或 1 条）
    private SourceInfo? _routeSource;                      // 路所挂源（换源重建）
    private long? _startLoggedSourceId;                    // 八刀之八：出手行单发账（同源重试静默，换源沿才再报）
    private long _bytesUsed;                               // 用量可见（定稿条 3）：蜂窝累计拉流字节
    private bool _disposed;

    public CellularAssist(Func<SourceInfo?> sourceReader, SharedSegmentLibrary library)
    {
        _sourceReader = sourceReader;
        _library = library;
    }

    /// <summary>设备有无蜂窝能力（探一次账）：电视/平板 ROM 无蜂窝=假，整条链路旁路。</summary>
    public static bool HasCellular { get; } = ProbeCellularCapability();

    /// <summary>系统移动数据总闸当前是否开着（设置页询问框判据）：先看蜂窝网回调账（在线即算开）；
    /// 快照不在再同步探系统总闸开关（IsDataEnabled）——回调是注册后才异步沿到，刚注册那一刻账还是空的，
    /// 只认快照会把「实际开着」误判成没开弹询问框（真机反馈 2026-12-03：实际开了仍弹框，完全没必要）。</summary>
    public static bool MobileDataOn
    {
        get
        {
            if (!HasCellular) return false;
            EnsureCellularWatch();
            if (Volatile.Read(ref _cellularNetwork) is not null) return true;
            return ProbeDataSwitchOn(); // 回调账还没沿到（刚注册/蜂窝网慢沿）：同步探总闸开关
        }
    }

    /// <summary>蜂窝网实际在线（回调账快照，泵判据）：只认真实网络——总闸开着但无信号/无网时不误起路。</summary>
    public static bool CellularNetworkOnline
    {
        get
        {
            if (!HasCellular) return false;
            EnsureCellularWatch();
            return Volatile.Read(ref _cellularNetwork) is not null;
        }
    }

    /// <summary>同步探系统移动数据总闸开关（IsDataEnabled，无公开权限要求，异常按没开走）。</summary>
    private static bool ProbeDataSwitchOn()
    {
        try
        {
            var tm = (Android.Telephony.TelephonyManager?)(Android.App.Application.Context.GetSystemService(Context.TelephonyService));
            return tm is not null && OperatingSystem.IsAndroidVersionAtLeast(26) && tm.DataEnabled;
        }
        catch { return false; } // 探测失败按没开走：走询问框引导兜底
    }

    private static Network? _cellularNetwork;          // 蜂窝网快照（回调沿更新）
    private static bool _cellularWatchRegistered;

    /// <summary>注册一次常驻蜂窝网监听（幂等）：OnAvailable 记网，OnLost 清账（同网才清，防误清他网）。</summary>
    private static void EnsureCellularWatch()
    {
        if (Volatile.Read(ref _cellularWatchRegistered)) return;
        lock (_cellularWatchLock)
        {
            if (_cellularWatchRegistered) return;
            try
            {
                var cm = (ConnectivityManager)(Android.App.Application.Context.GetSystemService(Context.ConnectivityService)
                    ?? throw new InvalidOperationException("connectivity service unavailable"));
                // 步进式 setter（绑定空性标注下链式触发 CS8602，拆步落局部变量消除，工程既有口径）
                var builder = new NetworkRequest.Builder();
                builder.AddTransportType(TransportType.Cellular);
                builder.AddCapability(NetCapability.Internet);
                var request = builder.Build() ?? throw new InvalidOperationException("network request build failed");
                cm.RegisterNetworkCallback(request, new CellularWatchCallback());
                _cellularWatchRegistered = true;
            }
            catch { /* 注册失败按没开走：跳系统页流程兜底 */ }
        }
    }

    private static readonly object _cellularWatchLock = new();

    private sealed class CellularWatchCallback : ConnectivityManager.NetworkCallback
    {
        public override void OnAvailable(Network network) => Volatile.Write(ref _cellularNetwork, network);
        public override void OnLost(Network network)
        {
            // 同网才清账：蜂窝网切换沿新网 OnAvailable 随后到，不误清
            if (ReferenceEquals(Volatile.Read(ref _cellularNetwork), network))
                Volatile.Write(ref _cellularNetwork, null);
        }
    }

    /// <summary>蜂窝累计拉流字节（设置页用量读数）。</summary>
    public long BytesUsed => Interlocked.Read(ref _bytesUsed);

    private static bool ProbeCellularCapability()
    {
        try
        {
            var tm = (Android.Telephony.TelephonyManager?)(Android.App.Application.Context.GetSystemService(Context.TelephonyService));
            // SIM 就绪闸（2026-12-16 S7 慢出画云机防御）：PhoneType!=None 只证 ROM 有电话栈——
            // 云测 x86 机/无卡平板同样报 GSM，蜂窝网回调也能沿到（虚拟网走宿主），第二网路照起
            // 却与主网同吃一条物理网：池容量被对半劈（源数×2），竞速源多样性减半，单网环境起播
            // 显著变慢（S7 慢出画六趟挂账嫌疑口径）。无 SIM=无蜂窝流量，辅助路本就无用——
            // SimState.Ready 才认蜂窝，云机/无卡设备整条链路惰性旁路，真机插卡口径不变。
            return tm is not null && tm.PhoneType != Android.Telephony.PhoneType.None
                && tm.SimState == Android.Telephony.SimState.Ready;
        }
        catch { return false; }   // 探测失败按无蜂窝走：宁可不辅助，不误触发流量
    }

    /// <summary>isPlaying 上升沿账（双网并发取水，老板 2026-12-06 令）：起播沿主动并发取水。</summary>
    private bool _wasPlaying;

    /// <summary>水位采样（读数泵秒级一拍）：7 秒闸唯一口径（老板 12-11 令）——
    /// 水位低于闸线（或读不出）＝双网齐上；高于＝蜂窝退后台。全阶段统一，无独立出手/退下锚点。</summary>
    public void OnWaterSample(long? waterMs, bool isPlaying)
    {
        // 上升沿（双网并发取水令）：起播即主动并发取水，不等水位跌破闸线
        var rising = isPlaying && !_wasPlaying;
        _wasPlaying = isPlaying;
        if (_disposed || !SharedSegmentLibrary.MasterEnabled || !HasCellular) { StopRoute(); return; }
        if (rising && CellularNetworkOnline) _ = EnsureRouteAsync();   // 起播主动并发（单飞）
        if (!isPlaying) { StopRoute(); return; }
        var water = waterMs ?? GateWaterMs;   // 读不出按闸线以下走：起播期读数缺口不误退（与 SecondNetAllowed 同口径）
        if (water >= GateWaterMs) { StopRoute(); return; }   // 水位过 7 秒闸：WiFi 供得上，蜂窝退后台
        // 水位低于 7 秒闸：蜂窝出手（蜂窝网实际不在线时起不了路，静默等——跳系统页开流量由设置页引导）
        if (!CellularNetworkOnline) { StopRoute(); return; }
        _ = EnsureRouteAsync();   // 单飞：起路异常自吞（辅助不致命，下一拍重试）
    }

    private async Task EnsureRouteAsync()
    {
        var source = _sourceReader();
        if (source is null) { StopRoute(); return; }
        lock (_lock)
        {
            if (_disposed) return;
            if (_route is { } live && !live.IsDead && _routeSource?.SourceId == source.SourceId) return;
            StopRouteLocked();
            try
            {
                var fetcher = CreateCellularFetcher();
                var route = new StandbyWater(source, fetcher, options: new StandbyWaterOptions
                {
                    Library = _library,   // 蜂窝进水进共享段库喂主画面（定稿条 6）
                    ReadyWaterMs = long.MaxValue,   // 蜂窝路不当换屏目标：永不「就绪」，只供水
                });
                _ = route.StartAsync(CancellationToken.None);
                _route = route;
                _routeSource = source;
                if (_startLoggedSourceId != source.SourceId) // 八刀之八：真状态沿单发——同源重试静默，换源沿才再报
                {
                    _startLoggedSourceId = source.SourceId;
                    CrashNet.Record($"[蜂窝] 辅助出手（水位不足，WiFi 优先口径）：{source.Url}");
                }
            }
            catch (Exception ex) { CrashNet.Record($"[蜂窝] 辅助路起失败不致命：{ex.Message}", detail: true); }
        }
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
    }

    private void StopRoute()
    {
        lock (_lock) StopRouteLocked();
    }

    private void StopRouteLocked()
    {
        var route = _route;
        _route = null;
        _routeSource = null;
        if (route is null) return;
        _ = Task.Run(async () =>
        {
            try { await route.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { CrashNet.Record($"[蜂窝] 辅助路退下异常不致命：{ex.Message}", detail: true); }
        });
    }

    /// <summary>蜂窝绑定抓取器：套接字绑蜂窝网（Network.BindSocket(Java.Net.Socket)，绑定只收 Java 系套接字，
    /// 托管套接字拿不到 Java 文件描述符——走 Java 套接字+双工流包装），流量走流量道不蹭 WiFi；
    /// 字节过账（用量可见）。蜂窝网不在了抛异常，攒水路按失败自判。</summary>
    private SegmentFetcher CreateCellularFetcher()
    {
        var network = FindCellularNetwork() ?? throw new InvalidOperationException("cellular network unavailable");
        var handler = new System.Net.Http.SocketsHttpHandler
        {
            ConnectCallback = async (ctx, ct) =>
            {
                var factory = network.SocketFactory ?? throw new InvalidOperationException("socket factory unavailable");
                var javaSocket = factory.CreateSocket() ?? throw new InvalidOperationException("socket create failed");
                network.BindSocket(javaSocket);   // 绑蜂窝网：流量走流量道
                javaSocket.TcpNoDelay = true;
                var addr = new Java.Net.InetSocketAddress(ctx.DnsEndPoint.Host, ctx.DnsEndPoint.Port);
                await Task.Run(() => javaSocket.Connect(addr, 10_000), ct).ConfigureAwait(false);
                return new JavaSocketDuplexStream(javaSocket);
            },
        };
        var http = new System.Net.Http.HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        return async (url, headers, ct) =>
        {
            using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, url);
            if (headers is not null)
                foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var data = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            Interlocked.Add(ref _bytesUsed, data.Length);   // 用量可见（定稿条 3）
            return data;
        };
    }

    /// <summary>Java 套接字双工流包装：读走输入流、写走输出流（Mono.Android 把 java 流绑成托管 Stream），
    /// HttpClient 连接回调用；释放即关套接字。</summary>
    private sealed class JavaSocketDuplexStream : System.IO.Stream
    {
        private readonly Java.Net.Socket _socket;
        private readonly System.IO.Stream _input;
        private readonly System.IO.Stream _output;

        public JavaSocketDuplexStream(Java.Net.Socket socket)
        {
            _socket = socket;
            _input = socket.InputStream ?? throw new InvalidOperationException("socket input stream unavailable");
            _output = socket.OutputStream ?? throw new InvalidOperationException("socket output stream unavailable");
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _output.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _input.Read(buffer, offset, count);
        public override void Write(byte[] buffer, int offset, int count) => _output.Write(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { _input.Dispose(); } catch { /* 已断开 */ }
                try { _output.Dispose(); } catch { /* 已断开 */ }
                try { _socket.Close(); } catch { /* 已断开 */ }
            }
            base.Dispose(disposing);
        }
    }

    private static Network? FindCellularNetwork()
    {
        EnsureCellularWatch();
        return Volatile.Read(ref _cellularNetwork);   // 回调账快照：蜂窝网在即返回，不在按没开走
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        StopRoute();
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
    }
}
