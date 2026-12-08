# Generates assets/blurt.ico (gradient rounded square with sound bars). Run: python scripts/make_icon.py
from PIL import Image, ImageDraw
import os
S = 1024
img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
grad = Image.new("RGBA", (S, S))
px = grad.load()
for y in range(S):
    for x in range(S):
        t = (x + y) / (2 * S)
        px[x, y] = (int(124 + (56 - 124) * t), int(92 + (189 - 92) * t), int(255 + (248 - 255) * t), 255)
mask = Image.new("L", (S, S), 0)
ImageDraw.Draw(mask).rounded_rectangle((40, 40, S - 40, S - 40), radius=230, fill=255)
img.paste(grad, (0, 0), mask)
d = ImageDraw.Draw(img)
bars = [0.30, 0.58, 0.86, 0.58, 0.30]
w, gap = 104, 52
x0 = (S - (len(bars) * w + (len(bars) - 1) * gap)) // 2
for i, h in enumerate(bars):
    bh = int((S - 300) * h)
    x = x0 + i * (w + gap)
    d.rounded_rectangle((x, (S - bh) // 2, x + w, (S + bh) // 2), radius=w // 2, fill=(255, 255, 255, 255))
out = os.path.join(os.path.dirname(__file__), "..", "assets", "blurt.ico")
img.save(out, sizes=[(16, 16), (20, 20), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)])
img.resize((256, 256), Image.LANCZOS).save(os.path.join(os.path.dirname(out), "blurt.png"))
