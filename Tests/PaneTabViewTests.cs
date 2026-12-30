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
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Commands;
using CrabCommander.UI.Themes;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Google.Protobuf.WellKnownTypes;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// End-to-end headless Avalonia UI tests for pane tabs: <c>Ctrl/Cmd+T</c> and <c>Ctrl/Cmd+W</c>
/// bindings, <c>Ctrl+Tab</c>/<c>Ctrl+Shift+Tab</c> tab cycling vs. <c>Tab</c> pane switching,
/// clicking tab headers/buttons without losing file-list focus, middle-click close, and flushing
/// tabs when the window closes.
/// </summary>
[Collection(HeadlessAvaloniaCollection.Name)]
public class PaneTabViewTests : IDisposable
{
    private readonly HeadlessAvaloniaFixture _avalonia;
    private readonly string _root;
    private readonly string _dbPath;

    public PaneTabViewTests(HeadlessAvaloniaFixture avalonia)
    {
        _avalonia = avalonia;
        _root = Path.Combine(Path.GetTempPath(), $"CrabCommander.TabView.{Guid.NewGuid():N}");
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
        return new FakeFileProvider([
            new FileOrDirectory { Name = "alpha", FullPath = "/alpha", LastWriteTime = now, Directory = new CrabCommander.Directory() },
            new FileOrDirectory { Name = "beta", FullPath = "/beta", LastWriteTime = now, Directory = new CrabCommander.Directory() },
            new FileOrDirectory { Name = "readme.txt", FullPath = "/readme.txt", LastWriteTime = now, File = new PlainFile { SizeBytes = 42 } },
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
    public void CtrlOrCmdT_OpensTabInFocusedPane_AndCtrlOrCmdW_ClosesIt()
    {
        var (leftCountAfterOpen, leftCountAfterClose, rightCountAfterOpen, wrongModCount) = _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            var leftList = FindFilesView(FindPane(view, "LeftPane"));
            var rightList = FindFilesView(FindPane(view, "RightPane"));

            // Negative control: wrong platform modifier does not open a tab.
            var otherMod = CommandGestures.IsMacOs ? RawInputModifiers.Control : RawInputModifiers.Meta;
            leftList.Focus();
            Dispatcher.UIThread.RunJobs();
            view.KeyPress(Key.T, otherMod, PhysicalKey.T, "t");
            Dispatcher.UIThread.RunJobs();
            var afterWrongMod = vm.Left.Tabs.Count;

            // Ctrl/Cmd+T opens a tab on the focused left pane.
            view.KeyPress(Key.T, HeadlessAvaloniaFixture.CommandRawModifier, PhysicalKey.T, "t");
            Dispatcher.UIThread.RunJobs();
            var leftOpened = vm.Left.Tabs.Count;

            // Switching focus to right pane opens a tab on the right pane only.
            rightList.Focus();
            Dispatcher.UIThread.RunJobs();
            view.KeyPress(Key.T, HeadlessAvaloniaFixture.CommandRawModifier, PhysicalKey.T, "t");
            Dispatcher.UIThread.RunJobs();
            var rightOpened = vm.Right.Tabs.Count;

            // Switching focus back to left pane closes the left tab with Ctrl/Cmd+W.
            leftList.Focus();
            Dispatcher.UIThread.RunJobs();
            view.KeyPress(Key.W, HeadlessAvaloniaFixture.CommandRawModifier, PhysicalKey.W, "w");
            Dispatcher.UIThread.RunJobs();
            var leftClosed = vm.Left.Tabs.Count;

            view.Close();
            return (leftOpened, leftClosed, rightOpened, afterWrongMod);
        });

        Assert.Equal(1, wrongModCount);
        Assert.Equal(2, leftCountAfterOpen);
        Assert.Equal(1, leftCountAfterClose);
        Assert.Equal(2, rightCountAfterOpen);
    }

    [Fact]
    public void CtrlOrCmdW_OnSingleTab_LeavesTheLastTabOpen()
    {
        var count = _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            var leftList = FindFilesView(FindPane(view, "LeftPane"));
            leftList.Focus();
            Dispatcher.UIThread.RunJobs();

            view.KeyPress(Key.W, HeadlessAvaloniaFixture.CommandRawModifier, PhysicalKey.W, "w");
            Dispatcher.UIThread.RunJobs();

            var remaining = vm.Left.Tabs.Count;
            view.Close();
            return remaining;
        });

        Assert.Equal(1, count);
    }

    [Fact]
    public void CtrlTab_And_CtrlShiftTab_CycleTabsInFocusedPane_WithoutBreakingTabBetweenPanes()
    {
        var (indexAfterNext, indexAfterWrap, indexAfterPrev, rightFocusedOnPlainTab) = _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            var leftList = FindFilesView(FindPane(view, "LeftPane"));
            var rightList = FindFilesView(FindPane(view, "RightPane"));
            leftList.Focus();
            Dispatcher.UIThread.RunJobs();

            vm.Left.OpenNewTab("/alpha");
            vm.Left.OpenNewTab("/beta");
            WaitUntil(() => !vm.Left.IsLoading);
            vm.Left.SelectTab(vm.Left.Tabs[0]);
            WaitUntil(() => !vm.Left.IsLoading);

            view.KeyPress(Key.Tab, RawInputModifiers.Control, PhysicalKey.Tab, null);
            Dispatcher.UIThread.RunJobs();
            var i1 = vm.Left.ActiveTabIndex;

            view.KeyPress(Key.Tab, RawInputModifiers.Control, PhysicalKey.Tab, null);
            Dispatcher.UIThread.RunJobs();
            view.KeyPress(Key.Tab, RawInputModifiers.Control, PhysicalKey.Tab, null);
            Dispatcher.UIThread.RunJobs();
            var iWrap = vm.Left.ActiveTabIndex;

            view.KeyPress(Key.Tab, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.Tab, null);
            Dispatcher.UIThread.RunJobs();
            var iPrev = vm.Left.ActiveTabIndex;

            // Plain Tab still switches focus between LeftPane and RightPane.
            view.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            Dispatcher.UIThread.RunJobs();
            var rightFocused = rightList.IsFocused;

            view.Close();
            return (i1, iWrap, iPrev, rightFocused);
        });

        Assert.Equal(1, indexAfterNext);
        Assert.Equal(0, indexAfterWrap);
        Assert.Equal(2, indexAfterPrev);
        Assert.True(rightFocusedOnPlainTab);
    }

    [Fact]
    public void ClickingNewTabButton_AndClickingTabHeader_AndClickingCloseButton_KeepFocusInFileList()
    {
        var (tabsAfterPlus, activeAfterHeaderClick, filterAfterHeaderClick, tabsAfterClose) = _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            var leftPane = FindPane(view, "LeftPane");
            var leftList = FindFilesView(leftPane);
            leftList.Focus();
            Dispatcher.UIThread.RunJobs();

            // Click "+" button on LeftPane.
            var newTabBtn = leftPane.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "NewTabButton");
            var plusCenter = CenterInWindow(newTabBtn, view);
            view.MouseDown(plusCenter, MouseButton.Left);
            view.MouseUp(plusCenter, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            var countAfterPlus = vm.Left.Tabs.Count;

            // Click the first tab header button to switch back to tab 0.
            var headers = leftPane.GetVisualDescendants().OfType<Button>().Where(b => b.Name == "TabHeaderButton").ToList();
            var firstHeaderCenter = CenterInWindow(headers[0], view);
            view.MouseDown(firstHeaderCenter, MouseButton.Left);
            view.MouseUp(firstHeaderCenter, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            var activeIdx = vm.Left.ActiveTabIndex;

            // Typing immediately reaches LeftPane's file list (focus stayed in CFW).
            view.KeyTextInput("a");
            Dispatcher.UIThread.RunJobs();
            var filter = vm.Left.Filter;

            // Hover the second tab and its close ("×") button, then click to close it.
            var closeButtons = leftPane.GetVisualDescendants().OfType<Button>()
                .Where(b => b.Name == "TabCloseButton" && b.IsVisible).ToList();
            var closeCenter = CenterInWindow(closeButtons[1], view);
            view.MouseMove(CenterInWindow(headers[1], view));
            Dispatcher.UIThread.RunJobs();
            view.MouseMove(closeCenter);
            Dispatcher.UIThread.RunJobs();
            view.MouseDown(closeCenter, MouseButton.Left);
            view.MouseUp(closeCenter, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            var countAfterClose = vm.Left.Tabs.Count;

            view.Close();
            return (countAfterPlus, activeIdx, filter, countAfterClose);
        });

        Assert.Equal(2, tabsAfterPlus);
        Assert.Equal(0, activeAfterHeaderClick);
        Assert.Equal("a", filterAfterHeaderClick);
        Assert.Equal(1, tabsAfterClose);
    }

    [Fact]
    public void MiddleClickingTab_ClosesIt()
    {
        var (countAfterCenterClick, countAfterBorderEdgeClick) = _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            var leftPane = FindPane(view, "LeftPane");
            vm.Left.OpenNewTab("/alpha");
            vm.Left.OpenNewTab("/beta");
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.Tabs.Count == 3);
            Dispatcher.UIThread.RunJobs();

            var headers = leftPane.GetVisualDescendants().OfType<Button>().Where(b => b.Name == "TabHeaderButton").ToList();
            var secondCenter = CenterInWindow(headers[1], view);
            view.MouseDown(secondCenter, MouseButton.Middle);
            view.MouseUp(secondCenter, MouseButton.Middle);
            Dispatcher.UIThread.RunJobs();
            var afterCenter = vm.Left.Tabs.Count;

            // Middle-clicking directly on the Border.tabItem right divider edge also closes the tab.
            var tabItems = leftPane.GetVisualDescendants()
                .OfType<Border>()
                .Where(b => b.Classes.Contains("tabItem"))
                .ToList();
            var borderEdgeTopLeft = tabItems[1].TranslatePoint(new Point(tabItems[1].Bounds.Width - 0.5, tabItems[1].Bounds.Height / 2), view)!.Value;
            view.MouseDown(borderEdgeTopLeft, MouseButton.Middle);
            view.MouseUp(borderEdgeTopLeft, MouseButton.Middle);
            Dispatcher.UIThread.RunJobs();
            var afterBorderEdge = vm.Left.Tabs.Count;

            view.Close();
            return (afterCenter, afterBorderEdge);
        });

        Assert.Equal(2, countAfterCenterClick);
        Assert.Equal(1, countAfterBorderEdgeClick);
    }

    [Fact]
    public void ClosingMainViewWindow_FlushesTabsToDatabaseForNextOpen()
    {
        var (leftPaths, leftActive, rightPaths, rightActive) = _avalonia.OnUiThread(() =>
        {
            var settings1 = CreateSettingsService();
            var vm1 = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), settings1, null, ServerScopeKey.Mock);
            var view1 = new MainView { DataContext = vm1, Width = 960, Height = 560 };
            view1.Show();
            WaitUntil(() => !vm1.IsLoading && !vm1.Left.IsLoading && !vm1.Right.IsLoading);

            vm1.Left.OpenNewTab("/alpha");
            vm1.Right.OpenNewTab("/beta");
            WaitUntil(() => !vm1.Left.IsLoading && !vm1.Right.IsLoading);

            // Closing the MainView window triggers Closing -> SaveTabSession() and Closed -> Dispose().
            view1.Close();

            var settings2 = CreateSettingsService();
            using var vm2 = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), settings2, null, ServerScopeKey.Mock);
            var view2 = new MainView { DataContext = vm2, Width = 960, Height = 560 };
            view2.Show();
            WaitUntil(() => !vm2.IsLoading && !vm2.Left.IsLoading && !vm2.Right.IsLoading);

            var result = (
                vm2.Left.Tabs.Select(t => t.Path).ToArray(),
                vm2.Left.ActiveTab.Path,
                vm2.Right.Tabs.Select(t => t.Path).ToArray(),
                vm2.Right.ActiveTab.Path);

            view2.Close();
            return result;
        });

        Assert.Equal(["/foo/bar", "/alpha"], leftPaths);
        Assert.Equal("/alpha", leftActive);
        Assert.Equal(["/foo/bar", "/beta"], rightPaths);
        Assert.Equal("/beta", rightActive);
    }

    [Fact]
    public void ClosingMainViewWindow_FocusedOnRightPane_RestoresRightPaneFocusOnReopen()
    {
        var (savedLeftIsFocused, rightFocusedOnReopen, leftFocusedOnReopen, activeRightPath) = _avalonia.OnUiThread(() =>
        {
            var settings1 = CreateSettingsService();
            var vm1 = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), settings1, null, ServerScopeKey.Mock);
            var view1 = new MainView { DataContext = vm1, Width = 960, Height = 560 };
            view1.Show();
            WaitUntil(() => !vm1.IsLoading && !vm1.Left.IsLoading && !vm1.Right.IsLoading);

            var rightList1 = FindFilesView(FindPane(view1, "RightPane"));
            rightList1.Focus();
            Dispatcher.UIThread.RunJobs();

            vm1.Right.OpenNewTab("/beta");
            WaitUntil(() => !vm1.Right.IsLoading && vm1.Right.CurrentPath == "/beta");

            view1.Close();

            var settings2 = CreateSettingsService();
            using var vm2 = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), settings2, null, ServerScopeKey.Mock);
            var view2 = new MainView { DataContext = vm2, Width = 960, Height = 560 };
            view2.Show();

            var leftList2 = FindFilesView(FindPane(view2, "LeftPane"));
            var rightList2 = FindFilesView(FindPane(view2, "RightPane"));
            WaitUntil(() => !vm2.IsLoading && !vm2.Left.IsLoading && !vm2.Right.IsLoading && rightList2.IsFocused);

            var result = (
                vm2.LastFocusedPaneIsLeft,
                rightList2.IsFocused,
                leftList2.IsFocused,
                vm2.Right.ActiveTab.Path);

            view2.Close();
            return result;
        });

        Assert.False(savedLeftIsFocused);
        Assert.True(rightFocusedOnReopen);
        Assert.False(leftFocusedOnReopen);
        Assert.Equal("/beta", activeRightPath);
    }

    [Fact]
    public void RestoringMultipleTabs_WithAsyncConnect_RestoresActiveTabIndicesAndVisualActiveClass()
    {
        var result = _avalonia.OnUiThread(() =>
        {
            var settings1 = CreateSettingsService();
            var vm1 = new MainViewModel(new DelayedConnectTreeProvider(), Disposable.Empty, new DialogService(), settings1, null, ServerScopeKey.Local);
            var view1 = new MainView { DataContext = vm1, Width = 960, Height = 560 };
            view1.Show();
            WaitUntil(() => !vm1.IsLoading && !vm1.Left.IsLoading && !vm1.Right.IsLoading);

            var leftPane1 = FindPane(view1, "LeftPane");
            var rightPane1 = FindPane(view1, "RightPane");

            // Open 2 extra tabs on Left (/foo/bar, /alpha, /beta) and click tab 1 (/alpha).
            vm1.Left.OpenNewTab("/alpha");
            vm1.Left.OpenNewTab("/beta");
            WaitUntil(() => !vm1.Left.IsLoading && vm1.Left.CurrentPath == "/beta");
            var leftHeaders1 = leftPane1.GetVisualDescendants().OfType<Button>().Where(b => b.Name == "TabHeaderButton").ToList();
            var secondHeaderCenter = CenterInWindow(leftHeaders1[1], view1);
            view1.MouseDown(secondHeaderCenter, MouseButton.Left);
            view1.MouseUp(secondHeaderCenter, MouseButton.Left);
            WaitUntil(() => !vm1.Left.IsLoading && vm1.Left.CurrentPath == "/alpha");

            // Focus Right pane, open 2 extra tabs, and cycle with Ctrl+Tab so tab 0 (/foo/bar) becomes active.
            FindFilesView(rightPane1).Focus();
            Dispatcher.UIThread.RunJobs();
            vm1.Right.OpenNewTab("/alpha");
            vm1.Right.OpenNewTab("/beta");
            WaitUntil(() => !vm1.Right.IsLoading && vm1.Right.CurrentPath == "/beta");
            view1.KeyPress(Key.Tab, RawInputModifiers.Control, PhysicalKey.Tab, null);
            WaitUntil(() => !vm1.Right.IsLoading && vm1.Right.ActiveTabIndex == 0);

            view1.Close();

            var settings2 = CreateSettingsService();
            using var vm2 = new MainViewModel(new DelayedConnectTreeProvider(), Disposable.Empty, new DialogService(), settings2, null, ServerScopeKey.Local);
            var view2 = new MainView { DataContext = vm2, Width = 960, Height = 560 };
            view2.Show();

            var leftPane2 = FindPane(view2, "LeftPane");
            var rightPane2 = FindPane(view2, "RightPane");
            var rightList2 = FindFilesView(rightPane2);
            WaitUntil(() => !vm2.IsLoading && !vm2.Left.IsLoading && !vm2.Right.IsLoading && rightList2.IsFocused);
            Dispatcher.UIThread.RunJobs();

            var leftActiveClasses = leftPane2.GetVisualDescendants()
                .OfType<Border>()
                .Where(b => b.Classes.Contains("tabItem"))
                .Select(b => b.Classes.Contains("active"))
                .ToArray();
            var rightActiveClasses = rightPane2.GetVisualDescendants()
                .OfType<Border>()
                .Where(b => b.Classes.Contains("tabItem"))
                .Select(b => b.Classes.Contains("active"))
                .ToArray();

            var outcome = (
                LeftActiveIndex: vm2.Left.ActiveTabIndex,
                LeftCurrentPath: vm2.Left.CurrentPath,
                LeftActiveClasses: leftActiveClasses,
                RightActiveIndex: vm2.Right.ActiveTabIndex,
                RightCurrentPath: vm2.Right.CurrentPath,
                RightActiveClasses: rightActiveClasses,
                LeftIsFocused: vm2.LastFocusedPaneIsLeft,
                RightControlFocused: rightList2.IsFocused);

            view2.Close();
            return outcome;
        });

        Assert.Equal(1, result.LeftActiveIndex);
        Assert.Equal("/alpha", result.LeftCurrentPath);
        Assert.Equal([false, true, false], result.LeftActiveClasses);
        Assert.Equal(0, result.RightActiveIndex);
        Assert.Equal("/foo/bar", result.RightCurrentPath);
        Assert.Equal([true, false, false], result.RightActiveClasses);
        Assert.False(result.LeftIsFocused);
        Assert.True(result.RightControlFocused);
    }

    [Fact]
    public void TabBar_FollowsSelectedTheme_AndPaneFocus()
    {
        var snapshot = _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            var leftPane = FindPane(view, "LeftPane");
            var rightPane = FindPane(view, "RightPane");
            var leftTabBar = leftPane.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "TabBar");
            var rightTabBar = rightPane.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "TabBar");
            var leftNavBar = leftPane.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "NavigationBar");

            FindFilesView(leftPane).Focus();
            vm.Left.Theme = FileViewTheme.Solarized;
            vm.Right.Theme = FileViewTheme.Solarized;
            Dispatcher.UIThread.RunJobs();

            var solarizedLeftBg = ((ISolidColorBrush)leftTabBar.Resources["TabActiveBackgroundBrush"]!).Color;
            var solarizedLeftAccent = ((ISolidColorBrush)leftTabBar.Resources["TabActiveAccentBrush"]!).Color;
            var solarizedLeftStripBg = ((ISolidColorBrush)leftTabBar.Background!).Color;
            var solarizedLeftNavBg = ((ISolidColorBrush)leftNavBar.Background!).Color;
            var solarizedRightBg = ((ISolidColorBrush)rightTabBar.Resources["TabActiveBackgroundBrush"]!).Color;
            var solarizedRightAccent = ((ISolidColorBrush)rightTabBar.Resources["TabActiveAccentBrush"]!).Color;

            FindFilesView(rightPane).Focus();
            Dispatcher.UIThread.RunJobs();

            var rightFocusedBg = ((ISolidColorBrush)rightTabBar.Resources["TabActiveBackgroundBrush"]!).Color;
            var rightFocusedAccent = ((ISolidColorBrush)rightTabBar.Resources["TabActiveAccentBrush"]!).Color;

            vm.Left.Theme = FileViewTheme.Light;
            vm.Right.Theme = FileViewTheme.Light;
            Dispatcher.UIThread.RunJobs();

            var lightRightBg = ((ISolidColorBrush)rightTabBar.Resources["TabActiveBackgroundBrush"]!).Color;
            var lightRightAccent = ((ISolidColorBrush)rightTabBar.Resources["TabActiveAccentBrush"]!).Color;
            var lightLeftBg = ((ISolidColorBrush)leftTabBar.Resources["TabActiveBackgroundBrush"]!).Color;

            view.Close();
            return (
                solarizedLeftBg,
                solarizedLeftAccent,
                solarizedLeftStripBg,
                solarizedLeftNavBg,
                solarizedRightBg,
                solarizedRightAccent,
                rightFocusedBg,
                rightFocusedAccent,
                lightRightBg,
                lightRightAccent,
                lightLeftBg);
        });

        Assert.Equal(Color.Parse(FileViewTheme.Solarized.ActiveBackground), snapshot.solarizedLeftBg);
        Assert.Equal(Color.Parse(FileViewTheme.Solarized.CursorOutline), snapshot.solarizedLeftAccent);
        Assert.NotEqual(snapshot.solarizedLeftBg, snapshot.solarizedLeftStripBg);
        Assert.Equal(Color.Parse(FileViewTheme.Solarized.ActiveBackground), snapshot.solarizedLeftNavBg);
        Assert.Equal(Color.Parse(FileViewTheme.Solarized.InactiveBackground), snapshot.solarizedRightBg);
        Assert.NotEqual(Color.Parse(FileViewTheme.Solarized.CursorOutline), snapshot.solarizedRightAccent);

        Assert.Equal(Color.Parse(FileViewTheme.Solarized.ActiveBackground), snapshot.rightFocusedBg);
        Assert.Equal(Color.Parse(FileViewTheme.Solarized.CursorOutline), snapshot.rightFocusedAccent);

        Assert.Equal(Color.Parse(FileViewTheme.Light.ActiveBackground), snapshot.lightRightBg);
        Assert.Equal(Color.Parse(FileViewTheme.Light.CursorOutline), snapshot.lightRightAccent);
        Assert.Equal(Color.Parse(FileViewTheme.Light.InactiveBackground), snapshot.lightLeftBg);
    }

    [Fact]
    public void TabCloseButton_ShowsOnlyOnHover_WithoutChangingTabWidth()
    {
        var result = _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            var leftPane = FindPane(view, "LeftPane");
            var leftList = FindFilesView(leftPane);
            vm.Left.OpenNewTab("/alpha");
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.Tabs.Count == 2);
            Dispatcher.UIThread.RunJobs();

            var tabItems = leftPane.GetVisualDescendants()
                .OfType<Border>()
                .Where(b => b.Classes.Contains("tabItem"))
                .ToList();
            var headers = leftPane.GetVisualDescendants()
                .OfType<Button>()
                .Where(b => b.Name == "TabHeaderButton")
                .ToList();
            var closeButtons = leftPane.GetVisualDescendants()
                .OfType<Button>()
                .Where(b => b.Name == "TabCloseButton")
                .ToList();

            var widthsBefore = tabItems.Select(t => t.Bounds.Width).ToArray();
            var closeWidthsBefore = closeButtons.Select(c => c.Bounds.Width).ToArray();
            var closeVisibleBefore = closeButtons.Select(c => c.IsVisible).ToArray();
            var opacitiesBefore = closeButtons.Select(c => c.Opacity).ToArray();
            var hitTestBefore = closeButtons.Select(c => c.IsHitTestVisible).ToArray();

            // Hover over the second tab header -> its close button fades in and becomes hit-testable without changing tab width.
            view.MouseMove(CenterInWindow(headers[1], view));
            Dispatcher.UIThread.RunJobs();
            var widthsDuringHeaderHover = tabItems.Select(t => t.Bounds.Width).ToArray();
            var secondOpacityDuringHeaderHover = closeButtons[1].Opacity;
            var firstOpacityDuringHeaderHover = closeButtons[0].Opacity;
            var hitTestDuringHeaderHover = closeButtons.Select(c => c.IsHitTestVisible).ToArray();

            // Hover directly over the second tab's close button -> full opacity, width still unchanged.
            view.MouseMove(CenterInWindow(closeButtons[1], view));
            Dispatcher.UIThread.RunJobs();
            var widthsDuringCloseHover = tabItems.Select(t => t.Bounds.Width).ToArray();
            var secondOpacityDuringCloseHover = closeButtons[1].Opacity;
            var secondHitTestDuringCloseHover = closeButtons[1].IsHitTestVisible;

            // Move pointer away to the file list -> close button hides and disables hit-testing again, width still unchanged.
            view.MouseMove(CenterInWindow(leftList, view));
            Dispatcher.UIThread.RunJobs();
            var widthsAfterExit = tabItems.Select(t => t.Bounds.Width).ToArray();
            var secondOpacityAfterExit = closeButtons[1].Opacity;
            var hitTestAfterExit = closeButtons.Select(c => c.IsHitTestVisible).ToArray();

            // Clicking the unhovered second tab's close-button position selects it instead of closing it.
            vm.Left.SelectTab(vm.Left.Tabs[0]);
            Dispatcher.UIThread.RunJobs();
            var unhoveredClosePos = CenterInWindow(closeButtons[1], view);
            view.MouseDown(unhoveredClosePos, MouseButton.Left);
            view.MouseUp(unhoveredClosePos, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            var countAfterUnhoveredClosePosClick = vm.Left.Tabs.Count;
            var activeAfterUnhoveredClosePosClick = vm.Left.ActiveTabIndex;

            // Clicking 2px inside the first tab's right edge selects tab 0 (no dead-click zone).
            var firstTabRightEdge = tabItems[0].TranslatePoint(new Point(tabItems[0].Bounds.Width - 2.0, tabItems[0].Bounds.Height / 2), view)!.Value;
            view.MouseMove(firstTabRightEdge);
            Dispatcher.UIThread.RunJobs();
            view.MouseDown(firstTabRightEdge, MouseButton.Left);
            view.MouseUp(firstTabRightEdge, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            var activeAfterRightEdgeClick = vm.Left.ActiveTabIndex;

            view.Close();
            return (
                widthsBefore,
                closeWidthsBefore,
                closeVisibleBefore,
                opacitiesBefore,
                hitTestBefore,
                countAfterUnhoveredClosePosClick,
                activeAfterUnhoveredClosePosClick,
                activeAfterRightEdgeClick,
                widthsDuringHeaderHover,
                secondOpacityDuringHeaderHover,
                firstOpacityDuringHeaderHover,
                hitTestDuringHeaderHover,
                widthsDuringCloseHover,
                secondOpacityDuringCloseHover,
                secondHitTestDuringCloseHover,
                widthsAfterExit,
                secondOpacityAfterExit,
                hitTestAfterExit);
        });

        Assert.Equal([true, true], result.closeVisibleBefore);
        Assert.All(result.closeWidthsBefore, w => Assert.True(w >= 16, $"Expected allocated close button width >= 16, got {w}"));
        Assert.Equal([0.0, 0.0], result.opacitiesBefore);
        Assert.Equal([false, false], result.hitTestBefore);

        Assert.Equal(2, result.countAfterUnhoveredClosePosClick);
        Assert.Equal(1, result.activeAfterUnhoveredClosePosClick);
        Assert.Equal(0, result.activeAfterRightEdgeClick);

        Assert.True(result.secondOpacityDuringHeaderHover > 0.5);
        Assert.Equal(0.0, result.firstOpacityDuringHeaderHover);
        Assert.Equal([false, true], result.hitTestDuringHeaderHover);
        Assert.Equal(1.0, result.secondOpacityDuringCloseHover);
        Assert.True(result.secondHitTestDuringCloseHover);
        Assert.Equal(0.0, result.secondOpacityAfterExit);
        Assert.Equal([false, false], result.hitTestAfterExit);

        for (var i = 0; i < result.widthsBefore.Length; i++)
        {
            Assert.Equal(result.widthsBefore[i], result.widthsDuringHeaderHover[i], precision: 2);
            Assert.Equal(result.widthsBefore[i], result.widthsDuringCloseHover[i], precision: 2);
            Assert.Equal(result.widthsBefore[i], result.widthsAfterExit[i], precision: 2);
        }
    }

    [Fact]
    public void TabBar_HasCompactHeight_AndNewTabButtonStaysInlineUntilOverflow()
    {
        var result = _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            var leftPane = FindPane(view, "LeftPane");
            vm.Left.OpenNewTab("/alpha");
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.Tabs.Count == 2);
            Dispatcher.UIThread.RunJobs();

            var tabBar = leftPane.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "TabBar");
            var scrollViewer = leftPane.GetVisualDescendants().OfType<ScrollViewer>().Single(s => s.Name == "TabScrollViewer");
            var newTabBtn = leftPane.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "NewTabButton");
            var tabItems = leftPane.GetVisualDescendants()
                .OfType<Border>()
                .Where(b => b.Classes.Contains("tabItem"))
                .ToList();

            var lastTabTopLeft = tabItems[^1].TranslatePoint(new Point(0, 0), tabBar)!.Value;
            var lastTabRight = lastTabTopLeft.X + tabItems[^1].Bounds.Width;
            var plusTopLeft = newTabBtn.TranslatePoint(new Point(0, 0), tabBar)!.Value;
            var inlineGap = plusTopLeft.X - lastTabRight;
            var tabBarHeight = tabBar.Bounds.Height;
            var scrollBarVisibility = scrollViewer.HorizontalScrollBarVisibility;

            // Open enough tabs to overflow the left pane's 480px width.
            for (var i = 0; i < 10; i++)
            {
                vm.Left.OpenNewTab(i % 2 == 0 ? "/alpha" : "/beta");
                WaitUntil(() => !vm.Left.IsLoading);
            }
            Dispatcher.UIThread.RunJobs();

            var overflowTabBarHeight = tabBar.Bounds.Height;
            var overflowPlusTopLeft = newTabBtn.TranslatePoint(new Point(0, 0), tabBar)!.Value;
            var overflowPlusRight = overflowPlusTopLeft.X + newTabBtn.Bounds.Width;
            var overflowTabBarWidth = tabBar.Bounds.Width;
            var overflowPlusWidth = newTabBtn.Bounds.Width;
            var overflowExtentWidth = scrollViewer.Extent.Width;
            var overflowViewportWidth = scrollViewer.Viewport.Width;
            var offsetAtEndTab = scrollViewer.Offset.X;

            // Selecting tab 0 brings it back into view on the left.
            vm.Left.SelectTab(vm.Left.Tabs[0]);
            Dispatcher.UIThread.RunJobs();
            var offsetAfterSelectingFirst = scrollViewer.Offset.X;

            // Mouse wheel down scrolls horizontally right; mouse wheel up scrolls back left.
            var scrollCenter = CenterInWindow(scrollViewer, view);
            view.MouseWheel(scrollCenter, new Vector(0, -1));
            Dispatcher.UIThread.RunJobs();
            var offsetAfterWheelDown = scrollViewer.Offset.X;

            view.MouseWheel(scrollCenter, new Vector(0, 1));
            Dispatcher.UIThread.RunJobs();
            var offsetAfterWheelUp = scrollViewer.Offset.X;

            view.Close();
            return (
                tabBarHeight,
                overflowTabBarHeight,
                scrollBarVisibility,
                inlineGap,
                overflowPlusRight,
                overflowTabBarWidth,
                overflowPlusWidth,
                overflowExtentWidth,
                overflowViewportWidth,
                offsetAtEndTab,
                offsetAfterSelectingFirst,
                offsetAfterWheelDown,
                offsetAfterWheelUp);
        });

        Assert.Equal(ScrollBarVisibility.Hidden, result.scrollBarVisibility);
        Assert.InRange(result.tabBarHeight, 24.0, 28.0);
        Assert.InRange(result.overflowTabBarHeight, 24.0, 28.0);
        Assert.InRange(result.inlineGap, -0.5, 4.0);
        Assert.True(result.overflowPlusWidth >= 20.0);
        Assert.True(result.overflowPlusRight <= result.overflowTabBarWidth + 0.5,
            $"Expected NewTabButton right ({result.overflowPlusRight}) <= TabBar width ({result.overflowTabBarWidth})");
        Assert.True(result.overflowExtentWidth > result.overflowViewportWidth,
            $"Expected Extent.Width ({result.overflowExtentWidth}) > Viewport.Width ({result.overflowViewportWidth})");
        Assert.True(result.offsetAtEndTab > 0, $"Expected Offset.X > 0 when last tab is active, got {result.offsetAtEndTab}");
        Assert.True(result.offsetAfterSelectingFirst <= 1.0,
            $"Expected Offset.X <= 1.0 after selecting tab 0, got {result.offsetAfterSelectingFirst}");
        Assert.True(result.offsetAfterWheelDown > 0,
            $"Expected mouse wheel down to scroll tab strip right, got {result.offsetAfterWheelDown}");
        Assert.True(result.offsetAfterWheelUp < result.offsetAfterWheelDown,
            $"Expected mouse wheel up ({result.offsetAfterWheelUp}) < wheel down ({result.offsetAfterWheelDown})");
    }

    [Fact]
    public void TabBar_MaintainsWcagAaContrast_AndHonorsThemeFontSize_AcrossAllShippedThemes()
    {
        var shippedThemes = new ThemeCatalog(Path.Combine(AppContext.BaseDirectory, "themes"), userDirectory: null);
        var snapshots = _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(CreateTreeProvider(), Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            var leftPane = FindPane(view, "LeftPane");
            var rightPane = FindPane(view, "RightPane");
            var leftTabBar = leftPane.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "TabBar");
            var rightTabBar = rightPane.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "TabBar");
            var rightGridBar = rightPane.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "ThumbnailGridBar");
            var leftGridBar = leftPane.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "ThumbnailGridBar");

            FindFilesView(leftPane).Focus();
            Dispatcher.UIThread.RunJobs();

            var results = new List<(
                string Name,
                bool IsFocused,
                double ExpectedFontSize,
                double ActualFontSize,
                Color ActiveBg,
                Color ActiveFg,
                Color StripBg,
                Color InactiveFg,
                Color HoverBg,
                Color HoverFg,
                Color Accent)>();

            foreach (var name in shippedThemes.Names)
            {
                var theme = shippedThemes.Get(name);
                vm.Left.Theme = theme;
                vm.Right.Theme = theme;
                Dispatcher.UIThread.RunJobs();

                foreach (var (tabBar, focused) in new[] { (leftTabBar, true), (rightTabBar, false) })
                {
                    results.Add((
                        name,
                        focused,
                        Math.Clamp(theme.FontSize, 10.0, 18.0),
                        (double)tabBar.Resources["TabFontSize"]!,
                        ((ISolidColorBrush)tabBar.Resources["TabActiveBackgroundBrush"]!).Color,
                        ((ISolidColorBrush)tabBar.Resources["TabActiveForegroundBrush"]!).Color,
                        ((ISolidColorBrush)tabBar.Resources["TabStripBackgroundBrush"]!).Color,
                        ((ISolidColorBrush)tabBar.Resources["TabInactiveForegroundBrush"]!).Color,
                        ((ISolidColorBrush)tabBar.Resources["TabHoverBackgroundBrush"]!).Color,
                        ((ISolidColorBrush)tabBar.Resources["TabHoverForegroundBrush"]!).Color,
                        ((ISolidColorBrush)tabBar.Resources["TabActiveAccentBrush"]!).Color));
                }
            }

            // Invalid/empty theme strings must fall back to opaque colors rather than transparent A=0.
            var invalidTheme = new FileViewTheme
            {
                ActiveBackground = "",
                InactiveBackground = "not-a-color",
                ActiveForeground = "",
                InactiveForeground = "invalid",
                CursorOutline = "",
                FontSize = 14,
            };
            leftPane.UpdateChromeAppearance(invalidTheme, isFocused: true);
            rightPane.UpdateChromeAppearance(invalidTheme, isFocused: false);

            var fallbackStripAlpha = ((ISolidColorBrush)leftTabBar.Resources["TabStripBackgroundBrush"]!).Color.A;
            var fallbackActiveAlpha = ((ISolidColorBrush)leftTabBar.Resources["TabActiveBackgroundBrush"]!).Color.A;
            var fallbackGridAlpha = ((ISolidColorBrush)leftGridBar.Background!).Color.A;
            var unfocusedStripAlpha = ((ISolidColorBrush)rightTabBar.Resources["TabStripBackgroundBrush"]!).Color.A;
            var unfocusedActiveAlpha = ((ISolidColorBrush)rightTabBar.Resources["TabActiveBackgroundBrush"]!).Color.A;
            var unfocusedGridAlpha = ((ISolidColorBrush)rightGridBar.Background!).Color.A;

            view.Close();
            return (
                results,
                fallbackStripAlpha,
                fallbackActiveAlpha,
                fallbackGridAlpha,
                unfocusedStripAlpha,
                unfocusedActiveAlpha,
                unfocusedGridAlpha);
        });

        Assert.Contains(snapshots.results, r => r.Name == "high-contrast" && r.ActualFontSize == 14.0);

        foreach (var entry in snapshots.results)
        {
            var focusLabel = entry.IsFocused ? "focused" : "unfocused";
            Assert.Equal(entry.ExpectedFontSize, entry.ActualFontSize);

            var activeContrast = ThemeColorHelper.ContrastRatio(entry.ActiveFg, entry.ActiveBg);
            Assert.True(activeContrast >= 4.5,
                $"Theme '{entry.Name}' ({focusLabel}) active contrast {activeContrast:F2}:1 < 4.5:1");

            var inactiveContrast = ThemeColorHelper.ContrastRatio(entry.InactiveFg, entry.StripBg);
            Assert.True(inactiveContrast >= 4.5,
                $"Theme '{entry.Name}' ({focusLabel}) inactive contrast {inactiveContrast:F2}:1 < 4.5:1");

            var hoverContrast = ThemeColorHelper.ContrastRatio(entry.HoverFg, entry.HoverBg);
            Assert.True(hoverContrast >= 4.5,
                $"Theme '{entry.Name}' ({focusLabel}) hover contrast {hoverContrast:F2}:1 < 4.5:1");

            if (entry.IsFocused)
            {
                var accentContrast = ThemeColorHelper.ContrastRatio(entry.Accent, entry.ActiveBg);
                Assert.True(accentContrast >= 3.0,
                    $"Theme '{entry.Name}' focused accent contrast {accentContrast:F2}:1 < 3.0:1");
            }
        }

        Assert.Equal(255, snapshots.fallbackStripAlpha);
        Assert.Equal(255, snapshots.fallbackActiveAlpha);
        Assert.Equal(255, snapshots.fallbackGridAlpha);
        Assert.Equal(255, snapshots.unfocusedStripAlpha);
        Assert.Equal(255, snapshots.unfocusedActiveAlpha);
        Assert.Equal(255, snapshots.unfocusedGridAlpha);
    }

    private sealed class DelayedConnectTreeProvider : FakeFileProvider
    {
        private static readonly Google.Protobuf.WellKnownTypes.Timestamp Now =
            Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc));

        public DelayedConnectTreeProvider()
            : base([
                new FileOrDirectory { Name = "alpha", FullPath = "/alpha", LastWriteTime = Now, Directory = new CrabCommander.Directory() },
                new FileOrDirectory { Name = "beta", FullPath = "/beta", LastWriteTime = Now, Directory = new CrabCommander.Directory() },
                new FileOrDirectory { Name = "readme.txt", FullPath = "/readme.txt", LastWriteTime = Now, File = new PlainFile { SizeBytes = 42 } },
            ])
        {
        }

        public override async System.Threading.Tasks.Task Connect()
        {
            await System.Threading.Tasks.Task.Delay(25);
        }
    }
}
