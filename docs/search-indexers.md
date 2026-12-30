# External Search Indexers Setup & Troubleshooting

CrabCommander ships with a built-in parallel file walker and SIMD/`RegexOptions.NonBacktracking` content searcher (`InternalContentSearcher`) that work everywhere with zero external tools. When available and compatible with the active query filters, it can accelerate **indexed file searches** using platform-native OS indexers. Full-text content searches always run on the built-in engine.

All adapters gracefully fall back to the built-in engine whenever a query uses unsupported filters (for example `.gitignore`, regex, fuzzy matching, metadata filters, or unindexed paths).

## Linux: `plocate` / `mlocate`

- **Install (Debian / Ubuntu):** `sudo apt install plocate`
- **Build or refresh the index:** `sudo updatedb`
- **Unsupported variant:** GNU findutils `locate` is explicitly rejected during capability probing.
- **Custom binary path:** `CustomPlocatePath` is persisted in `settings.db` (`SearchSettings`) if `plocate` is outside `PATH` (configurable in Settings → Search).
- **Automatic fallback triggers:**
  - Paths pruned by `/etc/updatedb.conf` (`PRUNEPATHS`, `PRUNENAMES`, or `PRUNEFS` matched via `/proc/self/mountinfo`).
  - `Substring` queries containing `*`, `?`, or `[`, or `Glob` queries containing `[` (because `plocate` applies POSIX `fnmatch` rules while the internal walker matches `[` literally).
  - Non-recursive, regex, fuzzy, metadata-filtered, `.gitignore`, or multi-root queries.
- **Permissions / sandboxes:** `plocate` relies on its setgid binary (`plocate` group) to read `/var/lib/plocate/plocate.db`. Restricted sandboxes with `no_new_privs` may block it; in that case CrabCommander falls back automatically to the built-in walker.

## Windows: Everything 1.5 (Named-Pipe IPC)

- **Requirement:** **Everything 1.5** (Beta or Alpha) running in the same user session. Everything 1.4 does not expose the SDK 3 named-pipe IPC protocol and is reported as `legacy_1_4`.
- **Instance discovery order:**
  1. Custom instance configured via `CustomEverythingInstance` in `settings.db` (`SearchSettings`), if set (configurable in Settings → Search).
  2. Default unnamed instance (`\\.\PIPE\Everything IPC`, used by Everything 1.5 Beta).
  3. Alpha instance (`\\.\PIPE\Everything IPC (1.5a)`).
  Each candidate checks the session-qualified pipe (`Everything IPC Session <id>`) first, then the unversioned pipe.
- **Elevation parity:** Running Everything as Administrator while CrabCommander runs at Medium integrity causes `UnauthorizedAccessException` (`IpcPipeNotFound` with an elevation diagnostic). Run both at the same integrity level or use the Everything Service.
- **Automatic fallback triggers:** UNC paths (`\\server\share`), regex, fuzzy, `.gitignore`, OR-groups, metadata filters, or unavailable IPC pipes.

## macOS: Spotlight (`mdfind`)

- **Check indexing status:** `mdutil -s /` (must report `Indexing enabled`). External volumes under `/Volumes/<name>` are probed individually with `mdutil -s /Volumes/<name>` and fall back automatically (`spotlight_volume_unindexed`) when unindexed.
- **Blind spots automatically routed to the internal walker:**
  - Hidden/dotfile searches (`IncludeHidden = true`).
  - `/tmp`, `/private/tmp`, `/var`, `/private/var`, `/etc`, `/private/etc`, `/usr`, `/bin`, `/sbin`, `/opt`, `/dev`, `/System`, `/Library`, `~/Library/Preferences`, and any dot-prefixed path segment (including symlinks that canonicalize into these paths).
  - `~/Library/CloudStorage` and `~/Library/Mobile Documents` remain indexed by Spotlight.
  - Multi-root, regex, fuzzy, `.gitignore`, OR-group, non-recursive, symlink-following, wildcard-only (`*`, `???`), or metadata-filtered queries.
- **Glob & package matching:** Interior-`*` and `?` globs are decomposed into ANDed prefix/suffix/substring MDQuery clauses and post-filtered on `entry.Name` to avoid `mdfind` wildcard quirks. Folder searches query `public.directory` so `.app` and other bundle packages match consistently with the internal walker.

## Case-Sensitivity (`CaseSensitivityMode.Smart`)

When a query contains mixed-case multi-term tokens (for example, `Foo bar`), `CaseSensitivityMode.Smart` differs by engine due to CLI/IPC protocol constraints:
- **Linux `plocate` & Windows Everything 1.5 (global):** Evaluated globally across all query terms because `plocate`'s `-i` flag and Everything's `MatchCase` flag apply to the whole query; if any term contains an uppercase letter, all terms are matched case-sensitively.
- **macOS Spotlight (`mdfind`) & built-in walker (per-term):** Evaluated per term so `"Foo"` matches case-sensitively while `"bar"` matches case-insensitively.

## Content Search & `ripgrep` (`rg`) Reference Baseline

- Interactive runtime full-text content searches **always** run on CrabCommander's built-in .NET 10 SIMD + `RegexOptions.NonBacktracking` engine (`InternalContentSearcher`).
- `ripgrep` (`rg`) is **not** invoked for interactive runtime searches; it is only an optional reference baseline used by `Benchmarks --search` for performance comparisons.
- **Optional benchmark install:** `sudo apt install ripgrep` (Linux), `brew install ripgrep` (macOS), `winget install BurntSushi.ripgrep.MSVC` (Windows).
