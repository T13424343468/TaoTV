#!/bin/bash
# TaoTV 壳出包脚本（手机 arm64 单架构，AOT 全量裁剪）
# 口径：删 bin/obj 重编 → dotnet publish TaoLive2.Shell -r android-arm64
#       RunAOTCompilation=true AndroidPackageFormat=apk -m:1 工作站 GC
# 产物：src/TaoLive2.Shell/bin/Release/net10.0-android36.0/android-arm64/publish/*-Signed.apk
set -u
cd /root/workspace/projects/3659200-src
export DOTNET_ROOT=/root/workspace/.local/dotnet10
export PATH=$DOTNET_ROOT:$PATH
export DOTNET_gcServer=0
SDK_ARGS="-p:AndroidSdkDirectory=/root/workspace/.local/tools/android-sdk -p:JavaSdkDirectory=/root/workspace/.local/jdk-21"

echo "=== 清理 bin/obj $(date +%T) ==="
rm -rf src/TaoLive2.Shell/bin src/TaoLive2.Shell/obj

echo "=== SHELL PUBLISH START $(date +%T) ==="
dotnet publish src/TaoLive2.Shell/TaoLive2.Shell.csproj -c Release -r android-arm64 \
  -p:RunAOTCompilation=true -p:AndroidPackageFormat=apk \
  -maxcpucount:1 -p:UseSharedCompilation=false $SDK_ARGS > /tmp/build_taotv_shell.log 2>&1
echo "SHELL EXIT=$?"
echo "errors: $(grep -c ': error' /tmp/build_taotv_shell.log)"
echo "warnings: $(grep -c ': warning' /tmp/build_taotv_shell.log)"
ls -la src/TaoLive2.Shell/bin/Release/net10.0-android36.0/android-arm64/publish/*-Signed.apk 2>/dev/null
echo "=== ALL DONE $(date +%T) ==="
