<div align="center">

# LanBeam

**Saturate your Ethernet switch or Wi-Fi—in a single ~170 KB Windows `.exe`.**

Zero installers. Zero Node/Python/Java runtimes. Zero terminal commands.  
Just double-click `LanBeam.exe` on two or more PCs to transfer files, folders, clipboard snippets, and messages at full LAN wire speed (**100 Mbps, 1 Gbps, 2.5 Gbps+**).

[![Build & Test](https://github.com/Sorcerer-strange/LanBeam/actions/workflows/ci-release.yml/badge.svg)](https://github.com/Sorcerer-strange/LanBeam/actions/workflows/ci-release.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-2563EB.svg)](LICENSE)
[![Platform: Windows 10/11](https://img.shields.io/badge/Platform-Windows%2010%20%7C%2011-0F172A.svg)](#quick-start)
[![Binary Size](https://img.shields.io/badge/Binary-~170%20KB-047857.svg)](#why-lanbeam)
[![Dependencies](https://img.shields.io/badge/Runtime%20Dependencies-Zero-047857.svg)](#build-from-source)

<br>

![LanBeam Light UI](docs/screenshot.png)

</div>

---

## Why LanBeam?

Most LAN transfer tools either require heavy frameworks (Electron / JVM / runtimes), cap out far below Gigabit wire speed on a single TCP stream, or stall behind multi-NIC/VPN adapters.

- **~170 KB Single Portable Executable** — Compiled straight against Windows' built-in `.NET Framework 4.x` (`csc.exe`) with the Light UI embedded inside the binary. Copy one file and run it anywhere on Windows 10/11.
- **Multi-Stream Parallel Raw TCP Engine** — Splits transfers across **1–8 parallel TCP sockets** (default `4` streams with `8 MB` striping), `4 MB` socket buffers, `2 MB` disk-to-socket buffers, and NTFS file pre-allocation (`SetLength`) to eliminate fragmentation.
- **Zero-Copy Native File & Folder Pickers** — Selecting files or folders via **Send Files** / **Send Folder** streams straight from disk to raw TCP sockets without browser memory overhead—even for multi-GB archives and nested directory trees.
- **Resilient Multi-Layer Discovery** — Combines per-NIC bound UDP broadcasts (`255.255.255.255` + directed subnet broadcast + multicast `239.255.42.99`), local ARP-neighbor TCP probing, bidirectional `/peer/hello`, persistent known peers, and manual IP connect.
- **No-Install Web Guest Mode** — Need to grab a file from a phone, Mac, or Linux machine? Share `http://<your-ip>:48720` on your LAN so any browser can send files, chat, or download `LanBeam.exe` in one click.
- **Real-Time LAN Chat & Instant Clipboard** — Direct PC-to-PC messaging, All-LAN Broadcast room, 1-click **Send Clipboard**, and per-message copy buttons.

---

## Comparison

| Feature | **LanBeam** | Windows SMB Share | Cloud / Chat Apps | Electron LAN Tools |
| :--- | :--- | :--- | :--- | :--- |
| **Download / Binary Size** | **~170 KB** | Built-in | 100+ MB | 80–150 MB |
| **Setup Friction** | **Double-click `.exe`** | Credentials & permissions | Login + internet upload | Installer per device |
| **Parallel TCP Streams** | **1–8 streams (tunable)** | Single/SMB multichannel | Internet bottlenecked | Usually 1 HTTP stream |
| **Browser Guest Access** | **Built-in (`:48720`)** | No | Requires account | Rare |
| **Folder Structure** | **Preserved (incl. 0-byte)** | Yes | Zip required | Varies |
| **SHA-256 Verification** | **Hardware `SHA256Cng`** | Optional | Provider-side | Rare |

---

## Quick Start

1. Download `LanBeam.exe` from [**Releases**](https://github.com/Sorcerer-strange/LanBeam/releases) (or build locally in 3 seconds—see below).
2. Double-click **`LanBeam.exe`** on each Windows PC on the same Ethernet switch or Wi-Fi.
   - Click **Allow** if Windows Defender Firewall prompts on first launch (or use the **Firewall** button in the top bar).
3. Select a discovered PC on the left, drop files (or click **Send Files** / **Send Folder**), and watch real-time **Mbps / MB/s** throughput.

> **Using a VPN?** Most consumer VPNs block local `192.168.x.x` LAN packets at the driver level unless **"Allow LAN / Local Network Access"** (LAN bypass / split tunneling) is enabled in your VPN app settings. LanBeam includes per-NIC UDP binding and automatic TCP fallback for VPNs that only disrupt UDP broadcasts.

---

## Architecture

```mermaid
flowchart LR
  UI["Light Desktop UI\n(Edge/Chrome --app)"] <-->|"HTTP/1.1 + SSE\n127.0.0.1:48720"| CTRL["ControlHttpServer\n& Tray Host"]
  CTRL <-->|"UDP 48721\nPer-NIC Broadcast + Multicast"| DISC["NetworkDiscovery\n+ ARP/TCP Keepalive"]
  CTRL <-->|"TCP 48720\n/peer/* + Web Guest"| PEER["Remote Peer PC\n/ Browser Guest"]
  ENG["TransferEngine\n(1-8 Parallel TCP Streams)"] <-->|"TCP 48722\n64B Framed Raw Binary"| PEER
```

### Ports

| Port | Protocol | Purpose |
| :--- | :--- | :--- |
| `48720` | TCP | Local desktop UI (loopback-guarded + session token), `/peer/*` control API, and Web Guest portal |
| `48721` | UDP | Automatic per-NIC broadcast & multicast (`239.255.42.99`) LAN peer discovery |
| `48722` | TCP | Framed raw multi-stream file transfer data plane |

---

## Verified Benchmarks

Measured with [test/run-tests.ps1](test/run-tests.ps1) across two headless `LanBeam.exe` peers over loopback on Windows 11:

- **64 MB 4-Stream Transfer**: **1.14 Gbps avg** (`141.9 MB/s`), **2429.3 Mbps peak** (see screenshot above).
- **128 MB 4-Stream Transfer + Full `SHA256Cng` Verification**: **540.93 Mbps avg** (including post-transfer SHA-256 pass), **2876.09 Mbps peak**, byte-for-byte hash match verified.

*(Actual wire throughput over physical Ethernet/Wi-Fi scales up to your switch/NIC hardware ceiling—e.g., ~940 Mbps payload on 1 Gbps Ethernet.)*

---

## Build from Source

Requires only Windows 10 or 11 (uses the built-in `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe` compiler):

```powershell
# Compile single-file dist\LanBeam.exe (~170 KB)
powershell -NoProfile -ExecutionPolicy Bypass -File build\build-exe.ps1

# Run full automated two-peer end-to-end test suite
powershell -NoProfile -ExecutionPolicy Bypass -File test\run-tests.ps1
```

---

## Contributing & Security

- Read [CONTRIBUTING.md](CONTRIBUTING.md) for the codebase map and C# 5 compiler rules.
- Read [SECURITY.md](SECURITY.md) for the localhost token model, path-traversal sanitization, and vulnerability reporting.
- Licensed under the [MIT License](LICENSE).
