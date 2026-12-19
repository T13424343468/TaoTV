using System.Text.Json;

namespace TaoLive2.Shell.Rec;

/// <summary>
/// 录制任务实体（PRD 4.1：频道、节目名、st/et、合集、状态落库）。
/// 状态四态：预约中/录制中/已完成/已停止（PRD 5 任务管理页口径）。
/// </summary>
public sealed class RecTaskEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ChannelName { get; set; } = "";     // 台名（预约时节目单页带入）
    public string ChannelKey { get; set; } = "";      // 央视网台号（EPG 对齐用，可空）
    public string Program { get; set; } = "";         // 节目名
    public long StartEpoch { get; set; }              // 节目开始（Unix 秒，EPG st）
    public long EndEpoch { get; set; }                // 节目结束（Unix 秒，EPG et）
    public string Album { get; set; } = "默认合集";    // 合集（=总目录下子目录名）
    public string State { get; set; } = Booked;       // 预约中/录制中/裁剪中/已完成/已停止
    public string FailReason { get; set; } = "";      // 失败/停止原因（PRD 4.7 逐字注明）
    public string FilePath { get; set; } = "";        // 产物（本地 m3u8 清单路径或 SAF 文档名）
    public bool FilePathIsSaf { get; set; }           // 产物落位方式（SAF tree URI / 直连路径）
    public long BookedAtEpoch { get; set; }           // 预约时刻
    public long RecordedSec { get; set; }             // 已录秒数（空间不足等停止时注明「已录 N 分钟」）
    public long BitrateBps { get; set; }              // 实际钉住的源码率（空间估算按此，PRD 4.3）
    public long TrimProgressSec { get; set; }         // MP4 重封装已合成秒数（任务页进度条，PRD 4.4）
    public string SessionTag { get; set; } = "";      // 录制会话临时目录标记（进程中断抢救合成用，Run#50447068886 实锤）

    public const string Booked = "预约中";
    public const string Recording = "录制中";
    public const string Trimming = "裁剪中";
    public const string Done = "已完成";
    public const string Stopped = "已停止";

    /// <summary>预计体积（字节）：时长 × 码率（PRD 4.3 空间估算按实际钉住的源码率；预约期按 16M 档估算；
    /// 测试码率参数生效时按测试码率——老板令 2026-12-11 云测带宽/磁盘受限口径）。</summary>
    public long EstimateBytes(long? bitrateBps = null) =>
        Math.Max(0, EndEpoch - StartEpoch) * (bitrateBps ?? (BitrateBps > 0 ? BitrateBps : RecTestParams.EstimateBitrateBps)) / 8;
}

/// <summary>录制常量（PRD 4.2/4.6 口径）。</summary>
public static class RecConst
{
    /// <summary>种子库央视频官方源 16M 档（老板 2026-12-07 令实证可用；预约估算按此量级）。</summary>
    public const long DefaultBitrateBps = 16_000_000;
    /// <summary>同时录制上限默认 1 路（PRD 4.6，可配置）。</summary>
    public const int MaxConcurrent = 1;
    /// <summary>录制中空间检测周期（PRD 4.3：每 30 秒）。</summary>
    public static readonly TimeSpan SpaceCheckInterval = TimeSpan.FromSeconds(30);
    /// <summary>断流重连窗口（PRD 4.7：默认 60 秒，可配）。</summary>
    public static readonly TimeSpan ReconnectWindow = TimeSpan.FromSeconds(60);
}

/// <summary>
/// 录制任务账本（PRD 4.1 任务持久化）：JSON 落盘应用私有目录，线程安全，变更即存。
/// 重启恢复口径：账本在，扫描交调度器（RecScheduler.RecoverAsync）。
/// </summary>
public sealed class RecLedger
{
    private readonly string _path;
    private readonly object _gate = new();
    private List<RecTaskEntity> _tasks = [];
    private readonly List<RecTaskEntity> _live = [];   // 进程内活对象（调度器直接改状态用）

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, RecLedger> _shared =
        new(StringComparer.Ordinal);

    /// <summary>按数据目录取共享账本（Run#49217868424 实锤：界面层与前台服务各 new 一份，
    /// 调度器状态机改的是自己那份活对象并落盘，界面页签永远显示预约时的旧状态——
    /// 录制中不亮、已录恒 0、「停止录制」钮变「取消预约」。按路径单例收口：全进程一份账，
    /// 调度器状态沿经 Changed 事件直达界面层，任务页实时反映录制中与已录进度。</summary>
    public static RecLedger Open(string dataDir)
        => _shared.GetOrAdd(Path.GetFullPath(dataDir), _ => new RecLedger(dataDir));

    public RecLedger(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        _path = Path.Combine(dataDir, "rec_tasks.json");
        try
        {
            if (File.Exists(_path))
                _tasks = JsonSerializer.Deserialize<List<RecTaskEntity>>(File.ReadAllText(_path)) ?? [];
        }
        catch { _tasks = []; }
        lock (_gate) foreach (var t in _tasks) _live.Add(t);
    }

    /// <summary>全部任务快照（即将录制置顶排序交界面）。</summary>
    public List<RecTaskEntity> All { get { lock (_gate) return [.. _live]; } }

    public event Action? Changed;

    /// <summary>落盘（账本变更即存；失败不抛，下次变更重试；异常落 logcat 取证——
    /// Run#48733381260 实锤 rec_tasks.json 从未落盘，异常被吞无法定位，此日志为下一轮实锤口）。</summary>
    private void Save()
    {
        lock (_gate)
        {
            try { File.WriteAllText(_path, JsonSerializer.Serialize(_live)); }
            catch (Exception ex)
            {
                // 存储异常不致崩溃，但必须留痕：路径、异常类型与消息全量落 logcat
                Android.Util.Log.Error("RecLedger", $"Save failed path={_path} ex={ex.GetType().Name}: {ex.Message}");
            }
        }
        try { Changed?.Invoke(); } catch { }
        // 到点起录闹钟跟随账本（Run#48770084754 实锤：进程冻结时纯计时器泵不跑，预约落账即设
        // SetAlarmClock 精确闹钟，到点唤醒进程起录）；Monitor 同线程可重入，All 快照无死锁
        try { RecAlarm.Reschedule(global::Android.App.Application.Context, this); } catch { }
    }

    /// <summary>重复预约判定（PRD 4.1）：同频道同 st 任务已存在则不重复建。</summary>
    public bool ExistsSame(long startEpoch, string channelName)
    {
        lock (_gate)
            return _live.Any(t => t.ChannelName == channelName && t.StartEpoch == startEpoch
                && (t.State == RecTaskEntity.Booked || t.State == RecTaskEntity.Recording));
    }

    /// <summary>时间冲突判定（PRD 4.1）：同频道时间重叠的预约（本期并发上限 1 路）。</summary>
    public bool HasConflict(long startEpoch, long endEpoch, string channelName)
    {
        lock (_gate)
            return _live.Any(t => t.ChannelName == channelName && t.State == RecTaskEntity.Booked
                && startEpoch < t.EndEpoch && t.StartEpoch < endEpoch);
    }

    /// <summary>建任务（去重与冲突判定交调用方，本方法只落账）。</summary>
    public RecTaskEntity Book(string channelName, string channelKey, string program, long startEpoch, long endEpoch, string album)
    {
        var t = new RecTaskEntity
        {
            ChannelName = channelName,
            ChannelKey = channelKey,
            Program = program,
            StartEpoch = startEpoch,
            EndEpoch = endEpoch,
            Album = string.IsNullOrWhiteSpace(album) ? "默认合集" : album,
            State = RecTaskEntity.Booked,
            BookedAtEpoch = DateTimeOffset.Now.ToUnixTimeSeconds(),
        };
        lock (_gate) _live.Add(t);
        Save();
        return t;
    }

    /// <summary>取消预约（仅预约中可取消；PRD 5 任务管理页口径）。</summary>
    public bool Cancel(string id)
    {
        lock (_gate)
        {
            var t = _live.FirstOrDefault(x => x.Id == id);
            if (t is null || t.State != RecTaskEntity.Booked) return false;
            t.State = RecTaskEntity.Stopped;
            t.FailReason = "用户取消预约";
        }
        Save();
        return true;
    }

    /// <summary>删除任务单（已完成/已停止可删，产物文件不动）。</summary>
    public bool Remove(string id)
    {
        bool removed;
        lock (_gate)
        {
            var t = _live.FirstOrDefault(x => x.Id == id);
            if (t is null) return false;
            removed = _live.Remove(t);
        }
        if (removed) Save();
        return removed;
    }

    /// <summary>进程内取活对象（调度器改状态用；改完须 Persist）。</summary>
    public RecTaskEntity? Get(string id) { lock (_gate) return _live.FirstOrDefault(x => x.Id == id); }

    /// <summary>改账后落盘（调度器状态机统一出口）。</summary>
    public void Persist() => Save();
}

/// <summary>
/// 录制设置（PRD 决策 1/5：提前量/滞后量可配；总目录支持用户指定或修改）。
/// SharedPreferences 持久化；目录双轨：SAF tree URI（Android 11+ 主路径）或直连路径（可写时）。
/// </summary>
public static class RecPrefs
{
    private const string Prefs = "rec_settings";
    public const int LeadMin = 60, LeadMax = 120, LagMin = 30, LagMax = 60;

    private static Android.Content.ISharedPreferences P => Android.App.Application.Context!.GetSharedPreferences(Prefs, Android.Content.FileCreationMode.Private)!;

    /// <summary>开录提前量（秒，默认 90）。</summary>
    public static int LeadSec { get => P.GetInt("lead_sec", 90); set => P.Edit()!.PutInt("lead_sec", value)!.Apply(); }
    /// <summary>结束滞后量（秒，默认 45）。</summary>
    public static int LagSec { get => P.GetInt("lag_sec", 45); set => P.Edit()!.PutInt("lag_sec", value)!.Apply(); }
    /// <summary>录制完成通知（默认开）。</summary>
    public static bool NotifyOnDone { get => P.GetBoolean("notify_done", true); set => P.Edit()!.PutBoolean("notify_done", value)!.Apply(); }
    /// <summary>始终最高码率录制（默认开；关=仍按可达源最高，本期口径一致，留档）。</summary>
    public static bool MaxBitrate { get => P.GetBoolean("max_bitrate", true); set => P.Edit()!.PutBoolean("max_bitrate", value)!.Apply(); }
    /// <summary>录制总目录：SAF tree URI（用户 SAF 授权后落此）。</summary>
    public static string? RootUri { get => P.GetString("root_uri", null); set => P.Edit()!.PutString("root_uri", value)!.Apply(); }
    /// <summary>录制总目录：直连路径（可写公共目录时落此，如 /storage/emulated/0/TaoLive录制）。</summary>
    public static string? RootPath { get => P.GetString("root_path", null); set => P.Edit()!.PutString("root_path", value)!.Apply(); }

    /// <summary>总目录是否已配置（SAF 或直连任一）。</summary>
    public static bool RootConfigured => !string.IsNullOrEmpty(RootUri) || !string.IsNullOrEmpty(RootPath);

    /// <summary>总目录展示文案（合集页页头/设置行用）。</summary>
    public static string RootDisplay => RootUri is { Length: > 0 } u ? u : (RootPath ?? "未设置（预约时选择）");
}
