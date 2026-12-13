#!/usr/bin/env bash
# TaoLive 常规线手机包出包脚本（vc36 定稿口径，2026-12-11）
# 用法: bash build-phone-apk.sh   （在 /root/workspace/taolive-src 下执行）
# 铁律: 一律用本脚本出包，禁止手拼 dotnet publish 命令。
set -euo pipefail

REPO=/root/workspace/taolive-src
DOTNET_ROOT=/root/workspace/.dotnet
ANDROID_SDK=/root/workspace/.local/tools/android-sdk
JDK=/root/workspace/.local/jdk-21

export DOTNET_ROOT PATH="$DOTNET_ROOT:$PATH"
export JAVA_HOME="$JDK"
export DOTNET_gcServer=0

# —— 预检：三个路径缺一不可，缺了立刻停，不带病跑 ——
[ -x "$DOTNET_ROOT/dotnet" ] || { echo "[预检失败] dotnet 不在 $DOTNET_ROOT"; exit 1; }
[ -d "$ANDROID_SDK/platforms" ] || { echo "[预检失败] SDK 不在 $ANDROID_SDK"; exit 1; }
[ -x "$JDK/bin/jar" ] || { echo "[预检失败] JDK 缺 jar: $JDK"; exit 1; }

cd "$REPO"

# —— 清残留：上次失败/中断的中间产物是脏账，必须清 ——
# virtiofs 上 rm -rf 偶发 "Directory not empty"（目录项缓存竞态），重试即过；带重试防出包卡死在清理步
clean_retry() { local i; for i in 1 2 3 4 5; do rm -rf "$1" 2>/dev/null && return 0; sleep 1; done; echo "[清理失败] $1"; return 1; }
# 2026-12-13 根治（老板令「被清掉的问题解决一下」）：只清本端 TaoLive.Phone 的 obj/bin——
# 原全清 src/*/ 把已出包的其他端产物一并删掉（手机包被电视脚本清掉实锤，反复发生）。
# 脏账只来自同工程上次构建残留，跨端 obj/bin 互不污染，无需全清。
clean_retry "src/TaoLive.Phone/obj"; clean_retry "src/TaoLive.Phone/bin"

# —— 编译：唯一正确口径 = -r android-arm64（单数）。
# 踩坑记录：-p:RuntimeIdentifiers=android-arm64 会让引用项目（Shim/Contracts）
# 的拷贝目标找 obj/Release/net10.0/android-arm64/*.dll 而实际产物在 net10.0/ 下，
# 必报 MSB3030。历史成功命令（12-10）就是 -r，别改。
dotnet publish src/TaoLive.Phone/TaoLive.Phone.csproj -c Release \
  -r android-arm64 \
  -p:RunAOTCompilation=true \
  -p:AndroidPackageFormat=apk \
  -p:AndroidBuildAbi=android-arm64 \
  -p:AndroidSdkDirectory="$ANDROID_SDK" \
  -p:JavaSdkDirectory="$JDK" \
  -maxcpucount:1 -p:UseSharedCompilation=false -m:1

# —— 验收：产物存在才算成功 ——
APK=$(find src/TaoLive.Phone/bin/Release/net10.0-android36.0/android-arm64/publish -name "*-Signed.apk" 2>/dev/null | head -1)
[ -n "$APK" ] || { echo "[验收失败] 没找到签名 apk"; exit 1; }
echo "[出包成功] $APK"
md5sum "$APK"
