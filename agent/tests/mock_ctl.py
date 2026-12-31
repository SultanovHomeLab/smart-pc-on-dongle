#!/usr/bin/env python3
"""
AlicePC mock dongle control client — DEVELOPMENT/TEST ONLY.

Usage: python mock_ctl.py [--host 127.0.0.1] [--port 45679] <COMMAND> [args...]
Examples:
  python mock_ctl.py STATUS
  python mock_ctl.py SELECT 6
  python mock_ctl.py MAIN_OFF 6
  python mock_ctl.py DROP
  python mock_ctl.py FACTORY_RESET
  python mock_ctl.py NOISE
  python mock_ctl.py QUIT
"""
from __future__ import annotations

import argparse
import socket
import sys


def main() -> int:
    parser = argparse.ArgumentParser(description="Send a command to the AlicePC mock dongle control port")
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=45679)
    parser.add_argument("--timeout", type=float, default=3.0)
    parser.add_argument("command", nargs=argparse.REMAINDER)
    args = parser.parse_args()
    command = " ".join(args.command).strip()
    if not command:
        parser.error("missing command (e.g. SELECT 6)")
    try:
        with socket.create_connection((args.host, args.port), timeout=args.timeout) as sock:
            sock.settimeout(args.timeout)
            sock.sendall((command + "\n").encode("utf-8"))
            data = b""
            while not data.endswith(b"\n"):
                chunk = sock.recv(4096)
                if not chunk:
                    break
                data += chunk
        print(data.decode("utf-8", errors="replace").strip())
        return 0
    except OSError as ex:
        print(f"ERR cannot reach mock control port {args.host}:{args.port}: {ex}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
