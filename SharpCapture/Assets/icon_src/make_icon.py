# -*- coding: utf-8 -*-
"""Generate SharpCapture app icon (ico + master png + contact sheet)."""
import math, os, sys
from PIL import Image, ImageDraw, ImageFilter

OUT_DIR = sys.argv[1] if len(sys.argv) > 1 else "."
VARIANT = sys.argv[2] if len(sys.argv) > 2 else "A"

S = 2048  # supersampled master canvas


def lerp(a, b, t):
    return tuple(int(round(a[i] + (b[i] - a[i]) * t)) for i in range(3))


def make_gradient(size):
    # diagonal gradient: top-left bright cyan-blue -> mid blue -> bottom-right deep blue
    c0 = (46, 178, 255)
    c1 = (10, 132, 255)
    c2 = (9, 74, 207)
    img = Image.new("RGB", (size, size))
    px = img.load()
    for y in range(size):
        for x in range(size):
            t = (x + y) / (2.0 * (size - 1))
            if t < 0.5:
                px[x, y] = lerp(c0, c1, t * 2)
            else:
                px[x, y] = lerp(c1, c2, (t - 0.5) * 2)
    return img


def draw_rounded_bar(d, x1, y1, x2, y2, w, fill):
    d.rounded_rectangle([x1, y1, x2, y2], radius=w / 2, fill=fill)


def bracket(d, cx, cy, sx, sy, arm, w, fill):
    """corner bracket at (cx,cy) extending in direction (sx,sy): sx>0 -> right, sy>0 -> down"""
    # horizontal arm
    if sx > 0:
        draw_rounded_bar(d, cx - w / 2, cy - w / 2, cx + arm, cy + w / 2, w, fill)
    else:
        draw_rounded_bar(d, cx - arm, cy - w / 2, cx + w / 2, cy + w / 2, w, fill)
    # vertical arm
    if sy > 0:
        draw_rounded_bar(d, cx - w / 2, cy - w / 2, cx + w / 2, cy + arm, w, fill)
    else:
        draw_rounded_bar(d, cx - w / 2, cy - arm, cx + w / 2, cy + w / 2, w, fill)


def star4(d, cx, cy, r_out, r_in, fill, rot=0.0):
    pts = []
    for i in range(8):
        ang = rot + i * math.pi / 4
        r = r_out if i % 2 == 0 else r_in
        pts.append((cx + r * math.sin(ang), cy - r * math.cos(ang)))
    d.polygon(pts, fill=fill)


def build(variant):
    canvas = Image.new("RGBA", (S, S), (0, 0, 0, 0))

    # ---- tile ----
    inset = int(0.045 * S)
    x0, y0, x1, y1 = inset, inset, S - inset, S - inset
    radius = int(0.235 * S)
    mask = Image.new("L", (S, S), 0)
    ImageDraw.Draw(mask).rounded_rectangle([x0, y0, x1, y1], radius=radius, fill=255)

    grad = make_gradient(S).convert("RGBA")
    # subtle top gloss: soft vertical white fade (kept very light so it never bands)
    gloss = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    gpx = gloss.load()
    for y in range(S):
        t = max(0.0, 1.0 - y / (S * 0.55))
        a = int(26 * (t ** 2))
        if a:
            for x in range(S):
                gpx[x, y] = (255, 255, 255, a)
    grad = Image.alpha_composite(grad, Image.composite(gloss, Image.new("RGBA", (S, S), (0, 0, 0, 0)), mask))
    tile = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    tile.paste(grad, (0, 0), mask)
    canvas = Image.alpha_composite(canvas, tile)

    # ---- glyph layer (drawn at 2x for smooth edges) ----
    GS = S * 2
    g = Image.new("RGBA", (GS, GS), (0, 0, 0, 0))
    d = ImageDraw.Draw(g)
    WHITE = (255, 255, 255, 255)

    l, r, t, b = 0.255 * GS, 0.745 * GS, 0.255 * GS, 0.745 * GS
    w = 0.064 * GS
    arm = 0.150 * GS

    if variant == "A":
        # full 4 corner brackets + center 4-point sparkle
        bracket(d, l, t, +1, +1, arm, w, WHITE)
        bracket(d, r, t, -1, +1, arm, w, WHITE)
        bracket(d, l, b, +1, -1, arm, w, WHITE)
        bracket(d, r, b, -1, -1, arm, w, WHITE)
        star4(d, GS / 2, GS / 2, 0.128 * GS, 0.036 * GS, WHITE)
    elif variant == "B":
        # 3 brackets + sparkle replacing top-right corner
        bracket(d, l, t, +1, +1, arm, w, WHITE)
        bracket(d, l, b, +1, -1, arm, w, WHITE)
        bracket(d, r, b, -1, -1, arm, w, WHITE)
        star4(d, r - 0.045 * GS, t + 0.045 * GS, 0.145 * GS, 0.040 * GS, WHITE)
    elif variant == "C":
        # 4 corner brackets, slightly tighter + center lens circle (shutter ring)
        l2, r2, t2, b2 = 0.24 * GS, 0.76 * GS, 0.24 * GS, 0.76 * GS
        arm2 = 0.165 * GS
        bracket(d, l2, t2, +1, +1, arm2, w, WHITE)
        bracket(d, r2, t2, -1, +1, arm2, w, WHITE)
        bracket(d, l2, b2, +1, -1, arm2, w, WHITE)
        bracket(d, r2, b2, -1, -1, arm2, w, WHITE)
        cx = cy = GS / 2
        # outer ring
        ring_r = 0.135 * GS
        d.ellipse([cx - ring_r, cy - ring_r, cx + ring_r, cy + ring_r], outline=WHITE, width=int(0.058 * GS))
        # inner dot
        dot_r = 0.052 * GS
        d.ellipse([cx - dot_r, cy - dot_r, cx + dot_r, cy + dot_r], fill=WHITE)
    elif variant == "D":
        # full brackets + big sparkle center, thicker strokes, tighter frame
        l2, r2, t2, b2 = 0.235 * GS, 0.765 * GS, 0.235 * GS, 0.765 * GS
        w2 = 0.070 * GS
        arm2 = 0.155 * GS
        bracket(d, l2, t2, +1, +1, arm2, w2, WHITE)
        bracket(d, r2, t2, -1, +1, arm2, w2, WHITE)
        bracket(d, l2, b2, +1, -1, arm2, w2, WHITE)
        bracket(d, r2, b2, -1, -1, arm2, w2, WHITE)
        star4(d, GS / 2, GS / 2, 0.14 * GS, 0.042 * GS, WHITE)

    # subtle drop shadow under glyph for depth
    alpha = g.split()[3]
    shadow = Image.new("RGBA", (GS, GS), (4, 40, 120, 120))
    shadow.putalpha(alpha.point(lambda v: int(v * 0.45)))
    shadow = shadow.filter(ImageFilter.GaussianBlur(28))
    g = Image.alpha_composite(shadow, g)

    g = g.resize((S, S), Image.LANCZOS)
    canvas = Image.alpha_composite(canvas, g)
    return canvas


def make_ico(master, path):
    sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
    imgs = []
    for s in sizes:
        im = master.resize((s, s), Image.LANCZOS)
        imgs.append(im)
    # Pillow: save with sizes list using master; better manual: master.save(path, format='ICO', sizes=[...])
    master.save(path, format="ICO", sizes=[(s, s) for s in sizes])
    return imgs


def contact_sheet(imgs):
    # preview on light and dark strips, with upscaled small sizes
    W = 1100
    H = 330
    sheet = Image.new("RGBA", (W, H * 2), (255, 255, 255, 255))
    d = ImageDraw.Draw(sheet)
    d.rectangle([0, H, W, H * 2], fill=(32, 34, 38, 255))
    x = 20
    for im in imgs:
        s = im.size[0]
        disp = im if s <= 128 else im.resize((128, 128), Image.LANCZOS)
        sheet.alpha_composite(disp, (x, 30))
        sheet.alpha_composite(disp, (x, H + 30))
        x += disp.size[0] + 18
    # small sizes upscaled x4 nearest to judge legibility
    for im in imgs[:5]:
        big = im.resize((im.size[0] * 4, im.size[0] * 4), Image.NEAREST)
        sheet.alpha_composite(big, (20, 190))
        sheet.alpha_composite(big, (20, H + 190))
        break
    return sheet


if __name__ == "__main__":
    os.makedirs(OUT_DIR, exist_ok=True)
    master = build(VARIANT)
    master.save(os.path.join(OUT_DIR, f"icon_{VARIANT}_master.png"))
    ico = os.path.join(OUT_DIR, f"app_{VARIANT}.ico")
    imgs = make_ico(master, ico)
    sheet = contact_sheet(imgs)
    sheet.save(os.path.join(OUT_DIR, f"sheet_{VARIANT}.png"))
    print("done", VARIANT)
