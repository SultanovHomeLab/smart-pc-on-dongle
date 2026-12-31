#!/usr/bin/env python3
"""Прослушивание Wake-on-LAN magic packet на ПК (для проверки донгла AlicePC).

Пример:
  tools\\venv\\Scripts\\python.exe scripts\\wol_listen.py --seconds 30 --out output\\wol_capture.log

Слушает UDP-порты 7 и 9 на 0.0.0.0, печатает источник и MAC из magic packet
(6 x 0xFF + 16 x MAC). Не требует прав администратора.
"""
import argparse
import selectors
import socket
import sys
import time
from datetime import datetime


def parse_magic(data: bytes):
    """Вернуть MAC из magic packet или None."""
    if len(data) < 102:
        return None
    for off in range(0, len(data) - 102 + 1):
        if data[off:off + 6] != b"\xff" * 6:
            continue
        mac = data[off + 6:off + 12]
        if mac == b"\x00" * 6:
            continue
        if all(data[off + 6 + i * 6:off + 12 + i * 6] == mac for i in range(16)):
            return mac
    return None


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--ports", default="9,7", help="UDP-порты через запятую (по умолчанию 9,7)")
    ap.add_argument("--seconds", type=float, default=30.0, help="сколько секунд слушать (0 = бесконечно)")
    ap.add_argument("--out", default="", help="файл для записи событий")
    args = ap.parse_args()

    ports = [int(p) for p in args.ports.split(",") if p.strip()]
    sel = selectors.DefaultSelector()
    socks = []
    for port in ports:
        s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        try:
            s.bind(("0.0.0.0", port))
        except OSError as e:
            print(f"[!] не удалось занять UDP {port}: {e}")
            s.close()
            continue
        s.setblocking(False)
        socks.append(s)
        sel.register(s, selectors.EVENT_READ, port)

    if not socks:
        print("Нет доступных портов для прослушивания")
        return 2

    out = open(args.out, "w", encoding="utf-8") if args.out else None
    start = time.monotonic()
    print(f"[wol] слушаю UDP {ports}, таймаут {args.seconds:g} с")
    seen = 0
    try:
        while True:
            if args.seconds and time.monotonic() - start >= args.seconds:
                break
            for key, _ in sel.select(timeout=0.5):
                port = key.data
                s = key.fileobj
                try:
                    data, addr = s.recvfrom(4096)
                except OSError:
                    continue
                now = datetime.now().strftime("%H:%M:%S.%f")[:-3]
                mac = parse_magic(data)
                if mac:
                    seen += 1
                    mac_s = ":".join(f"{b:02X}" for b in mac)
                    line = (f"[{now}] WOL magic packet: {len(data)} B from {addr[0]}:{addr[1]} "
                            f"-> port {port}, target MAC {mac_s}")
                else:
                    line = (f"[{now}] UDP {len(data)} B from {addr[0]}:{addr[1]} -> port {port} "
                            f"(не magic packet: {data[:16].hex()})")
                print(line)
                if out:
                    out.write(line + "\n")
                    out.flush()
            if not socks:
                break
    except KeyboardInterrupt:
        pass
    finally:
        if out:
            out.close()
        for s in socks:
            try:
                s.close()
            except OSError:
                pass
    print(f"[wol] magic packet получено: {seen}")
    return 0 if seen else 1


if __name__ == "__main__":
    sys.exit(main())
