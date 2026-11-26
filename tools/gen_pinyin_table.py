#!/usr/bin/env python3
"""生成内嵌到 dashboard.html 里的拼音排序表。

为什么不靠浏览器自带排序：WebView2（Chromium + ICU）的中文 collation 是**先按脚本分组**
的 —— 中文整块排在拉丁字母前面，跟「AI工具 / 安装包 / Bag」这种按发音混排的期望不符。
调 `zh-u-co-pinyin` / `zh-Hant-TW` / 加 numeric 都试过，全部是同一个分组行为，所以只能
自己带一张「字 → 无调读音」的表，再拼成排序键（JS 那边每个字只取首字母：微信 → wx）。

数据来源：https://github.com/mozillazg/pinyin-data 的 pinyin.txt（MIT），
取每条的第一个读音（多音字按该文件的常用顺序），去掉声调，只覆盖 U+4E00–U+9FFF。
表被压成一个字符串：第 i 个字符对应 U+4E00+i，字符码 - 0x100 就是 SYL 的下标 + 1
（0 表示表里没有这个字，调用方回退到 ICU）。

用法（在 client 目录下）：
    curl -o pinyin.txt https://raw.githubusercontent.com/mozillazg/pinyin-data/master/pinyin.txt
    python tools/gen_pinyin_table.py --src pinyin.txt --html web/dashboard.html

只改 dashboard.html 里 /*__PY_TABLE_START__*/ 到 /*__PY_TABLE_END__*/ 之间的两行，
其余内容原样保留；重复跑结果一致。
"""
import argparse
import unicodedata

START = '/*__PY_TABLE_START__*/'
END = '/*__PY_TABLE_END__*/'
FIRST, LAST = 0x4E00, 0x9FFF
BASE = 0x100


def base_reading(raw):
    """去声调，只留字母。ü / ǖ 这类折叠成 u（排序上跟 u 相邻，够用）。"""
    s = unicodedata.normalize('NFD', raw.strip().lower())
    s = ''.join(ch for ch in s if not unicodedata.combining(ch))
    s = s.replace('ü', 'u').replace('ê', 'e').replace('ń', 'n').replace('ḿ', 'm')
    return ''.join(ch for ch in s if 'a' <= ch <= 'z')


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--src', required=True, help='pinyin.txt 路径')
    ap.add_argument('--html', required=True, help='dashboard.html 路径')
    args = ap.parse_args()

    table = {}
    with open(args.src, encoding='utf-8') as f:
        for line in f:
            line = line.strip()
            if not line.startswith('U+'):
                continue
            try:
                code_s, rest = line.split(':', 1)
                code = int(code_s[2:], 16)
            except ValueError:
                continue
            if not (FIRST <= code <= LAST):
                continue
            readings = rest.split('#', 1)[0].split(',')
            syl = base_reading(readings[0]) if readings else ''
            if syl:
                table[code] = syl

    syllables = sorted(set(table.values()))
    index = {s: i for i, s in enumerate(syllables)}
    cells = []
    for code in range(FIRST, LAST + 1):
        syl = table.get(code)
        cells.append(chr(BASE + index[syl] + 1) if syl else chr(BASE))
    raw = ''.join(cells)
    # 尾部全是「没有这个字」的，剪掉 —— 解码时越界按未知处理
    raw = raw.rstrip(chr(BASE))

    lines = [
        '  // 生成物，别手改（tools/gen_pinyin_table.py）。%d 个音节、%d 个字' %
        (len(syllables), len(table)),
        '  var SYL = [%s];' % ','.join("'%s'" % s for s in syllables),
        "  var TAB = '%s';" % raw,
        '  var BASE = 0x%X;' % BASE,
    ]
    block = '\n'.join(lines)

    with open(args.html, encoding='utf-8') as f:
        html = f.read()
    a = html.index(START) + len(START)
    b = html.index(END)
    html = html[:a] + '\n' + block + '\n' + html[b:]
    with open(args.html, 'w', encoding='utf-8', newline='\n') as f:
        f.write(html)

    print('音节 %d 个，字 %d 个，表长 %d，JS 约 %d KB' %
          (len(syllables), len(table), len(raw), len(block.encode('utf-8')) // 1024))


if __name__ == '__main__':
    main()
