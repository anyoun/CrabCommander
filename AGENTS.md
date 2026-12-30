# CrabCommander Agent Guide

CrabCommander is a cross-platform dual-pane orthodox file manager built with **.NET 10** (`global.json`: SDK `10.0.100`), **Avalonia 12.1.3**, **ReactiveUI**, **gRPC** (`Grpc.AspNetCore.Server` / `Grpc.Net.Client`), **SkiaSharp**, and **EF Core SQLite**, licensed under `AGPL-3.0-or-later`.

## Project Layout

| Path | Purpose |
| :--- | :--- |
| `Common/` | Shared file provider abstractions (`IFileProvider`, `LocalFileProvider`, `InMemoryFileProvider`), gRPC proto/client, file typing (`FileTyper` / `FileTypes`), ephemeral mTLS (`EphemeralCertificateSet`), EF Core settings (`SettingsService`), previewer/thumbnail pipeline & OS sandbox launchers (`MacSeatbeltLauncher`, `LinuxBwrapLauncher`, `WindowsAppContainerLauncher`). |
| `UI/` | Avalonia views/view models, custom Skia-drawn `CustomFilesView`, themes & icons (`UI/Themes/`), command palette, and previewer UI. |
| `UI.Desktop/` | Desktop entry point (`CrabCommander` / `CrabCommander.exe`, `WinExe`); co-locates `Server.Grpc`, `Decoder.Worker`, `filesystem.yaml`, and `themes/*.yaml`. |
| `Server.Grpc/` | Local (mTLS over Unix domain socket) and SSH-deployed remote (mTLS over TCP tunnel) gRPC file server; owns `ServerBuilder.cs` and `FileGrpcServer.cs` so `CrabCommander` and `Decoder.Worker` do not depend on `Microsoft.AspNetCore.App`. |
| `Decoder.Worker/` | Out-of-process OS-sandboxed decoder for untrusted previews/thumbnails (SkiaSharp images, PDFium PDFs, FFmpeg 9.x video via `CrabCommander.FFmpeg.Native.*`). |
| `MockServer/` | In-memory mock provider/server (`UI.Desktop/filesystem.yaml`) for UI development and tests. |
| `Tests/` | xUnit unit tests, headless Avalonia Skia UI/screenshot tests (`MainUiScreenshotTests`, `ThemeShowcaseTests`), and dropbear SSH integration tests (`Tests/Integration/`). |
| `themes/` | 11 shipped YAML file-list themes copied next to the executable. |
| `tools/CiRunner/` | Pure .NET 10 CI validation runner consolidating license-header checks, repo policy/layering checks, restore, format verification, sequential builds, capability smoke check, unit/UI/WCAG tests, and OS integration tests (`dotnet run --project tools/CiRunner`). |
| `tools/ReleaseBuilder/` | C# release packager building self-contained portable `.zip` client archives, embedded `ServerBinaries/*.tar.zst` remote Linux bundles, and `SHA256SUMS`. |

## Build, Run & Test

- **Unified validation runner:** `dotnet run --project tools/CiRunner` (pass `--dry-run` to preview, `--ci` for strict runner gates, `--skip-integration` for unit/UI only)
- **License header check:** `dotnet run --project tools/CiRunner -- license-headers --check`
- **Build solution:** `dotnet build CrabCommander.sln`
- **Run desktop app:** `dotnet run --project UI.Desktop`
- **Unit & UI tests (excluding SSH integration):**
  `dotnet test Tests/Tests.csproj --filter "FullyQualifiedName!~Integration"`
- **Targeted test class:**
  `dotnet test Tests/Tests.csproj --filter "FullyQualifiedName~FileTyperTests"`
- **Headless UI screenshot & WCAG AA theme contrast tests:**
  `dotnet test Tests/Tests.csproj --filter "FullyQualifiedName~ThemeShowcaseTests|FullyQualifiedName~MainUiScreenshotTests"`
  (Saves rendered PNGs under `Tests/bin/Debug/net10.0/screenshots/`.)
- **Restricted sandboxes** that block `memfd_create(2)` / `shm_open(2)` (`CreateAppHost` `MSB4018`): set `CRABCOMMANDER_NO_APPHOST=1` or pass `-p:UseAppHost=false`.
- **Dev build footprint:** Portable `Debug` builds (no `-r`) automatically prune non-host `runtimes/` assets in `Directory.Build.targets` and enable MSBuild hardlinks in `Directory.Build.props` to keep `bin/` small and fast (opt out with `-p:CrabCommanderIncludeAllRids=true` or `CRABCOMMANDER_INCLUDE_ALL_RIDS=1`).

## Key Invariants & Gotchas

- **Layering:** Keep `Common/`, `Server.Grpc/`, and `Decoder.Worker/` completely free of Avalonia, UI, and font dependencies.
- **Icons & Themes:** All codepoints in `UI/Themes/FileIcons.cs` must exist in `UI/Assets/Fonts/fa-solid-900.ttf` (Font Awesome 6 Free Solid). When changing icon categories or colors, update `FileIcons.DefaultColors`, `FileViewTheme` (`Dark`, `Solarized`), and all 11 `themes/*.yaml`, then verify with `FileIconTests` and `ThemeShowcaseTests` (enforces >= 4.5:1 contrast).
- **Previewer Security:** Untrusted file parsing/decoding runs strictly inside sandboxed `Decoder.Worker` (never in the UI or `Server.Grpc` process).
- **Transport Security:** Client–server gRPC uses ephemeral in-memory mTLS certificates with pinned public keys over every connection (local UDS and remote TCP tunnel alike).
- **Client–Server Compatibility (Paired Releases):** CrabCommander does **not** maintain backwards or forwards wire compatibility between different client and server versions. Local mode launches the bundled `Server.Grpc` on Linux and Windows (on macOS, local browsing runs in-process via `LocalFileProvider` with Seatbelt-sandboxed `Decoder.Worker`), and remote mode uploads/verifies the SHA-256-matched `Server.Grpc` binary via `RemoteServerHandle` on every connect (remote Linux hosts only). Keep gRPC contracts, protobuf schemas, compression (`zstd`-only for listings), and framing simple without cross-version shims or legacy fallbacks.
- **OS Compatibility & Eager Capability Checks:** Support at least semi-old Linux server hosts (e.g., Ubuntu 22.04 LTS / OpenSSL 3.0, Ubuntu 24.04 LTS, Debian 12 Bookworm, Debian 13 Trixie / OpenSSL 3.5+), macOS desktop clients (using .NET 10 `System.Net.Security.UseNetworkFramework` for TLS 1.3), and Windows 11 / Server 2022+ clients and local servers. Prefer post-quantum / modern primitives (ML-DSA-65, hybrid PQ KEX) when supported by both endpoints, and gracefully fall back to strong classical suites (ECDSA P-384 / SHA-384 over TLS 1.3) rather than hard-failing on older supported OSes. Eagerly probe all required local capabilities on startup (`RuntimeCapabilities.ProbeLocal()`) and remote capabilities early in the SSH connection process (`RemoteHostCapabilities.ProbeOverSsh(...)` right after SSH connect, before compiling/uploading binaries, plus `Server.Grpc --check-capabilities`), failing fast with actionable `PlatformNotSupportedException` (`ErrorClass.UnsupportedEnvironment`) errors instead of crashing mid-deploy or mid-session. `Server.Grpc` is not supported on macOS (server-side `SslStream` lacks TLS 1.3).
- **Database Separation:** Keep user settings/tabs/bookmarks (`settings.db`) separate from per-server thumbnail caches (`thumbnails.db`).
- **Drive Enumeration Safety:** Always call `SafeDriveInfo.GetDrives()` instead of `DriveInfo.GetDrives()` directly (macOS/FreeBSD `getmntinfo(3)` is not thread-safe).
- **FFmpeg Native Packages:** `Decoder.Worker` consumes official `nuget.org` `CrabCommander.FFmpeg.Native.<rid>` (`9.0.3`) packages built from `https://github.com/anyoun/CrabCommander-FFmpeg` for `linux-x64`, `linux-arm64`, `osx-arm64`, `win-x64`, and `win-arm64` — pure data-only, decoder-only `LGPL-2.1-or-later` bundles containing only the 5 core libraries (`avutil`, `avcodec`, `avformat`, `swresample`, `swscale`) and `FFmpeg-THIRD-PARTY-NOTICES.txt` (zero MSBuild `.targets`).
- **NuGet Lockfiles:** Portable `Debug` builds enable `RestorePackagesWithLockFile` in `Directory.Build.props`, and CI restores with `--locked-mode` against per-project `packages.lock.json` files (SHA-512 content hashes). When updating NuGet package versions, regenerate lockfiles with `dotnet restore CrabCommander.sln --force-evaluate`. Self-contained `Release` publishes (`tools/ReleaseBuilder`) opt out (`-p:RestorePackagesWithLockFile=false`).

## Deeper Documentation

Read only what your task needs:
- [docs/security.md](docs/security.md) — Ephemeral mTLS threat model and residual risks.
- [docs/search-indexers.md](docs/search-indexers.md) — Platform search indexers (`plocate`, Everything 1.5, Spotlight) setup and fallback rules.
- [docs/testing-and-platform-pitfalls.md](docs/testing-and-platform-pitfalls.md) — OS and test-runner gotchas (macOS display sleep `-6661`, Avalonia headless `PerTest` threading/hotkeys, `InMemoryFileProvider`, `-m:1` builds, symlinks, large Linux mount tables, BSD/POSIX shell quoting, pipe deadlocks).

## Contribution Guidelines

- Branch from `main` and keep PRs narrowly scoped.
- Add or update xUnit tests for logic changes; run `ThemeShowcaseTests` / `MainUiScreenshotTests` when modifying UI layout, fonts, icons, or themes.
- Run `dotnet run --project tools/CiRunner -- license-headers --check` when adding new source files (pass `--update` to rewrite outdated headers).
