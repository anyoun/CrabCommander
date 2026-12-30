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
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.UI.Themes;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Xunit;

namespace CrabCommander.Tests;

[Collection(HeadlessAvaloniaCollection.Name)]
public class LoadingDialogViewTests
{
    private readonly HeadlessAvaloniaFixture _avalonia;

    public LoadingDialogViewTests(HeadlessAvaloniaFixture avalonia) => _avalonia = avalonia;

    private static LoadingDialogViewModel CreatePopulatedVm()
    {
        var vm = new LoadingDialogViewModel(
            "Starting Local Server",
            "Starting local server...",
            [
                ("launch-server", "Start local server process", "Generating ephemeral mTLS keys & launching Server.Grpc"),
                ("wait-ready", "Wait for secure local socket", "Waiting for UDS listener to bind"),
                ("connect-client", "Establish encrypted connection", "Verifying mTLS heartbeat"),
            ]);
        vm.CompleteStep("launch-server", "PID 4210 launched");
        vm.StartStep("wait-ready", "Binding unix domain socket...");
        return vm;
    }

    [Fact]
    public void AnimationStage_Has16By9AspectRatio_AndAllControlsFitInsideWindow()
    {
        var (stageWidth, stageHeight, cancelBottom, clientHeight, labels) = _avalonia.OnUiThread(() =>
        {
            using var vm = CreatePopulatedVm();
            var view = new LoadingDialogView { DataContext = vm };
            view.Show();
            Dispatcher.UIThread.RunJobs();

            var stage = view.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "AnimationStage");
            var cancel = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "CancelButton");
            var cancelTopLeft = cancel.TranslatePoint(new Point(0, 0), view) ?? new Point(0, 0);
            var stepTexts = view.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();

            var result = (
                stage.Bounds.Width,
                stage.Bounds.Height,
                cancelTopLeft.Y + cancel.Bounds.Height,
                view.ClientSize.Height,
                stepTexts);

            view.Close();
            return result;
        });

        Assert.True(stageWidth > 0 && stageHeight > 0, "16:9 stage was not measured.");
        var aspect = stageWidth / stageHeight;
        Assert.InRange(aspect, (16.0 / 9.0) - 0.02, (16.0 / 9.0) + 0.02);
        Assert.True(cancelBottom <= clientHeight, $"Cancel button ends at {cancelBottom} outside window height {clientHeight}");
        Assert.Contains("Start local server process", labels);
        Assert.Contains("Wait for secure local socket", labels);
        Assert.Contains("Establish encrypted connection", labels);
    }

    [Fact]
    public void ClickingCancelButton_CancelsTokenAndShowsCancellingStatus()
    {
        var (isCancelled, canCancel, tokenCancelled, note) = _avalonia.OnUiThread(() =>
        {
            using var vm = CreatePopulatedVm();
            var view = new LoadingDialogView { DataContext = vm };
            view.Show();
            Dispatcher.UIThread.RunJobs();

            var cancel = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "CancelButton");
            var topLeft = cancel.TranslatePoint(new Point(0, 0), view)
                ?? throw new InvalidOperationException("Cancel button is not attached.");
            var center = new Point(topLeft.X + cancel.Bounds.Width / 2, topLeft.Y + cancel.Bounds.Height / 2);
            view.MouseDown(center, Avalonia.Input.MouseButton.Left);
            view.MouseUp(center, Avalonia.Input.MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            var outcome = (vm.IsCancelled, vm.CanCancel, vm.CancellationToken.IsCancellationRequested, vm.StatusNote);
            view.Close();
            return outcome;
        });

        Assert.True(isCancelled);
        Assert.False(canCancel);
        Assert.True(tokenCancelled);
        Assert.Equal("Cancelling...", note);
    }

    [Fact]
    public void ClosingDialogWhileRunning_CancelsOperation()
    {
        var (cancelledOnClose, tokenCancelled) = _avalonia.OnUiThread(() =>
        {
            using var vm = CreatePopulatedVm();
            var view = new LoadingDialogView { DataContext = vm };
            view.Show();
            Dispatcher.UIThread.RunJobs();

            view.Close();
            Dispatcher.UIThread.RunJobs();
            return (vm.IsCancelled, vm.CancellationToken.IsCancellationRequested);
        });

        Assert.True(cancelledOnClose);
        Assert.True(tokenCancelled);
    }

    [Fact]
    public void OpeningAlreadyFinishedDialog_ClosesWithoutCancelling()
    {
        var (isCancelled, isVisibleAfterOpen) = _avalonia.OnUiThread(() =>
        {
            using var vm = CreatePopulatedVm();
            vm.CompleteStep("wait-ready");
            vm.CompleteStep("connect-client");
            vm.Finish(succeeded: true);

            var view = new LoadingDialogView { DataContext = vm };
            view.Show();
            Dispatcher.UIThread.RunJobs();

            return (vm.IsCancelled, view.IsVisible);
        });

        Assert.False(isCancelled);
        Assert.False(isVisibleAfterOpen);
    }

    [Fact]
    public void LoadingDialog_RendersSkiaScreenshotWithAnimationStageAndSteps()
    {
        var shot = _avalonia.OnUiThread(() =>
        {
            using var vm = CreatePopulatedVm();
            var view = new LoadingDialogView { DataContext = vm };
            view.Show();
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(50);
            Dispatcher.UIThread.RunJobs();

            var captured = MainUiScreenshotTests.CaptureWindow(view, "loading-dialog-preview");
            view.Close();
            return captured;
        });

        Assert.True(shot.Width >= 460);
        Assert.True(shot.Height >= 360);
        // The top 16:9 stage should contain both dark navy background and non-uniform graphics (crab + halo).
        var stageRegion = new Rect(16, 16, 448, 252);
        var distinct = 0;
        var baseline = shot.GetPixel(24, 24);
        for (var y = (int)stageRegion.Y + 40; y < (int)stageRegion.Bottom - 40; y += 8)
        {
            for (var x = (int)stageRegion.X + 120; x < (int)stageRegion.Right - 120; x += 8)
            {
                var p = shot.GetPixel(x, y);
                if (Math.Abs(p.R - baseline.R) + Math.Abs(p.G - baseline.G) + Math.Abs(p.B - baseline.B) > 25)
                {
                    distinct++;
                }
            }
        }

        Assert.True(distinct > 10, $"Expected visible placeholder graphic inside 16:9 stage in {shot.SavedPath}");
    }

    [Fact]
    public void LoadingDialog_FollowsProvidedFileViewTheme_LightAndSolarized()
    {
        var (lightVariant, lightBgPixel, lightStagePixel, darkVariant, darkBgPixel, darkStagePixel) = _avalonia.OnUiThread(() =>
        {
            using var lightVm = CreateThemedVm(FileViewTheme.Light);
            var lightView = new LoadingDialogView { DataContext = lightVm };
            lightView.Show();
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(50);
            var lightShot = MainUiScreenshotTests.CaptureWindow(lightView, "loading-dialog-light");
            var lVariant = lightView.RequestedThemeVariant;
            var lBg = lightShot.GetPixel(6, 6);
            var lStage = lightShot.GetPixel(30, 30);
            lightView.Close();

            using var darkVm = CreateThemedVm(FileViewTheme.Solarized);
            var darkView = new LoadingDialogView { DataContext = darkVm };
            darkView.Show();
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(50);
            var darkShot = MainUiScreenshotTests.CaptureWindow(darkView, "loading-dialog-solarized");
            var dVariant = darkView.RequestedThemeVariant;
            var dBg = darkShot.GetPixel(6, 6);
            var dStage = darkShot.GetPixel(30, 30);
            darkView.Close();

            return (lVariant, lBg, lStage, dVariant, dBg, dStage);
        });

        Assert.Equal(ThemeVariant.Light, lightVariant);
        Assert.Equal(ThemeVariant.Dark, darkVariant);

        AssertColorNear(Color.Parse(FileViewTheme.Light.ActiveBackground), lightBgPixel);
        AssertColorNear(Color.Parse(FileViewTheme.Solarized.ActiveBackground), darkBgPixel);

        // Stage pixels should mirror theme polarity (bright surface for Light, deep teal for Solarized).
        Assert.True(lightStagePixel.R > 160 && lightStagePixel.G > 160 && lightStagePixel.B > 160,
            $"Expected light 16:9 stage pixel, got {lightStagePixel}");
        Assert.True(darkStagePixel.R < 30 && darkStagePixel.B > darkStagePixel.R,
            $"Expected Solarized dark-teal 16:9 stage pixel, got {darkStagePixel}");
    }

    [Fact]
    public void CrabAssemblyAnimation_MovesCrabAndAssemblesDualPaneAcrossKeyframes()
    {
        var (paneDiffEarlyMid, paneDiffMidLate, crabDiffEarlyMid, crabDiffMidLate) = _avalonia.OnUiThread(() =>
        {
            using var lightVm = CreateThemedVm(FileViewTheme.Light);
            var lightView = new LoadingDialogView { DataContext = lightVm };
            lightView.Show();
            Dispatcher.UIThread.RunJobs();
            var anim = lightView.GetVisualDescendants().OfType<CrabAssemblyAnimationControl>().Single();
            anim.FixedTimeSeconds = 0.4;
            var shot04 = MainUiScreenshotTests.CaptureWindow(lightView, "loading-anim-t04-light");

            anim.FixedTimeSeconds = 1.5;
            var shot15 = MainUiScreenshotTests.CaptureWindow(lightView, "loading-anim-t15-light");

            anim.FixedTimeSeconds = 2.7;
            var shot27 = MainUiScreenshotTests.CaptureWindow(lightView, "loading-anim-t27-light");
            lightView.Close();

            using var darkVm = CreateThemedVm(FileViewTheme.Solarized);
            var darkView = new LoadingDialogView { DataContext = darkVm };
            darkView.Show();
            Dispatcher.UIThread.RunJobs();
            var darkAnim = darkView.GetVisualDescendants().OfType<CrabAssemblyAnimationControl>().Single();
            darkAnim.FixedTimeSeconds = 2.85;
            _ = MainUiScreenshotTests.CaptureWindow(darkView, "loading-anim-t29-solarized");
            darkView.Close();

            var upperPaneRect = new Rect(84, 34, 312, 165);
            var lowerCrabTrack = new Rect(60, 196, 360, 62);
            return (
                CountChangedPixels(shot04, shot15, upperPaneRect),
                CountChangedPixels(shot15, shot27, upperPaneRect),
                CountChangedPixels(shot04, shot15, lowerCrabTrack),
                CountChangedPixels(shot15, shot27, lowerCrabTrack));
        });

        Assert.True(paneDiffEarlyMid > 50, $"Expected left/right pane rows to assemble between 0.4s and 1.5s (changed={paneDiffEarlyMid}).");
        Assert.True(paneDiffMidLate > 50, $"Expected right pane & F-key strip to finish assembling between 1.5s and 2.7s (changed={paneDiffMidLate}).");
        Assert.True(crabDiffEarlyMid > 50, $"Expected crab position to change between 0.4s and 1.5s (changed={crabDiffEarlyMid}).");
        Assert.True(crabDiffMidLate > 50, $"Expected crab position to change between 1.5s and 2.7s (changed={crabDiffMidLate}).");
    }

    private static int CountChangedPixels(
        MainUiScreenshotTests.CapturedScreenshot a,
        MainUiScreenshotTests.CapturedScreenshot b,
        Rect region)
    {
        var changed = 0;
        var x0 = Math.Max(0, (int)region.X);
        var y0 = Math.Max(0, (int)region.Y);
        var x1 = Math.Min(Math.Min(a.Width, b.Width), (int)region.Right);
        var y1 = Math.Min(Math.Min(a.Height, b.Height), (int)region.Bottom);
        for (var y = y0; y < y1; y += 3)
        {
            for (var x = x0; x < x1; x += 3)
            {
                var pa = a.GetPixel(x, y);
                var pb = b.GetPixel(x, y);
                if (Math.Abs(pa.R - pb.R) + Math.Abs(pa.G - pb.G) + Math.Abs(pa.B - pb.B) > 20)
                {
                    changed++;
                }
            }
        }

        return changed;
    }

    private static LoadingDialogViewModel CreateThemedVm(FileViewTheme theme)
    {
        var vm = new LoadingDialogViewModel(
            "Starting Local Server",
            "Starting local server...",
            [
                ("launch-server", "Start local server process", "Launching Server.Grpc"),
                ("wait-ready", "Wait for secure local socket", "Waiting for UDS listener"),
                ("connect-client", "Establish encrypted connection", "Verifying mTLS heartbeat"),
            ],
            theme);
        vm.CompleteStep("launch-server", "Done");
        vm.StartStep("wait-ready");
        return vm;
    }

    private static void AssertColorNear(Color expected, Color actual, int tolerance = 12)
    {
        Assert.InRange(Math.Abs(expected.R - actual.R), 0, tolerance);
        Assert.InRange(Math.Abs(expected.G - actual.G), 0, tolerance);
        Assert.InRange(Math.Abs(expected.B - actual.B), 0, tolerance);
    }
}
