#!/usr/bin/env python3
"""Regenerate the launcher's packaging icons from icon-source.png (the website's 512 px app icon).

    python3 packaging/icons/make-icons.py

Writes, next to this script:
  VortexLauncher.ico   Windows: the exe's ApplicationIcon and vpk --icon (Setup.exe, shortcuts)
  VortexLauncher.icns  macOS: vpk --icon for the .app bundle
  VortexLauncher.png   Linux: vpk --icon for the AppImage (512 px)
and src/Launcher.Desktop/Assets/window-icon.png, the title-bar / taskbar icon on Linux and macOS
(Windows takes the exe's .ico).

The outputs are committed so CI needs nothing but this repo; rerun this when the artwork changes.
Needs Pillow.
"""
from pathlib import Path

from PIL import Image

HERE = Path(__file__).resolve().parent
ASSETS = HERE.parent.parent / "src" / "Launcher.Desktop" / "Assets"

src = Image.open(HERE / "icon-source.png").convert("RGBA")
if src.size != (512, 512):
    raise SystemExit(f"icon-source.png is {src.size}, expected 512x512")


def sized(px: int) -> Image.Image:
    return src.resize((px, px), Image.LANCZOS)


# Windows picks the closest size per context (16 title bar, 32/48 Explorer, 256 large tiles).
sized(256).save(HERE / "VortexLauncher.ico",
                sizes=[(s, s) for s in (16, 20, 24, 32, 40, 48, 64, 128, 256)])

# macOS draws icons on a grid where the artwork is 824 of 1024 px with transparent margin; a
# full-bleed square looks oversized in the Dock next to everything else. Shrink onto that grid.
canvas = Image.new("RGBA", (512, 512), (0, 0, 0, 0))
body = round(512 * 824 / 1024)
canvas.alpha_composite(src.resize((body, body), Image.LANCZOS), ((512 - body) // 2,) * 2)
canvas.save(HERE / "VortexLauncher.icns")

src.save(HERE / "VortexLauncher.png", optimize=True)
sized(128).save(ASSETS / "window-icon.png", optimize=True)

for p in ("VortexLauncher.ico", "VortexLauncher.icns", "VortexLauncher.png"):
    print(p, (HERE / p).stat().st_size, "bytes")
print("window-icon.png", (ASSETS / "window-icon.png").stat().st_size, "bytes")
