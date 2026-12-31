"""Офлайн-самопроверка scripts/build_firmware_full.py на синтетических артефактах.

Проверяет: имена/манифест/размеры/SHA, раскладку full (0x0/0x8000/0x20000),
0xFF в NVS/phy/otadata, эквивалентность segments и full, и что запись ТОЛЬКО
segments не меняет NVS/phy/otadata (в отличие от записи full с 0x0).
Не трогает плату/COM16; запуск:
  python                 # синтетический selftest сборщика
  python --release-dir releases/firmware-0.4.1   # проверка РЕАЛЬНОГО релиза (N5)
"""
from __future__ import annotations

import argparse
import hashlib
import json
import shutil
import struct
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
BASE = ROOT / "output" / "ota_release_selftest"
VER = "0.3.0"
APP_SIZE = 300_000
BOOT_SIZE = 20832
PT_SIZE = 3072
OTA_CSV = """# self-test OTA table
nvs,      data, nvs,     0x9000,   0x10000,
phy_init, data, phy,     0x19000,  0x1000,
otadata,  data, ota,     0x1A000,  0x2000,
ota_0,    app,  ota_0,   0x20000,  0x1E0000,
ota_1,    app,  ota_1,   0x200000, 0x1E0000,
"""


def sha(b: bytes) -> str:
    return hashlib.sha256(b).hexdigest()


def validate_release_dir(rel: Path) -> int:
    """Проверка РЕАЛЬНОГО релиза releases/firmware-<ver>/ (0.4.1, N5): файлы, manifest,
    SHA256SUMS, full == boot@0 + pt@0x8000 + app@0x20000, NVS/phy/otadata = 0xFF, слот."""
    fails = []

    def check(name, cond):
        print(("PASS " if cond else "FAIL ") + name)
        if not cond:
            fails.append(name)

    rel = rel.resolve()
    print(f"release: {rel}")
    # Имена файлов: 0.5.0+ — smartpc-*; 0.3.0–0.4.3 — alice_matter_*/alicepc-* (история).
    mf = rel / "smartpc-manifest.json"
    if not mf.is_file():
        mf = rel / "alicepc-manifest.json"
    check("manifest существует", mf.is_file())
    if not mf.is_file():
        return 1
    man = json.loads(mf.read_text(encoding="utf-8"))
    ver = man.get("version", "")
    app_p = rel / man.get("app_url", "")
    full_p = rel / man.get("full_url", "")
    boot_candidates = [rel / f"smartpc-{ver}_bootloader.bin", rel / f"alice_matter_{ver}_bootloader.bin"]
    pt_candidates = [rel / f"smartpc-{ver}_partition_table.bin", rel / f"alice_matter_{ver}_partition_table.bin"]
    boot_p = next((p for p in boot_candidates if p.is_file()), boot_candidates[0])
    pt_p = next((p for p in pt_candidates if p.is_file()), pt_candidates[0])
    have = app_p.is_file() and full_p.is_file() and boot_p.is_file() and pt_p.is_file()
    check("файлы app/full/boot/pt существуют", have)
    if not have:
        return 1
    app = app_p.read_bytes()
    full = full_p.read_bytes()
    boot = boot_p.read_bytes()
    pt = pt_p.read_bytes()
    check("manifest.app_size/app_sha256 == app",
          man.get("app_size") == len(app) and man.get("app_sha256") == sha(app))
    check("manifest.size/sha256 == full",
          man.get("size") == len(full) and man.get("sha256") == sha(full))
    check("full == boot@0 + pt@0x8000 + app@0x20000 (промежутки 0xFF)",
          full[:len(boot)] == boot and full[0x8000:0x8000 + len(pt)] == pt
          and full[0x20000:] == app
          and full[len(boot):0x8000] == b"\xff" * (0x8000 - len(boot))
          and full[0x8000 + len(pt):0x20000] == b"\xff" * (0x20000 - 0x8000 - len(pt)))
    check("full: NVS/phy_init/otadata == 0xFF (не включены)",
          full[0x9000:0x19000] == b"\xff" * 0x10000
          and full[0x19000:0x1A000] == b"\xff" * 0x1000
          and full[0x1A000:0x1C000] == b"\xff" * 0x2000)
    check("app < OTA-слот 0x1E0000", len(app) < 0x1E0000)
    segs = {s["name"]: s for s in man.get("segments", [])}
    check("segments: offset/size/sha совпадают",
          segs.get("bootloader", {}).get("offset") == 0 and segs["bootloader"]["size"] == len(boot)
          and segs["bootloader"]["sha256"] == sha(boot)
          and segs.get("partition_table", {}).get("offset") == 0x8000
          and segs["partition_table"]["size"] == len(pt)
          and segs["partition_table"]["sha256"] == sha(pt)
          and segs.get("app", {}).get("offset") == 0x20000 and segs["app"]["size"] == len(app)
          and segs["app"]["sha256"] == sha(app))
    ota = man.get("ota", {})
    check("ota.chunk=128, window=8, proto=2, capability=ota=1",
          ota.get("chunk") == 128 and ota.get("window") == 8 and ota.get("proto") == 2
          and ota.get("capability") == "ota=1")
    check("manifest version/fwVersionNumber/minVersion",
          bool(ver) and isinstance(man.get("fwVersionNumber"), int) and bool(man.get("minVersion")))
    check("write.mode=segments + preserve nvs/phy_init/otadata",
          man.get("write", {}).get("mode") == "segments"
          and set(man.get("write", {}).get("preserve", [])) == {"nvs", "phy_init", "otadata"})
    sums = rel / "SHA256SUMS"
    ok = False
    if sums.is_file():
        ok = True
        listed = {}
        for line in sums.read_text(encoding="utf-8").splitlines():
            if not line.strip():
                continue
            h, nm = line.split("  ", 1)
            listed[nm] = h
            if not (rel / nm).is_file() or sha((rel / nm).read_bytes()) != h:
                ok = False
        for need in [app_p.name, full_p.name, boot_p.name, pt_p.name, mf.name]:
            if need not in listed:
                ok = False
    check("SHA256SUMS: все файлы и хэши", ok)
    print()
    if fails:
        print(f"RELEASE VALIDATION FAILED ({len(fails)}): {fails}")
        return 1
    print(f"RELEASE VALIDATION PASSED: {rel.name} (app {len(app)} Б {sha(app)[:16]}…; "
          f"full {len(full)} Б {sha(full)[:16]}…).")
    return 0


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--release-dir", default="", help="проверить реальный releases/firmware-<ver>/")
    args = ap.parse_args()
    if args.release_dir:
        return validate_release_dir(Path(args.release_dir))
    if BASE.exists():
        shutil.rmtree(BASE)
    build = BASE / "build"
    (build / "bootloader").mkdir(parents=True)
    (build / "partition_table").mkdir(parents=True)
    boot = bytes([(i * 7 + 0x11) & 0xFF for i in range(BOOT_SIZE)])
    pt = bytes([(i * 13 + 0x22) & 0xFF for i in range(PT_SIZE)])
    app = bytearray([(i * 5 + 0x33) & 0xFF for i in range(APP_SIZE)])
    struct.pack_into("<I", app, 0x20, 0xABCD5432)
    struct.pack_into("<I", app, 0x24, 0)  # secure_version
    app[0x30:0x50] = b"\0" * 32
    app[0x50:0x70] = b"\0" * 32
    app[0x30:0x30 + len(VER)] = VER.encode()
    app[0x50:0x50 + 12] = b"alice_matter"
    (build / "bootloader" / "bootloader.bin").write_bytes(boot)
    (build / "partition_table" / "partition-table.bin").write_bytes(pt)
    (build / "alice_matter.bin").write_bytes(app)
    (BASE / "partitions.csv").write_text(OTA_CSV, encoding="utf-8")
    (BASE / "CMakeLists.txt").write_text(
        'set(PROJECT_VER "0.3.0")\nset(PROJECT_VER_NUMBER 3)\n', encoding="utf-8")

    fails = []

    def check(name, cond):
        print(("PASS " if cond else "FAIL ") + name)
        if not cond:
            fails.append(name)

    r = subprocess.run(
        [sys.executable, str(ROOT / "scripts" / "build_firmware_full.py"),
         "--build-dir", str(build), "--partitions", str(BASE / "partitions.csv"),
         "--cmake", str(BASE / "CMakeLists.txt"), "--out-root", str(BASE / "release"),
         "--notes", "selftest notes"],
        capture_output=True, text=True)
    print(r.stdout)
    if r.returncode != 0:
        print(r.stderr)
        check("build_firmware_full.py exit=0", False)
        return 1
    rel = BASE / "release" / VER
    # 0.5.0+: новые имена smartpc-* (сборщик build_firmware_full.py).
    app_out = rel / f"smartpc-{VER}.bin"
    full_out = rel / f"smartpc-full-{VER}.bin"
    boot_out = rel / f"smartpc-{VER}_bootloader.bin"
    pt_out = rel / f"smartpc-{VER}_partition_table.bin"
    man_path = rel / "smartpc-manifest.json"
    for p in (app_out, full_out, boot_out, pt_out, man_path, rel / "SHA256SUMS"):
        check(f"файл есть: {p.name}", p.exists())
    man = json.loads(man_path.read_text(encoding="utf-8"))
    full = full_out.read_bytes()
    appf = app_out.read_bytes()
    check("app-only == build/alice_matter.bin", appf == bytes(app))
    check("full size == 0x20000 + app_size", len(full) == 0x20000 + len(app))
    check("full[0:len(boot)] == bootloader", full[0:len(boot)] == boot)
    check("full[0x8000:...] == partition_table", full[0x8000:0x8000 + len(pt)] == pt)
    check("full[0x20000:] == app", full[0x20000:] == bytes(app))
    check("full: NVS 0x9000..0x18FFF == 0xFF", full[0x9000:0x19000] == b"\xff" * 0x10000)
    check("full: phy_init 0x19000..0x19FFF == 0xFF", full[0x19000:0x1A000] == b"\xff" * 0x1000)
    check("full: otadata 0x1A000..0x1BFFF == 0xFF", full[0x1A000:0x1C000] == b"\xff" * 0x2000)
    check("manifest.version == '0.3.0'", man.get("version") == VER)
    check("manifest.product == 'Smart PC On Dongle'", man.get("product") == "Smart PC On Dongle")
    check("manifest.fwVersionNumber == 3", man.get("fwVersionNumber") == 3)
    check("manifest.minVersion == '0.3.0'", man.get("minVersion") == "0.3.0")
    check("manifest.size/sha256 == full", man.get("size") == len(full) and man.get("sha256") == sha(full))
    check("manifest.app_size/app_sha256 == app",
          man.get("app_size") == len(app) and man.get("app_sha256") == sha(bytes(app)))
    check("manifest.full_url/app_url == имена файлов",
          man.get("full_url") == full_out.name and man.get("app_url") == app_out.name)
    segs = {s["name"]: s for s in man.get("segments", [])}
    check("segments names == bootloader/partition_table/app",
          set(segs) == {"bootloader", "partition_table", "app"})
    check("segment bootloader == boot", segs["bootloader"]["offset"] == 0
          and segs["bootloader"]["size"] == len(boot) and segs["bootloader"]["sha256"] == sha(boot))
    check("segment partition_table == pt", segs["partition_table"]["offset"] == 0x8000
          and segs["partition_table"]["size"] == len(pt)
          and segs["partition_table"]["sha256"] == sha(pt))
    check("segment app == app", segs["app"]["offset"] == 0x20000
          and segs["app"]["size"] == len(app) and segs["app"]["sha256"] == sha(bytes(app)))
    check("write.mode == segments", man.get("write", {}).get("mode") == "segments")
    check("write.preserve содержит nvs/phy_init/otadata",
          set(man.get("write", {}).get("preserve", [])) == {"nvs", "phy_init", "otadata"})
    check("write.full_range_flash_wipes_nvs == true",
          man.get("write", {}).get("full_range_flash_wipes_nvs") is True)
    check("nvs/otadata included == false",
          man.get("nvs", {}).get("included") is False
          and man.get("otadata", {}).get("included") is False)
    ota = man.get("ota", {})
    check("ota: chunk=128, window=8, proto=2, capability=ota=1",
          ota.get("chunk") == 128 and ota.get("window") == 8 and ota.get("proto") == 2
          and ota.get("capability") == "ota=1" and ota.get("firstOtaVersion") == "0.3.0")
    # SHA256SUMS
    sums_ok = True
    for line in (rel / "SHA256SUMS").read_text(encoding="utf-8").splitlines():
        if not line.strip():
            continue
        h, name = line.split("  ", 1)
        if sha((rel / name).read_bytes()) != h:
            sums_ok = False
    check("SHA256SUMS: все хэши совпадают", sums_ok)

    # Симуляция флешера: существующий flash с "pairing" в NVS (0xAA), пишем ТОЛЬКО segments.
    flash = bytearray(b"\xaa" * (4 * 1024 * 1024))
    for s in man["segments"]:
        off = s["offset"]
        if s["name"] == "bootloader":
            data = boot
        elif s["name"] == "partition_table":
            data = pt
        else:
            data = bytes(app)
        flash[off:off + len(data)] = data
    check("segments: app/boot/pt записаны, NVS/phy/otadata не тронуты (0xAA)",
          flash[0x9000:0x19000] == b"\xaa" * 0x10000
          and flash[0x19000:0x1A000] == b"\xaa" * 0x1000
          and flash[0x1A000:0x1C000] == b"\xaa" * 0x2000
          and flash[0x20000:0x20000 + len(app)] == bytes(app)
          and flash[0:len(boot)] == boot)
    # Симуляция полной записи 0x0..end: NVS затирается 0xFF -> pairing потерян.
    flash2 = bytearray(b"\xaa" * (4 * 1024 * 1024))
    flash2[0:len(full)] = full
    check("full-range запись 0x0..end затирает NVS (0xFF) — только новая плата",
          flash2[0x9000:0x19000] == b"\xff" * 0x10000)
    print()
    if fails:
        print(f"SELFTEST FAILED: {len(fails)} → {fails}")
        return 1
    print("SELFTEST PASSED: full/segments/manifest/SHA согласованы; segments не трогают NVS.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
