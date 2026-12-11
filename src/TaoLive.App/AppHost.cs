using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TaoLive.Contracts;
using TaoLive.Data;
using TaoLive.Services;
using TaoLive.Session;

namespace TaoLive.App;

/// <summary>
/// 组合根（加速令 2026-12-01）：Db/仓储/服务/门面/会话管理器一处装配，内置台单素材随包灌库。
/// 端壳（Phone/TV/Win）调 InitAsync 传入内核工厂——App 不引内核工程，内核由端壳注入。
/// 台单素材取自适配层 TaoLive.Catalog.ChannelTable（vc183 素材逐字口径；全限定名避免旧命名空间二义）。
/// </summary>
public static class AppHost
{
    public static DataHub Hub { get; private set; } = null!;
    public static IServiceProvider Services { get; private set; } = null!;
    public static bool Initialized { get; private set; }

    /// <summary>统一发令处（老板 2026-12-02 拍板）：后台四车道全局并发 1。
    /// 端壳读档后经此下发饥饿阈值旋钮（StarveProbeMs/StarvePreheatMs）。</summary>
    public static OutboundScheduler? Scheduler { get; private set; }

    private static Task? _initTask; // 初始化单飞闸（2026-12-09 卡死批）：并发 InitAsync 共享同一份执行

    /// <summary>初始化：建库 → 灌内置台单 → 装配服务图。幂等（重复调用直接返回）。
    /// 单飞闸（2026-12-09 卡死批根因收口）：壳层录制恢复（RecScheduler.RecoverAsync，壳 OnCreate
    /// 即点火）与播放页（InitAppHostSafe）都会调本方法，而 Initialized 在初始化末尾才置位——
    /// 两路并发会让初始化体跑两份（双 DataHub 双服务图，后者覆盖前者，会话与读数各认一张图）。
    /// 已在跑=共享同一任务；失败清闸允许重试。内核工厂取先到者（工厂只管造内核，埋点接线
    /// 统一在播放页就绪任务做，与谁赢初始化无关，见 Phone.MainActivity.WireKernel）。</summary>
    public static Task InitAsync(Func<IPlayerKernel> kernelFactory, string dbDir,
        string? resourceRoot = null, CancellationToken ct = default)
    {
        if (Initialized) return Task.CompletedTask;
        var existing = _initTask;
        if (existing is not null) return existing;
        var task = InitCoreAsync(kernelFactory, dbDir, resourceRoot, ct);
        var winner = System.Threading.Interlocked.CompareExchange(ref _initTask, task, null);
        return winner ?? task;
    }

    private static async Task InitCoreAsync(Func<IPlayerKernel> kernelFactory, string dbDir,
        string? resourceRoot = null, CancellationToken ct = default)
    {
        try
        {
            await InitBodyAsync(kernelFactory, dbDir, resourceRoot, ct).ConfigureAwait(false);
        }
        catch
        {
            _initTask = null; // 失败清闸：下次调用可重试，不永久卡在失败任务上
            throw;
        }
    }

    private static async Task InitBodyAsync(Func<IPlayerKernel> kernelFactory, string dbDir,
        string? resourceRoot = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(dbDir);
        var dbPath = Path.Combine(dbDir, "taolive.db");
        // 预置库随包落位（秒开即用 2026-12-02 老板令「建库建表提前建好，装好就有」）：
        // 首装从包内拷出预生成库（建表+种子+指纹已落好，毫秒级文件拷贝），零建库零灌种；
        // 升级装机保留用户库（收藏/观看账不丢），种子差异走下方指纹比对补灌；
        // 无预置资源（开发期）回落现场建库，口径不变。
        BundlePrebuiltDb(dbPath);
        Hub = new DataHub(dbPath);

        // 建库 + 首灌内置台单（素材逐字口径在 Shim.ChannelTable，转种子 JSON 走幂等灌库通道）
        await Hub.Initializer.EnsureDatabaseAsync(ct).ConfigureAwait(false);
        // 灌台条件化（秒开即用 2026-12-02 令·五项之2）：种子指纹没变就整段跳过——
        // 此前每次启动无条件跑四路灌种+两路清退（vc10 修「秒断」改无条件，幂等但每次都全表扫），
        // 升级装机/首库指纹不匹配才补灌一次，灌完落指纹；日常启动零灌种零清退，直接装配服务图。
        // 指纹覆盖：内置台单种子+备源种子+订阅合集+黑名单与清退口径（任一变化自动重灌）。
        var fingerprint = SeedFingerprint();
        var stored = await Hub.Settings.GetAsync(SeedFingerprintKey, ct).ConfigureAwait(false);
        if (stored != fingerprint)
        {
            await SeedBuiltinChannelsAsync(ct).ConfigureAwait(false);
            await Hub.Initializer.SeedBuiltinAsync(ct).ConfigureAwait(false); // 随包种子文件（如有）幂等补灌
            await SeedBackupSourcesAsync(ct).ConfigureAwait(false); // 探源班备源种子（幂等，同名只补源；覆盖装升级也生效）
            await SeedAuditSourcesAsync(ct).ConfigureAwait(false); // 并源批种子（老板 12-03 令「落码」：248 台 276 源，同流异名去重后口径，幂等只补源）
            await SeedAuditSourcesBAsync(ct).ConfigureAwait(false); // 补源批种子（老板 12-03 21:4x 令「赶紧收录」：探源班 57 条抽帧坐实源，幂等只补源）
            await SeedBuiltinFeedsAsync(ct).ConfigureAwait(false); // 内置订阅合集登记（幂等，按 URL 去重）
            // 黑名单清退（vc17 按老板铁令重做）：只剔实测坐实的死源/广告源主机族，
            // 不做「不在种子并集就删」的覆盖式对账（vc16 整族剔除误伤活源已实锤）。
            await BuiltinSeed.PurgeBlockedAsync(Hub.Db, ct).ConfigureAwait(false);
            // 错挂备源清退（2026-12-02 vc17 归并回归实锤）：西语台官方流错挂阿语/法语台，只拆错挂不删源。
            await BuiltinSeed.PurgeMismatchedLanguageLinksAsync(Hub.Db, ct).ConfigureAwait(false);
            // 央1错挂清退（老板 2026-12-03 00:4x 真机截图令）：系统备份还原旧库致清退批移出的
            // 湖南移动CDN/东南广电/吉林中转又挂回央1——只拆错挂不删源，存量还原库自愈。
            await BuiltinSeed.PurgeCctv1MovedOutLinksAsync(Hub.Db, ct).ConfigureAwait(false);
            // 错挂拆链清退（老板 2026-12-03 21:0x 拍板「95拆链」）：延边卫视 bfgd 源播 CCTV1 内容，
            // 只拆错挂不删源；113/114 福州生活占位页按同令保留观察（时段性疑似，不动）。
            await BuiltinSeed.PurgeMismatchedLinksAsync(Hub.Db, ct).ConfigureAwait(false);
            await Hub.Settings.SetAsync(SeedFingerprintKey, fingerprint, ct).ConfigureAwait(false);
        }

        var services = new ServiceCollection();

        // L0 数据层
        services.AddSingleton(Hub.Db);
        services.AddSingleton(Hub.Channels);
        services.AddSingleton(Hub.Feeds);
        services.AddSingleton(Hub.Sources);
        services.AddSingleton(Hub.ChannelSources);
        services.AddSingleton(Hub.SourceStats);
        services.AddSingleton(Hub.WatchStats);
        services.AddSingleton(Hub.Favorites);
        services.AddSingleton(Hub.PlayHistory);
        services.AddSingleton(Hub.Settings);
        services.AddSingleton(Hub.ProbeQueue);
        services.AddSingleton(Hub.UserPrefs);
        services.AddSingleton(Hub.Resources);
        services.AddSingleton(Hub.Epg);
        services.AddSingleton(Hub.Initializer);

        // L3 服务层
        services.AddSingleton(TimeProvider.System);
        var http = new HttpClient();
        var gate = new ResourceGate();
        // 统一发令处（老板 2026-12-02 拍板）：后台取票＞探活＞预热＞订阅，全局并发 1，播放无条件优先
        // 饥饿阈值旋钮启动落值（老板 12-03 令「旋钮值处处吃真实设置变量」）：端壳 PushTuningToRuntime
        // 在服务图建成前执行会落空（Scheduler 尚为 null），此处创建即从 AdvancedTuning 取档，启动读档必达。
        var scheduler = new OutboundScheduler(gate)
        {
            StarveProbeMs = TaoLive.Foundation.AdvancedTuning.StarveProbeSec * 1000,
            StarvePreheatMs = TaoLive.Foundation.AdvancedTuning.StarvePreheatSec * 1000,
        };
        Scheduler = scheduler;
        services.AddSingleton(scheduler);
        services.AddSingleton(http);
        services.AddSingleton<IResourceGate>(gate);
        services.AddSingleton<IFeedSyncService>(_ => new FeedSyncService(
            Hub.Feeds, Hub.Channels, Hub.Sources, Hub.ChannelSources, Hub.Epg,
            Hub.Initializer, http, gate, scheduler: scheduler));
        services.AddSingleton<IWatchStatsService>(new WatchStatsService(Hub.WatchStats));
        services.AddSingleton<IResourceService>(_ => new ResourceService(
            resourceRoot ?? Path.Combine(dbDir, "resources"),
            Hub.Resources, http, gate));
        services.AddSingleton<ISettingsService>(new SettingsService(Hub.Settings));
        services.AddSingleton<IEpgService>(new EpgService(Hub.Epg));
        services.AddSingleton<IProbeScheduler>(sp =>
        {
            var probeScheduler = new ProbeScheduler(
                Hub.Sources, Hub.ProbeQueue, Hub.SourceStats, gate, http, scheduler: scheduler);
            // 后台运行档装配（老板 2026-12-06 令）：端壳生命周期经 RunProfile 切档，各处订阅即落档——
            // 探活复探/抖动/退避、发令处闸组、取票冷却基础三处同步跟档，前后台切换零重启
            RunProfile.Subscribe(background =>
            {
                probeScheduler.ApplyRunProfile(background);
                scheduler.SetBackground(background);
                global::TaoLive.Catalog.WebTicketDesk.SetBackgroundMode(background);
            });
            return probeScheduler;
        });

        // L4 门面 + L2 会话
        services.AddSingleton<IChannelService>(sp => new ChannelService(
            Hub.Channels, Hub.Favorites, sp.GetRequiredService<IFeedSyncService>()));
        services.AddSingleton<ISourceService>(sp => new SourceService(
            Hub.Sources, Hub.ChannelSources, sp.GetRequiredService<IProbeScheduler>()));
        services.AddSingleton<IFavoriteService>(new FavoriteService(Hub.Favorites, Hub.Channels));
        services.AddSingleton<IUserSettingsService>(sp => new UserSettingsService(
            sp.GetRequiredService<ISettingsService>()));
        services.AddSingleton<IUserEpgService>(sp => new UserEpgService(
            sp.GetRequiredService<IEpgService>()));
        services.AddSingleton<ITicketGate>(sp => new TicketGateAdapter(
            new global::TaoLive.Catalog.TicketResolver(), Hub.Channels));
        services.AddSingleton<ISessionManager>(sp => new SessionManager(
            sp.GetRequiredService<ISourceService>(), kernelFactory(),
            sp.GetRequiredService<IWatchStatsService>(), gate: gate,
            tickets: sp.GetRequiredService<ITicketGate>()));
        services.AddSingleton<SessionManager>(sp =>
            (SessionManager)sp.GetRequiredService<ISessionManager>());
        services.AddSingleton<IPlaybackService>(sp =>
        {
            var svc = new PlaybackService(
                sp.GetRequiredService<ISessionManager>(),
                sp.GetRequiredService<ISourceService>());
            svc.AttachSessionEvents(sp.GetRequiredService<IWatchStatsService>());
            return svc;
        });

        // 习惯预热（4.3，老板 2026-12-02 令接线）：预热动作=按台预取源清单（读库落源池），
        // 不建播放会话；播放高峰让路由统一发令处 Preheat 道保证
        services.AddSingleton<IPreheatService>(sp => new PreheatService(
            sp.GetRequiredService<IWatchStatsService>(), gate,
            async (ids, ct) =>
            {
                var sources = sp.GetRequiredService<ISourceService>();
                foreach (var id in ids)
                    await sources.GetSourcesAsync(id, ct).ConfigureAwait(false);
            }, scheduler));

        Services = services.BuildServiceProvider();
        Initialized = true;
        StartHabitPreheat();
    }

    /// <summary>进程级收口（闸四修复 P1-3 配套）：真退场调用——停习惯预热、释放会话管理器
    /// （连带内核实例，见 SessionManager.Dispose）。幂等；Android 端壳不调（进程死亡即回收，
    /// 内核须跨 Recreate 存活），Win 端窗口 Closed 调。</summary>
    public static void Shutdown()
    {
        if (!Initialized) return;
        Initialized = false;
        try { _preheatCts?.Cancel(); } catch { }
        try
        {
            if (Services?.GetService(typeof(ISessionManager)) is IDisposable sm) sm.Dispose();
        }
        catch { /* 收口失败不拖垮退场 */ }
    }

    private static CancellationTokenSource? _preheatCts;

    /// <summary>启动错峰预热（4.3）：90 秒后预热常看 Top5（后台运行档：App 已在后台则 45 秒）。
    /// 错峰=避开起播首帧与首批绿点；预热失败静默（进台走既有起播链路），InitAsync 幂等保证只排一次。</summary>
    private static void StartHabitPreheat()
    {
        _preheatCts = new CancellationTokenSource();
        var ct = _preheatCts.Token;
        // 后台运行档（老板 2026-12-06 令）：预热错峰前台 90s、后台 45s
        var delaySec = RunProfile.IsBackground ? 45 : HabitPreheatDelaySec;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delaySec * 1000, ct).ConfigureAwait(false);
                var ids = await Services.GetRequiredService<IWatchStatsService>()
                    .GetTopHabitChannelsAsync(HabitPreheatTopN, ct).ConfigureAwait(false);
                await Services.GetRequiredService<IPreheatService>().WarmupAsync(ids, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception preheatEx) { SessionTrace.Emit($"[预热] 常看预热失败不挡启动：{preheatEx.Message}", detail: true); } // 全量审核 2026-12-08：空吞补 trace
        }, ct);
    }

    private const int HabitPreheatDelaySec = 90;
    private const int HabitPreheatTopN = 5;

    // —— 灌台条件化（秒开即用 2026-12-02 令·五项之2）——
    private const string SeedFingerprintKey = "seed_fingerprint";

    /// <summary>预置库随包落位：首装（库不存在）从嵌入资源拷出预生成库；升级装机不动用户库。
    /// 预置库由 tools/SeedBuilder 用同一套组合根代码生成（含种子指纹），指纹过期由条件化补灌自愈。</summary>
    private static void BundlePrebuiltDb(string dbPath)
    {
        if (File.Exists(dbPath)) return; // 升级装机：保留用户库
        var asm = typeof(AppHost).Assembly;
        var name = asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("prebuilt_taolive.db", StringComparison.Ordinal));
        if (name is null) return; // 无预置资源（开发期）：走现场建库兜底
        using var stream = asm.GetManifestResourceStream(name)!;
        using var output = new FileStream(dbPath, FileMode.CreateNew, FileAccess.Write);
        stream.CopyTo(output);
        // 旧残留 WAL/SHM 一并清掉，防旧页混入新库
        try { File.Delete(dbPath + "-wal"); } catch (IOException) { }
        try { File.Delete(dbPath + "-shm"); } catch (IOException) { }
    }

    /// <summary>灌种/清退逻辑口径版本：改灌种或清退逻辑（非种子数据）时递增，触发全量重灌。
    /// 2（2026-12-02 养源接线批）：内置源插队前排（公开聚合降级为补充）+ 测速样本列旧库补列。
    /// 3（2026-12-08 分类归位批）：种子合并随种子归位内置台分类（CCTV系归央视，老板令）。</summary>
    private const int SeedLogicVersion = 3;
    /// <summary>内置订阅合集（老板 11-26 拍板「只做内置订阅」）：旧线沿用地址登记成内置 feed。</summary>
    private static readonly (string Name, string Url)[] BuiltinFeedList =
    [
        ("IPTV4 合集（vbskycn）", "https://raw.githubusercontent.com/vbskycn/iptv/master/tv/iptv4.m3u"),
        ("IPTV6 合集（vbskycn）", "https://raw.githubusercontent.com/vbskycn/iptv/master/tv/iptv6.m3u"),
        ("高清典藏合集（suxuang）", "https://raw.githubusercontent.com/suxuang/myIPTV/main/ipv4.m3u"),
    ];

    /// <summary>种子指纹：内置台单种子+备源种子+订阅合集+黑名单与错挂清退口径逐项入_hash，
    /// 任一变化即换指纹触发一次全量补灌（首库/升级装机 settings 无指纹=必灌，vc10 修「秒断」口径保持）。</summary>
    private static string SeedFingerprint()
    {
        var payload = string.Join("\n",
            SeedLogicVersion,
            BuildChannelsSeedJson(),
            ReadBackupSeedJson() ?? "",
            ReadAuditSeedJson() ?? "",
            ReadAuditSeedBJson() ?? "",
            string.Join("|", BuiltinFeedList.Select(f => f.Url)),
            string.Join("|", BuiltinSeed.BlockedSourceHosts),
            BuiltinSeed.CgtnEspanolHost + "|" + BuiltinSeed.CgtnEspanolChannel);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(payload)));
    }

    /// <summary>内置订阅合集登记：幂等按 URL 去重。同步节奏由 FeedSyncService 指数退避管理，
    /// 探活与坏票轮换兜底上游源质量。</summary>
    private static async Task SeedBuiltinFeedsAsync(CancellationToken ct)
    {
        foreach (var (name, url) in BuiltinFeedList)
        {
            if (await Hub.Feeds.FindByUrlAsync(url, ct).ConfigureAwait(false) is not null)
                continue; // 已登记（含用户侧同名地址），不重复入库
            await Hub.Feeds.InsertAsync(new Contracts.FeedEntity
            {
                Name = name,
                Url = url,
                Kind = Contracts.FeedKind.Builtin,
                Format = "m3u",
                SyncIntervalHours = 24,
                Enabled = true,
            }, ct).ConfigureAwait(false);
        }
    }

    /// <summary>探源班备源种子灌库（2026-12-02 老板令「把新的种子数据更新进去」）：
    /// 嵌入资源 BuiltinBackupSeed.json（探源班四仓库聚合探活产物：33 台补源 + 5 新台 46 条活源），
    /// 走幂等合并通道——同名频道只补源不覆盖用户处置，新台按种子类别建台。
    /// 条件化后仅在种子指纹变化时执行（覆盖装升级也能补进新源）。</summary>
    private static async Task SeedBackupSourcesAsync(CancellationToken ct)
    {
        var json = ReadBackupSeedJson();
        if (json is null) return;
        await BuiltinSeed.ApplyAsync(Hub.Db, json, ct).ConfigureAwait(false);
    }

    /// <summary>读嵌入资源 BuiltinBackupSeed.json（纯读取不落库；指纹计算与灌库共用）。</summary>
    private static string? ReadBackupSeedJson()
    {
        var asm = typeof(AppHost).Assembly;
        var name = asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("BuiltinBackupSeed.json", StringComparison.Ordinal));
        if (name is null) return null;
        using var stream = asm.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd(); // 嵌入资源内存读取，同步直读（不绕异步）
    }

    /// <summary>并源批种子灌库（老板 2026-12-03 令「落码去，出两个版本的手机版」）：
    /// 嵌入资源 BuiltinAuditSeed1203.json（老订阅池 280 条探活源帧证认台产物：244 新台 + 8 现有台补源 13 条；
    /// 分类按老板 12-03 19:56 令——只新增「海外」一类，其余并入央视/专项/省台/城市台），
    /// 走幂等合并通道——同名频道只补源不覆盖用户处置，新台按种子类别建台；源名随种子落库（钳 8 字）。</summary>
    private static async Task SeedAuditSourcesAsync(CancellationToken ct)
    {
        var json = ReadAuditSeedJson();
        if (json is null) return;
        await BuiltinSeed.ApplyAsync(Hub.Db, json, ct).ConfigureAwait(false);
    }

    /// <summary>读嵌入资源 BuiltinAuditSeed1203.json（纯读取不落库；指纹计算与灌库共用）。</summary>
    private static string? ReadAuditSeedJson()
    {
        var asm = typeof(AppHost).Assembly;
        var name = asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("BuiltinAuditSeed1203.json", StringComparison.Ordinal));
        if (name is null) return null;
        using var stream = asm.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd(); // 嵌入资源内存读取，同步直读（不绕异步）
    }

    /// <summary>补源批种子灌库（老板 2026-12-03 21:4x 令「赶紧收录」）：嵌入资源 BuiltinAuditSeed1203b.json
    /// （探源班 57 条抽帧坐实源：央视主链 15、央视专版 13、卫视 5、市县地方台 19、海外 5；
    /// 含原排除组翻案收录 7 条。分类按既有口径——只新增「海外」一类，其余并入央视/专项/省台/城市台），
    /// 走幂等合并通道——同名频道只补源不覆盖用户处置，新台按种子类别建台；源名随种子落库（钳 8 字）。
    /// 打通方式口径（老板 12-03 21:42 令「保证收录就能用」）：本批 57 条均为直连 HLS（含带鉴权参数的
    /// 直连地址），无需动态取票，TicketKind 落 direct；后续如收录需动态取票的源，按票种扩展适配。</summary>
    private static async Task SeedAuditSourcesBAsync(CancellationToken ct)
    {
        var json = ReadAuditSeedBJson();
        if (json is null) return;
        await BuiltinSeed.ApplyAsync(Hub.Db, json, ct).ConfigureAwait(false);
    }

    /// <summary>读嵌入资源 BuiltinAuditSeed1203b.json（纯读取不落库；指纹计算与灌库共用）。</summary>
    private static string? ReadAuditSeedBJson()
    {
        var asm = typeof(AppHost).Assembly;
        var name = asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("BuiltinAuditSeed1203b.json", StringComparison.Ordinal));
        if (name is null) return null;
        using var stream = asm.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd(); // 嵌入资源内存读取，同步直读（不绕异步）
    }

    /// <summary>内置台单素材灌库：Shim.ChannelTable 逐字素材转种子 JSON，走幂等合并通道。
    /// vc10 修「秒断」根子①：票种随种子落库（ysp_ckey/cztv_page/…），Web 取票口不再被当直连。
    /// 条件化后仅在种子指纹变化时执行（首库/升级装机必灌，票种回补口径保持）。</summary>
    private static async Task SeedBuiltinChannelsAsync(CancellationToken ct)
        => await BuiltinSeed.ApplyAsync(Hub.Db, BuildChannelsSeedJson(), ct).ConfigureAwait(false);

    /// <summary>内置台单种子 JSON 构建（纯构建不落库；指纹计算与灌库共用）。</summary>
    private static string BuildChannelsSeedJson()
    {
        var channels = global::TaoLive.Catalog.ChannelTable.Build();
        var seed = new
        {
            channels = channels.Select(c => new
            {
                name = c.Name,
                category = c.CategoryName,
                sources = c.SourceEndpoints.Select(e => new
                {
                    url = e.Url,
                    type = e.Kind == global::TaoLive.Model.SourceKind.Web ? "web" : "hls",
                    // 2026-12-02 出包级缺陷修（老板令「全部落地一次性出」）：原 ticket_kind 蛇形命名与
                    // BuiltinSeed.SeedSource.TicketKind 大小写不敏感匹配不上（下划线不折叠），票种永远读不中，
                    // vc10「票种随种子落库」修复从未生效——预置库 158 条源全部落成直连。改驼峰对齐反序列化。
                    ticketKind = TicketKindOf(e.Ticket),
                }).ToList(),
            }).ToList(),
        };
        return JsonSerializer.Serialize(seed);
    }

    /// <summary>端点票种枚举 → 种子字符串（口径同 TicketGateAdapter.ParseTicketKind；直连/未登记落空=直连）。</summary>
    private static string? TicketKindOf(global::TaoLive.Model.SourceTicketKind kind) => kind switch
    {
        global::TaoLive.Model.SourceTicketKind.YspCkey => "ysp_ckey",
        global::TaoLive.Model.SourceTicketKind.CztvPage => "cztv_page",
        global::TaoLive.Model.SourceTicketKind.GzstvReferer => "gzstv_referer",
        global::TaoLive.Model.SourceTicketKind.KankanSign => "kankan_sign",
        global::TaoLive.Model.SourceTicketKind.NmtvTable => "nmtv_table",
        global::TaoLive.Model.SourceTicketKind.GxtvTable => "gxtv_table",
        global::TaoLive.Model.SourceTicketKind.JstvSign => "jstv_sign",
        _ => null,
    };
}
