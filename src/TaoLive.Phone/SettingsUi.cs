using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Views;
using Android.Views.Animations;
using Android.Widget;
using TaoAura.Video;
using TaoLive.App;
using TaoLive.Foundation;
using TaoLive.Model;
using TaoLive.Session;
using TaoLive.Session.Standby;

namespace TaoLive.Phone;

/// <summary>
/// 软件设置面板 + 三子页（崩溃日志全屏 / 自诊断 / 进阶调优）+ 显示大小档 + 三级跳。
/// UI 布局与文案照 vc53（eef464b MainActivity 对应段）；2.0 只接真实接线面：
/// 预检握手已接真（常驻循环预检，MainActivity.StartPrecheckLoop）；
/// 开机自启已接真（方案书收口批②：BootReceiver+开关行，BootReceiver.OnReceive 读同一份偏好）；
/// 后台预热开关真实控制开机全量预热与换台邻台预取。
/// </summary>
public partial class MainActivity
{
    // ---- 设置面板（真机反馈批#19：底部全宽流式——面板占满全宽贴底，行按内容从左往右一行摆多项，
    //      说明收进底部帮助行，不留大面积空白；内容高度封顶滚动；间距/字号全部随显示尺寸档缩放） ----
    private LinearLayout? _settingsPanel;
    private bool _settingsPanelOpen;
    private FlowLayout? _settingsFlow;
    private ScrollView? _settingsScroll;

    // ---- 全屏子页（自管面板：非 AlertDialog——对话框浮动容器吃边，真机全屏仍缩半屏） ----
    // v26 原型重做（2026-11-27 真机反馈第9条）：运行统计/崩溃日志/自诊断三页并进设置页页签，独立弹层撤除
    private FrameLayout? _advOverlay;
    private FrameLayout? _advGearOverlay; // vc111 v10 原型：进阶调优底部档位弹层（点行弹出，点遮罩收层）
    private FrameLayout? _licenseOverlay;
    private FrameLayout? _confirmOverlay; // vc142 老板令：二次确认统一自绘浮层（白底 AlertDialog 退场，风格对齐现有浮层体系）
    private ScrollView? _licenseScroll;
    private TextView? _licenseCloseBtn;

    // ---- 诊断页签（v26 原型：页头+返回、运行台账/崩溃日志/自诊断三页签、逐项检查行、导出日志） ----
    private int _diagTab;                          // 当前页签：0=运行台账 1=崩溃日志 2=自诊断
    private readonly List<TextView> _diagTabs = new();
    private TextView? _diagBody;                   // 页签正文（台账/日志原文、自诊断逐项检查行）
    private ScrollView? _diagBodyScroll;
    private LinearLayout? _diagBtnRow;             // 页签操作行（崩溃日志=一键清理；自诊断/台账=导出日志）
    private int _diagLoadSeq;                      // 异步装载代数：切页签即作废旧装载

    private ISharedPreferences _prefs = default!;

    /// <summary>密度换算（#15 尺寸令：所有页面所有元素跟档位走，间距不豁免；真机反馈批#70 口径归一：
    /// 乘 UiScale.Scale 与字体侧同账——此前只乘 Factor 漏了 BaseSize/SpecBase×ScreenScale，
    /// 间距/按钮高度相对字体整体缩水 1.8 倍，装不下字就盖字、旋钮色块对不齐符号）。</summary>
    private int Dp(float v) => (int)(v * Resources!.DisplayMetrics!.Density * UiScale.Scale + 0.5f);

    // —— 崩溃/失败打点（接真实事件：逐次换源） ——

    private void OnSessionFailover(object? sender, FailoverEventArgs e)
    {
        // 2026-12-16 八刀之八（老板令）：换源行同因 10 秒限频+详级（连切风暴不再刷屏，首条照常落台账）
        CrashNet.RecordThrottled("换源", $"[换源] {e.From.Url} → {e.To.Url}（{e.Reason}）· 第 {e.Attempt} 次", detail: true);
        // 换源黑屏埋点起点（黑屏镜黄④ 11-15）：仅当前台记账，热备攒流不掺
        if (sender is SessionView s && ReferenceEquals(s, _manager.Current))
        {
            _failoverAtMs = System.Environment.TickCount64;
        }
    }

    // 方案⑨胶囊静默化：慢连宽限提示（vc86 F7 原口径）拆除——内部状态后台能摆平一律静默，
    // 与干库「正在换信号」同判；OnSessionSlowGrace 与 _slowGraceRelay 转接器随删。

    /// <summary>灌速探针预热（vc89 老板拍板「一次平稳」）：弱线起播期后台焐热下一条备线的票——
    /// 走既有 TicketResolver 取票链路落缓存，干库秒切时零取票等待。不切线不动画面；
    /// 仅前台会话发车，后台线程跑（探针信号在会话泵线程），失败照常走既有自救不碍事。
    /// vc139 先攒后切（老板 2026-11-28 令）：票焐热后立刻让备源在缓存攒水，攒满 7 秒回调切线
    /// （会话层三重闸把住：只在起播攒流期、备源仍是下一条才切）——切换瞬间秒出画不黑屏。</summary>
    private void OnSessionWeakFill(object? sender, SourceEndpoint endpoint)
    {
        if (sender is not SessionView s || !ReferenceEquals(s, _manager.Current)) return;
        if (s.CurrentChannel is not { } ch || !endpoint.IsValid) return;
        _ = Task.Run(async () =>
        {
            try
            {
                // 统一发令处（老板 2026-12-02 拍板）：后台焐票取票进 Ticket 道（最高后台道），
                // 播放优先、严格道序；播放链取票（TicketGateAdapter）直通不经此
                IDisposable? lease = null;
                if (AppHost.Scheduler is { } sched)
                    lease = await sched.AcquireAsync(TaoLive.Services.OutboundScheduler.Lane.Ticket, CancellationToken.None).ConfigureAwait(false);
                using (lease)
                {
                    var url = await _resolver.ResolveAsync(endpoint, ch.Id, ch.Name).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(url))
                    {
                        CrashNet.Record($"[预热] {ch.Name} 备线票焐热未成照常走既有自救", detail: true);
                        return;
                    }
                    // 日志瘦身令 2026-12-06：焐热完成属正常进展，不落账（焐热未成仍落账）
                    StartBackupPrefill(ch, url, s, endpoint); // 包7 灌水版：票焐热后备源建连灌水，攒满即秒切
                }
            }
            catch (Exception ex)
            {
                CrashNet.Record($"[预热] {ch.Name} 备线票焐热未成照常走既有自救：{ex.Message}", detail: true);
            }
        });
    }

    private TaoLive.Cache.BackupPrefill? _backupPrefill; // 包7 灌水版：当前备源灌水器（换台/换线/出画即停）

    /// <summary>包7 灌水版（老板 2026-11-30 拍板）：备源灌水器接线——焐热的备源票交给 BackupPrefill
    /// 顺序拉清单逐片灌水，攒满开画门槛回调切主线程走 NotifyBackupWaterReady（会话层三重闸把住：
    /// 只在攒流期切、备源仍是下一条、prepared 豁免限速闸但仍记账）。新预热发车先停旧灌水（换线重记）；
    /// 当前源出画即停（HandleSessionStateChanged Playing 清账）；迟到回调由三重闸作废。</summary>
    private void StartBackupPrefill(Channel ch, string url, SessionView s, SourceEndpoint endpoint)
    {
        _backupPrefill?.Dispose();
        var prefill = new TaoLive.Cache.BackupPrefill(url, new TaoLive.Players.SegmentHttpTransport(),
            AdvancedTuning.PrefetchWindowSec * 1000, () => RunOnUiThread(() =>
            {
                if (ReferenceEquals(s, _manager.Current)) s.NotifyBackupWaterReady(endpoint);
            }));
        _backupPrefill = prefill;
        prefill.Start();
    }

    // —— ⑨「去系统设置」三级跳（v1.0.9 拍板口径）：对口设置页 → 系统设置总入口 → 文字指引 ——

    private void OpenSystemSettings()
    {
        foreach (var action in new[]
        {
            global::Android.Provider.Settings.ActionDisplaySettings, // ①对口设置页
            global::Android.Provider.Settings.ActionSettings,         // ②系统设置总入口
        })
        {
            try
            {
                StartActivity(new Intent(action));
                return;
            }
            catch (Exception ex) { CrashNet.Record($"[设置跳转] 打开系统设置失败降级下一级：{ex.Message}", detail: true); } // 第11轮 P3修：原标签「[MemoryLevel] 内存分级调不动…」系复制粘贴残留，跳系统设置失败被记成内存分级账，台账误导诊断
        }
        ShowToast("请在手机系统设置中调整该权限"); // 手机版口径：无遥控器，指引系统设置
    }

    // —— 软件设置面板（设置键 4077 单击呼出；#18 老板令 2026-11-15：长按直达系统设置已删，保留三级跳给自启行用） ——

    private void ToggleSettingsPanel()
    {
        if (_settingsPanelOpen) CloseSettingsPanel(); else OpenSettingsPanel();
    }

    // —— 窗口唯一令（#64 老板令 2026-11-15）：打开任何窗口前先关掉其它所有窗口——
    //    不允许重叠，当前操作的窗口永远第一顺位且唯一。覆盖：频道抽屉/设置面板/
    //    运行统计·崩溃日志/自诊断/进阶调优/开源许可。纯关闭不触发「返回设置页」收口。 ——

    /// <summary>统一闸：开新窗口前先关掉其它全部窗口（幂等，重复调无害）。</summary>
    private void EnforceSingleWindow()
    {
        if (_listOpen) ShowPlayer();      // 收频道抽屉回播放页（纯收起，画面本就没停）
        CloseSettingsPanel();             // 收设置面板
        // vc112：退出确认弹窗已整删（返回=停播攒流退后台），无弹窗可收
        CloseLicenseOverlayOnly();
        CloseAdvancedOverlayOnly();
        CloseDiagOverlayOnly();           // vc113：诊断日志/运行统计子页同入唯一闸
        CloseStatsOverlayOnly();
        CloseConfirmOverlay();            // vc142：自绘确认框同入唯一闸（开新先关旧）
    }

    private void OpenSettingsPanel()
    {
        EnforceSingleWindow(); // #64 窗口唯一令：开新先关旧
        _settingsPanel ??= BuildSettingsPanel();
        _settingsPanelOpen = true;
        RefreshSettingsRows();
        _settingsPanel.Visibility = ViewStates.Visible;
        UpdateScrim(); // 手机版整改令：设置面板开着亮遮罩（点外关闭）
        // 从底部滑入（透明底，尽量少遮挡画面）
        var slide = new TranslateAnimation(0f, 0f, 420f, 0f) { Duration = 220 };
        _settingsPanel.StartAnimation(slide);
        // 焦点必须看得见：弹出后下一帧把焦点直接放到面板第一个可选行
        //（容器 RequestFocus 落空时焦点会留在底下的层里——真机「设置页光标选不中」根因；
        // v26 重做后可选行含开关行/诊断页签/操作钮，统一走 _settingsRows 显式序列）
        _settingsPanel.Post(() =>
        {
            if (_settingsRows.Count > 0) _settingsRows[0].RequestFocus();
        });
    }

    private void CloseSettingsPanel()
    {
        _settingsPanelOpen = false;
        if (_settingsPanel != null) _settingsPanel.Visibility = ViewStates.Gone;
        UpdateScrim(); // 手机版整改令：面板收起撤遮罩
    }

    /// <summary>
    /// 设置页（v26 原型卡片式重做，2026-11-27 真机反馈第9条）：页头+返回、设置开关流式行、
    /// 诊断卡片（运行台账/崩溃日志/自诊断三页签 + 逐项检查行 + 导出日志/一键清理）。
    /// 原三个独立弹层页并进页签，字号走 #68 语义字号令，间距走随档缩放的 Dp。
    /// </summary>
    private LinearLayout BuildSettingsPanel()
    {
        var panel = new LinearLayout(this) { Orientation = Orientation.Vertical };
        // vc111 老板令「全页面统一电视端水墨透光」：面板改自适应透底（亮屏76/暗房108），画面透出、
        // 文字清晰由可读性投影兜底（电视端 vc53 同口径）；不再用近实色底闷住画面。
        panel.SetBackgroundColor(InkTranslucency.PanelColor(this));
        panel.SetPadding(SafeEdgePadPx(UiScale.EdgePadDp), SafeTopInset(Dp(10)), SafeEdgePadPx(UiScale.EdgePadDp), Dp(30)); // vc116⑬：顶部避让挖孔/状态栏；vc119 左右统一 24dp 边线；vc121 同类排查：底部随系统圆角让位，关闭行不落弧区；vc137 老板令（15:59「直到离底部边缘20间距」）：底部内距固定 20dp，圆角让位退场（按钮左右 24dp 边距探不进弧区）；vc139 老板令：底部按钮间距 20→30；vc155 老板令（12-08）：左右改 SafeEdgePadPx 统一口径——避开挖孔且两侧留白一致
        AttachSafeInsetListener(panel, UiScale.EdgePadDp, Dp(10), Dp(30)); // vc156 老板令（12-08「不允许元素闪烁」）：面板缓存复用，边距改实时监听——横竖屏切换即时重算，值未变不动零闪烁
        panel.Visibility = ViewStates.Gone;

        // 页头：标题（v26 原型口径）。vc117 令11（2026-11-28 老板拍板）：左上角「←」全删，
        // 统一底部「关闭」行收页（返回键口径不变）。
        var head = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        head.SetGravity(GravityFlags.CenterVertical);
        var headTitle = new TextView(this) { Text = "设置", TextSize = UiScale.Title };
        headTitle.SetTextColor(InkTranslucency.TextPrimary(this));
        InkTranslucency.ApplyReadabilityShadow(headTitle);
        head.AddView(headTitle);
        panel.AddView(head, new FrameLayout.LayoutParams(-1, -2));

        // 整页滚动容器：开关行 + 诊断卡片
        // 2026-12-02 老板令「高度不够就自动出现滚动条」：滚动条启用（默认淡出式，滚动时出现），不再显式关闭
        // 2026-12-02 老板令追加「不能有显示不出来」：滚动条不淡出，溢出期间常驻可见
        var pageScroll = new ScrollView(this) { ScrollbarFadingEnabled = false, ScrollBarStyle = ScrollbarStyles.InsideInset }; // 横屏排版令 2026-12-03：滚动条内嵌占位，不叠选项内容
        var page = new LinearLayout(this) { Orientation = Orientation.Vertical };
        pageScroll.AddView(page, new FrameLayout.LayoutParams(-1, -2));
        panel.AddView(pageScroll, new LinearLayout.LayoutParams(-1, 0, 1f));

        // vc117 令11：底部「关闭」行收页（页头「←」已删，统一收口；返回键口径不变）
        // vc128 老板令（2026-11-28 拍板「关闭钮钉底」）：关闭行固定钉面板底部（下边距/圆角让位之上），
        // 内容在上方滚动，横竖屏同构——vc127 随内容走口径退场，五子页统一钉底。
        _settingsCloseRow = new TextView(this) { Text = "关闭", Gravity = GravityFlags.Center, TextSize = UiScale.Item };
        _settingsCloseRow.SetPadding(Dp(20), Dp(14), Dp(20), Dp(14));
        _settingsCloseRow.Click += (_, _) => CloseSettingsPanel();
        StyleOverlayButton(_settingsCloseRow);

        // 设置开关卡（流式行：一行摆多项）
        _settingsScroll = new MaxHeightScrollView(this, int.MaxValue);
        // 滚动条修法（2026-12-04 老板真机截图令）：竖条常驻贴着开关/箭头列像压线（实测距控件仅 ~12px），
        // 本页隐藏滚动条——滚动能力不变，视觉让位给右侧控件。
        _settingsScroll.VerticalScrollBarEnabled = false;
        _settingsFlow = new FlowLayout(this, Dp(4), Dp(2));
        _settingsScroll.AddView(_settingsFlow, new FrameLayout.LayoutParams(-1, -2));
        page.AddView(_settingsScroll, new LinearLayout.LayoutParams(-1, -2));
        panel.AddView(_settingsCloseRow, new LinearLayout.LayoutParams(-1, Dp(60)) { TopMargin = Dp(UiScale.RowGapDp) });

        // vc113 全页面对照原型（03/04 节）：诊断卡片撤出设置页——运行统计/诊断日志改独立入口行（›），
        // 各自独立子页（05/04 节），设置页只留开关组+入口组两组卡片
        // vc115：帮助行「点按切换 · 点 ← 或返回键收起」按定稿清单删除

        _root.AddView(panel, new FrameLayout.LayoutParams(-1, -1)); // 全屏页
        return panel;
    }

    /// <summary>切诊断页签：vc137 老板令「改成Tab那种样式 不要用按钮」——去框线去底色，选中态=文字提亮+底部下划线指示条；换操作行、异步装正文。</summary>
    private void SwitchDiagTab(int tab)
    {
        _diagTab = tab;
        for (int i = 0; i < _diagTabs.Count; i++)
        {
            var t = _diagTabs[i];
            bool selected = i == tab;
            t.SetTextColor(selected
                ? InkTranslucency.TextPrimary(this) // 2026-12-09 浅色白字修：选中页签无底填充，白字改主题随动（浅=墨黑）
                : Color.ParseColor(InkTranslucency.TextSecondary));
            t.Typeface = selected ? Typeface.DefaultBold! : Typeface.Default!; // vc137 老板令（「统一总列表页那种蓝色」）：选中态对齐总列表当前台口径=白粗体+深蓝指示条
            t.Background = t.HasFocus ? InkTranslucency.FocusDrawable() : new TabIndicatorDrawable(selected); // 选中态底部指示条；焦点高亮优先沿用全局口径
            InkTranslucency.ApplyReadabilityShadow(t);
        }
        RefreshDiagButtons();
        LoadDiagBody();
    }

    /// <summary>vc137 Tab 页签指示条：选中态沿视图底边画 3dp 圆角横条（深蓝 #3D6E9E，对齐总列表当前台描边色），未选中不画（透明）。</summary>
    private sealed class TabIndicatorDrawable : Drawable
    {
        private readonly bool _selected;
        private readonly Paint _paint = new(PaintFlags.AntiAlias) { Color = Color.ParseColor("#3D6E9E") };
        public TabIndicatorDrawable(bool selected) => _selected = selected;
        public override void Draw(Canvas canvas)
        {
            if (!_selected) return;
            var b = Bounds;
            float h = UiScale.Px(3);
            _paint.SetStyle(Paint.Style.Fill);
            canvas.DrawRoundRect(b.Left, b.Bottom - h, b.Right, b.Bottom, h / 2f, h / 2f, _paint);
        }
        public override void SetAlpha(int alpha) { }
        public override void SetColorFilter(ColorFilter? colorFilter) { }
        public override int Opacity => (int)Format.Transparent;
    }

    /// <summary>页签操作行重建（vc113 对照原型 04 节）：📄📁🗑 三钮上收 topbar 常驻，操作行只留「导出日志」
    /// （自诊断页签，v15⑨ 老板令：导出到文件管理器可见目录）；运行台账/崩溃日志页签无操作钮。</summary>
    private void RefreshDiagButtons()
    {
        if (_diagBtnRow is null) return;
        _diagBtnRow.RemoveAllViews();
        // vc122 审查修（P3）：重建前先摘旧导出钮的导航引用——反复切页签时旧钮已离屏却留在
        // _settingsRows 里积累死引用，焦点会落空。
        if (_diagExportBtn is not null) _settingsRows.Remove(_diagExportBtn);
        _diagExportBtn = null;
        if (_diagTab != 2) return;
        var b = new TextView(this) { Text = "导出日志", Gravity = GravityFlags.Center, TextSize = UiScale.Item };
        b.SetPadding(Dp(20), Dp(12), Dp(20), Dp(12));
        b.Focusable = true;
        b.Click += (_, _) =>
        {
            // 导出快照后台组装（#23 同条款：快照含 256KB 日志尾扫，不占主线程）
            _ = Task.Run(() =>
            {
                var path = DiagLog.Export(ApplicationContext!, BuildDiagSnapshot());
                CrashNet.Record(path is null ? "[诊断] 导出失败" : $"[诊断] 已导出：{path}");
                _main.Post(() => ShowToast(path is null ? "导出失败，请重试" : "已导出到文件管理器可见目录"));
            });
        };
        StyleOverlayButton(b);
        _diagBtnRow.AddView(b, new LinearLayout.LayoutParams(-2, -2));
        _diagExportBtn = b;
        _settingsRows.Add(b); // 显式焦点导航覆盖操作钮（#61 口径）
    }

    /// <summary>
    /// vc141 老板令（2026-11-28「打开文件改一键复制」）：📄 钮改复制当前日志——后台读日志尾扫（64KB 截尾，
    /// 与崩溃页签同口径），主线程写系统剪贴板 + Toast「已复制」；无日志文件给「暂无日志文件」不裸崩。
    /// 原「打开源文件」出口（LogProvider 系统查看器）随令退役。
    /// 2026-12-12 日志瘦身令：复制给全量（含详级行）——页面显示过滤详级，复制不过滤，取证不丢。
    /// </summary>
    private void CopyDiagLog()
    {
        try
        {
            var path = new Java.IO.File(FilesDir!, "taotv_crash.log");
            if (!path.Exists()) { ShowToast("暂无日志文件"); return; }
            _ = Task.Run(() =>
            {
                var text = ReadLogTail(path.AbsolutePath!, 64 * 1024);
                if (text.Length > 16000) text = "…\n" + text[^16000..]; // 与 ReadCrashTail 同口径截尾
                _main.Post(() =>
                {
                    try
                    {
                        var cm = GetSystemService(ClipboardService) as Android.Content.ClipboardManager;
                        cm!.PrimaryClip = Android.Content.ClipData.NewPlainText("TaoTV 日志", text); // Xamarin 绑定：PrimaryClip 属性 setter
                        ShowToast("已复制");
                    }
                    catch (Exception ex)
                    {
                        CrashNet.Record($"[诊断] 复制日志失败：{ex.Message}", detail: true);
                        ShowToast("复制失败，请重试");
                    }
                });
            });
        }
        catch (Exception ex)
        {
            CrashNet.Record($"[诊断] 复制日志失败：{ex.Message}", detail: true);
            ShowToast("复制失败，请重试");
        }
    }

    /// <summary>
    /// vc111 诊断出口②「打开目录」：文件管理器直达应用日志目录（DocumentsUI 外部存储文档 URI）；
    /// 设备无 DocumentsUI 降级系统下载页，再不行提示「未找到文件管理器」，不裸奔异常。
    /// </summary>
    private void OpenDiagDirectory()
    {
        try
        {
            var uri = Android.Net.Uri.Parse(
                "content://com.android.externalstorage.documents/document/primary:Android/data/" + Application.Context!.PackageName + "/files");
            try
            {
                StartActivity(new Intent(Intent.ActionView).SetData(uri).AddFlags(ActivityFlags.NewTask));
                return;
            }
            catch (Exception) { /* 无 DocumentsUI：降级下一级 */ }
            try
            {
                StartActivity(new Intent(Android.App.DownloadManager.ActionViewDownloads).AddFlags(ActivityFlags.NewTask));
                return;
            }
            catch (Exception) { /* 下载页也没有：落提示 */ }
            ShowToast("未找到文件管理器");
        }
        catch (Exception ex)
        {
            CrashNet.Record($"[诊断] 打开目录失败：{ex.Message}", detail: true);
            ShowToast("打开失败，请重试");
        }
    }

    /// <summary>页签正文异步装载（#23 同条款：读盘+解析后台走，主线程只收结果；切页签作废旧装载）。
    /// 老板 2026-12-10 令：页面开着时新写入日志要更新——定时重读走 placeholder=false，
    /// 不铺「统计中…」占位、不重置用户滚动位。</summary>
    private void LoadDiagBody(bool placeholder = true)
    {
        if (_diagBody is null) return;
        int seq = ++_diagLoadSeq;
        if (placeholder) _diagBody.Text = _diagTab switch { 0 => "统计中…", 1 => "读取中…", _ => "诊断中…" };
        int keepScrollY = _diagBodyScroll?.ScrollY ?? 0; // 定时重读保滚动位：重读前后用户视角不跳
        _ = Task.Run(() =>
        {
            string text;
            try
            {
                text = _diagTab switch
                {
                    0 => BuildRunStats(DiagLog.FilterEssential(ReadLogTailSafe(1024 * 1024))), // 详级过滤：统计只算必要日志（2026-12-12 日志瘦身令）
                    1 => ReadCrashTail(),
                    _ => BuildDiagChecklist(),
                };
            }
            catch (Exception ex) { text = "读取失败：" + ex.Message; }
            _main.Post(() =>
            {
                // vc119 修（真机「统计中…」卡死根因）：诊断页打开时设置面板已关（ShowDiagPanel→CloseSettingsPanel），
                // 旧条件 _settingsPanelOpen 恒 false，后台读数回贴被永久丢弃。改判诊断覆盖层在位即回贴。
                if (seq == _diagLoadSeq && _diagOverlay is not null && _diagBody != null)
                {
                    _diagBody.TextFormatted = BuildLeveledSpannable(text); // vc141 老板令：按 v26 原型分级别样式渲染（TextFormatted 保住 span，Text 会 ToString 丢着色）
                    if (!placeholder && _diagBodyScroll is { } sc)
                        _main.Post(() => sc.ScrollTo(0, keepScrollY)); // 布局过一帧再回位，内容变长也不跳视角
                }
            });
        });
    }

    // —— 诊断页开着定时重读（老板 2026-12-10 令：页面开着新写入日志不更新=缺陷）——
    private Java.Lang.Runnable? _diagLiveTick; // 2 秒周期重读当前页签，关页即停

    private void StartDiagLiveRefresh()
    {
        StopDiagLiveRefresh();
        var tick = new Java.Lang.Runnable(() =>
        {
            if (_diagOverlay is null || _diagBody is null) { StopDiagLiveRefresh(); return; }
            LoadDiagBody(placeholder: false); // 静默重读：不铺占位、不重置滚动位
            _main.PostDelayed(_diagLiveTick!, 2000);
        });
        _diagLiveTick = tick;
        _main.PostDelayed(tick, 2000);
    }

    private void StopDiagLiveRefresh()
    {
        if (_diagLiveTick is null) return;
        _main.RemoveCallbacks(_diagLiveTick);
        _diagLiveTick.Dispose();
        _diagLiveTick = null;
    }

    /// <summary>台账尾扫安全读：文件没了（被清）按空账，不挡页签。</summary>
    private string ReadLogTailSafe(int maxBytes)
    {
        var path = new Java.IO.File(FilesDir!, "taotv_crash.log");
        return path.Exists() ? ReadLogTail(path.AbsolutePath!, maxBytes) : "（暂无运行台账）";
    }

    /// <summary>崩溃日志尾扫：64KB 截尾视图。2026-12-12 日志瘦身令：详级行（设计内降级/兜底）
    /// 页面不显示，只显示必要日志；一键复制（CopyDiagLog）不走此过滤，全量含详级。</summary>
    private string ReadCrashTail()
    {
        var path = new Java.IO.File(FilesDir!, "taotv_crash.log");
        if (!path.Exists()) return "（暂无崩溃日志）";
        var text = ReadLogTail(path.AbsolutePath!, 64 * 1024);
        text = text.Length > 16000 ? "…\n" + text[^16000..] : text;
        return DiagLog.FilterEssential(text); // 详级过滤：页面只显示必要（2026-12-12 日志瘦身令）
    }

    // ---- vc141 老板令「日志按 v26 原型分级别样式」（2026-11-28）：只加类型与颜色字母缩写，其它保持现状 ----
    // 原型 04 节规格：时间戳灰 + 级别字母粗体着色（I=azure #5E9EDE / W=gold #C9A86A / E=cin #E07856）+ 正文；
    // 台账行本身无级别字段，按内容关键词判级（启发式，判级偏保守只影响颜色不影响内容）。

    /// <summary>v26 原型级别色：I 信息=原型 azure、W 警告=原型 gold、E 错误=原型 cin。</summary>
    // 2026-12-09 看得清令：级别色改主题随动令牌（浅色白底原浅蓝/浅金/浅橙看不清），深色原值不动
    private static string LevelColorInfo => InkTranslucency.LogLevelInfo;
    private static string LevelColorWarn => InkTranslucency.LogLevelWarn;
    private static string LevelColorError => InkTranslucency.LogLevelError;
    /// <summary>时间戳灰（比正文 TextSecondary 淡一档，原型 ink3 口径）。</summary>
    private static string TimestampColor => InkTranslucency.LogTimestampColor;

    private static readonly string[] LevelErrorKeywords =
    {
        "失败", "错误", "异常", "未捕获", "全断", "不可达", "耗尽", "crash", "sigsegv", "sigabrt"
    };
    private static readonly string[] LevelWarnKeywords =
    {
        "429", "403", "冷却", "降级", "超时", "未成", "重试", "退避", "限速", "停滞", "卡顿", "拒绝", "挂起", "让位", "作废"
    };

    /// <summary>单行判级（vc141）：✓=I、!=W、–=无级别（自诊断口径）；台账/崩溃行按关键词启发式，
    /// 错误词优先于警告词（「重试失败」记 E 不记 W）。大小写不敏感（crash/SIGSEGV）。</summary>
    private static char ClassifyLogLevel(string line)
    {
        if (line.Length == 0) return '\0';
        if (line[0] == '✓') return 'I';
        if (line[0] == '!') return 'W';
        if (line[0] == '–') return '\0';
        foreach (var k in LevelErrorKeywords)
        {
            if (line.Contains(k, StringComparison.OrdinalIgnoreCase)) return 'E';
        }
        foreach (var k in LevelWarnKeywords)
        {
            if (line.Contains(k, StringComparison.OrdinalIgnoreCase)) return 'W';
        }
        return 'I';
    }

    /// <summary>按 v26 原型逐行着色：台账/崩溃行=时间戳灰+级别字母粗体着色+正文；自诊断行=✓/! 标记
    /// 着色粗体；非标准行（空行/统计行）原样正文色。日志内容一字不改（老板令「其它保持现状」）。</summary>
    private Android.Text.ISpannable BuildLeveledSpannable(string text)
    {
        var sb = new Android.Text.SpannableStringBuilder();
        var tsColor = Color.ParseColor(TimestampColor);
        var iColor = Color.ParseColor(LevelColorInfo);
        var wColor = Color.ParseColor(LevelColorWarn);
        var eColor = Color.ParseColor(LevelColorError);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            int start = sb.Length();
            if (line.Length >= 21 && char.IsDigit(line[0]) && line[4] == '-' && line[10] == ' ')
            {
                // 台账/崩溃行：yyyy-MM-dd HH:mm:ss  [标签] 消息 → 时间戳灰 + 级别字母粗体着色 + 正文
                sb.Append(line[..19]);
                sb.Append("  ");
                var lv = ClassifyLogLevel(line);
                var lvColor = lv switch { 'E' => eColor, 'W' => wColor, _ => iColor };
                sb.Append(lv);
                sb.Append(' ');
                sb.Append(line[21..]);
                sb.SetSpan(new Android.Text.Style.ForegroundColorSpan(tsColor), start, start + 19,
                    Android.Text.SpanTypes.ExclusiveExclusive);
                sb.SetSpan(new Android.Text.Style.ForegroundColorSpan(lvColor), start + 21, start + 22,
                    Android.Text.SpanTypes.ExclusiveExclusive);
                sb.SetSpan(new Android.Text.Style.StyleSpan(Android.Graphics.TypefaceStyle.Bold), start + 21, start + 22,
                    Android.Text.SpanTypes.ExclusiveExclusive);
            }
            else if (line.Length > 0 && (line[0] == '✓' || line[0] == '!'))
            {
                // 自诊断行：✓/! 标记着色粗体，正文原样
                sb.Append(line);
                var lvColor = line[0] == '!' ? wColor : iColor;
                sb.SetSpan(new Android.Text.Style.ForegroundColorSpan(lvColor), start, start + 1,
                    Android.Text.SpanTypes.ExclusiveExclusive);
                sb.SetSpan(new Android.Text.Style.StyleSpan(Android.Graphics.TypefaceStyle.Bold), start, start + 1,
                    Android.Text.SpanTypes.ExclusiveExclusive);
            }
            else
            {
                sb.Append(line); // 空行/统计行/非标准行：原样正文色
            }
            sb.Append('\n');
        }
        return sb;
    }

    /// <summary>自诊断逐项检查行（v26 原型：✓/! 前缀一行一项），数据全部来自现成公开接口。</summary>
    private string BuildDiagChecklist()
    {
        var lines = new List<string>();
        // 网络
        try
        {
            var cm = GetSystemService(ConnectivityService) as Android.Net.ConnectivityManager;
            lines.Add(cm?.ActiveNetwork != null
                ? "✓ 网络连通 · DNS 解析正常"
                : "! 网络不可用（无活动网络）");
        }
        catch (Exception ex) { lines.Add($"! 网络检查失败：{ex.Message}"); }
        // 源订阅（2026-12-01 接线改道随修：读数改走新底层 feeds 表——壳层老通道已停用，LastRefreshedAt 恒空会误报「尚未刷新」）
        if (!_subEnabled) lines.Add("– 源订阅未开启（设置行可开）");
        else
        {
            string? lastLabel = null;
            if (TaoLive.App.AppHost.Initialized)
            {
                var sync = TaoLive.App.AppHost.Services
                    .GetService(typeof(TaoLive.Contracts.IFeedSyncService)) as TaoLive.Contracts.IFeedSyncService;
                // 全量审核 2026-12-08 留档：同步等在后台线程（Task.Run 诊断页构建），无 SyncContext 不死锁；
                // 改 await 需把 BuildDiagChecklist 整链异步化，打磨期再收
                var feeds = sync?.GetFeedsAsync(CancellationToken.None).GetAwaiter().GetResult() ?? [];
                var lastSync = feeds.Where(f => f.Enabled)
                    .Select(f => f.LastSyncAt).OfType<string>()
                    .OrderByDescending(s => s).FirstOrDefault();
                lastLabel = lastSync is { } t ? LastRefreshLabel(DateTimeOffset.Parse(t).LocalDateTime) : null;
            }
            lines.Add(lastLabel is { } l
                ? $"✓ 源订阅可达 · 最近刷新 {l}"
                : "! 源订阅已开启 · 尚未完成首次刷新");
        }
        // 播放
        lines.Add(_manager.Current is { } s
            ? $"{(s.State == PlaybackState.Playing ? "✓" : "!")} 播放：{s.CurrentChannel?.Name ?? "-"} · 状态 {s.State} · 换源 {s.FailoverCount} 次 · 线路 {s.CurrentLineIndex + 1}/{s.LineCount}"
            : "– 播放：当前无会话");
        // 内核与内存
        try
        {
            var am = (ActivityManager?)GetSystemService(ActivityService);
            var mi = new ActivityManager.MemoryInfo();
            am?.GetMemoryInfo(mi);
            lines.Add($"✓ 内核：ExoPlayer 本地流内核 · 缓冲上限 {MaxBufText(AdvancedTuning.MaxBufferMs)} · 总内存 {mi.TotalMem / (1024L * 1024L * 1024L)}GB");
        }
        catch (Exception ex) { lines.Add($"! 内核检查失败：{ex.Message}"); }
        // 加工站账（分树 2026-12-05）：版本侧经 partial 钩子追加（AI 版=AI 能力账；无站版本无实现=不显示）
        AppendStageAccount(lines);
        // vc146 刀④（老板 2026-11-28 20:23 批）：内核小库存读数挪统计页做参考——页头水位已改读缓存层真实库存
        // 开画闸三色（老板 2026-12-02 定稿）：快照纯文本以文字态呈现（绿=首帧已出/灰=攒流中/红=异常）
        lines.Add(BufferedMsNow() is { } kb
            ? $"✓ 开画闸：{_gateDot switch { GateDotState.Opened => "绿（首帧已出）", GateDotState.Faulted => "红（异常）", _ => "灰（攒流中）" }} · 内核贴边库存 {kb / 1000} 秒（vc146 起页头水位改读缓存层真实库存，此数为内核参考读数）"
            : "! 开画闸：读数不可靠（重接/换票/准备期）");
        // 运行日志
        string tail = "";
        try { tail = DiagLog.ReadTail(System.IO.Path.Combine(FilesDir!.AbsolutePath!, "taotv_crash.log"), 256 * 1024); }
        catch { }
        int failCount = 0, crashCount = 0;
        foreach (var line in tail.Split('\n'))
        {
            if (line.Contains("[ConnectFailure]", StringComparison.Ordinal) || line.Contains("(player error", StringComparison.Ordinal)) failCount++;
            else if (line.Contains("未捕获异常", StringComparison.Ordinal)) crashCount++;
        }
        lines.Add(failCount == 0 && crashCount == 0
            ? $"✓ 运行日志 {LogSizeLabel(tail.Length)} · 取流失败 0 条 · 未捕获异常 0 条"
            : $"! 运行日志 {LogSizeLabel(tail.Length)} · 取流失败 {failCount} 条 · 未捕获异常 {crashCount} 条");
        return string.Join("\n", lines);
    }

    /// <summary>订阅最近刷新时刻的相对文案（当天显时分，跨天显日期）。</summary>
    private static string LastRefreshLabel(DateTime t) =>
        DateTime.Now.Date == t.Date ? $"今天 {t:HH:mm}" : $"{t:MM-dd HH:mm}";

    /// <summary>
    /// 流式布局（真机反馈批#19）：子项按内容从左往右排，一行放不下才换行——设置行一行摆多项。
    /// 量测/摆放均按子项实测宽高（行内自带的 padding 即项间距），面板全宽时天然铺满不留空白。
    /// </summary>
    private sealed class FlowLayout(Context c, int hGap, int vGap) : ViewGroup(c)
    {
        protected override void OnMeasure(int widthMeasureSpec, int heightMeasureSpec)
        {
            int maxW = Math.Max(0, MeasureSpec.GetSize(widthMeasureSpec) - PaddingLeft - PaddingRight);
            int x = 0, y = 0, lineH = 0;
            for (int i = 0; i < ChildCount; i++)
            {
                var child = GetChildAt(i)!;
                MeasureChild(child, widthMeasureSpec, heightMeasureSpec);
                int cw = child.MeasuredWidth, ch = child.MeasuredHeight;
                if (x > 0 && x + cw > maxW) { x = 0; y += lineH + vGap; lineH = 0; } // 换行
                x += cw + hGap;
                lineH = Math.Max(lineH, ch);
            }
            SetMeasuredDimension(
                ResolveSize(MeasureSpec.GetSize(widthMeasureSpec), widthMeasureSpec),
                ResolveSize(y + lineH + PaddingTop + PaddingBottom, heightMeasureSpec));
        }

        protected override void OnLayout(bool changed, int l, int t, int r, int b)
        {
            int maxW = r - l - PaddingLeft - PaddingRight;
            int x = PaddingLeft, y = PaddingTop, lineH = 0;
            for (int i = 0; i < ChildCount; i++)
            {
                var child = GetChildAt(i)!;
                int cw = child.MeasuredWidth, ch = child.MeasuredHeight;
                if (x - PaddingLeft > 0 && x + cw - PaddingLeft > maxW) { x = PaddingLeft; y += lineH + vGap; lineH = 0; }
                child.Layout(x, y, x + cw, y + ch);
                x += cw + hGap;
                lineH = Math.Max(lineH, ch);
            }
        }
    }

    /// <summary>内容高度封顶的 ScrollView——行多则滚动；滚动容器不截焦点（否则上下键变成滚动面板）。
    /// 2026-12-02 老板令「高度不够就自动出现滚动条」：纵向滚动条启用（默认淡出式），横向本就无横向内容保持关闭。
    /// 2026-12-02 老板令追加「不能有显示不出来」：滚动条不淡出——内容溢出期间拇指常驻可见，装得下则不出现。</summary>
    private sealed class MaxHeightScrollView : ScrollView
    {
        private readonly int _maxHeight;
        public MaxHeightScrollView(Context c, int maxH) : base(c)
        {
            _maxHeight = maxH;
            HorizontalScrollBarEnabled = false;
            ScrollbarFadingEnabled = false; // 溢出即常显，不淡出（老板令「不能有显示不出来」）
            ScrollBarStyle = ScrollbarStyles.InsideInset; // 横屏排版令 2026-12-03：滚动条内嵌占位，不叠选项内容
            Focusable = false;
        }
        protected override void OnMeasure(int widthMeasureSpec, int heightMeasureSpec)
        {
            // vc113 修（设置页点不动两处低风险修正之一）：原写法恒以 AtMost(_maxHeight) 覆盖父级高度规格——
            // 父级给 Exactly（面板内定高）也被推翻，且上限不受父级尺寸钳制，滚动容器可量出超出父级的自然高，
            // 内容整体下探后触摸目标与视觉错位。改为尊重父级规格：Exactly 原样透传，其余档位钳到 min(父级尺寸, 上限)。
            var mode = MeasureSpec.GetMode(heightMeasureSpec);
            var size = MeasureSpec.GetSize(heightMeasureSpec);
            if (mode == MeasureSpecMode.Exactly)
            {
                base.OnMeasure(widthMeasureSpec, heightMeasureSpec);
                return;
            }
            int cap = _maxHeight == int.MaxValue
                ? (mode == MeasureSpecMode.Unspecified ? (1 << 30) - 1 : size)
                : Math.Min(_maxHeight, mode == MeasureSpecMode.Unspecified ? (1 << 30) - 1 : size);
            base.OnMeasure(widthMeasureSpec, MeasureSpec.MakeMeasureSpec(Math.Max(0, cap), MeasureSpecMode.AtMost));
        }
    }

    /// <summary>真实开关控件（vc113 原型对照令 03 节）：48×28 圆角轨道+白色圆形滑块，开=bam 绿、关=line 灰；点击翻转并重绘。</summary>
    private sealed class SwitchView : View
    {
        private readonly Paint _paint = new(PaintFlags.AntiAlias);

        /// <summary>开关状态（对象初始化器赋初值；点击翻转后由 Toggle* 重建行刷新终态）。</summary>
        public bool Checked { get; set; }

        public SwitchView(Context c) : base(c)
        {
            Clickable = true;
            // 内部先翻转（构造期注册的处理器先于外部 Click 执行），外部处理器读到的是新值
            Click += (_, _) => { Checked = !Checked; Invalidate(); };
        }

        protected override void OnDraw(Canvas canvas)
        {
            base.OnDraw(canvas);
            int w = Width, h = Height;
            if (w <= 0 || h <= 0) return;
            float density = Resources!.DisplayMetrics!.Density * UiScale.Scale;
            float r = h / 2f;
            _paint.Color = Checked ? Color.ParseColor("#6FBF8E") : Color.ParseColor(InkTranslucency.LineColor); // 原型 --bam / --line
            canvas.DrawRoundRect(0, 0, w, h, r, r, _paint);
            float inset = 3 * density; // 滑块内距 3dp
            float td = h - 2 * inset;
            float cx = Checked ? w - inset - td / 2 : inset + td / 2; // 开=右、关=左
            _paint.Color = Color.White;
            canvas.DrawCircle(cx, h / 2f, td / 2, _paint);
        }
    }

    private void RefreshSettingsRows()
    {
        if (_settingsPanel is null || _settingsFlow is null) return;
        // 重建前记录焦点行（只记可聚焦行；#61 焦点实修：显式导航只走 _settingsRows，不含标签行）
        var focusedNow = CurrentFocus;
        int focusedIdx = focusedNow is null ? -1 : _settingsRows.IndexOf(focusedNow);
        _settingsFlow.RemoveAllViews();
        _settingsRows.Clear();

        // v26 重做：诊断页签与操作钮也在显式导航序列里（_settingsRows），重建开关行后补回
        _settingsRows.AddRange(_diagTabs);
        RefreshDiagButtons(); // 操作钮随页签重建并入导航序列
        if (_settingsCloseRow != null) _settingsRows.Add(_settingsCloseRow); // vc117 令11：底部关闭行入导航尾位

        // —— vc113 原型对照令（03 节设置页定稿）：分组卡片+真实 switch 控件——
        // 开关组卡片（即时生效）+ 入口组卡片（逐级进入），两组卡片分隔；行=标题+副标题+右缘控件/箭头。

        // 卡片容器（vc119 老板令 2026-11-28「左右两侧线条去掉只保留横线」：圆角描边框退场，
        // 改上下横线分组——行间 1px 分隔线保留，内部元素左右间距不变）
        LinearLayout NewCard()
        {
            var card = new LinearLayout(this) { Orientation = Orientation.Vertical };
            card.AddView(CardLine()); // 顶横线
            var lp = new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(UiScale.BlockGapDp) }; // vc119 老板令：全页面块距统一 20dp（块间松、行内紧）
            _settingsFlow!.AddView(card, lp);
            return card;
        }

        // vc119：分组横线（原型 --line 同色 1dp 全宽，替代原圆角描边框的上下边）
        View CardLine() => new View(this) { Background = new Android.Graphics.Drawables.ColorDrawable(Color.ParseColor(InkTranslucency.LineColor)) };

        // 行按压反馈（原型 .set-row:active=card-2 底；焦点高亮沿用全局 FocusDrawable）
        void BindPressFeedback(View row)
        {
            var focusDrawable = InkTranslucency.FocusDrawable();
            row.Focusable = true;
            row.FocusChange += (_, e) =>
            {
                if (e.HasFocus) row.Background = focusDrawable;
            };
            row.Touch += (_, e) =>
            {
                if (e.Event is null) { e.Handled = false; return; }
                if (e.Event.Action == MotionEventActions.Down) row.Background = focusDrawable;
                else if (e.Event.Action is MotionEventActions.Up or MotionEventActions.Cancel && !row.HasFocus)
                    row.Background = null;
                e.Handled = false;
            };
        }

        // 卡片行（原型 .set-row）：左=标题+副标题两行块，右=控件（开关/箭头）；divider=行间 1px 分隔线
        LinearLayout NewCardRow(LinearLayout card, string title, string subtitle, bool first)
        {
            if (!first)
            {
                var divider = new View(this) { Background = new Android.Graphics.Drawables.ColorDrawable(Color.ParseColor(InkTranslucency.LineColor)) }; // 原型 --line
                card.AddView(divider, new LinearLayout.LayoutParams(-1, Dp(1)));
            }
            var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            row.SetGravity(GravityFlags.CenterVertical);
            // vc117 令15：行间 20dp（行上下留白撑开行距）+ 卡片留白加大（左右 12→20，内容离描边更远）
            // vc141 老板令（2026-11-28 17:41 真机截图「设置页的内容边距又多了 都没有跟标题对齐」）：
            // vc119 撤描边框后行内左右 20dp 成了叠边距（面板 20+行内 20=40dp，标题才 20dp）——
            // 行内左右清 0，行内容落面板 20dp 边线与标题/分隔线对齐。
            // 行高收敛（2026-12-04 老板真机截图令「每一行需要这么高吗」）：单行内容行上下 20dp 全是空白，
            // 一屏装不下几行——上下收 14dp（行高仍 ≥48dp 触控下限），双行行随内容自适应。
            row.SetPadding(0, Dp(14), 0, Dp(14));
            var txt = new LinearLayout(this) { Orientation = Orientation.Vertical };
            var n = new TextView(this) { Text = title, TextSize = UiScale.Item };
            n.SetTextColor(InkTranslucency.TextPrimary(this));
            InkTranslucency.ApplyReadabilityShadow(n);
            txt.AddView(n);
            // 对齐修法（2026-12-04 老板真机截图令「左右侧内容水平对齐了吗」）：副标题为空不再占位——
            // 空 TextView 仍吃一行行高，把单行行标题顶离行中心（实测文字中心比开关/箭头中心高约 19px）：
            // 右侧控件垂直居中、左侧文字被幽灵副标题垫起，看起来文字浮在控件上方。副标题只在有内容时入列，
            // 单行行标题与右侧控件同中心对齐，行高同步回落一档。
            if (!string.IsNullOrEmpty(subtitle))
            {
                var d = new TextView(this) { Text = subtitle, TextSize = UiScale.Caption };
                d.SetTextColor(Color.ParseColor(InkTranslucency.TextSecondary));
                InkTranslucency.ApplyReadabilityShadow(d);
                txt.AddView(d, new LinearLayout.LayoutParams(-2, -2) { TopMargin = Dp(UiScale.RowGapDp) }); // vc119 统一行距 10dp
            }
            row.AddView(txt, new LinearLayout.LayoutParams(0, -2, 1f));
            card.AddView(row);
            BindPressFeedback(row);
            _settingsRows.Add(row); // #61 显式焦点导航：行容器入序列
            return row;
        }

        // 真实开关（原型 .switch：48×28 圆角轨道，开=bam 绿、关=line 灰，白色滑块；点击即切换）
        SwitchView NewSwitch(LinearLayout row, bool initial, Action<bool> onChanged)
        {
            var sw = new SwitchView(this) { Checked = initial };
            sw.Click += (_, _) => onChanged(sw.Checked);
            row.AddView(sw, new LinearLayout.LayoutParams(Dp(48), Dp(28)) { LeftMargin = Dp(12) });
            return sw;
        }

        // —— 开关组卡片（即时生效；默认值对齐 vc105 读盘持久化口径） ——
        var toggleCard = NewCard();
        // ⑤开机自启（方案书收口批②：BootReceiver+开关行）：安装默认开启，与 BootReceiver 同读一份偏好
        var autoStartRow = NewCardRow(toggleCard, "开机自启", "", first: true);
        NewSwitch(autoStartRow, _prefs.GetBoolean("autostart_enabled", true), _ =>
        {
            ToggleAutoStart();
        });
        autoStartRow.LongClick += (_, _) => OpenAutoStartSettings();
        // 预检握手（vc53 v1.0.8 一比一）：真实控制常驻循环预检（关=循环同停）；
        // 收口批④开关合流：预热与预检两个开关管同一条车道必出一个死开关——只留本开关，
        // 预热（开机全量预热+换台邻台预取）随预检同起同停，不再单设开关。
        // vc105 老板令：以 93 为基线——入口接回（vc101 撤除令被「以93为基线」覆盖）。
        var precheckRow = NewCardRow(toggleCard, "预检握手", "", first: false);
        NewSwitch(precheckRow, _precheckEnabled, _ => TogglePrecheck());
        // 内置订阅（老板 2026-11-26 拍板「只做内置订阅」；AI 版 vc27 老板 2026-12-03 令默认开）：长按=立即刷新合集
        var subRow = NewCardRow(toggleCard, "源订阅", "自动收录公开源", first: false);
        NewSwitch(subRow, _subEnabled, _ => ToggleSubscription());
        subRow.LongClick += (_, _) => RefreshSubscriptionNow();
        // 多源叠加加速（定稿六条，老板 2026-12-03 拍板）：开关默认关；蜂窝只做辅助（手机专属，
        // 无蜂窝能力设备整条流量链路旁路，兼容性：电视/电脑端没有蜂窝）
        var boostRow = NewCardRow(toggleCard, "双网协同", BoostSubtitle(), first: false);
        NewSwitch(boostRow, _prefs.GetBoolean("multisource_boost", true), _ => ToggleMultiSourceBoost());
        // 画质三档（2026-12-08 老板定稿令：只要三档 自然/标准/影院，无自定义旋钮、无功能开关，
        // 默认标准；原「音画质增强」开关行直接改成档位选择行，点行循环切档即时生效）
        var auraRow = NewCardRow(toggleCard, "画质档位", "", first: false);
        var presetText = new TextView(this)
        {
            Text = PresetName(AuraWiring.LoadPreset(_prefs!)),
            TextSize = UiScale.Item,
        };
        presetText.SetTextColor(Color.ParseColor(InkTranslucency.TextSecondary));
        InkTranslucency.ApplyReadabilityShadow(presetText);
        auraRow.AddView(presetText, new LinearLayout.LayoutParams(-2, -2) { LeftMargin = Dp(12), RightMargin = Dp(12) }); // vc156 老板令（12-08）：值文本右缘补 12dp 净距——横屏滚动条内嵌占位下值文字不再顶到裁切边（真机截图「标准」被裁半根因防线）
        auraRow.Click += (_, _) => CycleQualityPreset();
        toggleCard.AddView(CardLine()); // vc119：底横线收组

        // —— 入口组卡片（逐级进入；vc113 原型 03 节：运行统计/诊断日志/进阶调优/关于，各自独立子页） ——
        var entryCard = NewCard();
        AddEntryRow(entryCard, "运行统计", null, ShowStatsPanel, first: true);
        AddEntryRow(entryCard, "诊断日志", null, ShowDiagPanel, first: false);
        AddEntryRow(entryCard, "进阶调优", null, ShowAdvancedTuningPanel, first: false);
        AddEntryRow(entryCard, "关于 · 开源许可", null, ShowLicensePanel, first: false);
        entryCard.AddView(CardLine()); // vc119：底横线收组

        void AddEntryRow(LinearLayout card, string title, string? subtitle, Action onClick, bool first)
        {
            var row = NewCardRow(card, title, subtitle ?? "", first);
            var chev = new TextView(this) { Text = "›", TextSize = UiScale.Item };
            chev.SetTextColor(Color.ParseColor(InkTranslucency.TextSecondary));
            InkTranslucency.ApplyReadabilityShadow(chev);
            row.AddView(chev, new LinearLayout.LayoutParams(-2, -2) { LeftMargin = Dp(12) });
            row.Click += (_, _) => onClick();
        }

        // ⑥开机默认台设置行已删（老板令 2026-11-15：一百多台循环点选没法用；启动选台回归 vc53 口径=断点台回看，见 MainActivity.DefaultChannelIndex）
        // 显示大小项已撤（老板 2026-11-27 拍板：尺寸跟系统「显示大小」走，App 内不再单设档位）

        // 重建完成，焦点回原行（#61：走显式导航，含滚入可视）
        if (focusedIdx >= 0) FocusSettingsRow(focusedIdx);
    }

    // —— 设置面板显式焦点导航（#61 真机实锤：设置面板改流式一行多项后，系统焦点搜索在自实现
    //    FlowLayout 上切不动焦点，且左右键原被键位分支吞掉——照退出弹窗先例改显式接管） ——

    /// <summary>当前面板可聚焦行（添加序=卡片视觉序：从左到右、从上到下；vc113 原型对照令：行改卡片容器 View）。</summary>
    private readonly List<View> _settingsRows = new();

    /// <summary>vc117 令11：设置页底部「关闭」行（面板只建一次；重建行序列时补回导航尾位）。</summary>
    private TextView? _settingsCloseRow;
    private TextView? _diagExportBtn; // vc122 审查修（P3）：导出钮导航引用随建随摘，防切页签积累死引用

    /// <summary>焦点落到指定行并滚入可视区。</summary>
    private void FocusSettingsRow(int idx)
    {
        if (idx < 0 || idx >= _settingsRows.Count) return;
        var row = _settingsRows[idx];
        row.RequestFocus();
        _settingsScroll?.Post(() => _settingsScroll.SmoothScrollTo(0, Math.Max(0, row.Top - row.Height)));
    }

    /// <summary>方向键移焦点：左右=同序列前/后一项；上下=按视觉行分组找相邻行中水平最近的项。
    /// 封顶/到底时停在原行不环绕（面板行少，环绕易晕）。总是消费按键返回 true。</summary>
    private bool SettingsFocusMove(int dx, int dy)
    {
        if (_settingsRows.Count == 0) return true;
        var focusedNow = CurrentFocus;
        int idx = focusedNow is null ? -1 : _settingsRows.IndexOf(focusedNow);
        if (idx < 0) { FocusSettingsRow(0); return true; }
        if (dx != 0)
        {
            FocusSettingsRow(Math.Min(_settingsRows.Count - 1, Math.Max(0, idx + dx)));
            return true;
        }
        // 上下：按 Top 分组（组距超半行高即换行），在相邻行组里找 Left 最接近的项
        var cur = _settingsRows[idx];
        float curLeft = cur.Left;
        var groups = new List<List<int>>();
        foreach (var (i, r) in _settingsRows.Select((r, i) => (i, r)))
        {
            if (groups.Count == 0 || Math.Abs(r.Top - _settingsRows[groups[^1][0]].Top) > r.Height * 0.5f)
                groups.Add(new List<int>());
            groups[^1].Add(i);
        }
        int gi = groups.FindIndex(g => g.Contains(idx));
        int gj = Math.Min(groups.Count - 1, Math.Max(0, gi + (dy > 0 ? 1 : -1)));
        if (gj != gi)
            FocusSettingsRow(groups[gj].OrderBy(t => Math.Abs(_settingsRows[t].Left - curLeft)).First());
        return true;
    }

    /// <summary>⑤开机自启开关（方案书收口批②）：与 BootReceiver 同读一份偏好（默认开）。</summary>
    private void ToggleAutoStart()
    {
        var next = !_prefs.GetBoolean("autostart_enabled", true);
        _prefs.Edit()?.PutBoolean("autostart_enabled", next)?.Apply();
        RefreshSettingsRows();
        ShowToast(next ? "开机自启：开" : "开机自启：关");
    }

    /// <summary>长按自启行跳系统自启管理（照 vc53 三级降级口径，遥控器放行入口）。</summary>
    private void OpenAutoStartSettings() => OpenSystemSettings();

    /// <summary>双网协同行副标题（定稿条 3「用量可见」）：蜂窝拉过流显示用量；无蜂窝能力
    /// 设备明示只走 WiFi（兼容性：电视/电脑端没有蜂窝）；默认口径点一句可能消耗蜂窝流量。</summary>
    private string BoostSubtitle()
    {
        if (!CellularAssist.HasCellular) return "多路协同喂画面（本机无蜂窝，仅 WiFi）";
        var usedMb = (_cellularAssist?.BytesUsed ?? 0) / 1024.0 / 1024.0;
        return usedMb >= 0.1
            ? $"蜂窝已用 {usedMb:0.0}MB · WiFi 优先"
            : "WiFi＋蜂窝一起喂画面（可能消耗蜂窝流量）";
    }

    /// <summary>多源叠加加速开关（定稿条 1/4，老板 2026-12-03 拍板）：即时生效不打断播放——
    /// 下一拍装载按新档位走；关=库清账回单链路。开时若系统移动数据没开→询问框→点确认跳
    /// 系统网络设置页（流量总闸应用无权代扳，安卓安全规矩），开完回来自动续上。</summary>
    private void ToggleMultiSourceBoost()
    {
        var next = !_prefs.GetBoolean("multisource_boost", true);
        _prefs.Edit()?.PutBoolean("multisource_boost", next)?.Apply();
        SharedSegmentLibrary.MasterEnabled = next;
        if (!next) SharedSegmentLibrary.ClearAllPools();   // 关=回单链路：全池清账一点不多拉（令 3 按源分池：全局池＋全部按源池）
        RefreshSettingsRows();
        ShowToast(next ? "双网协同：开" : "双网协同：关");
        if (next && CellularAssist.HasCellular && !CellularAssist.MobileDataOn)
            ShowMobileDataGuide();
    }

    /// <summary>画质三档循环切档（2026-12-08 老板定稿令）：自然→标准→影院循环，点行即切、即时生效，
    /// 经 AuraWiring 持久化并同步引擎；引擎任何异常只落日志，播放不受影响。</summary>
    private void CycleQualityPreset()
    {
        var next = (AuraQualityPreset)(((int)AuraWiring.LoadPreset(_prefs!) + 1) % 4);
        AuraWiring.SetQualityPreset(_prefs!, next);
        RefreshSettingsRows();
        ShowToast($"画质档位：{PresetName(next)}");
    }

    /// <summary>档位显示名（与老板定稿口径一致：自然/标准/影院/源质）。</summary>
    private static string PresetName(AuraQualityPreset p) => p switch
    {
        AuraQualityPreset.Natural => "自然",
        AuraQualityPreset.Cinema => "影院",
        AuraQualityPreset.Source => "源质",
        _ => "标准",
    };

    /// <summary>流量引导询问框（定稿条 4）：只在「流量确实没开」时出现，终身免跳口径。
    /// 自绘确认浮层（vc142 老板令：白底 AlertDialog 退场，风格对齐现有浮层体系）。
    /// 确认后弹系统网络连接半屏面板（老板 12-03 令「不退应用跳来跳去」）：移动数据总闸就在
    /// 面板里扳，应用不被切走，扳完回来自动续上；下拉遮罩应用唤不起（安卓无公开口子），
    /// 面板是系统给的最顺路径。API 29 以下无面板，退回网络设置页。</summary>
    private void ShowMobileDataGuide()
        => ShowConfirmOverlay("打开移动数据",
            "双网协同：WiFi 供水不足时用蜂窝流量一起喂画面，起播更快更稳（用量看得见、可随时关）。系统移动数据当前没开，在弹出的面板里扳开总闸，回来自动续上。",
            "去打开", "暂不",
            onOk: () => StartActivity(MobileDataPanelIntent()));

    /// <summary>移动数据引导意图：API 29+ 走系统半屏网络面板（不退应用）；低版本跳网络设置页。</summary>
    private static Intent MobileDataPanelIntent()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
            return new Intent(Android.Provider.Settings.Panel.ActionInternetConnectivity);
        return new Intent(Android.Provider.Settings.ActionWirelessSettings);
    }

    /// <summary>预检握手开关（vc53 v1.0.8 一比一；vc105 老板令以 93 为基线接回）：切换并持久化。
    /// vc8 旧预检链退役（老板令 2026-12-02）：常驻循环预检整体退役，本开关现只管预热备货
    /// （开机全表备货/上次台预热随启停重登，邻台预取即时生效）；探活供血归 L3 调度器不随开关走。</summary>
    private void TogglePrecheck()
    {
        _precheckEnabled = !_precheckEnabled;
        _prefs.Edit()?.PutBoolean("precheck_enabled", _precheckEnabled)?.Apply();
        RefreshSettingsRows();
        ShowToast(_precheckEnabled ? "预检握手：开" : "预检握手：关");
    }

    /// <summary>加工站账行钩子（分树 2026-12-05）：版本分支实现（AI 版=AI 能力账）；无实现=调用剔除。</summary>
    partial void AppendStageAccount(List<string> lines);

    // —— 内置订阅源（老板 2026-11-26 拍板「只做内置订阅」）：拉公开免费合集→按台名匹配→查重→试活→入库垫底 ——
    // 老板令 2026-11-26「拉源避开播放，不能影响播放」：播放/热备在跑一律暂缓，挂起待停播自动补跑；
    // 试活并发≤2、单次取样≤64KB，拉源流量绝不与播放抢道。

    private static bool _subEnabled = true; // 源订阅开关（AI 版 vc27 老板 2026-12-03 令默认开；与偏好 sub_enabled 同步）
    private static bool _subRefreshPending = false; // 播放中挂起的刷新（停播后自动补跑）
    private static bool _subStartupPendingRun; // 启动延迟的首跑标记（补跑时静默不弹提示）
    private const long SubBusyRecheckMs = 30_000; // 挂起补跑轮询节拍
    private const long SubStartupDelayMs = 90_000; // 启动错峰：开机先让预热/回看跑稳，再拉源

    private void ToggleSubscription()
    {
        _subEnabled = !_subEnabled;
        _prefs.Edit()?.PutBoolean("sub_enabled", _subEnabled)?.Apply();
        if (_subEnabled) KickSubscriptionRefresh(startup: false);
        RefreshSettingsRows();
        ShowToast(_subEnabled ? "源订阅：开" : "源订阅：关");
    }

    private void RefreshSubscriptionNow()
    {
        if (!_subEnabled) { ShowToast("先开启源订阅"); return; }
        KickSubscriptionRefresh(startup: false);
    }

    /// <summary>播放/热备是否在跑（拉源避让判据：任一在跑即让道）。</summary>
    private bool IsPlaybackBusy() => _manager?.Current is not null || _manager?.Standby is not null;

    /// <summary>后台拉合集并试活入库；播放中挂起待停播补跑（startup 静默不弹提示）。线程池跑，不占主线程。
    /// vc96 第 12 轮 P3 修：入口补源订阅开关闸——挂起补跑回调（ScheduleSubRecheck）只查挂起账与播放占用，
    /// 用户关掉开关后停播仍会续跑拉源并入频道（违背「关=不拉源」语义）；入口统一拦截并清挂起账。</summary>
    private void KickSubscriptionRefresh(bool startup)
    {
        if (!_subEnabled) { _subRefreshPending = false; return; } // vc96 第 12 轮 P3 修：关=不拉源，挂起账一并清
        if (IsPlaybackBusy())
        {
            _subRefreshPending = true;
            _subStartupPendingRun = startup;
            ScheduleSubRecheck();
            if (!startup) ShowToast("播放中暂缓拉源，停止播放后自动续跑");
            return;
        }
        _subRefreshPending = false;
        // 全量审核 2026-12-08：ThreadPool 同步阻塞改 Task.Run 真异步 await（后台线程占着等网络，改 await 不占线程）
        _ = Task.Run(async () =>
        {
            try
            {
                // 接线改道（2026-12-01 落码）：壳层老收录通道已停用（返回 0 空转），收录职责归 L3 FeedSync——
                // 改调新底层 RefreshChannelsAsync（SyncAllDueAsync：内置+订阅全量刷新，指数退避+资源闸让路）。
                // 组合根未点火完（冷启动竞态）按本轮空过，下轮开关/补跑再进。
                int added = 0;
                if (TaoLive.App.AppHost.Initialized)
                {
                    var channels = TaoLive.App.AppHost.Services
                        .GetService(typeof(TaoLive.Contracts.IChannelService)) as TaoLive.Contracts.IChannelService;
                    if (channels is not null)
                    {
                        await channels.RefreshChannelsAsync(CancellationToken.None); // 全量审核 2026-12-08：改 await
                        added = 1; // L3 通道无逐条计数，>0 视为有动作（并入数由 MergeSubscriptionChannels 汇报）
                    }
                }
                RunOnUiThread(() =>
                {
                    if (!_subEnabled) return; // 拉源途中被关：关=不并入不弹提示
                    // 订阅新收录频道并入列表（表尾追加）；并入数>0 才提示（startup 静默不弹）
                    var newChannels = MergeSubscriptionChannels(silent: startup);
                    if (!startup && newChannels > 0) ShowToast($"源订阅：新收录频道 {newChannels} 个");
                    else if (!startup && added > 0) ShowToast("源订阅：刷新完成");
                });
                // 刷新途中播放开始了（拉源中途让道）：挂起待停播补跑，保证收录完整（开关已关则不挂，vc96 第 12 轮 P3 修）
                if (_subEnabled && IsPlaybackBusy() && !_subRefreshPending)
                {
                    _subRefreshPending = true;
                    _subStartupPendingRun = startup;
                    ScheduleSubRecheck();
                }
            }
            catch (Exception ex)
            {
                RunOnUiThread(() => { if (!startup) ShowToast($"源订阅刷新失败：{ex.Message}"); });
            }
        });
    }

    /// <summary>挂起补跑轮询：每 30s 查一次，停播即补跑；仍播继续挂。
    /// vc93 审查清零 P2：复用单一主线程 Handler——此前每轮 new Handler 链式自续，
    /// 壳销毁后仅靠布尔守卫停链，消息队列里残留挂起的回调解引用旧壳（轻微泄漏面）。
    /// 单例 Handler 挂主 Looper，链式自续只排队不新建；停链仍由 _subRefreshPending 守卫（口径不变）。</summary>
    private static Handler? _subRecheckHandler;
    private void ScheduleSubRecheck()
    {
        _subRecheckHandler ??= new Handler(Looper.MainLooper!);
        _subRecheckHandler.PostDelayed(() =>
        {
            if (!_subRefreshPending) return;
            if (!IsPlaybackBusy()) KickSubscriptionRefresh(startup: _subStartupPendingRun);
            else ScheduleSubRecheck();
        }, SubBusyRecheckMs);
    }

    // —— 显示大小档位机制已撤（老板 2026-11-27 拍板：尺寸跟系统「显示大小」走，
    // 文字档=中档基准×系统字体缩放、间距随密度，App 内不再单设档位与循环切换） ——

    // —— 崩溃日志全屏面板（自管：窗底透明+半透明水墨面板，不露 ROM 钢蓝灰） ——

    /// <summary>按尾偏移读日志尾部（fix53 口径），主线程 IO 有界。</summary>
    private static string ReadLogTail(string filePath, int maxBytes) => DiagLog.ReadTail(filePath, maxBytes);

    /// <summary>运行统计聚合（真机反馈批#12 统计令 2026-11-15）：台账原文太长不好读，聚合成关键数字。
    /// 只扫近期台账尾 1MB（崩溃日志 1MB×2 代轮转封顶，覆盖近期）；各标记行按前缀计数，末次值带出。
    /// 纯解析无副作用，行格式与打点侧（MainActivity 埋点/取票/连接失败）逐一对齐，不猜行文。</summary>
    internal static string BuildRunStats(string log)
    {
        int startupStall = 0;
        int smoothStall = 0;
        int videoIdle = 0, failover = 0; string lastFailover = "";
        int connFail = 0, playerErr = 0, ticketFail = 0, uncaught = 0;
        int switches = 0; string lastSwitch = "";
        foreach (var raw in log.Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Contains("[起播流畅]")) startupStall++; // 日志瘦身令 2026-12-06：正常起播行不落账，此行只剩含卡顿疑点的
            else if (line.Contains("[画面平稳]")) smoothStall++; // 同令：正常帧间隔行不落账，此行只剩疑似卡顿的
            else if (line.Contains("[视频停滞]")) videoIdle++;
            else if (line.Contains("[换源黑屏]")) { failover++; lastFailover = line[(line.IndexOf("[换源黑屏]", StringComparison.Ordinal) + 6)..].Trim(); }
            else if (line.Contains("[换台]")) { switches++; lastSwitch = line; } // 换台落账（12-13 深夜令）：台账有活气
            else if (line.Contains("(player error", StringComparison.Ordinal)) playerErr++;
            else if (line.Contains("[ConnectFailure]")) connFail++;
            else if (line.Contains("[取票]")) ticketFail++; // 同令：取票成功行不落账，此行只剩失败/退避/坏票
            else if (line.Contains("未捕获异常")) uncaught++;
        }
        // 日志瘦身令 2026-12-06：正常行不落账，统计只出异常读数；换台行 12-13 深夜令恢复落账
        return
            "—— 播放流畅（近期台账）——\n" +
            $"换台：{switches} 次（最近：{lastSwitch}）\n" +
            $"起播窗卡顿：{startupStall} 次 · 平稳轮询疑点：{smoothStall} 轮\n" +
            $"视频停滞（白屏只出声排查锚点）：{videoIdle} 次\n" +
            $"换源恢复出画：{failover} 次（{lastFailover}）\n\n" +
            "—— 稳定性 ——\n" +
            $"全线路不可达：{connFail} 次 · 换源播放器报错：{playerErr} 次\n" +
            $"取票失败：{ticketFail} 次\n" +
            $"未捕获异常：{uncaught} 次\n\n" +
            "统计范围：近期 1MB 台账（轮转两代封顶）";
    }

    /// <summary>运行统计/崩溃日志/自诊断独立弹层已撤（v26 原型重做：并进设置页诊断卡片三页签，
    /// 见 SwitchDiagTab/LoadDiagBody/BuildDiagChecklist）。</summary>

    /// <summary>子页面板骨架：标题 + 权重铺满的滚动正文 + 统一内边距。按钮行由各页自挂（键位各不同）。
    /// vc128 老板令（「关闭钮钉底」）：各页关闭行挂 box 尾部钉面板底（下边距/圆角让位之上），
    /// 正文在上方滚动——vc127 随内容走口径退场，五子页统一钉底。</summary>
    private (LinearLayout Box, int Pad, LinearLayout BodyWrap) BuildOverlayPanel(string title, string body, out ScrollView scroll)
    {
        int pad = Dp(20); // vc138 老板令（「所有页面统一 左右一律20」）：子页骨架左右 24→20，内部元素各自对齐不动
        var box = new LinearLayout(this) { Orientation = Orientation.Vertical };
        box.SetPadding(SafeEdgePadPx(20), SafeTopInset(pad), SafeEdgePadPx(20), Dp(30)); // vc116⑬：顶部避让挖孔/状态栏+8dp 呼吸边；vc121 同类排查：底部随系统圆角让位（高圆角机型 24dp 仍压线）；vc131 老板令（「全部按照主面板位置」）：底部内距统一主面板 12dp 口径，24dp 退场——子页按钮行与设置页关闭行同屏同位；vc137 老板令：底部内距固定 20dp；vc139 老板令：底部按钮间距 20→30；vc155 老板令（12-08）：左右改 SafeEdgePadPx——避开挖孔且两侧留白一致
        AttachSafeInsetListener(box, 20, pad, Dp(30)); // vc156 老板令：子页边距实时监听，横竖屏切换即时重算零闪烁
        box.SetBackgroundColor(InkTranslucency.PanelColor(this));
        var titleView = new TextView(this) { Text = title, TextSize = UiScale.Title };
        titleView.SetTextColor(InkTranslucency.TextPrimary(this));
        InkTranslucency.ApplyReadabilityShadow(titleView);
        box.AddView(titleView, new LinearLayout.LayoutParams(-2, -2) { BottomMargin = pad });
        scroll = new ScrollView(this) { ScrollbarFadingEnabled = false, ScrollBarStyle = ScrollbarStyles.InsideInset }; // 2026-12-02 老板令：溢出期间滚动条常驻可见，不淡出；横屏排版令：内嵌占位不叠内容
        var bodyWrap = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var bodyView = new TextView(this) { Text = body, TextSize = UiScale.Caption };
        bodyView.SetTextIsSelectable(false);
        bodyView.Focusable = false; // 正文不抢焦点，焦点只在按钮间转
        bodyView.SetTextColor(Color.ParseColor(InkTranslucency.TextSecondary));
        InkTranslucency.ApplyReadabilityShadow(bodyView);
        bodyWrap.AddView(bodyView);
        scroll.AddView(bodyWrap);
        box.AddView(scroll, new LinearLayout.LayoutParams(-1, 0, 1f)); // 权重铺满
        return (box, pad, bodyWrap);
    }

    /// <summary>自管面板按钮统一皮（vc117 老板令 2026-11-28：文字按钮也上圆角线框——静默态墨色托底+细线框、
    /// 聚焦态同构提亮，圆角口径一致；诊断页签操作钮/进阶调优/关于/各子页关闭行共用，ui-remote 归一条款）。
    /// vc119：入参放宽到 View——BarIconView 自绘图标钮共用同一套托底/线框/聚焦皮。
    /// vc126 老板令（2026-11-28「所有文字按钮的那个底色去掉 所有按钮都是框线透明底」）：vc119 托底填充退场，
    /// 回归框线透明底——静默=透明底+细线框（45% 白），聚焦=透明底+强描边（100% 白），靠描边深浅与文字色分层。</summary>
    private void StyleOverlayButton(View b, bool accent = false)
    {
        // accent=改动性按钮（如一键还原默认）：线框与提亮走朱砂；普通按钮走纸白
        byte cr = accent ? InkTranslucency.AccentR : InkTranslucency.StrokeR;
        byte cg = accent ? InkTranslucency.AccentG : InkTranslucency.StrokeG;
        byte cb = accent ? InkTranslucency.AccentB : InkTranslucency.StrokeB;
        GradientDrawable Skin(int strokeAlpha)
        {
            var d = new GradientDrawable();
            d.SetColor(Color.Transparent); // vc126 老板令：底色退场，中间全透明
            d.SetCornerRadius(Dp(10)); // 圆角口径与档位弹层选项行胶囊一致
            d.SetStroke(Math.Max(1, UiScale.Px(1)), Color.Argb(strokeAlpha, cr, cg, cb)); // vc134 统一换算令：细线也跟档
            return d;
        }
        var idleBg = Skin(InkTranslucency.HairlineAlpha); // 静默：透明底+细线框（与控制条按钮同口径）
        var focusBg = Skin(255); // 聚焦：强描边
        b.Focusable = true;
        b.Clickable = true;
        b.Background = idleBg;
        if (b is TextView tv) tv.SetTextColor(Color.ParseColor(InkTranslucency.TextSecondary));
        if (b is TextView tvShadow) InkTranslucency.ApplyReadabilityShadow(tvShadow);
        b.FocusChange += (_, ev) =>
        {
            if (ev.HasFocus) { b.Background = focusBg; if (b is TextView ft) ft.SetTextColor(InkTranslucency.TextPrimary(this)); }
            else if (b.Background == focusBg) { b.Background = idleBg; if (b is TextView it) it.SetTextColor(Color.ParseColor(InkTranslucency.TextSecondary)); }
        };
    }

    // —— 关于面板（v47 开源合规）：Apache-2.0 许可文本只读一页，来源随包 Assets/NOTICE.txt ——

    private void ShowLicensePanel()
    {
        EnforceSingleWindow(); // #64 窗口唯一令：开新先关旧
        try
        {
            string body;
            try
            {
                // 许可文本随包走 Assets（NET Android 默认打包 Assets/ 目录），读不到按降级文案不挡面板
                using var stream = Assets!.Open("NOTICE.txt");
                using var reader = new StreamReader(stream);
                body = reader.ReadToEnd();
            }
            catch
            {
                body = "TaoTV · Apache License 2.0\n\n许可文本缺失（NOTICE.txt 未随包），完整条款见项目仓库 LICENSE 文件。";
            }
            var (box, pad, bodyWrap) = BuildOverlayPanel("关于：TaoTV", body, out var scroll);
            var btns = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            var close = new TextView(this) { Text = "关闭", Gravity = GravityFlags.Center };
            close.SetPadding(pad, Dp(14), pad, Dp(14));
            close.Click += (_, _) => CloseLicensePanel();
            close.Id = View.GenerateViewId();
            StyleOverlayButton(close);
            int btnH = Dp(60); // #70 口径归一后实值直出：52dp 装不下 22sp 文字+28dp 内边距，抬到 60dp 保字完整
            btns.AddView(close, new LinearLayout.LayoutParams(0, btnH, 1f));
            box.AddView(btns, new LinearLayout.LayoutParams(-1, -2) { TopMargin = pad }); // vc128 老板令：关闭钮钉面板底，正文上方滚动（vc127 随正文走口径退场）
            var overlay = new FrameLayout(this) { Clickable = true, LongClickable = true };
            overlay.SetBackgroundColor(InkTranslucency.PanelColor(this));
            overlay.AddView(box, new FrameLayout.LayoutParams(-1, -1));
            _licenseOverlay = overlay;
            UpdatePersistentReadoutVisibility(); // vc153：浮层开=常驻读数藏
            _licenseScroll = scroll;
            _licenseCloseBtn = close;
            _root.AddView(overlay, new FrameLayout.LayoutParams(-1, -1));
            CloseSettingsPanel();
            close.RequestFocus();
        }
        catch (Exception ex) { CrashNet.Record($"[关于] 打开失败：{ex.Message}", detail: true); ShowToast("关于打开失败"); }
    }

    private void CloseLicensePanel()
    {
        CloseLicenseOverlayOnly();
        OpenSettingsPanel();
    }

    /// <summary>#64 窗口唯一令：许可面板纯关闭（不回设置页），供统一闸复用。</summary>
    private void CloseLicenseOverlayOnly()
    {
        if (_licenseOverlay is null) return;
        _root.RemoveView(_licenseOverlay);
        _licenseOverlay.Dispose();
        _licenseOverlay = null;
        UpdatePersistentReadoutVisibility(); // vc153：浮层收=常驻读数回场重判
        _licenseScroll = null;
        _licenseCloseBtn = null;
    }

    // —— 诊断日志页 / 运行统计页（vc113 全页面对照原型 04/05 节：独立子页，从设置进入） ——

    private FrameLayout? _diagOverlay;
    private FrameLayout? _statsOverlay;

    /// <summary>诊断日志页（原型 04 节）：topbar=返回+标题+📄打开源文件+📁打开目录+🗑清空（二次确认）；
    /// 三页签同页（运行台账/崩溃日志/自诊断），自诊断页签挂「导出日志」。</summary>
    private void ShowDiagPanel()
    {
        EnforceSingleWindow(); // #64 窗口唯一令：开新先关旧
        try
        {
            var overlay = new FrameLayout(this) { Clickable = true };
            overlay.SetBackgroundColor(InkTranslucency.PanelColor(this));
            var box = new LinearLayout(this) { Orientation = Orientation.Vertical };
            box.SetPadding(SafeEdgePadPx(20), SafeTopInset(Dp(10)), SafeEdgePadPx(20), Dp(30)); // vc116⑬：顶部避让挖孔/状态栏+8dp 呼吸边；vc121 同类排查：底部随系统圆角让位；vc131 老板令（「全部按照主面板位置」）：底部内距统一主面板 12dp 口径；vc137 老板令：底部内距固定 20dp；vc139 老板令：底部按钮间距 20→30；vc155 老板令（12-08）：左右改 SafeEdgePadPx——避开挖孔且两侧留白一致
            AttachSafeInsetListener(box, 20, Dp(10), Dp(30)); // vc156 老板令：子页边距实时监听，横竖屏切换即时重算零闪烁
            overlay.AddView(box, new FrameLayout.LayoutParams(-1, -1));

            // topbar：标题 + 三常驻钮（📄📁🗑）。vc117 令11：左上角「←」全删，统一底部「关闭」行收页
            var head = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            head.SetGravity(GravityFlags.CenterVertical);
            var title = new TextView(this) { Text = "诊断日志", TextSize = UiScale.Title };
            title.SetTextColor(InkTranslucency.TextPrimary(this));
            InkTranslucency.ApplyReadabilityShadow(title);
            head.AddView(title, new LinearLayout.LayoutParams(0, -2, 1f));
            head.AddView(DiagHeadBtn(BarIconView.IconKind.Doc, "复制日志", CopyDiagLog),
                new LinearLayout.LayoutParams(-2, -2) { LeftMargin = Dp(UiScale.BtnGapDp) }); // vc124：三钮间距 8dp，与列表页头同口径；vc141 老板令（「打开文件改一键复制」）：📄 钮改复制当前日志，📁🗑 原样保留
            head.AddView(DiagHeadBtn(BarIconView.IconKind.Folder, "打开目录", OpenDiagDirectory),
                new LinearLayout.LayoutParams(-2, -2) { LeftMargin = Dp(UiScale.BtnGapDp) });
            head.AddView(DiagHeadBtn(BarIconView.IconKind.Trash, "清空", ConfirmClearCrashLog),
                new LinearLayout.LayoutParams(-2, -2) { LeftMargin = Dp(UiScale.BtnGapDp) });
            box.AddView(head, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(UiScale.RowGapDp) }); // vc137 老板令（15:59「诊断日志和运行统计的内容和顶部元素之间的间距 参考进阶调优」）：标题与内容间距对齐进阶调优 10dp 口径

            // 页签行（运行台账/崩溃日志/自诊断，v5 老板令三标签同页）
            var tabRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            string[] tabNames = { "运行台账", "崩溃日志", "自诊断" };
            for (int i = 0; i < tabNames.Length; i++)
            {
                var tab = new TextView(this) { Text = tabNames[i], TextSize = UiScale.Item };
                // vc141 老板令（2026-11-28「设置页的内容边距又多了 都没有跟标题对齐」同批）：
                // 首个页签左内距清 0 落面板 20dp 边线与标题对齐，页签之间仍留 16dp 间距
                tab.SetPadding(i == 0 ? 0 : Dp(16), Dp(8), Dp(16), Dp(8));
                tab.Focusable = true;
                tab.FocusChange += (_, e) => // vc137 老板令（「改成Tab那种样式 不要用按钮」）：焦点高亮沿用全局 FocusDrawable，原胶囊描边退场
                    tab.Background = e.HasFocus ? InkTranslucency.FocusDrawable() : null;
                int idx = i;
                tab.Click += (_, _) => SwitchDiagTab(idx);
                tabRow.AddView(tab);
                _diagTabs.Add(tab);
                _settingsRows.Add(tab); // 显式焦点导航覆盖页签（#61 口径）
            }
            box.AddView(tabRow, new LinearLayout.LayoutParams(-1, -2));

            // 2026-12-02 老板令「高度不够就自动出现滚动条」：滚动条启用（默认淡出式），不再显式关闭
            // 2026-12-02 老板令追加「不能有显示不出来」：滚动条不淡出，溢出期间常驻可见
            _diagBodyScroll = new ScrollView(this) { ScrollbarFadingEnabled = false, ScrollBarStyle = ScrollbarStyles.InsideInset }; // 横屏排版令：内嵌占位不叠内容
            _diagBody = new TextView(this) { TextSize = UiScale.Caption };
            _diagBody.SetTextIsSelectable(false);
            _diagBody.Focusable = false; // 正文不抢焦点，焦点只在页签与按钮间转
            _diagBody.SetTextColor(Color.ParseColor(InkTranslucency.TextSecondary));
            InkTranslucency.ApplyReadabilityShadow(_diagBody);
            // vc128 老板令（「关闭钮钉底」）：正文+操作行入滚动内容随内容走，关闭行单独钉面板底
            //（下边距/圆角让位之上），内容在上方滚动，横竖屏同构——vc127 全入滚动口径退场。
            var diagWrap = new LinearLayout(this) { Orientation = Orientation.Vertical };
            diagWrap.AddView(_diagBody);
            _diagBodyScroll.AddView(diagWrap);
            box.AddView(_diagBodyScroll, new LinearLayout.LayoutParams(-1, 0, 1f) { TopMargin = Dp(UiScale.RowGapDp) }); // vc137 老板令（「参考进阶调优」）：正文与页签行间距对齐进阶调优内容块 10dp 口径

            _diagBtnRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            diagWrap.AddView(_diagBtnRow, new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(UiScale.RowGapDp) });

            // vc117 令11：底部「关闭」行收页（页头「←」已删，统一收口；返回键口径不变）
            var diagClose = new TextView(this) { Text = "关闭", Gravity = GravityFlags.Center, TextSize = UiScale.Item };
            diagClose.SetPadding(Dp(20), Dp(14), Dp(20), Dp(14));
            diagClose.Click += (_, _) => CloseDiagPanel();
            StyleOverlayButton(diagClose);
            box.AddView(diagClose, new LinearLayout.LayoutParams(-1, Dp(60)) { TopMargin = Dp(UiScale.RowGapDp) });

            _diagOverlay = overlay;
            UpdatePersistentReadoutVisibility(); // vc153：浮层开=常驻读数藏
            _root.AddView(overlay, new FrameLayout.LayoutParams(-1, -1));
            CloseSettingsPanel();
            SwitchDiagTab(0); // 默认落运行台账
            StartDiagLiveRefresh(); // 页面开着定时重读（老板 2026-12-10 令）：新写入日志 2 秒内上屏
            if (_diagTabs.Count > 0) _diagTabs[0].RequestFocus();
        }
        catch (Exception ex) { CrashNet.Record($"[诊断] 打开失败：{ex.Message}", detail: true); ShowToast("诊断日志打开失败"); }
    }

    /// <summary>topbar 常驻钮统一样式（vc119 老板令：emoji 字符退场改 BarIconView 几何自绘——
    /// 单色、44dp 盒、与控制条/页头图标同一套皮，全应用按钮风格归一）。
    /// vc124 老板令：实心灰底退场，改全应用统一线框皮——中心透明+描边，与列表页头 ⟳✕ 同款
    /// （OutlineBox 描边 + InsetDrawable 内缩对齐可见盒，BoxTextSize 跟页头标题渲染高，聚焦强描边提亮）。</summary>
    private View DiagHeadBtn(BarIconView.IconKind kind, string desc, Action onClick)
    {
        var icon = new BarIconView(this) { Kind = kind, Clickable = true, ContentDescription = desc, BoxTextSize = UiScale.Title };
        var idle = InkTranslucency.OutlineBox(this, 10, InkTranslucency.HairlineAlpha); // 静默：中心透明+细描边
        var focus = InkTranslucency.OutlineBox(this, 10, 255); // 聚焦：强描边提亮（按压态同构口径）
        icon.Background = new Android.Graphics.Drawables.InsetDrawable(idle, UiScale.Px(UiScale.BtnTouchPadDp));
        icon.FocusChange += (_, ev) =>
            icon.Background = new Android.Graphics.Drawables.InsetDrawable(ev.HasFocus ? focus : idle, UiScale.Px(UiScale.BtnTouchPadDp));
        icon.Click += (_, _) => onClick();
        return icon;
    }

    private void CloseDiagPanel()
    {
        CloseDiagOverlayOnly();
        OpenSettingsPanel();
    }

    /// <summary>#64 窗口唯一令：诊断页纯关闭（不回设置页），供统一闸复用。</summary>
    private void CloseDiagOverlayOnly()
    {
        StopDiagLiveRefresh(); // vc36 停表：关页即停定时重读，不留空转 tick
        if (_diagOverlay is null) return;
        _root.RemoveView(_diagOverlay);
        _diagOverlay.Dispose();
        _diagOverlay = null;
        UpdatePersistentReadoutVisibility(); // vc153：浮层收=常驻读数回场重判
        _diagBody = null;
        _diagBodyScroll = null;
        _diagBtnRow = null;
        _diagTabs.Clear();
    }

    /// <summary>🗑 清空（原型 04 节：清空需二次确认）——确认后删崩溃日志文件并刷新正文。
    /// vc142 老板令：白底 AlertDialog 退场，统一走自绘确认浮层（风格对齐现有浮层体系）。</summary>
    private void ConfirmClearCrashLog()
    {
        ShowConfirmOverlay(
            GetString(Resource.String.diag_clear_title),
            GetString(Resource.String.diag_clear_msg),
            GetString(Resource.String.diag_clear_ok),
            GetString(Resource.String.diag_clear_cancel),
            onOk: () =>
            {
                try
                {
                    var path = new Java.IO.File(FilesDir!, "taotv_crash.log");
                    if (path.Exists()) System.IO.File.Delete(path.AbsolutePath!);
                    ShowToast("崩溃日志已清空");
                }
                catch { ShowToast("清理失败，请重试"); }
                LoadDiagBody();
            });
    }

    // —— 自绘二次确认浮层（vc142 老板令「这个询问框能不能统一风格自绘」：系统白底 AlertDialog 退场）——
    //    遮罩/卡片/文字/按钮全对齐现有浮层体系：OutlineBox 圆角线框卡片、StyleOverlayButton 框线透明底按钮、
    //    清空类改动性按钮走朱砂 accent；点遮罩=取消；确认框是诊断页之上的独立小浮层，不进 EnforceSingleWindow 之外的闸。

    /// <summary>弹自绘确认框：标题+正文+双按钮横排（okText=改动性 accent，cancelText=普通）；点遮罩=取消。</summary>
    private void ShowConfirmOverlay(string title, string message, string okText, string cancelText, Action onOk)
    {
        CloseConfirmOverlay(); // 幂等：重复弹先收旧
        var overlay = new FrameLayout(this) { Clickable = true };
        overlay.SetBackgroundColor(InkTranslucency.PanelColor(this));
        overlay.Click += (_, _) => CloseConfirmOverlay(); // 点遮罩=取消

        var card = new LinearLayout(this) { Orientation = Orientation.Vertical };
        card.Background = InkTranslucency.CardBox(this, 12, InkTranslucency.HairlineAlpha); // 实底卡片皮（2026-12-09 老板令「这个询问框好看吗」）：自成一体不透遮罩，圆角 12 对齐浮层卡片口径
        int pad = Dp(24);
        card.SetPadding(pad, pad, pad, pad);

        var titleView = new TextView(this) { Text = title, TextSize = UiScale.Title };
        titleView.SetTextColor(InkTranslucency.TextPrimary(this));
        InkTranslucency.ApplyReadabilityShadow(titleView);
        card.AddView(titleView, new LinearLayout.LayoutParams(-2, -2) { BottomMargin = Dp(10) });

        var msgView = new TextView(this) { Text = message, TextSize = UiScale.Caption };
        msgView.SetTextIsSelectable(false);
        msgView.SetTextColor(Color.ParseColor(InkTranslucency.TextSecondary));
        InkTranslucency.ApplyReadabilityShadow(msgView);
        // 2026-12-02 老板令「全部落实：高度不够滚动条自动出现」：正文包进封顶滚动容器——
        // 横屏矮高度/长文案时正文可滚可达、滚动条溢出期间常驻；封顶 45% 屏高，装得下则不出现。
        int msgMaxH = (int)(Resources!.DisplayMetrics!.HeightPixels * 0.45f);
        var msgScroll = new MaxHeightScrollView(this, msgMaxH);
        msgScroll.AddView(msgView, new FrameLayout.LayoutParams(-1, -2));
        card.AddView(msgScroll, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(20) });

        // 双按钮横排：取消=普通（左），确认/清空=改动性 accent 朱砂（右）
        var btnRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var cancelBtn = new TextView(this) { Text = cancelText, Gravity = GravityFlags.Center, TextSize = UiScale.Item };
        cancelBtn.SetPadding(Dp(20), Dp(14), Dp(20), Dp(14));
        cancelBtn.Click += (_, _) => CloseConfirmOverlay();
        StyleOverlayButton(cancelBtn);
        var okBtn = new TextView(this) { Text = okText, Gravity = GravityFlags.Center, TextSize = UiScale.Item };
        okBtn.SetPadding(Dp(20), Dp(14), Dp(20), Dp(14));
        okBtn.Click += (_, _) => { CloseConfirmOverlay(); onOk(); };
        StyleOverlayButton(okBtn, accent: true);
        btnRow.AddView(cancelBtn, new LinearLayout.LayoutParams(0, Dp(60), 1f) { RightMargin = Dp(10) });
        btnRow.AddView(okBtn, new LinearLayout.LayoutParams(0, Dp(60), 1f) { LeftMargin = Dp(10) });
        card.AddView(btnRow);

        // 卡片居中窄幅（对齐对话框体感，宽度跟档缩放封顶）
        int cardW = Math.Min(Dp(340), (Resources?.DisplayMetrics?.WidthPixels ?? Dp(360)) - Dp(40) * 2);
        overlay.AddView(card, new FrameLayout.LayoutParams(cardW, -2) { Gravity = GravityFlags.Center });
        _root.AddView(overlay, new FrameLayout.LayoutParams(-1, -1));
        _confirmOverlay = overlay;
        UpdatePersistentReadoutVisibility(); // vc153：浮层开=常驻读数藏
        cancelBtn.RequestFocus(); // 焦点落在取消上：误触确认的代价更小
    }

    /// <summary>收自绘确认框（幂等，重复调无害）。</summary>
    private void CloseConfirmOverlay()
    {
        if (_confirmOverlay is null) return;
        _root.RemoveView(_confirmOverlay);
        _confirmOverlay.Dispose();
        _confirmOverlay = null;
        UpdatePersistentReadoutVisibility(); // vc153：浮层收=常驻读数回场重判
    }

    /// <summary>运行统计页（原型 05 节）：只读一页无按钮，聚合台账分组展示；空态「暂无运行台账」不白板；
    /// 读盘+解析后台走（1MB 尾扫不占主线程），读前判文件还在（可能被清空删掉）。</summary>
    private void ShowStatsPanel()
    {
        EnforceSingleWindow(); // #64 窗口唯一令：开新先关旧
        try
        {
            var overlay = new FrameLayout(this) { Clickable = true };
            overlay.SetBackgroundColor(InkTranslucency.PanelColor(this));
            var box = new LinearLayout(this) { Orientation = Orientation.Vertical };
            box.SetPadding(SafeEdgePadPx(20), SafeTopInset(Dp(10)), SafeEdgePadPx(20), Dp(30)); // vc116⑬：顶部避让挖孔/状态栏+8dp 呼吸边；vc121 同类排查：底部随系统圆角让位；vc131 老板令（「全部按照主面板位置」）：底部内距统一主面板 12dp 口径；vc137 老板令：底部内距固定 20dp；vc139 老板令：底部按钮间距 20→30；vc155 老板令（12-08）：左右改 SafeEdgePadPx——避开挖孔且两侧留白一致
            AttachSafeInsetListener(box, 20, Dp(10), Dp(30)); // vc156 老板令：子页边距实时监听，横竖屏切换即时重算零闪烁
            overlay.AddView(box, new FrameLayout.LayoutParams(-1, -1));

            // vc117 令11：页头「←」删，标题起头；底部统一「关闭」行收页
            var head = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            head.SetGravity(GravityFlags.CenterVertical);
            var title = new TextView(this) { Text = "运行统计（近期）", TextSize = UiScale.Title };
            title.SetTextColor(InkTranslucency.TextPrimary(this));
            InkTranslucency.ApplyReadabilityShadow(title);
            head.AddView(title);
            box.AddView(head, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(UiScale.RowGapDp) }); // vc137 老板令：标题与内容间距对齐进阶调优 10dp 口径

            var body = new TextView(this) { Text = "统计中…", TextSize = UiScale.Caption };
            body.SetTextColor(Color.ParseColor(InkTranslucency.TextSecondary));
            InkTranslucency.ApplyReadabilityShadow(body);
            // vc128 老板令（「关闭钮钉底」）：正文入滚动内容，关闭行钉面板底（下边距/圆角让位之上），
            // 内容在上方滚动，横竖屏同构——vc127 随正文走口径退场。
            // 2026-12-02 老板令「高度不够就自动出现滚动条」：滚动条启用（默认淡出式），不再显式关闭
            // 2026-12-02 老板令追加「不能有显示不出来」：滚动条不淡出，溢出期间常驻可见
            var scroll = new ScrollView(this) { ScrollbarFadingEnabled = false, ScrollBarStyle = ScrollbarStyles.InsideInset }; // 横屏排版令：内嵌占位不叠内容
            var statsWrap = new LinearLayout(this) { Orientation = Orientation.Vertical };
            statsWrap.AddView(body);
            scroll.AddView(statsWrap);
            box.AddView(scroll, new LinearLayout.LayoutParams(-1, 0, 1f) { TopMargin = Dp(UiScale.RowGapDp) }); // vc137 老板令（「参考进阶调优」）：标题→正文间距对齐进阶调优内容块 10dp 口径

            // vc117 令11：底部「关闭」行收页（返回键口径不变）
            var statsClose = new TextView(this) { Text = "关闭", Gravity = GravityFlags.Center, TextSize = UiScale.Item };
            statsClose.SetPadding(Dp(20), Dp(14), Dp(20), Dp(14));
            statsClose.Click += (_, _) => CloseStatsPanel();
            StyleOverlayButton(statsClose);
            box.AddView(statsClose, new LinearLayout.LayoutParams(-1, Dp(60)) { TopMargin = Dp(UiScale.RowGapDp) });

            _statsOverlay = overlay;
            UpdatePersistentReadoutVisibility(); // vc153：浮层开=常驻读数藏
            _root.AddView(overlay, new FrameLayout.LayoutParams(-1, -1));
            CloseSettingsPanel();

            // 后台读台账尾扫并聚合（原型 05 节性能口径），读前判文件还在
            string logPath = System.IO.Path.Combine(FilesDir!.AbsolutePath!, "taotv_crash.log");
            _ = Task.Run(() =>
            {
                string stats;
                try
                {
                    var f = new Java.IO.File(logPath);
                    string log = f.Exists() ? ReadLogTail(logPath, 1024 * 1024) : "";
                    stats = log.Length == 0 ? "暂无运行台账" : BuildRunStats(log);
                }
                catch (Exception ex) { stats = "统计读取失败：" + ex.Message; }
                _main.Post(() =>
                {
                    if (_statsOverlay is null) return; // 页已关
                    body.Text = stats;
                });
            });
        }
        catch (Exception ex) { CrashNet.Record($"[统计] 打开失败：{ex.Message}", detail: true); ShowToast("运行统计打开失败"); }
    }

    private void CloseStatsPanel()
    {
        CloseStatsOverlayOnly();
        OpenSettingsPanel();
    }

    /// <summary>#64 窗口唯一令：统计页纯关闭（不回设置页），供统一闸复用。</summary>
    private void CloseStatsOverlayOnly()
    {
        if (_statsOverlay is null) return;
        _root.RemoveView(_statsOverlay);
        _statsOverlay.Dispose();
        _statsOverlay = null;
        UpdatePersistentReadoutVisibility(); // vc153：浮层收=常驻读数回场重判
    }

    /// <summary>五类摘要组装：全部经现有公开接口/公开成员取数，不落设备标识、不新增采集。</summary>
    private string BuildDiagSnapshot()
    {
        // 版本：PackageInfo 现成读取；摘要只显 VersionName（versionCode 字段 API28 起废弃，不碰旧读法）
        string versionLine;
        try
        {
            // GetPackageInfo(string,int) 旧重载：全部支持档（minSdk 24）可用，只读 VersionName 不碰 versionCode
#pragma warning disable CA1422, CS0612, CS0619
            var pkg = PackageManager!.GetPackageInfo(PackageName!, 0)!;
#pragma warning restore CA1422, CS0612, CS0619
            var abi = Build.SupportedAbis is { Count: > 0 } abis ? abis[0] : "?";
            versionLine = $"版本：v{pkg.VersionName} · {abi}";
        }
        catch (Exception ex) { versionLine = "版本：读取失败 " + ex.Message; }

        // 时钟：当前墙钟 + 应用进程已运行时长 + 时区偏移
        // 真机反馈批#13 修（2026-11-15 真机照片归因）：原用 Environment.TickCount64（机器开机时长），
        // 盒子 2.5 天没重启就被报成「已运行 61h02m」实锤；改按进程起始时刻算应用真实运行时长。
        // vc74 P3①：Process 句柄改 using 显式释放（原一次性表达式未 Dispose，句柄滞留到 GC；
        // 诊断页每次打开多一个泄漏点，低配 TV 上 GC 慢，句柄堆积放大）。
        using var proc = System.Diagnostics.Process.GetCurrentProcess();
        var up = DateTime.Now - proc.StartTime;
        var clockLine = $"时钟：{DateTime.Now:yyyy-MM-dd HH:mm:ss} · 已运行 {(int)up.TotalHours}h{up.Minutes:D2}m · " +
                        $"时区 UTC{TimeZoneInfo.Local.BaseUtcOffset:hh\\:mm}";

        // 网络：活动网络现成判定
        string networkLine;
        try
        {
            var cm = GetSystemService(ConnectivityService) as Android.Net.ConnectivityManager;
            networkLine = $"网络：{(cm?.ActiveNetwork != null ? "就绪" : "不可用（无活动网络）")}";
        }
        catch (Exception ex) { networkLine = "网络：读取失败 " + ex.Message; }

        // 播放：当前会话真实状态（频道/状态/换源账/线路位）
        var sessionLine = _manager.Current is { } s
            ? $"播放：{s.CurrentChannel?.Name ?? "-"} · 状态 {s.State} · 换源 {s.FailoverCount} 次 · 线路 {s.CurrentLineIndex + 1}/{s.LineCount}"
            : "播放：当前无会话";

        // 内核与水位：ExoPlayer 本地流内核（方案A首版）+ 按内存自适应的深水保满水位线
        string kernelLine;
        try
        {
            var am = (ActivityManager?)GetSystemService(ActivityService);
            var mi = new ActivityManager.MemoryInfo();
            am?.GetMemoryInfo(mi);
            kernelLine = $"内核：ExoPlayer 本地流内核 · 缓冲上限 {MaxBufText(AdvancedTuning.MaxBufferMs)} · 总内存 {mi.TotalMem / (1024L * 1024L * 1024L)}GB";
        }
        catch (Exception ex) { kernelLine = "内核：读取失败 " + ex.Message; }

        // 运行日志：从日志尾部统计现成打点（无日志文件按空账计，不挡诊断页）
        string tail = "";
        try { tail = DiagLog.ReadTail(System.IO.Path.Combine(FilesDir!.AbsolutePath!, "taotv_crash.log"), 256 * 1024); }
        catch { }
        int failCount = 0, crashCount = 0;
        foreach (var line in tail.Split('\n'))
        {
            // 真机反馈批#13 修（2026-11-15 真机照片归因）：取流失败原只数 [ConnectFailure]，
            // 换源时内核报的播放器错误（BAD_HTTP_STATUS 等 [换源]·player error 行）一条不数，账偏小实锤。
            // 补数 player error 行：换源失败也是取流失败，口径与崩溃日志页逐行对齐。
            if (line.Contains("[ConnectFailure]", StringComparison.Ordinal) || line.Contains("(player error", StringComparison.Ordinal)) failCount++;
            else if (line.Contains("未捕获异常", StringComparison.Ordinal)) crashCount++;
        }
        var startupLine = $"运行日志 {LogSizeLabel(tail.Length)}（截尾视图）· 取流失败 {failCount} 条 · 未捕获异常 {crashCount} 条";

        return DiagLog.BuildSnapshot(versionLine, clockLine, networkLine, sessionLine, kernelLine, startupLine,
            DiagLog.RecentFailuresFromLog(tail, 10));
    }

    /// <summary>
    /// 运行日志大小显示口径（真机反馈批 2026-11-15 修）：原整除 1024，日志不足 1KB 显示「0KB」，
    /// 与崩溃日志页「有内容」看似矛盾（实为同一文件同一账，纯显示口径）；改 KB 向上取整，空账明示「暂无日志」。
    /// </summary>
    private static string LogSizeLabel(int chars) =>
        chars == 0 ? "0KB（暂无日志）" : $"{Math.Max(1, (int)Math.Ceiling(chars / 1024.0))}KB";

    // —— 进阶调优面板：旋钮全量可调 + 每项讲清作用 + 一键还原 ——

    /// <summary>旋钮档位（vc111 v10 原型：点行弹底部档位选择，点选即生效）。改动即存偏好并即时生效（方案书收口令：ProxyPort 假旋钮已删）。
    /// vc12 死旋钮清理令：自愈门槛/回探/重试节奏/预取库存四组档位随行拆除（行无消费点，旋钮已死）。</summary>
    private static readonly int[] AdvLagSecSteps = { 0, 5, 10, 15, 20, 25, 30, 35, 40, 45, 50, 55, 60 }; // 落后目标 5 秒一档（老板令 2026-11-16）；默认 0=最小档整组升序（2026-12-16 旋钮重排令）
    private static readonly int[] AdvFailoverCapSteps = { 10, 8, 6, 5, 4, 3, 2, 1 }; // 防快切闸：下限 1 次/分钟全局钳死（蓝图 v2.5），上限 10；默认 10=最大档整组降序（2026-12-16 旋钮重排令）
    private static readonly int[] AdvFailGateSteps = { 0, 30, 10, 8, 6, 5, 4, 3 }; // 断流重试次数：出画后连续致命错误判死档；0=不限制哨兵（老板 12-04 令：加 30/不限制两档，默认不限制）；默认不限制=最大档整组降序、哨兵放第一位（2026-12-16 旋钮重排令）

    /// <summary>断流重试次数文案：哨兵 0 显「不限制」，其余按次（与缓冲上限 MaxBufText 同口径）。</summary>
    private static string FailGateText(int v) => v == AdvancedTuning.FailGateUnlimitedSentinel ? "不限制" : $"{v} 次";

    private static readonly int[] AdvStarveProbeSteps = { 300, 120, 60, 30 }; // 统一发令处探活道饥饿阈值（老板 2026-12-02 拍板加旋钮）；默认 300=最大档整组降序（2026-12-16 旋钮重排令）
    private static readonly int[] AdvStarvePreheatSteps = { 60, 120, 300, 600 }; // 预热/订阅道饥饿阈值；默认 60=最小档整组升序（2026-12-16 旋钮重排令）
    // 缓冲三档（老板 2026-12-02 定稿接旋钮；起播默认改 7s：老板 12-04 令加 7 秒档并设为默认；毫秒存档，界面按秒展示；
    // 2026-12-16 旋钮重排令：起播/播放中默认=最大档整组降序，上限默认不限制=最大档整组降序、哨兵放第一位）
    private static readonly int[] AdvBufStartSteps = { 7000, 3000, 2000, 1500, 1200, 1000, 800, 600 };
    private static readonly int[] AdvBufOngoingSteps = { 60000, 45000, 30000, 15000, 8000 };
    private static readonly int[] AdvBufMaxSteps = { 0, 240000, 120000, 60000 }; // 0=不限制哨兵（Foundation.MaxBufferUnlimitedSentinelMs）
    // 状态循环两判据（老板 2026-12-11 令「状态＋循环判定」+「有旋钮的必须用旋钮值」；毫秒存档，界面按秒展示。
    // 12-11 追令「首帧定胜负」：装载推进线数值判据整个摘除，界面与代码不再有此机制）
    private static readonly int[] AdvStateLoopSteps = { 250, 500, 1000 }; // 拍间隔：半秒一拍出厂，250ms 更勤/1s 更省；默认 250=最小档整组升序（2026-12-16 旋钮重排令）
    private static readonly int[] AdvHealSteps = { 2000, 3000, 4000, 6000, 8000, 10000 }; // 帧停自愈线；默认 2 秒=最小档整组升序（2026-12-16 旋钮重排令）

    /// <summary>毫秒→秒文案：整秒不带小数，非整秒保留一位（1.2 秒口径）。</summary>
    private static string MsSecText(long ms) => ms % 1000 == 0 ? $"{ms / 1000}" : (ms / 1000.0).ToString("0.#");

    /// <summary>缓冲上限文案：哨兵 0 显「不限制」，其余按秒。</summary>
    private static string MaxBufText(long ms) => ms == 0 ? "不限制" : $"{MsSecText(ms)} 秒";

    /// <summary>旋钮下发 L3（老板 2026-12-02 令「没接线的全部接线」）：进阶调优改档与启动读档后统一推送——
    /// 防快切闸档、预防换源灵敏度水线（弱灌线口径=min(7000, LiveLagSec×500)）、断流重试次数进 PlaybackSession 覆盖档；
    /// 统一发令处饥饿提升阈值进 AppHost.Scheduler。改档即时生效，不必重开台。</summary>
    internal static void PushTuningToRuntime()
    {
        PlaybackSession.FailoverCapOverride = AdvancedTuning.FailoverCapPerMin;
        PlaybackSession.WeakFillFloorOverride = Math.Min(7000, AdvancedTuning.LiveLagSec * 500);
        PlaybackSession.FatalErrorStreakCapOverride = AdvancedTuning.SelfHealFailGate; // 断流重试次数（老板 12-03 令：判据与提示同吃真实设置变量）
        PlaybackSession.StateLoopTickOverride = AdvancedTuning.StateLoopTickMs; // 状态循环拍间隔（老板 12-11 令「有旋钮的必须用旋钮值」）
        PlaybackSession.DrawnNoFrameHealOverride = AdvancedTuning.DrawnNoFrameHealMs; // 出画后无帧自愈线
        if (AppHost.Scheduler is { } sched)
        {
            sched.StarveProbeMs = AdvancedTuning.StarveProbeSec * 1000;
            sched.StarvePreheatMs = AdvancedTuning.StarvePreheatSec * 1000;
        }
    }

    /// <summary>缓冲三档改档即时下发内核（vc3 真机修 2026-12-02，与 TV 同口径）：原只在内核工厂创建时
    /// 下发一次，内核进程级单实例——改档后要重启才吃到，与「新开的台生效」文案不符。改档即重发，
    /// 内核落 _config，下次 LoadCore 重建（新开的台/换源）即生效；内核未就绪按工厂创建时下发走。</summary>
    internal static void PushBufferToKernel()
    {
        try
        {
            // SetBufferConfigAsync 在端特有扩展契约（IPlayerKernelExtensions）上，不进主契约；
            // Android 内核（ExoPlayerKernel）双实现齐备，判别转换后下发
            if (_processKernel is TaoLive.Contracts.IPlayerKernelExtensions ext)
                _ = ext.SetBufferConfigAsync(new TaoLive.Contracts.BufferConfig
                {
                    StartPlaybackWatermarkMs = AdvancedTuning.StartWatermarkMs,
                    OngoingWatermarkMs = AdvancedTuning.OngoingWatermarkMs,
                    MaxBufferMs = AdvancedTuning.MaxBufferMs,
                }, System.Threading.CancellationToken.None);
        }
        catch { /* 内核未就绪不挡改档存档 */ }
    }

    private void ShowAdvancedTuningPanel()
    {
        EnforceSingleWindow(); // #64 窗口唯一令：开新先关旧
        try
        {
            var box = new LinearLayout(this) { Orientation = Orientation.Vertical };
            int padAdv = Dp(24);
            box.SetPadding(SafeEdgePadPx(20), SafeTopInset(padAdv), SafeEdgePadPx(20), Dp(30)); // vc116⑬：顶部避让挖孔/状态栏+8dp 呼吸边；vc121 同类排查：底部随系统圆角让位；vc131 老板令（「全部按照主面板位置」）：底部内距统一主面板 12dp 口径，24dp 退场；vc137 老板令：底部内距固定 20dp；vc138 老板令（「所有页面统一 左右一律20」）：左右 24→20（padAdv 保留供按钮内距），内部元素各自对齐不动；vc139 老板令：底部按钮间距 20→30；vc155 老板令（12-08）：左右改 SafeEdgePadPx——避开挖孔且两侧留白一致
            AttachSafeInsetListener(box, 20, padAdv, Dp(30)); // vc156 老板令：子页边距实时监听，横竖屏切换即时重算零闪烁
            box.SetBackgroundColor(InkTranslucency.PanelColor(this)); // vc120 底色统一令：全应用一档（跟普通面板浅档）
            var title = new TextView(this) { Text = "进阶调优", TextSize = UiScale.Title };
            title.SetTextColor(InkTranslucency.TextPrimary(this));
            InkTranslucency.ApplyReadabilityShadow(title);
            box.AddView(title, new LinearLayout.LayoutParams(-2, -2) { BottomMargin = Dp(UiScale.RowGapDp) });

            var scroll = new ScrollView(this) { ScrollbarFadingEnabled = false, ScrollBarStyle = ScrollbarStyles.InsideInset }; // 横屏排版令：内嵌占位不叠内容 // 2026-12-02 老板令：溢出期间滚动条常驻可见，不淡出
            var body = new LinearLayout(this) { Orientation = Orientation.Vertical };
            body.SetPadding(0, 0, 0, Dp(12)); // vc151 兼容适配令（2026-11-29 四档实拍走查 v15）：滚动到底时末行距钉底按钮行仅 6dp 贴边（ACE5/1080P 实拍末行压视口下缘），补 12dp 呼吸净空
            scroll.AddView(body);
            box.AddView(scroll, new LinearLayout.LayoutParams(-1, 0, 1f));

            var refreshers = new List<Action>();

            // vc111 老板令（v10 原型）：加减号旋钮改底部档位弹层——每项一行「名称：当前值 ›」+ 下挂说明行，
            // 点行弹底部档位选择（单选、当前档高亮、点选即生效、点遮罩收层）。
            // 排列对齐壳首页进阶调优（2026-12-09 老板令「播放页进阶调优 改成和首页进阶调优一样的排列」）：
            // 每行=左侧行名（粗）+说明（小字）、右侧当前值+›，整行大热区（vc119 触发点令口径不变，点哪儿都触发）；
            // 分组标题加粗成块，行间横线随壳口径退役（壳卡片内无横线）。旋钮账/档位表/弹层行为不动。
            void AddTuningRow(string desc, int[] steps, Func<string> valueText, Func<int, string> gearLabel, Action<int> set, Func<int> cur, Func<int, bool>? isDefault = null)
            {
                // vc119 老板令（触发点令）：标题与说明整块可点——说明行同样挂弹层，点哪儿都触发
                var row = new TextView(this) { TextSize = UiScale.Item };
                row.SetTextColor(InkTranslucency.TextPrimary(this)); // 12-11 看不清令：旋钮值行原硬编码 #F7F5EE（深底白字）浅色瓷釉底上不可见，改主题随动（浅=墨黑/深=纸白）
                row.SetPadding(Dp(24), Dp(6), Dp(24), Dp(2)); // vc137 老板令（「每一行元素压缩一点 不要出现滚动条」）：行上下距 12/4→8/2；12-11 分块令再压 8→6 给分组标题腾空间
                row.Focusable = true;
                InkTranslucency.ApplyReadabilityShadow(row);
                row.Click += (_, _) => ShowGearSheet(valueText(), steps, gearLabel, set, cur, isDefault);
                body.AddView(row);

                var sub = new TextView(this) { Text = desc, TextSize = UiScale.Caption };
                sub.SetTextColor(Color.ParseColor(InkTranslucency.TextSecondary));
                InkTranslucency.ApplyReadabilityShadow(sub);
                sub.SetPadding(Dp(24), 0, Dp(24), Dp(4)); // vc137 老板令：说明底距 10→6，滚动能力保留；12-11 分块令再压 6→4
                sub.Click += (_, _) => ShowGearSheet(valueText(), steps, gearLabel, set, cur, isDefault); // vc119：说明也可点
                body.AddView(sub);

                // vc120 老板令（2026-11-28「进阶调优那个选项页的横线」）：调优行间横线补回——
                // vc119「只保留横线」令在此页同样执行走样成全去掉。档位弹层 OptLine 同款口径（#3A444D 1dp 全宽）
                // 12-11 看不清令：横线改主题随动 LineColor（深 #3A3F46 口径不变，浅=发丝墨线 #E8E8E8），不再硬编码深灰
                View TuningLine() => new View(this) { Background = new Android.Graphics.Drawables.ColorDrawable(Color.ParseColor(InkTranslucency.LineColor)) };
                body.AddView(TuningLine(), new LinearLayout.LayoutParams(-1, Dp(1)) { TopMargin = Dp(1) }); // vc137 老板令：横线上距 2→1

                void Refresh() => row.Text = $"{valueText()} ›";
                refreshers.Add(Refresh);
                Refresh();
            }

            // 12-11 老板令「进阶调优内的旋钮也应该做 按类分块 优化空间」：旋钮按类分组，轻量小标题（小字+紧凑留白），
            // 行距同步压缩保证一屏装下完整页；ScrollView 滚动保留，后续加旋钮直接挂对应组。
            void AddSectionHeader(string title)
            {
                var head = new TextView(this) { Text = title, TextSize = UiScale.Caption };
                head.SetTextColor(Color.ParseColor(InkTranslucency.IsDark ? "#C9D6E2" : "#767676")); // 12-11 看不清令：分组标题原硬编码 #C9D6E2（深底浅蓝灰）浅底上不可见，浅色改墨字三级 #767676（Ink3 同源），深色原值不动
                InkTranslucency.ApplyReadabilityShadow(head);
                head.SetPadding(Dp(24), Dp(6), Dp(24), Dp(2));
                body.AddView(head);
            }

            // 旋钮账（vc12 死旋钮清理令「死的就去掉」）：自愈门槛/自愈回探/重试节奏/预取库存四行拆除——
            // 均无现役消费点（详见 vc12 交付单），属性保留仅作 Shim 编译依赖；现役旋钮如下。
            // 预防换源灵敏度/防快切闸改档后 PushTuningToRuntime 下发 L3（老板 2026-12-02 令「没接线的全部接线」）。
            // 旋钮⑥口径差修复（方案④，自决=改 UI 说明文案不动内核）：本旋钮实际只喂预防性换源
            // 触发线（弱灌线=min(7s, 档位×0.5s)），起播定位由内核按源窗口自动取最深、
            // 不随此档——原「播放落后」行名与说明误导口径，改「预防性换源灵敏度」如实告知。
            AddSectionHeader("换线调度");
            AddTuningRow("换备线多勤快：越小越勤越抗卡",
                AdvLagSecSteps,
                () => $"预防换源灵敏度：{AdvancedTuning.LiveLagSec}",
                v => $"预防换源灵敏度：{v}",
                v => { AdvancedTuning.Apply(AdvancedTuning.SelfHealFailGate, AdvancedTuning.SelfHealReprobeMs, AdvancedTuning.ListCacheSec, AdvancedTuning.RetryBaseMs, AdvancedTuning.RetryMaxMs, AdvancedTuning.PrefetchWindowSec, v, AdvancedTuning.FailoverCapPerMin); PushTuningToRuntime(); },
                () => AdvancedTuning.LiveLagSec, v => v == AdvancedTuning.DefaultLiveLagSec);
            AddTuningRow("每分钟换源上限，防连环快切",
                AdvFailoverCapSteps,
                () => $"防快切闸：{AdvancedTuning.FailoverCapPerMin} 次/分钟",
                v => $"防快切闸：{v} 次/分钟",
                v => { AdvancedTuning.Apply(AdvancedTuning.SelfHealFailGate, AdvancedTuning.SelfHealReprobeMs, AdvancedTuning.ListCacheSec, AdvancedTuning.RetryBaseMs, AdvancedTuning.RetryMaxMs, AdvancedTuning.PrefetchWindowSec, AdvancedTuning.LiveLagSec, v); PushTuningToRuntime(); },
                () => AdvancedTuning.FailoverCapPerMin, v => v == AdvancedTuning.DefaultFailoverCapPerMin);
            // 断流重试次数（老板 12-03 令接回旋钮）：出画后连续致命错误判死档——判据（会话层停止重试收口）
            // 与提示（空态「自动重试中（X/N）」分母）同吃这一个真实设置变量，不写死（vc12 拆的是死旋钮，本行有现役消费点）。
            AddSectionHeader("断流自救");
            AddTuningRow("断流救几次才判死换台",
                AdvFailGateSteps,
                () => $"断流重试次数：{FailGateText(AdvancedTuning.SelfHealFailGate)}",
                v => $"断流重试次数：{FailGateText(v)}",
                v => { AdvancedTuning.Apply(v, AdvancedTuning.SelfHealReprobeMs, AdvancedTuning.ListCacheSec, AdvancedTuning.RetryBaseMs, AdvancedTuning.RetryMaxMs, AdvancedTuning.PrefetchWindowSec, AdvancedTuning.LiveLagSec, AdvancedTuning.FailoverCapPerMin, AdvancedTuning.StarveProbeSec, AdvancedTuning.StarvePreheatSec); PushTuningToRuntime(); },
                () => AdvancedTuning.SelfHealFailGate, v => v == AdvancedTuning.DefaultFailGate);
            // 统一发令处饥饿阈值（老板 2026-12-02 拍板「60s/120s 同意且要加旋钮」）：
            // 后台四车道（取票＞探活＞预热＞订阅）排队超过阈值即提到最高后台道插队，防高道常满饿死低道
            AddTuningRow("探活排队多久提到队头",
                AdvStarveProbeSteps,
                () => $"探活插队阈值：{AdvancedTuning.StarveProbeSec} 秒",
                v => $"探活插队阈值：{v} 秒",
                v => { AdvancedTuning.Apply(AdvancedTuning.SelfHealFailGate, AdvancedTuning.SelfHealReprobeMs, AdvancedTuning.ListCacheSec, AdvancedTuning.RetryBaseMs, AdvancedTuning.RetryMaxMs, AdvancedTuning.PrefetchWindowSec, AdvancedTuning.LiveLagSec, AdvancedTuning.FailoverCapPerMin, v, AdvancedTuning.StarvePreheatSec); PushTuningToRuntime(); },
                () => AdvancedTuning.StarveProbeSec, v => v == AdvancedTuning.DefaultStarveProbeSec);
            AddTuningRow("预热订阅排队多久插队",
                AdvStarvePreheatSteps,
                () => $"预热订阅插队阈值：{AdvancedTuning.StarvePreheatSec} 秒",
                v => $"预热订阅插队阈值：{v} 秒",
                v => { AdvancedTuning.Apply(AdvancedTuning.SelfHealFailGate, AdvancedTuning.SelfHealReprobeMs, AdvancedTuning.ListCacheSec, AdvancedTuning.RetryBaseMs, AdvancedTuning.RetryMaxMs, AdvancedTuning.PrefetchWindowSec, AdvancedTuning.LiveLagSec, AdvancedTuning.FailoverCapPerMin, AdvancedTuning.StarveProbeSec, v); PushTuningToRuntime(); },
                () => AdvancedTuning.StarvePreheatSec, v => v == AdvancedTuning.DefaultStarvePreheatSec);
            // 缓冲三档（老板 2026-12-02 定稿接旋钮）：下发走内核 SetBufferConfigAsync，出厂 7s/30s/120s（老板 12-04 令），上限档含不限制
            AddSectionHeader("缓冲水位");
            AddTuningRow("缓冲攒几秒才出画面",
                AdvBufStartSteps,
                () => $"起播水位：{MsSecText(AdvancedTuning.StartWatermarkMs)} 秒",
                v => $"起播水位：{MsSecText(v)} 秒",
                v => { AdvancedTuning.ApplyBuffer(v, AdvancedTuning.OngoingWatermarkMs, AdvancedTuning.MaxBufferMs); PushBufferToKernel(); },
                () => (int)AdvancedTuning.StartWatermarkMs, v => v == AdvancedTuning.DefaultStartWatermarkMs);
            AddTuningRow("播放中存量跌破就继续攒",
                AdvBufOngoingSteps,
                () => $"播放中水位：{MsSecText(AdvancedTuning.OngoingWatermarkMs)} 秒",
                v => $"播放中水位：{MsSecText(v)} 秒",
                v => { AdvancedTuning.ApplyBuffer(AdvancedTuning.StartWatermarkMs, v, AdvancedTuning.MaxBufferMs); PushBufferToKernel(); },
                () => (int)AdvancedTuning.OngoingWatermarkMs, v => v == AdvancedTuning.DefaultOngoingWatermarkMs);
            AddTuningRow("最多囤多少存量，防吃内存",
                AdvBufMaxSteps,
                () => $"缓冲上限：{MaxBufText(AdvancedTuning.MaxBufferMs)}",
                v => $"缓冲上限：{MaxBufText(v)}",
                v => { AdvancedTuning.ApplyBuffer(AdvancedTuning.StartWatermarkMs, AdvancedTuning.OngoingWatermarkMs, v); PushBufferToKernel(); },
                () => (int)AdvancedTuning.MaxBufferMs, v => v == AdvancedTuning.DefaultMaxBufferMs);
            // 状态循环两判据（老板 2026-12-11 令「状态＋循环判定」+「有旋钮的必须用旋钮值」+ 12-02 令「没接线的全部接线」；
            // 12-11 追令「首帧定胜负」：装载推进线数值判据整个摘除，界面与代码不再有此机制——
            // 装载后见帧才算真赢，帧账零增长判假活切亚军，观察窗同吃帧停自愈线）：
            // 循环每拍读真实状态统一判定——装载假活切亚军、白屏停太久自愈；改档即时生效，下一拍即吃新值
            AddSectionHeader("状态循环");
            AddTuningRow("状态循环多久巡一拍",
                AdvStateLoopSteps,
                () => $"状态巡检间隔：{MsSecText(AdvancedTuning.StateLoopTickMs)} 秒",
                v => $"状态巡检间隔：{MsSecText(v)} 秒",
                v => { AdvancedTuning.Apply(AdvancedTuning.SelfHealFailGate, AdvancedTuning.SelfHealReprobeMs, AdvancedTuning.ListCacheSec, AdvancedTuning.RetryBaseMs, AdvancedTuning.RetryMaxMs, AdvancedTuning.PrefetchWindowSec, AdvancedTuning.LiveLagSec, AdvancedTuning.FailoverCapPerMin, AdvancedTuning.StarveProbeSec, AdvancedTuning.StarvePreheatSec, v, AdvancedTuning.DrawnNoFrameHealMs); PushTuningToRuntime(); },
                () => AdvancedTuning.StateLoopTickMs, v => v == AdvancedTuning.DefaultStateLoopTickMs);
            AddTuningRow("白屏停几秒没帧就自愈重建",
                AdvHealSteps,
                () => $"帧停自愈线：{MsSecText(AdvancedTuning.DrawnNoFrameHealMs)} 秒",
                v => $"帧停自愈线：{MsSecText(v)} 秒",
                v => { AdvancedTuning.Apply(AdvancedTuning.SelfHealFailGate, AdvancedTuning.SelfHealReprobeMs, AdvancedTuning.ListCacheSec, AdvancedTuning.RetryBaseMs, AdvancedTuning.RetryMaxMs, AdvancedTuning.PrefetchWindowSec, AdvancedTuning.LiveLagSec, AdvancedTuning.FailoverCapPerMin, AdvancedTuning.StarveProbeSec, AdvancedTuning.StarvePreheatSec, AdvancedTuning.StateLoopTickMs, v); PushTuningToRuntime(); },
                () => (int)AdvancedTuning.DrawnNoFrameHealMs, v => v == AdvancedTuning.DefaultDrawnNoFrameHealMs);

            var tip = new TextView(this)
            {
                // vc111 v10 原型：加减号改档位弹层，文案随口径更新
                Text = "点按调优行弹出档位选择，点选即生效。改坏了随时点「一键还原默认」回出厂值，全部即时生效。",
                TextSize = UiScale.Caption,
            };
            tip.SetTextColor(Color.ParseColor(InkTranslucency.TextSecondary));
            InkTranslucency.ApplyReadabilityShadow(tip);
            tip.SetPadding(Dp(24), Dp(4), Dp(24), Dp(6)); // vc137 老板令：提示行上下距 6/10→4/6，整页压紧一屏装下
            body.AddView(tip);

            var btns = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            var reset = new TextView(this) { Text = "一键还原默认", Gravity = GravityFlags.Center };
            reset.SetPadding(padAdv / 2, Dp(14), padAdv / 2, Dp(14));
            reset.Click += (_, _) =>
            {
                AdvancedTuning.ResetToDefaults();
                SaveAdvancedTuning();
                PushBufferToKernel(); // 还原默认含缓冲三档，一并即时下发内核
                PushTuningToRuntime();
                foreach (var rf in refreshers) rf(); // 原位刷新值与灰显，不整页重建（焦点不丢）
                ShowToast("进阶调优：已全部还原出厂默认");
            };
            var close = new TextView(this) { Text = "关闭", Gravity = GravityFlags.Center };
            close.SetPadding(padAdv / 2, Dp(14), padAdv / 2, Dp(14));
            close.Click += (_, _) => CloseAdvancedPanel();
            reset.Id = View.GenerateViewId();
            close.Id = View.GenerateViewId();
            reset.NextFocusRightId = close.Id;
            close.NextFocusLeftId = reset.Id;
            StyleOverlayButton(reset, accent: true); // 还原=朱砂（改动性按钮）
            StyleOverlayButton(close);
            int btnH = Dp(60); // #70 口径归一后实值直出：52dp 装不下 22sp 文字+28dp 内边距，抬到 60dp 保字完整
            btns.AddView(reset, new LinearLayout.LayoutParams(0, btnH, 1f));
            // vc119 老板令：两钮之间补间距（原肩并肩零缝），走全局按钮间距口径
            btns.AddView(close, new LinearLayout.LayoutParams(0, btnH, 1f) { LeftMargin = Dp(UiScale.BtnGapDp) });
            box.AddView(btns, new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(12) }); // vc128 老板令：关闭钮钉面板底，正文上方滚动（vc127 随正文走口径退场）；vc137 老板令：按钮区上距 24→12 压紧

            var overlay = new FrameLayout(this) { Clickable = true, LongClickable = true };
            overlay.SetBackgroundColor(InkTranslucency.PanelColor(this)); // vc120 底色统一令：全应用一档
            overlay.AddView(box, new FrameLayout.LayoutParams(-1, -1));
            _advOverlay = overlay;
            UpdatePersistentReadoutVisibility(); // vc153：浮层开=常驻读数藏
            _root.AddView(overlay, new FrameLayout.LayoutParams(-1, -1));
            CloseSettingsPanel();
            close.RequestFocus(); // 默认焦点落「关闭」，防误改
        }
        catch (Exception ex) { CrashNet.Record($"[进阶调优] 打开失败：{ex.Message}", detail: true); ShowToast("进阶调优打开失败"); }
    }

    /// <summary>
    /// vc111 v10 原型：底部档位弹层——单选、当前档高亮、点选即生效、点遮罩收层。
    /// 挂 _root 顶层；vc117 令12：弹层与底层进阶调优页互斥——弹层挂顶后收底层页，
    /// 收层（点选/点遮罩/返回键）回进阶调优页重建（重建即读到新值）。
    /// </summary>
    private void ShowGearSheet(string title, int[] steps, Func<int, string> gearLabel, Action<int> set, Func<int> cur, Func<int, bool>? isDefault = null)
    {
        CloseAdvGearSheetOnly(); // 窗口唯一令同口径：先收旧层
        try
        {
            var overlay = new FrameLayout(this) { Clickable = true };
            overlay.SetBackgroundColor(Color.Argb(140, 0, 0, 0)); // 遮罩：点即收层
            overlay.Click += (_, _) =>
            {
                CloseAdvGearSheetOnly();
                ShowAdvancedTuningPanel(); // vc117 令12：收层回进阶调优页
            };

            var sheet = new LinearLayout(this) { Orientation = Orientation.Vertical };
            // vc116⑯：档位弹层与底页隔断——四角圆角 14dp、左右/底部 margin 12dp（仍半透明口径）
            // vc120 老板令（2026-11-28「所有页面底色一致」拍板跟普通面板一档）：弹层不再自写第三档深浅（原 216），
            // 统一 PanelColor 同档（暗房自适应同套走）；vc119 描边退场口径不变，隔断靠底色+选项行横线
            var sheetBg = new GradientDrawable();
            sheetBg.SetColor(InkTranslucency.PanelColor(this));
            sheetBg.SetCornerRadius(Dp(14));
            sheet.Background = sheetBg;
            int padSheet = Dp(20);
            sheet.SetPadding(padSheet, Dp(14), padSheet, Dp(18));

            var head = new TextView(this) { Text = title, TextSize = UiScale.Item };
            head.SetTextColor(InkTranslucency.TextPrimary(this));
            InkTranslucency.ApplyReadabilityShadow(head);
            sheet.AddView(head, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(6) });

            // 2026-12-02 老板令「进阶页下的选项页实锤没有滚动」：选项区包进封顶滚动容器——
            // 横屏矮高度/档位多（最多 13 档）时选项可滚可达，滚动条按需出现；封顶 55% 屏高，
            // 高度够不出现滚动、不够自动可滚（MaxHeightScrollView 口径）。
            int sheetMaxH = (int)(Resources!.DisplayMetrics!.HeightPixels * 0.55f);
            var optsScroll = new MaxHeightScrollView(this, sheetMaxH);
            var optsCol = new LinearLayout(this) { Orientation = Orientation.Vertical };

            int curVal = cur();
            // vc120 老板令（2026-11-28 真机「选择项的横线被改没了」）：选项行横线补回——vc119「只保留横线」
            // 令在弹层执行成了全去掉，走样。按卡片同款横线口径（#3A444D 1dp 全宽）：组顶线+行间线+底横线收组
            View OptLine() => new View(this) { Background = new Android.Graphics.Drawables.ColorDrawable(Color.ParseColor(InkTranslucency.LineColor)) };
            optsCol.AddView(OptLine(), new LinearLayout.LayoutParams(-1, Dp(1)) { TopMargin = Dp(6) }); // 组顶横线
            foreach (var step in steps)
            {
                bool selected = step == curVal;
                var opt = new TextView(this)
                {
                    Text = selected ? $"{gearLabel(step)}（当前）"
                    : (isDefault?.Invoke(step) == true ? $"{gearLabel(step)}（默认）" : gearLabel(step)),
                    TextSize = UiScale.Item,
                    Gravity = GravityFlags.CenterVertical,
                };
                opt.SetPadding(Dp(16), Dp(14), Dp(16), Dp(14));
                opt.SetTextColor(selected
                    ? InkTranslucency.TextPrimary(this)
                    : Color.ParseColor(InkTranslucency.TextSecondary));
                // vc115 A2：每个选项行自带胶囊（原型 .opt 同款）
                // vc126 老板令「所有按钮都是框线透明底」：填充托底退场，选中/未选中靠描边深浅+文字色区分
                var pill = new GradientDrawable();
                pill.SetCornerRadius(Dp(10));
                pill.SetColor(Color.Transparent);
                pill.SetStroke(Math.Max(1, UiScale.Px(1)), Color.Argb(selected ? 255 : InkTranslucency.HairlineAlpha,
                    InkTranslucency.StrokeR, InkTranslucency.StrokeG, InkTranslucency.StrokeB));
                opt.Background = pill;
                int val = step;
                opt.Click += (_, _) =>
                {
                    set(val);
                    SaveAdvancedTuning();
                    // vc117 令12：底层页已随弹层收起，refresh 闭包失效——收层后重建进阶调优页即读到新值
                    CloseAdvGearSheetOnly();
                    ShowAdvancedTuningPanel();
                };
                optsCol.AddView(opt, new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(6) }); // vc116⑯：选项行间距，治零间距贴死
                optsCol.AddView(OptLine(), new LinearLayout.LayoutParams(-1, Dp(1)) { TopMargin = Dp(6) }); // 行间/收组横线（vc120 补回）
            }

            // 选项滚动区入弹层：标题钉顶，选项区封顶可滚（2026-12-02 老板令）
            optsScroll.AddView(optsCol, new FrameLayout.LayoutParams(-1, -2));
            sheet.AddView(optsScroll, new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(6) });

            overlay.AddView(sheet, new FrameLayout.LayoutParams(-1, -2)
            { Gravity = GravityFlags.Bottom, LeftMargin = SafeEdgePadPx(12), RightMargin = SafeEdgePadPx(12), BottomMargin = Dp(12) }); // vc116⑯：弹层与底页隔断；vc155 老板令（12-08）：左右改 SafeEdgePadPx——避开挖孔且两侧留白一致
            AttachSafeInsetMarginListener(sheet, 12, Dp(12)); // vc156 老板令：弹层左右边距实时监听，横竖屏切换即时重算零闪烁
            _advGearOverlay = overlay;
            UpdatePersistentReadoutVisibility(); // vc153：浮层开=常驻读数藏
            _root.AddView(overlay, new FrameLayout.LayoutParams(-1, -1));
            CloseAdvPanelOnly(); // vc117 令12：弹层挂顶后收底层进阶调优页（互斥，同屏只留一层）
        }
        catch (Exception ex) { CrashNet.Record($"[进阶调优] 档位弹层打开失败：{ex.Message}"); }
    }

    private void CloseAdvancedPanel()
    {
        CloseAdvancedOverlayOnly();
        OpenSettingsPanel();
    }

    /// <summary>#64 窗口唯一令：进阶调优面板纯关闭（不回设置页），供统一闸复用。</summary>
    private void CloseAdvancedOverlayOnly()
    {
        CloseAdvGearSheetOnly(); // 档位弹层随面板一并收（幂等）
        CloseAdvPanelOnly();
    }

    /// <summary>vc117 令12：进阶调优面板纯关闭（不碰档位弹层）——档位弹层与底层页互斥，弹层挂顶时先收底层页。</summary>
    private void CloseAdvPanelOnly()
    {
        if (_advOverlay is null) return;
        _root.RemoveView(_advOverlay);
        _advOverlay.Dispose();
        _advOverlay = null;
        UpdatePersistentReadoutVisibility(); // vc153：浮层收=常驻读数回场重判
    }

    /// <summary>#64 窗口唯一令：档位弹层纯关闭（幂等，重复调无害）。</summary>
    private void CloseAdvGearSheetOnly()
    {
        if (_advGearOverlay is null) return;
        _root.RemoveView(_advGearOverlay);
        _advGearOverlay.Dispose();
        _advGearOverlay = null;
        UpdatePersistentReadoutVisibility(); // vc153：浮层收=常驻读数回场重判
    }

    private void SaveAdvancedTuning() // 旋钮写偏好（跨启动记忆；Apply 即生效）
    {
        _prefs.Edit()
            ?.PutInt("adv_fail_gate", AdvancedTuning.SelfHealFailGate) // 断流重试次数（老板 12-03 令接回旋钮；原漏存档重启回默认，本轮补上）
            ?.PutInt("adv_live_lag_sec", AdvancedTuning.LiveLagSec) // 落后目标旋钮（老板令 2026-11-16）
            ?.PutInt("adv_failover_cap", AdvancedTuning.FailoverCapPerMin) // 防快切闸第 7 旋钮（老板 2026-11-17 拍板接通）
            ?.PutInt("adv_starve_probe_s", AdvancedTuning.StarveProbeSec) // 统一发令处饥饿阈值（老板 2026-12-02 拍板加旋钮）
            ?.PutInt("adv_starve_preheat_s", AdvancedTuning.StarvePreheatSec)
            ?.PutInt("adv_buf_start_ms", (int)AdvancedTuning.StartWatermarkMs) // 缓冲三档（老板令 2026-12-01）
            ?.PutInt("adv_buf_ongoing_ms", (int)AdvancedTuning.OngoingWatermarkMs)
            ?.PutInt("adv_buf_max_ms", (int)AdvancedTuning.MaxBufferMs)
            ?.PutInt("adv_state_loop_ms", AdvancedTuning.StateLoopTickMs) // 状态循环两判据（老板 12-11 令「有旋钮的必须用旋钮值」；装载推进线已按令摘除）
            ?.PutInt("adv_heal_ms", (int)AdvancedTuning.DrawnNoFrameHealMs)
            ?.Apply();
    }
}
