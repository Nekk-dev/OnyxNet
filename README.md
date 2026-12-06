# ONYXNET

Network Intelligence & Security Monitoring for Windows, part of the ONYX software family.
*See everything connected. Understand everything happening.*

Windows 10/11 desktop app: C# / .NET 10, WPF, MVVM, SQLite. Runs as the current user; elevation is requested only
for individual actions that need it, after an explanation and explicit confirmation.

## Status (version 1.0.0, in development)

| Area | State |
| --- | --- |
| Phase 1 – Foundation (solution, design system, shell, navigation, status bar, DI, logging, SQLite) | Implemented |
| Phase 2 – Connection engine (TCP/UDP, IPv4/IPv6, PID mapping, process details, Connections UI, filters, details) | Implemented |
| Phase 3 – Port Inspector and Devices (local ports, LAN scanner, exposure overview, device discovery and history) | Implemented, see below |
| Phase 4 – Traffic Analytics (adapter throughput, history, retention) | Implemented, see below |
| Phase 5 – Security Center (rule-based alerts, firewall state) | Implemented, see below |
| Phase 6 – Network Map and P2P Tracker | Not started |
| Phase 7 – Installer, signing, release | Not started |

### What works today

* Navigation across all nine pages, bottom status bar driven by real engine state (Ready / Monitoring / Paused / Limited permissions / Error, privilege level, version, engine status).
* **Connections**: TCP (IPv4 + IPv6) with owning PID, all TCP states, UDP bound endpoints. Search by process/PID/path, IP, port; filter by protocol, state, application, local vs external. Detail panel with process path, embedded-signature info, first-observed time, on-demand reverse DNS, copy actions, open location, process details, trusted list, and firewall rule creation (explicit confirmation + UAC).
* **Dashboard**: active connections, listening ports, connections over time, TCP/UDP split, connections per application and a recent-activity feed, all from live data. Statistics that need later phases are labelled "Unavailable".
* **Settings**: refresh interval (persisted, applied live), trusted process list, data/log locations, engine and privilege status. Everything else is labelled "Not available in this version".

### Phase 3 additions

* **Port Inspector**: *Local Ports* (listening TCP, bound UDP, established connections, with a binding/reachability column and filters for protocol, IP version, port, process, state); *LAN Port Scanner* (adapter and subnet selection, private-range targets by default, TCP connect checks, conservative defaults, progress, cancel, CSV export, explicit authorization checkbox); *Exposure Overview* (potentially exposed services, read-only firewall rules relevant to listening services, interfaces, gateway, DNS, public IP on request).
* **Devices**: discovery from the Windows neighbor table (`GetIpNetTable2`, IPv4 ARP and IPv6 Neighbor Discovery), optional ICMP probe of the local subnet, device history in SQLite, events for new / available again / disappeared / IP changed, trust marks, remove history. Device types are only set with evidence (default gateway, this computer).
* **Dashboard**: *Connected Devices* now shows real data, and device events appear in the activity feed.
* Vendor names need the IEEE `oui.csv` placed in the data folder (not bundled); randomized (locally administered) MAC addresses are labeled instead of guessed.
* `OnyxNet.exe --self-test` opens every page, saves screenshots and exits non-zero on failure. CI runs it on Windows.

### Phase 4 additions

* **Traffic engine** (`OnyxNet.Traffic`): once per second it reads the byte counters of every active, non-loopback adapter (`NetworkInterface.GetIPStatistics`, 64-bit counters from `GetIfEntry2`) and computes download/upload rates and session totals. No administrator rights are needed. A counter that goes backwards (adapter reset) or a gap longer than 10 s (sleep) re-baselines instead of producing a spike.
* **Traffic Analytics** page: live download/upload, session totals, last 5 minutes charts, per-adapter table, and history for the last hour / 24 hours / 7 days / 30 days (per-minute totals in SQLite, grouped in local time). Periods in which ONYXNET was not running show "—", not zero.
* **Dashboard**: download and upload speed tiles and charts are now real. The stat cards wrap to two rows on narrow windows.
* **Settings**: traffic history retention (7 / 30 / 90 days, 1 year) and "Clear traffic history".
* **Port scanner**: the *Start scan* button is always clickable; a missing authorization tick is explained when you click. Public IPv4 targets can be scanned after an extra per-scan confirmation (up to 256 addresses, at most 16 connections at a time, timeout of at least 1.5 s). Multicast, broadcast and reserved addresses are never scanned. The limits are enforced in the scanner, not only in the UI.
* Database schema version 3 (unique per-minute bucket index).

### Phase 5 additions and fixes

* **Security Center** (`OnyxNet.Security`): seven explainable rules (Windows Firewall off per profile, sensitive services such as Telnet / FTP / Remote Desktop / VNC / databases reachable from the network, new listening ports, unencrypted Telnet / FTP / POP3 / IMAP to the internet, programs talking to the internet from temp or Downloads folders, one process connected to 100+ different hosts, new devices on the network). Every alert shows why it was raised, what was observed and a suggested next step, with risk Low / Medium / High. Alerts can be acknowledged, dismissed, restored, copied, opened in Connections or Devices, and a program can be trusted. History is stored 30 days in SQLite. The page lists every rule ("What does ONYXNET check?"). It is read only: nothing is blocked, stopped or changed automatically, and alerts are not malware verdicts.
* **Per-application traffic** (Traffic Analytics): bytes sent and received per program from the Windows kernel network trace (ETW, via `Microsoft.Diagnostics.Tracing.TraceEvent`). Windows only allows this to administrators, so the page offers "Enable (restart as administrator)" after an explanation and confirmation. As a standard user the page says it is off and shows no per-application numbers. Only byte counts per process are kept (history is stored per program name); no addresses or content. The Windows CI self-test runs elevated and checks that the test download is attributed to the app's own process.
* **Port scanner**: results now list every checked port with its state (open, closed = refused, filtered / no answer, unreachable), with an "Open ports only" switch. Each row has an action menu: port info, rescan the host, scan the whole /24 network, find other hosts with that port open, show devices, copy. CSV export includes all states.
* **Buttons**: text colour on primary and disabled buttons was overridden by the global text style (white on white); fixed in the button templates. Dark context menus were added.

### Honest limits

* Adapter traffic is measured from interface counters and is per **adapter**. Per-application traffic needs ONYXNET to run as administrator (see above) and has not been run on a real Windows desktop by the author, only in the CI self-test. Traffic that passes through more than one adapter (for example a VPN over Wi-Fi) is counted on each of them.

* UDP: Windows reports only the *local* endpoint of a bound UDP socket. ONYXNET never shows a remote peer for UDP. Observed remote UDP endpoints will need ETW/WFP/optional packet capture (later phase).
* "First Observed" is when ONYXNET first saw the connection, not the OS creation time. Connections that existed before the app started show the app's first reading.
* The scanner is a TCP connect scan: closed (refused) and filtered (no answer) are told apart only when the answer arrives before the timeout, and Windows can take about two seconds to report a refused connection to its own addresses, so scanning this computer with a short timeout can show closed ports as "filtered / no answer". No banners are read, and the service name is only the typical use of the port number.
* Device discovery only lists what Windows has recently communicated with; the probe helps but cannot find devices that ignore ARP. Hostnames come from reverse DNS on your own network and are often missing.
* The external reachability test is not implemented. Firewall rule reading uses COM and has not been run on Windows by the author.
* Signature info reads the *embedded* Authenticode signature only. It does not verify the file hash and does not see catalog-signed files (most Windows system binaries).
* Per-connection and per-process traffic counters are not collected.
* The firewall rule action and the UI have been compiled but **not yet run on Windows** by the author of this change; see Verification.

## Architecture

```
src/
  OnyxNet.App       WPF shell: Views, ViewModels, Controls, Themes, Navigation, Services
  OnyxNet.Core      Models, interfaces, filter engine, shared utilities
  OnyxNet.Network   IP Helper P/Invoke + parsers, process info, connection monitor (single background loop)
  OnyxNet.Storage   SQLite (Microsoft.Data.Sqlite), forward-only migrations, repositories
  OnyxNet.Security  Rule engine and alert monitor
  OnyxNet.Traffic   Traffic engine: adapter rates, history buffering, per-process ETW source
  OnyxNet.P2P       (empty for now – Phase 6)
tests/
  OnyxNet.Tests     xUnit: table parsers, filter engine, monitor, storage
```

* One `PeriodicTimer`-style loop polls `GetExtendedTcpTable` / `GetExtendedUdpTable` (v4 + v6); no thread per connection.
* Native table layouts are parsed from byte spans (`IpHelperTableParser`) so they can be unit tested without Windows.
* Rows in the grid are updated in place, so selection and scroll position survive refreshes; the grid is virtualized.
* Data stays local: `%LOCALAPPDATA%\ONYX\OnyxNet\` (database and logs). Packet payloads are never read.

## Build and test

Requires the .NET 10 SDK.

```
dotnet build OnyxNet.slnx
dotnet test  OnyxNet.slnx
dotnet run --project src/OnyxNet.App        # Windows only
```

The WPF project can be *compiled* on Linux/macOS (`EnableWindowsTargeting`), but it can only run on Windows.
`.github/workflows/ci.yml` builds, tests and publishes on a Windows runner.

## Verification

* Linux: build of the whole solution, 35 unit tests (parsers, filters, monitor logic, SQLite), and a win-x64 `dotnet publish` (produces `OnyxNet.exe` and `e_sqlite3.dll`).
* Needs a Windows run: window rendering, live connection reading, process path resolution, signature check, firewall rule action, dark title bar.
