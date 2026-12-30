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
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reactive.Disposables;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CrabCommander.Common;
using CrabCommander.Common.Preview;
using CrabCommander.Common.Server;
using CrabCommander.Common.Settings;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Google.Protobuf.WellKnownTypes;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CrabCommander.Tests;

[Collection(HeadlessAvaloniaCollection.Name)]
public class ServerSandboxOptOutTests : IDisposable
{
    private readonly HeadlessAvaloniaFixture _avalonia;
    private readonly string _tempRoot;

    public ServerSandboxOptOutTests(HeadlessAvaloniaFixture avalonia)
    {
        _avalonia = avalonia;
        _tempRoot = Path.Combine(Path.GetTempPath(), $"CrabCommander.SandboxOptOut.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(_tempRoot, true); } catch { }
    }

    private SettingsService CreateSettingsService(string? fileName = null)
    {
        var dbPath = Path.Combine(_tempRoot, fileName ?? "settings.db");
        var service = new SettingsService(() =>
            new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options));
        service.Load();
        return service;
    }

    private sealed class CapturingDialogService(Func<IModalDialogViewModel, bool?> onShow) : IDialogService
    {
        private readonly IDialogService _inner = new DialogService();

        public List<object> ShownDialogs { get; } = [];
        public IDialogManager DialogManager => _inner.DialogManager;

        public void Show(INotifyPropertyChanged? ownerViewModel, INotifyPropertyChanged viewModel) => ShownDialogs.Add(viewModel);
        public void Show<T>(INotifyPropertyChanged? ownerViewModel, INotifyPropertyChanged viewModel) => ShownDialogs.Add(viewModel);

        public Task<bool?> ShowDialogAsync(INotifyPropertyChanged? ownerViewModel, IModalDialogViewModel viewModel)
        {
            ShownDialogs.Add(viewModel);
            return Task.FromResult(onShow(viewModel));
        }

        public Task<bool?> ShowDialogAsync<T>(INotifyPropertyChanged? ownerViewModel, IModalDialogViewModel viewModel)
        {
            ShownDialogs.Add(viewModel);
            return Task.FromResult(onShow(viewModel));
        }

        public bool Activate(INotifyPropertyChanged viewModel) => false;
        public bool Close(INotifyPropertyChanged viewModel) => false;
        public object CreateViewModel(System.Type type) => _inner.CreateViewModel(type);
        public TViewModel CreateViewModel<TViewModel>() => _inner.CreateViewModel<TViewModel>();
    }

    private sealed class FakeRemoteServerHandle : IDisposable, IRemoteThumbnailSandboxConfigurable
    {
        public bool AllowUnsandboxedThumbnails { get; set; }
        public void Dispose() { }
    }

    private sealed class UnavailableThumbnailFileProvider(
        IEnumerable<FileOrDirectory> entries,
        string unavailableDetail)
        : FakeFileProvider(entries), IFileProvider
    {
        public Task<ServerThumbnailResult> GenerateThumbnail(
            string fullPath,
            int bucketSize,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ServerThumbnailResult(
                ServerThumbnailStatus.Unavailable,
                0,
                0,
                Array.Empty<byte>(),
                0,
                0,
                unavailableDetail));
    }

    [Theory]
    [InlineData("bwrap: setting up uid map: Permission denied")]
    [InlineData("bwrap: loopback: Failed RTM_NEWADDR: Operation not permitted")]
    [InlineData("bwrap: Creating new namespace failed: Operation not permitted")]
    public void LinuxBwrapLauncher_FormatProbeFailureDetail_IncludesAppArmorHintOnPermissionFailure(string stderr)
    {
        var detail = LinuxBwrapLauncher.FormatProbeFailureDetail(1, stderr);

        Assert.Contains("abi <abi/4.0>,", detail, StringComparison.Ordinal);
        Assert.Contains("include <tunables/global>", detail, StringComparison.Ordinal);
        Assert.Contains("/etc/apparmor.d/bwrap", detail, StringComparison.Ordinal);
        Assert.Contains("userns,", detail, StringComparison.Ordinal);
        Assert.Contains("include if exists <local/bwrap>", detail, StringComparison.Ordinal);
        Assert.Contains("sudo systemctl reload apparmor", detail, StringComparison.Ordinal);
        Assert.Contains("Server Selector", detail, StringComparison.Ordinal);
        Assert.Contains(stderr, detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("bwrap: execvp /bin/true: No such file or directory")]
    [InlineData("bwrap: execvp /bin/true: Permission denied")]
    [InlineData("bwrap: Can't bind /foo: Permission denied")]
    public void LinuxBwrapLauncher_FormatProbeFailureDetail_OmitsAppArmorHintForNullEmptyOrUnrelatedErrors(string? stderr)
    {
        var detail = LinuxBwrapLauncher.FormatProbeFailureDetail(1, stderr);

        Assert.DoesNotContain("/etc/apparmor.d/bwrap", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("abi <abi/4.0>,", detail, StringComparison.Ordinal);
        Assert.Contains("exit 1", detail, StringComparison.Ordinal);
    }

    [Fact]
    public void LinuxBwrapLauncher_MissingBwrapDetail_MentionsBubblewrapAndPerServerOptOut()
    {
        Assert.Contains("bubblewrap", LinuxBwrapLauncher.MissingBwrapDetail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("per remote server", LinuxBwrapLauncher.MissingBwrapDetail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ServerPreferencesStore_IsolatesServers_NormalizesKeys_FailsClosed_AndRevokesCleanly()
    {
        var settings = CreateSettingsService();
        var store = new ServerPreferencesStore(settings.DbContextFactory);

        Assert.False(store.GetAllowUnsandboxedThumbnails(ServerScopeKey.Local));
        Assert.False(store.GetAllowUnsandboxedThumbnails(ServerScopeKey.Mock));
        Assert.False(store.GetAllowUnsandboxedThumbnails(null));
        Assert.False(store.GetAllowUnsandboxedThumbnails("ssh://"));
        Assert.False(store.GetAllowUnsandboxedThumbnails("ssh://neo@alpha:22"));

        Assert.Throws<ArgumentException>(() => store.SetAllowUnsandboxedThumbnails(ServerScopeKey.Local, true));
        Assert.Throws<ArgumentException>(() => store.SetAllowUnsandboxedThumbnails(ServerScopeKey.Mock, true));

        // Scheme and host casing normalize to lowercase while preserving username case.
        store.SetAllowUnsandboxedThumbnails("  SSH://Alice@Alpha.Example:22  ", true);
        store.SetAllowUnsandboxedThumbnails("ssh://neo@beta:2222", true);

        Assert.True(store.GetAllowUnsandboxedThumbnails("ssh://Alice@alpha.example:22"));
        Assert.True(store.GetAllowUnsandboxedThumbnails("SSH://Alice@ALPHA.EXAMPLE:22"));
        Assert.False(store.GetAllowUnsandboxedThumbnails("ssh://alice@alpha.example:22"));
        Assert.True(store.GetAllowUnsandboxedThumbnails("ssh://neo@beta:2222"));
        Assert.False(store.GetAllowUnsandboxedThumbnails("ssh://neo@gamma:22"));
        Assert.Equal(
            ["ssh://Alice@alpha.example:22", "ssh://neo@beta:2222"],
            store.GetAllUnsandboxedServers().Select(s => s.ServerKey).ToArray());

        Assert.True(store.RevokeUnsandboxedThumbnails("SSH://Alice@ALPHA.EXAMPLE:22"));
        Assert.False(store.RevokeUnsandboxedThumbnails("ssh://Alice@alpha.example:22"));
        Assert.False(store.GetAllowUnsandboxedThumbnails("ssh://Alice@alpha.example:22"));
        Assert.True(store.GetAllowUnsandboxedThumbnails("ssh://neo@beta:2222"));
    }

    [Fact]
    public void ServerPreferencesStore_RethrowsForwardSchema_AndFailsClosedOnCorruptDb()
    {
        var forwardDb = Path.Combine(_tempRoot, "forward.db");
        SettingsDbContext ForwardFactory() =>
            new(new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={forwardDb}").Options);
        using (var conn = new SqliteConnection($"Data Source={forwardDb}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA user_version = 99;";
            cmd.ExecuteNonQuery();
        }

        var forwardStore = new ServerPreferencesStore(ForwardFactory);
        Assert.Throws<InvalidOperationException>(() => forwardStore.GetAllowUnsandboxedThumbnails("ssh://alice@prod:22"));
        Assert.Throws<InvalidOperationException>(() => forwardStore.GetAllUnsandboxedServers());

        var corruptDb = Path.Combine(_tempRoot, "corrupt.db");
        File.WriteAllText(corruptDb, "not a sqlite database");
        var corruptStore = new ServerPreferencesStore(() =>
            new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={corruptDb}").Options));
        Assert.False(corruptStore.GetAllowUnsandboxedThumbnails("ssh://alice@prod:22"));
        Assert.Empty(corruptStore.GetAllUnsandboxedServers());
    }

    [Fact]
    public void ServerSelectorViewModel_DecouplesClientFallbackFromPerServerOptOut_AndMinimizesDbReads()
    {
        var dbPath = Path.Combine(_tempRoot, "selector-reads.db");
        var dbCreateCount = 0;
        SettingsDbContext CountingFactory()
        {
            Interlocked.Increment(ref dbCreateCount);
            return new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options);
        }

        var settings = new SettingsService(CountingFactory);
        settings.Load();
        settings.Current.AllowUnsandboxedPreview = true;
        settings.Current.SshHost = "box-a";
        settings.Current.SshPort = 22;
        settings.Current.SshUsername = "neo";
        settings.Save();

        var store = new ServerPreferencesStore(settings.DbContextFactory);
        store.SetAllowUnsandboxedThumbnails("ssh://neo@box-b:2222", true);

        Volatile.Write(ref dbCreateCount, 0);
        var vm = new ServerSelectorViewModel(new DialogService(), settings);
        // PopulateFromSettings runs one batched lookup rather than 4 sequential opens.
        Assert.Equal(1, Volatile.Read(ref dbCreateCount));

        // Client AllowUnsandboxedPreview=true must NOT enable remote unsandboxed thumbnails.
        Assert.False(vm.AllowUnsandboxedRemoteThumbnails);

        // Assigning the same SshHost or changing host casing triggers 0 additional DB reads.
        vm.SshHost = "box-a";
        vm.SshHost = "BOX-A";
        Assert.Equal(1, Volatile.Read(ref dbCreateCount));

        // Switching to box-b loads box-b's stored opt-out.
        vm.SshHost = "box-b";
        vm.SshPort = 2222;
        Assert.True(vm.AllowUnsandboxedRemoteThumbnails);

        // Switching back to box-a clears the checkbox back to box-a's false setting.
        vm.SshHost = "box-a";
        vm.SshPort = 22;
        Assert.False(vm.AllowUnsandboxedRemoteThumbnails);
    }

    [Fact]
    public async Task Settings_PersistsAndPropagatesRemoteOptOut_ToRemoteHandleAndReconnectSync()
    {
        Assert.True(typeof(IRemoteThumbnailSandboxConfigurable).IsAssignableFrom(typeof(RemoteServerHandle)));
        Assert.Contains("--allow-unsandboxed-thumbnails", RemoteLaunchCommand.Build("/tmp/Server.Grpc", 0, false, "/tmp/pid", allowUnsandboxedThumbnails: true));
        Assert.DoesNotContain("--allow-unsandboxed-thumbnails", RemoteLaunchCommand.Build("/tmp/Server.Grpc", 0, false, "/tmp/pid", allowUnsandboxedThumbnails: false));

        var settings = CreateSettingsService();
        settings.Current.AllowUnsandboxedPreview = false;
        settings.Save();

        var store = new ServerPreferencesStore(settings.DbContextFactory);
        store.SetAllowUnsandboxedThumbnails("ssh://neo@other:22", true);

        var handle = new FakeRemoteServerHandle { AllowUnsandboxedThumbnails = false };
        var nextRemoteOptOut = true;
        var nextDialogResult = true;
        var dialogs = new CapturingDialogService(model =>
        {
            if (model is SettingsViewModel svm)
            {
                Assert.True(svm.IsRemoteSession);
                Assert.Equal("ssh://neo@current:22", svm.CurrentRemoteServerKey);
                if (svm.UnsandboxedRemoteServers.Count > 0)
                {
                    Assert.Equal("ssh://neo@other:22", svm.UnsandboxedRemoteServers[0].ServerKey);
                    svm.UnsandboxedRemoteServers[0].RevokeCommand.Execute().Subscribe();
                }

                svm.AllowUnsandboxedRemoteThumbnails = nextRemoteOptOut;
                return nextDialogResult;
            }
            return false;
        });

        using var remoteMain = new MainViewModel(
            new FakeFileProvider([]),
            handle,
            dialogs,
            settings,
            themeCatalog: null,
            serverKey: "ssh://neo@current:22");

        // 1. Enabling in Settings persists and updates active handle for reconnect/restart.
        await remoteMain.OpenSettings();
        Assert.False(settings.Current.AllowUnsandboxedPreview);
        Assert.True(store.GetAllowUnsandboxedThumbnails("ssh://neo@current:22"));
        Assert.False(store.GetAllowUnsandboxedThumbnails("ssh://neo@other:22"));
        Assert.True(handle.AllowUnsandboxedThumbnails);

        // 2. Cancel leaves handle and store unchanged.
        nextDialogResult = false;
        nextRemoteOptOut = false;
        await remoteMain.OpenSettings();
        Assert.True(store.GetAllowUnsandboxedThumbnails("ssh://neo@current:22"));
        Assert.True(handle.AllowUnsandboxedThumbnails);

        // 3. Revoking in Settings persists false and clears AllowUnsandboxedThumbnails on the handle.
        nextDialogResult = true;
        nextRemoteOptOut = false;
        await remoteMain.OpenSettings();
        Assert.False(store.GetAllowUnsandboxedThumbnails("ssh://neo@current:22"));
        Assert.False(handle.AllowUnsandboxedThumbnails);

        // 4. SyncRemoteHandleSandboxPreferenceFromStore syncs both enabling and revoking before restart.
        store.SetAllowUnsandboxedThumbnails("ssh://neo@current:22", true);
        remoteMain.SyncRemoteHandleSandboxPreferenceFromStore();
        Assert.True(handle.AllowUnsandboxedThumbnails);

        store.RevokeUnsandboxedThumbnails("ssh://neo@current:22");
        remoteMain.SyncRemoteHandleSandboxPreferenceFromStore();
        Assert.False(handle.AllowUnsandboxedThumbnails);

        // 5. Local session hides per-server current toggle while preserving revocation list.
        store.SetAllowUnsandboxedThumbnails("ssh://neo@other:22", true);
        var localDialogs = new CapturingDialogService(model =>
        {
            if (model is SettingsViewModel svm)
            {
                Assert.False(svm.IsRemoteSession);
                Assert.True(svm.HasAnyRemoteSandboxSection);
                Assert.Single(svm.UnsandboxedRemoteServers);
                return false;
            }
            return false;
        });

        using var localMain = new MainViewModel(
            new FakeFileProvider([]),
            Disposable.Empty,
            localDialogs,
            settings,
            themeCatalog: null,
            serverKey: ServerScopeKey.Local);

        await localMain.OpenSettings();
        Assert.Single(localDialogs.ShownDialogs);
    }

    [Fact]
    public async Task PaneViewModel_ShowThumbnailUnavailableDetails_OpensCopyableErrorDialogAndRestoresFocus()
    {
        var detail = LinuxBwrapLauncher.FormatProbeFailureDetail(1, "bwrap: setting up uid map: Permission denied");
        var now = Timestamp.FromDateTime(DateTime.UtcNow);
        var photo = new FileOrDirectory
        {
            Name = "photo.png",
            FullPath = "/remote/photo.png",
            LastWriteTime = now,
            File = new PlainFile { SizeBytes = 100 },
        };

        var provider = new UnavailableThumbnailFileProvider([photo], detail);
        var dialogs = new CapturingDialogService(_ => false);
        var cacheRoot = Path.Combine(_tempRoot, "thumbs");

        using var vm = new MainViewModel(
            provider,
            Disposable.Empty,
            dialogs,
            settingsService: null,
            themeCatalog: null,
            serverKey: "ssh://neo@host:22",
            thumbnailCacheRoot: cacheRoot,
            alreadyConnected: true);

        vm.Left.SetListing("/remote", [photo]);
        vm.Left.SetViewMode(PaneViewMode.Thumbnails);
        vm.Left.ThumbnailLoader.RequestVisibleAndPrefetch(vm.Left.Files, 0, vm.Left.Files.Count - 1, 0, 128);

        var deadline = Environment.TickCount64 + 4000;
        while (!vm.Left.IsThumbnailUnavailable && Environment.TickCount64 < deadline)
        {
            _avalonia.OnUiThread(() =>
            {
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
                return true;
            });
            await Task.Delay(15);
        }
        Assert.True(vm.Left.IsThumbnailUnavailable);

        var focusCount = 0;
        vm.Left.FocusRequested += (_, _) => focusCount++;

        await vm.Left.ShowThumbnailUnavailableDetailsAsync();
        var errorDialog = Assert.IsType<ErrorDialogViewModel>(Assert.Single(dialogs.ShownDialogs));
        Assert.Equal("Thumbnails unavailable", errorDialog.Title);
        Assert.Contains("abi <abi/4.0>,", errorDialog.Detail, StringComparison.Ordinal);
        Assert.Equal(1, focusCount);
    }

    [Fact]
    public void SettingsView_And_ServerSelectorView_BindPerServerControlsWithoutError()
    {
        var settings = CreateSettingsService();
        var (settingsLoaded, selectorLoaded) = _avalonia.OnUiThread(() =>
        {
            var settingsVm = new SettingsViewModel(
                ["dark"],
                "dark",
                _ => { },
                new DialogService(),
                currentRemoteServerKey: "ssh://neo@host:22",
                allowUnsandboxedRemoteThumbnails: true,
                unsandboxedRemoteServers: ["ssh://neo@other:22"]);
            var settingsView = new SettingsView { DataContext = settingsVm };
            settingsView.Show();
            settingsView.Close();

            var selectorVm = new ServerSelectorViewModel(new DialogService(), settings);
            var selectorView = new ServerSelectorView { DataContext = selectorVm };
            selectorView.Show();
            selectorView.Close();

            return (true, true);
        });

        Assert.True(settingsLoaded);
        Assert.True(selectorLoaded);
    }
}
