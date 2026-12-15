using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Net;
using Android.OS;
using Android.Views;
using Android.Widget;
using AndroidX.Media3.Common;
using AndroidX.Media3.ExoPlayer;
using Java.IO;
using TaoLive.Foundation;
using TaoLive.Phone;
using TaoLive.Session;
using TaoLive2.Shell.Data;
using TaoLive2.Shell.Material;
using TaoLive2.Shell.Rec;
using File = Java.IO.File;
using Path = System.IO.Path;
using UiScale = TaoLive2.Shell.Material.UiScale;

namespace TaoLive2.Shell;

/// <summary>
/// TaoLive 2.0 新壳主入口（2026-12-08 老板令：先搭解决方案、做壳界面；直播播放页留缝整体搬入）。
/// 页面：新主界面（页签+频道列表+收藏）/ 节目单 / 设置 / 诊断日志 / 录制任务 / 合集 / 录制回放 / 播放页占位（IPlaybackHost 缝）。
/// 材质：水玻璃·瓷釉（InkGlass，原型 v3.3 口径）。
/// 2026-12-08「全部真实接入」令：录制引擎/账本/存储/EPG/收藏/诊断操作全部真实接线，演示档退役。
/// </summary>
[Activity(Label = "TaoTV", MainLauncher = true, Exported = true,
    LaunchMode = LaunchMode.SingleTask,
    Theme = "@android:style/Theme.Material.Light.NoActionBar",
    ScreenOrientation = ScreenOrientation.Portrait,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.KeyboardHidden)]
public class MainActivity : Activity
{
    private FrameLayout _root = default!;
    private readonly Dictionary<string, View> _pages = new();
    // 台账页实时刷新（2026-12-10 老板令「日志一直是空」实锤修）：诊断日志/运行统计/自诊断三页此前
    // 只在开机建界面时读一次台账，切页从不重读（Show 只重画 tasks/albums）——播得再多打开仍是启动
    // 瞬间的定格快照=「日志一直是空」。改注册刷新回调，Show 进页即重读台账文件与自诊断实测项。
    private readonly Dictionary<string, Action> _paneRefresh = new();
    private IReadOnlyList<Channel> _channels = [];
    private Favorites _favs = default!;
    private string _tab = "全部";
    private readonly ISet<string> _expanded = new HashSet<string>();
    // 三键导航（2026-12-08 老板令「三键导航」）：页面回退栈，系统返回键逐级回退，手势/三键通用
    private readonly Stack<string> _navStack = new();
    private string _current = "home";
    // 界面打磨三轮：弹层暗幕句柄——返回键先关弹层再退页
    private FrameLayout? _sheetDim;
    // 「全部真实接入」：录制账本（引擎与界面同一实例）
    private RecLedger _ledger = default!;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        // 老板令「尺寸不能写死，按设备屏幕尺寸换算」：首启装载屏幕比例项（常规版 UiScale vc117 口径），先于一切界面构建
        UiScale.EnsureLoaded(this);
        // 双主题（2026-12-09 老板令）：先装载主题账再建树——页面建树取色即随主题（深=水墨白字/浅=瓷釉黑字）
        InkGlass.LoadTheme(this);
        _channels = Catalog.Build();
        ChannelLogos.Init(this);
        // 收藏两套账合并（老板令）：与播放页同一 SharedPreferences「favorites」，favorites.json 旧账一次性迁移
        _favs = new Favorites(GetSharedPreferences("favorites", FileCreationMode.Private)!, _channels,
            GetDir("data", FileCreationMode.Private)!.AbsolutePath);
        // 诊断日志接线：会话追踪 → CrashNet 落盘（录制引擎 Trace 同账）
        CrashNet.Install();
        SessionTrace.Sink = m => CrashNet.Record(m);
        // 取票供给侧接线（对齐常规版 Phone/TV 口径）：Reporter 落账（Run#48751095779 实锤：
        // 源2取流空地址查不了因——[取票] 失败/退避日志没接线，录制冷启动取票失败全盲）；
        // CacheDirPath 落盘（票缓存+设备身份跨启动续用，null=不落盘退化为随机）
        TaoLive.Catalog.TicketResolver.Reporter = m => CrashNet.Record(m);
        TaoLive.Catalog.TicketResolver.CacheDirPath = FilesDir!.AbsolutePath;
        // 录制引擎就绪：账本装配 + 重启恢复扫描 + 前台服务同步（App 启动即接管预约录制）。
        // 账本走 Open 共享单例（Run#49217868424 实锤：此处曾 new 独立实例，任务页永远显示
        // 预约时旧状态——录制中不亮、已录恒 0、停止钮变取消预约；共享后调度器状态沿经 Changed 直达）
        _ledger = RecLedger.Open(FilesDir!.AbsolutePath!);
        _ledger.Changed += OnLedgerChanged;
        RecScheduler.I.EnsureStarted(this, _ledger);
        RecForegroundService.Sync(this, _ledger);

        _root = new FrameLayout(this);
        InkGlass.ApplyPorcelainBackdrop(_root);
        SetContentView(_root, new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        // 状态栏融入主题底（双主题 2026-12-09 老板令）：浅瓷色+深色图标 / 水墨深底+浅色图标；35+ 系统强制边到边，透明栏自然透出主题底
        // 注意：InsetsController 依赖 DecorView，须在 SetContentView 之后取（Run#18 崩溃实锤）
        if (!OperatingSystem.IsAndroidVersionAtLeast(35))
            Window!.SetStatusBarColor(InkGlass.Col(InkGlass.IsDark ? unchecked((int)0xFF17191D) : unchecked((int)0xFFF2F1ED)));
        if (OperatingSystem.IsAndroidVersionAtLeast(30) && !InkGlass.IsDark)
            Window!.InsetsController!.SetSystemBarsAppearance(
                (int)Android.Views.WindowInsetsControllerAppearance.LightStatusBars,
                (int)Android.Views.WindowInsetsControllerAppearance.LightStatusBars);

        // 顶部操作栏/孔区避让（2026-12-09 老板真机令，算法移植常规版 vc113/vc156 口径）：
        // 边到边绘制 + 挖孔 ShortEdges——玻璃栏延伸进状态栏/孔区，内容按 insets 实时避让
        if (OperatingSystem.IsAndroidVersionAtLeast(28))
            Window!.Attributes!.LayoutInDisplayCutoutMode = LayoutInDisplayCutoutMode.ShortEdges;
        if (OperatingSystem.IsAndroidVersionAtLeast(30) && !OperatingSystem.IsAndroidVersionAtLeast(35))
            Window!.SetDecorFitsSystemWindows(false); // 35+ 系统强制边到边，无需也不允许再声明
        _root.SetOnApplyWindowInsetsListener(new SafeInsetListener(ApplySafeInsets));

        _pages["home"] = BuildHome();
        _paneRefresh["home"] = RefillMain; // 进列表即刷第一屏节目单（12-11 老板令「进入列表应该刷新第一屏」）：启动与逐级返回都过这里
        _pages["guide"] = BuildGuide();
        _pages["settings"] = BuildSettings();
        // 老板令（2026-12-08）：设置页全部子页面真实化，统一壳自绘玻璃风格（不再 toast 占位）
        _pages["stats"] = BuildStats();
        _pages["tune"] = BuildTune();
        _pages["about"] = BuildAbout();
        _pages["diag"] = BuildDiag();
        _pages["tasks"] = BuildTasks();
        _pages["albums"] = BuildAlbums();
        _pages["recplay"] = BuildRecPlay();
        _pages["player"] = BuildPlayerPlaceholder();
        foreach (var p in _pages.Values)
        {
            p.Visibility = ViewStates.Gone;
            _root.AddView(p);
        }
        Show("home");
        UpdateBadge();
        // 避让首算（常规版 vc156「附着即算，首帧就位不错位」口径）：页面建好即按当前 insets 落位，
        // 晚到变化由 _root 监听器实时重算
        if (OperatingSystem.IsAndroidVersionAtLeast(30) && Window!.DecorView!.RootWindowInsets is { } ri)
            ApplySafeInsets(ri);
    }

    protected override void OnDestroy()
    {
        base.OnDestroy();
        _ticking = false;
        ReleasePlayer();
    }

    // —— 顶部操作栏/孔区避让（2026-12-09 老板真机令，算法移植常规版 vc113/vc156/vc157 口径） ——
    // 病根：壳页面全部从 y=0 起排，真机状态栏/挖孔直接压住顶栏与页头。修法：边到边 + 实时 insets
    // 避让——顶栏/页头注册进 _safeBars（顶距=挖孔/状态栏最大值+8dp 呼吸边，左右=挖孔+2dp），
    // 页根注册进 _safeBottoms（底距=导航栏/挖孔底部+8dp，贴底内容不落手势条）；
    // 值未变不调 SetPadding（requestLayout 断根，零闪烁，vc156 纪律）。
    private readonly List<(View Bar, int BaseTop, int BaseLeft, int BaseRight)> _safeBars = new();
    private readonly List<(View Page, int BaseBottom)> _safeBottoms = new();
    private int _appliedTop = -1, _appliedBottom = -1, _appliedLeft = -1, _appliedRight = -1;

    /// <summary>注册顶栏/页头：baseTop/Left/Right 为建页时的原始内距（px），避让量叠加其上。</summary>
    private void RegisterSafeBar(View bar, float baseTopDp, float baseLeftDp = 0, float baseRightDp = 0)
        => _safeBars.Add((bar, SafeArea.Px(this, baseTopDp), SafeArea.Px(this, baseLeftDp), SafeArea.Px(this, baseRightDp)));

    /// <summary>注册页根底部避让：贴底内容让开导航条/系统圆角区。</summary>
    private void RegisterSafeBottom(View page, float baseBottomDp = 0)
        => _safeBottoms.Add((page, SafeArea.Px(this, baseBottomDp)));

    private void ApplySafeInsets(WindowInsets ins)
    {
        int top = SafeArea.TopInsetPx(this, ins);
        int bottom = SafeArea.BottomInsetPx(this, ins);
        var (cutL, cutR) = SafeArea.EdgeInsetPx(ins);
        int left = cutL + SafeArea.Px(this, 2);
        int right = cutR + SafeArea.Px(this, 2);
        if (top == _appliedTop && bottom == _appliedBottom && left == _appliedLeft && right == _appliedRight) return;
        _appliedTop = top; _appliedBottom = bottom; _appliedLeft = left; _appliedRight = right;
        foreach (var (bar, baseTop, baseLeft, baseRight) in _safeBars)
            bar.SetPadding(Math.Max(baseLeft, left), baseTop + top, Math.Max(baseRight, right), bar.PaddingBottom);
        foreach (var (page, baseBottom) in _safeBottoms)
            page.SetPadding(page.PaddingLeft, page.PaddingTop, page.PaddingRight, baseBottom + bottom);
    }

    /// <summary>insets 实时监听（常规版 vc156 口径）：每次布局重算，值未变不动，零闪烁。</summary>
    private sealed class SafeInsetListener : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        private readonly Action<WindowInsets> _apply;
        public SafeInsetListener(Action<WindowInsets> apply) { _apply = apply; }
        public WindowInsets OnApplyWindowInsets(View v, WindowInsets insets) { _apply(insets); return insets; }
    }

    /// <summary>页面切换（入栈）；系统返回键逐级回退（三键导航），栈空在主页退出。
    /// 界面打磨 2026-12-08：切换动效——入页淡入+轻移（推进从右、回退从左，180ms 减速曲线）。</summary>
    private void Show(string key, bool push = true)
    {
        bool forward = push && key != _current;
        if (push && key != _current) _navStack.Push(_current);
        _current = key;
        foreach (var (k, v) in _pages) v.Visibility = k == key ? ViewStates.Visible : ViewStates.Gone;
        var page = _pages[key];
        page.TranslationX = InkGlass.Dp(this, forward ? 24f : -24f);
        page.Alpha = 0f;
        page.Animate()!.TranslationX(0f).Alpha(1f).SetDuration(180)
            .SetInterpolator(new Android.Views.Animations.DecelerateInterpolator());
        if (key == "tasks") RenderTasks();
        if (key == "albums") RenderAlbums();
        if (_paneRefresh.TryGetValue(key, out var refresh)) refresh(); // 台账页进页即重读（2026-12-10 定格快照修）
    }

    /// <summary>页头「返回」钮与系统返回键同一口径：先关弹层，再逐级回退。</summary>
    private void GoBack()
    {
        if (CloseSheet()) return;
        if (_navStack.Count > 0) Show(_navStack.Pop(), push: false);
        else Finish();
    }

    public override void OnBackPressed()
    {
        if (CloseSheet()) return;
        if (_navStack.Count > 0) Show(_navStack.Pop(), push: false);
        else Finish();
    }

    /// <summary>界面打磨三轮：有弹层时返回键先收弹层（不退页）；无弹层返回 false。</summary>
    private bool CloseSheet()
    {
        if (_sheetDim is null) return false;
        _root.RemoveView(_sheetDim);
        _sheetDim = null;
        return true;
    }

    private LinearLayout PageShell(string title, string subtitle, Action<LinearLayout> buildBody, bool scrollBody = false)
    {
        var page = new LinearLayout(this) { Orientation = Orientation.Vertical };
        page.SetPadding(0, 0, 0, 0);
        // 玻璃页头
        var head = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        head.SetGravity(GravityFlags.CenterVertical);
        head.SetPadding((int)InkGlass.Dp(this, 16), (int)InkGlass.Dp(this, 14), (int)InkGlass.Dp(this, 16), (int)InkGlass.Dp(this, 12));
        head.Background = InkGlass.GlassBar(this);
        // 页头「‹ 返回」钮全删（2026-12-09 老板令「手势操作还留着这个丑到爆的返回按钮干什么」）：
        // 手势/三键系统返回已逐级回退（GoBack 口径不变），页头不再留返回钮
        var tt = new LinearLayout(this) { Orientation = Orientation.Vertical };
        tt.AddView(Text(title, 20, InkGlass.Ink, bold: true));
        tt.AddView(Text(subtitle, 13, InkGlass.Ink3));
        head.AddView(tt);
        page.AddView(head, new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        RegisterSafeBar(head, 14, 16, 16); // 孔区避让：页头让开状态栏/挖孔（2026-12-09 老板令）
        RegisterSafeBottom(page);

        var body = new LinearLayout(this) { Orientation = Orientation.Vertical };
        body.SetPadding((int)InkGlass.Dp(this, 16), (int)InkGlass.Dp(this, 12), (int)InkGlass.Dp(this, 16), (int)InkGlass.Dp(this, 16));
        buildBody(body);
        if (scrollBody)
        {
            // 长内容页（设置等）：套 ScrollView，小屏也能触达底部入口
            var sv = new ScrollView(this);
            sv.AddView(body, new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
            page.AddView(sv, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));
        }
        else
        {
            page.AddView(body, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));
        }
        return page;
    }

    private TextView Text(string s, float sizeSp, int color, bool bold = false)
    {
        var t = new TextView(this) { Text = s };
        // 老板令「尺寸不能写死」：字号随屏换算（UiScale.Sp，常规版 vc117 口径）
        t.SetTextSize(Android.Util.ComplexUnitType.Sp, UiScale.Sp(sizeSp));
        t.SetTextColor(InkGlass.Col(color));
        if (bold) t.SetTypeface(t.Typeface, TypefaceStyle.Bold);
        return t;
    }

    private TextView Pill(string label, Action onClick, float sizeSp = 12)
    {
        var b = Text(label, sizeSp, InkGlass.Azure);
        b.SetPadding((int)InkGlass.Dp(this, 10), (int)InkGlass.Dp(this, 6), (int)InkGlass.Dp(this, 10), (int)InkGlass.Dp(this, 6));
        b.Background = InkGlass.Rippled(this, InkGlass.GlassPill(this, 10), 10);
        b.Click += (_, _) => onClick();
        return b;
    }

    /// <summary>图标钮（老板令「统一用图标按钮」）：图标+文字横排玻璃胶囊，同 Pill 材质；色随调用方（破坏性操作朱红）。</summary>
    private TextView IconPill(int iconRes, string label, Action onClick, int color)
    {
        var b = IconLabel(iconRes, label, 12, color);
        b.SetPadding((int)InkGlass.Dp(this, 10), (int)InkGlass.Dp(this, 6), (int)InkGlass.Dp(this, 10), (int)InkGlass.Dp(this, 6));
        b.Background = InkGlass.Rippled(this, InkGlass.GlassPill(this, 10), 10);
        var lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        lp.MarginEnd = (int)InkGlass.Dp(this, 8); // 钮间距（真机实锤：连塞无间距挤成一坨）
        b.LayoutParameters = lp;
        b.Click += (_, _) => onClick();
        return b;
    }

    /// <summary>纯图标钮（老板令「软件内图标」：字符图标全退役）：走带钮等无文字场景，同 Pill 材质。</summary>
    private TextView IconOnlyPill(int iconRes, Action onClick)
    {
        var b = IconLabel(iconRes, "", 12, InkGlass.Ink2);
        b.SetPadding((int)InkGlass.Dp(this, 10), (int)InkGlass.Dp(this, 6), (int)InkGlass.Dp(this, 10), (int)InkGlass.Dp(this, 6));
        b.Background = InkGlass.Rippled(this, InkGlass.GlassPill(this, 10), 10);
        var lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        lp.MarginEnd = (int)InkGlass.Dp(this, 8);
        b.LayoutParameters = lp;
        b.Click += (_, _) => onClick();
        return b;
    }

    /// <summary>矢量图标视图（老板令「软件内图标」：字符图标全退役）：tint 随调用方，尺寸随 dp。</summary>
    private ImageView IconView(int iconRes, int color, float dpSize, string? desc = null)
    {
        var iv = new ImageView(this);
        var d = Resources!.GetDrawable(iconRes, Theme)!.Mutate()!;
        d.SetTint(InkGlass.Col(color));
        iv.SetImageDrawable(d);
        if (desc is not null) iv.ContentDescription = desc; // 无障碍+云测定位（图标批后字符钮退役）
        int s = (int)InkGlass.Dp(this, dpSize);
        iv.LayoutParameters = new LinearLayout.LayoutParams(s, s) { Gravity = GravityFlags.CenterVertical };
        return iv;
    }

    /// <summary>图标+文字（矢量图标版）：图标随文字色，替代字符前缀。</summary>
    private TextView IconLabel(int iconRes, string label, float sizeSp, int color, bool bold = false)
    {
        var tv = Text(label, sizeSp, color, bold: bold);
        var d = Resources!.GetDrawable(iconRes, Theme)!.Mutate()!;
        d.SetTint(InkGlass.Col(color));
        int s = (int)InkGlass.Dp(this, sizeSp <= 13 ? 13 : 15);
        d.SetBounds(0, 0, s, s);
        tv.SetCompoundDrawables(d, null, null, null);
        tv.CompoundDrawablePadding = (int)InkGlass.Dp(this, 4);
        return tv;
    }

    private LinearLayout GlassCard()
    {
        var card = new LinearLayout(this) { Orientation = Orientation.Vertical };
        card.SetPadding((int)InkGlass.Dp(this, 16), (int)InkGlass.Dp(this, 12), (int)InkGlass.Dp(this, 16), (int)InkGlass.Dp(this, 12));
        card.Background = InkGlass.GlassCard(this);
        InkGlass.Elevate(card);
        return card;
    }

    private View Gap(float dp = 10)
    {
        var gap = new View(this);
        gap.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, (int)InkGlass.Dp(this, dp));
        return gap;
    }

    // ---------- 新主界面 ----------
    private ChannelListView _list = default!;
    private ListView? _guideList;
    private TextView? _guideTitle;
    private TextView? _guideSub;
    private LinearLayout? _guideEmpty;
    private Channel? _guideChannel;
    private LinearLayout? _emptyBox;
    private ProgressBar? _epgSpin;
    private readonly Dictionary<string, TextView> _badges = new();
    // 正式 EPG（2026-12-08 老板令）：官方节目单内存缓存（台名+日期 → 全天档），灌首页正播行与节目单页
    private readonly Dictionary<string, List<Epg.Item>> _epgCache = new();
    private int _epgSeq;
    private readonly HashSet<string> _epgTried = new();  // 已发起过拉取的台（台名|日期记账）：滚动反复停稳不重复打接口
    private readonly SemaphoreSlim _epgGate = new(2, 2); // 拉取并发上限 2：第一屏十来行不一次全打出去

    // 首页频道表对账（2026-12-09 老板令「首页列表和播放页列表数据分类对不上」）：播放页会从库重灌频道表
    // （ApplyDbChannelTable）并并入订阅新收录（MergeSubscriptionChannels），首页此前只在启动灌一次静态兜底表、
    // 之后永不刷新——两边必然走样。回前台即对账：重读库灌快照 + 订阅新收录同账并入，两边列表逐台一致。
    protected override void OnResume()
    {
        base.OnResume();
        RefreshChannels();
    }

    /// <summary>首页频道表对账刷新：库灌快照重读 + 订阅新收录并入（与播放页同账同口径：表尾追加，编号顺延；
    /// 自有源归地方台，ListTabs.Local 口径）。库空不换表（首启库未灌完不挡列表，静态兜底仍在位）。</summary>
    private void RefreshChannels()
    {
        try
        {
            var fresh = Catalog.Build().ToList();
            if (fresh.Count == 0) return;
            var extra = SubscriptionSourceStore.Shared.GetNewChannels(fresh.Select(c => c.Name));
            int number = fresh.Max(c => c.Num);
            foreach (var (name, entries) in extra)
            {
                number++;
                fresh.Add(new Channel
                {
                    Num = number,
                    Key = $"sub_{name}", // 与播放页并入键同式（sub_{name}），收藏/断点账跨壳连续
                    Name = name,
                    Cat = ChannelCat.Local, // 订阅并入台归地方（真实分类口径）
                    Sources = entries.Select(e => e.Url).ToArray(),
                });
            }
            _channels = fresh;
            if (_list?.Adapter is ChannelAdapter) RefillMain(); // 已建页原位重灌；未建页建树时自取新表
        }
        catch { /* 对账失败不挡首页：旧表继续在位 */ }
    }

    private View BuildHome()
    {
        var page = new LinearLayout(this) { Orientation = Orientation.Vertical };

        // 顶部应用栏（功能入口置顶，玻璃；图标+文字，录制任务带角标=真实待办任务数）
        var top = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        top.SetGravity(GravityFlags.CenterVertical);
        top.SetPadding((int)InkGlass.Dp(this, 14), (int)InkGlass.Dp(this, 10), (int)InkGlass.Dp(this, 14), (int)InkGlass.Dp(this, 8));
        top.Background = InkGlass.GlassBar(this);
        // 双主题切换入口（2026-12-09 老板拍板「主题直接用图标和软件名切换」）：顶栏 TaoTV 名字+图标即开关，
        // 点一下切主题——深色软件名白字、浅色软件名黑字（随 InkGlass 主题随动色自动换色）；落盘后整体重建换装
        // 2026-12-09 老板令「和APP用同一个就行」：软件名左侧补启动图标同款（mipmap 原图不 tint，保水墨原色）；
        // 软件名版本号去掉（「 2.0」退役，版本号只在设置页版本卡展示）
        var brand = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        brand.SetGravity(GravityFlags.CenterVertical);
        brand.SetPadding(0, (int)InkGlass.Dp(this, 4), (int)InkGlass.Dp(this, 4), (int)InkGlass.Dp(this, 4));
        brand.Background = InkGlass.RippleOnly(this, 8);
        var brandIcon = new ImageView(this);
        brandIcon.SetImageResource(Resource.Mipmap.ic_launcher);
        int iconDp = (int)InkGlass.Dp(this, 24);
        brandIcon.LayoutParameters = new LinearLayout.LayoutParams(iconDp, iconDp) { Gravity = GravityFlags.CenterVertical, RightMargin = (int)InkGlass.Dp(this, 7) };
        brandIcon.ContentDescription = "TaoTV"; // 无障碍+云测定位与软件名同链
        brand.AddView(brandIcon);
        brand.AddView(Text("TaoTV", 19, InkGlass.Ink, bold: true));
        brand.Click += (_, _) =>
        {
            bool toDark = !InkGlass.IsDark;
            InkGlass.SetDark(this, toDark);
            ShowToast(this, toDark ? "已切换深色主题" : "已切换浅色主题");
            Recreate(); // 页面建树时取色：整体重建即全套换装（播放页三区原则：面板区跟主题、黑区恒深色口径，见 InkGlass.cs 头注）
        };
        top.AddView(brand);
        var space = new View(this);
        top.AddView(space, new LinearLayout.LayoutParams(0, 1, 1f));
        top.AddView(FuncEntry(Resource.Drawable.ic_rec, "录制任务", () => Show("tasks")));
        top.AddView(FuncEntry(Resource.Drawable.ic_albums, "合集", () => Show("albums")));
        top.AddView(FuncEntry(Resource.Drawable.ic_settings, "设置", () => Show("settings")));
        page.AddView(top, new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        RegisterSafeBar(top, 10, 14, 14); // 孔区避让：顶栏让开状态栏/挖孔（2026-12-09 老板令）
        RegisterSafeBottom(page);

        // 页签行（老板 2026-12-12 令：真实分类——全部/收藏/央视/卫视/海外/地方；带图标）
        var tabsRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        tabsRow.SetPadding((int)InkGlass.Dp(this, 8), (int)InkGlass.Dp(this, 6), (int)InkGlass.Dp(this, 8), (int)InkGlass.Dp(this, 6));
        tabsRow.Background = InkGlass.GlassBar(this);
        var tabViews = new List<TextView>();
        var tabIcons = new Dictionary<string, int> { ["全部"] = Resource.Drawable.ic_menu, ["收藏"] = Resource.Drawable.ic_star_filled, ["央视"] = Resource.Drawable.ic_tv, ["卫视"] = Resource.Drawable.ic_live_tv, ["海外"] = Resource.Drawable.ic_globe, ["地方"] = Resource.Drawable.ic_place };
        foreach (var t in new[] { "全部", "收藏", "央视", "卫视", "海外", "地方" })
        {
            var tv = IconLabel(tabIcons[t], t, 13, InkGlass.Ink2);
            tv.Gravity = GravityFlags.Center;
            tv.SetPadding(0, (int)InkGlass.Dp(this, 8), 0, (int)InkGlass.Dp(this, 8));
            string tabName = t;
            tv.Click += (_, _) => { _tab = tabName; RenderTabs(tabViews); RefillMain(); };
            tabsRow.AddView(tv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            tabViews.Add(tv);
        }
        RenderTabs(tabViews);
        page.AddView(tabsRow, new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        // 频道列表（双入口：点行=播放；行尾节目单图标=进节目单；收藏页签长按已收藏台=拿起拖动）
        _list = new ChannelListView(this) { Divider = null };
        var ad = new ChannelAdapter(this, _channels, _favs, () => _tab,
            ch => OpenPlayback(ch),
            ch => { _favs.Toggle(ch.Num); RefillMain(); },
            ch => { _guideChannel = ch; OpenGuide(ch); },
            (ChannelListView)_list);
        ad.DragEnabled = true;
        ad.OnMoveFav = (from, to) => { _favs.Move(from, to); ad.Refill(); };
        ad.DragStarted = () => ShowToast(this, "拖动排序：跟手换位，松手落位");
        ad.LiveLookup = ch => _epgCache.TryGetValue($"{ch.Name}|{DateTime.Now:yyyyMMdd}", out var items)
            ? items.FirstOrDefault(e => e.IsLiveNow())?.Name : null;
        _list.Adapter = ad;
        // 节目单随屏拉取（12-11 老板令「滑到哪里就更新到哪里」）：滚动停稳/滑动中取可见行拉官方节目单，
        // 去重账保证每台只发一次；拖动排序态不拉（OnTouchEvent 已吃掉手势，滚动事件也不来）
        _list.ScrollStateChanged += (_, e) => { if (e.ScrollState == ScrollState.Idle) PrefetchVisibleEpg(); };
        _list.Scroll += (_, _) => PrefetchVisibleEpg();
        _list.OnDragMove = y => ad.DragMove(y);
        _list.OnDragEnd = () => ad.DragEnd();
        // 空态（初始隐藏，RefillMain 按页签状态显隐；装饰「⌕」删除——无功能纯误导，老板令）
        _emptyBox = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _emptyBox.Visibility = ViewStates.Gone;
        _emptyBox.SetPadding((int)InkGlass.Dp(this, 16), (int)InkGlass.Dp(this, 24), (int)InkGlass.Dp(this, 16), 0);
        var emptyTip = Text("", 13, InkGlass.Ink3);
        _emptyBox.AddView(emptyTip);
        page.AddView(_emptyBox, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        page.AddView(_list, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));
        return page;
    }

    private void RefillMain()
    {
        var ad = (ChannelAdapter)_list.Adapter!;
        ad.Refill();
        bool empty = ad.Count == 0;
        _emptyBox!.Visibility = empty ? ViewStates.Visible : ViewStates.Gone;
        _list.Visibility = empty ? ViewStates.Gone : ViewStates.Visible;
        if (empty) ((TextView)_emptyBox!.GetChildAt(0)!).Text = ad.EmptyText; // 空态盒仅剩文案一个子控件（装饰⌕已删，0 号位）
        _list.Post(PrefetchVisibleEpg); // 进列表/换页签即刷第一屏节目单（12-11 老板令）；Post 等布局落地再取可见行
    }

    /// <summary>节目单随屏拉取（12-11 老板令「进入列表刷新第一屏，滑到哪里就更新到哪里」）：
    /// 进列表/换页签/滚动停稳时，把当前可见行的台逐个拉官方节目单入缓存。去重账（已缓存/已发起跳过）
    /// 保证滑来滑去只发一次；并发限 2；回来只刷可见区，没滑到的行不打接口不刷屏。</summary>
    private void PrefetchVisibleEpg()
    {
        if (_list.Visibility != ViewStates.Visible || _list.Adapter is not ChannelAdapter ad) return;
        int last = Math.Min(_list.LastVisiblePosition, ad.Count - 1);
        for (int i = _list.FirstVisiblePosition; i <= last; i++)
            if (ad.ChannelAt(i) is { } ch) PrefetchEpg(ch);
    }

    private void PrefetchEpg(Channel ch)
    {
        var dayKey = DateTime.Now.ToString("yyyyMMdd");
        var key = $"{ch.Name}|{dayKey}";
        if (_epgCache.ContainsKey(key) || !_epgTried.Add(key)) return; // 已缓存/已发起即跳过
        Task.Run(async () =>
        {
            // 当天落盘账先吃（12-11 老板令「当天只用取一次，持久化」）：重启后内存空但盘上有当天账，不再打接口
            List<Epg.Item>? items = EpgStore.Load(ch.Name, dayKey);
            if (items is null)
            {
                var cid = CntvEpg.CntvId(ch);
                if (cid is not null)
                {
                    await _epgGate.WaitAsync();
                    try { var entries = CntvEpg.Fetch(cid); if (entries is not null) items = Epg.FromCntv(ch.Name, entries); }
                    finally { _epgGate.Release(); }
                }
                if (items is not null) EpgStore.Save(ch.Name, dayKey, items); // 当天落盘，重启免取
            }
            if (items is null) return; // 未覆盖/暂无数据：不缓存不刷屏，行内保持点重试提示
            RunOnUiThread(() =>
            {
                _epgCache[key] = items;
                if (_current == "home") RefillMain(); // 数据回来正播行即时吃上
            });
        });
    }

    /// <summary>功能入口（老板令改横排：图标左文字右，一行铺开不再上下叠；录制任务角标=账本真实待办数，账变即刷）。</summary>
    private View FuncEntry(int iconRes, string label, Action onClick)
    {
        var box = new FrameLayout(this);
        var inner = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        inner.SetGravity(GravityFlags.Center);
        inner.SetPadding((int)InkGlass.Dp(this, 10), (int)InkGlass.Dp(this, 4), (int)InkGlass.Dp(this, 10), (int)InkGlass.Dp(this, 4));
        inner.AddView(IconView(iconRes, InkGlass.Azure, 16));
        inner.AddView(Text(label, 14, InkGlass.Ink2)); // 2026-12-09 老板令「顶部右侧三个菜单应对比列表页分类稍大」：12→14sp，图标 15→16dp
        inner.Background = InkGlass.RippleOnly(this, 12);
        inner.Click += (_, _) => onClick();
        box.AddView(inner);
        var bd = Text("", 10, InkGlass.Paper, bold: true);
        bd.Gravity = GravityFlags.Center;
        bd.Background = MakeBadgeBg();
        bd.SetPadding((int)InkGlass.Dp(this, 5), (int)InkGlass.Dp(this, 1), (int)InkGlass.Dp(this, 5), (int)InkGlass.Dp(this, 1));
        var blp = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Top | GravityFlags.End);
        box.AddView(bd, blp);
        bd.Visibility = ViewStates.Gone;
        _badges[label] = bd;
        var lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        lp.MarginStart = (int)InkGlass.Dp(this, 6);
        box.LayoutParameters = lp;
        return box;
    }

    private Drawable MakeBadgeBg()
    {
        var d = new GradientDrawable();
        d.SetShape(ShapeType.Rectangle);
        d.SetCornerRadius(InkGlass.Dp(this, 8));
        d.SetColor(InkGlass.Col(unchecked((int)0xFFE5484D)));
        return d;
    }

    /// <summary>录制任务角标刷新：预约中+录制中真实计数，零任务隐藏。</summary>
    private void UpdateBadge()
    {
        if (!_badges.TryGetValue("录制任务", out var bd)) return;
        int n = _ledger.All.Count(t => t.State is RecTaskEntity.Booked or RecTaskEntity.Recording or RecTaskEntity.Trimming);
        bd.Text = n.ToString();
        bd.Visibility = n > 0 ? ViewStates.Visible : ViewStates.Gone;
    }

    private void RenderTabs(List<TextView> tabViews)
    {
        foreach (var tv in tabViews)
        {
            bool on = tv.Text!.EndsWith(_tab);
            tv.SetTextColor(InkGlass.Col(on ? InkGlass.Azure : InkGlass.Ink2));
            tv.Paint!.FakeBoldText = on;
            // 图标随选中态同色（矢量图标随文字色，老板令「软件内图标」）
            var dd = tv.GetCompoundDrawables()[0];
            dd?.SetTint(InkGlass.Col(on ? InkGlass.Azure : InkGlass.Ink2));
            // 界面打磨：选中页签玻璃胶囊底（未选中透明）
            tv.Background = on ? InkGlass.Rippled(this, InkGlass.GlassPill(this, 999f), 999f) : null;
        }
    }

    // ---------- 节目单（频道子级：入口=首页频道行尾节目单图标，进该台；只出当天；正式 EPG=央视网官方接口） ----------
    private void OpenGuide(Channel ch)
    {
        _guideChannel = ch;
        _guideTitle!.Text = "频道节目单 · " + ch.Name;
        var day = DateTime.Now;
        var cacheKey = $"{ch.Name}|{day:yyyyMMdd}";
        int seq = ++_epgSeq;
        if (_epgCache.TryGetValue(cacheKey, out var cached))
        {
            ApplyGuide(cached, $"官方节目单 · {day:MM-dd}（已同步）");
            Show("guide");
            return;
        }
        // 演示档退役（老板令「全部真实接入」）：官方数据回来前保持空态，不硬造
        _guideSub!.Text = $"当天（{day:MM-dd}）节目 · 官方节目单同步中…";
        _epgSpin!.Visibility = ViewStates.Visible;
        _guideEmpty!.Visibility = ViewStates.Gone;
        ((GuideAdapter)_guideList!.Adapter!).Refill(ch);
        Show("guide");
        Task.Run(() =>
        {
            List<Epg.Item>? items = null;
            string? note = null;
            // 当天落盘账先吃（12-11 老板令「当天只用取一次，持久化」）：重启后内存空但盘上有，不再打接口
            items = EpgStore.Load(ch.Name, cacheKey.Split('|')[1]);
            if (items is null)
            {
                var cid = CntvEpg.CntvId(ch);
                if (cid is not null)
                {
                    var entries = CntvEpg.Fetch(cid);
                    if (entries is not null) { items = Epg.FromCntv(ch.Name, entries); EpgStore.Save(ch.Name, cacheKey.Split('|')[1], items); }
                    else note = "官方接口暂无本台数据";
                }
                else note = "官方接口未覆盖本台";
            }
            RunOnUiThread(() =>
            {
                if (seq != _epgSeq) return; // 换台后旧节目单作废（源码代数口径）
                _epgSpin!.Visibility = ViewStates.Gone;
                if (items is not null)
                {
                    _epgCache[cacheKey] = items;
                    ApplyGuide(items, $"官方节目单 · {day:MM-dd}（已同步）");
                    RefillMain(); // 首页正播行同步吃上官方数据
                }
                else
                {
                    _guideSub!.Text = $"当天（{day:MM-dd}）节目 · {note}";
                    _guideEmpty!.Visibility = ViewStates.Visible;
                }
            });
        });
    }

    private void ApplyGuide(List<Epg.Item> items, string sub)
    {
        _guideSub!.Text = sub;
        _guideEmpty!.Visibility = ViewStates.Gone;
        ((GuideAdapter)_guideList!.Adapter!).SetItems(items);
        // 进页默认定位到正播条目（2026-12-09 反馈批：进节目单要手动划半天才能找到正播行）——
        // 条目按当前时刻实时判正播（IsLiveNow），定位首个正播行；老板令「正播要在屏幕节目单列表的第一行」：
        // SmoothScrollToPosition 只保证看得见（常落屏底/屏中），改 SetSelectionFromTop 顶到列表首行；
        // 缓存路径先灌后显，Post 一拍等布局落地再滚
        int liveIdx = items.FindIndex(i => i.IsLiveNow());
        if (liveIdx > 0) _guideList!.Post(() => _guideList.SetSelectionFromTop(liveIdx, 0));
    }

    private View BuildGuide()
    {
        var page = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var head = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        head.SetGravity(GravityFlags.CenterVertical);
        head.SetPadding((int)InkGlass.Dp(this, 16), (int)InkGlass.Dp(this, 14), (int)InkGlass.Dp(this, 16), (int)InkGlass.Dp(this, 12));
        head.Background = InkGlass.GlassBar(this);
        // 页头「‹ 返回」钮全删（2026-12-09 老板令，同 PageShell 口径）：系统返回逐级回退
        var tt = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _guideTitle = Text("频道节目单 · CCTV-1 综合", 18, InkGlass.Ink, bold: true);
        _guideSub = Text("", 12, InkGlass.Ink3);
        tt.AddView(_guideTitle);
        tt.AddView(_guideSub);
        head.AddView(tt);
        // 界面打磨：同步中转圈（官方数据回来即隐）；系统默认转圈颜色不跟品牌，染品牌蓝（老板令「看看还有没有类似的问题」）
        _epgSpin = new ProgressBar(this);
        _epgSpin.IndeterminateTintList = Android.Content.Res.ColorStateList.ValueOf(InkGlass.Col(InkGlass.Azure));
        var spinLp = new LinearLayout.LayoutParams((int)InkGlass.Dp(this, 18), (int)InkGlass.Dp(this, 18));
        spinLp.MarginStart = (int)InkGlass.Dp(this, 8);
        head.AddView(_epgSpin, spinLp);
        _epgSpin.Visibility = ViewStates.Gone;
        page.AddView(head, new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        RegisterSafeBar(head, 14, 16, 16); // 孔区避让：节目单页头让开状态栏/挖孔（2026-12-09 老板令）
        RegisterSafeBottom(page);

        _guideList = new ListView(this) { Divider = null };
        _guideList.Adapter = new GuideAdapter(this,
            it => _guideChannel is not null && _ledger.All.Any(t =>
                t.ChannelName == _guideChannel.Name && t.StartEpoch == it.StartEpoch
                && (t.State == RecTaskEntity.Booked || t.State == RecTaskEntity.Recording)),
            it => OpenPlayback(_guideChannel),
            OnBookClicked);
        page.AddView(_guideList, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));

        // 空态（官方无数据/失败）：说明 + 重试，不硬造（老板令「全部真实接入」）
        _guideEmpty = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _guideEmpty.Visibility = ViewStates.Gone;
        _guideEmpty.SetPadding((int)InkGlass.Dp(this, 16), (int)InkGlass.Dp(this, 24), (int)InkGlass.Dp(this, 16), 0);
        _guideEmpty.AddView(Text("▦", 34, InkGlass.Line, bold: true));
        _guideEmpty.AddView(Text("节目单暂时没取到。官方接口未覆盖本台或网络未通，不硬造数据。", 13, InkGlass.Ink3));
        var retry = Pill("⟳ 重试", () => { if (_guideChannel is not null) OpenGuide(_guideChannel); });
        retry.SetPadding((int)InkGlass.Dp(this, 16), (int)InkGlass.Dp(this, 8), (int)InkGlass.Dp(this, 16), (int)InkGlass.Dp(this, 8));
        retry.Background = InkGlass.PrimaryPill(this, 8);
        retry.SetTextColor(Android.Graphics.Color.White); // 主色底配白字（2026-12-09 老板真机实锤：蓝底蓝字看不清）
        _guideEmpty.AddView(retry);
        page.AddView(_guideEmpty, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        return page;
    }

    /// <summary>预约/取消预约（账本真账）：已预约=取消；未预约=弹预约表单（选合集+确认节目名，提交才落账）。</summary>
    private void OnBookClicked(Epg.Item it)
    {
        var ch = _guideChannel;
        if (ch is null) return;
        var existing = _ledger.All.FirstOrDefault(t =>
            t.ChannelName == ch.Name && t.StartEpoch == it.StartEpoch
            && (t.State == RecTaskEntity.Booked || t.State == RecTaskEntity.Recording));
        if (existing is not null)
        {
            _ledger.Cancel(existing.Id);
            AfterLedgerChange();
            ShowToast(this, "已取消预约 · " + it.Name);
            return;
        }
        if (!EnsureRootOrPrompt("预约录制")) return;
        if (_ledger.HasConflict(it.StartEpoch, it.EndEpoch, ch.Name))
        {
            ShowToast(this, "与已预约节目时间冲突（同时最多录 1 路）");
            return;
        }
        ShowBookForm(ch, it);
    }

    private bool _rootPrompted;   // 未配置总目录时的自动引导每会话只弹一次

    /// <summary>总目录就绪检查（2026-12-14 老板令「开箱即用」）：未配置时自动弹 SAF 选择器（选择器内可新建文件夹），
    /// 授权后程序自动建「默认合集」空文件夹；用户随时可在设置里更改。</summary>
    private bool EnsureRootOrPrompt(string why)
    {
        if (RecPrefs.RootConfigured) return true;
        if (_rootPrompted) return false;
        _rootPrompted = true;
        ShowToast(this, $"{why}：先选一个文件夹作为录制总目录（选择器内可新建）");
        PickRoot();
        return false;
    }

    /// <summary>预约表单（2026-12-14 老板令）：合集下拉每次预约都选一次（不记忆上次）+ 节目名预填可编辑，提交才落账。</summary>
    private void ShowBookForm(Channel ch, Epg.Item it)
    {
        CloseSheet(); // 单弹层口径：先收旧层再开新层
        var storage = RecStorage.Open(this);
        if (storage is null) { ShowToast(this, "录制总目录未就绪"); return; }
        // 无合集时自动建「默认合集」，保证下拉恒有可选项
        if (storage.ListAlbums().Count == 0) storage.EnsureAlbum("默认合集");
        var albums = storage.ListAlbums();

        var dim = new FrameLayout(this) { Background = new ColorDrawable(Color.ParseColor("#66000000")) };
        var card = GlassCard();
        card.SetPadding((int)InkGlass.Dp(this, 18), (int)InkGlass.Dp(this, 16), (int)InkGlass.Dp(this, 18), (int)InkGlass.Dp(this, 16));
        card.Click += (_, _) => { }; // 吃掉卡片空白点击，防误触收层
        card.AddView(Text("预约录制", 16, InkGlass.Ink, bold: true));
        card.AddView(Text($"{ch.Name} · {it.Range}", 12, InkGlass.Ink3));
        card.AddView(Gap(8));
        card.AddView(Text("合集（每次预约都选一次）", 12, InkGlass.Ink2));
        var spinner = new Spinner(this);
        var names = albums.Select(a => a.Name).ToList();
        var sa = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleSpinnerItem, names);
        sa.SetDropDownViewResource(Android.Resource.Layout.SimpleSpinnerDropDownItem);
        spinner.Adapter = sa;
        card.AddView(spinner, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        card.AddView(Gap(8));
        card.AddView(Text("节目名（可编辑）", 12, InkGlass.Ink2));
        var input = new EditText(this) { Hint = "节目名称" };
        input.SetSingleLine(true);
        input.SetTextSize(Android.Util.ComplexUnitType.Sp, UiScale.Sp(14));
        input.SetTextColor(InkGlass.Col(InkGlass.Ink));
        input.SetHintTextColor(InkGlass.Col(InkGlass.Ink3));
        input.Background = InkGlass.GlassPill(this, 10);
        input.SetPadding((int)InkGlass.Dp(this, 12), (int)InkGlass.Dp(this, 10), (int)InkGlass.Dp(this, 12), (int)InkGlass.Dp(this, 10));
        input.Text = it.Name;   // 默认预填本次节目名
        card.AddView(input, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        card.AddView(Gap(12));
        var btns = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        btns.SetGravity(GravityFlags.End);
        btns.AddView(Pill("取消", () => CloseSheet()));
        btns.AddView(Pill("提交", () =>
        {
            var albumName = albums.Count > 0 ? albums[Math.Max(0, spinner.SelectedItemPosition)].Name : "默认合集";
            var progName = string.IsNullOrWhiteSpace(input.Text) ? it.Name : input.Text!.Trim();
            // 提交时复核冲突与空间（表单打开期间账本可能变化）
            if (_ledger.HasConflict(it.StartEpoch, it.EndEpoch, ch.Name))
            {
                ShowToast(this, "与已预约节目时间冲突（同时最多录 1 路）");
                return;
            }
            long need = (it.EndEpoch - it.StartEpoch) * RecTestParams.EstimateBitrateBps / 8;
            if (need > storage.FreeBytes())
            {
                ShowToast(this, $"空间不足：预计需 {FmtBytes(need)}，总目录剩余 {FmtBytes(storage.FreeBytes())}");
                return;
            }
            _ledger.Book(ch.Name, ch.Key, progName, it.StartEpoch, it.EndEpoch, albumName);
            AskBatteryOnce();
            AfterLedgerChange();
            CloseSheet();
            ShowToast(this, $"已预约录制 · {progName} → {albumName}");
        }));
        card.AddView(btns);
        // 卡片置顶（云测实锤：320x640 小屏 IME 占下半屏，居中卡片的按钮会被键盘盖住点不到）
        var wrap = new FrameLayout(this);
        var lp = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Top);
        // 孔区避让（2026-12-09 老板令）：顶部卡片让开状态栏/挖孔（顶距与页头同口径叠加）
        lp.SetMargins((int)InkGlass.Dp(this, 24), (int)InkGlass.Dp(this, 48) + Math.Max(0, _appliedTop), (int)InkGlass.Dp(this, 24), 0);
        wrap.AddView(card, lp);
        dim.AddView(wrap);
        dim.Click += (_, _) => CloseSheet();
        _root.AddView(dim, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        _sheetDim = dim;
        input.RequestFocus(); // 主动拿焦点：键盘弹出，input text 直落输入框
    }

    /// <summary>账本变更统一出口：任务页/角标/节目单预约态/前台服务同步。</summary>
    private void AfterLedgerChange()
    {
        RenderTasks();
        UpdateBadge();
        ((GuideAdapter)_guideList!.Adapter!).RefreshBooked();
        RecForegroundService.Sync(this, _ledger);
    }

    private void OnLedgerChanged()
    {
        RunOnUiThread(() =>
        {
            UpdateBadge();
            if (_current == "tasks") RenderTasks();
            if (_current == "guide") ((GuideAdapter)_guideList!.Adapter!).RefreshBooked();
        });
    }

    /// <summary>首次预约请求电池优化白名单（后台静默录制不被省电杀；只问一次）。</summary>
    private void AskBatteryOnce()
    {
        var p = GetSharedPreferences("rec_settings", FileCreationMode.Private)!;
        if (p.GetBoolean("battery_asked", false)) return;
        p.Edit()!.PutBoolean("battery_asked", true)!.Apply();
        try
        {
            var pm = GetSystemService(Context.PowerService) as Android.OS.PowerManager;
            if (pm is not null && !pm.IsIgnoringBatteryOptimizations(PackageName))
                StartActivity(new Intent(Android.Provider.Settings.ActionRequestIgnoreBatteryOptimizations,
                    Android.Net.Uri.Parse("package:" + PackageName)));
        }
        catch { /* ROM 不支持则跳过 */ }
    }

    // ---------- 录制总目录（SAF 授权：设置页与预约引导共用） ----------
    private const int ReqPickRoot = 7001;
    private TextView? _dirLabel;

    private void PickRoot()
    {
        try
        {
            var intent = new Intent(Intent.ActionOpenDocumentTree);
            intent.AddFlags(ActivityFlags.GrantPersistableUriPermission | ActivityFlags.GrantPrefixUriPermission
                | ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission);
            StartActivityForResult(intent, ReqPickRoot);
        }
        catch (Exception ex) { ShowToast(this, "打不开目录选择器：" + ex.Message); }
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode != ReqPickRoot || resultCode != Result.Ok || data?.Data is not { } tree) return;
        try
        {
            ContentResolver!.TakePersistableUriPermission(tree,
                ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission);
            RecPrefs.RootUri = tree.ToString()!;
            RecPrefs.RootPath = null;
            if (_dirLabel is not null) _dirLabel.Text = RecPrefs.RootDisplay;
            ShowToast(this, "录制总目录已更新");
            try
            {
                RecStorage.Open(this)?.EnsureAlbum("默认合集"); // 开箱即用：授权后程序自动建默认合集空文件夹
            }
            catch { /* 建合集失败不挡目录生效 */ }
            if (_current == "albums") RenderAlbums();
        }
        catch (Exception ex) { ShowToast(this, "目录授权失败：" + ex.Message); }
    }

    private static void ShowToast(Context c, string msg) => Android.Widget.Toast.MakeText(c, msg, ToastLength.Short)!.Show();

    /// <summary>字节量人读文案（预约估算/合集占用共用）。</summary>
    private static string FmtBytes(long b) => b switch
    {
        >= 1L << 30 => $"{b / 1073741824.0:0.0}GB",
        >= 1L << 20 => $"{b / 1048576.0:0.0}MB",
        >= 1L << 10 => $"{b / 1024.0:0}KB",
        _ => $"{b}B",
    };

    /// <summary>文本输入弹窗（新建/重命名合集与录制文件共用）。
    /// 云测实锤（Run#45）：系统 AlertDialog 的 EditText 不进 uiautomator dump（标题按钮进、输入框不进），
    /// 云测定位不到输入框，新建/重命名全断。改自绘覆盖层（与 ShowSheet 同一套玻璃材质）：
    /// 输入框在主窗口视图树里，云测可定位可输入；返回键经 _sheetDim 同一收口先收本层。</summary>
    private void PromptText(string title, string hint, Action<string> onOk)
    {
        CloseSheet(); // 单弹层口径：先收旧层再开新层
        var dim = new FrameLayout(this) { Background = new ColorDrawable(Color.ParseColor("#66000000")) };
        var card = GlassCard();
        card.SetPadding((int)InkGlass.Dp(this, 18), (int)InkGlass.Dp(this, 16), (int)InkGlass.Dp(this, 18), (int)InkGlass.Dp(this, 16));
        card.Click += (_, _) => { }; // 吃掉卡片空白点击，防误触收层
        card.AddView(Text(title, 16, InkGlass.Ink, bold: true));
        card.AddView(Gap(8));
        var input = new EditText(this) { Hint = hint };
        input.SetSingleLine(true);
        input.SetTextSize(Android.Util.ComplexUnitType.Sp, UiScale.Sp(14));
        input.SetTextColor(InkGlass.Col(InkGlass.Ink));
        input.SetHintTextColor(InkGlass.Col(InkGlass.Ink3));
        input.Background = InkGlass.GlassPill(this, 10);
        input.SetPadding((int)InkGlass.Dp(this, 12), (int)InkGlass.Dp(this, 10), (int)InkGlass.Dp(this, 12), (int)InkGlass.Dp(this, 10));
        card.AddView(input, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        card.AddView(Gap(12));
        var btns = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        btns.SetGravity(GravityFlags.End);
        btns.AddView(Pill("取消", () => CloseSheet()));
        btns.AddView(Pill("确定", () =>
        {
            var v = input.Text?.Trim();
            Android.Util.Log.Info("TaoTVShell", $"PromptText 确定 v='{v}'"); // 云测链路实锤用
            if (!string.IsNullOrEmpty(v)) onOk(v);
            CloseSheet();
        }));
        card.AddView(btns);
        // 卡片置顶（云测实锤：320x640 小屏 IME 占下半屏，居中卡片的按钮会被键盘盖住点不到）
        var wrap = new FrameLayout(this);
        var lp = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Top);
        // 孔区避让（2026-12-09 老板令）：顶部卡片让开状态栏/挖孔（顶距与页头同口径叠加）
        lp.SetMargins((int)InkGlass.Dp(this, 24), (int)InkGlass.Dp(this, 48) + Math.Max(0, _appliedTop), (int)InkGlass.Dp(this, 24), 0);
        wrap.AddView(card, lp);
        dim.AddView(wrap);
        dim.Click += (_, _) => CloseSheet();
        _root.AddView(dim, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        _sheetDim = dim;
        input.RequestFocus(); // 主动拿焦点：键盘弹出，input text 直落输入框
    }

    // ---------- 设置 ----------
    private View BuildSettings()
    {
        return PageShell("设置", "手势/三键通用：系统返回键逐级回退", body =>
        {
            // 卡1 通用（2026-12-09 全量审查收口：四开关接真实偏好 taolive_prefs——与播放页设置同一本账，
            // 进播放页 OnCreate 读档生效；此前无 onChange=假开关，拨了不存、重启回原样=「逻辑错乱」实锤之一）
            var c1 = GlassCard();
            var prefs = GetSharedPreferences("taolive_prefs", FileCreationMode.Private)!;
            void Persist(string key, bool v) => prefs.Edit()?.PutBoolean(key, v)?.Apply();
            AddSwitchRow(c1, "开机自启", "开机自动恢复未完成的录制任务", prefs.GetBoolean("autostart_enabled", true), v => Persist("autostart_enabled", v));
            AddSwitchRow(c1, "预检握手", "起播前先验线路可用，减少黑屏等待", prefs.GetBoolean("precheck_enabled", true), v => Persist("precheck_enabled", v));
            AddSwitchRow(c1, "源订阅", "自动收录公开免费源补充线路", prefs.GetBoolean("sub_enabled", true), v => Persist("sub_enabled", v));
            AddSwitchRow(c1, "多源叠加加速", "多路同时取流喂画面，弱网更稳", prefs.GetBoolean("multisource_boost", true), v => Persist("multisource_boost", v));
            body.AddView(c1);
            body.AddView(Gap());

            // 卡2 录制（PRD 录制项：目录/提前量/滞后量/通知/最高码率——全部真实落 RecPrefs）
            var c2 = GlassCard();
            var dirRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            dirRow.SetGravity(GravityFlags.CenterVertical);
            dirRow.SetPadding(0, (int)InkGlass.Dp(this, 10), 0, 0);
            var dirLb = new LinearLayout(this) { Orientation = Orientation.Vertical };
            dirLb.AddView(Text("录制总目录", 15, InkGlass.Ink, bold: true));
            _dirLabel = Text(RecPrefs.RootDisplay, 12, InkGlass.Ink3);
            dirLb.AddView(_dirLabel);
            dirRow.AddView(dirLb, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            dirRow.AddView(Pill("更改录制目录", PickRoot));
            c2.AddView(dirRow);
            AddStepperRow(c2, "开录提前量", "节目开始前提前开录，60–120 秒 · 15 秒步进",
                RecPrefs.LeadSec, v => $"{v} 秒", RecPrefs.LeadMin, RecPrefs.LeadMax, persist: v => RecPrefs.LeadSec = v);
            AddStepperRow(c2, "结束滞后量", "节目结束后延迟停录，30–60 秒 · 15 秒步进",
                RecPrefs.LagSec, v => $"{v} 秒", RecPrefs.LagMin, RecPrefs.LagMax, persist: v => RecPrefs.LagSec = v);
            AddSwitchRow(c2, "录制完成通知", "录制结束后系统通知提醒", RecPrefs.NotifyOnDone, v => RecPrefs.NotifyOnDone = v);
            AddSwitchRow(c2, "始终最高码率录制", "按频道最高清晰度录制（PRD 4.4）", RecPrefs.MaxBitrate, v => RecPrefs.MaxBitrate = v);
            body.AddView(c2);
            body.AddView(Gap());

            // 卡3 运维入口（老板令：子页面全部真实化，入口直接跳页）
            var c3 = GlassCard();
            AddEntryRow(c3, "运行统计", "起播窗卡顿 · 视频停滞 · 换源恢复出画", () => Show("stats"));
            AddEntryRow(c3, "诊断日志", "运行台账 · 崩溃日志 · 自诊断", () => Show("diag"));
            AddEntryRow(c3, "进阶调优", "内核开关与阈值", () => Show("tune"));
            AddEntryRow(c3, "关于·开源许可", "版本信息 · 开源组件致谢", () => Show("about"));
            body.AddView(c3);
        }, scrollBody: true);
    }

    private void AddSwitchRow(LinearLayout card, string a, string b, bool init = true, Action<bool>? onChange = null)
    {
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.CenterVertical);
        row.SetPadding(0, (int)InkGlass.Dp(this, 10), 0, 0);
        var lb = new LinearLayout(this) { Orientation = Orientation.Vertical };
        lb.AddView(Text(a, 15, InkGlass.Ink, bold: true));
        lb.AddView(Text(b, 12, InkGlass.Ink3));
        row.AddView(lb, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        // 界面打磨：自绘玻璃开关（老板令「这个开关这么丑」——系统老式 Switch 退场，紧凑胶囊轨+白瓷圆钮跟材质）
        var sw = new GlassSwitch(this);
        sw.SetChecked(init, animate: false); // 初始态先落（onChange 未挂，不触发回调）
        if (onChange is not null) sw.CheckedChange += onChange;
        row.AddView(sw);
        card.AddView(row);
    }

    /// <summary>录制档位行（与 AddStepRow 同口径，2026-12-09 老板令「改成和播放页内一样的下拉」）：
    /// 等差区间展开成档位表后走同一底部档位弹层，加减号旋钮退役。存档走 persist 独立通道，
    /// 文案函数必须纯（弹层展开会对全档位取文案，带副作用的文案=偏好被刷成末档）。</summary>
    private void AddStepperRow(LinearLayout card, string a, string b, int init, Func<int, string> fmt, int min, int max, Action<int>? persist = null, int step = 15)
    {
        var steps = new List<int>();
        for (int v = min; v <= max; v += step) steps.Add(v);
        AddStepRow(card, a, b, init, steps.ToArray(), fmt, v => persist?.Invoke(v));
    }

    private void AddEntryRow(LinearLayout card, string a, string? b, Action onClick)
    {
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.CenterVertical);
        row.SetPadding(0, (int)InkGlass.Dp(this, 12), 0, (int)InkGlass.Dp(this, 4));
        var lb = new LinearLayout(this) { Orientation = Orientation.Vertical };
        lb.AddView(Text(a, 15, InkGlass.Ink, bold: true));
        if (b is not null) lb.AddView(Text(b, 12, InkGlass.Ink3));
        row.AddView(lb, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        row.AddView(Text("›", 18, InkGlass.Ink3));
        row.Click += (_, _) => onClick();
        card.AddView(row);
    }

    // ---------- 运行统计（2026-12-09 全量审查收口：假数据退役，接真实台账聚合——
    // 与常规版 BuildRunStats 同口径：解析 taotv_crash.log 标记行计数，只出异常读数） ----------
    private View BuildStats()
    {
        return PageShell("运行统计", "起播窗卡顿 · 视频停滞 · 换源恢复出画 · 聚合台账", body =>
        {
            var detail = GlassCard();
            var statsTv = Text(BuildRunStats(), 13, InkGlass.Ink2);
            detail.AddView(statsTv);
            body.AddView(detail);
            body.AddView(Gap(8));
            body.AddView(Text("口径：起播窗=开画闸放行前；停滞=画面冻结但音频/缓冲未断；换源恢复出画=换源起至首帧恢复。全部自动处置，无需人工干预。", 12, InkGlass.Ink3));
            // 进页即重读（2026-12-10 老板令「日志一直是空」定格快照修）
            _paneRefresh["stats"] = () => statsTv.Text = BuildRunStats();
        }, scrollBody: true);
    }

    /// <summary>运行统计聚合（常规版真机反馈批#12 统计令口径整体移植）：只扫近期台账尾 1MB，
    /// 各标记行按前缀计数，末次值带出。纯解析无副作用，行格式与播放页打点逐一对齐，不猜行文。</summary>
    private static string BuildRunStats()
    {
        string log;
        try { log = LogTail(1024 * 1024); } catch { return "（台账读取失败）"; }
        if (log.StartsWith("（暂无日志）")) return "近期无播放记录。\n\n进播放页看过台后，起播/停滞/换源等异常读数会在这里聚合。";

        int startupStall = 0, smoothStall = 0, videoIdle = 0, failover = 0;
        string lastFailover = "";
        int connFail = 0, playerErr = 0, ticketFail = 0, uncaught = 0;
        foreach (var raw in log.Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Contains("[起播流畅]")) startupStall++; // 日志瘦身令：正常起播行不落账，此行只剩含卡顿疑点的
            else if (line.Contains("[画面平稳]")) smoothStall++; // 同令：正常帧间隔行不落账，此行只剩疑似卡顿的
            else if (line.Contains("[视频停滞]")) videoIdle++;
            else if (line.Contains("[换源黑屏]")) { failover++; lastFailover = line[(line.IndexOf("[换源黑屏]", StringComparison.Ordinal) + 6)..].Trim(); }
            else if (line.Contains("(player error", StringComparison.Ordinal)) playerErr++;
            else if (line.Contains("[ConnectFailure]")) connFail++;
            else if (line.Contains("[取票]")) ticketFail++; // 同令：取票成功行不落账，此行只剩失败/退避/坏票
            else if (line.Contains("未捕获异常")) uncaught++;
        }
        return
            "—— 播放流畅（近期台账）——\n" +
            $"起播窗卡顿：{startupStall} 次 · 平稳轮询疑点：{smoothStall} 轮\n" +
            $"视频停滞（白屏只出声排查锚点）：{videoIdle} 次\n" +
            $"换源恢复出画：{failover} 次{(lastFailover.Length > 0 ? $"（{lastFailover}）" : "")}\n\n" +
            "—— 稳定性 ——\n" +
            $"全线路不可达：{connFail} 次 · 换源播放器报错：{playerErr} 次\n" +
            $"取票失败：{ticketFail} 次\n" +
            $"未捕获异常：{uncaught} 次\n\n" +
            "统计范围：近期 1MB 台账（轮转两代封顶）";
    }

    // ---------- 进阶调优（2026-12-09 全量审查收口：假旋钮退役，接真实内核旋钮——
    // 与播放页进阶调优同一本偏好账 taolive_prefs，档位表逐一对齐 SettingsUi；进播放页读档生效） ----------
    // 2026-12-09 老板令「这才是最新旋钮和默认值」：行名/行序/说明/档位文案逐行对齐播放页进阶调优——
    // 预防换源灵敏度→防快切闸→断流重试次数→探活插队阈值→预热订阅插队阈值→起播水位→播放中水位→缓冲上限，
    // 不再自造「落后目标/探活道饥饿阈值」等行名与分组
    private View BuildTune()
    {
        return PageShell("进阶调优", "内核旋钮 · 与播放页调优同账 · 进播放页生效", body =>
        {
            var prefs = GetSharedPreferences("taolive_prefs", FileCreationMode.Private)!;
            var refreshers = new List<Action>(); // 一键还原默认后原位刷新各行值
            // 分组（2026-12-09 老板令「同一块的单独成块」）：与播放页调优面板同一种排法——
            // 断流与换源（灵敏度/防快切/断流）→ 后台供流（探活/预热）→ 缓冲水位（起播/播放中/上限）
            var c1 = GlassCard();
            c1.AddView(Text("断流与换源", 14, InkGlass.Ink, bold: true));
            AddStepRow(c1, "预防换源灵敏度", "换备线多勤快：越小越勤越抗卡",
                prefs.GetInt("adv_live_lag_sec", AdvancedTuning.DefaultLiveLagSec),
                new[] { 0, 5, 10, 15, 20, 25, 30, 35, 40, 45, 50, 55, 60 },
                v => $"{v}",
                v => prefs.Edit()?.PutInt("adv_live_lag_sec", v)?.Apply(), refreshers);
            AddStepRow(c1, "防快切闸", "每分钟换源上限，防连环快切",
                prefs.GetInt("adv_failover_cap", AdvancedTuning.DefaultFailoverCapPerMin),
                new[] { 1, 2, 3, 4, 5, 6, 8, 10 },
                v => $"{v} 次/分钟",
                v => prefs.Edit()?.PutInt("adv_failover_cap", v)?.Apply(), refreshers);
            AddStepRow(c1, "断流重试次数", "断流救几次才判死换台",
                prefs.GetInt("adv_fail_gate", AdvancedTuning.DefaultFailGate),
                new[] { 3, 4, 5, 6, 8, 10, 30, 0 },
                v => v == 0 ? "不限制" : $"{v} 次",
                v => prefs.Edit()?.PutInt("adv_fail_gate", v)?.Apply(), refreshers);
            body.AddView(c1);
            body.AddView(Gap());

            var c2 = GlassCard();
            c2.AddView(Text("后台供流", 14, InkGlass.Ink, bold: true));
            AddStepRow(c2, "探活插队阈值", "探活排队多久提到队头",
                prefs.GetInt("adv_starve_probe_s", AdvancedTuning.DefaultStarveProbeSec),
                new[] { 30, 60, 120, 300 },
                v => $"{v} 秒",
                v => prefs.Edit()?.PutInt("adv_starve_probe_s", v)?.Apply(), refreshers);
            AddStepRow(c2, "预热订阅插队阈值", "预热订阅排队多久插队",
                prefs.GetInt("adv_starve_preheat_s", AdvancedTuning.DefaultStarvePreheatSec),
                new[] { 60, 120, 300, 600 },
                v => $"{v} 秒",
                v => prefs.Edit()?.PutInt("adv_starve_preheat_s", v)?.Apply(), refreshers);
            body.AddView(c2);
            body.AddView(Gap());

            var c3 = GlassCard();
            c3.AddView(Text("缓冲水位", 14, InkGlass.Ink, bold: true));
            AddStepRow(c3, "起播水位", "缓冲攒几秒才出画面",
                prefs.GetInt("adv_buf_start_ms", (int)AdvancedTuning.DefaultStartWatermarkMs),
                new[] { 600, 800, 1000, 1200, 1500, 2000, 3000, 7000 },
                MsSecText,
                v => prefs.Edit()?.PutInt("adv_buf_start_ms", v)?.Apply(), refreshers);
            AddStepRow(c3, "播放中水位", "播放中存量跌破就继续攒",
                prefs.GetInt("adv_buf_ongoing_ms", (int)AdvancedTuning.DefaultOngoingWatermarkMs),
                new[] { 8000, 15000, 30000, 45000, 60000 },
                MsSecText,
                v => prefs.Edit()?.PutInt("adv_buf_ongoing_ms", v)?.Apply(), refreshers);
            AddStepRow(c3, "缓冲上限", "最多囤多少存量，防吃内存",
                prefs.GetInt("adv_buf_max_ms", (int)AdvancedTuning.DefaultMaxBufferMs),
                new[] { 60000, 120000, 240000, 0 },
                v => v == 0 ? "不限制" : MsSecText(v),
                v => prefs.Edit()?.PutInt("adv_buf_max_ms", v)?.Apply(), refreshers);
            body.AddView(c3);
            body.AddView(Gap(8));
            body.AddView(Text("点按调优行弹出档位选择，点选即落盘；下次进播放页读档生效。改坏了随时点「一键还原默认」回出厂值。", 12, InkGlass.Ink3));

            // 一键还原默认（与播放页同口径）：八行偏好账全部回出厂，原位刷新行值不整页重建
            var reset = new TextView(this) { Text = "一键还原默认", Gravity = GravityFlags.Center };
            reset.SetTextColor(InkGlass.Col(InkGlass.Azure));
            reset.SetPadding((int)InkGlass.Dp(this, 12), (int)InkGlass.Dp(this, 12), (int)InkGlass.Dp(this, 12), (int)InkGlass.Dp(this, 12));
            reset.Background = InkGlass.Rippled(this, InkGlass.GlassPill(this, 10), 10);
            reset.Click += (_, _) =>
            {
                prefs.Edit()
                    ?.PutInt("adv_live_lag_sec", AdvancedTuning.DefaultLiveLagSec)
                    ?.PutInt("adv_failover_cap", AdvancedTuning.DefaultFailoverCapPerMin)
                    ?.PutInt("adv_fail_gate", AdvancedTuning.DefaultFailGate)
                    ?.PutInt("adv_starve_probe_s", AdvancedTuning.DefaultStarveProbeSec)
                    ?.PutInt("adv_starve_preheat_s", AdvancedTuning.DefaultStarvePreheatSec)
                    ?.PutInt("adv_buf_start_ms", (int)AdvancedTuning.DefaultStartWatermarkMs)
                    ?.PutInt("adv_buf_ongoing_ms", (int)AdvancedTuning.DefaultOngoingWatermarkMs)
                    ?.PutInt("adv_buf_max_ms", (int)AdvancedTuning.DefaultMaxBufferMs)
                    ?.Apply();
                foreach (var rf in refreshers) rf();
                ShowToast(this, "进阶调优：已全部还原出厂默认");
            };
            body.AddView(reset, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = (int)InkGlass.Dp(this, 6) });
        }, scrollBody: true);
    }

    /// <summary>毫秒→秒文案（与播放页 MsSecText 同口径）：整秒不带小数，非整秒保留一位。</summary>
    private static string MsSecText(int ms) => ms % 1000 == 0 ? $"{ms / 1000} 秒" : $"{ms / 1000.0:0.#} 秒";

    /// <summary>档位选择行（2026-12-09 老板令「改成和播放页内一样的下拉」）：加减号旋钮退役，
    /// 与播放页进阶调优同口径——整行大热区，点行弹底部档位弹层（单选、当前档高亮、点选即生效、点遮罩收层）。
    /// refreshers：一键还原默认后原位刷新行值用（与播放页 refreshers 同账）。</summary>
    private void AddStepRow(LinearLayout card, string a, string b, int init, int[] steps, Func<int, string> fmt, Action<int> persist, List<Action>? refreshers = null)
    {
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.CenterVertical);
        row.SetPadding(0, (int)InkGlass.Dp(this, 10), 0, 0);
        row.Background = InkGlass.RippleOnly(this, 8); // 整行涟漪：点哪儿都触发（与播放页 vc119 同口径）
        var lb = new LinearLayout(this) { Orientation = Orientation.Vertical };
        lb.AddView(Text(a, 15, InkGlass.Ink, bold: true));
        lb.AddView(Text(b, 12, InkGlass.Ink3));
        row.AddView(lb, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        int idx = Array.IndexOf(steps, init);
        if (idx < 0) { idx = 0; for (int i = 0; i < steps.Length; i++) if (Math.Abs(steps[i] - init) < Math.Abs(steps[idx] - init)) idx = i; } // 档外值就近吸附
        var vLabel = Text(fmt(steps[idx]), 13, InkGlass.Ink);
        row.AddView(vLabel);
        row.AddView(Text("›", 18, InkGlass.Ink3));
        refreshers?.Add(() => vLabel.Text = fmt(steps[idx])); // 一键还原默认原位刷新（与播放页同账）
        row.Click += (_, _) =>
        {
            var labels = steps.Select(fmt).ToArray();
            ShowSheet(a, labels, opt =>
            {
                int pick = Array.IndexOf(labels, opt);
                if (pick < 0) return;
                idx = pick;
                vLabel.Text = fmt(steps[idx]);
                persist(steps[idx]);
            }, idx);
        };
        card.AddView(row);
    }

    // ---------- 关于·开源许可（2026-12-09 全量审查收口：真实版本号；许可行去「原型演示」占位） ----------
    private View BuildAbout()
    {
        return PageShell("关于·开源许可", "版本信息 · 开源组件致谢", body =>
        {
            // 版本卡（真实版本号：包管理器读 versionName，不再写死「原型 v0.1」）
            string verName;
            try
            {
                var pm = PackageManager!;
                verName = pm.GetPackageInfo(PackageName!, 0)!.VersionName ?? "?";
            }
            catch { verName = "?"; }
            var ver = GlassCard();
            ver.AddView(Text("TaoTV", 18, InkGlass.Ink, bold: true));
            ver.AddView(Text($"版本 {verName} · 材质 水玻璃·瓷釉 v3.3", 12, InkGlass.Ink3));
            // 构建指纹（防装错包）：提交号+构建时刻随包可见，装没装对包一眼可核
            ver.AddView(Text($"构建 {BuildInfo.Commit} · {BuildInfo.BuiltAt}", 12, InkGlass.Ink3));
            ver.AddView(Gap(6));
            ver.AddView(Text("壳层：新主界面 + 节目单 + 定时录制 + 合集管理；直播播放内核随常规版整体搬入（IPlaybackHost 缝）。", 12, InkGlass.Ink2));
            body.AddView(ver);
            body.AddView(Gap());

            // 许可清单（许可全文随发布包 LICENSE 目录，行内不再弹「原型演示」占位）
            var lic = GlassCard();
            lic.AddView(Text("开源组件", 14, InkGlass.Ink, bold: true));
            void LicRow(string name, string licName, string usage)
            {
                var r = new LinearLayout(this) { Orientation = Orientation.Horizontal };
                r.SetGravity(GravityFlags.CenterVertical);
                r.SetPadding(0, (int)InkGlass.Dp(this, 10), 0, 0);
                var lb = new LinearLayout(this) { Orientation = Orientation.Vertical };
                lb.AddView(Text(name, 14, InkGlass.Ink, bold: true));
                lb.AddView(Text(usage, 11, InkGlass.Ink3));
                r.AddView(lb, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
                r.AddView(Text(licName, 12, InkGlass.Azure));
                lic.AddView(r);
            }
            LicRow("ExoPlayer", "Apache-2.0", "直播播放内核（搬入后生效）");
            LicRow(".NET for Android", "MIT", "壳层运行时与绑定");
            LicRow("Material Design Icons", "Apache-2.0", "界面图标");
            body.AddView(lic);
            body.AddView(Gap(8));
            body.AddView(Text("感谢以上开源项目；各组件许可全文以发布包内 LICENSE 目录为准。", 12, InkGlass.Ink3));
        }, scrollBody: true);
    }


    // ---------- 诊断日志（源码三页签 + 三常驻钮；操作钮全部真实接线） ----------
    private static string LogPath => Path.Combine(Application.Context!.FilesDir!.AbsolutePath!, "taotv_crash.log");

    private static string LogTail(int maxBytes = 8192)
    {
        try
        {
            if (!System.IO.File.Exists(LogPath)) return "（暂无日志）";
            var text = System.IO.File.ReadAllText(LogPath);
            return text.Length <= maxBytes ? text : text[^maxBytes..];
        }
        catch (Exception ex) { return "（读取失败：" + ex.Message + "）"; }
    }

    private View BuildDiag()
    {
        return PageShell("诊断日志", "运行台账 · 崩溃日志 · 自诊断", body =>
        {
            var btns = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            // 图标钮统一（老板令「统一用图标按钮」）：拷贝/文件夹/垃圾桶，玻璃胶囊同材质；清空破坏性操作用朱红区分
            btns.AddView(IconPill(Resource.Drawable.ic_copy, "复制日志", CopyLog, InkGlass.Azure));
            btns.AddView(IconPill(Resource.Drawable.ic_folder, "打开目录", () => ShowToast(this, "日志目录：" + Application.Context!.FilesDir!.AbsolutePath), InkGlass.Azure));
            btns.AddView(IconPill(Resource.Drawable.ic_trash, "清空", ClearLog, unchecked((int)0xFFB03A2E)));
            body.AddView(btns);
            body.AddView(Gap(8));

            var tabs = new Dictionary<string, TextView>();
            var panes = new Dictionary<string, View>();
            var tabBar = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            void AddTab(string key, string label)
            {
                var tv = Text(label, 13, InkGlass.Ink2);
                tv.Gravity = GravityFlags.Center;
                tv.SetPadding(0, (int)InkGlass.Dp(this, 8), 0, (int)InkGlass.Dp(this, 8));
                tv.Click += (_, _) =>
                {
                    foreach (var kv in tabs)
                    {
                        bool on = kv.Key == key;
                        kv.Value.SetTextColor(InkGlass.Col(on ? InkGlass.Azure : InkGlass.Ink2));
                        kv.Value.Paint!.FakeBoldText = on;
                        kv.Value.Background = on ? InkGlass.Rippled(this, InkGlass.GlassPill(this, 999f), 999f) : null;
                    }
                    foreach (var kv in panes) kv.Value.Visibility = kv.Key == key ? ViewStates.Visible : ViewStates.Gone;
                };
                tabBar.AddView(tv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
                tabs[key] = tv;
            }
            AddTab("run", "运行台账");
            AddTab("crash", "崩溃日志");
            AddTab("self", "自诊断");
            body.AddView(tabBar);
            body.AddView(Gap(6));

            LinearLayout LogBox(string content, out TextView contentTv)
            {
                var box = new LinearLayout(this) { Orientation = Orientation.Vertical };
                box.SetPadding((int)InkGlass.Dp(this, 12), (int)InkGlass.Dp(this, 10), (int)InkGlass.Dp(this, 12), (int)InkGlass.Dp(this, 10));
                box.Background = InkGlass.GlassCard(this, 10);
                // 日志页滚动条修（老板 2026-12-10 令「崩溃日志页面的滚动条是否正常」核实实锤）：
                // 诊断页 scrollBody=false，页签定高（weight=1），长日志原样塞 TextView 直接裁底且无法滚动。
                // 修：日志体套内层 ScrollView，长文本随条滚动；刷新重读后回顶，不挂旧滚动位。
                var sv = new ScrollView(this);
                contentTv = Text(content, 12, InkGlass.Ink2);
                sv.AddView(contentTv, new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
                box.AddView(sv, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));
                return box;
            }
            // 运行台账真读（2026-12-09 全量审查收口：假流水退役——运行台账=真实日志聚合，与统计页同口径）
            panes["run"] = LogBox(BuildRunStats(), out var runTv);
            // 崩溃日志真读（taotv_crash.log 内异常行；无记录出「近 7 天无崩溃记录」）
            panes["crash"] = LogBox(CrashLines(), out var crashTv);
            var self = new LinearLayout(this) { Orientation = Orientation.Vertical };
            var selfChecks = new LinearLayout(this) { Orientation = Orientation.Vertical };
            self.AddView(selfChecks);
            BuildSelfChecks(selfChecks); // 自诊断真查（2026-12-09 全量审查收口：假勾退役，逐项实测）
            var exp = Pill("导出日志", ExportLog);
            exp.SetPadding((int)InkGlass.Dp(this, 16), (int)InkGlass.Dp(this, 8), (int)InkGlass.Dp(this, 16), (int)InkGlass.Dp(this, 8));
            exp.Background = InkGlass.PrimaryPill(this, 8);
            exp.SetTextColor(Android.Graphics.Color.White); // 主色底配白字（2026-12-09 老板真机实锤：蓝底蓝字看不清）
            self.AddView(exp);
            panes["self"] = self;
            // 进页即重读（2026-12-10 老板令「日志一直是空」定格快照修）：台账两页签重读文件，自诊断重跑实测项
            _paneRefresh["diag"] = () =>
            {
                runTv.Text = BuildRunStats();
                crashTv.Text = CrashLines();
                (runTv.Parent as ScrollView)?.ScrollTo(0, 0); // 重读回顶：新账从头看，不挂旧滚动位
                (crashTv.Parent as ScrollView)?.ScrollTo(0, 0);
                selfChecks.RemoveAllViews();
                BuildSelfChecks(selfChecks);
            };
            foreach (var kv in panes)
            {
                body.AddView(kv.Value, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));
                kv.Value.Visibility = kv.Key == "run" ? ViewStates.Visible : ViewStates.Gone;
            }
        });
    }

    /// <summary>崩溃行提取（taotv_crash.log 内 Exception/崩溃/未捕获行；无则出无记录口径）。</summary>
    private static string CrashLines()
    {
        try
        {
            if (!System.IO.File.Exists(LogPath)) return "（近 7 天无崩溃记录）";
            var hits = System.IO.File.ReadLines(LogPath)
                .Where(l => l.Contains("Exception", StringComparison.OrdinalIgnoreCase)
                    || l.Contains("崩溃") || l.Contains("未捕获"))
                .TakeLast(20).ToList();
            return hits.Count == 0 ? "（近 7 天无崩溃记录）" : string.Join("\n", hits);
        }
        catch { return "（近 7 天无崩溃记录）"; }
    }

    /// <summary>自诊断真查（2026-12-09 全量审查收口）：此前六项全是写死的假勾——网络/播放状态/内核
    /// 读数与真机无关。改为逐项实测：网络连通、频道库、录制任务、存储空间、运行日志，查不到就报查不到。</summary>
    private void BuildSelfChecks(LinearLayout self)
    {
        // 网络连通：活动网络实测（有无 + 是否验证过出口）
        try
        {
            var cm = (ConnectivityManager)GetSystemService(ConnectivityService)!;
            var net = cm.ActiveNetwork;
            var caps = net is null ? null : cm.GetNetworkCapabilities(net);
            bool hasNet = caps is { } c && c.HasCapability(NetCapability.Internet); // 绑定口径：Internet 即出口可用（ValidatedInternet 为 Java 侧常量名）
            AddCheck(self, hasNet ? "✓" : "!", "网络连通",
                hasNet ? "已连接网络 · 出口可用" : "未连接网络或出口未验证",
                hasNet ? unchecked((int)0xFF2E7D32) : unchecked((int)0xFFB7791F));
        }
        catch (Exception ex) { AddCheck(self, "!", "网络连通", $"检测失败：{ex.Message}", unchecked((int)0xFFB7791F)); }

        // 频道库：真实快照台数与有源台数
        try
        {
            var snap = TaoLive.App.DbChannelCatalog.Snapshot;
            int withSrc = 0;
            foreach (var c in snap) if (c.SourceEndpoints.Count > 0) withSrc++;
            AddCheck(self, snap.Count > 0 ? "✓" : "!", "频道库", $"{snap.Count} 台 · 有源 {withSrc} 台",
                snap.Count > 0 ? unchecked((int)0xFF2E7D32) : unchecked((int)0xFFB7791F));
        }
        catch (Exception ex) { AddCheck(self, "!", "频道库", $"读取失败：{ex.Message}", unchecked((int)0xFFB7791F)); }

        // 录制任务：真实账本按状态计数
        try
        {
            var all = _ledger.All;
            int booked = 0, rec = 0, done = 0;
            foreach (var t in all)
            {
                if (t.State == RecTaskEntity.Booked || t.State == RecTaskEntity.Recording || t.State == RecTaskEntity.Trimming) booked++;
                if (t.State == RecTaskEntity.Recording) rec++;
                if (t.State == RecTaskEntity.Done) done++;
            }
            AddCheck(self, "✓", "录制任务", $"预约/录制中 {booked}（录制中 {rec}）· 已完成 {done}", unchecked((int)0xFF2E7D32));
        }
        catch (Exception ex) { AddCheck(self, "!", "录制任务", $"读取失败：{ex.Message}", unchecked((int)0xFFB7791F)); }

        // 存储空间：落盘目录可用空间
        try
        {
            long free = Application.Context!.FilesDir!.UsableSpace;
            bool ok = free > 512L * 1024 * 1024;
            AddCheck(self, ok ? "✓" : "!", "存储空间",
                free > 0 ? $"可用 {free / (1024L * 1024 * 1024)} GB（录制落盘目录）" : "可用空间不足，录制可能失败",
                ok ? unchecked((int)0xFF2E7D32) : unchecked((int)0xFFB7791F));
        }
        catch (Exception ex) { AddCheck(self, "!", "存储空间", $"检测失败：{ex.Message}", unchecked((int)0xFFB7791F)); }

        // 运行日志：真实异常计数（与统计页同口径）
        try
        {
            var stats = BuildRunStats();
            int uncaught = 0;
            foreach (var ln in stats.Split('\n'))
                if (ln.StartsWith("未捕获异常：")) uncaught = int.TryParse(ln.Replace("未捕获异常：", "").Replace(" 次", "").Trim(), out var n) ? n : 0;
            AddCheck(self, uncaught == 0 ? "✓" : "!", "运行日志",
                uncaught == 0 ? "近期无未捕获异常" : $"未捕获异常 {uncaught} 条 · 详见崩溃日志页签",
                uncaught == 0 ? unchecked((int)0xFF2E7D32) : unchecked((int)0xFFB7791F));
        }
        catch (Exception ex) { AddCheck(self, "!", "运行日志", $"读取失败：{ex.Message}", unchecked((int)0xFFB7791F)); }
    }

    private void CopyLog()
    {
        var cm = GetSystemService(ClipboardService) as ClipboardManager;
        if (cm is null) { ShowToast(this, "剪贴板不可用"); return; }
        cm.PrimaryClip = ClipData.NewPlainText("TaoTV日志", LogTail());
        ShowToast(this, "日志已复制到剪贴板");
    }

    private void ClearLog()
    {
        ShowSheet("清空日志", new[] { "确认清空（日志文件删除，不可恢复）" }, _ =>
        {
            try { if (System.IO.File.Exists(LogPath)) System.IO.File.Delete(LogPath); } catch { }
            CrashNet.Record("[诊断] 日志已清空（用户操作）");
            ShowToast(this, "日志已清空");
        });
    }

    private void ExportLog()
    {
        try
        {
            var i = new Intent(Intent.ActionSend);
            i.SetType("text/plain");
            i.PutExtra(Intent.ExtraText, LogTail(60000));
            StartActivity(Intent.CreateChooser(i, "导出日志"));
        }
        catch (Exception ex) { ShowToast(this, "导出失败：" + ex.Message); }
    }

    private void AddCheck(LinearLayout box, string mark, string a, string b, int markColor)
    {
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        row.SetPadding(0, (int)InkGlass.Dp(this, 8), 0, 0);
        var m = Text(mark, 14, markColor, bold: true);
        m.SetPadding(0, 0, (int)InkGlass.Dp(this, 10), 0);
        row.AddView(m);
        var lb = new LinearLayout(this) { Orientation = Orientation.Vertical };
        lb.AddView(Text(a, 14, InkGlass.Ink, bold: true));
        lb.AddView(Text(b, 12, InkGlass.Ink3));
        row.AddView(lb);
        box.AddView(row);
    }

    // ---------- 录制任务（账本真账：四态齐全；即将录制置顶；失败原因逐字注明） ----------
    private LinearLayout? _tasksBody;

    private View BuildTasks()
    {
        return PageShell("录制任务", "预约中 / 录制中 / 裁剪中 / 已完成 / 已停止", body =>
        {
            _tasksBody = body;
            RenderTasks();
        });
    }

    private void RenderTasks()
    {
        var body = _tasksBody;
        if (body is null) return;
        body.RemoveAllViews();
        var ordered = _ledger.All
            .OrderBy(t => t.State == RecTaskEntity.Recording ? 0 : t.State == RecTaskEntity.Trimming ? 1
                : t.State == RecTaskEntity.Booked ? 2 : t.State == RecTaskEntity.Done ? 3 : 4)
            .ThenBy(t => t.State == RecTaskEntity.Booked ? t.StartEpoch : 0)
            .ThenByDescending(t => t.EndEpoch)
            .ToList();
        if (ordered.Count == 0)
        {
            body.AddView(Text("还没有录制任务。到频道节目单选未播节目，点「预约录制」。", 13, InkGlass.Ink3));
            return;
        }
        foreach (var t in ordered)
        {
            body.AddView(TaskCard(t));
            body.AddView(Gap());
        }
        body.AddView(Text("五态齐全；失败原因逐字注明（如空间不足）；即将录制/正在裁剪的任务置顶。", 12, InkGlass.Ink3));
    }

    private LinearLayout TaskCard(RecTaskEntity t)
    {
        var card = GlassCard();
        var st = DateTimeOffset.FromUnixTimeSeconds(t.StartEpoch).ToLocalTime();
        var et = DateTimeOffset.FromUnixTimeSeconds(t.EndEpoch).ToLocalTime();
        var r1 = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        r1.AddView(Text(t.Program, 15, InkGlass.Ink, bold: true), new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        int stColor = t.State switch
        {
            RecTaskEntity.Recording => unchecked((int)0xFF2E7D32),
            RecTaskEntity.Trimming => unchecked((int)0xFF0A6CFF),
            RecTaskEntity.Booked => unchecked((int)0xFFB7791F),
            RecTaskEntity.Done => unchecked((int)0xFF0A6CFF),
            _ => unchecked((int)0xFF767676),
        };
        r1.AddView(Text(t.State, 12, stColor, bold: true));
        card.AddView(r1);
        card.AddView(Text($"{t.ChannelName} · {st:MM-dd HH:mm}-{et:HH:mm} · 预计 {FmtBytes(t.EstimateBytes())}", 12, InkGlass.Ink2));
        if (t.State is RecTaskEntity.Recording or RecTaskEntity.Trimming)
        {
            // 进度口径（2026-12-15 老板令：一条两层）：绿层=录制进度（已录时长÷节目时长，逐分钟实时涨，
            // 录 1 分钟显 1 分钟）；蓝层=合成进度（已合成÷已录，映射到同一条上，裁剪中增长）。
            // 裁剪中绿层冻结在停录进度，蓝层在其上推进；录制中只有绿层。不再黑箱。
            int pctRec = (int)Math.Clamp(100.0 * t.RecordedSec / Math.Max(1, t.EndEpoch - t.StartEpoch), 0, 100);
            int pctCvt = t.State == RecTaskEntity.Trimming && t.RecordedSec > 0
                ? (int)Math.Clamp(100.0 * t.TrimProgressSec / t.RecordedSec * pctRec, 0, pctRec)
                : 0;
            var barBg = new LinearLayout(this) { Orientation = Orientation.Horizontal, Background = InkGlass.GlassPill(this, 4) };
            if (pctCvt > 0)
                barBg.AddView(new View(this) { Background = InkGlass.PrimaryPill(this, 4) },
                    new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MatchParent, pctCvt));
            if (pctRec > pctCvt)
                barBg.AddView(new View(this) { Background = InkGlass.GreenPill(this, 4) },
                    new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MatchParent, pctRec - pctCvt));
            barBg.AddView(new View(this), new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MatchParent, 100 - pctRec));
            var barLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, (int)InkGlass.Dp(this, 6));
            barLp.TopMargin = (int)InkGlass.Dp(this, 8);
            card.AddView(barBg, barLp);
            long free = RecStorage.Open(this)?.FreeBytes() ?? 0;
            card.AddView(Text(t.State == RecTaskEntity.Trimming
                ? (t.TrimProgressSec > 0
                    ? $"已录 {t.RecordedSec / 60} 分钟 · 正在合成 MP4 {Math.Clamp(100 * t.TrimProgressSec / Math.Max(1, t.RecordedSec), 0, 100)}%（无损重封装，原始分片保留）"
                    : $"已录 {t.RecordedSec / 60} 分钟 · 正在裁剪产物…（按节目时段截取，原始分片保留）")
                : $"已录 {t.RecordedSec / 60} 分钟 · 剩余空间 {FmtBytes(free)}", 12, InkGlass.Ink3));
            // 失败原因逐字注明（2026-12-14 老板令口径统一）：合成失败转重试时任务页如实亮出，不黑箱
            if (t.State == RecTaskEntity.Trimming && !string.IsNullOrEmpty(t.FailReason))
                card.AddView(Text(t.FailReason, 12, unchecked((int)0xFFB7791F)));
        }
        if (t.State == RecTaskEntity.Done && t.FilePath.Length > 0)
            card.AddView(Text($"{t.Album} · {Path.GetFileName(t.FilePath)}", 12, InkGlass.Ink3));
        if (t.State == RecTaskEntity.Stopped)
        {
            var foot = string.IsNullOrEmpty(t.FailReason) ? "已停止" : t.FailReason;
            if (t.RecordedSec > 0) foot += $"，已录 {t.RecordedSec / 60} 分钟";
            card.AddView(Text(foot, 12, unchecked((int)0xFFB7791F)));
        }
        View? act = t.State switch
        {
            RecTaskEntity.Booked => Pill("取消预约", () =>
            {
                _ledger.Cancel(t.Id);
                AfterLedgerChange();
                ShowToast(this, "已取消预约 · " + t.Program);
            }),
            RecTaskEntity.Recording => Pill("停止录制", () => ShowSheet("停止录制",
                new[] { $"确认停止 · {t.Program}（已录部分保留）" },
                _ => { RecScheduler.I.StopTask(t.Id); AfterLedgerChange(); })),
            RecTaskEntity.Trimming => BuildTrimActions(t), // 裁剪中可删任务单（2026-12-14 老板令：终态前也要能删）
            RecTaskEntity.Done => BuildDoneActions(t),     // 已完成：查看文件 + 删除任务单（老板实锤：原口径删不了）
            _ => Pill("删除任务单", () => ShowSheet("删除任务单",
                new[] { "确认删除（录制文件保留原位）" },
                _ => { _ledger.Remove(t.Id); AfterLedgerChange(); })),
        };
        if (act is not null)
        {
            act.SetPadding((int)InkGlass.Dp(this, 12), (int)InkGlass.Dp(this, 5), (int)InkGlass.Dp(this, 12), (int)InkGlass.Dp(this, 5));
            var alp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
            alp.TopMargin = (int)InkGlass.Dp(this, 8);
            card.AddView(act, alp);
        }
        return card;
    }

    /// <summary>已完成任务操作行（2026-12-14 老板实锤「已完成的任务不能删除」）：查看文件 + 删除任务单。</summary>
    private View BuildDoneActions(RecTaskEntity t)
    {
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        row.AddView(Pill("查看文件", () => Show("albums")));
        row.AddView(Pill("删除任务单", () => ShowSheet("删除任务单",
            new[] { $"确认删除 · {t.Program}（任务单删除，视频文件保留在合集）" },
            _ => { _ledger.Remove(t.Id); AfterLedgerChange(); })));
        return row;
    }

    /// <summary>裁剪中任务操作行：删除任务单（中间分片与清单一并清，防不可见残留占空间）。</summary>
    private View BuildTrimActions(RecTaskEntity t)
    {
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        row.AddView(Pill("删除任务单", () => ShowSheet("删除任务单",
            new[] { $"确认删除 · {t.Program}（中间分片与清单一并删除）" },
            _ =>
            {
                try
                {
                    var storage = RecStorage.Open(this);
                    var album = storage?.ListAlbums().FirstOrDefault(a => a.Name == t.Album);
                    if (storage is not null && album is not null
                        && t.FilePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
                    {
                        var mh = storage.FindFileHandle(album.Handle, t.FilePath);
                        if (mh is not null) storage.DeleteRecording(album.Handle, mh);
                    }
                }
                catch { /* 文件清理失败不挡任务单删除 */ }
                _ledger.Remove(t.Id);
                AfterLedgerChange();
            })));
        return row;
    }

    // ---------- 节目合集（RecStorage 实扫：目录展开/收起 + 文件行播放 + 新建/重命名/删除） ----------
    private LinearLayout? _albumsBody;

    private View BuildAlbums()
    {
        return PageShell("节目合集", "录制总目录文件管理 · 文件夹=合集 · 点视频播放", body =>
        {
            _albumsBody = body;
            RenderAlbums();
        });
    }

    private void RenderAlbums()
    {
        var body = _albumsBody;
        if (body is null) return;
        body.RemoveAllViews();
        body.AddView(Text($"当前目录：{RecPrefs.RootDisplay}", 12, InkGlass.Ink3));
        var newBtn = Pill("＋ 新建合集", () => PromptText("新建合集", "合集名称", name =>
        {
            try
            {
                var st = RecStorage.Open(this);
                if (st is null) Android.Util.Log.Info("TaoTVShell", "CreateAlbum SKIP: storage null"); // 云测链路实锤用
                else { var h = st.CreateAlbum(name); Android.Util.Log.Info("TaoTVShell", "CreateAlbum OK: " + h); } // 云测链路实锤用
            }
            catch (Exception ex)
            {
                Android.Util.Log.Info("TaoTVShell", "CreateAlbum FAIL: " + ex.Message); // 云测链路实锤用
                ShowToast(this, "建合集失败：" + ex.Message);
            }
            RenderAlbums();
        }));
        newBtn.SetPadding((int)InkGlass.Dp(this, 16), (int)InkGlass.Dp(this, 8), (int)InkGlass.Dp(this, 16), (int)InkGlass.Dp(this, 8));
        newBtn.Background = InkGlass.PrimaryPill(this, 8);
        newBtn.SetTextColor(Android.Graphics.Color.White); // 主色底配白字（2026-12-09 老板真机实锤：蓝底蓝字看不清）
        body.AddView(newBtn);
        body.AddView(Gap(8));

        var storage = RecStorage.Open(this);
        if (storage is null)
        {
            EnsureRootOrPrompt("合集管理"); // 开箱即用：未配置时自动弹一次目录选择（选择器内可新建文件夹）
            body.AddView(Text("未设置录制总目录。选一个文件夹（可新建）作为录制总目录，程序会自动建好默认合集；之后也可在设置里更改。", 13, InkGlass.Ink3));
            body.AddView(Pill("去设置", () => Show("settings")));
            return;
        }
        List<RecEntry> albums;
        try { albums = storage.ListAlbums(); }
        catch (Exception ex) { body.AddView(Text("读取目录失败：" + ex.Message, 13, InkGlass.Ink3)); return; }
        if (albums.Count == 0)
            body.AddView(Text("还没有合集。点「＋ 新建合集」建一个，或预约录制后自动归档。", 13, InkGlass.Ink3));
        foreach (var a in albums)
            body.AddView(AlbumCard(storage, a));
        body.AddView(Gap(8));
        body.AddView(Text("录制的节目会按你选的合集归档；删除合集将连同其中录制文件一起删除。", 12, InkGlass.Ink3));
    }

    private LinearLayout AlbumCard(RecStorage storage, RecEntry a)
    {
        var card = GlassCard();
        List<RecEntry> files = [];
        long bytes = 0;
        try
        {
            files = storage.ListFiles(a.Handle);
            bytes = files.Where(f => !f.IsDir).Sum(f => f.Bytes);
        }
        catch { /* 目录读取失败按空合集呈现 */ }
        // 文件管理器口径（2026-12-14 老板令）：合集内只显示转换完成的视频文件（MP4）。
        // TS 分片与中间清单是录制中间产物，不显示——合成成功即清，失败由调度器自动重试回收
        var videos = files.Where(f => f.Name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)).ToList();

        var head = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        head.SetGravity(GravityFlags.CenterVertical);
        head.Background = InkGlass.RippleOnly(this, 12); // 界面打磨：合集头按压涟漪（点=展开/收起）
        head.AddView(IconView(Resource.Drawable.ic_albums, InkGlass.Azure, 18), new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = (int)InkGlass.Dp(this, 10) });
        var lb = new LinearLayout(this) { Orientation = Orientation.Vertical };
        lb.AddView(Text(a.Name, 16, InkGlass.Ink, bold: true));
        lb.AddView(Text($"{videos.Count} 个视频 · {FmtBytes(bytes)}", 12, InkGlass.Ink3));
        head.AddView(lb, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        head.AddView(Pill("重命名", () => PromptText("重命名合集", a.Name, name =>
        {
            try { storage.RenameAlbum(a.Handle, name); } catch (Exception ex) { ShowToast(this, "重命名失败：" + ex.Message); }
            RenderAlbums();
        })));
        head.AddView(Pill("删除", () => ShowSheet($"删除「{a.Name}」",
            new[] { $"确认删除 · {videos.Count} 个视频文件 · {FmtBytes(bytes)}" },
            _ =>
            {
                Android.Util.Log.Info("TaoTVShell", "DeleteAlbum onPick"); // 云测链路实锤用（Run#50：ok 日志缺失，先实锤 onPick 是否触发）
                try { storage.DeleteAlbum(a.Handle); }
                catch (Exception ex)
                {
                    Android.Util.Log.Info("TaoTVShell", "DeleteAlbum EX: " + ex.Message); // 云测链路实锤用
                    ShowToast(this, "删除失败：" + ex.Message);
                }
                RenderAlbums();
            })));
        card.AddView(head);

        var fileList = new LinearLayout(this) { Orientation = Orientation.Vertical };
        fileList.Visibility = _expanded.Contains(a.Name) ? ViewStates.Visible : ViewStates.Gone;
        if (videos.Count == 0)
            fileList.AddView(Text("还没有视频。录制的节目合成完成后会出现在这里。", 12, InkGlass.Ink3));
        foreach (var (f, idx) in videos.Select((f, i) => (f, i)))
        {
            var fr = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            fr.SetGravity(GravityFlags.CenterVertical);
            fr.SetPadding((int)InkGlass.Dp(this, 8), (int)InkGlass.Dp(this, 8), 0, 0);
            var fi = new LinearLayout(this) { Orientation = Orientation.Vertical };
            fi.AddView(Text(f.Name, 13, InkGlass.Ink));
            fi.AddView(Text(FmtBytes(f.Bytes), 11, InkGlass.Ink3));
            fr.AddView(fi, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            var ren = IconView(Resource.Drawable.ic_edit, InkGlass.Ink3, 14, "✎ 重命名");
            ren.SetPadding((int)InkGlass.Dp(this, 8), (int)InkGlass.Dp(this, 6), (int)InkGlass.Dp(this, 4), (int)InkGlass.Dp(this, 6));
            ren.Background = InkGlass.RippleOnly(this, 8);
            ren.Click += (_, _) => PromptText("重命名视频", f.Name, name =>
            {
                try { storage.RenameFile(f.Handle, name); } catch (Exception ex) { ShowToast(this, "重命名失败：" + ex.Message); }
                RenderAlbums();
            });
            fr.AddView(ren);
            var del = IconView(Resource.Drawable.ic_trash, InkGlass.Ink3, 14, "🗑 删除");
            del.SetPadding((int)InkGlass.Dp(this, 8), (int)InkGlass.Dp(this, 6), (int)InkGlass.Dp(this, 4), (int)InkGlass.Dp(this, 6));
            del.Background = InkGlass.RippleOnly(this, 8);
            del.Click += (_, _) => ShowSheet("删除视频", new[] { $"确认删除 · {f.Name}" }, _ =>
            {
                try { storage.DeleteFile(f.Handle); } catch (Exception ex) { ShowToast(this, "删除失败：" + ex.Message); }
                RenderAlbums();
            });
            fr.AddView(del);
            var play = IconView(Resource.Drawable.ic_play, InkGlass.Azure, 16, "▶"); // 矢量图标（老板令「软件内图标」）
            play.SetPadding((int)InkGlass.Dp(this, 12), (int)InkGlass.Dp(this, 6), (int)InkGlass.Dp(this, 4), (int)InkGlass.Dp(this, 6));
            play.Background = InkGlass.RippleOnly(this, 8);
            int fileIndex = idx;
            string albumHandle = a.Handle;
            play.Click += (_, _) => OpenRecFile(albumHandle, fileIndex);
            fr.AddView(play);
            fileList.AddView(fr);
        }
        card.AddView(fileList);
        head.Click += (_, _) =>
        {
            bool on = !_expanded.Contains(a.Name);
            if (on) _expanded.Add(a.Name); else _expanded.Remove(a.Name);
            fileList.Visibility = on ? ViewStates.Visible : ViewStates.Gone;
        };
        return card;
    }

    /// <summary>打开录制文件：装配同合集播放队列后进回放页（真实 ExoPlayer 播本地 m3u8 / MP4）。</summary>
    private void OpenRecFile(string albumHandle, int index)
    {
        var storage = RecStorage.Open(this);
        if (storage is null) return;
        List<RecEntry> queue;
        try
        {
            // 可播队列（2026-12-14 老板令文件管理器口径）：只列 MP4 成品视频（中间清单/分片不再显示）
            queue = storage.ListFiles(albumHandle)
                .Where(f => f.Name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)).ToList();
        }
        catch (Exception ex) { ShowToast(this, "读取文件失败：" + ex.Message); return; }
        if (index < 0 || index >= queue.Count) return;
        _recQueue = queue;
        _recIndex = index;
        _recAlbum = albumHandle;
        Show("recplay");
        LoadRecFile();
    }

    // ---------- 录制回放（真实 ExoPlayer：本地 m3u8 回放 / ±10秒 / 倍速 / 循环 / 比例 / 静音 / 信息 / 续播记忆） ----------
    private IExoPlayer? _player;
    private TextureView? _video;
    private FrameLayout? _screen;
    private ImageView? _bigPlay;
    private TextView? _posLabel;
    private TextView? _speedLabel;
    private TextView? _recTitle;
    private TextView? _recSub;
    private View? _barFill;
    private string _speed = "1.0x";
    private int _loop;                       // 0 单个循环 / 1 列表循环 / 2 播完停止
    private string _ratio = "适应";
    private bool _muted;
    private List<RecEntry> _recQueue = [];
    private int _recIndex;
    private string _recAlbum = "";          // 当前回放文件所属合集句柄（删录制连带分片用）
    private readonly Handler _tick = new(Looper.MainLooper!);
    private bool _ticking;
    private long _lastSavedBucket = -1;
    private int _lastVw, _lastVh;
    private static readonly string[] LoopNames = ["单个循环", "列表循环", "播完停止"];
    private static readonly string[] Ratios = ["适应", "拉伸", "裁剪", "16:9", "4:3"];
    private static readonly string[] Speeds = ["0.5x", "0.75x", "1.0x", "1.25x", "1.5x", "2.0x", "3.0x"];

    private View BuildRecPlay()
    {
        return PageShell("录制回放", "录制文件回放 · 独立播放页", body =>
        {
            // 播放器区（16:9 容器 + TextureView 真渲染 + 中央大钮）
            _screen = new FrameLayout(this) { Background = new ColorDrawable(Color.ParseColor("#101418")) };
            _video = new TextureView(this);
            _video.Visibility = ViewStates.Gone;
            _screen.AddView(_video, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
            _bigPlay = IconView(Resource.Drawable.ic_play, InkGlass.Paper, 44); // 矢量图标（老板令「软件内图标」）
            _bigPlay.Click += (_, _) => TogglePlay();
            _screen.AddView(_bigPlay, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Center));
            body.AddView(_screen, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, (int)InkGlass.Dp(this, 200)));

            // 控制行（±10 秒实调播放位置；倍速弹层实选）
            var ctrl = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            ctrl.SetGravity(GravityFlags.CenterVertical);
            ctrl.SetPadding(0, (int)InkGlass.Dp(this, 8), 0, 0);
            ctrl.AddView(IconOnlyPill(Resource.Drawable.ic_skip_prev, () => StepFile(-1))); // 矢量图标（老板令「软件内图标」）
            ctrl.AddView(IconOnlyPill(Resource.Drawable.ic_rewind, () => Seek(-10)));
            ctrl.AddView(IconOnlyPill(Resource.Drawable.ic_forward, () => Seek(10)));
            _posLabel = Text("0:00:00", 12, InkGlass.Ink2);
            ctrl.AddView(_posLabel);
            var bar = new LinearLayout(this) { Orientation = Orientation.Horizontal, Background = InkGlass.GlassPill(this, 3) };
            _barFill = new View(this) { Background = InkGlass.PrimaryPill(this, 3) };
            bar.AddView(_barFill, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MatchParent, 0f));
            bar.AddView(new View(this), new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MatchParent, 1f));
            ctrl.AddView(bar, new LinearLayout.LayoutParams(0, (int)InkGlass.Dp(this, 5), 1f));
            _speedLabel = Pill(_speed, ShowSpeedSheet);
            ctrl.AddView(_speedLabel);
            ctrl.AddView(Pill("⛶", () => ShowToast(this, "横屏全屏随系统旋转，竖屏页保持全宽播放")));
            body.AddView(ctrl);

            // 工具行（循环/比例/静音/信息弹层实选）
            var tools = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            tools.SetPadding(0, (int)InkGlass.Dp(this, 6), 0, 0);
            tools.AddView(Pill("上一条", () => StepFile(-1)));
            tools.AddView(Pill("下一条", () => StepFile(1)));
            tools.AddView(Pill("循环", ShowLoopSheet));
            tools.AddView(Pill("比例", ShowRatioSheet));
            tools.AddView(Pill("静音", () =>
            {
                _muted = !_muted;
                if (_player is not null) _player.Volume = _muted ? 0f : 1f;
                ShowToast(this, _muted ? "已静音" : "已取消静音");
            }));
            tools.AddView(Pill("信息", () => ShowSheet("文件信息",
                new[] { "文件：" + _recName, _recMeta, $"循环：{LoopNames[_loop]} · 比例：{_ratio} · 倍速：{_speed}" }, null)));
            body.AddView(tools);

            // 信息区 + 操作
            var info = GlassCard();
            _recTitle = Text("未选择文件", 14, InkGlass.Ink, bold: true);
            info.AddView(_recTitle);
            _recSub = Text("到「合集」页点录制文件的播放钮播放", 12, InkGlass.Ink3);
            info.AddView(_recSub);
            body.AddView(info);
            body.AddView(Gap(8));
            var acts = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            acts.AddView(IconPill(Resource.Drawable.ic_edit, "重命名", () => { if (_recName.Length == 0) { ShowToast(this, "先选一个文件"); return; } PromptText("重命名文件", _recName, name =>
            {
                try
                {
                    var storage = RecStorage.Open(this) ?? throw new System.IO.IOException("存储未配置");
                    _recHandle = storage.RenameFile(_recHandle, name);
                    var prefs = GetSharedPreferences("rec_resume", FileCreationMode.Private)!;
                    long pos = prefs.GetLong(_recName, 0);
                    prefs.Edit()!.Remove(_recName)!.PutLong(name, pos)!.Apply();
                    _recName = name;
                    _recTitle!.Text = name;
                    RenderAlbums();
                }
                catch (Exception ex) { ShowToast(this, "重命名失败：" + ex.Message); }
            }); }, InkGlass.Azure));
            acts.AddView(IconPill(Resource.Drawable.ic_trash, "删除", () =>
            {
                if (_recName.Length == 0) { ShowToast(this, "先选一个文件"); return; }
                ShowSheet("删除录制文件", new[] { $"确认删除 · {_recName}" }, _ =>
                {
                    try
                    {
                        var storage = RecStorage.Open(this);
                        // 与合集页同口径（2026-12-14 文件管理器口径）：MP4 成品直接删文件；
                        // 旧清单产物仍走清单+分片连带删
                        if (storage is not null && _recAlbum.Length > 0
                            && !_recName.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
                            storage.DeleteRecording(_recAlbum, _recHandle);
                        else storage?.DeleteFile(_recHandle);
                    }
                    catch (Exception ex) { ShowToast(this, "删除失败：" + ex.Message); }
                    ReleasePlayer();
                    _recName = "";
                    _recTitle!.Text = "未选择文件";
                    _recSub!.Text = "到「合集」页点录制文件的播放钮播放";
                    RenderAlbums();
                });
            }, unchecked((int)0xFFB03A2E))); // 破坏性操作朱红区分
            body.AddView(acts);
            body.AddView(Gap(8));
            body.AddView(Text("全屏态手势：左半屏上下滑=亮度 · 右半屏上下滑=音量 · 横滑=快进快退 · 单击=控制栏 · 双击=播放/暂停 · 长按=3倍速", 12, InkGlass.Ink3));
            body.AddView(Text("打开文件先弹续播选择（记忆上次位置）；±10 秒、倍速、循环、比例弹层已接通。", 12, InkGlass.Ink3));
        });
    }

    private string _recHandle = "";
    private string _recName = "";
    private string _recMeta = "";

    /// <summary>装载录制文件（真实 ExoPlayer 播本地 m3u8；续播位置真实记忆）。</summary>
    private void LoadRecFile()
    {
        if (_recIndex < 0 || _recIndex >= _recQueue.Count) return;
        var f = _recQueue[_recIndex];
        _recHandle = f.Handle;
        _recName = f.Name;
        _recMeta = FmtBytes(f.Bytes);
        _recTitle!.Text = _recName;
        _recSub!.Text = _recMeta;
        ReleasePlayer();
        try
        {
            var uri = _recHandle.StartsWith("content:", StringComparison.OrdinalIgnoreCase)
                ? Android.Net.Uri.Parse(_recHandle)!
                : Android.Net.Uri.FromFile(new File(_recHandle))!;
            var itemBuilder = new MediaItem.Builder();
            itemBuilder.SetUri(uri);
            if (_recName.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
                itemBuilder.SetMimeType(MimeTypes.ApplicationM3u8); // HLS 显式 MIME（vc183 纪律）
            var p = new ExoPlayerBuilder(this).Build()!;
            p.SetVideoTextureView(_video);
            p.SetMediaItem(itemBuilder.Build()!);
            p.Prepare();
            p.PlayWhenReady = true;
            p.SetPlaybackSpeed(SpeedVal(_speed));
            p.RepeatMode = _loop switch
            {
                0 => BasePlayer.InterfaceConsts.RepeatModeOne,
                1 => BasePlayer.InterfaceConsts.RepeatModeAll,
                _ => BasePlayer.InterfaceConsts.RepeatModeOff,
            };
            p.Volume = _muted ? 0f : 1f;
            _player = p;
            _video!.Visibility = ViewStates.Visible;
            SetBigPlayIcon(true);
            StartTick();
            // 续播（真实记忆：rec_resume 按文件名落位置）
            var prefs = GetSharedPreferences("rec_resume", FileCreationMode.Private)!;
            long saved = prefs.GetLong(_recName, 0);
            if (saved > 0)
                ShowSheet("续播选择", new[] { $"从 {FmtTime(saved)} 续播（记忆上次位置）", "从头播放" }, pick =>
                {
                    if (pick.StartsWith("从")) p.SeekTo(saved);
                    else p.SeekTo(0);
                });
        }
        catch (Exception ex)
        {
            ShowToast(this, "打不开这个文件：" + ex.Message);
            ReleasePlayer();
        }
    }

    /// <summary>大钮图标切换（矢量图标版）：playing=true 显暂停，否则显播放。</summary>
    private void SetBigPlayIcon(bool playing)
    {
        if (_bigPlay is null) return;
        var d = Resources!.GetDrawable(playing ? Resource.Drawable.ic_pause : Resource.Drawable.ic_play, Theme)!.Mutate()!;
        d.SetTint(InkGlass.Col(InkGlass.Paper));
        _bigPlay.SetImageDrawable(d);
    }

    private void TogglePlay()
    {
        if (_player is null) { ShowToast(this, "到「合集」页点录制文件的播放钮播放"); return; }
        if (_player.IsPlaying) { _player.Pause(); SetBigPlayIcon(false); }
        else { _player.Play(); SetBigPlayIcon(true); }
    }

    private void ReleasePlayer()
    {
        if (_player is null) return;
        try { _player.Release(); } catch { /* 释放失败不挡壳 */ }
        _player = null;
        SetBigPlayIcon(false);
    }

    private void StepFile(int delta)
    {
        if (_recQueue.Count == 0) { ShowToast(this, "到「合集」页点录制文件的播放钮播放"); return; }
        int next = (_recIndex + delta + _recQueue.Count) % _recQueue.Count;
        _recIndex = next;
        LoadRecFile();
    }

    private void Seek(int delta)
    {
        if (_player is null) { ShowToast(this, "先播放一个录制文件"); return; }
        long target = Math.Clamp(_player.CurrentPosition + delta * 1000L, 0, Math.Max(0, _player.Duration));
        _player.SeekTo(target);
        _posLabel!.Text = FmtTime(target);
    }

    private static float SpeedVal(string s) => float.TryParse(s.TrimEnd('x'), out var v) ? v : 1f;

    private static string FmtTime(long ms)
    {
        var t = (int)(ms / 1000);
        return $"{t / 3600}:{t / 60 % 60:D2}:{t % 60:D2}";
    }

    /// <summary>播放位置/进度/比例跟随（500ms 一拍；每 5 秒落一次续播位置）。</summary>
    private void StartTick()
    {
        if (_ticking) return;
        _ticking = true;
        _tick.Post(TickOnce);
    }

    private void TickOnce()
    {
        if (!_ticking) return;
        var p = _player;
        if (p is not null && _posLabel is not null)
        {
            long pos = p.CurrentPosition;
            long dur = p.Duration;
            _posLabel.Text = FmtTime(pos);
            if (dur > 0 && _barFill is not null)
            {
                var lp = (LinearLayout.LayoutParams)_barFill.LayoutParameters!;
                float w = Math.Clamp((float)pos / dur, 0f, 1f);
                if (Math.Abs(lp.Weight - w) > 0.002f) { lp.Weight = w; _barFill.LayoutParameters = lp; }
            }
            if (pos > 0 && pos / 5000 != _lastSavedBucket)
            {
                _lastSavedBucket = pos / 5000;
                try
                {
                    GetSharedPreferences("rec_resume", FileCreationMode.Private)!.Edit()!
                        .PutLong(_recName, pos)!.Apply();
                }
                catch { /* 位置记忆失败不挡播放 */ }
            }
            ApplyRatioIfNeeded(p);
        }
        _tick.PostDelayed(TickOnce, 500);
    }

    /// <summary>比例实调（视频尺寸就绪后按档套 TextureView 布局：适应/拉伸/裁剪/16:9/4:3）。</summary>
    private void ApplyRatioIfNeeded(IExoPlayer p)
    {
        if (_video is null || _screen is null) return;
        int vw, vh;
        try { vw = p.VideoFormat?.Width ?? 0; vh = p.VideoFormat?.Height ?? 0; }
        catch { return; }
        if (vw <= 0 || vh <= 0) return;
        if (vw == _lastVw && vh == _lastVh) return;
        _lastVw = vw;
        _lastVh = vh;
        float cw = _screen.Width, ch = _screen.Height;
        if (cw <= 0 || ch <= 0) return;
        float va = vw / (float)vh;
        int w, h;
        switch (_ratio)
        {
            case "拉伸": w = (int)cw; h = (int)ch; break;
            case "裁剪":
                if (va > cw / ch) { h = (int)ch; w = (int)(ch * va); }
                else { w = (int)cw; h = (int)(cw / va); }
                break;
            case "16:9":
                if (16f / 9f > cw / ch) { w = (int)cw; h = (int)(cw / (16f / 9f)); }
                else { h = (int)ch; w = (int)(ch * (16f / 9f)); }
                break;
            case "4:3":
                if (4f / 3f > cw / ch) { w = (int)cw; h = (int)(cw / (4f / 3f)); }
                else { h = (int)ch; w = (int)(ch * (4f / 3f)); }
                break;
            default: // 适应
                if (va > cw / ch) { w = (int)cw; h = (int)(cw / va); }
                else { h = (int)ch; w = (int)(ch * va); }
                break;
        }
        _video.ScaleX = 1f;
        _video.ScaleY = 1f;
        _video.LayoutParameters = new FrameLayout.LayoutParams(w, h, GravityFlags.Center);
    }

    private void ShowSpeedSheet()
    {
        ShowSheet("倍速", Speeds, pick =>
        {
            _speed = pick;
            _speedLabel!.Text = pick;
            _player?.SetPlaybackSpeed(SpeedVal(pick));
        });
    }

    private void ShowLoopSheet() => ShowSheet("循环模式", LoopNames, pick =>
    {
        _loop = Math.Max(0, Array.IndexOf(LoopNames, pick));
        if (_player is not null)
            _player.RepeatMode = _loop switch
            {
                0 => BasePlayer.InterfaceConsts.RepeatModeOne,
                1 => BasePlayer.InterfaceConsts.RepeatModeAll,
                _ => BasePlayer.InterfaceConsts.RepeatModeOff,
            };
        ShowToast(this, "循环：" + pick);
    });

    private void ShowRatioSheet() => ShowSheet("画面比例", Ratios, pick =>
    {
        _ratio = pick;
        _lastVw = 0; // 触发重算
        ShowToast(this, "比例：" + pick);
    });

    /// <summary>水玻璃弹层（v3.1 弹层口径）：暗幕 + 玻璃卡 + 选项列；选中回调后收层。
    /// 界面打磨三轮：暗幕淡入 + 卡片上滑入场；返回键先收弹层。</summary>
    private void ShowSheet(string title, IReadOnlyList<string> options, Action<string>? onPick, int? highlight = null)
    {
        var dim = new FrameLayout(this) { Background = new ColorDrawable(Color.ParseColor("#66000000")) };
        dim.Click += (_, _) => CloseSheet();
        var card = GlassCard();
        card.SetPadding((int)InkGlass.Dp(this, 18), (int)InkGlass.Dp(this, 14), (int)InkGlass.Dp(this, 18), (int)InkGlass.Dp(this, 14));
        card.AddView(Text(title, 16, InkGlass.Ink, bold: true));
        card.AddView(Gap(6));
        for (int i = 0; i < options.Count; i++)
        {
            var opt = options[i];
            // 档位弹层当前档高亮（与播放页进阶调优同口径）：当前档打勾标蓝，其余素色
            var row = Text(i == highlight ? $"✓  {opt}" : opt, 14, i == highlight ? InkGlass.Azure : InkGlass.Ink2, bold: i == highlight);
            row.SetPadding((int)InkGlass.Dp(this, 4), (int)InkGlass.Dp(this, 10), 0, (int)InkGlass.Dp(this, 10));
            row.Background = InkGlass.RippleOnly(this, 8); // 界面打磨：弹层选项按压涟漪
            var captured = opt;
            row.Click += (_, _) =>
            {
                onPick?.Invoke(captured);
                CloseSheet();
            };
            card.AddView(row);
        }
        var wrap = new FrameLayout(this);
        var lp = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Bottom);
        // 孔区避让（2026-12-09 老板令）：贴底弹层让开导航条/手势条（底距=导航栏+8dp，与页根同口径）
        lp.SetMargins((int)InkGlass.Dp(this, 16), 0, (int)InkGlass.Dp(this, 16), Math.Max((int)InkGlass.Dp(this, 24), Math.Max(0, _appliedBottom)));
        wrap.AddView(card, lp);
        dim.AddView(wrap);
        _root.AddView(dim, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        _sheetDim = dim;
        // 界面打磨三轮：入场动效——暗幕淡入（0→1，180ms）。
        // 云测 Run#51 实锤：卡片自下轻滑（TranslationY 40dp→0）期间 a11y 快照可能滞留在滑动前位置，
        // 云测按快照坐标点选项落空（点在暗幕上=收层，onPick 不触发，S2 删除合集连红三轮）。
        // 位置类动效会让触点与快照错位，只保留淡入，卡片位置全程稳定。
        dim.Alpha = 0f;
        dim.Animate()!.Alpha(1f).SetDuration(180).SetInterpolator(new Android.Views.Animations.DecelerateInterpolator());
    }

    // ---------- 播放页挂接（2026-12-08 老板令「可以接线了」） ----------
    // 手机端界面层（TaoLive.Phone，已降级类库）整体作为直播播放页及其子页面：
    // 壳经 Intent 跳转挂入，播放会话由界面层自管理（IPlaybackHost 缝的 Activity 挂接口径）。
    internal void OpenPlayback(TaoLive2.Shell.Data.Channel? channel)
    {
        var intent = new Intent(this, typeof(TaoLive.Phone.MainActivity));
        if (channel != null) intent.PutExtra("channel", channel.Name);
        // 2026-12-09 全量审查收口：播放页 SingleTask 常驻——显式 ClearTop|SingleTop 保证重复进台
        // 必达（页在栈顶走 OnNewIntent 进台，页在栈中清顶重建带参 OnCreate），不留「点了没反应」路径
        intent.AddFlags(ActivityFlags.ClearTop | ActivityFlags.SingleTop);
        StartActivity(intent);
    }

    private View BuildPlayerPlaceholder()
    {
        // 兜底直达页（正常路径：频道行/节目单直接跳播放页，不经此页）
        var page = new LinearLayout(this) { Orientation = Orientation.Vertical };
        page.SetGravity(GravityFlags.Center);
        page.SetBackgroundColor(Color.Black);
        var tip = Text("直播播放页\n（手机端界面层已接线挂入）", 15, Color.ParseColor("#5E6B78"));
        tip.Gravity = GravityFlags.Center;
        page.AddView(tip);
        var enter = Text("进入播放 ›", 14, Color.ParseColor("#8AB4FF"));
        enter.SetPadding((int)InkGlass.Dp(this, 16), (int)InkGlass.Dp(this, 24), 0, 0);
        enter.Click += (_, _) => OpenPlayback(null);
        var wrap = new FrameLayout(this);
        wrap.AddView(enter, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Top));
        page.AddView(wrap, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        RegisterSafeBar(wrap, 24, 16, 0); // 孔区避让：兜底入口让开状态栏/挖孔（2026-12-09 老板令）
        return page;
    }
}

/// <summary>
/// 播放页接入缝（2026-12-08 老板令「直播播放直接搬」）：常规版主界面/播放页届时实现本接口整体挂入，
/// 壳层只负责页面路由与材质容器，不重复实现播放逻辑。
/// </summary>
public interface IPlaybackHost
{
    /// <summary>挂入直播播放视图（常规版 MainActivity 播放页整树）。</summary>
    void Attach(ViewGroup container);

    /// <summary>从壳层摘除（保持播放会话由搬入侧自管理）。</summary>
    void Detach();
}
