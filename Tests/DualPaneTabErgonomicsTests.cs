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
using System.Reflection;
using System.Runtime.CompilerServices;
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
using CrabCommander.UI.Commands;
using CrabCommander.UI.Models;
using CrabCommander.UI.Themes;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Google.Protobuf.WellKnownTypes;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CrabCommander.Tests;

[Collection(HeadlessAvaloniaCollection.Name)]
public class DualPaneTabErgonomicsTests : IDisposable
{
    private readonly HeadlessAvaloniaFixture _avalonia;
    private readonly string _root;
    private readonly string _dbPath;

    public DualPaneTabErgonomicsTests(HeadlessAvaloniaFixture avalonia)
    {
        _avalonia = avalonia;
        _root = Path.Combine(Path.GetTempPath(), $"CrabCommander.TabErgonomics.{Guid.NewGuid():N}");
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
        var now = Timestamp.FromDateTime(new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc));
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
            Dir("/delta", "delta"),
            FileEntry("/alpha/one.txt", "one.txt"),
            FileEntry("/alpha/two.log", "two.log"),
            FileEntry("/beta/three.txt", "three.txt"),
            FileEntry("/gamma/four.txt", "four.txt"),
            FileEntry("/delta/five.txt", "five.txt"),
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

    [Fact]
    public void PinAndUnpin_GroupsPinnedTabsOnLeft_AndEnforcesZoneBoundariesOnMove()
    {
        RunOnUi(() =>
        {
            using var vm = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), null, null);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            var t0 = vm.Left.ActiveTab;
            var t1 = vm.Left.OpenNewTab("/alpha");
            var t2 = vm.Left.OpenNewTab("/beta");
            var t3 = vm.Left.OpenNewTab("/gamma");
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.Tabs.Count == 4);

            // Pin t2 -> moves to index 0
            Assert.True(vm.Left.TogglePinTab(t2));
            Assert.False(vm.Left.SetTabPinned(t2, true));
            Assert.Equal([t2, t0, t1, t3], vm.Left.Tabs);
            Assert.Equal(1, vm.Left.PinnedTabCount);

            // Pin t3 -> moves to end of pinned group (index 1)
            Assert.True(vm.Left.TogglePinTab(t3));
            Assert.Equal([t2, t3, t0, t1], vm.Left.Tabs);
            Assert.Equal(2, vm.Left.PinnedTabCount);

            // Cannot move across pinned/unpinned boundary
            Assert.False(vm.Left.MoveTab(1, 2));
            Assert.False(vm.Left.MoveTab(2, 1));
            Assert.Equal([t2, t3, t0, t1], vm.Left.Tabs);

            // CanExecute reflects zone boundary
            vm.Left.SelectTab(t3);
            Assert.True(vm.Left.CanMoveActiveTabLeft);
            Assert.False(vm.Left.CanMoveActiveTabRight);
            vm.Left.SelectTab(t0);
            Assert.False(vm.Left.CanMoveActiveTabLeft);
            Assert.True(vm.Left.CanMoveActiveTabRight);

            // Reordering within pinned group works
            Assert.True(vm.Left.MoveTab(0, 1));
            Assert.Equal([t3, t2, t0, t1], vm.Left.Tabs);

            // Reordering within unpinned group works
            Assert.True(vm.Left.MoveTab(2, 3));
            Assert.Equal([t3, t2, t1, t0], vm.Left.Tabs);

            // Unpin t3 -> moves to start of unpinned group (index 1)
            Assert.True(vm.Left.TogglePinTab(t3));
            Assert.False(vm.Left.SetTabPinned(t3, false));
            Assert.Equal([t2, t3, t1, t0], vm.Left.Tabs);
            Assert.Equal(1, vm.Left.PinnedTabCount);
        });
    }

    [Fact]
    public void PinnedTabs_AreImmuneToAllCloseActions_AndAllowFreeNavigation()
    {
        RunOnUi(() =>
        {
            using var vm = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), null, null);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            var t0 = vm.Left.ActiveTab;
            var t1 = vm.Left.OpenNewTab("/alpha");
            var t2 = vm.Left.OpenNewTab("/beta");
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.Tabs.Count == 3);

            vm.Left.SetTabPinned(t0, true);
            vm.Left.SetTabPinned(t1, true);
            Assert.Equal([t0, t1, t2], vm.Left.Tabs);

            // CanClose is false on pinned tabs, true on unpinned tab when Tabs.Count > 1
            Assert.False(t0.CanClose);
            Assert.False(t1.CanClose);
            Assert.True(t2.CanClose);

            // Active pinned tab cannot be closed
            vm.Left.SelectTab(t0);
            Assert.False(vm.Left.CanCloseActiveTab);
            Assert.False(vm.Left.CloseTab(t0));
            Assert.False(vm.Left.CloseActiveTab());
            Assert.Equal(3, vm.Left.Tabs.Count);

            // Pinned tabs allow free folder navigation
            vm.Left.NavigateToPath("/delta");
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/delta");
            Assert.Equal("/delta", t0.Path);
            Assert.True(t0.IsPinned);

            // DuplicateTab on a pinned tab creates an unpinned copy in the unpinned zone
            var dup = vm.Left.DuplicateTab(t0);
            Assert.False(dup.IsPinned);
            Assert.Equal(2, vm.Left.Tabs.IndexOf(dup));
            Assert.Equal([t0, t1, dup, t2], vm.Left.Tabs);

            // CloseOtherTabs keeps pinned tabs AND the target tab
            Assert.True(vm.Left.CanCloseOtherTabs(t2));
            vm.Left.CloseOtherTabs(t2);
            Assert.Equal([t0, t1, t2], vm.Left.Tabs);

            // CloseTabsToRight from pinned t0 preserves pinned t1 and closes unpinned t2
            Assert.True(vm.Left.CanCloseTabsToRight(t0));
            vm.Left.CloseTabsToRight(t0);
            Assert.Equal([t0, t1], vm.Left.Tabs);

            // With only pinned tabs left, CloseOtherTabs and CloseTabsToRight are disabled and no-ops
            Assert.False(vm.Left.CanCloseOtherTabs(t0));
            Assert.False(vm.Left.CanCloseTabsToRight(t0));
            vm.Left.CloseOtherTabs(t0);
            vm.Left.CloseTabsToRight(t0);
            Assert.Equal([t0, t1], vm.Left.Tabs);
            Assert.True(vm.Left.CanReopenClosedTab); // from closing dup and t2
        });
    }

    [Fact]
    public void PinnedTabs_PersistAcrossRestart_AndRestoreOutOfOrderRowsPartitionedLeft()
    {
        RunOnUi(() =>
        {
            var settings = CreateSettingsService();
            using (var vm = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), settings, null, ServerScopeKey.Mock))
            {
                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

                var alpha = vm.Left.OpenNewTab("/alpha");
                var beta = vm.Left.OpenNewTab("/beta");
                WaitUntil(() => !vm.Left.IsLoading && vm.Left.Tabs.Count == 3);

                vm.Left.SetTabPinned(beta, true);
                vm.Left.SetTabPinned(alpha, true);
                vm.SaveTabSession();
            }

            using (var reopened = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), CreateSettingsService(), null, ServerScopeKey.Mock))
            {
                WaitUntil(() => !reopened.IsLoading && !reopened.Left.IsLoading && !reopened.Right.IsLoading);
                Assert.Equal(["/beta", "/alpha", "/foo/bar"], reopened.Left.Tabs.Select(t => t.Path).ToArray());
                Assert.Equal([true, true, false], reopened.Left.Tabs.Select(t => t.IsPinned).ToArray());
                Assert.Equal(2, reopened.Left.PinnedTabCount);
            }

            // Simulate out-of-order rows in DB: RestoreTabsAsync stably partitions pinned left
            using var vm2 = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), null, null);
            WaitUntil(() => !vm2.IsLoading && !vm2.Left.IsLoading);
            _ = vm2.Left.RestoreTabsAsync([
                new SavedTab("/alpha", IsActive: false, IsPinned: false),
                new SavedTab("/beta", IsActive: true, IsPinned: true),
                new SavedTab("/gamma", IsActive: false, IsPinned: false),
                new SavedTab("/delta", IsActive: false, IsPinned: true),
            ]);
            WaitUntil(() => !vm2.Left.IsLoading && vm2.Left.Tabs.Count == 4);
            Assert.Equal(["/beta", "/delta", "/alpha", "/gamma"], vm2.Left.Tabs.Select(t => t.Path).ToArray());
            Assert.Equal([true, true, false, false], vm2.Left.Tabs.Select(t => t.IsPinned).ToArray());
            Assert.Equal("/beta", vm2.Left.ActiveTab.Path);
        });
    }

    [Fact]
    public void PinTabUI_ShowsThumbtack_HidesCloseButton_KeepsTabBarHeightUnchanged_AndBlocksMiddleClickAndCtrlW()
    {
        RunOnUi(() =>
        {
            using var vm = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            var leftPane = FindPane(view, "LeftPane");
            var tabBar = leftPane.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "TabBar");
            var t0 = vm.Left.ActiveTab;
            var t1 = vm.Left.OpenNewTab("/alpha");
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.Tabs.Count == 2);
            Dispatcher.UIThread.RunJobs();
            view.UpdateLayout();
            var heightBeforePin = tabBar.Bounds.Height;

            // Pin t0
            vm.Left.SetTabPinned(t0, true);
            Dispatcher.UIThread.RunJobs();
            view.UpdateLayout();
            var heightAfterPin = tabBar.Bounds.Height;

            Assert.Equal(heightBeforePin, heightAfterPin);

            var tabBorders = leftPane.GetVisualDescendants()
                .OfType<Border>()
                .Where(b => b.Classes.Contains("tabItem"))
                .ToList();
            Assert.Equal(2, tabBorders.Count);

            var pinnedPinIcon = tabBorders[0].GetVisualDescendants().OfType<TextBlock>().Single(tb => tb.Name == "TabPinIcon");
            var pinnedCloseBtn = tabBorders[0].GetVisualDescendants().OfType<Button>().Single(b => b.Name == "TabCloseButton");
            var unpinnedPinIcon = tabBorders[1].GetVisualDescendants().OfType<TextBlock>().Single(tb => tb.Name == "TabPinIcon");
            var unpinnedCloseBtn = tabBorders[1].GetVisualDescendants().OfType<Button>().Single(b => b.Name == "TabCloseButton");

            Assert.True(pinnedPinIcon.IsVisible);
            Assert.Equal(UiIcons.Thumbtack, pinnedPinIcon.Text);
            Assert.False(pinnedCloseBtn.IsVisible);
            Assert.False(unpinnedPinIcon.IsVisible);
            Assert.True(unpinnedCloseBtn.IsVisible);

            // Middle-clicking pinned tab does NOT close it
            var pinnedCenter = CenterInWindow(tabBorders[0], view);
            view.MouseDown(pinnedCenter, MouseButton.Middle);
            view.MouseUp(pinnedCenter, MouseButton.Middle);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, vm.Left.Tabs.Count);

            // Ctrl/Cmd+W on active pinned tab does NOT close it
            vm.Left.SelectTab(t0);
            FindFilesView(leftPane).Focus();
            Dispatcher.UIThread.RunJobs();
            view.KeyPress(Key.W, HeadlessAvaloniaFixture.CommandRawModifier, PhysicalKey.W, "w");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, vm.Left.Tabs.Count);

            view.Close();
        });
    }

    [Fact]
    public void ReopenClosedTab_RestoresPathSortViewModeThumbnailSizeFilterAndClampedIndex()
    {
        RunOnUi(() =>
        {
            using var vm = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            Assert.False(vm.Left.CanReopenClosedTab);
            Assert.Null(vm.Left.ReopenClosedTab());

            var t0 = vm.Left.ActiveTab;
            var t1 = vm.Left.OpenNewTab("/alpha");
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/alpha");
            vm.Left.SetSort(new TabSortSpec(FileColumnIds.Size, SortDirection.Descending));
            vm.Left.SetViewMode(PaneViewMode.ThumbnailsOverlay);
            vm.Left.SetThumbnailSize(256);
            Assert.True(vm.Left.HandleText("one"));

            var t2 = vm.Left.OpenNewTab("/beta");
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/beta");

            // Close t1 (index 1)
            Assert.True(vm.Left.CloseTab(t1));
            Assert.Equal(1, vm.Left.ClosedTabCount);
            Assert.True(vm.Left.CanReopenClosedTab);

            // Pin both remaining tabs so original index 1 is now clamped to pinnedCount (2)
            vm.Left.SetTabPinned(t0, true);
            vm.Left.SetTabPinned(t2, true);

            FindFilesView(FindPane(view, "LeftPane")).Focus();
            Dispatcher.UIThread.RunJobs();
            view.KeyPress(Key.T, HeadlessAvaloniaFixture.CommandRawModifier | RawInputModifiers.Shift, PhysicalKey.T, null);
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.Tabs.Count == 3);

            var restored = vm.Left.ActiveTab;
            Assert.Equal(2, vm.Left.Tabs.IndexOf(restored));
            Assert.False(restored.IsPinned);
            Assert.Equal("/alpha", restored.Path);
            Assert.Equal(new TabSortSpec(FileColumnIds.Size, SortDirection.Descending), restored.Sort);
            Assert.Equal(PaneViewMode.ThumbnailsOverlay, restored.ViewMode);
            Assert.Equal(256, restored.ThumbnailSize);
            Assert.Equal("one", vm.Left.Filter);
            Assert.False(vm.Left.CanReopenClosedTab);

            view.Close();
        });
    }

    [Fact]
    public void ReopenClosedTab_IsBoundedToMaxClosedTabs()
    {
        RunOnUi(() =>
        {
            using var vm = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), null, null);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            for (var i = 0; i < PaneViewModel.MaxClosedTabs + 5; i++)
            {
                var path = i % 2 == 0 ? "/alpha" : "/beta";
                var tab = vm.Left.OpenNewTab(path);
                Assert.True(vm.Left.CloseTab(tab));
            }

            Assert.Equal(PaneViewModel.MaxClosedTabs, vm.Left.ClosedTabCount);
        });
    }

    [Fact]
    public void SwapPanes_SwapsTabsFiltersViewStateClosedStackAndInlineSearch_KeepsFocus_Persists_AndRefusesDuringTransfer()
    {
        RunOnUi(() =>
        {
            var settings = CreateSettingsService();
            using (var vm = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), settings, null, ServerScopeKey.Mock))
            {
                var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
                view.Show();
                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

                // Set up Left: pinned /alpha + active /beta with filter & closed tab /gamma
                var leftAlpha = vm.Left.OpenNewTab("/alpha");
                var leftBeta = vm.Left.OpenNewTab("/beta");
                var leftGamma = vm.Left.OpenNewTab("/gamma");
                WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/gamma");
                vm.Left.SetTabPinned(leftAlpha, true);
                vm.Left.CloseTab(leftGamma); // closed stack has /gamma
                vm.Left.SelectTab(leftBeta);
                WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/beta");
                vm.Left.SetViewMode(PaneViewMode.Thumbnails);
                vm.Left.SetThumbnailSize(256);
                Assert.True(vm.Left.HandleText("thr"));

                // Set up Right: /delta in inline search mode
                vm.Right.NavigateToPath("/delta");
                WaitUntil(() => !vm.Right.IsLoading && vm.Right.CurrentPath == "/delta");
                vm.Right.OpenOrFocusInlineSearch(seedContentPrefix: false);
                var searchSpec = new PaneSearchSpec("/delta", "ext:txt", IsContentMode: false);
                _ = vm.Right.StartInlineSearchAsync(searchSpec, recordHistory: true);
                WaitUntil(() => !vm.Right.SearchContext.IsSearching && vm.Right.IsInlineSearchMode);

                // Focus Left pane before swap
                var leftList = FindFilesView(FindPane(view, "LeftPane"));
                leftList.Focus();
                Dispatcher.UIThread.RunJobs();
                Assert.Same(vm.Left, vm.ActivePane);

                // Safety check: refuse swap while IsTransferring is true
                var isTransferringProp = typeof(PaneViewModel).GetProperty(nameof(PaneViewModel.IsTransferring))!;
                isTransferringProp.GetSetMethod(nonPublic: true)!.Invoke(vm.Right, [true]);
                Assert.False(vm.CanSwapPanes);
                Assert.False(vm.SwapPanes());
                isTransferringProp.GetSetMethod(nonPublic: true)!.Invoke(vm.Right, [false]);
                Assert.True(vm.CanSwapPanes);

                // Swap via Ctrl/Cmd+U
                view.KeyPress(Key.U, HeadlessAvaloniaFixture.CommandRawModifier, PhysicalKey.U, "u");
                Dispatcher.UIThread.RunJobs();

                // Focus stays on Left physical pane
                Assert.Same(vm.Left, vm.ActivePane);

                // Left now holds Right's inline search state
                Assert.True(vm.Left.IsInlineSearchMode);
                Assert.Equal("/delta", vm.Left.CurrentPath);
                Assert.Equal("ext:txt", vm.Left.SearchContext.ActiveSpec?.RawQuery);
                Assert.Equal(0, vm.Left.ClosedTabCount);

                // Right now holds Left's pinned /alpha, active /beta, filter "thr", view mode, thumbnail size, and closed stack
                Assert.False(vm.Right.IsInlineSearchMode);
                Assert.Equal("/beta", vm.Right.CurrentPath);
                Assert.Equal("thr", vm.Right.Filter);
                Assert.Equal(PaneViewMode.Thumbnails, vm.Right.ViewMode);
                Assert.Equal(256, vm.Right.ThumbnailSize);
                Assert.Equal(1, vm.Right.PinnedTabCount);
                Assert.Equal(1, vm.Right.ClosedTabCount);
                Assert.True(vm.Right.Tabs[0].IsPinned);
                Assert.Equal("/alpha", vm.Right.Tabs[0].Path);

                // Swapped tab CloseCommand routes to its new owning pane (Right, not Left!)
                var rightCountBefore = vm.Right.Tabs.Count;
                var leftCountBefore = vm.Left.Tabs.Count;
                var unpinnedTabOnRight = vm.Right.Tabs.First(t => !t.IsPinned && t.Path == "/foo/bar");
                unpinnedTabOnRight.CloseCommand.Execute(null);
                Assert.Equal(rightCountBefore - 1, vm.Right.Tabs.Count);
                Assert.Equal(leftCountBefore, vm.Left.Tabs.Count);

                view.Close();
            }

            // Reopen and verify swapped session was persisted
            using var reopened = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), CreateSettingsService(), null, ServerScopeKey.Mock);
            WaitUntil(() => !reopened.IsLoading && !reopened.Left.IsLoading && !reopened.Right.IsLoading);
            Assert.Equal("/delta", reopened.Left.ActiveTab.Path);
            Assert.Equal("/alpha", reopened.Right.Tabs[0].Path);
            Assert.True(reopened.Right.Tabs[0].IsPinned);
            Assert.Equal("/beta", reopened.Right.ActiveTab.Path);
        });
    }

    [Fact]
    public void OpenFolderInOppositePane_NavigatesOppositeWithoutStealingFocus_WorksForComputerRoot_AndDisablesInSearch()
    {
        RunOnUi(() =>
        {
            using var vm = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            var leftList = FindFilesView(FindPane(view, "LeftPane"));
            leftList.Focus();
            Dispatcher.UIThread.RunJobs();

            vm.Left.NavigateToPath("/alpha");
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/alpha");
            Assert.True(vm.CanOpenFolderInOppositePane);

            // Alt+I navigates right pane to /alpha while keeping focus on left
            view.KeyPress(Key.I, RawInputModifiers.Alt, PhysicalKey.I, null);
            WaitUntil(() => !vm.Right.IsLoading && vm.Right.CurrentPath == "/alpha");
            Assert.Same(vm.Left, vm.ActivePane);
            Assert.True(leftList.IsFocused);

            // Works for computer://
            vm.Left.NavigateToPath(FileSystemPath.ComputerRootPath);
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.IsComputerRoot);
            Assert.True(vm.CanOpenFolderInOppositePane);
            view.KeyPress(Key.I, RawInputModifiers.Alt, PhysicalKey.I, null);
            WaitUntil(() => !vm.Right.IsLoading && vm.Right.IsComputerRoot);
            Assert.Same(vm.Left, vm.ActivePane);

            // Disabled during inline search
            vm.Left.NavigateToPath("/beta");
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/beta");
            vm.Left.OpenOrFocusInlineSearch(seedContentPrefix: false);
            WaitUntil(() => vm.Left.IsInlineSearchMode);
            Assert.False(vm.CanOpenFolderInOppositePane);
            Assert.False(vm.OpenFolderInOppositePaneCommand.CanExecute(null));

            view.Close();
        });
    }

    [Fact]
    public void Commands_Menus_ContextMenu_AndShortcutsHelp_WireAllTabAndPaneActions()
    {
        RunOnUi(() =>
        {
            using var vm = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), null, null, isCompactMenuBarSupportedOverride: true);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            // Command Palette registry
            var allIds = vm.Commands.Ids.ToHashSet(StringComparer.Ordinal);
            Assert.Contains(CommandIds.TogglePinTab, allIds);
            Assert.Contains(CommandIds.ReopenClosedTab, allIds);
            Assert.Contains(CommandIds.SwapPanes, allIds);
            Assert.Contains(CommandIds.OpenFolderInOppositePane, allIds);

            // Menu bar
            var menus = vm.BuildMenuBarSpecs();
            var tabsMenu = menus.Single(m => m.Header == "Tabs").Children;
            Assert.Contains(tabsMenu, c => c.Header == "Reopen Closed Tab" && !c.IsEnabled);
            Assert.Contains(tabsMenu, c => c.Header == "Pin Tab");

            vm.Left.SetTabPinned(vm.Left.ActiveTab, true);
            tabsMenu = vm.BuildMenuBarSpecs().Single(m => m.Header == "Tabs").Children;
            Assert.Contains(tabsMenu, c => c.Header == "Unpin Tab");

            var goMenu = menus.Single(m => m.Header == "Go").Children;
            Assert.Contains(goMenu, c => c.Header == "Swap Panes" && c.IsEnabled);
            Assert.Contains(goMenu, c => c.Header == "Open Folder in Opposite Pane" && c.IsEnabled);

            // Tab context menu shows Unpin Tab on pinned tab
            var ctxMenu = vm.Left.BuildTabContextMenuSpecs(vm.Left.ActiveTab);
            Assert.Contains(ctxMenu, c => c.Header == "Unpin Tab" && c.IconGlyph == UiIcons.Thumbtack);
            Assert.Contains(ctxMenu, c => c.Header == "Reopen Closed Tab");

            // Shortcuts dialog
            var shortcuts = new KeyboardShortcutsDialogViewModel(isCompactMenuBarSupported: true).Shortcuts;
            Assert.Contains(shortcuts, s => s.Action == "Reopen Closed Tab" && s.Shortcut == CommandGestures.ReopenClosedTab);
            Assert.Contains(shortcuts, s => s.Action == "Swap Panes" && s.Shortcut == CommandGestures.SwapPanes);
            Assert.Contains(shortcuts, s => s.Action == "Open Folder in Opposite Pane" && s.Shortcut == CommandGestures.OpenFolderInOppositePane);
        });
    }

    [Fact]
    public void ReopenClosedTab_AfterCloseOtherTabsAndCloseTabsToRight_SkipsPinnedAndBlankPaths()
    {
        RunOnUi(() =>
        {
            using var vm = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), null, null);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            var pinned = vm.Left.ActiveTab;
            vm.Left.SetTabPinned(pinned, true);
            var alpha = vm.Left.OpenNewTab("/alpha");
            var beta = vm.Left.OpenNewTab("/beta");
            var gamma = vm.Left.OpenNewTab("/gamma");
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.Tabs.Count == 4);

            // Blank tab path is skipped when closed (clear path after switching away so SaveActiveTabState does not repopulate it)
            var blank = vm.Left.OpenNewTab();
            vm.Left.SelectTab(gamma);
            blank.Path = "   ";
            Assert.True(vm.Left.CloseTab(blank));
            Assert.Equal(0, vm.Left.ClosedTabCount);

            // CloseTabsToRight from alpha closes beta and gamma; pinned untouched
            vm.Left.CloseTabsToRight(alpha);
            Assert.Equal([pinned, alpha], vm.Left.Tabs);
            Assert.Equal(2, vm.Left.ClosedTabCount);

            // Reopen restores gamma then beta
            var reopened1 = vm.Left.ReopenClosedTab();
            Assert.NotNull(reopened1);
            Assert.Equal("/gamma", reopened1!.Path);
            var reopened2 = vm.Left.ReopenClosedTab();
            Assert.NotNull(reopened2);
            Assert.Equal("/beta", reopened2!.Path);

            // CloseOtherTabs(alpha) keeps pinned and alpha, pushes the other two unpinned tabs
            vm.Left.CloseOtherTabs(alpha);
            Assert.Equal([pinned, alpha], vm.Left.Tabs);
            Assert.Equal(2, vm.Left.ClosedTabCount);
        });
    }

    [Fact]
    public void DragReorder_PreventsCrossingPinnedBoundary()
    {
        RunOnUi(() =>
        {
            using var vm = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            var t0 = vm.Left.ActiveTab;
            var t1 = vm.Left.OpenNewTab("/alpha");
            var t2 = vm.Left.OpenNewTab("/beta");
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.Tabs.Count == 3);
            vm.Left.SetTabPinned(t0, true);
            vm.Left.SetTabPinned(t1, true);
            Dispatcher.UIThread.RunJobs();
            view.UpdateLayout();

            var leftPane = FindPane(view, "LeftPane");
            var tabBorders = leftPane.GetVisualDescendants()
                .OfType<Border>()
                .Where(b => b.Classes.Contains("tabItem"))
                .ToList();
            Assert.Equal(3, tabBorders.Count);

            // Drag pinned t0 across unpinned t2 -> stops inside pinned zone (before t2)
            var start = CenterInWindow(tabBorders[0], view);
            var end = CenterInWindow(tabBorders[2], view);
            view.MouseDown(start, MouseButton.Left);
            view.MouseMove(new Point(end.X + 20, end.Y), RawInputModifiers.LeftMouseButton);
            view.MouseUp(new Point(end.X + 20, end.Y), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            Assert.Same(t2, vm.Left.Tabs[2]);
            Assert.True(vm.Left.Tabs[0].IsPinned);
            Assert.True(vm.Left.Tabs[1].IsPinned);
            Assert.False(vm.Left.Tabs[2].IsPinned);

            view.Close();
        });
    }

    private sealed class GatedDirectoryProvider : FakeFileProvider
    {
        private readonly Dictionary<string, IReadOnlyList<FileOrDirectory>> _listings;
        private readonly string _gatedPath;
        private readonly TaskCompletionSource<bool> _gateStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _releaseGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _gatedAttempts;

        public GatedDirectoryProvider(Dictionary<string, IReadOnlyList<FileOrDirectory>> listings, string gatedPath)
            : base(listings.Values.SelectMany(x => x))
        {
            _listings = listings;
            _gatedPath = gatedPath;
        }

        public int GatedAttempts => Volatile.Read(ref _gatedAttempts);

        public Task GateStarted => _gateStarted.Task;

        public void ReleaseGate() => _releaseGate.TrySetResult(true);

        public override async Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.Equals(fullPath, _gatedPath, StringComparison.Ordinal))
            {
                var attempt = Interlocked.Increment(ref _gatedAttempts);
                if (attempt == 1)
                {
                    _gateStarted.TrySetResult(true);
                    await _releaseGate.Task.WaitAsync(cancellationToken);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            var entries = _listings.TryGetValue(fullPath, out var list) ? list : [];
            return new DirectoryListing(fullPath, FileSystemPath.GetParentDirectory(fullPath), entries.ToList());
        }
    }

    [Fact]
    public void SwapPanes_DuringInFlightDirectoryLoad_RestartsNavigationOnDestinationPane()
    {
        RunOnUi(() =>
        {
            var now = Timestamp.FromDateTime(new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc));
            var defaultEntries = new FileOrDirectory[]
            {
                new() { Name = "default-file.txt", FullPath = "/foo/bar/default-file.txt", LastWriteTime = now, File = new PlainFile { SizeBytes = 10 } },
            };
            var gammaEntries = new FileOrDirectory[]
            {
                new() { Name = "four.txt", FullPath = "/gamma/four.txt", LastWriteTime = now, File = new PlainFile { SizeBytes = 20 } },
            };

            var provider = new GatedDirectoryProvider(new Dictionary<string, IReadOnlyList<FileOrDirectory>>(StringComparer.Ordinal)
            {
                ["/foo/bar"] = defaultEntries,
                ["/gamma"] = gammaEntries,
            }, "/gamma");

            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            Assert.Contains(vm.Left.Files, f => f.Name == "default-file.txt");
            Assert.Contains(vm.Right.Files, f => f.Name == "default-file.txt");

            // Start an in-flight directory load on Left (/gamma is gated).
            vm.Left.OpenNewTab("/gamma");
            WaitUntil(() => provider.GatedAttempts >= 1 && vm.Left.IsLoading);
            Assert.Equal("/gamma", vm.Left.CurrentPath);

            // Swap panes while /gamma load is still in flight on Left.
            Assert.True(vm.SwapPanes());
            provider.ReleaseGate();

            // Right must restart and complete loading /gamma with four.txt; Left must stay cleanly on /foo/bar.
            WaitUntil(() => !vm.Right.IsLoading && vm.Right.CurrentPath == "/gamma" && vm.Right.Files.Any(f => f.Name == "four.txt"));
            Assert.Equal(2, provider.GatedAttempts);
            Assert.Equal("/foo/bar", vm.Left.CurrentPath);
            Assert.False(vm.Left.IsLoading);
            Assert.Contains(vm.Left.Files, f => f.Name == "default-file.txt");
            Assert.DoesNotContain(vm.Left.Files, f => f.Name == "four.txt");
        });
    }

    [Fact]
    public void SwapPanes_RaisesInlineSearchUiProperties_AndUpdatesUiOverlays()
    {
        RunOnUi(() =>
        {
            using var vm = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            // Put Left into inline search mode with empty query so starter hints overlay is visible.
            vm.Left.OpenOrFocusInlineSearch(seedContentPrefix: false);
            WaitUntil(() => vm.Left.IsInlineSearchMode && vm.Left.IsSearchEmptyQuery);
            Dispatcher.UIThread.RunJobs();

            var leftHints = FindPane(view, "LeftPane").GetVisualDescendants().OfType<StackPanel>().Single(p => p.Name == "SearchStarterHintsPanel");
            var rightHints = FindPane(view, "RightPane").GetVisualDescendants().OfType<StackPanel>().Single(p => p.Name == "SearchStarterHintsPanel");
            Assert.True(leftHints.IsVisible);
            Assert.False(rightHints.IsVisible);

            var leftRaised = new HashSet<string>(StringComparer.Ordinal);
            var rightRaised = new HashSet<string>(StringComparer.Ordinal);
            vm.Left.PropertyChanged += (_, e) => { if (e.PropertyName is not null) leftRaised.Add(e.PropertyName); };
            vm.Right.PropertyChanged += (_, e) => { if (e.PropertyName is not null) rightRaised.Add(e.PropertyName); };

            Assert.True(vm.SwapPanes());
            Dispatcher.UIThread.RunJobs();

            foreach (var prop in new[]
            {
                nameof(PaneViewModel.IsInlineContentSearchMode),
                nameof(PaneViewModel.IsSearchEmptyQuery),
                nameof(PaneViewModel.HasNoMatchesWithDefaultExclusions),
                nameof(PaneViewModel.SearchNoMatchesHintText),
            })
            {
                Assert.Contains(prop, leftRaised);
                Assert.Contains(prop, rightRaised);
            }

            Assert.False(vm.Left.IsSearchEmptyQuery);
            Assert.True(vm.Right.IsSearchEmptyQuery);
            Assert.False(leftHints.IsVisible);
            Assert.True(rightHints.IsVisible);

            view.Close();
        });
    }

    [Fact]
    public void SwapPanes_DuringPendingInlineSearchDebounce_RestartsSearchOnDestinationPane()
    {
        var searchRoot = Path.Combine(_root, "debounce-search");
        System.IO.Directory.CreateDirectory(searchRoot);
        File.WriteAllText(Path.Combine(searchRoot, "target-match.txt"), "hello");
        File.WriteAllText(Path.Combine(searchRoot, "other.log"), "world");

        RunOnUi(() =>
        {
            using var vm = new MainViewModel(new LocalFileProvider(), Disposable.Empty, new DialogService(), CreateSettingsService(), null, ServerScopeKey.Local);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            vm.Left.NavigateToPath(searchRoot);
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == searchRoot);

            vm.Left.OpenOrFocusInlineSearch(seedContentPrefix: false);
            WaitUntil(() => vm.Left.IsInlineSearchMode);

            // Schedule a debounced search (executeImmediately: false) and swap immediately before debounce fires.
            vm.Left.UpdateInlineSearchQueryText("target-match", executeImmediately: false);
            Assert.True(vm.SwapPanes());

            // Left must be back in normal directory mode; Right must restart and execute the pending search.
            Assert.False(vm.Left.IsInlineSearchMode);
            Assert.True(vm.Right.IsInlineSearchMode);
            Assert.Equal("target-match", vm.Right.SearchContext.ActiveSpec?.RawQuery);

            WaitUntil(() => !vm.Right.SearchContext.IsSearching && vm.Right.Files.Any(f => f.Name == "target-match.txt"), timeoutMs: 6000);
            Assert.DoesNotContain(vm.Right.Files, f => f.Name == "other.log");
            Assert.Contains(vm.Right.ActiveTab.GetHistorySnapshot(), h => h.Title.Contains("target-match", StringComparison.Ordinal));
            Assert.Contains("target-match", vm.Right.SearchBar.RecentQueries);
        });
    }

    [Fact]
    public void SwapPanes_RebindsFileViewModelActivated_SoSwappedRowNavigatesNewOwningPane()
    {
        RunOnUi(() =>
        {
            using var vm = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), null, null);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            vm.Right.NavigateToPath("/beta");
            WaitUntil(() => !vm.Right.IsLoading && vm.Right.CurrentPath == "/beta");

            Assert.True(vm.SwapPanes());
            Assert.Equal("/beta", vm.Left.CurrentPath);
            Assert.Equal("/foo/bar", vm.Right.CurrentPath);

            var alphaEntry = vm.Right.Files.Single(f => f.Name == "alpha");
            Assert.NotNull(alphaEntry.Activated);
            alphaEntry.Activated!.Execute(alphaEntry);

            WaitUntil(() => !vm.Right.IsLoading && vm.Right.CurrentPath == "/alpha");
            Assert.Equal("/beta", vm.Left.CurrentPath);
        });
    }

    [Fact]
    public void SwapPanes_DuringInFlightNavigateToPath_AndGoBack_PreservesTargetAndHistoryIndex()
    {
        RunOnUi(() =>
        {
            var now = Timestamp.FromDateTime(new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc));
            var defaultEntries = new FileOrDirectory[]
            {
                new() { Name = "default-file.txt", FullPath = "/foo/bar/default-file.txt", LastWriteTime = now, File = new PlainFile { SizeBytes = 10 } },
            };
            var betaEntries = new FileOrDirectory[]
            {
                new() { Name = "three.txt", FullPath = "/beta/three.txt", LastWriteTime = now, File = new PlainFile { SizeBytes = 15 } },
            };
            var gammaEntries = new FileOrDirectory[]
            {
                new() { Name = "four.txt", FullPath = "/gamma/four.txt", LastWriteTime = now, File = new PlainFile { SizeBytes = 20 } },
            };

            var gammaProvider = new GatedDirectoryProvider(new Dictionary<string, IReadOnlyList<FileOrDirectory>>(StringComparer.Ordinal)
            {
                ["/foo/bar"] = defaultEntries,
                ["/beta"] = betaEntries,
                ["/gamma"] = gammaEntries,
            }, "/gamma");

            using (var vm = new MainViewModel(gammaProvider, Disposable.Empty, new DialogService(), null, null))
            {
                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

                vm.Right.NavigateToPath("/beta");
                WaitUntil(() => !vm.Right.IsLoading && vm.Right.CurrentPath == "/beta");

                // NavigateToPath leaves CurrentPath at "/foo/bar" while "/gamma" is in flight.
                vm.Left.NavigateToPath("/gamma");
                WaitUntil(() => gammaProvider.GatedAttempts >= 1 && vm.Left.IsLoading);
                Assert.Equal("/foo/bar", vm.Left.CurrentPath);

                Assert.True(vm.SwapPanes());
                gammaProvider.ReleaseGate();

                WaitUntil(() => !vm.Right.IsLoading && vm.Right.CurrentPath == "/gamma" && vm.Right.Files.Any(f => f.Name == "four.txt"));
                Assert.Equal(2, gammaProvider.GatedAttempts);
                Assert.Equal("/beta", vm.Left.CurrentPath);
                Assert.Contains(vm.Left.Files, f => f.Name == "three.txt");
            }

            // GoBack during an in-flight load of "/foo/bar" must preserve HistoryIndexToCommit across SwapPanes.
            var backGated = new DeferredBackProvider(new Dictionary<string, IReadOnlyList<FileOrDirectory>>(StringComparer.Ordinal)
            {
                ["/foo/bar"] = defaultEntries,
                ["/gamma"] = gammaEntries,
            });
            using (var vm = new MainViewModel(backGated, Disposable.Empty, new DialogService(), null, null))
            {
                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);
                vm.Left.NavigateToPath("/gamma");
                WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/gamma");
                Assert.True(vm.Left.CanGoBack);
                Assert.False(vm.Left.CanGoForward);

                backGated.ArmGate("/foo/bar");
                vm.Left.GoBack();
                WaitUntil(() => backGated.GatedAttempts >= 1 && vm.Left.IsLoading);
                Assert.Equal("/gamma", vm.Left.CurrentPath);

                Assert.True(vm.SwapPanes());
                backGated.ReleaseGate();

                WaitUntil(() => !vm.Right.IsLoading && vm.Right.CurrentPath == "/foo/bar");
                Assert.False(vm.Right.CanGoBack);
                Assert.True(vm.Right.CanGoForward);
                Assert.Contains(vm.Right.Files, f => f.Name == "default-file.txt");
            }
        });
    }

    private sealed class DeferredBackProvider : FakeFileProvider
    {
        private readonly Dictionary<string, IReadOnlyList<FileOrDirectory>> _listings;
        private string? _armedPath;
        private TaskCompletionSource<bool>? _releaseGate;
        private int _gatedAttempts;

        public DeferredBackProvider(Dictionary<string, IReadOnlyList<FileOrDirectory>> listings)
            : base(listings.Values.SelectMany(x => x))
        {
            _listings = listings;
        }

        public int GatedAttempts => Volatile.Read(ref _gatedAttempts);

        public void ArmGate(string path)
        {
            _armedPath = path;
            _releaseGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Interlocked.Exchange(ref _gatedAttempts, 0);
        }

        public void ReleaseGate() => _releaseGate?.TrySetResult(true);

        public override async Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_armedPath is not null && string.Equals(fullPath, _armedPath, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _gatedAttempts);
                if (_releaseGate is { } gate && !gate.Task.IsCompleted)
                {
                    await gate.Task.WaitAsync(cancellationToken);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            var entries = _listings.TryGetValue(fullPath, out var list) ? list : [];
            return new DirectoryListing(fullPath, FileSystemPath.GetParentDirectory(fullPath), entries.ToList());
        }
    }

    [Fact]
    public void SwapPanes_TransfersSearchRankScores_AcrossSnapshotAndGroupModeRebuild()
    {
        var searchRoot = Path.Combine(_root, "rank-score-search");
        System.IO.Directory.CreateDirectory(searchRoot);
        File.WriteAllText(Path.Combine(searchRoot, "ranked.txt"), "needle");

        RunOnUi(() =>
        {
            using var vm = new MainViewModel(new LocalFileProvider(), Disposable.Empty, new DialogService(), CreateSettingsService(), null, ServerScopeKey.Local);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            vm.Left.NavigateToPath(searchRoot);
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == searchRoot);

            var spec = new PaneSearchSpec(searchRoot, "ranked", IsContentMode: false);
            _ = vm.Left.StartInlineSearchAsync(spec, recordHistory: true);
            WaitUntil(() => !vm.Left.SearchContext.IsSearching && vm.Left.Files.OfType<SearchResultFileViewModel>().Any());

            var sr = vm.Left.Files.OfType<SearchResultFileViewModel>().Single(r => r.Name == "ranked.txt");
            vm.Left.Search.RecordRankScore(sr, 1234);
            Assert.Equal(1234, vm.Left.Search.GetRankScore(sr));

            Assert.True(vm.SwapPanes());

            Assert.Equal(0, vm.Left.Search.GetRankScore(sr));
            Assert.Equal(1234, vm.Right.Search.GetRankScore(sr));

            var snapshot = vm.Right.Search.BuildSnapshot(vm.Right.SearchContext.ActiveSpec!, vm.Right.Files, vm.Right.SearchContext.Stats);
            Assert.Equal(1234, snapshot.Items.Single(i => i.Entry.Name == "ranked.txt").RankScore);

            var rebuilt = vm.Right.Search.RebuildForGroupMode(vm.Right.Files, isContentMode: false, isGrouped: false, vm.Right.ActiveTab.SelectCommand);
            var rebuiltSr = rebuilt.OfType<SearchResultFileViewModel>().Single(r => r.Name == "ranked.txt");
            Assert.Equal(1234, vm.Right.Search.GetRankScore(rebuiltSr));
        });
    }

    private sealed class StreamingSearchAndGatedDirProvider : FakeFileProvider, IFileProvider
    {
        private readonly Dictionary<string, IReadOnlyList<FileOrDirectory>> _listings;
        private readonly FileOrDirectory _searchHit;
        private string? _armedPath;
        private TaskCompletionSource<bool>? _releaseGate;
        private int _gatedAttempts;
        private int _searchCalls;
        private int _searchCancellations;
        private readonly TaskCompletionSource<bool> _searchCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public StreamingSearchAndGatedDirProvider(
            Dictionary<string, IReadOnlyList<FileOrDirectory>> listings,
            FileOrDirectory searchHit)
            : base(listings.Values.SelectMany(x => x))
        {
            _listings = listings;
            _searchHit = searchHit;
        }

        public int GatedAttempts => Volatile.Read(ref _gatedAttempts);
        public int SearchCalls => Volatile.Read(ref _searchCalls);
        public int SearchCancellations => Volatile.Read(ref _searchCancellations);

        public void ArmDirectoryGate(string path)
        {
            _armedPath = path;
            _releaseGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Interlocked.Exchange(ref _gatedAttempts, 0);
        }

        public void ReleaseDirectoryGate() => _releaseGate?.TrySetResult(true);

        public override async Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_armedPath is not null && string.Equals(fullPath, _armedPath, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _gatedAttempts);
                if (_releaseGate is { } gate && !gate.Task.IsCompleted)
                {
                    await gate.Task.WaitAsync(cancellationToken);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            var entries = _listings.TryGetValue(fullPath, out var list) ? list : [];
            return new DirectoryListing(fullPath, FileSystemPath.GetParentDirectory(fullPath), entries.ToList());
        }

        public async IAsyncEnumerable<SearchFilesBatch> SearchFiles(
            SearchFilesQuery query,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _searchCalls);
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            yield return new SearchFilesBatch(
                [new CrabCommander.Common.Search.SearchFileHit(_searchHit, 100, [])],
                new CrabCommander.Common.Search.SearchProgressStats { EntriesScanned = 1, MatchesFound = 1 },
                IsFinal: false);

            var cancelled = false;
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
                Interlocked.Increment(ref _searchCancellations);
                _searchCancelled.TrySetResult(true);
            }

            if (cancelled)
            {
                throw new OperationCanceledException(cancellationToken);
            }
        }
    }

    [Fact]
    public void SwapPanes_DuringInFlightRevealInFolderAndGoBackFromInlineSearch_CancelsSearchAndReplaysNavigation()
    {
        RunOnUi(() =>
        {
            var now = Timestamp.FromDateTime(new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc));
            var foundEntry = new FileOrDirectory
            {
                Name = "found.txt",
                FullPath = "/alpha/found.txt",
                LastWriteTime = now,
                File = new PlainFile { SizeBytes = 42 },
            };
            var defaultEntries = new FileOrDirectory[]
            {
                new() { Name = "default-file.txt", FullPath = "/foo/bar/default-file.txt", LastWriteTime = now, File = new PlainFile { SizeBytes = 10 } },
            };
            var alphaEntries = new FileOrDirectory[] { foundEntry };
            var betaEntries = new FileOrDirectory[]
            {
                new() { Name = "three.txt", FullPath = "/beta/three.txt", LastWriteTime = now, File = new PlainFile { SizeBytes = 15 } },
            };

            // Case 1: RevealInFolder started while inline search is actively streaming.
            var revealProvider = new StreamingSearchAndGatedDirProvider(
                new Dictionary<string, IReadOnlyList<FileOrDirectory>>(StringComparer.Ordinal)
                {
                    ["/foo/bar"] = defaultEntries,
                    ["/alpha"] = alphaEntries,
                    ["/beta"] = betaEntries,
                },
                foundEntry);

            using (var vm = new MainViewModel(revealProvider, Disposable.Empty, new DialogService(), null, null))
            {
                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

                _ = vm.Left.StartInlineSearchAsync(new PaneSearchSpec("/foo/bar", "found", IsContentMode: false), recordHistory: true);
                WaitUntil(() =>
                    revealProvider.SearchCalls == 1
                    && vm.Left.IsInlineSearchMode
                    && vm.Left.SearchContext.IsSearching
                    && vm.Left.Files.OfType<SearchResultFileViewModel>().Any(f => f.Name == "found.txt"));

                var hit = vm.Left.Files.OfType<SearchResultFileViewModel>().Single(f => f.Name == "found.txt");
                revealProvider.ArmDirectoryGate("/alpha");
                _ = vm.Left.RevealInFolder(hit);

                WaitUntil(() => revealProvider.GatedAttempts >= 1 && vm.Left.IsLoading);
                Assert.True(vm.Left.IsInlineSearchMode);
                Assert.False(vm.Left.SearchContext.IsSearching);
                Assert.Equal("Cancelled · 1 result", vm.Left.SearchContext.StatusSummaryText);
                Assert.True(revealProvider.SearchCancellations >= 1);

                Assert.True(vm.SwapPanes());
                Assert.True(vm.Right.IsInlineSearchMode);
                Assert.False(vm.Right.SearchContext.IsSearching);
                Assert.Equal("Cancelled · 1 result", vm.Right.SearchContext.StatusSummaryText);
                revealProvider.ReleaseDirectoryGate();

                WaitUntil(() =>
                    !vm.Right.IsLoading
                    && !vm.Right.IsInlineSearchMode
                    && vm.Right.CurrentPath == "/alpha"
                    && vm.Right.Files.Any(f => f.Name == "found.txt"));

                Assert.Equal(2, revealProvider.GatedAttempts);
                Assert.Equal(1, revealProvider.SearchCalls);
                Assert.False(vm.Right.SearchContext.IsSearching);
                Assert.False(vm.Left.SearchContext.IsSearching);
                Assert.False(vm.Left.IsInlineSearchMode);
                Assert.Equal("/foo/bar", vm.Left.CurrentPath);
                Assert.Contains(vm.Left.Files, f => f.Name == "default-file.txt");
            }

            // Case 2: GoBack started while inline search is actively streaming.
            var backProvider = new StreamingSearchAndGatedDirProvider(
                new Dictionary<string, IReadOnlyList<FileOrDirectory>>(StringComparer.Ordinal)
                {
                    ["/foo/bar"] = defaultEntries,
                    ["/alpha"] = alphaEntries,
                    ["/beta"] = betaEntries,
                },
                foundEntry);

            using (var vm = new MainViewModel(backProvider, Disposable.Empty, new DialogService(), null, null))
            {
                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

                vm.Left.NavigateToPath("/beta");
                WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/beta");

                _ = vm.Left.StartInlineSearchAsync(new PaneSearchSpec("/beta", "found", IsContentMode: false), recordHistory: true);
                WaitUntil(() =>
                    backProvider.SearchCalls == 1
                    && vm.Left.IsInlineSearchMode
                    && vm.Left.SearchContext.IsSearching);

                backProvider.ArmDirectoryGate("/beta");
                vm.Left.GoBack();

                WaitUntil(() => backProvider.GatedAttempts >= 1 && vm.Left.IsLoading);
                Assert.True(vm.Left.IsInlineSearchMode);
                Assert.False(vm.Left.SearchContext.IsSearching);
                Assert.StartsWith("Cancelled · ", vm.Left.SearchContext.StatusSummaryText, StringComparison.Ordinal);
                Assert.DoesNotContain("Searching", vm.Left.SearchContext.StatusSummaryText, StringComparison.OrdinalIgnoreCase);
                Assert.True(backProvider.SearchCancellations >= 1);

                Assert.True(vm.SwapPanes());
                Assert.True(vm.Right.IsInlineSearchMode);
                Assert.False(vm.Right.SearchContext.IsSearching);
                Assert.StartsWith("Cancelled · ", vm.Right.SearchContext.StatusSummaryText, StringComparison.Ordinal);
                Assert.DoesNotContain("Searching", vm.Right.SearchContext.StatusSummaryText, StringComparison.OrdinalIgnoreCase);
                backProvider.ReleaseDirectoryGate();

                WaitUntil(() =>
                    !vm.Right.IsLoading
                    && !vm.Right.IsInlineSearchMode
                    && vm.Right.CurrentPath == "/beta"
                    && vm.Right.Files.Any(f => f.Name == "three.txt"));

                Assert.Equal(2, backProvider.GatedAttempts);
                Assert.Equal(1, backProvider.SearchCalls);
                Assert.False(vm.Right.SearchContext.IsSearching);
                Assert.True(vm.Right.CanGoBack);
                Assert.True(vm.Right.CanGoForward);
                Assert.False(vm.Left.IsInlineSearchMode);
                Assert.Equal("/foo/bar", vm.Left.CurrentPath);
            }

            // Case 3: Escape/CancelNavigation() during RevealInFolder leaves pane in InlineSearch with cancelled summary (no stale "Searching...").
            var cancelProvider = new StreamingSearchAndGatedDirProvider(
                new Dictionary<string, IReadOnlyList<FileOrDirectory>>(StringComparer.Ordinal)
                {
                    ["/foo/bar"] = defaultEntries,
                    ["/alpha"] = alphaEntries,
                    ["/beta"] = betaEntries,
                },
                foundEntry);

            using (var vm = new MainViewModel(cancelProvider, Disposable.Empty, new DialogService(), null, null))
            {
                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

                _ = vm.Left.StartInlineSearchAsync(new PaneSearchSpec("/foo/bar", "found", IsContentMode: false), recordHistory: true);
                WaitUntil(() =>
                    cancelProvider.SearchCalls == 1
                    && vm.Left.IsInlineSearchMode
                    && vm.Left.SearchContext.IsSearching
                    && vm.Left.Files.OfType<SearchResultFileViewModel>().Any(f => f.Name == "found.txt"));

                var hit = vm.Left.Files.OfType<SearchResultFileViewModel>().Single(f => f.Name == "found.txt");
                cancelProvider.ArmDirectoryGate("/alpha");
                _ = vm.Left.RevealInFolder(hit);

                WaitUntil(() => cancelProvider.GatedAttempts >= 1 && vm.Left.IsLoading);
                vm.Left.CancelNavigation();
                cancelProvider.ReleaseDirectoryGate();

                Assert.True(vm.Left.IsInlineSearchMode);
                Assert.False(vm.Left.SearchContext.IsSearching);
                Assert.Equal("Cancelled · 1 result", vm.Left.SearchContext.StatusSummaryText);
            }
        });
    }

    private sealed class GatedDefaultPathProvider : FakeFileProvider
    {
        private readonly Dictionary<string, IReadOnlyList<FileOrDirectory>> _listings;
        private volatile bool _gateArmed;
        private TaskCompletionSource<bool>? _releaseGate;
        private int _defaultPathAttempts;
        private int _defaultPathCancellations;

        public GatedDefaultPathProvider(Dictionary<string, IReadOnlyList<FileOrDirectory>> listings)
            : base(listings.Values.SelectMany(x => x))
        {
            _listings = listings;
        }

        public int DefaultPathAttempts => Volatile.Read(ref _defaultPathAttempts);
        public int DefaultPathCancellations => Volatile.Read(ref _defaultPathCancellations);

        public void ArmDefaultPathGate()
        {
            _releaseGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Interlocked.Exchange(ref _defaultPathAttempts, 0);
            Interlocked.Exchange(ref _defaultPathCancellations, 0);
            _gateArmed = true;
        }

        public void ReleaseDefaultPathGate()
        {
            _gateArmed = false;
            _releaseGate?.TrySetResult(true);
        }

        public override async Task<string> GetDefaultPath(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_gateArmed && _releaseGate is { } gate)
            {
                var attempt = Interlocked.Increment(ref _defaultPathAttempts);
                if (attempt == 1)
                {
                    try
                    {
                        await gate.Task.WaitAsync(cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        Interlocked.Increment(ref _defaultPathCancellations);
                        throw;
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            return "/foo/bar";
        }

        public override Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entries = _listings.TryGetValue(fullPath, out var list) ? list : [];
            return Task.FromResult(new DirectoryListing(fullPath, FileSystemPath.GetParentDirectory(fullPath), entries.ToList()));
        }
    }

    [Fact]
    public void SwapPanes_DuringInFlightInitializeGetDefaultPath_ReplaysInitializeOnDestinationPane()
    {
        RunOnUi(() =>
        {
            var now = Timestamp.FromDateTime(new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc));
            var defaultEntries = new FileOrDirectory[]
            {
                new() { Name = "default-file.txt", FullPath = "/foo/bar/default-file.txt", LastWriteTime = now, File = new PlainFile { SizeBytes = 10 } },
            };
            var betaEntries = new FileOrDirectory[]
            {
                new() { Name = "three.txt", FullPath = "/beta/three.txt", LastWriteTime = now, File = new PlainFile { SizeBytes = 15 } },
            };

            var provider = new GatedDefaultPathProvider(new Dictionary<string, IReadOnlyList<FileOrDirectory>>(StringComparer.Ordinal)
            {
                ["/foo/bar"] = defaultEntries,
                ["/beta"] = betaEntries,
            });

            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            vm.Right.NavigateToPath("/beta");
            WaitUntil(() => !vm.Right.IsLoading && vm.Right.CurrentPath == "/beta");

            provider.ArmDefaultPathGate();
            vm.Left.Initialize();
            WaitUntil(() => provider.DefaultPathAttempts >= 1 && vm.Left.IsLoading);

            Assert.True(vm.SwapPanes());

            // Left receives Right's settled /beta state; Right replays Initialize().
            Assert.Equal("/beta", vm.Left.CurrentPath);
            Assert.False(vm.Left.IsLoading);
            Assert.Contains(vm.Left.Files, f => f.Name == "three.txt");

            WaitUntil(() => provider.DefaultPathAttempts >= 2 && provider.DefaultPathCancellations >= 1);
            provider.ReleaseDefaultPathGate();

            WaitUntil(() =>
                !vm.Right.IsLoading
                && vm.Right.CurrentPath == "/foo/bar"
                && vm.Right.Files.Any(f => f.Name == "default-file.txt"));

            Assert.Equal("/beta", vm.Left.CurrentPath);
            Assert.Equal("/beta", vm.Left.ActiveTab.Path);
            Assert.False(vm.Left.IsLoading);
        });
    }

    [Fact]
    public void SwapPanes_SettledInlineSearch_PreservesCursorMarksAndScrollOffset()
    {
        var searchRoot = Path.Combine(_root, "swap-settled-search");
        System.IO.Directory.CreateDirectory(searchRoot);
        for (var i = 1; i <= 60; i++)
        {
            File.WriteAllText(Path.Combine(searchRoot, $"hit-{i:000}.txt"), $"line {i}");
        }

        RunOnUi(() =>
        {
            using var vm = new MainViewModel(new LocalFileProvider(), Disposable.Empty, new DialogService(), CreateSettingsService(), null, ServerScopeKey.Local);
            var view = new MainView { DataContext = vm, Width = 1000, Height = 460 };
            view.Show();
            try
            {
                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

                vm.Left.NavigateToPath(searchRoot);
                WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == searchRoot && vm.Left.Files.Count >= 60);
                Dispatcher.UIThread.RunJobs();
                view.UpdateLayout();

                var leftPane = FindPane(view, "LeftPane");
                var rightPane = FindPane(view, "RightPane");
                var leftFilesView = leftPane.GetVisualDescendants().OfType<CustomFilesView>().Single();
                var rightFilesView = rightPane.GetVisualDescendants().OfType<CustomFilesView>().Single();
                var leftScroller = leftFilesView.FindAncestorOfType<ScrollViewer>()!;
                var rightScroller = rightFilesView.FindAncestorOfType<ScrollViewer>()!;

                // Record pre-search directory cursor so we can verify InlineSearch swap doesn't overwrite cached directory view state.
                leftFilesView.Focus();
                Assert.True(leftFilesView.TrySelectItem(vm.Left.Files.First(f => f.Name == "hit-001.txt")));
                Dispatcher.UIThread.RunJobs();

                _ = vm.Left.StartInlineSearchAsync(new PaneSearchSpec(searchRoot, "hit-", IsContentMode: false), recordHistory: true);
                WaitUntil(() => !vm.Left.SearchContext.IsSearching && vm.Left.Files.OfType<SearchResultFileViewModel>().Count() == 60);
                Dispatcher.UIThread.RunJobs();
                view.UpdateLayout();

                leftFilesView.Focus();
                Assert.True(leftFilesView.TrySelectItem(vm.Left.Files[1]));
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                var expectedMarks = leftFilesView.MarkedItems.GetItems().Select(f => f.Name).ToArray();
                Assert.Equal(2, expectedMarks.Length);

                for (var i = 0; i < 45; i++)
                {
                    view.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
                }
                Dispatcher.UIThread.RunJobs();
                view.UpdateLayout();

                var expectedCursor = vm.Left.CursorItem?.Name;
                var expectedOffset = leftScroller.Offset.Y;
                Assert.NotNull(expectedCursor);
                Assert.True(expectedOffset > 0);

                Assert.True(vm.SwapPanes());
                Dispatcher.UIThread.RunJobs();
                view.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                Assert.False(vm.Left.IsInlineSearchMode);
                Assert.Equal(0, vm.Left.MarkedItemCount);

                Assert.True(vm.Right.IsInlineSearchMode);
                Assert.Equal(expectedCursor, vm.Right.CursorItem?.Name);
                Assert.Equal(expectedMarks, rightFilesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Equal(2, vm.Right.MarkedItemCount);
                Assert.True(Math.Abs(rightScroller.Offset.Y - expectedOffset) <= 1.0,
                    $"Expected scroll offset ~{expectedOffset}, got {rightScroller.Offset.Y}");

                // Per-directory cached view state for searchRoot must still reflect the pre-search directory state.
                Assert.True(vm.Right.ActiveTab.TryGetViewState(searchRoot, out var cachedDirState));
                Assert.Equal("hit-001.txt", cachedDirState.CursorName);
                Assert.Empty(cachedDirState.MarkedFullPaths);
            }
            finally
            {
                view.Close();
            }
        });
    }

    [Fact]
    public void SwapPanes_EmptyPaneWithErrorMessage_ClearsEmptyMessageOnDestination()
    {
        var emptyDir = Path.Combine(_root, "empty-swap-target");
        System.IO.Directory.CreateDirectory(emptyDir);

        RunOnUi(() =>
        {
            using var vm = new MainViewModel(new LocalFileProvider(), Disposable.Empty, new DialogService(), CreateSettingsService(), null, ServerScopeKey.Local);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            vm.Left.NavigateToPath(emptyDir);
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == emptyDir);

            // Put Left into an empty error state (as ShowError does: ErrorMessage set, EmptyMessage cleared).
            vm.Left.ShowError("Could not read folder");
            Assert.Equal("Could not read folder", vm.Left.ErrorMessage);
            Assert.Equal(string.Empty, vm.Left.EmptyMessage);

            Assert.True(vm.SwapPanes());
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("Could not read folder", vm.Right.ErrorMessage);
            Assert.Equal(string.Empty, vm.Right.EmptyMessage);
        });
    }
}
