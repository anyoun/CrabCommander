# Security Policy

## Reporting a Vulnerability

Please **do not** report security vulnerabilities through public GitHub issues or pull requests.

Instead, report suspected vulnerabilities privately using **[GitHub Private Vulnerability Reporting](https://github.com/anyoun/CrabCommander/security/advisories/new)**.

When reporting an issue, please include:
- The CrabCommander version (`Help → About CrabCommander` or release tag) and operating system(s) involved (client and, if applicable, remote Linux server).
- Steps to reproduce or a minimal proof of concept.
- The security boundary affected (e.g., transport mTLS, SSH host-key verification, `Decoder.Worker` sandboxing, or release update verification).

## Supported Versions

| Version | Supported |
| :--- | :--- |
| `0.1.x` (latest release) | Yes |
| Older / mismatched client–server pairs | No |

## Scope and Threat Model

CrabCommander's full threat model, cryptographic protocol details, OS sandbox architecture, and explicit **non-goals** (such as same-user `ptrace`/memory inspection, core dumps, and the absence of a server-side path jail) are documented in [docs/security.md](docs/security.md).
