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

using System.Reactive.Disposables;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Models;
using CrabCommander.UI.Themes;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Google.Protobuf.WellKnownTypes;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;

namespace CrabCommander.Tests;

/// <summary>
/// Type-to-filter at the pane level: what is left visible, in which order, what the empty
/// list says, and which rows carry highlight indices.
/// </summary>
[Collection(HeadlessAvaloniaCollection.Name)]
public class PaneFilterTests
{
    private readonly HeadlessAvaloniaFixture _avalonia;

    public PaneFilterTests(HeadlessAvaloniaFixture avalonia) => _avalonia = avalonia;
    private static MainViewModel CreateViewModel(IFileProvider? fileProvider = null) =>
        new(fileProvider ?? new FakeFileProvider([]), Disposable.Empty, new DialogService(), settingsService: null, themeCatalog: null);

    private static FileOrDirectory File(string name) => new()
    {
        Name = name,
        FullPath = "/tmp/listing/" + name,
        LastWriteTime = Timestamp.FromDateTime(DateTime.UtcNow),
        File = new() { SizeBytes = 0 }
    };

    private static FileOrDirectory Folder(string name) => new()
    {
        Name = name,
        FullPath = "/tmp/listing/" + name,
        LastWriteTime = Timestamp.FromDateTime(DateTime.UtcNow),
        Directory = new() { }
    };

    private static string[] VisibleNames(PaneViewModel pane) => pane.Files.Select(f => f.Name).ToArray();

    [Fact]
    public void TypingKeepsTheProviderOrderOfWhatStillMatches()
    {
        using var vm = CreateViewModel();
        vm.Left.SetListing("/tmp/listing", [File("beta.txt"), File("alpha.txt"), Folder("gamma")]);

        Assert.True(vm.Left.HandleText("t"));

        // "gamma" has no "t" and is gone; the two that match keep the order they came in, and the
        // ".." row is hidden while a filter is set.
        Assert.Equal(new[] { "beta.txt", "alpha.txt" }, VisibleNames(vm.Left));
    }

    [Fact]
    public void TypingExtendsTheFilterOneCharacterAtATime()
    {
        using var vm = CreateViewModel();
        vm.Left.SetListing("/tmp/listing", [File("beta.txt"), File("alpha.txt"), Folder("gamma")]);

        vm.Left.HandleText("g");
        vm.Left.HandleText("m");

        Assert.Equal("gm", vm.Left.Filter);
        Assert.True(vm.Left.HasFilter);
        Assert.Equal(new[] { "gamma" }, VisibleNames(vm.Left));
    }

    [Fact]
    public void EscapeDropsTheWholeFilterAndBringsTheListBack()
    {
        using var vm = CreateViewModel();
        vm.Left.SetListing("/tmp/listing", [File("beta.txt"), File("alpha.txt"), Folder("gamma")]);
        vm.Left.HandleText("gm");
        Assert.Equal(new[] { "gamma" }, VisibleNames(vm.Left));

        Assert.True(vm.Left.HandleEscape());

        Assert.Equal(string.Empty, vm.Left.Filter);
        Assert.False(vm.Left.HasFilter);
        // Dropping the filter brings the whole listing back, ".." row first.
        Assert.Equal(new[] { "..", "beta.txt", "alpha.txt", "gamma" }, VisibleNames(vm.Left));

        // Nothing to drop the second time.
        Assert.False(vm.Left.HandleEscape());
    }

    [Fact]
    public void NavigatingToAnotherDirectoryClearsTheFilter()
    {
        using var vm = CreateViewModel();
        vm.Left.SetListing("/tmp/listing", [File("beta.txt"), File("alpha.txt")]);
        vm.Left.HandleText("al");
        Assert.True(vm.Left.HasFilter);

        vm.Left.SetListing("/tmp/other", [Folder("sub"), File("readme.md")]);

        Assert.False(vm.Left.HasFilter);
        Assert.Equal(new[] { "..", "sub", "readme.md" }, VisibleNames(vm.Left));
    }

    [Fact]
    public void AFilterThatMatchesNothingSaysSo()
    {
        using var vm = CreateViewModel();
        vm.Left.SetListing("/tmp/listing", [File("beta.txt"), File("alpha.txt")]);
        vm.Left.HandleText("zzz");

        // Nothing is left - no match, and no ".." row either - and the pane explains the empty list.
        Assert.Empty(VisibleNames(vm.Left));
        Assert.Equal("no matches", vm.Left.EmptyMessage);
        Assert.True(vm.Left.HasEmptyMessage);
    }

    [Fact]
    public void AnEmptyDirectorySaysSoToo()
    {
        using var vm = CreateViewModel();
        vm.Left.SetListing("/tmp/listing", []);

        Assert.Equal(new[] { ".." }, VisibleNames(vm.Left));
        Assert.Equal("no files", vm.Left.EmptyMessage);
    }

    [Fact]
    public void OnlyTheRowsTheFilterMatchedCarryHighlightIndices()
    {
        using var vm = CreateViewModel();
        vm.Left.SetListing("/tmp/listing", [File("beta.txt"), Folder("gamma.log")]);
        vm.Left.HandleText("gma");

        var gamma = vm.Left.Files.Single(f => f.Name == "gamma.log");
        Assert.Equal(new[] { 0, 2, 4 }, vm.Left.GetMatchedIndices(gamma));

        // The ".." row is navigation, not a row the filter matches, so it is hidden while the
        // filter is set; with the filter dropped it is back and carries no highlight indices.
        Assert.DoesNotContain(vm.Left.Files, f => f.Name == "..");
        vm.Left.HandleEscape();
        Assert.Null(vm.Left.GetMatchedIndices(vm.Left.Files.Single(f => f.Name == "..")));
    }

    [Fact]
    public void WithoutAFilterNothingIsHighlighted()
    {
        using var vm = CreateViewModel();
        vm.Left.SetListing("/tmp/listing", [File("beta.txt")]);

        Assert.Null(vm.Left.GetMatchedIndices(vm.Left.Files.Single(f => f.Name == "beta.txt")));
        Assert.False(vm.Left.HasEmptyMessage);
    }

    [Fact]
    public void TypingThenEnteringTheFirstRowGoesIntoTheFirstMatch()
    {
        var provider = new RecordingFileProvider();
        using var vm = CreateViewModel(provider);
        vm.Left.SetListing("/tmp/listing", [Folder("alpha"), Folder("beta")]);

        Assert.True(vm.Left.HandleText("b"));

        // One character is already a filter (requirement 1) and the ".." row leaves the list with
        // it, so the first row - the one the cursor sits on and Enter activates - is the match.
        Assert.Equal(new[] { "beta" }, VisibleNames(vm.Left));

        var first = vm.Left.Files[0];
        first.Activated!.Execute(first);

        // Activating that row asks the provider for the match's own path, so Enter enters the match
        // instead of going up a directory. The requested path is recorded synchronously by the
        // provider, so this needs no dispatcher pump.
        Assert.Equal(new[] { "/tmp/listing/beta" }, provider.Requested);
    }

    [Fact]
    public void WithNoFilterTheFirstRowIsStillTheParentDirectory()
    {
        var provider = new RecordingFileProvider();
        using var vm = CreateViewModel(provider);
        vm.Left.SetListing("/tmp/listing", [Folder("alpha")]);

        // Why hiding it matters: unfiltered, the first row is the ".." row and takes you up.
        Assert.Equal(new[] { "..", "alpha" }, VisibleNames(vm.Left));

        var first = vm.Left.Files[0];
        first.Activated!.Execute(first);

        Assert.Equal(new[] { "/tmp" }, provider.Requested);
    }

    [Fact]
    public void BackspacingToNothingBringsTheParentRowBackFirst()
    {
        using var vm = CreateViewModel();
        vm.Left.SetListing("/tmp/listing", [Folder("alpha"), Folder("beta")]);
        vm.Left.HandleText("be");
        Assert.Equal(new[] { "beta" }, VisibleNames(vm.Left));

        vm.Left.HandleBackspace();
        Assert.Equal(new[] { "beta" }, VisibleNames(vm.Left));

        vm.Left.HandleBackspace();

        // Empty filter, so the ".." row is back in its place: first, ahead of the listing.
        Assert.False(vm.Left.HasFilter);
        Assert.Equal(new[] { "..", "alpha", "beta" }, VisibleNames(vm.Left));
    }

    [Fact]
    public void TheParentRowIsHiddenOnlyInThePaneThatIsFiltering()
    {
        using var vm = CreateViewModel();
        vm.Left.SetListing("/tmp/listing", [Folder("alpha")]);
        vm.Right.SetListing("/tmp/listing", [Folder("alpha")]);

        Assert.True(vm.Left.HandleText("al"));

        Assert.Equal(new[] { "alpha" }, VisibleNames(vm.Left));
        Assert.Equal(new[] { "..", "alpha" }, VisibleNames(vm.Right));
    }

    /// <summary>
    /// A provider that records every path it was asked to list, in order. Navigation reads the
    /// target directory before swapping the listing on the UI thread, so the recorded path is the
    /// directory a row activation navigates to - observable without pumping a dispatcher.
    /// </summary>
    private sealed class RecordingFileProvider : FakeFileProvider
    {
        public RecordingFileProvider() : base([]) { }

        public List<string> Requested { get; } = new();

        public override Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath)
        {
            Requested.Add(fullPath);
            return base.GetFiles(fullPath);
        }
    }

    [Fact]
    public void ThePanesColourFollowsTheThemeAndTheFocus()
    {
        using var vm = CreateViewModel();
        var theme = FileViewTheme.Solarized;

        vm.Left.Theme = theme;
        vm.Left.HasFocus = false;
        Assert.Equal(Color.Parse(theme.InactiveBackground), ((ISolidColorBrush)vm.Left.Background).Color);

        vm.Left.HasFocus = true;
        Assert.Equal(Color.Parse(theme.ActiveBackground), ((ISolidColorBrush)vm.Left.Background).Color);
    }

    [Fact]
    public void Filtering_DoesNotReSortListingOnKeystrokes()
    {
        var compareCalls = 0;
        var countingComparer = Comparer<FileViewModel>.Create((a, b) =>
        {
            compareCalls++;
            return StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        });
        var customColumn = new FileColumnDefinition(
            "custom",
            "Custom",
            FileColumnAlignment.Left,
            SortDirection.Ascending,
            isStarSized: true,
            minWidth: 100,
            formatCell: static f => f.Name,
            comparer: countingComparer);

        using var vm = CreateViewModel();
        vm.Left.SetColumns([customColumn]);
        vm.Left.SetSort(new TabSortSpec("custom", SortDirection.Ascending));
        vm.Left.SetListing("/tmp/listing", [File("gamma.txt"), File("alpha.txt"), File("beta.txt")]);

        Assert.True(compareCalls > 0);
        compareCalls = 0;

        vm.Left.HandleText("a");
        vm.Left.HandleText("l");
        vm.Left.HandleBackspace();
        vm.Left.HandleEscape();

        Assert.Equal(0, compareCalls);
        Assert.Equal(new[] { "..", "alpha.txt", "beta.txt", "gamma.txt" }, VisibleNames(vm.Left));
    }

    [Fact]
    public void Filtering_TenThousandEntries_MatchesAccurately()
    {
        var entries = new List<FileOrDirectory>(10_000);
        for (var i = 0; i < 9_995; i++)
        {
            entries.Add(File($"item_{i:D4}.dat"));
        }

        for (var i = 0; i < 5; i++)
        {
            entries.Add(File($"needle_{i}.txt"));
        }

        using var vm = CreateViewModel();
        vm.Left.SetListing("/tmp/listing", entries);

        Assert.True(vm.Left.HandleText("ndl"));
        Assert.Equal(
            new[] { "needle_0.txt", "needle_1.txt", "needle_2.txt", "needle_3.txt", "needle_4.txt" },
            VisibleNames(vm.Left));

        Assert.True(vm.Left.HandleEscape());
        Assert.Equal(10_001, vm.Left.Files.Count);
    }

    [Fact]
    public void Backspace_RemovesWholeSurrogatePairFromFilter()
    {
        using var vm = CreateViewModel();
        vm.Left.SetListing("/tmp/listing", [File("a🦀.txt"), File("beta.txt")]);

        vm.Left.HandleText("a🦀");
        Assert.Equal("a🦀", vm.Left.Filter);
        Assert.Equal(new[] { "a🦀.txt" }, VisibleNames(vm.Left));

        vm.Left.HandleBackspace();
        Assert.Equal("a", vm.Left.Filter);
        Assert.Equal(new[] { "a🦀.txt", "beta.txt" }, VisibleNames(vm.Left));

        vm.Left.HandleBackspace();
        Assert.False(vm.Left.HasFilter);
        Assert.Equal(new[] { "..", "a🦀.txt", "beta.txt" }, VisibleNames(vm.Left));
    }

    [Fact]
    public void HandleText_RejectsEscapeControlAndMacFunctionKeyCharacters()
    {
        using var vm = CreateViewModel();
        vm.Left.SetListing("/tmp/listing", [File("alpha.txt"), File("a🦀.txt"), File("café.txt")]);

        var rejected = new[] { "\u001b", "\u007f", "\u0008", "\r", "\n", "\t", " ", "\0", "\uF700", "\uF704", "a\u001b" };
        foreach (var ch in rejected)
        {
            Assert.False(vm.Left.HandleText(ch));
            Assert.False(vm.Left.HasFilter);
            Assert.Equal(string.Empty, vm.Left.Filter);
        }

        Assert.True(vm.Left.HandleText("a"));
        Assert.True(vm.Left.HandleText("🦀"));
        Assert.Equal("a🦀", vm.Left.Filter);
        Assert.Equal(new[] { "a🦀.txt" }, VisibleNames(vm.Left));

        Assert.True(vm.Left.HandleEscape());
        Assert.True(vm.Left.HandleText("café"));
        Assert.Equal("café", vm.Left.Filter);
        Assert.Equal(new[] { "café.txt" }, VisibleNames(vm.Left));
    }

    [Fact]
    public void PaneView_QuickFilterToZeroRows_KeepsVerticalScrollBarVisibleAndColumnsStable()
    {
        var entries = Enumerable.Range(1, 50)
            .Select(i => new FileOrDirectory
            {
                Name = $"item_{i:000}_long_name_for_layout.dat",
                FullPath = $"/tmp/listing/item_{i:000}_long_name_for_layout.dat",
                LastWriteTime = Timestamp.FromDateTime(new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc)),
                File = new() { SizeBytes = 123_456 + i }
            })
            .ToArray();

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(new FakeFileProvider(entries), Disposable.Empty, new DialogService(), settingsService: null, themeCatalog: null);
            var view = new MainView { DataContext = vm, Width = 800, Height = 300 };

            static void DrainUi()
            {
                for (var i = 0; i < 6; i++)
                {
                    Dispatcher.UIThread.RunJobs();
                }
            }

            try
            {
                view.Show();
                var deadline = Environment.TickCount64 + 4000;
                while (Environment.TickCount64 < deadline && (vm.IsLoading || vm.Left.IsLoading || vm.Left.Files.Count < 10))
                {
                    DrainUi();
                    System.Threading.Thread.Sleep(10);
                }

                // Trigger a real Skia render pass so CustomFilesView measures cell widths and computes columns.
                _ = MainUiScreenshotTests.CaptureWindow(view, "filter-zero-rows-baseline");
                DrainUi();

                var leftPane = view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == "LeftPane");
                var scrollViewer = leftPane.FindControl<ScrollViewer>("FileListScrollViewer");
                Assert.NotNull(scrollViewer);
                Assert.False(scrollViewer!.AllowAutoHide);
                Assert.Equal(ScrollBarVisibility.Visible, scrollViewer.VerticalScrollBarVisibility);

                var cfw = leftPane.FindControl<CustomFilesView>("CFW");
                Assert.NotNull(cfw);
                Assert.NotEmpty(cfw!.ResolvedColumns);

                var initialWidth = cfw.Bounds.Width;
                var initialColumns = cfw.ResolvedColumns.ToArray();

                // Quick-filter down to 0 matching rows and render again.
                Assert.True(vm.Left.HandleText("zzzzzz_no_match"));
                Assert.Empty(vm.Left.Files);
                _ = MainUiScreenshotTests.CaptureWindow(view, "filter-zero-rows-empty");
                DrainUi();

                Assert.Equal(ScrollBarVisibility.Visible, scrollViewer.VerticalScrollBarVisibility);
                Assert.False(scrollViewer.AllowAutoHide);
                Assert.InRange(Math.Abs(cfw.Bounds.Width - initialWidth), 0, 0.1);
                Assert.Equal(initialColumns.Length, cfw.ResolvedColumns.Count);
                for (var i = 0; i < initialColumns.Length; i++)
                {
                    Assert.InRange(Math.Abs(cfw.ResolvedColumns[i].X - initialColumns[i].X), 0, 0.1);
                    Assert.InRange(Math.Abs(cfw.ResolvedColumns[i].Width - initialColumns[i].Width), 0, 0.1);
                }

                // Clear the filter and confirm Escape TextInput does not start a filter with '\x1b'.
                Assert.True(vm.Left.HandleEscape());
                DrainUi();
                cfw.Focus();
                DrainUi();
                cfw.RaiseEvent(new TextInputEventArgs
                {
                    RoutedEvent = InputElement.TextInputEvent,
                    Text = "\u001b"
                });
                DrainUi();
                Assert.False(vm.Left.HasFilter);
                Assert.Equal(string.Empty, vm.Left.Filter);

                return true;
            }
            finally
            {
                view.Close();
            }
        });
    }
}
