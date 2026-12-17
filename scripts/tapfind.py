"""在 uiautomator dump 的 ui.xml 里按 text/content-desc 找控件中心坐标（云真机导航用）。

用法：
  tapfind.py <text>        输出匹配节点的中心坐标；找不到时退出码 1
  tapfind.py <text> <nth>  取第 nth 个匹配（0 起，默认 0）
  tapfind.py --edittext    输出屏内第一个 EditText 中心坐标（弹窗输入用）
  tapfind.py --rightof <text>  输出该文本行右侧（开关钮位）坐标
  tapfind.py --list        打印当前界面全部可见文本（诊断用）
"""
import sys, re
import xml.etree.ElementTree as ET

UI = 'ui.xml'


def load():
    try:
        return ET.parse(UI).getroot()
    except Exception:
        return None


def node_text(n):
    return n.get('text') or n.get('content-desc') or ''


def center(n):
    x1, y1, x2, y2 = map(int, re.findall(r'\d+', n.get('bounds')))
    return (x1 + x2) // 2, (y1 + y2) // 2


def screen_bounds(root):
    sw = root.get('bounds')
    if sw:
        nums = list(map(int, re.findall(r'-?\d+', sw)))
        if len(nums) == 4:
            return nums
    node = root.find('node')
    if node is not None:
        return list(map(int, re.findall(r'\d+', node.get('bounds'))))
    return None


def on_screen(n, root):
    m = re.findall(r'-?\d+', n.get('bounds', ''))
    if len(m) != 4:
        return False
    x1, y1, x2, y2 = map(int, m)
    if x2 <= x1 or y2 <= y1:
        return False
    sb = screen_bounds(root)
    if sb:
        return x1 < sb[2] and x2 > sb[0] and y1 < sb[3] and y2 > sb[1]
    return True


def matches(root, want):
    nodes = [n for n in root.iter('node') if on_screen(n, root)]
    # Run#52 实锤：双向包含必须分档排序——S2 找「确认删除」时，底层「删除」pill
    # （"删除" ⊂ "确认删除"）按文档序先于弹层选项「确认删除 · …」被命中，
    # 点击落在暗幕上=收层，onPick 零日志。排序：精确 → 正向包含 → 反向包含兜底
    # （反向仅用于「‹ 返回」等带前缀文本，且只在正向无命中时启用）。
    for kind in ('exact', 'fwd', 'rev'):
        for n in nodes:
            t = node_text(n)
            if not t:
                continue
            if t == want:
                if kind == 'exact':
                    n.set('_match', 'exact:' + t)
                    yield n
            elif want in t:
                if kind == 'fwd':
                    n.set('_match', 'fwd:' + t)
                    yield n
            elif t in want:
                if kind == 'rev':
                    n.set('_match', 'rev:' + t)
                    yield n


def main():
    root = load()
    if root is None:
        print('ui.xml 不存在或解析失败', file=sys.stderr)
        sys.exit(2)

    if len(sys.argv) > 1 and sys.argv[1] == '--list':
        seen = [node_text(n) for n in root.iter('node')]
        seen = [t for t in seen if t.strip()]
        print('\n'.join(seen) if seen else '(无文本节点)')
        sys.exit(0)

    if len(sys.argv) > 1 and sys.argv[1] == '--size':
        sb = screen_bounds(root)
        if sb:
            print(sb[2], sb[3])
            sys.exit(0)
        sys.exit(1)

    if len(sys.argv) > 1 and sys.argv[1] == '--edittext-text':
        for n in root.iter('node'):
            if 'EditText' in (n.get('class') or '') and on_screen(n, root):
                print(n.get('text') or '')
                sys.exit(0)
        sys.exit(1)

    if len(sys.argv) > 1 and sys.argv[1] == '--edittext':
        for n in root.iter('node'):
            if 'EditText' in (n.get('class') or '') and on_screen(n, root):
                print(*center(n))
                sys.exit(0)
        sys.exit(1)

    if len(sys.argv) > 2 and sys.argv[1] == '--rightof':
        for n in matches(root, sys.argv[2]):
            x1, y1, x2, y2 = map(int, re.findall(r'\d+', n.get('bounds')))
            sb = screen_bounds(root) or [0, 0, 1080, 2400]
            print(sb[2] - 90, (y1 + y2) // 2)
            sys.exit(0)
        sys.exit(1)

    # --exact <text>：只认整名精确命中（Run#50014103199 实锤：tapo「卫视」部分匹配命中
    # 「北京卫视」频道行进错台，其 EPG 官方无数据致 S6/S8 红——页签点击必须整名精确，
    # 不落「卫视 ⊂ 北京卫视」的包含匹配）
    if len(sys.argv) > 2 and sys.argv[1] == '--exact':
        for n in root.iter('node'):
            if on_screen(n, root) and node_text(n) == sys.argv[2]:
                print(*center(n))
                sys.exit(0)
        sys.exit(1)

    # --rowicon <rowtext> <icondesc>：整名定位行文本，再取同行（y 中心最近且 ≤120px）的
    # 指定 content-desc 图标钮真实中心（Run#50019327703 实锤：--rightof 按「屏宽−90」推算
    # 行钮位，点击落进频道行=点行播放湖北卫视，节目单未开——行钮必须用图标节点真实 bounds，
    # 不再按屏宽推算坐标）
    if len(sys.argv) > 3 and sys.argv[1] == '--rowicon':
        want, icon = sys.argv[2], sys.argv[3]
        row = None
        for n in root.iter('node'):
            if on_screen(n, root) and node_text(n) == want:
                row = n
                break
        if row is None:
            sys.exit(1)
        ry = center(row)[1]
        best = None
        for n in root.iter('node'):
            if n.get('content-desc') == icon and on_screen(n, root):
                d = abs(center(n)[1] - ry)
                if d <= 120 and (best is None or d < best[0]):
                    best = (d, n)
        if best is not None:
            print(*center(best[1]))
            print(f'ROWICON: row={want}@{ry} icon_d={best[0]}px', file=sys.stderr)
            sys.exit(0)
        sys.exit(1)

    if len(sys.argv) < 2:
        print('用法: tapfind.py <text> [nth] | --edittext | --rightof <text> | --exact <text> | --rowicon <text> <desc> | --list', file=sys.stderr)
        sys.exit(2)

    want = sys.argv[1]
    nth = int(sys.argv[2]) if len(sys.argv) > 2 else 0
    for i, n in enumerate(matches(root, want)):
        if i == nth:
            print(*center(n))
            # 命中信息落 stderr（Run#52：坐标相同无法分辨命中节点，文本入日志防盲猜）
            print('MATCH: ' + (n.get('_match') or '?'), file=sys.stderr)
            sys.exit(0)
    sys.exit(1)


if __name__ == '__main__':
    main()
