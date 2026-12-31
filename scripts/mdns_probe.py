"""Кратко посмотреть, какие Matter-сервисы объявляет устройство в локальной сети."""

from __future__ import annotations

import time

from zeroconf import ServiceBrowser, ServiceListener, Zeroconf


class Listener(ServiceListener):
    def add_service(self, zc: Zeroconf, service_type: str, name: str) -> None:
        info = zc.get_service_info(service_type, name)
        if info is None:
            print(f"{service_type}: {name} (нет данных)", flush=True)
            return
        addresses = [str(addr) for addr in info.parsed_addresses()]
        print(f"{service_type}: {name} -> {addresses} port={info.port}", flush=True)

    def update_service(self, zc: Zeroconf, service_type: str, name: str) -> None:
        pass

    def remove_service(self, zc: Zeroconf, service_type: str, name: str) -> None:
        pass


def main() -> None:
    zc = Zeroconf()
    try:
        for service_type in ("_matter._tcp.local.", "_matterc._udp.local."):
            print(f"Ищу {service_type}", flush=True)
            ServiceBrowser(zc, service_type, Listener())
        time.sleep(8)
    finally:
        zc.close()


if __name__ == "__main__":
    main()
