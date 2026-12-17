using System.Globalization;

namespace TaoLive.App;

/// <summary>
/// 录制裁剪口径（纯逻辑，壳层 HlsRecorder 调用，测试直测）：
/// PDT 在账按 PDT 中点落窗；无 PDT 片按落盘墙钟落窗（Run#49497554063 S8 整档实锤定因）——
/// 有票源吐 PDT、中转源不吐，原口径账里 ≥2 片带 PDT 时无 PDT 片整账丢弃：
/// 中转源续录 37 片全被裁掉，0/40 入产物合成失败误标已停止。
/// 混合账改为两口径各判各的：PDT 片按 PDT 中点，无 PDT 片按「片内容≈落盘时刻的直播边缘，
/// 中点=墙钟-半片长」，已录部分不再因混源被裁没。
/// </summary>
public static class RecTrim
{
    /// <summary>单分片裁剪账：时长秒、PDT 绝对时刻（可空）、落盘墙钟。</summary>
    public readonly record struct SegTrim(double DurSec, DateTime? Pdt, DateTime Wall);

    /// <summary>返回落在 [stEpoch, etEpoch] 窗内的分片下标（保持账本顺序）。</summary>
    public static List<int> SelectInWindow(IReadOnlyList<SegTrim> segs, long stEpoch, long etEpoch)
    {
        var stLocal = DateTimeOffset.FromUnixTimeSeconds(stEpoch).LocalDateTime;
        var etLocal = DateTimeOffset.FromUnixTimeSeconds(etEpoch).LocalDateTime;
        bool InWin(DateTime mid) => mid >= stLocal && mid <= etLocal;

        var withPdt = 0;
        foreach (var s in segs)
            if (s.Pdt is not null) withPdt++;

        var result = new List<int>();
        if (withPdt >= 2)
        {
            // PDT 口径：PDT 片按 PDT 中点落窗；无 PDT 片按落盘墙钟落窗（混合账不丢片）
            for (var i = 0; i < segs.Count; i++)
            {
                var s = segs[i];
                var mid = s.Pdt is { } p ? p.AddSeconds(s.DurSec / 2) : s.Wall.AddSeconds(-s.DurSec / 2);
                if (InWin(mid)) result.Add(i);
            }
            // PDT 不可信回落（Run#50040675846 S8 整档实锤：源 PDT 时区错读整体偏移时 716 片全判窗外）：
            // PDT 口径 0 片入窗而墙钟口径能选出片，或 PDT 与落盘墙钟系统性偏离超 15 分钟——
            // 判 PDT 不可信，整账回落墙钟口径；PDT 可信时行为不变（不丢「PDT 优先」既有口径）
            if (result.Count == 0 || PdtSystematicallyOff(segs, stLocal, etLocal))
            {
                var wallResult = new List<int>();
                for (var i = 0; i < segs.Count; i++)
                {
                    var s = segs[i];
                    var mid = s.Wall.AddSeconds(-s.DurSec / 2);
                    if (InWin(mid)) wallResult.Add(i);
                }
                if (wallResult.Count > 0) return wallResult;
            }
            return result;
        }

        // 无 PDT：首片落盘墙钟≈直播头，回推各片绝对时刻（误差=起录提前量，裁剪窗按 EPG 收口）
        if (segs.Count == 0) return result;
        var headWall = segs[0].Wall;
        var headEpoch = headWall - TimeSpan.FromSeconds(segs.TakeWhile(s => s.Wall == headWall).Sum(s => s.DurSec));
        var cursor = headEpoch;
        for (var i = 0; i < segs.Count; i++)
        {
            var s = segs[i];
            var mid = cursor.AddSeconds(s.DurSec / 2);
            cursor = cursor.AddSeconds(s.DurSec);
            if (InWin(mid)) result.Add(i);
        }
        return result;
    }

    /// <summary>PDT 系统性偏离判定：带 PDT 片的 PDT 中点与落盘墙钟中点偏差中位数超 15 分钟
    /// （正常源 PDT≈落盘时刻，偏差=秒级；时区错读=小时级）。</summary>
    private static bool PdtSystematicallyOff(IReadOnlyList<SegTrim> segs, DateTime stLocal, DateTime etLocal)
    {
        var offsets = new List<double>();
        for (var i = 0; i < segs.Count; i++)
        {
            var s = segs[i];
            if (s.Pdt is not { } p) continue;
            offsets.Add(Math.Abs((p - s.Wall).TotalSeconds));
        }
        if (offsets.Count == 0) return false;
        offsets.Sort();
        var median = offsets[offsets.Count / 2];
        return median > 900; // 15 分钟
    }
}
