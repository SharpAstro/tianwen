"""Cut one window, at 1:1, out of every column of a seeds_look "two" sheet and set the cuts side by side.
    python -I crop_cols.py <sheet.png> <out.png> <x> <y> <w> <h> [<columns, default 5>]
x, y are in the FIRST column's own pixels (the sheet's columns are equal widths)."""
import sys
from PIL import Image

src, out, x, y, w, h = sys.argv[1], sys.argv[2], *map(int, sys.argv[3:7])
n = int(sys.argv[7]) if len(sys.argv) > 7 else 5
im = Image.open(src)
cw = im.width // n
sheet = Image.new("RGB", (n * w + (n - 1) * 4, h), (40, 40, 40))
for i in range(n):
    sheet.paste(im.crop((i * cw + x, y, i * cw + x + w, y + h)), (i * (w + 4), 0))
sheet.save(out)
print(f"wrote {out} {sheet.size}, column width {cw}")
