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
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Themes;
using CrabCommander.UI.Utils;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using CrabCommander.UI.Views.Layouts;
using Google.Protobuf.WellKnownTypes;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Xunit;

namespace CrabCommander.Tests;

[Collection(HeadlessAvaloniaCollection.Name)]
public class CustomFilesViewTests
{
    private readonly HeadlessAvaloniaFixture _avalonia;

    public CustomFilesViewTests(HeadlessAvaloniaFixture avalonia) => _avalonia = avalonia;

    private static FakeFileProvider CreateProvider(int count = 6)
    {
        var now = Timestamp.FromDateTime(new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc));
        var entries = new List<FileOrDirectory>(count);
        for (var i = 1; i <= count; i++)
        {
            entries.Add(new FileOrDirectory
            {
                Name = $"file-{i:D2}.txt",
                FullPath = $"/workspace/file-{i:D2}.txt",
                LastWriteTime = now,
                File = new PlainFile { SizeBytes = i * 100 },
            });
        }

        return new FakeFileProvider(entries);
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

    private static PaneView FindPaneView(MainView view, string paneName) =>
        view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == paneName);

    private static CustomFilesView FindFilesView(MainView view, string paneName) =>
        FindPaneView(view, paneName).GetVisualDescendants().OfType<CustomFilesView>().Single();

    private static Point RowCenterInWindow(CustomFilesView filesView, int rowIndex, Window window)
    {
        var y = (rowIndex + 0.5) * filesView.RowHeight;
        var x = Math.Max(16, filesView.Bounds.Width / 2);
        return filesView.TranslatePoint(new Point(x, y), window)
            ?? throw new InvalidOperationException("CustomFilesView is not attached to MainView.");
    }

    private sealed class RecordingShellFileOpener : IShellFileOpener
    {
        public List<string> OpenedPaths { get; } = [];
        public void Open(string fullPath) => OpenedPaths.Add(fullPath);
    }

    private static MainViewModel CreateMainVm(int entryCount = 6, IShellFileOpener? shellFileOpener = null) =>
        new(
            CreateProvider(entryCount),
            Disposable.Empty,
            new DialogService(),
            settingsService: null,
            themeCatalog: null,
            serverKey: ServerScopeKey.Local,
            shellFileOpener: shellFileOpener);

    [Fact]
    public void CtrlClick_TogglesSelectionAndUpdatesCursorItem_InDetailsMode()
    {
        var mod = HeadlessAvaloniaFixture.CommandRawModifier;

        var result = _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(6);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();

            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.Files.Count == 7);
            var filesView = FindFilesView(view, "LeftPane");

            var row1 = RowCenterInWindow(filesView, 1, view);
            var row3 = RowCenterInWindow(filesView, 3, view);

            // Ctrl+click row 1 selects row 1.
            view.MouseDown(row1, MouseButton.Left, mod);
            view.MouseUp(row1, MouseButton.Left, mod);
            Dispatcher.UIThread.RunJobs();
            var afterFirst = filesView.PickedItems.GetItems().Select(f => f.Name).ToArray();
            var cursor1 = filesView.CursorItem?.Name;

            // Ctrl+click row 3 adds row 3.
            view.MouseDown(row3, MouseButton.Left, mod);
            view.MouseUp(row3, MouseButton.Left, mod);
            Dispatcher.UIThread.RunJobs();
            var afterSecond = filesView.PickedItems.GetItems().Select(f => f.Name).ToArray();
            var cursor2 = filesView.CursorItem?.Name;

            // Ctrl+click row 1 again deselects row 1, leaving only row 3 selected.
            view.MouseDown(row1, MouseButton.Left, mod);
            view.MouseUp(row1, MouseButton.Left, mod);
            Dispatcher.UIThread.RunJobs();
            var afterDeselect1 = filesView.PickedItems.GetItems().Select(f => f.Name).ToArray();
            var cursor3 = filesView.CursorItem?.Name;

            // Ctrl+click row 3 again deselects row 3; PickedItems falls back to cursor (row 3).
            view.MouseDown(row3, MouseButton.Left, mod);
            view.MouseUp(row3, MouseButton.Left, mod);
            Dispatcher.UIThread.RunJobs();
            var afterDeselect3 = filesView.PickedItems.GetItems().Select(f => f.Name).ToArray();

            // Moving the cursor afterward proves row 3 was actually removed from _selectedIndices.
            view.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Dispatcher.UIThread.RunJobs();
            var cursorAfterMove = filesView.CursorItem?.Name;
            var pickedAfterMove = filesView.PickedItems.GetItems().Select(f => f.Name).ToArray();

            view.Close();
            return (afterFirst, cursor1, afterSecond, cursor2, afterDeselect1, cursor3, afterDeselect3, cursorAfterMove, pickedAfterMove);
        });

        Assert.Equal(["file-01.txt"], result.afterFirst);
        Assert.Equal("file-01.txt", result.cursor1);
        Assert.Equal(["file-01.txt", "file-03.txt"], result.afterSecond);
        Assert.Equal("file-03.txt", result.cursor2);
        Assert.Equal(["file-03.txt"], result.afterDeselect1);
        Assert.Equal("file-01.txt", result.cursor3);
        Assert.Equal(["file-03.txt"], result.afterDeselect3);
        Assert.Equal("file-04.txt", result.cursorAfterMove);
        Assert.Equal(["file-04.txt"], result.pickedAfterMove);
    }

    [Fact]
    public void CtrlClick_OutOfOrderSelection_ReturnsPickedItemsInAscendingRowOrder()
    {
        var mod = HeadlessAvaloniaFixture.CommandRawModifier;

        var (picked, cursorName) = _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(6);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();

            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.Files.Count == 7);
            var filesView = FindFilesView(view, "LeftPane");

            foreach (var rowIndex in new[] { 5, 3, 1 })
            {
                var pt = RowCenterInWindow(filesView, rowIndex, view);
                view.MouseDown(pt, MouseButton.Left, mod);
                view.MouseUp(pt, MouseButton.Left, mod);
            }
            Dispatcher.UIThread.RunJobs();

            var result = filesView.PickedItems.GetItems().Select(f => f.Name).ToArray();
            var cursor = filesView.CursorItem?.Name;
            view.Close();
            return (result, cursor);
        });

        Assert.Equal(["file-01.txt", "file-03.txt", "file-05.txt"], picked);
        Assert.Equal("file-01.txt", cursorName);
    }

    [Fact]
    public void NonLeftMouseButtons_ContextMenuSelectionRules_AndDoNotActivate()
    {
        var mod = HeadlessAvaloniaFixture.CommandRawModifier;
        var opener = new RecordingShellFileOpener();

        var (afterMiddlePicked, afterMiddleCursor, afterMarkedRightPicked, afterUnmarkedRightPicked, afterUnmarkedRightCursor) = _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(6, opener);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();

            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.Files.Count == 7);
            var filesView = FindFilesView(view, "LeftPane");

            var row1 = RowCenterInWindow(filesView, 1, view);
            var row2 = RowCenterInWindow(filesView, 2, view);
            var row3 = RowCenterInWindow(filesView, 3, view);
            var row4 = RowCenterInWindow(filesView, 4, view);

            view.MouseDown(row1, MouseButton.Left, mod);
            view.MouseUp(row1, MouseButton.Left, mod);
            view.MouseDown(row3, MouseButton.Left, mod);
            view.MouseUp(row3, MouseButton.Left, mod);
            Dispatcher.UIThread.RunJobs();

            // Middle-click must leave multi-selection and cursor intact.
            view.MouseDown(row4, MouseButton.Middle);
            view.MouseUp(row4, MouseButton.Middle);
            Dispatcher.UIThread.RunJobs();
            var midPicked = filesView.PickedItems.GetItems().Select(f => f.Name).ToArray();
            var midCursor = filesView.CursorItem?.Name;

            // Right-clicking an already-marked row preserves multi-selection for context actions.
            view.MouseDown(row1, MouseButton.Right);
            view.MouseUp(row1, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            var markedRightPicked = filesView.PickedItems.GetItems().Select(f => f.Name).ToArray();
            filesView.ContextMenu?.Close();
            Dispatcher.UIThread.RunJobs();

            // Right-clicking an unmarked row moves cursor to that row without activating it.
            view.MouseDown(row2, MouseButton.Right);
            view.MouseUp(row2, MouseButton.Right);
            filesView.ContextMenu?.Close();
            Dispatcher.UIThread.RunJobs();
            view.MouseDown(row2, MouseButton.Right);
            view.MouseUp(row2, MouseButton.Right);
            filesView.ContextMenu?.Close();
            Dispatcher.UIThread.RunJobs();

            var unmarkedRightPicked = filesView.PickedItems.GetItems().Select(f => f.Name).ToArray();
            var unmarkedRightCursor = filesView.CursorItem?.Name;
            view.Close();
            return (midPicked, midCursor, markedRightPicked, unmarkedRightPicked, unmarkedRightCursor);
        });

        Assert.Equal(["file-01.txt", "file-03.txt"], afterMiddlePicked);
        Assert.Equal("file-03.txt", afterMiddleCursor);
        Assert.Equal(["file-01.txt", "file-03.txt"], afterMarkedRightPicked);
        Assert.Equal(["file-02.txt"], afterUnmarkedRightPicked);
        Assert.Equal("file-02.txt", afterUnmarkedRightCursor);
        Assert.Empty(opener.OpenedPaths);
    }

    [Fact]
    public void DoubleClick_NonDirectoryFile_ClearsSelectionAndDoesNotLeaveRowSelected()
    {
        var mod = HeadlessAvaloniaFixture.CommandRawModifier;
        var opener = new RecordingShellFileOpener();

        var (afterDblPicked, afterDblCursor, afterMoveCursor, afterMovePicked) = _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(6, opener);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();

            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.Files.Count == 7);
            var filesView = FindFilesView(view, "LeftPane");

            var row1 = RowCenterInWindow(filesView, 1, view);
            view.MouseDown(row1, MouseButton.Left, mod);
            view.MouseUp(row1, MouseButton.Left, mod);
            Dispatcher.UIThread.RunJobs();

            var row2 = RowCenterInWindow(filesView, 2, view);
            view.MouseDown(row2, MouseButton.Left);
            view.MouseUp(row2, MouseButton.Left);
            view.MouseDown(row2, MouseButton.Left);
            view.MouseUp(row2, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            var dblPicked = filesView.PickedItems.GetItems().Select(f => f.Name).ToArray();
            var dblCursor = filesView.CursorItem?.Name;

            view.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Dispatcher.UIThread.RunJobs();

            var movedCursor = filesView.CursorItem?.Name;
            var movedPicked = filesView.PickedItems.GetItems().Select(f => f.Name).ToArray();
            view.Close();
            return (dblPicked, dblCursor, movedCursor, movedPicked);
        });

        Assert.Equal(["/workspace/file-02.txt"], opener.OpenedPaths);
        Assert.Equal("file-02.txt", afterDblCursor);
        Assert.Equal(["file-02.txt"], afterDblPicked);
        Assert.Equal("file-03.txt", afterMoveCursor);
        Assert.Equal(["file-03.txt"], afterMovePicked);
    }

    [Fact]
    public void PickedItems_WhenItemsSourceIsNull_ReturnsEmpty()
    {
        var picked = _avalonia.OnUiThread(() =>
        {
            var filesView = new CustomFilesView();
            return filesView.PickedItems.GetItems().ToArray();
        });

        Assert.Empty(picked);
    }

    [Fact]
    public void CtrlClick_TogglesSelection_InThumbnailGridMode()
    {
        var mod = HeadlessAvaloniaFixture.CommandRawModifier;

        var (afterAdd, afterToggleOff) = _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(6);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();

            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.Files.Count == 7);
            vm.Left.SetViewMode(PaneViewMode.Thumbnails);
            Dispatcher.UIThread.RunJobs();

            var filesView = FindFilesView(view, "LeftPane");
            var palette = new FileListPalette
            {
                ActiveBackgroundBrush = Brushes.White,
                InactiveBackgroundBrush = Brushes.Gray,
                ActiveTextBrush = Brushes.Black,
                InactiveTextBrush = Brushes.Gray,
                SelectedForegroundBrush = Brushes.Red,
                CursorBackgroundBrush = Brushes.Blue,
                CursorOutlinePen = new Pen(Brushes.Blue, 1),
                LoadingOverlayBrush = Brushes.Transparent,
                MatchHighlightBrush = Brushes.Yellow,
                AccentBrush = Brushes.Teal,
                ThumbnailHairlineBrush = Brushes.Gray,
                ThumbnailHairlinePen = new Pen(Brushes.Gray, 1),
                ThumbnailLoadingBrush = Brushes.LightGray,
                OverlayScrimBrush = Brushes.Black,
                OverlayTextBrush = Brushes.White,
                BadgeBackgroundBrush = Brushes.Black,
                BadgeTextBrush = Brushes.White,
                IconBrushes = new Dictionary<FileTypeCategory, IBrush>(),
                TextTypeface = new Typeface("Nunito"),
                BoldTextTypeface = new Typeface("Nunito"),
                FaTypeface = new Typeface("Font Awesome 6 Free Solid"),
                FontSize = 12,
                RowHeight = filesView.RowHeight,
                ColumnPadding = 2,
                IsFocused = true,
            };
            var metrics = new ThumbnailGridLayout(overlayLabels: false)
                .ComputeMetrics(filesView.Bounds.Width, palette, filesView.ThumbnailSize);

            Point TileCenter(int index)
            {
                var col = index % metrics.Columns;
                var row = index / metrics.Columns;
                var x = ThumbnailGridLayout.OuterPadding + col * (metrics.CellWidth + ThumbnailGridLayout.TileGutter) + metrics.CellWidth / 2;
                var y = ThumbnailGridLayout.OuterPadding + row * (metrics.CellHeight + ThumbnailGridLayout.TileGutter) + metrics.CellHeight / 2;
                return filesView.TranslatePoint(new Point(x, y), view)
                    ?? throw new InvalidOperationException("Failed to translate tile point.");
            }

            var tile1 = TileCenter(1);
            var tile2 = TileCenter(2);

            view.MouseDown(tile1, MouseButton.Left, mod);
            view.MouseUp(tile1, MouseButton.Left, mod);
            view.MouseDown(tile2, MouseButton.Left, mod);
            view.MouseUp(tile2, MouseButton.Left, mod);
            Dispatcher.UIThread.RunJobs();
            var added = filesView.PickedItems.GetItems().Select(f => f.Name).ToArray();

            view.MouseDown(tile1, MouseButton.Left, mod);
            view.MouseUp(tile1, MouseButton.Left, mod);
            Dispatcher.UIThread.RunJobs();
            var toggled = filesView.PickedItems.GetItems().Select(f => f.Name).ToArray();

            view.Close();
            return (added, toggled);
        });

        Assert.Equal(["file-01.txt", "file-02.txt"], afterAdd);
        Assert.Equal(["file-02.txt"], afterToggleOff);
    }

    [Fact]
    public void PlainClick_MovesCursor_AndClearsPreviousSelection()
    {
        var mod = HeadlessAvaloniaFixture.CommandRawModifier;

        var (afterMulti, afterPlain, cursorName) = _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(6);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();

            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.Files.Count == 7);
            var filesView = FindFilesView(view, "LeftPane");

            view.MouseDown(RowCenterInWindow(filesView, 1, view), MouseButton.Left, mod);
            view.MouseUp(RowCenterInWindow(filesView, 1, view), MouseButton.Left, mod);
            view.MouseDown(RowCenterInWindow(filesView, 2, view), MouseButton.Left, mod);
            view.MouseUp(RowCenterInWindow(filesView, 2, view), MouseButton.Left, mod);
            Dispatcher.UIThread.RunJobs();
            var multi = filesView.PickedItems.GetItems().Select(f => f.Name).ToArray();

            var row4 = RowCenterInWindow(filesView, 4, view);
            view.MouseDown(row4, MouseButton.Left);
            view.MouseUp(row4, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            var plain = filesView.PickedItems.GetItems().Select(f => f.Name).ToArray();

            view.Close();
            return (multi, plain, filesView.CursorItem?.Name);
        });

        Assert.Equal(["file-01.txt", "file-02.txt"], afterMulti);
        Assert.Equal(["file-04.txt"], afterPlain);
        Assert.Equal("file-04.txt", cursorName);
    }

    [Fact]
    public void ShiftClick_SelectsContiguousRange()
    {
        var (picked, cursorName) = _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(6);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();

            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.Files.Count == 7);
            var filesView = FindFilesView(view, "LeftPane");

            var row2 = RowCenterInWindow(filesView, 2, view);
            view.MouseDown(row2, MouseButton.Left);
            view.MouseUp(row2, MouseButton.Left);

            var row5 = RowCenterInWindow(filesView, 5, view);
            view.MouseDown(row5, MouseButton.Left, RawInputModifiers.Shift);
            view.MouseUp(row5, MouseButton.Left, RawInputModifiers.Shift);
            Dispatcher.UIThread.RunJobs();

            var result = filesView.PickedItems.GetItems().Select(f => f.Name).ToArray();
            var cursor = filesView.CursorItem?.Name;
            view.Close();
            return (result, cursor);
        });

        Assert.Equal(["file-02.txt", "file-03.txt", "file-04.txt", "file-05.txt"], picked);
        Assert.Equal("file-05.txt", cursorName);
    }

    [Fact]
    public void KeyboardNavigation_SpaceToggle_AndEmptyListGuard_WorkCleanly()
    {
        var (pickedAfterSpace, cursorAtEnd, cursorAtHome, emptyPickedCount) = _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(5);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();

            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.Files.Count == 6);
            var filesView = FindFilesView(view, "LeftPane");
            filesView.Focus();
            Dispatcher.UIThread.RunJobs();

            // Move to row 1 (file-01.txt), toggle Space, Down to row 2, then toggle Space off on row 2.
            view.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            view.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            view.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            view.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            view.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            Dispatcher.UIThread.RunJobs();
            var afterSpace = filesView.PickedItems.GetItems().Select(f => f.Name).ToArray();

            view.KeyPress(Key.End, RawInputModifiers.None, PhysicalKey.End, null);
            Dispatcher.UIThread.RunJobs();
            var endName = filesView.CursorItem?.Name;

            view.KeyPress(Key.Home, RawInputModifiers.None, PhysicalKey.Home, null);
            Dispatcher.UIThread.RunJobs();
            var homeName = filesView.CursorItem?.Name;

            // Filter to zero matches and press Space: must not throw or select out-of-bounds.
            Assert.True(vm.Left.HandleText("does-not-match-anything"));
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(vm.Left.Files);
            view.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            Dispatcher.UIThread.RunJobs();
            var emptyCount = filesView.PickedItems.GetItems().Count();

            view.Close();
            return (afterSpace, endName, homeName, emptyCount);
        });

        Assert.Equal(["file-01.txt"], pickedAfterSpace);
        Assert.Equal("file-05.txt", cursorAtEnd);
        Assert.Equal("..", cursorAtHome);
        Assert.Equal(0, emptyPickedCount);
    }

    [Fact]
    public void ScrolledViewport_ClickHitsScrolledRowCorrectly()
    {
        var (cursorName, pickedNames) = _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(60);
            var view = new MainView { DataContext = vm, Width = 960, Height = 360 };
            view.Show();

            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.Files.Count == 61);
            var filesView = FindFilesView(view, "LeftPane");
            var scrollViewer = filesView.FindAncestorOfType<ScrollViewer>()
                ?? throw new InvalidOperationException("CustomFilesView has no ScrollViewer ancestor.");

            // Move cursor down to row 45 so ScrollViewer scrolls row 45 into the viewport.
            filesView.Focus();
            for (var i = 0; i < 45; i++)
            {
                view.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            }
            Dispatcher.UIThread.RunJobs();
            Assert.True(scrollViewer.Offset.Y > 0);

            // Click row 42 inside the scrolled viewport.
            var row42 = RowCenterInWindow(filesView, 42, view);
            view.MouseDown(row42, MouseButton.Left);
            view.MouseUp(row42, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            var cursor = filesView.CursorItem?.Name;
            var picked = filesView.PickedItems.GetItems().Select(f => f.Name).ToArray();
            view.Close();
            return (cursor, picked);
        });

        Assert.Equal("file-42.txt", cursorName);
        Assert.Equal(["file-42.txt"], pickedNames);
    }
}
