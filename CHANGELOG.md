# Changelog

All notable changes to LanBeam are documented here.

## [1.1.0] - 2026-12-09

### Added
- Per-NIC bound UDP broadcasts (`NetworkDiscovery.cs`) so virtual/VPN adapters do not hijack LAN discovery packets.
- Automatic TCP fallback discovery (`arp -a` neighbor probing on port `48720`), TCP keepalive probing before marking peers offline, and bidirectional `POST /peer/hello`.
- Persistent known peers (`%LocalAppData%\LanBeam\peers.json`) and 1-click **Retry** on offline device cards.
- Public network profile diagnostic banner (`GET /api/diagnostics`) with direct **Allow Firewall** shortcut.
- Industry-standard Light UI refresh: locked cool-slate + Cobalt Blue palette, `tabular-nums` speed readouts, transfer filter tabs (`All` / `Active` / `Completed`), `LAN` / `TCP` connection badges, native `<input type="checkbox" switch>` toggles, and `command="--copy"` copy buttons.

## [1.0.0] - 2026-11-29

### Added
- Single-file ~145 KB standalone Windows executable (`LanBeam.exe`) with zero runtime dependencies and embedded Light UI.
- Multi-stream parallel raw TCP transfer engine (1–8 streams, 4 MB socket buffers, NTFS pre-allocation, optional `SHA256Cng` verification).
- Native Windows file & folder pickers for zero-copy disk-to-socket throughput plus drag-and-drop uploads.
- Direct peer-to-peer chat, All-LAN broadcast room, and 1-click **Send Clipboard**.
- No-install **Web Guest Share** portal (`http://<LAN-IP>:48720`) with 1-click `LanBeam.exe` self-download.
