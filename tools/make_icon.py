"""Optional developer tool; requires Pillow. The generated icon is checked in as an asset."""
from pathlib import Path
from PIL import Image, ImageDraw, ImageFont

root = Path(__file__).resolve().parents[1]
destination = root / "src/Nox.Desktop/Assets"
image = Image.new("RGBA", (1024, 1024))
draw = ImageDraw.Draw(image)
draw.rounded_rectangle((24, 24, 1000, 1000), radius=210, fill="#101416")
font = ImageFont.truetype(str(destination / "Fonts/Manrope.ttf"), 720)
try:
    font.set_variation_by_name("ExtraBold")
except (ValueError, OSError):
    pass
draw.text((462, 482), "N", fill="#F5F2EB", font=font, anchor="mm")
for index in range(3):
    x = 660 + index * 64
    draw.line((x, 830, x + 72, 636), fill="#FF896C", width=27)
image = image.resize((256, 256), Image.Resampling.LANCZOS)
image.save(destination / "Nox.png")
image.save(destination / "Nox.ico", sizes=[(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)])
