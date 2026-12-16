using Android.Content;
using Android.Net;
using TaoLive.Contracts;
using TaoLive.Session.Standby;

namespace TaoLive.Tv;

/// <summary>
/// WiFi 辅路（双通道竞速，老板 2026-12-03 拍板「网线主路+WiFi 辅路」）：电视端网线走系统默认路由
/// （主路照旧不动），WiFi 网卡常被闲置——本类把辅助攒水路的套接字显式绑到 WiFi 网
/// （ConnectivityManager.Network.BindSocket，手机版蜂窝辅助同款机制），两条物理通道一起拉流。
/// - 出手/退下按水位滞回（对齐手机蜂窝辅助定稿条 3）：水位低于 8 秒出手、回到 15 秒退下；
/// - 攒水路只供水不换屏（ReadyWaterMs=long.MaxValue，永不「就绪」），进水进共享段库喂主画面；
/// - 双通道前提：网线与 WiFi 同时在线（只接一条时绑了也是同一条道，辅助路惰性旁路不白拉）；
/// - 部分 ROM 插网线自动断 WiFi：WiFi 网不在账即静默等，下一拍重试，不误拉不致命。
/// </summary>
public sealed class WifiAssist : IAsyncDisposable
{
    /// <summary>出手线（毫秒）：水位低于此线 → WiFi 辅路补拉。</summary>
    public const long AssistOnWaterMs = 8_000;
    /// <summary>退下线（毫秒）：水位回到此线以上 → 主路缓过来了，辅路退下。</summary>
    public const long AssistOffWaterMs = 15_000;

    private readonly Func<SourceInfo?> _sourceReader;      // 当前源（会话层读数）
    private readonly SharedSegmentLibrary _library;
    private readonly object _lock = new();
    private StandbyWater? _route;                          // WiFi 攒水路（0 或 1 条）
    private SourceInfo? _routeSource;                      // 路所挂源（换源重建）
    private long? _startLoggedSourceId;                    // 八刀之八：出手行单发账（同源重试静默，换源沿才再报）
    private System.Net.Http.HttpClient? _routeHttp;        // 路所配 HTTP 客户端（退下随路回收，防换源泄漏）
    private bool _disposed;

    /// <summary>构造：注入源读数与共享水库，双通道出手时建 WiFi 攒水路用。</summary>
    public WifiAssist(Func<SourceInfo?> sourceReader, SharedSegmentLibrary library)
    {
        _sourceReader = sourceReader;
        _library = library;
    }

    /// <summary>网线在线（回调账快照）：双通道前提之一——网线做主路。</summary>
    public static bool EthernetOnline { get { EnsureNetworkWatch(); return Volatile.Read(ref _ethernetNetwork) is not null; } }

    /// <summary>WiFi 在线（回调账快照）：双通道前提之二——WiFi 做辅路；不在账即静默等（ROM 断 WiFi 口径）。</summary>
    public static bool WifiNetworkOnline { get { EnsureNetworkWatch(); return Volatile.Read(ref _wifiNetwork) is not null; } }

    private static Network? _wifiNetwork;                  // WiFi 网快照（回调沿更新）
    private static Network? _ethernetNetwork;              // 网线网快照（回调沿更新）
    private static bool _watchRegistered;
    private static readonly object _watchLock = new();

    /// <summary>注册一次常驻网络监听（幂等）：WiFi 与网线各记各的账，OnLost 同网才清（防误清他网）。</summary>
    private static void EnsureNetworkWatch()
    {
        if (Volatile.Read(ref _watchRegistered)) return;
        lock (_watchLock)
        {
            if (_watchRegistered) return;
            try
            {
                var cm = (ConnectivityManager)(Android.App.Application.Context.GetSystemService(Context.ConnectivityService)
                    ?? throw new InvalidOperationException("connectivity service unavailable"));
                Register(cm, TransportType.Wifi);
                Register(cm, TransportType.Ethernet);
                _watchRegistered = true;
            }
            catch { /* 注册失败按单通道走：辅助路惰性旁路，不致命 */ }
        }
    }

    private static void Register(ConnectivityManager cm, TransportType transport)
    {
        // 步进式 setter（绑定空性标注下链式触发 CS8602，拆步落局部变量消除，工程既有口径）
        var builder = new NetworkRequest.Builder();
        builder.AddTransportType(transport);
        builder.AddCapability(NetCapability.Internet);
        var request = builder.Build() ?? throw new InvalidOperationException("network request build failed");
        cm.RegisterNetworkCallback(request, new WatchCallback(transport));
    }

    /// <summary>网络回调账：OnAvailable 记网、OnLost 同网才清（防网络切换沿误清他网账）。</summary>
    private sealed class WatchCallback(TransportType transport) : ConnectivityManager.NetworkCallback
    {
        /// <summary>网络可用沿：按传输类型各记各的账（WiFi 记辅路账、网线记主路账）。</summary>
        public override void OnAvailable(Network network)
        {
            if (transport == TransportType.Wifi) Volatile.Write(ref _wifiNetwork, network);
            else Volatile.Write(ref _ethernetNetwork, network);
        }

        public override void OnLost(Network network)
        {
            // 同网才清账：网络切换沿新网 OnAvailable 随后到，不误清
            if (transport == TransportType.Wifi)
            {
                if (ReferenceEquals(Volatile.Read(ref _wifiNetwork), network)) Volatile.Write(ref _wifiNetwork, null);
            }
            else if (ReferenceEquals(Volatile.Read(ref _ethernetNetwork), network)) Volatile.Write(ref _ethernetNetwork, null);
        }
    }

    /// <summary>双通道就绪：网线与 WiFi 同时在线（缺一条=单通道，辅助路不起不白拉）。</summary>
    public static bool DualChannelOnline => EthernetOnline && WifiNetworkOnline;

    /// <summary>isPlaying 上升沿账（双网并发取水，老板 2026-12-06 令）：起播沿主动并发取水。</summary>
    private bool _wasPlaying;

    /// <summary>水位采样（守卫泵 3 秒一拍）：按水位档决定辅路出手/退下（滞回口径对齐手机蜂窝辅助）。</summary>
    public void OnWaterSample(long? waterMs, bool isPlaying)
    {
        // 上升沿（双网并发取水令）：起播即主动并发取水，不等水位跌破出手线；滞回线照旧
        var rising = isPlaying && !_wasPlaying;
        _wasPlaying = isPlaying;
        if (_disposed || !SharedSegmentLibrary.MasterEnabled || !DualChannelOnline) { StopRoute(); return; }
        if (rising) _ = EnsureRouteAsync();   // 起播主动并发（单飞）
        if (!isPlaying) { StopRoute(); return; }
        var water = waterMs ?? AssistOffWaterMs;   // 读不出按有水走：不因读数缺口误起辅路
        if (water >= AssistOffWaterMs) { StopRoute(); return; }   // 主路缓过来了，退下
        if (water >= AssistOnWaterMs) return;                      // 带内观察：不动
        // 供水不足：WiFi 辅路出手（WiFi 网不在账时起不了路，静默等——下一拍重试）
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
                var (fetcher, http) = CreateBoundFetcher();
                var route = new StandbyWater(source, fetcher, options: new StandbyWaterOptions
                {
                    Library = _library,             // 辅路进水进共享段库喂主画面（定稿条 6）
                    ReadyWaterMs = long.MaxValue,   // 辅路不当换屏目标：永不「就绪」，只供水
                });
                _ = route.StartAsync(CancellationToken.None);
                _route = route;
                _routeHttp = http;
                _routeSource = source;
                if (_startLoggedSourceId != source.SourceId) // 八刀之八：真状态沿单发——同源重试静默，换源沿才再报
                {
                    _startLoggedSourceId = source.SourceId;
                    CrashNet.Record($"[WiFi辅路] 双通道出手（水位不足，网线主路口径）：{source.Url}");
                }
            }
            catch (Exception ex) { CrashNet.Record($"[WiFi辅路] 辅助路起失败不致命：{ex.Message}", detail: true); }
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
        var http = _routeHttp;
        _route = null;
        _routeHttp = null;
        _routeSource = null;
        if (route is null) return;
        _ = Task.Run(async () =>
        {
            try { await route.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { CrashNet.Record($"[WiFi辅路] 辅助路退下异常不致命：{ex.Message}", detail: true); }
            try { http?.Dispose(); } catch { /* 客户端回收异常不致命（修红自查 2026-12-04：换源重建不再泄漏，对齐 Win NetAssist 口径） */ }
        });
    }

    /// <summary>WiFi 绑定抓取器：套接字绑 WiFi 网（Network.BindSocket(Java.Net.Socket)，绑定只收 Java 系套接字，
    /// 托管套接字拿不到 Java 文件描述符——走 Java 套接字+双工流包装），流量走 WiFi 道不蹭默认路由；
    /// WiFi 网不在了抛异常，攒水路按失败自判。返回客户端随路回收（StopRouteLocked，修红自查 2026-12-04）。
    /// 双网抢水令 12（老板 12-10 深夜口述）：公开化为静态口，三备池 net1 路经端壳钩子取同一绑定抓取器
    /// （电视端以太＋WiFi 双网常驻，不受 7 秒闸限）。</summary>
    public static (SegmentFetcher Fetcher, System.Net.Http.HttpClient Http) CreateBoundFetcher()
    {
        EnsureNetworkWatch();
        var network = Volatile.Read(ref _wifiNetwork) ?? throw new InvalidOperationException("wifi network unavailable");
        var handler = new System.Net.Http.SocketsHttpHandler
        {
            ConnectCallback = async (ctx, ct) =>
            {
                var factory = network.SocketFactory ?? throw new InvalidOperationException("socket factory unavailable");
                var javaSocket = factory.CreateSocket() ?? throw new InvalidOperationException("socket create failed");
                network.BindSocket(javaSocket);   // 绑 WiFi 网：流量走辅路不蹭默认路由
                javaSocket.TcpNoDelay = true;
                var addr = new Java.Net.InetSocketAddress(ctx.DnsEndPoint.Host, ctx.DnsEndPoint.Port);
                await Task.Run(() => javaSocket.Connect(addr, 10_000), ct).ConfigureAwait(false);
                return new JavaSocketDuplexStream(javaSocket);
            },
        };
        var http = new System.Net.Http.HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        SegmentFetcher fetcher = async (url, headers, ct) =>
        {
            using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, url);
            if (headers is not null)
                foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        };
        return (fetcher, http);
    }

    /// <summary>Java 套接字双工流包装：读走输入流、写走输出流（Mono.Android 把 java 流绑成托管 Stream），
    /// HttpClient 连接回调用；释放即关套接字。（与手机版蜂窝辅助同款，端内各自持有一份。）</summary>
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

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        StopRoute();
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
    }
}
