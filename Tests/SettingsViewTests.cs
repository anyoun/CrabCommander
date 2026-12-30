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
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Search;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Microsoft.EntityFrameworkCore;
using DomainSearchToolStatus = CrabCommander.Common.Search.SearchToolStatus;

namespace CrabCommander.Tests;

[Collection(HeadlessAvaloniaCollection.Name)]
public sealed class SettingsViewTests
{
    private readonly HeadlessAvaloniaFixture _avalonia;

    public SettingsViewTests(HeadlessAvaloniaFixture avalonia) => _avalonia = avalonia;

    [Fact]
    public async Task SettingsView_LeftRailSwitchesSections_AndReprobeHostForcesRefresh()
    {
        SearchProbeOptions? capturedProbe = null;
        var vm = new SettingsViewModel(
            ["Light", "Dark"],
            "Light",
            _ => { },
            new PathBarTestHelpers.RecordingDialogService(),
            indexedSearchBackendMode: 0,
            customPlocatePath: "/usr/bin/plocate",
            probeSearchCapabilities: (opts, _) =>
            {
                capturedProbe = opts;
                return Task.FromResult(new SearchCapabilities(
                    "linux",
                    new DomainSearchToolStatus("plocate", opts.CustomPlocatePath, "1.1.22", true, "ready", "Ready after refresh."),
                    SearchCapabilityProbe.BuiltInFullTextStatus));
            });

        var found = _avalonia.OnUiThread(() =>
        {
            var view = new SettingsView { DataContext = vm };
            try
            {
                var searchPanel = view.FindControl<StackPanel>("SearchSectionPanel");
                var appearancePanel = view.FindControl<StackPanel>("AppearanceSectionPanel");
                return searchPanel is not null && appearancePanel is not null;
            }
            finally
            {
                view.DataContext = null;
            }
        });
        Assert.True(found);

        Assert.True(vm.IsAppearanceSection);
        Assert.False(vm.IsSearchSection);

        vm.SelectedSection = SettingsSection.Search;
        Assert.True(vm.IsSearchSection);
        Assert.False(vm.IsAppearanceSection);

        vm.CustomPlocatePath = "/opt/bin/plocate";
        await vm.ReprobeSearchCapabilitiesAsync();

        Assert.True(vm.IsLinuxSearchHost);
        Assert.NotNull(capturedProbe);
        Assert.True(capturedProbe!.ForceRefresh);
        Assert.Equal("/opt/bin/plocate", capturedProbe.CustomPlocatePath);
        Assert.True(vm.IsIndexedToolReady);
        Assert.Contains("plocate (1.1.22)", vm.IndexedToolSummary);

        vm.ApplySearchCapabilities(new SearchCapabilities(
            "macos",
            new DomainSearchToolStatus("mdfind", "mdfind", "Spotlight", true, "ready", "Spotlight indexing is enabled."),
            SearchCapabilityProbe.BuiltInFullTextStatus));
        Assert.False(vm.IsLinuxSearchHost);
        Assert.False(vm.IsWindowsSearchHost);
        Assert.Contains("mdutil", vm.IndexedSetupHint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MainViewModel_OpenSettings_RoundTripsSearchSettings_AndRespectsCancel()
    {
        var dbPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"cc-settings-rt-{Guid.NewGuid():N}.db");
        try
        {
            var dbOpts = new DbContextOptionsBuilder<CrabCommander.Common.Settings.SettingsDbContext>()
                .UseSqlite($"Data Source={dbPath}").Options;
            var settings = new CrabCommander.Common.Settings.SettingsService(() => new CrabCommander.Common.Settings.SettingsDbContext(dbOpts));
            settings.Load();

            var okDialog = new StubSettingsDialogService(result: true, configure: vm =>
            {
                vm.IndexedSearchBackendMode = 2;
                vm.CustomPlocatePath = "/opt/plocate";
                vm.CustomEverythingInstance = "1.5a";
                vm.JumpHardIgnoreDirs = ".git;dist";
                vm.SearchDefaultExcludeGlobs = "*.tmp";
                vm.SearchMaxFileSizeMb = 25;
            });
            using var main = new MainViewModel(new CrabCommander.Common.InMemoryFileProvider(), new NoopDisposable(), okDialog, settings, themeCatalog: null);
            await main.OpenSettings();

            Assert.NotNull(okDialog.LastSettingsVm);
            Assert.NotEmpty(okDialog.LastSettingsVm!.IndexedSetupHint);
            Assert.Equal(2, settings.Current.IndexedSearchBackendMode);
            Assert.Equal("/opt/plocate", settings.Current.CustomPlocatePath);
            Assert.Equal("1.5a", settings.Current.CustomEverythingInstance);
            Assert.Equal(".git;dist", settings.Current.JumpHardIgnoreDirs);
            Assert.Equal("*.tmp", settings.Current.SearchDefaultExcludeGlobs);
            Assert.Equal(25, settings.Current.SearchMaxFileSizeMb);

            var cancelDialog = new StubSettingsDialogService(result: false, configure: vm =>
            {
                vm.IndexedSearchBackendMode = 1;
                vm.CustomPlocatePath = "/should/not/save";
                vm.SearchMaxFileSizeMb = 99;
            });
            using var mainCancel = new MainViewModel(new CrabCommander.Common.InMemoryFileProvider(), new NoopDisposable(), cancelDialog, settings, themeCatalog: null);
            await mainCancel.OpenSettings();

            Assert.Equal(2, settings.Current.IndexedSearchBackendMode);
            Assert.Equal("/opt/plocate", settings.Current.CustomPlocatePath);
            Assert.Equal(25, settings.Current.SearchMaxFileSizeMb);
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { if (System.IO.File.Exists(dbPath + suffix)) System.IO.File.Delete(dbPath + suffix); } catch { }
            }
        }
    }

    [Fact]
    public async Task MainViewModel_OpenSettings_CancelsBackgroundReprobeWhenDialogCloses()
    {
        var probeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probeCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var provider = new SlowProbeFileProvider(async ct =>
        {
            probeStarted.TrySetResult();
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }
            catch (OperationCanceledException)
            {
                probeCanceled.TrySetResult();
                throw;
            }

            return SearchCapabilities.InternalOnlyDefault;
        });

        SettingsViewModel? capturedVm = null;
        var dialog = new AsyncStubSettingsDialogService(async vm =>
        {
            capturedVm = vm;
            await probeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return false;
        });

        using var main = new MainViewModel(provider, new NoopDisposable(), dialog, settingsService: null, themeCatalog: null);
        await main.OpenSettings();

        await probeCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(capturedVm);
        Assert.NotEqual("Probe failed", capturedVm!.IndexedToolSummary);
    }

    private sealed class SlowProbeFileProvider(Func<CancellationToken, Task<SearchCapabilities>> onProbe) : CrabCommander.Common.IFileProvider
    {
        private readonly CrabCommander.Common.InMemoryFileProvider _inner = new();
        public Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) => _inner.GetFiles(fullPath);
        public Task<CrabCommander.Common.DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken) => _inner.GetDirectoryListing(fullPath, cancellationToken);
        public Task<CrabCommander.Common.TransferResult> TransferFiles(CrabCommander.Common.TransferRequest request, IProgress<CrabCommander.Common.TransferProgress>? progress = null, CancellationToken cancellationToken = default) => _inner.TransferFiles(request, progress, cancellationToken);
        public string GetDefaultPathSync() => _inner.GetDefaultPathSync();
        public Task<string> GetDefaultPath() => _inner.GetDefaultPath();
        public Task Connect() => _inner.Connect();
        public Task<string> CreateDirectory(string parentPath, string name, CancellationToken cancellationToken = default) => _inner.CreateDirectory(parentPath, name, cancellationToken);
        public Task<string> Rename(string sourceFullPath, string newName, CancellationToken cancellationToken = default) => _inner.Rename(sourceFullPath, newName, cancellationToken);
        public Task<CrabCommander.Common.DeleteResult> DeleteFiles(CrabCommander.Common.DeleteRequest request, IProgress<CrabCommander.Common.DeleteProgress>? progress = null, CancellationToken cancellationToken = default) => _inner.DeleteFiles(request, progress, cancellationToken);
        public Task<SearchCapabilities> GetSearchCapabilities(SearchProbeOptions options, CancellationToken cancellationToken = default) =>
            onProbe(cancellationToken);
    }

    private sealed class AsyncStubSettingsDialogService(Func<SettingsViewModel, Task<bool?>> onShow) : IDialogService
    {
        private readonly IDialogService _inner = new DialogService();
        public IDialogManager DialogManager => _inner.DialogManager;
        public void Show(INotifyPropertyChanged? ownerViewModel, INotifyPropertyChanged viewModel) { }
        public void Show<T>(INotifyPropertyChanged? ownerViewModel, INotifyPropertyChanged viewModel) { }
        public Task<bool?> ShowDialogAsync(INotifyPropertyChanged? ownerViewModel, IModalDialogViewModel viewModel) =>
            viewModel is SettingsViewModel svm ? onShow(svm) : Task.FromResult<bool?>(false);
        public Task<bool?> ShowDialogAsync<T>(INotifyPropertyChanged? ownerViewModel, IModalDialogViewModel viewModel) =>
            ShowDialogAsync(ownerViewModel, viewModel);
        public bool Activate(INotifyPropertyChanged viewModel) => false;
        public bool Close(INotifyPropertyChanged viewModel) => false;
        public object CreateViewModel(Type type) => _inner.CreateViewModel(type);
        public TViewModel CreateViewModel<TViewModel>() => _inner.CreateViewModel<TViewModel>();
    }

    private sealed class StubSettingsDialogService(bool result, Action<SettingsViewModel> configure) : IDialogService
    {
        private readonly IDialogService _inner = new DialogService();
        public SettingsViewModel? LastSettingsVm { get; private set; }
        public IDialogManager DialogManager => _inner.DialogManager;
        public void Show(INotifyPropertyChanged? ownerViewModel, INotifyPropertyChanged viewModel) { }
        public void Show<T>(INotifyPropertyChanged? ownerViewModel, INotifyPropertyChanged viewModel) { }
        public Task<bool?> ShowDialogAsync(INotifyPropertyChanged? ownerViewModel, IModalDialogViewModel viewModel)
        {
            if (viewModel is SettingsViewModel vm)
            {
                LastSettingsVm = vm;
                configure(vm);
            }

            return Task.FromResult<bool?>(result);
        }
        public Task<bool?> ShowDialogAsync<T>(INotifyPropertyChanged? ownerViewModel, IModalDialogViewModel viewModel) =>
            ShowDialogAsync(ownerViewModel, viewModel);
        public bool Activate(INotifyPropertyChanged viewModel) => false;
        public bool Close(INotifyPropertyChanged viewModel) => false;
        public object CreateViewModel(Type type) => _inner.CreateViewModel(type);
        public TViewModel CreateViewModel<TViewModel>() => _inner.CreateViewModel<TViewModel>();
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose() { }
    }
}
