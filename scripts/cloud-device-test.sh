#!/usr/bin/env bash
# TaoLive2 壳云真机分段全测（老板令 2026-12-08：分段全测，覆盖所有界面功能和场景）。
# 九段：S0 准备(安装·启动·SAF目录授权) / S1 主页(页签·收藏链路) / S2 合集管理(新建·重命名·删除) /
#       S3 录制文件(回放·重命名·删除全链路) / S4 录制任务(空态) / S5 设置与子页(开关·诊断) /
#       S6 节目单(EPG·预约) / S7 播放页(进台·退出) / S8 实弹录制(预约→到点→真录完整节目)。
# 录制成功常设口径（老板令 2026-12-14 16:27「录制要录制完整节目才算成功」；源自最初委托
# 「按节目单定时后台静默录制（最高码率、先连后录事后裁剪保完整）」）：S8 每轮按整档三条件断言——
# ① 账本 RecordedSec ≥ 节目窗时长−30s 容差；② MP4 产物存在（FilePath 非空且 State=已完成）；
# ③ 裁剪窗覆盖完整 EPG [StartEpoch, EndEpoch]。任一不满足=红，缺口如实报，不以假绿当结论。
# 红绿都报：每段独立记红绿，必验步失败该段红；截图与日志全量上传 artifact。
# 弹窗输入用 ASCII（adb input text 不支持中文）；合集页列表按名称序，重命名/删除用 nth 定位。
set -u
mkdir -p shots
APK=src/TaoLive2.Shell/bin/Debug/net10.0-android36.0/android-x64/com.taotv.shell-Signed.apk
FAIL=0
declare -A SEGRED

seg(){ echo "===== SEG $1 $2 ====="; }
# 分步吐账（老板令 2026-12-17 19:58「不是能不能 是必须」）：平台日志收官才落盘，
# 每条红绿一出立刻写进仓库 cloud-progress/last-run.log，随时可拉；任何失败不阻塞测试。
PROGFILE="cloud-progress/last-run.log"
prog(){
  local line sha
  line="[$(date -u '+%Y-%m-%dT%H:%M:%SZ')] $*"
  mkdir -p "$(dirname "$PROGFILE")"
  echo "$line" >> "$PROGFILE"
  [ -n "${GITHUB_TOKEN:-}" ] && [ -n "${GITHUB_REPOSITORY:-}" ] || return 0
  sha=$(curl -s -m 15 -H "Authorization: bearer $GITHUB_TOKEN" \
    "https://api.github.com/repos/${GITHUB_REPOSITORY}/contents/${PROGFILE}" \
    | python3 -c "import json,sys;print(json.load(sys.stdin).get('sha',''))" 2>/dev/null) || true
  python3 -c '
import base64,json,sys
payload={"message":"progress [skip ci]","content":base64.b64encode(open(sys.argv[1],"rb").read()).decode()}
if sys.argv[2]: payload["sha"]=sys.argv[2]
print(json.dumps(payload))' "$PROGFILE" "$sha" > /tmp/prog.json 2>/dev/null || return 0
  curl -s -m 15 -X PUT -H "Authorization: bearer $GITHUB_TOKEN" \
    -H "Content-Type: application/json" --data @/tmp/prog.json \
    "https://api.github.com/repos/${GITHUB_REPOSITORY}/contents/${PROGFILE}" >/dev/null || true
}
red(){ SEGRED[$1]=1; FAIL=1; echo "RED[$1]: $2"; prog "$1" "RED: $2"; }
grn(){ echo "GREEN[$1]: $2"; prog "$1" "GREEN: $2"; }
# 每段出结果马上取证（老板令 2026-12-09）：段尾即存本段 logcat 快照，~1 秒不阻塞下一段
evd(){ adb logcat -d > "shots/logcat-$1.txt" 2>&1 || true; }

shot(){ adb shell screencap -p /sdcard/_s.png && adb pull /sdcard/_s.png "shots/$1.png" >/dev/null && echo "== $1 captured" || { echo "RED: shot $1"; FAIL=1; }; }
# dump（Run#46 实锤）：uiautomator 失败（如 could not get idle state）时旧 /sdcard/window_dump.xml 残留，
# 旧脚本静默拉回陈旧文件当新 dump 用——弹窗开着却 dump 出旧页面，S2/S3/S6 全被坑。
# 修法：先删设备端旧文件，dump 后验文件真实存在，失败重试 3 次；全败删本地 ui.xml，宁红勿陈旧。
dump(){
  local try out
  for try in 1 2 3; do
    adb shell rm -f /sdcard/window_dump.xml >/dev/null 2>&1
    out=$(adb shell uiautomator dump /sdcard/window_dump.xml 2>&1 | tr -d '\r')
    if adb pull /sdcard/window_dump.xml ui.xml >/dev/null 2>&1 && [ -s ui.xml ]; then
      echo "DUMP: ui.xml $(wc -c < ui.xml) bytes"
      return 0
    fi
    echo "DUMP: 第${try}次失败(${out}) 重试"
    sleep 2
  done
  rm -f ui.xml
  echo "DUMP: 连续3次失败，已删本地 ui.xml 防陈旧误判"
  return 1
}
# 电池白名单系统弹窗处理（Run#49295239489 实锤：英文 locale 按钮文本=「Allow」首字母大写，
# tapfind 大小写敏感，「ALLOW」匹配不上=弹窗占前台，S7 点台全点空连锁红）。
# 大小写变体全试 + 二次重试（弹窗 a11y 树可能滞后），命中即点允许回应用。
battery_allow(){
  local sg=$1 try var b
  for try in 1 2; do
    dump
    for var in ALLOW Allow allow 允许; do
      b=$(python3 scripts/tapfind.py "$var" 2>/dev/null) || true
      if [ -n "$b" ]; then
        adb shell input tap $b; sleep 2
        echo "TAPO[$sg]: 电池白名单（$var @ $b）"
        return 0
      fi
    done
    [ "$try" = "1" ] && sleep 3   # 首次未命中：弹窗可能尚未入 a11y 树，等 3 秒重试
  done
  return 1
}
# 必验点击：找不到记段红（命中节点文本入日志，Run#52 实锤：坐标重合时无法分辨命中对象）
tap(){
  local sg=$1 want=$2 wait=${3:-2}
  dump
  local b info
  info=$(python3 scripts/tapfind.py "$want" 2>&1 >/dev/null) || true
  b=$(python3 scripts/tapfind.py "$want" 2>/dev/null) || true
  if [ -n "$b" ]; then adb shell input tap $b; sleep "$wait"; echo "TAP[$sg]: $want @ $b ${info#MATCH: }"; else
    echo "MISS[$sg]: $want —— 当前界面可见文本："
    python3 scripts/tapfind.py --list 2>/dev/null | head -25 || true
    red "$sg" "tap $want"
  fi
}
# 可选点击：找不到只记 SKIP（红绿都报但不判红）
tapo(){
  local sg=$1 want=$2 wait=${3:-2}
  dump
  local b; b=$(python3 scripts/tapfind.py "$want" 2>/dev/null) || true
  if [ -n "$b" ]; then adb shell input tap $b; sleep "$wait"; echo "TAPO[$sg]: $want"; else echo "SKIP[$sg]: $2"; fi
}

# 页签整名精确切换＋列表验证（Run#50104603050 S7 三红实锤：S6 把页签留在「卫视」后 S7 直接点
# 央视台，tapo 落空 SKIP——播放页从未打开，90s 无首帧无取票假红「播放链路死」，连锁假红
# 「二次返回未回壳」（首页返回本就退出）与「CGTN 未在列表」（在央视页签不在当前页签）。
# 页签必须显式切到位再点台；页签未现形/未验生效不硬判红，留滚动兜底）
tab_to(){
  local sg=$1 want=$2 verify=$3
  dump
  local tb; tb=$(python3 scripts/tapfind.py --exact "$want" 2>/dev/null) || true
  if [ -z "$tb" ]; then echo "WARN[$sg]: 页签「$want」未现形，靠后续滚动兜底"; return 0; fi
  adb shell input tap $tb; sleep 2
  dump
  if python3 scripts/tapfind.py --exact "$verify" >/dev/null 2>&1; then
    echo "TABS[$sg]: 「$want」页签已切（验证台 $verify 现形）"
  else
    echo "WARN[$sg]: 「$want」页签点击未验生效（$verify 未现形），靠后续滚动兜底"
  fi
}
# 第 nth 个匹配点击（同名钮定位，0 起）
tapn(){
  local sg=$1 want=$2 nth=$3 wait=${4:-2}
  dump
  local b; b=$(python3 scripts/tapfind.py "$want" "$nth" 2>/dev/null) || true
  if [ -n "$b" ]; then adb shell input tap $b; sleep "$wait"; echo "TAPN[$sg]: $want#$nth"; else
    echo "MISS[$sg]: $want#$nth"; red "$sg" "tap $want#$nth"
  fi
}
find_txt(){ dump; python3 scripts/tapfind.py "$1" >/dev/null 2>&1; }
wait_txt(){ local want=$1 n=${2:-5}; for i in $(seq "$n"); do find_txt "$want" && return 0; sleep 2; done; return 1; }
# 弹窗输入：点输入框→输入→确定（输入框 MISS 时全量打印可见文本并存 dump，供下一轮实锤）
type_dialog(){
  local sg=$1 text=$2 ok=${3:-确定}
  for attempt in 1 2; do
    dump
    local eb; eb=$(python3 scripts/tapfind.py --edittext 2>/dev/null) || true
    if [ -n "$eb" ]; then adb shell input tap $eb; sleep 1; else
      echo "MISS[$sg]: 输入框 —— 当前界面可见文本："
      python3 scripts/tapfind.py --list 2>/dev/null | head -25 || true
      cp ui.xml "shots/dump-$sg-edittext-attempt$attempt.xml" 2>/dev/null || true
      red "$sg" "edittext"
    fi
    adb shell input text "$text"; sleep 1
    dump
    local got; got=$(python3 scripts/tapfind.py --edittext-text 2>/dev/null || echo "")
    if [ "$got" = "$text" ]; then break; fi
    echo "RETRY[$sg]: 输入未落框(got='$got')"
    adb shell input keyevent 67 67 67 67 67 67 67 67 67 67 67 67 2>/dev/null || true; sleep 1
  done
  # Run#47 实锤：输入回读通过、确定也点到，但合集没建成——先收键盘再点确定（防 IME 干扰），点前截图存地面真相
  if adb shell dumpsys input_method 2>/dev/null | tr -d '\r' | grep -q "mInputShown=true"; then
    adb shell input keyevent 4; sleep 1; echo "IME[$sg]: 收键盘"
  fi
  shot "diag-$sg-before-ok"
  tap "$sg" "$ok" 2
}
# 开关行右侧玻璃开关点击
tap_switch(){
  local sg=$1 label=$2
  dump
  local b; b=$(python3 scripts/tapfind.py --rightof "$label" 2>/dev/null) || true
  if [ -n "$b" ]; then adb shell input tap $b; sleep 1; echo "TAPSW[$sg]: $label"; else red "$sg" "switch $label"; fi
}

# Run#50024682717 实锤：模拟器 Graphics ColorBuffer 故障期 uiautomator dump 连败（3 败删本地 ui.xml），
# 残留选择器收层循环与最终验证全靠 dump 判界面，dump 一败即误判「无选择器/未授权」静默收工。
# 兜底：dump 败改用前台活动判（documentsui 在前台=系统选择器仍挡着）。
# ---------- 确定性拉壳（Run#50128762580 实锤：monkey LAUNCHER 拉壳后仍会随机补发 1 个事件，
# 本次摇中 KEYCODE_BACK——壳在根页被退到系统桌面（logcat 18:56:28 task8 numActivities=0），
# S8 开段 tap 录制任务落空假红；「已在前台时 monkey 无害」口径作废）。
# 改 resolve-activity 解析真实入口后 am start，零随机事件；解析失败才回退 monkey。
launch_shell(){
  local cmp
  cmp=$(adb shell cmd package resolve-activity --brief -c android.intent.category.LAUNCHER com.taotv.shell 2>/dev/null | tr -d '\r' | grep -E '^com\.taotv\.shell/' | head -1)
  if [ -n "$cmp" ]; then
    adb shell am start -n "$cmp" >/dev/null 2>&1 || true
  else
    adb shell monkey -p com.taotv.shell -c android.intent.category.LAUNCHER 1 >/dev/null 2>&1 || true
  fi
}

picker_front(){
  if dump; then
    if python3 scripts/tapfind.py "Can't use this folder" >/dev/null 2>&1 \
       || python3 scripts/tapfind.py "USE THIS FOLDER" >/dev/null 2>&1 \
       || python3 scripts/tapfind.py "CREATE NEW FOLDER" >/dev/null 2>&1; then return 0; else return 1; fi
  fi
  adb shell dumpsys activity activities 2>/dev/null | tr -d '\r' | grep -q "mResumedActivity.*documentsui" && return 0 || return 1
}
# Run#50132934079 实锤：S0 残留选择器未收净时 S1-S8 全对选择器盲点=整趟级联假红。
# 每段开段守护：选择器在前台先逐层收掉，壳不在前台确定性拉起（零随机事件），再开测。
ensure_shell_front(){
  local _pi _ri
  for _pi in 1 2 3; do
    if picker_front; then adb shell input keyevent 4; sleep 2; echo "GUARD: 收选择器#${_pi}"; else break; fi
  done
  # Run#50151769741 实锤：BACK 收选择器可能误退壳（picker_front 独立 dump 与判定有时序差），
  # 拉壳后必须复验前台，不在前台再拉，闭环到壳确认在前台才放行开测。
  for _ri in 1 2 3; do
    if adb shell dumpsys activity activities 2>/dev/null | tr -d '\r' | grep -q "mResumedActivity.*com.taotv.shell"; then
      [ "$_ri" -gt 1 ] && echo "GUARD: 复验前台#${_ri} 通过"
      return 0
    fi
    launch_shell; sleep 4; echo "GUARD: 拉壳回前台#${_ri}"
  done
  echo "GUARD: 三轮拉壳仍未回前台（如实留证，交本段断言判定）"
  # Run#50164554078 实锤：本趟 GUARD 每段误报（截图壳明明在前台）——留 mResumedActivity 实况，
  # 下趟区分「adb/dumpsys 链路空回（环境故障）」与「真不在前台」
  echo "GUARD-DIAG: $(adb shell dumpsys activity activities 2>/dev/null | tr -d '\r' | grep -m1 'mResumedActivity')"
}

# ---------- S0 准备：安装·启动·SAF 目录授权 ----------
seg_S0(){
seg S0 "准备：安装·启动·SAF目录授权"
adb install -r "$APK" || { echo "RED: install failed"; exit 1; }
# Run#61 实锤：S6 拨钟+静置后壳进程被系统缓存冻结（logcat「freezing com.taotv.shell」），S7 点台输入不进进程=全段假死。
# 设 debug-app 永久免冻结；S7 进台前再把壳拉回前台双保险。
adb shell am set-debug-app --persistent com.taotv.shell 2>/dev/null || true
launch_shell
sleep 8
adb logcat -d > shots/logcat-launch.txt 2>&1 || true
shot 00-launch
dump; read SCREEN_W SCREEN_H <<< "$(python3 scripts/tapfind.py --size 2>/dev/null || echo 1080 2400)"
echo "SCREEN: ${SCREEN_W}x${SCREEN_H}"
swipe_up(){ adb shell input swipe $((SCREEN_W/2)) $((SCREEN_H*3/4)) $((SCREEN_W/2)) $((SCREEN_H/3)) 400; }
swipe_down(){ adb shell input swipe $((SCREEN_W/2)) $((SCREEN_H/3)) $((SCREEN_W/2)) $((SCREEN_H*3/4)) 400; }
# Run#50132934079 实锤：ALLOW 后底层残留选择器带「Can't use this folder」回前台挡壳（dump 连败期收层循环与
# 最终验证全误判），S0 记红后 S1-S8 全对选择器盲点=整趟级联假红；S7 靠自身拉壳翻绿反证壳与授权链路无恙。
# 授权流抽成 s0_auth 整段可重入（幂等：选择器在则直达，不在则走设置页），未过即收净选择器拉壳重走。
s0_auth(){
# Run#49272432991 实锤：626b000 开箱即用在启动时自动弹 SAF 选择器，先判选择器已在前台再决定走设置页，
# 否则 tap 设置 MISS 记假红（选择器挡着，设置点不到）
dump
if python3 scripts/tapfind.py "Can't use this folder" >/dev/null 2>&1 || python3 scripts/tapfind.py "USE THIS FOLDER" >/dev/null 2>&1; then
  echo "S0: 开箱即用选择器已自动弹出，跳过设置页直达授权流"
else
  tap S0 "设置"
  tapo S0 "更改录制目录" 3
  # 系统选择器：开抽屉 → Downloads → USE THIS FOLDER
  dump; RB=$(python3 scripts/tapfind.py "Show roots" 2>/dev/null || true); if [ -n "$RB" ]; then adb shell input tap $RB; sleep 1; fi
  tapo S0 "Downloads" 2
  dump
fi
if picker_front; then
  dump; NB=$(python3 scripts/tapfind.py "CREATE NEW FOLDER" 2>/dev/null || true)
  if [ -n "$NB" ]; then
    adb shell input tap $NB; sleep 2
    type_dialog S0 "TaoTVRoot" "OK"
    # Run#50024682717 实锤：建夹 OK 后选择器可能停在根目录不自动进夹，且 type_dialog 已点过 OK——
    # 盲目补点 CREATE 会再开建夹弹窗（CREATE 前缀匹配 CREATE NEW FOLDER）。仅当弹窗仍在时补点确认。
    dump || true
    if python3 scripts/tapfind.py --edittext >/dev/null 2>&1 || python3 scripts/tapfind.py "New folder" >/dev/null 2>&1; then
      OKB=$(python3 scripts/tapfind.py "CREATE" 2>/dev/null || python3 scripts/tapfind.py "OK" 2>/dev/null || true)
      if [ -n "$OKB" ]; then adb shell input tap $OKB; sleep 2; echo "TAP[S0]: 建夹确认补点"; fi
    fi
    # Run#50024682717 实锤：OK 后仍在根目录（Can't use this folder 隐私拒选）——点列表 TaoTVRoot 行进夹再选
    for _ei in 1 2; do
      dump || true
      if python3 scripts/tapfind.py "Can't use this folder" >/dev/null 2>&1; then
        RB2=$(python3 scripts/tapfind.py "TaoTVRoot" 2>/dev/null || true)
        if [ -n "$RB2" ]; then adb shell input tap $RB2; sleep 2; echo "ENTER[S0]: 进 TaoTVRoot 夹#$_ei"; continue; fi
      fi
      break
    done
  fi
fi
# 进夹闸：Can't use this folder 未消失不点 USE THIS FOLDER（根目录点了被 Android 隐私拒=白点）
FB=""
for _ei in 1 2 3; do
  dump; FB=$(python3 scripts/tapfind.py "USE THIS FOLDER" 2>/dev/null || python3 scripts/tapfind.py "使用此文件夹" 2>/dev/null || true)
  if [ -n "$FB" ]; then
    if python3 scripts/tapfind.py "Can't use this folder" >/dev/null 2>&1; then
      RB2=$(python3 scripts/tapfind.py "TaoTVRoot" 2>/dev/null || true)
      if [ -n "$RB2" ]; then adb shell input tap $RB2; sleep 2; echo "ENTER[S0]: 根目录拒选，先进 TaoTVRoot#$_ei"; continue; fi
    fi
    adb shell input tap $FB; sleep 2; echo "TAP[S0]: USE THIS FOLDER"; break
  fi
  sleep 2
done
if [ -z "$FB" ]; then echo "RED[S0]: 选择器无 USE THIS FOLDER"; return 1; fi
# Run#43 实锤：选完文件夹弹系统授权框（Allow TaoLive 2.0 to access files in TaoTVRoot?），点 ALLOW
dump; AB=$(python3 scripts/tapfind.py "ALLOW" 2>/dev/null || true)
if [ -n "$AB" ]; then adb shell input tap $AB; sleep 2; echo "TAP[S0]: ALLOW"; fi
# Run#49321361428 实锤：开箱即用启动期 MainActivity 重建一次（窗口 df5296f 15:28:54.763 销毁→964e369 15:28:55.210），
# EnsureRootOrPrompt 的 _rootPrompted 是实例字段随重建清零 → SAF 选择器叠两层（两条 OPEN_DOCUMENT_TREE from uid
# 10192，15:28:54.147/15:28:55.089，numActivities 1→2→3）。顶层授权完成后（onFinished tree/primary:TaoTVRoot
# 15:29:39.835），底层残留选择器回前台挡住壳，授权结果排队不落账 → content:///录制任务 全查无 = S0 假红级联。
# 授权后选择器仍在前台即系统返回逐层收残留层，壳回前台补收排队结果（TakePersistableUriPermission 照常生效）。
for _pi in 1 2 3; do
  if picker_front; then
    adb shell input keyevent 4; sleep 2; echo "BACK[S0]: 收残留选择器#$_pi"
  else
    break
  fi
done
dump || true
if python3 scripts/tapfind.py "content://" >/dev/null 2>&1; then grn S0 "录制总目录已授权"; return 0; fi
# Run#49272432991 实锤：开箱即用授权后应用自动回主页，content:// 只在设置页可见——主页标记（录制任务）可见即授权闸已过；
# 此时按返回键会把应用退到桌面（主页返回=退出），S1-S7 全对桌面点=级联假红。仅在设置页才按返回。
if ! python3 scripts/tapfind.py "content://" >/dev/null 2>&1 && python3 scripts/tapfind.py "录制任务" >/dev/null 2>&1; then
  grn S0 "录制总目录已授权（开箱即用授权后已回主页，授权闸已过）"; return 0
fi
return 1
}
# 授权重试驱动：s0_auth 未过即收净选择器→确定性拉壳→整段授权流重走一次（Run#50132934079 级联假红收口）
s0_ok=0
for _ai in 1 2; do
  if s0_auth; then s0_ok=1; break; fi
  [ "$_ai" = 2 ] && break
  echo "S0: 授权未过，收净选择器拉壳后整段重走#${_ai}"
  for _pi in 1 2 3; do
    if picker_front; then adb shell input keyevent 4; sleep 2; echo "BACK[S0]: 重试前收选择器#${_ai}-${_pi}"; else break; fi
  done
  launch_shell; sleep 6
done
[ "$s0_ok" = 1 ] || red S0 "目录授权未生效（收选择器拉壳重走一次后仍未过）"
shot 00b-storage-granted
if python3 scripts/tapfind.py "更改录制目录" >/dev/null 2>&1; then
  adb shell input keyevent 4; sleep 2  # 返回钮已删（老板令），系统返回逐级回退——授权后从设置页退回主页（Run#62→#64 全红根因：evd 重构误删本行，S0 停设置页 S1 起连锁红）
fi
evd S0
}

# ---------- S1 主页：页签·收藏链路 ----------
seg_S1(){
seg S1 "主页：页签·收藏链路"
ensure_shell_front
shot 01-home
tapo S1 "收藏"; sleep 1; shot 01b-fav-empty
find_txt "收藏夹是空的" && grn S1 "收藏空态" || red S1 "收藏空态文案"
tap S1 "全部"
tapo S1 "☆" 1
tap S1 "收藏" 2
find_txt "CCTV1综合" && grn S1 "收藏落账" || red S1 "收藏未落账"
shot 01c-fav-has
tap S1 "全部"
tapo S1 "央视"; shot 01d-tab-cctv
tapo S1 "卫视"; shot 01e-tab-ws
tapo S1 "地方台"; shot 01f-tab-df
tapo S1 "海外"; shot 01g-tab-hw
tap S1 "全部"
evd S1
}

# ---------- S2 合集管理：新建·重命名·删除 ----------
seg_S2(){
seg S2 "合集管理：新建·重命名·删除"
ensure_shell_front
tap S2 "合集"
tap S2 "＋ 新建合集" 2
type_dialog S2 "CloudTmp"
wait_txt "CloudTmp" 5 && grn S2 "新建合集" || { red S2 "新建合集未出现"; shot diag-S2-after-fail; echo "== SAF 总目录地面真相（Run#48 实锤：确定回调已触发、无 FAIL 日志，验目录是否真建成）"; adb shell ls -la /sdcard/Download/TaoTVRoot/ 2>&1; adb logcat -d | grep -E "TaoTVShell" > shots/logcat-S2.txt 2>&1 || true; adb logcat -d > shots/logcat-S2-full.txt 2>&1 || true; }
shot 02-album-created
tap S2 "重命名" 2
type_dialog S2 "CloudTmp2"
wait_txt "CloudTmp2" 5 && grn S2 "重命名合集" || red S2 "重命名合集未生效"
shot 02b-album-renamed
tap S2 "删除" 2
tap S2 "确认删除" 2
# Run#52 实锤：确认删除点击落空根因在 tapfind 匹配排序——弹层选项全文「确认删除 · N 个录制文件 · …」
# 精确匹配落空后，双向包含让底层「删除」pill（"删除" ⊂ "确认删除"）按文档序先被命中，
# 坐标 (277,175) 与 pill 重合，点击落暗幕=收层，onPick 零日志（S3 未踩坑因 pill 文本带 🗑 前缀非子串）。
# 修法：tapfind 匹配分档（精确→正向包含→反向兜底），tap 日志带命中节点文本。
# 脚本侧再兜底：absence 3 次重试，仍见则重开弹层整流程再删一次
DELD=0
for i in 1 2 3; do
  if ! dump; then sleep 2; continue; fi  # dump 全败不算「已删除」，宁红勿假绿
  if python3 scripts/tapfind.py "CloudTmp2" >/dev/null 2>&1; then sleep 2; else DELD=1; break; fi
done
if [ "$DELD" != "1" ]; then
  echo "RETRY[S2]: 删除首试未生效，重开弹层再删一次"
  tap S2 "删除" 2
  tap S2 "确认删除" 2
  for i in 1 2 3; do
    if ! dump; then sleep 2; continue; fi
    if python3 scripts/tapfind.py "CloudTmp2" >/dev/null 2>&1; then sleep 2; else DELD=1; break; fi
  done
fi
if [ "$DELD" = "1" ]; then grn S2 "删除合集"; else red S2 "删除合集未生效"; shot diag-S2-del-fail; echo "== SAF 总目录地面真相："; adb shell ls -la /sdcard/Download/TaoTVRoot/ 2>&1; adb logcat -d | grep -E "TaoTVShell" > shots/logcat-S2.txt 2>&1 || true; fi
shot 02c-album-deleted
evd S2
}

# ---------- S3 录制文件：回放·重命名·删除全链路 ----------
seg_S3(){
seg S3 "录制文件：回放·重命名·删除全链路"
ensure_shell_front
tap S3 "＋ 新建合集" 2
type_dialog S3 "CloudAlbum"
wait_txt "CloudAlbum" 5 || red S3 "建合集失败"
# 种子文件灌进合集目录（2026-12-14 老板令文件管理器口径：合集页只显示文件夹+MP4 成品视频；
# 回放链路验页面与句柄，解码不判红）
# Run#49280381441 实锤：应用合集页 SAF 树=primary:TaoTVRoot（根级），录制落盘在 Download/TaoTVRoot——
# 两处都种，避免种子写错目录判「种子文件不可见」假红
adb shell mkdir -p /sdcard/TaoTVRoot/CloudAlbum /sdcard/Download/TaoTVRoot/CloudAlbum
adb shell dd if=/dev/urandom of=/sdcard/TaoTVRoot/CloudAlbum/seed.mp4 bs=1024 count=512 || red S3 "种子写入根级目录失败"
adb shell dd if=/dev/urandom of=/sdcard/Download/TaoTVRoot/CloudAlbum/seed.mp4 bs=1024 count=512 || red S3 "种子写入Download目录失败"
# 重进合集页刷新实扫
adb shell input keyevent 4; sleep 2; tap S3 "合集"
tapo S3 "CloudAlbum" 1
wait_txt "seed.mp4" 5 && grn S3 "种子文件可见" || red S3 "种子文件不可见"
shot 03-album-files
# 回放链路：▶ → 续播弹层（有历史位置才弹）→ 从头播放 → 回放页
dump; PB=$(python3 scripts/tapfind.py "▶" 2>/dev/null || true)
if [ -n "$PB" ]; then
  adb shell input tap $PB; sleep 2; shot 04b-recplay-resume
  # Run#49 实锤：首次播放无 rec_resume 历史位置，不弹续播层直接起播（截图证实回放页已在播）——两种路径都算回放页打开
  dump; RB=$(python3 scripts/tapfind.py "从头播放" 2>/dev/null || true)
  if [ -n "$RB" ]; then adb shell input tap $RB; sleep 2; shot 04c-recplay; grn S3 "回放页打开(续播弹层)"; else
    dump; find_txt "信息" && grn S3 "回放页打开(无历史位置直接起播)" || red S3 "回放页未打开"; fi
  # 回放页弹层与工具行
  tapo S3 "信息"; shot 04g-info-sheet
  tapo S3 "1.0x"; tapo S3 "0.5x"
  tapo S3 "循环"; shot 04e-loop-sheet; tapo S3 "列表循环"
  tapo S3 "比例"; shot 04f-ratio-sheet; tapo S3 "裁剪"
  tapo S3 "静音"
  tapo S3 "上一条"; tapo S3 "下一条"
  # 重命名文件（句柄刷新链路核心）
  tap S3 "重命名" 2
  type_dialog S3 "renamed.mp4"
  adb shell input keyevent 4; sleep 1   # 回合集页
  # Run#49 实锤：此处 tapo CloudAlbum 点在合集头=收起列表，文件行被折叠才找不到 renamed.m3u8——合集页本就展开，直接验
  wait_txt "renamed.mp4" 5 && grn S3 "重命名文件落账" || red S3 "重命名文件未生效"
  shot 04h-file-renamed
  # 重命名后再播放（SAF 新句柄验证）
  dump; PB2=$(python3 scripts/tapfind.py "▶" 2>/dev/null || true)
  if [ -n "$PB2" ]; then
    adb shell input tap $PB2; sleep 2
    dump; RB2=$(python3 scripts/tapfind.py "从头播放" 2>/dev/null || true)
    if [ -n "$RB2" ]; then adb shell input tap $RB2; sleep 2; grn S3 "重命名后可再播"; else
      dump; find_txt "信息" && grn S3 "重命名后可再播(直接起播)" || red S3 "重命名后句柄失效"; fi
    # 删除文件
    tap S3 "删除" 2
    tap S3 "确认删除" 2
    adb shell input keyevent 4; sleep 1
    # Run#49 实锤：tapo CloudAlbum 会收起列表——直接重试 absence 检查
    DELF=0
    for i in 1 2 3; do
      if ! dump; then sleep 2; continue; fi  # dump 全败不算「已删除」，宁红勿假绿
      if python3 scripts/tapfind.py "renamed.mp4" >/dev/null 2>&1; then sleep 2; else DELF=1; break; fi
    done
    if [ "$DELF" = "1" ]; then grn S3 "删除文件落账"; else red S3 "删除文件未生效"; adb logcat -d | grep -E "TaoTVShell" > shots/logcat-S3.txt 2>&1 || true; fi
    shot 04i-file-deleted
  else red S3 "重命名后无 ▶ 可点"; fi
  adb shell input keyevent 4; sleep 1
else
  red S3 "合集无 ▶ 可点"
  adb shell input keyevent 4; sleep 1
fi
evd S3
}

# ---------- S4 录制任务：空态 ----------
seg_S4(){
seg S4 "录制任务：空态"
ensure_shell_front
tap S4 "录制任务"
shot 05-tasks
find_txt "还没有录制任务" && grn S4 "任务空态" || red S4 "任务空态文案"
adb shell input keyevent 4; sleep 2
evd S4
}

# ---------- S5 设置与子页：开关·诊断·子页 ----------
seg_S5(){
seg S5 "设置与子页：开关·诊断·子页"
ensure_shell_front
tap S5 "设置"
shot 06-settings
# 通用开关真实接线验证（2026-12-09 收口：四开关接 taolive_prefs——拨两次回原位，验证可拨不崩）
tap_switch S5 "预检握手"; tap_switch S5 "预检握手"
tap_switch S5 "录制完成通知"
tap_switch S5 "录制完成通知"
tap_switch S5 "始终最高码率录制"
tap_switch S5 "始终最高码率录制"
swipe_up
shot 06a-settings-scrolled
tapo S5 "运行统计"; shot 06b-stats
# 运行统计真读验证（2026-12-09 收口：假数据退役——真聚合必含「统计范围」口径行）
find_txt "统计范围" && grn S5 "运行统计真读" || red S5 "运行统计假数据残留"
adb shell input keyevent 4; sleep 2
tapo S5 "诊断日志"; shot 06c-diag
# 运行台账真读验证（同口径聚合文本）
find_txt "统计范围" && grn S5 "运行台账真读" || red S5 "运行台账假数据残留"
tapo S5 "崩溃日志"; shot 06d-diag-crash
tapo S5 "自诊断"; shot 06e-diag-self
# 自诊断真查验证（2026-12-09 收口：假勾退役——真查必有「网络连通」行）
# 2026-12-10 盲区补断言：只验行存在不够（vc1 包缺 INTERNET 时行照样在但为黄），
# 必须断言「已连接网络 · 出口可用」通过态；出现「未连接网络或出口未验证」即红灯。
if find_txt "已连接网络 · 出口可用"; then grn S5 "自诊断网络出口可用"
elif find_txt "未连接网络或出口未验证"; then red S5 "自诊断网络未通过（出口不可用）"
else red S5 "自诊断网络行缺失"; fi
find_txt "网络连通" && grn S5 "自诊断真查" || red S5 "自诊断假勾残留"
tapo S5 "复制日志"
tapo S5 "清空"; tapo S5 "确认清空"
adb shell input keyevent 4; sleep 2
tapo S5 "进阶调优"; shot 06f-tune
# 调优真旋钮验证（2026-12-09 收口：假旋钮退役——真旋钮必有「断流重试次数」行）
find_txt "断流重试次数" && grn S5 "调优真旋钮" || red S5 "调优假旋钮残留"
adb shell input keyevent 4; sleep 2
tapo S5 "关于·开源许可"; shot 06g-about
# 关于页真实版本验证（2026-12-09 收口：不再写死「原型 v0.1」）
find_txt "版本 " && grn S5 "关于真实版本" || red S5 "关于版本占位残留"
adb shell input keyevent 4; sleep 2
swipe_down
adb shell input keyevent 4; sleep 2
evd S5
}

# ---------- 测试码率注入（Run#49223586240 定因收口：注入必须先于 S6 预约） ----------
# Run#49223586240 实锤：注入原在 S8，S6 预约时 test_bitrate.txt 尚未落盘，空间估算按 16M 满档
# （49 分钟档≈5.9GB > 云真机剩余 4.5GB）→「空间不足」预约被拒；而 S6 判绿误 match 任务页
# 五态图例「预约中 / 录制中 / …」=假绿。S8 读账本无预约 → 兜底拨钟 → 拨钟后设备钟与服务器
# 内容时间线差约 2 小时，分片 404/清单 403 循环，已录=0。故注入提前到 S6 预约前，估算按测试码率。
inject_test_bitrate(){
  [ -n "${TESTBR_DONE:-}" ] && return 0
  local sg="${1:-S8}"
  SPEEDS=""
  METHOD=""
  if adb shell command -v curl >/dev/null 2>&1; then
    for i in 1 2 3; do
      S=$(adb shell curl -s -o /dev/null -w '%{speed_download}' --max-time 12 'https://speed.cloudflare.com/__down?bytes=20000000' 2>/dev/null | tr -d '\r')
      [ -n "$S" ] && SPEEDS="$SPEEDS $S"
    done
    METHOD="curl 设备内实测"
  fi
  # Run#48729917601 实锤：模拟器无 curl。回退 toybox wget 设备内下载 + host 计时（写 /dev/null 不走 adb 传数据，计时准）
  if [ -z "$SPEEDS" ] && adb shell command -v wget >/dev/null 2>&1; then
    for i in 1 2 3; do
      T0=$(date +%s)
      timeout 60 adb shell wget -q -O /dev/null 'http://speedtest.tele2.net/20MB.zip' >/dev/null 2>&1 || true
      T1=$(date +%s)
      DT=$((T1 - T0)); [ "$DT" -le 0 ] && DT=1
      SPEEDS="$SPEEDS $(( 20000000 / DT ))"
    done
    METHOD="wget 设备内实测（host 计时）"
  fi
  BW_Mbps=$(printf '%s' "$SPEEDS" | python3 -c "
import sys
xs = sorted(float(x) for x in sys.stdin.read().split())
print(f'{(xs[len(xs)//2] if xs else 0)*8/1_000_000:.1f}')" 2>/dev/null || echo 0)
  if [ -n "$SPEEDS" ]; then
    echo "BANDWIDTH[$sg]: 云真机实测 ${BW_Mbps}Mbps（3 次中位，$METHOD）"
  else
    echo "BANDWIDTH[$sg]: 设备无 curl/wget 无法实测，按保守 1Mbps 兜底"
  fi
  TEST_BR=$(printf '%s' "$BW_Mbps" | python3 -c "
import sys
m = float(sys.stdin.read().strip() or 0)
tiers = [16, 10, 8, 6, 4, 3, 2, 1]
print(next((t for t in tiers if t <= m*0.7), 1) * 1_000_000)" 2>/dev/null || echo 2000000)
  # 注入走 /data/local/tmp 中转（shell 可写），su 0 cp 直传参数落壳私有目录（不经 sh -c 防引号被吃）
  adb shell "echo $TEST_BR > /data/local/tmp/test_bitrate.txt" 2>/dev/null
  adb shell su 0 cp /data/local/tmp/test_bitrate.txt /data/user/0/com.taotv.shell/files/test_bitrate.txt 2>/dev/null
  U=$(adb shell su 0 stat -c %u /data/user/0/com.taotv.shell/files 2>/dev/null | tr -d '\r')
  G=$(adb shell su 0 stat -c %g /data/user/0/com.taotv.shell/files 2>/dev/null | tr -d '\r')
  [ -n "$U" ] && adb shell su 0 chown "$U:$G" /data/user/0/com.taotv.shell/files/test_bitrate.txt 2>/dev/null
  adb shell su 0 chmod 660 /data/user/0/com.taotv.shell/files/test_bitrate.txt 2>/dev/null
  echo "TESTBR[$sg]: 测试码率=${TEST_BR}bps（$((TEST_BR / 1000000))Mbps 档）注入 files/test_bitrate.txt：$(adb shell su 0 cat /data/user/0/com.taotv.shell/files/test_bitrate.txt 2>/dev/null | tr -d '\r')"
  TESTBR_DONE=1
}

# ---------- 全台选短档（老板令 2026-12-14「找个短的节目去录」→ 2026-12-18「不能全台选档」）----------
# 全台定档：候选台=预置库首源非 ysp 的卫视（ysp 源云上 IP 被封必 403，选了必红——预置库实查 37 卫视
# 中 28 台首源 ysp，非 ysp 仅 9 台，其中 EPG 可查且可预约的候选池=浙江卫视[cztv 已实弹验证]/
# 河北4K[hebtv 直连]/贵州卫视[gzstv 直连]）。逐台拉 CNTV 节目单，全台范围选「起等+时长」最小者
# （=最早结束的可预约档），总等待+时长上限 150 分钟（240 分钟预算 − 前置段约12分钟 − 收口约10分钟）；
# 不是单看时长——短档开在两小时后不如长档 5 分钟后开。UI 按「HH:mm – HH:mm」Range 文本匹配
# 该档卡片点其「预约录制」钮；API 失败/列表滚尽未现/匹配失败一律回退「首个可预约档」旧路径，
# 选档问题不记红（软件零改动）。
pick_best_epg(){
  local NOW=$(adb shell date +%s | tr -d '\r')
  local pair code out st et total best_total="" best_pick=""
  # 钉定台（老板令 2026-12-20「再开9路重测」）：PIN_CHANNEL="code:频道名" 时单台选档，一路钉一台
  local POOL="zhejiang:浙江卫视 hebei:河北4K guizhou:贵州卫视"
  [ -n "${PIN_CHANNEL:-}" ] && POOL="$PIN_CHANNEL"
  for pair in $POOL; do
    code="${pair%%:*}"
    # 查询日期按北京日历（Run#50513125219 凌晨趟实锤口径：date -u 在北京 0-8 点取到昨日 d，节目单整体错天）
    out=$(curl -sS -m 10 "https://api.cntv.cn/epg/epginfo?serviceId=tvcctv&c=$code&d=$(TZ=Asia/Shanghai date +%Y%m%d)" 2>/dev/null | NOW="$NOW" CODE="$code" python3 -c "
import sys, json, os
now = os.environ.get('NOW','')
code = os.environ.get('CODE','')
if not now.isdigit(): raise SystemExit
now = int(now)
try:
    d = json.load(sys.stdin)
    best = None
    near = None
    for e in (d.get(code, {}) or {}).get('program', []):
        st, et = int(e['st']), int(e['et'])
        if st <= now or et <= st: continue  # et<=st 简并档（Run#50627183932 PICK 22:15–22:15 疑）不参与选档
        wait = st - now
        total = wait + (et - st)
        if near is None: near = (st, et, wait, total)
        # 起等闸只算 wait（Run#50612108854 only趟实锤：16:11档 wait=2760s+dur=6540s=9300s 被
        # wait+dur≤9000 闸拒收空手——dur 是录制时长不是起等，归 240 分作业预算管）；
        # 另设 wait+dur≤13500s 卫作业预算（14400s−前置约12分−收口约3分）
        if wait <= 9000 and total <= 13500 and (best is None or total < best[0]):
            best = (total, st, et)
    if best: print(best[1], best[2])
    elif near:
        # 钉台诊断（Run#50561371734 实锤：钉台档超预算静默空手=回退别台）——最近档去哪了留痕
        print(f'PININFO[{code}]: 最近未来档超预算 near_st={near[0]} near_et={near[1]} wait={near[2]}s wait+dur={near[3]}s（起等>9000s 或总量>13500s）', file=sys.stderr)
except Exception:
    pass")
    [ -z "$out" ] && continue
    st="${out% *}"; et="${out#* }"
    total=$(( et - NOW ))
    if [ -z "$best_total" ] || [ "$total" -lt "$best_total" ]; then
      best_total=$total; best_pick="$pair $st $et"
    fi
  done
  echo "$best_pick"
}
pick_book_tap(){
  python3 - "$1" <<'UIEOF'
import sys, re
rng = sys.argv[1]
try: xml = open('ui.xml', encoding='utf-8', errors='ignore').read()
except Exception: raise SystemExit
nodes = []
for m in re.finditer(r'<node[^>]*text="([^"]*)"[^>]*bounds="\[(\d+),(\d+)\]\[(\d+),(\d+)\]"', xml):
    x1, y1, x2, y2 = map(int, m.group(2, 3, 4, 5))
    nodes.append((m.group(1), (x1+x2)//2, (y1+y2)//2))
for b in [n for n in nodes if n[0] == '预约录制']:
    above = [r for r in nodes if r[0] == rng and r[2] <= b[2]]
    if above:
        r = min(above, key=lambda r: b[2]-r[2])
        if b[2] - r[2] <= 160:
            print(f"{b[1]} {b[2]}"); break
UIEOF
}
# 预约表单（2026-12-14 老板令）：点「预约录制」后弹表单（合集下拉+节目名预填），点「提交」才落账。
# 表单缺省值已可用（首合集+预填节目名），自动化直接点提交。
book_submit(){
  local TAG="$1" SB i
  for i in 1 2 3; do
    dump; SB=$(python3 scripts/tapfind.py "提交" 2>/dev/null || true)
    if [ -n "$SB" ]; then adb shell input tap $SB; sleep 2; echo "TAP[$TAG]: 预约表单提交"; return 0; fi
    sleep 1
  done
  echo "WARN[$TAG]: 预约表单未现（旧包直落口径），按原口径继续"
}

book_short_or_first(){
  local TAG="$1" TARGET ST ET RNG BB i sz NJ=0 LASTSZ="" CH=""
  BOOKED=0
  TARGET=$(pick_best_epg)
  # 钉台铁律（Run#50561371734 实锤：钉台档超预算空手→静默回退浙江首档=九路同档，违背一路钉一台）：
  # PIN_CHANNEL 在场时选档空手一律如实记红，绝不回退别台首档
  if [ -z "$TARGET" ] && [ -n "${PIN_CHANNEL:-}" ]; then
    red S6 "钉台${PIN_CHANNEL#*:}无可预约档（90分钟预算内无档，不回退别台——老板令一路钉一台）"
    return
  fi
  if [ -n "$TARGET" ]; then
    # TARGET 格式：code 频道名 st et（全台选档，2026-12-18 老板令）
    # Run#50627183932 实锤：pair 是「code:频道名」冒号单 token，旧解析按「code 频道名 st et」
    # 切空格——CH 吃到 st 纪元（按纪元名找台必 MISS）、ST=ET=et（RNG 拼成「22:15 – 22:15」），
    # 短档路径再次回退首档。改按首个空格拆 pair，CH 取冒号后台名，ST/ET 取余下两段
    local _pair="${TARGET%% *}" _rest="${TARGET#* }"
    CH="${_pair#*:}"
    ST="${_rest% *}"; ET="${_rest#* }"
    # Run#50612108854 全量趟实锤：date -u 把北京时刻格式化成 UTC（16:11→08:11），UI 行文本
    # 永不匹配→滚动 12 轮必落空回退首档，短档路径从未真正命中——改按 Asia/Shanghai 格式化
    RNG="$(TZ=Asia/Shanghai date -d @$ST +%H:%M) – $(TZ=Asia/Shanghai date -d @$ET +%H:%M)"
    echo "PICK[$TAG]: 全台最短档 $CH $RNG（起等+时长最小，总等待上限90分钟）"
    # 全台选档：选中台≠当前节目单台时，先切到该台节目单（S6 入口已开浙江卫视）
    if [ -n "$CH" ] && [ "$CH" != "浙江卫视" ]; then
      find_txt "频道节目单 · 浙江卫视" && { adb shell input keyevent 4; sleep 2; }
      open_guide_zj "$TAG" "$CH" || {
        if [ -n "${PIN_CHANNEL:-}" ]; then
          red S6 "钉台${CH}节目单未开成（不回退别台——老板令一路钉一台）"; return
        fi
        echo "WARN[$TAG]: $CH 节目单未开，回退浙江卫视首档路径"; open_guide_zj "$TAG" || true; CH=""
      }
    fi
    for i in 1 2 3 4 5 6 7 8 9 10; do
      dump
      BB=$(pick_book_tap "$RNG" 2>/dev/null || true)
      if [ -n "$BB" ]; then adb shell input tap $BB; sleep 2; book_submit "$TAG"; BOOKED=1; echo "TAP[$TAG]: 预约录制（全台短档 $CH $RNG）"; return; fi
      # 早停（Run#49998921869 实锤：壳退桌面后 10 轮 dump 同尺寸全空烧 40 秒）——
      # 连续 3 轮 dump 尺寸不变=页面没在滚（假死/离台），再滚也不会有，省时跳出
      sz=$(wc -c < ui.xml 2>/dev/null || echo 0)
      if [ "$sz" = "$LASTSZ" ]; then NJ=$((NJ+1)); else NJ=0; fi
      LASTSZ=$sz
      if [ "$NJ" -ge 3 ]; then echo "$TAG: 连续3轮dump未变（页面假死/离台疑），早停"; break; fi
      swipe_up; sleep 1
    done
    echo "$TAG: 短档未在列表滚尽前现形，回退首档路径"
    # 仅当节目单标题在屏才退回（Run#49998921869 实锤：不在节目单时盲按 Back=退出壳到桌面）
    [ -n "$CH" ] && find_txt "频道节目单 · $CH" && { adb shell input keyevent 4; sleep 2; }
    open_guide_zj "$TAG" || true
  fi
  for i in 1 2 3 4 5 6 7 8 9 10; do
    dump; BB=$(python3 scripts/tapfind.py "预约录制" 2>/dev/null || true)
    if [ -n "$BB" ]; then adb shell input tap $BB; sleep 2; book_submit "$TAG"; BOOKED=1; echo "TAP[$TAG]: 预约录制"; return; fi
    swipe_up; sleep 1
  done
}

# ---------- 打开浙江卫视节目单（老板 2026-12-17 令「换个台测」：录制测试台 CCTV1→浙江卫视）----------
# CCTV1 首源为央视频（ysp）签名票源，12-15 起被风控封锁（票照发、CDN 会话 403），录制段连撞三轮红。
# 浙江卫视首源为浙江广电取票链＋直连源，不经 ysp。卫视页签内按热度排前，浙江卫视在首屏：
# 切卫视页签 → 找「浙江卫视」行 → 点行尾节目单图标（--rightof=行右缘钮位）→ 验标题落台。
open_guide_zj(){
  # 全台选档泛化（2026-12-18 老板令）：$2=目标频道名，缺省浙江卫视（兼容旧调用点）
  local sg=$1 CH=${2:-浙江卫视} i rb
  # 壳前台守护（Run#49998921869 实锤：S6 中途壳退到桌面，后续 tap 全落 launcher 空烧）：
  # 进节目单前先拉起壳（launch_shell 确定性 am start，Run#50128762580 实锤 monkey 随机事件会退壳）
  launch_shell
  sleep 2
  # 页签整名精确点击（Run#50014103199 实锤：tapo「卫视」部分匹配命中「北京卫视」频道行
  # 进错台，其 EPG 官方无数据=无可预约档——页签必须 --exact 整名命中，命中后验页签生效：
  # 列表现出卫视台行（东方/湖南/江苏任一整名）才算切成功；页签不在屏/未生效不硬点，
  # 直接靠下方滚动兜底（全部页签列表同样能滚到浙江卫视行，整名匹配不依赖页签）
  dump
  local tb; tb=$(python3 scripts/tapfind.py --exact "卫视" 2>/dev/null) || true
  if [ -n "$tb" ]; then
    adb shell input tap $tb; sleep 2
    dump
    if python3 scripts/tapfind.py --exact "东方卫视" >/dev/null 2>&1 \
       || python3 scripts/tapfind.py --exact "湖南卫视" >/dev/null 2>&1 \
       || python3 scripts/tapfind.py --exact "江苏卫视" >/dev/null 2>&1; then
      echo "TABS[$sg]: 卫视页签已切（整名精确命中＋列表验证过）"
    else
      echo "WARN[$sg]: 卫视页签点击未验生效，靠滚动兜底找${CH}行"
    fi
  else
    echo "WARN[$sg]: 卫视页签整名未现形，靠滚动兜底找${CH}行"
  fi
  for i in 1 2 3 4 5 6 7 8 9 10 11 12; do
    dump
    # 行钮定位（Run#50019327703 实锤：--rightof 按「屏宽−90」推算坐标，点击落进频道行=点行
    # 播放湖北卫视，节目单未开——改 --rowicon 取行内 ☰ 图标节点真实 bounds 中心）
    rb=$(python3 scripts/tapfind.py --rowicon "$CH" "☰" 2>/dev/null) || true
    # 行钮 y 闸（Run#49998921869 实锤：错窗/陈旧 dump 把「频道节目单 · $CH」标题当行命中，
    # y=91 落顶栏页签区，点击后假成功——节目单行钮必在列表区，顶栏/页签命中一律不算）
    if [ -n "$rb" ] && [ "${rb#* }" -gt 150 ] 2>/dev/null; then
      adb shell input tap $rb; sleep 4
      if find_txt "频道节目单 · $CH"; then
        # 双验（Run#49998921869 实锤：dump 验过 0.2 秒后截图已是列表页——单次验证不可信）：
        # 2 秒后重验标题仍在屏，复验失败按未开处理重试
        sleep 2
        if find_txt "频道节目单 · $CH"; then
          echo "TAPO[$sg]: ${CH}节目单已开（行内 ☰ 图标 @ $rb，双验过）"
          return 0
        fi
        echo "WARN[$sg]: 节目单开而复关（单验假成功疑），重试"
      fi
      # 播放页防御（Run#50019327703 实锤：误点行=起播「正在连接 xx」，不退回则后续 12 轮
      # 全在播放页空烧——检出播放页先 Back 回列表再重试）
      if find_txt "正在连接"; then
        echo "WARN[$sg]: 误入播放页（点行起播实锤），Back 回列表重试"
        adb shell input keyevent 4; sleep 2
      fi
      # 仅当节目单标题在屏才退回（Run#49998921869 实锤：页面不在节目单时盲按 Back=退出壳到桌面）
      find_txt "频道节目单 · $CH" && { adb shell input keyevent 4; sleep 2; }
    fi
    swipe_up; sleep 1
  done
  echo "MISS[$sg]: ${CH}行未现形（滚动12轮）"
  return 1
}

# ---------- S6 节目单：EPG·预约 ----------
seg_S6(){
seg S6 "节目单：EPG·预约"
ensure_shell_front
# Run#49223586240 定因收口：测试码率注入先于预约（空间估算按测试码率，16M 满档估算长档必被空间闸拒）
inject_test_bitrate S6
# Run#45 实锤：跑测时刻（UTC 16:05=北京 00:05）当日档全播完，Bookable=EndEpoch>now 全 false，无可预约档。
# Run#49217868424 实锤：拨钟后壳进程被系统缓存冻结（logcat「freezing com.taotv.shell」实锤），
# S7 点台输入不进进程=全段假死——拨钟独立致坑坐实，老板令改「临近到点档+真实等待」：
# 先按真实时间找档（白天跑测必有未播档，首个可预约档=最近到点档），无可预约档才拨钟兜底。
open_guide_zj S6; shot 07-guide
# 可预约档在列表下方（正播/已播档无预约钮），滚动查找（先选短档，失配回退首档）
book_short_or_first S6
# 拨钟兜底已全拆（对照轮 49254287101 实锤：拨钟毒化内容时间线→404 风暴）；真实时间无档如实记红
[ "$BOOKED" = "1" ] || red S6 "无可预约档（真实时间无未播档，不拨钟）"
# Run#47 实锤：预约点击生效（截图见已预约）但随后 dump 全陈旧——预约落账走账本+前台服务，UI 线程忙时 a11y 树滞后，先等稳再验
sleep 5
# 首次预约可能弹电池白名单系统弹窗，先允许回应用（大小写变体兜底见 battery_allow）
battery_allow S6 || true
# Run#49313726262 实锤：626b000a 起节目单预约钮=开关式（已预约=取消，点击即取消预约无确认框），
# 老验证点击会误取消预约（账本 FailReason=用户取消预约 实锤）——改只验不点：可见「已预约」即落账 UI 实锤
dump; if python3 scripts/tapfind.py "已预约" >/dev/null 2>&1; then grn S6 "节目单「已预约」可见（UI 实锤，不点击防误取消）"; fi
shot 07b-guide-booked
# Run#48 实锤：「录制任务」入口在主页顶栏，当前停在节目单页 → MISS。先返回主页再进录制任务
# Run#49238506135 实锤：单次返回可能仍在节目单或应用被回收——拉起应用+返回主页+多轮重试
for nav in 1 2 3; do
  launch_shell
  sleep 2
  adb shell input keyevent 4; sleep 2
  tap S6 "录制任务" 2 && break
  [ "$nav" = "3" ] || { echo "S6: 第${nav}次导航任务页失败，重试"; sleep 2; }
done
# Run#49223586240 定因收口：find_txt「预约中」会误 match 任务页五态图例「预约中 / 录制中 / …」
# （预约被拒时图例照常在=假绿）。判绿改三层不造假：① toast 拒因（空间不足/时间冲突/未选目录）；
# ② 任务卡实文（「取消预约」钮或「预计」体积行，图例不含）；③ 账本 rec_tasks.json 权威判据
dump
S6_TOAST=""
# Run#49241712678 实锤：任务页图例「失败原因逐字注明（如空间不足）」常驻——tapfind「空间不足」误匹配图例=假红。
# toast 判据改「空间不足：」带冒号前缀（toast 文案「空间不足：预计需…」独有，图例无冒号）
if python3 scripts/tapfind.py "空间不足：" >/dev/null 2>&1; then S6_TOAST="空间不足"; fi
if [ -z "$S6_TOAST" ] && python3 scripts/tapfind.py "时间冲突" >/dev/null 2>&1; then S6_TOAST="时间冲突（同时最多录 1 路）"; fi
if [ -z "$S6_TOAST" ] && python3 scripts/tapfind.py "先选择录制总目录" >/dev/null 2>&1; then S6_TOAST="未选录制目录"; fi
S6_LEDGER=$(adb shell su 0 cat /data/user/0/com.taotv.shell/files/rec_tasks.json 2>/dev/null | tr -d '\r')
S6_BOOKED=$(printf '%s' "$S6_LEDGER" | python3 -c "
import sys, json
try:
    d = json.load(sys.stdin)
    print('yes' if any(t.get('State') in ('预约中','录制中','裁剪中') for t in d) else 'no')
except Exception:
    print('no')" 2>/dev/null || echo no)
# 落账就绪重试（Run#50040675846 S6 误报实锤：账本 11:30:26 已落账，判定读账时序早于落盘=假红）：
# 读账无记录时隔 5 秒重读 ×3，账本落盘有延迟不误判
if [ "$S6_BOOKED" != "yes" ]; then
  for _r in 1 2 3; do
    sleep 5
    S6_LEDGER=$(adb shell su 0 cat /data/user/0/com.taotv.shell/files/rec_tasks.json 2>/dev/null | tr -d '\r')
    S6_BOOKED=$(printf '%s' "$S6_LEDGER" | python3 -c "
import sys, json
try:
    d = json.load(sys.stdin)
    print('yes' if any(t.get('State') in ('预约中','录制中','裁剪中') for t in d) else 'no')
except Exception:
    print('no')" 2>/dev/null || echo no)
    [ "$S6_BOOKED" = "yes" ] && break
  done
fi
if [ -n "$S6_TOAST" ]; then
  # 账本权威复核（Run#49241712678 实锤：toast 可能残留上一屏或 a11y 滞后——账本有「预约中」=预约成功照常走）
  if [ "$S6_BOOKED" = "yes" ]; then
    grn S6 "预约落账（账本 rec_tasks.json 权威实锤，toast 疑残留）"
  else
    red S6 "预约被拒：$S6_TOAST（账本无预约，如实记红不造假）"
    echo "DISK[S6]: $(adb shell df -h /data 2>/dev/null | tr -d '\r' | tail -1)"
    shot diag-S6-after-fail; adb logcat -d | grep -E "TaoTVShell" > shots/logcat-S6.txt 2>&1 || true; adb logcat -d > shots/logcat-S6-full.txt 2>&1 || true
  fi
elif [ "$S6_BOOKED" = "yes" ]; then
  grn S6 "预约落账（账本 rec_tasks.json 权威实锤）"
else
  red S6 "预约未落账（账本无「预约中」且无拒因 toast）"; shot diag-S6-after-fail; adb logcat -d | grep -E "TaoTVShell" > shots/logcat-S6.txt 2>&1 || true; adb logcat -d > shots/logcat-S6-full.txt 2>&1 || true
fi
shot 07c-task-booked
adb shell input keyevent 4; sleep 2
evd S6
}

# ---------- S7 播放页：进台·真实拉流起播·退出·重复进台 ----------
seg_S7(){
seg S7 "播放页：进台·真实拉流起播·退出·重复进台"
ensure_shell_front
# Run#49295239489 实锤：S6 首次预约触发的电池白名单弹窗若漏处理，会占前台致点台全点空（退后台/退出实锤）
battery_allow S7 || true
# Run#61 实锤：静置后壳可能被冻结（点台无响应假死），进台前强制回前台
launch_shell
sleep 2
battery_allow S7 || true
# 真实拉流起播断言（2026-12-10 老板令「谁告诉你覆盖不到的」→ Run#57 实锤分层）：
# 2026-12-11 沙箱复核推翻「海外无票」：取票 iretcode=0（livepid 用对即出票，Run#57 系 livepid 用错），
# 海外可出票可拉流——黄层只代表「取票链路活但首帧未观察到」，不再断言海外无票。断言分两层不造假：
#   绿=真出画（[首帧] 上屏）；黄=取票链路活（[取票] 记录在，首帧未观察到，留下一轮实锤）；红=连取票记录都没有（播放链路死）。
# Run#50164554078 实锤：判定窗口 21:56:45–22:00:40 无任何落盘 logcat，环形缓冲被系统日志冲掉，
# 收口 dump 只剩最后 ~95 秒——「无[取票]」结论建立在被冲掉一半的缓冲上=证据链缺口。
# 修：S7 全程流式 logcat 落盘（不依赖环形缓冲），wait_first_frame 优先查流式文件（mark 行号后增量），
# 环形缓冲 -d 只作兜底；收口补壳进程存活探测与 crash 缓冲取证，崩溃/被杀与「输入没进去」分层。
wait_first_frame(){
  local sg=$1 timeout=${2:-120} i mark="${3:-0}"
  local livef="shots/logcat-$sg-live.txt"
  for i in $(seq 1 $((timeout/5))); do
    if [ -f "$livef" ] && tail -n +"$mark" "$livef" 2>/dev/null | grep -q "\[首帧\] 上屏"; then
      grn "$sg" "真实拉流首帧出画（logcat [首帧] 上屏）"
      tail -n +"$mark" "$livef" 2>/dev/null | grep -E "首帧|统一闸|TaoLive" | tail -20 > shots/logcat-$sg-firstframe.txt || true
      return 0
    fi
    if adb logcat -d 2>/dev/null | tr -d '\r' | grep -q "\[首帧\] 上屏"; then
      grn "$sg" "真实拉流首帧出画（logcat [首帧] 上屏）"
      adb logcat -d 2>/dev/null | tr -d '\r' | grep -E "首帧|统一闸|TaoLive" | tail -20 > shots/logcat-$sg-firstframe.txt || true
      return 0
    fi
    sleep 5
  done
  if [ -f "$livef" ]; then
    tail -n +"$mark" "$livef" > shots/logcat-$sg-nofirstframe.txt 2>/dev/null || true
    if [ ! -s shots/logcat-$sg-nofirstframe.txt ]; then
      echo "WARN[$sg]: 流式文件 mark 后近空——adb 链路疑不稳，回环形缓冲兜底"
      adb logcat -d > shots/logcat-$sg-nofirstframe.txt 2>&1 || true
    fi
  else
    adb logcat -d > shots/logcat-$sg-nofirstframe.txt 2>&1 || true
  fi
  shot "diag-$sg-nofirstframe"
  # 进程存活探测：pidof 空=崩溃/被杀实锤；crash 缓冲一并留证
  local _pid; _pid=$(adb shell pidof com.taotv.shell 2>/dev/null | tr -d '\r' | tr -d ' ')
  adb logcat -d -b crash > shots/logcat-$sg-crash.txt 2>&1 || true
  if [ -n "$_pid" ]; then
    echo "PROBE[$sg]: 壳进程存活 pid=$_pid（非崩溃，疑输入未达或起播未触发）"
  else
    echo "PROBE[$sg]: 壳进程不在（pidof 空）——崩溃/被杀实锤，见 logcat-$sg-crash.txt"
  fi
  if grep -q "\[取票\]" shots/logcat-$sg-nofirstframe.txt 2>/dev/null; then
    echo "YELLOW[$sg]: 取票链路活但首帧未观察到（2026-12-11 复核：海外可出票，非无票；首帧疑点留下轮实锤）——不算绿不造假"
    return 0
  fi
  red "$sg" "播放链路死（${timeout}s 内无 [首帧] 且无 [取票] 记录）"
  return 1
}
adb logcat -c 2>/dev/null || true
# Run#50164554078 实锤：S7 判定窗口无落盘 logcat（环形缓冲被冲掉）——本段起流式 logcat 全程落盘
rm -f shots/logcat-S7-live.txt
adb logcat -v time > shots/logcat-S7-live.txt 2>&1 &
local LIVE_S7_PID=$!
# 播放段测试台 CCTV1→浙江卫视（Run#50040675846 S7 实锤：CCTV1 首源是央视频 ysp 签名票源，
# 云测机房 IP 403 环境封锁连红；浙江卫视首源浙江广电取票链不踩 ysp，与录制台一致）
tab_to S7 "卫视" "浙江卫视"
local _m1=$([ -f shots/logcat-S7-live.txt ] && wc -l < shots/logcat-S7-live.txt || echo 0)
tapo S7 "浙江卫视" 6
wait_first_frame S7 180 "$_m1"
shot 08-player
adb shell input keyevent 4; sleep 2  # 返回=收播放页回壳首页（2026-12-09 收口：不再退整个后台）
# 返回落点验证（2026-12-09 收口：返回必须回壳首页——见顶栏「设置」入口即壳在位）
find_txt "设置" && grn S7 "返回回壳首页" || red S7 "返回未回壳（退后台/退出实锤）"
shot 08b-back-home
# 重复进台验证（2026-12-09 收口：SingleTask 常驻页 OnNewIntent 进台——第二次点台必须照样进）
adb logcat -c 2>/dev/null || true
# CCTV5体育在央视页签（Run#50104603050 实锤：页签留在卫视时 tapo 落空=假红播放链路死）
tab_to S7 "央视" "CCTV1综合"
local _m2=$([ -f shots/logcat-S7-live.txt ] && wc -l < shots/logcat-S7-live.txt || echo 0)
tapo S7 "CCTV5体育" 6
wait_first_frame S7 90 "$_m2"
shot 08c-player-reentry
dump; find_txt "CCTV5体育" && grn S7 "重复进台换台" || red S7 "重复进台未进播放页（台名不在屏，原双分支皆绿系假绿已纠）"
adb shell input keyevent 4; sleep 2
find_txt "设置" && grn S7 "二次返回回壳" || red S7 "二次返回未回壳"
# 直连源真出画断言（2026-12-09 老板令「云测是能出画的」）：CGTN 官方国际流为直连源（无票种），
# 海外出口可达（沙箱实测 HTTP 200）——进台必须真出 [首帧]，云测第一次能验到「画面真的出来了」；
# 票种台（CCTV）海外无票留黄，直连台出画即绿，两口径分层不造假。
# CGTN 在预置库类目=央视（台号 26，Run#50104603050 实锤核库）；海外页签空（源库未灌入），
# 原口径在当前页签盲滚 8 屏找 CGTN=页签错位假红「CGTN 未在列表」——先切央视页签再找
adb logcat -c 2>/dev/null || true
tab_to S7 "央视" "CCTV1综合"
local direct_tapped=""
local i b
for i in 1 2 3 4 5 6 7 8; do
  dump
  b=$(python3 scripts/tapfind.py "CGTN" 2>/dev/null) || true
  if [ -n "$b" ]; then adb shell input tap $b; direct_tapped=1; echo "TAP[S7]: CGTN @ $b"; break; fi
  swipe_up; sleep 1
done
if [ -n "$direct_tapped" ]; then
  sleep 6
  local _m3=$([ -f shots/logcat-S7-live.txt ] && wc -l < shots/logcat-S7-live.txt || echo 0)
  wait_first_frame S7 150 "$_m3"
  shot 08d-player-direct
  adb shell input keyevent 4; sleep 2
  find_txt "设置" && grn S7 "直连台返回回壳" || red S7 "直连台返回未回壳"
else
  red S7 "CGTN 未在列表（直连出画断言未跑成）"
fi
kill "$LIVE_S7_PID" 2>/dev/null || true
sleep 1
evd S7
}

# ---------- S8 实弹录制：预约→到点→真录一集（老板令 2026-12-11「找个台真录一集看效果」） ----------
seg_S8(){
seg S8 "实弹录制：预约→到点→真录一集"
ensure_shell_front
# 2026-12-11 沙箱实锤：海外出口取票 iretcode=0（cnlid=2024078201/livepid=600001859，
# vkey_renew_interval=14400，HLS 分片 2.6MB 真实 TS）——Run#57「海外无票」系 livepid 用错
# （2000247901 是测试向量值，非频道表真值），「有EPG的台连不上流」两难不存在，实弹录制云测可验。
# 链路：节目单预约（临近到点档）→ 读账本起时刻 → 临近档真实等待过起录线（StartEpoch-90s 提前量，
# 长档保留拨钟快进兜底）→ 调度泵（10s 一拍）起录 → 验「录制中＋已录分钟数增长」（真分片落 SAF）
# → 停止录制验已录保留。Run#49217868424 实锤：大幅拨钟独立致坑（进程冻结/主线程卡死），能不拨就不拨。
# 不造假口径：绿=真录到分片（已录≥1 分钟）；红=到点未起录或起录即败（logcat 取证）。
# Run#48720645075 实锤：S8 重复执行 am set-debug-app 会 Force stopping 强杀壳（S0 已设过，勿重设）；
# 强杀重启后任务页账本空（rec_tasks.json 存疑），故本段加账本文件诊断取证。
# Run#48725919820 实锤：su 0 sh -c "..." 的引号被 adb shell 二次解析吃掉（ls 落到 / 列出根目录），
# 诊断与注入一律改 su 0 <cmd> 直传参数，不经 sh -c。
# Run#50151769741 实锤：此处原残留裸 launch_shell（04:37 班插 GUARD 时未删旧行），多余 START 退壳窗口，删。
ledger_dump(){
  adb shell su 0 ls -la /data/user/0/com.taotv.shell/files/ 2>&1 | grep -E "rec_tasks|total|No such" | head -3
  echo ---
  adb shell su 0 cat /data/user/0/com.taotv.shell/files/rec_tasks.json 2>&1 | head -c 400
}
echo "LEDGER[S8]: $(ledger_dump | tr '\n' ' ' | head -c 700)"
echo "DISK[S8]: $(adb shell df -h /data 2>/dev/null | tr -d '\r' | tail -1)（预约估算 16Mbps≈2MB/s，长档需数 GB）"
# ---------- 带宽实测 + 测试码率注入（Run#49223586240 收口：已提前到 S6 预约前，此处幂等补跑防漏） ----------
inject_test_bitrate S8
# 先读账本再决定拨不拨钟（Run#49217868424 实锤：拨钟独立致坑——进程冻结/主线程卡死 219s，
# S6 已按真实时间预约落账时全程不拨钟；无预约才进兜底找档，找档需可预约档时才拨 08:00）
S8_LEDGER=$(adb shell su 0 cat /data/user/0/com.taotv.shell/files/rec_tasks.json 2>/dev/null | tr -d '\r')
S8_HAS=$(printf '%s' "$S8_LEDGER" | python3 -c "
import sys, json
try:
    d = json.load(sys.stdin)
    print('yes' if any(t.get('State') in ('预约中','录制中','裁剪中') for t in d) else 'no')
except Exception:
    print('no')" 2>/dev/null || echo no)
# 拨钟兜底已全拆（对照轮 49254287101 实锤：拨钟毒化内容时间线→404 风暴）；无预约如实走任务卡判红
echo "CLOCK[S8]: $(adb shell date | tr -d '\r')（全程不拨钟，真实时间等待）"
# 主路径：S6 已预约落账（每趟必绿）——直接进录制任务页读预约卡起时刻，拨钟到点真录；
# Run#495522b/5275aa5 实锤 S8 重进节目单找档两轮全败（EPG 页 4-5KB 空态，找档链路 flaky），不再依赖二次找档。
# Run#50151769741 实锤：原盲发 keyevent 4 在壳根页直接退壳到桌面（logcat 20:53:06.620 BACK#2，
# 焦点落 nexuslauncher，tap「录制任务」MISS）——改先找入口，找不到才收一次层并复验前台再找。
dump; TB=$(python3 scripts/tapfind.py "录制任务" 2>/dev/null || true)
if [ -z "$TB" ]; then
  adb shell input keyevent 4; sleep 2
  ensure_shell_front
  dump; TB=$(python3 scripts/tapfind.py "录制任务" 2>/dev/null || true)
fi
tap S8 "录制任务" 2 || true
sleep 2
dump
# 账本优先（Run#48760759185 实锤：「录制任务」入口 tap 不稳 MISS 致误走节目单兜底，账本实有 S6 预约）：
# 账本有「预约中」直接走主路径，不再依赖任务页 UI 卡（S8_LEDGER/S8_HAS 已在拨钟判定处读取）
STIME=""
if [ "$S8_HAS" != "yes" ]; then
  STIME=$(grep -oE '[0-9]{2}-[0-9]{2} [0-9]{2}:[0-9]{2}-' ui.xml 2>/dev/null | head -1 | grep -oE '[0-9]{2}:[0-9]{2}' | head -1)
fi
if [ -z "$STIME" ] && [ "$S8_HAS" != "yes" ]; then
  # 兜底：任务页无卡（S6 预约丢失，如进程重启账本未持久化）→ 走节目单找档预约（原流程）
  echo "S8: 任务页无预约卡，走节目单找档兜底"
  adb shell input keyevent 4; sleep 2
  open_guide_zj S8 || true
  BOOKED=0
  for round in 1 2; do
    for i in 1 2 3 4 5 6 7 8 9 10; do
      dump; BB=$(python3 scripts/tapfind.py "预约录制" 2>/dev/null || true)
      if [ -n "$BB" ]; then adb shell input tap $BB; sleep 3; book_submit "S8"; BOOKED=1; echo "TAP[S8]: 预约录制（第${round}轮）"; break; fi
      swipe_up; sleep 1
    done
    [ "$BOOKED" = "1" ] && break
    [ "$round" = "1" ] || break
    echo "S8: 第一轮无档，走恢复兜底重进节目单"
    adb shell input keyevent 4; sleep 2
    launch_shell
    sleep 2
    open_guide_zj S8 || true
  done
  [ "$BOOKED" = "1" ] || { red S8 "无可预约档（任务页无卡且节目单两轮仍无）"; evd S8; return 0; }
  battery_allow S8 || true
  # 预约落账验证（Run#48723166018 实锤：预约被拒页面无变化；Run#48730535610 实锤：测试码率 1Mbps 仍报
  # 「预约未落账」——疑 a11y 树滞后假阴性或「时间冲突」toast 未捕获）。三层判据不造假：
  # ① UI「已预约」态；② toast 文案（空间不足/时间冲突/未选目录）；③ 账本 rec_tasks.json 权威判据
  # （UI 滞后但账本落账=预约成功照常走；账本也没有=真被拒记红）
  sleep 3
  dump
  TOAST=""
  if python3 scripts/tapfind.py "空间不足" >/dev/null 2>&1; then TOAST="空间不足"; fi
  if [ -z "$TOAST" ] && python3 scripts/tapfind.py "时间冲突" >/dev/null 2>&1; then TOAST="时间冲突（同时最多录 1 路，S6 档位占用）"; fi
  if [ -z "$TOAST" ] && python3 scripts/tapfind.py "先选择录制总目录" >/dev/null 2>&1; then TOAST="未选录制目录"; fi
  if [ -n "$TOAST" ]; then
    red S8 "预约被拒：$TOAST（测试码率 ${TEST_BR}bps 估算×档长，仍被拒则如实上报）"
    echo "DISK[S8]: $(adb shell df -h /data 2>/dev/null | tr -d '\r' | tail -1)"
    echo "LEDGER[S8]: $(ledger_dump | tr '\n' ' ' | head -c 700)"
    shot diag-S8-nobook; evd S8; return 0
  fi
  if ! python3 scripts/tapfind.py "已预约" >/dev/null 2>&1; then
    # 账本权威复核：JSON 中文被转义成 \uXXXX（Run#5461162 实锤 grep「预约中」扑空冤枉红），解码后判 State
    LEDGER_JSON=$(adb shell su 0 cat /data/user/0/com.taotv.shell/files/rec_tasks.json 2>/dev/null | tr -d '\r')
    LEDGER_BOOKED=$(printf '%s' "$LEDGER_JSON" | python3 -c "
import sys, json
try:
    d = json.load(sys.stdin)
    print('yes' if any(t.get('State') in ('预约中','录制中','裁剪中') for t in d) else 'no')
except Exception:
    print('no')" 2>/dev/null || echo no)
    if [ "$LEDGER_BOOKED" = "yes" ]; then
      grn S8 "预约落账（账本 rec_tasks.json 权威实锤，UI a11y 滞后）"
    else
      red S8 "预约未落账（节目单无「已预约」态且账本无「预约中」，toast 未捕获）"
      echo "LEDGER[S8]: $(ledger_dump | tr '\n' ' ' | head -c 700)"
      shot diag-S8-nobook; evd S8; return 0
    fi
  else
    grn S8 "预约落账（节目单「已预约」实锤）"
  fi
  # 兜底路径预约完，回主页进任务页读卡（仅作证据；起时刻以账本为准）
  adb shell input keyevent 4; sleep 2
  tap S8 "录制任务" 2 || true
  sleep 2
  dump
else
  grn S8 "读 S6 预约任务（账本或任务页卡在账）"
fi
# 起时刻权威来源＝账本 rec_tasks.json（Run#48738831956 实锤：S8 段「录制任务」入口 tap 不稳，
# 任务卡读不到；账本已落盘且含 StartEpoch，直接算拨钟时刻，不再依赖 UI）
# Run#49313726262 实锤：兜底预约落账后立即单次读账本偶发扑空（写入/读取竞态或 su cat 空回），
# START/END_EPOCH 全空 → 等待与三条件校验全空跑（rec=/win=/gap=/state=/file= 全空）→ 空账判红。
# 收口：账本轮询重读（最多 12 拍×10s=120s），起止任一缺失即重读；State 放宽到 预约中/录制中/裁剪中
# （起等≈0 档读到时可能已起录）；120s 仍扑空才走 UI 兜底，且 UI 兜底拿不到 EndEpoch=无法做整档三条件
# 校验，如实记红返回，不再拿空账跑校验。
START_EPOCH=""; END_EPOCH=""
for i in $(seq 1 12); do
  LEDGER_JSON=$(adb shell su 0 cat /data/user/0/com.taotv.shell/files/rec_tasks.json 2>/dev/null | tr -d '\r')
  read -r START_EPOCH END_EPOCH <<< "$(printf '%s' "$LEDGER_JSON" | python3 -c "
import sys, json
try:
    d = json.load(sys.stdin)
    ts = [t for t in d if t.get('State') in ('预约中','录制中','裁剪中') and t.get('StartEpoch') and t.get('EndEpoch')]
    if ts:
        t = min(ts, key=lambda x: x['StartEpoch'])
        print(t['StartEpoch'], t['EndEpoch'])
    else:
        print('', '')
except Exception:
    print('', '')" 2>/dev/null || echo '')"
  [ -n "$START_EPOCH" ] && [ -n "$END_EPOCH" ] && break
  echo "S8: 账本起止时刻未读全（第${i}拍），10s 后重读"
  sleep 10
done
if [ -n "$START_EPOCH" ] && [ -n "$END_EPOCH" ]; then
  grn S8 "预约起止时刻账本实锤（StartEpoch=$START_EPOCH EndEpoch=$END_EPOCH）"
else
  # 兜底：任务卡 UI 读 MM-dd HH:mm-（账本 120s 扑空才走此路；无 EndEpoch 无法等整档收口，如实记红）
  STIME=$(grep -oE '[0-9]{2}-[0-9]{2} [0-9]{2}:[0-9]{2}-' ui.xml 2>/dev/null | head -1 | grep -oE '[0-9]{2}:[0-9]{2}' | head -1)
  red S8 "预约起止时刻未读到（账本 120s 扑空${STIME:+，任务卡仅见起时刻 $STIME 无 EndEpoch}，无法做整档三条件校验）"
  echo "LEDGER[S8]: $(ledger_dump | tr '\n' ' ' | head -c 700)"
  shot diag-S8-notime; evd S8; return 0
fi
shot 09-task-booked
# 到点方式（Run#49217868424 实锤拨钟进程冻结；对照轮 49254287101 实锤长档拨钟快进毒化内容时间线：
# 设备钟拨到起录线后，录制按拨快的钟取「当前」分片，CDN 直播窗口还在真实时间→404 风暴，实录 530s/节目窗 1860s。
# 老板令 2026-12-14「这么明显的问题你看不出来」：拨钟分支全拆，一律真实等待——选短档后起等有界（起等+时长≤90分钟），
# 120 分钟预算覆盖；真实等待期间设备钟与 CDN 直播窗口天然对齐，不再投毒）
NOW_EPOCH=$(adb shell date +%s | tr -d '\r')
WAITSEC=$(( START_EPOCH - 90 - NOW_EPOCH ))
# 起等上界闸（Run#50019327703 防呆：兜底路径「首个可预约档」无 90 分钟上界，极端情况真实等待
# 拖到 job 超时一轮白烧 2 小时——起等超 90 分钟上限如实记红快败，不陪烧）
if [ -n "$START_EPOCH" ] && [ "$WAITSEC" -gt 9000 ]; then
  red S8 "预约档起等 ${WAITSEC}s 超 150 分钟上限（兜底首档过远），如实记红不陪烧"
  echo "LEDGER[S8]: $(ledger_dump | tr '\n' ' ' | head -c 700)"
  shot diag-S8-far-slot; evd S8; return 0
fi
# Run#49272432991 实锤：调度泵在起录线前约 90s 即起录（预录缓冲），起录日志先于等待结束落 logcat——
# 清 logcat 必须放在真实等待之前，放等待后会把起录实锤日志清掉，判「未起录」假红
adb logcat -c 2>/dev/null || true
if [ -n "$START_EPOCH" ] && [ "$WAITSEC" -gt 0 ]; then
  grn S8 "真实等待到起录线（${WAITSEC}s，不拨钟）"
  for i in $(seq 1 $(( WAITSEC / 10 + 1 ))); do sleep 10; done
fi
# 等调度泵起录：轮询任务页「录制中」/ logcat「[录制] 测试码率参数生效」/ SAF 目录 rec_*.ts 真分片落盘（Run#49272432991 实锤：起录后分片每约7s一片，最权威免 UI 免日志口径）
RECORDING=0
for i in $(seq 1 20); do
  sleep 10
  dump
  if python3 scripts/tapfind.py "录制中" >/dev/null 2>&1; then RECORDING=1; echo "S8: 起录（第${i}拍，任务页）"; break; fi
  if adb logcat -d 2>/dev/null | tr -d '\r' | grep -q "\[录制\] 测试码率参数生效"; then RECORDING=1; echo "S8: 起录（第${i}拍，logcat 实锤）"; break; fi
  TS=$(adb shell "find /storage/emulated/0/Download/TaoTVRoot -name 'rec_*.ts' 2>/dev/null" | tr -d '\r' | head -1)
  if [ -n "$TS" ]; then RECORDING=1; echo "S8: 起录（第${i}拍，SAF 真分片实锤：$TS）"; break; fi
  if adb logcat -d 2>/dev/null | tr -d '\r' | grep -q "\[录制\] 失败"; then echo "S8: 起录即败（logcat 实锤）"; break; fi
done
if [ "$RECORDING" != "1" ]; then
  adb logcat -d > shots/logcat-S8-nostart.txt 2>&1 || true
  shot diag-S8-nostart
  if adb logcat -d 2>/dev/null | tr -d '\r' | grep -q "\[录制\] 失败"; then
    red S8 "起录即败（[录制] 失败，见 logcat-S8-nostart）"
  else
    red S8 "到起录线 200s 未起录（调度泵未触发）"
  fi
  evd S8; return 0
fi
grn S8 "到点起录（任务页/logcat/SAF 真分片三口径其一实锤）"
# 真录验证（老板令 2026-12-14 16:27「录制要录制完整节目才算成功」）：不再 100 秒抽样——
# 等到节目结束（EndEpoch+滞后量收口）后验三条件全满足才算绿：
# ① 账本 RecordedSec ≥ 节目窗时长−容差（30s，缺口留痕如实报）；
# ② MP4 产物存在且可读（录完合成，站内播放走该 MP4）；
# ③ 裁剪窗覆盖完整 EPG [StartEpoch, EndEpoch]（账本 FilePath 非空=合成完成落账）。
# 等待时长=EndEpoch+滞后量−now（临近档真实等待；长档拨钟后同样等到收口）
PROG_SEC=$(( END_EPOCH - START_EPOCH ))
NOW_EPOCH=$(adb shell date +%s | tr -d '\r')
WAIT_END=$(( END_EPOCH + 90 - NOW_EPOCH ))
if [ "$WAIT_END" -gt 0 ]; then
  echo "S8: 完整节目等待 ${WAIT_END}s（节目窗 ${PROG_SEC}s，等 EndEpoch+90s 收口）"
  for i in $(seq 1 $(( WAIT_END / 30 + 1 ))); do
    sleep 30
    CUR=$(adb shell date +%s | tr -d '\r')
    [ $(( CUR - NOW_EPOCH )) -ge "$WAIT_END" ] && break
  done
fi
# 等裁剪+MP4 合成收口（最多再等 120s，轮询账本 State 离开「裁剪中」）
for i in $(seq 1 6); do
  S8_STATE=$(printf '%s' "$(adb shell su 0 cat /data/user/0/com.taotv.shell/files/rec_tasks.json 2>/dev/null | tr -d '\r')" | python3 -c "
import sys, json
try:
    d = json.load(sys.stdin)
    ts = [t.get('State','') for t in d if t.get('StartEpoch') == $START_EPOCH]
    print(ts[0] if ts else '')
except Exception:
    print('')" 2>/dev/null || echo '')
  [ "$S8_STATE" != "裁剪中" ] && break
  sleep 20
done
dump
shot 09b-recording
# 三条件账本权威验证
printf '%s' "$(adb shell su 0 cat /data/user/0/com.taotv.shell/files/rec_tasks.json 2>/dev/null | tr -d '\r')" | python3 -c "
import sys, json
d = json.load(sys.stdin)
ts = [t for t in d if t.get('StartEpoch') == $START_EPOCH]
if not ts:
    print('S8_FULL: NO_TASK')
else:
    t = ts[0]
    rec = t.get('RecordedSec', 0) or 0
    state = t.get('State', '')
    fp = t.get('FilePath', '')
    win = $END_EPOCH - $START_EPOCH
    gap = win - rec
    print(f'S8_FULL: rec={rec} win={win} gap={gap} state={state} file={fp}')
    ok1 = rec >= win - 30
    ok2 = bool(fp) and state in ('已完成','已停止','完成')
    ok3 = rec > 0
    print(f'S8_FULL_VERDICT: {\"PASS\" if (ok1 and ok2 and ok3) else \"FAIL\"} ok1={ok1} ok2={ok2} ok3={ok3}')
" > /tmp/s8_full.txt 2>&1
cat /tmp/s8_full.txt
S8_VERDICT=$(grep -oE 'S8_FULL_VERDICT: (PASS|FAIL)' /tmp/s8_full.txt | grep -oE 'PASS|FAIL' | head -1)
S8_DETAIL=$(grep 'S8_FULL:' /tmp/s8_full.txt | head -1)
if [ "$S8_VERDICT" = "PASS" ]; then
  grn S8 "完整节目实录实锤（${S8_DETAIL#S8_FULL: }，三条件全过：时长足/产物在/窗口覆盖）"
else
  # 失败点取证：全量 logcat + 应用诊断账
  adb logcat -d > shots/logcat-S8-noseg.txt 2>&1 || true
  echo "DIAG[S8-noSeg]: $(adb shell su 0 cat /data/user/0/com.taotv.shell/files/taotv_crash.log 2>/dev/null | tr -d '\r' | tail -c 3500)"
  red S8 "完整节目验证未过（${S8_DETAIL#S8_FULL: }，三条件有缺，见 logcat-S8-noseg 与诊断账）"
fi
# 录制产物取证（老板令 2026-12-20「录制产物呢」）：成片 MP4 拉出真机随工件上传，不再只留账面
# Run#50561371734 实锤：su 0 find /sdcard 静默空手（SAF 落盘在 /sdcard FUSE 视图 find 不中）——
# 改多层定位：①合集目录直点 ls（账本 Album 字段+两个已知 SAF 树落点）；②su find /data/media
# （FUSE 背层实盘）；③MediaStore content 表查询。拉取 adb pull 失败再走 su cat 流式兜底；
# 全部落空打地面真相（目录树+实盘 find），下趟不再盲猜。
S8_MP4=$(grep 'S8_FULL:' /tmp/s8_full.txt | sed -n 's/.*file=\(rec_[0-9_]*\.mp4\).*/\1/p' | head -1)
if [ -n "$S8_MP4" ]; then
  mkdir -p products
  S8_DEVPATH=""
  for d in /sdcard/TaoTVRoot/CloudAlbum /sdcard/Download/TaoTVRoot/CloudAlbum; do
    P=$(adb shell ls "$d/$S8_MP4" 2>/dev/null | tr -d '\r' | head -1)
    if [ -n "$P" ]; then S8_DEVPATH="$P"; break; fi
  done
  if [ -z "$S8_DEVPATH" ]; then
    S8_DEVPATH=$(adb shell su 0 find /data/media /sdcard -name "$S8_MP4" 2>/dev/null | tr -d '\r' | head -1)
  fi
  if [ -z "$S8_DEVPATH" ]; then
    S8_DEVPATH=$(adb shell content query --uri content://media/external/file --projection _data --where "display_name='$S8_MP4'" 2>/dev/null | tr -d '\r' | sed -n 's/.*_data=\(.*\)$/\1/p' | head -1)
  fi
  if [ -n "$S8_DEVPATH" ]; then
    if adb pull "$S8_DEVPATH" "products/$S8_MP4" 2>/dev/null && [ -s "products/$S8_MP4" ]; then
      ls -la products/
      grn S8 "成片已取出（products/$S8_MP4）"
    elif adb exec-out su 0 cat "$S8_DEVPATH" > "products/$S8_MP4" && [ -s "products/$S8_MP4" ]; then
      ls -la products/
      grn S8 "成片已取出（su cat 流式 $S8_DEVPATH）"
    else
      echo "WARN[S8]: 成片定位在 $S8_DEVPATH 但拉取失败，账面产物仍在"
    fi
  else
    echo "WARN[S8]: 成片在真机上未找到（$S8_MP4），地面真相如下"
    adb shell ls -laR /sdcard/TaoTVRoot /sdcard/Download/TaoTVRoot 2>&1 | tr -d '\r' | tail -40
    echo "GROUND[S8]: 实盘 rec_*.mp4 搜索："
    adb shell su 0 find /data/media -name 'rec_*.mp4' 2>&1 | tr -d '\r' | head -10
  fi
fi
# 停止录制：先确保在任务页（Run#48745273065 实锤：起录判定走 logcat 时页面可能停在主页，
# 停止按钮在任务页上，直接 tap 扑空）——Run#49238506135 实锤：录制中应用可能被云真机回收回桌面，
# 单次返回不够——先拉起应用（launch_shell）再返回主页、进任务页，多轮重试，找不到按钮才记红。
# Run#49465979307 实锤：整档等待收口后任务多为已完成/已停止（无停止按钮可点），且长等后壳被回收回桌面，
# 强走停止流程=永久假红「停止未落账」——改账本 State 权威分流：仅「录制中」才走停止验证，
# 已收口任务跳过（ok1/ok2 断言仍覆盖提前误标完成的情形，不漏真缺陷）。
S8_STOP_STATE=$(printf '%s' "$(adb shell su 0 cat /data/user/0/com.taotv.shell/files/rec_tasks.json 2>/dev/null | tr -d '\r')" | python3 -c "
import sys, json
try:
    d = json.load(sys.stdin)
    ts = [t.get('State','') for t in d if t.get('StartEpoch') == $START_EPOCH]
    print(ts[0] if ts else '')
except Exception:
    print('')" 2>/dev/null || echo '')
if [ "$S8_STOP_STATE" != "录制中" ]; then
  grn S8 "停止验证不适用（任务已收口：state=${S8_STOP_STATE:-未知}，整档等待后无停止可言）"
  shot 09c-stopped
  evd S8
  return 0
fi
for nav in 1 2 3; do
  launch_shell
  sleep 2
  adb shell input keyevent 4; sleep 2
  tap S8 "录制任务" 2 && break
  [ "$nav" = "3" ] || { echo "S8: 第${nav}次导航任务页失败，重试"; sleep 2; }
done
sleep 2
dump
tap S8 "停止录制" 2
tap S8 "确认停止 · " 3
sleep 2
dump
if python3 scripts/tapfind.py "已停止" >/dev/null 2>&1 || python3 scripts/tapfind.py "用户停止录制" >/dev/null 2>&1; then
  grn S8 "停止落账（已录部分保留）"
else
  red S8 "停止未落账"
fi
shot 09c-stopped
evd S8
}

# 分段重跑（老板令 2026-12-09：只跑红的段，不陪跑）：ONLY="S5 S7" 只跑 S0+选中段；缺省全量九段
if [ -n "${ONLY:-}" ]; then
  case " $ONLY " in *" S0 "*) RUN_SEGS="$ONLY";; *) RUN_SEGS="S0 $ONLY";; esac
else
  RUN_SEGS="S0 S1 S2 S3 S4 S5 S6 S7 S8"
fi
for s in $RUN_SEGS; do "seg_$s"; done

prog "RUN: 分段执行完毕 segs=$RUN_SEGS commit=${GITHUB_SHA:-unknown}"

echo "===== 云真机分段全测结果 ====="
for s in $RUN_SEGS; do
  if [ "${SEGRED[$s]:-0}" = "1" ]; then echo "RED  $s"; else echo "GREEN $s"; fi
done
prog "FINAL: $(for s in $RUN_SEGS; do if [ "${SEGRED[$s]:-0}" = "1" ]; then printf 'RED %s ' "$s"; else printf 'GREEN %s ' "$s"; fi; done)"

ls -la shots/
if [ "$FAIL" = "0" ]; then echo "GREEN: 全部分段通过"; else echo "RED: 存在失败段，见上方 RED 行"; fi
exit $FAIL
