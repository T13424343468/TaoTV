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
}
