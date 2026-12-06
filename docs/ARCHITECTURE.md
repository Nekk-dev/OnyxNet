# Architecture

ONYXNET is a modular monolith (C#/.NET 10, WPF, MVVM) of small projects with one-way dependencies:

```
OnyxNet.App ──► Network, Storage, Security, Traffic, P2P ──► Core
```

| Project | Responsibility |
| --- | --- |
| `OnyxNet.Core` | Models, interfaces, pure logic (filters, IP classification, traffic aggregation, network map builder and layout, address masking). No Windows or UI dependencies, so it is unit tested on any OS. |
| `OnyxNet.Network` | IP Helper P/Invoke and parsers, process info, connection monitor (one background loop), device monitor, port scanner, firewall inspector. |
| `OnyxNet.Storage` | SQLite via `Microsoft.Data.Sqlite`, forward-only migrations (`PRAGMA user_version`, now version 5), repositories, database maintenance. |
| `OnyxNet.Security` | Rule engine and alert monitor (deduplicated alerts, sensitivity, retention). |
| `OnyxNet.Traffic` | Adapter rate engine, per-process monitor on an ETW source, protocol/endpoint summary. |
| `OnyxNet.P2P` | P2P tracker service and endpoint classifier. |
| `OnyxNet.App` | Views, view models, custom controls (sparkline chart, network map canvas), services, DI composition, navigation. |

## Key decisions

* **Observe only.** Monitors read; the only system-changing actions (firewall rule creation, restart as administrator, start with Windows) are user-initiated, confirmed and narrow.
* **One loop per engine, not per connection.** `PeriodicTimer` loops; view models update rows in place so selection and scroll survive refreshes.
* **Honest data.** Models carry "unavailable" explicitly; there are no sample or placeholder numbers. Native table layouts are parsed from byte spans so they can be tested without Windows.
* **Privileges.** The kernel network trace (NT Kernel Logger) is a single system-wide session. `ProcessTrafficMonitor` owns it and re-publishes flows; the P2P tracker and the protocol summary subscribe instead of opening their own sessions.
* **View-model-first navigation.** Page view models are singletons rendered through `DataTemplate`s; pages that need to know when they are shown implement `INavigationAware`.
* **Testability.** Services depend on small interfaces (`IConnectionMonitor`, `IProcessTrafficMonitor`, `IGameSessionRepository`, …) so engines are tested with fakes and a fake clock (`TickAsync(now)`, `SampleAsync(now)`).

## Network Optimizer

`NetworkDiagnostics` (Network) pings through `IPinger` and times DNS through `IDnsTransport` (both faked in tests) → `LatencyStats` and `DiagnosticsAdvisor` (Core, pure logic: where is the problem) → `NetworkOptimizerViewModel`. `NetworkTweakService` reads and changes Windows settings only through `ISystemCommandRunner` (fixed PowerShell text, values in environment variables), `IMachineRegistry` and `ISettingsStore` (JSON backups under `optimizer.backup.<id>`); it refuses to change anything unless the process is administrator. `NetworkLoadTest` measures latency under load (`ILoadGenerator` talks to speed.cloudflare.com, `IPinger` pings) and path MTU (`IMtuPinger`, don't-fragment pings). Snapshots (`SettingsSnapshot`, stored as JSON under `optimizer.snapshots`, last 10) are taken before every change and restored through the same validated code path that restores a single tweak; `SnapshotFile` is the strict export/import format. Adapter driver settings are read with `Get-NetAdapterAdvancedProperty` and written with `-NoRestart`. Unit tests run everything against an in-memory fake computer; CI exercises the real cmdlets and registry keys elevated.

## Data flow of the network map

`IConnectionMonitor` snapshot + `IDeviceMonitor` devices + `IAdapterProvider` gateways → `NetworkMapBuilder.Build` (filters, grouping, node cap of 120 remote hosts) → `NetworkMapLayout.Compute` (radial, deterministic) → `NetworkMapCanvas` (draws, zoom/pan, glides nodes to new places).

## Data flow of the P2P tracker

Connection table (TCP peers) and ETW flows (UDP peers, bytes) → per-endpoint evidence → `EndpointClassifier` (class, confidence, reason) → live list; every 30 s and on stop the session and its endpoints are saved (`GameSessions`, `GameSessionEndpoints`).

## Testing

`dotnet test` runs the xUnit suite (parsers, filters, monitors, storage, scanner, traffic, security, P2P, map). The Windows CI job builds, tests, publishes, and runs `OnyxNet.exe --self-test` elevated, which opens every page, exercises the engines against real Windows APIs (including a real download and UDP datagram observed through ETW) and the system-facing settings, and builds and smoke-tests the installer.
