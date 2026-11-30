"""Render the Pip SVGs, companion avatars and NSIS artwork from local assets.

Run with Pillow, Playwright and Microsoft Edge available:
    python tools/generate-pip-assets.py
"""

from base64 import b64encode
from html import escape
from io import BytesIO
import os
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont


ROOT = Path(__file__).resolve().parents[1]
RESOURCES = ROOT / "src/MeetingAudioAgent.App/Resources"
PIP = RESOURCES / "Pip"
INSTALLER = ROOT / "packaging/branding"
PREVIEW = ROOT / "artifacts/verification/0.18.0/pip-poses.png"
BLUE, NAVY, CORAL, PEACH, YELLOW = "#3293FF", "#0F2747", "#FF7A59", "#FFF0E6", "#FFD54A"
FONT_DIR = Path(os.environ["WINDIR"]) / "Fonts"


def stroke(path, color, width):
    return (f'<path d="{path}" fill="none" stroke="{color}" stroke-width="{width}" '
            'stroke-linecap="round" stroke-linejoin="round"/>')


def head(eyes, mouth, angle=0, rest=False):
    left, right, pupil_y = eyes
    if rest:
        headset = (
            # resting: headset taken off and hung around the neck below the head
            stroke("M70 176 Q126 206 182 176", CORAL, 9)
            + f'<rect x="58" y="160" width="22" height="32" rx="10" fill="{CORAL}"/>'
            + f'<rect x="172" y="160" width="22" height="32" rx="10" fill="{CORAL}"/>'
        )
        face = (f'<circle cx="{left}" cy="{pupil_y}" r="5.4" fill="{NAVY}"/>'
                f'<circle cx="{right}" cy="{pupil_y}" r="5.4" fill="{NAVY}"/>')
    else:
        headset = (
            # icon-v3 wearing structure: band hugs the outside of the head, cups cover both sides.
            stroke("M60 124 A66 66 0 0 1 192 124", CORAL, 9)
            + f'<rect x="51" y="102" width="26" height="42" rx="12" fill="{CORAL}"/>'
            + f'<rect x="175" y="102" width="26" height="42" rx="12" fill="{CORAL}"/>'
            + stroke("M62 142 Q70 160 98 160", CORAL, 4.5)
            + f'<circle cx="99" cy="160" r="4.5" fill="{CORAL}"/>'
        )
        face = (f'<circle cx="105" cy="117" r="10" fill="white"/>'
                f'<circle cx="147" cy="117" r="10" fill="white"/>'
                f'<circle cx="{left}" cy="{pupil_y}" r="5.5" fill="{NAVY}"/>'
                f'<circle cx="{right}" cy="{pupil_y}" r="5.5" fill="{NAVY}"/>')
    rx, ry = mouth
    return (f'<g transform="rotate({angle} 126 124)">'
            f'<circle cx="126" cy="124" r="61" fill="{BLUE}"/>'
            + headset + face + f'<ellipse cx="126" cy="144" rx="{rx}" ry="{ry}" fill="{NAVY}"/></g>')


def laptop():
    return ('<rect x="66" y="174" width="124" height="53" rx="8" fill="#183761"/>'
            '<rect x="61" y="225" width="134" height="7" rx="3.5" fill="#0F2747"/>'
            f'<circle cx="128" cy="200" r="6" fill="{BLUE}"/>'
            f'<rect x="77" y="185" width="21" height="13" rx="4" fill="{CORAL}" transform="rotate(-10 87 191)"/>'
            f'<circle cx="171" cy="213" r="8" fill="{YELLOW}"/>'
            + stroke("M167 213 l3 3 5 -6", NAVY, 2.5))


def notepad():
    return ('<rect x="72" y="176" width="109" height="56" rx="8" fill="white" stroke="#B8CDE8" stroke-width="2"/>'
            + stroke("M85 189 H136", BLUE, 4)
            + stroke("M85 201 H165 M85 214 H148", "#B8CDE8", 3))


def pencil():
    return ('<g transform="rotate(33 166 202)">'
            f'<rect x="161" y="172" width="10" height="34" rx="3" fill="{YELLOW}"/>'
            f'<path d="M161 204 H171 L166 214Z" fill="{NAVY}"/>'
            f'<rect x="161" y="168" width="10" height="7" rx="2.5" fill="{CORAL}"/></g>')


def cup():
    return (stroke("M217 177 H222 A7 7 0 0 1 222 191 H217", "#7090B4", 3.5)
            + '<path d="M190 173 H219 V192 Q219 202 209 202 H200 Q190 202 190 192Z" '
              'fill="white" stroke="#7090B4" stroke-width="2.5"/>'
            + stroke("M198 165 q-4 -6 0 -11 M208 165 q-4 -6 0 -11", "#7090B4", 2.5)
            + f'<path d="M185 180 Q187 176 191 176 V186 Q188 186 185 184Z" fill="{BLUE}"/>')


def bubble(mark):
    shape = '<path d="M173 51 A22 22 0 1 1 185 59 L171 66Z" fill="white"/>'
    if mark == "question":
        return (shape + stroke("M181 36 C181 27 197 26 197 35 C197 40 189 40 189 45", CORAL, 4.5)
                + f'<circle cx="189" cy="51" r="2.7" fill="{CORAL}"/>')
    return shape + f'<g fill="{CORAL}"><circle cx="181" cy="39" r="2.8"/>' \
        '<circle cx="190" cy="39" r="2.8"/><circle cx="199" cy="39" r="2.8"/></g>'


def bell():
    return ('<path d="M200 66 C200 61 199 48 209 47 C219 48 218 61 218 66 L222 71 H196Z" '
            f'fill="{YELLOW}" stroke="#85611D" stroke-width="2" stroke-linejoin="round"/>'
            '<circle cx="209" cy="75" r="4" fill="#85611D"/>'
            + stroke("M192 48 l-5 -5 M226 48 l5 -5", CORAL, 3.5))


def pose_parts():
    talking = head((106, 148, 118), (10.5, 8.5))
    listening = head((101, 143, 117), (6.5, 5.5))
    note = head((106, 148, 122), (5.5, 4.5), 5)
    resting = head((106, 146, 124), (6, 4.5), rest=True)
    asking = head((104, 146, 118), (6, 6), -9)
    reminding = head((105, 147, 115), (9, 7))
    waves = stroke("M41 101 Q33 115 41 129 M30 93 Q18 115 30 137", CORAL, 5)
    return {
        "talk": ("讲话", "关于、首次启动",
                 stroke("M82 139 L48 78 M172 139 L207 78", BLUE, 16) + talking + laptop() + bubble("talk"), talking),
        "listen": ("倾听", "录音状态",
                   stroke("M82 139 L73 176 M172 139 L184 176", BLUE, 16) + listening + laptop() + waves,
                   listening + f'<g transform="translate(30 39) scale(.66)">{waves}</g>'),
        "note": ("记录", "会后小结",
                 stroke("M86 145 L96 195 M164 146 L161 198", BLUE, 16) + note + notepad() + pencil(),
                 note + f'<g transform="translate(106 111) scale(.35)">{notepad()}{pencil()}</g>'),
        "rest": ("休息", "下班收尾",
                 stroke("M84 143 C74 158 74 174 94 185 M166 144 C180 151 169 175 190 179", BLUE, 16)
                 + resting + cup(), resting),
        "question": ("疑问", "确认跟进",
                     stroke("M87 140 Q64 139 64 105 M168 142 L184 176", BLUE, 16) + asking + laptop() + bubble("question"),
                     asking + f'<g transform="translate(52 35) scale(.66)">{bubble("question")}</g>'),
        "remind": ("提醒", "到期提醒",
                   stroke("M84 140 L73 177 M171 137 L209 81", BLUE, 16) + reminding + laptop() + bell(),
                   reminding + f'<g transform="translate(48 35) scale(.64)">{bell()}</g>'),
    }


def svg(content, view_box, label):
    return (f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="{view_box}" role="img">'
            f'<title>Pip · {escape(label)}</title>{content}</svg>\n')


def render_avatars(page, poses):
    PIP.mkdir(parents=True, exist_ok=True)
    for key, (label, _, whole, avatar) in poses.items():
        tile = f'<rect width="256" height="256" rx="53" fill="{PEACH}"/>'
        (PIP / f"{key}.svg").write_text(svg(tile + whole, "0 0 256 256", label), encoding="utf-8")
        circle = '<circle cx="128" cy="124" r="88"/>'
        avatar_content = (f'<defs><clipPath id="crop">{circle}</clipPath></defs>'
                          f'<g clip-path="url(#crop)"><rect x="40" y="36" width="176" height="176" fill="{PEACH}"/>'
                          f'{avatar}</g>')
        avatar_svg = svg(avatar_content, "40 36 176 176", label)
        (PIP / f"{key}-avatar.svg").write_text(avatar_svg, encoding="utf-8")
        page.set_content("<style>html,body{margin:0}svg{display:block;width:512px;height:512px}</style>" + avatar_svg)
        with Image.open(BytesIO(page.locator("svg").screenshot(omit_background=True))) as img:
            for size in (40, 28):
                img.resize((size, size), Image.Resampling.LANCZOS).save(PIP / f"{key}-{size}.png")


def proof(page, poses):
    PREVIEW.parent.mkdir(parents=True, exist_ok=True)
    html = """<meta charset="utf-8"><style>
      *{box-sizing:border-box}body{margin:0;padding:30px 36px;background:#F2F3F7;color:#172C48;
        font:14px/1.5 'Segoe UI','Microsoft YaHei UI',sans-serif}
      h1{margin:0 0 18px;font-size:21px}.set{display:grid;grid-template-columns:repeat(3,1fr);gap:16px}
      article{background:#fff;border:1px solid #E0E4EA;border-radius:15px;padding:15px;display:flex;gap:16px;align-items:center}
      article>svg{width:126px;height:126px;display:block;flex:none}b{font-size:16px}p{margin:4px 0 12px;color:#526278}
      .avatars{display:flex;gap:9px;align-items:center}.sample{display:flex;gap:4px;align-items:center;color:#526278;font-size:12px}
      img{display:block}
    </style><h1>Unmute · Pip</h1><div class="set">"""
    for key, (label, surface, _, _) in poses.items():
        tile = (PIP / f"{key}.svg").read_text(encoding="utf-8")
        html += f"<article>{tile}<div><b>{label}</b><p>{surface}</p><div class='avatars'>"
        for size in (40, 28):
            encoded = b64encode((PIP / f"{key}-{size}.png").read_bytes()).decode("ascii")
            html += (f"<span class='sample'><img src='data:image/png;base64,{encoded}' alt='' "
                     f"width='{size}' height='{size}'>{size}px</span>")
        html += "</div></div></article>"
    page.set_viewport_size({"width": 1180, "height": 444})
    page.set_content(html + "</div>")
    page.screenshot(path=str(PREVIEW))


def installer_assets():
    INSTALLER.mkdir(parents=True, exist_ok=True)
    scale = 4
    with Image.open(RESOURCES / "AppIcon.ico") as icon:
        mark = icon.ico.getimage((256, 256)).convert("RGBA")
    for name, width, height, icon_size, icon_xy, title_xy, font_size, anchor in (
        ("welcome", 164, 314, 108, (28, 89), (82, 220), 25, "mm"),
        ("header", 150, 57, 32, (20, 12), (64, 29), 19, "lm"),
    ):
        image = Image.new("RGBA", (width * scale, height * scale), "#FFFFFF")
        if icon_size == 32:
            with Image.open(RESOURCES / "AppIconSidebar.png") as small: mark = small.copy()
        resized = mark.resize((icon_size * scale, icon_size * scale), Image.Resampling.LANCZOS)
        image.alpha_composite(resized, tuple(value * scale for value in icon_xy))
        font = ImageFont.truetype(str(FONT_DIR / "segoeuib.ttf"), font_size * scale)
        ImageDraw.Draw(image).text(tuple(value * scale for value in title_xy), "Unmute", font=font, fill=NAVY, anchor=anchor)
        image.convert("RGB").resize((width, height), Image.Resampling.LANCZOS).save(INSTALLER / f"{name}.bmp")


def main():
    from playwright.sync_api import sync_playwright
    poses = pose_parts()
    with sync_playwright() as playwright:
        browser = playwright.chromium.launch(channel="msedge", args=["--disable-background-networking"])
        page = browser.new_page(viewport={"width": 512, "height": 512})
        render_avatars(page, poses)
        proof(page, poses)
        browser.close()
    installer_assets()


if __name__ == "__main__":
    main()
