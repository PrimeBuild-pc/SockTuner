<p align="center">
  <img src="docs/assets/banner.svg" alt="SockTuner banner" width="100%" />
</p>

<p align="center">
  <a href="https://github.com/PrimeBuild-pc/SockTuner/commits/main"><img alt="Last commit" src="https://img.shields.io/github/last-commit/PrimeBuild-pc/SockTuner?logo=git&amp;style=flat-square&amp;labelColor=0d1117&amp;color=2dd4bf&amp;logoColor=2dd4bf"></a>
  <a href="https://github.com/PrimeBuild-pc/SockTuner/stargazers"><img alt="GitHub stars" src="https://img.shields.io/github/stars/PrimeBuild-pc/SockTuner?logo=github&amp;style=flat-square&amp;labelColor=0d1117&amp;color=2dd4bf&amp;logoColor=2dd4bf"></a>
  <a href="https://github.com/PrimeBuild-pc/SockTuner/issues"><img alt="Open issues" src="https://img.shields.io/github/issues/PrimeBuild-pc/SockTuner?logo=github&amp;style=flat-square&amp;labelColor=0d1117&amp;color=2dd4bf&amp;logoColor=2dd4bf"></a>
  <a href="https://discord.gg/FCKQz3yXA4"><img alt="Join the Discord server" src="https://img.shields.io/badge/Discord-join-5865F2?logo=discord&amp;style=flat-square&amp;labelColor=0d1117&amp;color=2dd4bf&amp;logoColor=2dd4bf"></a>
</p>

<p align="center">
  <a href="https://github.com/PrimeBuild-pc/SockTuner/actions/workflows/ci.yml"><img alt="CI" src="https://img.shields.io/github/actions/workflow/status/PrimeBuild-pc/SockTuner/ci.yml?branch=main&amp;logo=githubactions&amp;label=CI&amp;style=flat-square&amp;labelColor=0d1117&amp;logoColor=2dd4bf"></a>
  <a href="https://github.com/PrimeBuild-pc/SockTuner/releases"><img alt="Latest release" src="https://img.shields.io/github/v/release/PrimeBuild-pc/SockTuner?include_prereleases&amp;logo=github&amp;label=release&amp;style=flat-square&amp;labelColor=0d1117&amp;color=2dd4bf&amp;logoColor=2dd4bf"></a>
  <a href="https://github.com/PrimeBuild-pc/SockTuner/releases"><img alt="Total downloads" src="https://img.shields.io/github/downloads-pre/PrimeBuild-pc/SockTuner/total?logo=github&amp;label=downloads&amp;style=flat-square&amp;labelColor=0d1117&amp;color=2dd4bf&amp;logoColor=2dd4bf"></a>
  <a href="LICENSE"><img alt="GPL v3 license" src="https://img.shields.io/badge/license-GPLv3-2ea44f?style=flat-square&labelColor=0d1117&color=2dd4bf"></a>
  <img alt="Windows 10 and 11 x64" src="https://img.shields.io/badge/Windows-10%20%7C%2011%20x64-0078D4?logo=windows&amp;style=flat-square&amp;labelColor=0d1117&amp;color=2dd4bf&amp;logoColor=2dd4bf">
  <img alt=".NET 10 LTS" src="https://img.shields.io/badge/.NET-10%20LTS-512BD4?logo=dotnet&amp;style=flat-square&amp;labelColor=0d1117&amp;color=2dd4bf&amp;logoColor=2dd4bf">
  <a href="#features"><img alt="Available in 20 languages" src="https://img.shields.io/badge/languages-20-F59E0B?logo=googletranslate&amp;style=flat-square&amp;labelColor=0d1117&amp;color=2dd4bf&amp;logoColor=2dd4bf"></a>
</p>

<p align="center">
  <b>See what your Windows network stack is really doing — then change it safely, or not at all.</b><br>
  Inventory, gaming diagnostics and reversible NIC tuning in one native app.
</p>

<p align="center">
  <a href="https://github.com/PrimeBuild-pc/SockTuner/releases"><img src="docs/assets/download.svg" alt="Download the latest SockTuner beta for Windows" width="300" height="60"></a>
</p>

<p align="center">
  <a href="#gallery">Gallery</a> ·
  <a href="#features">Features</a> ·
  <a href="#how-a-change-is-applied">Safety</a> ·
  <a href="#getting-started">Getting started</a> ·
  <a href="#help-improve-hardware-compatibility">Compatibility reports</a> ·
  <a href="#building-from-source">Build</a>
</p>

> [!WARNING]
> **SockTuner is a community beta, not production software.** Read-only inventory and diagnostics are
> the main surface. Tuning is experimental and changes live network settings: applying a NIC property
> restarts that adapter and briefly drops its link, so never apply a change through the connection
> being changed. Tuning writes need consent and elevation and are snapshotted, verified, audited and
> reversible. Optional driver-store cleanup has a separate confirmation and protects in-use packages,
> but removed packages cannot be restored automatically. [Host diagnostics and cleanup](docs/HOST-DIAGNOSTICS.md).

## Gallery

<table>
  <tr>
    <td colspan="3"><a href="docs/assets/screenshots/home.png"><img src="docs/assets/screenshots/home.png" alt="Home after the complete check: verdict, ping, stability, packet loss and each step done" width="100%"></a></td>
  </tr>
  <tr>
    <td colspan="3" align="center"><b>Home</b> — connection checks with an optional speed test</td>
  </tr>
  <tr>
    <td width="33%"><a href="docs/assets/screenshots/games-tiles.png"><img src="docs/assets/screenshots/games-tiles.png" alt="Games Play with game tiles and the ping, jitter and loss tiles" width="100%"></a></td>
    <td width="33%"><a href="docs/assets/screenshots/games-map.png"><img src="docs/assets/screenshots/games-map.png" alt="Games Play map with your position" width="100%"></a></td>
    <td width="33%"><a href="docs/assets/screenshots/games-sessions.png"><img src="docs/assets/screenshots/games-sessions.png" alt="Recorded game sessions and the weekday × hour ping heatmap" width="100%"></a></td>
  </tr>
  <tr>
    <td align="center"><b>Games › Play</b></td>
    <td align="center"><b>Game map</b></td>
    <td align="center"><b>Sessions and when ping is worst</b></td>
  </tr>
  <tr>
    <td width="33%"><a href="docs/assets/screenshots/region-filter.png"><img src="docs/assets/screenshots/region-filter.png" alt="Region filter map with servers seen in matches and the server list" width="100%"></a></td>
    <td width="33%"><a href="docs/assets/screenshots/routes.png"><img src="docs/assets/screenshots/routes.png" alt="Routes comparing the connections on this PC to one server" width="100%"></a></td>
    <td width="33%"><a href="docs/assets/screenshots/devices.png"><img src="docs/assets/screenshots/devices.png" alt="Devices on the home network with the network map" width="100%"></a></td>
  </tr>
  <tr>
    <td align="center"><b>Region filter</b></td>
    <td align="center"><b>Routes</b></td>
    <td align="center"><b>Devices</b></td>
  </tr>
  <tr>
    <td width="33%"><a href="docs/assets/screenshots/bufferbloat.png"><img src="docs/assets/screenshots/bufferbloat.png" alt="Bufferbloat grade with what works on this line" width="100%"></a></td>
    <td width="33%"><a href="docs/assets/screenshots/dns-resolvers.png"><img src="docs/assets/screenshots/dns-resolvers.png" alt="DNS resolver benchmark with the verdict" width="100%"></a></td>
    <td width="33%"><a href="docs/assets/screenshots/optimize-presets.png"><img src="docs/assets/screenshots/optimize-presets.png" alt="Optimize presets for gaming, streaming and calls" width="100%"></a></td>
  </tr>
  <tr>
    <td align="center"><b>Bufferbloat</b></td>
    <td align="center"><b>DNS resolvers</b></td>
    <td align="center"><b>Optimize</b></td>
  </tr>
  <tr>
    <td width="33%"><a href="docs/assets/screenshots/tuning-plan.png"><img src="docs/assets/screenshots/tuning-plan.png" alt="Tuning plan listing driver-advertised NIC properties" width="100%"></a></td>
    <td width="33%"><a href="docs/assets/screenshots/history.png"><img src="docs/assets/screenshots/history.png" alt="Diagnostic run history for comparison" width="100%"></a></td>
    <td width="33%"></td>
  </tr>
  <tr>
    <td align="center"><b>Tuning plan</b></td>
    <td align="center"><b>History & comparison</b></td>
    <td></td>
  </tr>
</table>

Captured in dark mode on a Windows 11 test VM after real measurements. Game sessions, servers and the map position are invented sample data with documentation addresses (203.0.113.0/24, 198.51.100.0/24).

<sub>Captured on 2026-10-30 from the self-contained 0.9.0-alpha.8 Release candidate (<a href="https://github.com/PrimeBuild-pc/SockTuner/commit/851adc89790c0b386776bfd3c121f51f6ece6701">source at 851adc8</a>). Diagnostics are shown before a run; no live settings were changed.</sub>

## Who it is for

Tweakers, technicians, competitive players, system integrators and power users who want one place to
inspect and control the Windows networking stack, network adapters and NIC driver settings.

It is not a "make my ping lower" button. Network settings depend on the workload, driver, OS and
topology: disabling RSS, ECN, auto-tuning, offloads or interrupt moderation is not universally
better, Nagle changes only affect TCP while most games use UDP, and no client-side setting replaces
router-side SQM for bufferbloat. SockTuner shows the evidence and the trade-off, and leaves the call
to you.

## Features

| Area | What you get |
| --- | --- |
| **Inventory** | Adapters, routes, interfaces, DNS, network profiles, bindings, NIC counters, TCP templates and globals, QoS policies, offloads, interrupts, Winsock catalog, driver identity and every driver-advertised NDIS property — read natively, no third-party tools |
| **Gaming diagnostics** | One check walks the path layer by layer (PC/NIC, LAN or Wi-Fi, router, access link, ISP, route, server) with latency, loss and jitter percentiles, DNS and TCP timing, path MTU (and whether your own adapter's MTU is what limits it), route quality and a playability verdict against the game's tick rate |
| **Game ports & NAT** | Opt-in IPv4 UDP observations on a chosen local port, game/platform port references, controlled alternate-port checks and security-ranked guidance — no misleading universal Open/Strict grade or automatic router changes. [Method and limits](docs/NAT-DIAGNOSTICS.md) |
| **Wi-Fi diagnostics** | Passive WLAN data from the Windows cache — signal, rate, band, nearby channel pressure and a channel map of who overlaps your network, the least busy channel for the router and a room-by-room signal check — without triggering a scan |
| **Host diagnostics** | Core Windows network services that are disabled or locked, and adapters with a Device Manager problem such as code 56, with manual repair steps; TCP connection ownership; opt-in, simultaneous ETW/latency observations with repeated-evidence gating for affinity or ancillary-device disable. Independent, optional cleanup of unused older driver packages protects all in-use versions. Every Apply needs user approval; package removal has no automatic undo. [Method and safeguards](docs/HOST-DIAGNOSTICS.md) |
| **Throughput & bufferbloat** | Opt-in loaded-latency and throughput tests graded on the Waveform scale; LibreQoS (JSON) and Waveform (CSV) exports can be imported, graded by the same code and compared with an earlier run; a one-versus-eight connection comparison tells a per-connection cap from a capped TCP receive window |
| **UDP quality** | Authenticated UDP measurements to a responder you choose, separate upload/download loss, RTT/jitter and baseline comparison. The portable package includes the responder and [setup instructions](src/SockTuner.UdpResponder/README.md) |
| **Games** | Pick your game (CS2, Valorant, Fortnite, Call of Duty, Apex Legends, League of Legends, Rocket League): SockTuner finds the match server from the game's own connections, names its region or Valve relay on an offline map, shows how unevenly the server's packets arrive and lists every UDP flow of the game, keeps those measurements to compare and export, reads a .pcap or .pcapng capture you choose (consoles, another PC; packet headers only, SockTuner captures no packets itself), judges ping, jitter and loss against the game's tick rate and records sessions with a weekday × hour ping heatmap. **Match** records a whole match from the notification area and shows one result with the measured figures (early: [help us test it](https://github.com/PrimeBuild-pc/SockTuner/issues/172)) |
| **Region filter** | Block far or slow match servers with an outbound Windows Firewall rule on the game's executable, by distance, ping or your own allow/block list, through the same preview, consent, snapshot and rollback; an emergency switch on Home turns it off |
| **Routes** | Compare the direct connection with your other lines (Wi-Fi next to Ethernet, a tethered phone), Cloudflare WARP, WireGuard, Tailscale or ZeroTier paths already on the PC, to the same server; SockTuner never switches a VPN, and says which interface metric makes Windows use the faster line |
| **Home network** | Devices on your network (on-demand ARP scan, names, makers from the IEEE list, renamable), who is using the network right now per app, a bufferbloat grade with what works on the line (calls, 4K, gaming), and simple Wi-Fi and NAT verdicts |
| **While you play** | Optional always-on-top overlay (no hooks into the game), a tray icon with the current ping, loss/jitter notifications, Wi-Fi drop and access-point switch alerts counted per session and a Windows Update download cap while a game runs, restored when it closes |
| **DNS resolvers** | Benchmark configured and extra resolvers, apply the fastest one, switch to a filtering resolver (AdGuard DNS, Quad9) or restore DHCP; check whether the resolver in use redirects missing names and validates DNSSEC |
| **Presets** | Four use-case presets in Optimize (gaming, aggressive gaming, streaming, calls); each previews the exact changes before the same reversible write path applies them |
| **Recommendations** | Ranked, evidence-based suggestions sent to the tuning plan, plus router guidance where the fix is not on the PC |
| **Tuning** | Driver-advertised NIC properties, interface state and power, QoS policies (including the value that makes Windows apply them outside a domain network, after a reboot) and interrupt affinity, all through one allowlisted, reversible write path; finds network values and a startup task left by other tweaking tools, offers to restore the Windows default for the values and only reports the task |
| **Records** | Versioned reports, local history, before/after comparison, trends, drift checks, continuous monitoring with a watchdog that can record (opt-in) which apps were using the network when an alarm fires, and redacted exports |
| **Languages** | English, Tiếng Việt, 繁體中文, 简体中文, Русский, Français, Deutsch, עברית, 한국어, Español, 日本語, Polski, Português (Brasil), Türkçe, العربية, Bahasa Indonesia, Italiano, فارسی, Magyar, Українська |

## How a change is applied

Start with **Home → Check my connection**. No symptom questionnaire or server address is required.
Windows selects the interface used to reach the public reference; SockTuner shows that choice, driver,
observations, uncertainty and suggested next steps. The check measures DNS without applying a resolver.
The speed test is off by default. Enabling it sends download and upload traffic to
`speed.cloudflare.com` (up to 800 MB of downloads, plus uploads). **Review suggested actions** offers individual unchecked changes derived from that run;
leaving all unchecked is a valid result. A manual use-case profile remains an explicit advanced choice.

1. **Choose** the relevant measured actions. Ordinary NIC writes require an archived physical model,
   driver identity and matching live constraints. Selected unarchived power/offload and Intel/Realtek
   templates are available as explicitly experimental choices when the installed driver advertises
   valid values. They require confirmation and do not mark the hardware as verified. The balanced
   gaming preset preserves wake-on-LAN and leaves offloads unchanged; the aggressive preset is an
   opt-in trial with before/after measurement and rollback.
2. **Preview** builds a dry run through a read-only store: current versus proposed, what rollback would
   restore, and the restart requirement.
3. **Apply** asks for the one-time preview consent, then elevates. High-risk or experimental changes need
   `APPLY` typed to confirm, and so does any change made over a remote session.
4. The **elevated worker** re-reads the driver, refuses anything it no longer advertises or that drifted
   since the preview, writes, reads the value back, records an audit entry, then restarts the adapter
   and checks it returns to its previous link state.
5. **Undo** any tuning audit entry to exactly the values it captured.

Driver-store cleanup and ancillary-device disable are separately confirmed host actions, not tuning
transactions with automatic undo. Cleanup only removes unused older packages; disabled devices can
be re-enabled from Device Manager. Neither action runs automatically.

SockTuner never invents a value or a range. Uncharacterised NIC properties are read-only.

**Measure a change** collects three baseline runs before you apply one setting in the tuning plan.
Keep the window open to repeat the series under the same conditions. The comparison shows the median
and range for each metric and treats overlapping ranges or differences below the measurement floor as
inconclusive. The audit history offers exact-value rollback for reversible actions.
See [diagnosis method and verification](docs/AUTOMATIC-DIAGNOSIS.md).

### Change lifecycle at a glance

Nothing is written until you preview and confirm it. The app starts elevated (UAC appears at launch), re-checks the driver at apply time, reads each value back, and every change can be undone from the audit history.

```mermaid
flowchart TD
    S["App starts elevated, UAC at launch"] --> A["Check my connection"] --> B["Suggested actions, all unchecked"]
    B --> C["You choose individual changes"]
    C --> D["Preview: dry run on a read-only store"]
    D --> E["Apply: one-time preview consent"]
    E --> F{"High-risk, experimental or remote?"}
    F -- "yes" --> G["Type APPLY to confirm"]
    F -- "no" --> H
    G --> H["Elevated worker re-reads the driver"]
    H --> I{"Value still advertised and unchanged since preview?"}
    I -- "no" --> J["Refused, nothing written"]
    I -- "yes" --> K["Write, then read the value back"]
    K --> L["Audit entry recorded"]
    L --> M["Restart adapter and check the link returns"]
    M --> N["Measure a change: median and range"]
    L -. "any time" .-> O["Undo to the exact captured values"]
```

## Getting started

**Requirements:** Windows 10 22H2 or a supported Windows 11 release, x64. The app and the optional
UDP responder are self-contained executables: no separate .NET runtime installation is needed.

1. Download the latest `SockTuner-<version>-win-x64.zip` from
   [Releases](https://github.com/PrimeBuild-pc/SockTuner/releases) and extract it.
2. Preview builds are not code-signed yet, so SmartScreen will warn on first launch. Check the archive
   against the `.sha256` file published next to it before running it.
3. Start `SockTuner.exe` and approve the Windows UAC prompt at launch. System actions use that
   session’s administrator permissions. Live network writes still require the in-app notice
   (shown at the first write, or from **Preferences → Live network changes**) and the applicable
   action confirmation.
4. For UDP quality, enable Advanced mode and run `UdpResponder/SockTuner.UdpResponder.exe` on a
   second computer using the included README. The app does not create firewall rules or install a service.

**Updates:** **Preferences → Updates** checks the stable or preview channel on GitHub Releases. Automatic
installation verifies the SHA-256 checksum and requires both the installed app and the update to be
signed by the same publisher, so it becomes available once releases are signed.

## Help improve hardware compatibility

For general troubleshooting, choose **Export → Export support report…**. The preview shows the exact JSON you can save. It includes adapter types, counts and recent diagnostic timings, plus counts for selected app log events. It excludes device and network names, addresses, file paths and log messages.

SockTuner exposes only settings the installed NIC driver actually advertises, so it needs reports from
real hardware — especially **Intel I219/I225/I226**, **Realtek RTL8111/RTL8125**, **Killer/Qualcomm**,
**Broadcom** and **Marvell** adapters, and any machine on **Windows 10**.

1. Refresh the inventory, then open **Preferences → Help improve SockTuner**.
2. Choose **Create compatibility report**, review the plain-text JSON, and let SockTuner open the
   GitHub issue form.
3. Attach the JSON file to the issue.

The report contains the adapter model, driver version, OS version, and driver-advertised keywords and
constraints. It excludes current setting values, persistent adapter and PnP identifiers, MAC and IP
addresses, routes, DNS servers, INF and user paths, machine name and exact timestamps. Creating it is
read-only. The [capability archive](alpha-tester-output/INDEX.md) lists the hardware covered so far.

### Hardware covered so far

SockTuner shows **Verified adapter** next to an adapter whose model is in this list, and **Adapter not verified**
for any other physical adapter. Those remain diagnostic targets; only the explicitly experimental
template allowlist can offer unarchived writes, always bounded by the live driver and user confirmation.
Verified means the driver's properties were captured on real hardware and characterised — not that every
setting helps. Even a verified model needs the exact characterised driver and matching structured
property constraints before a write is allowed. Older reports with only keyword names cannot authorise
writes. The list is regenerated from the [capability archive](alpha-tester-output/INDEX.md).

| Vendor | Adapter | Driver versions seen |
| --- | --- | --- |
| ASIX | AX88179 USB 3.0 Gigabit Ethernet | 1.18.19.1128 |
| Intel | Ethernet Connection (17) I219-V | 12.19.2.45 |
| Intel | Ethernet Controller (3) I225-V | 2.1.5.12 |
| Intel | Ethernet Controller I226-V | 2.1.5.7 |
| Intel | Dual Band Wireless-AC 3168 | 19.51.38.2 |
| Intel | Dual Band Wireless-AC 7265 | 23.40.1.1 |
| Intel | Wi-Fi 6 AX201 | 23.20.0.4 |
| Intel | Wi-Fi 6E AX210 | 24.90.0.3 |
| Intel | Wi-Fi 7 BE201 | 24.90.0.3 |
| MediaTek | Wi-Fi 6E MT7922 (including RZ616) | 3.6.0.1425 |
| MediaTek | Wi-Fi 7 MT7925 | 5.7.0.4669 |
| MediaTek | HP 5G Sub-6 Cat19 (mobile broadband) | 2.200.358.2 |
| Realtek | PCIe GbE Family Controller (RTL8168) | 10.80.50.407, 1168.31.50.603 |
| Realtek | PCIe 2.5GbE Family Controller (RTL8125) | 10.79.50.1003, 1125.20.729.2024, 1125.21.903.2024, 1125.27.50.919, 1125.31.50.603 |
| Realtek | Gaming 2.5GbE Family Controller | 10.73.815.2024, 1125.20.729.2024, 1125.28.20.1224 |
| Realtek | 8822CE Wi-Fi 5 | 2024.0.8.146 |
| Realtek | 8852BE Wi-Fi 6 | 6001.15.157.0 |
| Realtek | 8852CE Wi-Fi 6E | 6001.16.172.0 |
| Realtek | 8922AE Wi-Fi 7 | 6102.24.146.0 |

Still missing: earlier Intel I225 revisions, Realtek RTL8111, Killer/Qualcomm, Broadcom, Aquantia/Marvell, Intel Wi-Fi
AX200 and BE200, and Windows 10. If your adapter says "not verified", use **Report this adapter…** in the Tuning plan.

## Building from source

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) on Windows.

```powershell
git clone https://github.com/PrimeBuild-pc/SockTuner.git
cd SockTuner
dotnet build SockTuner.sln
dotnet test SockTuner.sln
dotnet run --project src/SockTuner
```

Built with C#, WPF and the Fluent theme: a mature, native toolkit for a Windows-only administrative
tool, with no browser runtime. Read the [architecture](docs/ARCHITECTURE.md) for how inventory,
diagnostics and the write path fit together.

## Support the project

SockTuner is free and open source. If it helps you, you can support its development:

[![Ko-fi](https://img.shields.io/badge/Support-Ko--fi-FF5E5B?logo=ko-fi&style=flat-square&labelColor=0d1117&color=2dd4bf&logoColor=2dd4bf)](https://ko-fi.com/primebuild) [![PayPal](https://img.shields.io/badge/Support-PayPal-0070BA?logo=paypal&style=flat-square&labelColor=0d1117&color=2dd4bf&logoColor=2dd4bf)](https://paypal.me/PrimeBuildOfficial)

## License

Copyright (C) 2026 PrimeBuild. Licensed under the [GNU General Public License v3.0](LICENSE) (GPL-3.0-only), provided without warranty. Versions released under the MIT License remain available under those terms. Compatibility reports and bug reports are welcome through the GitHub issue forms; see
[SECURITY.md](SECURITY.md) for reporting vulnerabilities.

Names and logos are not covered by the license: see the [trademark policy](docs/legal/TRADEMARK.md).

Bundled data: IP geolocation by [DB-IP.com](https://db-ip.com) (CC BY 4.0), country outlines from
[Natural Earth](https://www.naturalearthdata.com) (public domain), device makers from the IEEE OUI registry.
`tools/build-geodata.py` rebuilds them before a release.
