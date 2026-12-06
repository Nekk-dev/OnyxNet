# Privacy and security

## What ONYXNET reads

| Source | Used for | Needs administrator |
| --- | --- | --- |
| TCP/UDP connection tables (`GetExtendedTcpTable`, `GetExtendedUdpTable`) | Connections, Network Map, Security rules, P2P (TCP) | No |
| Process names, paths, embedded signatures | Connections, alerts | No (some system processes deny access and show "Unavailable") |
| Neighbor table (`GetIpNetTable2`), adapter settings | Devices, Network Map | No |
| Adapter byte counters (`GetIfEntry2`) | Traffic Analytics | No |
| Kernel network trace (ETW, `NetworkTCPIP`) | Per-application traffic, UDP peers and byte counts, traffic by protocol and address | Yes |
| Windows Firewall (read only, COM) | Security Center, exposure overview | No |

ONYXNET **never captures packet contents**. The network trace is used only for packet size, owning process, protocol and remote endpoint.

## What is stored (and for how long)

Everything is stored locally in SQLite under `%LOCALAPPDATA%\ONYX\OnyxNet\` and can be deleted in *Settings → Privacy*.

* Traffic: bytes per minute per adapter and per program name. Default 30 days.
* Security alerts with their evidence. Default 30 days.
* Devices seen (address, name, vendor, first/last seen), trusted programs and devices.
* P2P sessions: program, times, counts, bytes and the remote endpoints of that session. Default 90 days.
* Traffic by remote address and protocol (Traffic Analytics) is **memory only** and is never written to disk.

## What leaves the computer

Nothing automatically. Network requests happen only on explicit action: the Network Optimizer test (pings to your router, 1.1.1.1 and 8.8.8.8, and DNS queries for www.example.com to your DNS server and to Cloudflare, Google and Quad9; the dialog lists them first and the public servers see this computer's public IP address, as with any website), the latency-under-load test (about 8 seconds of test data downloaded from and uploaded to speed.cloudflare.com, plus pings to 1.1.1.1; the dialog names both first), the packet-size check (pings to 1.1.1.1), reverse DNS of one address, the public-IP lookup in the exposure overview (the page names the service before you confirm), and the port scans you start.

## Scanning

The LAN port scanner is a TCP connect scan limited to what you may scan. You confirm authorization for each scan; public targets need a second confirmation and are limited to 256 addresses, 16 connections at a time and a timeout of at least 1.5 s. Multicast, broadcast and reserved addresses are always refused. Banners are not read.

## What ONYXNET will not do

* Block connections, kill processes, or change the firewall, DNS, adapters or routing on its own. The only exceptions are the firewall rule and the Network Optimizer tweaks, each applied only after your explicit confirmation, with administrator rights, and (for the tweaks) with a snapshot and the original value saved so it can be restored. Snapshots contain only setting names and values and the adapter's name and id, and stay in the local database unless you export one; an imported file is validated before any value is written. The Network Optimizer never includes placebo "booster" tweaks.
* Identify people behind an address, look up owners of addresses, geolocate addresses, or look past a relay or VPN.
* Invent data: where Windows gives no information (for example the remote peer of a UDP socket without administrator rights), the page says "Unavailable" or "Permission required".

## Privilege model

ONYXNET runs as a standard user. Features that need administrator rights say why, then restart the program elevated only after you confirm the Windows prompt. Declining keeps everything else working.

## P2P classification

The classification is a heuristic with a stated reason and a confidence capped at 85%. Treat it as a hint. It does not prove that an endpoint is a person, a server or a relay.

## Reporting a security problem

Open a private security advisory on the GitHub repository.
