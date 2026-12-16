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

namespace TaoLive.Tv;

/// <summary>
/// 软件设置面板 + 三子页（崩溃日志全屏 / 自诊断 / 进阶调优）+ 显示大小档 + 三级跳。
/// UI 布局与文案照 vc53（eef464b MainActivity 对应段）；2.0 只接真实接线面：
/// 预检握手已接真（常驻循环预检，MainActivity.StartPrecheckLoop）；
/// 开机自启已接真（方案书收口批②：BootReceiver+开关行，BootReceiver.OnReceive 读同一份偏好）；
/// 后台预热开关真实控制开机全量预热与换台邻台预取。
/// </summary>
public partial class MainActivity
{
    // ---- 设置面板（v20 改版 2026-12-13 老板令：贴底全宽 5×2 等宽栅格——四开关打头、进阶调优收第一行
    //      末位，第二行源画质/画质档位/显示大小，诊断倒数第二、关于收尾；12 行收 10 行；标题居中、
    //      字号走 #68 语义字号令（老板 2026-12-13 令：标题不得比内容行小）；画质三行折叠直选，展开选项行垫底整行铺开、同时最多一个展开；
    //      内容高度封顶滚动；间距/字号全部随显示尺寸档缩放） ----
    private LinearLayout? _settingsPanel;
    private bool _settingsPanelOpen;
    private LinearLayout? _settingsRowsHost; // 两行栅格容器（每行一个横向 LinearLayout，等宽均分）
    private LinearLayout? _settingsOptionHost; // 展开选项行容器（垫底整行，收起时 Gone）
    private ScrollView? _settingsScroll;
    /// <summary>当前展开的选项行归属格（_settingsCells 下标；-1=全部收起）。同时最多一个展开。</summary>
    private int _settingsExpanded = -1;

    // ---- 全屏子页（自管面板：非 AlertDialog——对话框浮动容器吃边，真机全屏仍缩半屏） ----
    // 诊断页（v20 改版：运行统计/崩溃日志/自诊断三面板并成一页三页签；正文内容照手机真机截图，
    // 风格/按钮/逻辑照电视现状——页题＋页签＋滚动正文＋底部按钮行，与进阶调优页同构）
    private FrameLayout? _diagPageOverlay;
    private ScrollView? _diagPageScroll;
    private TextView? _diagPageBtnA, _diagPageBtnB; // 各页签按钮行（A=主按钮/清理/导出，B=关闭；单钮页签 B 为空）
    private TextView? _diagTab0, _diagTab1, _diagTab2;
    private int _diagPageTab; // 当前页签：0=运行台账 1=崩溃日志 2=自诊断
    private FrameLayout? _advOverlay;
    private ScrollView? _advScroll;
    /// <summary>进阶调优一行式旋钮行（v20 改版 2026-12-13 老板令）：每旋钮一行，左说明文本＋右全部档位
    /// 平铺横排、当前档纸白描边高亮；左右键行内移动预览档（临时预览不落账、OK 才生效、到头即停），
    /// 上下键换行（未确认预览回退生效档）；焦点账挂 C# 侧平行账（Tag 是 Java.Lang.Object，托管委托
    /// 存取两端都编译不过 CS0029/CS0039，照旧不挂 Tag）。</summary>
    private sealed class AdvKnobRow
    {
        public LinearLayout Row = null!;
        public List<TextView> Opts = null!;
        public int[] Steps = null!;
        public Func<int> Cur = null!;
        public Action<int> Set = null!;
        public bool ZeroAsUnlimited;
        public int Preview; // 预览档下标（进/换行时回退到生效档）
        public Action Render = null!; // 重绘当前档/预览档高亮
    }
    private readonly List<AdvKnobRow> _advKnobs = new();
    private TextView? _advResetBtn, _advCloseBtn;
    private FrameLayout? _licenseOverlay;
    private ScrollView? _licenseScroll;
    private TextView? _licenseCloseBtn;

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
    /// vc 先攒后切（与 Phone 包7 同步）：票焐热后立刻让备源在缓存攒水，攒满 7 秒回调切线
    /// （会话层三重闸把住：只在起播攒流期、备源仍是下一条才切）——切换瞬间秒出画不黑屏。</summary>
    private void OnSessionWeakFill(object? sender, SourceEndpoint endpoint)
    {
        if (sender is not SessionView s || !ReferenceEquals(s, _manager.Current)) return;
        if (s.CurrentChannel is not { } ch || !endpoint.IsValid) return;
        KickPrecheckSoon(); // 优化6：弱线沿踢预检（弱网才跑的事件驱动口径，健康点账本照旧）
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
                    StartBackupPrefill(ch, url, s, endpoint); // 灌水版：票焐热后备源建连灌水，攒满即秒切
                }
            }
            catch (Exception ex)
            {
                CrashNet.Record($"[预热] {ch.Name} 备线票焐热未成照常走既有自救：{ex.Message}", detail: true);
            }
        });
    }

    private TaoLive.Cache.BackupPrefill? _backupPrefill; // 灌水版：当前备源灌水器（换台/换线/出画即停）

    /// <summary>备源灌水器接线（与 Phone 包7 同步）：焐热的备源票交给 BackupPrefill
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
        ShowToast("请按遥控器「设置/菜单」键进入电视系统设置"); // ③文字指引
    }

    // —— 软件设置面板（设置键 4077 单击呼出；#18 老板令 2026-11-15：长按直达系统设置已删，保留三级跳给自启行用） ——

    private void ToggleSettingsPanel()
    {
        if (_settingsPanelOpen) CloseSettingsPanel(); else OpenSettingsPanel();
    }

    // —— 窗口唯一令（#64 老板令 2026-11-15）：打开任何窗口前先关掉其它所有窗口——
    //    不允许重叠，当前操作的窗口永远第一顺位且唯一。覆盖：频道抽屉/设置面板/退出确认弹窗/
    //    运行统计·崩溃日志/自诊断/进阶调优/开源许可。纯关闭不触发「返回设置页」收口。 ——

    /// <summary>统一闸：开新窗口前先关掉其它全部窗口（幂等，重复调无害）。</summary>
    private void EnforceSingleWindow()
    {
        if (_listOpen) ShowPlayer();      // 收频道抽屉回播放页（纯收起，画面本就没停）
        CloseSettingsPanel();             // 收设置面板
        if (_exitDialog is not null)      // 收退出确认弹窗
        {
            _exitDialog.Dismiss();
            _exitDialog = null;
            _exitNo = null;
            _exitYes = null;
        }
        CloseDiagPageOverlayOnly();
        CloseLicenseOverlayOnly();
        CloseAdvancedOverlayOnly();
        UpdateEpgVisibility(); // 跑马灯显隐单点（原型09：全屏页收起后按当前状态恢复）
    }

    private void OpenSettingsPanel()
    {
        EnforceSingleWindow(); // #64 窗口唯一令：开新先关旧
        _settingsPanel ??= BuildSettingsPanel();
        _settingsPanelOpen = true;
        RefreshSettingsRows();
        _settingsPanel.Visibility = ViewStates.Visible;
        // 从底部滑入（透明底，尽量少遮挡画面）
        var slide = new TranslateAnimation(0f, 0f, 420f, 0f) { Duration = 220 };
        _settingsPanel.StartAnimation(slide);
        // 焦点必须看得见：弹出后下一帧把焦点直接放到面板第一个可选行
        //（容器 RequestFocus 落空时焦点会留在底下的层里——真机「设置页光标选不中」根因）
        _settingsPanel.Post(() =>
        {
            if (_settingsCells.Count == 0) return;
            // 展开态进页焦点落展开格的当前选项（若有），否则落第一格
            if (_settingsExpanded >= 0 && _optionCells.Count > 0) _optionCells[0].RequestFocus();
            else _settingsCells[0].RequestFocus();
        });
    }

    private void CloseSettingsPanel()
    {
        _settingsPanelOpen = false;
        CollapseSettingsOptions(); // 返回收起时选项行一并收（下次打开为默认态）
        if (_settingsPanel != null) _settingsPanel.Visibility = ViewStates.Gone;
    }

    /// <summary>
    /// 设置面板（v20 改版 2026-12-13 老板令「5×2 等宽栅格、对称均匀、画面区整屏保留」）：
    /// 面板全宽贴底；10 格排 5 列×2 行等宽栅格——四开关打头、进阶调优收第一行末位，
    /// 第二行源画质（当前台）/画质档位/显示大小、诊断、关于·开源许可收尾；12 行收 10 行。
    /// 画质三行折叠直选：点行在面板内垫底整行铺开选项（等宽均分、当前项高亮），点选收起，
    /// 同时最多一个展开；标题居中、字号走 #68 语义字号令 Title（纸白加粗）；
    /// 键位说明收底部帮助行；内容多时行区封顶滚动。字号走 #68 语义字号令，间距走随档缩放的 Dp。
    /// </summary>
    private LinearLayout BuildSettingsPanel()
    {
        var panel = new LinearLayout(this) { Orientation = Orientation.Vertical };
        panel.SetBackgroundColor(InkTranslucency.PanelColor(this));
        panel.SetPadding(Dp(20), Dp(10), Dp(20), Dp(12));
        panel.Visibility = ViewStates.Gone;

        // 标题：居中不变；字号走 #68 语义字号令 Title（老板 2026-12-13 令：标题不得比内容行小——原照搬原型 13px 裸值比内容行还小）
        var title = new TextView(this) { Text = "── 软件设置 ──", TextSize = UiScale.Title, Gravity = GravityFlags.Center };
        title.SetTextColor(InkTranslucency.TextPrimary(this));
        title.SetTypeface(title.Typeface, TypefaceStyle.Bold);
        InkTranslucency.ApplyReadabilityShadow(title);
        panel.AddView(title, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(6) });

        // 行区 ScrollView：行多时整体可滚，面板高度不超出屏幕（滚动容器不截焦点）
        var maxHeight = (int)(Resources!.DisplayMetrics!.HeightPixels * 0.9f);
        _settingsScroll = new MaxHeightScrollView(this, maxHeight);
        _settingsRowsHost = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _settingsScroll.AddView(_settingsRowsHost, new FrameLayout.LayoutParams(-1, -2));

        // #19：说明收进底部帮助行（原每行下挂的操作提示统一收到这一行，全宽常驻不抢眼）
        var help = new TextView(this) { Text = "OK 确认 · 长按更多 · 返回收起", TextSize = UiScale.Caption, Gravity = GravityFlags.Center };
        help.SetTextColor(Color.ParseColor(InkTranslucency.TextSecondary));
        InkTranslucency.ApplyReadabilityShadow(help);
        help.SetPadding(Dp(14), Dp(8), Dp(14), Dp(4));

        panel.AddView(_settingsScroll, new FrameLayout.LayoutParams(-1, -2));
        panel.AddView(help, new FrameLayout.LayoutParams(-1, -2));
        _root.AddView(panel, new FrameLayout.LayoutParams(-1, -2)
        {
            Gravity = GravityFlags.Bottom, // 全宽贴底
        });
        return panel;
    }

    /// <summary>内容高度封顶的 ScrollView——行多则滚动；滚动容器不截焦点（否则上下键变成滚动面板）。</summary>
    private sealed class MaxHeightScrollView : ScrollView
    {
        private readonly int _maxHeight;
        public MaxHeightScrollView(Context c, int maxH) : base(c)
        {
            _maxHeight = maxH;
            HorizontalScrollBarEnabled = false;
            VerticalScrollBarEnabled = true; // 文案精简令 2026-12-04：滚动条保留，超出自动出现
            ScrollbarFadingEnabled = false; // 常驻不淡出（对齐手机端口径）
            ScrollBarStyle = ScrollbarStyles.InsideInset; // 内嵌占位不叠内容
            Focusable = false;
        }
        protected override void OnMeasure(int widthMeasureSpec, int heightMeasureSpec)
        {
            // vc113 修（与 Phone 同步）：原写法恒以 AtMost(_maxHeight) 覆盖父级高度规格——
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

    private void RefreshSettingsRows()
    {
        if (_settingsPanel is null || _settingsRowsHost is null) return;
        // 重建前记录焦点（#61 焦点实修：显式导航只走 _settingsCells/_optionCells，不含标签行）
        var focusedNow = CurrentFocus;
        int focusedIdx = focusedNow is null ? -1 : _settingsCells.IndexOf(focusedNow);
        int focusedOpt = focusedNow is null ? -1 : _optionCells.IndexOf(focusedNow);
        _settingsRowsHost.RemoveAllViews();
        _settingsCells.Clear();
        _settingsCellRow.Clear();
        _optionCells.Clear();

        // —— 栅格行构建（5 列等宽均分，左右对称、间距均匀） ——
        var row0 = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var row1 = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var optionHost = new LinearLayout(this) { Orientation = Orientation.Vertical, Visibility = ViewStates.Gone };

        void StyleCell(View cell)
        {
            var strong = StrongFocusDrawable(); // 焦点态加强皮：小格并排布局焦点要一眼可见
            cell.FocusChange += (_, e) =>
            {
                if (e.HasFocus) cell.Background = strong;
                else if (cell.Background == strong) cell.Background = null;
            };
        }

        // 格：左名称（纸白归一）＋右滑块/值（次级色）；点整格即切换（v20 第 1/5 项）
        LinearLayout MakeCell(string name, string? valueText, bool? switchOn, Action onClick, Action? onLongClick = null)
        {
            var cell = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            cell.SetGravity(GravityFlags.CenterVertical); // LinearLayout.Gravity 绑定只读，走 SetGravity
            cell.SetPadding(Dp(10), Dp(8), Dp(10), Dp(8));
            var label = new TextView(this) { Text = name, TextSize = UiScale.Item };
            label.SetTextColor(Color.ParseColor("#F7F5EE")); // 行文字归一纸白（v20 第 5 项，取消 #C9D6E2 混用）
            InkTranslucency.ApplyReadabilityShadow(label);
            label.SetSingleLine(true);
            cell.AddView(label, new LinearLayout.LayoutParams(0, -2, 1f));
            if (switchOn is { } on)
            {
                var sw = new SwitchView(this, on); // 真开关滑块：透明轨描边绘色（v20 第 1 项）
                cell.AddView(sw, new LinearLayout.LayoutParams(Dp(34), Dp(18)));
            }
            else if (valueText is not null)
            {
                var val = new TextView(this) { Text = valueText, TextSize = UiScale.Item };
                val.SetTextColor(Color.ParseColor(InkTranslucency.TextSecondary)); // 次级 #D8E2EC
                InkTranslucency.ApplyReadabilityShadow(val);
                val.SetSingleLine(true);
                cell.AddView(val, new LinearLayout.LayoutParams(-2, -2) { LeftMargin = Dp(6) });
            }
            cell.Clickable = true;
            cell.Focusable = true;
            cell.Click += (_, _) => onClick();
            if (onLongClick is not null) cell.LongClick += (_, _) => onLongClick();
            StyleCell(cell);
            return cell;
        }

        void AddCell(LinearLayout row, int visualRow, LinearLayout cell)
        {
            row.AddView(cell, new LinearLayout.LayoutParams(0, -2, 1f)
            {
                LeftMargin = Dp(3), RightMargin = Dp(3), TopMargin = Dp(2), BottomMargin = Dp(2),
            });
            _settingsCells.Add(cell);
            _settingsCellRow.Add(visualRow);
        }

        // 第一行：四开关打头、进阶调优收末位（老板 12-13 令栅格顺序）
        AddCell(row0, 0, MakeCell("开机自启", null, _prefs.GetBoolean("autostart_enabled", true),
            ToggleAutoStart, OpenAutoStartSettings)); // 长按=跳系统设置（三级跳照旧）
        AddCell(row0, 0, MakeCell("预检握手", null, _precheckEnabled, TogglePrecheck));
        AddCell(row0, 0, MakeCell("源订阅", null, _subEnabled,
            ToggleSubscription, RefreshSubscriptionNow)); // 长按=立即刷新合集
        AddCell(row0, 0, MakeCell("双网协同", null, _prefs.GetBoolean("multisource_boost", true), ToggleMultiSourceBoost));
        AddCell(row0, 0, MakeCell("进阶调优", "›", null, ShowAdvancedTuningPanel));
        // 第二行：源画质（当前台）、画质档位、显示大小、诊断、关于·开源许可（老板 12-13 令）
        // 「画质」行名改「源画质（当前台）」（v20 第 4 项）；▾/▴ 指示展开归属
        AddCell(row1, 1, MakeCell("源画质（当前台）", QualityLabel() + (_settingsExpanded == 5 ? " ▴" : " ▾"), null, () => ToggleSettingsExpand(5)));
        AddCell(row1, 1, MakeCell("画质档位", PresetName(AuraWiring.LoadPreset(_prefs)) + (_settingsExpanded == 6 ? " ▴" : " ▾"), null, () => ToggleSettingsExpand(6)));
        AddCell(row1, 1, MakeCell("显示大小", DisplaySizeLabel() + (_settingsExpanded == 7 ? " ▴" : " ▾"), null, () => ToggleSettingsExpand(7)));
        AddCell(row1, 1, MakeCell("诊断", "›", null, ShowDiagPage));
        AddCell(row1, 1, MakeCell("关于 · 开源许可", null, null, ShowLicensePanel));

        _settingsRowsHost.AddView(row0, new LinearLayout.LayoutParams(-1, -2));
        _settingsRowsHost.AddView(row1, new LinearLayout.LayoutParams(-1, -2));
        _settingsRowsHost.AddView(optionHost, new LinearLayout.LayoutParams(-1, -2));
        _settingsOptionHost = optionHost;

        // 展开态重建：选项行垫底整行铺开（同时最多一个展开，v20 第 3 项）
        if (_settingsExpanded == 5) BuildSourceQualityOptions();
        else if (_settingsExpanded == 6) BuildPresetOptions();
        else if (_settingsExpanded == 7) BuildDisplaySizeOptions();

        // 重建完成，焦点回原位（#61：走显式导航，含滚入可视）
        if (focusedOpt >= 0 && focusedOpt < _optionCells.Count) { _optionCells[focusedOpt].RequestFocus(); return; }
        if (focusedIdx >= 0) FocusSettingsCell(focusedIdx);
    }

    // —— 画质三行折叠直选（v20 第 3 项）：点行展开、点选收起，展开全在设置页内，不跳页 ——

    private void ToggleSettingsExpand(int cellIdx)
    {
        if (_settingsExpanded == cellIdx) { CollapseSettingsOptions(); FocusSettingsCell(cellIdx); return; }
        if (cellIdx == 5 && (_manager?.Current?.CurrentEndpoint?.Url ?? "").Length == 0) { ShowToast("进台后再选画质"); return; }
        CollapseSettingsOptions();
        _settingsExpanded = cellIdx;
        RefreshSettingsRows();
        // 焦点移到选项行当前项（纸白描边高亮，电视焦点唯一）
        if (_optionCells.Count > 0)
        {
            int cur = _optionCells.FindIndex(o => o.Tag?.ToString() == "cur");
            _optionCells[Math.Max(0, cur)].RequestFocus();
        }
        _settingsScroll?.Post(() => _settingsScroll.SmoothScrollTo(0, int.MaxValue));
    }

    private void CollapseSettingsOptions()
    {
        _settingsExpanded = -1;
        if (_settingsOptionHost is not null) _settingsOptionHost.RemoveAllViews();
        _optionCells.Clear();
    }

    /// <summary>选项行构建：等宽均分整行铺开，当前项高亮（Tag=cur 供焦点落位与重建定位）。</summary>
    private void AddOptionRow(IEnumerable<(string Label, bool Cur, Action Pick)> opts)
    {
        if (_settingsOptionHost is null) return;
        _settingsOptionHost.Visibility = ViewStates.Visible;
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        int gap = Dp(5);
        foreach (var (label, cur, pick) in opts)
        {
            var o = new TextView(this) { Text = cur ? label + " ✓" : label, TextSize = UiScale.Caption, Gravity = GravityFlags.Center };
            o.SetSingleLine(true);
            o.Clickable = true;
            o.Focusable = true;
            if (cur) o.Tag = "cur";
            o.Click += (_, _) => pick();
            StyleSettingsOption(o, cur);
            row.AddView(o, new LinearLayout.LayoutParams(0, -2, 1f) { LeftMargin = gap, RightMargin = gap, TopMargin = Dp(3) });
            _optionCells.Add(o);
            _settingsCells.Add(o); // 选项行算一行参与上下导航（v20 操作逻辑账）
            _settingsCellRow.Add(2);
        }
        _settingsOptionHost.AddView(row, new LinearLayout.LayoutParams(-1, -2));
    }

    /// <summary>栅格焦点加强皮：2px 纸白描边＋墨底加深＋圆角（老板 2026-12-13 令「看不清光标在哪行」——
    /// 5×2 小格并排后 1px 细边＋极淡底在亮画面上糊掉；只加强小格焦点态，不动全局 FocusDrawable 令牌）。</summary>
    private GradientDrawable StrongFocusDrawable()
    {
        var d = new GradientDrawable(GradientDrawable.Orientation.LeftRight, new int[] { 0, 0 });
        d.SetColor(Color.Argb(120, InkTranslucency.InkR, InkTranslucency.InkG, InkTranslucency.InkB));
        d.SetStroke(2, Color.Argb(InkTranslucency.FocusStrokeAlpha, InkTranslucency.PaperR, InkTranslucency.PaperG, InkTranslucency.PaperB));
        d.SetCornerRadius(Dp(8));
        return d;
    }

    /// <summary>选项样式：当前项=金色加粗＋✓常驻标记（不画框，与光标框分开）；焦点项=加强皮光标框（纸白描边）。</summary>
    private void StyleSettingsOption(TextView o, bool cur)
    {
        var strong = StrongFocusDrawable(); // 光标系：纸白描边框
        o.Background = null; // 当前态走文字层金色标记，不画框
        o.SetTextColor(Color.ParseColor(cur ? InkTranslucency.CurrentGold : InkTranslucency.TextSecondary));
        o.SetTypeface(o.Typeface, cur ? TypefaceStyle.Bold : TypefaceStyle.Normal);
        InkTranslucency.ApplyReadabilityShadow(o);
        o.FocusChange += (_, e) =>
        {
            if (e.HasFocus) { o.Background = strong; o.SetTextColor(Color.ParseColor("#F7F5EE")); o.SetTypeface(o.Typeface, TypefaceStyle.Bold); }
            else if (o.Background == strong) { o.Background = null; o.SetTextColor(Color.ParseColor(cur ? InkTranslucency.CurrentGold : InkTranslucency.TextSecondary)); o.SetTypeface(o.Typeface, cur ? TypefaceStyle.Bold : TypefaceStyle.Normal); }
        };
    }

    /// <summary>源画质（当前台）选项：智能→蓝光六级，按当前源记账落盘即时生效（原 CycleQuality 口径）。</summary>
    private void BuildSourceQualityOptions()
    {
        var url = _manager?.Current?.CurrentEndpoint?.Url ?? "";
        if (url.Length == 0) { ShowToast("进台后再选画质"); _settingsExpanded = -1; return; }
        long? cur = BitrateCaps.GetCap(url);
        (string, bool, Action)[] opts =
        {
            ("智能", cur is null, () => PickQuality(null)),
            ("流畅", cur == BitrateCapLadder.Fluent, () => PickQuality(BitrateCapLadder.Fluent)),
            ("标清", cur == BitrateCapLadder.Sd, () => PickQuality(BitrateCapLadder.Sd)),
            ("高清", cur == BitrateCapLadder.Hd, () => PickQuality(BitrateCapLadder.Hd)),
            ("超清", cur == BitrateCapLadder.Fhd, () => PickQuality(BitrateCapLadder.Fhd)),
            ("蓝光", cur == BitrateCapLadder.Bluray, () => PickQuality(BitrateCapLadder.Bluray)),
        };
        AddOptionRow(opts);
    }

    private void PickQuality(long? cap)
    {
        var url = _manager?.Current?.CurrentEndpoint?.Url ?? "";
        if (url.Length == 0) return;
        BitrateCaps.SetCap(url, cap);
        _bitrateCapKey = null; // 强制下一拍重查账套上限
        ShowToast($"画质：{BitrateCapLadder.NameOf(cap)}");
        CollapseSettingsOptions();
        RefreshSettingsRows();
        FocusSettingsCell(5); // 点选收起、焦点回父行（v20 操作逻辑账）
    }

    /// <summary>画质档位选项：自然/标准/影院/源质（2026-12-08 老板定稿令档位名）。</summary>
    private void BuildPresetOptions()
    {
        var cur = AuraWiring.LoadPreset(_prefs);
        (string, bool, Action)[] opts =
        {
            ("自然", cur == AuraQualityPreset.Natural, () => PickPreset(AuraQualityPreset.Natural)),
            ("标准", cur == AuraQualityPreset.Standard, () => PickPreset(AuraQualityPreset.Standard)),
            ("影院", cur == AuraQualityPreset.Cinema, () => PickPreset(AuraQualityPreset.Cinema)),
            ("源质", cur == AuraQualityPreset.Source, () => PickPreset(AuraQualityPreset.Source)),
        };
        AddOptionRow(opts);
    }

    private void PickPreset(AuraQualityPreset p)
    {
        AuraWiring.SetQualityPreset(_prefs!, p);
        ShowToast($"画质档位：{PresetName(p)}");
        CollapseSettingsOptions();
        RefreshSettingsRows();
        FocusSettingsCell(6);
    }

    /// <summary>显示大小选项：大/中/小（#77 档位重定档位名），选中重建界面即时生效。</summary>
    private void BuildDisplaySizeOptions()
    {
        var cur = DisplaySizeIndex(_prefs.GetFloat("ui_scale", 17f / 36f));
        (string, bool, Action)[] opts =
        {
            ("大", cur == 0, () => PickDisplaySize(0)),
            ("中", cur == 1, () => PickDisplaySize(1)),
            ("小", cur == 2, () => PickDisplaySize(2)),
        };
        AddOptionRow(opts);
    }

    private void PickDisplaySize(int idx)
    {
        _prefs.Edit()?.PutFloat("ui_scale", DisplaySizeSteps[idx])?.Apply();
        CollapseSettingsOptions();
        RebuildInPlace(); // 2026-12-16 八刀之七（老板令）：原地换皮——同页重建视图树，SurfaceView 不拆不重挂零黑屏
    }

    /// <summary>返回键收口：展开态先收选项（焦点回父行），再按才收面板（v20 操作逻辑账）。</summary>
    private bool HandleSettingsBack()
    {
        if (_settingsExpanded < 0) return false;
        int owner = _settingsExpanded;
        CollapseSettingsOptions();
        RefreshSettingsRows();
        FocusSettingsCell(owner);
        return true;
    }

    // —— 设置面板显式焦点导航（#61 真机实锤：系统焦点搜索在自实现布局上不可靠，照退出弹窗先例改显式接管） ——

    /// <summary>当前面板可聚焦格（添加序=视觉序：从左到右、从上到下；选项行=第 2 行）。</summary>
    private readonly List<View> _settingsCells = new();
    private readonly List<int> _settingsCellRow = new(); // 焦点行号账（与 _settingsCells 平行）：上下键按行跨
    private readonly List<View> _optionCells = new(); // 展开选项行（与 _settingsCells 尾段重合，重建/样式用；View 便于与焦点查找同型）

    /// <summary>焦点落到指定格并滚入可视区。</summary>
    private void FocusSettingsCell(int idx)
    {
        if (idx < 0 || idx >= _settingsCells.Count) return;
        var c = _settingsCells[idx];
        c.RequestFocus();
        _settingsScroll?.Post(() => _settingsScroll.SmoothScrollTo(0, Math.Max(0, TopInRowsHost(c) - c.Height)));
    }

    /// <summary>格相对滚动正文（_settingsRowsHost）的纵向位置：栅格行/选项行嵌套，Top 沿父链累加。</summary>
    private int TopInRowsHost(View c)
    {
        int top = 0;
        var v = c;
        while (v is not null && !ReferenceEquals(v, _settingsRowsHost))
        {
            top += v.Top;
            v = v.Parent as View;
        }
        return top;
    }

    /// <summary>方向键移焦点：左右=同行前/后一格（到头即停不环绕）；上下=按行号账跨行，目标行取水平最近格。
    /// 展开的选项行算一行参与上下导航。总是消费按键返回 true。</summary>
    private bool SettingsFocusMove(int dx, int dy)
    {
        if (_settingsCells.Count == 0) return true;
        var focusedNow = CurrentFocus;
        int idx = focusedNow is null ? -1 : _settingsCells.IndexOf(focusedNow);
        if (idx < 0) { FocusSettingsCell(0); return true; }
        if (dx != 0)
        {
            int row = _settingsCellRow[idx];
            int n = idx;
            // 行内左右只挪一格：邻格在界内且同行才动（原 for+break 写法 i++ 不可达，告警即错）
            if (dx > 0 && idx + 1 < _settingsCells.Count && _settingsCellRow[idx + 1] == row) n = idx + 1;
            else if (dx < 0 && idx - 1 >= 0 && _settingsCellRow[idx - 1] == row) n = idx - 1;
            if (n != idx) FocusSettingsCell(n);
            return true;
        }
        int curRow = _settingsCellRow[idx];
        int target = curRow + (dy > 0 ? 1 : -1);
        int best = -1;
        float curMid = _settingsCells[idx].Left + _settingsCells[idx].Width / 2f;
        for (int i = 0; i < _settingsCells.Count; i++)
        {
            if (_settingsCellRow[i] != target) continue;
            float mid = _settingsCells[i].Left + _settingsCells[i].Width / 2f;
            if (best < 0 || Math.Abs(mid - curMid) < Math.Abs(_settingsCells[best].Left + _settingsCells[best].Width / 2f - curMid)) best = i;
        }
        if (best >= 0) FocusSettingsCell(best);
        return true;
    }

    /// <summary>真开关滑块（v20 第 1 项）：透明轨描边绘色——开=绿描边绿钮、关=灰描边灰钮，自绘不引系统控件。</summary>
    private sealed class SwitchView(Context c, bool on) : View(c)
    {
        private readonly bool _on = on;
        protected override void OnDraw(Canvas? canvas)
        {
            if (canvas is null) return;
            var paint = new Paint(PaintFlags.AntiAlias);
            float w = Width, h = Height;
            float inset = h * 0.10f;
            float r = (h - inset * 2) / 2f;
            int track = Color.ParseColor(_on ? "#7ED182" : "#77828F");
            paint.SetStyle(Paint.Style.Stroke);
            paint.StrokeWidth = Math.Max(2f, h * 0.09f);
            paint.Color = new Color(track);
            canvas.DrawRoundRect(new RectF(inset, inset, w - inset, h - inset), r, r, paint);
            paint.SetStyle(Paint.Style.Fill); // 钮：开=靠右、关=靠左
            float d = (h - inset * 2) * 0.92f;
            float cy = h / 2f;
            float cx = _on ? w - inset - d / 2f : inset + d / 2f;
            canvas.DrawCircle(cx, cy, d / 2f, paint);
        }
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

    /// <summary>预检握手开关（vc53 v1.0.8 一比一；vc105 老板令以 93 为基线接回）：切换并持久化，
    /// 开=常驻循环预检+预热（共车道同起同停）随启停。</summary>
    private void TogglePrecheck()
    {
        _precheckEnabled = !_precheckEnabled;
        _prefs.Edit()?.PutBoolean("precheck_enabled", _precheckEnabled)?.Apply();
        if (_precheckEnabled) StartPrecheckLoop();
        else StopPrecheckLoop();
        RefreshSettingsRows();
        ShowToast(_precheckEnabled ? "预检握手：开" : "预检握手：关");
    }

    /// <summary>多源叠加加速开关（定稿条 1/4，老板 2026-12-03 拍板；电视端同步 2026-12-03）：即时生效不打断
    /// 播放——下一拍装载按新档位走（会话层 ResolveFeedUrlAsync 按总闸路由共享水代理）；关=库清账回单链路。
    /// 双通道（老板同日拍板）：网线主路+WiFi 辅路，套接字绑 WiFi 网；电视无蜂窝不弹流量引导（手机特有）。</summary>
    private void ToggleMultiSourceBoost()
    {
        var next = !_prefs.GetBoolean("multisource_boost", true);
        _prefs.Edit()?.PutBoolean("multisource_boost", next)?.Apply();
        SharedSegmentLibrary.MasterEnabled = next;
        if (!next) SharedSegmentLibrary.ClearAllPools();   // 关=回单链路：全池清账一点不多拉（令 3 按源分池：全局池＋全部按源池）
        RefreshSettingsRows();
        ShowToast(next ? "双网协同：开（网线+WiFi 双通道）" : "双网协同：关");
    }

    /// <summary>画质四档循环切档（2026-12-08 老板定稿令，电视端同步手机）：自然→标准→影院→源质循环，
    /// 点行即切、即时生效，经 AuraWiring 持久化并同步引擎；引擎任何异常只落日志，播放不受影响。</summary>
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

    /// <summary>加工站账行钩子（分树 2026-12-05）：版本分支实现（AI 版=AI 能力账）；无实现=调用剔除。</summary>
    partial void AppendStageAccount(ref string aiLine);

    // —— 内置订阅源（老板 2026-11-26 拍板「只做内置订阅」）：拉公开免费合集→按台名匹配→查重→试活→入库垫底 ——
    // 老板令 2026-11-26「拉源避开播放，不能影响播放」：播放/热备在跑一律暂缓，挂起待停播自动补跑；
    // 试活并发≤2、单次取样≤64KB，拉源流量绝不与播放抢道。

    private static bool _subEnabled = true; // 源订阅开关（默认开，与 Phone 同口径；启动读偏好回填，static 初始值仅影响读回前窗口）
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
        // 全量审核 2026-12-08：ThreadPool 同步阻塞改 Task.Run 真异步 await（与 Phone 同款）
        _ = Task.Run(async () =>
        {
            try
            {
                // 接线改道（2026-12-01 落码，与 Phone 同款）：壳层老收录通道已停用（返回 0 空转），收录职责归 L3 FeedSync——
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

    // —— 显示大小（真机反馈批 #61 尺寸回抬令 2026-11-15 19:3x：中档定「肉眼最舒适」=基准 20sp，
    // 三档整体重定标：大=2/3(24sp)、中=5/9(20sp)、小=1/3(12sp)，默认中；覆盖 #14 的 ×2/3 压缩口径） ——

    private static readonly float[] DisplaySizeSteps = { 21f / 36f, 17f / 36f, 13f / 36f }; // #77 档位重定：大21/中17/小13（换算实值÷基准36）
    private static readonly string[] DisplaySizeLabels = { "大", "中", "小" };

    private static int DisplaySizeIndex(float f)
    {
        for (int i = 0; i < DisplaySizeSteps.Length; i++)
            if (Math.Abs(DisplaySizeSteps[i] - f) < 0.01f) return i;
        return 1; // 未知值回落「中」
    }

    private string DisplaySizeLabel() => DisplaySizeLabels[DisplaySizeIndex(
        _prefs.GetFloat("ui_scale", 17f / 36f))];

    /// <summary>大→中→小循环，档位记忆；界面重建即时生效——真机反馈批#15 原地换皮：会话跨 Recreate 存活，
    /// 正在看的台不断流不重连。2026-12-16 八刀之七（老板令）：升级为真原地——不再 Recreate，
    /// 同页重建视图树，SurfaceView 不拆不重挂零黑屏。</summary>
    private void CycleDisplaySize()
    {
        int next = (DisplaySizeIndex(_prefs.GetFloat("ui_scale", 17f / 36f)) + 1) % DisplaySizeSteps.Length;
        _prefs.Edit()?.PutFloat("ui_scale", DisplaySizeSteps[next])?.Apply();
        RebuildInPlace(); // 原地重建浮层三段，播放层原样保留
    }

    // —— 画质档位（接线4，老板 2026-12-02 令「按源设置」）：设置行点按循环换档，按当前源记账落盘即时生效 ——

    /// <summary>当前源画质档读数：手动档显档名，无记账（智能档）显智能。</summary>
    private string QualityLabel()
    {
        var url = _manager?.Current?.CurrentEndpoint?.Url ?? "";
        return url.Length == 0 ? BitrateCapLadder.SmartName : BitrateCapLadder.NameOf(BitrateCaps.GetCap(url));
    }

    /// <summary>智能→流畅→标清→高清→超清→蓝光→智能循环（蓝光后再点回智能，点按循环天然覆盖反选）。
    /// 落账后强制泵内下一拍重查账套上限，面板行即时重读。</summary>
    private void CycleQuality()
    {
        var url = _manager?.Current?.CurrentEndpoint?.Url ?? "";
        if (url.Length == 0) { ShowToast("进台后再选画质"); return; }
        long? next = BitrateCaps.GetCap(url) switch
        {
            null => BitrateCapLadder.Fluent,
            BitrateCapLadder.Fluent => BitrateCapLadder.Sd,
            BitrateCapLadder.Sd => BitrateCapLadder.Hd,
            BitrateCapLadder.Hd => BitrateCapLadder.Fhd,
            BitrateCapLadder.Fhd => BitrateCapLadder.Bluray,
            _ => null, // 蓝光（或未知记账值）回智能
        };
        BitrateCaps.SetCap(url, next);
        _bitrateCapKey = null; // 强制下一拍重查账套上限
        RefreshSettingsRows();
        ShowToast($"画质：{BitrateCapLadder.NameOf(next)}");
    }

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

    // —— 诊断页（v20 改版 2026-12-13 老板令）：运行统计/崩溃日志/自诊断三面板并成一页三页签 ——
    // 正文内容照手机真机截图；风格、操作按钮与逻辑照电视现状（页题＋页签＋滚动正文＋底部按钮行，
    // 与进阶调优页同构）。运行台账只挂关闭；崩溃日志「一键清理」（朱砂）直接清＋关闭；自诊断「导出日志」＋关闭；
    // 默认焦点落页签行（老板 2026-12-13 令）；页签左右键即时切换、OK=焦点下移进按钮行。

    private void ShowDiagPage() => ShowDiagPageTab(0, focusTab: true); // 默认焦点落页签行（老板 2026-12-13 令：光标默认落点应在切换页签那一行）

    private void ShowDiagPageTab(int tab, bool focusTab)
    {
        EnforceSingleWindow(); // #64 窗口唯一令：开新先关旧
        try
        {
            _diagPageTab = tab;
            var box = new LinearLayout(this) { Orientation = Orientation.Vertical };
            int pad = Dp(24);
            box.SetPadding(pad, pad, pad, pad);
            box.SetBackgroundColor(InkTranslucency.PanelColorDeep(this)); // 全屏深底页（与进阶调优同构）

            var title = new TextView(this) { Text = "诊 断", TextSize = UiScale.Title, Gravity = GravityFlags.Center };
            title.SetTextColor(InkTranslucency.TextPrimary(this));
            InkTranslucency.ApplyReadabilityShadow(title);
            box.AddView(title, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(8) });

            // 页签行：三页签等宽对称，选中=白粗体＋纸白描边极淡底（同设置面板行焦点同构）
            _diagTab0 = MakeDiagTab("运行台账", 0);
            _diagTab1 = MakeDiagTab("崩溃日志", 1);
            _diagTab2 = MakeDiagTab("自诊断", 2);
            var tabs = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            tabs.AddView(_diagTab0, new LinearLayout.LayoutParams(0, -2, 1f) { RightMargin = Dp(6) });
            tabs.AddView(_diagTab1, new LinearLayout.LayoutParams(0, -2, 1f) { RightMargin = Dp(6) });
            tabs.AddView(_diagTab2, new LinearLayout.LayoutParams(0, -2, 1f));
            box.AddView(tabs, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(8) });

            var scroll = new ScrollView(this);
            var body = new TextView(this) { Text = "读取中…", TextSize = UiScale.Caption };
            body.SetTextIsSelectable(false);
            body.Focusable = false; // 正文不抢焦点，焦点只在页签/按钮间转
            body.SetTextColor(InkTranslucency.TextPrimary(this));
            InkTranslucency.ApplyReadabilityShadow(body);
            scroll.AddView(body);
            box.AddView(scroll, new LinearLayout.LayoutParams(-1, 0, 1f)); // 权重铺满
            _diagPageScroll = scroll;

            // 按钮行照各页签现状（60dp、宽度均分、危险/改动项朱砂焦点）
            var btns = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            int btnH = Dp(60);
            _diagPageBtnA = null;
            _diagPageBtnB = null;
            if (_diagPageTab == 0)
            {
                // 运行台账：只读聚合，无清理键防误操作，只挂「关闭」全宽
                var close = MakeDiagButton("关闭", CloseDiagPage, danger: false);
                btns.AddView(close, new LinearLayout.LayoutParams(-1, btnH));
                _diagPageBtnA = close;
            }
            else if (_diagPageTab == 1)
            {
                // 崩溃日志：「一键清理」（朱砂）直接清空不二次确认（老板 12-07 令）＋「关闭」
                var clean = MakeDiagButton("一键清理", CleanCrashLog, danger: true);
                var close = MakeDiagButton("关闭", CloseDiagPage, danger: false);
                clean.NextFocusRightId = close.Id; // 左右键显式互指，不靠焦点搜索
                close.NextFocusLeftId = clean.Id;
                btns.AddView(clean, new LinearLayout.LayoutParams(0, btnH, 1f));
                btns.AddView(close, new LinearLayout.LayoutParams(0, btnH, 1f));
                _diagPageBtnA = clean;
                _diagPageBtnB = close;
            }
            else
            {
                // 自诊断：「导出日志」＋「关闭」
                var export = MakeDiagButton("导出日志", ExportDiagLog, danger: false);
                var close = MakeDiagButton("关闭", CloseDiagPage, danger: false);
                export.NextFocusRightId = close.Id;
                close.NextFocusLeftId = export.Id;
                btns.AddView(export, new LinearLayout.LayoutParams(0, btnH, 1f));
                btns.AddView(close, new LinearLayout.LayoutParams(0, btnH, 1f));
                _diagPageBtnA = export;
                _diagPageBtnB = close;
            }
            box.AddView(btns, new LinearLayout.LayoutParams(-1, -2) { TopMargin = pad });

            var overlay = new FrameLayout(this) { Clickable = true, LongClickable = true }; // 吃掉触摸防穿透
            overlay.SetBackgroundColor(InkTranslucency.PanelColorDeep(this));
            overlay.AddView(box, new FrameLayout.LayoutParams(-1, -1));
            _diagPageOverlay = overlay;
            _root.AddView(overlay, new FrameLayout.LayoutParams(-1, -1));
            UpdateEpgVisibility(); // 全屏页打开收跑马灯（原型09）
            CloseSettingsPanel(); // 打开日志页即收起设置页，两层页面不叠显
            if (focusTab)
            {
                (_diagPageTab switch
                {
                    1 => _diagTab1,
                    2 => _diagTab2,
                    _ => _diagTab0,
                })?.RequestFocus();
            }
            else
            {
                _diagPageBtnB?.RequestFocus(); // 默认焦点落「关闭」防误清（照代码现状）
            }
            LoadDiagBody();
        }
        catch (Exception ex) { CrashNet.Record($"[诊断] 打开失败：{ex.Message}", detail: true); ShowToast("诊断打开失败"); }
    }

    /// <summary>页签视图：当前页签=金色加粗（不画框）；未选=次级字；光标=纸白描边加强皮；点按即切。</summary>
    private TextView MakeDiagTab(string label, int idx)
    {
        var t = new TextView(this) { Text = label, TextSize = UiScale.Item, Gravity = GravityFlags.Center };
        t.SetSingleLine(true);
        t.Clickable = true;
        t.Focusable = true;
        t.Click += (_, _) => DiagTabSwitch(idx);
        StyleDiagTab(t, idx);
        return t;
    }

    private void StyleDiagTab(TextView t, int idx)
    {
        bool cur = _diagPageTab == idx;
        var strong = StrongFocusDrawable(); // 光标系：纸白描边框
        t.Background = null; // 当前页签=金色加粗文字标记，不画框（与光标框分开）
        t.SetTextColor(Color.ParseColor(cur ? InkTranslucency.CurrentGold : InkTranslucency.TextSecondary));
        t.SetTypeface(t.Typeface, cur ? TypefaceStyle.Bold : TypefaceStyle.Normal);
        InkTranslucency.ApplyReadabilityShadow(t);
        t.FocusChange += (_, e) =>
        {
            if (e.HasFocus) { t.Background = strong; t.SetTextColor(Color.ParseColor("#F7F5EE")); t.SetTypeface(t.Typeface, TypefaceStyle.Bold); }
            else { StyleDiagTab(t, idx); }
        };
    }

    /// <summary>页签左右键即时切换（到头即停）；切换即重建正文与按钮行，焦点保持在页签行。</summary>
    private void DiagTabSwitch(int idx)
    {
        int next = Math.Min(2, Math.Max(0, idx));
        if (next == _diagPageTab && _diagPageOverlay is not null) return;
        ShowDiagPageTab(next, focusTab: true);
    }

    /// <summary>页签行左右键入口（MainActivity 键位分发调用）：当前焦点在页签上时切页签。</summary>
    private void DiagTabMove(int dir) => DiagTabSwitch(_diagPageTab + dir);

    private TextView MakeDiagButton(string label, Action onClick, bool danger)
    {
        int pad = Dp(24);
        var b = new TextView(this) { Text = label, Gravity = GravityFlags.Center };
        b.SetPadding(pad, Dp(14), pad, Dp(14));
        b.Click += (_, _) => onClick();
        b.Id = View.GenerateViewId();
        StyleOverlayButton(b, danger ? InkTranslucency.AccentFocusDrawable() : InkTranslucency.FocusDrawable());
        return b;
    }

    private void CleanCrashLog()
    {
        // 直接清理（老板令 2026-12-07「询问框可以直接去掉 清理就直接清理即可」）：不二次确认
        try
        {
            var path = new Java.IO.File(FilesDir, "taolive_crash.log");
            if (path.Exists()) System.IO.File.Delete(path.AbsolutePath!);
            ShowToast("崩溃日志已清空");
        }
        catch { ShowToast("清理失败，请重试"); }
        CloseDiagPage();
    }

    private void ExportDiagLog()
    {
        // 导出快照后台组装（#23 同条款：快照含 256KB 日志尾扫，不占主线程）
        _ = Task.Run(() =>
        {
            var path = DiagLog.Export(ApplicationContext!, BuildDiagSnapshot());
            CrashNet.Record(path is null ? "[诊断] 导出失败" : $"[诊断] 已导出：{path}");
            _main.Post(() => ShowToast(path is null ? "导出失败，请重试" : "已导出到文件管理器可见目录"));
        });
    }

    private void CloseDiagPage()
    {
        CloseDiagPageOverlayOnly();
        OpenSettingsPanel();
    }

    /// <summary>#64 窗口唯一令：诊断页纯关闭（不回设置页），供统一闸复用。</summary>
    private void CloseDiagPageOverlayOnly()
    {
        if (_diagPageOverlay is null) return;
        _root.RemoveView(_diagPageOverlay);
        _diagPageOverlay.Dispose();
        _diagPageOverlay = null;
        _diagPageScroll = null;
        _diagPageBtnA = null;
        _diagPageBtnB = null;
        _diagTab0 = null;
        _diagTab1 = null;
        _diagTab2 = null;
        UpdateEpgVisibility(); // 全屏页关闭恢复跑马灯（原型09）
    }

    /// <summary>按页签装载正文（后台读盘解析 #23；面板先开先关：回帖前校验面板还开着，关了就丢弃结果）。</summary>
    private void LoadDiagBody()
    {
        var scroll = _diagPageScroll;
        if (scroll is null) return;
        int tab = _diagPageTab;
        if (tab == 0)
        {
            var path = new Java.IO.File(FilesDir, "taolive_crash.log");
            string seed = path.Exists() ? "统计中…" : "（暂无运行台账）";
            if (scroll.GetChildAt(0) is TextView tv0) tv0.Text = seed;
            if (!path.Exists()) return;
            _ = Task.Run(() =>
            {
                var stats = BuildRunStats(DiagLog.FilterEssential(
                    System.IO.File.Exists(path.AbsolutePath!) ? ReadLogTail(path.AbsolutePath!, 1024 * 1024) : "（暂无运行台账）"));
                Java.Lang.ICharSequence seq = new Java.Lang.String(stats);
                _main.Post(() =>
                {
                    try { if (_diagPageOverlay != null && _diagPageTab == 0 && scroll.GetChildAt(0) is TextView tv) tv.TextFormatted = seq; }
                    catch { /* 面板已关：结果丢弃 */ }
                });
            });
        }
        else if (tab == 1)
        {
            var path = new Java.IO.File(FilesDir, "taolive_crash.log");
            if (!path.Exists()) { if (scroll.GetChildAt(0) is TextView tv1) tv1.Text = "（暂无崩溃日志）"; return; }
            if (scroll.GetChildAt(0) is TextView tv1b) tv1b.Text = "读取中…";
            _ = Task.Run(() =>
            {
                Java.Lang.ICharSequence? seq = null;
                try
                {
                    var text = ReadLogTail(path.AbsolutePath!, 64 * 1024);
                    if (text.Length > 16000) text = "…" + text[^16000..];
                    seq = FormatCrashLogLines(DiagLog.FilterEssential(text)); // 详级过滤：页面只显示必要
                }
                catch (Exception ex) { seq = new Java.Lang.String("读取失败：" + ex.Message); }
                var captured = seq;
                _main.Post(() =>
                {
                    try { if (_diagPageOverlay != null && _diagPageTab == 1 && scroll.GetChildAt(0) is TextView tv) tv.TextFormatted = captured!; }
                    catch { /* 面板已关：结果丢弃 */ }
                });
            });
        }
        else
        {
            if (scroll.GetChildAt(0) is TextView tv2) tv2.Text = "诊断中…";
            _ = Task.Run(() =>
            {
                Java.Lang.ICharSequence seq;
                try { seq = BuildDiagCheckLines(); }
                catch (Exception ex) { seq = new Java.Lang.String("诊断失败：" + ex.Message); }
                _main.Post(() =>
                {
                    try { if (_diagPageOverlay != null && _diagPageTab == 2 && scroll.GetChildAt(0) is TextView tv) tv.TextFormatted = seq; }
                    catch { /* 面板已关：结果丢弃 */ }
                });
            });
        }
    }

    /// <summary>崩溃日志级别着色（v20 第 2 项）：时间戳灰 #77828F，级别字母粗体着色——
    /// I=蓝 #5E9EDE、W=金 #C9A86A、E=橙红 #E07856；级别按行内容现判（台账无级别标记，按既有打点词归类）。</summary>
    private static Android.Text.ISpannable FormatCrashLogLines(string text)
    {
        var sb = new Android.Text.SpannableStringBuilder();
        var spans = new List<(int Start, int End, Android.Graphics.Color Color)>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Length == 0) { sb.Append('\n'); continue; }
            // 行格式「yyyy-MM-dd HH:mm:ss  正文」：时间戳 19 位灰显
            string ts = "", rest = line;
            if (line.Length > 20 && line[19] == ' ')
            {
                ts = line[..19];
                rest = line[19..].TrimStart();
            }
            char lv;
            if (line.Contains("未捕获异常", StringComparison.Ordinal) || line.Contains("(player error", StringComparison.Ordinal)
                || line.Contains("[ConnectFailure]", StringComparison.Ordinal) || line.Contains("失败", StringComparison.Ordinal)
                || line.Contains("异常", StringComparison.Ordinal) || line.Contains("错误", StringComparison.Ordinal)) lv = 'E';
            else if (line.Contains("退避", StringComparison.Ordinal) || line.Contains("停滞", StringComparison.Ordinal)
                || line.Contains("黑屏", StringComparison.Ordinal) || line.Contains("疑点", StringComparison.Ordinal)
                || line.Contains("暂缓", StringComparison.Ordinal) || line.Contains("未成", StringComparison.Ordinal)
                || line.Contains("降级", StringComparison.Ordinal) || line.Contains("重试", StringComparison.Ordinal)
                || line.Contains("跳过", StringComparison.Ordinal)) lv = 'W';
            else lv = 'I';
            int start = sb.Length();
            if (ts.Length > 0)
            {
                sb.Append(ts);
                spans.Add((start, sb.Length(), Android.Graphics.Color.ParseColor("#77828F")));
                sb.Append("  ");
            }
            int lvStart = sb.Length();
            sb.Append($"[{lv}]");
            spans.Add((lvStart, sb.Length(), Android.Graphics.Color.ParseColor(lv switch { 'E' => "#E07856", 'W' => "#C9A86A", _ => "#5E9EDE" })));
            sb.Append("  ");
            sb.Append(rest);
            sb.Append('\n');
        }
        foreach (var (s, e, c) in spans)
            sb.SetSpan(new Android.Text.Style.ForegroundColorSpan(c), s, e, Android.Text.SpanTypes.ExclusiveInclusive);
        return sb;
    }

    /// <summary>自诊断检查行（v20 第 5 项，内容照手机真机截图）：逐项 ✓=绿 #7ED182、!=金 #C9A86A。
    /// 数据照旧全部经现有公开接口/公开成员取数（BuildDiagSnapshot 同源），只换呈现。</summary>
    private Android.Text.ISpannable BuildDiagCheckLines()
    {
        var sb = new Android.Text.SpannableStringBuilder();
        var spans = new List<(int Start, int End, Android.Graphics.Color Color)>();
        foreach (var raw in BuildDiagSnapshot().Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("══", StringComparison.Ordinal) || line.StartsWith("——", StringComparison.Ordinal)) continue;
            string mark;
            if (line.StartsWith("网络", StringComparison.Ordinal)) mark = line.Contains("就绪", StringComparison.Ordinal) ? "✓" : "!";
            else if (line.StartsWith("播放", StringComparison.Ordinal)) mark = line.Contains("当前无会话", StringComparison.Ordinal) ? "!" : "✓";
            else if (line.StartsWith("内核", StringComparison.Ordinal)) mark = line.Contains("红", StringComparison.Ordinal) || line.Contains("灰", StringComparison.Ordinal) ? "!" : "✓";
            else if (line.StartsWith("运行日志", StringComparison.Ordinal)) mark = line.Contains("取流失败 0 条", StringComparison.Ordinal) && line.Contains("未捕获异常 0 条", StringComparison.Ordinal) ? "✓" : "!";
            else mark = "✓"; // 版本/时钟/加工站账：读出即正常
            int start = sb.Length();
            sb.Append(mark);
            spans.Add((start, sb.Length(), Android.Graphics.Color.ParseColor(mark == "✓" ? "#7ED182" : "#C9A86A")));
            sb.Append(' ');
            sb.Append(line);
            sb.Append('\n');
        }
        foreach (var (s, e, c) in spans)
            sb.SetSpan(new Android.Text.Style.ForegroundColorSpan(c), s, e, Android.Text.SpanTypes.ExclusiveInclusive);
        return sb;
    }

    /// <summary>子页面板骨架：标题 + 权重铺满的滚动正文 + 统一内边距。按钮行由各页自挂（键位各不同）。</summary>
    private (LinearLayout Box, int Pad) BuildOverlayPanel(string title, string body, out ScrollView scroll)
    {
        int pad = Dp(24);
        var box = new LinearLayout(this) { Orientation = Orientation.Vertical };
        box.SetPadding(pad, pad, pad, pad);
        box.SetBackgroundColor(InkTranslucency.PanelColor(this));
        var titleView = new TextView(this) { Text = title, TextSize = UiScale.Title };
        titleView.SetTextColor(InkTranslucency.TextPrimary(this));
        InkTranslucency.ApplyReadabilityShadow(titleView);
        box.AddView(titleView, new LinearLayout.LayoutParams(-2, -2) { BottomMargin = pad });
        scroll = new ScrollView(this);
        var bodyView = new TextView(this) { Text = body, TextSize = UiScale.Caption };
        bodyView.SetTextIsSelectable(false);
        bodyView.Focusable = false; // 正文不抢焦点，焦点只在按钮间转
        bodyView.SetTextColor(Color.ParseColor(InkTranslucency.TextSecondary));
        InkTranslucency.ApplyReadabilityShadow(bodyView);
        scroll.AddView(bodyView);
        box.AddView(scroll, new LinearLayout.LayoutParams(-1, 0, 1f)); // 权重铺满
        return (box, pad);
    }

    /// <summary>自管面板按钮统一描边（崩溃日志/自诊断/进阶调优共用，ui-remote 归一条款）。</summary>
    private void StyleOverlayButton(TextView b, GradientDrawable focusDrawable)
    {
        var idleBg = new ColorDrawable(Color.Argb(96, InkTranslucency.InkR, InkTranslucency.InkG, InkTranslucency.InkB));
        b.Focusable = true;
        b.Clickable = true;
        b.TextSize = UiScale.SubTitle; // 按钮=小标题档（老板 2026-12-13 统一字阶令），覆盖创建处旧字号，全软件按钮一档
        b.Background = idleBg;
        b.SetTextColor(Color.ParseColor(InkTranslucency.TextSecondary));
        InkTranslucency.ApplyReadabilityShadow(b);
        b.FocusChange += (_, ev) =>
        {
            if (ev.HasFocus) { b.Background = focusDrawable; b.SetTextColor(InkTranslucency.TextPrimary(this)); }
            else if (b.Background == focusDrawable) { b.Background = idleBg; b.SetTextColor(Color.ParseColor(InkTranslucency.TextSecondary)); }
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
                body = "TaoLive · Apache License 2.0\n\n许可文本缺失（NOTICE.txt 未随包），完整条款见项目仓库 LICENSE 文件。";
            }
            var (box, pad) = BuildOverlayPanel("关于：TaoLive", body, out var scroll);
            var btns = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            var close = new TextView(this) { Text = "关闭", Gravity = GravityFlags.Center };
            close.SetPadding(pad, Dp(14), pad, Dp(14));
            close.Click += (_, _) => CloseLicensePanel();
            close.Id = View.GenerateViewId();
            StyleOverlayButton(close, InkTranslucency.FocusDrawable());
            int btnH = Dp(60); // #70 口径归一后实值直出：52dp 装不下 22sp 文字+28dp 内边距，抬到 60dp 保字完整
            btns.AddView(close, new LinearLayout.LayoutParams(0, btnH, 1f));
            box.AddView(btns, new LinearLayout.LayoutParams(-1, -2) { TopMargin = pad });
            var overlay = new FrameLayout(this) { Clickable = true, LongClickable = true };
            overlay.SetBackgroundColor(InkTranslucency.PanelColor(this));
            overlay.AddView(box, new FrameLayout.LayoutParams(-1, -1));
            _licenseOverlay = overlay;
            _licenseScroll = scroll;
            _licenseCloseBtn = close;
            _root.AddView(overlay, new FrameLayout.LayoutParams(-1, -1));
            UpdateEpgVisibility(); // 全屏页打开收跑马灯（原型09）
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
        _licenseScroll = null;
        _licenseCloseBtn = null;
        UpdateEpgVisibility(); // 全屏页关闭恢复跑马灯（原型09）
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

        // 内核与水位：ExoPlayer（Media3）+ 按内存自适应的深水保满水位线
        string kernelLine;
        try
        {
            var am = (ActivityManager?)GetSystemService(ActivityService);
            var mi = new ActivityManager.MemoryInfo();
            am?.GetMemoryInfo(mi);
            // 开画闸三色（老板 2026-12-02 定稿）：快照纯文本以文字态呈现（绿=首帧已出/灰=攒流中/红=异常）
            kernelLine = $"内核：ExoPlayer（Media3）· 开画闸：{_gateDot switch { GateDotState.Opened => "绿（首帧已出）", GateDotState.Faulted => "红（异常）", _ => "灰（攒流中）" }} · 缓冲上限 {MaxBufText(AdvancedTuning.MaxBufferMs)} · 总内存 {mi.TotalMem / (1024L * 1024L * 1024L)}GB";
        }
        catch (Exception ex) { kernelLine = "内核：读取失败 " + ex.Message; }

        // 加工站账（分树 2026-12-05）：版本侧经 partial 钩子填写（AI 版=AI 能力账；无站版本=空行不占位）
        string aiLine = string.Empty;
        AppendStageAccount(ref aiLine);

        // 运行日志：从日志尾部统计现成打点（无日志文件按空账计，不挡诊断页）
        string tail = "";
        try { tail = DiagLog.ReadTail(System.IO.Path.Combine(FilesDir!.AbsolutePath!, "taolive_crash.log"), 256 * 1024); }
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

        return DiagLog.BuildSnapshot(versionLine, clockLine, networkLine, sessionLine, kernelLine, aiLine, startupLine,
            DiagLog.RecentFailuresFromLog(tail, 10));
    }

    /// <summary>
    /// 运行日志大小显示口径（真机反馈批 2026-11-15 修）：原整除 1024，日志不足 1KB 显示「0KB」，
    /// 与崩溃日志页「有内容」看似矛盾（实为同一文件同一账，纯显示口径）；改 KB 向上取整，空账明示「暂无日志」。
    /// </summary>
    private static string LogSizeLabel(int chars) =>
        chars == 0 ? "0KB（暂无日志）" : $"{Math.Max(1, (int)Math.Ceiling(chars / 1024.0))}KB";

    // —— 进阶调优面板：旋钮全量可调 + 每项讲清作用 + 一键还原 ——

    /// <summary>旋钮档位（确认键循环）。改动即存偏好并即时生效（方案书收口令：ProxyPort 假旋钮已删）。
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
    // 状态循环两判据（老板 2026-12-11 令「状态＋循环判定」+「有旋钮的必须用旋钮值」；毫秒存档，界面按秒展示；双线同步令：与手机端同口径。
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

    /// <summary>档位比较秩：「不限制」哨兵 0 在档位表末位当最大档（仅缓冲上限旋钮有此哨兵），
    /// 数值比较会把 0 当最小值——加减守卫、跳档、灰显全错位（+ 恒无效、− 跳档、到不限制全卡死）。
    /// vc3 全局秩修误伤第一旋钮（老板 12-03 真机「第一张加减调不到」实锤）：预防性换源灵敏度的 0
    /// 是真实最小档（立即换）不是哨兵——0 档时 + 被灰死、60 档时 − 被灰死。改旋钮自账
    /// zeroAsUnlimited：只有带「不限制」哨兵的旋钮把 0 当最大档，其余按数值比。</summary>
    private static int Rank(int v, bool zeroAsUnlimited) => zeroAsUnlimited && v == 0 ? int.MaxValue : v;

    /// <summary>缓冲三档改档即时下发内核（vc3 真机修 2026-12-02）：原只在内核工厂创建时下发一次，
    /// 内核进程级单实例——改档后要重启才吃到，与「新开的台生效」文案不符。改档即重发，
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
            box.SetPadding(padAdv, padAdv, padAdv, padAdv);
            box.SetBackgroundColor(InkTranslucency.PanelColorDeep(this)); // 底色加深一档，不跟画面亮度走
            var title = new TextView(this) { Text = "进阶调优", TextSize = UiScale.Title, Gravity = GravityFlags.Center };
            title.SetTextColor(InkTranslucency.TextPrimary(this));
            InkTranslucency.ApplyReadabilityShadow(title);
            box.AddView(title, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(8) });

            var scroll = new ScrollView(this);
            var body = new LinearLayout(this) { Orientation = Orientation.Vertical };
            scroll.AddView(body);
            box.AddView(scroll, new LinearLayout.LayoutParams(-1, 0, 1f));
            _advScroll = scroll;
            _advKnobs.Clear(); // 重建面板即重建焦点序列（窗口唯一令，旧面板已随关随清）

            // 一行式旋钮（v20 改版 2026-12-13 老板令）：每旋钮一行，左说明文本（名称＋默认值），
            // 右侧全部档位平铺横排、当前档纸白描边高亮，不折叠不下拉不展开铺行；
            // 左右键在行内选项间移动预览档（临时纸白预览、不落账、到头即停），OK 选中即生效落账；
            // 上下键换行（未确认的预览回退到生效档）；进页焦点落「关闭」，按上键进旋钮区末行。
            void AddKnob(string desc, int[] steps, Func<string> valueText, Action<int> set, Func<int> cur, bool zeroAsUnlimited = false, bool seconds = false)
            {
                var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
                row.SetGravity(GravityFlags.CenterVertical); // LinearLayout.Gravity 绑定只读，走 SetGravity
                row.SetPadding(Dp(12), Dp(3), Dp(12), Dp(3));
                row.Focusable = true;
                row.Clickable = true;

                var name = new TextView(this) { Text = desc, TextSize = UiScale.Caption, Gravity = GravityFlags.CenterVertical };
                name.SetTextColor(Color.ParseColor("#F7F5EE"));
                InkTranslucency.ApplyReadabilityShadow(name);
                name.SetSingleLine(true);
                name.Ellipsize = Android.Text.TextUtils.TruncateAt.End; // 三档兼容令：名称单行不换行，超宽省略号不挤破档位区
                row.AddView(name, new LinearLayout.LayoutParams(-2, -2));

                var optsHost = new LinearLayout(this) { Orientation = Orientation.Horizontal };
                optsHost.SetGravity(GravityFlags.CenterVertical); // LinearLayout.Gravity 绑定只读，走 SetGravity
                optsHost.SetPadding(Dp(8), 0, 0, 0);
                row.AddView(optsHost, new LinearLayout.LayoutParams(0, -2, 1f)); // 右侧档位区占满余宽

                var optViews = new List<TextView>();
                var idleBg = new GradientDrawable();
                idleBg.SetShape(ShapeType.Rectangle);
                idleBg.SetCornerRadius(Dp(999));
                idleBg.SetStroke(1, Color.Argb(56, InkTranslucency.PaperR, InkTranslucency.PaperG, InkTranslucency.PaperB));
                var curBg = InkTranslucency.FocusDrawable(); // 默认选中档=纸白描边＋极淡底（老板 2026-12-13 令：现在这个效果作默认选中）
                var strongBg = StrongFocusDrawable(); // 光标档=设置页同款加强皮（2px 纸白描边＋墨底加深，亮画面上看得清）

                for (int i = 0; i < steps.Length; i++)
                {
                    var o = new TextView(this) { Text = KnobOptionText(steps[i], zeroAsUnlimited, seconds), TextSize = UiScale.Caption, Gravity = GravityFlags.Center };
                    o.SetSingleLine(true);
                    o.Ellipsize = Android.Text.TextUtils.TruncateAt.End; // 三档兼容令：内容不换行，极端窄格走省略号不破版
                    o.SetPadding(Dp(7), Dp(1), Dp(7), Dp(1));
                    // 老板 2026-12-13 令：档位胶囊按实际空间自适应——均分剩余宽度铺满整行，大中小三档都铺满，不挤在右边
                    optsHost.AddView(o, new LinearLayout.LayoutParams(0, -2, 1f) { LeftMargin = Dp(3), RightMargin = Dp(3) });
                    optViews.Add(o);
                }

                var knob = new AdvKnobRow
                {
                    Row = row,
                    Opts = optViews,
                    Steps = steps,
                    Cur = cur,
                    Set = v => { set(v); SaveAdvancedTuning(); },
                    ZeroAsUnlimited = zeroAsUnlimited,
                    Preview = 0,
                };
                knob.Render = () =>
                {
                    int ci = Array.FindIndex(steps, s => Rank(s, zeroAsUnlimited) == Rank(cur(), zeroAsUnlimited));
                    if (ci < 0) ci = 0;
                    bool rowFocused = row.HasFocus; // 光标皮只在行聚焦时上（老板 2026-12-13 令「你自己看代码什么问题」定因修：
                    // 原实现 Preview 常驻=生效档，未聚焦行也画光标加强皮=每行选中档都被墨底皮盖住、金色选中标记整面板看不见、光标在哪行分不出）
                    for (int i = 0; i < optViews.Count; i++)
                    {
                        bool isCur = i == ci; // 默认选中档：金色加粗＋纸白描边框（老板 2026-12-13 令：现在这个效果作默认选中）
                        bool isCursor = rowFocused && i == knob.Preview; // 光标档：仅行聚焦时上加强皮（2px 描边＋墨底加深，与选中分开）
                        var o = optViews[i];
                        o.Background = isCursor ? strongBg : (isCur ? curBg : (Drawable)idleBg);
                        if (isCursor && !isCur)
                        {
                            o.SetTextColor(Color.ParseColor("#F7F5EE")); // 光标文字=设置页焦点口径（纸白加粗）
                            o.SetTypeface(o.Typeface, TypefaceStyle.Bold);
                        }
                        else
                        {
                            // 光标与选中同格：框跟光标（加强皮）、字跟选中（金色加粗）——两个标记都看得见
                            o.SetTextColor(Color.ParseColor(isCur ? InkTranslucency.CurrentGold : InkTranslucency.TextSecondary));
                            o.SetTypeface(o.Typeface, isCur ? TypefaceStyle.Bold : TypefaceStyle.Normal);
                        }
                    }
                };
                knob.Preview = Math.Max(0, Array.FindIndex(steps, s => Rank(s, zeroAsUnlimited) == Rank(cur(), zeroAsUnlimited)));
                row.FocusChange += (_, _) => knob.Render(); // 行焦点进出即重绘：光标皮跟行走，不滞留
                row.Click += (_, _) => CommitKnob(knob); // OK=选中即生效并落账
                body.AddView(row, new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(2) });
                _advKnobs.Add(knob);
                knob.Render();
            }

            // 旋钮账（vc12 死旋钮清理令「死的就去掉」）：现役十旋钮全量平铺，四组分类照现状。
            // 预防换源灵敏度/防快切闸改档后 PushTuningToRuntime 下发 L3（老板 2026-12-02 令「没接线的全部接线」）。
            void AddSectionHeader(string t)
            {
                var head = new TextView(this) { Text = t, TextSize = UiScale.SubTitle }; // 分类标题：小标题档（老板 2026-12-13 统一字阶令：标题＞小标题＞内容）
                head.SetTextColor(InkTranslucency.TextPrimary(this));
                head.SetTypeface(head.Typeface, TypefaceStyle.Bold);
                InkTranslucency.ApplyReadabilityShadow(head);
                head.SetSingleLine(true); // 三档兼容令：内容不换行
                head.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
                head.SetPadding(Dp(12), Dp(6), Dp(12), Dp(2));
                body.AddView(head, new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(2) });
            }

            AddSectionHeader("换线调度");
            AddKnob("预防换源灵敏度（默认 0）",
                AdvLagSecSteps,
                () => $"{AdvancedTuning.LiveLagSec}",
                v => { AdvancedTuning.Apply(AdvancedTuning.SelfHealFailGate, AdvancedTuning.SelfHealReprobeMs, AdvancedTuning.ListCacheSec, AdvancedTuning.RetryBaseMs, AdvancedTuning.RetryMaxMs, AdvancedTuning.PrefetchWindowSec, v, AdvancedTuning.FailoverCapPerMin); PushTuningToRuntime(); },
                () => AdvancedTuning.LiveLagSec, seconds: true); // 秒存档直显
            AddKnob("防快切闸（默认 10 次/分）",
                AdvFailoverCapSteps,
                () => $"{AdvancedTuning.FailoverCapPerMin}",
                v => { AdvancedTuning.Apply(AdvancedTuning.SelfHealFailGate, AdvancedTuning.SelfHealReprobeMs, AdvancedTuning.ListCacheSec, AdvancedTuning.RetryBaseMs, AdvancedTuning.RetryMaxMs, AdvancedTuning.PrefetchWindowSec, AdvancedTuning.LiveLagSec, v); PushTuningToRuntime(); },
                () => AdvancedTuning.FailoverCapPerMin, seconds: true); // 次数存档直显
            AddSectionHeader("断流自救");
            AddKnob("断流重试次数（默认 不限制）",
                AdvFailGateSteps,
                () => $"{AdvancedTuning.SelfHealFailGate}",
                v => { AdvancedTuning.Apply(v, AdvancedTuning.SelfHealReprobeMs, AdvancedTuning.ListCacheSec, AdvancedTuning.RetryBaseMs, AdvancedTuning.RetryMaxMs, AdvancedTuning.PrefetchWindowSec, AdvancedTuning.LiveLagSec, AdvancedTuning.FailoverCapPerMin, AdvancedTuning.StarveProbeSec, AdvancedTuning.StarvePreheatSec); PushTuningToRuntime(); },
                () => AdvancedTuning.SelfHealFailGate, zeroAsUnlimited: true, seconds: true); // 0=不限制哨兵（老板 12-04 令）；次数存档直显
            AddKnob("探活插队阈值（默认 300 秒）",
                AdvStarveProbeSteps,
                () => $"{AdvancedTuning.StarveProbeSec}",
                v => { AdvancedTuning.Apply(AdvancedTuning.SelfHealFailGate, AdvancedTuning.SelfHealReprobeMs, AdvancedTuning.ListCacheSec, AdvancedTuning.RetryBaseMs, AdvancedTuning.RetryMaxMs, AdvancedTuning.PrefetchWindowSec, AdvancedTuning.LiveLagSec, AdvancedTuning.FailoverCapPerMin, v, AdvancedTuning.StarvePreheatSec); PushTuningToRuntime(); },
                () => AdvancedTuning.StarveProbeSec, seconds: true); // 秒存档直显（300 不再被误显成 3）
            AddKnob("预热订阅插队阈值（默认 60 秒）",
                AdvStarvePreheatSteps,
                () => $"{AdvancedTuning.StarvePreheatSec}",
                v => { AdvancedTuning.Apply(AdvancedTuning.SelfHealFailGate, AdvancedTuning.SelfHealReprobeMs, AdvancedTuning.ListCacheSec, AdvancedTuning.RetryBaseMs, AdvancedTuning.RetryMaxMs, AdvancedTuning.PrefetchWindowSec, AdvancedTuning.LiveLagSec, AdvancedTuning.FailoverCapPerMin, AdvancedTuning.StarveProbeSec, v); PushTuningToRuntime(); },
                () => AdvancedTuning.StarvePreheatSec, seconds: true); // 秒存档直显（600 不再被误显成 6）
            AddSectionHeader("缓冲水位");
            AddKnob("起播水位（默认 7 秒）",
                AdvBufStartSteps,
                () => $"{MsSecText(AdvancedTuning.StartWatermarkMs)}",
                v => { AdvancedTuning.ApplyBuffer(v, AdvancedTuning.OngoingWatermarkMs, AdvancedTuning.MaxBufferMs); PushBufferToKernel(); },
                () => (int)AdvancedTuning.StartWatermarkMs);
            AddKnob("播放中水位（默认 60 秒）",
                AdvBufOngoingSteps,
                () => $"{MsSecText(AdvancedTuning.OngoingWatermarkMs)}",
                v => { AdvancedTuning.ApplyBuffer(AdvancedTuning.StartWatermarkMs, v, AdvancedTuning.MaxBufferMs); PushBufferToKernel(); },
                () => (int)AdvancedTuning.OngoingWatermarkMs);
            AddKnob("缓冲上限（默认 不限制）",
                AdvBufMaxSteps,
                () => $"{AdvancedTuning.MaxBufferMs}",
                v => { AdvancedTuning.ApplyBuffer(AdvancedTuning.StartWatermarkMs, AdvancedTuning.OngoingWatermarkMs, v); PushBufferToKernel(); },
                () => (int)AdvancedTuning.MaxBufferMs,
                zeroAsUnlimited: true); // 本旋钮 0=「不限制」哨兵当最大档
            AddSectionHeader("状态循环");
            AddKnob("状态巡检间隔（默认 0.3 秒）",
                AdvStateLoopSteps,
                () => $"{MsSecText(AdvancedTuning.StateLoopTickMs)}",
                v => { AdvancedTuning.Apply(AdvancedTuning.SelfHealFailGate, AdvancedTuning.SelfHealReprobeMs, AdvancedTuning.ListCacheSec, AdvancedTuning.RetryBaseMs, AdvancedTuning.RetryMaxMs, AdvancedTuning.PrefetchWindowSec, AdvancedTuning.LiveLagSec, AdvancedTuning.FailoverCapPerMin, AdvancedTuning.StarveProbeSec, AdvancedTuning.StarvePreheatSec, v, AdvancedTuning.DrawnNoFrameHealMs); PushTuningToRuntime(); },
                () => AdvancedTuning.StateLoopTickMs);
            AddKnob("帧停自愈线（默认 2 秒）",
                AdvHealSteps,
                () => $"{MsSecText(AdvancedTuning.DrawnNoFrameHealMs)}",
                v => { AdvancedTuning.Apply(AdvancedTuning.SelfHealFailGate, AdvancedTuning.SelfHealReprobeMs, AdvancedTuning.ListCacheSec, AdvancedTuning.RetryBaseMs, AdvancedTuning.RetryMaxMs, AdvancedTuning.PrefetchWindowSec, AdvancedTuning.LiveLagSec, AdvancedTuning.FailoverCapPerMin, AdvancedTuning.StarveProbeSec, AdvancedTuning.StarvePreheatSec, AdvancedTuning.StateLoopTickMs, v); PushTuningToRuntime(); },
                () => (int)AdvancedTuning.DrawnNoFrameHealMs);

            var tip = new TextView(this)
            {
                Text = "右侧全档平铺，左右键选档、OK 生效；上下键换行，返回键收起；改坏了点「一键还原默认」回出厂",
                TextSize = UiScale.Caption,
                Gravity = GravityFlags.Center,
            };
            tip.SetTextColor(Color.ParseColor(InkTranslucency.TextSecondary));
            InkTranslucency.ApplyReadabilityShadow(tip);
            tip.SetPadding(Dp(12), Dp(6), Dp(12), Dp(4));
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
                foreach (var k in _advKnobs) { k.Preview = Math.Max(0, Array.FindIndex(k.Steps, s => Rank(s, k.ZeroAsUnlimited) == Rank(k.Cur(), k.ZeroAsUnlimited))); k.Render(); } // 原位刷新值与预览，不整页重建（焦点不丢）
                ShowToast("进阶调优：已全部还原出厂默认");
            };
            var close = new TextView(this) { Text = "关闭", Gravity = GravityFlags.Center };
            close.SetPadding(padAdv / 2, Dp(14), padAdv / 2, Dp(14));
            close.Click += (_, _) => CloseAdvancedPanel();
            reset.Id = View.GenerateViewId();
            close.Id = View.GenerateViewId();
            StyleOverlayButton(reset, InkTranslucency.AccentFocusDrawable()); // 还原=朱砂（改动性按钮）
            StyleOverlayButton(close, InkTranslucency.FocusDrawable());
            _advResetBtn = reset;
            _advCloseBtn = close;
            int btnH = Dp(60); // #70 口径归一后实值直出，抬到 60dp 保字完整
            btns.AddView(reset, new LinearLayout.LayoutParams(0, btnH, 1f));
            btns.AddView(close, new LinearLayout.LayoutParams(0, btnH, 1f));
            box.AddView(btns, new LinearLayout.LayoutParams(-1, -2) { TopMargin = padAdv });

            var overlay = new FrameLayout(this) { Clickable = true, LongClickable = true };
            overlay.SetBackgroundColor(InkTranslucency.PanelColorDeep(this));
            overlay.AddView(box, new FrameLayout.LayoutParams(-1, -1));
            _advOverlay = overlay;
            _root.AddView(overlay, new FrameLayout.LayoutParams(-1, -1));
            UpdateEpgVisibility(); // 全屏页打开收跑马灯（原型09）
            CloseSettingsPanel();
            close.RequestFocus(); // 默认焦点落「关闭」，防误改（照代码现状）
        }
        catch (Exception ex) { CrashNet.Record($"[进阶调优] 打开失败：{ex.Message}", detail: true); ShowToast("进阶调优打开失败"); }
    }

    /// <summary>档位值文案：毫秒存档按秒展示（0.6/1.2 口径）；秒/次数存档（seconds=true）直显——
    /// 2026-12-13 老板真机令修：秒存档 300 被旧「毫秒按秒」分支误除 100 显成「3」，按单位分道根治。</summary>
    private static string KnobOptionText(int v, bool zeroAsUnlimited, bool seconds = false)
    {
        if (zeroAsUnlimited && v == 0) return "不限制";
        if (seconds) return v.ToString(System.Globalization.CultureInfo.InvariantCulture); // 秒/次数存档直显（30/60/120/300）
        return MsSecText(v); // 毫秒存档按秒展示：整秒不带小数，非整秒保留一位（0.6/1.2 口径）
    }

    /// <summary>OK 确认：预览档落账生效（改档即时下发），原位重绘。</summary>
    private void CommitKnob(AdvKnobRow knob)
    {
        knob.Set(knob.Steps[knob.Preview]);
        knob.Render();
    }

    private void CloseAdvancedPanel()
    {
        CloseAdvancedOverlayOnly();
        OpenSettingsPanel();
    }

    /// <summary>焦点落到指定焦点位并滚入可视区（#61 同口径：焦点必须看得见）。
    /// 旋钮行/按钮行直挂滚动正文，锚取自身。</summary>
    private void FocusAdvCell(int idx)
    {
        View? target = idx >= 0 && idx < _advKnobs.Count ? _advKnobs[idx].Row
            : idx == _advKnobs.Count ? _advResetBtn
            : idx == _advKnobs.Count + 1 ? _advCloseBtn
            : null;
        if (target is null) return;
        target.RequestFocus();
        if (ReferenceEquals(target.Parent, _advScroll?.GetChildAt(0))) // 按钮行在滚动区外，不参与滚入
            _advScroll?.Post(() => _advScroll.SmoothScrollTo(0, Math.Max(0, target.Top - target.Height)));
    }

    /// <summary>进阶调优显式焦点导航（v20 改版一行式）：
    /// 左右=旋钮行内移动预览档（到头即停不回绕；离开行回退生效档）；按钮行左右=两钮互移；
    /// 上下=跨行（旋钮区 0..n-1，按钮行 n）；进页焦点落「关闭」，按上键进旋钮区末行。
    /// 封顶/到底停在原位不环绕；总是消费按键返回 true。</summary>
    private bool AdvFocusMove(int dx, int dy)
    {
        var cur = CurrentFocus;
        int knobIdx = cur is null ? -1 : _advKnobs.FindIndex(k => ReferenceEquals(k.Row, cur));
        if (dx != 0)
        {
            if (knobIdx >= 0)
            {
                var k = _advKnobs[knobIdx];
                int n = Math.Min(k.Opts.Count - 1, Math.Max(0, k.Preview + dx)); // 到头即停
                if (n != k.Preview) { k.Preview = n; k.Render(); }
                return true;
            }
            if (ReferenceEquals(cur, _advResetBtn) && dx > 0) _advCloseBtn?.RequestFocus();
            else if (ReferenceEquals(cur, _advCloseBtn) && dx < 0) _advResetBtn?.RequestFocus();
            return true;
        }
        if (knobIdx >= 0)
        {
            // 离开旋钮行：未确认的预览回退到生效档
            var k = _advKnobs[knobIdx];
            k.Preview = Math.Max(0, Array.FindIndex(k.Steps, s => Rank(s, k.ZeroAsUnlimited) == Rank(k.Cur(), k.ZeroAsUnlimited)));
            k.Render();
            int next = knobIdx + dy;
            if (next >= 0 && next < _advKnobs.Count) FocusAdvCell(next);
            else if (next >= _advKnobs.Count) FocusAdvCell(_advKnobs.Count); // 末行下键进按钮行
            return true;
        }
        if (ReferenceEquals(cur, _advResetBtn) || ReferenceEquals(cur, _advCloseBtn))
        {
            if (dy < 0) FocusAdvCell(_advKnobs.Count - 1); // 按上键进旋钮区末行
            return true;
        }
        if (_advKnobs.Count > 0) FocusAdvCell(_advKnobs.Count - 1); // 焦点异常兜底：进旋钮区末行
        return true;
    }

    /// <summary>#64 窗口唯一令：进阶调优面板纯关闭（不回设置页），供统一闸复用。</summary>
    private void CloseAdvancedOverlayOnly()
    {
        if (_advOverlay is null) return;
        _root.RemoveView(_advOverlay);
        _advOverlay.Dispose();
        _advOverlay = null;
        _advScroll = null;
        _advKnobs.Clear();
        _advResetBtn = null;
        _advCloseBtn = null;
        UpdateEpgVisibility(); // 全屏页关闭恢复跑马灯（原型09）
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
