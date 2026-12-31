#!/usr/bin/env python3
"""
AlicePC mock dongle — DEVELOPMENT/TEST ONLY (not shipped to users).

Emulates the firmware side of protocol @A| v2 (docs/protocol.md) over TCP:
  * data port    (default 45678): the agent connects here instead of a real COM port
                 (AlicePC.exe console --tcp 127.0.0.1:45678)
  * control port (default 45679): line commands to simulate Yandex/user actions, e.g.
                 SELECT 6, MAIN_OFF 6, DROP, FACTORY_RESET, NOISE, SILENT 1, QUIT

Run:  python mock_dongle.py --port 45678 --control-port 45679
      python mock_ctl.py SELECT 6        # from another terminal (default 127.0.0.1:45679)
      python mock_ctl.py MAIN_OFF 6
"""
from __future__ import annotations

import argparse
import asyncio
import base64
import hashlib
import json
import re
import sys
import time
from typing import Optional

HID_KEYS = {"SPACE", "ESC", "RCLICK", "NONE"}


def log(*args) -> None:
    print(f"[mock {time.strftime('%H:%M:%S')}]", *args, flush=True)


def normalize_mac(value: str) -> Optional[str]:
    cleaned = re.sub(r"[:.\-\s]", "", value.strip()).upper()
    if cleaned == "":
        return ""
    if len(cleaned) == 12 and all(c in "0123456789ABCDEF" for c in cleaned):
        return cleaned
    return None


class Dongle:
    def __init__(self, args: argparse.Namespace) -> None:
        self.fw = args.fw
        self.mac = args.mac
        self.hid = args.hid
        self.wol_enabled = args.wol_enabled
        self.hid_enabled = args.hid_enabled
        self.lamps = [4, 5, 6]
        self.sel = 4
        self.lamp_on = {4: True, 5: False, 6: False}
        self.pc = 0
        self.pending = 0
        self.writer: Optional[asyncio.StreamWriter] = None
        self.write_lock = asyncio.Lock()
        self.reject_config: Optional[str] = None
        self.wol_sent_on_test = True
        self.ignore_test_wol = False
        self.silent = False
        self.connections = 0
        self.hellos = 0
        self.last_config: Optional[str] = None
        self.log_protocol_tx = not args.quiet
        self.log_protocol_rx = not args.quiet
        self.send_noise = not args.no_noise
        # v0.6.0 pairing/reset demo state (dev/demo only):
        self.pairing_supported = bool(getattr(args, "pair", 1))
        self.commissioned = 1
        self.fabrics = 1
        self.pair_window = 0
        self.pair_remaining = 0
        self.ota = bool(getattr(args, "ota", 0))
        self.ota_active = False
        self.ota_size = 0
        self.ota_sha = ""
        self.ota_version = ""
        self.ota_next_seq = 0
        self.ota_buf = bytearray()
        self.ota_drop_acks = 0
        self.ota_stall = False
        self.ota_end_error: Optional[str] = None
        self.ota_rollback_pending = 0
        self.ota_change_version = True
        self.reboots = 0
        self.ota_chunk = int(getattr(args, "ota_chunk", 120))
        self.ota_window = int(getattr(args, "ota_window", 0))

    # ---------------- wire helpers
    async def send(self, line: str, note: str = "") -> None:
        async with self.write_lock:
            writer = self.writer
            if writer is None:
                return
            try:
                writer.write((line + "\n").encode("utf-8"))
                await writer.drain()
            except Exception:
                return
        if self.log_protocol_tx:
            log("tx:", line, note)

    def hello_line(self) -> str:
        lamps = ",".join(str(x) for x in self.lamps)
        mac = self.mac if self.mac else "-"
        return (
            f"@A|HELLO|fw={self.fw}|proto=2|lamps={lamps}|wol=1|mac={mac}|hid={self.hid}"
            f"|wol_enabled={self.wol_enabled}|hid_enabled={self.hid_enabled}"
            + ("|ota=1" if self.ota else "")
        )

    def state_line(self) -> str:
        lamps = ",".join(f"{ep}:{1 if self.lamp_on.get(ep) else 0}" for ep in self.lamps)
        return f"@A|STATE|pc={self.pc}|pending={self.pending}|sel={self.sel}|lamps={lamps}"

    async def send_hello_state(self) -> None:
        await self.send(self.hello_line())
        await self.send(self.state_line())

    async def send_state(self) -> None:
        await self.send(self.state_line())

    # ---------------- agent commands
    async def handle_command(self, line: str) -> None:
        tokens = line.split("|")
        if len(tokens) < 2:
            return
        cmd = tokens[1]
        if cmd == "HELLO":
            self.hellos += 1
            if not self.silent:
                await self.send_hello_state()
        elif cmd == "GET":
            if not self.silent:
                await self.send_hello_state()
        elif cmd == "STATE":
            on = len(tokens) >= 3 and tokens[2] == "ON"
            changed = (self.pc != (1 if on else 0)) or self.pending != 0
            self.pc = 1 if on else 0
            self.pending = 0
            if changed:
                await self.send_state()
        elif cmd == "CONFIG":
            fields = {}
            for token in tokens[2:]:
                if "=" in token:
                    key, value = token.split("=", 1)
                    fields[key] = value
            self.last_config = line
            if self.reject_config:
                log(f"CONFIG rejected: {self.reject_config}")
                await self.send(f"@A|ERR|cmd=CONFIG|reason={self.reject_config}")
                return
            ok = True
            if "WOL_MAC" in fields:
                mac = normalize_mac(fields["WOL_MAC"])
                if mac is None or len(mac) != 12:
                    await self.send("@A|ERR|cmd=CONFIG|reason=bad_mac")
                    return
                self.mac = mac
            if "HID_KEY" in fields:
                key = fields["HID_KEY"].strip().upper()
                if key not in HID_KEYS:
                    await self.send("@A|ERR|cmd=CONFIG|reason=bad_key")
                    return
                self.hid = key
            if "WOL_ENABLED" in fields:
                self.wol_enabled = 1 if fields["WOL_ENABLED"] == "1" else 0
            if "HID_ENABLED" in fields:
                self.hid_enabled = 1 if fields["HID_ENABLED"] == "1" else 0
            mac = self.mac if self.mac else "-"
            await self.send(
                f"@A|CONFIG|ok|wol=1|mac={mac}|hid={self.hid}"
                f"|wol_enabled={self.wol_enabled}|hid_enabled={self.hid_enabled}"
            )
        elif cmd == "OTA":
            await self.handle_ota(tokens)
        elif cmd == "TEST":
            what = tokens[2] if len(tokens) >= 3 else ""
            if what == "WOL":
                if not self.ignore_test_wol:
                    wol = 1 if self.wol_sent_on_test else 0
                    await self.send(f"@A|EV|WAKE|wol={wol}|hid=0|hid_mounted=1|reason=test")
            elif what == "HID":
                await self.send("@A|EV|WAKE|wol=0|hid=1|hid_mounted=1|reason=test")
            else:
                await self.send("@A|ERR|cmd=TEST|reason=bad_arg")
        elif cmd == "PAIR":
            # v0.6.0: dev mock for the "pairing from the agent" demo over the tcp(dev) link (USB-equivalent).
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
            # v0.6.0: tcp(dev) is the USB-equivalent demo link, so FULL is allowed here (PAIRING and FULL
            # both reboot into a 15-minute pairing window; the mock keeps the link up).
            kind = tokens[2].strip().lower() if len(tokens) >= 3 else ""
            if not self.pairing_supported:
                await self.send("@A|ERR|cmd=RESET|reason=unknown_cmd")
            elif kind in ("pairing", "full"):
                self.commissioned = 0
                self.fabrics = 0
                self.pair_window = 1
                self.pair_remaining = 900
                if kind == "full":
                    self.sel = 4
                    self.hid = "SPACE"
                await self.send(f"@A|RESET|ok|kind={kind}|reboot=1")
            else:
                await self.send("@A|ERR|cmd=RESET|reason=bad_arg")
        else:
            await self.send(f"@A|ERR|cmd={cmd}|reason=unknown_cmd")

    async def handle_ota(self, tokens: list[str]) -> None:
        """OTA protocol mock (v0.3.0), see docs/protocol.md §4."""
        if len(tokens) < 3:
            await self.send("@A|OTA|ERR|code=bad_arg")
            return
        sub = tokens[2]
        if sub == "BEGIN":
            fields = {}
            for token in tokens[3:]:
                if "=" in token:
                    key, value = token.split("=", 1)
                    fields[key] = value
            if self.ota_rollback_pending > 0:
                self.ota_rollback_pending -= 1
                await self.send("@A|OTA|ERR|code=rollback_pending")
                return
            if not self.ota:
                await self.send("@A|OTA|ERR|code=unavailable")
                return
            if self.ota_active:
                await self.send("@A|OTA|ERR|code=busy")
                return
            try:
                size = int(fields.get("size", "0"))
            except ValueError:
                size = 0
            sha = fields.get("sha256", "").lower()
            version = fields.get("version", "")
            if size <= 0 or len(sha) != 64 or not version:
                await self.send("@A|OTA|ERR|code=bad_arg")
                return
            self.ota_active = True
            self.ota_size = size
            self.ota_sha = sha
            self.ota_version = version
            self.ota_next_seq = 0
            self.ota_buf = bytearray()
            await self.send(
                f"@A|OTA|READY|chunk={self.ota_chunk}|slot=ota_1"
                + (f"|window={self.ota_window}" if self.ota_window > 0 else "")
            )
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
                await self.send(f"@A|OTA|ACK|{seq}")
                return
            if seq != self.ota_next_seq:
                await self.send(f"@A|OTA|ERR|code=bad_seq|seq={seq}")
                return
            if self.ota_stall:
                return
            try:
                data = base64.b64decode(tokens[4], validate=True)
            except Exception:
                await self.send("@A|OTA|ERR|code=bad_b64")
                return
            if len(data) > self.ota_chunk:
                await self.send(f"@A|OTA|ERR|code=chunk_too_big|seq={seq}")
                return
            if len(self.ota_buf) + len(data) > self.ota_size:
                await self.send(f"@A|OTA|ERR|code=size_overflow|seq={seq}")
                return
            self.ota_buf.extend(data)
            self.ota_next_seq += 1
            if self.ota_drop_acks > 0:
                self.ota_drop_acks -= 1
                return
            await self.send(f"@A|OTA|ACK|{seq}")
        elif sub == "END":
            if not self.ota_active:
                await self.send("@A|OTA|ERR|code=not_started")
                return
            self.ota_active = False
            if self.ota_end_error:
                await self.send(f"@A|OTA|ERR|code={self.ota_end_error}")
                return
            if len(self.ota_buf) != self.ota_size:
                await self.send("@A|OTA|ERR|code=size_mismatch")
                return
            actual = hashlib.sha256(bytes(self.ota_buf)).hexdigest()
            if actual != self.ota_sha:
                await self.send("@A|OTA|ERR|code=sha_mismatch")
                return
            target = self.ota_version
            await self.send(
                f"@A|OTA|OK|size={self.ota_size}|sha256={self.ota_sha}|slot=ota_1|version={target}|reboot=1"
            )

            async def reboot() -> None:
                await asyncio.sleep(0.15)
                if self.ota_change_version:
                    self.fw = target
                self.pc = 0
                self.pending = 0
                self.reboots += 1
                await self.drop_connection()
                log(f"mock reboot: fw={self.fw} (reboots={self.reboots})")

            asyncio.get_running_loop().create_task(reboot())
        elif sub == "ABORT":
            if self.ota_active:
                self.ota_active = False
                self.ota_buf = bytearray()
                await self.send("@A|OTA|ABORTED")
            else:
                await self.send("@A|OTA|ERR|code=not_started")
        else:
            await self.send("@A|OTA|ERR|code=bad_arg")

    # ---------------- data connection
    async def handle_data_client(self, reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
        self.connections += 1
        self.writer = writer
        peer = writer.get_extra_info("peername")
        log(f"agent connected (#{self.connections}) from {peer}")
        # Non-protocol boot noise: the agent must filter it out of the protocol parser.
        if self.send_noise:
            for noise in (
                "I (123) alice: mock dongle boot, ESP_LOG noise line",
                "W (124) alice: пример лога с кириллицей и 中文 символами"):
                try:
                    writer.write((noise + "\n").encode("utf-8"))
                    await writer.drain()
                except Exception:
                    pass
        try:
            while True:
                raw = await reader.readline()
                if not raw:
                    break
                line = raw.decode("utf-8", errors="replace").strip("\r\n")
                if not line:
                    continue
                if line.startswith("@A|"):
                    if self.log_protocol_rx:
                        log("rx:", line)
                    await self.handle_command(line)
                else:
                    log("rx non-protocol:", line)
        except (ConnectionError, asyncio.CancelledError):
            pass
        except Exception as ex:  # noqa: BLE001
            log("data handler error:", repr(ex))
        finally:
            if self.writer is writer:
                self.writer = None
            try:
                writer.close()
            except Exception:
                pass
            log("agent disconnected")

    async def drop_connection(self) -> bool:
        writer = self.writer
        if writer is None:
            return False
        self.writer = None
        try:
            writer.close()
            await writer.wait_closed()
        except Exception:
            pass
        log("connection dropped on request")
        return True

    # ---------------- control connection
    async def handle_control_client(self, reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
        try:
            while True:
                raw = await reader.readline()
                if not raw:
                    break
                command = raw.decode("utf-8", errors="replace").strip()
                if not command:
                    continue
                reply = await self.control(command)
                writer.write((reply + "\n").encode("utf-8"))
                await writer.drain()
                if command.upper() == "QUIT":
                    break
        except (ConnectionError, asyncio.CancelledError):
            pass
        except Exception as ex:  # noqa: BLE001
            log("control handler error:", repr(ex))
        finally:
            try:
                writer.close()
            except Exception:
                pass

    async def control(self, command: str) -> str:
        parts = command.split()
        name = parts[0].upper()
        log("control:", command)
        if name == "PING":
            return "PONG"
        if name == "STATUS":
            return json.dumps(
                {
                    "fw": self.fw, "mac": self.mac, "hid": self.hid,
                    "wol_enabled": self.wol_enabled, "hid_enabled": self.hid_enabled,
                    "lamps": self.lamps, "sel": self.sel, "lamp_on": self.lamp_on,
                    "pc": self.pc, "pending": self.pending,
                    "connections": self.connections, "hellos": self.hellos,
                    "agent_connected": self.writer is not None,
                    "silent": self.silent, "reject_config": self.reject_config,
                    "ignore_test_wol": self.ignore_test_wol,
                    "ota": self.ota, "ota_active": self.ota_active, "reboots": self.reboots,
                    "last_config": self.last_config,
                },
                ensure_ascii=False)
        if name == "SELECT":
            if len(parts) < 2 or not parts[1].isdigit():
                return "ERR usage: SELECT <endpoint>"
            ep = int(parts[1])
            if ep not in self.lamps:
                return f"ERR unknown lamp {ep}"
            self.sel = ep
            self.pending = 0
            for lamp in self.lamps:
                self.lamp_on[lamp] = lamp == ep
            await self.send_state()
            return f"OK selected {ep}"
        if name == "MAIN_OFF":
            ep = int(parts[1]) if len(parts) >= 2 and parts[1].isdigit() else self.sel
            if ep not in self.lamps:
                return f"ERR unknown lamp {ep}"
            self.sel = ep
            self.pc = 0
            self.pending = 0
            await self.send(f"@A|EV|MAIN_OFF|sel={ep}", note="(simulated Yandex Off)")
            await self.send_state()
            return f"OK MAIN_OFF sel={ep}"
        if name == "PC":
            if len(parts) < 2 or parts[1] not in ("0", "1"):
                return "ERR usage: PC <0|1>"
            self.pc = int(parts[1])
            if self.pc:
                self.pending = 0
            await self.send_state()
            return f"OK pc={self.pc}"
        if name == "STATE":
            await self.send_state()
            return "OK state sent"
        if name == "HELLO":
            await self.send_hello_state()
            return "OK hello+state sent"
        if name == "WAKE":
            wol = 1 if len(parts) >= 2 and parts[1] == "1" else 0
            hid = 1 if len(parts) >= 3 and parts[2] == "1" else 0
            reason = parts[3] if len(parts) >= 4 else "test"
            await self.send(f"@A|EV|WAKE|wol={wol}|hid={hid}|hid_mounted=1|reason={reason}")
            return "OK wake sent"
        if name == "FACTORY_RESET":
            self.pc = 0
            self.pending = 0
            await self.send("@A|EV|FACTORY_RESET|reason=button")
            return "OK factory reset event sent"
        if name == "DROP":
            ok = await self.drop_connection()
            return "OK dropped" if ok else "ERR no connection"
        if name == "NOISE":
            await self.send("garbage without prefix", note="(raw log)")
            await self.send("中文 лог テスト", note="(raw log)")
            await self.send("@A|EV|", note="(malformed event)")
            await self.send("@A|HELLO|agent=тест", note="(non-ascii protocol)")
            await self.send("@A|EV|SOMETHING|x=1", note="(unknown event)")
            await self.send("@A|HELLO|" + "x" * 2500, note="(oversize protocol)")
            await self.send("z" * 3000, note="(oversize log)")
            return "OK noise sent"
        if name == "REJECT_CONFIG":
            self.reject_config = None if len(parts) < 2 or parts[1].lower() == "off" else parts[1]
            return f"OK reject_config={self.reject_config}"
        if name == "WOL_SENT":
            self.wol_sent_on_test = len(parts) >= 2 and parts[1] == "1"
            return f"OK wol_sent_on_test={self.wol_sent_on_test}"
        if name == "TEST_IGNORE":
            # Test WOL diagnostics: 1 = dongle stays silent on TEST WOL (no EV|WAKE) to exercise the timeout path.
            self.ignore_test_wol = len(parts) >= 2 and parts[1] == "1"
            return f"OK ignore_test_wol={self.ignore_test_wol}"
        if name == "SILENT":
            self.silent = len(parts) >= 2 and parts[1] == "1"
            return f"OK silent={self.silent}"
        if name == "OTA_FAIL":
            self.ota_end_error = None if len(parts) < 2 or parts[1].lower() == "off" else parts[1]
            return f"OK ota_end_error={self.ota_end_error}"
        if name == "OTA_DROP_ACKS":
            self.ota_drop_acks = int(parts[1]) if len(parts) >= 2 and parts[1].isdigit() else 0
            return f"OK ota_drop_acks={self.ota_drop_acks}"
        if name == "OTA_STALL":
            self.ota_stall = len(parts) >= 2 and parts[1] == "1"
            return f"OK ota_stall={self.ota_stall}"
        if name == "OTA_ROLLBACK":
            self.ota_rollback_pending = int(parts[1]) if len(parts) >= 2 and parts[1].isdigit() else 0
            return f"OK ota_rollback_pending={self.ota_rollback_pending}"
        if name == "OTA_NO_CHANGE":
            self.ota_change_version = not (len(parts) >= 2 and parts[1] == "1")
            return f"OK ota_change_version={self.ota_change_version}"
        if name == "OTA_RESET":
            self.ota_end_error = None
            self.ota_drop_acks = 0
            self.ota_stall = False
            self.ota_rollback_pending = 0
            self.ota_change_version = True
            self.ota_active = False
            self.ota_buf = bytearray()
            return "OK ota_reset"
        if name == "QUIT":
            asyncio.get_running_loop().call_later(0.2, lambda: asyncio.ensure_future(self.stop_all()))
            return "OK bye"
        return "ERR unknown control command (try HELP)"


async def main() -> int:
    parser = argparse.ArgumentParser(description="AlicePC mock dongle (dev only)")
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=45678, help="agent data port")
    parser.add_argument("--control-port", type=int, default=45679, help="control port (mock_ctl.py)")
    parser.add_argument("--fw", default="0.2.0")
    parser.add_argument("--ota", type=int, default=0, choices=[0, 1], help="advertise ota=1 in HELLO and accept @A|OTA|... frames")
    parser.add_argument("--ota-chunk", type=int, default=120, help="READY chunk size (0.3.0=120, 0.3.1=128)")
    parser.add_argument("--ota-window", type=int, default=0, help="READY pipeline window (0 = stop-and-wait; 0.3.1=8)")
    parser.add_argument("--mac", default="-", help="initial WOL MAC or '-'")
    parser.add_argument("--hid", default="SPACE", choices=sorted(HID_KEYS))
    parser.add_argument("--wol-enabled", type=int, default=1, choices=[0, 1])
    parser.add_argument("--hid-enabled", type=int, default=1, choices=[0, 1])
    parser.add_argument("--quiet", action="store_true", help="do not print protocol frames")
    parser.add_argument("--no-noise", action="store_true", help="do not send boot noise lines on connect")
    parser.add_argument("--pair", type=int, default=1, choices=[0, 1],
                        help="1 = 0.6.0 PAIR/RESET supported (default); 0 = simulate 0.5.0 (unknown_cmd)")
    args = parser.parse_args()

    dongle = Dongle(args)

    server = await asyncio.start_server(dongle.handle_data_client, args.host, args.port)
    control = await asyncio.start_server(dongle.handle_control_client, args.host, args.control_port)

    async def stop_all() -> None:
        server.close()
        control.close()
        await dongle.drop_connection()

    dongle.stop_all = stop_all  # type: ignore[attr-defined]

    log(f"mock dongle listening: data {args.host}:{args.port}, control {args.host}:{args.control_port}")
    log(f"state: fw={dongle.fw} mac={dongle.mac} hid={dongle.hid} wol_enabled={dongle.wol_enabled} hid_enabled={dongle.hid_enabled} ota={dongle.ota}")
    log("control examples: SELECT 6 | MAIN_OFF 6 | DROP | FACTORY_RESET | NOISE | STATUS | QUIT")
    try:
        await asyncio.gather(server.serve_forever(), control.serve_forever())
    except asyncio.CancelledError:
        pass
    return 0


if __name__ == "__main__":
    try:
        sys.exit(asyncio.run(main()))
    except KeyboardInterrupt:
        print("mock stopped", flush=True)
        sys.exit(0)
