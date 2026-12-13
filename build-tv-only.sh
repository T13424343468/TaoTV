#!/usr/bin/env bash
# 电视 32/64 重出（vc36，dcf0aa84 口径）。修两处：
# ① 坑80：电视 csproj RuntimeIdentifiers 默认 android-arm，光传 -r 盖不住，64 位包会装进 v7a 库；
#    必须 export TAOLIVE_TV_RIDS=android-arm64（deliver-vc30-gates.sh 实证口径）。
# ② 每包出完立即归档，防止下一架构清理步误删上一架构产物。
set -uo pipefail
REPO=/root/workspace/taolive-src
DOTNET_ROOT=/root/workspace/.dotnet
ANDROID_SDK=/root/workspace/.local/tools/android-sdk
JDK=/root/workspace/.local/jdk-21
export DOTNET_ROOT PATH="$DOTNET_ROOT:$PATH"
export JAVA_HOME="$JDK"
export DOTNET_gcServer=0
cd "$REPO"
OUT=/root/workspace/taolive-deliveries
mkdir -p "$OUT"
SHORT=eda78ca1
AAPT="$ANDROID_SDK/build-tools/34.0.0/aapt"

build_tv() { # $1=rid(android-arm|android-arm64) $2=标签 $3=期望ABI(armeabi-v7a|arm64-v8a)
  local RID="$1" LABEL="$2" WANT="$3" APK GOT EXTRA
  if [ "$RID" = "android-arm64" ]; then export TAOLIVE_TV_RIDS=android-arm64; else unset TAOLIVE_TV_RIDS || true; fi
  echo "=== 电视 $LABEL（全量裁剪 AOT，RID=$RID） $(date +%T) ==="
  local d
  # 2026-12-13 根治（老板令「被清掉的问题解决一下」）：只清本端 TaoLive.Tv 的 obj/bin——
  # 原全清 src/*/ 把已出包的其他端产物一并删掉（手机包被电视脚本清掉实锤，反复发生）。
  # 脏账只来自同工程上次构建残留，跨端 obj/bin 互不污染，无需全清。
  for d in src/TaoLive.Tv; do
    local i
    for i in 1 2 3 4 5; do rm -rf "${d}obj" "${d}bin" 2>/dev/null && break; sleep 1; done
  done
  dotnet publish src/TaoLive.Tv/TaoLive.Tv.csproj -c Release \
    -r "$RID" -p:RunAOTCompilation=true -p:AndroidPackageFormat=apk \
    -p:AndroidBuildAbi="$RID" -p:AndroidSdkDirectory="$ANDROID_SDK" -p:JavaSdkDirectory="$JDK" \
    -maxcpucount:1 -p:UseSharedCompilation=false -m:1 || { echo "[失败] 电视 $LABEL"; exit 1; }
  APK=$(find "src/TaoLive.Tv/bin/Release/net10.0-android36.0/$RID/publish" -name "*-Signed.apk" | head -1)
  [ -n "$APK" ] || { echo "[验收失败] 电视 $LABEL 没找到签名 apk"; exit 1; }
  # 闸① 包内 ABI 必须恰好只有期望架构
  GOT=$(unzip -l "$APK" | grep -o 'lib/[^/]*/' | sort -u | sed 's|^lib/||; s|/$||' | tr '\n' ' ')
  echo "$GOT" | grep -qw "$WANT" || { echo "[验收失败] 电视 $LABEL 包内缺 $WANT（实有: $GOT）"; exit 1; }
  EXTRA=$(echo "$GOT" | tr ' ' '\n' | grep -vw "$WANT" | grep -v '^$' || true)
  [ -z "$EXTRA" ] || { echo "[验收失败] 电视 $LABEL 包内混入多余 ABI: $EXTRA"; exit 1; }
  # 闸② 版本号必须 36
  "$AAPT" dump badging "$APK" | grep -E "^package:" | grep -q "versionCode='36'" || { echo "[验收失败] 电视 $LABEL versionCode 非 36"; exit 1; }
  # 老板 2026-12-13 令：包内 apk 与 zip 同名，只差后缀
  local BASE="TaoLive-电视-$LABEL-vc36-$SHORT"
  cp "$APK" "/tmp/$BASE.apk"
  (cd /tmp && zip -q -j "$OUT/$BASE.apk.zip" "$BASE.apk" && rm -f "/tmp/$BASE.apk")
  echo "[出包成功] 电视 $LABEL"; sha256sum "$OUT/$BASE.apk.zip"
}

build_tv android-arm arm32 armeabi-v7a
build_tv android-arm64 arm64 arm64-v8a
echo "=== ALL DONE $(date +%T) ==="
