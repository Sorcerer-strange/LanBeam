# Security Policy

## Security Architecture

LanBeam is designed for trusted local area networks (home/office Ethernet switches and Wi-Fi):

- **Local UI Isolation**: Mutating `/api/*` endpoints reject non-loopback connections (`403 Forbidden`) and require a per-session random `X-LanBeam-Token` header injected only into `127.0.0.1` UI responses.
- **Path Traversal Protection**: All incoming relative file paths from peers or Web Guests are sanitized by `PathSafety.SanitizeRelativePath` in `src/native/Models.cs` before writing inside the configured `DownloadDir`.
- **Explicit Transfer Consent**: Incoming transfers require explicit **Accept** by default (`AutoAccept = false`).
- **Optional Integrity Verification**: Enable **Verify SHA-256 checksums** in Settings to verify every received file using hardware-accelerated `SHA256Cng`.
- **Threat Scope**: LAN traffic (`48720`–`48722`) is unencrypted plaintext optimized for maximum multi-gigabit wire throughput on private LANs. Do not expose LanBeam ports to the public internet.

## Reporting a Vulnerability

If you discover a security issue (e.g. path traversal, session token bypass, or remote execution risk), please **do not** open a public issue with exploit details. Report it privately via GitHub Security Advisories (`Security` → `Advisories` → `New draft security advisory`).
