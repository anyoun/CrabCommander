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

using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using CrabCommander.Common;

namespace CrabCommander.Common.Settings;

/// <summary>
/// The settings database. The schema is versioned with SQLite's <c>user_version</c>
/// pragma: <see cref="MigrateSchema"/> walks the database forward one ordered step at a
/// time, and a database that a newer build has already upgraded is refused rather than
/// silently downgraded.
/// </summary>
public class SettingsDbContext : DbContext
{
    private readonly static ILogger Logger = LoggerFactory.CreateLogger();

    /// <summary>The schema version this build writes and expects.</summary>
    public const int CurrentSchemaVersion = 21;

    /// <summary>
    /// Ordered schema steps. Each entry takes the database from
    /// <c>Version - 1</c> to <c>Version</c> and is applied in a single transaction.
    /// </summary>
    private static readonly IReadOnlyList<SchemaMigration> Migrations =
    [
        new(1, "baseline UserSettings table", """
            CREATE TABLE IF NOT EXISTS "UserSettings" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_UserSettings" PRIMARY KEY AUTOINCREMENT,
                "SshHost" TEXT NOT NULL DEFAULT '',
                "SshPort" INTEGER NOT NULL DEFAULT 22,
                "SshUsername" TEXT NOT NULL DEFAULT '',
                "SshAuthType" TEXT NOT NULL DEFAULT 'Password',
                "SshPrivateKeyPath" TEXT NOT NULL DEFAULT '~/.ssh/id_rsa',
                "RemoteDirectory" TEXT NOT NULL DEFAULT '~/.crabcommander/',
                "TargetPlatformOverride" TEXT NOT NULL DEFAULT 'Auto-detect'
            );
            """),
        new(2, "UserSettings.ThemeName", """
            ALTER TABLE "UserSettings" ADD COLUMN "ThemeName" TEXT NOT NULL DEFAULT '';
            """),
        new(3, "baseline CommandHistory table", """
            CREATE TABLE IF NOT EXISTS "CommandHistory" (
                "CommandId" TEXT NOT NULL CONSTRAINT "PK_CommandHistory" PRIMARY KEY,
                "UseCount" INTEGER NOT NULL DEFAULT 0,
                "LastUsedUtc" TEXT NOT NULL DEFAULT '',
                "LastQueryPhrase" TEXT NOT NULL DEFAULT ''
            );
            """),
        new(4, "baseline PaneTabs table", """
            CREATE TABLE IF NOT EXISTS "PaneTabs" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_PaneTabs" PRIMARY KEY AUTOINCREMENT,
                "ServerKey" TEXT NOT NULL,
                "PaneSide" TEXT NOT NULL,
                "SortOrder" INTEGER NOT NULL DEFAULT 0,
                "Path" TEXT NOT NULL DEFAULT '',
                "IsActive" INTEGER NOT NULL DEFAULT 0,
                "IsFocusedPane" INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS "IX_PaneTabs_ServerKey_PaneSide_SortOrder"
                ON "PaneTabs" ("ServerKey", "PaneSide", "SortOrder");
            """),
        new(5, "PaneTabs sort column and direction", """
            ALTER TABLE "PaneTabs" ADD COLUMN "SortColumn" TEXT NOT NULL DEFAULT '';
            ALTER TABLE "PaneTabs" ADD COLUMN "SortDescending" INTEGER NOT NULL DEFAULT 0;
            """),
        new(6, "baseline Bookmarks table", """
            CREATE TABLE IF NOT EXISTS "Bookmarks" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_Bookmarks" PRIMARY KEY AUTOINCREMENT,
                "ServerKey" TEXT NOT NULL,
                "Name" TEXT NOT NULL DEFAULT '',
                "Path" TEXT NOT NULL DEFAULT '',
                "SortOrder" INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS "IX_Bookmarks_ServerKey_SortOrder"
                ON "Bookmarks" ("ServerKey", "SortOrder");
            """),
        new(7, "baseline DriveHistory table", """
            CREATE TABLE IF NOT EXISTS "DriveHistory" (
                "ServerKey" TEXT NOT NULL,
                "RootPath" TEXT NOT NULL,
                "UseCount" INTEGER NOT NULL DEFAULT 0,
                "LastUsedUtc" TEXT NOT NULL DEFAULT '',
                "LastQueryPhrase" TEXT NOT NULL DEFAULT '',
                CONSTRAINT "PK_DriveHistory" PRIMARY KEY ("ServerKey", "RootPath")
            );
            CREATE INDEX IF NOT EXISTS "IX_DriveHistory_ServerKey"
                ON "DriveHistory" ("ServerKey");
            """),
        new(8, "UserSettings previewer preferences and window geometry", """
            ALTER TABLE "UserSettings" ADD COLUMN "AllowUnsandboxedPreview" INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE "UserSettings" ADD COLUMN "IsolateEveryPreviewedFile" INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE "UserSettings" ADD COLUMN "PreviewWindowX" REAL NULL;
            ALTER TABLE "UserSettings" ADD COLUMN "PreviewWindowY" REAL NULL;
            ALTER TABLE "UserSettings" ADD COLUMN "PreviewWindowWidth" REAL NULL;
            ALTER TABLE "UserSettings" ADD COLUMN "PreviewWindowHeight" REAL NULL;
            """),
        new(9, "UserSettings thumbnail cache L1 and L2 budgets", """
            ALTER TABLE "UserSettings" ADD COLUMN "ThumbnailMemoryCacheEntries" INTEGER NOT NULL DEFAULT 256;
            ALTER TABLE "UserSettings" ADD COLUMN "ThumbnailDiskBudgetMb" INTEGER NOT NULL DEFAULT 512;
            """),
        new(10, "PaneTabs view mode and thumbnail bucket size", """
            CREATE TABLE IF NOT EXISTS "PaneTabs" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_PaneTabs" PRIMARY KEY AUTOINCREMENT,
                "ServerKey" TEXT NOT NULL,
                "PaneSide" TEXT NOT NULL,
                "SortOrder" INTEGER NOT NULL DEFAULT 0,
                "Path" TEXT NOT NULL DEFAULT '',
                "IsActive" INTEGER NOT NULL DEFAULT 0,
                "IsFocusedPane" INTEGER NOT NULL DEFAULT 0,
                "SortColumn" TEXT NOT NULL DEFAULT '',
                "SortDescending" INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS "IX_PaneTabs_ServerKey_PaneSide_SortOrder"
                ON "PaneTabs" ("ServerKey", "PaneSide", "SortOrder");
            ALTER TABLE "PaneTabs" ADD COLUMN "ViewMode" TEXT NOT NULL DEFAULT '';
            ALTER TABLE "PaneTabs" ADD COLUMN "ThumbnailSize" INTEGER NOT NULL DEFAULT 128;
            """),
        new(11, "Trusted SSH host keys table", """
            CREATE TABLE IF NOT EXISTS "TrustedSshHostKeys" (
                "Host" TEXT NOT NULL,
                "Port" INTEGER NOT NULL,
                "KeyType" TEXT NOT NULL,
                "PublicKeyBase64" TEXT NOT NULL,
                "FingerprintSha256" TEXT NOT NULL,
                "FirstSeenUtc" TEXT NOT NULL,
                "LastVerifiedUtc" TEXT NOT NULL,
                CONSTRAINT "PK_TrustedSshHostKeys" PRIMARY KEY ("Host", "Port", "KeyType")
            );
            CREATE INDEX IF NOT EXISTS "IX_TrustedSshHostKeys_Host_Port"
                ON "TrustedSshHostKeys" ("Host", "Port");
            """),
        new(12, "UserSettings main window geometry and maximized state", """
            ALTER TABLE "UserSettings" ADD COLUMN "MainWindowX" REAL NULL;
            ALTER TABLE "UserSettings" ADD COLUMN "MainWindowY" REAL NULL;
            ALTER TABLE "UserSettings" ADD COLUMN "MainWindowWidth" REAL NULL;
            ALTER TABLE "UserSettings" ADD COLUMN "MainWindowHeight" REAL NULL;
            ALTER TABLE "UserSettings" ADD COLUMN "MainWindowMaximized" INTEGER NOT NULL DEFAULT 0;
            """),
        new(13, "UserSettings.SlowLinkMode", """
            ALTER TABLE "UserSettings" ADD COLUMN "SlowLinkMode" INTEGER NOT NULL DEFAULT 0;
            """),
        new(14, "UserSettings.ExternalEditorCommand and ExternalEditorUseTerminal", """
            ALTER TABLE "UserSettings" ADD COLUMN "ExternalEditorCommand" TEXT NOT NULL DEFAULT '';
            ALTER TABLE "UserSettings" ADD COLUMN "ExternalEditorUseTerminal" INTEGER NOT NULL DEFAULT 0;
            """),
        new(15, "ServerPreferences table for per-server sandbox opt-out", """
            CREATE TABLE IF NOT EXISTS "ServerPreferences" (
                "ServerKey" TEXT NOT NULL CONSTRAINT "PK_ServerPreferences" PRIMARY KEY,
                "AllowUnsandboxedThumbnails" INTEGER NOT NULL DEFAULT 0,
                "UpdatedUtc" TEXT NOT NULL
            );
            """),
        new(16, "UserSettings update checker state and feed URL", """
            ALTER TABLE "UserSettings" ADD COLUMN "AutoCheckUpdates" INTEGER NOT NULL DEFAULT 1;
            ALTER TABLE "UserSettings" ADD COLUMN "LastUpdateCheckUtc" TEXT NOT NULL DEFAULT '';
            ALTER TABLE "UserSettings" ADD COLUMN "LastUpdateETag" TEXT NOT NULL DEFAULT '';
            ALTER TABLE "UserSettings" ADD COLUMN "UpdateFeedUrl" TEXT NOT NULL DEFAULT '';
            """),
        new(17, "UserSettings.ShowMenuBar", """
            ALTER TABLE "UserSettings" ADD COLUMN "ShowMenuBar" INTEGER NOT NULL DEFAULT 1;
            """),
        new(18, "Search Suite user settings, saved search bookmarks, JumpFrecency, and SearchHistory", """
            ALTER TABLE "UserSettings" ADD COLUMN "IndexedSearchBackendMode" INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE "UserSettings" ADD COLUMN "CustomPlocatePath" TEXT NOT NULL DEFAULT '';
            ALTER TABLE "UserSettings" ADD COLUMN "CustomEverythingInstance" TEXT NOT NULL DEFAULT '';
            ALTER TABLE "UserSettings" ADD COLUMN "JumpOverlayWidth" REAL NOT NULL DEFAULT 700;
            ALTER TABLE "UserSettings" ADD COLUMN "JumpOverlayHeight" REAL NOT NULL DEFAULT 440;
            ALTER TABLE "UserSettings" ADD COLUMN "JumpHardIgnoreDirs" TEXT NOT NULL DEFAULT '.git;node_modules;bin;obj;.vs;.cache;__pycache__;/usr/lib;/System;Windows\WinSxS';
            ALTER TABLE "UserSettings" ADD COLUMN "SearchDefaultExcludeGlobs" TEXT NOT NULL DEFAULT '';
            ALTER TABLE "UserSettings" ADD COLUMN "SearchMaxFileSizeMb" INTEGER NOT NULL DEFAULT 10;
            CREATE TABLE IF NOT EXISTS "Bookmarks" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_Bookmarks" PRIMARY KEY AUTOINCREMENT,
                "ServerKey" TEXT NOT NULL,
                "Name" TEXT NOT NULL DEFAULT '',
                "Path" TEXT NOT NULL DEFAULT '',
                "SortOrder" INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS "IX_Bookmarks_ServerKey_SortOrder"
                ON "Bookmarks" ("ServerKey", "SortOrder");
            ALTER TABLE "Bookmarks" ADD COLUMN "BookmarkKind" INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE "Bookmarks" ADD COLUMN "SerializedSearchJson" TEXT NULL;
            CREATE TABLE IF NOT EXISTS "JumpFrecency" (
                "ServerKey" TEXT NOT NULL DEFAULT '',
                "ScopeMode" INTEGER NOT NULL DEFAULT 0,
                "ScopeRoot" TEXT NOT NULL DEFAULT '',
                "TargetPath" TEXT NOT NULL DEFAULT '',
                "VisitCount" INTEGER NOT NULL DEFAULT 0,
                "LastVisitedUtcTicks" INTEGER NOT NULL DEFAULT 0,
                CONSTRAINT "PK_JumpFrecency" PRIMARY KEY ("ServerKey", "ScopeMode", "ScopeRoot", "TargetPath")
            );
            CREATE INDEX IF NOT EXISTS "IX_JumpFrecency_ServerKey_ScopeMode_ScopeRoot"
                ON "JumpFrecency" ("ServerKey", "ScopeMode", "ScopeRoot");
            CREATE TABLE IF NOT EXISTS "SearchHistory" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_SearchHistory" PRIMARY KEY AUTOINCREMENT,
                "ServerKey" TEXT NOT NULL DEFAULT '',
                "Kind" INTEGER NOT NULL DEFAULT 0,
                "Query" TEXT NOT NULL DEFAULT '',
                "LastUsedUtcTicks" INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS "IX_SearchHistory_ServerKey_Kind_LastUsedUtcTicks"
                ON "SearchHistory" ("ServerKey", "Kind", "LastUsedUtcTicks");
            """),
        new(19, "JumpFrecency.IsDirectory", """
            ALTER TABLE "JumpFrecency" ADD COLUMN "IsDirectory" INTEGER NOT NULL DEFAULT 0;
            """),
        new(20, "PaneTabs.IsPinned", """
            CREATE TABLE IF NOT EXISTS "PaneTabs" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_PaneTabs" PRIMARY KEY AUTOINCREMENT,
                "ServerKey" TEXT NOT NULL,
                "PaneSide" TEXT NOT NULL,
                "SortOrder" INTEGER NOT NULL DEFAULT 0,
                "Path" TEXT NOT NULL DEFAULT '',
                "IsActive" INTEGER NOT NULL DEFAULT 0,
                "IsFocusedPane" INTEGER NOT NULL DEFAULT 0,
                "SortColumn" TEXT NOT NULL DEFAULT '',
                "SortDescending" INTEGER NOT NULL DEFAULT 0,
                "ViewMode" TEXT NOT NULL DEFAULT '',
                "ThumbnailSize" INTEGER NOT NULL DEFAULT 128
            );
            CREATE INDEX IF NOT EXISTS "IX_PaneTabs_ServerKey_PaneSide_SortOrder"
                ON "PaneTabs" ("ServerKey", "PaneSide", "SortOrder");
            ALTER TABLE "PaneTabs" ADD COLUMN "IsPinned" INTEGER NOT NULL DEFAULT 0;
            """),
        new(21, "UserSettings.AutoRefreshLocalFolders", """
            ALTER TABLE "UserSettings" ADD COLUMN "AutoRefreshLocalFolders" INTEGER NOT NULL DEFAULT 1;
            """),
    ];

    /// <summary>
    /// Resolves to:
    ///   macOS  — ~/Library/Application Support/CrabCommander/settings.db
    ///   Windows — %APPDATA%\CrabCommander\settings.db
    ///   Linux  — ~/.config/CrabCommander/settings.db
    /// </summary>
    public static readonly string DbPath = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "CrabCommander",
        "settings.db");

    public SettingsDbContext() { }

    public SettingsDbContext(DbContextOptions<SettingsDbContext> options) : base(options) { }

    public DbSet<UserSettings> UserSettings { get; set; }

    public DbSet<CommandHistoryEntry> CommandHistory { get; set; }

    public DbSet<PaneTabEntry> PaneTabs { get; set; }

    public DbSet<BookmarkEntry> Bookmarks { get; set; }

    public DbSet<DriveHistoryEntry> DriveHistory { get; set; }

    public DbSet<ServerPreferenceEntry> ServerPreferences { get; set; }

    public DbSet<TrustedSshHostKeyEntry> TrustedSshHostKeys { get; set; }

    public DbSet<JumpFrecencyEntry> JumpFrecency { get; set; }

    public DbSet<SearchHistoryEntry> SearchHistory { get; set; }

    /// <summary>The file this context is talking to, as the provider sees it.</summary>
    public string DatabasePath => Database.GetDbConnection().DataSource;

    protected override void OnConfiguring(DbContextOptionsBuilder options)
    {
        if (!options.IsConfigured)
        {
            // Ensure the directory exists before SQLite tries to create the file
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(DbPath)!);
            options.UseSqlite($"Data Source={DbPath}");
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<UserSettings>().HasKey(u => u.Id);

        modelBuilder.Entity<CommandHistoryEntry>(history =>
        {
            history.HasKey(h => h.CommandId);
            history.Property(h => h.CommandId).ValueGeneratedNever();
        });

        modelBuilder.Entity<PaneTabEntry>(tab =>
        {
            tab.HasKey(t => t.Id);
            tab.HasIndex(t => new { t.ServerKey, t.PaneSide, t.SortOrder });
        });

        modelBuilder.Entity<BookmarkEntry>(bookmark =>
        {
            bookmark.HasKey(b => b.Id);
            bookmark.HasIndex(b => new { b.ServerKey, b.SortOrder });
        });

        modelBuilder.Entity<DriveHistoryEntry>(drive =>
        {
            drive.HasKey(d => new { d.ServerKey, d.RootPath });
            drive.HasIndex(d => d.ServerKey);
        });

        modelBuilder.Entity<TrustedSshHostKeyEntry>(hostKey =>
        {
            hostKey.HasKey(k => new { k.Host, k.Port, k.KeyType });
            hostKey.HasIndex(k => new { k.Host, k.Port });
        });

        modelBuilder.Entity<JumpFrecencyEntry>(jump =>
        {
            jump.HasKey(j => new { j.ServerKey, j.ScopeMode, j.ScopeRoot, j.TargetPath });
            jump.HasIndex(j => new { j.ServerKey, j.ScopeMode, j.ScopeRoot });
        });

        modelBuilder.Entity<SearchHistoryEntry>(history =>
        {
            history.HasKey(h => h.Id);
            history.HasIndex(h => new { h.ServerKey, h.Kind, h.LastUsedUtcTicks });
        });
    }

    /// <summary>
    /// Brings the database up to <see cref="CurrentSchemaVersion"/>.
    /// A fresh database starts at version 0 and is built by the migration list; a database
    /// is left alone when it is already current; a database written by a newer build throws.
    /// </summary>
    public void MigrateSchema()
    {
        var version = GetUserVersion();
        if (version > CurrentSchemaVersion)
        {
            throw new InvalidOperationException(
                $"The settings database \"{DatabasePath}\" is at schema version {version}, but this " +
                $"build supports version {CurrentSchemaVersion}. It was written by a newer version of " +
                "CrabCommander; refusing to touch it.");
        }

        if (version == CurrentSchemaVersion)
        {
            return;
        }

        using var transaction = Database.BeginTransaction();
        foreach (var migration in Migrations.Where(m => m.Version > version).OrderBy(m => m.Version))
        {
            Logger.Info($"Settings schema {version} -> {migration.Version}: {migration.Description}.");
            Database.ExecuteSqlRaw(migration.Sql);
            SetUserVersion(migration.Version);
            version = migration.Version;
        }

        transaction.Commit();
        Logger.Info($"Settings schema is now version {version}.");
    }

    private int GetUserVersion()
    {
        var connection = Database.GetDbConnection();
        var openedHere = connection.State != ConnectionState.Open;
        if (openedHere)
        {
            Database.OpenConnection();
        }

        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version;";
            var value = command.ExecuteScalar();
            return value == null || value == DBNull.Value ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }
        finally
        {
            if (openedHere)
            {
                Database.CloseConnection();
            }
        }
    }

    /// <summary>
    /// Writes the schema version into the pragma.
    /// <para>
    /// SQLite takes a literal here and nothing else: binding a value fails with
    /// <c>SQLite Error 1: 'near "@version": syntax error'</c>, and
    /// <c>Database.ExecuteSqlRaw("PRAGMA user_version = {0};", version)</c> fails the same way
    /// because Entity Framework binds <c>@p0</c>
    /// (<c>SettingsSchemaTests.UserVersionPragma_RejectsABoundParameter</c> pins both down).
    /// The statement is therefore selected from the compile-time migration list instead of being
    /// built by concatenation, and a version that has no literal is rejected here rather than
    /// reaching the database.
    /// </para>
    /// </summary>
    private void SetUserVersion(int version)
    {
        Database.ExecuteSqlRaw(version switch
        {
            1 => "PRAGMA user_version = 1;",
            2 => "PRAGMA user_version = 2;",
            3 => "PRAGMA user_version = 3;",
            4 => "PRAGMA user_version = 4;",
            5 => "PRAGMA user_version = 5;",
            6 => "PRAGMA user_version = 6;",
            7 => "PRAGMA user_version = 7;",
            8 => "PRAGMA user_version = 8;",
            9 => "PRAGMA user_version = 9;",
            10 => "PRAGMA user_version = 10;",
            11 => "PRAGMA user_version = 11;",
            12 => "PRAGMA user_version = 12;",
            13 => "PRAGMA user_version = 13;",
            14 => "PRAGMA user_version = 14;",
            15 => "PRAGMA user_version = 15;",
            16 => "PRAGMA user_version = 16;",
            17 => "PRAGMA user_version = 17;",
            18 => "PRAGMA user_version = 18;",
            19 => "PRAGMA user_version = 19;",
            20 => "PRAGMA user_version = 20;",
            21 => "PRAGMA user_version = 21;",
            _ => throw new ArgumentOutOfRangeException(
                nameof(version), version, "No pragma literal is defined for this schema version."),
        });
    }

    private sealed record SchemaMigration(int Version, string Description, string Sql);
}
