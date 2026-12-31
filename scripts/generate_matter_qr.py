"""Сгенерировать и проверить QR-код сопряжения Matter для Home Lab / Smart PC On Dongle."""

from __future__ import annotations

import argparse
from pathlib import Path

import segno

from matter_qr_payload import build_payload


# Home Lab / Smart PC On Dongle: VID 0xFFF1 (тестовый, CSA), PID 0x8001, дискриминатор 1443 (0x5A3),
# passcode 59371482 — собственные setup-параметры (не тестовые 0xF00/20202021).
# Старые значения (0.4.x): 3840/20202021 → MT:-24J042C00KA0648G00, код 34970112332.
DEFAULT_DATA = build_payload(0xFFF1, 0x8001, 1443, 59371482)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--data", default=DEFAULT_DATA, help="Matter QR payload")
    parser.add_argument(
        "--output",
        default="pairing-qr.png",
        help="путь PNG")
    args = parser.parse_args()

    output = Path(args.output)
    output.parent.mkdir(parents=True, exist_ok=True)

    qr = segno.make(
        args.data,
        error="m",
        micro=False,
        boost_error=False)
    qr.save(output, kind="png", scale=16, border=4, dark="black", light="white")
    print(f"QR сохранён: {output.resolve()}")
    print(f"Payload: {args.data}")
    print(f"Версия QR: {qr.version}, коррекция ошибок: {qr.error}, модулей: {qr.symbol_size(border=0)}")

    try:
        import zxingcpp
        from PIL import Image
    except ImportError:
        print("Проверка декодером пропущена: не установлены zxing-cpp/Pillow.")
        return 0

    barcodes = zxingcpp.read_barcodes(Image.open(output))
    decoded = [item.text for item in barcodes]
    print(f"Декодировано: {decoded}")
    if args.data not in decoded:
        raise SystemExit("ОШИБКА: QR-код не декодируется в исходный payload")
    print("Проверка пройдена: payload совпадает.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
