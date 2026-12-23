from PIL import Image, ImageDraw
S = 1024
img = Image.new("RGBA", (S, S), (0,0,0,0))
# diagonal gradient background inside rounded square
bg = Image.new("RGBA", (S, S))
px = bg.load()
for y in range(S):
    for x in range(S):
        t = (x + y) / (2.0 * (S - 1))
        r = int(24 + (10 - 24) * t)
        g = int(90 + (170 - 90) * t)
        b = int(200 + (235 - 200) * t)
        px[x, y] = (r, g, b, 255)
mask = Image.new("L", (S, S), 0)
ImageDraw.Draw(mask).rounded_rectangle([24, 24, S-24, S-24], radius=210, fill=255)
img.paste(bg, (0, 0), mask)

d = ImageDraw.Draw(img)
# subtle highlight
d.ellipse([120, 90, 640, 610], fill=(255, 255, 255, 26))
d.ellipse([520, 520, 950, 950], fill=(255, 255, 255, 18))

# cloud (white)
white = (255, 255, 255, 255)
def circ(cx, cy, r, color=white):
    d.ellipse([cx-r, cy-r, cx+r, cy+r], fill=color)
# cloud base
d.rounded_rectangle([230, 520, 800, 700], radius=90, fill=white)
circ(360, 500, 150)
circ(520, 430, 190)
circ(690, 520, 140)
d.rectangle([360, 500, 690, 640], fill=white)

# arrows inside cloud (blue)
blue = (18, 92, 175, 255)
# up arrow (left-center) and down arrow (right-center)
def arrow_up(cx, cy, w, h, color=blue):
    # vertical shaft
    d.rectangle([cx - w//4, cy - h//3, cx + w//4, cy + h//2], fill=color)
    d.polygon([(cx, cy - h//2), (cx - w//2, cy - h//8), (cx + w//2, cy - h//8)], fill=color)
def arrow_down(cx, cy, w, h, color=blue):
    d.rectangle([cx - w//4, cy - h//2, cx + w//4, cy + h//3], fill=color)
    d.polygon([(cx, cy + h//2), (cx - w//2, cy + h//8), (cx + w//2, cy + h//8)], fill=color)
arrow_up(430, 565, 120, 170)
arrow_down(600, 565, 120, 170)

img.resize((512, 512), Image.LANCZOS).save("icon-512.png")
# multi-size ico
img.save("icon.ico", sizes=[(16,16),(24,24),(32,32),(48,48),(64,64),(128,128),(256,256)])
print("ok")
