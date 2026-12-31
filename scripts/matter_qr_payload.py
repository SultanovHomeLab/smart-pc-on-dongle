"""Собрать Matter QR payload из параметров и базовых 38 кодировок.

Алгоритм повторяет connectedhomeip: base38 по 3 байта -> 5 символов,
последние 2 байта -> 4 символа. Поля упакованы LSB-first:
version(3), vendorID(16), productID(16), commissioningFlow(2),
rendezvous(8), discriminator(12), passcode(27), padding(4).
"""

from __future__ import annotations

import argparse

CODES = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ-."
RENDEZVOUS_BLE = 2  # RendezvousInformationFlag::kBLE
SHORT_DISCRIMINATOR_LIMIT = 4096
PASSCODE_MIN = 1
PASSCODE_MAX = 99999998


def base38_encode(data: bytes) -> str:
    out: list[str] = []
    index = 0
    while index < len(data):
        chunk = data[index : index + 3]
        index += len(chunk)
        value = int.from_bytes(chunk, "little")
        chars = 5 if len(chunk) == 3 else 4
        for _ in range(chars):
            out.append(CODES[value % 38])
            value //= 38
    return "".join(out)


def build_payload(
    vendor_id: int,
    product_id: int,
    discriminator: int,
    passcode: int,
    commissioning_flow: int = 0,
    rendezvous: int = RENDEZVOUS_BLE) -> str:
    if not 0 < vendor_id < 0xFFFE:
        raise ValueError("vendor id вне диапазона")
    if not 0 < product_id < 0xFFFE:
        raise ValueError("product id вне диапазона")
    if not 0 <= discriminator < SHORT_DISCRIMINATOR_LIMIT:
        raise ValueError("нужен длинный дискриминатор 0..4095")
    if not PASSCODE_MIN <= passcode <= PASSCODE_MAX:
        raise ValueError("passcode вне диапазона Matter")

    fields = [
        (0, 3),  # version
        (vendor_id, 16),
        (product_id, 16),
        (commissioning_flow, 2),
        (rendezvous, 8),
        (discriminator, 12),
        (passcode, 27),
        (0, 4),  # padding
    ]
    bits = 0
    offset = 0
    for value, width in fields:
        if not 0 <= value < (1 << width):
            raise ValueError(f"значение {value} не помещается в {width} бит")
        bits |= value << offset
        offset += width
    total_bytes = (offset + 7) // 8
    return "MT:" + base38_encode(bits.to_bytes(total_bytes, "little"))


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--vendor-id", type=lambda x: int(x, 0), default=0xFFF1)
    parser.add_argument("--product-id", type=lambda x: int(x, 0), default=0x8001)
    parser.add_argument("--discriminator", type=lambda x: int(x, 0), default=1443)
    parser.add_argument("--passcode", type=lambda x: int(x, 0), default=59371482)
    parser.add_argument("--flow", type=lambda x: int(x, 0), default=0)
    parser.add_argument("--rendezvous", type=lambda x: int(x, 0), default=RENDEZVOUS_BLE)
    args = parser.parse_args()
    print(
        build_payload(
            args.vendor_id,
            args.product_id,
            args.discriminator,
            args.passcode,
            args.flow,
            args.rendezvous)
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
