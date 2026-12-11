#!/usr/bin/env bash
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
SHORT=dcf0aa84

echo "=== [1/3] 手机 arm64 重出（清单版本号修正后） $(date +%T) ==="
bash build-phone-apk.sh || { echo "[失败] 手机包"; exit 1; }
PHONE_APK=$(find src/TaoLive.Phone/bin/Release/net10.0-android36.0/android-arm64/publish -name "*-Signed.apk" | head -1)

echo "=== [2/3] 电视 arm32（全量裁剪 AOT） $(date +%T) ==="
for i in 1 2 3 4 5; do rm -rf src/TaoLive.Tv/obj src/TaoLive.Tv/bin 2>/dev/null for d in src/TaoLive.Tv/obj src/TaoLive.Tv/bin; do rm -rf "$d"; donefor d in src/TaoLive.Tv/obj src/TaoLive.Tv/bin; do rm -rf "$d"; done break; sleep 1; done
dotnet publish src/TaoLive.Tv/TaoLive.Tv.csproj -c Release \
  -r android-arm -p:RunAOTCompilation=true -p:AndroidPackageFormat=apk \
  -p:AndroidBuildAbi=android-arm -p:AndroidSdkDirectory="$ANDROID_SDK" -p:JavaSdkDirectory="$JDK" \
  -maxcpucount:1 -p:UseSharedCompilation=false -m:1 || { echo "[失败] 电视 arm32"; exit 1; }
TV32_APK=$(find src/TaoLive.Tv/bin/Release/net10.0-android36.0/android-arm/publish -name "*-Signed.apk" | head -1)
[ -n "$TV32_APK" ] || { echo "[验收失败] 电视 arm32 没找到签名 apk"; exit 1; }
echo "[出包成功] $TV32_APK"; md5sum "$TV32_APK"

echo "=== [3/3] 电视 arm64（全量裁剪 AOT） $(date +%T) ==="
for i in 1 2 3 4 5; do rm -rf src/TaoLive.Tv/obj src/TaoLive.Tv/bin 2>/dev/null for d in src/TaoLive.Tv/obj src/TaoLive.Tv/bin; do rm -rf "$d"; donefor d in src/TaoLive.Tv/obj src/TaoLive.Tv/bin; do rm -rf "$d"; done break; sleep 1; done
dotnet publish src/TaoLive.Tv/TaoLive.Tv.csproj -c Release \
  -r android-arm64 -p:RunAOTCompilation=true -p:AndroidPackageFormat=apk \
  -p:AndroidBuildAbi=android-arm64 -p:AndroidSdkDirectory="$ANDROID_SDK" -p:JavaSdkDirectory="$JDK" \
  -maxcpucount:1 -p:UseSharedCompilation=false -m:1 || { echo "[失败] 电视 arm64"; exit 1; }
TV64_APK=$(find src/TaoLive.Tv/bin/Release/net10.0-android36.0/android-arm64/publish -name "*-Signed.apk" | head -1)
[ -n "$TV64_APK" ] || { echo "[验收失败] 电视 arm64 没找到签名 apk"; exit 1; }
echo "[出包成功] $TV64_APK"; md5sum "$TV64_APK"

echo "=== 归档命名 ==="
cp "$PHONE_APK" "$OUT/TaoLive-手机-arm64-vc36-$SHORT.apk.zip"
cp "$TV32_APK"  "$OUT/TaoLive-电视-arm32-vc36-$SHORT.apk.zip"
cp "$TV64_APK"  "$OUT/TaoLive-电视-arm64-vc36-$SHORT.apk.zip"
md5sum "$OUT"/*-vc36-$SHORT.apk.zip
echo "=== ALL DONE $(date +%T) ==="
