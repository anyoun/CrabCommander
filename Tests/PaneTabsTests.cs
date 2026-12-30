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
using System.Reactive.Disposables;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CrabCommander.Common;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Commands;
using CrabCommander.UI.ViewModels;
using Google.Protobuf.WellKnownTypes;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// ViewModel and session-restore tests for pane tabs, ordering, per-tab filters, fallback paths,
/// and per-server persistence across <see cref="MainViewModel"/> lifecycles.
/// </summary>
[Collection(HeadlessAvaloniaCollection.Name)]
public class PaneTabsTests : IDisposable
{
    private readonly HeadlessAvaloniaFixture _avalonia;
    private readonly string _root;
    private readonly string _dbPath;

    public PaneTabsTests(HeadlessAvaloniaFixture avalonia)
    {
        _avalonia = avalonia;
        _root = Path.Combine(Path.GetTempPath(), $"CrabCommander.PaneTabs.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(_root, "settings.db");
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(_root, true); } catch (IOException) { }
    }

    private SettingsService CreateSettingsService()
    {
        var service = new SettingsService(() => new SettingsDbContext(
            new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={_dbPath}").Options));
        service.Load();
        return service;
    }

    private static FakeFileProvider CreateTreeProvider()
    {
        var now = Timestamp.FromDateTime(new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc));
        FileOrDirectory Dir(string fullPath, string name) => new()
        {
            Name = name,
            FullPath = fullPath,
            LastWriteTime = now,
            Directory = new CrabCommander.Directory(),
        };
        FileOrDirectory FileEntry(string fullPath, string name) => new()
        {
            Name = name,
            FullPath = fullPath,
            LastWriteTime = now,
            File = new PlainFile { SizeBytes = 100 },
        };

        return new FakeFileProvider([
            Dir("/alpha", "alpha"),
            Dir("/beta", "beta"),
            Dir("/gamma", "gamma"),
            FileEntry("/alpha/one.txt", "one.txt"),
            FileEntry("/alpha/two.log", "two.log"),
            FileEntry("/beta/three.txt", "three.txt"),
            FileEntry("/gamma/four.txt", "four.txt"),
        ]);
    }

    private static void WaitUntil(Func<bool> condition, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition())
            {
                return;
            }

            Thread.Sleep(10);
        }

        Dispatcher.UIThread.RunJobs();
        Assert.True(condition(), $"Condition was not met within {timeoutMs}ms.");
    }

    private void RunOnUi(Action action) => _avalonia.OnUiThread(() =>
    {
        action();
        return true;
    });

    [Fact]
    public void OpeningNewTab_DuplicatesCurrentPathAndMakesNewTabActive()
    {
        RunOnUi(() =>
        {
            using var vm = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), null, null);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            var initial = vm.Left.ActiveTab;
            vm.Left.OpenNewTab("/alpha");
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/alpha");

            var duplicate = vm.Left.OpenNewTab();
            WaitUntil(() => !vm.Left.IsLoading);

            Assert.Equal(3, vm.Left.Tabs.Count);
            Assert.Same(duplicate, vm.Left.ActiveTab);
            Assert.Equal("/alpha", duplicate.Path);
            Assert.Equal("alpha", duplicate.Title);
            Assert.False(initial.IsActive);
            Assert.False(vm.Left.Tabs[1].IsActive);
            Assert.True(vm.Left.Tabs[2].IsActive);
            Assert.All(vm.Left.Tabs, t => Assert.True(t.CanClose));
        });
    }

    [Fact]
    public void ClosingActiveTab_SelectsNeighborAndNeverClosesLastRemainingTab()
    {
        RunOnUi(() =>
        {
            using var vm = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), null, null);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            var first = vm.Left.ActiveTab;
            var second = vm.Left.OpenNewTab("/alpha");
            var third = vm.Left.OpenNewTab("/beta");
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/beta");

            // Closing the rightmost active tab selects its left neighbor (/alpha).
            Assert.True(vm.Left.CloseActiveTab());
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/alpha");
            Assert.Equal([first, second], vm.Left.Tabs);
            Assert.Same(second, vm.Left.ActiveTab);

            // Closing the remaining active tab selects the first tab (/foo/bar).
            Assert.True(vm.Left.CloseTab(second));
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/foo/bar");
            var single = Assert.Single(vm.Left.Tabs);
            Assert.Same(first, single);
            Assert.False(single.CanClose);
            Assert.False(vm.Left.CanCloseActiveTab);

            // Attempting to close the last remaining tab is refused.
            Assert.False(vm.Left.CloseActiveTab());
            Assert.Single(vm.Left.Tabs);
        });
    }

    [Fact]
    public void SwitchingTabs_NavigatesToSelectedTabPathAndPreservesPerTabFilter()
    {
        RunOnUi(() =>
        {
            using var vm = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), null, null);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            var tabAlpha = vm.Left.OpenNewTab("/alpha");
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/alpha");
            Assert.True(vm.Left.HandleText("one"));
            Assert.Equal(["one.txt"], vm.Left.Files.Select(f => f.Name));

            var tabBeta = vm.Left.OpenNewTab("/beta");
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/beta");
            Assert.False(vm.Left.HasFilter);

            // Switching back to tabAlpha restores both /alpha and its "one" filter.
            vm.Left.SelectTab(tabAlpha);
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/alpha");
            Assert.Equal("one", vm.Left.Filter);
            Assert.Equal(["one.txt"], vm.Left.Files.Select(f => f.Name));
            Assert.Same(tabAlpha, vm.Left.ActiveTab);
            Assert.NotSame(tabBeta, vm.Left.ActiveTab);
        });
    }

    [Fact]
    public void ReorderingTabs_UpdatesOrderAndPersistsNewOrdering()
    {
        RunOnUi(() =>
        {
            var settings = CreateSettingsService();
            using (var vm = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), settings, null, ServerScopeKey.Mock))
            {
                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

                vm.Left.OpenNewTab("/alpha");
                vm.Left.OpenNewTab("/beta");
                WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/beta");

                Assert.Equal(["/foo/bar", "/alpha", "/beta"], vm.Left.Tabs.Select(t => t.Path));
                Assert.True(vm.Left.MoveActiveTabLeft());
                Assert.Equal(["/foo/bar", "/beta", "/alpha"], vm.Left.Tabs.Select(t => t.Path));
                Assert.Equal(1, vm.Left.ActiveTabIndex);

                vm.SaveTabSession();
            }

            using var reopened = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), CreateSettingsService(), null, ServerScopeKey.Mock);
            WaitUntil(() => !reopened.IsLoading && !reopened.Left.IsLoading && !reopened.Right.IsLoading);

            Assert.Equal(["/foo/bar", "/beta", "/alpha"], reopened.Left.Tabs.Select(t => t.Path));
            Assert.Equal("/beta", reopened.Left.ActiveTab.Path);
            Assert.Equal(1, reopened.Left.ActiveTabIndex);
        });
    }

    [Fact]
    public void ClosingAndReopeningMainViewModel_RestoresTabsOrderActiveTabAndFocusedPane()
    {
        RunOnUi(() =>
        {
            var settings = CreateSettingsService();
            using (var vm = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), settings, null, ServerScopeKey.Local))
            {
                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

                var leftFirst = vm.Left.ActiveTab;
                vm.Left.OpenNewTab("/alpha");
                vm.Left.OpenNewTab("/beta");
                WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/beta");
                vm.Left.SelectTab(leftFirst);
                WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/foo/bar");

                vm.Right.OpenNewTab("/gamma");
                WaitUntil(() => !vm.Right.IsLoading && vm.Right.CurrentPath == "/gamma");
                vm.Right.HasFocus = true;

                // Dispose synchronously flushes the current tab session.
            }

            using var restored = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), CreateSettingsService(), null, ServerScopeKey.Local);
            WaitUntil(() => !restored.IsLoading && !restored.Left.IsLoading && !restored.Right.IsLoading);

            Assert.Equal(["/foo/bar", "/alpha", "/beta"], restored.Left.Tabs.Select(t => t.Path));
            Assert.Equal("/foo/bar", restored.Left.ActiveTab.Path);
            Assert.Equal(["/foo/bar", "/gamma"], restored.Right.Tabs.Select(t => t.Path));
            Assert.Equal("/gamma", restored.Right.ActiveTab.Path);
            Assert.False(restored.LastFocusedPaneIsLeft);
        });
    }

    [Fact]
    public void DifferentServers_RestoreIndependentTabSessions()
    {
        RunOnUi(() =>
        {
            var serverA = ServerScopeKey.ForRemote("alpha.example.com", 22, "neo");
            var serverB = ServerScopeKey.ForRemote("beta.example.com", 2222, "neo");

            using (var vmLocal = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), CreateSettingsService(), null, ServerScopeKey.Local))
            {
                WaitUntil(() => !vmLocal.IsLoading && !vmLocal.Left.IsLoading);
                vmLocal.Left.OpenNewTab("/alpha");
                WaitUntil(() => !vmLocal.Left.IsLoading);
            }

            using (var vmA = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), CreateSettingsService(), null, serverA))
            {
                WaitUntil(() => !vmA.IsLoading && !vmA.Left.IsLoading);
                vmA.Left.OpenNewTab("/beta");
                vmA.Right.OpenNewTab("/gamma");
                WaitUntil(() => !vmA.Left.IsLoading && !vmA.Right.IsLoading);
            }

            using (var vmB = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), CreateSettingsService(), null, serverB))
            {
                WaitUntil(() => !vmB.IsLoading && !vmB.Left.IsLoading);
                vmB.Left.OpenNewTab("/gamma");
                WaitUntil(() => !vmB.Left.IsLoading);
            }

            using var restoredLocal = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), CreateSettingsService(), null, ServerScopeKey.Local);
            using var restoredA = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), CreateSettingsService(), null, serverA);
            using var restoredB = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), CreateSettingsService(), null, serverB);
            WaitUntil(() =>
                !restoredLocal.Left.IsLoading &&
                !restoredA.Left.IsLoading && !restoredA.Right.IsLoading &&
                !restoredB.Left.IsLoading);

            Assert.Equal(["/foo/bar", "/alpha"], restoredLocal.Left.Tabs.Select(t => t.Path));
            Assert.Equal(["/foo/bar", "/beta"], restoredA.Left.Tabs.Select(t => t.Path));
            Assert.Equal(["/foo/bar", "/gamma"], restoredA.Right.Tabs.Select(t => t.Path));
            Assert.Equal(["/foo/bar", "/gamma"], restoredB.Left.Tabs.Select(t => t.Path));
            Assert.Equal(["/foo/bar"], restoredB.Right.Tabs.Select(t => t.Path));
        });
    }

    [Fact]
    public void RestoringDeletedDirectoryTab_FallsBackToProviderDefaultPath()
    {
        RunOnUi(() =>
        {
            var settings = CreateSettingsService();
            var store = new TabSessionStore(settings.DbContextFactory);
            store.Save(ServerScopeKey.Local, new SavedPaneTabs(
                [new SavedTab("/deleted-dir", IsActive: true)],
                [new SavedTab("/alpha", IsActive: true)],
                LeftIsFocused: true));

            var provider = new MissingDirectoryProvider();
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), settings, null, ServerScopeKey.Local);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            Assert.False(vm.Left.HasError);
            Assert.Equal("/foo/bar", vm.Left.CurrentPath);
            Assert.Equal("/foo/bar", vm.Left.ActiveTab.Path);
            Assert.Equal("/alpha", vm.Right.CurrentPath);
        });
    }

    [Fact]
    public void FailedServerConnection_DoesNotOverwriteSavedTabs()
    {
        RunOnUi(() =>
        {
            var settings = CreateSettingsService();
            var store = new TabSessionStore(settings.DbContextFactory);
            var expected = new SavedPaneTabs(
                [new SavedTab("/alpha", IsActive: true)],
                [new SavedTab("/beta", IsActive: true)],
                LeftIsFocused: true);
            store.Save(ServerScopeKey.Local, expected);

            using (var vm = new MainViewModel(new FailingConnectProvider(), Disposable.Empty, new DialogService(), settings, null, ServerScopeKey.Local))
            {
                WaitUntil(() => !vm.IsLoading && vm.Left.HasError && vm.Right.HasError);
            }

            var actual = store.Load(ServerScopeKey.Local);
            Assert.NotNull(actual);
            Assert.Equal(expected.LeftIsFocused, actual!.LeftIsFocused);
            Assert.Equal(expected.Left, actual.Left);
            Assert.Equal(expected.Right, actual.Right);
        });
    }

    [Fact]
    public void StaleAsyncNavigation_DoesNotOverwriteNewerActiveTabListing()
    {
        RunOnUi(() =>
        {
            var alphaTcs = new TaskCompletionSource<IEnumerable<FileOrDirectory>>();
            var now = Timestamp.FromDateTime(new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc));
            var provider = new DelayedDirectoryProvider("/alpha", alphaTcs.Task, [
                new FileOrDirectory { Name = "beta", FullPath = "/beta", LastWriteTime = now, Directory = new CrabCommander.Directory() },
                new FileOrDirectory { Name = "fresh.txt", FullPath = "/beta/fresh.txt", LastWriteTime = now, File = new PlainFile { SizeBytes = 10 } },
            ]);

            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            var tabAlpha = vm.Left.OpenNewTab("/alpha");
            Assert.True(vm.Left.IsLoading);

            // Switch to /beta before /alpha's directory read completes.
            var tabBeta = vm.Left.OpenNewTab("/beta");
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/beta");

            // Now resolve /alpha's delayed read with stale entries.
            alphaTcs.SetResult([
                new FileOrDirectory { Name = "stale.txt", FullPath = "/alpha/stale.txt", LastWriteTime = now, File = new PlainFile { SizeBytes = 99 } },
            ]);
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(30);
            Dispatcher.UIThread.RunJobs();

            Assert.Same(tabBeta, vm.Left.ActiveTab);
            Assert.NotSame(tabAlpha, vm.Left.ActiveTab);
            Assert.Equal("/beta", vm.Left.CurrentPath);
            Assert.Contains(vm.Left.Files, f => f.Name == "fresh.txt");
            Assert.DoesNotContain(vm.Left.Files, f => f.Name == "stale.txt");
        });
    }

    [Fact]
    public void SwitchingActiveTab_AutoSavesNewActiveTabViaDebounceWithoutExplicitFlush()
    {
        RunOnUi(() =>
        {
            var settings = CreateSettingsService();
            var store = new TabSessionStore(settings.DbContextFactory);
            using var vm = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), settings, null, ServerScopeKey.Local);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            vm.Left.OpenNewTab("/alpha");
            vm.Left.OpenNewTab("/beta");
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/beta");

            // Wait for the 300ms debounce timer to persist the initial 3-tab state (tab 2 active).
            WaitUntil(() =>
            {
                var initialSaved = store.Load(ServerScopeKey.Local);
                return initialSaved is not null
                    && initialSaved.Left.Count == 3
                    && initialSaved.Left[2].IsActive;
            });

            // Switch to the middle tab without calling SaveTabSession() or Dispose().
            vm.Left.SelectTab(vm.Left.Tabs[1]);
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/alpha");

            WaitUntil(() =>
            {
                var updated = store.Load(ServerScopeKey.Local);
                return updated is not null
                    && updated.Left.Count == 3
                    && !updated.Left[0].IsActive
                    && updated.Left[1].IsActive
                    && !updated.Left[2].IsActive;
            });

            var finalSaved = store.Load(ServerScopeKey.Local);
            Assert.NotNull(finalSaved);
            Assert.Equal([false, true, false], finalSaved!.Left.Select(t => t.IsActive));
        });
    }

    [Fact]
    public void DuplicatePathTabs_RestoreExactActiveTabIndex()
    {
        RunOnUi(() =>
        {
            var settings = CreateSettingsService();
            using (var vm = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), settings, null, ServerScopeKey.Local))
            {
                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

                vm.Left.OpenNewTab("/alpha");
                vm.Left.OpenNewTab("/alpha");
                vm.Left.OpenNewTab("/alpha");
                WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/alpha");

                // All 3 duplicate tabs plus initial tab: close initial so all 3 share "/alpha", then activate middle tab.
                Assert.True(vm.Left.CloseTab(vm.Left.Tabs[0]));
                Assert.Equal(3, vm.Left.Tabs.Count);
                vm.Left.SelectTab(vm.Left.Tabs[1]);
                WaitUntil(() => !vm.Left.IsLoading && vm.Left.ActiveTabIndex == 1);
            }

            using var restored = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), CreateSettingsService(), null, ServerScopeKey.Local);
            WaitUntil(() => !restored.IsLoading && !restored.Left.IsLoading && !restored.Right.IsLoading);

            Assert.Equal(["/alpha", "/alpha", "/alpha"], restored.Left.Tabs.Select(t => t.Path));
            Assert.Equal(1, restored.Left.ActiveTabIndex);
            Assert.Same(restored.Left.Tabs[1], restored.Left.ActiveTab);
            Assert.Equal([false, true, false], restored.Left.Tabs.Select(t => t.IsActive));
        });
    }

    [Fact]
    public void TabCommands_AreRegisteredInCommandRegistryWithExpectedGestures()
    {
        using var vm = new MainViewModel(new FakeFileProvider([]), Disposable.Empty, new DialogService(), null, null);

        Assert.Same(vm.NewTabCommand, vm.Commands.Get(CommandIds.NewTab).Command);
        Assert.Same(vm.CloseTabCommand, vm.Commands.Get(CommandIds.CloseTab).Command);
        Assert.Same(vm.NextTabCommand, vm.Commands.Get(CommandIds.NextTab).Command);
        Assert.Same(vm.PreviousTabCommand, vm.Commands.Get(CommandIds.PreviousTab).Command);
        Assert.Same(vm.MoveTabLeftCommand, vm.Commands.Get(CommandIds.MoveTabLeft).Command);
        Assert.Same(vm.MoveTabRightCommand, vm.Commands.Get(CommandIds.MoveTabRight).Command);

        Assert.Equal(CommandGestures.NewTab, vm.Commands.Get(CommandIds.NewTab).Gesture);
        Assert.Equal(CommandGestures.CloseTab, vm.Commands.Get(CommandIds.CloseTab).Gesture);
    }

    private sealed class MissingDirectoryProvider : FakeFileProvider
    {
        public MissingDirectoryProvider() : base([]) { }

        public override Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath)
        {
            if (fullPath == "/deleted-dir")
            {
                return Task.FromException<IEnumerable<FileOrDirectory>>(new DirectoryNotFoundException("gone"));
            }

            return base.GetFiles(fullPath);
        }
    }

    private sealed class DelayedDirectoryProvider(
        string delayedPath,
        Task<IEnumerable<FileOrDirectory>> delayedTask,
        IEnumerable<FileOrDirectory> entries) : FakeFileProvider(entries)
    {
        public override Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) =>
            fullPath == delayedPath ? delayedTask : base.GetFiles(fullPath);
    }

    private sealed class FailingConnectProvider : FakeFileProvider
    {
        public FailingConnectProvider() : base([]) { }

        public override Task Connect() =>
            Task.FromException(new StartupException("unreachable"));
    }
}
