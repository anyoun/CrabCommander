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
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Commands;
using CrabCommander.UI.Themes;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// Full-UI rendering tests that run the real CrabCommander Avalonia visual tree with Skia
/// software rendering (<c>UseHeadlessDrawing = false</c>), capture real pixel screenshots via
/// <see cref="HeadlessWindowExtensions.CaptureRenderedFrame"/>, save them as PNGs, and inspect
/// the rendered pixels of the main window.
/// </summary>
[Collection(HeadlessAvaloniaCollection.Name)]
public class MainUiScreenshotTests
{
    private readonly HeadlessAvaloniaFixture _avalonia;

    public MainUiScreenshotTests(HeadlessAvaloniaFixture avalonia) => _avalonia = avalonia;

    private static string ShippedFilesystemPath =>
        Path.Combine(AppContext.BaseDirectory, "filesystem.yaml");

    private static ThemeCatalog ShippedThemes =>
        new(Path.Combine(AppContext.BaseDirectory, "themes"), userDirectory: null);

    /// <summary>
    /// Runs the full startup sequence exactly as <see cref="CrabCommander.UI.App"/> does:
    /// opens <see cref="ServerSelectorView"/>, clicks Launch with the mock server selected,
    /// waits for <see cref="MainView"/> to open and populate both panes from <c>filesystem.yaml</c>,
    /// and inspects the rendered pixel screenshots of both windows.
    /// </summary>
    [Fact]
    public void Full_app_launch_from_server_selector_renders_populated_main_ui_screenshot()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"CrabCommander.UiScreenshot.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "settings.db");
        var previousCwd = Environment.CurrentDirectory;

        try
        {
            Environment.CurrentDirectory = AppContext.BaseDirectory;

            var result = _avalonia.OnUiThread(() =>
            {
                var locator = new TrackingViewLocator();
                var dialogService = new DialogService(
                    new DialogManager(viewLocator: locator, dialogFactory: new DialogFactory()));
                var settings = CreateTempSettings(dbPath);
                var selectorVm = new ServerSelectorViewModel(dialogService, settings)
                {
                    MockServerChecked = true,
                };

                dialogService.Show(null, selectorVm);
                DrainUi();

                var selectorView = locator.CreatedWindows.OfType<ServerSelectorView>().Single();
                var selectorShot = CaptureWindow(selectorView, "server-selector");

                // Click the real Launch button, closing the picker and opening MainView.
                var launchButton = selectorView.GetVisualDescendants().OfType<Button>()
                    .Single(b => (string?)b.Content == "Launch");
                var launchBounds = BoundsInWindow(launchButton, selectorView);
                var launchCenter = launchBounds.Center;
                selectorView.MouseDown(launchCenter, MouseButton.Left);
                selectorView.MouseUp(launchCenter, MouseButton.Left);

                MainView? mainView = null;
                MainViewModel? mainVm = null;
                WaitUntil(() =>
                {
                    mainView = locator.CreatedWindows.OfType<MainView>().LastOrDefault();
                    mainVm = mainView?.DataContext as MainViewModel;
                    return mainView is not null
                        && mainVm is not null
                        && !mainVm.IsLoading
                        && !mainVm.Left.IsLoading
                        && !mainVm.Right.IsLoading
                        && mainVm.Left.Files.Count > 0
                        && mainVm.Right.Files.Count > 0;
                });

                Assert.NotNull(mainView);
                Assert.NotNull(mainVm);

                mainView!.Width = 960;
                mainView.Height = 560;
                DrainUi();

                var leftPane = FindPane(mainView, "LeftPane");
                var rightPane = FindPane(mainView, "RightPane");
                var leftList = FindFilesView(leftPane);
                var rightList = FindFilesView(rightPane);
                leftList.Focus();
                DrainUi();

                var mainShot = CaptureWindow(mainView, "main-ui-launched");
                var regions = MeasureMainUiRegions(mainView, leftPane, rightPane, leftList, rightList);
                var leftCount = mainVm!.Left.Files.Count;
                var rightCount = mainVm.Right.Files.Count;
                var leftPath = mainVm.Left.CurrentPath;
                var rightPath = mainVm.Right.CurrentPath;
                var launchSucceeded = selectorVm.DialogResult == true;

                selectorView.Close();
                mainView.Close();
                mainVm.Dispose();

                return (selectorShot, mainShot, regions, leftCount, rightCount, leftPath, rightPath, launchSucceeded);
            });

            // 1. ServerSelectorView rendered real non-blank UI pixels and Launch succeeded.
            Assert.True(File.Exists(result.selectorShot.SavedPath));
            Assert.True(new FileInfo(result.selectorShot.SavedPath).Length > 0);
            Assert.True(result.selectorShot.CountDistinctColors(result.selectorShot.FullRect) > 10,
                "ServerSelectorView screenshot should contain rendered text and controls.");
            Assert.True(result.launchSucceeded, "ServerSelectorViewModel should complete launch with DialogResult == true.");

            // 2. MainView opened with populated dual panes from filesystem.yaml.
            Assert.Equal("/", result.leftPath);
            Assert.Equal("/", result.rightPath);
            Assert.True(result.leftCount >= 8, $"Expected populated left pane, got {result.leftCount} entries.");
            Assert.Equal(result.leftCount, result.rightCount);

            // 3. Inspect the captured MainView screenshot pixels.
            var shot = result.mainShot;
            var r = result.regions;
            Assert.True(File.Exists(shot.SavedPath));
            Assert.True(new FileInfo(shot.SavedPath).Length > 0);
            Assert.Equal(960, shot.Width);
            Assert.Equal(560, shot.Height);

            var light = FileViewTheme.Light;
            var activeBg = Color.Parse(light.ActiveBackground);
            var inactiveBg = Color.Parse(light.InactiveBackground);
            var cursorBg = Color.Parse(light.CursorBackground);

            // Left pane (active) paints white background and sky-blue cursor row, plus file text/icons.
            Assert.True(shot.FractionMatching(r.LeftPaneBody, activeBg) > 0.65,
                $"Active left pane should be predominantly {light.ActiveBackground} (got {shot.FractionMatching(r.LeftPaneBody, activeBg):P1}).");
            Assert.True(shot.FractionMatching(r.LeftFirstRow, cursorBg) > 0.45,
                $"Active left pane first row should show cursor fill {light.CursorBackground} (got {shot.FractionMatching(r.LeftFirstRow, cursorBg):P1}).");
            Assert.True(shot.CountDistinctColors(r.LeftListArea) > 15,
                "Active left pane should render colored folder icons, cursor, and text.");

            // Right pane (inactive) paints light-gray background with no active cursor fill, plus file text/icons.
            Assert.True(shot.FractionMatching(r.RightPaneBody, inactiveBg) > 0.65,
                $"Inactive right pane should be predominantly {light.InactiveBackground} (got {shot.FractionMatching(r.RightPaneBody, inactiveBg):P1}).");
            Assert.True(shot.FractionMatching(r.RightFirstRow, cursorBg) < 0.05,
                "Inactive right pane should not paint the active cursor background fill.");
            Assert.True(shot.CountDistinctColors(r.RightListArea) > 10,
                "Inactive right pane should render folder icons and dimmed file text.");

            // Bottom F-key action strip is visibly laid out and rendered at the bottom of the window.
            Assert.True(r.BottomStrip.Height >= 20, "Bottom F-key button strip must have positive height.");
            Assert.True(r.BottomStrip.Bottom <= shot.Height + 1, "Bottom F-key strip must stay inside the window.");
            Assert.True(shot.CountDistinctColors(r.BottomStrip) > 10,
                "Bottom F-key strip should render buttons and labels.");
        }
        finally
        {
            Environment.CurrentDirectory = previousCwd;
            try { System.IO.Directory.Delete(tempDir, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>
    /// Moving focus from the left pane to the right pane visibly flips the active/inactive
    /// pane backgrounds and cursor bar in the captured main UI screenshot.
    /// </summary>
    [Fact]
    public void Main_ui_screenshot_reflects_focus_switch_between_panes()
    {
        var (leftFocusedShot, rightFocusedShot, regions) = _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainViewModel();
            var view = ShowPopulatedMainView(vm);
            var leftPane = FindPane(view, "LeftPane");
            var rightPane = FindPane(view, "RightPane");
            var leftList = FindFilesView(leftPane);
            var rightList = FindFilesView(rightPane);

            leftList.Focus();
            DrainUi();
            var before = CaptureWindow(view, "main-ui-left-focused");

            rightList.Focus();
            DrainUi();
            var after = CaptureWindow(view, "main-ui-right-focused");

            var measured = MeasureMainUiRegions(view, leftPane, rightPane, leftList, rightList);
            view.Close();
            return (before, after, measured);
        });

        var activeBg = Color.Parse(FileViewTheme.Light.ActiveBackground);
        var inactiveBg = Color.Parse(FileViewTheme.Light.InactiveBackground);
        var cursorBg = Color.Parse(FileViewTheme.Light.CursorBackground);

        // Before: left active, right inactive.
        Assert.True(leftFocusedShot.FractionMatching(regions.LeftPaneBody, activeBg) > 0.65);
        Assert.True(leftFocusedShot.FractionMatching(regions.RightPaneBody, inactiveBg) > 0.65);
        Assert.True(leftFocusedShot.FractionMatching(regions.LeftFirstRow, cursorBg) > 0.45);
        Assert.True(leftFocusedShot.FractionMatching(regions.RightFirstRow, cursorBg) < 0.05);

        // After: left inactive, right active.
        Assert.True(rightFocusedShot.FractionMatching(regions.LeftPaneBody, inactiveBg) > 0.65);
        Assert.True(rightFocusedShot.FractionMatching(regions.RightPaneBody, activeBg) > 0.65);
        Assert.True(rightFocusedShot.FractionMatching(regions.LeftFirstRow, cursorBg) < 0.05);
        Assert.True(rightFocusedShot.FractionMatching(regions.RightFirstRow, cursorBg) > 0.45);

        // Both halves of the screenshot changed visibly.
        Assert.True(leftFocusedShot.FractionDifferentFrom(rightFocusedShot, regions.LeftPaneBody) > 0.70);
        Assert.True(leftFocusedShot.FractionDifferentFrom(rightFocusedShot, regions.RightPaneBody) > 0.70);
    }

    /// <summary>
    /// Switching themes through <see cref="MainViewModel.Themes"/> repaints the entire dual-pane
    /// UI screenshot in the shipped <c>dark.yaml</c> and <c>solarized.yaml</c> palettes.
    /// </summary>
    [Fact]
    public void Main_ui_screenshot_reflects_shipped_dark_and_solarized_themes()
    {
        var (darkShot, solarizedShot, regions) = _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainViewModel(ShippedThemes);
            var view = ShowPopulatedMainView(vm);
            var leftPane = FindPane(view, "LeftPane");
            var rightPane = FindPane(view, "RightPane");
            var leftList = FindFilesView(leftPane);
            var rightList = FindFilesView(rightPane);
            leftList.Focus();
            DrainUi();

            vm.Themes.Preview("dark");
            DrainUi();
            var dark = CaptureWindow(view, "main-ui-dark-theme");

            vm.Themes.Preview("solarized");
            DrainUi();
            var solarized = CaptureWindow(view, "main-ui-solarized-theme");

            var measured = MeasureMainUiRegions(view, leftPane, rightPane, leftList, rightList);
            view.Close();
            return (dark, solarized, measured);
        });

        // Dark theme palette from themes/dark.yaml.
        Assert.True(darkShot.FractionMatching(regions.LeftPaneBody, Color.Parse(FileViewTheme.Dark.ActiveBackground)) > 0.65);
        Assert.True(darkShot.FractionMatching(regions.RightPaneBody, Color.Parse(FileViewTheme.Dark.InactiveBackground)) > 0.65);
        Assert.True(darkShot.FractionMatching(regions.LeftFirstRow, Color.Parse(FileViewTheme.Dark.CursorBackground)) > 0.45);

        // Solarized theme palette from themes/solarized.yaml.
        Assert.True(solarizedShot.FractionMatching(regions.LeftPaneBody, Color.Parse(FileViewTheme.Solarized.ActiveBackground)) > 0.65);
        Assert.True(solarizedShot.FractionMatching(regions.RightPaneBody, Color.Parse(FileViewTheme.Solarized.InactiveBackground)) > 0.65);
        Assert.True(solarizedShot.FractionMatching(regions.LeftFirstRow, Color.Parse(FileViewTheme.Solarized.CursorBackground)) > 0.45);
    }

    /// <summary>
    /// Opening the command palette renders its centered panel and dimmed backdrop over both panes
    /// in the screenshot, and dismissing it with Escape restores the original main UI pixels.
    /// </summary>
    [Fact]
    public void Main_ui_screenshot_shows_command_palette_overlay_and_restores_on_escape()
    {
        var (baseline, withPalette, afterEscape, paletteRect, backdropSampleRect) = _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainViewModel();
            var view = ShowPopulatedMainView(vm);
            var leftPane = FindPane(view, "LeftPane");
            var leftList = FindFilesView(leftPane);
            leftList.Focus();
            DrainUi();

            var before = CaptureWindow(view, "main-ui-before-palette");

            // Open the palette through the real window keyboard gesture and type a query.
            view.KeyPress(Key.P, HeadlessAvaloniaFixture.CommandRawModifier | RawInputModifiers.Shift,
                PhysicalKey.P, "p");
            DrainUi();
            view.KeyTextInput("set");
            DrainUi();

            var palettePanel = view.GetVisualDescendants().OfType<Border>()
                .Single(b => b.Name == "PalettePanel");
            var panelBounds = BoundsInWindow(palettePanel, view);

            // Sample inside the lower-left area of the white active pane, outside the centered panel.
            var leftBody = BoundsInWindow(FindPaneBody(leftPane), view);
            var backdropSample = new Rect(leftBody.X + 20, leftBody.Bottom - 80, 120, 60);

            var openShot = CaptureWindow(view, "main-ui-command-palette");

            view.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            DrainUi();
            var closedShot = CaptureWindow(view, "main-ui-after-palette");

            view.Close();
            return (before, openShot, closedShot, panelBounds, backdropSample);
        });

        Assert.True(paletteRect.Width >= 400 && paletteRect.Height >= 60,
            $"Command palette panel should have non-trivial rendered size, got {paletteRect}.");

        // The centered palette visibly replaces what was behind it and contains rendered UI elements.
        Assert.True(baseline.FractionDifferentFrom(withPalette, paletteRect) > 0.20,
            "Command palette panel should visibly paint over the dual panes.");
        Assert.True(withPalette.CountDistinctColors(paletteRect) > 12,
            "Command palette panel should render border, query box, and command rows.");

        // The #66000000 backdrop visibly darkens the white active pane outside the palette panel.
        var avgLumaBefore = baseline.AverageLuminance(backdropSampleRect);
        var avgLumaDuring = withPalette.AverageLuminance(backdropSampleRect);
        Assert.True(avgLumaBefore - avgLumaDuring > 40,
            $"Backdrop should darken the pane (before={avgLumaBefore:F1}, during={avgLumaDuring:F1}).");

        // Dismissing with Escape restores the main UI screenshot cleanly.
        Assert.True(baseline.FractionDifferentFrom(afterEscape, baseline.FullRect) < 0.01,
            "Closing the command palette with Escape should restore the main UI screenshot.");
    }

    /// <summary>
    /// Typing into the focused pane filters the listing live and paints the dark filter badge
    /// at the bottom of the pane in the rendered screenshot.
    /// </summary>
    [Fact]
    public void Main_ui_screenshot_shows_live_filter_badge_over_focused_pane()
    {
        var (unfiltered, filtered, badgeRect, listRect, matchedNames) = _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainViewModel();
            var view = ShowPopulatedMainView(vm);
            var leftPane = FindPane(view, "LeftPane");
            var leftList = FindFilesView(leftPane);
            leftList.Focus();
            DrainUi();

            var before = CaptureWindow(view, "main-ui-unfiltered");

            view.KeyTextInput("u");
            view.KeyTextInput("s");
            DrainUi();

            var filterBorder = leftPane.GetVisualDescendants().OfType<Border>()
                .Single(b => b.IsVisible && b.Child is TextBlock tb && tb.Text == "us");
            var badge = BoundsInWindow(filterBorder, view);
            var listBounds = BoundsInWindow(leftList, view);
            var names = vm.Left.Files.Select(f => f.Name).ToArray();

            var after = CaptureWindow(view, "main-ui-filtered");
            view.Close();
            return (before, after, badge, listBounds, names);
        });

        // Fuzzy filter "us" matches both "Users" and "Volumes" (u..s).
        Assert.Equal(new[] { "Users", "Volumes" }, matchedNames);
        Assert.True(badgeRect.Width > 20 && badgeRect.Height > 20,
            $"Filter badge should have visible bounds, got {badgeRect}.");

        // The dark filter badge (#99000000 over white) visibly changes and darkens that region.
        Assert.True(unfiltered.FractionDifferentFrom(filtered, badgeRect) > 0.70);
        Assert.True(unfiltered.AverageLuminance(badgeRect) - filtered.AverageLuminance(badgeRect) > 80);

        // The file list itself also changed because non-matching rows disappeared.
        Assert.True(unfiltered.FractionDifferentFrom(filtered, listRect) > 0.02);
    }

    /// <summary>
    /// Verifies that bundled font names (<c>Nunito</c>, <c>Fira Code</c>) and the legacy
    /// <c>Nunito Sans</c> theme value resolve to the embedded <c>avares://</c> assets rather than
    /// falling back to an OS-dependent default font.
    /// </summary>
    [Fact]
    public void Bundled_and_legacy_theme_font_names_resolve_to_embedded_fonts()
    {
        var (nunitoUri, firaCodeUri, legacyUri) = _avalonia.OnUiThread(() => (
            CustomFilesView.ResolveFontFamily("Nunito").ToString(),
            CustomFilesView.ResolveFontFamily("Fira Code").ToString(),
            CustomFilesView.ResolveFontFamily("Nunito Sans").ToString()));

        Assert.Contains("avares://UI/Assets/Fonts#Nunito", nunitoUri);
        Assert.Contains("avares://UI/Assets/Fonts#Fira Code", firaCodeUri);
        Assert.Contains("avares://UI/Assets/Fonts#Nunito", legacyUri);
    }

    /// <summary>
    /// Verifies that <see cref="CustomFilesView"/> computes row height from the selected font's
    /// measured metrics (never clipping descenders on a 15px floor), honors
    /// <see cref="FileViewTheme.FontSize"/> when scaling up, and respects an explicit taller
    /// <see cref="FileViewTheme.RowHeight"/>.
    /// </summary>
    [Fact]
    public void Row_height_tracks_measured_font_metrics_and_prevents_descender_clipping()
    {
        var (defaultRowHeight, largerFontRowHeight, explicitTallRowHeight, defaultShot, largeFontShot, row1BottomEdge) =
            _avalonia.OnUiThread(() =>
            {
                using var vm = CreateMainViewModel(ShippedThemes);
                var view = ShowPopulatedMainView(vm);
                var leftPane = FindPane(view, "LeftPane");
                var leftList = FindFilesView(leftPane);
                leftList.Focus();
                DrainUi();

                var initialHeight = leftList.RowHeight;
                var shotDefault = CaptureWindow(view, "main-ui-measured-rows");

                // Row 1 is "Library" (contains lowercase 'y' descender). Check the bottom-most
                // pixel strip of that row's text area to ensure the descender has breathing room
                // and is not hard-clipped against the next row.
                var listBounds = BoundsInWindow(leftList, view);
                var row1BottomStrip = new Rect(listBounds.X + 18, listBounds.Y + initialHeight * 2 - 1, 80, 1);

                var bigFontTheme = FileViewTheme.Light;
                bigFontTheme.FontSize = 20;
                bigFontTheme.RowHeight = 15;
                vm.Left.Theme = bigFontTheme;
                vm.Right.Theme = bigFontTheme;
                DrainUi();
                var bigHeight = leftList.RowHeight;
                var shotBig = CaptureWindow(view, "main-ui-large-font");

                var tallRowTheme = FileViewTheme.Light;
                tallRowTheme.FontSize = 12;
                tallRowTheme.RowHeight = 32;
                vm.Left.Theme = tallRowTheme;
                DrainUi();
                var tallHeight = leftList.RowHeight;

                view.Close();
                return (initialHeight, bigHeight, tallHeight, shotDefault, shotBig, row1BottomStrip);
            });

        // 12pt Nunito is taller than the old hardcoded 15px row height; measuring expands the row.
        Assert.True(defaultRowHeight > 15, $"Expected measured row height > 15 for 12pt font, got {defaultRowHeight}.");
        // Larger font size grows the measured row height even when theme.RowHeight stays 15.
        Assert.True(largerFontRowHeight > defaultRowHeight + 6,
            $"Expected 20pt row height ({largerFontRowHeight}) to grow substantially over 12pt ({defaultRowHeight}).");
        // Explicit taller theme.RowHeight acts as a floor and is preserved.
        Assert.Equal(32, explicitTallRowHeight);

        // The very bottom 1px boundary of "Library" stays clean active background (#FFFFFF),
        // confirming the 'y' descender is no longer cut off at the row clip edge.
        Assert.True(defaultShot.FractionMatching(row1BottomEdge, Color.Parse("#FFFFFF")) > 0.95,
            "Descender row should have clean background margin at its bottom edge instead of clipped glyph pixels.");
        Assert.True(defaultShot.FractionDifferentFrom(largeFontShot, defaultShot.FullRect) > 0.03,
            "Changing FontSize should visibly re-render the file list.");
    }

    private static MainViewModel CreateMainViewModel(ThemeCatalog? themes = null)
    {
        var provider = new InMemoryFileProvider(ShippedFilesystemPath);
        return new MainViewModel(
            provider,
            Disposable.Empty,
            new DialogService(),
            settingsService: null,
            themeCatalog: themes,
            alreadyConnected: true);
    }

    private static MainView ShowPopulatedMainView(MainViewModel vm)
    {
        var view = new MainView
        {
            DataContext = vm,
            Width = 960,
            Height = 560,
        };
        view.Show();

        WaitUntil(() =>
            !vm.IsLoading
            && !vm.Left.IsLoading
            && !vm.Right.IsLoading
            && vm.Left.Files.Count > 0
            && vm.Right.Files.Count > 0);

        DrainUi();
        return view;
    }

    private static SettingsService CreateTempSettings(string dbPath)
    {
        var service = new SettingsService(() => new SettingsDbContext(
            new DbContextOptionsBuilder<SettingsDbContext>()
                .UseSqlite($"Data Source={dbPath}")
                .Options));
        service.Load();
        return service;
    }

    private static void DrainUi()
    {
        for (var i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            DrainUi();
            if (condition())
            {
                return;
            }

            Thread.Sleep(15);
        }

        DrainUi();
        Assert.True(condition(), $"Condition was not met within {timeoutMs}ms.");
    }

    private static PaneView FindPane(MainView view, string name) =>
        view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == name);

    private static CustomFilesView FindFilesView(PaneView pane) =>
        pane.GetVisualDescendants().OfType<CustomFilesView>().Single();

    private static Grid FindPaneBody(PaneView pane) =>
        pane.GetVisualDescendants().OfType<CustomFilesView>().Single()
            .FindAncestorOfType<ScrollViewer>()!
            .FindAncestorOfType<Grid>()!;

    private static Rect BoundsInWindow(Visual visual, Window window)
    {
        var topLeft = visual.TranslatePoint(new Point(0, 0), window)
            ?? throw new InvalidOperationException($"Visual {visual.GetType().Name} is not attached to window.");
        return new Rect(topLeft, visual.Bounds.Size);
    }

    private static MainUiRegions MeasureMainUiRegions(
        MainView view,
        PaneView leftPane,
        PaneView rightPane,
        CustomFilesView leftList,
        CustomFilesView rightList)
    {
        var leftBody = BoundsInWindow(FindPaneBody(leftPane), view);
        var rightBody = BoundsInWindow(FindPaneBody(rightPane), view);
        var leftListBounds = BoundsInWindow(leftList, view);
        var rightListBounds = BoundsInWindow(rightList, view);
        var rowHeight = leftList.RowHeight;

        var leftFirstRow = new Rect(leftListBounds.X + 2, leftListBounds.Y + 2,
            Math.Max(1, leftListBounds.Width - 4), Math.Max(1, rowHeight - 4));
        var rightFirstRow = new Rect(rightListBounds.X + 2, rightListBounds.Y + 2,
            Math.Max(1, rightListBounds.Width - 4), Math.Max(1, rowHeight - 4));

        var bottomGrid = view.GetVisualDescendants().OfType<Button>()
            .First(b => (string?)b.Content == "F5 Copy")
            .FindAncestorOfType<Grid>()!;
        var bottomStrip = BoundsInWindow(bottomGrid, view);

        return new MainUiRegions(
            leftBody,
            rightBody,
            leftListBounds,
            rightListBounds,
            leftFirstRow,
            rightFirstRow,
            bottomStrip);
    }

    internal static CapturedScreenshot CaptureWindow(Window window, string name, string? subdirectory = null)
    {
        DrainUi();
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);

        var outputDir = subdirectory is null
            ? Path.Combine(AppContext.BaseDirectory, "screenshots")
            : Path.Combine(AppContext.BaseDirectory, "screenshots", subdirectory);
        System.IO.Directory.CreateDirectory(outputDir);
        var path = Path.Combine(outputDir, $"{name}.png");
        frame!.Save(path, new PngBitmapEncoderOptions());

        return CapturedScreenshot.FromBitmap(frame, path);
    }

    private sealed record MainUiRegions(
        Rect LeftPaneBody,
        Rect RightPaneBody,
        Rect LeftListArea,
        Rect RightListArea,
        Rect LeftFirstRow,
        Rect RightFirstRow,
        Rect BottomStrip);

    private sealed class TrackingViewLocator : ViewLocator
    {
        public List<Window> CreatedWindows { get; } = [];

        public override ViewDefinition Locate(object viewModel)
        {
            var definition = base.Locate(viewModel);
            return new ViewDefinition(definition.ViewType, () =>
            {
                var instance = definition.Create();
                if (instance is Window window)
                {
                    CreatedWindows.Add(window);
                }

                return instance;
            });
        }
    }

    /// <summary>
    /// Decoded pixel snapshot of a rendered Avalonia window, allowing unit tests to inspect
    /// actual colors, regions, luminance, and visual diffs without brittle hash comparisons.
    /// </summary>
    internal sealed class CapturedScreenshot
    {
        private readonly byte[] _rgba;

        private CapturedScreenshot(int width, int height, byte[] rgba, string savedPath)
        {
            Width = width;
            Height = height;
            _rgba = rgba;
            SavedPath = savedPath;
        }

        public int Width { get; }
        public int Height { get; }
        public string SavedPath { get; }
        public Rect FullRect => new(0, 0, Width, Height);

        public static CapturedScreenshot FromBitmap(WriteableBitmap bitmap, string savedPath)
        {
            using var fb = bitmap.Lock();
            var width = fb.Size.Width;
            var height = fb.Size.Height;
            var raw = new byte[fb.RowBytes * height];
            Marshal.Copy(fb.Address, raw, 0, raw.Length);

            var rgba = new byte[width * height * 4];
            var isBgra = fb.Format == PixelFormat.Bgra8888;
            for (var y = 0; y < height; y++)
            {
                var srcRow = y * fb.RowBytes;
                var dstRow = y * width * 4;
                for (var x = 0; x < width; x++)
                {
                    var s = srcRow + x * 4;
                    var d = dstRow + x * 4;
                    if (isBgra)
                    {
                        rgba[d + 0] = raw[s + 2];
                        rgba[d + 1] = raw[s + 1];
                        rgba[d + 2] = raw[s + 0];
                        rgba[d + 3] = raw[s + 3];
                    }
                    else
                    {
                        rgba[d + 0] = raw[s + 0];
                        rgba[d + 1] = raw[s + 1];
                        rgba[d + 2] = raw[s + 2];
                        rgba[d + 3] = raw[s + 3];
                    }
                }
            }

            return new CapturedScreenshot(width, height, rgba, savedPath);
        }

        public Color GetPixel(int x, int y)
        {
            var i = (y * Width + x) * 4;
            return Color.FromArgb(_rgba[i + 3], _rgba[i + 0], _rgba[i + 1], _rgba[i + 2]);
        }

        public double FractionMatching(Rect region, Color target, int tolerance = 10)
        {
            var (x0, y0, x1, y1) = ClampRegion(region);
            var total = (x1 - x0) * (y1 - y0);
            if (total <= 0) return 0;

            var matched = 0;
            for (var y = y0; y < y1; y++)
            {
                for (var x = x0; x < x1; x++)
                {
                    var p = GetPixel(x, y);
                    if (Math.Abs(p.R - target.R) <= tolerance
                        && Math.Abs(p.G - target.G) <= tolerance
                        && Math.Abs(p.B - target.B) <= tolerance)
                    {
                        matched++;
                    }
                }
            }

            return (double)matched / total;
        }

        public int CountDistinctColors(Rect region)
        {
            var (x0, y0, x1, y1) = ClampRegion(region);
            var colors = new HashSet<uint>();
            for (var y = y0; y < y1; y++)
            {
                for (var x = x0; x < x1; x++)
                {
                    var p = GetPixel(x, y);
                    colors.Add(((uint)p.R << 16) | ((uint)p.G << 8) | p.B);
                }
            }

            return colors.Count;
        }

        public double AverageLuminance(Rect region)
        {
            var (x0, y0, x1, y1) = ClampRegion(region);
            var total = (x1 - x0) * (y1 - y0);
            if (total <= 0) return 0;

            double sum = 0;
            for (var y = y0; y < y1; y++)
            {
                for (var x = x0; x < x1; x++)
                {
                    var p = GetPixel(x, y);
                    sum += 0.2126 * p.R + 0.7152 * p.G + 0.0722 * p.B;
                }
            }

            return sum / total;
        }

        public double FractionDifferentFrom(CapturedScreenshot other, Rect region, int tolerance = 12)
        {
            Assert.Equal(Width, other.Width);
            Assert.Equal(Height, other.Height);

            var (x0, y0, x1, y1) = ClampRegion(region);
            var total = (x1 - x0) * (y1 - y0);
            if (total <= 0) return 0;

            var diff = 0;
            for (var y = y0; y < y1; y++)
            {
                for (var x = x0; x < x1; x++)
                {
                    var a = GetPixel(x, y);
                    var b = other.GetPixel(x, y);
                    if (Math.Abs(a.R - b.R) > tolerance
                        || Math.Abs(a.G - b.G) > tolerance
                        || Math.Abs(a.B - b.B) > tolerance)
                    {
                        diff++;
                    }
                }
            }

            return (double)diff / total;
        }

        private (int X0, int Y0, int X1, int Y1) ClampRegion(Rect region)
        {
            var x0 = Math.Clamp((int)Math.Floor(region.X), 0, Width);
            var y0 = Math.Clamp((int)Math.Floor(region.Y), 0, Height);
            var x1 = Math.Clamp((int)Math.Ceiling(region.Right), x0, Width);
            var y1 = Math.Clamp((int)Math.Ceiling(region.Bottom), y0, Height);
            return (x0, y0, x1, y1);
        }
    }
}
