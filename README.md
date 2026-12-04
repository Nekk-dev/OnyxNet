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
| Phase 3 – Port Inspector and Devices | Not started (pages show "Not available in this version") |
| Phase 4 – Traffic Analytics | Not started |
| Phase 5 – Security Center | Not started |
| Phase 6 – Network Map and P2P Tracker | Not started |
| Phase 7 – Installer, signing, release | Not started |

### What works today

* Navigation across all nine pages, bottom status bar driven by real engine state (Ready / Monitoring / Paused / Limited permissions / Error, privilege level, version, engine status).
* **Connections**: TCP (IPv4 + IPv6) with owning PID, all TCP states, UDP bound endpoints. Search by process/PID/path, IP, port; filter by protocol, state, application, local vs external. Detail panel with process path, embedded-signature info, first-observed time, on-demand reverse DNS, copy actions, open location, process details, trusted list, and firewall rule creation (explicit confirmation + UAC).
* **Dashboard**: active connections, listening ports, connections over time, TCP/UDP split, connections per application and a recent-activity feed, all from live data. Statistics that need later phases are labelled "Unavailable".
* **Settings**: refresh interval (persisted, applied live), trusted process list, data/log locations, engine and privilege status. Everything else is labelled "Not available in this version".

### Honest limits

* UDP: Windows reports only the *local* endpoint of a bound UDP socket. ONYXNET never shows a remote peer for UDP. Observed remote UDP endpoints will need ETW/WFP/optional packet capture (later phase).
* "First Observed" is when ONYXNET first saw the connection, not the OS creation time. Connections that existed before the app started show the app's first reading.
* Signature info reads the *embedded* Authenticode signature only. It does not verify the file hash and does not see catalog-signed files (most Windows system binaries).
* Per-connection and per-process traffic counters are not collected yet.
* The firewall rule action and the UI have been compiled but **not yet run on Windows** by the author of this change; see Verification.

## Architecture

```
src/
  OnyxNet.App       WPF shell: Views, ViewModels, Controls, Themes, Navigation, Services
  OnyxNet.Core      Models, interfaces, filter engine, shared utilities
  OnyxNet.Network   IP Helper P/Invoke + parsers, process info, connection monitor (single background loop)
  OnyxNet.Storage   SQLite (Microsoft.Data.Sqlite), forward-only migrations, repositories
  OnyxNet.Security  (empty for now – Phase 5)
  OnyxNet.Traffic   (empty for now – Phase 4)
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
