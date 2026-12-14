namespace TaoLive.Contracts;

/// <summary>
/// 指纹比对（对帧对音主特性，老板 2026-12-06 终版口径；会话层激活前调用）：
/// 同源硬比对（双路解码同一内容，符号序列几乎逐位一致）/ 跨源互相关算偏移（感知对齐）。
/// 纯算法零依赖，会话层与内核共用；比对不上交兜底口径，播放永不被挡。
/// </summary>
public static class FingerprintMatcher
{
    private const int MinBlocks = 128;       // 最少比对块数（~170ms@48k，块钟1.33ms）：太短不可信
    private const double BitDiffGate = 0.30; // 块位差门槛：超过视为不匹配
    private const int MatchRun = 32;         // 连续匹配块数门槛（~42ms@48k）
    private const int FingerprintBits = 64;  // 块指纹位宽

    /// <summary>块位差率（0=全同，1=全反）。</summary>
    private static double BitDiff(long a, long b)
    {
        long x = a ^ b;
        int diff = System.Numerics.BitOperations.PopCount((ulong)x);
        return diff / (double)FingerprintBits;
    }

    /// <summary>同源硬比对：两窗等长尾对齐逐块比，连续 MatchRun 块位差低于门槛=对上。</summary>
    public static bool MatchSameSource(long[] older, long[] newer)
    {
        if (older is null || newer is null) return false;
        int n = System.Math.Min(older.Length, newer.Length);
        if (n < MinBlocks) return false;
        int run = 0;
        for (int i = 0; i < n; i++)
        {
            if (BitDiff(older[older.Length - n + i], newer[newer.Length - n + i]) <= BitDiffGate)
            {
                if (++run >= MatchRun) return true;
            }
            else run = 0;
        }
        return false;
    }

    /// <summary>跨源感知对齐：互相关找最优偏移（newer 相对 older 的块偏移），对上返回偏移毫秒。
    /// 偏移>0=newer 比 older 慢 offsetMs（新源应回退 offsetMs 对准）；负值=新源落后，
    /// 直播无法前进，交会话层沿 PDT 窗口口径兜底。</summary>
    public static long? AlignCrossSource(long[] older, long[] newer, double blockMs)
    {
        if (older is null || newer is null) return null;
        int n = System.Math.Min(older.Length, newer.Length);
        if (n < MinBlocks) return null;
        int maxShift = n - MinBlocks;
        if (maxShift <= 0) return null;
        long? bestOffsetBlocks = null;
        double bestScore = double.MaxValue;
        for (int shift = -maxShift / 2; shift <= maxShift / 2; shift++)
        {
            // newer 滑窗对 older：统计窗口内平均位差
            int cmp = MinBlocks;
            double sum = 0;
            int run = 0, bestRun = 0;
            for (int i = 0; i < cmp; i++)
            {
                int oi = older.Length - n + i + System.Math.Max(0, shift);
                int ni = newer.Length - n + i + System.Math.Max(0, -shift);
                if (oi < 0 || oi >= older.Length || ni < 0 || ni >= newer.Length) { sum += BitDiffGate; continue; }
                double d = BitDiff(older[oi], newer[ni]);
                sum += d;
                if (d <= BitDiffGate) { if (++run >= MatchRun) bestRun = run; }
                else run = 0;
            }
            double score = sum / cmp;
            if (bestRun >= MatchRun && score < bestScore)
            {
                bestScore = score;
                bestOffsetBlocks = shift;
            }
        }
        if (bestOffsetBlocks is { } blocks)
            return (long)(blocks * blockMs);
        return null;
    }
}
