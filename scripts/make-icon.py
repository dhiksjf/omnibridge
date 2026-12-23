#!/usr/bin/env python3
"""Generate desktop/windows/OmniBridge.ico (pure standard library, no Pillow).

Draws a rounded dark-blue tile with a stylised bridge arch, deck and two cyan nodes
(representing an AI client and the PC), supersampled 2x and written as a multi-size
PNG-compressed Windows icon (16, 24, 32, 48, 64, 128, 256).
"""
import math
import os
import struct
import zlib


def clamp(v, lo=0.0, hi=1.0):
    return lo if v < lo else hi if v > hi else v


def lerp(a, b, t):
    return a + (b - a) * t


def smooth_dist_circle(x, y, cx, cy):
    return math.hypot(x - cx, y - cy)


def in_rounded_rect(x, y, radius, inset=0.0):
    # Signed distance to a rounded square [inset, 1-inset]^2
    lo, hi = inset, 1.0 - inset
    cx = clamp(x, lo + radius, hi - radius)
    cy = clamp(y, lo + radius, hi - radius)
    return math.hypot(x - cx, y - cy) <= radius


def segment_dist(px, py, ax, ay, bx, by):
    vx, vy = bx - ax, by - ay
    wx, wy = px - ax, py - ay
    t = clamp((wx * vx + wy * vy) / (vx * vx + vy * vy))
    return math.hypot(px - (ax + t * vx), py - (ay + t * vy))


def render(size):
    """Return RGBA bytes for one size (supersampled 2x)."""
    ss = 2 if size <= 128 else 1
    n = size * ss
    inv = 1.0 / n
    cov_bg = [[0.0] * size for _ in range(size)]
    # accumulate premultiplied colour + coverage per output pixel
    acc = [[[0.0, 0.0, 0.0, 0.0] for _ in range(size)] for _ in range(size)]

    # palette
    bg_top = (30, 58, 138)      # #1E3A8A
    bg_bot = (8, 15, 34)        # #080F22
    glow = (37, 99, 235)        # #2563EB
    white = (226, 232, 240)     # #E2E8F0
    cyan = (34, 211, 238)       # #22D3EE

    for sy in range(n):
        y = (sy + 0.5) * inv
        for sx in range(n):
            x = (sx + 0.5) * inv
            ox, oy = sx // ss, sy // ss
            cell = acc[oy][ox]
            # rounded tile mask
            if not in_rounded_rect(x, y, 0.215):
                continue
            # background diagonal gradient
            t = clamp((x * 0.35 + y * 0.65))
            r = lerp(bg_top[0], bg_bot[0], t)
            g = lerp(bg_top[1], bg_bot[1], t)
            b = lerp(bg_top[2], bg_bot[2], t)
            # soft radial glow behind the arch
            d = smooth_dist_circle(x, y, 0.5, 0.62)
            gl = clamp(1.0 - d / 0.48) ** 2 * 0.55
            r, g, b = lerp(r, glow[0], gl), lerp(g, glow[1], gl), lerp(b, glow[2], gl)
            a = 1.0

            # shapes (white): deck, arch, piers
            shape = 0.0
            # deck
            if 0.17 <= x <= 0.83 and abs(y - 0.705) <= 0.032:
                shape = 1.0
            # arch (parabola) from x=0.17..0.83 peaking at y=0.40
            if 0.17 <= x <= 0.83:
                u = (x - 0.5) / 0.33
                arch_y = 0.665 - 0.265 * (1.0 - u * u)
                if abs(y - arch_y) <= 0.030:
                    shape = 1.0
            # centre pier + side towers
            if abs(x - 0.5) <= 0.024 and 0.705 <= y <= 0.825:
                shape = 1.0
            for tx in (0.17, 0.83):
                if abs(x - tx) <= 0.024 and 0.615 <= y <= 0.825:
                    shape = 1.0
            if shape:
                r, g, b = white
            # two cyan nodes above the arch
            for nx, ny in ((0.265, 0.285), (0.735, 0.285)):
                dn = smooth_dist_circle(x, y, nx, ny)
                if dn <= 0.062:
                    r, g, b = cyan
                elif dn <= 0.092:
                    # halo ring
                    k = (0.092 - dn) / 0.030 * 0.45
                    r, g, b = lerp(r, cyan[0], k), lerp(g, cyan[1], k), lerp(b, cyan[2], k)
            # link line between nodes behind nothing: thin dotted line
            if 0.265 <= x <= 0.735 and abs(y - 0.285) <= 0.011 and abs(x - 0.5) > 0.07:
                r, g, b = cyan

            cell[0] += r * a
            cell[1] += g * a
            cell[2] += b * a
            cell[3] += a

    out = bytearray(size * size * 4)
    denom = ss * ss
    for oy in range(size):
        for ox in range(size):
            r, g, b, a = acc[oy][ox]
            idx = (oy * size + ox) * 4
            if a <= 0.0:
                continue
            cov = a / denom
            out[idx] = int(clamp(r / a / 255.0) * 255.0 + 0.5)
            out[idx + 1] = int(clamp(g / a / 255.0) * 255.0 + 0.5)
            out[idx + 2] = int(clamp(b / a / 255.0) * 255.0 + 0.5)
            out[idx + 3] = int(clamp(cov) * 255.0 + 0.5)
    return bytes(out)


def png_encode(size, rgba):
    def chunk(tag, data):
        c = struct.pack(">I", len(data)) + tag + data
        return c + struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF)

    raw = bytearray()
    stride = size * 4
    for y in range(size):
        raw.append(0)  # filter type 0
        raw.extend(rgba[y * stride:(y + 1) * stride])
    ihdr = struct.pack(">IIBBBBB", size, size, 8, 6, 0, 0, 0)
    return (
        b"\x89PNG\r\n\x1a\n"
        + chunk(b"IHDR", ihdr)
        + chunk(b"IDAT", zlib.compress(bytes(raw), 9))
        + chunk(b"IEND", b"")
    )


def main():
    root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    out_dir = os.path.join(root, "desktop", "windows")
    os.makedirs(out_dir, exist_ok=True)
    out_path = os.path.join(out_dir, "OmniBridge.ico")
    sizes = [16, 24, 32, 48, 64, 128, 256]
    images = []
    for s in sizes:
        rgba = render(s)
        images.append((s, png_encode(s, rgba)))
    header = struct.pack("<HHH", 0, 1, len(images))
    offset = 6 + 16 * len(images)
    entries = bytearray()
    data = bytearray()
    for s, png in images:
        entries.extend(struct.pack("<BBBBHHII", 0 if s == 256 else s, 0 if s == 256 else s, 0, 0, 1, 32, len(png), offset))
        data.extend(png)
        offset += len(png)
    with open(out_path, "wb") as f:
        f.write(header)
        f.write(entries)
        f.write(data)
    print(f"wrote {out_path} ({os.path.getsize(out_path)} bytes, sizes {sizes})")


if __name__ == "__main__":
    main()
