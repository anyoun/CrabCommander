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
using System.IO;
using System.Reactive.Disposables;
using Avalonia.Controls;
using Avalonia.Threading;
using CrabCommander.Common;
using CrabCommander.Common.Preview;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Preview;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// Unit and headless Avalonia tests for multi-monitor geometry resolution, DPI scaling,
/// disconnected-display fallback, clamping, Wayland size-only persistence, normal-state tracking,
/// and SQLite geometry preservation.
/// </summary>
[Collection(HeadlessAvaloniaCollection.Name)]
public class WindowGeometryHelperTests : IDisposable
{
    private readonly HeadlessAvaloniaFixture _avalonia;
    private readonly string _tempDir;

    public WindowGeometryHelperTests(HeadlessAvaloniaFixture avalonia)
    {
        _avalonia = avalonia;
        _tempDir = Path.Combine(Path.GetTempPath(), $"CrabGeomTest.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (System.IO.Directory.Exists(_tempDir))
            {
                System.IO.Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public void FirstRun_CentersDefaultSizeOnOwnerMonitor_AndFallsBackToPrimary()
    {
        var primary = new ScreenDescriptor(new ScreenRect(0, 0, 1920, 1080), Scaling: 1.0, IsPrimary: true);
        var secondary = new ScreenDescriptor(new ScreenRect(1920, 0, 2560, 1440), Scaling: 1.0, IsPrimary: false);

        var onOwner = WindowGeometryHelper.ResolvePlacement(
            new SavedWindowGeometry(null, null, null, null),
            [primary, secondary],
            ownerScreen: secondary);

        Assert.False(onOwner.UseCenterScreenStartup);
        Assert.Equal(820, onOwner.Width);
        Assert.Equal(620, onOwner.Height);
        Assert.Equal(1920 + ((2560 - 820) / 2), onOwner.X);
        Assert.Equal((1440 - 620) / 2, onOwner.Y);

        var onPrimaryFallback = WindowGeometryHelper.ResolvePlacement(
            new SavedWindowGeometry(null, null, null, null),
            [primary, secondary],
            ownerScreen: null);

        Assert.Equal((1920 - 820) / 2, onPrimaryFallback.X);
        Assert.Equal((1080 - 620) / 2, onPrimaryFallback.Y);
    }

    [Fact]
    public void OversizedAnd5kDimensions_ClampCleanlyToTargetWorkingArea()
    {
        var laptop = new ScreenDescriptor(new ScreenRect(0, 0, 1280, 720), Scaling: 1.0, IsPrimary: true);
        var clampedToLaptop = WindowGeometryHelper.ResolvePlacement(
            new SavedWindowGeometry(50, 40, 1800, 1200),
            [laptop]);

        Assert.Equal(1280, clampedToLaptop.Width);
        Assert.Equal(720, clampedToLaptop.Height);
        Assert.Equal(50, clampedToLaptop.X);
        Assert.Equal(40, clampedToLaptop.Y);

        // Ensure dimensions > 4096 are NOT discarded on 5K/ultrawide displays.
        var ultrawide = new ScreenDescriptor(new ScreenRect(0, 0, 5120, 1440), Scaling: 1.0, IsPrimary: true);
        var onUltrawide = WindowGeometryHelper.ResolvePlacement(
            new SavedWindowGeometry(100, 50, 4500, 1300),
            [ultrawide]);

        Assert.Equal(4500, onUltrawide.Width);
        Assert.Equal(1300, onUltrawide.Height);
        Assert.Equal(100, onUltrawide.X);
        Assert.Equal(50, onUltrawide.Y);
    }

    [Fact]
    public void SecondaryMonitorWithNegativeCoordinates_IsPreserved()
    {
        var leftMonitor = new ScreenDescriptor(new ScreenRect(-1920, 0, 1920, 1080), Scaling: 1.0, IsPrimary: false);
        var primary = new ScreenDescriptor(new ScreenRect(0, 0, 1920, 1080), Scaling: 1.0, IsPrimary: true);

        var placement = WindowGeometryHelper.ResolvePlacement(
            new SavedWindowGeometry(-1500, 120, 900, 700),
            [leftMonitor, primary]);

        Assert.Equal(-1500, placement.X);
        Assert.Equal(120, placement.Y);
        Assert.Equal(900, placement.Width);
        Assert.Equal(700, placement.Height);
    }

    [Fact]
    public void MixedDpiScaling_ConvertsLogicalDipsToPhysicalPixelsForClamping()
    {
        // 3840x2160 physical @ 2.0x scaling = 1920x1080 logical DIPs
        var hidpi = new ScreenDescriptor(new ScreenRect(0, 0, 3840, 2160), Scaling: 2.0, IsPrimary: true);
        // 1920x1080 physical @ 1.5x scaling = 1280x720 logical DIPs on the right
        var scaledSecondary = new ScreenDescriptor(new ScreenRect(3840, 0, 1920, 1080), Scaling: 1.5, IsPrimary: false);

        var placement = WindowGeometryHelper.ResolvePlacement(
            new SavedWindowGeometry(3900, 100, 1500, 900),
            [hidpi, scaledSecondary]);

        Assert.Equal(1280, placement.Width);
        Assert.Equal(720, placement.Height);
        Assert.Equal(3900, placement.X);
        Assert.Equal(100, placement.Y);
    }

    [Fact]
    public void DisconnectedSecondaryMonitor_ClampsOntoNearestAttachedScreen()
    {
        var primary = new ScreenDescriptor(new ScreenRect(0, 0, 1920, 1080), Scaling: 1.0, IsPrimary: true);

        // Saved on a disconnected monitor to the right at (2600, 300).
        var placement = WindowGeometryHelper.ResolvePlacement(
            new SavedWindowGeometry(2600, 300, 900, 700),
            [primary]);

        Assert.Equal(900, placement.Width);
        Assert.Equal(700, placement.Height);
        Assert.Equal(1920 - 900, placement.X);
        Assert.Equal(300, placement.Y);
    }

    [Fact]
    public void PartiallyOffScreenTitleBar_ClampsToGuaranteeVisibleGrabArea()
    {
        var primary = new ScreenDescriptor(new ScreenRect(0, 0, 1920, 1080), Scaling: 1.0, IsPrimary: true);

        var aboveTop = WindowGeometryHelper.ResolvePlacement(
            new SavedWindowGeometry(200, -150, 800, 600),
            [primary]);
        Assert.Equal(0, aboveTop.Y);

        var farRight = WindowGeometryHelper.ResolvePlacement(
            new SavedWindowGeometry(1900, 100, 800, 600),
            [primary]);
        Assert.Equal(1920 - (int)WindowGeometryHelper.MinVisibleHorizontalOverlapDips, farRight.X);

        var farBottom = WindowGeometryHelper.ResolvePlacement(
            new SavedWindowGeometry(200, 1070, 800, 600),
            [primary]);
        Assert.Equal(1080 - (int)WindowGeometryHelper.MinVisibleTitleBarHeightDips, farBottom.Y);
    }

    [Fact]
    public void UndersizedAndNonFiniteValues_SanitizeSafely()
    {
        var primary = new ScreenDescriptor(new ScreenRect(0, 40, 1920, 1040), Scaling: 1.0, IsPrimary: true);

        var placement = WindowGeometryHelper.ResolvePlacement(
            new SavedWindowGeometry(double.NaN, double.PositiveInfinity, 100, double.NaN),
            [primary]);

        Assert.Equal(WindowGeometryHelper.MinWidth, placement.Width);
        Assert.Equal(WindowGeometryHelper.DefaultHeight, placement.Height);
        Assert.NotNull(placement.X);
        Assert.NotNull(placement.Y);
        Assert.InRange(placement.X!.Value, 0, 1920 - (int)WindowGeometryHelper.MinWidth);
        Assert.InRange(placement.Y!.Value, 40, 1080 - (int)WindowGeometryHelper.DefaultHeight);
    }

    [Fact]
    public void WaylandSession_RestoresSizeOnlyAndLeavesPositionCompositorManaged()
    {
        Assert.True(WindowGeometryHelper.IsWaylandSession(
            key => key switch
            {
                "WAYLAND_DISPLAY" => "wayland-0",
                "XDG_SESSION_TYPE" => "wayland",
                _ => null,
            },
            isLinux: true));
        Assert.False(WindowGeometryHelper.IsWaylandSession(
            key => key switch
            {
                "WAYLAND_DISPLAY" => "wayland-0",
                "XDG_SESSION_TYPE" => "x11",
                _ => null,
            },
            isLinux: true));
        Assert.False(WindowGeometryHelper.IsWaylandSession(_ => "wayland-0", isLinux: false));

        var primary = new ScreenDescriptor(new ScreenRect(0, 0, 1280, 720), Scaling: 1.0, IsPrimary: true);
        var placement = WindowGeometryHelper.ResolvePlacement(
            new SavedWindowGeometry(400, 200, 1400, 900),
            [primary],
            canRestorePosition: false);

        Assert.True(placement.UseCenterScreenStartup);
        Assert.Null(placement.X);
        Assert.Null(placement.Y);
        Assert.Equal(1280, placement.Width);
        Assert.Equal(720, placement.Height);
    }

    [Fact]
    public void WindowGeometryTracker_PreservesNormalBoundsAcrossMinimizeMaximizeAndWayland()
    {
        var saved = new SavedWindowGeometry(300, 150, 900, 650);
        var resolved = new ResolvedWindowPlacement(900, 650, 300, 150, UseCenterScreenStartup: false);
        var tracker = new WindowGeometryTracker(saved, resolved, canTrackPosition: true);

        // Before EnableTracking, initial WM jitter must not overwrite bounds.
        tracker.OnBoundsChanged(isNormalState: true, posX: 0, posY: 0, clientWidth: 100, clientHeight: 100);

        tracker.EnableTracking();
        tracker.OnBoundsChanged(isNormalState: true, posX: 420, posY: 210, clientWidth: 1050, clientHeight: 740);

        // Minimizing on Windows sends (-32000, -32000); maximizing fills screen. Both must be ignored.
        tracker.OnBoundsChanged(isNormalState: false, posX: -32000, posY: -32000, clientWidth: 160, clientHeight: 28);
        tracker.OnBoundsChanged(isNormalState: false, posX: 0, posY: 0, clientWidth: 1920, clientHeight: 1040);

        Assert.True(tracker.TryBuildGeometryToSave(
            isNormalState: false,
            currentPosX: -32000,
            currentPosY: -32000,
            currentClientWidth: 160,
            currentClientHeight: 28,
            out var x,
            out var y,
            out var w,
            out var h));

        Assert.Equal(420, x);
        Assert.Equal(210, y);
        Assert.Equal(1050, w);
        Assert.Equal(740, h);

        // On Wayland, tracker emits null coordinates so previously stored X/Y are preserved.
        var waylandTracker = new WindowGeometryTracker(
            saved,
            new ResolvedWindowPlacement(900, 650, null, null, UseCenterScreenStartup: true),
            canTrackPosition: false);
        waylandTracker.EnableTracking();
        waylandTracker.OnBoundsChanged(isNormalState: true, posX: 0, posY: 0, clientWidth: 980, clientHeight: 710);

        Assert.True(waylandTracker.TryBuildGeometryToSave(
            isNormalState: true,
            currentPosX: 0,
            currentPosY: 0,
            currentClientWidth: 980,
            currentClientHeight: 710,
            out var wx,
            out var wy,
            out var ww,
            out var wh));

        Assert.Null(wx);
        Assert.Null(wy);
        Assert.Equal(980, ww);
        Assert.Equal(710, wh);
    }

    [Fact]
    public void PreviewController_SaveWindowGeometry_PreservesCoordinatesWhenNull()
    {
        var dbPath = Path.Combine(_tempDir, "settings.db");
        var settingsService = new SettingsService(() =>
            new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options));
        settingsService.Load();
        settingsService.Current.PreviewWindowX = 320;
        settingsService.Current.PreviewWindowY = 180;
        settingsService.Current.PreviewWindowWidth = 820;
        settingsService.Current.PreviewWindowHeight = 620;
        settingsService.Save();

        var provider = new FakeFileProvider([]);
        using var mainVm = new MainViewModel(provider, Disposable.Empty, new DialogService(), settingsService, themeCatalog: null);
        mainVm.Preview.SaveWindowGeometry(null, null, 1120, 780);

        var reloaded = new SettingsService(() =>
            new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options));
        reloaded.Load();
        Assert.Equal(320, reloaded.Current.PreviewWindowX);
        Assert.Equal(180, reloaded.Current.PreviewWindowY);
        Assert.Equal(1120, reloaded.Current.PreviewWindowWidth);
        Assert.Equal(780, reloaded.Current.PreviewWindowHeight);
    }

    [Fact]
    public void PreviewWindow_ResizedAndMinimizedBeforeClose_SavesActualNormalClientSize()
    {
        _avalonia.OnUiThread(() =>
        {
            double? savedX = null;
            double? savedY = null;
            double? savedW = null;
            double? savedH = null;

            using var controller = new PreviewController(
                () => new FakeFileProvider([]),
                () => throw new NotSupportedException(),
                () => throw new NotSupportedException(),
                () => throw new NotSupportedException(),
                () => false,
                new ShellFileOpener());

            var window = new PreviewWindow
            {
                DataContext = controller.ViewModel,
            };
            window.ConfigureGeometry(
                (120, 80, 860, 640),
                (x, y, w, h) =>
                {
                    savedX = x;
                    savedY = y;
                    savedW = w;
                    savedH = h;
                },
                canRestorePositionOverride: true);

            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();

                // Simulate resizing via OS frame / ClientSize update (leaving styled Width/Height or updating layout).
                window.Width = 1040;
                window.Height = 760;
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
                Dispatcher.UIThread.RunJobs();

                // Minimize before closing — must NOT overwrite the 1040x760 normal size.
                window.WindowState = WindowState.Minimized;
                Dispatcher.UIThread.RunJobs();

                window.Close();
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(1040, savedW);
                Assert.Equal(760, savedH);
                Assert.NotNull(savedX);
                Assert.NotNull(savedY);
                return true;
            }
            finally
            {
                if (window.IsVisible)
                {
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            }
        });
    }

    [Fact]
    public void WindowGeometryTracker_TracksMaximizedStateAcrossMinimizeAndRestore()
    {
        var saved = new SavedWindowGeometry(100, 80, 1100, 720, IsMaximized: false);
        var resolved = new ResolvedWindowPlacement(1100, 720, 100, 80, UseCenterScreenStartup: false);
        var tracker = new WindowGeometryTracker(saved, resolved, canTrackPosition: true);
        tracker.EnableTracking();

        // Normal resize -> maximize -> minimize -> close: preserves normal bounds AND IsMaximized=true.
        tracker.OnStateAndBoundsChanged(isNormalState: true, isMaximized: false, isMinimized: false, posX: 140, posY: 95, clientWidth: 1240, clientHeight: 820);
        tracker.OnStateAndBoundsChanged(isNormalState: false, isMaximized: true, isMinimized: false, posX: 0, posY: 0, clientWidth: 1920, clientHeight: 1080);
        tracker.OnStateAndBoundsChanged(isNormalState: false, isMaximized: false, isMinimized: true, posX: -32000, posY: -32000, clientWidth: 160, clientHeight: 28);

        Assert.True(tracker.TryBuildGeometryToSave(
            isNormalState: false,
            isMaximized: false,
            isMinimized: true,
            currentPosX: -32000,
            currentPosY: -32000,
            currentClientWidth: 160,
            currentClientHeight: 28,
            out var x,
            out var y,
            out var w,
            out var h,
            out var maxWhenMinimized));

        Assert.Equal(140, x);
        Assert.Equal(95, y);
        Assert.Equal(1240, w);
        Assert.Equal(820, h);
        Assert.True(maxWhenMinimized);

        // Unmaximize back to Normal -> IsMaximized becomes false while keeping normal bounds.
        tracker.OnStateAndBoundsChanged(isNormalState: true, isMaximized: false, isMinimized: false, posX: 160, posY: 110, clientWidth: 1180, clientHeight: 790);
        Assert.True(tracker.TryBuildGeometryToSave(
            isNormalState: true,
            isMaximized: false,
            isMinimized: false,
            currentPosX: 160,
            currentPosY: 110,
            currentClientWidth: 1180,
            currentClientHeight: 790,
            out x,
            out y,
            out w,
            out h,
            out var maxAfterRestore));

        Assert.Equal(160, x);
        Assert.Equal(110, y);
        Assert.Equal(1180, w);
        Assert.Equal(790, h);
        Assert.False(maxAfterRestore);
    }

    [Fact]
    public void MainViewModel_SaveMainWindowGeometry_PersistsMaximizedAndPreservesNullCoordinates()
    {
        var dbPath = Path.Combine(_tempDir, "main-settings.db");
        var settingsService = new SettingsService(() =>
            new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options));
        settingsService.Load();

        var provider = new FakeFileProvider([]);
        using var mainVm = new MainViewModel(provider, Disposable.Empty, new DialogService(), settingsService, themeCatalog: null);
        mainVm.SaveMainWindowGeometry(240, 120, 1280, 840, isMaximized: true);

        // Saving null coordinates (e.g., Wayland) preserves previously persisted X/Y.
        mainVm.SaveMainWindowGeometry(null, null, 1340, 860, isMaximized: false);

        var reloaded = new SettingsService(() =>
            new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options));
        reloaded.Load();
        Assert.Equal(240, reloaded.Current.MainWindowX);
        Assert.Equal(120, reloaded.Current.MainWindowY);
        Assert.Equal(1340, reloaded.Current.MainWindowWidth);
        Assert.Equal(860, reloaded.Current.MainWindowHeight);
        Assert.False(reloaded.Current.MainWindowMaximized);
    }

    [Fact]
    public void MainView_PersistsNormalBoundsAndMaximizedStateAcrossSessions()
    {
        var dbPath = Path.Combine(_tempDir, "mainview-lifecycle.db");
        SettingsService CreateSvc() => new(() =>
            new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options));

        // Session 1: resize MainView, maximize it, and close -> saves normal ClientSize + IsMaximized = true.
        _avalonia.OnUiThread(() =>
        {
            var svc = CreateSvc();
            svc.Load();
            using var vm = new MainViewModel(new FakeFileProvider([]), Disposable.Empty, new DialogService(), svc, themeCatalog: null);
            var view = new MainView
            {
                MainWindowCanRestorePositionOverride = true,
                DataContext = vm,
            };

            try
            {
                view.Show();
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
                Dispatcher.UIThread.RunJobs();

                view.Width = 1060;
                view.Height = 710;
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
                Dispatcher.UIThread.RunJobs();

                view.WindowState = WindowState.Maximized;
                Dispatcher.UIThread.RunJobs();

                view.Close();
                Dispatcher.UIThread.RunJobs();
                return true;
            }
            finally
            {
                if (view.IsVisible)
                {
                    view.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            }
        });

        var checkAfterClose = CreateSvc();
        checkAfterClose.Load();
        Assert.Equal(1060, checkAfterClose.Current.MainWindowWidth);
        Assert.Equal(710, checkAfterClose.Current.MainWindowHeight);
        Assert.True(checkAfterClose.Current.MainWindowMaximized);

        // Session 2: new MainView restores saved normal bounds and re-enters Maximized, then unmaximizes and closes.
        _avalonia.OnUiThread(() =>
        {
            var svc = CreateSvc();
            svc.Load();
            using var vm = new MainViewModel(new FakeFileProvider([]), Disposable.Empty, new DialogService(), svc, themeCatalog: null);
            var view = new MainView
            {
                MainWindowCanRestorePositionOverride = true,
                DataContext = vm,
            };

            try
            {
                view.Show();
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(WindowState.Maximized, view.WindowState);

                // Unmaximize back to Normal -> normal dimensions should still reflect 1060x710 (or clamped screen bounds).
                view.WindowState = WindowState.Normal;
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
                Dispatcher.UIThread.RunJobs();
                Assert.True(view.Width >= WindowGeometryHelper.MinWidth);
                Assert.True(view.Height >= WindowGeometryHelper.MinHeight);

                view.Close();
                Dispatcher.UIThread.RunJobs();
                return true;
            }
            finally
            {
                if (view.IsVisible)
                {
                    view.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            }
        });

        var checkAfterUnmax = CreateSvc();
        checkAfterUnmax.Load();
        Assert.False(checkAfterUnmax.Current.MainWindowMaximized);
    }
}
