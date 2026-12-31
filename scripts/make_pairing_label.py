"""Карточка/наклейка сопряжения Home Lab / Smart PC On Dongle для печати (QR + ручной код + инструкция).

Источник QR: pairing-qr.png в корне репозитория (payload MT:-24J0S0.038Y617P910, код 12863436235).
Выход: pairing-label.png в корне репозитория (900x1260) — для печати 90x126 мм или вставки в доки.
Запуск: python scripts\\make_pairing_label.py (нужны Pillow и системные шрифты Windows; при отсутствии Segoe UI/Arial используется встроенный шрифт).
"""
from __future__ import annotations

import os
import sys

from PIL import Image, ImageDraw, ImageFont

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
QR = os.path.join(ROOT, "pairing-qr.png")
OUT = os.path.join(ROOT, "pairing-label.png")
MANUAL_CODE = "12863436235"

W, H = 900, 1260
MARGIN = 44


def font(size: int, bold: bool = False) -> ImageFont.FreeTypeFont:
    candidates = [
        r"C:\Windows\Fonts\segoeuib.ttf" if bold else r"C:\Windows\Fonts\segoeui.ttf",
        r"C:\Windows\Fonts\arialbd.ttf" if bold else r"C:\Windows\Fonts\arial.ttf",
    ]
    for path in candidates:
        if os.path.exists(path):
            return ImageFont.truetype(path, size)
    return ImageFont.load_default()


def centered(draw: ImageDraw.ImageDraw, text: str, top: int, fnt: ImageFont.FreeTypeFont, fill=(20, 26, 38)) -> int:
    box = draw.textbbox((0, 0), text, font=fnt)
    w = box[2] - box[0]
    h = box[3] - box[1]
    draw.text(((W - w) / 2, top), text, font=fnt, fill=fill)
    return top + h


def main() -> int:
    if not os.path.exists(QR):
        print(f"QR not found: {QR}", file=sys.stderr)
        return 1

    img = Image.new("RGB", (W, H), (255, 255, 255))
    d = ImageDraw.Draw(img)

    # Рамка и шапка
    d.rounded_rectangle((14, 14, W - 14, H - 14), radius=22, outline=(36, 84, 160), width=3)
    y = MARGIN + 10
    y = centered(d, "Home Lab", y, font(58, bold=True), fill=(24, 62, 130))
    y += 6
    y = centered(d, "Smart PC On Dongle — удалённое включение и выключение ПК", y, font(27), fill=(70, 80, 96))
    y += 26

    # QR
    qr = Image.open(QR).convert("RGB")
    side = 600
    qr = qr.resize((side, side), Image.NEAREST)
    x = (W - side) // 2
    d.rectangle((x - 10, y - 10, x + side + 10, y + side + 10), fill=(255, 255, 255))
    img.paste(qr, (x, y))
    y += side + 22

    y = centered(d, "Добавьте устройство в «Дом с Алисой»", y, font(30, bold=True), fill=(20, 26, 38))
    y += 10
    y = centered(d, "«Дом с Алисой» → Устройства → Добавить → По QR-коду", y, font(24), fill=(70, 80, 96))
    y += 18
    y = centered(d, f"Ручной код: {MANUAL_CODE}", y, font(32, bold=True), fill=(20, 26, 38))
    y += 24

    # Разделитель и подсказка про режимы
    d.line((MARGIN + 40, y, W - MARGIN - 40, y), fill=(200, 208, 220), width=2)
    y += 18
    y = centered(d, "Внутри — три переключателя:", y, font(24), fill=(70, 80, 96))
    y += 4
    y = centered(d, "Гибернация · Сон · Выключение", y, font(28, bold=True), fill=(20, 26, 38))
    y += 6
    y = centered(d, "Включите нужный — он станет режимом кнопки «Выключить».", y, font(22), fill=(70, 80, 96))
    y += 16
    d.text((MARGIN + 14, H - MARGIN - 22), "Home Lab · Smart PC On Dongle", font=font(18), fill=(130, 138, 150))

    img.save(OUT, "PNG")
    print(f"saved {OUT} ({W}x{H})")
    return 0


if __name__ == "__main__":
    sys.exit(main())
