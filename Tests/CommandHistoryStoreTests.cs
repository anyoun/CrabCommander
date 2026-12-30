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
using CrabCommander.Common.Settings;
using CrabCommander.UI.Commands;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace CrabCommander.Tests;

/// <summary>
/// The palette history lives in the settings database behind a schema version 3 table, so the two
/// things that can go wrong are pinned down here: the version 2 → 3 step has to keep the settings
/// that are already there, and a database that cannot be reached must not take the palette down.
/// </summary>
public class CommandHistoryStoreTests : IDisposable
{
    /// <summary>A version 2 database: UserSettings with ThemeName, one row, no CommandHistory table.</summary>
    private const string VersionTwoSchema = """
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
        PRAGMA user_version = 2;
        """;

    private readonly string _root;

    private readonly string _dbPath;

    public CommandHistoryStoreTests()
    {
        _root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"CrabCommander.History.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_root);
        _dbPath = System.IO.Path.Combine(_root, "settings.db");
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(_root, true); } catch (System.IO.IOException) { }
    }

    private SettingsDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={_dbPath}").Options);

    private CommandHistoryStore CreateStore() => new(CreateContext);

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
    public void AFreshDatabase_HasVersionThreeAndAnEmptyHistory()
    {
        var store = CreateStore();

        store.Load();

        Assert.Equal(SettingsDbContext.CurrentSchemaVersion, ReadUserVersion());
        Assert.Empty(store.Usage);
        Assert.True(store.IsPersistent);
    }

    [Fact]
    public void Recording_IncrementsTheCountStoresThePhraseAndTheTime()
    {
        var store = CreateStore();
        var before = DateTimeOffset.UtcNow.AddSeconds(-1);

        store.Record("copy.files", "cop");
        store.Record("copy.files", "copy f");
        store.Record("move.files", "mov");

        Assert.Equal(2, store.UseCount("copy.files"));
        Assert.Equal("copy f", store.LastQueryPhrase("copy.files"));
        Assert.Equal(1, store.UseCount("move.files"));
        Assert.True(store.LastUsed("copy.files") >= before);
        Assert.Null(store.LastUsed("settings.open"));
        Assert.Equal(0, store.UseCount("settings.open"));
    }

    [Fact]
    public void TheHistorySurvivesANewStore()
    {
        CreateStore().Record("copy.files", "co");

        var reopened = CreateStore();
        reopened.Load();

        Assert.Equal(1, reopened.UseCount("copy.files"));
        Assert.Equal("co", reopened.LastQueryPhrase("copy.files"));
        Assert.NotNull(reopened.LastUsed("copy.files"));
    }

    [Fact]
    public void AVeryOldDatabase_IsWalkedForwardToVersionThreeWithoutLosingItsSettings()
    {
        Execute(VersionTwoSchema);

        var store = CreateStore();
        store.Record("palette.show", "p");

        Assert.Equal(SettingsDbContext.CurrentSchemaVersion, ReadUserVersion());

        var settings = new SettingsService(CreateContext);
        settings.Load();
        Assert.Equal("build.example.com", settings.Current.SshHost);
        Assert.Equal(2222, settings.Current.SshPort);
        Assert.Equal("solarized", settings.Current.ThemeName);

        var reopened = CreateStore();
        reopened.Load();
        Assert.Equal(1, reopened.UseCount("palette.show"));
        Assert.Equal("p", reopened.LastQueryPhrase("palette.show"));
    }

    [Fact]
    public void AHistoryThatCannotBeReached_FallsBackToMemoryInsteadOfThrowing()
    {
        var store = new CommandHistoryStore(() => throw new InvalidOperationException("no database"));

        store.Record("copy.files", "c");

        Assert.Equal(1, store.UseCount("copy.files"));
        Assert.Equal("c", store.LastQueryPhrase("copy.files"));
        Assert.False(store.IsPersistent);
    }

    [Fact]
    public void RecordingWithoutACommandId_IsRejected()
    {
        var store = new CommandHistoryStore(dbFactory: null);

        Assert.Throws<ArgumentException>(() => store.Record(" ", "c"));
    }

    [Fact]
    public void SurroundingConnectionState_IsLeftOpenAsItWasFound()
    {
        // The store opens and closes its own contexts; a leaked open connection would show up as a
        // locked file that the next context cannot open.
        CreateStore().Record("copy.files", "c");

        using var context = CreateContext();
        context.MigrateSchema();

        Assert.Equal(ConnectionState.Closed, context.Database.GetDbConnection().State);
    }
}
