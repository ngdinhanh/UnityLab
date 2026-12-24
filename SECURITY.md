# Security Policy

## Security Design

UnityLab is designed for **local development** with strict boundaries:
- **Loopback only:** The Unity Editor bridge and local helper daemons bind strictly to `127.0.0.1` and never expose network ports to LAN or the Internet.
- **Per-session token authentication:** Every command requires a random per-project token stored locally under the project's `Library/UnityLab/` directory. Browser `Origin` requests are rejected.
- **Editor-only isolation:** UnityLab scripts live under Editor assemblies and are excluded from player/game builds.
- **Pause & Safe Mode:** You can pause all AI commands with one click in **Tools → UnityLab**, or disable live C# execution (`no-eval`) at any time.
- **Signed updates:** Official releases from GitHub Releases are verified with SHA-256 and ECDSA P-256 signatures against an explicit GitHub host allowlist.
- **Zero telemetry:** UnityLab does not phone home or collect analytics.

## Reporting a Vulnerability

If you discover a security vulnerability in UnityLab, please **do not** open a public issue with exploit details. Instead, report it privately via [GitHub Security Advisories](https://github.com/ngdinhanh/UnityLab/security/advisories/new).

Please include:
- A clear description of the issue and affected component.
- Steps to reproduce.
- Potential impact and any suggested remediation.

We will acknowledge reports promptly and coordinate a fix and disclosure.
