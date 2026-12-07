# Gaming network features

## Scope of 0.9.0-beta.3

The guided diagnosis and before/after checks reuse Windows diagnostics, the loaded-RTT and throughput probe, and the audited local tuning plan. Router SQM remains a manual change. Players can select a Windows TCP connection, import a supported capture with a remote endpoint (including UDP), or enter a known address. The capture can supply an estimated region. Compare ICMP observations with the game's telemetry before attributing loss to the match.

## Active geographic filtering is deferred

Start with passive identification for each supported game. Label and capture login, queue, server assignment, live match, in-game voice, reconnect and exit. Compare Windows process and network tuples with game logs, known endpoints or an independent capture. Repeat across regions, IPv4/IPv6, direct paths, shared relays and different modes. Record identification and region errors, unknowns, and when match and service traffic share an address or relay. Keep unknown and shared endpoints out of block rules.

Agree on identification and match completion criteria per game before testing block rules. Run filtered and unfiltered sessions with the same region and mode. Compare queue times, successful joins, disconnects, login, voice and relay use. Exercise immediate disable and fail-open behavior on ambiguous endpoints and app exit. Resume with repeatable passive results, compatible test games and permission to exercise their online services. Console traffic requires a separate on-path observer.

## Routing through a node is deferred

Use a controlled relay and the same destination address, port and protocol for direct and relayed trials. Pair and alternate direct and relayed runs on the same connection at several times of day. Fix the sample duration and load and capture path, median and p95 RTT, jitter, loss, overhead, throughput where relevant and whether the session stays up. Report paired deltas and their variability, including cases where the relay adds latency. Resume with a controllable endpoint, permission for end-to-end testing and a relay with acceptable egress, regional transit, security and monitoring.

## Redundant paths are deferred

Use two independent uplinks and one common egress peer that can authenticate and deduplicate by flow and packet identity before delivery. Record the two paths and the exit mapping. Compare each single path with redundant delivery under no impairment, controlled delay or loss, and a temporary outage of either link. Check that the destination receives at most one copy and sees a stable session while the peer records duplicates and late packets. Report residual loss, p95 RTT, reordering, recovery time and bytes per uplink. Two local links behind one WAN only validate local path diversity. Resume after a repeatable relay experiment and access to independent uplinks, a common peer and controlled impairments.

Feasibility references. [NetForge PC](https://forgetech.top/netforge) · [NetForge Router](https://forgetech.top/netforge-router) · [OpenWrt SQM](https://openwrt.org/docs/guide-user/network/traffic-shaping/sqm).
