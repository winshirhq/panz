# -*- coding: utf-8 -*-
"""生成 Panz 的 app.ico。纯标准库，不装 Pillow。

产出：src/Panz.App/app.ico，含 8 个尺寸：16 20 24 32 40 48 64 256。
小尺寸走 BMP（32bpp BGRA + AND mask），256 走内嵌 PNG —— 一张 256 的 BMP 要 256KB，
压成 PNG 只有几 KB。

图形：品牌蓝圆角底板 + 一块占比饼，右上那一块被拎了出来。
"这块是它占的" —— 空间拆到每个应用头上，就是这软件干的事。
不用字母（小尺寸下两个字母的洞会糊成一坨），也不用柱子（三根竖条会被读成手机信号）。

这套"底板 → 白色图形 → 用底色镂细节"的画法跟 Memokit / KeepAwake 是同一套，
三个程序的图标并排在资源管理器里是同一个视觉语言（同一个蓝、同一个底板圆角）。

抗锯齿靠超采样：每个像素取 k x k 个子样本算覆盖率。尺寸越小 k 越大
（小图标的锯齿最扎眼），256 那张用 2x2 就够。

用法：python tools/make_icon.py
"""
import math
import os
import struct
import zlib

# 品牌蓝。跟 Memokit / KeepAwake 同一个蓝
BLUE = (0x0A, 0x84, 0xFF)
WHITE = (0xFF, 0xFF, 0xFF)

SIZES = (16, 20, 24, 32, 40, 48, 64, 256)
PNG_AT = 256          # 这个尺寸及以上用 PNG 存

# 底板：圆角矩形，半径 0.22 —— 跟另外两个程序一模一样
PLATE = (0.04, 0.04, 0.96, 0.96, 0.22)

# 占比饼：大盘 + 右上角被拎出去的那一块
PIE_CX, PIE_CY = 0.475, 0.510
PIE_R = 0.315
PIE_HOLE = 0.048          # 轴孔，把几条缝的收口收干净
PIE_GAP_DEG = 14.0        # 缺口半角
PIE_SLICE_A0, PIE_SLICE_A1 = 26.0, 88.0    # 被拎出那块的角度（约 17%）
PIE_PULL = 0.045          # 外推距离


# ---------------------------------------------------------------- 形状

def in_roundrect(x, y, x0, y0, x1, y1, r):
    """点 (x,y) 在圆角矩形内吗。坐标全部归一化到 [0,1]。

    做法：把点 clamp 到"圆心轨迹"那段直线上，再比距离。
    矩形内部的点 clamp 后就是自己，距离 0，判定成立；
    靠近圆角时 clamp 到圆角圆心，距离 > r 就被切掉。
    """
    if x < x0 or x > x1 or y < y0 or y > y1:
        return False
    cx = x if x0 + r <= x <= x1 - r else (x0 + r if x < x0 + r else x1 - r)
    cy = y if y0 + r <= y <= y1 - r else (y0 + r if y < y0 + r else y1 - r)
    dx, dy = x - cx, y - cy
    return dx * dx + dy * dy <= r * r


def in_annulus(x, y, cx, cy, ri, ro, a0, a1):
    """圆环的一段。角度以 12 点方向为 0，顺时针为正。"""
    dx, dy = x - cx, y - cy
    d2 = dx * dx + dy * dy
    if d2 < ri * ri or d2 > ro * ro:
        return False
    a = math.degrees(math.atan2(dx, -dy)) % 360.0
    return a0 <= a <= a1


def glyph(x, y):
    """大盘（缺右上那块）+ 被拎出去的那一块。"""
    if in_annulus(x, y, PIE_CX, PIE_CY, PIE_HOLE, PIE_R,
                  PIE_SLICE_A1 + PIE_GAP_DEG, PIE_SLICE_A0 - PIE_GAP_DEG + 360):
        return True

    mid = math.radians((PIE_SLICE_A0 + PIE_SLICE_A1) / 2)
    ox = PIE_CX + PIE_PULL * math.sin(mid)
    oy = PIE_CY - PIE_PULL * math.cos(mid)
    return in_annulus(x, y, ox, oy, 0.0, PIE_R, PIE_SLICE_A0, PIE_SLICE_A1)


def cover(n, k, shape):
    """算每个像素对 shape 的覆盖率，返回 n*n 的 float 列表（0..1）。"""
    out = []
    step = 1.0 / k
    half = step * 0.5
    for py in range(n):
        for px in range(n):
            hit = 0
            for sy in range(k):
                fy = (py + half + sy * step) / n
                for sx in range(k):
                    fx = (px + half + sx * step) / n
                    if shape(fx, fy):
                        hit += 1
            out.append(hit / (k * k))
    return out


def render(n):
    """渲染 n x n 的 RGBA 位图（字节序 R,G,B,A），返回 top-down 的字节串。"""
    # 小图标锯齿最明显，多采几轮；256 那张 2x2 足够
    k = 4 if n <= 32 else (3 if n <= 64 else 2)

    cp = cover(n, k, lambda x, y: in_roundrect(x, y, *PLATE))
    cg = cover(n, k, glyph)

    out = bytearray(n * n * 4)
    for i in range(n * n):
        # 底板 → 盖白饼
        r, g, b = BLUE
        w = cg[i]
        r += (WHITE[0] - r) * w
        g += (WHITE[1] - g) * w
        b += (WHITE[2] - b) * w

        j = i * 4
        out[j + 0] = int(r + 0.5)
        out[j + 1] = int(g + 0.5)
        out[j + 2] = int(b + 0.5)
        out[j + 3] = int(cp[i] * 255 + 0.5)
    return bytes(out)


# ---------------------------------------------------------------- 编码

def png_bytes(n, rgba):
    """RGBA top-down → PNG 文件字节。手写，不引 Pillow。"""
    raw = bytearray()
    for y in range(n):
        raw.append(0)                                   # filter type 0
        raw += rgba[y * n * 4:(y + 1) * n * 4]

    def chunk(typ, data):
        return (struct.pack('>I', len(data)) + typ + data
                + struct.pack('>I', zlib.crc32(typ + data) & 0xFFFFFFFF))

    ihdr = struct.pack('>IIBBBBB', n, n, 8, 6, 0, 0, 0)   # 8bit RGBA
    return (b'\x89PNG\r\n\x1a\n'
            + chunk(b'IHDR', ihdr)
            + chunk(b'IDAT', zlib.compress(bytes(raw), 9))
            + chunk(b'IEND', b''))


def bmp_entry(n, rgba):
    """ICO 里的 BMP 条目：BITMAPINFOHEADER + BGRA 像素 + AND mask。

    两个坑：
    - biHeight 要写 2*n，表示"彩色图 + mask"两份叠着放
    - 像素是 bottom-up，mask 每行按 4 字节对齐
    """
    pix = bytearray()
    for y in range(n - 1, -1, -1):
        row = rgba[y * n * 4:(y + 1) * n * 4]
        for i in range(0, len(row), 4):
            r, g, b, a = row[i], row[i + 1], row[i + 2], row[i + 3]
            pix += bytes((b, g, r, a))                  # RGBA → BGRA

    mask_row = ((n + 31) // 32) * 4
    mask = bytes(mask_row * n)                          # 全 0：交给 alpha 通道

    bih = struct.pack('<IiiHHIIiiII', 40, n, n * 2, 1, 32, 0,
                      len(pix) + len(mask), 0, 0, 0, 0)
    return bih + bytes(pix) + mask


def make_ico(items):
    """items: [(size, data)] → 完整 .ico 字节。"""
    head = struct.pack('<HHH', 0, 1, len(items))
    off = 6 + 16 * len(items)
    dirs, body = bytearray(), bytearray()
    for sz, data in items:
        w = 0 if sz >= 256 else sz                      # 0 表示 256
        dirs += struct.pack('<BBBBHHII', w, w, 0, 0, 1, 32, len(data), off)
        off += len(data)
        body += data
    return head + bytes(dirs) + bytes(body)


def main():
    root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    dst = os.path.join(root, 'src', 'Panz.App', 'app.ico')

    items = []
    for n in SIZES:
        rgba = render(n)
        data = png_bytes(n, rgba) if n >= PNG_AT else bmp_entry(n, rgba)
        items.append((n, data))

    blob = make_ico(items)
    with open(dst, 'wb') as f:
        f.write(blob)

    print('%-8s %s' % ('size', 'bytes'))
    for n, data in items:
        print('  %-6d %d' % (n, len(data)))
    print('total: %d bytes -> %s' % (len(blob), dst))

    # ASCII 预览，肉眼确认图形没画歪。
    # 按颜色分：' '=透明 '.'=蓝底 '#'=白色的柱子
    n = 24
    rgba = render(n)
    print('\n预览 (%dx%d):  . = 蓝底   # = 白饼   空格 = 透明' % (n, n))
    for y in range(n):
        line = ''
        for x in range(n):
            j = (y * n + x) * 4
            if rgba[j + 3] < 40:
                line += ' '
            elif rgba[j] > 200 and rgba[j + 1] > 200:
                line += '#'
            else:
                line += '.'
        print('  ' + line)


if __name__ == '__main__':
    main()
