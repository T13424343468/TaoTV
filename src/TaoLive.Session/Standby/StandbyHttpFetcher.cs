using TaoLive.Contracts;

namespace TaoLive.Session.Standby;

/// <summary>
/// 生产分片抓取器（StandbyWater.SegmentFetcher 的真实实现）：共享 HttpClient，
/// 整包缓冲读（超时=20 秒整请求封顶）；请求头源自带头优先，缺 UA 时兜底洗过指纹的浏览器 UA
/// （Dalvik UA 被 CDN 4xx 指纹放行口径，旧线 2026-11-27 真机实锤——热备抓取与内核装载同纪律）。
/// 已知边界：非 HLS 直连直播流 GET 无自然结束，探活会吃满超时判死——直连流不参与攒水竞速，
/// 仍可经顺序换线/手动换线/补位池耗尽回退路径上屏（收口清单已记）。
/// </summary>
internal static class StandbyHttpFetcher
{
    /// <summary>单请求超时：清单/分片正常秒级返回，慢源 20 秒封顶不吃死请求。</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = true,
        ConnectTimeout = RequestTimeout,
    })
    {
        Timeout = RequestTimeout,
    };

    /// <summary>浏览器兜底 UA（与 PlaybackSession.BuildLoadHeaders 同口径）。</summary>
    private const string FallbackUserAgent =
        "Mozilla/5.0 (Linux; Android 12) AppleWebKit/537.36 Chrome/124.0.0.0 Mobile Safari/537.36";

    public static async Task<byte[]> Fetch(Uri url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (headers is not null)
            foreach (var kv in headers)
                req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        if (!req.Headers.Contains("User-Agent"))
            req.Headers.TryAddWithoutValidation("User-Agent", FallbackUserAgent);
        // 性能刀⑩（2026-12-11 令）：响应头到即读流——按 Content-Length 一次配准缓冲流式灌满，
        // 替代 ReadAsByteArrayAsync 的整包增长拷贝（分片 MB 级反复搬）；无长度声明回落旧口径。
        using var resp = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var declared = resp.Content.Headers.ContentLength;
        if (declared is >= 0)
        {
            var buf = new byte[declared.Value];
            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var total = 0;
            while (total < buf.Length)
            {
                var n = await stream.ReadAsync(buf.AsMemory(total, buf.Length - total), ct).ConfigureAwait(false);
                if (n == 0) break;
                total += n;
            }
            if (total == buf.Length) return buf;
            Array.Resize(ref buf, total);   // 短包：裁到实际长度
            return buf;
        }
        return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }
}
