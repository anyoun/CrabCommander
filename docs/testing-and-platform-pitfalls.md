# Testing & Platform Pitfalls

Repo-specific OS, runtime, and test-runner gotchas discovered while developing and verifying CrabCommander across macOS, Linux, and Windows.

## macOS Display Sleep & Live AppKit Tests (`CVDisplayLink` `-6661`)

- `Avalonia.Native`'s `RenderTimer` crashes when the macOS screen is asleep, locked, or headless because `CVDisplayLinkCreateWithActiveCGDisplays` returns `-6661`.
- Tests requiring `IntegrationRequirements.MacOsDesktop` use `IntegrationFactDiscoverer` / `MacDesktopIntegrationTestCase` (`Tests/Integration/IntegrationFactAttribute.cs`) to probe `CGSessionCopyCurrentDictionary` and `CVDisplayLinkCreateWithActiveCGDisplays` at **execution** time (not just discovery time) and skip cleanly when no awake display is available.
- Set `CRABCOMMANDER_REQUIRE_MAC_DESKTOP=1` to fail instead of skipping when live AppKit verification is required (`Tests/Integration/MacNativeMenuIntegrationTests.cs`, `Tests/MacNativeTestHost`).

## Avalonia Headless UI Tests (`HeadlessAvaloniaFixture`)

- **`PerTest` isolation & UI-thread affinity:** Wrap async UI/ViewModel tests in a single `_avalonia.OnUiThreadAsync(async () => { ... })` so `Dispatcher.UIThread` and `MainViewModel.Dispose()` stay on the same UI thread; never pump across multiple `OnUiThread` calls, block on `GetAwaiter().GetResult()` inside `OnUiThread`, or touch Avalonia controls, `NativeMenu`, or `AvaloniaObject` instances off the headless UI thread (which can deterministically deadlock across test classes, for example `MenuBarTests` hanging after `PreviewerCoreTests`). Always set `view.DataContext = null;` before `view.Close()`.
- **`MainView` is a `Window`:** Call `view.Show()` / `view.Close()` directly rather than wrapping `MainView` inside another `Window`.
- **Wait for initial async loads:** After constructing `MainViewModel` or toggling Quick View, await `!Left.IsLoading && !Right.IsLoading` (and `!Preview.ViewModel.IsLoading`) before injecting synthetic state or sending `view.KeyPress(...)`.
- **macOS hotkey configuration:** `AvaloniaHeadless` does not automatically configure macOS `Meta` (`Cmd`) text and command gestures. `HeadlessAvaloniaFixture.TestApp.Initialize()` explicitly populates `PlatformSettings.HotkeyConfiguration` on macOS; mirror this setup if adding another headless test application.

## `InMemoryFileProvider` Root Content Search

- Never run `SearchContent` against the default `InMemoryFileProvider()` root `"/"` (synthesizes ~8,500 files up to 10 MB each in `Common/InMemoryFileProvider.cs` and hangs tests); use a tiny isolated temp directory or a minimal stub `IFileProvider`.

## Sequential Builds & Isolated Flake Checks

- Never run concurrent `dotnet build` / `dotnet test` processes against the same worktree (causes `MSB4166` MSBuild child-node collisions); pass `-m:1`, use `--blame-hang-timeout 15s`–`30s`, and run new or modified UI/async tests 3× in isolation.

## Drive Enumeration (`SafeDriveInfo`) & Large Linux Mount Tables

- On macOS and FreeBSD, .NET's `DriveInfo.GetDrives()` calls `getmntinfo(3)`, which uses a non-thread-safe static buffer and can cause an access violation when invoked concurrently. Always call `SafeDriveInfo.GetDrives()` (`Common/SafeDriveInfo.cs`), which serializes enumeration on macOS and FreeBSD and stays lock-free on other platforms.
- Containerized or sandboxed Linux hosts can expose 2,000+ `/proc/mounts` entries. Multi-worker `LocalFileProvider.GetDrives()` sweeps (`statvfs` per mount) can exceed a 30 s hang timeout (`--blame-hang-timeout 30s`), so concurrency tests should gate their worker count and iterations on `SafeDriveInfo.GetDrives().Length` (see `Tests/DrivePickerTests.cs`).

## macOS Temp Directories & Symlink Canonicalization

- On macOS, `Path.GetTempPath()` resolves to `/var/folders/...` (not `/tmp`), and `/tmp`, `/var`, and `/etc` are symlinks into `/private/*`. Tests must not assume a `/tmp` prefix (see `Tests/PathBreadcrumbTests.cs`).
- Use `SymlinkUtility.TryGetRealPath` (`Common/SymlinkUtility.cs`, backed by POSIX `realpath(3)` with a recursive `TryGetRealPathManaged` fallback) for security boundaries (`OsTrash`) and blind-spot resolution (`SpotlightAdapter`) so multi-hop intermediate symlinks resolve accurately and symlink loops, missing paths, and broken symlinks fail closed.

## macOS Spotlight Live Tests & Blind Spots

- Live tests in `Tests/Search/SpotlightLiveMacTests.cs` are gated behind `CRABCOMMANDER_LIVE_SPOTLIGHT=1`.
- Spotlight skips `/tmp`, `/private/tmp`, `/var`, `/private/var`, system paths, and dot-prefixed path segments (including dot-prefixed repo checkouts). Place live Spotlight fixtures in a non-hidden directory outside temp paths, and inject `isBlindSpotPath` in unit tests (`Tests/Search/ExternalAdapterTests.cs`).
- See [search-indexers.md](search-indexers.md) for the full list of Spotlight, `plocate`, and Everything 1.5 blind spots and fallback rules.

## POSIX / BSD Shell Portability & Quoting in Remote SSH Commands

- macOS/BSD `chmod` rejects GNU-style `chmod +x -- <path>` (it treats `--` as a filename). Always use POSIX `chmod -- +x "$1"`.
- Never interpolate remote paths inside double quotes (for example, `$"chmod +x \"{path}\""`). Pass paths as positional arguments via `RemoteServerHandle.BuildPosixShellCommand` (`/bin/sh -c '...' _ <single-quoted-args>`), as done in `BuildChmodExecutableCommand`, `BuildExecutableProbeCommand`, and `BuildBundleExtractCommand` (`Common/Server/RemoteServerHandle.cs`).

## Child-Process `stdout` / `stderr` Pipe Deadlocks

- Reading `StandardOutput` synchronously to EOF before reading `StandardError` deadlocks whenever `stderr` fills its pipe buffer (observed during `dotnet publish` in `RemoteServerHandle`). Always drain both streams concurrently with `Task.WhenAll(ReadToEndAsync(), ReadToEndAsync())` before awaiting process exit.

## Native DLL Resolution Test Isolation

- Under `dotnet test`, `AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES")` contains the host's built `runtimes/` paths, which leaks real host libraries into fallback unit tests (for example, `VideoDecoder.ResolveLibraryDirectory` in `Decoder.Worker/VideoDecoder.cs` and `Tests/PreviewerPdfAndVideoTests.cs`). Inject explicit search directories when testing missing-library or fallback resolution paths.

## `.gitignore` Shadowing Test Fixtures

- Broad ignore rules such as `*.log` silently exclude sample fixtures (for example, `Common/SampleMedia/sample_log.log`) and cause tests to fail on fresh clones unless explicitly negated in `.gitignore` (`!Common/SampleMedia/sample_log.log`).
