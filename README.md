# ONYXNET

Network Intelligence & Security Monitoring for Windows, part of the ONYX software family.
*See everything connected. Understand everything happening.*

Windows 10/11 desktop app: C# / .NET 10, WPF, MVVM, SQLite. Runs as the current user; elevation is requested only
for individual actions that need it, after an explanation and explicit confirmation.

## Status (version 1.0.0)

| Area | State |
| --- | --- |
| Phase 1 – Foundation (solution, design system, shell, navigation, status bar, DI, logging, SQLite) | Implemented |
| Phase 2 – Connection engine (TCP/UDP, IPv4/IPv6, PID mapping, process details, Connections UI, filters, details) | Implemented |
| Phase 3 – Port Inspector and Devices | Implemented |
| Phase 4 – Traffic Analytics | Implemented |
| Phase 5 – Security Center | Implemented |
| Phase 6 – Network Map and P2P Tracker | Implemented, see below |
| Network Optimizer (added on request) | Implemented, see below |
| Phase 7 – Settings, installer, signing, documentation | Settings, installer script and documentation implemented. **Not code-signed** (needs a certificate, see `docs/RELEASING.md`) |

All nine pages of the specification are real, plus the Network Optimizer. Where something needs administrator rights, a later phase, or data Windows does not provide, the page says so instead of showing numbers. User documentation is in [`docs/USER-GUIDE.md`](docs/USER-GUIDE.md); privacy and security notes in [`docs/PRIVACY-AND-SECURITY.md`](docs/PRIVACY-AND-SECURITY.md); design in [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md); building, installer and signing in [`docs/RELEASING.md`](docs/RELEASING.md).

### What works today

* Navigation across all nine pages, bottom status bar driven by real engine state (Ready / Monitoring / Paused / Limited permissions / Error, privilege level, version, engine status).
* **Connections**: TCP (IPv4 + IPv6) with owning PID, all TCP states, UDP bound endpoints. Search by process/PID/path, IP, port; filter by protocol, state, application, local vs external. Detail panel with process path, embedded-signature info, first-observed time, on-demand reverse DNS, copy actions, open location, process details, trusted list, and firewall rule creation (explicit confirmation + UAC).
* **Dashboard**: active connections, listening ports, devices, download/upload speed, security alerts, connections over time, TCP/UDP split, connections per application and a recent-activity feed, all from live data.
* **Port Inspector**: local ports, LAN port scanner (every checked port with its state and an action menu, public targets after a per-scan confirmation, enforced limits), exposure overview.
* **Devices**: discovery from the Windows neighbor table, optional ICMP probe, device history, trust marks.
* **Traffic Analytics**: adapter throughput, history (last hour / 24 hours / 7 days / 30 days, daily usage), per-application traffic, traffic by protocol and by remote address (administrator, in memory only).
* **Security Center**: seven explainable rules with risk, evidence and next step; alert sensitivity setting.
* **Network Map** (new): this PC in the middle, the router and LAN devices on an inner ring, remote hosts from the TCP connection table on outer rings, grouped by program. Live updates (nodes glide instead of jumping), zoom with the wheel and buttons, drag to pan, double click to fit, click a node for details (address, programs, connections, open in Connections or Devices), filters for protocol, program, local network and external hosts, pause and resume. Only observed data is drawn.
* **P2P Tracker** (new): choose a running program (or browse for an `.exe`) and track the network endpoints it uses. Remote IP, port, protocol, first seen, duration, bytes down/up, how the endpoint was seen, classification (Possible Direct P2P, Dedicated Server, Relay, Unknown) with a confidence and a written reason. Sessions are saved locally (program, start, end, duration, endpoint count, TCP/UDP distribution, bytes) and can be exported as CSV or deleted.
* **Network Optimizer** (new): *measure first, then change only what can honestly help.* Connection test, latency under load (bufferbloat), packet size check, twelve reversible tweaks, and a full backup (snapshots, export/import, System Restore point). It says *where* a problem is (this PC, Wi-Fi, router queue, provider) and when no PC setting can fix it. Details under *Network Optimizer notes* below.
* **Settings**: General (start with Windows), Appearance (interface size), Monitoring (refresh interval, per-application trace status), Security (alert sensitivity, trusted programs and devices), Privacy (Privacy Mode, retention for traffic, game sessions and alerts, export traffic history, delete all stored history), Notifications, Advanced (debug logging, database size and compaction, data and log folders, version, engine and privilege status).
* `OnyxNet.exe --self-test` opens every page, saves screenshots, exercises the engines and settings and exits non-zero on failure. CI runs it on Windows, elevated.

### Phase 6 notes (Network Map and P2P Tracker)

* **P2P classification is a heuristic.** It looks at the remote port, the protocol, whether data moved both ways, how long the endpoint was seen and how many similar endpoints the program uses at the same time. Examples: STUN/TURN ports suggest a relay; TCP to port 443 suggests a central service; many simultaneous high-port UDP partners with traffic both ways suggest peer-to-peer. Confidence never exceeds 85%, and a relay or VPN cannot be seen through. The page says "possible". It never identifies a person, never looks up who owns an address, and never contacts the endpoint.
* **UDP peers need administrator rights.** Windows lists no remote address for a UDP socket. With ONYXNET running as administrator, the kernel network trace reports each packet's remote endpoint, which gives UDP peers and byte counts. As a standard user the tracker shows TCP peers only and says so, with a button to restart as administrator after confirmation.
* The Network Map cannot draw UDP peers (same reason) and does not guess locations or network paths. Geolocation is **not available in this version**.
* Privacy Mode hides the host part of remote addresses in the P2P Tracker, Network Map and Traffic Analytics (screen sharing). It changes the display only.

### Network Optimizer notes

* **What it can and cannot do.** Most packet loss and lag at home does not come from the PC: it comes from Wi-Fi, from the router or modem queue, or from the provider. The page measures first (loss/delay/jitter to the router and the internet, **latency under load**, packet size limit) and says which of those you have. Settings in Windows can fix only a small part (drops inside the PC, adapter power saving and link problems, slow DNS lookups). Everything else is reported honestly as "not fixable from this PC", with what to do on the router.
* **Measurements:** connection test (20 pings each to the router, 1.1.1.1 and 8.8.8.8, DNS timing of the current and three public servers); **latency under load** (ping 1.1.1.1 while the line is idle, then while about 8 s of data is downloaded from and uploaded to speed.cloudflare.com; grade A to F by how much the delay grows; the fix, Smart Queue Management or a speed limit on the router, is on the router); **packet size** (largest packet that passes unsplit; ONYXNET never changes the MTU).
* **Tweaks (each reads its state, shows the exact change, what it can't do and the risk):** DNS server; adapter receive buffers (offered only if the adapter counted discarded packets); adapter power saving; interrupt moderation; Energy-Efficient/Green Ethernet; receive-side scaling; TCP auto-tuning (restore to Normal only); Nagle (advanced); Wi-Fi preferred band, roaming aggressiveness and background scanning (only if the Wi-Fi driver lists them, Intel-style drivers usually do); clear DNS cache. Adapter driver settings are written with `-NoRestart`; a *Restart adapter* button (confirmed, the connection drops for seconds) makes them take effect.
* **Backup.** Before every change ONYXNET saves a **snapshot** of every setting it can change (last 10 kept in the local database). A snapshot can be restored (a new snapshot of the current state is saved first), **exported as a JSON file** and **imported** again (strictly validated: only ONYXNET's own settings, only values that pass the same checks, only for the same adapter). *Create restore point* asks Windows for a **System Restore point** (needs System Protection on; Windows normally allows one per 24 hours; the Windows message is shown if it refuses). Each tweak also keeps its own original value with *Restore original*, and *Restore everything* undoes all of them.
* **Nothing is changed without administrator rights and your confirmation.** If a setting was changed outside ONYXNET afterwards, the old backup is discarded rather than restored over your change. PowerShell scripts are fixed text; values travel through environment variables and are validated against fixed lists or the driver's own list.
* **Researched and deliberately not offered:** disabling `NetworkThrottlingIndex` (the one detailed test found it does not lower latency and can raise network driver latency), `SystemResponsiveness` and "registry boosters" (no evidence of an effect), random TCP window/MTU numbers, disabling IPv6 or firewall services, TCP Chimney (deprecated). **QoS/DSCP marking of a program** is also not offered yet: it only helps if your router prioritises by DSCP, which ONYXNET cannot measure; it can be added if wanted.
* **Verified on a real Windows runner (elevated CI):** the page opens; all tweaks are read with the real cmdlets; nagle, adapter power saving, DNS (to Cloudflare and back to the automatic server) and TCP auto-tuning are applied, read back as applied, restored and read back as original; RSS is switched off with `Set-NetAdapterAdvancedProperty -NoRestart`, repaired by the tweak, restored and left on; a snapshot is exported, imported and restored; the load test moved data (about 900 Mbit/s down, 1,100 Mbit/s up on the runner); the exe carries the ONYX icon. **Not verifiable there:** the runner blocks ping (so latency/loss grading and the packet-size check answered "unknown"), has no Wi-Fi, its driver offers no interrupt moderation, EEE or receive-buffer setting, and it does not support System Restore points (`Checkpoint-Computer` is unsupported on that OS image). Those paths are covered by unit tests only.
* **Wi-Fi driver settings** vary by manufacturer. Their effect depends on your driver and access point, and the CI runner has no Wi-Fi, so those cards are covered by unit tests but not run on real Wi-Fi hardware.
* Ping tests use ICMP, which some networks answer more slowly than normal traffic: compare before and after, do not read them as exact game ping.

### Honest limits

* Adapter traffic is measured from interface counters and is per **adapter**. Per-application traffic needs ONYXNET to run as administrator (see above) and has not been run on a real Windows desktop by the author, only in the CI self-test. Traffic that passes through more than one adapter (for example a VPN over Wi-Fi) is counted on each of them.

* UDP: Windows reports only the *local* endpoint of a bound UDP socket, so Connections and the Network Map never show a remote peer for UDP. UDP peers appear in the P2P Tracker and in Traffic Analytics only when ONYXNET runs as administrator (kernel network trace).
* Geolocation of addresses is not implemented. There is no tray icon and no Windows toast notifications. The interface is English only and has one (dark) theme.
* The installer and its silent install/uninstall are exercised on the Windows CI runner only. The installer and the program are unsigned.
* "First Observed" is when ONYXNET first saw the connection, not the OS creation time. Connections that existed before the app started show the app's first reading.
* The scanner is a TCP connect scan: closed (refused) and filtered (no answer) are told apart only when the answer arrives before the timeout, and Windows can take about two seconds to report a refused connection to its own addresses, so scanning this computer with a short timeout can show closed ports as "filtered / no answer". No banners are read, and the service name is only the typical use of the port number.
* Device discovery only lists what Windows has recently communicated with; the probe helps but cannot find devices that ignore ARP. Hostnames come from reverse DNS on your own network and are often missing.
* The external reachability test is not implemented. Firewall rule reading uses COM and has not been run on Windows by the author.
* Signature info reads the *embedded* Authenticode signature only. It does not verify the file hash and does not see catalog-signed files (most Windows system binaries).
* Traffic by remote address is kept in memory for the current run (top 5000 hosts) and is never saved, on purpose.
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
  OnyxNet.P2P       P2P tracker service and endpoint classifier
tests/
  OnyxNet.Tests     xUnit: table parsers, filter engine, monitor, storage, scanner, traffic, security, P2P, map
installer/          Inno Setup script
scripts/            sign.ps1 (code signing, only with a supplied certificate)
docs/               user guide, architecture, privacy and security, releasing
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

Checked automatically (Linux build and the Windows CI run of the latest commit on PR #5):

* 235 unit tests: parsers, filters, monitors, storage and migrations, scanner, traffic maths, security rules and sensitivity, P2P classifier and tracker, session repository, network map builder and layout, flow summary, latency statistics, DNS wire format, diagnostics advice, the connection test with a fake pinger, and the tweak service against an in-memory fake computer.
* On a real Windows runner, elevated, `OnyxNet.exe --self-test`: all nine pages open without errors and are screenshotted; the connection and traffic engines deliver data; the security engine reads the firewall; the kernel network trace attributes a real download to the app's own process (549,520 B received from the HTTPS peer for a 539,432 B page) and shows a UDP datagram to 1.1.1.1:53 as a UDP peer in the P2P Tracker; a P2P session is saved and read back; traffic by protocol and remote address is filled; *Start with Windows* is turned on, read back and off; interface size 125% is applied; alert sensitivity "High only" leaves only high alerts active; the database is compacted; the Network Optimizer reads all five tweaks and the connection test runs, and nagle, adapter power saving, DNS (Cloudflare, then restored to the original automatic server) and TCP auto-tuning are each applied, read back as applied, restored, and read back as original (the CI runner blocks ping, so the test showed 100% loss there, which says nothing about a normal PC). Not verified on a real desktop: how much any tweak helps, since that depends on the connection.
* The installer builds (Inno Setup), installs silently, the program is present, and it uninstalls silently.

**Not verified:** the new pages have been opened and screenshotted on the CI runner, but not looked at or used on a real desktop by the author (classification of a real peer-to-peer game, the look of the map with many nodes, zoom and pan by hand, the file dialogs). The firewall rule creation action, the code-signing script (no certificate), and the visual match to ONYXWARE (no screenshots were provided) have not been verified.
