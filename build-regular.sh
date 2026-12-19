#!/bin/bash
# 常规版出包（分树改造 2026-12-05，老板令「Git 新建独立分支作为常规版，AI版提交自己的 常规版也提交自己的」）：
# 常规版独立分支 vc26-regular 在独立 worktree 出包，与 AI 版线（vc26-bingyuan，主检出）两目录并行互不干扰。
# 首次运行自动 git worktree add 建树；常规版源码零 AI 模块（src/TaoAi、src/TaoAi.Core、*.Ai.cs 均不在分支上）。
# 用法：./build-regular.sh [phone|tv|both]（缺省 both）
set -u
MAIN=/root/workspace/projects/3222696/stage3/TaoLiveNext
SRC=/root/workspace/projects/3222696/stage3/TaoLiveNext-regular
BRANCH=vc26-regular
if [ ! -d "$SRC" ]; then
  git -C "$MAIN" worktree add "$SRC" -b "$BRANCH" 2>/dev/null || git -C "$MAIN" worktree add "$SRC" "$BRANCH"
fi
cd "$SRC"
export DOTNET_ROOT=/root/workspace/.local/dotnet10
export PATH=$DOTNET_ROOT:$PATH
export DOTNET_gcServer=0
SDK_ARGS="-p:AndroidSdkDirectory=/root/workspace/.local/android-sdk -p:JavaSdkDirectory=/root/workspace/.local/jdk-21"
TARGET="${1:-both}"

build_tv() {
  echo "=== TV REGULAR BUILD START $(date +%T) ==="
  dotnet build src/TaoLive.Tv/TaoLive.Tv.csproj -c Release -maxcpucount:1 -p:UseSharedCompilation=false $SDK_ARGS > /tmp/build_tv_regular.log 2>&1
  echo "TV EXIT=$?"
  echo "TV errors: $(grep -c ': error' /tmp/build_tv_regular.log)"
  echo "TV warnings: $(grep -c ': warning' /tmp/build_tv_regular.log)"
  ls -la src/TaoLive.Tv/bin/Release/net10.0-android36.0/*-Signed.apk 2>/dev/null
}

build_phone() {
  echo "=== PHONE REGULAR BUILD START $(date +%T) ==="
  dotnet build src/TaoLive.Phone/TaoLive.Phone.csproj -c Release -maxcpucount:1 -p:UseSharedCompilation=false $SDK_ARGS > /tmp/build_phone_regular.log 2>&1
  echo "PHONE EXIT=$?"
  echo "PHONE errors: $(grep -c ': error' /tmp/build_phone_regular.log)"
  echo "PHONE warnings: $(grep -c ': warning' /tmp/build_phone_regular.log)"
  ls -la src/TaoLive.Phone/bin/Release/net10.0-android36.0/*-Signed.apk 2>/dev/null
}

case "$TARGET" in
  tv) build_tv ;;
  phone) build_phone ;;
  both) build_tv; build_phone ;;
  *) echo "用法：./build-regular.sh [phone|tv|both]" ;;
esac
echo "=== DONE $(date +%T) ==="
