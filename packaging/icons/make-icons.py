#!/usr/bin/env python3
"""Regenerate the Linux/macOS packaging icons from icon-source.png (the website's 512 px app icon).

    python3 packaging/icons/make-icons.py

Writes, next to this script:
  VortexLauncher.icns  macOS: vpk --icon for the .app bundle
  VortexLauncher.png   Linux: vpk --icon for the AppImage (512 px)

Windows (.ico), window/tray icons, and the web favicon live under src/Launcher.Desktop/Assets/
and src/Launcher.WebServer/wwwroot/ (managed by branding/brand-lock.json).

The outputs are committed so CI needs nothing but this repo; rerun this when the artwork changes.
Needs Pillow.
"""
from pathlib import Path

from PIL import Image

HERE = Path(__file__).resolve().parent

src = Image.open(HERE / "icon-source.png").convert("RGBA")
if src.size != (512, 512):
    raise SystemExit(f"icon-source.png is {src.size}, expected 512x512")

# macOS draws icons on a grid where the artwork is 824 of 1024 px with transparent margin; a
# full-bleed square looks oversized in the Dock next to everything else. Shrink onto that grid.
canvas = Image.new("RGBA", (512, 512), (0, 0, 0, 0))
body = round(512 * 824 / 1024)
canvas.alpha_composite(src.resize((body, body), Image.LANCZOS), ((512 - body) // 2,) * 2)
canvas.save(HERE / "VortexLauncher.icns")

src.save(HERE / "VortexLauncher.png", optimize=True)

for p in ("VortexLauncher.icns", "VortexLauncher.png"):
    print(p, (HERE / p).stat().st_size, "bytes")
