#!/usr/bin/env bash
# 指纹 A/B 对照实验（后台取证 2026-12-16，零改应用码）：
# 22:19 路线重判——录制清单 403 风暴形态＝「探活 200 后 5 秒同构请求被拒、换票不解」，
# 指向源站对（出口 IP＋客户端指纹＋请求频率）的风控/限频；同出口播放（ExoPlayer/Java 栈）全绿。
# 本实验在云机同一出口上，对录制会话正在用的同一张票址，用不同客户端栈发同构 GET：
#   curl(h2) / curl(--http1.1,App UA) / .NET HttpClient(默认) / .NET HttpClient(App UA)
# 若 .NET 被拒而 curl 同刻同 URL 得 200 → 客户端指纹定罪；
# 若全栈同拒 → 该票址/会话被频率或会话级标记，指纹假设降级；
# 若全栈同 200 → 与风暴矛盾，转向票址时效/会话绑定方向。
# 只读探测：不写应用数据、不碰取票节流账，请求模式与播放拉清单同构（直播清单本就数秒一拉）。
set -uo pipefail
mkdir -p shots
OUT=shots/fingerprint-ab.txt
: > "$OUT"

log(){ echo "[AB] $*" | tee -a "$OUT"; }

URL=""
UA="Mozilla/5.0 (Linux; Android 12; TCL 50V8G) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Mobile Safari/537.36"

# 等待录制会话锚定票址（对账锚定行由录制链落 logcat；最长 90 分钟）
log "等待录制锚点票址（最长 90 分钟）..."
for i in $(seq 1 180); do
  URL=$(adb logcat -d 2>/dev/null | tr -d '\r' | grep -oE '对账锚定：冠军票址=[^｜]+' | tail -1 | cut -d= -f2-)
  [ -n "$URL" ] && break
  sleep 30
done
if [ -z "$URL" ]; then
  log "RED: 90 分钟内未捕获票址锚点（录制未起或日志未落）"
  exit 0
fi
HOST=$(echo "$URL" | sed -E 's#https?://([^/]+)/.*#\1#')
log "捕获票址：host=$HOST url=${URL:0:80}..."

# 准备 .NET 探针（工作流已装 .NET 10）
PROBE=/tmp/abprobe
mkdir -p "$PROBE" && cd "$PROBE"
cat > abprobe.csproj <<'EOF'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>disable</Nullable>
  </PropertyGroup>
</Project>
EOF
cat > Program.cs <<'EOF'
// 用法：abprobe <url> <ua|-> <count> <intervalMs>
// 与录制会话同构的清单 GET：默认 HttpClient 栈（.NET Android 同族实现），可选自定义 UA。
using System;
using System.Net.Http;
using System.Threading.Tasks;
var url = args[0];
var ua = args[1] == "-" ? null : args[1];
var count = int.Parse(args[2]);
var interval = int.Parse(args[3]);
using var http = new HttpClient(new SocketsHttpHandler
{
    PooledConnectionLifetime = TimeSpan.FromSeconds(30),
});
http.Timeout = TimeSpan.FromSeconds(10);
if (ua != null) http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", ua);
for (int i = 0; i < count; i++)
{
    int code;
    try { using var r = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead); code = (int)r.StatusCode; }
    catch (Exception ex) { code = -1; Console.Error.WriteLine(ex.Message); }
    Console.WriteLine($"DOTNET {DateTime.UtcNow:HH:mm:ss.fff} {code}");
    if (i < count - 1) await Task.Delay(interval);
}
EOF
dotnet build -c Release -v q --nologo >/dev/null 2>&1 || { log "RED: dotnet 探针构建失败"; exit 0; }

probe_curl(){ # $1=http版本参数 $2=ua(-=默认) $3=次数 $4=间隔ms $5=标签
  local i code
  for ((i=0; i<$3; i++)); do
    if [ "$2" = "-" ]; then
      code=$(curl -s -o /dev/null -w '%{http_code}' $1 -m 10 "$URL" 2>/dev/null) || code=-1
    else
      code=$(curl -s -o /dev/null -w '%{http_code}' $1 -m 10 -A "$2" "$URL" 2>/dev/null) || code=-1
    fi
    echo "$5 $(date -u +%H:%M:%S.%3N) $code" >> "$OUT"
    [ $((i+1)) -lt $3 ] && sleep "$(awk "begin{print $4/1000}")"
  done
}
probe_dotnet(){ # $1=ua(-=默认) $2=次数 $3=间隔ms $4=标签
  local out
  out=$(dotnet bin/Release/net10.0/abprobe.dll "$URL" "$1" "$2" "$3" 2>>"$OUT")
  echo "$out" | sed "s/^DOTNET/$4/" >> "$OUT"
}

# 阶段一：温和率（每栈 10 发、间隔 2s，轮替发控制时间漂移）——与播放拉清单同量级
log "阶段一：温和率对照（每栈 10 发 × 2s 间隔，轮替）"
for round in 1 2 3 4 5; do
  probe_curl ""       "-"    2 2000 "CURL-H2-DEF"
  probe_curl --http1.1 "$UA" 2 2000 "CURL-H11-APPUA"
  probe_dotnet        "-"    2 2000 "DOTNET-DEF"
  probe_dotnet        "$UA"  2 2000 "DOTNET-APPUA"
done

# 阶段二：突发率（每栈 20 发、间隔 200ms，逐栈连发）——探频率阈值维度
log "阶段二：突发率对照（每栈 20 发 × 200ms）"
probe_curl ""        "-"   20 200 "BURST-CURL-H2-DEF"
probe_dotnet         "-"   20 200 "BURST-DOTNET-DEF"
probe_curl --http1.1 "$UA" 20 200 "BURST-CURL-H11-APPUA"
probe_dotnet         "$UA" 20 200 "BURST-DOTNET-APPUA"

# 判定汇总
log "===== 汇总 ====="
for tag in CURL-H2-DEF CURL-H11-APPUA DOTNET-DEF DOTNET-APPUA BURST-CURL-H2-DEF BURST-CURL-H11-APPUA BURST-DOTNET-DEF BURST-DOTNET-APPUA; do
  line=$(grep "^$tag " "$OUT" | awk '{print $3}')
  total=$(echo "$line" | wc -l)
  ok=$(echo "$line" | grep -c '^200$')
  r403=$(echo "$line" | grep -c '^403$')
  other=$((total - ok - r403))
  log "$tag: total=$total 200=$ok 403=$r403 other=$other"
done
log "实验完成（录制侧同期表现见 logcat-S8 与对账账本）"
