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
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CrabCommander.Common;
using CrabCommander.Common.Search;
using CrabCommander.Common.Search.Adapters;
using CrabCommander.Common.Search.Internal;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Commands;
using CrabCommander.UI.Models;
using CrabCommander.UI.Themes;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using HanumanInstitute.MvvmDialogs;
using Microsoft.EntityFrameworkCore;
using DomainSearchProgressStats = CrabCommander.Common.Search.SearchProgressStats;
using DomainSearchFileHit = CrabCommander.Common.Search.SearchFileHit;
using DomainSearchToolStatus = CrabCommander.Common.Search.SearchToolStatus;

namespace CrabCommander.Tests.Search;

[Collection(HeadlessAvaloniaCollection.Name)]
public sealed class JumpToAnywhereTests
{
    private readonly HeadlessAvaloniaFixture _avalonia;

    public JumpToAnywhereTests(HeadlessAvaloniaFixture avalonia) => _avalonia = avalonia;

    [Fact]
    public async Task Overlays_EnforceFourWayMutualExclusion()
    {
        var provider = new InMemoryFileProvider();
        using var main = new MainViewModel(provider, new NoopDisposable(), new PathBarTestHelpers.RecordingDialogService(), settingsService: null, themeCatalog: null);

        await main.OpenJumpToAnywhereAsync();
        Assert.True(main.JumpToAnywhere.IsOpen);
        Assert.True(main.HasOpenOverlay);

        main.Bookmarks.Open(main.Left);
        Assert.False(main.JumpToAnywhere.IsOpen);
        Assert.True(main.Bookmarks.IsOpen);

        await main.OpenJumpToAnywhereAsync();
        Assert.False(main.Bookmarks.IsOpen);
        Assert.True(main.JumpToAnywhere.IsOpen);

        main.Palette.Open();
        // Command palette via OpenCommandPalette command closes Jump.
        main.ShowCommandPaletteCommand.Execute(null);
        Assert.False(main.JumpToAnywhere.IsOpen);
        Assert.True(main.Palette.IsOpen);

        await main.OpenJumpToAnywhereAsync();
        Assert.False(main.Palette.IsOpen);
        Assert.True(main.JumpToAnywhere.IsOpen);

        await main.DrivePicker.OpenAsync(main.Left, "Left");
        Assert.False(main.JumpToAnywhere.IsOpen);
        Assert.True(main.DrivePicker.IsOpen);

        await main.OpenJumpToAnywhereAsync();
        Assert.False(main.DrivePicker.IsOpen);
        Assert.True(main.JumpToAnywhere.IsOpen);
    }

    [Fact]
    public async Task JumpToAnywhere_ResizeClampsAndPersists_ModesCycle_AndRespectIgnoreFilesIsFalse()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"cc-jump-vm-{Guid.NewGuid():N}.db");
        try
        {
            var dbOpts = new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options;
            var settings = new SettingsService(() => new SettingsDbContext(dbOpts));
            settings.Load();

            SearchFilesQuery? lastQuery = null;
            var provider = new JumpStubProvider(
                indexedAvailable: true,
                onSearch: q =>
                {
                    lastQuery = q;
                    return
                    [
                        new DomainSearchFileHit(new FileOrDirectory { Name = "App.cs", FullPath = "/repo/src/App.cs", File = new PlainFile() }, 300, [0, 1]),
                        new DomainSearchFileHit(new FileOrDirectory { Name = "ignored.js", FullPath = "/repo/node_modules/ignored.js", File = new PlainFile() }, 500, []),
                    ];
                });

            using var main = new MainViewModel(provider, new NoopDisposable(), new PathBarTestHelpers.RecordingDialogService(), settings, themeCatalog: null);
            var vm = main.JumpToAnywhere;

            await vm.OpenAsync(main.Left);
            Assert.Equal(JumpScopeMode.All, vm.ScopeMode);
            vm.CycleMode();
            Assert.Equal(JumpScopeMode.FoldersOnly, vm.ScopeMode);
            vm.CycleMode();
            Assert.Equal(JumpScopeMode.ThisFolder, vm.ScopeMode);
            vm.CycleMode();
            Assert.Equal(JumpScopeMode.All, vm.ScopeMode);

            vm.Query = "app";
            await vm.RefreshResultsAsync(CancellationToken.None);

            Assert.NotNull(lastQuery);
            Assert.False(lastQuery!.RespectIgnoreFiles);
            var hit = Assert.Single(vm.Items);
            Assert.Equal("App.cs", hit.Name);

            vm.ApplyResize(2000, 100);
            Assert.Equal(JumpToAnywhereViewModel.MaxWidth, vm.OverlayWidth);
            Assert.Equal(JumpToAnywhereViewModel.MinHeight, vm.OverlayHeight);
            vm.ApplyResize(820, 510);
            vm.CommitSize();

            var reloaded = new SettingsService(() => new SettingsDbContext(dbOpts));
            reloaded.Load();
            Assert.Equal(820, reloaded.Current.JumpOverlayWidth);
            Assert.Equal(510, reloaded.Current.JumpOverlayHeight);

            var alignment = _avalonia.OnUiThread(() =>
            {
                var view = new JumpToAnywhereOverlayView { DataContext = vm };
                try
                {
                    var panel = view.FindControl<Avalonia.Controls.Border>("OverlayPanel");
                    Assert.NotNull(panel);
                    return panel!.HorizontalAlignment;
                }
                finally
                {
                    view.DataContext = null;
                }
            });
            Assert.Equal(HorizontalAlignment.Center, alignment);
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { if (File.Exists(dbPath + suffix)) File.Delete(dbPath + suffix); } catch { }
            }
        }
    }

    [Fact]
    public async Task JumpToAnywhere_AutoSelectsThisFolder_WhenNoOsIndexerAvailable()
    {
        var provider = new JumpStubProvider(indexedAvailable: false, onSearch: _ => []);
        using var main = new MainViewModel(provider, new NoopDisposable(), new PathBarTestHelpers.RecordingDialogService(), settingsService: null, themeCatalog: null);

        await main.JumpToAnywhere.OpenAsync(main.Left);
        Assert.Equal(JumpScopeMode.ThisFolder, main.JumpToAnywhere.ScopeMode);
    }

    [Fact]
    public async Task JumpToAnywhere_PrunesStaleHitInlineWithToast()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"cc-jump-stale-{Guid.NewGuid():N}.db");
        try
        {
            var dbOpts = new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options;
            var settings = new SettingsService(() => new SettingsDbContext(dbOpts));
            settings.Load();
            var frecency = new JumpFrecencyStore(settings.DbContextFactory);
            frecency.RecordVisit("local", JumpScopeMode.All, string.Empty, "/gone/missing.txt");

            var provider = new JumpStubProvider(indexedAvailable: true, onSearch: _ => []);
            using var main = new MainViewModel(provider, new NoopDisposable(), new PathBarTestHelpers.RecordingDialogService(), settings, themeCatalog: null);
            var vm = new JumpToAnywhereViewModel(
                () => provider,
                frecency,
                settings,
                "local",
                () => main.Left,
                () => main.Right,
                pathExistsAsync: _ => Task.FromResult(false));

            await vm.OpenAsync(main.Left);
            Assert.Single(vm.Items);
            Assert.Equal(0, vm.SelectedIndex);

            await vm.ActivateSelectedAsync();
            Assert.Empty(vm.Items);
            Assert.True(vm.HasToast);
            Assert.Contains("missing.txt", vm.ToastText);
            Assert.Empty(frecency.GetEntries("local", JumpScopeMode.All, string.Empty));
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { if (File.Exists(dbPath + suffix)) File.Delete(dbPath + suffix); } catch { }
            }
        }
    }

    [Fact]
    public async Task JumpToAnywhere_UsesProviderExistence_FlushesDebounceOnActivate_AndUsesFileIcons()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"cc-jump-prov-{Guid.NewGuid():N}.db");
        try
        {
            var dbOpts = new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options;
            var settings = new SettingsService(() => new SettingsDbContext(dbOpts));
            settings.Load();
            var frecency = new JumpFrecencyStore(settings.DbContextFactory);
            frecency.RecordVisit("remote:test", JumpScopeMode.All, string.Empty, "/remote/ghost.cs");

            var provider = new JumpStubProvider(
                indexedAvailable: true,
                onSearch: q =>
                {
                    if (q.Query == "fresh")
                    {
                        return [new DomainSearchFileHit(new FileOrDirectory { Name = "fresh.cs", FullPath = "/remote/fresh.cs", File = new PlainFile() }, 400, [0, 1])];
                    }

                    return [];
                },
                listings: new Dictionary<string, IReadOnlyList<FileOrDirectory>>
                {
                    ["/remote"] = [new FileOrDirectory { Name = "fresh.cs", FullPath = "/remote/fresh.cs", File = new PlainFile() }],
                });

            using var main = new MainViewModel(provider, new NoopDisposable(), new PathBarTestHelpers.RecordingDialogService(), settings, themeCatalog: null);
            var vm = new JumpToAnywhereViewModel(
                () => provider,
                frecency,
                settings,
                "remote:test",
                () => main.Left,
                () => main.Right,
                openFileDirectly: _ => throw new InvalidOperationException("Should not open remote file directly."));

            await vm.OpenAsync(main.Left);
            Assert.Single(vm.Items);
            Assert.NotEqual(CrabCommander.UI.Themes.UiIcons.Eye, vm.Items[0].Icon);

            // Stale remote hit pruned via IFileProvider (not local System.IO).
            await vm.ActivateSelectedAsync();
            Assert.Empty(vm.Items);
            Assert.True(vm.HasToast);

            // Change query without waiting for debounce, then ActivateSelectedAsync flushes immediately.
            vm.Query = "fresh";
            await vm.ActivateSelectedAsync();
            Assert.False(vm.IsOpen);
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { if (File.Exists(dbPath + suffix)) File.Delete(dbPath + suffix); } catch { }
            }
        }
    }

    [Fact]
    public async Task JumpToAnywhere_OverlayHandlesRootKeyDown_ClampsViewport_AndRendersHighlights()
    {
        var hits = new[]
        {
            new DomainSearchFileHit(new FileOrDirectory { Name = "Alpha.cs", FullPath = "/repo/Alpha.cs", File = new PlainFile() }, 100, [0, 2]),
            new DomainSearchFileHit(new FileOrDirectory { Name = "Beta.cs", FullPath = "/repo/Beta.cs", File = new PlainFile() }, 90, [1]),
        };
        var provider = new JumpStubProvider(indexedAvailable: true, onSearch: _ => hits);
        using var main = new MainViewModel(provider, new NoopDisposable(), new PathBarTestHelpers.RecordingDialogService(), settingsService: null, themeCatalog: null);
        var vm = main.JumpToAnywhere;
        await vm.OpenAsync(main.Left);
        vm.Query = "a";
        await vm.RefreshResultsAsync(CancellationToken.None);

        var ok = _avalonia.OnUiThread(() =>
        {
            var view = new JumpToAnywhereOverlayView { DataContext = vm, Width = 900, Height = 600 };
            var window = new Window { Width = 1000, Height = 700, Content = view };
            try
            {
                window.Show();
                window.UpdateLayout();

                var panel = view.FindControl<Border>("OverlayPanel");
                var list = view.FindControl<ListBox>("JumpResultsList");
                Assert.NotNull(panel);
                Assert.NotNull(list);
                Assert.True(vm.IsOpen);

                // Clamp to smaller viewport.
                view.Width = 560;
                view.Height = 320;
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                Assert.True(panel!.MaxWidth <= 560 - 24 + 0.5, $"Expected MaxWidth <= 536, got {panel.MaxWidth}");
                Assert.True(panel.MaxHeight <= 320 - 64 + 0.5, $"Expected MaxHeight <= 256, got {panel.MaxHeight}");

                // Dispatch Tab, Down, Escape from focused results list at overlay root.
                list!.Focus();
                list.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Tab, Source = list });
                Assert.Equal(JumpScopeMode.FoldersOnly, vm.ScopeMode);

                list.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Down, Source = list });
                Assert.Equal(1, vm.SelectedIndex);

                list.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape, Source = list });
                Assert.False(vm.IsOpen);

                // Verify JumpHighlightTextBlock renders bold highlight run.
                var hl = new JumpHighlightTextBlock { SourceText = "Alpha.cs", MatchedIndices = [0, 2] };
                Assert.NotNull(hl.Inlines);
                Assert.Contains(hl.Inlines!, i => i is Run r && r.FontWeight == FontWeight.Bold);
                return true;
            }
            finally
            {
                view.DataContext = null;
                window.Close();
            }
        });
        Assert.True(ok);
    }

    [Fact]
    public async Task JumpToAnywhere_OpenAsync_ClearsStaleItems_AndPreservesUserTabSwitchDuringSlowProbe()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"cc-jump-open-{Guid.NewGuid():N}.db");
        var probeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var dbOpts = new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options;
            var store = new JumpFrecencyStore(() => new SettingsDbContext(dbOpts));

            var slowProvider = new JumpStubProvider(
                indexedAvailable: false,
                onSearch: _ => [],
                capabilitiesGate: probeGate.Task);
            using var main = new MainViewModel(slowProvider, new NoopDisposable(), new PathBarTestHelpers.RecordingDialogService(), settingsService: null, themeCatalog: null);
            store.RecordVisit("local", JumpScopeMode.All, main.Left.CurrentPath, "/repo/folderA", isDirectory: true);
            store.RecordVisit("local", JumpScopeMode.ThisFolder, main.Left.CurrentPath, "/repo/folderA", isDirectory: true);
            var vm = new JumpToAnywhereViewModel(
                () => slowProvider,
                store,
                settingsService: null,
                "local",
                () => main.Left,
                () => main.Right);

            // Seed stale item by opening once after releasing gate.
            var firstOpen = vm.OpenAsync(main.Left);
            probeGate.TrySetResult();
            await firstOpen;
            Assert.NotEmpty(vm.Items);

            // Second open with a fresh gate clears stale items immediately and preserves Tab switch.
            var secondGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            slowProvider.CapabilitiesGate = secondGate.Task;
            slowProvider.OnCapabilitiesEntered = () => secondEntered.TrySetResult();
            var secondOpen = vm.OpenAsync(main.Left);
            await secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(vm.IsOpen);
            Assert.Empty(vm.Items);
            Assert.Equal(-1, vm.SelectedIndex);

            // User switches to FoldersOnly before probe completes.
            vm.SetMode(JumpScopeMode.FoldersOnly);
            secondGate.TrySetResult();
            await secondOpen;
            Assert.Equal(JumpScopeMode.FoldersOnly, vm.ScopeMode);
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { if (File.Exists(dbPath + suffix)) File.Delete(dbPath + suffix); } catch { }
            }
        }
    }

    [Fact]
    public async Task JumpToAnywhere_PreservesFolderIcon_KeepsOpenOnBlockedShiftEnter_ClosesOnEditPath_AndIsolatesMacCustomToolPath()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"cc-jump-parity-{Guid.NewGuid():N}.db");
        try
        {
            var dbOpts = new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options;
            var settingsService = new SettingsService(() => new SettingsDbContext(dbOpts));
            settingsService.Load();
            settingsService.Current.CustomPlocatePath = "/opt/plocate";
            settingsService.Save();

            var store = new JumpFrecencyStore(() => new SettingsDbContext(dbOpts));
            store.RecordVisit("local", JumpScopeMode.All, "/repo", "/repo/sub/dir", isDirectory: true);
            store.RecordVisit("local", JumpScopeMode.All, "/repo", "/repo/sub/file.txt", isDirectory: false);

            SearchFilesQuery? capturedMacQuery = null;
            var macProvider = new JumpStubProvider(
                indexedAvailable: true,
                hostOs: "macos",
                onSearch: q =>
                {
                    capturedMacQuery = q;
                    return
                    [
                        new DomainSearchFileHit(
                            new FileOrDirectory { Name = "file.txt", FullPath = "/repo/sub/file.txt", File = new PlainFile() },
                            200,
                            [0, 1]),
                    ];
                });

            using var main = new MainViewModel(macProvider, new NoopDisposable(), new PathBarTestHelpers.RecordingDialogService(), settingsService: settingsService, themeCatalog: null);
            var vm = new JumpToAnywhereViewModel(
                () => macProvider,
                store,
                settingsService,
                "local",
                () => main.Left,
                () => main.Right,
                pathExistsAsync: _ => Task.FromResult(true),
                tryOpenFileDirectly: _ =>
                {
                    return Task.FromResult(false);
                });

            await vm.OpenAsync(main.Left);
            var dirHit = Assert.Single(vm.Items, i => i.FullPath == "/repo/sub/dir");
            Assert.True(dirHit.IsDirectory);
            Assert.Equal(UiIcons.FolderOpen, dirHit.Icon);

            // macOS host must not receive CustomPlocatePath.
            vm.Query = "sub/file";
            await vm.RefreshResultsAsync(CancellationToken.None);
            Assert.NotNull(capturedMacQuery);
            Assert.Equal(string.Empty, capturedMacQuery!.CustomToolPath);

            // Path-matched frecency hit inherits OS-index MatchedIndices on merge.
            var mergedFile = Assert.Single(vm.Items, i => i.FullPath == "/repo/sub/file.txt");
            Assert.Equal([0, 1], mergedFile.MatchedIndices);

            // Shift+Enter returning false keeps overlay open.
            vm.SelectedIndex = vm.Items.IndexOf(mergedFile);
            await vm.ActivateSelectedAsync(openFileDirectly: true);
            Assert.True(vm.IsOpen);

            // EditPath and ShowHistory close JumpToAnywhere.
            await main.JumpToAnywhere.OpenAsync(main.Left);
            Assert.True(main.JumpToAnywhere.IsOpen);
            main.Commands.Get(CommandIds.EditPath).Execute();
            Assert.False(main.JumpToAnywhere.IsOpen);

            await main.JumpToAnywhere.OpenAsync(main.Left);
            Assert.True(main.JumpToAnywhere.IsOpen);
            main.Commands.Get(CommandIds.ShowHistory).Execute();
            Assert.False(main.JumpToAnywhere.IsOpen);
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { if (File.Exists(dbPath + suffix)) File.Delete(dbPath + suffix); } catch { }
            }
        }
    }

    [Fact]
    public void JumpNoiseFilter_UsesCaseSensitiveComparisonForUnixAbsolutePrefixes()
    {
        Assert.True(JumpNoiseFilter.Default.IsIgnored("/usr/lib/foo.so"));
        Assert.False(JumpNoiseFilter.Default.IsIgnored("/USR/LIB/foo.so"));
    }

    [Theory]
    [InlineData(SearchBackendMode.Auto)]
    [InlineData(SearchBackendMode.ExternalOnly)]
    public async Task JumpToAnywhere_RoutesThroughSearchRouterToExternalAdapter_AndRecomputesHighlights(SearchBackendMode mode)
    {
        var adapter = new RecordingIndexedAdapter("mock-indexer",
            query =>
            [
                new DomainSearchFileHit(
                    new FileOrDirectory { Name = "Program.cs", FullPath = "/repo/src/Program.cs", File = new PlainFile { SizeBytes = 100 } },
                    RankScore: 10,
                    MatchedIndices: []),
            ]);
        var probe = new SearchCapabilityProbe(adapter: adapter, hostOs: "linux");
        var router = new SearchRouter(new InternalFileWalker(), new InternalContentSearcher(), probe);
        var settings = CreateTempSettingsService(out var tempDir);
        try
        {
            settings.Current.IndexedSearchBackendMode = (int)mode;
            var provider = new RouterBackedStubProvider(router, indexedAvailable: true);
            using var mainVm = new MainViewModel(provider, new NoopDisposable(), new PathBarTestHelpers.RecordingDialogService(), settings, null);
            var dbOpts = new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={Path.Combine(tempDir, "settings.db")}").Options;
            var store = new JumpFrecencyStore(() => new SettingsDbContext(dbOpts));
            using var vm = new JumpToAnywhereViewModel(() => provider, store, settings, "local", () => mainVm.Left, () => mainVm.Right);

            await vm.OpenAsync();
            vm.Query = "prog cs";
            await vm.RefreshResultsAsync(CancellationToken.None);

            Assert.True(adapter.WasInvoked);
            Assert.NotNull(adapter.LastQuery);
            Assert.Equal(PatternMatchMode.Substring, adapter.LastQuery!.MatchMode);
            Assert.Equal(string.Empty, adapter.LastQuery.Query);
            Assert.Equal(2, adapter.LastQuery.NameTermGroups.Count);
            var programHit = Assert.Single(vm.Items, i => i.FullPath == "/repo/src/Program.cs");
            Assert.NotEmpty(programHit.MatchedIndices);
            // "Program.cs": "prog" -> 0,1,2,3 and "cs" -> 8,9
            Assert.Contains(0, programHit.MatchedIndices);
            Assert.Contains(1, programHit.MatchedIndices);
            Assert.Contains(2, programHit.MatchedIndices);
            Assert.Contains(3, programHit.MatchedIndices);
            Assert.Contains(8, programHit.MatchedIndices);
            Assert.Contains(9, programHit.MatchedIndices);
            Assert.Equal("mock-indexer", vm.StatusText.Contains("mock-indexer", StringComparison.OrdinalIgnoreCase) ? "mock-indexer" : vm.StatusText);
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [Fact]
    public void ExternalAdapters_AcceptJumpGeneratedSingleMultiAndFoldersOnlyQueries()
    {
        var plocate = new PlocateAdapter(readUpdatedbConf: () => string.Empty, directoryExists: _ => true);
        var everything = new EverythingSdk3Adapter(directoryExists: _ => true);
        var spotlight = new SpotlightAdapter(directoryExists: _ => true);

        foreach (var (text, scope) in new[]
        {
            ("readme", JumpScopeMode.All),
            ("readme md", JumpScopeMode.All),
            ("src", JumpScopeMode.FoldersOnly),
            ("*.cs", JumpScopeMode.All),
        })
        {
            var q = JumpToAnywhereViewModel.BuildSearchFilesQuery(
                text,
                roots: [],
                activeDirectoryHint: string.Empty,
                scopeMode: scope,
                backendMode: SearchBackendMode.Auto,
                indexedSearchAvailable: true,
                noiseFilter: JumpNoiseFilter.Default);

            Assert.True(plocate.CanHandle(q, out var pReason), $"plocate rejected '{text}' ({scope}): {pReason}");
            Assert.True(everything.CanHandle(q, out var eReason), $"everything rejected '{text}' ({scope}): {eReason}");
            Assert.True(spotlight.CanHandle(q, out var sReason), $"spotlight rejected '{text}' ({scope}): {sReason}");
        }
    }

    [Fact]
    public async Task ActivateSelectedAsync_ConcurrentCalls_RecordFrecencyAndNavigateOnlyOnce()
    {
        var resolveEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolveRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var navigateCount = 0;

        var provider = new JumpStubProvider(
            indexedAvailable: false,
            _ =>
            [
                new DomainSearchFileHit(
                    new FileOrDirectory { Name = "target.cs", FullPath = "/repo/target.cs", File = new PlainFile { SizeBytes = 10 } },
                    RankScore: 100,
                    MatchedIndices: []),
            ]);
        var settings = CreateTempSettingsService(out var tempDir);
        try
        {
            using var mainVm = new MainViewModel(provider, new NoopDisposable(), new PathBarTestHelpers.RecordingDialogService(), settings, null);
            var dbPath = Path.Combine(tempDir, "settings.db");
            var dbOpts = new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options;
            var store = new JumpFrecencyStore(() => new SettingsDbContext(dbOpts));
            using var vm = new JumpToAnywhereViewModel(
                () => provider,
                store,
                settings,
                "local",
                () => mainVm.Left,
                () => mainVm.Right,
                customNavigateCheck: async _ =>
                {
                    Interlocked.Increment(ref navigateCount);
                    resolveEntered.TrySetResult();
                    await resolveRelease.Task.ConfigureAwait(false);
                    return true;
                });

            await vm.OpenAsync();
            vm.Query = "target";
            await vm.RefreshResultsAsync(CancellationToken.None);
            Assert.NotEmpty(vm.Items);

            var first = vm.ActivateSelectedAsync();
            await resolveEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var second = vm.ActivateSelectedAsync();
            resolveRelease.TrySetResult();
            await Task.WhenAll(first, second);

            Assert.Equal(1, navigateCount);
            using var checkDb = new SettingsDbContext(dbOpts);
            var rows = checkDb.JumpFrecency.ToList();
            var rec = Assert.Single(rows);
            Assert.Equal(1, rec.VisitCount);
            Assert.Equal("/repo/target.cs", rec.TargetPath);
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [Fact]
    public async Task OverlayView_ResizeGripIgnoresRightClick_AndHandlesDragAndCaptureLost()
    {
        var provider = new JumpStubProvider(indexedAvailable: false, _ => []);
        var settings = CreateTempSettingsService(out var tempDir);
        try
        {
            using var mainVm = new MainViewModel(provider, new NoopDisposable(), new PathBarTestHelpers.RecordingDialogService(), settings, null);
            var dbOpts = new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={Path.Combine(tempDir, "settings.db")}").Options;
            var store = new JumpFrecencyStore(() => new SettingsDbContext(dbOpts));
            using var vm = new JumpToAnywhereViewModel(() => provider, store, settings, "local", () => mainVm.Left, () => mainVm.Right);
            await vm.OpenAsync();

            var result = _avalonia.OnUiThread(() =>
            {
                var view = new JumpToAnywhereOverlayView { DataContext = vm, Width = 1200, Height = 800 };
                var window = new Window { Content = view, Width = 1200, Height = 800 };
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var initialWidth = vm.OverlayWidth;
                var initialHeight = vm.OverlayHeight;
                var outsideArea = view.FindControl<Grid>("OutsideArea")!;
                var rightGrip = view.FindControl<Border>("RightResizeGrip")!;
                var bottomGrip = view.FindControl<Border>("BottomResizeGrip")!;

                // Right-click should NOT resize or capture pointer.
                window.MouseDown(new Point(900, 300), MouseButton.Right);
                rightGrip.RaiseEvent(new PointerPressedEventArgs(
                    rightGrip,
                    new Avalonia.Input.Pointer(1, PointerType.Mouse, true),
                    outsideArea,
                    new Point(1, 1),
                    0,
                    new PointerPointProperties(RawInputModifiers.RightMouseButton, PointerUpdateKind.RightButtonPressed),
                    KeyModifiers.None));
                var widthAfterRightClick = vm.OverlayWidth;

                // Real left-button drag on RightResizeGrip should resize symmetrically (2.0 * dx) and persist via CommitSize().
                var dragPointer = new Avalonia.Input.Pointer(3, PointerType.Mouse, true);
                rightGrip.RaiseEvent(new PointerPressedEventArgs(
                    rightGrip,
                    dragPointer,
                    outsideArea,
                    new Point(800, 300),
                    1,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                    KeyModifiers.None));
                rightGrip.RaiseEvent(new PointerEventArgs(
                    InputElement.PointerMovedEvent,
                    rightGrip,
                    dragPointer,
                    outsideArea,
                    new Point(825, 300),
                    2,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
                    KeyModifiers.None));
                var widthAfterDrag = vm.OverlayWidth;
                rightGrip.RaiseEvent(new PointerReleasedEventArgs(
                    rightGrip,
                    dragPointer,
                    outsideArea,
                    new Point(825, 300),
                    3,
                    new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                    KeyModifiers.None,
                    MouseButton.Left));
                var persistedWidth = settings.Current.JumpOverlayWidth;

                // Simulate direct ApplyResize + PointerCaptureLost handler safety.
                vm.ApplyResize(widthAfterDrag + 10, initialHeight + 40);
                bottomGrip.RaiseEvent(new PointerCaptureLostEventArgs(bottomGrip, new Avalonia.Input.Pointer(2, PointerType.Mouse, true)));
                var finalWidth = vm.OverlayWidth;
                var finalHeight = vm.OverlayHeight;

                view.DataContext = null;
                window.Close();
                return (initialWidth, initialHeight, widthAfterRightClick, widthAfterDrag, persistedWidth, finalWidth, finalHeight);
            });

            Assert.Equal(result.initialWidth, result.widthAfterRightClick);
            Assert.Equal(result.initialWidth + 50, result.widthAfterDrag);
            Assert.Equal(result.initialWidth + 50, result.persistedWidth);
            Assert.Equal(result.widthAfterDrag + 10, result.finalWidth);
            Assert.Equal(result.initialHeight + 40, result.finalHeight);

            var reloadOpts = new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={Path.Combine(tempDir, "settings.db")}").Options;
            var reloaded = new SettingsService(() => new SettingsDbContext(reloadOpts));
            reloaded.Load();
            Assert.Equal(result.initialWidth + 50, reloaded.Current.JumpOverlayWidth);
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [Fact]
    public async Task OverlayView_QueryKeyDown_DispatchesShiftCtrlAltEnter()
    {
        var openedDirect = 0;
        var provider = new JumpStubProvider(
            indexedAvailable: false,
            _ =>
            [
                new DomainSearchFileHit(
                    new FileOrDirectory { Name = "app.cs", FullPath = "/repo/app.cs", File = new PlainFile { SizeBytes = 10 } },
                    RankScore: 50,
                    MatchedIndices: []),
            ]);
        var settings = CreateTempSettingsService(out var tempDir);
        try
        {
            using var mainVm = new MainViewModel(provider, new NoopDisposable(), new PathBarTestHelpers.RecordingDialogService(), settings, null);
            var dbOpts = new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={Path.Combine(tempDir, "settings.db")}").Options;
            var store = new JumpFrecencyStore(() => new SettingsDbContext(dbOpts));
            using var vm = new JumpToAnywhereViewModel(
                () => provider,
                store,
                settings,
                "local",
                () => mainVm.Left,
                () => mainVm.Right,
                openFileDirectly: _ => { Interlocked.Increment(ref openedDirect); return Task.CompletedTask; },
                pathExistsAsync: _ => Task.FromResult(true));

            await vm.OpenAsync();
            vm.Query = "app";
            await vm.RefreshResultsAsync(CancellationToken.None);

            _avalonia.OnUiThread(() =>
            {
                var view = new JumpToAnywhereOverlayView { DataContext = vm, Width = 1200, Height = 800 };
                var window = new Window { Content = view, Width = 1200, Height = 800 };
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var queryBox = view.FindControl<TextBox>("JumpQueryBox")!;
                queryBox.Focus();
                Dispatcher.UIThread.RunJobs();

                // OnQueryKeyDown is registered with RoutingStrategies.Tunnel on JumpToAnywhereOverlayView;
                // raise on the overlay root so tunnel routing invokes it (matching real window dispatch).
                var shiftEnter = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, KeyModifiers = KeyModifiers.Shift };
                view.RaiseEvent(shiftEnter);
                Assert.True(shiftEnter.Handled);
                view.DataContext = null;
                window.Close();
                return true;
            });
            await WaitUntilAsync(() => Volatile.Read(ref openedDirect) == 1 && !vm.IsOpen);
            Assert.Equal(1, Volatile.Read(ref openedDirect));
            Assert.False(vm.IsOpen);

            await vm.OpenAsync();
            vm.Query = "app";
            await vm.RefreshResultsAsync(CancellationToken.None);
            _avalonia.OnUiThread(() =>
            {
                var view = new JumpToAnywhereOverlayView { DataContext = vm, Width = 1200, Height = 800 };
                var window = new Window { Content = view, Width = 1200, Height = 800 };
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var ctrlEnter = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, KeyModifiers = KeyModifiers.Control };
                view.RaiseEvent(ctrlEnter);
                Assert.True(ctrlEnter.Handled);
                view.DataContext = null;
                window.Close();
                return true;
            });
            await WaitUntilAsync(() => !vm.IsOpen && string.Equals(mainVm.Right.CurrentPath, "/repo", StringComparison.Ordinal));
            Assert.False(vm.IsOpen);
            Assert.Equal("/repo", mainVm.Right.CurrentPath);

            await vm.OpenAsync();
            vm.Query = "app";
            await vm.RefreshResultsAsync(CancellationToken.None);
            _avalonia.OnUiThread(() =>
            {
                var view = new JumpToAnywhereOverlayView { DataContext = vm, Width = 1200, Height = 800 };
                var window = new Window { Content = view, Width = 1200, Height = 800 };
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var altEnter = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, KeyModifiers = KeyModifiers.Alt };
                view.RaiseEvent(altEnter);
                Assert.True(altEnter.Handled);
                view.DataContext = null;
                window.Close();
                return true;
            });
            await WaitUntilAsync(() => !vm.IsOpen && mainVm.Left.ListingMode == PaneListingMode.InlineSearch);
            Assert.False(vm.IsOpen);
            Assert.Equal(PaneListingMode.InlineSearch, mainVm.Left.ListingMode);
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [Fact]
    public async Task JumpToAnywhere_MultiTokenFrecencyAndInternalOnlyFuzzy_MatchAndHighlightAllTokens()
    {
        var settings = CreateTempSettingsService(out var tempDir);
        var searchRoot = Path.Combine(tempDir, "repo");
        System.IO.Directory.CreateDirectory(searchRoot);
        var programPath = Path.Combine(searchRoot, "Program.cs");
        var otherPath = Path.Combine(searchRoot, "Other.txt");
        File.WriteAllText(programPath, "class Program {}");
        File.WriteAllText(otherPath, "other");

        try
        {
            var dbOpts = new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={Path.Combine(tempDir, "settings.db")}").Options;
            var store = new JumpFrecencyStore(() => new SettingsDbContext(dbOpts));
            store.RecordVisit("local", JumpScopeMode.All, string.Empty, programPath, isDirectory: false);
            store.RecordVisit("local", JumpScopeMode.All, string.Empty, otherPath, isDirectory: false);

            // Multi-token frecency matching (no backend hits).
            var emptyProvider = new JumpStubProvider(indexedAvailable: false, _ => []);
            using var mainVmEmpty = new MainViewModel(emptyProvider, new NoopDisposable(), new PathBarTestHelpers.RecordingDialogService(), settings, null);
            using var vmFrecency = new JumpToAnywhereViewModel(() => emptyProvider, store, settings, "local", () => mainVmEmpty.Left, () => mainVmEmpty.Right);
            await vmFrecency.OpenAsync();
            vmFrecency.SetMode(JumpScopeMode.All);
            vmFrecency.Query = "prog cs";
            await vmFrecency.RefreshResultsAsync(CancellationToken.None);

            var frecencyHit = Assert.Single(vmFrecency.Items);
            Assert.Equal(programPath, frecencyHit.FullPath);
            Assert.Contains(0, frecencyHit.MatchedIndices);
            Assert.Contains(3, frecencyHit.MatchedIndices);
            Assert.Contains(8, frecencyHit.MatchedIndices);
            Assert.Contains(9, frecencyHit.MatchedIndices);

            // Multi-token InternalOnly fuzzy query shape & end-to-end InternalFileWalker match.
            var builtQuery = JumpToAnywhereViewModel.BuildSearchFilesQuery(
                "prog cs",
                [searchRoot],
                searchRoot,
                JumpScopeMode.ThisFolder,
                SearchBackendMode.InternalOnly,
                indexedSearchAvailable: false,
                JumpNoiseFilter.Default);
            Assert.Equal(PatternMatchMode.Fuzzy, builtQuery.MatchMode);
            Assert.Equal(string.Empty, builtQuery.Query);
            Assert.Equal(2, builtQuery.NameTermGroups.Count);

            settings.Current.IndexedSearchBackendMode = (int)SearchBackendMode.InternalOnly;
            var router = new SearchRouter(new InternalFileWalker(), new InternalContentSearcher(), new SearchCapabilityProbe(hostOs: "linux"));
            var localProvider = new RouterBackedStubProvider(router, indexedAvailable: false);
            using var mainVmLocal = new MainViewModel(localProvider, new NoopDisposable(), new PathBarTestHelpers.RecordingDialogService(), settings, null);
            mainVmLocal.Left.NavigateToPath(searchRoot);
            await WaitUntilAsync(() => string.Equals(mainVmLocal.Left.CurrentPath, searchRoot, StringComparison.Ordinal));
            using var vmInternal = new JumpToAnywhereViewModel(() => localProvider, new JumpFrecencyStore(() => new SettingsDbContext(dbOpts)), settings, "other-server", () => mainVmLocal.Left, () => mainVmLocal.Right);
            await vmInternal.OpenAsync();
            vmInternal.SetMode(JumpScopeMode.ThisFolder);
            vmInternal.Query = "prog cs";
            await vmInternal.RefreshResultsAsync(CancellationToken.None);

            var internalHit = Assert.Single(vmInternal.Items, i => i.FullPath == programPath);
            Assert.Contains(0, internalHit.MatchedIndices);
            Assert.Contains(3, internalHit.MatchedIndices);
            Assert.Contains(8, internalHit.MatchedIndices);
            Assert.Contains(9, internalHit.MatchedIndices);
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [Fact]
    public Task PaneViewModel_StartInlineSearchAsync_AppliesDefaultExcludeGlobsAndMaxFileSizeMb() =>
        _avalonia.OnUiThreadAsync(async () =>
        {
            var settings = CreateTempSettingsService(out var tempDir);
            try
            {
                settings.Current.SearchDefaultExcludeGlobs = "dist/**;*.tmp";
                settings.Current.SearchMaxFileSizeMb = 2;

                var recordingProvider = new RecordingSearchProvider();
                using var mainVm = new MainViewModel(recordingProvider, new NoopDisposable(), new PathBarTestHelpers.RecordingDialogService(), settings, null);

                await mainVm.Left.StartInlineSearchAsync(new PaneSearchSpec("/repo", "app", IsContentMode: false));
                Assert.NotNull(recordingProvider.LastFilesQuery);
                Assert.Contains("dist/**", recordingProvider.LastFilesQuery!.ExcludeGlobs);
                Assert.Contains("*.tmp", recordingProvider.LastFilesQuery.ExcludeGlobs);

                await mainVm.Left.StartInlineSearchAsync(new PaneSearchSpec("/repo", "content:needle", IsContentMode: true));
                Assert.NotNull(recordingProvider.LastContentQuery);
                Assert.Contains("dist/**", recordingProvider.LastContentQuery!.ExcludeGlobs);
                Assert.Contains("*.tmp", recordingProvider.LastContentQuery.ExcludeGlobs);
                Assert.Equal(2L * 1024 * 1024, recordingProvider.LastContentQuery.MaxFileSizeBytes);
            }
            finally
            {
                CleanupTempDir(tempDir);
            }
        });

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 2000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
    }

    private sealed class RecordingSearchProvider : IFileProvider
    {
        public SearchFilesQuery? LastFilesQuery { get; private set; }
        public SearchContentQuery? LastContentQuery { get; private set; }

        public Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) => Task.FromResult<IEnumerable<FileOrDirectory>>([]);
        public Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken) =>
            Task.FromResult(new DirectoryListing(fullPath, null, []));
        public Task<TransferResult> TransferFiles(TransferRequest request, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public string GetDefaultPathSync() => "/repo";
        public Task<string> GetDefaultPath() => Task.FromResult("/repo");
        public Task Connect() => Task.CompletedTask;
        public Task<string> CreateDirectory(string parentPath, string name, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> Rename(string sourceFullPath, string newName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DeleteResult> DeleteFiles(DeleteRequest request, IProgress<DeleteProgress>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SearchCapabilities> GetSearchCapabilities(CancellationToken cancellationToken = default) =>
            Task.FromResult(new SearchCapabilities("linux", SearchCapabilityProbe.BuiltInFullTextStatus, SearchCapabilityProbe.BuiltInFullTextStatus));
        public Task<SearchCapabilities> GetSearchCapabilities(SearchProbeOptions options, CancellationToken cancellationToken = default) =>
            GetSearchCapabilities(cancellationToken);

        public async IAsyncEnumerable<SearchFilesBatch> SearchFiles(
            SearchFilesQuery query,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            LastFilesQuery = query;
            await Task.Yield();
            yield return new SearchFilesBatch([], new DomainSearchProgressStats(0, 0, 0, 0, 0, 0, 1, "internal", string.Empty, false, string.Empty, Array.Empty<string>()), IsFinal: true);
        }

        public async IAsyncEnumerable<SearchContentBatch> SearchContent(
            SearchContentQuery query,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            LastContentQuery = query;
            await Task.Yield();
            yield return new SearchContentBatch([], new DomainSearchProgressStats(0, 0, 0, 0, 0, 0, 1, "internal", string.Empty, false, string.Empty, Array.Empty<string>()), IsFinal: true);
        }
    }

    private sealed class RecordingIndexedAdapter(
        string engineName,
        Func<SearchFilesQuery, IReadOnlyList<DomainSearchFileHit>> onSearch) : IIndexedSearchAdapter
    {
        public string EngineName => engineName;
        public bool WasInvoked { get; private set; }
        public SearchFilesQuery? LastQuery { get; private set; }

        public Task<DomainSearchToolStatus> ProbeAsync(SearchProbeOptions options, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DomainSearchToolStatus(engineName, "/mock", "1.0", true, "ready", "ready"));

        public bool CanHandle(SearchFilesQuery query, out string? fallbackReason)
        {
            if (query.MatchMode == PatternMatchMode.Fuzzy)
            {
                fallbackReason = "fuzzy_requires_internal_walker";
                return false;
            }

            fallbackReason = null;
            return true;
        }

        public async IAsyncEnumerable<SearchFilesBatch> SearchAsync(
            SearchFilesQuery query,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            WasInvoked = true;
            LastQuery = query;
            await Task.Yield();
            var hits = onSearch(query);
            yield return new SearchFilesBatch(
                hits,
                new DomainSearchProgressStats(hits.Count, hits.Count, 0, 0, 0, 0, 1, engineName, string.Empty, false, string.Empty, Array.Empty<string>()),
                IsFinal: true);
        }
    }

    private sealed class RouterBackedStubProvider(SearchRouter router, bool indexedAvailable) : IFileProvider
    {
        public Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) => Task.FromResult<IEnumerable<FileOrDirectory>>([]);
        public Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken) =>
            Task.FromResult(new DirectoryListing(fullPath, null, []));
        public Task<TransferResult> TransferFiles(TransferRequest request, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public string GetDefaultPathSync() => "/repo";
        public Task<string> GetDefaultPath() => Task.FromResult("/repo");
        public Task Connect() => Task.CompletedTask;
        public Task<string> CreateDirectory(string parentPath, string name, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> Rename(string sourceFullPath, string newName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DeleteResult> DeleteFiles(DeleteRequest request, IProgress<DeleteProgress>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SearchCapabilities> GetSearchCapabilities(CancellationToken cancellationToken = default) =>
            Task.FromResult(new SearchCapabilities(
                "linux",
                new DomainSearchToolStatus("mock-indexer", "/mock", "1.0", indexedAvailable, indexedAvailable ? "ready" : "not_installed", "status"),
                SearchCapabilityProbe.BuiltInFullTextStatus));
        public Task<SearchCapabilities> GetSearchCapabilities(SearchProbeOptions options, CancellationToken cancellationToken = default) =>
            GetSearchCapabilities(cancellationToken);
        public IAsyncEnumerable<SearchFilesBatch> SearchFiles(SearchFilesQuery query, CancellationToken cancellationToken = default) =>
            router.SearchFiles(query, cancellationToken);
    }

    private static SettingsService CreateTempSettingsService(out string tempDir)
    {
        tempDir = Path.Combine(Path.GetTempPath(), $"cc-jump-test-{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "settings.db");
        var dbOpts = new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options;
        var settings = new SettingsService(() => new SettingsDbContext(dbOpts));
        settings.Load();
        return settings;
    }

    private static void CleanupTempDir(string tempDir)
    {
        try
        {
            if (System.IO.Directory.Exists(tempDir))
            {
                System.IO.Directory.Delete(tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    private sealed class JumpStubProvider(
        bool indexedAvailable,
        Func<SearchFilesQuery, IReadOnlyList<DomainSearchFileHit>> onSearch,
        IReadOnlyDictionary<string, IReadOnlyList<FileOrDirectory>>? listings = null,
        string hostOs = "linux",
        Task? capabilitiesGate = null) : IFileProvider
    {
        public Task? CapabilitiesGate { get; set; } = capabilitiesGate;
        public Action? OnCapabilitiesEntered { get; set; }

        public Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) =>
            Task.FromResult<IEnumerable<FileOrDirectory>>(
                listings is not null && listings.TryGetValue(fullPath, out var entries) ? entries : []);
        public Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken) =>
            listings is not null && listings.TryGetValue(fullPath, out var entries)
                ? Task.FromResult(new DirectoryListing(fullPath, null, entries))
                : Task.FromResult(new DirectoryListing(fullPath, null, []));
        public Task<TransferResult> TransferFiles(TransferRequest request, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public string GetDefaultPathSync() => "/repo";
        public Task<string> GetDefaultPath() => Task.FromResult("/repo");
        public Task Connect() => Task.CompletedTask;
        public Task<string> CreateDirectory(string parentPath, string name, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> Rename(string sourceFullPath, string newName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DeleteResult> DeleteFiles(DeleteRequest request, IProgress<DeleteProgress>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public async Task<SearchCapabilities> GetSearchCapabilities(CancellationToken cancellationToken = default)
        {
            OnCapabilitiesEntered?.Invoke();
            if (CapabilitiesGate is { } gate)
            {
                await gate.ConfigureAwait(false);
            }

            return new SearchCapabilities(
                hostOs,
                new DomainSearchToolStatus("plocate", "/usr/bin/plocate", "1.1", indexedAvailable, indexedAvailable ? "ready" : "not_installed", "status"),
                SearchCapabilityProbe.BuiltInFullTextStatus);
        }
        public Task<SearchCapabilities> GetSearchCapabilities(SearchProbeOptions options, CancellationToken cancellationToken = default) =>
            GetSearchCapabilities(cancellationToken);

        public async IAsyncEnumerable<SearchFilesBatch> SearchFiles(
            SearchFilesQuery query,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            var hits = onSearch(query);
            yield return new SearchFilesBatch(
                hits,
                new DomainSearchProgressStats(hits.Count, hits.Count, 0, 0, 0, 0, 1, indexedAvailable ? "plocate" : "internal", string.Empty, false, string.Empty, Array.Empty<string>()),
                IsFinal: true);
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose() { }
    }

    [Fact]
    public void JumpToAnywhere_TryMatchQueryTokens_SupportsGlobWildcards()
    {
        Assert.True(JumpToAnywhereViewModel.TryMatchQueryTokens(["*.cs"], "Program.cs", "/repo/Program.cs", out var delta, out var indices));
        Assert.Equal(200, delta);
        Assert.Empty(indices);

        Assert.True(JumpToAnywhereViewModel.TryMatchQueryTokens(["*.CS"], "Program.cs", "/repo/Program.cs", out _, out _));
        Assert.False(JumpToAnywhereViewModel.TryMatchQueryTokens(["*.cs"], "Program.txt", "/repo/Program.txt", out _, out _));
        Assert.True(JumpToAnywhereViewModel.TryMatchQueryTokens(["foo?.txt"], "foo1.txt", "/repo/foo1.txt", out _, out _));
        Assert.False(JumpToAnywhereViewModel.TryMatchQueryTokens(["foo?.txt"], "foo12.txt", "/repo/foo12.txt", out _, out _));
    }

    [Fact]
    public async Task JumpToAnywhere_OpenAsync_RechecksGenerationBeforeOpening_AndDefersRecordVisitUntilOpened()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"cc-jump-defer-{Guid.NewGuid():N}.db");
        try
        {
            var dbOpts = new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options;
            var settingsService = new SettingsService(() => new SettingsDbContext(dbOpts));
            settingsService.Load();
            var frecencyStore = new JumpFrecencyStore(() => new SettingsDbContext(dbOpts));

            var appEntry = new FileOrDirectory { Name = "app.txt", FullPath = "/repo/app.txt", File = new PlainFile { SizeBytes = 10 } };
            var provider = new JumpStubProvider(
                indexedAvailable: false,
                onSearch: _ => [new DomainSearchFileHit(appEntry, 100, [0])],
                listings: new Dictionary<string, IReadOnlyList<FileOrDirectory>>
                {
                    ["/repo"] = [appEntry],
                });

            using var main = new MainViewModel(provider, new NoopDisposable(), new PathBarTestHelpers.RecordingDialogService(), settingsService, themeCatalog: null);
            await main.Left.NavigateAndSelectWithoutStealingFocusAsync("/repo", string.Empty, null);
            var openShouldSucceed = false;
            var vm = new JumpToAnywhereViewModel(
                () => provider,
                frecencyStore,
                settingsService,
                serverKey: "local",
                () => main.Left,
                () => main.Right,
                openFileDirectly: _ => Task.CompletedTask,
                pathExistsAsync: p => Task.FromResult(p == "/repo/app.txt"),
                tryOpenFileDirectly: _ => Task.FromResult(openShouldSucceed));

            // Deterministically supersede OpenAsync via Close() while the UI thread is busy,
            // before the initial RunOnUiThreadAsync body can set IsOpen = true.
            var beforeOpenCalled = false;
            vm.BeforeOpen += (_, _) => beforeOpenCalled = true;
            var releaseUi = new ManualResetEventSlim(false);
            var uiBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var uiBlocker = _avalonia.OnUiThreadAsync(() =>
            {
                uiBlocked.TrySetResult();
                releaseUi.Wait(TimeSpan.FromSeconds(5));
                Dispatcher.UIThread.RunJobs();
                return Task.CompletedTask;
            });
            var openTask = Task.CompletedTask;
            try
            {
                await uiBlocked.Task.WaitAsync(TimeSpan.FromSeconds(5));

                openTask = vm.OpenAsync(main.Left);
                Assert.False(openTask.IsCompleted);
                vm.Close();
            }
            finally
            {
                releaseUi.Set();
            }

            await Task.WhenAll(uiBlocker, openTask);
            Assert.False(beforeOpenCalled);
            Assert.False(vm.IsOpen);

            // Reopen normally and verify openFileDirectly defers RecordVisit until opened == true.
            await vm.OpenAsync(main.Left);
            var recordedScope = vm.ScopeMode;
            vm.Query = "app";
            await vm.RefreshResultsAsync(CancellationToken.None);
            Assert.NotEmpty(vm.Items);

            openShouldSucceed = false;
            await vm.ActivateSelectedAsync(inOppositePane: false, openFileDirectly: true);
            Assert.Empty(frecencyStore.GetEntries("local", recordedScope, "/repo", limit: 10));
            Assert.True(vm.IsOpen);

            openShouldSucceed = true;
            await vm.ActivateSelectedAsync(inOppositePane: false, openFileDirectly: true);
            var recorded = frecencyStore.GetEntries("local", recordedScope, "/repo", limit: 10);
            Assert.Single(recorded);
            Assert.Equal("/repo/app.txt", recorded[0].TargetPath);
            Assert.False(vm.IsOpen);
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { if (File.Exists(dbPath + suffix)) File.Delete(dbPath + suffix); } catch { }
            }
        }
    }

    [Fact]
    public async Task JumpToAnywhere_StaleBackgroundClose_DoesNotClobberNewerOpen()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"cc-jump-stale-close-{Guid.NewGuid():N}.db");
        try
        {
            var dbOpts = new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options;
            var settingsService = new SettingsService(() => new SettingsDbContext(dbOpts));
            settingsService.Load();
            var frecencyStore = new JumpFrecencyStore(() => new SettingsDbContext(dbOpts));

            var provider = new InMemoryFileProvider();
            using var main = new MainViewModel(provider, new NoopDisposable(), new PathBarTestHelpers.RecordingDialogService(), settingsService, themeCatalog: null, alreadyConnected: true);
            var vm = new JumpToAnywhereViewModel(
                () => provider,
                frecencyStore,
                settingsService,
                serverKey: "local",
                () => main.Left,
                () => main.Right);

            var uiBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var closeQueued = new ManualResetEventSlim(false);
            Task openTask = Task.CompletedTask;
            var isOpenAfterStaleClose = false;
            var uiBlocker = _avalonia.OnUiThreadAsync(() =>
            {
                uiBlocked.TrySetResult();
                closeQueued.Wait(TimeSpan.FromSeconds(5));
                openTask = vm.OpenAsync(main.Left);
                Dispatcher.UIThread.RunJobs();
                isOpenAfterStaleClose = vm.IsOpen;
                return Task.CompletedTask;
            });

            try
            {
                await uiBlocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
                vm.Close();
            }
            finally
            {
                closeQueued.Set();
            }

            await uiBlocker;
            await openTask;
            Assert.True(isOpenAfterStaleClose);
            Assert.True(vm.IsOpen);
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { if (File.Exists(dbPath + suffix)) File.Delete(dbPath + suffix); } catch { }
            }
        }
    }
}
