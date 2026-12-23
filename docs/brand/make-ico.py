"""Draws the MIRA "Star Orbit" mark into src/Mira.Desktop/mira.ico (MIRA.exe's icon).

Geometry matches docs/brand/mira-mark.svg (100-unit box). Sizes of 32 px and below use the heavier
orbit and satellite from mira-mark-small.svg. Needs Pillow:  python docs/brand/make-ico.py
"""
import math
from pathlib import Path

from PIL import Image, ImageDraw

BG = (3, 7, 13, 255)        # #03070D
CYAN = (0, 229, 255, 255)   # #00E5FF
STAR = [(50, 16), (56.5, 43.5), (84, 50), (56.5, 56.5), (50, 84), (43.5, 56.5), (16, 50), (43.5, 43.5)]
SS = 8  # supersampling factor


def draw(size: int) -> Image.Image:
    small = size <= 32
    stroke, sat_r = (7.0, 7.0) if small else (4.5, 5.5)
    big = size * SS
    img = Image.new("RGBA", (big, big), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    d.rounded_rectangle((0, 0, big - 1, big - 1), radius=big * 7 / 32, fill=BG)

    # The mark sits in a 100-unit box scaled to 30/32 of the tile, like mira-mark-small.svg.
    k = big * 0.3 / 32
    off = big / 32

    def pt(x: float, y: float) -> tuple[float, float]:
        return off + x * k, off + y * k

    # The orbit ring is filled as a shape (outer edge minus inner edge), which is smoother than a wide line.
    a = math.radians(-20)

    def ring(offset: float) -> list[tuple[float, float]]:
        pts = []
        for i in range(720):
            t = math.radians(i / 2)
            nx, ny = 15 * math.cos(t), 42 * math.sin(t)
            n = math.hypot(nx, ny)
            ex = 42 * math.cos(t) + offset * nx / n
            ey = 15 * math.sin(t) + offset * ny / n
            pts.append(pt(50 + ex * math.cos(a) - ey * math.sin(a), 50 + ex * math.sin(a) + ey * math.cos(a)))
        return pts

    mask = Image.new("L", (big, big), 0)
    m = ImageDraw.Draw(mask)
    m.polygon(ring(stroke / 2), fill=255)
    m.polygon(ring(-stroke / 2), fill=0)
    img.paste(Image.new("RGBA", (big, big), CYAN), (0, 0), mask)
    d.polygon([pt(x, y) for x, y in STAR], fill=CYAN)
    cx, cy = pt(89.5, 35.6)
    r = sat_r * k
    d.ellipse((cx - r, cy - r, cx + r, cy + r), fill=CYAN)
    return img.resize((size, size), Image.LANCZOS)


def main() -> None:
    root = Path(__file__).resolve().parents[2]
    sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
    frames = [draw(s) for s in sizes]
    out = root / "src" / "Mira.Desktop" / "mira.ico"
    frames[-1].save(out, format="ICO", sizes=[(s, s) for s in sizes], append_images=frames[:-1])
    print(f"wrote {out}")


if __name__ == "__main__":
    main()
