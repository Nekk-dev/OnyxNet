# ONYXNET user guide

ONYXNET shows what your Windows PC is connected to and explains it. It only observes: it never blocks a connection, stops a program or changes your firewall, DNS or adapters by itself. Anything that changes the system asks you first and explains what will happen.

## Installing and starting

* Run `OnyxNet-Setup-<version>.exe`. By default it installs for your user without administrator rights; the first dialog lets you choose "for all users". Or unpack the portable `onyxnet-win-x64-standalone` folder and start `OnyxNet.exe`.
* The program is **not code-signed**, so Windows SmartScreen may say "Windows protected your PC". Choose *More info → Run anyway* if you got the file from a source you trust.
* ONYXNET starts as a normal user. Per-application traffic and UDP peers need administrator rights; the pages that use them offer *Restart as administrator* after an explanation.

## Pages

**Dashboard.** Live counts of connections, listening ports, devices, download/upload speed and alerts, plus a feed of recent events. Click an event to jump to it.

**Connections.** Every TCP connection and bound UDP port with its program. Search, filter, and select a row for details: program path, signature, first time seen, reverse DNS on request, copy actions, "trust this program". UDP shows only the local port because Windows does not report a remote address for UDP.

**Network Map.** This PC is the centre. The router and devices found on your network are on the inner ring; hosts your programs are connected to (TCP) are on the outer rings, grouped by program. Use the mouse wheel or the + / − buttons to zoom, drag to move, double click (or ⤢) to fit. Click a node for its address, programs and connections. Filters: protocol, program, local network, external hosts. *Pause updates* freezes the picture. Remote hosts are placed by program, not by location. UDP peers cannot appear here.

**Port Inspector.** *Local Ports*: what listens on this PC and who can reach it. *LAN Port Scanner*: checks which TCP ports answer on hosts you are allowed to scan. You must confirm that you have permission; public addresses need an extra confirmation, up to 256 addresses per scan. *Exposure Overview*: services that may be reachable from the network, read-only firewall rules, adapters, gateway, DNS.

**Devices.** What Windows knows about your local network (neighbor table), with history, trust marks and events. A device's type is set only when there is evidence.

**Security Center.** Seven simple rules (firewall off, sensitive services exposed, new listening port, unencrypted protocols to the internet, programs from Downloads/Temp reaching the internet, one program with 100+ remote hosts, new device). Every alert says why it was raised, what was observed and what you could do. Alerts are signals, not malware verdicts: acknowledge, dismiss or trust a program. *Settings → Security → Alert sensitivity* controls which risk levels are raised.

**P2P Tracker.** Pick a running program or game (or browse for its `.exe`) and press *Start tracking*. You see the endpoints it talks to: remote IP and port, protocol, first seen, duration, data down/up, how ONYXNET learned of it, and a classification with a confidence and the reason:

| Classification | Meaning |
| --- | --- |
| Possible Direct P2P | Many simultaneous high-port UDP partners with traffic both ways. |
| Dedicated Server | A central service (for example TCP 443, DNS) or a single game-server-like UDP partner. |
| Relay | A STUN/TURN port, used to help or forward connections. The real peer is hidden. |
| Unknown | Not enough evidence. |

These are educated guesses from ports and traffic patterns; they cannot see through a relay or VPN and never identify a person. Without administrator rights only TCP peers are listed; with administrator rights UDP peers and byte counts appear. *Stop and save* stores the session (program, times, duration, endpoint count, TCP/UDP split, bytes). *Session history* lists sessions; export one as CSV or delete it. Tracking stops by itself if the program stays closed for two minutes.

**Traffic Analytics.** Adapter speeds and totals (no administrator needed), history for the last hour, 24 hours, 7 and 30 days (days show daily usage), per-application traffic with a name filter, and traffic by protocol and by remote address (administrator, memory only).

**Network Optimizer.** Work from top to bottom.

*1. Measure.* *Run test…* (after you confirm; the dialog lists every address contacted) pings your router and 1.1.1.1 and 8.8.8.8 and times your DNS server plus Cloudflare, Google and Quad9. You get loss, delay and jitter, a plain-language reading of *where* a problem is, and (from the second run) the change since the previous run. *Test under load…* keeps the line busy for about 20 seconds (download, then upload; it uses some data) and shows how much the delay grows. A big rise means your modem or router queues packets, the most common reason for lag while someone else is online. The fix is on the router (Smart Queue Management, or a speed limit near 90% of the line). *Check packet size…* finds the largest packet your line passes whole.

*2. Change.* Each card says what it does, **what it can't do**, the risk, the current value and the exact change. Changing needs administrator rights (use *Restart as administrator*), asks you to confirm, and takes a snapshot first. Adapter settings take effect after the adapter restarts: use *Restart adapter…* (the connection drops for a few seconds) or restart Windows. *Restore original* puts one tweak back; *Restore everything…* undoes all of them. Cards that do not exist for your computer (for example Wi-Fi settings on a cable, or settings your driver does not offer) are not shown; the page lists them in a line.

*3. Backup and restore.* A snapshot of every setting ONYXNET can change is saved before each change (the last 10 are kept). *Restore selected…* puts a snapshot back (after saving the current state). *Export selected…* writes it to a JSON file; *Import from file…* reads one back, checks it strictly, and only restores values ONYXNET itself could have written, only for the same adapter. *Create restore point…* asks Windows for a System Restore point; it needs System Protection turned on for the system drive.

If the test shows loss between your PC and the router, the cause is usually Wi-Fi signal or the cable; if the loss starts beyond the router, it is your line or provider. No setting in ONYXNET fixes those, and the page says so.

**Settings.** General (start with Windows), Appearance (interface size 90–150%), Monitoring (refresh interval; per-application trace status), Security (alert sensitivity, trusted programs and devices), Privacy (Privacy Mode, retention, export traffic history, delete all stored history), Notifications (not available in this version), Advanced (debug logging, database size and compaction, data and log folders).

## Where your data is

`%LOCALAPPDATA%\ONYX\OnyxNet\` holds the database (`onyxnet.db`) and logs. Nothing is sent anywhere. Uninstalling does not delete it; delete the folder, or use *Settings → Privacy → Delete all stored history*, to remove it.

## Troubleshooting

* *Per-application traffic is off:* it needs administrator rights (the page says so). Use *Restart as administrator*.
* *No vendor names for devices:* ONYXNET does not bundle the IEEE vendor list. Place `oui.csv` in the data folder.
* *A scan shows closed ports as "filtered":* Windows reports refused connections to its own addresses slowly. Use a longer timeout.
* *Something looks wrong:* *Settings → Advanced → Debug logging*, reproduce, and look at the log folder.
