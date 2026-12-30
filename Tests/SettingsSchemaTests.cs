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

using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using CrabCommander.Common.Settings;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// The settings database carries its own schema version in SQLite's user_version pragma:
/// a fresh file is built by the migration list, a file written before versioning is walked
/// forward with its settings intact, and a file from a newer build is refused.
/// </summary>
public class SettingsSchemaTests : IDisposable
{
    /// <summary>The table as the previous release created it, without ThemeName and unversioned.</summary>
    private const string PreVersioningSchema = """
        CREATE TABLE "UserSettings" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_UserSettings" PRIMARY KEY AUTOINCREMENT,
            "SshHost" TEXT NOT NULL,
            "SshPort" INTEGER NOT NULL,
            "SshUsername" TEXT NOT NULL,
            "SshAuthType" TEXT NOT NULL,
            "SshPrivateKeyPath" TEXT NOT NULL,
            "RemoteDirectory" TEXT NOT NULL,
            "TargetPlatformOverride" TEXT NOT NULL
        );
        INSERT INTO "UserSettings" ("Id", "SshHost", "SshPort", "SshUsername", "SshAuthType", "SshPrivateKeyPath", "RemoteDirectory", "TargetPlatformOverride")
        VALUES (1, 'build.example.com', 2222, 'neo', 'Key', '~/.ssh/id_rsa', '~/.crabcommander/', 'Auto-detect');
        """;

    private readonly string _root;
    private readonly string _dbPath;

    public SettingsSchemaTests()
    {
        _root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"CrabCommander.Schema.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_root);
        _dbPath = System.IO.Path.Combine(_root, "settings.db");
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(_root, true); } catch (System.IO.IOException) { }
    }

    private SettingsDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={_dbPath}").Options);

    private SettingsService CreateService()
    {
        var service = new SettingsService(CreateContext);
        service.Load();
        return service;
    }

    private void Execute(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={_dbPath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private int ReadUserVersion()
    {
        using var connection = new SqliteConnection($"Data Source={_dbPath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    [Fact]
    public void FreshDatabase_IsCreatedAtTheCurrentVersion()
    {
        using (var db = CreateContext())
        {
            db.MigrateSchema();
        }

        Assert.Equal(SettingsDbContext.CurrentSchemaVersion, ReadUserVersion());
        Assert.Equal("", CreateService().Current.ThemeName);
    }

    [Fact]
    public void MigratingTwice_DoesNothingTheSecondTime()
    {
        using (var db = CreateContext())
        {
            db.MigrateSchema();
        }

        using (var db = CreateContext())
        {
            db.MigrateSchema();
        }

        Assert.Equal(SettingsDbContext.CurrentSchemaVersion, ReadUserVersion());
    }

    [Fact]
    public void PreVersioningDatabase_IsWalkedForwardWithoutLosingSettings()
    {
        Execute(PreVersioningSchema);

        var service = CreateService();

        Assert.Equal("build.example.com", service.Current.SshHost);
        Assert.Equal(2222, service.Current.SshPort);
        Assert.Equal("neo", service.Current.SshUsername);
        Assert.Equal(string.Empty, service.Current.ThemeName);
        Assert.Equal(SettingsDbContext.CurrentSchemaVersion, ReadUserVersion());
    }

    [Fact]
    public void DatabaseFromANewerBuild_IsRefused()
    {
        Execute(PreVersioningSchema);
        Execute("PRAGMA user_version = 99;");

        var service = new SettingsService(CreateContext);

        var loadFailure = Assert.Throws<InvalidOperationException>(() => service.Load());
        Assert.Contains("99", loadFailure.Message);
        Assert.Throws<InvalidOperationException>(() => service.Save());
    }

    /// <summary>
    /// The version pragma only accepts a literal, which is why
    /// <see cref="SettingsDbContext"/> selects one instead of binding a parameter. Both routes
    /// that would bind a value are pinned down here: a raw ADO parameter, and EF's
    /// <c>ExecuteSqlRaw("PRAGMA user_version = {0};", version)</c>, which binds <c>@p0</c>.
    /// </summary>
    [Fact]
    public void UserVersionPragma_RejectsABoundParameter()
    {
        using var connection = new SqliteConnection($"Data Source={_dbPath}");
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version = @version;";
        command.Parameters.AddWithValue("@version", 2);

        var failure = Assert.Throws<SqliteException>(() => command.ExecuteNonQuery());
        Assert.Contains("syntax error", failure.Message);

        using var context = CreateContext();
        var efFailure = Assert.Throws<SqliteException>(() =>
            context.Database.ExecuteSqlRaw("PRAGMA user_version = {0};", 2));
        Assert.Contains("syntax error", efFailure.Message);
    }

    [Fact]
    public void ThemeName_RoundTripsThroughTheDatabase()
    {
        var service = CreateService();
        service.Current.SshHost = "build.example.com";
        service.Current.ThemeName = "solarized";
        service.Save();

        Assert.Equal("solarized", CreateService().Current.ThemeName);

        service.Current.ThemeName = "dark";
        service.Save();

        var reloaded = CreateService();
        Assert.Equal("dark", reloaded.Current.ThemeName);
        Assert.Equal("build.example.com", reloaded.Current.SshHost);
    }

    [Fact]
    public void TrustedSshHostKeysTable_IsCreatedBySchemaMigration()
    {
        Execute(PreVersioningSchema);
        var store = new CrabCommander.Common.Security.TrustedHostKeyStore(CreateContext);
        store.Remember("ssh.example.com", 22, "ssh-ed25519", [1, 2, 3, 4]);

        Assert.Single(store.GetForHost("ssh.example.com", 22));
        Assert.Equal(SettingsDbContext.CurrentSchemaVersion, ReadUserVersion());
    }

    [Fact]
    public void Version11Database_MigratesToVersion12WithoutLosingSettings()
    {
        Execute("""
            CREATE TABLE "UserSettings" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_UserSettings" PRIMARY KEY AUTOINCREMENT,
                "SshHost" TEXT NOT NULL DEFAULT '',
                "SshPort" INTEGER NOT NULL DEFAULT 22,
                "SshUsername" TEXT NOT NULL DEFAULT '',
                "SshAuthType" TEXT NOT NULL DEFAULT 'Password',
                "SshPrivateKeyPath" TEXT NOT NULL DEFAULT '~/.ssh/id_rsa',
                "RemoteDirectory" TEXT NOT NULL DEFAULT '~/.crabcommander/',
                "TargetPlatformOverride" TEXT NOT NULL DEFAULT 'Auto-detect',
                "ThemeName" TEXT NOT NULL DEFAULT '',
                "AllowUnsandboxedPreview" INTEGER NOT NULL DEFAULT 0,
                "IsolateEveryPreviewedFile" INTEGER NOT NULL DEFAULT 0,
                "PreviewWindowX" REAL NULL,
                "PreviewWindowY" REAL NULL,
                "PreviewWindowWidth" REAL NULL,
                "PreviewWindowHeight" REAL NULL,
                "ThumbnailMemoryCacheEntries" INTEGER NOT NULL DEFAULT 256,
                "ThumbnailDiskBudgetMb" INTEGER NOT NULL DEFAULT 512
            );
            CREATE TABLE "TrustedSshHostKeys" (
                "Host" TEXT NOT NULL,
                "Port" INTEGER NOT NULL,
                "KeyType" TEXT NOT NULL,
                "PublicKeyBase64" TEXT NOT NULL,
                "FingerprintSha256" TEXT NOT NULL,
                "FirstSeenUtc" TEXT NOT NULL,
                "LastVerifiedUtc" TEXT NOT NULL,
                CONSTRAINT "PK_TrustedSshHostKeys" PRIMARY KEY ("Host", "Port", "KeyType")
            );
            INSERT INTO "UserSettings" ("Id", "SshHost", "ThemeName", "PreviewWindowWidth")
            VALUES (1, 'nas.local', 'solarized', 900);
            PRAGMA user_version = 11;
            """);

        var service = CreateService();

        Assert.Equal(SettingsDbContext.CurrentSchemaVersion, ReadUserVersion());
        Assert.Equal("nas.local", service.Current.SshHost);
        Assert.Equal("solarized", service.Current.ThemeName);
        Assert.Equal(900, service.Current.PreviewWindowWidth);
        Assert.Null(service.Current.MainWindowWidth);
        Assert.False(service.Current.MainWindowMaximized);
    }

    [Fact]
    public void SlowLinkMode_RoundTripsThroughSchemaV13()
    {
        Execute(PreVersioningSchema);
        var service = CreateService();
        Assert.False(service.Current.SlowLinkMode);

        service.Current.SlowLinkMode = true;
        service.Save();

        Assert.True(CreateService().Current.SlowLinkMode);
        Assert.Equal(SettingsDbContext.CurrentSchemaVersion, ReadUserVersion());
    }

    [Fact]
    public void ExternalEditorCommand_RoundTripsThroughSchemaV14()
    {
        Execute(PreVersioningSchema);
        var service = CreateService();
        Assert.Equal(string.Empty, service.Current.ExternalEditorCommand);
        Assert.False(service.Current.ExternalEditorUseTerminal);

        service.Current.ExternalEditorCommand = "code --wait";
        service.Current.ExternalEditorUseTerminal = true;
        service.Save();

        var reloaded = CreateService();
        Assert.Equal("code --wait", reloaded.Current.ExternalEditorCommand);
        Assert.True(reloaded.Current.ExternalEditorUseTerminal);
        Assert.Equal(SettingsDbContext.CurrentSchemaVersion, ReadUserVersion());
    }

    [Fact]
    public void ServerPreferences_RoundTripsThroughSchemaV15()
    {
        Execute(PreVersioningSchema);
        var store = new ServerPreferencesStore(CreateContext);

        Assert.False(store.GetAllowUnsandboxedThumbnails("ssh://alice@prod:22"));
        store.SetAllowUnsandboxedThumbnails("ssh://alice@prod:22", true);

        var reloaded = new ServerPreferencesStore(CreateContext);
        Assert.True(reloaded.GetAllowUnsandboxedThumbnails("ssh://alice@prod:22"));
        Assert.False(reloaded.GetAllowUnsandboxedThumbnails("ssh://alice@staging:22"));
        Assert.Equal(SettingsDbContext.CurrentSchemaVersion, ReadUserVersion());
    }

    [Fact]
    public void UpdateCheckerSettings_RoundTripThroughSchemaV16()
    {
        Execute(PreVersioningSchema);
        var service = CreateService();
        Assert.True(service.Current.AutoCheckUpdates);
        Assert.Equal(string.Empty, service.Current.LastUpdateCheckUtc);
        Assert.Equal(string.Empty, service.Current.LastUpdateETag);
        Assert.Equal(string.Empty, service.Current.UpdateFeedUrl);

        service.Current.AutoCheckUpdates = false;
        service.Current.LastUpdateCheckUtc = "2026-12-12T18:00:00Z";
        service.Current.LastUpdateETag = "\"abc123\"";
        service.Current.UpdateFeedUrl = "https://api.github.com/repos/neo/CrabCommander/releases/latest";
        service.Save();

        var reloaded = CreateService();
        Assert.False(reloaded.Current.AutoCheckUpdates);
        Assert.Equal("2026-12-12T18:00:00Z", reloaded.Current.LastUpdateCheckUtc);
        Assert.Equal("\"abc123\"", reloaded.Current.LastUpdateETag);
        Assert.Equal("https://api.github.com/repos/neo/CrabCommander/releases/latest", reloaded.Current.UpdateFeedUrl);
        Assert.Equal(SettingsDbContext.CurrentSchemaVersion, ReadUserVersion());
    }

    [Fact]
    public void ShowMenuBar_DefaultsTrueAndRoundTripsThroughSchemaV17()
    {
        Execute(PreVersioningSchema);
        var service = CreateService();
        Assert.True(service.Current.ShowMenuBar);

        service.Current.ShowMenuBar = false;
        service.Save();

        var reloaded = CreateService();
        Assert.False(reloaded.Current.ShowMenuBar);
        Assert.Equal(SettingsDbContext.CurrentSchemaVersion, ReadUserVersion());
    }

    [Fact]
    public void Version17Database_MigratesToVersion18WithSearchSchemaAndDefaults()
    {
        Execute("""
            CREATE TABLE "UserSettings" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_UserSettings" PRIMARY KEY AUTOINCREMENT,
                "SshHost" TEXT NOT NULL DEFAULT '',
                "SshPort" INTEGER NOT NULL DEFAULT 22,
                "SshUsername" TEXT NOT NULL DEFAULT '',
                "SshAuthType" TEXT NOT NULL DEFAULT 'Password',
                "SshPrivateKeyPath" TEXT NOT NULL DEFAULT '~/.ssh/id_rsa',
                "RemoteDirectory" TEXT NOT NULL DEFAULT '~/.crabcommander/',
                "TargetPlatformOverride" TEXT NOT NULL DEFAULT 'Auto-detect',
                "ThemeName" TEXT NOT NULL DEFAULT '',
                "AllowUnsandboxedPreview" INTEGER NOT NULL DEFAULT 0,
                "IsolateEveryPreviewedFile" INTEGER NOT NULL DEFAULT 0,
                "PreviewWindowX" REAL NULL,
                "PreviewWindowY" REAL NULL,
                "PreviewWindowWidth" REAL NULL,
                "PreviewWindowHeight" REAL NULL,
                "ThumbnailMemoryCacheEntries" INTEGER NOT NULL DEFAULT 256,
                "ThumbnailDiskBudgetMb" INTEGER NOT NULL DEFAULT 512,
                "MainWindowX" REAL NULL,
                "MainWindowY" REAL NULL,
                "MainWindowWidth" REAL NULL,
                "MainWindowHeight" REAL NULL,
                "MainWindowMaximized" INTEGER NOT NULL DEFAULT 0,
                "SlowLinkMode" INTEGER NOT NULL DEFAULT 0,
                "ExternalEditorCommand" TEXT NOT NULL DEFAULT '',
                "ExternalEditorUseTerminal" INTEGER NOT NULL DEFAULT 0,
                "AutoCheckUpdates" INTEGER NOT NULL DEFAULT 1,
                "LastUpdateCheckUtc" TEXT NOT NULL DEFAULT '',
                "LastUpdateETag" TEXT NOT NULL DEFAULT '',
                "UpdateFeedUrl" TEXT NOT NULL DEFAULT '',
                "ShowMenuBar" INTEGER NOT NULL DEFAULT 1
            );
            CREATE TABLE "Bookmarks" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_Bookmarks" PRIMARY KEY AUTOINCREMENT,
                "ServerKey" TEXT NOT NULL,
                "Name" TEXT NOT NULL DEFAULT '',
                "Path" TEXT NOT NULL DEFAULT '',
                "SortOrder" INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX "IX_Bookmarks_ServerKey_SortOrder"
                ON "Bookmarks" ("ServerKey", "SortOrder");
            INSERT INTO "UserSettings" ("Id", "SshHost", "ShowMenuBar")
            VALUES (1, 'v17.example.com', 0);
            INSERT INTO "Bookmarks" ("ServerKey", "Name", "Path", "SortOrder")
            VALUES ('local', 'Projects', '/home/neo/projects', 0);
            PRAGMA user_version = 17;
            """);

        var service = CreateService();
        Assert.Equal(SettingsDbContext.CurrentSchemaVersion, ReadUserVersion());
        Assert.Equal(21, SettingsDbContext.CurrentSchemaVersion);
        Assert.Equal("v17.example.com", service.Current.SshHost);
        Assert.False(service.Current.ShowMenuBar);

        // Verify all v18 UserSettings defaults on both migrated row and C# model
        var freshDefaults = new UserSettings();
        foreach (var settings in new[] { service.Current, freshDefaults })
        {
            Assert.Equal(0, settings.IndexedSearchBackendMode);
            Assert.Equal(string.Empty, settings.CustomPlocatePath);
            Assert.Equal(string.Empty, settings.CustomEverythingInstance);
            Assert.Equal(700d, settings.JumpOverlayWidth);
            Assert.Equal(440d, settings.JumpOverlayHeight);
            Assert.Equal(@".git;node_modules;bin;obj;.vs;.cache;__pycache__;/usr/lib;/System;Windows\WinSxS", settings.JumpHardIgnoreDirs);
            Assert.Equal(string.Empty, settings.SearchDefaultExcludeGlobs);
            Assert.Equal(10, settings.SearchMaxFileSizeMb);
        }

        // Round-trip updated v18 UserSettings
        service.Current.IndexedSearchBackendMode = 2;
        service.Current.CustomPlocatePath = "/usr/bin/plocate";
        service.Current.CustomEverythingInstance = "1.5a";
        service.Current.JumpOverlayWidth = 820d;
        service.Current.JumpOverlayHeight = 520d;
        service.Current.JumpHardIgnoreDirs = ".git;node_modules";
        service.Current.SearchDefaultExcludeGlobs = "*.tmp;*.bak";
        service.Current.SearchMaxFileSizeMb = 25;
        service.Save();

        var reloaded = CreateService();
        Assert.Equal(2, reloaded.Current.IndexedSearchBackendMode);
        Assert.Equal("/usr/bin/plocate", reloaded.Current.CustomPlocatePath);
        Assert.Equal("1.5a", reloaded.Current.CustomEverythingInstance);
        Assert.Equal(820d, reloaded.Current.JumpOverlayWidth);
        Assert.Equal(520d, reloaded.Current.JumpOverlayHeight);
        Assert.Equal(".git;node_modules", reloaded.Current.JumpHardIgnoreDirs);
        Assert.Equal("*.tmp;*.bak", reloaded.Current.SearchDefaultExcludeGlobs);
        Assert.Equal(25, reloaded.Current.SearchMaxFileSizeMb);

        // Verify Bookmarks columns, JumpFrecency table/PK/index, and SearchHistory table/index
        using (var db = CreateContext())
        {
            var bookmarks = db.Bookmarks.OrderBy(b => b.SortOrder).ToList();
            var existingBookmark = Assert.Single(bookmarks);
            Assert.Equal("Projects", existingBookmark.Name);
            Assert.Equal(BookmarkKind.Directory, existingBookmark.BookmarkKind);
            Assert.Null(existingBookmark.SerializedSearchJson);

            db.Bookmarks.Add(new BookmarkEntry
            {
                ServerKey = "local",
                Name = "C# Search",
                Path = "/home/neo/projects",
                SortOrder = 1,
                BookmarkKind = BookmarkKind.SavedSearch,
                SerializedSearchJson = """{"RawQuery":"ext:cs"}""",
            });

            db.JumpFrecency.Add(new JumpFrecencyEntry
            {
                ServerKey = "local",
                ScopeMode = 1,
                ScopeRoot = "/home/neo",
                TargetPath = "/home/neo/projects/CrabCommander",
                VisitCount = 4,
                LastVisitedUtcTicks = 123456789L,
            });

            db.SearchHistory.Add(new SearchHistoryEntry
            {
                ServerKey = "local",
                Kind = 1,
                Query = "content:TODO ext:cs",
                LastUsedUtcTicks = 987654321L,
            });

            db.SaveChanges();
        }

        using (var verifyDb = CreateContext())
        {
            var savedSearchBookmark = verifyDb.Bookmarks.Single(b => b.BookmarkKind == BookmarkKind.SavedSearch);
            Assert.Equal("C# Search", savedSearchBookmark.Name);
            Assert.Equal("""{"RawQuery":"ext:cs"}""", savedSearchBookmark.SerializedSearchJson);

            var frecency = Assert.Single(verifyDb.JumpFrecency.ToList());
            Assert.Equal(4, frecency.VisitCount);
            Assert.Equal(123456789L, frecency.LastVisitedUtcTicks);

            var history = Assert.Single(verifyDb.SearchHistory.ToList());
            Assert.True(history.Id > 0);
            Assert.Equal("content:TODO ext:cs", history.Query);
            Assert.Equal(987654321L, history.LastUsedUtcTicks);
        }

        // Verify JumpFrecency composite PK & indexes in SQLite catalog
        var jumpPkCols = ReadPrimaryKeyColumns("JumpFrecency");
        Assert.Equal(["ServerKey", "ScopeMode", "ScopeRoot", "TargetPath"], jumpPkCols);
        Assert.Contains("IX_JumpFrecency_ServerKey_ScopeMode_ScopeRoot", ReadIndexNames("JumpFrecency"));
        Assert.Contains("IX_SearchHistory_ServerKey_Kind_LastUsedUtcTicks", ReadIndexNames("SearchHistory"));
    }

    [Fact]
    public void Version18Database_UpgradesToVersion19_AddingJumpFrecencyIsDirectory()
    {
        Execute("""
            CREATE TABLE "UserSettings" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_UserSettings" PRIMARY KEY AUTOINCREMENT,
                "SshHost" TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE "JumpFrecency" (
                "ServerKey" TEXT NOT NULL DEFAULT '',
                "ScopeMode" INTEGER NOT NULL DEFAULT 0,
                "ScopeRoot" TEXT NOT NULL DEFAULT '',
                "TargetPath" TEXT NOT NULL DEFAULT '',
                "VisitCount" INTEGER NOT NULL DEFAULT 0,
                "LastVisitedUtcTicks" INTEGER NOT NULL DEFAULT 0,
                CONSTRAINT "PK_JumpFrecency" PRIMARY KEY ("ServerKey", "ScopeMode", "ScopeRoot", "TargetPath")
            );
            INSERT INTO "JumpFrecency" ("ServerKey", "ScopeMode", "ScopeRoot", "TargetPath", "VisitCount", "LastVisitedUtcTicks")
            VALUES ('local', 0, '', '/home/neo/docs', 3, 42);
            PRAGMA user_version = 18;
            """);

        using (var db = CreateContext())
        {
            db.MigrateSchema();
            var entry = Assert.Single(db.JumpFrecency.ToList());
            Assert.Equal("/home/neo/docs", entry.TargetPath);
            Assert.False(entry.IsDirectory);
            entry.IsDirectory = true;
            db.SaveChanges();
        }

        Assert.Equal(SettingsDbContext.CurrentSchemaVersion, ReadUserVersion());
        using (var verify = CreateContext())
        {
            Assert.True(Assert.Single(verify.JumpFrecency.ToList()).IsDirectory);
        }
    }

    [Fact]
    public void Version19Database_UpgradesToVersion20_AddingPaneTabsIsPinned()
    {
        Execute("""
            CREATE TABLE "UserSettings" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_UserSettings" PRIMARY KEY AUTOINCREMENT,
                "SshHost" TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE "PaneTabs" (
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
            INSERT INTO "PaneTabs" ("ServerKey", "PaneSide", "SortOrder", "Path", "IsActive", "IsFocusedPane")
            VALUES ('local', 'left', 0, '/home/neo', 1, 1);
            PRAGMA user_version = 19;
            """);

        using (var db = CreateContext())
        {
            db.MigrateSchema();
            var tab = Assert.Single(db.PaneTabs.ToList());
            Assert.Equal("/home/neo", tab.Path);
            Assert.False(tab.IsPinned);
            tab.IsPinned = true;
            db.SaveChanges();
        }

        Assert.Equal(SettingsDbContext.CurrentSchemaVersion, ReadUserVersion());
        using (var verify = CreateContext())
        {
            Assert.True(Assert.Single(verify.PaneTabs.ToList()).IsPinned);
        }
    }

    [Fact]
    public void Version20Database_UpgradesToVersion21_AddingUserSettingsAutoRefreshLocalFolders()
    {
        Execute("""
            CREATE TABLE "UserSettings" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_UserSettings" PRIMARY KEY AUTOINCREMENT,
                "SshHost" TEXT NOT NULL DEFAULT '',
                "SshPort" INTEGER NOT NULL DEFAULT 22,
                "SshUsername" TEXT NOT NULL DEFAULT '',
                "SshAuthType" TEXT NOT NULL DEFAULT 'Password',
                "SshPrivateKeyPath" TEXT NOT NULL DEFAULT '~/.ssh/id_rsa',
                "RemoteDirectory" TEXT NOT NULL DEFAULT '~/.crabcommander/',
                "TargetPlatformOverride" TEXT NOT NULL DEFAULT 'Auto-detect',
                "ThemeName" TEXT NOT NULL DEFAULT '',
                "AllowUnsandboxedPreview" INTEGER NOT NULL DEFAULT 0,
                "IsolateEveryPreviewedFile" INTEGER NOT NULL DEFAULT 0,
                "PreviewWindowX" REAL NULL,
                "PreviewWindowY" REAL NULL,
                "PreviewWindowWidth" REAL NULL,
                "PreviewWindowHeight" REAL NULL,
                "ThumbnailMemoryCacheEntries" INTEGER NOT NULL DEFAULT 256,
                "ThumbnailDiskBudgetMb" INTEGER NOT NULL DEFAULT 512,
                "MainWindowX" REAL NULL,
                "MainWindowY" REAL NULL,
                "MainWindowWidth" REAL NULL,
                "MainWindowHeight" REAL NULL,
                "MainWindowMaximized" INTEGER NOT NULL DEFAULT 0,
                "SlowLinkMode" INTEGER NOT NULL DEFAULT 0,
                "ExternalEditorCommand" TEXT NOT NULL DEFAULT '',
                "ExternalEditorUseTerminal" INTEGER NOT NULL DEFAULT 0,
                "AutoCheckUpdates" INTEGER NOT NULL DEFAULT 1,
                "LastUpdateCheckUtc" TEXT NOT NULL DEFAULT '',
                "LastUpdateETag" TEXT NOT NULL DEFAULT '',
                "UpdateFeedUrl" TEXT NOT NULL DEFAULT '',
                "ShowMenuBar" INTEGER NOT NULL DEFAULT 1,
                "IndexedSearchBackendMode" INTEGER NOT NULL DEFAULT 0,
                "CustomPlocatePath" TEXT NOT NULL DEFAULT '',
                "CustomEverythingInstance" TEXT NOT NULL DEFAULT '',
                "JumpOverlayWidth" REAL NOT NULL DEFAULT 700,
                "JumpOverlayHeight" REAL NOT NULL DEFAULT 440,
                "JumpHardIgnoreDirs" TEXT NOT NULL DEFAULT '.git;node_modules;bin;obj;.vs;.cache;__pycache__;/usr/lib;/System;Windows\WinSxS',
                "SearchDefaultExcludeGlobs" TEXT NOT NULL DEFAULT '',
                "SearchMaxFileSizeMb" INTEGER NOT NULL DEFAULT 10
            );
            INSERT INTO "UserSettings" ("Id", "SshHost", "ShowMenuBar")
            VALUES (1, 'v20.example.com', 0);
            PRAGMA user_version = 20;
            """);

        var service = CreateService();
        Assert.Equal(21, SettingsDbContext.CurrentSchemaVersion);
        Assert.Equal(21, ReadUserVersion());
        Assert.Equal("v20.example.com", service.Current.SshHost);
        Assert.False(service.Current.ShowMenuBar);
        Assert.True(service.Current.AutoRefreshLocalFolders);
        Assert.True(new UserSettings().AutoRefreshLocalFolders);

        service.Current.AutoRefreshLocalFolders = false;
        service.Save();

        var reloaded = CreateService();
        Assert.False(reloaded.Current.AutoRefreshLocalFolders);
        Assert.Equal(21, ReadUserVersion());
    }

    private List<string> ReadPrimaryKeyColumns(string tableName)
    {
        using var connection = new SqliteConnection($"Data Source={_dbPath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info(\"{tableName}\");";
        using var reader = command.ExecuteReader();
        var cols = new List<(int PkOrder, string Name)>();
        while (reader.Read())
        {
            var pk = reader.GetInt32(5);
            if (pk > 0)
            {
                cols.Add((pk, reader.GetString(1)));
            }
        }

        return cols.OrderBy(c => c.PkOrder).Select(c => c.Name).ToList();
    }

    private List<string> ReadIndexNames(string tableName)
    {
        using var connection = new SqliteConnection($"Data Source={_dbPath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA index_list(\"{tableName}\");";
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read())
        {
            names.Add(reader.GetString(1));
        }

        return names;
    }
}
