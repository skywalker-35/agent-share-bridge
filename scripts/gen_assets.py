# 生成 AgentShareBridge 的 MSIX 图标资产
# 深色圆角底 + 白色聊天气泡（内含三个点），气泡右侧叠一个蓝色 "AI" 胶囊
from PIL import Image, ImageDraw, ImageFont
import os

OUT = os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)),
                                    "..", "AgentShareBridge", "Assets"))
os.makedirs(OUT, exist_ok=True)

BG = (24, 26, 38, 255)        # 深色底
ACCENT = (59, 130, 246, 255)  # 蓝
WHITE = (245, 245, 247, 255)

FONT_PATH = r"C:\Windows\Fonts\msyhbd.ttc"


def rounded(draw, box, r, fill):
    draw.rounded_rectangle(box, radius=r, fill=fill)


def bubble(draw, cx, cy, w, h, scale):
    """以 (cx,cy) 为中心画聊天气泡"""
    x0, y0, x1, y1 = cx - w / 2, cy - h / 2, cx + w / 2, cy + h / 2
    rounded(draw, [x0, y0, x1, y1], h * 0.28, WHITE)
    # 小尾巴
    tw = w * 0.16
    draw.polygon([(x0 + w * 0.22, y1 - 2), (x0 + w * 0.22 + tw, y1 - 2),
                  (x0 + w * 0.16, y1 + h * 0.22)], fill=WHITE)
    # 三个点
    d = h * 0.14
    for i in range(3):
        px = cx + (i - 1) * w * 0.24
        draw.ellipse([px - d / 2, cy - d / 2, px + d / 2, cy + d / 2], fill=BG)
    # AI 胶囊
    cap_w, cap_h = w * 0.52, h * 0.42
    c0x, c0y = x1 - cap_w * 0.55, y0 - cap_h * 0.30
    rounded(draw, [c0x, c0y, c0x + cap_w, c0y + cap_h], cap_h / 2, ACCENT)
    try:
        font = ImageFont.truetype(FONT_PATH, int(cap_h * 0.52))
        draw.text((c0x + cap_w / 2, c0y + cap_h / 2), "AI", font=font,
                  fill=WHITE, anchor="mm")
    except Exception:
        pass


def make(size, fname, plated=True):
    """plated=True 生成带深色圆角底的磁贴图标；False 生成透明底 unplated 图标"""
    img = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    if plated:
        rounded(d, [0, 0, size, size], int(size * 0.14), BG)
        bw = size * 0.62
    else:
        bw = size * 0.92
    bubble(d, size / 2, size * 0.46, bw, bw * 0.66, size / 100)
    img.save(os.path.join(OUT, fname))
    print(fname, img.size)


def make_wide(w, h, fname):
    img = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    d.rectangle([0, 0, w, h], fill=BG)
    s = int(h * 0.72)
    bubble(d, w * 0.24, h * 0.44, s, s * 0.66, s / 100)
    try:
        font = ImageFont.truetype(FONT_PATH, int(h * 0.30))
        d.text((w * 0.44, h * 0.5), "转发到 AI Agent", font=font, fill=WHITE, anchor="lm")
    except Exception:
        pass
    img.save(os.path.join(OUT, fname))
    print(fname, img.size)


make(88, "Square44x44Logo.scale-200.png")
make(300, "Square150x150Logo.scale-200.png")
make(24, "Square44x44Logo.targetsize-24_altform-unplated.png", plated=False)
make(32, "Square44x44Logo.targetsize-32_altform-unplated.png", plated=False)
make(48, "Square44x44Logo.targetsize-48_altform-unplated.png", plated=False)
make(256, "Square44x44Logo.targetsize-256_altform-unplated.png", plated=False)
make_wide(620, 300, "Wide310x150Logo.scale-200.png")
make_wide(1240, 600, "SplashScreen.scale-200.png")
print("done")
