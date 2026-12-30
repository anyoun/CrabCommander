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
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Commands;
using CrabCommander.UI.Themes;
using CrabCommander.UI.Utils;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static CrabCommander.Tests.PathBarTestHelpers;

namespace CrabCommander.Tests;

[Collection(HeadlessAvaloniaCollection.Name)]
public class MenuBarTests : IDisposable
{
    private readonly HeadlessAvaloniaFixture _avalonia;
    private readonly string _root;

    public MenuBarTests(HeadlessAvaloniaFixture avalonia)
    {
        _avalonia = avalonia;
        _root = Path.Combine(Path.GetTempPath(), $"CrabCommander.MenuBar.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public void BuildMenuBarSpecs_ContainsSevenTopLevelMenus_AndRoutesPreviewToF3Command()
    {
        _avalonia.OnUiThread(() =>
        {
            var provider = new CustomLocalProvider(_root);
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                new DialogService(),
                settingsService: null,
                themeCatalog: new ThemeCatalog(Path.Combine(AppContext.BaseDirectory, "themes"), userDirectory: null),
                isCompactMenuBarSupportedOverride: true);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            var specs = vm.BuildMenuBarSpecs();
            Assert.Equal(["File", "Edit", "View", "Go", "Tabs", "Commands", "Help"], specs.Select(s => s.Header).ToArray());
            Assert.All(specs, s => Assert.Null(s.IconGlyph));

            var fileMenu = specs.Single(s => s.Header == "File");
            var openItem = fileMenu.Children.Single(c => c.Header == "Open");
            Assert.Equal(UiIcons.FolderOpen, openItem.IconGlyph);

            var previewItem = fileMenu.Children.Single(c => c.Header == "Preview");
            Assert.Same(vm.ShowFloatingPreviewCommand, previewItem.Command);
            Assert.Equal(UiIcons.Eye, previewItem.IconGlyph);
            Assert.False(previewItem.IsEnabled);

            var deleteItem = fileMenu.Children.Single(c => c.Header == "Delete");
            Assert.True(deleteItem.IsDestructive);
            Assert.Equal(UiIcons.TrashCan, deleteItem.IconGlyph);

            var quickViewItem = fileMenu.Children.Single(c => c.Header == "Quick View");
            Assert.True(quickViewItem.IsCheckable);
            Assert.Null(quickViewItem.IconGlyph);

            // Single file enables Open With..., Edit, and Preview; folders and multi-selection disable them.
            var subDir = Path.Combine(_root, "sub");
            var fileA = Path.Combine(_root, "a.txt");
            var fileB = Path.Combine(_root, "b.txt");
            System.IO.Directory.CreateDirectory(subDir);
            File.WriteAllText(fileA, "a");
            File.WriteAllText(fileB, "b");

            var localProvider = new LocalFileProvider();
            using var localVm = new MainViewModel(
                localProvider,
                Disposable.Empty,
                new DialogService(),
                settingsService: null,
                themeCatalog: new ThemeCatalog(Path.Combine(AppContext.BaseDirectory, "themes"), userDirectory: null),
                serverKey: ServerScopeKey.Local,
                isCompactMenuBarSupportedOverride: true);
            WaitUntil(() => !localVm.IsLoading && !localVm.Left.IsLoading);
            localVm.Left.NavigateToPath(_root);
            WaitUntil(() => !localVm.Left.IsLoading && localVm.Left.Files.Any(f => f.Name == "a.txt") && localVm.Left.Files.Any(f => f.Name == "sub"));

            var parentItem = localVm.Left.Files.OfType<ParentDirectoryFileViewModel>().Single();
            var dirItem = localVm.Left.Files.Single(f => f.Name == "sub");
            var fileItem1 = localVm.Left.Files.Single(f => f.Name == "a.txt");
            var fileItem2 = localVm.Left.Files.Single(f => f.Name == "b.txt");

            // Parent entry ("..") keeps Open enabled while disabling non-parent item actions.
            localVm.Left.PickedItems = new StaticQueryAdaptor([parentItem]);
            localVm.Left.CursorItem = parentItem;
            Assert.False(localVm.Left.HasActionableItem);
            Assert.False(localVm.ShowPropertiesCommand.CanExecute(null));
            var parentFileMenu = localVm.BuildMenuBarSpecs().Single(s => s.Header == "File").Children;
            var parentEditMenu = localVm.BuildMenuBarSpecs().Single(s => s.Header == "Edit").Children;
            Assert.True(parentFileMenu.Single(c => c.Header == "Open").IsEnabled);
            foreach (var header in new[] { "Copy to Other Pane", "Move to Other Pane", "Rename...", "Delete", "Delete Permanently", "Properties" })
            {
                Assert.False(parentFileMenu.Single(c => c.Header == header).IsEnabled);
            }
            foreach (var header in new[] { "Cut", "Copy", "Copy Path(s)" })
            {
                Assert.False(parentEditMenu.Single(c => c.Header == header).IsEnabled);
            }

            localVm.Left.PickedItems = new StaticQueryAdaptor([dirItem]);
            localVm.Left.CursorItem = dirItem;
            Assert.True(localVm.Left.HasActionableItem);
            Assert.True(localVm.ShowPropertiesCommand.CanExecute(null));
            var folderFileMenu = localVm.BuildMenuBarSpecs().Single(s => s.Header == "File").Children;
            Assert.False(folderFileMenu.Single(c => c.Header == "Open With...").IsEnabled);
            Assert.False(folderFileMenu.Single(c => c.Header == "Edit").IsEnabled);
            Assert.False(folderFileMenu.Single(c => c.Header == "Preview").IsEnabled);
            Assert.True(folderFileMenu.Single(c => c.Header == "Properties").IsEnabled);
            Assert.False(localVm.OpenWithCommand.CanExecute(null));

            localVm.Left.PickedItems = new StaticQueryAdaptor([fileItem1]);
            localVm.Left.CursorItem = fileItem1;
            var singleFileMenu = localVm.BuildMenuBarSpecs().Single(s => s.Header == "File").Children;
            Assert.True(singleFileMenu.Single(c => c.Header == "Open With...").IsEnabled);
            Assert.True(singleFileMenu.Single(c => c.Header == "Edit").IsEnabled);
            Assert.True(singleFileMenu.Single(c => c.Header == "Preview").IsEnabled);
            Assert.True(localVm.OpenWithCommand.CanExecute(null));

            localVm.Left.PickedItems = new StaticQueryAdaptor([fileItem1, fileItem2]);
            var multiFileMenu = localVm.BuildMenuBarSpecs().Single(s => s.Header == "File").Children;
            Assert.False(multiFileMenu.Single(c => c.Header == "Open With...").IsEnabled);
            Assert.False(multiFileMenu.Single(c => c.Header == "Edit").IsEnabled);
            Assert.False(multiFileMenu.Single(c => c.Header == "Preview").IsEnabled);
            Assert.False(localVm.OpenWithCommand.CanExecute(null));

            var editMenu = specs.Single(s => s.Header == "Edit");
            Assert.Null(editMenu.Children.Single(c => c.Header == "Copy Path(s)").IconGlyph);

            var viewMenu = specs.Single(s => s.Header == "View");
            var refreshItem = viewMenu.Children.Single(c => c.Header == "Refresh");
            Assert.Equal(UiIcons.RotateRight, refreshItem.IconGlyph);

            var detailsItem = viewMenu.Children.Single(c => c.Header == "Details");
            Assert.True(detailsItem.IsCheckable);
            Assert.Null(detailsItem.IconGlyph);

            var showMenuBarItem = viewMenu.Children.Single(c => c.Header == "Show Menu Bar");
            Assert.True(showMenuBarItem.IsCheckable);
            Assert.True(showMenuBarItem.IsChecked);
            Assert.Null(showMenuBarItem.IconGlyph);

            var themeMenu = viewMenu.Children.Single(s => s.Header == "Theme");
            Assert.Equal(UiIcons.Palette, themeMenu.IconGlyph);
            Assert.Contains(themeMenu.Children, t => t.IsCheckable && t.IsChecked && t.IconGlyph is null);

            // Top-level built items must remain text-only, while primary child actions carry monochrome icons.
            var builtTopLevel = MenuBarBuilder.BuildMenuItems(specs, topLevel: true).OfType<MenuItem>().ToList();
            Assert.All(builtTopLevel, m => Assert.Null(m.Icon));

            var builtFileChildren = MenuBarBuilder.BuildMenuItems(fileMenu.Children).OfType<MenuItem>().ToList();
            Assert.NotNull(builtFileChildren.Single(m => (string?)m.Header == "Open").Icon);
            Assert.Contains("danger", builtFileChildren.Single(m => (string?)m.Header == "Delete").Classes);
            Assert.Null(builtFileChildren.Single(m => (string?)m.Header == "Quick View").Icon);
            return true;
        });
    }

    [Fact]
    public void ApplyChromeTheme_Solarized_UpdatesPopupAndDialogBrushes()
    {
        _avalonia.OnUiThread(() =>
        {
            var provider = new CustomLocalProvider(_root);
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, ThemeCatalog.CreateDefault());
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Themes.Save("Solarized");
            Dispatcher.UIThread.RunJobs();

            Assert.True(view.Resources.TryGetResource("MenuPopupBackgroundBrush", null, out var popupObj));
            var popupBrush = Assert.IsType<SolidColorBrush>(popupObj);
            // Solarized Dark background is #002B36 blended slightly lighter (blue-teal, distinct from neutral #2C2C2C).
            Assert.True(popupBrush.Color.B > popupBrush.Color.R + 20, $"Expected Solarized blue-teal tint, got {popupBrush.Color}.");

            Assert.True(view.Resources.TryGetResource("DialogSurfaceBackgroundBrush", null, out var dialogObj));
            var dialogBrush = Assert.IsType<SolidColorBrush>(dialogObj);
            Assert.True(dialogBrush.Color.B > dialogBrush.Color.R + 20, $"Expected Solarized dialog tint, got {dialogBrush.Color}.");

            // CommandPaletteView must inherit the live theme dynamically rather than shadowing with a static fallback.
            var palette = view.GetVisualDescendants().OfType<CommandPaletteView>().Single();
            Assert.True(palette.TryFindResource("DialogSurfaceBackgroundBrush", null, out var paletteBgObj));
            var paletteBg = Assert.IsType<SolidColorBrush>(paletteBgObj);
            Assert.True(paletteBg.Color.B > paletteBg.Color.R + 20, $"Expected Solarized CommandPalette tint, got {paletteBg.Color}.");

            Assert.True(Application.Current!.Resources.TryGetResource("MenuFlyoutPresenterBackground", null, out var appFlyoutObj));
            Assert.IsType<SolidColorBrush>(appFlyoutObj);

            view.Close();
            return true;
        });
    }

    [Fact]
    public void TryParseGestures_ParsesNumpadDisplayHints_AndSkipsEnterAndCocoaTextChordsForNativeMenu()
    {
        var mult = MenuBarBuilder.TryParseFirstGesture("Num *");
        Assert.NotNull(mult);
        Assert.Equal(Key.Multiply, mult!.Key);

        var add = MenuBarBuilder.TryParseFirstGesture("Num +");
        Assert.NotNull(add);
        Assert.Equal(Key.Add, add!.Key);

        var sub = MenuBarBuilder.TryParseFirstGesture("Num -");
        Assert.NotNull(sub);
        Assert.Equal(Key.Subtract, sub!.Key);

        var altSameExt = MenuBarBuilder.TryParseFirstGesture("Opt+Num +");
        Assert.NotNull(altSameExt);
        Assert.Equal(Key.Add, altSameExt!.Key);
        Assert.Equal(KeyModifiers.Alt, altSameExt.KeyModifiers);

        // Unmodified Enter / Num * and macOS responder chords must never hijack TextBox input via NSMenu.
        Assert.Null(MenuBarBuilder.TryParseNativeMenuGesture("Enter"));
        Assert.Null(MenuBarBuilder.TryParseNativeMenuGesture("Num *"));
        Assert.Null(MenuBarBuilder.TryParseNativeMenuGesture("Cmd+C"));
        Assert.Null(MenuBarBuilder.TryParseNativeMenuGesture("Cmd+X"));
        Assert.Null(MenuBarBuilder.TryParseNativeMenuGesture("Cmd+V"));
        Assert.Null(MenuBarBuilder.TryParseNativeMenuGesture("Cmd+A"));

        // Safe chords and F-keys stay active in NativeMenu.
        Assert.Equal(Key.T, MenuBarBuilder.TryParseNativeMenuGesture("Cmd+T")?.Key);
        Assert.Equal(Key.F3, MenuBarBuilder.TryParseNativeMenuGesture("F3")?.Key);
    }

    [Fact]
    public void FileMenuPreview_ShowsWithoutTogglingClosed_AndDisablesOnFolders()
    {
        var filePath = Path.Combine(_root, "sample.txt");
        File.WriteAllText(filePath, "hello preview");
        System.IO.Directory.CreateDirectory(Path.Combine(_root, "subdir"));

        _avalonia.OnUiThread(() =>
        {
            var provider = new CustomLocalProvider(_root);
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null, isCompactMenuBarSupportedOverride: true);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            var folderVm = vm.Left.Files.Single(f => f.Name == "subdir");
            vm.Left.CursorItem = folderVm;
            var folderPreview = vm.BuildMenuBarSpecs().Single(s => s.Header == "File").Children.Single(c => c.Header == "Preview");
            Assert.False(folderPreview.IsEnabled);

            var fileVm = vm.Left.Files.Single(f => f.Name == "sample.txt");
            vm.Left.CursorItem = fileVm;
            var filePreview = vm.BuildMenuBarSpecs().Single(s => s.Header == "File").Children.Single(c => c.Header == "Preview");
            Assert.True(filePreview.IsEnabled);

            filePreview.Command!.Execute(null);
            Assert.True(vm.Preview.IsFloatingPreviewOpen);

            // Re-invoking File -> Preview must keep the preview open rather than toggling it closed.
            filePreview.Command!.Execute(null);
            Assert.True(vm.Preview.IsFloatingPreviewOpen);
            vm.Preview.CloseFloatingPreview();
            return true;
        });
    }

    [Fact]
    public void CompactMenuBar_DefaultsVisible_TogglesWithCtrlShiftM_AndPersistsInSettings()
    {
        var dbPath = Path.Combine(_root, "settings.db");
        var settings = new SettingsService(() => new SettingsDbContext(
            new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options));
        settings.Load();
        Assert.True(settings.Current.ShowMenuBar);

        var (visibleInitial, visibleAfterToggle, visibleAfterRestore) = _avalonia.OnUiThread(() =>
        {
            var provider = new CustomLocalProvider(_root);
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                new DialogService(),
                settingsService: settings,
                themeCatalog: null,
                isCompactMenuBarSupportedOverride: true);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            var border = view.FindControl<Border>("CompactMenuBarBorder")!;
            var menu = view.FindControl<Menu>("CompactMenuBar")!;
            Assert.Equal(7, menu.ItemsSource?.OfType<MenuItem>().Count() ?? 0);

            var initial = border.IsVisible;

            view.KeyPress(Key.M, HeadlessAvaloniaFixture.CommandRawModifier | RawInputModifiers.Shift, PhysicalKey.M, null);
            Dispatcher.UIThread.RunJobs();
            var afterToggle = border.IsVisible;

            vm.ToggleMenuBarCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            var afterRestore = border.IsVisible;

            // Leave hidden once at the end to verify persistence
            vm.ToggleMenuBarCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            view.Close();
            return (initial, afterToggle, afterRestore);
        });

        Assert.True(visibleInitial);
        Assert.False(visibleAfterToggle);
        Assert.True(visibleAfterRestore);

        var reloaded = new SettingsService(() => new SettingsDbContext(
            new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options));
        reloaded.Load();
        Assert.False(reloaded.Current.ShowMenuBar);
    }

    [Fact]
    public void MacOsMode_PopulatesNativeMenu_AndHidesCompactMenuBar()
    {
        _avalonia.OnUiThread(() =>
        {
            var provider = new CustomLocalProvider(_root);
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                new DialogService(),
                settingsService: null,
                themeCatalog: null,
                isCompactMenuBarSupportedOverride: false);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            var border = view.FindControl<Border>("CompactMenuBarBorder")!;
            Assert.False(border.IsVisible);
            Assert.False(vm.IsCompactMenuBarVisible);

            var nativeMenu = NativeMenu.GetMenu(view);
            Assert.NotNull(nativeMenu);
            Assert.Equal(7, nativeMenu!.Items.Count);

            var nativeFileMenu = Assert.IsType<NativeMenuItem>(nativeMenu.Items[0]).Menu;
            Assert.NotNull(nativeFileMenu);
            var nativePreviewItem = nativeFileMenu!.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Preview");
            Assert.Null(nativePreviewItem.Gesture);
            Assert.Equal("F3", vm.BuildMenuBarSpecs().Single(s => s.Header == "File").Children.Single(c => c.Header == "Preview").InputGestureText);

            var leftPane = view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == "LeftPane");
            var leftList = leftPane.GetVisualDescendants().OfType<CustomFilesView>().Single();
            leftList.Focus();
            Dispatcher.UIThread.RunJobs();

            Assert.False(vm.Preview.IsFloatingPreviewOpen);
            view.KeyPress(Key.F3, RawInputModifiers.None, PhysicalKey.F3, null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Preview.IsFloatingPreviewOpen);

            view.KeyPress(Key.F3, RawInputModifiers.None, PhysicalKey.F3, null);
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Preview.IsFloatingPreviewOpen);

            vm.Left.BeginEditPath();
            Dispatcher.UIThread.RunJobs();
            view.KeyPress(Key.F3, RawInputModifiers.None, PhysicalKey.F3, null);
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Preview.IsFloatingPreviewOpen);
            vm.Left.CancelEditPath();

            view.Close();
            return true;
        });
    }

    [Fact]
    public void CompactMenuBar_ViewNestedSubmenus_StayOpenAndExecuteActions()
    {
        _avalonia.OnUiThread(() =>
        {
            var provider = new CustomLocalProvider(_root);
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                new DialogService(),
                settingsService: null,
                themeCatalog: new ThemeCatalog(Path.Combine(AppContext.BaseDirectory, "themes"), userDirectory: null),
                isCompactMenuBarSupportedOverride: true);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            var compactMenuBar = view.FindControl<Menu>("CompactMenuBar")!;
            var viewMenuItem = compactMenuBar.ItemsSource!.OfType<MenuItem>().Single(i => (string?)i.Header == "View");

            viewMenuItem.Open();
            Dispatcher.UIThread.RunJobs();
            Assert.True(viewMenuItem.IsSubMenuOpen);

            var sortByItem = viewMenuItem.ItemsSource!.OfType<MenuItem>().Single(i => (string?)i.Header == "Sort By");
            sortByItem.Open();
            Dispatcher.UIThread.RunJobs();

            Assert.Same(sortByItem, viewMenuItem.ItemsSource!.OfType<MenuItem>().Single(i => (string?)i.Header == "Sort By"));
            Assert.True(sortByItem.IsSubMenuOpen);

            var sizeSortItem = sortByItem.ItemsSource!.OfType<MenuItem>().Single(i => (string?)i.Header == "Size");
            sizeSortItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("size", vm.Left.SortColumnId);

            // Reopen View -> Theme and verify nested Theme submenu stays open and applies a theme.
            viewMenuItem.Open();
            Dispatcher.UIThread.RunJobs();
            var themeMenuItem = viewMenuItem.ItemsSource!.OfType<MenuItem>().Single(i => (string?)i.Header == "Theme");
            themeMenuItem.Open();
            Dispatcher.UIThread.RunJobs();

            Assert.Same(themeMenuItem, viewMenuItem.ItemsSource!.OfType<MenuItem>().Single(i => (string?)i.Header == "Theme"));
            Assert.True(themeMenuItem.IsSubMenuOpen);

            var targetThemeItem = themeMenuItem.ItemsSource!.OfType<MenuItem>()
                .First(i => !string.Equals((string?)i.Header, vm.Themes.ThemeName, StringComparison.OrdinalIgnoreCase));
            var targetThemeName = (string)targetThemeItem.Header!;
            targetThemeItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(targetThemeName, vm.Themes.ThemeName);

            view.Close();
            return true;
        });
    }

    [Fact]
    public void MacOsMode_RefreshMenus_ReusesSingleNativeMenuInstanceAndUpdatesInPlace()
    {
        var filePath = Path.Combine(_root, "sample.txt");
        File.WriteAllText(filePath, "hello native menu");
        System.IO.Directory.CreateDirectory(Path.Combine(_root, "subdir"));

        _avalonia.OnUiThread(() =>
        {
            var themeCatalog = new ThemeCatalog(Path.Combine(AppContext.BaseDirectory, "themes"), userDirectory: null);
            var view = new MainView { Width = 960, Height = 560 };

            var windowMenuAssignments = new List<NativeMenu?>();
            var submenuMutations = new List<(NativeMenuItem Item, NativeMenu? OldMenu, NativeMenu? NewMenu)>();

            using var windowMenuSub = NativeMenu.MenuProperty.Changed.Subscribe(e =>
            {
                if (ReferenceEquals(e.Sender, view))
                {
                    windowMenuAssignments.Add(e.NewValue.GetValueOrDefault());
                }
            });
            using var itemMenuSub = NativeMenuItem.MenuProperty.Changed.Subscribe(e =>
            {
                var oldMenu = e.OldValue.GetValueOrDefault();
                var newMenu = e.NewValue.GetValueOrDefault();
                if (oldMenu is not null && !ReferenceEquals(oldMenu, newMenu))
                {
                    submenuMutations.Add(((NativeMenuItem)e.Sender, oldMenu, newMenu));
                }
            });

            var provider = new CustomLocalProvider(_root);
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                new DialogService(),
                settingsService: null,
                themeCatalog: themeCatalog,
                isCompactMenuBarSupportedOverride: false);

            view.DataContext = vm;
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            var rootMenu = NativeMenu.GetMenu(view);
            Assert.NotNull(rootMenu);
            Assert.Single(windowMenuAssignments);
            Assert.Same(rootMenu, windowMenuAssignments[0]);
            Assert.Equal(7, rootMenu!.Items.Count);

            var topItems = rootMenu.Items.Cast<NativeMenuItem>().ToList();
            var topSubmenus = topItems.Select(i => i.Menu).ToList();
            Assert.All(topSubmenus, m => Assert.NotNull(m));

            var fileMenu = topItems.Single(i => i.Header == "File").Menu!;
            var viewMenu = topItems.Single(i => i.Header == "View").Menu!;
            var sortByMenu = viewMenu.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Sort By").Menu!;
            var themeMenu = viewMenu.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Theme").Menu!;

            void AssertMenuIdentitiesUnchanged()
            {
                Assert.Single(windowMenuAssignments);
                Assert.Same(rootMenu, NativeMenu.GetMenu(view));
                Assert.Empty(submenuMutations);

                var currentTopItems = rootMenu.Items.Cast<NativeMenuItem>().ToList();
                Assert.Equal(topItems.Count, currentTopItems.Count);
                for (var i = 0; i < topItems.Count; i++)
                {
                    Assert.Same(topItems[i], currentTopItems[i]);
                    Assert.Same(topSubmenus[i], currentTopItems[i].Menu);
                }

                var currentViewMenu = currentTopItems.Single(i => i.Header == "View").Menu!;
                Assert.Same(sortByMenu, currentViewMenu.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Sort By").Menu);
                Assert.Same(themeMenu, currentViewMenu.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Theme").Menu);
            }

            // 1. Exact startup crash path: RefreshCommandStates() -> MenuStateChanged -> RefreshMenus()
            vm.RefreshCommandStates();
            Dispatcher.UIThread.RunJobs();
            AssertMenuIdentitiesUnchanged();

            // 2. Selection changes flip File -> Preview IsEnabled in-place.
            var folderVm = vm.Left.Files.Single(f => f.Name == "subdir");
            var fileVm = vm.Left.Files.Single(f => f.Name == "sample.txt");

            vm.Left.PickedItems = new StaticQueryAdaptor([folderVm]);
            vm.Left.CursorItem = folderVm;
            vm.RefreshCommandStates();
            Dispatcher.UIThread.RunJobs();
            AssertMenuIdentitiesUnchanged();
            var previewItem = fileMenu.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Preview");
            Assert.False(previewItem.IsEnabled);

            vm.Left.PickedItems = new StaticQueryAdaptor([fileVm]);
            vm.Left.CursorItem = fileVm;
            vm.RefreshCommandStates();
            Dispatcher.UIThread.RunJobs();
            AssertMenuIdentitiesUnchanged();
            Assert.Same(previewItem, fileMenu.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Preview"));
            Assert.True(previewItem.IsEnabled);

            // 3. Theme change checks target theme in-place without swapping View -> Theme submenu.
            var targetThemeName = vm.Themes.ThemeNames.First(n =>
                !string.Equals(n, vm.Themes.ThemeName, StringComparison.OrdinalIgnoreCase));
            vm.Themes.Save(targetThemeName);
            Dispatcher.UIThread.RunJobs();
            AssertMenuIdentitiesUnchanged();
            Assert.True(themeMenu.Items.OfType<NativeMenuItem>().Single(i => i.Header == targetThemeName).IsChecked);

            // 4. View mode toggle updates checkmarks in-place.
            vm.ViewThumbnailsCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            AssertMenuIdentitiesUnchanged();
            Assert.True(viewMenu.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Thumbnails").IsChecked);
            Assert.False(viewMenu.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Details").IsChecked);

            // 5. NativeMenu NeedsUpdate event reconciles in-place without replacing instances.
            var raiseNeedsUpdate = typeof(INativeMenuExporterEventsImplBridge).GetMethod(
                "RaiseNeedsUpdate",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.NotNull(raiseNeedsUpdate);
            raiseNeedsUpdate!.Invoke(rootMenu, null);
            Dispatcher.UIThread.RunJobs();
            AssertMenuIdentitiesUnchanged();

            // 6. Rebinding DataContext clears then repopulates the same root NativeMenu instance.
            view.DataContext = null;
            Dispatcher.UIThread.RunJobs();
            Assert.Single(windowMenuAssignments);
            Assert.Same(rootMenu, NativeMenu.GetMenu(view));
            Assert.Empty(rootMenu.Items);
            Assert.Empty(submenuMutations);

            var provider2 = new CustomLocalProvider(_root);
            using var vm2 = new MainViewModel(
                provider2,
                Disposable.Empty,
                new DialogService(),
                settingsService: null,
                themeCatalog: themeCatalog,
                isCompactMenuBarSupportedOverride: false);
            view.DataContext = vm2;
            WaitUntil(() => !vm2.IsLoading && !vm2.Left.IsLoading);
            Assert.Single(windowMenuAssignments);
            Assert.Same(rootMenu, NativeMenu.GetMenu(view));
            Assert.Equal(7, rootMenu.Items.Count);
            Assert.Empty(submenuMutations);

            // 7. Closing the window never calls NativeMenu.SetMenu(this, null) and clears items.
            view.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.Single(windowMenuAssignments);
            Assert.Same(rootMenu, NativeMenu.GetMenu(view));
            Assert.Empty(rootMenu.Items);
            Assert.Empty(submenuMutations);
            return true;
        });
    }

    [Fact]
    public void PopulateNativeMenu_ReconcilesInPlace_AndReplacesItemsWhenSubmenuKindChanges()
    {
        _avalonia.OnUiThread(() =>
        {
            var submenuMutations = new List<(NativeMenuItem Item, NativeMenu? OldMenu, NativeMenu? NewMenu)>();
            using var itemMenuSub = NativeMenuItem.MenuProperty.Changed.Subscribe(e =>
            {
                var oldMenu = e.OldValue.GetValueOrDefault();
                var newMenu = e.NewValue.GetValueOrDefault();
                if (oldMenu is not null && !ReferenceEquals(oldMenu, newMenu))
                {
                    submenuMutations.Add(((NativeMenuItem)e.Sender, oldMenu, newMenu));
                }
            });

            var alwaysEnabledCmd = new AlwaysEnabledCommand();
            var otherCmd = new AlwaysEnabledCommand();

            var menu = MenuBarBuilder.BuildNativeMenu(
            [
                new MenuItemSpec
                {
                    Header = "Leaf",
                    Command = alwaysEnabledCmd,
                    CommandParameter = "p1",
                    IsEnabled = true,
                    InputGestureText = "Cmd+T",
                    IsCheckable = false,
                },
                MenuItemSpec.Separator(),
                new MenuItemSpec
                {
                    Header = "Submenu",
                    Children =
                    [
                        new MenuItemSpec { Header = "ChildA", Command = alwaysEnabledCmd, IsEnabled = true },
                    ],
                },
                new MenuItemSpec { Header = "ExtraLeaf", IsEnabled = true },
                new MenuItemSpec { Header = "TailToTrim", IsEnabled = true },
            ]);

            var originalLeaf = Assert.IsType<NativeMenuItem>(menu.Items[0]);
            var originalSeparator = Assert.IsType<NativeMenuItemSeparator>(menu.Items[1]);
            var originalSubmenuItem = Assert.IsType<NativeMenuItem>(menu.Items[2]);
            var originalSubmenu = originalSubmenuItem.Menu!;
            var originalChildA = Assert.IsType<NativeMenuItem>(originalSubmenu.Items[0]);
            var originalExtra = Assert.IsType<NativeMenuItem>(menu.Items[3]);

            // Reconcile in-place: same leaf/separator/submenu/child instances, updated props,
            // IsEnabled=false must win even when Command.CanExecute returns true, and tail is trimmed.
            MenuBarBuilder.PopulateNativeMenu(menu,
            [
                new MenuItemSpec
                {
                    Header = "LeafUpdated",
                    Command = otherCmd,
                    CommandParameter = "p2",
                    IsEnabled = false,
                    InputGestureText = "Cmd+W",
                    IsCheckable = true,
                    IsChecked = true,
                },
                MenuItemSpec.Separator(),
                new MenuItemSpec
                {
                    Header = "SubmenuUpdated",
                    Children =
                    [
                        new MenuItemSpec { Header = "ChildAUpdated", Command = otherCmd, IsEnabled = false },
                        new MenuItemSpec { Header = "ChildB", IsEnabled = true },
                    ],
                },
                new MenuItemSpec { Header = "ExtraLeaf", IsEnabled = true },
            ]);

            Assert.Equal(4, menu.Items.Count);
            Assert.Same(originalLeaf, menu.Items[0]);
            Assert.Equal("LeafUpdated", originalLeaf.Header);
            Assert.Same(otherCmd, originalLeaf.Command);
            Assert.Equal("p2", originalLeaf.CommandParameter);
            Assert.False(originalLeaf.IsEnabled);
            Assert.Equal(Key.W, originalLeaf.Gesture?.Key);
            Assert.Equal(MenuItemToggleType.CheckBox, originalLeaf.ToggleType);
            Assert.True(originalLeaf.IsChecked);

            Assert.Same(originalSeparator, menu.Items[1]);

            Assert.Same(originalSubmenuItem, menu.Items[2]);
            Assert.Same(originalSubmenu, originalSubmenuItem.Menu);
            Assert.Equal("SubmenuUpdated", originalSubmenuItem.Header);
            Assert.Equal(2, originalSubmenu.Items.Count);
            Assert.Same(originalChildA, originalSubmenu.Items[0]);
            Assert.Equal("ChildAUpdated", originalChildA.Header);
            Assert.Same(otherCmd, originalChildA.Command);
            Assert.False(originalChildA.IsEnabled);
            Assert.Equal("ChildB", Assert.IsType<NativeMenuItem>(originalSubmenu.Items[1]).Header);

            Assert.Same(originalExtra, menu.Items[3]);
            Assert.Empty(submenuMutations);

            // Structural transitions: leaf -> submenu, separator -> item, submenu -> leaf.
            // Each must replace the NativeMenuItem rather than mutating oldItem.Menu.
            MenuBarBuilder.PopulateNativeMenu(menu,
            [
                new MenuItemSpec
                {
                    Header = "NowSubmenu",
                    Children = [new MenuItemSpec { Header = "Nested", IsEnabled = true }],
                },
                new MenuItemSpec { Header = "WasSeparator", IsEnabled = true },
                new MenuItemSpec { Header = "NowLeaf", IsEnabled = true },
                MenuItemSpec.Separator(),
            ]);

            Assert.Equal(4, menu.Items.Count);
            var nowSubmenuItem = Assert.IsType<NativeMenuItem>(menu.Items[0]);
            Assert.NotSame(originalLeaf, nowSubmenuItem);
            Assert.Null(originalLeaf.Menu);
            Assert.NotNull(nowSubmenuItem.Menu);

            var wasSeparatorItem = Assert.IsType<NativeMenuItem>(menu.Items[1]);
            Assert.Equal("WasSeparator", wasSeparatorItem.Header);

            var nowLeafItem = Assert.IsType<NativeMenuItem>(menu.Items[2]);
            Assert.NotSame(originalSubmenuItem, nowLeafItem);
            Assert.Null(nowLeafItem.Menu);
            Assert.Same(originalSubmenu, originalSubmenuItem.Menu);

            Assert.IsType<NativeMenuItemSeparator>(menu.Items[3]);
            Assert.Empty(submenuMutations);
            return true;
        });
    }

    private sealed class AlwaysEnabledCommand : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) { }
    }

    private sealed class StaticQueryAdaptor(System.Collections.Generic.IEnumerable<FileViewModel> items) : IQueryAdaptor<FileViewModel>
    {
        private readonly System.Collections.Generic.IReadOnlyList<FileViewModel> _items = items.ToList();
        public System.Collections.Generic.IEnumerable<FileViewModel> GetItems() => _items;
    }
}
