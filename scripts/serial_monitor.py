"""Простой монитор COM-порта для отладочных сообщений AlicePC.

Использует pyserial из tools/venv. Не поднимает DTR/RTS при открытии, чтобы
не сбрасывать плату в загрузчик. При пропадании порта ждёт его возвращения.
"""

from __future__ import annotations

import argparse
import sys
import time

import serial


def open_port(name: str, baud: int) -> serial.Serial:
    port = serial.Serial()
    port.port = name
    port.baudrate = baud
    port.timeout = 0.25
    port.dtr = False
    port.rts = False
    port.open()
    return port


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("port", help="например, COM15")
    parser.add_argument("baud", nargs="?", type=int, default=115200)
    parser.add_argument(
        "--reset",
        action="store_true",
        help="кратковременно сбросить плату через RTS после открытия порта")
    args = parser.parse_args()

    while True:
        try:
            port = open_port(args.port, args.baud)
        except (serial.SerialException, OSError) as error:
            print(f"[monitor] {args.port} недоступен: {error}", flush=True)
            time.sleep(0.5)
            continue

        print(f"[monitor] открыт {args.port} @ {args.baud}", flush=True)
        try:
            if args.reset:
                port.dtr = False
                port.rts = True
                time.sleep(0.1)
                port.rts = False
                time.sleep(0.1)
                print("[monitor] плата сброшена через RTS", flush=True)
                args.reset = False
            while True:
                raw = port.readline()
                if raw:
                    text = raw.decode("utf-8", errors="replace").rstrip("\r\n")
                    print(f"[{time.strftime('%H:%M:%S')}] {text}", flush=True)
        except KeyboardInterrupt:
            port.close()
            return 0
        except (serial.SerialException, OSError) as error:
            print(f"[monitor] порт пропал: {error}", flush=True)
        finally:
            if port.is_open:
                port.close()
        time.sleep(0.3)


if __name__ == "__main__":
    sys.exit(main())
