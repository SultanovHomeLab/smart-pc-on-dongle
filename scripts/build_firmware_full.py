"""Сборка релизных артефактов прошивки Smart PC On Dongle (OTA 0.3.0+).

Из результатов `idf.py build` формирует каталог релиза:
smartpc-<ver>.bin                   — app-only (OTA; ручная заливка app @0x20000)
smartpc-<ver>_bootloader.bin        — bootloader (ROM, @0x0)
smartpc-<ver>_partition_table.bin   — таблица разделов OTA (ROM, @0x8000)
smartpc-full-<ver>.bin              — merged full image для НОВОЙ платы/полного
                                        восстановления: 0x0 bootloader + 0x8000
                                        partition-table + 0x20000 app; промежуток
                                        0x9000..0x20000 (NVS/phy/otadata) = 0xFF.
smartpc-manifest.json               — версия/размеры/SHA256/смещения/url/notes/minVersion
  SHA256SUMS                          — sha256sum-совместимый список

ВАЖНО:
- `full` пишется с 0x0 и перекрывает NVS (0x9000–0x19000) и otadata (0x1A000–0x1C000)
  байтами 0xFF → на новой плате это норма (NVS/otadata пустые), на СОПРЯЖЁННОЙ
  плате ведёт к потере pairing (нужен re-pair). Для сохранения pairing:
  OTA (app-only) или ROM-заливка сегментов: bootloader @0x0, partition-table @0x8000,
  app @0x20000 (NVS/otadata не пишутся) — см. manifest.segments.
- otadata НЕ включается (пустая); при первом старте bootloader без factory грузит
  ota_0 (No factory image, trying OTA 0) и инициализирует otadata.
- Скрипт проверяет, что partitions.csv — OTA-таблица (nvs 0x9000/0x10000,
  phy_init 0x19000/0x1000, otadata 0x1A000/0x2000, ota_0 0x20000/0x1E0000,
  ota_1 0x200000/0x1E0000) и app помещается в слот.

Использование (после `idf.py -C firmware\\alice_idf build`):
  python scripts/build_firmware_full.py
  python scripts/build_firmware_full.py --notes "..." --app-url "" --full-url ""
  python scripts/build_firmware_full.py --out-dir releases/firmware-0.3.0
"""
from __future__ import annotations

import argparse
import datetime as _dt
import hashlib
import json
import re
import struct
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
DEFAULT_BUILD = ROOT / "firmware" / "alice_idf" / "build"
DEFAULT_PARTITIONS = ROOT / "firmware" / "alice_idf" / "partitions.csv"
DEFAULT_CMAKE = ROOT / "firmware" / "alice_idf" / "CMakeLists.txt"
APP_DESC_MAGIC = 0xABCD5432

EXPECTED_LAYOUT = {
    "nvs": ("data", "nvs", 0x9000, 0x10000),
    "phy_init": ("data", "phy", 0x19000, 0x1000),
    "otadata": ("data", "ota", 0x1A000, 0x2000),
    "ota_0": ("app", "ota_0", 0x20000, 0x1E0000),
    "ota_1": ("app", "ota_1", 0x200000, 0x1E0000),
}
APP_OFFSET = 0x20000
BOOTLOADER_OFFSET = 0x0
PARTITION_TABLE_OFFSET = 0x8000
NVS_OFFSET, NVS_SIZE = 0x9000, 0x10000
OTADATA_OFFSET, OTADATA_SIZE = 0x1A000, 0x2000
FLASH_SIZE = 4 * 1024 * 1024


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def read_app_desc(data: bytes):
    """Вернуть (version, project_name) из esp_app_desc_t внутри app-бинаря."""
    for off in (0x20, 0x10, 0x0):
        if len(data) >= off + 0x90 and struct.unpack_from("<I", data, off)[0] == APP_DESC_MAGIC:
            ver = data[off + 0x10:off + 0x30].split(b"\0")[0].decode("ascii", "replace")
            proj = data[off + 0x30:off + 0x50].split(b"\0")[0].decode("ascii", "replace")
            return ver, proj
    return None, None


def parse_partitions_csv(path: Path):
    parts = []
    for raw in path.read_text(encoding="utf-8").splitlines():
        line = raw.split("#", 1)[0].strip()
        if not line:
            continue
        cols = [c.strip() for c in line.split(",")]
        if len(cols) < 5:
            continue
        name, ptype, subtype, off_s, size_s = cols[:5]
        try:
            off = int(off_s, 0)
            size = int(size_s, 0)
        except ValueError:
            continue
        parts.append({"name": name, "type": ptype, "subtype": subtype, "offset": off, "size": size})
    return parts


def validate_ota_layout(partitions_csv: Path):
    parts = {p["name"]: p for p in parse_partitions_csv(partitions_csv)}
    errors = []
    for name, (ptype, subtype, off, size) in EXPECTED_LAYOUT.items():
        p = parts.get(name)
        if p is None:
            errors.append(f"нет раздела {name} в {partitions_csv}")
            continue
        if (p["type"], p["subtype"], p["offset"], p["size"]) != (ptype, subtype, off, size):
            errors.append(
                f"раздел {name}: получено ({p['type']},{p['subtype']},0x{p['offset']:x},0x{p['size']:x}), "
                f"ожидалось ({ptype},{subtype},0x{off:x},0x{size:x})"
            )
    # Перекрытия/границы
    ordered = sorted(parts.values(), key=lambda p: p["offset"])
    for a, b in zip(ordered, ordered[1:]):
        if a["offset"] + a["size"] > b["offset"]:
            errors.append(f"перекрытие разделов {a['name']} и {b['name']}")
    for p in ordered:
        if p["offset"] + p["size"] > FLASH_SIZE:
            errors.append(f"раздел {p['name']} выходит за 4 МБ")
    return errors, parts


def read_version_number(cmake: Path):
    if not cmake.exists():
        return None
    m = re.search(r"set\s*\(\s*PROJECT_VER_NUMBER\s+([0-9]+)\s*\)", cmake.read_text(encoding="utf-8"))
    return int(m.group(1)) if m else None


def read_cmake_ver(cmake: Path):
    if not cmake.exists():
        return None
    m = re.search(r'set\s*\(\s*PROJECT_VER\s+"([^"]+)"\s*\)', cmake.read_text(encoding="utf-8"))
    return m.group(1) if m else None


def pad_to(buf: bytearray, size: int, fill: int = 0xFF):
    if len(buf) < size:
        buf.extend(bytes([fill]) * (size - len(buf)))


def build_full_image(bootloader: bytes, partition_table: bytes, app: bytes) -> bytes:
    if len(bootloader) > PARTITION_TABLE_OFFSET:
        raise SystemExit(f"bootloader ({len(bootloader)}) не влезает до 0x{PARTITION_TABLE_OFFSET:x}")
    if len(partition_table) > (NVS_OFFSET - PARTITION_TABLE_OFFSET):
        raise SystemExit(f"partition table ({len(partition_table)}) не влезает до 0x{NVS_OFFSET:x}")
    total = APP_OFFSET + len(app)
    buf = bytearray(b"\xff" * total)
    buf[BOOTLOADER_OFFSET:BOOTLOADER_OFFSET + len(bootloader)] = bootloader
    buf[PARTITION_TABLE_OFFSET:PARTITION_TABLE_OFFSET + len(partition_table)] = partition_table
    buf[APP_OFFSET:APP_OFFSET + len(app)] = app
    return bytes(buf)


def main() -> int:
    ap = argparse.ArgumentParser(description="Сборка релизных артефактов AlicePC (app-only + full + manifest)")
    ap.add_argument("--build-dir", default=str(DEFAULT_BUILD))
    ap.add_argument("--partitions", default=str(DEFAULT_PARTITIONS))
    ap.add_argument("--cmake", default=str(DEFAULT_CMAKE))
    ap.add_argument("--out-root", default=str(ROOT / "output" / "release"),
                    help="корневой каталог релизов (создаётся <out-root>/<version>)")
    ap.add_argument("--out-dir", default="", help="явный каталог релиза (переопределяет out-root/version)")
    ap.add_argument("--notes", default="")
    ap.add_argument("--channel", default="stable")
    ap.add_argument("--min-version", default="0.3.0",
                    help="минимальная версия прошивки, поддерживающая OTA (для agent/flasher)")
    ap.add_argument("--app-url", default="", help="URL/имя app-образа для публикации (по умолчанию имя файла)")
    ap.add_argument("--full-url", default="", help="URL/имя full-образа для публикации (по умолчанию имя файла)")
    ap.add_argument("--ota-chunk", type=int, default=128,
                    help="chunk в READY (0.3.1+ = 128; 0.3.0 = 120) — для manifest.ota.chunk")
    ap.add_argument("--ota-window", type=int, default=8,
                    help="window в READY (0.3.1+ = 8, окно DATA; 0 — не анонсировать/нет в manifest)")
    args = ap.parse_args()

    build = Path(args.build_dir)
    app_path = build / "alice_matter.bin"
    boot_path = build / "bootloader" / "bootloader.bin"
    pt_path = build / "partition_table" / "partition-table.bin"
    missing = [str(p) for p in (app_path, boot_path, pt_path) if not p.exists()]
    if missing:
        print("ERROR: не найдены артефакты сборки:\n  " + "\n  ".join(missing))
        print("Сначала выполните: idf.py -C firmware\\alice_idf build")
        return 2

    errors, parts = validate_ota_layout(Path(args.partitions))
    if errors:
        print("ERROR: partitions.csv не является ожидаемой OTA-таблицей:")
        for e in errors:
            print("  - " + e)
        print("Сначала перейдите на OTA-таблицу (partitions.csv) и пересоберите проект.")
        return 2

    boot = boot_path.read_bytes()
    pt = pt_path.read_bytes()
    app = app_path.read_bytes()
    ver, proj = read_app_desc(app)
    if proj != "alice_matter":
        print(f"ERROR: app project_name={proj!r}, ожидалось 'alice_matter'")
        return 2
    if not ver:
        print("ERROR: не удалось прочитать версию из esp_app_desc app-бинаря")
        return 2
    cmake_ver = read_cmake_ver(Path(args.cmake))
    if cmake_ver and cmake_ver != ver:
        print(f"ERROR: версия в app ({ver}) != PROJECT_VER в CMakeLists ({cmake_ver})")
        return 2
    if len(app) > parts["ota_0"]["size"]:
        print(f"ERROR: app ({len(app)}) больше слота ota_0 (0x{parts['ota_0']['size']:x})")
        return 2
    if not (1 <= args.ota_chunk <= 128):
        print("ERROR: --ota-chunk вне диапазона 1..128 (максимум прошивки 0.3.1+)")
        return 2
    if args.ota_window < 0 or args.ota_window > 16:
        print("ERROR: --ota-window вне диапазона 0..16")
        return 2
    b64_len = 4 * ((args.ota_chunk + 2) // 3)
    if 19 + b64_len > 192:
        print(f"ERROR: DATA-кадр chunk={args.ota_chunk} не влезает в 192 Б "
              f"(префикс<=19 + base64={b64_len})")
        return 2

    full = build_full_image(boot, pt, app)
    out_dir = Path(args.out_dir) if args.out_dir else Path(args.out_root) / ver
    out_dir.mkdir(parents=True, exist_ok=True)

    # 0.5.0: ребрендинг имён файлов релиза (alicepc/alice_matter -> smartpc).
    app_out = out_dir / f"smartpc-{ver}.bin"
    boot_out = out_dir / f"smartpc-{ver}_bootloader.bin"
    pt_out = out_dir / f"smartpc-{ver}_partition_table.bin"
    full_out = out_dir / f"smartpc-full-{ver}.bin"
    app_out.write_bytes(app)
    boot_out.write_bytes(boot)
    pt_out.write_bytes(pt)
    full_out.write_bytes(full)

    app_sha = sha256_file(app_out)
    boot_sha = sha256_file(boot_out)
    pt_sha = sha256_file(pt_out)
    full_sha = sha256_file(full_out)
    ver_num = read_version_number(Path(args.cmake))

    # OTA-блок manifest: chunk/window — что анонсирует прошивка в READY (0.3.1: 128/8);
    # агент берёт chunk/window из READY, manifest — для UI/валидации/совместимости.
    ota_block = {"chunk": args.ota_chunk, "proto": 2, "capability": "ota=1",
                 "firstOtaVersion": "0.3.0"}
    if args.ota_window > 0:
        ota_block["window"] = args.ota_window

    # Канонический manifest (согласован с агентом и флашером):
    # size/sha256 = full-файл; app_size/app_sha256 = app-only (OTA). Флешер пишет
    # ТОЛЬКО segments (bootloader/partition_table/app) — NVS/phy_init/otadata не трогает.
    manifest = {
        "schemaVersion": 1,
        "product": "Smart PC On Dongle",
        "version": ver,
        "fwVersionNumber": ver_num,
        "minVersion": args.min_version,
        "channel": args.channel,
        "releasedAt": _dt.datetime.now(_dt.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
        "notes": args.notes,
        "size": len(full),
        "sha256": full_sha,
        "full_url": args.full_url or full_out.name,
        "app_size": len(app),
        "app_sha256": app_sha,
        "app_url": args.app_url or app_out.name,
        "segments": [
            {"name": "bootloader", "offset": BOOTLOADER_OFFSET, "size": len(boot),
             "sha256": boot_sha},
            {"name": "partition_table", "offset": PARTITION_TABLE_OFFSET, "size": len(pt),
             "sha256": pt_sha},
            {"name": "app", "offset": APP_OFFSET, "size": len(app), "sha256": app_sha},
        ],
        "ota": ota_block,
        "write": {"mode": "segments", "preserve": ["nvs", "phy_init", "otadata"],
                  "full_range_flash_wipes_nvs": True},
        "flash": {"size": FLASH_SIZE, "mode": "dio", "freq": "80m"},
        "nvs": {"included": False, "offset": NVS_OFFSET, "size": NVS_SIZE},
        "phy_init": {"included": False, "offset": 0x19000, "size": 0x1000},
        "otadata": {"included": False, "offset": OTADATA_OFFSET, "size": OTADATA_SIZE},
    }
    manifest_path = out_dir / "smartpc-manifest.json"
    manifest_path.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")

    sums = [f"{app_sha}  {app_out.name}", f"{boot_sha}  {boot_out.name}",
            f"{pt_sha}  {pt_out.name}", f"{full_sha}  {full_out.name}",
            f"{sha256_file(manifest_path)}  {manifest_path.name}"]
    (out_dir / "SHA256SUMS").write_text("\n".join(sums) + "\n", encoding="utf-8")

    print(f"release: {out_dir}")
    print(f"version: {ver} (number={ver_num}), project={proj}")
    print(f"app : {app_out.name} size={len(app)} sha256={app_sha}")
    print(f"boot: {boot_out.name} size={len(boot)} sha256={boot_sha}")
    print(f"pt  : {pt_out.name} size={len(pt)} sha256={pt_sha}")
    print(f"full: {full_out.name} size={len(full)} sha256={full_sha}")
    print(f"manifest: {manifest_path}")
    print("flasher: писать ТОЛЬКО segments (0x0 bootloader, 0x8000 partition_table, 0x20000 app);")
    print("         NVS 0x9000..0x18FFF / phy_init 0x19000 / otadata 0x1A000..0x1BFFF не трогать;")
    print("         полный диапазон 0x0..end стирает NVS (только новая плата).")
    return 0


if __name__ == "__main__":
    sys.exit(main())
