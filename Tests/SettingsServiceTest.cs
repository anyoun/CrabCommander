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

using CrabCommander.Common.Settings;
using CrabCommander.UI.ViewModels;
using HanumanInstitute.MvvmDialogs;
using Microsoft.EntityFrameworkCore;
using System;
using System.IO;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;

namespace CrabCommander.Tests;

/// <summary>
/// Tests for user settings persistence via SettingsService and ServerSelectorViewModel.
/// Each test uses an isolated SQLite file in the temp directory so tests never touch
/// the real ApplicationData settings.db.
/// </summary>
public class SettingsServiceTest : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _dbPath;
    private readonly Func<SettingsDbContext> _dbFactory;

    public SettingsServiceTest(ITestOutputHelper output)
    {
        _output = output;

        // Use a unique temp file per test run so tests are completely isolated
        _dbPath = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            $"CrabCommander.Test.{Guid.NewGuid()}.db");
        _output.WriteLine($"Test DB: {_dbPath}");

        _dbFactory = () =>
        {
            var opts = new DbContextOptionsBuilder<SettingsDbContext>()
                .UseSqlite($"Data Source={_dbPath}")
                .Options;
            return new SettingsDbContext(opts);
        };
    }

    public void Dispose()
    {
        // Clean up the temp DB after each test
        try { System.IO.File.Delete(_dbPath); } catch { }
        try { System.IO.File.Delete(_dbPath + "-shm"); } catch { }
        try { System.IO.File.Delete(_dbPath + "-wal"); } catch { }
    }

    // -----------------------------------------------------------------------
    // SettingsService unit tests
    // -----------------------------------------------------------------------

    [Fact]
    public void Load_FreshDatabase_ReturnsDefaults()
    {
        var svc = new SettingsService(_dbFactory);
        svc.Load();

        Assert.Equal(string.Empty, svc.Current.SshHost);
        Assert.Equal(22, svc.Current.SshPort);
        Assert.Equal("Password", svc.Current.SshAuthType);
        Assert.Equal("~/.ssh/id_rsa", svc.Current.SshPrivateKeyPath);
        Assert.Equal("~/.crabcommander/", svc.Current.RemoteDirectory);
        Assert.Equal("Auto-detect", svc.Current.TargetPlatformOverride);

        _output.WriteLine("Fresh DB returned expected defaults.");
    }

    [Fact]
    public void Save_ThenLoad_RoundTripsAllFields()
    {
        var svc1 = new SettingsService(_dbFactory);
        svc1.Load();

        svc1.Current.SshHost = "myserver.example.com";
        svc1.Current.SshPort = 2222;
        svc1.Current.SshUsername = "admin";
        svc1.Current.SshAuthType = "PrivateKey";
        svc1.Current.SshPrivateKeyPath = "~/.ssh/my_key";
        svc1.Current.RemoteDirectory = "~/servers/";
        svc1.Current.TargetPlatformOverride = "linux-arm64";
        svc1.Save();

        // Second service instance simulates a fresh app launch
        var svc2 = new SettingsService(_dbFactory);
        svc2.Load();

        Assert.Equal("myserver.example.com", svc2.Current.SshHost);
        Assert.Equal(2222, svc2.Current.SshPort);
        Assert.Equal("admin", svc2.Current.SshUsername);
        Assert.Equal("PrivateKey", svc2.Current.SshAuthType);
        Assert.Equal("~/.ssh/my_key", svc2.Current.SshPrivateKeyPath);
        Assert.Equal("~/servers/", svc2.Current.RemoteDirectory);
        Assert.Equal("linux-arm64", svc2.Current.TargetPlatformOverride);

        _output.WriteLine("All fields round-tripped correctly.");
    }

    [Fact]
    public void Save_CalledMultipleTimes_UpsertsSingleRow()
    {
        var svc = new SettingsService(_dbFactory);
        svc.Load();

        svc.Current.SshHost = "server-v1";
        svc.Save();

        svc.Current.SshHost = "server-v2";
        svc.Save();

        // Reload and confirm there is still only one row with the latest value
        var svc2 = new SettingsService(_dbFactory);
        svc2.Load();

        Assert.Equal("server-v2", svc2.Current.SshHost);

        using var db = _dbFactory();
        Assert.Equal(1, db.UserSettings.CountAsync().GetAwaiter().GetResult());

        _output.WriteLine("Multiple saves produce exactly one row.");
    }

    [Fact]
    public void Settings_NeverContainPassword()
    {
        // Verify there is no SshPassword property on UserSettings at all
        var props = typeof(UserSettings).GetProperties();
        Assert.DoesNotContain(props, p =>
            p.Name.Contains("Password", StringComparison.OrdinalIgnoreCase));

        _output.WriteLine("Confirmed: UserSettings has no password property.");
    }

    // -----------------------------------------------------------------------
    // ViewModel-driven persistence tests
    // -----------------------------------------------------------------------

    [Fact]
    public void ViewModel_PopulatesFromSettings_OnConstruction()
    {
        // Pre-populate settings before the ViewModel is created
        var svc = new SettingsService(_dbFactory);
        svc.Load();
        svc.Current.SshHost = "pre-loaded.server";
        svc.Current.SshPort = 9922;
        svc.Current.SshUsername = "preuser";
        svc.Current.SshAuthType = "PrivateKey";
        svc.Current.SshPrivateKeyPath = "~/.ssh/pre_key";
        svc.Current.RemoteDirectory = "~/pre/";
        svc.Current.TargetPlatformOverride = "linux-arm64";
        svc.Save();

        // Create a ViewModel backed by those settings
        var svc2 = new SettingsService(_dbFactory);
        svc2.Load();
        var dialogService = new HanumanInstitute.MvvmDialogs.Avalonia.DialogService();
        var vm = new ServerSelectorViewModel(dialogService, svc2);

        Assert.Equal("pre-loaded.server", vm.SshHost);
        Assert.Equal(9922, vm.SshPort);
        Assert.Equal("preuser", vm.SshUsername);
        Assert.Equal("PrivateKey", vm.SshAuthType);
        Assert.Equal("~/.ssh/pre_key", vm.SshPrivateKeyPath);
        Assert.Equal("~/pre/", vm.RemoteDirectory);
        Assert.Equal("linux-arm64", vm.TargetPlatformOverride);

        _output.WriteLine("ViewModel correctly populated from persisted settings.");
    }

    [Fact]
    public void ViewModel_SaveToSettings_PersistsFieldsExcludingPassword()
    {
        var svc = new SettingsService(_dbFactory);
        svc.Load();

        var dialogService = new HanumanInstitute.MvvmDialogs.Avalonia.DialogService();
        var vm = new ServerSelectorViewModel(dialogService, svc);

        // Simulate user filling in the form
        vm.SshHost = "typed.server.io";
        vm.SshPort = 2200;
        vm.SshUsername = "typed_user";
        vm.SshAuthType = "Password";
        vm.SshPassword = "super_secret";     // should NOT be persisted
        vm.SshPrivateKeyPath = "~/.ssh/typed_key";
        vm.RemoteDirectory = "~/typed/";
        vm.TargetPlatformOverride = "linux-x64";

        // Manually invoke the internal save path (mirrors what LaunchCommand does on success)
        var saveMethod = typeof(ServerSelectorViewModel)
            .GetMethod("SaveToSettings", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        saveMethod.Invoke(vm, new object[] { svc.Current });
        svc.Save();

        // Re-load in a new service instance (fresh app launch simulation)
        var svc2 = new SettingsService(_dbFactory);
        svc2.Load();

        Assert.Equal("typed.server.io", svc2.Current.SshHost);
        Assert.Equal(2200, svc2.Current.SshPort);
        Assert.Equal("typed_user", svc2.Current.SshUsername);
        Assert.Equal("Password", svc2.Current.SshAuthType);
        Assert.Equal("~/.ssh/typed_key", svc2.Current.SshPrivateKeyPath);
        Assert.Equal("~/typed/", svc2.Current.RemoteDirectory);
        Assert.Equal("linux-x64", svc2.Current.TargetPlatformOverride);

        // Confirm password is not on UserSettings entity
        var passwordProp = typeof(UserSettings).GetProperty("SshPassword");
        Assert.Null(passwordProp);

        _output.WriteLine("ViewModel fields persisted correctly; password not stored.");
    }

    [Theory]
    [InlineData("win-x64", "Auto-detect")]
    [InlineData("unknown-rid", "Auto-detect")]
    [InlineData("", "Auto-detect")]
    [InlineData(null, "Auto-detect")]
    [InlineData("osx-arm64", "Auto-detect")]
    [InlineData("osx-x64", "Auto-detect")]
    [InlineData("linux-x64", "linux-x64")]
    [InlineData("linux-arm64", "linux-arm64")]
    public void ViewModel_NormalizesLegacyAndUnsupportedTargetPlatformOverrides(string? persistedValue, string expectedNormalized)
    {
        var svc = new SettingsService(_dbFactory);
        svc.Load();
        svc.Current.TargetPlatformOverride = persistedValue ?? string.Empty;
        svc.Save();

        var svc2 = new SettingsService(_dbFactory);
        svc2.Load();
        var dialogService = new HanumanInstitute.MvvmDialogs.Avalonia.DialogService();
        var vm = new ServerSelectorViewModel(dialogService, svc2);

        Assert.DoesNotContain("osx-x64", vm.TargetPlatforms);
        Assert.DoesNotContain("osx-arm64", vm.TargetPlatforms);
        Assert.DoesNotContain("win-x64", vm.TargetPlatforms);
        Assert.Equal(expectedNormalized, vm.TargetPlatformOverride);
        Assert.Equal(OperatingSystem.IsMacOS(), vm.UseInProcessLocalProvider);

        // Saving after normalization should never pass null to SQLite's TEXT NOT NULL column.
        vm.TargetPlatformOverride = null!;
        var saveMethod = typeof(ServerSelectorViewModel)
            .GetMethod("SaveToSettings", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        saveMethod.Invoke(vm, new object[] { svc2.Current });
        svc2.Save();

        Assert.Equal("Auto-detect", svc2.Current.TargetPlatformOverride);
    }
}
