# Generates the MSFS Cursor Keeper application icon: an airplane outline (top view)
# with a classic mouse-cursor arrow overlaid as a badge. Transparent background.
# Small sizes (16/24/32) use a "thick" variant: heavier contour, larger cursor.
# Outputs: icon.ico (16..256 px) and icon-preview.png (sizes on light/dark backgrounds).
from PIL import Image, ImageDraw

# airplane, top view, nose up; right half, x/y normalized 0..1 (mirrored around x=0.5)
PLANE_RIGHT = [
    (0.500, 0.073),   # nose tip
    (0.512, 0.135),   # cockpit side
    (0.5205, 0.371),  # fuselage at wing root, leading edge
    (0.762, 0.469),   # wingtip, leading edge
    (0.7345, 0.502),  # wingtip, trailing edge
    (0.5205, 0.4785), # fuselage at wing root, trailing edge
    (0.5145, 0.630),  # fuselage at stabilizer root
    (0.6495, 0.699),  # stabilizer tip, leading edge
    (0.635, 0.7225),  # stabilizer tip, trailing edge
    (0.514, 0.664),   # fuselage behind stabilizer
    (0.506, 0.792),   # fuselage tail
    (0.500, 0.810),   # tail center bottom
]

ARROW = [  # classic cursor arrow, local units (~13.5 x 20.3)
    (0.0, 0.0), (0.0, 17.5), (4.6, 13.2), (7.5, 20.3),
    (10.7, 18.9), (8.0, 11.9), (13.5, 11.9),
]

FILL = (212, 230, 247, 165)
STROKE = (50, 95, 158, 255)
CURSOR_DARK = (20, 32, 50, 255)


def plane_polygon():
    right = PLANE_RIGHT
    left = [(1.0 - x, y) for (x, y) in reversed(right[1:-1])]
    pts = right + left
    return pts + [pts[0]]


PLANE = plane_polygon()


def scaled(pts, factor, center):
    return [(cx + (x - cx) * factor, cy + (y - cy) * factor) for (x, y) in pts for (cx, cy) in [center]]


def make(size, variant='normal'):
    img = Image.new('RGBA', (size, size), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    px = [(x * size, y * size) for (x, y) in PLANE]

    if variant == 'thick':
        stroke_w = max(1, round(size * 0.085))
        cursor_h = 0.40
        border_w = max(1, round(size * 0.06))
    else:
        stroke_w = max(1, round(size * 0.040))
        cursor_h = 0.32
        border_w = max(1, round(size * 0.046))

    d.polygon(px, fill=FILL)
    d.line(px, fill=STROKE, width=stroke_w, joint='curve')

    scale = cursor_h * size / 20.3
    ox, oy = 0.547 * size, 0.575 * size
    arrow = [(ox + x * scale, oy + y * scale) for (x, y) in ARROW]
    # classic cursor: dark arrow with a white outline ring around it
    d.polygon(arrow, fill=CURSOR_DARK)
    d.line(arrow + [arrow[0]], fill=(255, 255, 255, 255), width=border_w, joint='curve')
    return img


sizes_all = [256, 128, 64, 48, 32, 24, 16]
frames = [make(s, 'thick' if s <= 32 else 'normal') for s in sizes_all]
main = make(2048, 'normal')
main.save('icon.ico', format='ICO', sizes=[(s, s) for s in sizes_all], append_images=frames)

# preview: light and dark background rows, biggest to smallest
preview_sizes = [256, 48, 32, 16]
pad = 12
row_h = 256 + pad * 2
sheet = Image.new('RGB', (sum(preview_sizes) + pad * (len(preview_sizes) + 1), row_h * 2 + pad * 3), (255, 255, 255))
for row, bg in enumerate([(200, 205, 212), (45, 48, 54)]):
    y = pad + row * (row_h + pad)
    x = pad
    for s in preview_sizes:
        icon = make(s, 'thick' if s <= 32 else 'normal')
        tile = Image.new('RGB', (s + pad * 2, row_h), bg)
        tile.paste(icon, (pad, (row_h - s) // 2), icon)
        sheet.paste(tile, (x, y))
        x += s + pad * 2 + pad // 2
sheet.save('icon-preview.png')
print('saved icon.ico and icon-preview.png')
