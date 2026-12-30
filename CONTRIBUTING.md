# Contributing to CrabCommander

Thank you for your interest in contributing to CrabCommander!

## Prerequisites

- **[.NET 10.0 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)** (see `global.json`)
- Supported development platforms: **Linux**, **macOS**, and **Windows 11 / Server 2022+**
- Optional Linux tools for full integration tests: `bubblewrap`, `openssh-server`, `openssh-sftp-server`, `plocate`, `zstd`, `libfontconfig1`, `libfreetype6`

## Local Validation

Run the unified CI runner before opening a pull request:

```bash
# Unit/UI tests, license headers, layering policy checks, and formatting:
dotnet run --project tools/CiRunner -- --skip-integration

# Full validation including OS integration tests:
dotnet run --project tools/CiRunner
```

Check or update AGPLv3+ license headers when adding new source files:

```bash
dotnet run --project tools/CiRunner -- license-headers --check
dotnet run --project tools/CiRunner -- license-headers
```

If you are building in a restricted container that blocks `memfd_create(2)` / `shm_open(2)`, pass `--no-apphost` (or set `CRABCOMMANDER_NO_APPHOST=1`).

## Project Layout & Key Invariants

- **Layering:** Keep `Common/`, `Server.Grpc/`, `Decoder.Worker/`, and `tools/CiRunner/` completely free of Avalonia, UI, and font dependencies.
- **`Everything3.Net` License Isolation:** `Everything3.Net/` and `Everything3.Net.Tests/` are standalone **MIT-licensed** (`SPDX-License-Identifier: MIT`) projects and must stay free of CrabCommander, Avalonia, and gRPC dependencies.
- **Previewer Security:** Untrusted file parsing/decoding runs strictly inside OS-sandboxed `Decoder.Worker` (never in the UI or `Server.Grpc` process).
- **Paired Releases:** Client and `Server.Grpc` are strictly paired per release; avoid cross-version wire shims or legacy protocol fallbacks.
- **Icons & Themes:** All icon codepoints in `UI/Themes/FileIcons.cs` must exist in `UI/Assets/Fonts/fa-solid-900.ttf`. When changing icon categories or theme colors, update all 11 `themes/*.yaml` files and verify >= 4.5:1 WCAG AA contrast via `ThemeShowcaseTests`.
- **NuGet Lockfiles:** Portable `Debug` builds lock dependencies in `packages.lock.json`. When updating package versions, regenerate lockfiles with `dotnet restore CrabCommander.sln --force-evaluate`.
- **Database Separation:** Keep user settings/tabs/bookmarks (`settings.db`) separate from per-server thumbnail caches (`thumbnails.db`).

## Pull Request Guidelines

- Branch from `main` and keep pull requests focused and narrowly scoped.
- Add or update xUnit tests for logic changes; run `MainUiScreenshotTests` and `ThemeShowcaseTests` when changing UI layout, fonts, icons, or themes.
- AI-assisted pull requests are welcome as long as they follow the project's invariants, include clear rationale, and pass `tools/CiRunner`.

## Licensing

By contributing to CrabCommander, you agree that your contributions are licensed under the repository's license:

- **`AGPL-3.0-or-later`** for CrabCommander projects (see [COPYING.md](COPYING.md)).
- **`MIT`** for `Everything3.Net/` and `Everything3.Net.Tests/` (see [Everything3.Net/LICENSE](Everything3.Net/LICENSE)).
