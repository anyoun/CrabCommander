# 🦀 CrabCommander

A fast, modern dual-pane file manager for macOS, Windows, and Linux—combining classic Norton/Midnight Commander keyboard speed with instant search, built-in previews, and zero-setup remote SSH browsing.

![CrabCommander dual-pane workspace](docs/images/crabcommander-hero.png)

---

## ✨ Features

- **Side-by-Side Dual Panes** — Compare, organize, and transfer files across two panes with per-pane tabs, clickable breadcrumbs, bookmarks, and smooth performance even in massive folders.
- **Built for Keyboard Speed (and Mouse Friendly Too)** — Classic `F3`–`F8` file operations, a searchable Command Palette, instant type-to-filter, and pattern selection—paired with full right-click menus, clipboard integration, and a native menu bar when you want one.
- **Find Anything Instantly** — Jump straight to any file or folder (integrating with Spotlight on macOS, Everything on Windows, and `plocate` on Linux) or search inside files with live match previews.
- **Built-In Quick View & Thumbnails** — Preview images, PDFs, videos, archives, code, and binary files right beside your file list, or switch any pane to a responsive thumbnail grid.
- **Zero-Install Remote Linux over SSH** — Connect to any Linux server over SSH and browse, search, preview, and transfer files just like a local drive—no manual installation needed on the remote machine.
- **Security by Default** — Untrusted file previews run inside an isolated OS sandbox, and connections are protected end-to-end with modern post-quantum-ready cryptography (see [Security & Threat Model](docs/security.md)).
- **11 Built-In Themes** — Crisp dark, light, and high-contrast color schemes out of the box—including Catppuccin, Gruvbox, Nord, and Solarized—plus easy custom YAML themes.
- **Portable & Self-Contained** — Native downloads for macOS (Apple Silicon), Windows (x64 & ARM64), and Linux (x64 & ARM64) with no runtime dependencies to install.

![CrabCommander built-in themes](docs/images/crabcommander-themes.png)

---

## 📦 Download & Quick Start

Download the latest portable `.zip` archive from **[GitHub Releases](https://github.com/anyoun/CrabCommander/releases/latest)**:

| Platform | Architecture | Notes |
| :--- | :--- | :--- |
| **macOS** | Apple Silicon (`osx-arm64`) | Unsigned build: run `xattr -dr com.apple.quarantine . && chmod +x CrabCommander Decoder.Worker` in the extracted folder before launching. |
| **Windows 11+** | `win-x64`, `win-arm64` | Unblock the `.zip` before extracting; if SmartScreen warns about an unsigned app, choose **More info → Run anyway**. |
| **Linux** | `linux-x64`, `linux-arm64` | Requires `libfontconfig1` and `libfreetype6` (preinstalled on most desktops). Install `bubblewrap` (`bwrap`) for sandboxed previews. |
| **Remote SSH Targets** | Linux (`x64`, `arm64`) | No manual install required on the remote host—ensure SSH, SFTP, `tar`, and `zstd` (or `gzip`) are available. |

Full first-run instructions and settings/log paths are included in every release as `README-INSTALL.txt`.

---

## 🛠 Building from Source

Requires the **[.NET 10.0 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)** on macOS, Windows 11 / Server 2022+, or Linux.

```bash
git clone https://github.com/anyoun/CrabCommander.git
cd CrabCommander
dotnet run --project UI.Desktop
```

Run the validation runner (license headers, policy checks, formatting, build, and tests):

```bash
dotnet run --project tools/CiRunner
```

In restricted containers that block `memfd_create(2)` / `shm_open(2)` (`CreateAppHost` `MSB4018`), pass `-p:UseAppHost=false` or set `CRABCOMMANDER_NO_APPHOST=1`.

### Further Reading

- [Contributing Guide](CONTRIBUTING.md)
- [Security & Threat Model](docs/security.md)
- [External Search Indexers](docs/search-indexers.md)
- [Performance Benchmarks](docs/benchmark-runs/README.md)

---

## Note on Development

CrabCommander's initial versions—including its core functionality and client–server architecture—were written by hand prior to any AI assistance; subsequent features and refinements were developed with extensive assistance from AI coding agents under human architectural direction, code review, and automated testing. As stated in the license below, this software is provided "as is", without warranty of any kind.

---

## 📜 License

CrabCommander is licensed under the GNU Affero General Public License v3.0 or later (`AGPL-3.0-or-later`) — see [COPYING.md](COPYING.md) for the full text.

The standalone [Everything3.Net](Everything3.Net/LICENSE) client library is licensed separately under the **MIT License**. Third-party libraries, fonts, icons, native codecs, and runtime components are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
