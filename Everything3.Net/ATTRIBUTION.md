# Attribution & Windows Verification Checklist

`Everything3.Net` is a standalone, zero-dependency, MIT-licensed managed .NET 10
library implementing the named-pipe IPC client architecture of voidtools
**Everything SDK 3** (`https://github.com/voidtools/everything_sdk3`).

## License Isolation

- **License:** MIT (see `LICENSE` in this directory).
- **Upstream Design:** Modeled on the public API surface and named-pipe IPC
  design of `voidtools/everything_sdk3`, Copyright (C) David Carpenter
  (voidtools).
- Every source file in `Everything3.Net/` and `Everything3.Net.Tests/` carries
  `SPDX-License-Identifier: MIT` and has zero dependencies on CrabCommander,
  Avalonia, or gRPC so it remains cleanly isolated from CrabCommander's
  `AGPL-3.0-or-later` license.

## Provenance & Verified Upstream Commit

- **Verified against:** `voidtools/everything_sdk3` commit
  `4b4393519f79249e781cf40d1306d20519330c58` (`include/Everything3.h` and
  `src/Everything3.c`).
- Cross-checked directly on Linux against the upstream C sources:
  - `IpcFrameHeader` layout (`DWORD code`, `DWORD size`, little-endian)
  - `Everything3ErrorCode` (`0`, `0xE0000001`–`0xE000000D`)
  - `IpcCommandCode` (`GetIpcPipeVersion = 0`, `GetMajorVersion = 1`,
    `GetMinorVersion = 2`, `GetRevision = 3`, `GetBuildNumber = 4`,
    `GetTargetMachine = 5`, `FindPropertyFromName = 6`, `Search = 7`,
    `IsDbLoaded = 8`, `GetResults = 22`, `Sort = 23`)
  - `IpcResponseCode` (`OkMoreData = 100`, `Ok = 200`, `BadRequest = 400`,
    `Cancelled = 401`, `NotFound = 404`, `OutOfMemory = 500`,
    `InvalidCommand = 501`; unknown codes map to `BadResponse = 0xE000000A`)
  - `IpcSearchFlags`, `IpcSortFlags`, `IpcPropertyRequestFlags`,
    `IpcResultItemFlags`, and `Everything3PropertyValueType` (`0`–`21`)
  - Bijective VLQ encoding (`_everything3_copy_len_vlq` /
    `_everything3_stream_read_len_vlq`), 64-bit/32-bit `SIZE_T` framing,
    header-level property schema, `UINT64_MAX` unknown sentinel for `Size` and
    FILETIME dates, 4-byte `DWORD` `IsDbLoaded` response, and `folder:`/`file:`
    syntax mapping for `FoldersOnly`/`FilesOnly`
  - Named-pipe path formats and `%`/`:` URL escaping in
    `Transport/NamedPipeEverything3Transport.cs` (`\` is intentionally rejected
    by `ValidateInstanceName` for pipe-path hardening rather than URL-escaped,
    along with `/`, `..`, NUL, and control characters):
    `\\.\PIPE\Everything IPC`,
    `\\.\PIPE\Everything IPC (<instance>)`,
    `\\.\PIPE\Everything IPC Session <session-id>`,
    `\\.\PIPE\Everything IPC Session <session-id> (<instance>)`

## Windows Live Verification

Verified on Windows 11 against a live **Everything 1.5 Beta** instance (unnamed
instance / session-qualified pipe `\\.\PIPE\Everything IPC Session 1` and base
pipe `\\.\PIPE\Everything IPC`):

1. `dotnet test Everything3.Net.Tests\Everything3.Net.Tests.csproj` — all tests
   passed, including `Everything3LiveWindowsTests` (handshake, version,
   `IsDBLoaded`, file search with properties, `FoldersOnly` search, and
   nonexistent custom instance returning `Everything3ErrorCode.IpcPipeNotFound`).
2. `EverythingSdk3Adapter` live smoke test verified `SearchRouter` `Auto` routing
   (`everything3`), `.gitignore` fallback (`gitignore_requires_internal_walker`),
   and missing custom instance fallback to the internal walker.
3. Everything 1.4-only detection (`legacy_1_4` via
   `EVERYTHING_TASKBAR_NOTIFICATION` when 1.5 IPC pipes are absent) and
   elevation mismatch handling (`ipc_access_denied` / `everything_ipc_access_denied`
   preserving `UnauthorizedAccessException` inside `IpcPipeNotFound`) verified.
