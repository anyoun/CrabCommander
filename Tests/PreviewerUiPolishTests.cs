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
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.DecoderWorker;
using CrabCommander.UI.Preview;
using CrabCommander.UI.Views;
using Google.Protobuf;
using Xunit;

namespace CrabCommander.Tests;

[Collection(HeadlessAvaloniaCollection.Name)]
public class PreviewerUiPolishTests
{
    private readonly HeadlessAvaloniaFixture _avalonia;

    public PreviewerUiPolishTests(HeadlessAvaloniaFixture avalonia)
    {
        _avalonia = avalonia;
    }

    private static ExtractVideoContactSheetReply BuildSampleContactSheet(int frameCount, int width, int height, long durationMs = 16000)
    {
        var reply = new ExtractVideoContactSheetReply { RequestId = 1 };
        var bytes = new byte[width * height * 4];
        for (var i = 0; i < bytes.Length; i += 4)
        {
            bytes[i] = 0x40;
            bytes[i + 1] = 0x80;
            bytes[i + 2] = 0xC0;
            bytes[i + 3] = 0xFF;
        }

        for (var i = 0; i < frameCount; i++)
        {
            var ts = (long)(((i + 0.5) / frameCount) * durationMs);
            reply.Frames.Add(new ContactSheetFrame
            {
                TimestampMs = ts,
                Width = width,
                Height = height,
                Bgra8888 = ByteString.CopyFrom(bytes),
            });
        }

        return reply;
    }

    [Fact]
    public void ComputeVideoTileLayout_AdaptsToAspectRatioAndNarrowPane()
    {
        var wide16By9 = PreviewViewModel.ComputeVideoTileLayout(800, 520, 16.0 / 9.0);
        Assert.Equal(4, wide16By9.Columns);
        Assert.True(wide16By9.TileWidth > wide16By9.TileHeight);
        Assert.True(4 * wide16By9.TileHeight + 9 <= 512);

        var fourByThree = PreviewViewModel.ComputeVideoTileLayout(800, 520, 4.0 / 3.0);
        Assert.Equal(4, fourByThree.Columns);
        Assert.InRange(fourByThree.TileWidth / fourByThree.TileHeight, 1.25, 1.42);
        Assert.True(4 * fourByThree.TileHeight + 9 <= 512);

        var square = PreviewViewModel.ComputeVideoTileLayout(800, 520, 1.0);
        Assert.Equal(4, square.Columns);
        Assert.InRange(square.TileWidth / square.TileHeight, 0.92, 1.08);
        Assert.True(4 * square.TileHeight + 9 <= 512);

        // Tall 9:16 portrait keeps readable tile width and scrolls rather than shrinking to tiny stamps.
        var portrait = PreviewViewModel.ComputeVideoTileLayout(800, 520, 9.0 / 16.0);
        Assert.Equal(4, portrait.Columns);
        Assert.True(portrait.TileHeight > portrait.TileWidth);
        Assert.True(portrait.TileWidth >= 160);

        // Unknown aspect falls back cleanly to 16:9.
        var fallback = PreviewViewModel.ComputeVideoTileLayout(800, 520, 0);
        Assert.Equal(wide16By9, fallback);

        // Narrow Ctrl+Q opposite pane switches to 2 columns and fits inside 360px even with scrollbar.
        var narrow = PreviewViewModel.ComputeVideoTileLayout(360, 480, 16.0 / 9.0);
        Assert.Equal(2, narrow.Columns);
        Assert.True(2 * narrow.TileWidth + PreviewViewModel.VideoGridGap + 2 * PreviewViewModel.VideoGridOuterPadding <= 360);
    }

    [Fact]
    public void PreviewContentControl_FloatingF3_HeaderAndFixedWidthZoomDoNotShift()
    {
        _avalonia.OnUiThread(() =>
        {
            using var vm = new PreviewViewModel(() => { }, () => { }, () => { }, () => { }, () => { });
            vm.BeginLoading("LongMovieScreenshot.png", "/tmp/shots/LongMovieScreenshot.png", 2_400_000, canOpenExternally: true, "macOS Seatbelt (sandbox-exec)");
            vm.SandboxStatusText = "Sandboxed (macOS Seatbelt)";
            vm.IsSandboxed = true;
            vm.SetImage(new RenderImageReply
            {
                RequestId = 1,
                Width = 1600,
                Height = 1200,
                SourceWidth = 1600,
                SourceHeight = 1200,
                Bgra8888 = ByteString.CopyFrom(new byte[1600 * 1200 * 4]),
                MetadataSummary = "PNG · 1600×1200",
            });

            var control = new PreviewContentControl
            {
                DataContext = vm,
                IsQuickView = false,
            };
            var window = new Window
            {
                Width = 820,
                Height = 620,
                Content = control,
            };

            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);

                var copyBtn = control.FindControl<Button>("CopyPathButton")!;
                var floatingInfo = control.FindControl<TextBlock>("FloatingHeaderInfo")!;
                var quickViewInfo = control.FindControl<StackPanel>("QuickViewHeaderInfo")!;
                var closeQuickViewBtn = control.FindControl<Button>("CloseQuickViewButton")!;
                var hexBtn = control.FindControl<Button>("HexToggleButton")!;
                var zoomInBtn = control.FindControl<Button>("ZoomInButton")!;
                var actualSizeBtn = control.FindControl<Button>("ActualSizeButton")!;

                // F3 mode hides duplicate filename block and close button.
                Assert.True(copyBtn.IsVisible);
                Assert.True(floatingInfo.IsVisible);
                Assert.False(quickViewInfo.IsVisible);
                Assert.False(closeQuickViewBtn.IsVisible);
                Assert.IsType<Viewbox>(hexBtn.Content);

                var tip = ToolTip.GetTip(copyBtn)?.ToString() ?? string.Empty;
                Assert.Contains("LongMovieScreenshot.png", tip);
                Assert.Contains("/tmp/shots/LongMovieScreenshot.png", tip);

                var copyBoundsBefore = copyBtn.Bounds;
                copyBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
                Assert.True(vm.IsPathCopied);
                Assert.Equal(copyBoundsBefore, copyBtn.Bounds);

                // Fixed-width zoom label prevents adjacent button shift across Fit -> 50% -> 100% -> 200%.
                var zoomInBaseX = zoomInBtn.Bounds.X;
                var actualBaseX = actualSizeBtn.Bounds.X;

                foreach (var factor in new[] { 0.5, 1.0, 2.0 })
                {
                    vm.SetZoom(factor);
                    Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
                    Assert.InRange(Math.Abs(zoomInBtn.Bounds.X - zoomInBaseX), 0, 0.01);
                    Assert.InRange(Math.Abs(actualSizeBtn.Bounds.X - actualBaseX), 0, 0.01);
                }

                vm.FitToWindowCommand.Execute(null);
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
                Assert.InRange(Math.Abs(zoomInBtn.Bounds.X - zoomInBaseX), 0, 0.01);
                return true;
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void PreviewContentControl_QuickView_ShowsCompactHeaderInsideNarrowPane()
    {
        _avalonia.OnUiThread(() =>
        {
            using var vm = new PreviewViewModel(() => { }, () => { }, () => { }, () => { }, () => { });
            vm.BeginLoading(
                "Very-Long-Report-Filename-For-QuickView-Truncation-Test.pdf",
                "/tmp/docs/Very-Long-Report-Filename-For-QuickView-Truncation-Test.pdf",
                1_234_567,
                canOpenExternally: true,
                string.Empty);
            vm.SandboxStatusText = "Sandboxed (Linux Landlock)";
            vm.IsSandboxed = true;
            vm.BeginVideo(12000, 1920, 1080, "1920x1080 · 00:12 · H264");

            var control = new PreviewContentControl
            {
                DataContext = vm,
                IsQuickView = true,
            };
            var window = new Window
            {
                Width = 360,
                Height = 520,
                Content = control,
            };

            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);

                var quickViewInfo = control.FindControl<StackPanel>("QuickViewHeaderInfo")!;
                var floatingInfo = control.FindControl<TextBlock>("FloatingHeaderInfo")!;
                var closeQuickViewBtn = control.FindControl<Button>("CloseQuickViewButton")!;
                var badge = control.FindControl<Border>("SandboxBadge")!;
                var badgeLabel = control.FindControl<TextBlock>("SandboxBadgeLabel")!;

                Assert.True(quickViewInfo.IsVisible);
                Assert.False(floatingInfo.IsVisible);
                Assert.True(closeQuickViewBtn.IsVisible);
                Assert.False(badgeLabel.IsVisible);
                Assert.True(badge.Bounds.Right <= 360.5);
                Assert.True(closeQuickViewBtn.Bounds.Right <= 360.5);
                Assert.Equal(2, vm.VideoGridColumns);
                return true;
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void PreviewContentControl_VideoContactSheetGrid_HasZeroLayoutShiftAndSupportsExpandAndBack()
    {
        _avalonia.OnUiThread(() =>
        {
            var closedCount = 0;
            var scrubbedTimestamps = new List<long>();
            using var vm = new PreviewViewModel(
                () => closedCount++,
                () => { },
                () => { },
                () => { },
                () => { },
                scrubVideoAction: ts => scrubbedTimestamps.Add(ts));

            vm.BeginLoading("demo.mkv", "/tmp/demo.mkv", 5_000_000, canOpenExternally: true, string.Empty);

            var control = new PreviewContentControl
            {
                DataContext = vm,
                IsQuickView = false,
            };
            var window = new Window
            {
                Width = 820,
                Height = 620,
                Content = control,
            };

            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);

                // Simulate inspecting a 4:3 video before thumbnails decode.
                vm.BeginVideo(16000, 1440, 1080, "1440x1080 · 00:16 · H264");
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);

                Assert.Equal(16, vm.ContactSheetFrames.Count);
                Assert.All(vm.ContactSheetFrames, item => Assert.False(item.IsLoaded));
                Assert.True(vm.IsVideoGridVisible);
                Assert.False(vm.IsVideoExpandedVisible);

                var itemsControl = control.FindControl<ItemsControl>("VideoContactSheetItems")!;
                var gridBoundsBefore = itemsControl.Bounds;
                var tilesBefore = itemsControl.GetVisualDescendants().OfType<Button>().ToList();
                Assert.Equal(16, tilesBefore.Count);
                var firstTileBefore = tilesBefore[0].Bounds;
                Assert.InRange(firstTileBefore.Width / firstTileBefore.Height, 1.25, 1.42);

                // Async contact sheet arrives: layout dimensions and tile positions must stay at 0px shift.
                var sheet = BuildSampleContactSheet(16, 240, 180, 16000);
                vm.SetContactSheet(sheet);
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);

                Assert.All(vm.ContactSheetFrames, item =>
                {
                    Assert.True(item.IsLoaded);
                    Assert.NotEqual("--:--", item.TimestampLabel);
                });

                var gridBoundsAfter = itemsControl.Bounds;
                var firstTileAfter = itemsControl.GetVisualDescendants().OfType<Button>().First().Bounds;
                Assert.InRange(Math.Abs(gridBoundsAfter.Y - gridBoundsBefore.Y), 0, 0.5);
                Assert.InRange(Math.Abs(gridBoundsAfter.Height - gridBoundsBefore.Height), 0, 0.5);
                Assert.Equal(firstTileBefore, firstTileAfter);

                // Clicking a thumbnail enters enlarged zoomable single-frame mode.
                var targetTile = vm.ContactSheetFrames[3];
                targetTile.SelectCommand.Execute(null);
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);

                Assert.True(vm.IsVideoFrameExpanded);
                Assert.True(vm.IsVideoExpandedVisible);
                Assert.False(vm.IsVideoGridVisible);
                Assert.True(vm.IsZoomableMode);
                Assert.Contains(targetTile.TimestampMs, scrubbedTimestamps);

                var backGroup = control.FindControl<Border>("VideoBackGroup")!;
                var backBtn = control.FindControl<Button>("VideoBackButton")!;
                Assert.True(backGroup.IsVisible);

                vm.ZoomInCommand.Execute(null);
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
                Assert.False(vm.IsFitToWindow);

                // Back button returns to the 4x4 grid without closing previewer.
                Assert.NotNull(backBtn.Command);
                Assert.True(backBtn.Command!.CanExecute(backBtn.CommandParameter));
                backBtn.Command.Execute(backBtn.CommandParameter);
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
                Assert.False(vm.IsVideoFrameExpanded);
                Assert.True(vm.IsVideoGridVisible);
                Assert.Equal(0, closedCount);

                // Escape exits enlarged frame first, and only closes preview when already on tiles grid.
                vm.ContactSheetFrames[5].SelectCommand.Execute(null);
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
                Assert.True(vm.IsVideoFrameExpanded);

                vm.WindowEscapeCommand.Execute(null);
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
                Assert.False(vm.IsVideoFrameExpanded);
                Assert.Equal(0, closedCount);

                vm.WindowEscapeCommand.Execute(null);
                Assert.Equal(1, closedCount);
                return true;
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }
}
