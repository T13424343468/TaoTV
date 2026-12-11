#!/usr/bin/env bash
# 三包串行出包（f6b7911e，老板 12-12 令「修完出包 都要出」）：手机 arm64 → 电视 arm32 → 电视 arm64
# 铁律：构建禁并跑，串行；手机一律走 build-phone-apk.sh，禁手拼 dotnet publish。
set -uo pipefail

REPO=/root/workspace/taolive-src
DOTNET_ROOT=/root/workspace/.dotnet
ANDROID_SDK=/root/workspace/.local/tools/android-sdk
JDK=/root/workspace/.local/jdk-21
export DOTNET_ROOT PATH="$DOTNET_ROOT:$PATH"
export JAVA_HOME="$JDK"
export DOTNET_gcServer=0

cd "$REPO"
SHORT=f6b7911e
OUT=/root/workspace/taolive-deliveries
mkdir -p "$OUT"

echo "=== [1/3] 手机 arm64（走定稿脚本） $(date +%T) ==="
bash build-phone-apk.sh || { echo "[失败] 手机包"; exit 1; }
PHONE_APK=$(find src/TaoLive.Phone/bin/Release/net10.0-android36.0/android-arm64/publish -name "*-Signed.apk" | head -1)

echo "=== [2/3] 电视 arm32（全量裁剪 AOT） $(date +%T) ==="
for d in src/TaoLive.Tv/obj src/TaoLive.Tv/bin; do rm -rf "$d"; done
dotnet publish src/TaoLive.Tv/TaoLive.Tv.csproj -c Release \
  -r android-arm \
  -p:RunAOTCompilation=true \
  -p:AndroidPackageFormat=apk \
  -p:AndroidBuildAbi=android-arm \
  -p:AndroidSdkDirectory="$ANDROID_SDK" \
  -p:JavaSdkDirectory="$JDK" \
  -maxcpucount:1 -p:UseSharedCompilation=false -m:1 || { echo "[失败] 电视 arm32"; exit 1; }
TV32_APK=$(find src/TaoLive.Tv/bin/Release/net10.0-android36.0/android-arm/publish -name "*-Signed.apk" | head -1)
[ -n "$TV32_APK" ] || { echo "[验收失败] 电视 arm32 没找到签名 apk"; exit 1; }
echo "[出包成功] $TV32_APK"; md5sum "$TV32_APK"

echo "=== [3/3] 电视 arm64（全量裁剪 AOT） $(date +%T) ==="
for d in src/TaoLive.Tv/obj src/TaoLive.Tv/bin; do rm -rf "$d"; done
dotnet publish src/TaoLive.Tv/TaoLive.Tv.csproj -c Release \
  -r android-arm64 \
  -p:RunAOTCompilation=true \
  -p:AndroidPackageFormat=apk \
  -p:AndroidBuildAbi=android-arm64 \
  -p:AndroidSdkDirectory="$ANDROID_SDK" \
  -p:JavaSdkDirectory="$JDK" \
  -maxcpucount:1 -p:UseSharedCompilation=false -m:1 || { echo "[失败] 电视 arm64"; exit 1; }
TV64_APK=$(find src/TaoLive.Tv/bin/Release/net10.0-android36.0/android-arm64/publish -name "*-Signed.apk" | head -1)
[ -n "$TV64_APK" ] || { echo "[验收失败] 电视 arm64 没找到签名 apk"; exit 1; }
echo "[出包成功] $TV64_APK"; md5sum "$TV64_APK"

echo "=== 归档命名 ==="
cp "$PHONE_APK" "$OUT/TaoLive-手机-arm64-vc36-$SHORT.apk.zip"
cp "$TV32_APK"  "$OUT/TaoLive-电视-arm32-vc36-$SHORT.apk.zip"
cp "$TV64_APK"  "$OUT/TaoLive-电视-arm64-vc36-$SHORT.apk.zip"
md5sum "$OUT"/*-vc36-$SHORT.apk.zip
ls -la "$OUT"
echo "=== ALL DONE $(date +%T) ==="
