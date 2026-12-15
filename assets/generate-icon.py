"""Regenerate the project-native Windows icon. Requires Pillow; no image services.

The SVG is the editable vector counterpart. Drawing coordinates below deliberately
match it. PNG-compressed ICO frames preserve full alpha at every Windows icon size.
"""

from io import BytesIO
from pathlib import Path
import struct

from PIL import Image, ImageDraw


ROOT = Path(__file__).resolve().parent
SIZES = (16, 20, 24, 32, 40, 48, 64, 128, 256)
SCALE = 4
DIM = 256 * SCALE


def rect(draw, box, radius, fill):
    draw.rounded_rectangle(tuple(round(x * SCALE) for x in box), round(radius * SCALE), fill=fill)


def curve(start, c1, c2, end, steps=40):
    result = []
    for i in range(steps + 1):
        t = i / steps
        s = 1 - t
        result.append((
            SCALE * (s**3 * start[0] + 3 * s**2 * t * c1[0] + 3 * s * t**2 * c2[0] + t**3 * end[0]),
            SCALE * (s**3 * start[1] + 3 * s**2 * t * c1[1] + 3 * s * t**2 * c2[1] + t**3 * end[1]),
        ))
    return result


def shield(draw, outer=True):
    if outer:
        points = curve((184, 109), (197, 119), (211, 125), (231, 129))
        points.append((228 * SCALE, 170 * SCALE))
        points += curve((228, 170), (225, 195), (207, 216), (184, 230))
        points += curve((184, 230), (161, 216), (143, 196), (140, 170))
        points.append((137 * SCALE, 129 * SCALE))
        points += curve((137, 129), (154, 125), (170, 118), (184, 109))
        color = "#f6fffc"
    else:
        points = curve((184, 120), (196, 129), (208, 134), (220, 137))
        points.append((217 * SCALE, 169 * SCALE))
        points += curve((217, 169), (215, 188), (201, 205), (184, 217))
        points += curve((184, 217), (167, 205), (153, 188), (151, 169))
        points.append((148 * SCALE, 137 * SCALE))
        points += curve((148, 137), (160, 134), (172, 128), (184, 120))
        color = "#a5f4d3"
    draw.polygon(points, fill=color)


def master():
    image = Image.new("RGBA", (DIM, DIM))
    mask = Image.new("L", (DIM, DIM))
    rect(ImageDraw.Draw(mask), (8, 8, 248, 248), 53, 255)
    gradient = Image.new("RGBA", (DIM, DIM))
    g = ImageDraw.Draw(gradient)
    start, end = (16, 152, 135), (6, 95, 89)
    for y in range(DIM):
        t = min(1, max(0, (y / SCALE - 8) / 240))
        rgb = tuple(round(a + (b - a) * t) for a, b in zip(start, end))
        g.line((0, y, DIM, y), fill=rgb + (255,))
    image.paste(gradient, (0, 0), mask)
    draw = ImageDraw.Draw(image)
    rect(draw, (38, 52, 214, 173), 15, "#f6fffc")
    rect(draw, (49, 63, 203, 154), 6, "#116e68")
    for y in (80, 107):
        for x in (61, 86, 111):
            rect(draw, (x, y, x + 15, y + 15), 3, "#dcfff1")
    draw.rectangle((111 * SCALE, 173 * SCALE, 138 * SCALE, 196 * SCALE), fill="#f6fffc")
    rect(draw, (89, 194, 159, 204), 5, "#f6fffc")
    shield(draw, True)
    shield(draw, False)
    check = [(164 * SCALE, 165 * SCALE), (179 * SCALE, 180 * SCALE), (205 * SCALE, 150 * SCALE)]
    draw.line(check, fill="#086a60", width=10 * SCALE, joint="curve")
    for x, y in check:
        draw.ellipse((x - 5 * SCALE, y - 5 * SCALE, x + 5 * SCALE, y + 5 * SCALE), fill="#086a60")
    return image


def main():
    image = master()
    image.resize((512, 512), Image.Resampling.LANCZOS).save(ROOT / "desktop-layout-vault.png", optimize=True)
    # Write every requested frame explicitly; no library heuristics can omit sizes.
    blobs = []
    for size in SIZES:
        output = BytesIO()
        image.resize((size, size), Image.Resampling.LANCZOS).save(output, format="PNG", optimize=True)
        blobs.append(output.getvalue())
    offset = 6 + 16 * len(blobs)
    with (ROOT / "desktop-layout-vault.ico").open("wb") as handle:
        handle.write(struct.pack("<HHH", 0, 1, len(blobs)))
        for size, blob in zip(SIZES, blobs):
            handle.write(struct.pack("<BBBBHHII", 0 if size == 256 else size, 0 if size == 256 else size, 0, 0, 1, 32, len(blob), offset))
            offset += len(blob)
        for blob in blobs:
            handle.write(blob)
    # A compact contact sheet checks both dark and light taskbar appearances.
    preview = Image.new("RGB", (760, 190), "#f2f6f5")
    dark = Image.new("RGB", (760, 95), "#1c2b32")
    preview.paste(dark, (0, 95))
    d = ImageDraw.Draw(preview)
    x = 15
    for size in (16, 20, 24, 32, 40, 48, 64, 96, 128):
        display = image.resize((size, size), Image.Resampling.LANCZOS)
        for y in (0, 95):
            cy = y + 45
            # The larger frames are intentionally scaled for this sheet only.
            actual = min(size, 72)
            item = display.resize((actual, actual), Image.Resampling.LANCZOS)
            preview.paste(item, (x, cy - actual // 2), item)
        d.text((x, 77), str(size), fill="#35554f")
        x += max(45, min(size, 72) + 14)
    preview.save(ROOT / "icon-size-preview.png", optimize=True)
    loaded = Image.open(ROOT / "desktop-layout-vault.ico")
    assert loaded.ico.sizes() == {(size, size) for size in SIZES}
    for size in SIZES:
        frame = loaded.ico.getimage((size, size))
        assert frame.mode == "RGBA" and frame.getextrema()[3][0] == 0
    print("Generated SVG counterpart, 512px PNG, ICO frames: " + ", ".join(map(str, SIZES)))


if __name__ == "__main__":
    main()
