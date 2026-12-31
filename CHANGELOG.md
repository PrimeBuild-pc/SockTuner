# Changelog

## 0.9.0-beta.11

- Judge the game server's update arrivals against the game's tick rate after the UDP search, list every UDP flow the game had, and mark UDP port 443 as usually QUIC (#154).
- Keep the figures of each game server measurement on this PC, compare measurements of the same game and export them as CSV or HTML (#154).
- Chart the longest gap between server packets in each second, on screen and in the HTML report (#154).
- Open a .pcap or .pcapng capture made elsewhere (consoles, another PC), optionally only a time range, and judge its game flow; only packet headers are read and SockTuner still captures no packets itself (#154).
- Optionally keep running in the notification area when closed, with a Quit command on its icon; only one copy of the window runs at a time (#160).
- Games > Match: pick a game and start once. SockTuner waits in the notification area, records the match until the game closes, shows one result screen with measured figures, offers to test the settings on and off and apply what helps, and checks a kept change against later matches (#163).
- In a match, count a pause in the server's updates only when it lasts five server updates (at least 50 ms), and ignore the waits of a connection that is still loading (#163).

## 0.9.0-beta.10

- Time the packets of a game's UDP flow with the trace's own clock. Real-time tracing delivers events in batches, which distorted the measured gaps.
- Show how unevenly the game server's packets arrived after finding it on the Games page. Nothing is shown when Windows dropped events or too few packets arrived.
- Say when the measured path MTU is limited by a network adapter set below 1500 bytes, and do not suggest lowering the MTU in that case.
- List four more legacy TCP and DNS values among those left by other tweaking tools, and report the "Disable Realtek CLKREQ at Boot" scheduled task without deleting it.

## 0.9.0-beta.9

- Find network values left by other tweaking tools in the Tuning Plan and restore the Windows default through the usual preview, apply and Undo (#146).
- Show which apps were using the network, adapter errors and link changes when a continuous monitor alarm fires. Recording is opt-in (#145).
- Run network captures in private trace sessions so they no longer stop other tracing tools, warn when Windows drops events, and leave loopback traffic out (#143).
- Recommend the interrupt affinity core by physical core, so the idle thread of a busy core is no longer reported as the quietest (#144).
- Translate the continuous monitor's alerts and run summary (#148).
- Allow writes on archived adapters whose driver reports a SUBSYS the archive does not record. Vendor, device, revision, driver and value limits are still checked (#141).
- Add Intel Wi-Fi 7 BE201 and HP 5G Sub-6 Cat19 to the adapter archive (#140).

- Check the core Windows network services and the state of each network adapter. SockTuner reports services that are disabled or locked by Deny permissions and adapters stuck in code 56, and lists the manual repair steps in Host diagnostics and in the exported checklist.
- Fix DSCP policies having no effect. Windows did not load them because two IP prefix length values were missing; queue each existing SockTuner policy again with the same settings.
- Queue the `Do not use NLA` value together with a QoS policy when it is absent, and warn when it is missing: without it Windows marks nothing outside a domain network. It takes effect after a reboot.

## 0.9.0-beta.8

- Add 15 interface languages, 20 in total, with right-to-left layout for Arabic, Persian and Hebrew (#137).
- Turn LibreQoS and Waveform bufferbloat reports into a suggested next step, and do not show a zero ping when every timeline probe was lost (#136).
- Add Intel I225-V, Wireless-AC 7265, AX210 and Realtek 8822CE to the adapter archive, with a second Realtek PCIe GbE driver (#134).

## 0.9.0-beta.7

- Request administrator privileges once when SockTuner starts. Administrative actions use the existing privileges.
- Keep the full DPC/ISR checkbox label readable when the diagnosis window is narrow.
- Simplify the Tuning Plan, use the SockTuner theme for dialogs, and link host diagnostics to related network tools.

## 0.9.0-beta.6

- Update the Windows management library to System.Management 11.0.1.
- Update the test SDK and xUnit runner. Run the portable-removal tests separately from the worker-startup test so a worker launched by the suite cannot block removal.

## 0.9.0-beta.5

- Preserve Undo across interrupted changes and recoveries. Portable removal checks the package manifest before deleting program files and protects outstanding Undo records.
- Keep Home diagnostics read-only, let the user choose whether to run a speed test, reject invalid DNS replies, and explain when the active Windows TCP template is inferred.
- Track the temporary Windows Update limit in the change history and restore it without overwriting an external policy change. The limit can now be applied on systems that do not yet have a Delivery Optimization policy key.
- Keep keyboard focus in the welcome tour, show match measurements in the current game session, and preview a redacted support report before exporting.
- Compare one setting change across three measurements before and three after. Show when normal variation makes the result inconclusive.

## 0.9.0-beta.3

- Show a likely lag location and the next step in Gaming diagnostics. Link directly to the audited before/after verification after a local change.
- Show the match endpoint, estimated region from a capture when available, and measured ICMP RTT, jitter and probe loss.
- Compare idle and loaded p95 RTT and throughput before and after a manual SQM change when both runs are comparable.
- Expand PCI vendor identification, localize presets and recommendation previews, and retain hardware constraints when merging sparse reports.
- Add Italian as an interface language (#57).
- Add a complete removal in Preferences for the portable build: settings, history, logs, change audit, downloaded updates, `socktuner-*` temporary files and optionally the packaged program files. The shared PrimeBuild folder is removed only when empty, and SockTuner warns when an applied change could no longer be rolled back (#63).

Validation on Windows 11 used the extracted x64 portable package. The match view was checked in its empty, measuring and completed states with keyboard navigation. A loopback HTTP transfer exercised the SQM baseline and repeat flow, and the packaged UDP responder returned all 100 authenticated loopback probes. Physical NIC writes, a router SQM change and Internet NAT between households require separate tests.

## 0.9.0-beta.2 — 2026-11-07

- Add native authenticated UDP quality measurements with separate upload/download loss, RTT median/P95, jitter, late echoes, duplicates, reordering and local scheduling delays.
- Add baseline/repeat comparison and JSON export without the responder key. Disable tuning writes while UDP measurements are running.
- Include a self-contained Windows x64 UDP responder in the portable package under `UdpResponder/`, with setup instructions and a command-line client.
- Add a balanced gaming preset and mark the aggressive gaming preset as experimental, including its provenance through preview, confirmation and audit.
- Offer selected unarchived Intel/Realtek templates only with live driver constraints and experimental warnings; hardware verification is not inferred from a template.
- Replace automatic legacy `PnPCapabilities=24` proposals with driver-advertised power controls, preserving wake-on-LAN. Retain the legacy backend for existing audit recovery.
- Keep EnablePME as a separate experimental manual wake control. Offload changes remain explicit trials; comparisons do not certify performance gains.

Validation: 989 .NET tests passed with 14 pre-existing skips, native Windows UI smoke tests, protocol loss/authentication/cancellation tests, and two real PC-to-Windows-VM LAN runs of 600 packets each with no observed loss. These results do not establish Internet-path quality or tuning benefits on physical NICs.

This release remains an unsigned community beta. Existing settings are preserved on upgrade; changing the selected preset does not reset previous settings. Use recorded audit rollback when reverting applied changes. The responder requires a second endpoint selected by the user and does not automatically open firewall ports.

## 0.9.0-beta.1 — 2026-11-06

- Add automatic diagnosis, Windows-selected interface context and individual guided changes.
- Require characterised hardware and matching live constraints for ordinary NIC writes.
- Strengthen before/after comparisons and dedicated worker backend validation.

See [the beta.1 release](https://github.com/PrimeBuild-pc/SockTuner/releases/tag/v0.9.0-beta.1) for its full notes.
