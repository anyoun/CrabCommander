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
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.UI.Themes;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Google.Protobuf.WellKnownTypes;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// Theme demonstration and visual verification tests. Renders every shipped theme with a rich
/// dual-pane workspace showcasing all file-type icon categories, active vs. inactive pane styling,
/// cursor bar and outline, multi-selected rows, live filtering with match highlights and filter
/// badge, and the bottom F-key strip. Saves a PNG showcase screenshot for each theme under
/// <c>screenshots/themes/&lt;name&gt;.png</c> and inspects the rendered pixels.
/// </summary>
[Collection(HeadlessAvaloniaCollection.Name)]
public class ThemeShowcaseTests
{
    private readonly HeadlessAvaloniaFixture _avalonia;

    public ThemeShowcaseTests(HeadlessAvaloniaFixture avalonia) => _avalonia = avalonia;

    private static readonly string[] ExpectedShippedThemes =
    [
        "Light",
        "catppuccin-mocha",
        "dark",
        "dark-mono",
        "gruvbox-dark",
        "high-contrast",
        "midnight",
        "nord",
        "paper",
        "solarized",
        "solarized-light",
    ];

    public static IEnumerable<object[]> ShippedThemeNames =>
        ExpectedShippedThemes.Select(name => new object[] { name });

    private static ThemeCatalog LoadShippedCatalog() =>
        new(Path.Combine(AppContext.BaseDirectory, "themes"), userDirectory: null);

    [Fact]
    public void All_shipped_themes_maintain_readable_contrast_on_normal_and_highlighted_rows()
    {
        const double minimumWcagAaContrast = 4.5;
        var catalog = LoadShippedCatalog();

        foreach (var name in ExpectedShippedThemes)
        {
            var theme = catalog.Get(name);
            var activeBg = Color.Parse(theme.ActiveBackground);
            var inactiveBg = Color.Parse(theme.InactiveBackground);
            var cursorBg = Color.Parse(theme.CursorBackground);
            var activeFg = Color.Parse(theme.ActiveForeground);
            var inactiveFg = Color.Parse(theme.InactiveForeground);
            var selectedFg = Color.Parse(theme.SelectedForeground);
            var matchBlended = BlendOver(Color.Parse(theme.MatchHighlight), activeBg);

            AssertContrastAtLeast(name, "ActiveForeground on ActiveBackground", activeFg, activeBg, minimumWcagAaContrast);
            AssertContrastAtLeast(name, "ActiveForeground on CursorBackground", activeFg, cursorBg, minimumWcagAaContrast);
            AssertContrastAtLeast(name, "SelectedForeground on ActiveBackground", selectedFg, activeBg, minimumWcagAaContrast);
            AssertContrastAtLeast(name, "SelectedForeground on CursorBackground", selectedFg, cursorBg, minimumWcagAaContrast);
            AssertContrastAtLeast(name, "InactiveForeground on InactiveBackground", inactiveFg, inactiveBg, minimumWcagAaContrast);
            AssertContrastAtLeast(name, "ActiveForeground on MatchHighlight", activeFg, matchBlended, minimumWcagAaContrast);

            // Verify pinned tab icon contrast in both focused and unfocused pane states.
            var accentRaw = ThemeColorHelper.ParseColor(theme.CursorOutline, activeFg);
            foreach (var isFocused in new[] { true, false })
            {
                var baseBg = isFocused ? activeBg : inactiveBg;
                var baseFg = isFocused ? activeFg : inactiveFg;
                var tabStripBg = ThemeColorHelper.Blend(baseBg, activeFg, isFocused ? 0.08 : 0.05);
                var tabHoverBg = ThemeColorHelper.Blend(tabStripBg, activeFg, 0.08);
                var tabHoverFgRaw = ThemeColorHelper.Blend(baseFg, activeFg, 0.50);
                var tabActiveFg = ThemeColorHelper.EnsureContrast(baseFg, baseBg, activeFg, minimumWcagAaContrast);
                var tabInactiveFg = ThemeColorHelper.EnsureContrast(inactiveFg, tabStripBg, activeFg, minimumWcagAaContrast);
                var tabHoverFg = ThemeColorHelper.EnsureContrast(tabHoverFgRaw, tabHoverBg, activeFg, minimumWcagAaContrast);
                var tabPinActiveFg = ThemeColorHelper.EnsureContrast(isFocused ? accentRaw : inactiveFg, baseBg, tabActiveFg, minimumWcagAaContrast);
                var stateLabel = isFocused ? "focused" : "unfocused";

                AssertContrastAtLeast(name, $"TabPinActive ({stateLabel})", tabPinActiveFg, baseBg, minimumWcagAaContrast);
                AssertContrastAtLeast(name, $"TabPinInactive ({stateLabel})", tabInactiveFg, tabStripBg, minimumWcagAaContrast);
                AssertContrastAtLeast(name, $"TabPinHover ({stateLabel})", tabHoverFg, tabHoverBg, minimumWcagAaContrast);
            }
        }
    }

    private static void AssertContrastAtLeast(string themeName, string pairName, Color foreground, Color background, double minimum)
    {
        var ratio = ContrastRatio(foreground, background);
        Assert.True(ratio >= minimum,
            $"Theme '{themeName}' has low contrast ({ratio:F2}:1 < {minimum:F1}:1) for {pairName} ({foreground} on {background}).");
    }

    private static Color BlendOver(Color foreground, Color background)
    {
        var a = foreground.A / 255.0;
        var r = (byte)Math.Round(foreground.R * a + background.R * (1 - a));
        var g = (byte)Math.Round(foreground.G * a + background.G * (1 - a));
        var b = (byte)Math.Round(foreground.B * a + background.B * (1 - a));
        return Color.FromRgb(r, g, b);
    }

    private static double ContrastRatio(Color first, Color second)
    {
        var l1 = RelativeLuminance(first);
        var l2 = RelativeLuminance(second);
        var lighter = Math.Max(l1, l2);
        var darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double RelativeLuminance(Color color)
    {
        static double Linearize(byte channel)
        {
            var srgb = channel / 255.0;
            return srgb <= 0.03928 ? srgb / 12.92 : Math.Pow((srgb + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linearize(color.R) + 0.7152 * Linearize(color.G) + 0.0722 * Linearize(color.B);
    }

    [Fact]
    public void All_shipped_themes_load_cleanly_with_complete_icon_palettes()
    {
        var catalog = LoadShippedCatalog();

        foreach (var name in ExpectedShippedThemes)
        {
            Assert.True(catalog.Contains(name), $"Expected shipped theme '{name}' to be loaded by ThemeCatalog.");
            var theme = catalog.Get(name);
            var palette = FileIcons.PaletteOf(theme);

            foreach (var category in new[]
            {
                "Directory", "Image", "Video", "Audio", "Document",
                "Spreadsheet", "Presentation", "Archive", "Code", "Executable", "Library",
            })
            {
                Assert.True(palette.TryGetValue(category, out var color) && Color.TryParse(color, out _),
                    $"Theme '{name}' is missing a valid colour for icon category '{category}'.");
            }
        }
    }

    /// <summary>
    /// Demonstrates every shipped theme across all visual features of the main UI and inspects
    /// the captured showcase screenshot pixels.
    /// </summary>
    [Theory]
    [MemberData(nameof(ShippedThemeNames))]
    public void Shipped_theme_renders_full_feature_showcase_screenshot(string themeName)
    {
        var catalog = LoadShippedCatalog();
        var theme = catalog.Get(themeName);

        var result = _avalonia.OnUiThread(() =>
        {
            var provider = new FakeFileProvider([]);
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                new DialogService(),
                settingsService: null,
                themeCatalog: catalog,
                serverKey: Common.Settings.ServerScopeKey.Local,
                alreadyConnected: true);

            var view = new MainView
            {
                DataContext = vm,
                Width = 960,
                Height = 560,
            };
            view.Show();
            DrainUi();

            vm.Themes.Preview(themeName);
            vm.Left.SetListing("/workspace/project", CreateShowcaseEntries("/workspace/project"));
            vm.Right.SetListing("/workspace/archive", CreateShowcaseEntries("/workspace/archive"));
            DrainUi();

            var leftPane = view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == "LeftPane");
            var rightPane = view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == "RightPane");
            var leftList = leftPane.GetVisualDescendants().OfType<CustomFilesView>().Single();
            var rightList = rightPane.GetVisualDescendants().OfType<CustomFilesView>().Single();

            // 1. Apply a live filter on the right pane ("re") so it showcases inactive styling,
            //    match highlights behind matched characters, and the filter badge at the bottom.
            rightList.Focus();
            DrainUi();
            view.KeyTextInput("r");
            view.KeyTextInput("e");
            DrainUi();

            // 2. Focus the left pane, select two rows (README.md and deploy.sh) with Space so
            //    SelectedForeground is demonstrated, and park the active cursor on Program.cs.
            leftList.Focus();
            DrainUi();
            MoveDown(view, 5); // index 5: README.md
            PressKey(view, Key.Space, PhysicalKey.Space);
            MoveDown(view, 5); // index 10: deploy.sh
            PressKey(view, Key.Space, PhysicalKey.Space);
            MoveUp(view, 1);   // index 9: Program.cs (cursor row)
            DrainUi();

            var fileSlug = themeName.ToLowerInvariant();
            var shot = MainUiScreenshotTests.CaptureWindow(view, fileSlug, subdirectory: "themes");

            var leftBody = BoundsInWindow(FindPaneBody(leftPane), view);
            var rightBody = BoundsInWindow(FindPaneBody(rightPane), view);
            var leftListBounds = BoundsInWindow(leftList, view);
            var rowHeight = leftList.RowHeight;

            // Index 5 is selected (README.md); index 9 is the active cursor row (Program.cs).
            var selectedRowRect = new Rect(leftListBounds.X + 2, leftListBounds.Y + 5 * rowHeight + 1,
                Math.Max(1, leftListBounds.Width - 4), Math.Max(1, rowHeight - 2));
            var cursorRowRect = new Rect(leftListBounds.X + 2, leftListBounds.Y + 9 * rowHeight + 2,
                Math.Max(1, leftListBounds.Width - 4), Math.Max(1, rowHeight - 4));

            var filterBadge = rightPane.GetVisualDescendants().OfType<Border>()
                .Single(b => b.IsVisible && b.Child is TextBlock tb && tb.Text == "re");
            var filterBadgeRect = BoundsInWindow(filterBadge, view);

            var rightMatchedCount = vm.Right.Files.Count;
            view.Close();

            return (shot, leftBody, rightBody, leftListBounds, selectedRowRect, cursorRowRect, filterBadgeRect, rowHeight, rightMatchedCount);
        });

        // PNG saved cleanly to screenshots/themes/<name>.png.
        Assert.True(File.Exists(result.shot.SavedPath));
        Assert.True(new FileInfo(result.shot.SavedPath).Length > 0);

        // Active & inactive pane backgrounds match the theme palette.
        var activeBg = Color.Parse(theme.ActiveBackground);
        var inactiveBg = Color.Parse(theme.InactiveBackground);
        var cursorBg = Color.Parse(theme.CursorBackground);
        var selectedFg = Color.Parse(theme.SelectedForeground);

        Assert.True(result.shot.FractionMatching(result.leftBody, activeBg) > 0.50,
            $"Theme '{themeName}': active left pane should predominantly match {theme.ActiveBackground}.");
        Assert.True(result.shot.FractionMatching(result.rightBody, inactiveBg) > 0.65,
            $"Theme '{themeName}': inactive right pane should predominantly match {theme.InactiveBackground}.");

        // Active cursor bar and selected row foreground are visibly rendered.
        Assert.True(result.shot.FractionMatching(result.cursorRowRect, cursorBg) > 0.40,
            $"Theme '{themeName}': cursor row should predominantly match {theme.CursorBackground}.");
        Assert.True(result.shot.FractionMatching(result.selectedRowRect, selectedFg, tolerance: 35) > 0.005,
            $"Theme '{themeName}': selected row should contain pixels in SelectedForeground {theme.SelectedForeground}.");

        // All 11 category icons + text + cursor + selection produce rich multi-color output.
        Assert.True(result.shot.CountDistinctColors(result.leftListBounds) > 25,
            $"Theme '{themeName}': showcase left pane should render diverse icon and text colours.");

        // Right pane live filter matched multiple items and painted the filter badge.
        Assert.True(result.rightMatchedCount >= 3,
            $"Theme '{themeName}': expected right pane filter 're' to match >= 3 showcase entries.");
        Assert.True(result.filterBadgeRect.Width > 20 && result.filterBadgeRect.Height > 20);
        Assert.True(result.shot.CountDistinctColors(result.filterBadgeRect) > 5);

        // Measured row height expands cleanly for the theme's font size (14pt high-contrast is taller than 12pt).
        Assert.True(result.rowHeight >= 16);
        if (theme.FontSize >= 14)
        {
            Assert.True(result.rowHeight >= 21,
                $"Theme '{themeName}' uses {theme.FontSize}pt font and should measure taller rows (got {result.rowHeight}).");
        }
    }

    private static List<FileOrDirectory> CreateShowcaseEntries(string directory)
    {
        var now = Timestamp.FromDateTime(new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc));

        FileOrDirectory Dir(string name) => new()
        {
            Name = name,
            FullPath = $"{directory}/{name}",
            LastWriteTime = now,
            Directory = new CrabCommander.Directory(),
        };

        FileOrDirectory FileEntry(string name, long size, bool executable = false) => new()
        {
            Name = name,
            FullPath = $"{directory}/{name}",
            LastWriteTime = now,
            File = new PlainFile { SizeBytes = size, IsExecutable = executable },
        };

        return
        [
            Dir("src"),
            FileEntry("architecture.png", 482_110),
            FileEntry("demo_clip.mp4", 18_400_000),
            FileEntry("soundtrack.flac", 9_250_000),
            FileEntry("README.md", 6_420),
            FileEntry("budget_2026.xlsx", 142_800),
            FileEntry("roadmap.pptx", 3_120_500),
            FileEntry("release-v2.tar.gz", 24_900_000),
            FileEntry("Program.cs", 14_350),
            FileEntry("deploy.sh", 2_890, executable: true),
            FileEntry("libnative.so", 1_650_000),
            FileEntry("scratch.tmp", 512),
        ];
    }

    private static void MoveDown(Window window, int steps)
    {
        for (var i = 0; i < steps; i++)
        {
            PressKey(window, Key.Down, PhysicalKey.ArrowDown);
        }
    }

    private static void MoveUp(Window window, int steps)
    {
        for (var i = 0; i < steps; i++)
        {
            PressKey(window, Key.Up, PhysicalKey.ArrowUp);
        }
    }

    private static void PressKey(Window window, Key key, PhysicalKey physicalKey) =>
        window.KeyPress(key, RawInputModifiers.None, physicalKey, null);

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

    private static void DrainUi()
    {
        for (var i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
        }
    }
}
