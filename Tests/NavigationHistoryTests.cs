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
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.Common.Search;
using CrabCommander.UI.Models;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Google.Protobuf.WellKnownTypes;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// Unit and headless UI tests for per-tab backward/forward navigation history, history dropdown
/// jumps, <c>Alt+Left</c>/<c>Alt+Right</c> keybindings, and focus preservation on the file list.
/// </summary>
[Collection(HeadlessAvaloniaCollection.Name)]
public class NavigationHistoryTests
{
    private readonly HeadlessAvaloniaFixture _avalonia;

    public NavigationHistoryTests(HeadlessAvaloniaFixture avalonia) => _avalonia = avalonia;

    [Fact]
    public void TabHistory_DeduplicatesConsecutiveVisits_TruncatesForward_AndCapsLength()
    {
        var tab = new PaneTabViewModel("/start", _ => { }, _ => { });
        Assert.False(tab.CanGoBack);
        Assert.False(tab.CanGoForward);
        Assert.Equal(1, tab.HistoryCount);

        // Consecutive equal visit is ignored.
        tab.RecordVisit("/start");
        Assert.Equal(1, tab.HistoryCount);

        tab.RecordVisit("/a");
        tab.RecordVisit("/b");
        Assert.True(tab.CanGoBack);
        Assert.False(tab.CanGoForward);
        Assert.Equal("/a", tab.BackTargetPath);

        Assert.True(tab.TryStepBack(out var backIndex, out var backPath));
        Assert.Equal("/a", backPath);
        tab.CommitHistoryIndex(backIndex);
        Assert.True(tab.CanGoBack);
        Assert.True(tab.CanGoForward);
        Assert.Equal("/b", tab.ForwardTargetPath);

        // Navigating to a new path drops /b from the forward stack.
        tab.RecordVisit("/c");
        Assert.False(tab.CanGoForward);
        Assert.Equal(new[] { "/c", "/a", "/start" }, tab.GetHistorySnapshot().Select(h => h.Path).ToArray());

        // Capped at MaxHistoryEntries.
        for (var i = 0; i < PaneTabViewModel.MaxHistoryEntries + 15; i++)
        {
            tab.RecordVisit($"/dir/{i}");
        }

        Assert.Equal(PaneTabViewModel.MaxHistoryEntries, tab.HistoryCount);
    }

    [Fact]
    public void PaneNavigation_BackForwardAndIndependentPerTabStacks_WorkViaButtonsAndShortcuts()
    {
        var provider = CreateTreeProvider();
        var (canBackInitial, afterNavigateBack, afterForward, leftTab1Back, leftTab2Back,
            cfwFocusedAfterClick, pathAfterJump) = _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 1000, Height = 560 };
            view.Show();

            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == "/foo/bar");
            var leftPaneView = FindPane(view, "LeftPane");
            var leftList = FindFilesView(leftPaneView);
            leftList.Focus();
            Dispatcher.UIThread.RunJobs();

            var backInitial = vm.Left.CanGoBack;

            // Visit /alpha then /alpha/sub
            vm.Left.NavigateToPath("/alpha");
            WaitUntil(() => vm.Left.CurrentPath == "/alpha" && !vm.Left.IsLoading);
            vm.Left.NavigateToPath("/alpha/sub");
            WaitUntil(() => vm.Left.CurrentPath == "/alpha/sub" && !vm.Left.IsLoading);

            // Click the Back button in NavigationBar -> returns to /alpha without stealing focus from CFW.
            var backButton = leftPaneView.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "BackButton");
            var backCenter = CenterInWindow(backButton, view);
            view.MouseDown(backCenter, MouseButton.Left);
            view.MouseUp(backCenter, MouseButton.Left);
            WaitUntil(() => vm.Left.CurrentPath == "/alpha" && !vm.Left.IsLoading);
            var backPathSeen = vm.Left.CurrentPath;
            var focusedAfterBtn = leftList.IsFocused;

            // Alt+Right -> goes forward to /alpha/sub.
            view.KeyPress(Key.Right, RawInputModifiers.Alt, PhysicalKey.ArrowRight, null);
            WaitUntil(() => vm.Left.CurrentPath == "/alpha/sub" && !vm.Left.IsLoading);
            var forwardPathSeen = vm.Left.CurrentPath;

            // Open a second tab: new tab starts with its own clean back state, while tab 1 keeps its history.
            vm.Left.OpenNewTab("/beta");
            WaitUntil(() => vm.Left.CurrentPath == "/beta" && !vm.Left.IsLoading);
            var tab2Back = vm.Left.CanGoBack;

            vm.Left.SelectTab(vm.Left.Tabs[0]);
            WaitUntil(() => vm.Left.CurrentPath == "/alpha/sub" && !vm.Left.IsLoading);
            var tab1Back = vm.Left.CanGoBack;

            // Jump straight to index 0 (/foo/bar) via history item command.
            var oldestItem = vm.Left.HistoryItems.Last();
            oldestItem.JumpCommand.Execute(null);
            WaitUntil(() => vm.Left.CurrentPath == "/foo/bar" && !vm.Left.IsLoading);

            var jumpedPath = vm.Left.CurrentPath;
            view.Close();
            return (backInitial, backPathSeen, forwardPathSeen, tab1Back, tab2Back, focusedAfterBtn, jumpedPath);
        });

        Assert.False(canBackInitial);
        Assert.Equal("/alpha", afterNavigateBack);
        Assert.Equal("/alpha/sub", afterForward);
        Assert.True(leftTab1Back);
        Assert.False(leftTab2Back);
        Assert.True(cfwFocusedAfterClick);
        Assert.Equal("/foo/bar", pathAfterJump);
    }

    [Fact]
    public void FailedBackNavigation_DoesNotAdvanceHistoryIndex()
    {
        var failAlpha = true;
        var provider = new ConditionalFailProvider(() => failAlpha);

        var (pathAfterFail, historyIndexAfterFail, canStillGoBack) = _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 540 };
            view.Show();

            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == "/foo/bar");
            vm.Left.SetListing("/alpha", []);
            vm.Left.SetListing("/beta", []);
            Assert.Equal(2, vm.Left.ActiveTab.HistoryIndex);

            vm.Left.GoBack(); // tries /alpha, which fails!
            WaitUntil(() => vm.Left.HasError);

            var seen = (vm.Left.CurrentPath, vm.Left.ActiveTab.HistoryIndex, vm.Left.CanGoBack);
            view.Close();
            return seen;
        });

        Assert.Equal("/beta", pathAfterFail);
        Assert.Equal(2, historyIndexAfterFail);
        Assert.True(canStillGoBack);
    }

    [Fact]
    public void TabHistory_DirectoryAndSearchEntries_PreserveCachedSnapshotAndTitleOnBackForwardAndRewrite()
    {
        var tab = new PaneTabViewModel("/workspace", _ => { }, _ => { });
        Assert.Equal("workspace", tab.Title);
        Assert.IsType<DirectoryHistoryEntry>(tab.CurrentHistoryEntry);

        var fileEntry = new FileOrDirectory
        {
            Name = "Program.cs",
            FullPath = "/workspace/src/Program.cs",
            File = new PlainFile { SizeBytes = 128 },
        };
        var spec1 = new PaneSearchSpec("/workspace", "*.cs", IsContentMode: false);
        var snapshot1 = new PaneSearchSnapshot(
            spec1,
            [new SearchResultSnapshotItem(fileEntry, "src/", 0, [], IsExpanded: true, RankScore: 10, [])],
            Stats: null);
        var snapshot2 = snapshot1 with
        {
            Stats = new CrabCommander.Common.Search.SearchProgressStats(12, 1, 0, 0, 0, 0, 5, "internal", string.Empty, false, string.Empty, []),
        };

        tab.RecordSearchVisit(spec1, snapshot1);
        Assert.Equal(2, tab.HistoryCount);
        Assert.Equal("Search: *.cs", tab.Title);
        var currentSearch = Assert.IsType<SearchHistoryEntry>(tab.CurrentHistoryEntry);
        Assert.Same(snapshot1, currentSearch.CachedSnapshot);

        // Consecutive duplicate search spec updates snapshot without appending a duplicate history entry.
        tab.RecordSearchVisit(spec1, snapshot2);
        Assert.Equal(2, tab.HistoryCount);
        Assert.Same(snapshot2, Assert.IsType<SearchHistoryEntry>(tab.CurrentHistoryEntry).CachedSnapshot);

        // Visit a directory then a second search.
        tab.Path = "/workspace/src";
        tab.RecordVisit("/workspace/src");
        Assert.Equal("src", tab.Title);
        var spec2 = new PaneSearchSpec("/workspace/src", "TODO", IsContentMode: true);
        var snapshot3 = new PaneSearchSnapshot(spec2, [], Stats: null);
        tab.RecordSearchVisit(spec2, snapshot3);
        Assert.Equal("Search: TODO", tab.Title);
        Assert.Equal(4, tab.HistoryCount);

        // Step back through /workspace/src -> spec1 -> /workspace, verifying entry types and snapshots.
        Assert.True(tab.TryStepBackEntry(out var idxSrc, out var entrySrc));
        var dirSrc = Assert.IsType<DirectoryHistoryEntry>(entrySrc);
        Assert.Equal("src", dirSrc.Title);
        tab.Path = dirSrc.FullPath;
        tab.CommitHistoryIndex(idxSrc);
        Assert.Equal("src", tab.Title);

        Assert.True(tab.TryStepBackEntry(out var idxSearch1, out var entrySearch1));
        var restoredSearch1 = Assert.IsType<SearchHistoryEntry>(entrySearch1);
        Assert.Same(snapshot2, restoredSearch1.CachedSnapshot);
        tab.CommitHistoryIndex(idxSearch1);
        Assert.Equal("Search: *.cs", tab.Title);

        Assert.True(tab.TryStepBackEntry(out var idxRoot, out var entryRoot));
        var dirRoot = Assert.IsType<DirectoryHistoryEntry>(entryRoot);
        Assert.Equal("/workspace", dirRoot.FullPath);
        tab.Path = dirRoot.FullPath;
        tab.CommitHistoryIndex(idxRoot);
        Assert.Equal("workspace", tab.Title);

        // Step forward back to spec1 and verify CachedSnapshot and Title are intact.
        Assert.True(tab.TryStepForwardEntry(out var fwdSearch1Idx, out var fwdSearch1Entry));
        var fwdSearch1 = Assert.IsType<SearchHistoryEntry>(fwdSearch1Entry);
        Assert.Same(snapshot2, fwdSearch1.CachedSnapshot);
        Assert.Equal("Search: *.cs", fwdSearch1.Title);
        tab.CommitHistoryIndex(fwdSearch1Idx);
        Assert.Equal("Search: *.cs", tab.Title);

        // Snapshot list reflects mixed directory and search titles newest-first.
        var historySnapshot = tab.GetHistorySnapshot();
        Assert.Equal(new[] { "Search: TODO", "src", "Search: *.cs", "workspace" },
            historySnapshot.Select(h => h.Title).ToArray());
        Assert.True(historySnapshot[2].IsCurrent);

        // Renaming /workspace rewrites DirectoryHistoryEntry and SearchHistoryEntry roots/snapshots.
        Assert.True(tab.RewritePathPrefix("/workspace", "/renamed"));
        Assert.Equal("/renamed", tab.Path);
        Assert.Equal("/renamed", Assert.IsType<SearchHistoryEntry>(tab.CurrentHistoryEntry).Spec.RootPath);
        Assert.Equal("/renamed", Assert.IsType<SearchHistoryEntry>(tab.CurrentHistoryEntry).CachedSnapshot!.Spec.RootPath);
    }

    [Fact]
    public void PaneNavigation_AltLeftAndAltRight_BetweenDirectoryAndSearch_RestoresCachedSnapshotWithoutRequery()
    {
        var tempYaml = Path.Combine(Path.GetTempPath(), $"CrabCommander.NavSearch.{Guid.NewGuid():N}.yaml");
        File.WriteAllText(tempYaml, """
            - Name: workspace
              IsDirectory: true
              Children:
                - Name: sub
                  IsDirectory: true
                  Children:
                    - Name: Helper.cs
                      IsDirectory: false
                      Size: 42
                - Name: Program.cs
                  IsDirectory: false
                  Size: 84
            """);

        try
        {
            var inner = new InMemoryFileProvider(tempYaml);
            var spy = new SpySearchInMemoryProvider(inner);

            var result = _avalonia.OnUiThread(() =>
            {
                using var vm = new MainViewModel(spy, Disposable.Empty, new DialogService(), null, null);
                var view = new MainView { DataContext = vm, Width = 1000, Height = 560 };
                view.Show();

                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);
                var leftPaneView = FindPane(view, "LeftPane");
                var leftList = FindFilesView(leftPaneView);
                leftList.Focus();
                Dispatcher.UIThread.RunJobs();

                vm.Left.NavigateToPath("/workspace");
                WaitUntil(() => vm.Left.CurrentPath == "/workspace" && !vm.Left.IsLoading);
                vm.Left.NavigateToPath("/workspace/sub");
                WaitUntil(() => vm.Left.CurrentPath == "/workspace/sub" && !vm.Left.IsLoading);

                var searchSpec = new PaneSearchSpec("/workspace", "*.cs", IsContentMode: false);
                var searchTask = vm.Left.StartInlineSearchAsync(searchSpec);
                WaitUntil(() => searchTask.IsCompleted && !vm.Left.SearchContext.IsSearching);
                searchTask.GetAwaiter().GetResult();

                var modeDuringSearch = vm.Left.ListingMode;
                var titleDuringSearch = vm.Left.ActiveTab.Title;
                var cachedDuringLive = vm.Left.SearchContext.IsCachedSnapshot;
                var searchResultPaths = vm.Left.Files.Select(f => f.FullPath).OrderBy(p => p, StringComparer.Ordinal).ToArray();
                var searchCallsAfterRun = spy.SearchFilesCalls;

                // Alt+Left steps back to /workspace/sub directory.
                view.KeyPress(Key.Left, RawInputModifiers.Alt, PhysicalKey.ArrowLeft, null);
                WaitUntil(() => vm.Left.ListingMode == PaneListingMode.Directory
                               && vm.Left.CurrentPath == "/workspace/sub"
                               && !vm.Left.IsLoading);

                var modeAfterBack = vm.Left.ListingMode;
                var pathAfterBack = vm.Left.CurrentPath;
                var titleAfterBack = vm.Left.ActiveTab.Title;
                var columnsAfterBack = vm.Left.Columns;

                // Alt+Right steps forward to the SearchHistoryEntry using its CachedSnapshot (no re-query).
                view.KeyPress(Key.Right, RawInputModifiers.Alt, PhysicalKey.ArrowRight, null);
                WaitUntil(() => vm.Left.ListingMode == PaneListingMode.InlineSearch && !vm.Left.IsLoading);

                var modeAfterForward = vm.Left.ListingMode;
                var titleAfterForward = vm.Left.ActiveTab.Title;
                var cachedAfterForward = vm.Left.SearchContext.IsCachedSnapshot;
                var restoredPaths = vm.Left.Files.Select(f => f.FullPath).OrderBy(p => p, StringComparer.Ordinal).ToArray();
                var searchCallsAfterForward = spy.SearchFilesCalls;

                view.Close();
                return (
                    modeDuringSearch,
                    titleDuringSearch,
                    cachedDuringLive,
                    searchResultPaths,
                    searchCallsAfterRun,
                    modeAfterBack,
                    pathAfterBack,
                    titleAfterBack,
                    columnsAfterBack,
                    modeAfterForward,
                    titleAfterForward,
                    cachedAfterForward,
                    restoredPaths,
                    searchCallsAfterForward);
            });

            Assert.Equal(PaneListingMode.InlineSearch, result.modeDuringSearch);
            Assert.Equal("Search: *.cs", result.titleDuringSearch);
            Assert.False(result.cachedDuringLive);
            Assert.Equal(["/workspace/Program.cs", "/workspace/sub/Helper.cs"], result.searchResultPaths);
            Assert.Equal(1, result.searchCallsAfterRun);

            Assert.Equal(PaneListingMode.Directory, result.modeAfterBack);
            Assert.Equal("/workspace/sub", result.pathAfterBack);
            Assert.Equal("sub", result.titleAfterBack);
            Assert.Equal(FileColumns.DefaultColumns, result.columnsAfterBack);

            Assert.Equal(PaneListingMode.InlineSearch, result.modeAfterForward);
            Assert.Equal("Search: *.cs", result.titleAfterForward);
            Assert.True(result.cachedAfterForward);
            Assert.Equal(result.searchResultPaths, result.restoredPaths);
            Assert.Equal(1, result.searchCallsAfterForward);
        }
        finally
        {
            try { File.Delete(tempYaml); } catch (IOException) { }
        }
    }

    private sealed class SpySearchInMemoryProvider(InMemoryFileProvider inner) : IFileProvider
    {
        public int SearchFilesCalls { get; private set; }

        public Task Connect() => inner.Connect();
        public string GetDefaultPathSync() => inner.GetDefaultPathSync();
        public Task<string> GetDefaultPath() => inner.GetDefaultPath();
        public Task<string> GetDefaultPath(CancellationToken cancellationToken) => inner.GetDefaultPath(cancellationToken);
        public Task<IReadOnlyList<DriveVolume>> GetDrives() => inner.GetDrives();
        public Task<IReadOnlyList<DriveVolume>> GetDrives(CancellationToken cancellationToken) => inner.GetDrives(cancellationToken);
        public Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) => inner.GetFiles(fullPath);
        public Task<DirectoryListing> GetDirectoryListing(string fullPath) => inner.GetDirectoryListing(fullPath);
        public Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken) =>
            inner.GetDirectoryListing(fullPath, cancellationToken);
        public Task<TransferResult> TransferFiles(TransferRequest request, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default) =>
            inner.TransferFiles(request, progress, cancellationToken);
        public Task<string> CreateDirectory(string parentPath, string name, CancellationToken cancellationToken = default) =>
            inner.CreateDirectory(parentPath, name, cancellationToken);
        public Task<string> Rename(string sourceFullPath, string newName, CancellationToken cancellationToken = default) =>
            inner.Rename(sourceFullPath, newName, cancellationToken);
        public Task<DeleteResult> DeleteFiles(DeleteRequest request, IProgress<DeleteProgress>? progress = null, CancellationToken cancellationToken = default) =>
            inner.DeleteFiles(request, progress, cancellationToken);
        public Task<TreeSizeSummary> CalculateSize(IReadOnlyList<string> fullPaths, IProgress<TreeSizeSummary>? progress = null, CancellationToken cancellationToken = default) =>
            inner.CalculateSize(fullPaths, progress, cancellationToken);
        public Task<VolumeSpaceInfo?> GetVolumeSpace(string path, CancellationToken cancellationToken = default) =>
            inner.GetVolumeSpace(path, cancellationToken);
        public Task<FileRangeResult> ReadFileRange(string fullPath, long offset, int length, CancellationToken cancellationToken = default) =>
            inner.ReadFileRange(fullPath, offset, length, cancellationToken);
        public Task<SearchCapabilities> GetSearchCapabilities(CancellationToken cancellationToken = default) =>
            inner.GetSearchCapabilities(cancellationToken);

        public IAsyncEnumerable<SearchFilesBatch> SearchFiles(SearchFilesQuery query, CancellationToken cancellationToken = default)
        {
            SearchFilesCalls++;
            return inner.SearchFiles(query, cancellationToken);
        }

        public IAsyncEnumerable<SearchContentBatch> SearchContent(SearchContentQuery query, CancellationToken cancellationToken = default) =>
            inner.SearchContent(query, cancellationToken);
    }

    private static FakeFileProvider CreateTreeProvider()
    {
        var now = Timestamp.FromDateTime(new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc));
        FileOrDirectory Dir(string path, string name) => new()
        {
            Name = name,
            FullPath = path,
            LastWriteTime = now,
            Directory = new CrabCommander.Directory(),
        };

        return new TreeProvider(new Dictionary<string, List<FileOrDirectory>>(StringComparer.Ordinal)
        {
            ["/foo/bar"] = [Dir("/alpha", "alpha"), Dir("/beta", "beta")],
            ["/alpha"] = [Dir("/alpha/sub", "sub")],
            ["/alpha/sub"] = [],
            ["/beta"] = [],
        });
    }

    private static PaneView FindPane(MainView view, string name) =>
        view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == name);

    private static CustomFilesView FindFilesView(PaneView pane) =>
        pane.GetVisualDescendants().OfType<CustomFilesView>().Single();

    private static Point CenterInWindow(Visual control, Window window)
    {
        var topLeft = control.TranslatePoint(new Point(0, 0), window)
            ?? throw new InvalidOperationException("Control is not attached to window.");
        return new Point(topLeft.X + control.Bounds.Width / 2, topLeft.Y + control.Bounds.Height / 2);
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

    private sealed class TreeProvider(IReadOnlyDictionary<string, List<FileOrDirectory>> map) : FakeFileProvider([])
    {
        public override Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) =>
            Task.FromResult<IEnumerable<FileOrDirectory>>(
                map.TryGetValue(fullPath, out var list) ? list : []);
    }

    private sealed class ConditionalFailProvider(Func<bool> shouldFailAlpha) : FakeFileProvider([])
    {
        public override Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath)
        {
            if (fullPath == "/alpha" && shouldFailAlpha())
            {
                throw new DirectoryNotFoundException("Directory missing");
            }

            return base.GetFiles(fullPath);
        }
    }
}
