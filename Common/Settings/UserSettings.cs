// Copyright (C) 2023-2026 Will Thomas
//
// This file is part of Crab Commander.
//
// Crab Commander is free software: you can redistribute it and/or modify
// it under the terms of the GNU Affero General Public License as
// published by the Free Software Foundation, either version 3 of the
// License, or (at your option) any later version.
//
// Crab Commander is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU Affero General Public License for more details.
//
// You should have received a copy of the GNU Affero General Public License
// along with Crab Commander.  If not, see <https://www.gnu.org/licenses/>.

using System.ComponentModel.DataAnnotations;

namespace CrabCommander.Common.Settings;

/// <summary>
/// Represents the user's last-used settings, persisted to SQLite.
/// Always stored as a single row (Id = 1), upserted on save.
///
/// NOTE: SshPassword is intentionally NOT stored here.
///
/// TODO: Support multiple named SSH profiles (e.g. "Work Server", "Home NAS")
///       by replacing the flat SSH fields with a List&lt;SshProfile&gt; entity.
/// </summary>
public class UserSettings
{
    [Key]
    public int Id { get; set; } = 1;

    // -- SSH Connection (last used) --
    public string SshHost { get; set; } = string.Empty;
    public int SshPort { get; set; } = 22;
    public string SshUsername { get; set; } = string.Empty;

    /// <summary>"Password" or "PrivateKey"</summary>
    public string SshAuthType { get; set; } = "Password";

    public string SshPrivateKeyPath { get; set; } = "~/.ssh/id_rsa";
    public string RemoteDirectory { get; set; } = "~/.crabcommander/";
    public string TargetPlatformOverride { get; set; } = "Auto-detect";

    // -- Appearance --
    /// <summary>
    /// Name of the selected theme (the yaml file name without its extension), or empty
    /// for the built-in default. Added in schema version 2.
    /// </summary>
    public string ThemeName { get; set; } = string.Empty;

    /// <summary>
    /// Whether the optional compact top menu bar is shown on Linux and Windows.
    /// Defaults to <c>true</c>. Added in schema version 17.
    /// </summary>
    public bool ShowMenuBar { get; set; } = true;

    // -- Previewer (added in schema version 8) --
    /// <summary>
    /// Explicit user opt-in to run Decoder.Worker without an OS sandbox when no sandbox backend
    /// is available on the host (e.g., Linux containers with restricted user namespaces).
    /// </summary>
    public bool AllowUnsandboxedPreview { get; set; } = false;

    /// <summary>
    /// When true, spawns a fresh single-file Decoder.Worker for every previewed file instead of
    /// reusing a warm worker across up to 50 safe files.
    /// </summary>
    public bool IsolateEveryPreviewedFile { get; set; } = false;

    /// <summary>Remembered floating F3 preview window position and dimensions.</summary>
    public double? PreviewWindowX { get; set; }
    public double? PreviewWindowY { get; set; }
    public double? PreviewWindowWidth { get; set; }
    public double? PreviewWindowHeight { get; set; }

    // -- Thumbnail cache limits (added in schema version 9) --
    /// <summary>Maximum number of decoded thumbnail bitmaps kept in the L1 in-memory LRU cache.</summary>
    public int ThumbnailMemoryCacheEntries { get; set; } = 256;

    /// <summary>Maximum size in megabytes for the client-side per-server L2 WebP thumbnail cache.</summary>
    public int ThumbnailDiskBudgetMb { get; set; } = 512;

    // -- Main window geometry (added in schema version 12) --
    /// <summary>Remembered main window position, dimensions, and maximized state.</summary>
    public double? MainWindowX { get; set; }
    public double? MainWindowY { get; set; }
    public double? MainWindowWidth { get; set; }
    public double? MainWindowHeight { get; set; }
    public bool MainWindowMaximized { get; set; } = false;

    // -- Remote connection timeouts (added in schema version 13) --
    /// <summary>
    /// Increases SSH, startup, certificate-read, heartbeat, and server idle timeouts for
    /// high-latency or congested links.
    /// </summary>
    public bool SlowLinkMode { get; set; } = false;

    // -- External editor (added in schema version 14) --
    /// <summary>
    /// User-configured external editor command/path (optionally with arguments or <c>{file}</c>)
    /// launched by F4 Edit; empty falls back to <c>$VISUAL</c>/<c>$EDITOR</c> or the OS default handler.
    /// </summary>
    public string ExternalEditorCommand { get; set; } = string.Empty;

    /// <summary>
    /// When <c>true</c>, launches the configured external editor inside a terminal emulator
    /// (known terminal editors such as <c>vim</c>, <c>nvim</c>, <c>nano</c>, and <c>hx</c> are also
    /// auto-detected).
    /// </summary>
    public bool ExternalEditorUseTerminal { get; set; } = false;

    // -- Release update checking --
    /// <summary>
    /// When <c>true</c>, checks the configured GitHub (or Gitea-compatible) releases endpoint at most once every 24 hours.
    /// </summary>
    public bool AutoCheckUpdates { get; set; } = true;

    /// <summary>ISO-8601 UTC timestamp of the last completed release update check.</summary>
    public string LastUpdateCheckUtc { get; set; } = string.Empty;

    /// <summary>HTTP ETag cached from the previous release update check.</summary>
    public string LastUpdateETag { get; set; } = string.Empty;

    /// <summary>Optional custom GitHub (or Gitea-compatible) latest-release API URL override.</summary>
    public string UpdateFeedUrl { get; set; } = string.Empty;

    // -- Search & Jump to Anywhere --
    /// <summary>
    /// Indexed search backend mode (<c>0 = Auto</c>, <c>1 = ExternalOnly</c>, <c>2 = InternalOnly</c>).
    /// </summary>
    public int IndexedSearchBackendMode { get; set; } = 0;

    /// <summary>Optional user-configured path to <c>plocate</c> on Linux.</summary>
    public string CustomPlocatePath { get; set; } = string.Empty;

    /// <summary>Optional Everything named instance on Windows.</summary>
    public string CustomEverythingInstance { get; set; } = string.Empty;

    /// <summary>Remembered width of the Jump to Anywhere overlay.</summary>
    public double JumpOverlayWidth { get; set; } = 700;

    /// <summary>Remembered height of the Jump to Anywhere overlay.</summary>
    public double JumpOverlayHeight { get; set; } = 440;

    /// <summary>Semicolon-delimited directory names/prefixes skipped by default during Jump indexing.</summary>
    public string JumpHardIgnoreDirs { get; set; } = @".git;node_modules;bin;obj;.vs;.cache;__pycache__;/usr/lib;/System;Windows\WinSxS";

    /// <summary>Semicolon-delimited default exclusion globs applied to searches.</summary>
    public string SearchDefaultExcludeGlobs { get; set; } = string.Empty;

    /// <summary>Default per-file size cap in megabytes for full-text content searches.</summary>
    public int SearchMaxFileSizeMb { get; set; } = 10;

    // -- Browsing / Live auto-refresh (added in schema version 21) --
    /// <summary>
    /// When <c>true</c>, watches local directories for external changes and silently refreshes
    /// the pane while preserving scroll offset, cursor, and marked multi-selection.
    /// Defaults to <c>true</c>.
    /// </summary>
    public bool AutoRefreshLocalFolders { get; set; } = true;

    // Future settings (UI prefs, sort order, etc.) can be added here as new nullable
    // columns with safe defaults, each one with its own schema migration step.
}
