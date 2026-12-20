namespace TaoLive.Session;

/// <summary>
/// 跨会话预热台账（切台提速线一②，方案 v4）：宿主习惯预热把常看台主源在共享内核上
/// 预装载到首帧（解码器热、首帧已解码），会话停机不弃装；下次进同一频道命中台账
/// 即钉源对帧激活秒出画，不走全程竞速起播。
/// 归属协议（方案 v4 线一②）：
/// - 会话内换线/热备优先：会话自己预装载（现场预装/热备预热）前先清台账——内核单预装
///   槽位被会话路占用，跨会话账随之失效；
/// - 跨台让位：宿主预热新频道即覆盖旧账（内核 PreloadAsync 幂等弃旧装，单槽位天然让位）；
/// - 会话预装前清跨台账：防悬空账误激活（台账指向的实例已被会话路顶掉，激活必落空）。
/// 不变量：台账非空 ⇒ 内核预装槽位持有台账指向的实例。纯内存进程级账，零平台依赖。
/// </summary>
public static class WarmPreloadLedger
{
    private readonly record struct Entry(
        long ChannelId, long SourceId, string FeedUrl, IReadOnlyDictionary<string, string>? Headers);

    private static readonly object _lock = new();
    private static Entry? _entry;

    /// <summary>是否有在册跨会话预热账。</summary>
    public static bool HasEntry { get { lock (_lock) return _entry is not null; } }

    /// <summary>登记预热账（宿主预热成功沿调用；重复登记覆盖=跨台让位）。</summary>
    public static void Set(long channelId, long sourceId, string feedUrl, IReadOnlyDictionary<string, string>? headers)
    {
        lock (_lock) _entry = new Entry(channelId, sourceId, feedUrl, headers);
    }

    /// <summary>清账（会话预装前/实例转正沿/装载弃装沿调用，保持不变量）。</summary>
    public static void Clear()
    {
        lock (_lock) _entry = null;
    }

    /// <summary>命中判定：频道一致、源在本台清单内且装载地址与账一致（防账后源地址变更误激活）。
    /// 命中返回源清单下标与装载参数；命中即清账（实例随激活转正，账使命完成）。</summary>
    public static (int SourceIndex, string FeedUrl, IReadOnlyDictionary<string, string>? Headers) TryTake(
        long channelId, IReadOnlyList<TaoLive.Contracts.SourceInfo> sources)
    {
        lock (_lock)
        {
            if (_entry is not { } e || e.ChannelId != channelId) return (-1, "", null);
            var idx = -1;
            for (int i = 0; i < sources.Count; i++)
            {
                if (sources[i].SourceId == e.SourceId && string.Equals(sources[i].Url, e.FeedUrl, StringComparison.Ordinal))
                { idx = i; break; }
            }
            if (idx < 0) { _entry = null; return (-1, "", null); }   // 悬空账（源已变）：清账走既有竞速
            _entry = null;
            return (idx, e.FeedUrl, e.Headers);
        }
    }
}
