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
using System.Data;
using System.Globalization;
using System.IO;
using CrabCommander.Common.Settings;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// Persistence and server-isolation tests for <see cref="TabSessionStore"/> and schema v4
/// (<c>PaneTabs</c>) in <see cref="SettingsDbContext"/>.
/// </summary>
public class TabSessionStoreTests : IDisposable
{
    /// <summary>A version 3 database: UserSettings + CommandHistory, no PaneTabs table yet.</summary>
    private const string VersionThreeSchema = """
        CREATE TABLE "UserSettings" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_UserSettings" PRIMARY KEY AUTOINCREMENT,
            "SshHost" TEXT NOT NULL DEFAULT '',
            "SshPort" INTEGER NOT NULL DEFAULT 22,
            "SshUsername" TEXT NOT NULL DEFAULT '',
            "SshAuthType" TEXT NOT NULL DEFAULT 'Password',
            "SshPrivateKeyPath" TEXT NOT NULL DEFAULT '~/.ssh/id_rsa',
            "RemoteDirectory" TEXT NOT NULL DEFAULT '~/.crabcommander/',
            "TargetPlatformOverride" TEXT NOT NULL DEFAULT 'Auto-detect',
            "ThemeName" TEXT NOT NULL DEFAULT ''
        );
        INSERT INTO "UserSettings" ("Id", "SshHost", "SshPort", "SshUsername", "SshAuthType", "SshPrivateKeyPath", "RemoteDirectory", "TargetPlatformOverride", "ThemeName")
        VALUES (1, 'build.example.com', 2222, 'neo', 'Key', '~/.ssh/id_rsa', '~/.crabcommander/', 'Auto-detect', 'solarized');
        CREATE TABLE "CommandHistory" (
            "CommandId" TEXT NOT NULL CONSTRAINT "PK_CommandHistory" PRIMARY KEY,
            "UseCount" INTEGER NOT NULL DEFAULT 0,
            "LastUsedUtc" TEXT NOT NULL DEFAULT '',
            "LastQueryPhrase" TEXT NOT NULL DEFAULT ''
        );
        INSERT INTO "CommandHistory" ("CommandId", "UseCount", "LastUsedUtc", "LastQueryPhrase")
        VALUES ('copy.files', 3, '2026-11-01T12:00:00.0000000+00:00', 'cop');
        PRAGMA user_version = 3;
        """;

    private readonly string _root;
    private readonly string _dbPath;

    public TabSessionStoreTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"CrabCommander.TabsStore.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(_root, "settings.db");
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(_root, true); } catch (IOException) { }
    }

    private SettingsDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={_dbPath}").Options);

    private TabSessionStore CreateStore() => new(CreateContext);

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
    public void ServerScopeKey_NormalizesHostCaseAndDistinguishesUserPortAndMode()
    {
        Assert.Equal("local", ServerScopeKey.Local);
        Assert.Equal("mock", ServerScopeKey.Mock);

        var mixedCase = ServerScopeKey.ForRemote("  Prod.Example.COM ", 22, " alice ");
        var lowerCase = ServerScopeKey.ForRemote("prod.example.com", 22, "alice");
        var customPort = ServerScopeKey.ForRemote("prod.example.com", 2222, "alice");
        var otherUser = ServerScopeKey.ForRemote("prod.example.com", 22, "bob");
        var defaultPort = ServerScopeKey.ForRemote("prod.example.com", 0, null);

        Assert.Equal("ssh://alice@prod.example.com:22", mixedCase);
        Assert.Equal(lowerCase, mixedCase);
        Assert.NotEqual(lowerCase, customPort);
        Assert.Equal("ssh://alice@prod.example.com:2222", customPort);
        Assert.NotEqual(lowerCase, otherUser);
        Assert.Equal("ssh://prod.example.com:22", defaultPort);

        Assert.Throws<ArgumentException>(() => ServerScopeKey.ForRemote("   ", 22, "alice"));
    }

    [Fact]
    public void VersionThreeDatabase_IsMigratedToVersionFourPreservingUserSettingsAndCommandHistory()
    {
        Execute(VersionThreeSchema);

        var store = CreateStore();
        Assert.Null(store.Load(ServerScopeKey.Local));
        Assert.Equal(SettingsDbContext.CurrentSchemaVersion, ReadUserVersion());

        var settings = new SettingsService(CreateContext);
        settings.Load();
        Assert.Equal("build.example.com", settings.Current.SshHost);
        Assert.Equal(2222, settings.Current.SshPort);
        Assert.Equal("solarized", settings.Current.ThemeName);

        using var db = CreateContext();
        var history = db.CommandHistory.Find("copy.files");
        Assert.NotNull(history);
        Assert.Equal(3, history!.UseCount);
    }

    [Fact]
    public void VersionFourDatabase_IsMigratedToVersionFivePreservingExistingTabs()
    {
        Execute(VersionThreeSchema + """

            CREATE TABLE "PaneTabs" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_PaneTabs" PRIMARY KEY AUTOINCREMENT,
                "ServerKey" TEXT NOT NULL,
                "PaneSide" TEXT NOT NULL,
                "SortOrder" INTEGER NOT NULL DEFAULT 0,
                "Path" TEXT NOT NULL DEFAULT '',
                "IsActive" INTEGER NOT NULL DEFAULT 0,
                "IsFocusedPane" INTEGER NOT NULL DEFAULT 0
            );
            INSERT INTO "PaneTabs" ("ServerKey", "PaneSide", "SortOrder", "Path", "IsActive", "IsFocusedPane")
            VALUES ('local', 'left', 0, '/home/neo', 1, 1),
                   ('local', 'right', 0, '/tmp', 1, 0);
            PRAGMA user_version = 4;
            """);

        var loaded = CreateStore().Load(ServerScopeKey.Local);

        Assert.Equal(SettingsDbContext.CurrentSchemaVersion, ReadUserVersion());
        Assert.NotNull(loaded);
        Assert.Equal([new SavedTab("/home/neo", true, "", false)], loaded!.Left);
        Assert.Equal([new SavedTab("/tmp", true, "", false)], loaded.Right);
    }

    [Fact]
    public void SaveAndLoad_PreservesPerTabSortColumnAndDirection()
    {
        var store = CreateStore();
        var local = new SavedPaneTabs(
            Left:
            [
                new SavedTab("/src", IsActive: false, SortColumn: FileColumnIds.Name, SortDescending: false),
                new SavedTab("/logs", IsActive: true, SortColumn: FileColumnIds.Modified, SortDescending: true),
                new SavedTab("/archive", IsActive: false, SortColumn: "custom.owner", SortDescending: true),
            ],
            Right:
            [
                new SavedTab("/downloads", IsActive: true, SortColumn: FileColumnIds.Size, SortDescending: true),
                new SavedTab("/docs", IsActive: false, SortColumn: FileColumnIds.Extension, SortDescending: false),
            ],
            LeftIsFocused: true);

        var remoteKey = ServerScopeKey.ForRemote("files.example.com", 22, "neo");
        var remote = new SavedPaneTabs(
            Left: [new SavedTab("/var/www", IsActive: true, SortColumn: FileColumnIds.Name, SortDescending: true)],
            Right: [new SavedTab("/etc", IsActive: true)],
            LeftIsFocused: false);

        store.Save(ServerScopeKey.Local, local);
        store.Save(remoteKey, remote);

        var reopened = CreateStore();
        AssertSessionEqual(local, reopened.Load(ServerScopeKey.Local));
        AssertSessionEqual(remote, reopened.Load(remoteKey));
    }

    [Fact]
    public void SaveAndLoad_PreservesIsPinnedFlag()
    {
        var store = CreateStore();
        var session = new SavedPaneTabs(
            Left:
            [
                new SavedTab("/pinned-a", IsActive: false, IsPinned: true),
                new SavedTab("/pinned-b", IsActive: true, SortColumn: FileColumnIds.Name, SortDescending: true, ViewMode: PaneViewMode.Thumbnails, ThumbnailSize: 256, IsPinned: true),
                new SavedTab("/normal", IsActive: false, IsPinned: false),
            ],
            Right:
            [
                new SavedTab("/right-pinned", IsActive: true, IsPinned: true),
            ],
            LeftIsFocused: true);

        store.Save(ServerScopeKey.Local, session);

        var loaded = CreateStore().Load(ServerScopeKey.Local);
        AssertSessionEqual(session, loaded);
    }

    [Fact]
    public void SaveAndLoad_RoundTripsLocationsOrderActiveTabAndFocusedPane()
    {
        var store = CreateStore();
        var expected = new SavedPaneTabs(
            Left:
            [
                new SavedTab("/home/neo", IsActive: false),
                new SavedTab("/home/neo/projects", IsActive: true),
                new SavedTab("/var/log", IsActive: false),
            ],
            Right:
            [
                new SavedTab("/etc", IsActive: true),
                new SavedTab("/tmp", IsActive: false),
            ],
            LeftIsFocused: false);

        store.Save(ServerScopeKey.Local, expected);

        var reloaded = CreateStore().Load(ServerScopeKey.Local);
        Assert.NotNull(reloaded);
        Assert.False(reloaded!.LeftIsFocused);
        Assert.Equal(expected.Left, reloaded.Left);
        Assert.Equal(expected.Right, reloaded.Right);
    }

    private static void AssertSessionEqual(SavedPaneTabs expected, SavedPaneTabs? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected.LeftIsFocused, actual!.LeftIsFocused);
        Assert.Equal(expected.Left, actual.Left);
        Assert.Equal(expected.Right, actual.Right);
    }

    [Fact]
    public void TabsAreStoredSeparatelyForLocalMockAndDifferentRemoteServers()
    {
        var store = CreateStore();

        var localTabs = new SavedPaneTabs(
            [new SavedTab("/home/local/docs", true)],
            [new SavedTab("/home/local/bin", true)],
            LeftIsFocused: true);
        var mockTabs = new SavedPaneTabs(
            [new SavedTab("/Users/neo", true)],
            [new SavedTab("/Applications", true)],
            LeftIsFocused: false);
        var aliceServer1 = ServerScopeKey.ForRemote("server1.example.com", 22, "alice");
        var aliceTabs1 = new SavedPaneTabs(
            [new SavedTab("/srv/app1", true)],
            [new SavedTab("/var/log/app1", true)],
            LeftIsFocused: true);
        var aliceServer2 = ServerScopeKey.ForRemote("server2.example.com", 22, "alice");
        var aliceTabs2 = new SavedPaneTabs(
            [new SavedTab("/srv/app2", true)],
            [new SavedTab("/var/log/app2", true)],
            LeftIsFocused: false);
        var bobServer1 = ServerScopeKey.ForRemote("server1.example.com", 22, "bob");
        var bobTabs1 = new SavedPaneTabs(
            [new SavedTab("/home/bob", true)],
            [new SavedTab("/opt/bob", true)],
            LeftIsFocused: true);

        store.Save(ServerScopeKey.Local, localTabs);
        store.Save(ServerScopeKey.Mock, mockTabs);
        store.Save(aliceServer1, aliceTabs1);
        store.Save(aliceServer2, aliceTabs2);
        store.Save(bobServer1, bobTabs1);

        // Overwrite one server and confirm all other servers remain untouched.
        var updatedMock = new SavedPaneTabs(
            [new SavedTab("/Users/neo/Desktop", false), new SavedTab("/Users/neo/Downloads", true)],
            [new SavedTab("/etc", true)],
            LeftIsFocused: true);
        store.Save(ServerScopeKey.Mock, updatedMock);

        var reopened = CreateStore();
        AssertSessionEqual(localTabs, reopened.Load(ServerScopeKey.Local));
        AssertSessionEqual(updatedMock, reopened.Load(ServerScopeKey.Mock));
        AssertSessionEqual(aliceTabs1, reopened.Load(aliceServer1));
        AssertSessionEqual(aliceTabs2, reopened.Load(aliceServer2));
        AssertSessionEqual(bobTabs1, reopened.Load(bobServer1));
    }

    [Fact]
    public void OverwritingAServersTabs_ReplacesRemovedTabsWithoutLeavingOrphans()
    {
        var store = CreateStore();
        store.Save(ServerScopeKey.Local, new SavedPaneTabs(
            [new SavedTab("/a", false), new SavedTab("/b", false), new SavedTab("/c", true)],
            [new SavedTab("/x", true), new SavedTab("/y", false)],
            LeftIsFocused: true));

        store.Save(ServerScopeKey.Local, new SavedPaneTabs(
            [new SavedTab("/only-left", true)],
            [new SavedTab("/only-right", true)],
            LeftIsFocused: false));

        var loaded = CreateStore().Load(ServerScopeKey.Local);
        Assert.NotNull(loaded);
        Assert.Equal([new SavedTab("/only-left", true)], loaded!.Left);
        Assert.Equal([new SavedTab("/only-right", true)], loaded.Right);
        Assert.False(loaded.LeftIsFocused);

        using var db = CreateContext();
        Assert.Equal(ConnectionState.Closed, db.Database.GetDbConnection().State);
        Assert.Equal(2, db.PaneTabs.Count());
    }

    [Fact]
    public void UnreachableDatabase_FallsBackToInMemoryWithoutThrowing()
    {
        var store = new TabSessionStore(() => throw new InvalidOperationException("no database"));
        var snapshot = new SavedPaneTabs(
            [new SavedTab("/tmp", true)],
            [new SavedTab("/var", true)],
            LeftIsFocused: true);

        store.Save(ServerScopeKey.Local, snapshot);

        Assert.False(store.IsPersistent);
        AssertSessionEqual(snapshot, store.Load(ServerScopeKey.Local));
    }
}
