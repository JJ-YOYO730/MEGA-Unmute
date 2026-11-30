"""Rasterize the approved app artwork and produce the Windows icon assets.

Run with Pillow and Microsoft Edge installed:
    python tools/generate-app-icons.py
"""

from io import BytesIO
from pathlib import Path
import re
import struct
import os
import runpy
import subprocess
import tempfile

from PIL import Image, ImageDraw, ImageFont


ROOT = Path(__file__).resolve().parents[1]
ARTWORK = ROOT / "artifacts/design-mockups/icon-v3/overview.html"
RESOURCES = ROOT / "src/MeetingAudioAgent.App/Resources"
PREVIEW = ROOT / "artifacts/verification/0.25.0-b/icon-sizes.png"
APP_SIZES = (16, 20, 24, 32, 48, 64, 128, 256)
TRAY_SIZES = APP_SIZES[:4]
TRAY_STATES = (
    ("TrayNormal", None), ("TrayRecording", "dot-rec"), ("TrayAttention", "dot-att"),
)


def render():
    defs = re.search(r"<defs>.*?</defs>", ARTWORK.read_text(encoding="utf-8"), re.S)[0]
    cells, boxes = [], {}
    rows = [("AppIcon", None, "#fff", APP_SIZES)] + [(name + suffix, dot, ring, TRAY_SIZES)
        for suffix, ring in (("", "#fff"), ("Dark", "#202020")) for name, dot in TRAY_STATES]
    top = 0
    for name, dot, ring, sizes in rows:
        left, boxes[name] = 0, {}
        for size in sizes:
            master = "s16" if size < 32 else "s32" if size == 32 else "big"
            overlay = f'<use href="#{dot}"/>' if dot else ''
            cells.append(f'<svg x="{left}" y="{top}" width="{size}" height="{size}" style="--ring:{ring}"><use href="#{master}"/>{overlay}</svg>')
            boxes[name][size] = (left, top, left + size, top + size)
            left += size
        top += max(sizes)
    edge = Path(os.environ['ProgramFiles(x86)']) / 'Microsoft/Edge/Application/msedge.exe'
    with tempfile.TemporaryDirectory() as temp:
        html, png = Path(temp) / 'icons.html', Path(temp) / 'atlas.png'
        html.write_text('<style>*{margin:0}</style><svg width="800" height="512">' + defs + ''.join(cells) + '</svg>', encoding='utf-8')
        subprocess.run([edge, '--headless=new', '--disable-gpu', '--disable-background-networking', '--no-first-run', '--hide-scrollbars',
            '--window-size=800,650', '--force-device-scale-factor=1', '--default-background-color=00000000',
            f'--user-data-dir={temp}/profile', f'--screenshot={png}', html.as_uri()], check=True, timeout=45)
        with Image.open(png) as atlas:
            return {name: {size: atlas.crop(box).convert('RGBA') for size, box in frames.items()} for name, frames in boxes.items()}


def icon_payload(frame):
    buffer = BytesIO()
    if frame.width == 256:
        frame.save(buffer, "PNG")
        return buffer.getvalue()

    # The small frames use 32-bit DIBs for Windows shell and installer compatibility.
    # ICO stores an XOR color plane followed by a bottom-up, DWORD-aligned AND mask.
    frame.save(buffer, "DIB")
    dib = bytearray(buffer.getvalue())
    struct.pack_into("<i", dib, 8, frame.height * 2)
    mask = frame.getchannel("A").point([255] + [0] * 255, mode="1")
    packed_mask = mask.transpose(Image.Transpose.FLIP_TOP_BOTTOM).tobytes()
    row_bytes = (frame.width + 7) // 8
    row_padding = b"\0" * (-row_bytes % 4)
    for row in range(frame.height):
        start = row * row_bytes
        dib.extend(packed_mask[start : start + row_bytes] + row_padding)
    return bytes(dib)


def write_ico(path, images):
    index = bytearray(struct.pack("<HHH", 0, 1, len(images)))
    payloads = []
    offset = 6 + 16 * len(images)
    for size, frame in images.items():
        data = icon_payload(frame)
        index.extend(struct.pack("<BBBBHHII", size % 256, size % 256, 0, 0, 1, 32, len(data), offset))
        payloads.append(data)
        offset += len(data)
    path.write_bytes(index + b"".join(payloads))


def render_preview():
    canvas = Image.new("RGBA", (1366, 1536), "#F7F8FA")
    draw = ImageDraw.Draw(canvas)
    label = ImageFont.truetype("msyh.ttc", 14)
    with Image.open(RESOURCES / "AppIcon.ico") as app:
        for size, left, top in zip(APP_SIZES, (8, 80, 168, 272, 408, 608, 852, 172), (80, 80, 80, 80, 80, 304, 0, 512)):
            pixels = app.ico.getimage((size, size)).resize((size*4, size*4), Image.Resampling.NEAREST)
            canvas.alpha_composite(pixels, (left, top))
            draw.text((left+3, max(0, top-21)), f"{size} px × 4", font=label, fill="#1F2329")
    PREVIEW.parent.mkdir(parents=True, exist_ok=True)
    canvas.save(PREVIEW.with_stem('icon-sizes-full'))
    for index, name in enumerate(('icon-sizes', 'icon-sizes-2')):
        canvas.crop((0, 768*index, 1366, 768*(index+1))).save(PREVIEW.with_stem(name))


def main():
    assets = render()
    for name, images in assets.items():
        write_ico(RESOURCES / f"{name}.ico", images)
    assets['AppIcon'][32].save(RESOURCES / 'AppIconSidebar.png')
    assets['AppIcon'][48].save(RESOURCES / 'AppIconAbout.png')
    assets['AppIcon'][128].save(RESOURCES / 'AppIconBig.png')
    runpy.run_path(str(ROOT / 'tools/generate-pip-assets.py'))['installer_assets']()
    render_preview()


if __name__ == "__main__":
    main()
