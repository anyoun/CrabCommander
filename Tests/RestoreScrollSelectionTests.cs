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
using CrabCommander.Common.Settings;
using CrabCommander.UI.Models;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Google.Protobuf.WellKnownTypes;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Xunit;

namespace CrabCommander.Tests;

[Collection(HeadlessAvaloniaCollection.Name)]
public class RestoreScrollSelectionTests
{
    private readonly HeadlessAvaloniaFixture _avalonia;

    public RestoreScrollSelectionTests(HeadlessAvaloniaFixture avalonia) => _avalonia = avalonia;

    [Fact]
    public void PaneTabViewModel_ViewStateLru_EvictsOldest_TouchesOnGet_AndNormalizesPaths()
    {
        var tab = new PaneTabViewModel("/dir/0", _ => { }, _ => { });
        var sort = TabSortSpec.None;

        for (var i = 0; i < PaneTabViewModel.MaxHistoryEntries; i++)
        {
            tab.SaveViewState($"/dir/{i}/", new DirectoryViewState(
                i * 10,
                $"/dir/{i}/item",
                "item",
                [$"/dir/{i}/m1"],
                PaneViewMode.Details,
                128,
                sort));
        }

        // Touch /dir/0 so it becomes MRU; /dir/1 should now be the LRU entry.
        Assert.True(tab.TryGetViewState("/dir/0", out var touched));
        Assert.Equal(0, touched.ScrollOffsetY);

        tab.SaveViewState("/dir/overflow", new DirectoryViewState(999, null, null, [], PaneViewMode.Details, 128, sort));

        Assert.True(tab.TryGetViewState("/dir/0", out _));
        Assert.False(tab.TryGetViewState("/dir/1", out _));
        Assert.True(tab.TryGetViewState("/dir/overflow", out var overflow));
        Assert.Equal(999, overflow.ScrollOffsetY);

        // Windows path keys are normalized (slashes & case).
        tab.SaveViewState(@"C:\Work\Docs\", new DirectoryViewState(250, @"C:\Work\Docs\a.txt", "a.txt", [], PaneViewMode.Details, 128, sort));
        Assert.True(tab.TryGetViewState("c:/work/docs", out var winState));
        Assert.Equal(250, winState.ScrollOffsetY);

        // Mutating the caller's list does not corrupt cached state.
        var mutableMarks = new List<string> { "/m/a" };
        tab.SaveViewState("/m", new DirectoryViewState(12, null, null, mutableMarks, PaneViewMode.Details, 128, sort));
        mutableMarks.Add("/m/b");
        Assert.True(tab.TryGetViewState("/m", out var immutableState));
        Assert.Equal(["/m/a"], immutableState.MarkedFullPaths);
    }

    [Fact]
    public void PaneTabViewModel_RewritePathPrefix_UpdatesKeysCursorAndMarkedPaths()
    {
        var tab = new PaneTabViewModel("/old", _ => { }, _ => { });
        var sort = TabSortSpec.None;

        tab.SaveViewState("/old", new DirectoryViewState(
            120,
            "/old/sub",
            "sub",
            ["/old/a.txt", "/old/b.txt"],
            PaneViewMode.Details,
            128,
            sort));
        tab.SaveViewState("/old/sub", new DirectoryViewState(
            40,
            "/old/sub/file.txt",
            "file.txt",
            ["/old/sub/file.txt"],
            PaneViewMode.Thumbnails,
            256,
            sort));
        tab.SaveViewState("/other", new DirectoryViewState(
            80,
            "/other/x",
            "x",
            ["/other/y"],
            PaneViewMode.Details,
            128,
            sort));

        Assert.True(tab.RewritePathPrefix("/old", "/new"));

        Assert.False(tab.TryGetViewState("/old", out _));
        Assert.False(tab.TryGetViewState("/old/sub", out _));

        Assert.True(tab.TryGetViewState("/new", out var newRoot));
        Assert.Equal("/new/sub", newRoot.CursorFullPath);
        Assert.Equal("sub", newRoot.CursorName);
        Assert.Equal(["/new/a.txt", "/new/b.txt"], newRoot.MarkedFullPaths);
        Assert.Equal(120, newRoot.ScrollOffsetY);

        Assert.True(tab.TryGetViewState("/new/sub", out var newSub));
        Assert.Equal("/new/sub/file.txt", newSub.CursorFullPath);
        Assert.Equal(["/new/sub/file.txt"], newSub.MarkedFullPaths);
        Assert.Equal(40, newSub.ScrollOffsetY);

        Assert.True(tab.TryGetViewState("/other", out var other));
        Assert.Equal("/other/x", other.CursorFullPath);
        Assert.Equal(["/other/y"], other.MarkedFullPaths);

        // Collision: saving a second /old state when /new already exists keeps the MRU entry without throwing.
        tab.SaveViewState("/old", new DirectoryViewState(555, "/old/z", "z", [], PaneViewMode.Details, 128, sort));
        Assert.True(tab.RewritePathPrefix("/old", "/new"));
        Assert.True(tab.TryGetViewState("/new", out var collided));
        Assert.Equal(555, collided.ScrollOffsetY);
    }

    [Fact]
    public async Task EnterSubdir_ThenBackspace_RestoresExactScrollOffsetAndCursor()
    {
        var provider = BuildLargeTreeProvider(out var targetSubName);

        await _avalonia.OnUiThreadAsync(async () =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 1000, Height = 460 };
            view.Show();
            try
            {
                await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == "/parent");
                var filesView = FindLeftFilesView(view);
                var scroller = filesView.FindAncestorOfType<ScrollViewer>()!;
                filesView.Focus();
                FlushRender();

                var target = vm.Left.Files.Single(f => f.Name == targetSubName);
                Assert.True(filesView.TrySelectItem(target));
                FlushRender();

                // Scroll slightly so the target sits in the middle of the viewport rather than edge-aligned.
                var maxOffset = Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height);
                var desiredOffset = Math.Clamp(scroller.Offset.Y + 40, 0, maxOffset);
                scroller.Offset = new Vector(0, desiredOffset);
                FlushRender();
                var capturedOffset = scroller.Offset.Y;
                Assert.True(capturedOffset > 0);

                view.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == $"/parent/{targetSubName}");
                FlushRender();
                Assert.Equal($"/parent/{targetSubName}", vm.Left.CurrentPath);

                view.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/parent");
                FlushRender();

                Assert.Equal("/parent", vm.Left.CurrentPath);
                Assert.Equal(targetSubName, vm.Left.CursorItem?.Name);
                Assert.Equal(capturedOffset, scroller.Offset.Y, 1);
            }
            finally
            {
                view.DataContext = null;
                view.Close();
            }
        });
    }

    [Fact]
    public async Task DoubleClickSubdir_AndActivateParentRow_RestoreExactScrollOffsetAndCursor()
    {
        var provider = BuildLargeTreeProvider(out var targetSubName);

        await _avalonia.OnUiThreadAsync(async () =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 1000, Height = 460 };
            view.Show();
            try
            {
                await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == "/parent");
                var filesView = FindLeftFilesView(view);
                var scroller = filesView.FindAncestorOfType<ScrollViewer>()!;
                filesView.Focus();
                FlushRender();

                var target = vm.Left.Files.Single(f => f.Name == targetSubName);
                var targetIndex = vm.Left.Files.IndexOf(target);
                Assert.True(filesView.TrySelectItem(target));
                FlushRender();

                var maxOffset = Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height);
                scroller.Offset = new Vector(0, Math.Clamp(scroller.Offset.Y + 48, 0, maxOffset));
                FlushRender();
                var capturedOffset = scroller.Offset.Y;
                Assert.True(capturedOffset > 0);

                // Double-click target subdirectory to enter it.
                var targetPoint = RowCenterInWindow(filesView, targetIndex, view);
                view.MouseDown(targetPoint, MouseButton.Left);
                view.MouseUp(targetPoint, MouseButton.Left);
                view.MouseDown(targetPoint, MouseButton.Left);
                view.MouseUp(targetPoint, MouseButton.Left);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == $"/parent/{targetSubName}");
                FlushRender();

                // Activate ".." via Enter.
                Assert.IsType<ParentDirectoryFileViewModel>(vm.Left.CursorItem);
                view.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/parent");
                FlushRender();
                Assert.Equal("/parent", vm.Left.CurrentPath);
                Assert.Equal(targetSubName, vm.Left.CursorItem?.Name);
                Assert.Equal(capturedOffset, scroller.Offset.Y, 1);

                // Re-enter subdir via Enter, then double-click "..".
                view.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == $"/parent/{targetSubName}");
                FlushRender();

                var parentRowPoint = RowCenterInWindow(filesView, 0, view);
                view.MouseDown(parentRowPoint, MouseButton.Left);
                view.MouseUp(parentRowPoint, MouseButton.Left);
                view.MouseDown(parentRowPoint, MouseButton.Left);
                view.MouseUp(parentRowPoint, MouseButton.Left);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/parent");
                FlushRender();
                Assert.Equal("/parent", vm.Left.CurrentPath);
                Assert.Equal(targetSubName, vm.Left.CursorItem?.Name);
                Assert.Equal(capturedOffset, scroller.Offset.Y, 1);
            }
            finally
            {
                view.DataContext = null;
                view.Close();
            }
        });
    }

    [Fact]
    public async Task MultiLevelNavigation_BackspaceTwice_RestoresEachLevelDistinctState()
    {
        var map = new Dictionary<string, List<FileOrDirectory>>(StringComparer.Ordinal);
        var entriesA = MakeFiles("/a", 80);
        entriesA.Insert(60, MakeDir("/a/b", "b"));
        var entriesB = MakeFiles("/a/b", 70);
        entriesB.Insert(35, MakeDir("/a/b/c", "c"));
        map["/a"] = entriesA;
        map["/a/b"] = entriesB;
        map["/a/b/c"] = MakeFiles("/a/b/c", 5);
        var provider = new MapProvider("/a", map);

        await _avalonia.OnUiThreadAsync(async () =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 1000, Height = 460 };
            view.Show();
            try
            {
                await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == "/a");
                var filesView = FindLeftFilesView(view);
                var scroller = filesView.FindAncestorOfType<ScrollViewer>()!;
                filesView.Focus();
                FlushRender();

                var dirB = vm.Left.Files.Single(f => f.Name == "b");
                Assert.True(filesView.TrySelectItem(dirB));
                FlushRender();
                var offsetA = scroller.Offset.Y;
                Assert.True(offsetA > 0);

                view.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/a/b");
                FlushRender();

                var dirC = vm.Left.Files.Single(f => f.Name == "c");
                Assert.True(filesView.TrySelectItem(dirC));
                FlushRender();
                var offsetB = scroller.Offset.Y;
                Assert.True(offsetB > 0);
                Assert.NotEqual(offsetA, offsetB);

                view.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/a/b/c");
                FlushRender();

                view.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/a/b");
                FlushRender();
                Assert.Equal("/a/b", vm.Left.CurrentPath);
                Assert.Equal("c", vm.Left.CursorItem?.Name);
                Assert.Equal(offsetB, scroller.Offset.Y, 1);

                view.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/a");
                FlushRender();
                Assert.Equal("/a", vm.Left.CurrentPath);
                Assert.Equal("b", vm.Left.CursorItem?.Name);
                Assert.Equal(offsetA, scroller.Offset.Y, 1);
            }
            finally
            {
                view.DataContext = null;
                view.Close();
            }
        });
    }

    [Fact]
    public async Task UnvisitedParent_Backspace_SelectsExitedSubdirAndScrollsIntoView()
    {
        var entries = MakeFiles("/a", 90);
        entries.Insert(70, MakeDir("/a/sub", "sub"));
        var map = new Dictionary<string, List<FileOrDirectory>>(StringComparer.Ordinal)
        {
            ["/a"] = entries,
            ["/a/sub"] = MakeFiles("/a/sub", 3),
        };
        var provider = new MapProvider("/a/sub", map);

        await _avalonia.OnUiThreadAsync(async () =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 1000, Height = 460 };
            view.Show();
            try
            {
                await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == "/a/sub");
                var filesView = FindLeftFilesView(view);
                var scroller = filesView.FindAncestorOfType<ScrollViewer>()!;
                filesView.Focus();
                FlushRender();

                view.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/a");
                FlushRender();

                var subIdx = vm.Left.Files.ToList().FindIndex(f => f.Name == "sub");
                var itemTop = subIdx * filesView.RowHeight;
                var itemBottom = itemTop + filesView.RowHeight;
                var offsetY = scroller.Offset.Y;
                var viewportH = scroller.Viewport.Height;

                Assert.Equal("/a", vm.Left.CurrentPath);
                Assert.Equal("sub", vm.Left.CursorItem?.Name);
                Assert.True(offsetY > 0);
                Assert.True(itemTop >= offsetY - 0.5 && itemBottom <= offsetY + viewportH + 0.5,
                    $"Expected item [{itemTop}, {itemBottom}] within viewport [{offsetY}, {offsetY + viewportH}].");
            }
            finally
            {
                view.DataContext = null;
                view.Close();
            }
        });
    }

    [Fact]
    public async Task HistoryNavigation_AltLeftAltRightAndJump_RestoresScrollCursorAndMarkedSelection()
    {
        var map = new Dictionary<string, List<FileOrDirectory>>(StringComparer.Ordinal)
        {
            ["/a"] = MakeFiles("/a", 80),
            ["/b"] = MakeFiles("/b", 70),
            ["/c"] = MakeFiles("/c", 10),
        };
        var provider = new MapProvider("/a", map);

        await _avalonia.OnUiThreadAsync(async () =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 1000, Height = 460 };
            view.Show();
            try
            {
                await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == "/a");
                var filesView = FindLeftFilesView(view);
                var scroller = filesView.FindAncestorOfType<ScrollViewer>()!;
                filesView.Focus();
                FlushRender();

                // In /a: select & mark 3 items via Space/Insert, leave cursor on item 50 scrolled down.
                Assert.True(filesView.TrySelectItem(vm.Left.Files[2]));
                view.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);
                view.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                var markedA = filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray();
                Assert.Equal(3, vm.Left.MarkedItemCount);

                view.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
                for (var i = 0; i < 45; i++)
                {
                    view.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
                }
                FlushRender();
                var cursorA = vm.Left.CursorItem?.Name;
                var offsetA = scroller.Offset.Y;
                Assert.True(offsetA > 0);

                // Navigate to /b: mark 2 items, scroll to a distinct position.
                vm.Left.NavigateToPath("/b");
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/b");
                FlushRender();
                Assert.Equal(0, vm.Left.MarkedItemCount);

                Assert.True(filesView.TrySelectItem(vm.Left.Files[5]));
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                var markedB = filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray();
                Assert.Equal(2, vm.Left.MarkedItemCount);

                for (var i = 0; i < 30; i++)
                {
                    view.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
                }
                FlushRender();
                var cursorB = vm.Left.CursorItem?.Name;
                var offsetB = scroller.Offset.Y;
                Assert.True(offsetB > 0);

                // Navigate to /c.
                vm.Left.NavigateToPath("/c");
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/c");
                FlushRender();

                // Alt+Left -> /b
                view.KeyPress(Key.Left, RawInputModifiers.Alt, PhysicalKey.ArrowLeft, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/b");
                FlushRender();
                Assert.Equal(cursorB, vm.Left.CursorItem?.Name);
                Assert.Equal(markedB, filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Equal(2, vm.Left.MarkedItemCount);
                Assert.Equal(offsetB, scroller.Offset.Y, 1);

                // Alt+Left -> /a
                view.KeyPress(Key.Left, RawInputModifiers.Alt, PhysicalKey.ArrowLeft, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/a");
                FlushRender();
                Assert.Equal(cursorA, vm.Left.CursorItem?.Name);
                Assert.Equal(markedA, filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Equal(3, vm.Left.MarkedItemCount);
                Assert.Equal(offsetA, scroller.Offset.Y, 1);

                // Alt+Right -> /b
                view.KeyPress(Key.Right, RawInputModifiers.Alt, PhysicalKey.ArrowRight, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/b");
                FlushRender();
                Assert.Equal(cursorB, vm.Left.CursorItem?.Name);
                Assert.Equal(markedB, filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Equal(2, vm.Left.MarkedItemCount);
                Assert.Equal(offsetB, scroller.Offset.Y, 1);

                // JumpToHistoryIndex -> /a (index 0)
                vm.Left.JumpToHistoryIndex(0);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/a");
                FlushRender();
                Assert.Equal(cursorA, vm.Left.CursorItem?.Name);
                Assert.Equal(markedA, filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Equal(3, vm.Left.MarkedItemCount);
                Assert.Equal(offsetA, scroller.Offset.Y, 1);
            }
            finally
            {
                view.DataContext = null;
                view.Close();
            }
        });
    }

    [Fact]
    public async Task DeletedMarkedItems_AreSafelyIgnored_AndStatusTelemetryUpdates()
    {
        var entriesA = MakeFiles("/a", 10);
        var map = new Dictionary<string, List<FileOrDirectory>>(StringComparer.Ordinal)
        {
            ["/a"] = entriesA,
            ["/a/sub"] = MakeFiles("/a/sub", 2),
        };
        var provider = new MapProvider("/a", map);

        await _avalonia.OnUiThreadAsync(async () =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 1000, Height = 460 };
            view.Show();
            try
            {
                await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == "/a");
                var filesView = FindLeftFilesView(view);
                filesView.Focus();
                FlushRender();

                Assert.True(filesView.TrySelectItem(vm.Left.Files[1])); // file-001
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null); // file-002
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null); // file-003
                Assert.Equal(3, vm.Left.MarkedItemCount);

                vm.Left.NavigateToPath("/a/sub");
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/a/sub");

                // Delete file-002 before returning.
                map["/a"] = entriesA.Where(e => e.Name != "file-002.txt").ToList();

                view.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/a");
                FlushRender();

                Assert.Equal(["file-001.txt", "file-003.txt"], filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Equal(2, vm.Left.MarkedItemCount);
            }
            finally
            {
                view.DataContext = null;
                view.Close();
            }
        });
    }

    [Fact]
    public async Task StaleSortViewModeOrThumbnailSize_IgnoresSavedOffset_AndEnsuresCursorVisible()
    {
        var provider = BuildLargeTreeProvider(out var targetSubName);

        await _avalonia.OnUiThreadAsync(async () =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 1000, Height = 600 };
            view.Show();
            try
            {
                await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == "/parent");
                var filesView = FindLeftFilesView(view);
                var scroller = filesView.FindAncestorOfType<ScrollViewer>()!;
                filesView.Focus();
                FlushRender();

                var target = vm.Left.Files.Single(f => f.Name == targetSubName);
                Assert.True(filesView.TrySelectItem(target));
                FlushRender();
                var savedOffset = scroller.Offset.Y;
                Assert.True(savedOffset > 0);

                // Enter subdir, change sort order, go back -> stale offset ignored, cursor ensured visible.
                view.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == $"/parent/{targetSubName}");
                vm.Left.ToggleSort(FileColumnIds.Name); // Ascending
                vm.Left.ToggleSort(FileColumnIds.Name); // Descending -> targetSub moves near top
                view.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/parent");
                FlushRender();

                var sortIdx = vm.Left.Files.ToList().FindIndex(f => f.Name == targetSubName);
                var sortOffset = scroller.Offset.Y;
                var sortItemTop = sortIdx * filesView.RowHeight;
                Assert.Equal(targetSubName, vm.Left.CursorItem?.Name);
                Assert.True(sortItemTop >= sortOffset - 0.5 && sortItemTop + filesView.RowHeight <= sortOffset + scroller.Viewport.Height + 0.5);
                Assert.NotEqual(savedOffset, sortOffset);

                // Now enter subdir, switch Details -> Thumbnails, go back -> stale Details offset ignored, cursor visible.
                vm.Left.SetSort(TabSortSpec.None);
                vm.Left.SetViewMode(PaneViewMode.Details);
                FlushRender();
                var targetForMode = vm.Left.Files.Single(f => f.Name == targetSubName);
                Assert.True(filesView.TrySelectItem(targetForMode));
                FlushRender();
                var detailsSavedOffset = scroller.Offset.Y;
                Assert.True(detailsSavedOffset > 0);

                view.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == $"/parent/{targetSubName}");
                vm.Left.SetViewMode(PaneViewMode.Thumbnails);
                FlushRender();
                view.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/parent");
                FlushRender();
                var thumbIdx = vm.Left.Files.ToList().FindIndex(f => f.Name == targetSubName);
                var thumbBounds = filesView.GetItemBounds(thumbIdx);
                var thumbOffset = scroller.Offset.Y;
                Assert.Equal(targetSubName, vm.Left.CursorItem?.Name);
                Assert.True(thumbBounds.Height > 0);
                Assert.True(
                    thumbBounds.Top >= thumbOffset - 0.5 && thumbBounds.Bottom <= thumbOffset + scroller.Viewport.Height + 0.5,
                    $"Expected thumbnail item [{thumbBounds.Top}, {thumbBounds.Bottom}] within viewport [{thumbOffset}, {thumbOffset + scroller.Viewport.Height}].");
                Assert.NotEqual(detailsSavedOffset, thumbOffset, 1);

                // Verify ThumbnailSize mismatch ignores stale 128px offset and keeps cursor visible in 256px grid.
                vm.Left.SetViewMode(PaneViewMode.Thumbnails);
                vm.Left.SetThumbnailSize(128);
                FlushRender();
                var targetInThumb = vm.Left.Files.Single(f => f.Name == targetSubName);
                Assert.True(filesView.TrySelectItem(targetInThumb));
                FlushRender();
                var thumb128Offset = scroller.Offset.Y;
                Assert.True(thumb128Offset > 0);
                view.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == $"/parent/{targetSubName}");
                vm.Left.SetThumbnailSize(256);
                view.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/parent");
                FlushRender();
                var thumb256Idx = vm.Left.Files.ToList().FindIndex(f => f.Name == targetSubName);
                var thumb256Bounds = filesView.GetItemBounds(thumb256Idx);
                var thumb256Offset = scroller.Offset.Y;
                Assert.Equal(targetSubName, vm.Left.CursorItem?.Name);
                Assert.True(thumb256Bounds.Height > 0);
                Assert.True(
                    thumb256Bounds.Top >= thumb256Offset - 0.5 && thumb256Bounds.Bottom <= thumb256Offset + scroller.Viewport.Height + 0.5,
                    $"Expected 256px thumbnail item [{thumb256Bounds.Top}, {thumb256Bounds.Bottom}] within viewport [{thumb256Offset}, {thumb256Offset + scroller.Viewport.Height}].");
                Assert.NotEqual(thumb128Offset, thumb256Offset, 1);
            }
            finally
            {
                view.DataContext = null;
                view.Close();
            }
        });
    }

    [Fact]
    public async Task QuickFilterActive_DoesNotClobberUnfilteredSavedScrollOffset()
    {
        var provider = BuildLargeTreeProvider(out var targetSubName);

        await _avalonia.OnUiThreadAsync(async () =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 1000, Height = 460 };
            view.Show();
            try
            {
                await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == "/parent");
                var filesView = FindLeftFilesView(view);
                var scroller = filesView.FindAncestorOfType<ScrollViewer>()!;
                filesView.Focus();
                FlushRender();

                // Case A: Establish an unfiltered saved offset first.
                var target = vm.Left.Files.Single(f => f.Name == targetSubName);
                Assert.True(filesView.TrySelectItem(target));
                FlushRender();
                var maxOffset = Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height);
                scroller.Offset = new Vector(0, Math.Clamp(scroller.Offset.Y + 40, 0, maxOffset));
                FlushRender();
                var origOffset = scroller.Offset.Y;
                Assert.True(origOffset > 0);

                view.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == $"/parent/{targetSubName}");
                view.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/parent");
                FlushRender();

                // Now apply quick filter (Offset drops to 0) and navigate away into targetSubName.
                Assert.True(vm.Left.HandleText(targetSubName));
                FlushRender();
                Assert.Equal(0, scroller.Offset.Y);
                Assert.True(filesView.TrySelectItem(vm.Left.Files.Single(f => f.Name == targetSubName)));
                view.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == $"/parent/{targetSubName}");

                view.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/parent");
                FlushRender();
                Assert.Equal(targetSubName, vm.Left.CursorItem?.Name);
                Assert.Equal(origOffset, scroller.Offset.Y, 1);

                // Case B: Fresh tab where we leave /parent ONLY while filtered -> HasScrollOffset is false,
                // so returning unfiltered must scroll cursor into view instead of pinning Offset.Y = 0.
                vm.Left.OpenNewTab("/parent");
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/parent");
                FlushRender();
                Assert.True(vm.Left.HandleText(targetSubName));
                FlushRender();
                Assert.True(filesView.TrySelectItem(vm.Left.Files.Single(f => f.Name == targetSubName)));
                view.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == $"/parent/{targetSubName}");

                view.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/parent");
                FlushRender();

                Assert.Equal(targetSubName, vm.Left.CursorItem?.Name);
                Assert.True(scroller.Offset.Y > 0);
            }
            finally
            {
                view.DataContext = null;
                view.Close();
            }
        });
    }

    [Fact]
    public async Task ThumbnailGridMode_RestoresScrollOffsetAndCursor_OnBackspace()
    {
        var entries = MakeFiles("/grid", 120);
        entries.Insert(100, MakeDir("/grid/sub", "sub"));
        var map = new Dictionary<string, List<FileOrDirectory>>(StringComparer.Ordinal)
        {
            ["/grid"] = entries,
            ["/grid/sub"] = MakeFiles("/grid/sub", 2),
        };
        var provider = new MapProvider("/grid", map);

        await _avalonia.OnUiThreadAsync(async () =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 800, Height = 420 };
            view.Show();
            try
            {
                await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == "/grid");
                vm.Left.SetViewMode(PaneViewMode.Thumbnails);
                vm.Left.SetThumbnailSize(128);
                FlushRender();

                var filesView = FindLeftFilesView(view);
                var scroller = filesView.FindAncestorOfType<ScrollViewer>()!;
                filesView.Focus();
                FlushRender();

                var sub = vm.Left.Files.Single(f => f.Name == "sub");
                Assert.True(filesView.TrySelectItem(sub));
                FlushRender();

                var maxOffset = Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height);
                scroller.Offset = new Vector(0, Math.Clamp(scroller.Offset.Y + 30, 0, maxOffset));
                FlushRender();
                var captured = scroller.Offset.Y;
                Assert.True(captured > 0);

                view.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/grid/sub");
                FlushRender();

                view.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/grid");
                FlushRender();

                Assert.Equal("sub", vm.Left.CursorItem?.Name);
                Assert.Equal(captured, scroller.Offset.Y, 1);
            }
            finally
            {
                view.DataContext = null;
                view.Close();
            }
        });
    }

    [Fact]
    public async Task BackspaceAtRoot_LeavesCursorAndMarkedItemsUntouched()
    {
        var map = new Dictionary<string, List<FileOrDirectory>>(StringComparer.Ordinal)
        {
            ["/"] = MakeFiles("/", 10),
        };
        var provider = new MapProvider("/", map, parentOverrides: new Dictionary<string, string?>(StringComparer.Ordinal) { ["/"] = null });

        await _avalonia.OnUiThreadAsync(async () =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 1000, Height = 460 };
            view.Show();
            try
            {
                await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == "/");
                var filesView = FindLeftFilesView(view);
                filesView.Focus();
                FlushRender();

                Assert.True(filesView.TrySelectItem(vm.Left.Files[2]));
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                FlushRender();

                var cursorBefore = vm.Left.CursorItem?.Name;
                var marksBefore = filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray();

                view.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
                FlushRender();

                Assert.Equal(cursorBefore, vm.Left.CursorItem?.Name);
                Assert.Equal(marksBefore, filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Equal(2, vm.Left.MarkedItemCount);
            }
            finally
            {
                view.DataContext = null;
                view.Close();
            }
        });
    }

    [Fact]
    public async Task ExitedSubdirDeletedBeforeReturning_ClampsScrollWithoutThrowing()
    {
        var entries = MakeFiles("/a", 90);
        entries.Insert(80, MakeDir("/a/sub", "sub"));
        var map = new Dictionary<string, List<FileOrDirectory>>(StringComparer.Ordinal)
        {
            ["/a"] = entries,
            ["/a/sub"] = MakeFiles("/a/sub", 2),
        };
        var provider = new MapProvider("/a", map);

        await _avalonia.OnUiThreadAsync(async () =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 1000, Height = 460 };
            view.Show();
            try
            {
                await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == "/a");
                var filesView = FindLeftFilesView(view);
                var scroller = filesView.FindAncestorOfType<ScrollViewer>()!;
                filesView.Focus();
                FlushRender();

                var sub = vm.Left.Files.Single(f => f.Name == "sub");
                Assert.True(filesView.TrySelectItem(sub));
                FlushRender();
                Assert.True(scroller.Offset.Y > 0);

                view.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/a/sub");

                // Shrink parent listing drastically and remove sub.
                map["/a"] = MakeFiles("/a", 30);

                view.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/a");
                FlushRender();

                var maxOffset = Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height);
                Assert.Equal("/a", vm.Left.CurrentPath);
                Assert.InRange(scroller.Offset.Y, 0, maxOffset + 0.5);
            }
            finally
            {
                view.DataContext = null;
                view.Close();
            }
        });
    }

    [Fact]
    public async Task SubmitEditablePathAsync_CapturesOutgoingViewState_BeforeLeaving()
    {
        var map = new Dictionary<string, List<FileOrDirectory>>(StringComparer.Ordinal)
        {
            ["/a"] = MakeFiles("/a", 80),
            ["/b"] = MakeFiles("/b", 10),
        };
        var provider = new MapProvider("/a", map);

        await _avalonia.OnUiThreadAsync(async () =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 1000, Height = 460 };
            view.Show();
            try
            {
                await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == "/a");
                var filesView = FindLeftFilesView(view);
                var scroller = filesView.FindAncestorOfType<ScrollViewer>()!;
                filesView.Focus();
                FlushRender();

                Assert.True(filesView.TrySelectItem(vm.Left.Files[2]));
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                var marks = filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray();

                for (var i = 0; i < 51; i++)
                {
                    view.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
                }
                FlushRender();
                var cursor = vm.Left.CursorItem?.Name;
                var offset = scroller.Offset.Y;
                Assert.True(offset > 0);

                vm.Left.BeginEditPath();
                vm.Left.EditablePathText = "/b";
                Assert.True(await vm.Left.SubmitEditablePathAsync());
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/b");
                FlushRender();

                vm.Left.GoBack();
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/a");
                FlushRender();

                Assert.Equal(offset, scroller.Offset.Y, 1);
                Assert.Equal(cursor, vm.Left.CursorItem?.Name);
                Assert.Equal(marks, filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Equal(2, vm.Left.MarkedItemCount);
            }
            finally
            {
                view.DataContext = null;
                view.Close();
            }
        });
    }

    [Fact]
    public async Task ReturningFromInlineSearch_ViaAltLeft_RestoresPreSearchModeSortAndScrollOffset()
    {
        var map = new Dictionary<string, List<FileOrDirectory>>(StringComparer.Ordinal)
        {
            ["/a"] = MakeFiles("/a", 120),
        };
        var provider = new MapProvider("/a", map);

        await _avalonia.OnUiThreadAsync(async () =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 800, Height = 420 };
            view.Show();
            try
            {
                await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == "/a");
                vm.Left.SetViewMode(PaneViewMode.Thumbnails);
                vm.Left.SetThumbnailSize(128);
                vm.Left.ToggleSort(FileColumnIds.Name);
                FlushRender();

                var filesView = FindLeftFilesView(view);
                var scroller = filesView.FindAncestorOfType<ScrollViewer>()!;
                filesView.Focus();
                FlushRender();

                Assert.True(filesView.TrySelectItem(vm.Left.Files[90]));
                FlushRender();
                var capturedCursor = vm.Left.CursorItem?.Name;
                var capturedOffset = scroller.Offset.Y;
                Assert.True(capturedOffset > 0);

                var spec = new PaneSearchSpec("/a", "file", IsContentMode: false);
                var searchTask = vm.Left.StartInlineSearchAsync(spec);
                await WaitUntilAsync(() => searchTask.IsCompleted && !vm.Left.SearchContext.IsSearching);
                await searchTask;
                FlushRender();

                Assert.Equal(PaneListingMode.InlineSearch, vm.Left.ListingMode);
                Assert.Equal(PaneViewMode.Details, vm.Left.ViewMode);

                view.KeyPress(Key.Left, RawInputModifiers.Alt, PhysicalKey.ArrowLeft, null);
                await WaitUntilAsync(() => vm.Left.ListingMode == PaneListingMode.Directory && !vm.Left.IsLoading);
                FlushRender();

                Assert.Equal(PaneViewMode.Thumbnails, vm.Left.ViewMode);
                Assert.Equal(FileColumnIds.Name, vm.Left.ActiveSort.ColumnId);
                Assert.Equal(capturedOffset, scroller.Offset.Y, 1);
                Assert.Equal(capturedCursor, vm.Left.CursorItem?.Name);
            }
            finally
            {
                view.DataContext = null;
                view.Close();
            }
        });
    }

    [Fact]
    public void PaneTabViewModel_ViewStateKey_HandlesUncCasing_AndComputerRoot()
    {
        var tab = new PaneTabViewModel("/", _ => { }, _ => { });
        var sort = TabSortSpec.None;

        // UNC paths remain case-insensitive after TransferPaths.Normalize turns "\\" into "//".
        tab.SaveViewState(
            @"\\Server\Share\Docs\",
            new DirectoryViewState(320, @"\\Server\Share\Docs\report.txt", "report.txt", [], PaneViewMode.Details, 128, sort));

        Assert.True(tab.TryGetViewState(@"\\server\share\docs", out var uncState));
        Assert.Equal(320, uncState.ScrollOffsetY);
        Assert.True(tab.TryGetViewState("//SERVER/SHARE/DOCS/", out var uncNormalized));
        Assert.Equal(320, uncNormalized.ScrollOffsetY);

        // RewritePathPrefix rewrites UNC keys cleanly without losing case-insensitive lookup.
        Assert.True(tab.RewritePathPrefix(@"\\server\share", @"\\Server\Archive"));
        Assert.False(tab.TryGetViewState(@"\\server\share\docs", out _));
        Assert.True(tab.TryGetViewState(@"\\SERVER\archive\docs", out var rewrittenUnc));
        Assert.Equal(320, rewrittenUnc.ScrollOffsetY);

        // computer:// root is preserved without being mangled to computer:/ and matches case-insensitively.
        tab.SaveViewState("computer://", new DirectoryViewState(48, null, null, [], PaneViewMode.Details, 128, sort));
        Assert.True(tab.TryGetViewState("COMPUTER:///", out var computerState));
        Assert.Equal(48, computerState.ScrollOffsetY);
        Assert.True(tab.TryGetViewState("computer:", out var computerBare));
        Assert.Equal(48, computerBare.ScrollOffsetY);
    }

    [Fact]
    public async Task HistoryNavigation_WhenCursorScrolledOffScreen_RestoresViewportOffsetWithoutSnappingToCursor()
    {
        var map = new Dictionary<string, List<FileOrDirectory>>(StringComparer.Ordinal)
        {
            ["/a"] = MakeFiles("/a", 120),
            ["/b"] = MakeFiles("/b", 10),
        };
        var provider = new MapProvider("/a", map);

        await _avalonia.OnUiThreadAsync(async () =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 1000, Height = 460 };
            view.Show();
            try
            {
                await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == "/a");
                var filesView = FindLeftFilesView(view);
                var scroller = filesView.FindAncestorOfType<ScrollViewer>()!;
                filesView.Focus();
                FlushRender();

                // Leave cursor on row 2 near the top, then scroll far away with the viewport.
                var topCursor = vm.Left.Files[2];
                Assert.True(filesView.TrySelectItem(topCursor));
                FlushRender();

                var maxOffset = Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height);
                var scrolledAwayOffset = Math.Clamp(60 * filesView.RowHeight, 100, maxOffset);
                scroller.Offset = new Vector(0, scrolledAwayOffset);
                FlushRender();
                var capturedOffset = scroller.Offset.Y;
                Assert.True(capturedOffset > 200);

                // Navigate to /b and return via Alt+Left -> viewport stays scrolled away, not snapped to row 2.
                vm.Left.NavigateToPath("/b");
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/b");
                FlushRender();

                view.KeyPress(Key.Left, RawInputModifiers.Alt, PhysicalKey.ArrowLeft, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/a");
                FlushRender();

                Assert.Equal(topCursor.Name, vm.Left.CursorItem?.Name);
                Assert.Equal(capturedOffset, scroller.Offset.Y, 1);

                // Also verify Forward -> JumpToHistoryIndex preserves the scrolled-away viewport.
                view.KeyPress(Key.Right, RawInputModifiers.Alt, PhysicalKey.ArrowRight, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/b");
                FlushRender();

                vm.Left.JumpToHistoryIndex(0);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/a");
                FlushRender();

                Assert.Equal(topCursor.Name, vm.Left.CursorItem?.Name);
                Assert.Equal(capturedOffset, scroller.Offset.Y, 1);
            }
            finally
            {
                view.DataContext = null;
                view.Close();
            }
        });
    }

    [Fact]
    public async Task InlineSearchEntryAndExit_CaptureLatestDirectoryState_IncludingAfterEarlierVisit()
    {
        var map = new Dictionary<string, List<FileOrDirectory>>(StringComparer.Ordinal)
        {
            ["/a"] = MakeFiles("/a", 100),
            ["/b"] = MakeFiles("/b", 5),
        };
        var provider = new MapProvider("/a", map);

        await _avalonia.OnUiThreadAsync(async () =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 1000, Height = 460 };
            view.Show();
            try
            {
                await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == "/a");
                var filesView = FindLeftFilesView(view);
                var scroller = filesView.FindAncestorOfType<ScrollViewer>()!;
                filesView.Focus();
                FlushRender();

                // First visit: leave /a at row 20 so an earlier cached state exists for /a.
                Assert.True(filesView.TrySelectItem(vm.Left.Files[20]));
                FlushRender();
                var oldOffset = scroller.Offset.Y;
                vm.Left.NavigateToPath("/b");
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/b");
                view.KeyPress(Key.Left, RawInputModifiers.Alt, PhysicalKey.ArrowLeft, null);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/a");
                FlushRender();

                // Now mark 2 items, move cursor to row 65, and enter empty inline search (Ctrl+F path).
                Assert.True(filesView.TrySelectItem(vm.Left.Files[3]));
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                var marksAfter = filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray();
                Assert.Equal(2, vm.Left.MarkedItemCount);

                for (var i = 0; i < 60; i++)
                {
                    view.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
                }
                FlushRender();
                var cursorBeforeCtrlF = vm.Left.CursorItem?.Name;
                var offsetBeforeCtrlF = scroller.Offset.Y;
                Assert.NotEqual(oldOffset, offsetBeforeCtrlF);

                vm.Left.OpenOrFocusInlineSearch(seedContentPrefix: false);
                FlushRender();
                Assert.Equal(PaneListingMode.InlineSearch, vm.Left.ListingMode);

                // ExitInlineSearch() (Escape/Close button path) must restore the latest state, not the old row-20 visit.
                vm.Left.ExitInlineSearch();
                await WaitUntilAsync(() => vm.Left.ListingMode == PaneListingMode.Directory && !vm.Left.IsLoading);
                FlushRender();

                Assert.Equal(cursorBeforeCtrlF, vm.Left.CursorItem?.Name);
                Assert.Equal(marksAfter, filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Equal(2, vm.Left.MarkedItemCount);
                Assert.Equal(offsetBeforeCtrlF, scroller.Offset.Y, 1);

                // Move cursor to row 80 and enter StartInlineSearchAsync directly -> Alt+Left restores row 80.
                Assert.True(filesView.TrySelectItem(vm.Left.Files[80]));
                FlushRender();
                var cursorBeforeSearch = vm.Left.CursorItem?.Name;
                var offsetBeforeSearch = scroller.Offset.Y;

                var searchTask = vm.Left.StartInlineSearchAsync(new PaneSearchSpec("/a", "file", IsContentMode: false));
                await WaitUntilAsync(() => searchTask.IsCompleted && !vm.Left.SearchContext.IsSearching);
                await searchTask;
                FlushRender();

                view.KeyPress(Key.Left, RawInputModifiers.Alt, PhysicalKey.ArrowLeft, null);
                await WaitUntilAsync(() => vm.Left.ListingMode == PaneListingMode.Directory && !vm.Left.IsLoading);
                FlushRender();

                Assert.Equal(cursorBeforeSearch, vm.Left.CursorItem?.Name);
                Assert.Equal(offsetBeforeSearch, scroller.Offset.Y, 1);
            }
            finally
            {
                view.DataContext = null;
                view.Close();
            }
        });
    }

    [Fact]
    public async Task TabSwitching_SelectTabAndCloseTab_RestoreScrollCursorAndMarkedSelection()
    {
        var map = new Dictionary<string, List<FileOrDirectory>>(StringComparer.Ordinal)
        {
            ["/a"] = MakeFiles("/a", 90),
            ["/b"] = MakeFiles("/b", 80),
            ["/c"] = MakeFiles("/c", 10),
        };
        var provider = new MapProvider("/a", map);

        await _avalonia.OnUiThreadAsync(async () =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 1000, Height = 460 };
            view.Show();
            try
            {
                await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == "/a");
                var filesView = FindLeftFilesView(view);
                var scroller = filesView.FindAncestorOfType<ScrollViewer>()!;
                filesView.Focus();
                FlushRender();

                var tabA = vm.Left.Tabs[0];

                // Tab A: mark 2 items, select row 50.
                Assert.True(filesView.TrySelectItem(vm.Left.Files[2]));
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                var marksA = filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray();
                Assert.Equal(2, vm.Left.MarkedItemCount);
                for (var i = 0; i < 46; i++)
                {
                    view.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
                }
                FlushRender();
                var cursorA = vm.Left.CursorItem?.Name;
                var offsetA = scroller.Offset.Y;
                Assert.True(offsetA > 0);

                // Open new tab B -> opens fresh at top with zero marks.
                var tabB = vm.Left.OpenNewTab("/b");
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/b");
                FlushRender();
                Assert.Equal(0, scroller.Offset.Y);
                Assert.Equal(0, vm.Left.MarkedItemCount);

                // Tab B: mark 3 items, leave cursor near top (row 2), scroll viewport far away.
                Assert.True(filesView.TrySelectItem(vm.Left.Files[5]));
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                var marksB = filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray();
                Assert.Equal(3, vm.Left.MarkedItemCount);
                for (var i = 0; i < 6; i++)
                {
                    view.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
                }
                FlushRender();
                var cursorB = vm.Left.CursorItem?.Name;
                var maxOffsetB = Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height);
                scroller.Offset = new Vector(0, Math.Clamp(45 * filesView.RowHeight, 100, maxOffsetB));
                FlushRender();
                var offsetB = scroller.Offset.Y;
                Assert.True(offsetB > 200);

                // Open tab C so we can test CloseTab activating tab B.
                var tabC = vm.Left.OpenNewTab("/c");
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/c");
                FlushRender();

                // SelectTab -> Tab A restores cursor, marks, and scroll offset.
                vm.Left.SelectTab(tabA);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/a");
                FlushRender();
                Assert.Equal(cursorA, vm.Left.CursorItem?.Name);
                Assert.Equal(marksA, filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Equal(2, vm.Left.MarkedItemCount);
                Assert.Equal(offsetA, scroller.Offset.Y, 1);

                // SelectTab -> Tab B restores scrolled-away offset without snapping to row 2.
                vm.Left.SelectTab(tabB);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/b");
                FlushRender();
                Assert.Equal(cursorB, vm.Left.CursorItem?.Name);
                Assert.Equal(marksB, filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Equal(3, vm.Left.MarkedItemCount);
                Assert.Equal(offsetB, scroller.Offset.Y, 1);

                // CloseTab(tabC) when active activates tab B and restores its state.
                vm.Left.SelectTab(tabC);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/c");
                FlushRender();
                Assert.True(vm.Left.CloseTab(tabC));
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/b");
                FlushRender();
                Assert.Equal(cursorB, vm.Left.CursorItem?.Name);
                Assert.Equal(marksB, filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Equal(3, vm.Left.MarkedItemCount);
                Assert.Equal(offsetB, scroller.Offset.Y, 1);

                // Saved filter on Tab A: switch away and back -> restores cursor/mark, ignores unfiltered offset.
                vm.Left.SelectTab(tabA);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/a");
                FlushRender();
                Assert.True(vm.Left.HandleText("file-070"));
                FlushRender();
                var filteredItem = vm.Left.Files.Single(f => f.Name == "file-070.txt");
                Assert.True(filesView.TrySelectItem(filteredItem));
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                Assert.Equal(1, vm.Left.MarkedItemCount);

                vm.Left.SelectTab(tabB);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/b");
                FlushRender();

                vm.Left.SelectTab(tabA);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/a");
                FlushRender();
                Assert.Equal("file-070", vm.Left.Filter);
                Assert.Equal("file-070.txt", vm.Left.CursorItem?.Name);
                Assert.Equal(["file-070.txt"], filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Equal(0, scroller.Offset.Y);
                Assert.True(tabA.TryGetViewState("/a", out var preservedA));
                Assert.Equal(offsetA, preservedA.ScrollOffsetY, 1);
            }
            finally
            {
                view.DataContext = null;
                view.Close();
            }
        });
    }

    [Fact]
    public async Task RefreshAndRefreshWithoutFocusAsync_PreserveScrollCursorAndMarks_AndRespectFilter()
    {
        var entries = MakeFiles("/a", 100);
        var map = new Dictionary<string, List<FileOrDirectory>>(StringComparer.Ordinal)
        {
            ["/a"] = entries,
        };
        var provider = new MapProvider("/a", map);

        await _avalonia.OnUiThreadAsync(async () =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 1000, Height = 460 };
            view.Show();
            try
            {
                await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == "/a");
                var filesView = FindLeftFilesView(view);
                var scroller = filesView.FindAncestorOfType<ScrollViewer>()!;
                filesView.Focus();
                FlushRender();

                // Unfiltered Refresh() (F5) preserves marks, cursor, and scrolled-away offset.
                Assert.True(filesView.TrySelectItem(vm.Left.Files[4]));
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                var marks = filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray();
                Assert.Equal(2, vm.Left.MarkedItemCount);
                for (var i = 0; i < 4; i++)
                {
                    view.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
                }
                FlushRender();
                var cursorName = vm.Left.CursorItem?.Name;
                var maxOffset = Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height);
                scroller.Offset = new Vector(0, Math.Clamp(50 * filesView.RowHeight, 100, maxOffset));
                FlushRender();
                var unfilteredOffset = scroller.Offset.Y;
                Assert.True(unfilteredOffset > 200);

                vm.Left.Refresh();
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/a");
                FlushRender();
                Assert.Equal(cursorName, vm.Left.CursorItem?.Name);
                Assert.Equal(marks, filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Equal(2, vm.Left.MarkedItemCount);
                Assert.Equal(unfilteredOffset, scroller.Offset.Y, 1);

                // Unfiltered RefreshWithoutFocusAsync() picks up new file while preserving state.
                entries.Add(new FileOrDirectory
                {
                    Name = "zz-added.txt",
                    FullPath = "/a/zz-added.txt",
                    LastWriteTime = Timestamp.FromDateTime(new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc)),
                    File = new PlainFile { SizeBytes = 42 },
                });
                await vm.Left.RefreshWithoutFocusAsync();
                FlushRender();
                Assert.Contains(vm.Left.Files, f => f.Name == "zz-added.txt");
                Assert.Equal(cursorName, vm.Left.CursorItem?.Name);
                Assert.Equal(marks, filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Equal(unfilteredOffset, scroller.Offset.Y, 1);

                // Filtered F5 Refresh preserves live filtered cursor/marks/scroll without clobbering unfiltered saved offset.
                Assert.True(vm.Left.HandleText("file-0"));
                FlushRender();
                Assert.True(vm.Left.Files.Count > 50);
                var filteredTarget = vm.Left.Files[40];
                Assert.True(filesView.TrySelectItem(filteredTarget));
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                var filteredMarks = filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray();
                Assert.Single(filteredMarks);
                var filteredCursor = vm.Left.CursorItem?.Name;
                var filteredMax = Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height);
                scroller.Offset = new Vector(0, Math.Clamp(scroller.Offset.Y + 30, 0, filteredMax));
                FlushRender();
                var filteredOffset = scroller.Offset.Y;
                Assert.True(filteredOffset > 0);
                Assert.NotEqual(unfilteredOffset, filteredOffset, 1);

                vm.Left.Refresh();
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/a");
                FlushRender();
                Assert.Equal("file-0", vm.Left.Filter);
                Assert.Equal(filteredCursor, vm.Left.CursorItem?.Name);
                Assert.Equal(filteredMarks, filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Equal(filteredOffset, scroller.Offset.Y, 1);

                Assert.True(vm.Left.Tabs[0].TryGetViewState("/a", out var cachedAfterFilteredRefresh));
                Assert.Equal(unfilteredOffset, cachedAfterFilteredRefresh.ScrollOffsetY, 1);
            }
            finally
            {
                view.DataContext = null;
                view.Close();
            }
        });
    }

    [Fact]
    public async Task CustomFilesView_RestoreViewState_Standalone_ClearsStaleMarksAndDrainsPendingOffset()
    {
        var map = new Dictionary<string, List<FileOrDirectory>>(StringComparer.Ordinal)
        {
            ["/a"] = MakeFiles("/a", 80),
        };
        var provider = new MapProvider("/a", map);

        await _avalonia.OnUiThreadAsync(async () =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 1000, Height = 460 };
            view.Show();
            try
            {
                await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == "/a");
                var filesView = FindLeftFilesView(view);
                var scroller = filesView.FindAncestorOfType<ScrollViewer>()!;
                filesView.Focus();
                FlushRender();

                // Establish two stale marks.
                Assert.True(filesView.TrySelectItem(vm.Left.Files[1]));
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                Assert.Equal(2, filesView.MarkedItems.GetItems().Count());

                var markedChangedCount = 0;
                filesView.MarkedSelectionChanged += (_, _) => markedChangedCount++;

                // Direct standalone call (no pending OnItemsCollectionReplaced callback):
                // clears stale marks, fires MarkedSelectionChanged, and applies scroll offset immediately.
                var item50 = vm.Left.Files[50];
                var item3 = vm.Left.Files[3];
                Assert.True(filesView.RestoreViewState(item50, [item3], 320, ensureCursorVisible: false));
                Assert.Equal(1, markedChangedCount);
                Assert.Equal([item3.Name], filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Equal(320, scroller.Offset.Y, 1);

                // Calling again with identical marks does not spuriously fire MarkedSelectionChanged.
                filesView.RestoreViewState(item50, [item3], 320, ensureCursorVisible: false);
                Assert.Equal(1, markedChangedCount);

                // Calling with null marks clears the remaining mark and fires MarkedSelectionChanged.
                Assert.True(filesView.RestoreViewState(item50, null, null, ensureCursorVisible: false));
                Assert.Equal(2, markedChangedCount);
                Assert.Empty(filesView.MarkedItems.GetItems());

                // Behavioral check that _pendingScrollOffsetY was NOT left latched:
                // scroll away to 0 so item50 is off-screen, then trigger OnLayoutModeOrSizeChanged.
                // If _pendingScrollOffsetY were still latched, EnsureCursorVisible() would be skipped.
                scroller.Offset = new Vector(0, 0);
                FlushRender();
                Assert.Equal(0, scroller.Offset.Y);
                filesView.ThumbnailSize = 256;
                FlushRender();
                var item50Bounds = filesView.GetItemBounds(50);
                Assert.True(
                    item50Bounds.Top >= scroller.Offset.Y - 0.5
                    && item50Bounds.Bottom <= scroller.Offset.Y + scroller.Viewport.Height + 0.5,
                    $"Expected item50 [{item50Bounds.Top}, {item50Bounds.Bottom}] to be scrolled into view [{scroller.Offset.Y}, {scroller.Offset.Y + scroller.Viewport.Height}].");

                // Reloading an already-empty collection and calling RestoreViewState does not throw or latch offset.
                filesView.ItemsSource.Clear();
                FlushRender();
                filesView.ItemsSource.Clear();
                Assert.True(filesView.RestoreViewState(null, null, 200, ensureCursorVisible: false));
                Assert.Equal(0, scroller.Offset.Y);
            }
            finally
            {
                view.DataContext = null;
                view.Close();
            }
        });
    }

    [Fact]
    public void CustomFilesView_OnLayoutModeOrSizeChanged_DoesNotClobberPendingScrollRestore()
    {
        _avalonia.OnUiThread(() =>
        {
            var items = MakeFiles("/a", 120)
                .Select(f => new FileViewModel(f))
                .ToList();

            // Case A: Details mode, ThumbnailSize change while collection scroll update is pending.
            var filesViewA = new CustomFilesView
            {
                ViewMode = PaneViewMode.Details,
                ThumbnailSize = 128,
            };
            var scrollerA = new ScrollViewer
            {
                Content = filesViewA,
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Visible,
            };
            var windowA = new Window { Content = scrollerA, Width = 1000, Height = 460 };
            windowA.Show();
            try
            {
                filesViewA.ItemsSource.Load(items);
                FlushRender();
                var maxOffsetA = Math.Max(0, scrollerA.Extent.Height - scrollerA.Viewport.Height);
                var targetOffsetA = Math.Clamp(60 * filesViewA.RowHeight, 200, maxOffsetA);
                Assert.True(targetOffsetA > 200);

                filesViewA.ItemsSource.Load(items);
                Assert.True(filesViewA.RestoreViewState(items[2], null, targetOffsetA, ensureCursorVisible: false));
                filesViewA.ThumbnailSize = 256;
                FlushRender();
                Assert.True(
                    Math.Abs(targetOffsetA - scrollerA.Offset.Y) <= 1.0,
                    $"Case A (ThumbnailSize change): expected offset {targetOffsetA}, got {scrollerA.Offset.Y} (cursorBounds={filesViewA.GetItemBounds(2)}).");
            }
            finally
            {
                windowA.Close();
            }

            // Case B: ViewMode change while collection scroll update is pending.
            var filesViewB = new CustomFilesView
            {
                ViewMode = PaneViewMode.Details,
                ThumbnailSize = 128,
            };
            var scrollerB = new ScrollViewer
            {
                Content = filesViewB,
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Visible,
            };
            var windowB = new Window { Content = scrollerB, Width = 1000, Height = 460 };
            windowB.Show();
            try
            {
                filesViewB.ItemsSource.Load(items);
                FlushRender();
                var targetOffsetB = 1140.0;

                filesViewB.ItemsSource.Load(items);
                Assert.True(filesViewB.RestoreViewState(items[2], null, targetOffsetB, ensureCursorVisible: false));
                filesViewB.ViewMode = PaneViewMode.Thumbnails;
                FlushRender();
                var maxOffsetB = Math.Max(0, scrollerB.Extent.Height - scrollerB.Viewport.Height);
                var expectedB = Math.Clamp(targetOffsetB, 0, maxOffsetB);
                Assert.True(
                    Math.Abs(expectedB - scrollerB.Offset.Y) <= 1.0,
                    $"Case B (ViewMode change): expected offset {expectedB}, got {scrollerB.Offset.Y} (maxOffset={maxOffsetB}, cursorBounds={filesViewB.GetItemBounds(2)}).");
            }
            finally
            {
                windowB.Close();
            }

            return true;
        });
    }

    [Fact]
    public async Task Refresh_WhileIsLoading_DoesNotResurrectStaleCachedViewState()
    {
        var map = new Dictionary<string, List<FileOrDirectory>>(StringComparer.Ordinal)
        {
            ["/a"] = MakeFiles("/a", 80),
            ["/b"] = [],
        };
        TaskCompletionSource<DirectoryListing>? gate = null;
        var provider = new MapProvider("/a", map, listingInterceptor: (path, ct) =>
        {
            if (path == "/a" && gate is { } currentGate)
            {
                return currentGate.Task.WaitAsync(ct);
            }

            return null;
        });

        await _avalonia.OnUiThreadAsync(async () =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 1000, Height = 460 };
            view.Show();
            try
            {
                await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == "/a");
                var filesView = FindLeftFilesView(view);
                var scroller = filesView.FindAncestorOfType<ScrollViewer>()!;
                filesView.Focus();
                FlushRender();

                var tabA = vm.Left.Tabs[0];

                // Establish a stale cached DirectoryViewState on tabA for /a (marks, cursor on row 50, scrolled offset).
                Assert.True(filesView.TrySelectItem(vm.Left.Files[2]));
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                Assert.Equal(2, vm.Left.MarkedItemCount);
                for (var i = 0; i < 46; i++)
                {
                    view.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
                }
                FlushRender();
                Assert.Equal(2, vm.Left.MarkedItemCount);
                var staleCursorName = vm.Left.CursorItem?.Name;
                var staleOffset = scroller.Offset.Y;
                Assert.True(staleOffset > 200);

                // Open empty tabB so switching back to tabA starts with _allEntries empty and IsLoading = true.
                vm.Left.OpenNewTab("/b");
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/b");
                FlushRender();
                Assert.DoesNotContain(vm.Left.Files, f => f is not ParentDirectoryFileViewModel);

                // Hold /a reload open while switching back to tabA.
                gate = new TaskCompletionSource<DirectoryListing>(TaskCreationOptions.RunContinuationsAsynchronously);
                vm.Left.SelectTab(tabA);
                await WaitUntilAsync(() => vm.Left.IsLoading && vm.Left.CurrentPath == "/a");
                Assert.True(tabA.TryGetViewState("/a", out _));

                // Pressing F5 (Refresh) while IsLoading must NOT resurrect tabA's stale cached view state.
                gate = null;
                vm.Left.Refresh();
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/a");
                FlushRender();

                Assert.Equal(0, vm.Left.MarkedItemCount);
                Assert.Empty(filesView.MarkedItems.GetItems());
                Assert.NotEqual(staleCursorName, vm.Left.CursorItem?.Name);
                Assert.Equal(0, scroller.Offset.Y);
            }
            finally
            {
                view.DataContext = null;
                view.Close();
            }
        });
    }

    [Fact]
    public void PaneTabViewModel_RewriteViewStatePaths_CollisionPrefersNewlyRewrittenEntry()
    {
        var tab = new PaneTabViewModel("/old", _ => { }, _ => { });
        var sort = TabSortSpec.None;

        // /new is saved AFTER /old, so /new is closer to LRU head than /old.
        tab.SaveViewState("/old", new DirectoryViewState(111, "/old/a", "a", [], PaneViewMode.Details, 128, sort));
        tab.SaveViewState("/new", new DirectoryViewState(222, "/new/stale", "stale", [], PaneViewMode.Details, 128, sort));

        Assert.True(tab.RewritePathPrefix("/old", "/new"));
        Assert.False(tab.TryGetViewState("/old", out _));
        Assert.True(tab.TryGetViewState("/new", out var result));
        Assert.Equal(111, result.ScrollOffsetY);
        Assert.Equal("/new/a", result.CursorFullPath);

        // Also verify reverse LRU order (/old more recent than /new).
        tab.SaveViewState("/new2", new DirectoryViewState(333, "/new2/stale", "stale", [], PaneViewMode.Details, 128, sort));
        tab.SaveViewState("/old2", new DirectoryViewState(444, "/old2/b", "b", [], PaneViewMode.Details, 128, sort));

        Assert.True(tab.RewritePathPrefix("/old2", "/new2"));
        Assert.False(tab.TryGetViewState("/old2", out _));
        Assert.True(tab.TryGetViewState("/new2", out var result2));
        Assert.Equal(444, result2.ScrollOffsetY);
        Assert.Equal("/new2/b", result2.CursorFullPath);
    }

    [Fact]
    public void PaneTabViewModel_ViewStateKeyComparer_TrimsWhitespace_AndPreservesSymmetry()
    {
        var tab = new PaneTabViewModel("/", _ => { }, _ => { });
        var sort = TabSortSpec.None;

        tab.SaveViewState("  /trim/dir/  ", new DirectoryViewState(75, null, null, [], PaneViewMode.Details, 128, sort));
        Assert.True(tab.TryGetViewState("/trim/dir", out var trimmed));
        Assert.Equal(75, trimmed.ScrollOffsetY);
        Assert.True(tab.TryGetViewState("  /trim/dir/ ", out var trimmedAgain));
        Assert.Equal(75, trimmedAgain.ScrollOffsetY);

        tab.SaveViewState("  computer://  ", new DirectoryViewState(90, null, null, [], PaneViewMode.Details, 128, sort));
        Assert.True(tab.TryGetViewState("COMPUTER:///", out var computer));
        Assert.Equal(90, computer.ScrollOffsetY);

        var comparer = PaneTabViewModel.ViewStateKeyComparer.Instance;
        Assert.True(comparer.Equals(null, null));
        Assert.False(comparer.Equals("/a", null));
        Assert.False(comparer.Equals(null, "/a"));

        (string A, string B, bool ExpectedEqual)[] pairs =
        [
            ("C:/Foo", "c:/foo", true),
            ("//Server/Share", "//server/share", true),
            ("computer://", "COMPUTER://", true),
            ("/Foo", "/foo", false),
            ("C:/foo", "/foo", false),
            ("//server/share", "/server/share", false),
            ("computer://", "/computer", false),
        ];

        foreach (var (a, b, expectedEqual) in pairs)
        {
            Assert.Equal(expectedEqual, comparer.Equals(a, b));
            Assert.Equal(expectedEqual, comparer.Equals(b, a));
            if (expectedEqual)
            {
                Assert.Equal(comparer.GetHashCode(a), comparer.GetHashCode(b));
            }
        }

        Assert.True(PaneTabViewModel.AreSameViewStatePath(" //Server/Share/Docs/ ", @"\\server\share\docs"));
        Assert.True(PaneTabViewModel.AreSameViewStatePath(" computer:// ", "COMPUTER:///"));
        Assert.False(PaneTabViewModel.AreSameViewStatePath("/Case/Sensitive", "/case/sensitive"));
        Assert.False(PaneTabViewModel.AreSameViewStatePath("   ", "/a"));
        Assert.False(PaneTabViewModel.AreSameViewStatePath(null, "/a"));
    }

    [Fact]
    public async Task BuildHistoryRestore_UncAndComputerRoot_CaseInsensitiveParentMatch()
    {
        var uncParentLower = "//server/share";
        var uncChildMixed = "//Server/Share/Docs";
        var computerChild = "C:\\";

        var map = new Dictionary<string, List<FileOrDirectory>>(StringComparer.Ordinal)
        {
            [uncParentLower] = [], // Empty on initial leave so no saved view state exists for parent.
            [uncChildMixed] = MakeFiles(uncChildMixed, 3),
            [FileSystemPath.ComputerRootPath] = [], // Empty on initial leave so fallback cursor is exercised.
            [computerChild] = MakeFiles(computerChild, 2),
        };
        var parentOverrides = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [uncChildMixed] = "//SERVER/SHARE",
            [computerChild] = "COMPUTER:///",
        };
        var provider = new MapProvider(uncParentLower, map, parentOverrides);

        await _avalonia.OnUiThreadAsync(async () =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 1000, Height = 460 };
            view.Show();
            try
            {
                await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == uncParentLower);

                // Navigate to mixed-case UNC child while parent is empty (no saved state).
                vm.Left.NavigateToPath(uncChildMixed);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == uncChildMixed);

                // Now populate parent and go back -> case-insensitive parent match selects Docs as cursor.
                var uncParentEntries = MakeFiles(uncParentLower, 50);
                uncParentEntries.Add(MakeDir(uncChildMixed, "Docs"));
                map[uncParentLower] = uncParentEntries;

                vm.Left.GoBack();
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == uncParentLower);
                FlushRender();
                Assert.Equal("Docs", vm.Left.CursorItem?.Name);

                // Repeat for computer:// root with mixed-case parent override COMPUTER:///.
                vm.Left.NavigateToPath(FileSystemPath.ComputerRootPath);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == FileSystemPath.ComputerRootPath);
                vm.Left.NavigateToPath(computerChild);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == computerChild);

                map[FileSystemPath.ComputerRootPath] = MakeDrives(20, includeC: true);
                vm.Left.GoBack();
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == FileSystemPath.ComputerRootPath);
                FlushRender();
                Assert.Equal(computerChild, vm.Left.CursorItem?.FullPath);
            }
            finally
            {
                view.DataContext = null;
                view.Close();
            }
        });
    }

    [Fact]
    public async Task EnterInlineSearchEmptyState_FromComputerRoot_RestoresDriveSortAndScrollOffset()
    {
        var map = new Dictionary<string, List<FileOrDirectory>>(StringComparer.Ordinal)
        {
            [FileSystemPath.ComputerRootPath] = MakeDrives(45, includeC: false),
        };
        var provider = new MapProvider(FileSystemPath.ComputerRootPath, map);

        await _avalonia.OnUiThreadAsync(async () =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 1000, Height = 460 };
            view.Show();
            try
            {
                await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == FileSystemPath.ComputerRootPath);
                var filesView = FindLeftFilesView(view);
                var scroller = filesView.FindAncestorOfType<ScrollViewer>()!;
                filesView.Focus();
                FlushRender();

                vm.Left.ToggleSort(FileColumnIds.FreeSpace);
                FlushRender();
                Assert.Equal(FileColumnIds.FreeSpace, vm.Left.ActiveSort.ColumnId);

                Assert.True(filesView.TrySelectItem(vm.Left.Files[35]));
                FlushRender();
                var capturedCursor = vm.Left.CursorItem?.Name;
                var capturedOffset = scroller.Offset.Y;
                Assert.True(capturedOffset > 0);

                // Ctrl+F -> empty inline search -> Esc immediately.
                vm.Left.OpenOrFocusInlineSearch(seedContentPrefix: false);
                FlushRender();
                Assert.Equal(PaneListingMode.InlineSearch, vm.Left.ListingMode);

                vm.Left.ExitInlineSearch();
                await WaitUntilAsync(() => vm.Left.ListingMode == PaneListingMode.Directory && !vm.Left.IsLoading);
                FlushRender();

                Assert.Equal(FileSystemPath.ComputerRootPath, vm.Left.CurrentPath);
                Assert.Equal(FileColumnIds.FreeSpace, vm.Left.ActiveSort.ColumnId);
                Assert.Equal(capturedCursor, vm.Left.CursorItem?.Name);
                Assert.Equal(capturedOffset, scroller.Offset.Y, 1);

                // Ctrl+F -> run a search query -> ExitInlineSearch restores drive sort and scroll offset.
                vm.Left.OpenOrFocusInlineSearch(seedContentPrefix: false);
                FlushRender();
                var searchTask = vm.Left.StartInlineSearchAsync(new PaneSearchSpec(FileSystemPath.ComputerRootPath, "drive", IsContentMode: false));
                await WaitUntilAsync(() => searchTask.IsCompleted && !vm.Left.SearchContext.IsSearching);
                await searchTask;
                FlushRender();

                vm.Left.ExitInlineSearch();
                await WaitUntilAsync(() => vm.Left.ListingMode == PaneListingMode.Directory && !vm.Left.IsLoading);
                FlushRender();

                Assert.Equal(FileSystemPath.ComputerRootPath, vm.Left.CurrentPath);
                Assert.Equal(FileColumnIds.FreeSpace, vm.Left.ActiveSort.ColumnId);
                Assert.Equal(capturedCursor, vm.Left.CursorItem?.Name);
                Assert.Equal(capturedOffset, scroller.Offset.Y, 1);
            }
            finally
            {
                view.DataContext = null;
                view.Close();
            }
        });
    }

    private static List<FileOrDirectory> MakeDrives(int count, bool includeC)
    {
        var now = Timestamp.FromDateTime(new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc));
        var list = new List<FileOrDirectory>(count + (includeC ? 1 : 0));
        if (includeC)
        {
            list.Add(new FileOrDirectory
            {
                Name = "C:\\",
                FullPath = "C:\\",
                LastWriteTime = now,
                Directory = new CrabCommander.Directory
                {
                    DriveInfo = new DriveVolumeMetadata
                    {
                        Label = "System",
                        DriveType = "Fixed",
                        FileSystem = "NTFS",
                        TotalBytes = 500_000_000_000,
                        FreeBytes = 250_000_000_000,
                        IsReady = true,
                    },
                },
            });
        }

        for (var i = 1; i <= count; i++)
        {
            var path = $"/mnt/drive-{i:D2}";
            list.Add(new FileOrDirectory
            {
                Name = $"Drive {i:D2}",
                FullPath = path,
                LastWriteTime = now,
                Directory = new CrabCommander.Directory
                {
                    DriveInfo = new DriveVolumeMetadata
                    {
                        Label = $"Volume {i:D2}",
                        DriveType = "Fixed",
                        FileSystem = "ext4",
                        TotalBytes = 1_000_000_000L * (i + 1),
                        FreeBytes = 1_000_000_000L * ((count - i) + 1),
                        IsReady = true,
                    },
                },
            });
        }

        return list;
    }

    private static MapProvider BuildLargeTreeProvider(out string targetSubName)
    {
        targetSubName = "target-sub";
        var entries = MakeFiles("/parent", 90);
        entries.Insert(65, MakeDir($"/parent/{targetSubName}", targetSubName));
        var map = new Dictionary<string, List<FileOrDirectory>>(StringComparer.Ordinal)
        {
            ["/parent"] = entries,
            [$"/parent/{targetSubName}"] = MakeFiles($"/parent/{targetSubName}", 4),
        };
        return new MapProvider("/parent", map);
    }

    private static List<FileOrDirectory> MakeFiles(string dir, int count)
    {
        var now = Timestamp.FromDateTime(new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc));
        var list = new List<FileOrDirectory>(count);
        for (var i = 1; i <= count; i++)
        {
            var name = $"file-{i:D3}.txt";
            list.Add(new FileOrDirectory
            {
                Name = name,
                FullPath = dir == "/" ? $"/{name}" : $"{dir}/{name}",
                LastWriteTime = now,
                File = new PlainFile { SizeBytes = i * 100 },
            });
        }
        return list;
    }

    private static FileOrDirectory MakeDir(string fullPath, string name) => new()
    {
        Name = name,
        FullPath = fullPath,
        LastWriteTime = Timestamp.FromDateTime(new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc)),
        Directory = new CrabCommander.Directory(),
    };

    private static CustomFilesView FindLeftFilesView(MainView view) =>
        view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == "LeftPane")
            .GetVisualDescendants().OfType<CustomFilesView>().Single();

    private static Point RowCenterInWindow(CustomFilesView filesView, int rowIndex, Window window)
    {
        var topLeft = filesView.TranslatePoint(new Point(0, 0), window)
            ?? throw new InvalidOperationException("CustomFilesView is not attached to window.");
        return new Point(topLeft.X + 80, topLeft.Y + rowIndex * filesView.RowHeight + filesView.RowHeight / 2.0);
    }

    private static void FlushRender()
    {
        Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition())
            {
                return;
            }

            await Task.Delay(10);
        }

        Dispatcher.UIThread.RunJobs();
        Assert.True(condition(), $"Condition was not met within {timeoutMs}ms.");
    }

    private sealed class MapProvider(
        string defaultPath,
        Dictionary<string, List<FileOrDirectory>> map,
        IReadOnlyDictionary<string, string?>? parentOverrides = null,
        Func<string, CancellationToken, Task<DirectoryListing>?>? listingInterceptor = null) : IFileProvider
    {
        public Task Connect() => Task.CompletedTask;
        public string GetDefaultPathSync() => defaultPath;
        public Task<string> GetDefaultPath() => Task.FromResult(defaultPath);
        public Task<string> GetDefaultPath(CancellationToken cancellationToken) => Task.FromResult(defaultPath);
        public Task<IReadOnlyList<DriveVolume>> GetDrives() => Task.FromResult<IReadOnlyList<DriveVolume>>([]);
        public Task<IReadOnlyList<DriveVolume>> GetDrives(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<DriveVolume>>([]);

        public Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) =>
            Task.FromResult<IEnumerable<FileOrDirectory>>(
                map.TryGetValue(fullPath, out var entries) ? entries : []);

        public Task<DirectoryListing> GetDirectoryListing(string fullPath) =>
            GetDirectoryListing(fullPath, CancellationToken.None);

        public Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken)
        {
            if (listingInterceptor?.Invoke(fullPath, cancellationToken) is { } intercepted)
            {
                return intercepted;
            }

            var entries = map.TryGetValue(fullPath, out var list) ? list.ToList() : [];
            string? parent;
            if (parentOverrides is not null && parentOverrides.TryGetValue(fullPath, out var overrideParent))
            {
                parent = overrideParent;
            }
            else
            {
                parent = FileSystemPath.GetParentDirectory(fullPath);
            }

            return Task.FromResult(new DirectoryListing(fullPath, parent, entries));
        }

        public Task<TransferResult> TransferFiles(TransferRequest request, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<string> CreateDirectory(string parentPath, string name, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<string> Rename(string sourceFullPath, string newName, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<DeleteResult> DeleteFiles(DeleteRequest request, IProgress<DeleteProgress>? progress = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<TreeSizeSummary> CalculateSize(IReadOnlyList<string> fullPaths, IProgress<TreeSizeSummary>? progress = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<VolumeSpaceInfo?> GetVolumeSpace(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult<VolumeSpaceInfo?>(null);
        public Task<FileRangeResult> ReadFileRange(string fullPath, long offset, int length, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<SearchCapabilities> GetSearchCapabilities(CancellationToken cancellationToken = default) =>
            Task.FromResult(SearchCapabilities.InternalOnlyDefault);

        public IAsyncEnumerable<SearchFilesBatch> SearchFiles(SearchFilesQuery query, CancellationToken cancellationToken = default) =>
            EmptyAsync<SearchFilesBatch>();

        public IAsyncEnumerable<SearchContentBatch> SearchContent(SearchContentQuery query, CancellationToken cancellationToken = default) =>
            EmptyAsync<SearchContentBatch>();

        private static async IAsyncEnumerable<T> EmptyAsync<T>()
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}
