using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Net.Wifi;
using Android.OS;

namespace TaoLive2.Shell.Rec;

/// <summary>
/// 录制前台服务（PRD 4.5 后台运行保障）：录制期长驻，mediaPlayback 类型 + 低重要性通知通道
/// （可折叠不发声，PRD「后台静默」修正为「低打扰」口径）；通知随录制进度刷新，回应用=回壳。
/// 无录制任务时自撤（Sync 统一出入口）。服务本身不碰录制引擎——引擎在进程内泵上，服务只持进程与通知。
/// </summary>
[Service(Name = "com.taotv.shell.RecForegroundService",
         Enabled = true,
         Exported = false,
         ForegroundServiceType = ForegroundService.TypeMediaPlayback)]
public class RecForegroundService : Service
{
    private const int NotifyId = 3041;
    private const string ChannelId = "taotv_recording";
    private const string DoneChannelId = "taotv_rec_done";
    // 在班守卫（Run#48742233420 实锤）：startForegroundService 后 42ms 内被 StopService，
    // 系统判 ForegroundServiceDidNotStartInTimeException 直接杀进程——升前台前不许撤
    private static volatile bool _fgStarted;
    // 录制期唤醒锁（Run#50447089682 江西实锤：起录 90 秒后进程被冻结/打盹断网，零增长干等
    // 4 小时到窗末零成片——前台服务不豁免 Doze 网络休眠）：录制/裁剪在班即持 PARTIAL_WAKE_LOCK
    // + WIFI_FULL_HIGH_PERF 锁，息屏打盹不断流；无任务撤服务时释放，不白耗电
    private static PowerManager.WakeLock? _wake;
    private static WifiManager.WifiLock? _wifi;

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        // 升前台第一动作（5 秒死线），装配调度器放其后
        var title = intent?.GetStringExtra(ExtraTitle) ?? "录制中";
        var text = intent?.GetStringExtra(ExtraText) ?? "";
        StartForeground(NotifyId, BuildNotification(title, text, progress: -1));
        _fgStarted = true;
        AcquireLocks(this);
        // 开机/服务点火即装配调度器（账本+恢复扫描）；壳启动路径经壳 OnCreate 同款装配，幂等。
        // 账本走 Open 共享单例（Run#49217868424 实锤：此处曾 new 独立实例，调度器状态机与界面层账实两本）
        RecScheduler.I.EnsureStarted(this, RecLedger.Open(FilesDir!.AbsolutePath));
        return StartCommandResult.NotSticky;
    }

    public override void OnDestroy()
    {
        ReleaseLocks();
        base.OnDestroy();
    }

    private static void AcquireLocks(Context ctx)
    {
        try
        {
            if (_wake is null)
            {
                var pm = ctx.GetSystemService(Context.PowerService) as PowerManager;
                _wake = pm?.NewWakeLock(WakeLockFlags.Partial, "taotv:rec");
                _wake?.SetReferenceCounted(false);
            }
            if (_wake is not null && !_wake.IsHeld) _wake.Acquire();
        }
        catch { /* 锁失败不拖垮录制 */ }
        try
        {
            if (_wifi is null)
            {
                var wm = ctx.GetSystemService(Context.WifiService) as WifiManager;
                _wifi = wm?.CreateWifiLock(Android.Net.WifiMode.FullHighPerf, "taotv:recwifi");
                _wifi?.SetReferenceCounted(false);
            }
            if (_wifi is not null && !_wifi.IsHeld) _wifi.Acquire();
        }
        catch { /* 锁失败不拖垮录制 */ }
    }

    private static void ReleaseLocks()
    {
        try { if (_wake is not null && _wake.IsHeld) _wake.Release(); } catch { }
        try { if (_wifi is not null && _wifi.IsHeld) _wifi.Release(); } catch { }
    }

    /// <summary>同步出入口：有录制中任务=起服务刷通知；无=撤服务（幂等，泵拍与状态沿都调）。
    /// 撤服务以在班守卫为前提：服务未升前台（OnStartCommand 未跑）时只跳过不撤，防系统杀进程。</summary>
    public static void Sync(Context ctx, RecLedger ledger)
    {
        try
        {
            var rec = ledger.All.FirstOrDefault(t => t.State == RecTaskEntity.Recording || t.State == RecTaskEntity.Trimming);
            var intent = new Intent(ctx, typeof(RecForegroundService));
            if (rec is null)
            {
                if (_fgStarted)
                {
                    ctx.StopService(intent);
                    _fgStarted = false;
                }
                return;
            }
            bool trimming = rec.State == RecTaskEntity.Trimming; // 裁剪期前台服务保持在班（进程不能撤，撤了裁剪就断）
            intent.PutExtra(ExtraTitle, (trimming ? "正在裁剪：" : "正在录制：") + rec.Program);
            intent.PutExtra(ExtraText, $"{rec.ChannelName} · 进度 {ProgressOf(rec)}%");
            if (OperatingSystem.IsAndroidVersionAtLeast(26))
                ctx.StartForegroundService(intent);
            else
                ctx.StartService(intent);
            // 通知内容刷新（服务已在班时经通知管理器直刷，不重入 StartForeground）
            var nm = ctx.GetSystemService(Context.NotificationService) as NotificationManager;
            nm?.Notify(NotifyId, BuildNotification((trimming ? "正在裁剪：" : "正在录制：") + rec.Program,
                $"{rec.ChannelName} · 进度 {ProgressOf(rec)}%", ProgressOf(rec)));
        }
        catch { /* 通知失败不拖垮录制 */ }
    }

    /// <summary>录制完成通知（PRD 设置项「录制完成通知」；低重要性通道）。</summary>
    public static void NotifyDone(Context ctx, RecTaskEntity t)
    {
        try
        {
            var nm = ctx.GetSystemService(Context.NotificationService) as NotificationManager;
            if (OperatingSystem.IsAndroidVersionAtLeast(26) && nm?.GetNotificationChannel(DoneChannelId) is null)
            {
                var ch = new NotificationChannel(DoneChannelId, "录制完成", NotificationImportance.Low);
                ch.Description = "录制结束后提醒";
                ch.SetShowBadge(false);
                nm?.CreateNotificationChannel(ch);
            }
            var back = new Intent(ctx, typeof(TaoLive2.Shell.MainActivity));
            var pi = PendingIntent.GetActivity(ctx, 1, back, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
            var builder = OperatingSystem.IsAndroidVersionAtLeast(26)
                ? new Notification.Builder(ctx, DoneChannelId)
                : new Notification.Builder(ctx);
            builder.SetSmallIcon(Resource.Drawable.ic_fg)
                   .SetContentTitle("录制完成")
                   .SetContentText($"{t.Program} · 已存入合集「{t.Album}」")
                   .SetContentIntent(pi)
                   .SetAutoCancel(true);
            nm?.Notify(NotifyId + 1, builder.Build()!);
        }
        catch { }
    }

    private static int ProgressOf(RecTaskEntity t)
    {
        var now = DateTimeOffset.Now.ToUnixTimeSeconds();
        var span = Math.Max(1, t.EndEpoch - t.StartEpoch);
        return Math.Clamp((int)((now - t.StartEpoch) * 100 / span), 0, 100);
    }

    private const string ExtraTitle = "rec_title";
    private const string ExtraText = "rec_text";

    private static Notification BuildNotification(string title, string text, int progress)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            var nm = Application.Context!.GetSystemService(Context.NotificationService) as NotificationManager;
            if (nm?.GetNotificationChannel(ChannelId) is null)
            {
                var ch = new NotificationChannel(ChannelId, "录制任务", NotificationImportance.Low);
                ch.Description = "录制进行中保持后台运行";
                ch.SetShowBadge(false);
                nm?.CreateNotificationChannel(ch);
            }
        }
        var back = new Intent(Application.Context!, typeof(TaoLive2.Shell.MainActivity));
        var pi = PendingIntent.GetActivity(Application.Context!, 0, back,
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        var builder = OperatingSystem.IsAndroidVersionAtLeast(26)
            ? new Notification.Builder(Application.Context!, ChannelId)
            : new Notification.Builder(Application.Context);
        builder.SetSmallIcon(Resource.Drawable.ic_fg)
               .SetContentTitle(title)
               .SetContentText(text)
               .SetOngoing(true)
               .SetContentIntent(pi);
        if (progress >= 0 && OperatingSystem.IsAndroidVersionAtLeast(26))
            builder.SetProgress(100, progress, false);
        return builder.Build()!;
    }
}

/// <summary>
/// 开机恢复接收器（PRD 4.1 重启恢复口径）：开机扫描「预约中/录制中」任务——未过期重新调度，
/// 已错过标记失败原因。扫描逻辑在调度器 RecoverAsync（EnsureStarted 触发），本接收器只点火。
/// </summary>
[BroadcastReceiver(Name = "com.taotv.shell.RecBootReceiver", Enabled = true, Exported = true)]
[IntentFilter(new[] { Intent.ActionBootCompleted, Intent.ActionMyPackageReplaced })]
public class RecBootReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null) return;
        // 开机自启闸（2026-12-09 全量审查收口）：设置页「开机自启」关=用户不要开机恢复，直接退——
        // 此前接收器无条件点火，开关拨了不生效（假开关实锤之一）
        try
        {
            var prefs = context.GetSharedPreferences("taolive_prefs", FileCreationMode.Private)!;
            if (!prefs.GetBoolean("autostart_enabled", true)) return;
        }
        catch { /* 读档失败按开处理：恢复扫描兜底 */ }
        // 点火：起前台服务（有任务即挂通知），调度器 EnsureStarted 在壳启动时装配；
        // 开机场景壳未起，这里直接起服务持进程，泵随服务进程运转
        try
        {
            var svc = new Intent(context, typeof(RecForegroundService));
            svc.PutExtra("rec_title", "录制任务恢复中");
            svc.PutExtra("rec_text", "检查预约的录制任务…");
            if (OperatingSystem.IsAndroidVersionAtLeast(26)) context.StartForegroundService(svc);
            else context.StartService(svc);
        }
        catch { /* 开机限制（个别 ROM）不致命：壳启动时恢复扫描兜底 */ }
    }
}
