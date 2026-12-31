"""Отправить одну строку в COM-порт AlicePC и показать ответ платы."""

from __future__ import annotations

import argparse
import sys
import time

import serial


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("port", help="например, COM15")
    parser.add_argument("command", nargs="+", help="например, STATE ON")
    parser.add_argument("--baud", type=int, default=115200)
    parser.add_argument("--read", type=float, default=1.5)
    args = parser.parse_args()

    port = serial.Serial()
    port.port = args.port
    port.baudrate = args.baud
    port.timeout = 0.2
    port.dtr = False
    port.rts = False
    port.open()
    try:
        line = " ".join(args.command)
        port.write((line + "\n").encode("ascii"))
        port.flush()
        print(f"[send] {line}", flush=True)
        deadline = time.monotonic() + args.read
        while time.monotonic() < deadline:
            raw = port.readline()
            if raw:
                print(f"[{time.strftime('%H:%M:%S')}] "
                      f"{raw.decode('utf-8', errors='replace').rstrip()}", flush=True)
    finally:
        port.close()
    return 0


if __name__ == "__main__":
    sys.exit(main())
