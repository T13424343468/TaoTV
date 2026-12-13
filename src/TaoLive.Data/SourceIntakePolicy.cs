using System.Net;

namespace TaoLive.Data;

/// <summary>
/// 源入库校验（老板 2026-12-13 令「入库加单主机批次配额」＋探源复测实锤 id=294 控制字符 InvalidURL）：
/// ① URL 合法性——控制字符（<32/127）与解析不出绝对 http(s) 地址一律拒收，数据质量缺陷在入库层堵住，
///   不再带病入库让探活/内核侧报 InvalidURL；
/// ② 单主机批次配额——订阅清单等批量入库场景，同一主机单批超过配额即整批拒收：带鉴权参数的
///   单主机测试批次（auth token 失效即整批灭，dsdqpub 批次 8 小时整批 404 实锤）不得灌爆源库
///   拖累探活与起播选源。配额只管批量入库（订阅合并），内置种子为人工整编不受限。
/// </summary>
public static class SourceIntakePolicy
{
    /// <summary>单主机单批入库配额：超过即该主机后续条目整批拒收（现有库内最大合法主机为
    /// 官方取票口 63 条——人工整编不在配额管辖区；订阅清单单主机 12 条已远超正常台单形态）。</summary>
    public const int HostBatchQuota = 12;

    /// <summary>URL 合法性：非空、无控制字符、可解析为绝对 http/https 地址。非法返回 false（调用方跳过该条）。</summary>
    public static bool IsLegalUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        foreach (var ch in url)
            if (ch < ' ' || ch == '\u007f') return false;   // 控制字符（含 \r\n\t）：id=294 实锤形态
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return false;
        return u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps;
    }

    /// <summary>主机归一（小写；解析不出返回 null，null 不参与配额计数）。</summary>
    public static string? HostOf(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host.ToLowerInvariant() : null;

    /// <summary>单主机批次配额闸：批量入库循环内逐条过闸，超配额返回 false（该条拒收，同主机后续同拒）。</summary>
    public sealed class HostBatchQuotaGate
    {
        private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
        private readonly HashSet<string> _rejected = new(StringComparer.Ordinal);

        /// <summary>过闸：合法 URL 且同主机批内计数未超配额才放行。拒收过的主机直接快速失败。null/空 URL 一律拒收。</summary>
        public bool TryAdmit(string? url)
        {
            if (!IsLegalUrl(url)) return false;
            var host = HostOf(url!);
            if (host is null) return false;
            if (_rejected.Contains(host)) return false;
            var count = _counts.TryGetValue(host, out var c) ? c : 0;
            if (count >= HostBatchQuota) { _rejected.Add(host); return false; }
            _counts[host] = count + 1;
            return true;
        }
    }
}
