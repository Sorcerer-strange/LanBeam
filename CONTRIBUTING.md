# Contributing to LanBeam

Thank you for your interest in improving LanBeam! Every feature in LanBeam compiles directly with the `.NET Framework 4.x` C# compiler (`csc.exe`) built into Windows 10 and Windows 11—meaning contributors need **zero external SDKs or package managers** to build and test.

## Quick Local Build & Test

1. Clone the repository:
   ```powershell
   git clone https://github.com/Sorcerer-strange/LanBeam.git
   cd LanBeam
   ```
2. Build the single-file executable (`dist\LanBeam.exe`):
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File build\build-exe.ps1
   ```
3. Run the automated two-peer end-to-end test suite:
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File test\run-tests.ps1
   ```

## Architecture Overview

| File | Responsibility |
| :--- | :--- |
| `src/native/Program.cs` | Single-instance guard, system tray host, Edge/Chrome app window launcher, native file/folder dialogs |
| `src/native/Models.cs` | Data transfer objects, JSON serialization wrapper, path-traversal sanitizer |
| `src/native/NetworkDiscovery.cs` | Multi-NIC bound UDP broadcast/multicast, ARP-neighbor TCP probing, peer persistence |
| `src/native/TransferEngine.cs` | Framed 64-byte raw parallel TCP engine (1–8 streams, 4 MB socket buffers, `SHA256Cng` verify) |
| `src/native/ControlHttpServer.cs` | Non-admin `TcpListener` HTTP/1.1 + SSE server, peer API, Web Guest portal |
| `src/ui/*` | Embedded Light UI (`index.html`, `styles.css`, `app.js`, `guest.html`) |

## Code Guidelines

- **C# 5 compatibility**: `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe` targets C# 5.0. Avoid C# 6+ syntax (`$"..."`, `?.`, `nameof()`, expression-bodied members).
- **Zero external dependencies**: Keep all runtime logic on standard .NET Framework 4.x assemblies (`System`, `System.Core`, `System.Drawing`, `System.Windows.Forms`, `System.Web.Extensions`) and vanilla HTML/CSS/JS.
- **Test before submitting**: Ensure `build\build-exe.ps1` and `test\run-tests.ps1` pass with zero errors.
