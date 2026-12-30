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
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Models;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Google.Protobuf.WellKnownTypes;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// Unit and headless Skia UI tests for sortable, extensible column headers: clicking columns to
/// sort/reverse, per-tab sort memory and SQLite persistence, filter preservation while sorted,
/// and rendering custom column sets.
/// </summary>
[Collection(HeadlessAvaloniaCollection.Name)]
public class PaneColumnSortTests : IDisposable
{
    private readonly HeadlessAvaloniaFixture _avalonia;
    private readonly string _root;
    private readonly string _dbPath;

    public PaneColumnSortTests(HeadlessAvaloniaFixture avalonia)
    {
        _avalonia = avalonia;
        _root = Path.Combine(Path.GetTempPath(), $"CrabCommander.ColSort.{Guid.NewGuid():N}");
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

    private void RunOnUi(Action action) => _avalonia.OnUiThread(() =>
    {
        action();
        return true;
    });

    private static FakeFileProvider CreateRichProvider()
    {
        var t1 = Timestamp.FromDateTime(new DateTime(2026, 1, 10, 8, 0, 0, DateTimeKind.Utc));
        var t2 = Timestamp.FromDateTime(new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc));
        var t3 = Timestamp.FromDateTime(new DateTime(2026, 3, 20, 18, 0, 0, DateTimeKind.Utc));
        var t4 = Timestamp.FromDateTime(new DateTime(2026, 11, 1, 9, 30, 0, DateTimeKind.Utc));

        FileOrDirectory Dir(string fullPath, string name, Timestamp ts) => new()
        {
            Name = name,
            FullPath = fullPath,
            LastWriteTime = ts,
            Directory = new CrabCommander.Directory(),
        };

        FileOrDirectory FileEntry(string fullPath, string name, long size, Timestamp ts) => new()
        {
            Name = name,
            FullPath = fullPath,
            LastWriteTime = ts,
            File = new PlainFile { SizeBytes = size },
        };

        return new TreeFileProvider(new Dictionary<string, IReadOnlyList<FileOrDirectory>>(StringComparer.Ordinal)
        {
            ["/foo/bar"] =
            [
                Dir("/z-folder", "z-folder", t1),
                Dir("/a-folder", "a-folder", t4),
                FileEntry("/medium.cs", "medium.cs", 5_000, t2),
                FileEntry("/tiny.txt", "tiny.txt", 120, t4),
                FileEntry("/huge.tar.gz", "huge.tar.gz", 950_000, t1),
                FileEntry("/alpha.png", "alpha.png", 42_000, t3),
            ],
            ["/a-folder"] =
            [
                FileEntry("/a-folder/small.log", "small.log", 200, t1),
                FileEntry("/a-folder/large.log", "large.log", 80_000, t4),
            ],
            ["/z-folder"] =
            [
                FileEntry("/z-folder/note.md", "note.md", 600, t2),
            ],
        });
    }

    private sealed class TreeFileProvider(IReadOnlyDictionary<string, IReadOnlyList<FileOrDirectory>> directories)
        : FakeFileProvider([])
    {
        public override Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) =>
            Task.FromResult<IEnumerable<FileOrDirectory>>(
                directories.TryGetValue(fullPath, out var entries) ? entries : []);
    }

    private static List<FileOrDirectory> CreateUnsortedEntries()
    {
        var tJan = Timestamp.FromDateTime(new DateTime(2026, 1, 5, 10, 0, 0, DateTimeKind.Utc));
        var tMar = Timestamp.FromDateTime(new DateTime(2026, 3, 10, 10, 0, 0, DateTimeKind.Utc));
        var tAug = Timestamp.FromDateTime(new DateTime(2026, 8, 20, 10, 0, 0, DateTimeKind.Utc));
        var tNov = Timestamp.FromDateTime(new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc));

        return
        [
            new() { Name = "zebra.md", FullPath = "/work/zebra.md", LastWriteTime = tJan, File = new PlainFile { SizeBytes = 500 } },
            new() { Name = "src", FullPath = "/work/src", LastWriteTime = tMar, Directory = new CrabCommander.Directory() },
            new() { Name = "docs", FullPath = "/work/docs", LastWriteTime = tNov, Directory = new CrabCommander.Directory() },
            new() { Name = "beta.png", FullPath = "/work/beta.png", LastWriteTime = tAug, File = new PlainFile { SizeBytes = 12_000 } },
            new() { Name = "alpha.cs", FullPath = "/work/alpha.cs", LastWriteTime = tNov, File = new PlainFile { SizeBytes = 40 } },
        ];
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

    private static void WaitUntil(Func<bool> condition, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            DrainUi();
            if (condition())
            {
                return;
            }

            Thread.Sleep(10);
        }

        DrainUi();
        Assert.True(condition(), $"Condition was not met within {timeoutMs}ms.");
    }

    private static PaneView FindPane(MainView view, string name) =>
        view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == name);

    private static CustomFilesView FindFilesView(PaneView pane) =>
        pane.GetVisualDescendants().OfType<CustomFilesView>().Single();

    private static FileColumnHeaderBar FindHeaderBar(PaneView pane) =>
        pane.GetVisualDescendants().OfType<FileColumnHeaderBar>().Single();

    private static Point HeaderCenterInWindow(FileColumnHeaderBar headerBar, string columnId, Window window)
    {
        var localBounds = headerBar.GetColumnHeaderBounds(columnId)
            ?? throw new InvalidOperationException($"Column '{columnId}' header bounds not available.");
        var topLeft = headerBar.TranslatePoint(new Point(localBounds.X, localBounds.Y), window)
            ?? throw new InvalidOperationException("Header bar is not attached to window.");
        return new Point(topLeft.X + localBounds.Width / 2, topLeft.Y + localBounds.Height / 2);
    }

    [Fact]
    public void ToggleSort_ByNameSizeModifiedExtensionAndType_KeepsParentAndDirectoriesFirst()
    {
        RunOnUi(() =>
        {
            using var vm = new MainViewModel(new FakeFileProvider([]), Disposable.Empty, new DialogService(), null, null);
            vm.Left.SetColumns(FileColumns.AllBuiltIn);
            vm.Left.SetListing("/work", CreateUnsortedEntries());

            // 1. Name: Ascending first, then Descending.
            vm.Left.ToggleSort(FileColumnIds.Name);
            Assert.Equal(SortDirection.Ascending, vm.Left.SortDirection);
            Assert.Equal(["..", "docs", "src", "alpha.cs", "beta.png", "zebra.md"],
                vm.Left.Files.Select(f => f.Name));

            vm.Left.ToggleSort(FileColumnIds.Name);
            Assert.Equal(SortDirection.Descending, vm.Left.SortDirection);
            Assert.Equal(["..", "src", "docs", "zebra.md", "beta.png", "alpha.cs"],
                vm.Left.Files.Select(f => f.Name));

            // 2. Size: Descending first (largest files first), then Ascending.
            vm.Left.ToggleSort(FileColumnIds.Size);
            Assert.Equal(SortDirection.Descending, vm.Left.SortDirection);
            Assert.Equal(["..", "docs", "src", "beta.png", "zebra.md", "alpha.cs"],
                vm.Left.Files.Select(f => f.Name));

            vm.Left.ToggleSort(FileColumnIds.Size);
            Assert.Equal(SortDirection.Ascending, vm.Left.SortDirection);
            Assert.Equal(["..", "docs", "src", "alpha.cs", "zebra.md", "beta.png"],
                vm.Left.Files.Select(f => f.Name));

            // 3. Modified: Descending first (newest first, Name tie-breaker).
            vm.Left.ToggleSort(FileColumnIds.Modified);
            Assert.Equal(SortDirection.Descending, vm.Left.SortDirection);
            Assert.Equal(["..", "docs", "src", "alpha.cs", "beta.png", "zebra.md"],
                vm.Left.Files.Select(f => f.Name));

            // 4. Extension: Ascending (cs, md, png).
            vm.Left.ToggleSort(FileColumnIds.Extension);
            Assert.Equal(SortDirection.Ascending, vm.Left.SortDirection);
            Assert.Equal(["..", "docs", "src", "alpha.cs", "zebra.md", "beta.png"],
                vm.Left.Files.Select(f => f.Name));

            // 5. Type: Ascending (Code, Document, Image).
            vm.Left.ToggleSort(FileColumnIds.Type);
            Assert.Equal(SortDirection.Ascending, vm.Left.SortDirection);
            Assert.Equal(["..", "docs", "src", "alpha.cs", "zebra.md", "beta.png"],
                vm.Left.Files.Select(f => f.Name));
        });
    }

    [Fact]
    public void CustomColumnDefinition_RendersInHeaderAndSortsOnClick()
    {
        var customLengthCol = new FileColumnDefinition(
            id: "name-length",
            title: "Len",
            alignment: FileColumnAlignment.Right,
            defaultSortDirection: SortDirection.Descending,
            isStarSized: false,
            minWidth: 50,
            formatCell: static f => f is ParentDirectoryFileViewModel ? string.Empty : f.Name.Length.ToString(),
            comparer: Comparer<FileViewModel>.Create(static (a, b) => a.Name.Length.CompareTo(b.Name.Length)));

        RunOnUi(() =>
        {
            using var vm = new MainViewModel(CreateRichProvider(), Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            vm.Left.SetColumns([FileColumns.Name, FileColumns.Size, customLengthCol, FileColumns.Modified]);
            DrainUi();

            var leftPane = FindPane(view, "LeftPane");
            var headerBar = FindHeaderBar(leftPane);
            var customBounds = headerBar.GetColumnHeaderBounds("name-length");
            Assert.NotNull(customBounds);
            Assert.True(customBounds!.Value.Width >= 50);

            var center = HeaderCenterInWindow(headerBar, "name-length", view);
            view.MouseDown(center, MouseButton.Left);
            view.MouseUp(center, MouseButton.Left);
            DrainUi();

            Assert.Equal("name-length", vm.Left.SortColumnId);
            Assert.Equal(SortDirection.Descending, vm.Left.SortDirection);
            // Files sorted by descending Name.Length: huge.tar.gz (11), alpha.png & medium.cs (9), tiny.txt (8)
            Assert.Equal(["..", "a-folder", "z-folder", "huge.tar.gz", "alpha.png", "medium.cs", "tiny.txt"],
                vm.Left.Files.Select(f => f.Name));

            view.Close();
        });
    }

    [Fact]
    public void SortState_IsRememberedPerTab_PreservedDuringFilter_AndPersistedAcrossRestart()
    {
        RunOnUi(() =>
        {
            var settings = CreateSettingsService();
            using (var vm = new MainViewModel(CreateRichProvider(), Disposable.Empty, new DialogService(), settings, null, ServerScopeKey.Local))
            {
                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

                var tabRoot = vm.Left.ActiveTab;
                vm.Left.ToggleSort(FileColumnIds.Size); // Descending size on tab 0
                Assert.Equal(["..", "a-folder", "z-folder", "huge.tar.gz", "alpha.png", "medium.cs", "tiny.txt"],
                    vm.Left.Files.Select(f => f.Name));

                // Open tab 1 (inherits size descending), switch it to name ascending, then navigate to /a-folder.
                var tabAlpha = vm.Left.OpenNewTab("/a-folder");
                WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/a-folder");
                Assert.Equal(FileColumnIds.Size, tabAlpha.Sort.ColumnId);

                vm.Left.ToggleSort(FileColumnIds.Name); // Ascending name on tab 1
                Assert.Equal(["..", "large.log", "small.log"], vm.Left.Files.Select(f => f.Name));

                // Filter on tab 0 keeps its descending size sort order.
                vm.Left.SelectTab(tabRoot);
                WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/foo/bar");
                Assert.Equal(FileColumnIds.Size, vm.Left.SortColumnId);
                Assert.Equal(SortDirection.Descending, vm.Left.SortDirection);

                Assert.True(vm.Left.HandleText("g")); // Matches huge.tar.gz and alpha.png
                Assert.Equal(["huge.tar.gz", "alpha.png"], vm.Left.Files.Select(f => f.Name));
                Assert.True(vm.Left.HandleEscape());

                // Right pane sorts by Modified Descending independently.
                vm.Right.ToggleSort(FileColumnIds.Modified);
                vm.SaveTabSession();
            }

            // Reopen from fresh SettingsService and verify each tab's sort & resulting order restored.
            using var reopened = new MainViewModel(CreateRichProvider(), Disposable.Empty, new DialogService(), CreateSettingsService(), null, ServerScopeKey.Local);
            WaitUntil(() => !reopened.IsLoading && !reopened.Left.IsLoading && !reopened.Right.IsLoading);

            Assert.Equal(2, reopened.Left.Tabs.Count);
            Assert.Equal(0, reopened.Left.ActiveTabIndex);
            Assert.Equal(FileColumnIds.Size, reopened.Left.SortColumnId);
            Assert.Equal(SortDirection.Descending, reopened.Left.SortDirection);
            Assert.Equal(["..", "a-folder", "z-folder", "huge.tar.gz", "alpha.png", "medium.cs", "tiny.txt"],
                reopened.Left.Files.Select(f => f.Name));

            // Switch to tab 1 and verify it remembered Name Ascending.
            reopened.Left.SelectTab(reopened.Left.Tabs[1]);
            WaitUntil(() => !reopened.Left.IsLoading && reopened.Left.CurrentPath == "/a-folder");
            Assert.Equal(FileColumnIds.Name, reopened.Left.SortColumnId);
            Assert.Equal(SortDirection.Ascending, reopened.Left.SortDirection);
            Assert.Equal(["..", "large.log", "small.log"], reopened.Left.Files.Select(f => f.Name));

            // Right pane kept its Modified Descending sort.
            Assert.Equal(FileColumnIds.Modified, reopened.Right.SortColumnId);
            Assert.Equal(SortDirection.Descending, reopened.Right.SortDirection);
        });
    }

    [Fact]
    public void ClickingColumnHeaders_SortsAndReverses_KeepsFileListFocus_AndRendersIndicatorScreenshot()
    {
        var (afterFirstSizeClick, afterSecondSizeClick, afterModifiedClick, rightSortAfterLeftClick, filterAfterHeaderClick, headerBounds, shot) =
            _avalonia.OnUiThread(() =>
            {
                using var vm = new MainViewModel(CreateRichProvider(), Disposable.Empty, new DialogService(), null, null);
                var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
                view.Show();
                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);
                DrainUi();

                var leftPane = FindPane(view, "LeftPane");
                var leftHeader = FindHeaderBar(leftPane);

                // First click on Size -> Descending.
                var sizeCenter = HeaderCenterInWindow(leftHeader, FileColumnIds.Size, view);
                view.MouseDown(sizeCenter, MouseButton.Left);
                view.MouseUp(sizeCenter, MouseButton.Left);
                DrainUi();
                var sizeDescNames = vm.Left.Files.Select(f => f.Name).ToArray();

                // Second click on Size -> reverses to Ascending.
                view.MouseDown(sizeCenter, MouseButton.Left);
                view.MouseUp(sizeCenter, MouseButton.Left);
                DrainUi();
                var sizeAscNames = vm.Left.Files.Select(f => f.Name).ToArray();

                // Click Modified -> Descending, leaving Right pane untouched and Left file list focused.
                var modCenter = HeaderCenterInWindow(leftHeader, FileColumnIds.Modified, view);
                view.MouseDown(modCenter, MouseButton.Left);
                view.MouseUp(modCenter, MouseButton.Left);
                DrainUi();
                var modDescNames = vm.Left.Files.Select(f => f.Name).ToArray();

                var capturedShot = MainUiScreenshotTests.CaptureWindow(view, "column-headers-sorted");

                // Typing immediately enters LeftPane filter because clicking headers did not steal focus.
                view.KeyTextInput("a");
                DrainUi();
                var typedFilter = vm.Left.Filter;

                var headerTopLeft = leftHeader.TranslatePoint(new Point(0, 0), view)!.Value;
                var leftHeaderRect = new Rect(headerTopLeft, leftHeader.Bounds.Size);
                var rightSort = vm.Right.ActiveSort;

                view.Close();
                return (sizeDescNames, sizeAscNames, modDescNames, rightSort, typedFilter, leftHeaderRect, capturedShot);
            });

        Assert.Equal(["..", "a-folder", "z-folder", "huge.tar.gz", "alpha.png", "medium.cs", "tiny.txt"], afterFirstSizeClick);
        Assert.Equal(["..", "a-folder", "z-folder", "tiny.txt", "medium.cs", "alpha.png", "huge.tar.gz"], afterSecondSizeClick);
        Assert.Equal(["..", "a-folder", "z-folder", "tiny.txt", "medium.cs", "alpha.png", "huge.tar.gz"], afterModifiedClick);
        Assert.Equal(TabSortSpec.None, rightSortAfterLeftClick);
        Assert.Equal("a", filterAfterHeaderClick);
        Assert.True(headerBounds.Height >= 22);
        Assert.True(File.Exists(shot.SavedPath));
        Assert.True(shot.CountDistinctColors(headerBounds) >= 4);
    }
}
