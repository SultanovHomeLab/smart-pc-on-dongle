#!/usr/bin/env python3
"""
AlicePC mock Wi-Fi dongle - DEVELOPMENT/DEMO ONLY (not shipped to users).

Emulates the firmware side of the 0.4.x network transport (alice_net.c + app_main.cpp, net_ver=1):
  * TCP 3232-style data port: AUTH handshake (HMAC-SHA256 token, nonces, proofs), then the usual
    @A| protocol (HELLO/STATE/GET/CONFIG/TEST/EV). PROVISION is refused over this link (usb_only).
  * v0.7.0: OTA over AUTH-TCP — firmware 0.7.0 accepts the SAME @A|OTA|… frames as over USB
    (BEGIN/READY/DATA/ACK/END/OK/ABORT, chunk=128, window=8); after OK the mock changes its fw to the
    image version, closes the TCP session (~0.6 s) and accepts AUTH again (the agent reconnects and
    sees HELLO fw=<new>). On firmware 0.5.0–0.6.0 (--fw 0.6.0 …) OTA over TCP stays ERR cmd=OTA reason=usb_only.
  * optional UDP discovery responder (--discovery-port) for "@A|DISC|v=1".

The token is never printed or logged. Use the same token as the agent:
    python wifi_mock_dongle.py --port 45888 --token <64hex> --fw 0.4.2 --ota 1
    AlicePC.exe console --wifi-host 127.0.0.1:45888 --wifi-token <64hex> --data-dir <dir> --pipe <pipe>

Hidden/fake power actions are not simulated here: this mock only speaks the dongle protocol.
"""
from __future__ import annotations

import argparse
import asyncio
import base64
import hashlib
import hmac
import os
import re
import secrets
import sys
import time
from typing import Optional

# v0.5.0: AUTH tag changed together with firmware 0.5.0 (was AlicePC-AUTH-v1).
AUTH_PREFIX = "HomeLab-AUTH-v1"
HEX64 = re.compile(r"^[0-9a-f]{64}$")


def log(*args) -> None:
    print(f"[wifi-mock {time.strftime('%H:%M:%S')}]", *args, flush=True)


def parse_fields(tokens: list[str]) -> dict[str, str]:
    fields: dict[str, str] = {}
    for token in tokens:
        if "=" in token:
            key, value = token.split("=", 1)
            if key and value:
                fields[key] = value
    return fields


def proof(token_hex: str, tag: str, client_nonce: str, server_nonce: str) -> str:
    key = bytes.fromhex(token_hex)
    message = f"{AUTH_PREFIX}|{tag}|{client_nonce}|{server_nonce}".encode("ascii")
    return hmac.new(key, message, hashlib.sha256).hexdigest()


class WifiDongle:
    def __init__(self, args: argparse.Namespace) -> None:
        self.args = args
        self.token = args.token.strip().lower()
        self.fw = args.fw
        self.mac = args.mac
        self.net = 1 if args.net else 0
        self.pc = 1 if args.pc else 0
        self.pending = 0
        self.sel = 4
        self.lamps = [4, 5, 6]
        self.lamp_on = {4: True, 5: False, 6: False}
        self.hid_available = bool(args.hid)
        self.writer: Optional[asyncio.StreamWriter] = None
        self.write_lock = asyncio.Lock()
        self.connections = 0
        self.hellos = 0
        self.auth_ok = 0
        self.auth_bad = 0
        self.last_state_before_net = None
        # v0.6.0 pairing/reset demo state (dev/demo only; mirrors the firmware protocol):
        self.pairing_supported = bool(args.pair)
        self.commissioned = 1
        self.fabrics = 1
        self.pair_window = 0
        self.pair_remaining = 0
        # v0.7.1 (demo only): delay @A|PAIR answers so the "Checking the state…" status card is visible.
        self.pair_delay = float(getattr(args, "pair_delay", 0.0) or 0.0)
        # v0.7.0 OTA over AUTH-TCP (dev/demo state; mirrors firmware 0.7.0):
        self.ota_supported = bool(args.ota)
        self.ota_wifi_enabled = bool(getattr(args, "ota_wifi", 1))
        self.ota_active = False
        self.ota_size = 0
        self.ota_sha = ""
        self.ota_version = ""
        self.ota_next_seq = 0
        self.ota_buf = bytearray()
        self.ota_chunk = 128
        self.ota_window = 8

    # ---------------- wire helpers
    def hello_line(self) -> str:
        return (
            f"@A|HELLO|fw={self.fw}|proto=2|lamps=4,5,6|wol=1|mac={self.mac}|hid=SPACE"
            f"|wol_enabled=1|hid_enabled=1|ota={1 if self.ota_supported else 0}|net={self.net}|net_ver={1 if self.net else 0}"
        )

    @staticmethod
    def _fw_tuple(version: str) -> tuple[int, int, int]:
        try:
            parts = [int(x) for x in version.split(".")[:3]]
            while len(parts) < 3:
                parts.append(0)
            return parts[0], parts[1], parts[2]
        except Exception:
            return 0, 0, 0

    def _ota_allowed_over_tcp(self) -> bool:
        """Firmware 0.7.0+ accepts OTA over AUTH-TCP; 0.5.0–0.6.0 reject it (usb_only). --ota-wifi 0 forces usb_only."""
        return self.ota_supported and self.ota_wifi_enabled and self._fw_tuple(self.fw) >= (0, 7, 0)

    async def handle_ota(self, tokens: list[str]) -> None:
        """v0.7.0: OTA over AUTH-TCP — the same @A|OTA|… frames as over USB (dev/demo mock; not the real image)."""
        if not self._ota_allowed_over_tcp():
            # Old firmware over TCP: the non-OTA error frame used by app_main.cpp (0.5.0–0.6.0).
            await self.send("@A|ERR|cmd=OTA|reason=usb_only")
            return
        if len(tokens) < 3:
            await self.send("@A|OTA|ERR|code=bad_arg")
            return
        sub = tokens[2].strip().upper()
        if sub == "BEGIN":
            fields = parse_fields(tokens[3:])
            try:
                size = int(fields.get("size", "0"))
            except ValueError:
                size = 0
            sha = fields.get("sha256", "").lower()
            version = fields.get("version", "")
            if size <= 0 or len(sha) != 64 or not version:
                await self.send("@A|OTA|ERR|code=bad_arg")
                return
            if self.ota_active:
                await self.send("@A|OTA|ERR|code=busy")
                return
            self.ota_active = True
            self.ota_size = size
            self.ota_sha = sha
            self.ota_version = version
            self.ota_next_seq = 0
            self.ota_buf = bytearray()
            await self.send(f"@A|OTA|READY|chunk={self.ota_chunk}|slot=ota_0|window={self.ota_window}")
        elif sub == "DATA":
            if not self.ota_active:
                await self.send("@A|OTA|ERR|code=not_started")
                return
            if len(tokens) < 5:
                await self.send("@A|OTA|ERR|code=bad_arg")
                return
            try:
                seq = int(tokens[3])
            except ValueError:
                await self.send("@A|OTA|ERR|code=bad_arg")
                return
            if seq == self.ota_next_seq - 1:
                await self.send(f"@A|OTA|ACK|{seq}")  # duplicate of the last accepted seq: ACK without writing
                return
            if seq != self.ota_next_seq:
                self.ota_active = False
                await self.send(f"@A|OTA|ERR|code=bad_seq|seq={seq}")
                return
            try:
                data = base64.b64decode(tokens[4], validate=True)
            except Exception:
                self.ota_active = False
                await self.send("@A|OTA|ERR|code=bad_b64")
                return
            if len(data) > self.ota_chunk:
                self.ota_active = False
                await self.send(f"@A|OTA|ERR|code=chunk_too_big|seq={seq}")
                return
            if len(self.ota_buf) + len(data) > self.ota_size:
                self.ota_active = False
                await self.send(f"@A|OTA|ERR|code=size_overflow|seq={seq}")
                return
            self.ota_buf.extend(data)
            self.ota_next_seq += 1
            await self.send(f"@A|OTA|ACK|{seq}")
            if self.args.verbose and (self.ota_next_seq % 100 == 0 or len(self.ota_buf) == self.ota_size):
                log(f"OTA progress received={len(self.ota_buf)}/{self.ota_size}")
        elif sub == "END":
            if not self.ota_active:
                await self.send("@A|OTA|ERR|code=not_started")
                return
            self.ota_active = False
            if len(self.ota_buf) != self.ota_size:
                await self.send("@A|OTA|ERR|code=size_mismatch")
                return
            actual = hashlib.sha256(bytes(self.ota_buf)).hexdigest()
            if actual != self.ota_sha:
                await self.send("@A|OTA|ERR|code=sha_mismatch")
                return
            version = self.ota_version
            await self.send(
                f"@A|OTA|OK|size={self.ota_size}|sha256={self.ota_sha}|slot=ota_0|version={version}|reboot=1"
            )
            log(f"demo: OTA over Wi-Fi ok version={version} (the dongle 'reboots': TCP closes, fw={version} on reconnect)")

            async def _ota_reboot() -> None:
                # Firmware OTA_REBOOT_DELAY_MS=600: OK is already queued; then the dongle restarts and TCP drops.
                await asyncio.sleep(0.6)
                self.fw = version
                self.pc = 0
                self.pending = 0
                w = self.writer
                if w is not None:
                    try:
                        w.close()
                    except Exception:
                        pass

            asyncio.get_running_loop().create_task(_ota_reboot())
        elif sub == "ABORT":
            if self.ota_active:
                self.ota_active = False
                self.ota_buf = bytearray()
                await self.send("@A|OTA|ABORTED")
            else:
                await self.send("@A|OTA|ERR|code=not_started")
        else:
            await self.send("@A|OTA|ERR|code=bad_arg")

    def state_line(self) -> str:
        lamps = ",".join(f"{ep}:{1 if self.lamp_on.get(ep) else 0}" for ep in self.lamps)
        return f"@A|STATE|pc={self.pc}|pending={self.pending}|sel={self.sel}|lamps={lamps}"

    async def send(self, line: str, note: str = "") -> None:
        async with self.write_lock:
            writer = self.writer
            if writer is None:
                return
            try:
                writer.write((line + "\n").encode("ascii"))
                await writer.drain()
            except Exception:
                return
        if self.args.verbose:
            log("tx:", line, note)

    async def send_hello_state(self) -> None:
        await self.send(self.hello_line())
        await self.send(self.state_line())

    # ---------------- AUTH (server side; mirrors alice_net.c)
    async def authenticate(self, reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> bool:
        try:
            raw = await asyncio.wait_for(reader.readline(), timeout=2.5)
        except asyncio.TimeoutError:
            return False
        line = raw.decode("utf-8", errors="replace").strip("\r\n")
        if not line.startswith("@A|AUTH|"):
            await self._write(writer, "@A|ERR|cmd=AUTH|reason=bad_arg")
            return False
        fields = parse_fields(line.split("|")[2:])
        if fields.get("ver") != "1" or fields.get("nonce", "") == "" or len(fields["nonce"]) != 32:
            await self._write(writer, "@A|ERR|cmd=AUTH|reason=bad_arg")
            return False
        if not HEX64.match(self.token):
            await self._write(writer, "@A|ERR|cmd=AUTH|reason=no_token")
            return False
        client_nonce = fields["nonce"]
        server_nonce = secrets.token_hex(16)
        await self._write(
            writer,
            f"@A|AUTH|ver=1|challenge={server_nonce}|server_proof={proof(self.token, 'S', client_nonce, server_nonce)}")
        try:
            raw = await asyncio.wait_for(reader.readline(), timeout=2.5)
        except asyncio.TimeoutError:
            return False
        line = raw.decode("utf-8", errors="replace").strip("\r\n")
        pf = parse_fields(line.split("|")[2:]) if line.startswith("@A|AUTH|") else {}
        if "proof" not in pf or len(pf["proof"]) != 64:
            await self._write(writer, "@A|ERR|cmd=AUTH|reason=bad_arg")
            return False
        expected = proof(self.token, "C", client_nonce, server_nonce)
        if not hmac.compare_digest(expected, pf["proof"]):
            self.auth_bad += 1
            log("AUTH rejected (bad_auth)")
            await self._write(writer, "@A|ERR|cmd=AUTH|reason=bad_auth")
            return False
        self.auth_ok += 1
        await self._write(writer, "@A|AUTH|ok|ver=1")
        return True

    async def _write(self, writer: asyncio.StreamWriter, line: str) -> None:
        try:
            writer.write((line + "\n").encode("ascii"))
            await writer.drain()
        except Exception:
            pass
        if self.args.verbose:
            log("tx:", line)

    # ---------------- protocol commands
    async def handle_command(self, line: str) -> None:
        tokens = line.split("|")
        if len(tokens) < 2:
            return
        cmd = tokens[1]
        if cmd == "HELLO":
            self.hellos += 1
            await self.send_hello_state()
        elif cmd == "GET":
            await self.send_hello_state()
        elif cmd == "STATE":
            on = len(tokens) >= 3 and tokens[2] == "ON"
            changed = self.pc != (1 if on else 0) or self.pending != 0
            self.pc = 1 if on else 0
            self.pending = 0
            if changed:
                await self.send(self.state_line())
        elif cmd == "CONFIG":
            fields = parse_fields(tokens[2:])
            if "WOL_MAC" in fields:
                cleaned = re.sub(r"[^0-9A-Fa-f]", "", fields["WOL_MAC"]).upper()
                if len(cleaned) == 12:
                    self.mac = cleaned
            await self.send(
                f"@A|CONFIG|ok|wol=1|mac={self.mac}|hid=SPACE|wol_enabled=1|hid_enabled=1"
            )
        elif cmd == "TEST":
            what = tokens[2] if len(tokens) >= 3 else ""
            if what == "WOL":
                # Wi-Fi-only: WOL is sent, HID is not available (hid=0|hid_mounted=0).
                await self.send("@A|EV|WAKE|wol=1|hid=0|hid_mounted=0|reason=test")
            elif what == "HID":
                await self.send("@A|EV|WAKE|wol=0|hid=0|hid_mounted=0|reason=test")
            else:
                await self.send("@A|ERR|cmd=TEST|reason=bad_arg")
        elif cmd == "PROVISION":
            # Token provisioning is USB-only; over the network the firmware answers usb_only.
            await self.send("@A|ERR|cmd=PROVISION|reason=usb_only")
        elif cmd == "OTA":
            await self.handle_ota(tokens)
        elif cmd == "PAIR":
            # v0.6.0: @A|PAIR (or |GET) → state; |OPEN → ok window=1 remaining=900; |CLOSE → ok window=0.
            # --pair 0 simulates firmware 0.5.0: ERR|cmd=PAIR|reason=unknown_cmd.
            if self.pair_delay > 0:
                await asyncio.sleep(self.pair_delay)
            sub = tokens[2].strip().upper() if len(tokens) >= 3 else "GET"
            if not self.pairing_supported:
                await self.send("@A|ERR|cmd=PAIR|reason=unknown_cmd")
            elif sub == "GET":
                remaining = max(0, self.pair_remaining) if self.pair_window else 0
                await self.send(
                    f"@A|PAIR|state|commissioned={self.commissioned}|fabrics={self.fabrics}"
                    f"|window={self.pair_window}|remaining={remaining}"
                )
            elif sub == "OPEN":
                if not self.pair_window:
                    self.pair_window = 1
                    self.pair_remaining = 900
                await self.send(f"@A|PAIR|ok|window=1|remaining={self.pair_remaining}")
            elif sub == "CLOSE":
                self.pair_window = 0
                self.pair_remaining = 0
                await self.send("@A|PAIR|ok|window=0|remaining=0")
            else:
                await self.send("@A|ERR|cmd=PAIR|reason=bad_arg")
        elif cmd == "RESET":
            # v0.6.0: |PAIRING → ok then reboot (window opens, settings/token kept); FULL over Wi-Fi → usb_only.
            kind = tokens[2].strip().lower() if len(tokens) >= 3 else ""
            if not self.pairing_supported:
                await self.send("@A|ERR|cmd=RESET|reason=unknown_cmd")
            elif kind == "full":
                await self.send("@A|ERR|cmd=RESET|reason=usb_only")
            elif kind == "pairing":
                self.commissioned = 0
                self.fabrics = 0
                self.pair_window = 1
                self.pair_remaining = 900
                await self.send("@A|RESET|ok|kind=pairing|reboot=1")
                if self.args.verbose:
                    log("demo: pairing reset (the dongle 'reboots', the pairing window opens, settings/token kept)")
                # Simulate the reboot: drop the session shortly after the confirmation; the console reconnects (AUTH
                # still works because wifi_token is kept) and PAIR then reports commissioned=0 window=1.
                async def _reboot() -> None:
                    await asyncio.sleep(0.25)
                    w = self.writer
                    if w is not None:
                        try:
                            w.close()
                        except Exception:
                            pass
                asyncio.get_running_loop().create_task(_reboot())
            else:
                await self.send("@A|ERR|cmd=RESET|reason=bad_arg")
        else:
            await self.send(f"@A|ERR|cmd={cmd}|reason=unknown_cmd")

    # ---------------- TCP connection
    async def handle_client(self, reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
        peer = writer.get_extra_info("peername")
        old = self.writer
        self.writer = writer
        if old is not None and old is not writer:
            try:
                old.close()
            except Exception:
                pass
        self.connections += 1
        log(f"TCP client connected (#{self.connections}) from {peer}")
        try:
            if self.args.auth:
                if not await self.authenticate(reader, writer):
                    log("AUTH failed; closing connection")
                    await asyncio.sleep(0.05)
                    return
                log("AUTH ok (token not logged)")
            if self.args.net_delay > 0:
                asyncio.get_running_loop().call_later(self.args.net_delay, self._net_ready)
            while True:
                raw = await reader.readline()
                if not raw:
                    break
                line = raw.decode("utf-8", errors="replace").strip("\r\n")
                if not line:
                    continue
                if line.startswith("@A|"):
                    if self.args.verbose:
                        log("rx:", line)
                    await self.handle_command(line)
                else:
                    log("rx non-protocol:", line)
        except (ConnectionError, asyncio.CancelledError):
            pass
        except Exception as ex:  # noqa: BLE001
            log("client handler error:", repr(ex))
        finally:
            if self.writer is writer:
                self.writer = None
            try:
                writer.close()
            except Exception:
                pass
            log("TCP client disconnected")

    def _net_ready(self) -> None:
        if self.net == 0:
            self.net = 1
            log("net=1 (network sockets ready)")


# ---------------- UDP discovery responder (optional)
class DiscoveryResponder(asyncio.DatagramProtocol):
    def __init__(self, dongle: WifiDongle, advertise_ip: str, tcp_port: int) -> None:
        self.dongle = dongle
        self.advertise_ip = advertise_ip
        self.tcp_port = tcp_port

    def connection_made(self, transport) -> None:  # type: ignore[override]
        self.transport = transport

    def datagram_received(self, data: bytes, addr) -> None:
        # Firmware 0.4.2 strictness (alice_net.c): accept only "@A|DISC|v=1" (11 bytes) or the prefix followed by
        # '|' (fields) or a single NUL; <= 64 bytes. "\n"/"\r\n" are REJECTED — that was the real-window bug 0.4.2
        #: the agent 0.4.0/0.4.1 sent "@A|DISC|v=1\n" and the dongle silently ignored it.
        if (
            len(data) > 64
            or data[:11] != b"@A|DISC|v=1"
            or (len(data) > 11 and data[11:12] not in (b"|", b"\x00"))
        ):
            log(f"discovery: request rejected ({len(data)} bytes; firmware accepts only '@A|DISC|v=1' + NUL/'|fields', no newline)")
            return
        text = data.decode("ascii", errors="replace")
        if not text.startswith("@A|DISC|v=1"):
            return
        name = f"AlicePC-{self.dongle.mac[-4:] if len(self.dongle.mac) >= 4 else 'MOCK'}"
        reply = (
            f"@A|DISC|v=1|name={name}|ip={self.advertise_ip}|port={self.tcp_port}|fw={self.dongle.fw}"
            f"|proto=2|net_ver=1|usb=0|auth=1"
        )
        try:
            self.transport.sendto((reply + "\n").encode("ascii"), addr)
            log(f"discovery: answered {addr[0]}:{addr[1]} with {name} {self.advertise_ip}:{self.tcp_port}")
        except Exception:
            pass


async def main() -> int:
    parser = argparse.ArgumentParser(description="AlicePC mock Wi-Fi dongle (dev/demo only)")
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=45888, help="TCP data port (the agent connects here)")
    parser.add_argument("--token", required=True, help="64-hex Wi-Fi token shared with the agent (never logged)")
    parser.add_argument("--fw", default="0.4.2")
    parser.add_argument("--mac", default="02A1B2C3D4E5", help="12-hex MAC (also used in the discovery name)")
    parser.add_argument("--ota", type=int, default=1, choices=[0, 1],
                        help="advertise ota=1 and accept OTA over AUTH-TCP on firmware 0.7.0+ (default 1); 0 = no OTA capability (ota=0)")
    parser.add_argument("--ota-wifi", type=int, default=1, choices=[0, 1],
                        help="1 = firmware 0.7.0+ accepts OTA over TCP (default); 0 = always ERR cmd=OTA reason=usb_only")
    parser.add_argument("--hid", type=int, default=0, choices=[0, 1], help="1 = HID mounted (not realistic for Wi-Fi-only; default 0)")
    parser.add_argument("--pc", type=int, default=0, choices=[0, 1], help="initial PC state")
    parser.add_argument("--net", type=int, default=1, choices=[0, 1], help="initial net=1 (0 simulates the N17 boot window)")
    parser.add_argument("--net-delay", type=float, default=0.0, help="seconds until net=1 when --net 0 (N17 demo)")
    parser.add_argument("--auth", type=int, default=1, choices=[0, 1], help="1 = require AUTH (default; net_ver=1 dongle)")
    parser.add_argument("--discovery-port", type=int, default=0, help="optional UDP discovery port (e.g. 3232); 0 = disabled")
    parser.add_argument("--advertise-ip", default="127.0.0.1", help="ip field in discovery replies")
    parser.add_argument("--verbose", action="store_true", help="log protocol frames (token/proofs are never logged)")
    parser.add_argument("--pair", type=int, default=1, choices=[0, 1],
                        help="1 = firmware 0.6.0 PAIR/RESET supported (default); 0 = simulate 0.5.0 (unknown_cmd)")
    parser.add_argument("--pair-delay", type=float, default=0.0,
                        help="seconds to delay @A|PAIR answers (demo: shows the 'Checking the state…' card)")
    args = parser.parse_args()

    token = args.token.strip().lower()
    if not HEX64.match(token):
        print("--token must be exactly 64 hex characters", file=sys.stderr)
        return 2

    dongle = WifiDongle(args)
    server = await asyncio.start_server(dongle.handle_client, args.host, args.port)
    tasks = [server.serve_forever()]
    if args.discovery_port > 0:
        loop = asyncio.get_running_loop()
        transport, _ = await loop.create_datagram_endpoint(
            lambda: DiscoveryResponder(dongle, args.advertise_ip, args.port),
            local_addr=("0.0.0.0", args.discovery_port),
            allow_broadcast=True)
        log(f"discovery responder on UDP {args.discovery_port} (advertise {args.advertise_ip}:{args.port})")
    log(f"mock Wi-Fi dongle listening on TCP {args.host}:{args.port} (fw={args.fw}, net={args.net}, hid={args.hid}, pc={args.pc}; token hidden)")
    log("agent: AlicePC.exe console --wifi-host 127.0.0.1:<port> --wifi-token <same token>")
    try:
        await asyncio.gather(*tasks)
    except asyncio.CancelledError:
        pass
    return 0


if __name__ == "__main__":
    try:
        sys.exit(asyncio.run(main()))
    except KeyboardInterrupt:
        print("mock stopped", flush=True)
        sys.exit(0)
