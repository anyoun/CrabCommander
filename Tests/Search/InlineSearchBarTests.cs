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
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.Common.Search;
using CrabCommander.Common.Settings;
using CrabCommander.DecoderWorker;
using CrabCommander.UI.Models;
using CrabCommander.UI.Preview;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Microsoft.EntityFrameworkCore;

namespace CrabCommander.Tests.Search;

[Collection(HeadlessAvaloniaCollection.Name)]
public sealed class InlineSearchBarTests
{
    private readonly HeadlessAvaloniaFixture _avalonia;

    public InlineSearchBarTests(HeadlessAvaloniaFixture avalonia) => _avalonia = avalonia;

    [Fact]
    public void SearchHistoryStore_CapsAt25EntriesMru_PerServerAndKind()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"cc-search-hist-{Guid.NewGuid():N}.db");
        try
        {
            var opts = new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options;
            var clock = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
            var store = new SearchHistoryStore(() => new SettingsDbContext(opts), () => clock);

            for (var i = 1; i <= 30; i++)
            {
                clock = clock.AddSeconds(1);
                store.Record("local", SearchHistoryStore.KindInlineSearch, $"query-{i}");
            }

            // Re-record an older query to promote it to MRU.
            clock = clock.AddSeconds(1);
            store.Record("local", SearchHistoryStore.KindInlineSearch, "query-10");
            store.Record("local", SearchHistoryStore.KindJump, "jump-only");

            var recent = store.GetRecent("local", SearchHistoryStore.KindInlineSearch);
            Assert.Equal(SearchHistoryStore.MaxEntriesPerKind, recent.Count);
            Assert.Equal("query-10", recent[0]);
            Assert.Equal("query-30", recent[1]);
            Assert.DoesNotContain("query-1", recent);

            var jumpRecent = store.GetRecent("local", SearchHistoryStore.KindJump);
            Assert.Equal(["jump-only"], jumpRecent);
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
    public void SearchAutocompleteEngine_SuggestsTagPrefixesAndPostColonPresets()
    {
        var (pStart, pEnd, prefixItems) = SearchAutocompleteEngine.GetSuggestions("ext:cs si", caretIndex: 9);
        Assert.Equal(7, pStart);
        Assert.Equal(9, pEnd);
        Assert.Contains(prefixItems, i => i.InsertText == "size:>1kb");

        var (_, _, negItems) = SearchAutocompleteEngine.GetSuggestions("-pa", caretIndex: 3);
        Assert.Contains(negItems, i => i.InsertText == "-path:");

        var (_, _, typePresets) = SearchAutocompleteEngine.GetSuggestions("type:", caretIndex: 5);
        Assert.Contains(typePresets, i => i.DisplayText == "code");
        Assert.Contains(typePresets, i => i.DisplayText == "image");
        Assert.Contains(typePresets, i => i.DisplayText == "dir");

        var (_, _, modPresets) = SearchAutocompleteEngine.GetSuggestions("modified:", caretIndex: 9);
        Assert.Contains(modPresets, i => i.DisplayText == "7d");
        Assert.Contains(modPresets, i => i.DisplayText == "30d");

        var (appliedText, appliedCaret) = SearchAutocompleteEngine.ApplySuggestion("ext:cs si", pStart, pEnd, prefixItems.First(i => i.InsertText == "size:>1kb"));
        Assert.Equal("ext:cs size:>1kb", appliedText);
        Assert.Equal(appliedText.Length, appliedCaret);

        var (_, _, allEmptyItems) = SearchAutocompleteEngine.GetSuggestions("", caretIndex: 0);
        Assert.True(allEmptyItems.Count >= 18);
        Assert.Contains(typePresets, i => i.DisplayText == "audio");
        Assert.Contains(typePresets, i => i.DisplayText == "spreadsheet");
        Assert.Contains(typePresets, i => i.DisplayText == "executable");
        Assert.Equal(5, SearchAutocompleteEngine.StarterExamples.Count);
        Assert.NotEmpty(SearchAutocompleteEngine.ReferenceEntries);
    }

    [Fact]
    public void SyntaxHighlightedSearchBox_TracksSyntaxSpansAndRedValidationBorder()
    {
        var result = _avalonia.OnUiThread(() =>
        {
            var box = new SyntaxHighlightedSearchBox
            {
                Text = "ext:cs content:TODO -path:bin/",
            };
            var spanCount = box.CurrentSyntaxSpans.Count;
            var normalBorder = (box.CurrentBorderBrush as ISolidColorBrush)?.Color.ToString();

            box.HasValidationError = true;
            var errorBorder = (box.CurrentBorderBrush as ISolidColorBrush)?.Color.ToString();
            return (spanCount, normalBorder, errorBorder);
        });

        Assert.True(result.spanCount >= 3);
        Assert.NotEqual(result.normalBorder, result.errorBorder);
        Assert.Equal("#ffc62828", result.errorBorder, ignoreCase: true);
    }

    [Fact]
    public async Task PaneViewModel_InlineSearchBar_ValidatesErrors_SeedsContent_AndSurfacesM4Hints()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"cc-inline-wired-{Guid.NewGuid():N}.db");
        try
        {
            var opts = new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options;
            var settings = new SettingsService(() => new SettingsDbContext(opts));
            settings.Load();

            var provider = new InMemoryFileProvider();
            using var main = new MainViewModel(provider, new NoopDisposable(), new PathBarTestHelpers.RecordingDialogService(), settingsService: settings, themeCatalog: null);
            var pane = main.Left;

            // Open Ctrl+F empty state -> starter hints visible.
            pane.OpenOrFocusInlineSearch(seedContentPrefix: false);
            Assert.True(pane.IsInlineSearchMode);
            Assert.True(pane.IsSearchEmptyQuery);
            Assert.False(pane.HasNoMatchesWithDefaultExclusions);

            // Ctrl+Shift+F appends content: cleanly.
            pane.OpenOrFocusInlineSearch(seedContentPrefix: true);
            Assert.Equal("content:", pane.SearchContext.ActiveSpec?.RawQuery);
            Assert.True(pane.IsInlineContentSearchMode);
            Assert.False(pane.HasNoMatchesWithDefaultExclusions);

            // Contradictory semantic error: content:foo type:dir -> validation errors populated.
            pane.UpdateInlineSearchQueryText("content:foo type:dir", executeImmediately: false);
            Assert.True(pane.SearchContext.HasValidationErrors);
            Assert.False(pane.HasNoMatchesWithDefaultExclusions);

            // Before search finishes (debounce pending), M4 hint stays false.
            pane.UpdateInlineSearchQueryText("zzznomatchtoken", executeImmediately: false);
            Assert.False(pane.SearchContext.HasValidationErrors);
            Assert.False(pane.HasNoMatchesWithDefaultExclusions);

            // Execute search to completion => M4 hint activates and EmptyMessage stays cleared.
            await pane.StartInlineSearchAsync(new PaneSearchSpec(pane.CurrentPath, "zzznomatchtoken", IsContentMode: false), recordHistory: true);
            Assert.True(pane.HasNoMatchesWithDefaultExclusions);
            Assert.Equal(string.Empty, pane.EmptyMessage);
            Assert.Contains("hidden", pane.SearchNoMatchesHintText);
            Assert.Contains(".gitignore", pane.SearchNoMatchesHintText);
            Assert.Contains("zzznomatchtoken", pane.SearchBar.RecentQueries);

            // Toggle hidden:true gitignore:false clears the default-exclusion hint and preserves quoted spaces.
            var (q1, _) = InlineSearchBarViewModel.SetOrToggleFacet("content:\"foo  bar\" zzz", "hidden", "true");
            var (q2, _) = InlineSearchBarViewModel.SetOrToggleFacet(q1, "gitignore", "false");
            Assert.Contains("content:\"foo  bar\"", q2);
            pane.UpdateInlineSearchQueryText(q2, executeImmediately: false);
            Assert.False(pane.HasNoMatchesWithDefaultExclusions);

            // Guard: FindFiles/FullTextSearch do not hijack when an overlay is open.
            await main.OpenJumpToAnywhereAsync();
            Assert.True(main.HasOpenOverlay);
            pane.ExitInlineSearch();
            Assert.False(pane.IsInlineSearchMode);
            main.FindFilesCommand.Execute(null);
            Assert.False(pane.IsInlineSearchMode);

            // Verify InlineSearchBarView construction on UI thread.
            var barOk = _avalonia.OnUiThread(() =>
            {
                var bar = new InlineSearchBarView { DataContext = pane };
                try
                {
                    return bar.SearchBox is not null
                        && bar.FindControl<Border>("ValidationAlertBorder") is not null
                        && bar.FindControl<Button>("AddTagButton") is not null
                        && bar.FindControl<ListBox>("AutocompleteList") is { Focusable: false };
                }
                finally
                {
                    bar.DataContext = null;
                }
            });
            Assert.True(barOk);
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
    public void PaneSearchViewModel_EmitsMoreMatchesCueRow_WhenHitCountExceedsDisplayedLines()
    {
        var searchVm = new PaneSearchViewModel();
        var file = new FileOrDirectory { Name = "big.cs", FullPath = "/repo/big.cs", File = new PlainFile { SizeBytes = 5000 } };
        var line = new CrabCommander.Common.Search.ContentLineMatch(10, 120, "NEEDLE line", false, false, [new CrabCommander.Common.Search.SubmatchSpan(0, 6)]);
        var sr = new SearchResultFileViewModel(
            file,
            "repo/",
            hitCount: 25,
            isGroupedContentRow: true,
            isExpanded: true,
            matches: [line]);

        var rebuilt = searchVm.RebuildForGroupMode([sr], isContentMode: true, isGrouped: true, ReactiveUI.ReactiveCommand.Create<object>(_ => { }));
        Assert.Equal(3, rebuilt.Count);
        Assert.IsType<SearchResultFileViewModel>(rebuilt[0]);
        Assert.IsType<SearchMatchLineFileViewModel>(rebuilt[1]);
        var more = Assert.IsType<SearchMoreMatchesRowViewModel>(rebuilt[2]);
        Assert.Equal(24, more.HiddenMatchCount);
        Assert.Equal("… 24 more matches", more.DisplayText);

        // Sorting keeps SearchMoreMatchesRowViewModel attached right after its parent's match lines.
        var file2 = new FileOrDirectory { Name = "alpha.cs", FullPath = "/repo/alpha.cs", File = new PlainFile { SizeBytes = 100 } };
        var sr2 = new SearchResultFileViewModel(file2, "repo/", hitCount: 1, isGroupedContentRow: true, isExpanded: true);
        var cols = new[] { FileColumns.Name, FileColumns.Location, FileColumns.Size };
        var sorted = FileColumnSorter.Sort(
            [rebuilt[0], rebuilt[1], rebuilt[2], sr2],
            new TabSortSpec(FileColumnIds.Name, SortDirection.Ascending),
            cols);
        Assert.Same(sr2, sorted[0]);
        Assert.Same(rebuilt[0], sorted[1]);
        Assert.Same(rebuilt[1], sorted[2]);
        Assert.Same(more, sorted[3]);

        // Headless CustomFilesView rendering + SelectAll exclusion (regression test for DetailsListLayout crash).
        var renderOk = _avalonia.OnUiThread(() =>
        {
            var view = new CustomFilesView
            {
                Width = 800,
                Height = 300,
                ItemsSource = new DynamicData.Binding.ObservableCollectionExtended<FileViewModel>(sorted),
                Columns = cols,
            };
            var window = new Window { Width = 800, Height = 300, Content = view };
            window.Show();
            try
            {
                view.SelectAll();
                var marked = view.PickedItems.GetItems().ToList();
                Assert.DoesNotContain(more, marked);
                Assert.Contains(rebuilt[0], marked);
                Assert.Contains(sr2, marked);
                return true;
            }
            finally
            {
                window.Close();
            }
        });
        Assert.True(renderOk);
    }

    [Fact]
    public void PaneView_ResolvesNavBarBrushes_OnInlineSearchBar()
    {
        var ok = _avalonia.OnUiThread(() =>
        {
            var paneView = new PaneView();
            var window = new Window { Width = 800, Height = 500, Content = paneView };
            window.Show();
            try
            {
                var searchBar = paneView.FindControl<InlineSearchBarView>("InlineSearchBar");
                Assert.NotNull(searchBar);
                Assert.True(searchBar!.TryFindResource("NavBarBackgroundBrush", out var bg));
                Assert.NotNull(bg);
                Assert.True(searchBar.TryFindResource("NavBarBorderBrush", out var border));
                Assert.NotNull(border);
                return true;
            }
            finally
            {
                window.Close();
            }
        });
        Assert.True(ok);
    }

    [Fact]
    public void SyntaxHighlightedSearchBox_PlacesHorizontalMarginOnClippingBorder()
    {
        var ok = _avalonia.OnUiThread(() =>
        {
            var box = new SyntaxHighlightedSearchBox();
            var frame = Assert.IsType<Border>(box.Content);
            var grid = Assert.IsType<Grid>(frame.Child);
            var clip = grid.Children.OfType<Border>().FirstOrDefault(b => b.ClipToBounds);
            Assert.NotNull(clip);
            Assert.Equal(new Thickness(8, 0, 8, 0), clip!.Margin);
            var layer = Assert.IsType<TextBlock>(clip.Child);
            Assert.Equal(new Thickness(0), layer.Margin);
            return true;
        });
        Assert.True(ok);
    }

    [Fact]
    public void SyntaxHighlightedSearchBox_SelectionRendersWhiteTextOverContrastBlue_AndClearsOnBlur()
    {
        static double Luminance(Color c)
        {
            static double Channel(byte v)
            {
                var s = v / 255.0;
                return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
        }

        static double ContrastRatio(Color a, Color b)
        {
            var l1 = Luminance(a);
            var l2 = Luminance(b);
            return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
        }

        var white = Assert.IsAssignableFrom<ISolidColorBrush>(SyntaxHighlightedSearchBox.GetSelectionForegroundBrush()).Color;
        var lightSel = Assert.IsAssignableFrom<ISolidColorBrush>(SyntaxHighlightedSearchBox.GetSelectionBrush(isDark: false)).Color;
        var darkSel = Assert.IsAssignableFrom<ISolidColorBrush>(SyntaxHighlightedSearchBox.GetSelectionBrush(isDark: true)).Color;
        Assert.True(ContrastRatio(lightSel, white) >= 4.5, $"Light selection contrast too low: {ContrastRatio(lightSel, white):F2}");
        Assert.True(ContrastRatio(darkSel, white) >= 4.5, $"Dark selection contrast too low: {ContrastRatio(darkSel, white):F2}");

        _avalonia.OnUiThread(() =>
        {
            const string sample = "ext:cs content:TODO -path:bin/";
            var box = new SyntaxHighlightedSearchBox { Text = sample, Width = 360, Height = 34 };
            var blurTarget = new Button { Content = "Other", Width = 80, Height = 30 };
            var panel = new StackPanel { Children = { box, blurTarget } };
            var window = new Window { Content = panel, Width = 420, Height = 120, RequestedThemeVariant = ThemeVariant.Light };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();

                // Verify overlay layering: _inputBox behind highlightClip so selection paints behind syntax text.
                var frame = Assert.IsType<Border>(box.Content);
                var grid = Assert.IsType<Grid>(frame.Child);
                Assert.Same(box.InnerTextBox, grid.Children[0]);
                var clip = Assert.IsType<Border>(grid.Children[1]);
                Assert.False(clip.IsHitTestVisible);
                Assert.False(box.HighlightLayer.IsHitTestVisible);

                // Focused full selection -> all runs white, explicit non-transparent SelectionBrush.
                box.FocusInput(selectAll: true);
                Dispatcher.UIThread.RunJobs();
                Assert.True(box.InnerTextBox.IsFocused);
                Assert.Equal(lightSel, Assert.IsAssignableFrom<ISolidColorBrush>(box.CurrentSelectionBrush).Color);
                var fullRuns = box.HighlightLayer.Inlines!.OfType<Run>().ToList();
                Assert.NotEmpty(fullRuns);
                Assert.All(fullRuns, r => Assert.Equal(white, Assert.IsAssignableFrom<ISolidColorBrush>(r.Foreground).Color));

                // Focused partial selection (0..6 => "ext:cs") -> first 6 chars white, remainder keeps syntax brushes.
                box.InnerTextBox.SelectionStart = 0;
                box.InnerTextBox.SelectionEnd = 6;
                Dispatcher.UIThread.RunJobs();
                var partialRuns = box.HighlightLayer.Inlines!.OfType<Run>().ToList();
                var selectedText = string.Concat(partialRuns
                    .Where(r => r.Foreground is ISolidColorBrush b && b.Color == white)
                    .Select(r => r.Text));
                Assert.Equal("ext:cs", selectedText);
                Assert.Contains(partialRuns, r => r.Foreground is ISolidColorBrush b && b.Color != white);

                // Losing focus sets SelectionBrush to Transparent and restores all normal syntax brushes.
                blurTarget.Focus();
                Dispatcher.UIThread.RunJobs();
                Assert.False(box.InnerTextBox.IsFocused);
                Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(box.CurrentSelectionBrush).Color);
                var blurredRuns = box.HighlightLayer.Inlines!.OfType<Run>().ToList();
                Assert.DoesNotContain(blurredRuns, r => r.Foreground is ISolidColorBrush b && b.Color == white);
                return true;
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SyntaxHighlightedSearchBox_SelectAll_RendersBothSelectionBlueAndWhiteTextPixels(bool isDark)
    {
        var result = _avalonia.OnUiThread(() =>
        {
            var theme = isDark ? ThemeVariant.Dark : ThemeVariant.Light;
            var expectedSel = Assert.IsAssignableFrom<ISolidColorBrush>(SyntaxHighlightedSearchBox.GetSelectionBrush(isDark)).Color;

            var box = new SyntaxHighlightedSearchBox
            {
                Text = "ext:cs content:TODO -path:bin/",
                Width = 360,
                Height = 34,
            };
            var window = new Window
            {
                Content = box,
                Width = 360,
                Height = 34,
                RequestedThemeVariant = theme,
            };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                box.FocusInput(selectAll: true);
                Dispatcher.UIThread.RunJobs();

                var pixelSize = new PixelSize(360, 34);
                using var rtb = new RenderTargetBitmap(pixelSize, new Vector(96, 96));
                rtb.Render(window);

                var stride = pixelSize.Width * 4;
                var pixels = new byte[stride * pixelSize.Height];
                var handle = System.Runtime.InteropServices.GCHandle.Alloc(pixels, System.Runtime.InteropServices.GCHandleType.Pinned);
                try
                {
                    rtb.CopyPixels(new PixelRect(pixelSize), handle.AddrOfPinnedObject(), pixels.Length, stride);
                }
                finally
                {
                    handle.Free();
                }

                var isRgba = rtb.Format == Avalonia.Platform.PixelFormat.Rgba8888;
                (byte R, byte G, byte B, byte A) ReadPixel(int x, int y)
                {
                    var idx = (y * stride) + (x * 4);
                    return isRgba
                        ? (pixels[idx], pixels[idx + 1], pixels[idx + 2], pixels[idx + 3])
                        : (pixels[idx + 2], pixels[idx + 1], pixels[idx], pixels[idx + 3]);
                }

                bool IsSelBlue(int x, int y)
                {
                    var (r, g, b, a) = ReadPixel(x, y);
                    return a >= 200
                        && Math.Abs(r - expectedSel.R) <= 20
                        && Math.Abs(g - expectedSel.G) <= 20
                        && Math.Abs(b - expectedSel.B) <= 20;
                }

                var selBluePixels = 0;
                var minX = pixelSize.Width;
                var maxX = -1;
                var minY = pixelSize.Height;
                var maxY = -1;
                for (var y = 0; y < pixelSize.Height; y++)
                {
                    for (var x = 0; x < pixelSize.Width; x++)
                    {
                        if (IsSelBlue(x, y))
                        {
                            selBluePixels++;
                            if (x < minX) minX = x;
                            if (x > maxX) maxX = x;
                            if (y < minY) minY = y;
                            if (y > maxY) maxY = y;
                        }
                    }
                }

                // Count bright white glyph pixels strictly inside the selection bounding box.
                var brightWhitePixels = 0;
                if (selBluePixels > 0)
                {
                    for (var y = minY; y <= maxY; y++)
                    {
                        for (var x = minX; x <= maxX; x++)
                        {
                            var (r, g, b, a) = ReadPixel(x, y);
                            if (a >= 200 && r >= 220 && g >= 220 && b >= 220)
                            {
                                brightWhitePixels++;
                            }
                        }
                    }
                }

                return (selBluePixels, brightWhitePixels);
            }
            finally
            {
                window.Close();
            }
        });

        Assert.True(result.selBluePixels > 500, $"Expected selection blue pixels (isDark={isDark}), got {result.selBluePixels}.");
        Assert.True(result.brightWhitePixels > 20, $"Expected bright white text pixels over selection (isDark={isDark}), got {result.brightWhitePixels}.");
    }

    [Fact]
    public void InlineSearchBar_ToggleFacetMatching_UsesPreservedQuoteTokens()
    {
        Assert.False(InlineSearchBarView.HasExactFacetToken("content:\"hidden:true\"", "hidden", "true"));
        Assert.True(InlineSearchBarView.HasExactFacetToken("hidden:true ext:cs", "hidden", "true"));
        Assert.False(InlineSearchBarView.HasExactFacetToken("tag:login", "tag", "log"));
        Assert.True(InlineSearchBarView.HasExactFacetToken("tag:log", "tag", "log"));
    }

    [Fact]
    public async Task PaneViewModel_StartInlineSearch_SkipsInvalidAndEmptyContentStubsInHistory_AndHandlesRapidDebounceDispose()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"cc-search-hist-guard-{Guid.NewGuid():N}.db");
        try
        {
            var dbOpts = new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options;
            var settingsService = new SettingsService(() => new SettingsDbContext(dbOpts));
            settingsService.Load();

            var provider = new InMemoryFileProvider();
            using var main = new MainViewModel(provider, new NoopDisposable(), new PathBarTestHelpers.RecordingDialogService(), settingsService, themeCatalog: null);

            await main.Left.StartInlineSearchAsync(new PaneSearchSpec("/", "regex:[unclosed", IsContentMode: false), recordHistory: true);
            await main.Left.StartInlineSearchAsync(new PaneSearchSpec("/", "content:", IsContentMode: true), recordHistory: true);
            using (var verifyDb = new SettingsDbContext(dbOpts))
            {
                Assert.Empty(verifyDb.SearchHistory.ToList());
            }

            Assert.Empty(main.Left.SearchBar.RecentQueries);

            await main.Left.StartInlineSearchAsync(new PaneSearchSpec("/", "ext:cs", IsContentMode: false), recordHistory: true);
            Assert.Equal(["ext:cs"], main.Left.SearchBar.RecentQueries);
            using (var verifyDb = new SettingsDbContext(dbOpts))
            {
                var entry = Assert.Single(verifyDb.SearchHistory.ToList());
                Assert.Equal("ext:cs", entry.Query);
            }

            // Rapid debounce scheduling followed immediately by disposal must not throw.
            main.Left.UpdateInlineSearchQueryText("a", executeImmediately: false);
            main.Left.UpdateInlineSearchQueryText("ab", executeImmediately: false);
            main.Left.UpdateInlineSearchQueryText("abc", executeImmediately: false);
            main.Left.Dispose();
            await Task.Delay(350);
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
    public void InlineSearchBar_KeyTextInput_UpdatesCaretBeforeAutocomplete_AndFocusUpdatesHasFocus()
    {
        var result = _avalonia.OnUiThread(() =>
        {
            var provider = new InMemoryFileProvider();
            using var main = new MainViewModel(provider, new NoopDisposable(), new PathBarTestHelpers.RecordingDialogService(), null, null, alreadyConnected: true);
            var bar = new InlineSearchBarView { DataContext = main.Left, Width = 800, Height = 60 };
            var window = new Window { Content = bar, Width = 800, Height = 80 };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            // Initially inactive/unfocused.
            main.Left.HasFocus = false;
            main.Right.HasFocus = true;
            var initialLeftFocus = main.Left.HasFocus;

            // Open inline search so QueryBox is visible and focusable, then focus it in inactive pane.
            main.Left.OpenOrFocusInlineSearch(seedContentPrefix: false);
            Dispatcher.UIThread.RunJobs();
            bar.SearchBox.InnerTextBox.Focus();
            Dispatcher.UIThread.RunJobs();
            var focusedLeftFocus = main.Left.HasFocus;

            // Real typing "type:" must open autocomplete with value presets (e.g. "code", "image").
            foreach (var ch in "type:")
            {
                window.KeyTextInput(ch.ToString());
            }
            Dispatcher.UIThread.RunJobs();
            var openAfterColon = main.Left.SearchBar.IsAutocompleteOpen;
            var suggestionsAfterColon = main.Left.SearchBar.Suggestions.Select(s => s.InsertText).ToList();

            // Typing "code " must close autocomplete once caret advances past the space.
            foreach (var ch in "code ")
            {
                window.KeyTextInput(ch.ToString());
            }
            Dispatcher.UIThread.RunJobs();
            var openAfterSpace = main.Left.SearchBar.IsAutocompleteOpen;

            // Losing focus clears search input focus flag.
            main.Left.NotifyInlineSearchInputLostFocus();
            var afterBlurLeftFocus = main.Left.HasFocus;

            bar.DataContext = null;
            window.Close();
            return (initialLeftFocus, focusedLeftFocus, openAfterColon, suggestionsAfterColon, openAfterSpace, afterBlurLeftFocus);
        });

        Assert.False(result.initialLeftFocus);
        Assert.True(result.focusedLeftFocus);
        Assert.True(result.openAfterColon);
        Assert.Contains(result.suggestionsAfterColon, s => s.Contains("code", StringComparison.OrdinalIgnoreCase));
        Assert.False(result.openAfterSpace);
        Assert.False(result.afterBlurLeftFocus);
    }

    [Fact]
    public Task PaneViewModel_MoreMatchesRowCursor_SurvivesRenameAndToggleGroupMode() =>
        _avalonia.OnUiThreadAsync(async () =>
        {
            var provider = new StubContentSearchProvider("/workspace/a.txt", totalMatches: 10, returnedLines: 3);
            using var main = new MainViewModel(provider, new NoopDisposable(), new PathBarTestHelpers.RecordingDialogService(), null, null);
            await main.Left.StartInlineSearchAsync(
                new PaneSearchSpec("/workspace", "foo", IsContentMode: true, IsGrouped: true),
                recordHistory: false);

            var moreRow = Assert.Single(main.Left.Files.OfType<SearchMoreMatchesRowViewModel>());
            Assert.Equal("/workspace/a.txt", moreRow.ParentResult.FullPath);

            // Verify FileColumnSorter attaches orphaned moreRow cleanly when parent is absent.
            var sorted = FileColumnSorter.Sort([moreRow], new TabSortSpec("name", SortDirection.Ascending), FileColumns.DefaultColumns);
            Assert.Contains(moreRow, sorted);

            // Verify ApplyRenameInPlaceInSearch keeps cursor on moreRow and updates parent path/name.
            main.Left.CursorItem = moreRow;
            main.Left.ApplyRenameInPlaceInSearch("/workspace/a.txt", "/workspace/b.txt");
            Assert.True(main.Left.IsInlineSearchMode);
            Assert.Same(moreRow, main.Left.CursorItem);
            Assert.Equal("/workspace/b.txt", moreRow.ParentResult.FullPath);
            Assert.Equal("b.txt", moreRow.ParentResult.Name);

            // Verify ToggleSearchGroupMode resolves cursor cleanly to the renamed parent/line entry.
            main.Left.ToggleSearchGroupMode();
            Assert.NotNull(main.Left.CursorItem);
            Assert.Equal("/workspace/b.txt", main.Left.CursorItem!.FullPath);
        });

    [Fact]
    public Task MainView_DebouncedInlineSearch_ExecutesAndCancelsOnExitAndTabSwitch() =>
        _avalonia.OnUiThreadAsync(async () =>
        {
            var provider = new StubContentSearchProvider("/workspace/a.txt", totalMatches: 2, returnedLines: 2);
            using var main = new MainViewModel(provider, new NoopDisposable(), new PathBarTestHelpers.RecordingDialogService(), null, null);
            await WaitUntilOnUiAsync(() => main.TabsInitialized && !main.Left.IsLoading);
            main.Left.NavigateToPath("/workspace");
            await WaitUntilOnUiAsync(() => main.Left.CurrentPath == "/workspace" && !main.Left.IsLoading);

            // 1. Debounced typing runs search after debounce window.
            main.Left.OpenOrFocusInlineSearch(seedContentPrefix: false);
            main.Left.UpdateInlineSearchQueryText("needle", executeImmediately: false);
            await WaitUntilOnUiAsync(() => Volatile.Read(ref provider.FileSearchCalls) >= 1 && !main.Left.SearchContext.IsSearching, timeoutMs: 2000);
            Assert.True(main.Left.IsInlineSearchMode);
            Assert.True(Volatile.Read(ref provider.FileSearchCalls) >= 1);

            // 2. Typing followed immediately by ExitInlineSearch cancels pending debounce.
            var callsBeforeExit = Volatile.Read(ref provider.FileSearchCalls);
            main.Left.UpdateInlineSearchQueryText("other", executeImmediately: false);
            main.Left.ExitInlineSearch();
            await WaitDelayOnUiAsync(260);
            Assert.Equal(PaneListingMode.Directory, main.Left.ListingMode);
            Assert.Equal(callsBeforeExit, Volatile.Read(ref provider.FileSearchCalls));

            // 3. Typing followed immediately by OpenOrFocusInlineSearch(seedContentPrefix: true) cancels stale debounce.
            main.Left.OpenOrFocusInlineSearch(seedContentPrefix: false);
            main.Left.UpdateInlineSearchQueryText("ext:cs", executeImmediately: false);
            main.Left.OpenOrFocusInlineSearch(seedContentPrefix: true);
            await WaitDelayOnUiAsync(260);
            Assert.Equal("ext:cs content:", main.Left.SearchContext.ActiveSpec?.RawQuery);

            // 4. Typing followed immediately by OpenNewTab (tab switch) cancels pending debounce, closes popups, and clears input focus.
            var callsBeforeTabSwitch = Volatile.Read(ref provider.FileSearchCalls);
            main.Left.HasFocus = false;
            main.Left.NotifyInlineSearchInputFocused();
            Assert.True(main.Left.HasFocus);
            main.Left.SearchBar.IsAutocompleteOpen = true;
            main.Left.SearchBar.IsReferenceFlyoutOpen = true;
            main.Left.UpdateInlineSearchQueryText("after-tab-switch", executeImmediately: false);
            main.Left.OpenNewTab("/workspace");
            Assert.False(main.Left.SearchBar.IsAutocompleteOpen);
            Assert.False(main.Left.SearchBar.IsReferenceFlyoutOpen);
            Assert.False(main.Left.HasFocus);
            await WaitDelayOnUiAsync(260);
            Assert.Equal(PaneListingMode.Directory, main.Left.ListingMode);
            Assert.Equal(callsBeforeTabSwitch, Volatile.Read(ref provider.FileSearchCalls));
        });

    [Fact]
    public Task MainView_HistoryBackAndTabSwitch_SyncQueryBoxAndClosePopups() =>
        _avalonia.OnUiThreadAsync(async () =>
        {
            var provider = new StubContentSearchProvider("/workspace/a.txt", totalMatches: 2, returnedLines: 2);
            using var main = new MainViewModel(provider, new NoopDisposable(), new PathBarTestHelpers.RecordingDialogService(), null, null);
            await WaitUntilOnUiAsync(() => !main.Left.IsLoading);
            main.Left.NavigateToPath("/workspace");
            await WaitUntilOnUiAsync(() => main.Left.CurrentPath == "/workspace" && !main.Left.IsLoading);

            await main.Left.StartInlineSearchAsync(new PaneSearchSpec("/workspace", "alpha", IsContentMode: false), recordHistory: true);
            await main.Left.StartInlineSearchAsync(new PaneSearchSpec("/workspace", "beta", IsContentMode: false), recordHistory: true);

            var view = new MainView { DataContext = main, Width = 1200, Height = 720 };
            try
            {
                view.Show();
                Dispatcher.UIThread.RunJobs();

                var leftPaneView = view.GetVisualDescendants().OfType<PaneView>().First(p => ReferenceEquals(p.DataContext, main.Left));
                var bar = leftPaneView.GetVisualDescendants().OfType<InlineSearchBarView>().Single();
                var queryBox = bar.FindControl<SyntaxHighlightedSearchBox>("QueryBox")!;
                bar.SyncQueryTextFromVm("beta");

                main.Left.SearchBar.IsAutocompleteOpen = true;
                main.Left.SearchBar.IsReferenceFlyoutOpen = true;
                main.Left.GoBack();
                Dispatcher.UIThread.RunJobs();

                Assert.Equal("alpha", queryBox.Text);
                Assert.False(main.Left.SearchBar.IsAutocompleteOpen);
                Assert.False(main.Left.SearchBar.IsReferenceFlyoutOpen);

                main.Left.SearchBar.IsAutocompleteOpen = true;
                main.Left.SearchBar.IsReferenceFlyoutOpen = true;
                var firstTab = main.Left.Tabs[0];
                main.Left.OpenNewTab("/workspace");
                Dispatcher.UIThread.RunJobs();
                Assert.False(main.Left.SearchBar.IsAutocompleteOpen);
                Assert.False(main.Left.SearchBar.IsReferenceFlyoutOpen);

                main.Left.SelectTab(firstTab);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("alpha", queryBox.Text);
                Assert.False(main.Left.SearchBar.IsAutocompleteOpen);
                Assert.False(main.Left.SearchBar.IsReferenceFlyoutOpen);
            }
            finally
            {
                view.DataContext = null;
                view.Close();
            }
        });

    [Fact]
    public Task MainView_QuickViewPreviewControl_InterceptsCtrlFWithoutOpeningPaneInlineSearch() =>
        _avalonia.OnUiThreadAsync(async () =>
        {
            var provider = new StubContentSearchProvider("/workspace/hello.txt", totalMatches: 1, returnedLines: 1);
            using var main = new MainViewModel(provider, new NoopDisposable(), new PathBarTestHelpers.RecordingDialogService(), null, null);
            await WaitUntilOnUiAsync(() => !main.Left.IsLoading && !main.Right.IsLoading);

            var view = new MainView { DataContext = main, Width = 1200, Height = 720 };
            try
            {
                view.Show();
                Dispatcher.UIThread.RunJobs();

                main.Preview.ToggleQuickView();
                main.Preview.CancelPendingDebouncedReload();
                await main.Preview.LoadActiveCandidateAsync(immediate: true);

                var reply = new ReadTextPageReply { ByteOffset = 0, NextOffset = 12, HasMore = false, IsBinaryFallback = false };
                reply.Lines.Add(new TextLine { Text = "hello world" });
                main.Preview.ViewModel.SetTextPage(reply, append: false, forceHex: false);
                main.Preview.ViewModel.IsFindBarOpen = false;
                Assert.True(main.Preview.ViewModel.IsFindSupported);
                Dispatcher.UIThread.RunJobs();

                var rightHost = view.FindControl<Panel>("RightQuickViewHost")!;
                Assert.True(rightHost.IsVisible);
                var previewControl = rightHost.GetVisualDescendants().OfType<PreviewContentControl>().Single();
                var previewTextBox = previewControl.FindControl<TextBox>("PreviewTextBox")!;
                Assert.True(previewTextBox.Focus());
                Dispatcher.UIThread.RunJobs();

                view.KeyPress(Key.F, HeadlessAvaloniaFixture.CommandRawModifier, PhysicalKey.F, "f");
                Dispatcher.UIThread.RunJobs();

                Assert.True(main.Preview.ViewModel.IsFindBarOpen);
                Assert.False(main.Left.IsInlineSearchMode || main.Right.IsInlineSearchMode);
            }
            finally
            {
                view.DataContext = null;
                view.Close();
            }
        });

    [Fact]
    public void MainView_InlineSearchBar_D1InsertTag_D4F1Flyout_AndClearClosesPopups() =>
        _avalonia.OnUiThread(() =>
        {
            var provider = new StubContentSearchProvider("/workspace/a.txt", totalMatches: 1, returnedLines: 1);
            using var main = new MainViewModel(provider, new NoopDisposable(), new PathBarTestHelpers.RecordingDialogService(), null, null);
            main.Left.OpenOrFocusInlineSearch(seedContentPrefix: false);

            var view = new MainView { DataContext = main, Width = 1200, Height = 720 };
            try
            {
                view.Show();
                Dispatcher.UIThread.RunJobs();

                var leftPaneView = view.GetVisualDescendants().OfType<PaneView>().First(p => ReferenceEquals(p.DataContext, main.Left));
                var bar = leftPaneView.GetVisualDescendants().OfType<InlineSearchBarView>().Single();
                var queryBox = bar.FindControl<SyntaxHighlightedSearchBox>("QueryBox")!;
                var addTagButton = bar.FindControl<Button>("AddTagButton")!;
                var typeMenuItem = addTagButton.Flyout is MenuFlyout flyout
                    ? flyout.Items.OfType<MenuItem>().First(mi => Equals(mi.Tag, "type:"))
                    : throw new InvalidOperationException("AddTagButton MenuFlyout not found.");

                // Insert tag ending with ':' updates QueryBox and opens autocomplete.
                typeMenuItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("type:", queryBox.Text);
                Assert.True(main.Left.SearchBar.IsAutocompleteOpen);

                // F1 on QueryBox.InnerTextBox toggles reference flyout open -> closed.
                queryBox.InnerTextBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F1 });
                Assert.True(main.Left.SearchBar.IsReferenceFlyoutOpen);
                queryBox.InnerTextBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F1 });
                Assert.False(main.Left.SearchBar.IsReferenceFlyoutOpen);

                // Clear button empties text and closes both popups.
                main.Left.SearchBar.IsAutocompleteOpen = true;
                main.Left.SearchBar.IsReferenceFlyoutOpen = true;
                var clearBtn = bar.FindControl<Button>("ClearQueryButton")!;
                clearBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(string.Empty, queryBox.Text);
                Assert.False(main.Left.SearchBar.IsAutocompleteOpen);
                Assert.False(main.Left.SearchBar.IsReferenceFlyoutOpen);
            }
            finally
            {
                view.DataContext = null;
                view.Close();
            }

            return true;
        });

    private static async Task WaitUntilOnUiAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (!condition())
            {
                await Task.Delay(10);
            }
        }

        Dispatcher.UIThread.RunJobs();
    }

    private static async Task WaitDelayOnUiAsync(int delayMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(delayMs);
        while (DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(15);
        }

        Dispatcher.UIThread.RunJobs();
    }

    private sealed class StubContentSearchProvider(string fullPath, int totalMatches, int returnedLines) : IFileProvider
    {
        public int FileSearchCalls;
        public int ContentSearchCalls;

        private readonly FileOrDirectory _entry = new()
        {
            Name = Path.GetFileName(fullPath),
            FullPath = fullPath,
            File = new PlainFile { SizeBytes = 100 },
        };

        public Task<IEnumerable<FileOrDirectory>> GetFiles(string path) => Task.FromResult<IEnumerable<FileOrDirectory>>([_entry]);
        public Task<DirectoryListing> GetDirectoryListing(string path, CancellationToken cancellationToken) =>
            Task.FromResult(new DirectoryListing(path, null, [_entry]));
        public Task<TransferResult> TransferFiles(TransferRequest request, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public string GetDefaultPathSync() => "/workspace";
        public Task<string> GetDefaultPath() => Task.FromResult("/workspace");
        public Task Connect() => Task.CompletedTask;
        public Task<string> CreateDirectory(string parentPath, string name, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> Rename(string sourceFullPath, string newName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DeleteResult> DeleteFiles(DeleteRequest request, IProgress<DeleteProgress>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<SearchFilesBatch> SearchFiles(
            SearchFilesQuery query,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref FileSearchCalls);
            await Task.Yield();
            var hit = new CrabCommander.Common.Search.SearchFileHit(_entry, 100, [0]);
            var stats = new CrabCommander.Common.Search.SearchProgressStats(1, 1, 0, 0, 0, 0, 1, "internal", string.Empty, false, string.Empty, Array.Empty<string>());
            yield return new SearchFilesBatch([hit], stats, IsFinal: true);
        }

        public async IAsyncEnumerable<SearchContentBatch> SearchContent(
            SearchContentQuery query,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref ContentSearchCalls);
            await Task.Yield();
            var lines = Enumerable.Range(1, returnedLines)
                .Select(i => new CrabCommander.Common.Search.ContentLineMatch(
                    LineNumber: i,
                    AbsoluteByteOffset: i * 10,
                    LineText: $"foo line {i}",
                    LineTruncated: false,
                    IsContext: false,
                    Submatches: [new CrabCommander.Common.Search.SubmatchSpan(CharStart: 0, CharLength: 3)]))
                .ToArray();
            var fileResult = new CrabCommander.Common.Search.SearchContentFileResult(_entry, lines, totalMatches, PerFileCapReached: totalMatches > returnedLines, BinaryOffset: null);
            var stats = new CrabCommander.Common.Search.SearchProgressStats(1, totalMatches, 0, 0, 0, 0, 1, "internal", string.Empty, false, string.Empty, Array.Empty<string>());
            yield return new SearchContentBatch([fileResult], stats, IsFinal: true);
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose() { }
    }

    [Fact]
    public async Task InlineSearchBar_ToggleFacet_HandlesAliases_RecentHeadersPreserveUnderscores_AndSearchBoxIsSelfContained()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"cc-search-bar-aliases-{Guid.NewGuid():N}.db");
        try
        {
            var dbOpts = new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options;
            var settingsService = new SettingsService(() => new SettingsDbContext(dbOpts));
            settingsService.Load();

            var provider = new InMemoryFileProvider();
            using var main = new MainViewModel(provider, new NoopDisposable(), new PathBarTestHelpers.RecordingDialogService(), settingsService, null);
            await main.Left.StartInlineSearchAsync(new PaneSearchSpec("/", "my_file_name_with_underscores.cs", IsContentMode: false), recordHistory: true);

            _avalonia.OnUiThread(() =>
            {
                var bar = new InlineSearchBarView { DataContext = main.Left, Width = 800, Height = 64 };
                var window = new Window { Content = bar, Width = 800, Height = 120 };
                try
                {
                    window.Show();
                    // Trigger OptionsMenuOpening handler via MenuFlyout.
                    var optionsBtn = bar.FindControl<Button>("OptionsMenuButton")!;
                    var flyout = Assert.IsType<MenuFlyout>(optionsBtn.Flyout);
                    var openMethod = typeof(InlineSearchBarView).GetMethod("OnOptionsMenuOpening", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                    openMethod.Invoke(bar, [flyout, EventArgs.Empty]);

                    var recentParent = bar.FindControl<MenuItem>("RecentSearchesMenuItem")!;
                    var recentItem = Assert.IsType<MenuItem>(Assert.Single(recentParent.Items));
                    var headerBlock = Assert.IsType<TextBlock>(recentItem.Header);
                    Assert.Equal("my_file_name_with_underscores.cs", headerBlock.Text);
                    Assert.Equal(TextTrimming.CharacterEllipsis, headerBlock.TextTrimming);
                    Assert.Equal(360, headerBlock.MaxWidth);

                    // Toggle off alias tokens via parsed InlineSearchBarViewModel bool properties.
                    bar.SyncQueryTextFromVm("case:sensitive hidden:yes subfolders:no ext:cs");
                    var caseItem = bar.FindControl<MenuItem>("CaseSensitiveMenuItem")!;
                    caseItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    Assert.DoesNotContain("case:", bar.SearchBox.Text, StringComparison.OrdinalIgnoreCase);

                    var hiddenItem = bar.FindControl<MenuItem>("HiddenMenuItem")!;
                    hiddenItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    Assert.DoesNotContain("hidden:", bar.SearchBox.Text, StringComparison.OrdinalIgnoreCase);

                    var subItem = bar.FindControl<MenuItem>("SubfoldersMenuItem")!;
                    subItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    Assert.DoesNotContain("subfolders:", bar.SearchBox.Text, StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("ext:cs", bar.SearchBox.Text, StringComparison.OrdinalIgnoreCase);
                }
                finally
                {
                    window.Close();
                }

                // Standalone SyntaxHighlightedSearchBox outside InlineSearchBarView keeps transparent PART_BorderElement styles.
                var standalone = new SyntaxHighlightedSearchBox { Width = 300, Height = 32 };
                var standaloneWindow = new Window { Content = standalone, Width = 320, Height = 80 };
                try
                {
                    standaloneWindow.Show();
                    Dispatcher.UIThread.RunJobs();
                    standalone.SetTextAndCaret("ext:cs foo", 6);
                    Assert.Equal(6, standalone.CaretIndex);
                    Assert.Equal(6, standalone.InnerTextBox.CaretIndex);

                    standalone.FocusInput();
                    Dispatcher.UIThread.RunJobs();
                    var borderEl = standalone.InnerTextBox.GetVisualDescendants()
                        .OfType<Border>()
                        .FirstOrDefault(b => b.Name == "PART_BorderElement");
                    Assert.NotNull(borderEl);
                    Assert.Equal(Brushes.Transparent, borderEl!.Background);
                    Assert.Equal(Brushes.Transparent, borderEl.BorderBrush);
                    Assert.Equal(new Thickness(0), borderEl.BorderThickness);
                }
                finally
                {
                    standaloneWindow.Close();
                }

                return true;
            });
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
    public async Task PaneViewModel_NavigateOutOfInlineSearch_CancelsDebounceClosesPopupsAndClearsInputFocus()
    {
        var provider = new InMemoryFileProvider();
        using var main = new MainViewModel(provider, new NoopDisposable(), new PathBarTestHelpers.RecordingDialogService(), null, null);
        await main.Left.StartInlineSearchAsync(new PaneSearchSpec("/", "ext:cs", IsContentMode: false), recordHistory: false);
        Assert.True(main.Left.IsInlineSearchMode);

        main.Left.NotifyInlineSearchInputFocused();
        Assert.True(main.Left.HasFocus);
        main.Left.SearchBar.IsAutocompleteOpen = true;
        main.Left.SearchBar.IsReferenceFlyoutOpen = true;
        main.Left.UpdateInlineSearchQueryText("ext:md", executeImmediately: false);

        main.Left.NavigateToPath("/");
        await Task.Delay(250);

        Assert.False(main.Left.IsInlineSearchMode);
        Assert.False(main.Left.SearchBar.IsAutocompleteOpen);
        Assert.False(main.Left.SearchBar.IsReferenceFlyoutOpen);
        Assert.False(main.Left.HasFocus);
    }
}
