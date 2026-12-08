"""Builds every app icon from assets/logo-source.png (run: python assets/make_icons.py).

Outputs
  assets/logo.png, assets/logo-256.png      transparent rounded logo (README, guide page)
  relay/public/logo.png, favicon.png        guide page
  windows/app.ico                           exe / window icon (16-256 px)
  windows/logo-64.png                       embedded in the exe for the tray icon
  android/res/drawable-nodpi/ic_fg.png      adaptive launcher icon foreground (full bleed)
"""
import io, math, os, struct
from PIL import Image, ImageDraw

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
P = lambda *a: os.path.join(ROOT, *a)

src = Image.open(P('assets', 'logo-source.png')).convert('RGB')
W, H = src.size
px = src.load()

# the artwork is a rounded square on white: find its edges and corner radius
def dark(p): return sum(p) < 600
mid = H // 2
xs = [x for x in range(W) if dark(px[x, mid])]
ys = [y for y in range(H) if dark(px[W // 2, y])]
L, R, T, B = xs[0], xs[-1] + 1, ys[0], ys[-1] + 1
side = R - L
inset = next(x for x in range(W) if dark(px[x, T + 2])) - L
# solve r - sqrt(r^2 - (r-2)^2) = inset for r
b_ = 2 * inset + 4
r = (b_ + math.sqrt(b_ * b_ - 4 * (inset * inset + 4))) / 2 if inset > 2 else side * 0.2
r = max(10, min(side / 2, r))
# trim a few pixels so no white anti-aliasing from the original background remains
TRIM = 4
L, T, R, B = L + TRIM, T + TRIM, R - TRIM, B - TRIM
side = R - L
r = r - TRIM
sq = src.crop((L, T, R, B))
n = side

def rounded_mask(size, radius, scale=4):
    m = Image.new('L', (size * scale, size * scale), 0)
    ImageDraw.Draw(m).rounded_rectangle((0, 0, size * scale - 1, size * scale - 1), radius=radius * scale, fill=255)
    return m.resize((size, size), Image.LANCZOS)

# 1) transparent logo
logo = sq.convert('RGBA')
logo.putalpha(rounded_mask(n, r))
def save_logo(path, size):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    logo.resize((size, size), Image.LANCZOS).save(path, optimize=True)

save_logo(P('assets', 'logo.png'), 512)
save_logo(P('assets', 'logo-256.png'), 256)
save_logo(P('relay', 'public', 'logo.png'), 168)
save_logo(P('relay', 'public', 'favicon.png'), 32)
save_logo(P('windows', 'logo-64.png'), 64)

# 2) Windows .ico (PNG entries)
sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
blobs = []
for s in sizes:
    b = io.BytesIO(); logo.resize((s, s), Image.LANCZOS).save(b, 'PNG'); blobs.append(b.getvalue())
with open(P('windows', 'app.ico'), 'wb') as f:
    f.write(struct.pack('<HHH', 0, 1, len(sizes)))
    off = 6 + 16 * len(sizes)
    for s, b in zip(sizes, blobs):
        d = 0 if s >= 256 else s
        f.write(struct.pack('<BBBBHHII', d, d, 0, 0, 1, 32, len(b), off)); off += len(b)
    for b in blobs: f.write(b)

# 3) Android adaptive icon foreground: the square, with its rounded corners filled in by continuing the
#    nearby colours, extended outward so any launcher mask shows the artwork without seams.
full = sq.copy(); fp = full.load(); sp = sq.load()
for y in range(n):
    for x in range(n):
        cx = r if x < r else (n - 1 - r if x > n - 1 - r else None)
        cy = r if y < r else (n - 1 - r if y > n - 1 - r else None)
        if cx is None or cy is None: continue
        dx, dy = x - cx, y - cy; d = math.hypot(dx, dy)
        if d > r - 3:
            k = (r - 4) / d
            fp[x, y] = sp[int(cx + dx * k), int(cy + dy * k)]
# the artwork's square fills 76 of the 108 dp canvas (the visible part is the middle 72 dp)
C = int(round(n * 108 / 76))
pad = (C - n) // 2
canvas = Image.new('RGB', (C, C))
canvas.paste(full, (pad, pad))
cp = canvas.load(); fl = full.load()
for y in range(C):
    for x in range(C):
        if pad <= x < pad + n and pad <= y < pad + n: continue
        cp[x, y] = fl[min(n - 4, max(3, x - pad)), min(n - 4, max(3, y - pad))]
os.makedirs(P('android', 'res', 'drawable-nodpi'), exist_ok=True)
canvas.resize((432, 432), Image.LANCZOS).save(P('android', 'res', 'drawable-nodpi', 'ic_fg.png'), optimize=True)
print('square', L, T, side, 'radius', round(r, 1), 'android canvas', C)
