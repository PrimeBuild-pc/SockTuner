# Capability archive

Privacy-safe compatibility reports, split one file per adapter model and driver version. This is the reference for
which hardware SockTuner has real capability data for, and therefore which keywords its
catalog is characterised against. Regenerate with `python tools/build-probe-archive.py`.

Naming: `<vendor>-<model>-<driver version>.json`. A model seen in more than one slot
collapses to a single entry per driver version; the richer record wins across reports.
Source reports are kept under `reports/` for provenance. Collector-script reports are anonymized on import.

`capabilities` carries the structured driver constraints (valid values, min/max/step,
default) that the tuning surface uses. Older probe reports may have only
`ndisProperties`; creating a new compatibility report on that hardware upgrades the entry.

## Physical adapters

| Vendor | Model | Driver | NDIS keywords | Structured capabilities | OS |
| --- | --- | --- | ---: | ---: | --- |
| ASIX | ASIX AX88179 USB 3.0 to Gigabit Ethernet Adapter | 1.18.19.1128 | 25 | — (not reported) | 10.0.26200.0 |
| Intel | Intel(R) Dual Band Wireless-AC 3168 | 19.51.38.2 | 19 | 19 | 10.0.26200.0 |
| Intel | Intel(R) Dual Band Wireless-AC 7265 | 23.40.1.1 | 0 | 19 | 10.0.26300 |
| Intel | Intel(R) Ethernet Connection (17) I219-V | 12.19.2.45 | 0 | 37 | 10.0.22631 |
| Intel | Intel(R) Ethernet Controller (3) I225-V | 2.1.5.12 | 0 | 20 | 10.0.26300 |
| Intel | Intel(R) Ethernet Controller I226-V | 2.1.5.7 | 21 | 21 | 10.0.26200.0 |
| Intel | Intel(R) Wi-Fi 6 AX201 160MHz | 23.20.0.4 | 0 | 19 | 10.0.22631 |
| Intel | Intel(R) Wi-Fi 6E AX210 160MHz | 24.90.0.3 | 0 | 22 | 10.0.26300 |
| Intel | Intel(R) Wi-Fi 7 BE201 320MHz | 24.90.0.3 | 24 | 24 | 10.0.26200.0 |
| MediaTek | HP 5G Sub-6 Cat19 | 2.200.358.2 | 2 | 2 | 10.0.26200.0 |
| MediaTek | MediaTek Wi-Fi 6E MT7922 (RZ616) 160MHz Wireless LAN Card | 3.6.0.1425 | 17 | 17 | 10.0.26300.0 |
| MediaTek | MediaTek Wi-Fi 6E MT7922 160MHz Wireless LAN Card | 3.6.0.1425 | 0 | 17 | 10.0.26300 |
| MediaTek | MediaTek Wi-Fi 7 MT7925 Wireless LAN Card | 5.7.0.4669 | 20 | — (not reported) | 10.0.26200.0 |
| Realtek | Realtek 8822CE Wireless LAN 802.11ac PCI-E NIC | 2024.0.8.146 | 0 | 8 | 10.0.26300 |
| Realtek | Realtek 8852BE Wireless LAN WiFi 6 PCI-E NIC | 6001.15.157.0 | 11 | 11 | 10.0.26200.0 |
| Realtek | Realtek 8852CE WiFi 6E PCI-E NIC | 6001.16.172.0 | 13 | — (not reported) | 10.0.26200.0 |
| Realtek | Realtek 8922AE WiFi 7 PCI-E NIC | 6102.24.146.0 | 12 | 12 | 10.0.26200.0 |
| Realtek | Realtek Gaming 2.5GbE Family Controller | 1125.20.729.2024 | 28 | — (not reported) | 10.0.26200.0 |
| Realtek | Realtek Gaming 2.5GbE Family Controller | 10.73.815.2024 | 31 | 31 | 10.0.26200.0 |
| Realtek | Realtek Gaming 2.5GbE Family Controller | 1125.28.20.1224 | 28 | — (not reported) | 10.0.26200.0 |
| Realtek | Realtek PCIe 2.5GbE Family Controller | 1125.27.50.919 | 30 | 30 | 10.0.26300.0 |
| Realtek | Realtek PCIe 2.5GbE Family Controller | 1125.20.729.2024 | 30 | 30 | 10.0.26200.0 |
| Realtek | Realtek PCIe 2.5GbE Family Controller | 1125.31.50.603 | 30 | 30 | 10.0.26200.0 |
| Realtek | Realtek PCIe 2.5GbE Family Controller | 1125.21.903.2024 | 30 | — (not reported) | 10.0.26200.0 |
| Realtek | Realtek PCIe 2.5GbE Family Controller | 10.79.50.1003 | 33 | 33 | 10.0.26200.0 |
| Realtek | Realtek PCIe GbE Family Controller | 1168.31.50.603 | 0 | 29 | 10.0.26300 |
| Realtek | Realtek PCIe GbE Family Controller | 10.80.50.407 | 0 | 29 | 10.0.26300 |

## Virtual and filter adapters

Kept for completeness; these are not tuning targets.

| Vendor | Model | Driver | NDIS keywords | Structured capabilities |
| --- | --- | --- | ---: | ---: |
| Hyper-V | Hyper-V Virtual Ethernet Adapter | — | 0 | 18 |
| TAP-Windows | TAP-Windows Adapter V9 | 9.27.0.0 | 4 | 4 |

## Coverage

- 27 physical adapter/driver record(s) across 4 vendor(s): ASIX, Intel, MediaTek, Realtek.
- 116 distinct NDIS keywords observed.

### Gaps worth filling

Hardware with no report yet, roughly in order of how common it is among the target users:

- Earlier Intel I225 revisions (I225-V revision 03 and I226-V are covered)
- Realtek RTL8111 (RTL8168 and RTL8125 are covered)
- Killer / Qualcomm Atheros E2500 and E3100, common on gaming boards
- Broadcom, and Aquantia/Marvell 2.5–10GbE
- Intel AX200 / BE200 Wi-Fi (AX210 and BE201 are covered)

### Adding a report

1. In SockTuner, open Preferences → Help improve SockTuner → Create compatibility report.
2. Review the JSON, then drop it into this folder or pass its folder to the build script.
3. Run `python tools/build-probe-archive.py` to file it, split it per model and refresh this index.
4. Run `python tools/build-probe-archive.py --check` to verify regeneration produces no diff.

Current reports contain no persistent device identifiers, network addresses, user paths,
machine name or exact timestamps. Hardware model and driver identity are kept deliberately.
