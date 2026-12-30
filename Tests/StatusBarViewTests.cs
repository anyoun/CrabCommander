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
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.Common.Security;
using CrabCommander.Common.Server;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Themes;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Google.Protobuf.WellKnownTypes;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// Headless Avalonia UI and Skia rendering tests for the persistent bottom status bar,
/// active-pane top accent rail, theme-styled F-key button bar, and WCAG AA contrast across themes.
/// </summary>
[Collection(HeadlessAvaloniaCollection.Name)]
public class StatusBarViewTests : IDisposable
{
    private readonly HeadlessAvaloniaFixture _avalonia;
    private readonly string _root;

    public StatusBarViewTests(HeadlessAvaloniaFixture avalonia)
    {
        _avalonia = avalonia;
        _root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"CrabCommander.StatusBarUi.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static ThemeCatalog ShippedThemes =>
        new(System.IO.Path.Combine(AppContext.BaseDirectory, "themes"), userDirectory: null);

    private SettingsService CreateSettings(bool slowLink = false, string themeName = "dark")
    {
        var dbPath = System.IO.Path.Combine(_root, $"settings_{Guid.NewGuid():N}.db");
        var settings = new SettingsService(() => new SettingsDbContext(
            new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options));
        settings.Load();
        settings.Current.SlowLinkMode = slowLink;
        settings.Current.ThemeName = themeName;
        settings.Save();
        return settings;
    }

    private static FakeFileProvider CreatePopulatedProvider(
        long totalBytes = 500L * 1024 * 1024 * 1024,
        long freeBytes = 142L * 1024 * 1024 * 1024)
    {
        var now = Timestamp.FromDateTime(new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc));
        var entries = new[]
        {
            new FileOrDirectory { Name = "configs", FullPath = "/srv/configs", LastWriteTime = now, Directory = new CrabCommander.Directory() },
            new FileOrDirectory { Name = "logs", FullPath = "/srv/logs", LastWriteTime = now, Directory = new CrabCommander.Directory() },
            new FileOrDirectory { Name = "backups", FullPath = "/srv/backups", LastWriteTime = now, Directory = new CrabCommander.Directory() },
            new FileOrDirectory { Name = "nginx.conf", FullPath = "/srv/nginx.conf", LastWriteTime = now, File = new PlainFile { SizeBytes = 12_400 } },
            new FileOrDirectory { Name = "sshd.conf", FullPath = "/srv/sshd.conf", LastWriteTime = now, File = new PlainFile { SizeBytes = 6_200 } },
            new FileOrDirectory { Name = "release-v2.4.tar.zst", FullPath = "/srv/release-v2.4.tar.zst", LastWriteTime = now, File = new PlainFile { SizeBytes = 104_500_000 } },
            new FileOrDirectory { Name = "backup-2026.sql", FullPath = "/srv/backup-2026.sql", LastWriteTime = now, File = new PlainFile { SizeBytes = 42_600_000 } },
        };

        return new VolumeTestFileProvider(entries, new VolumeSpaceInfo("/srv", totalBytes, freeBytes));
    }

    private static void DrainUi()
    {
        Dispatcher.UIThread.RunJobs();
        Dispatcher.UIThread.RunJobs();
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

    private static T FindNamed<T>(Visual root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    private static Rect BoundsInWindow(Visual control, Window window)
    {
        var topLeft = control.TranslatePoint(new Point(0, 0), window)
            ?? throw new InvalidOperationException($"Control '{control.Name}' has no position in window.");
        return new Rect(topLeft, control.Bounds.Size);
    }

    private static void SaveScreenshot(Window window, string fileName)
    {
        var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        var dir = System.IO.Path.Combine(AppContext.BaseDirectory, "screenshots", "status-bar");
        System.IO.Directory.CreateDirectory(dir);
        frame!.Save(System.IO.Path.Combine(dir, $"{fileName}.png"), new PngBitmapEncoderOptions());
    }

    [Fact]
    public void Status_bar_is_fixed_height_above_fkey_bar_and_does_not_shift_pane_bounds_across_states()
    {
        _avalonia.OnUiThread(() =>
        {
            var provider = CreatePopulatedProvider();
            var settings = CreateSettings(slowLink: false, themeName: "dark");
            var crypto = ConnectionCryptoSnapshot.Create(
                isRemote: false,
                new TlsNegotiatedCryptoInfo("TCP", "TLS 1.3", "TLS_AES_256_GCM_SHA384",
                    EphemeralCertificateAlgorithm.MlDsa65, "SHA-256", "X25519MLKEM768", true, true, true));

            using var vm = new MainViewModel(
                provider,
                new StubCryptoHandle(crypto),
                new DialogService(),
                settings,
                ShippedThemes,
                serverKey: ServerScopeKey.Local);

            var view = new MainView { DataContext = vm, Width = 1080, Height = 580 };
            view.Show();

            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading
                && vm.Left.Files.Count > 0 && vm.Right.Files.Count > 0
                && vm.StatusBar.HasVolumeSpace);
            DrainUi();

            var leftPane = FindNamed<PaneView>(view, "LeftPane");
            var rightPane = FindNamed<PaneView>(view, "RightPane");
            var statusBar = FindNamed<Border>(view, "StatusBarBorder");
            var fkeyBar = FindNamed<Border>(view, "FunctionKeyBarBorder");
            var leftRail = FindNamed<Border>(view, "LeftPaneAccentRail");
            var rightRail = FindNamed<Border>(view, "RightPaneAccentRail");

            var leftFiles = leftPane.GetVisualDescendants().OfType<CustomFilesView>().Single();
            var rightFiles = rightPane.GetVisualDescendants().OfType<CustomFilesView>().Single();
            leftFiles.Focus();
            DrainUi();

            var initialLeftPaneRect = BoundsInWindow(leftPane, view);
            var initialStatusRect = BoundsInWindow(statusBar, view);
            var initialFKeyRect = BoundsInWindow(fkeyBar, view);

            Assert.Equal(30.0, initialStatusRect.Height, precision: 1);
            Assert.True(initialStatusRect.Bottom <= initialFKeyRect.Top + 0.5);
            Assert.True(initialLeftPaneRect.Bottom <= initialStatusRect.Top + 0.5);
            Assert.True(leftRail.IsVisible);
            Assert.False(rightRail.IsVisible);

            // Switch focus to RightPane -> top accent rail moves right.
            rightFiles.Focus();
            DrainUi();
            Assert.False(leftRail.IsVisible);
            Assert.True(rightRail.IsVisible);

            // Return focus to LeftPane, mark items with Space, then type filter -> pane bounds stay identical.
            leftFiles.Focus();
            DrainUi();
            view.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            view.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            DrainUi();

            var selectionText = FindNamed<TextBlock>(view, "StatusBarSelectionText").Text;
            Assert.Contains("1 of 7 selected", selectionText);
            Assert.Equal(initialLeftPaneRect.Height, BoundsInWindow(leftPane, view).Height, precision: 1);

            view.KeyTextInput(".conf");
            DrainUi();

            var filterPill = FindNamed<Button>(view, "StatusBarFilterPill");
            Assert.True(filterPill.IsVisible);
            Assert.Equal("(2/7)", vm.StatusBar.FilterCountText);
            Assert.Contains("2 of 7", FindNamed<TextBlock>(view, "StatusBarSelectionText").Text);
            Assert.Equal(initialLeftPaneRect.Height, BoundsInWindow(leftPane, view).Height, precision: 1);

            // Click the Filter pill -> clears filter and restores focus to LeftPane list.
            var filterCenter = BoundsInWindow(filterPill, view).Center;
            view.MouseDown(filterCenter, MouseButton.Left);
            view.MouseUp(filterCenter, MouseButton.Left);
            DrainUi();

            Assert.False(vm.Left.HasFilter);
            Assert.False(filterPill.IsVisible);
            Assert.True(leftFiles.IsFocused);
            Assert.Equal(initialLeftPaneRect.Height, BoundsInWindow(leftPane, view).Height, precision: 1);

            // Verify shield sits to the LEFT of the dot/server label, and PQC text stays quiet/hidden.
            var cryptoButton = FindNamed<Button>(view, "StatusBarCryptoButton");
            var connInfo = FindNamed<Button>(view, "StatusBarConnectionInfo");
            var cryptoText = FindNamed<TextBlock>(view, "StatusBarCryptoText");
            Assert.True(cryptoButton.IsVisible);
            Assert.False(cryptoText.IsVisible);
            Assert.Same(vm.StatusBar.ShowConnectionSecurityCommand, connInfo.Command);
            Assert.True(BoundsInWindow(cryptoButton, view).Right <= BoundsInWindow(connInfo, view).Left + 1.0);

            // Verify hard-drive glyph, free space text, and subtle fill-behind pill gauge.
            var volumeIcon = FindNamed<TextBlock>(view, "StatusBarVolumeIcon");
            var volumeText = FindNamed<TextBlock>(view, "StatusBarVolumeText");
            var volumePill = FindNamed<Border>(view, "StatusBarVolumePillFrame");
            var volumeGauge = FindNamed<ProgressBar>(view, "StatusBarVolumeGauge");
            Assert.Equal(UiIcons.HardDrive, volumeIcon.Text);
            Assert.StartsWith("Free:", volumeText.Text);
            Assert.InRange(volumeGauge.Value, 70.0, 73.0);
            Assert.True(BoundsInWindow(volumeGauge, view).Width >= BoundsInWindow(volumePill, view).Width - 3.0);

            SaveScreenshot(view, "dark-idle");
            view.Close();
            return true;
        });
    }

    [Fact]
    public void Styled_fkey_bar_and_status_bar_maintain_aa_contrast_across_shipped_themes_and_render_screenshots()
    {
        var themeNames = ShippedThemes.Names.ToList();
        Assert.Equal(11, themeNames.Count);
        var screenshotThemes = new HashSet<string>(StringComparer.Ordinal)
        {
            "dark",
            "light",
            "catppuccin-mocha",
            "high-contrast",
        };

        _avalonia.OnUiThread(() =>
        {
            var cryptoSsh = ConnectionCryptoSnapshot.Create(
                isRemote: true,
                new TlsNegotiatedCryptoInfo("TCP", "TLS 1.3", "TLS_AES_256_GCM_SHA384",
                    EphemeralCertificateAlgorithm.MlDsa65, "SHA-256", "X25519MLKEM768", true, true, true),
                new SshNegotiatedCryptoInfo("sntrup761x25519-sha512@openssh.com", "ssh-ed25519", "chacha20-poly1305@openssh.com", "chacha20-poly1305@openssh.com", null, null));

            var provider = CreatePopulatedProvider(
                totalBytes: 500L * 1024 * 1024 * 1024,
                freeBytes: 19L * 1024 * 1024 * 1024); // >96% used -> critical red HD gauge

            var settings = CreateSettings(slowLink: true, themeName: "dark");
            using var vm = new MainViewModel(
                provider,
                new StubCryptoHandle(cryptoSsh),
                new DialogService(),
                settings,
                ShippedThemes,
                serverKey: ServerScopeKey.ForRemote("prod-01.internal", 22, "deploy"));

            var view = new MainView { DataContext = vm, Width = 1120, Height = 600 };
            view.Show();

            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading
                && vm.Left.Files.Count > 0 && vm.StatusBar.HasVolumeSpace);
            DrainUi();

            var leftFiles = FindNamed<PaneView>(view, "LeftPane").GetVisualDescendants().OfType<CustomFilesView>().Single();
            leftFiles.Focus();
            DrainUi();

            // Apply filter so screenshot displays active filter pill, Slow link pill, SSH + quiet PQC, bullet separator, and critical HD gauge.
            view.KeyTextInput(".conf");
            DrainUi();

            foreach (var themeName in themeNames)
            {
                vm.Themes.Preview(themeName);
                DrainUi();

                var statusBar = FindNamed<Border>(view, "StatusBarBorder");
                var fkeyBar = FindNamed<Border>(view, "FunctionKeyBarBorder");
                var fkeyButtons = fkeyBar.GetVisualDescendants().OfType<Button>().ToList();
                Assert.Equal(8, fkeyButtons.Count);

                var statusBg = ((ISolidColorBrush)view.Resources["StatusBarBackgroundBrush"]!).Color;
                var statusHoverBg = ((ISolidColorBrush)view.Resources["StatusBarHoverBackgroundBrush"]!).Color;
                var statusFg = ((ISolidColorBrush)view.Resources["StatusBarForegroundBrush"]!).Color;
                var activeRail = ((ISolidColorBrush)view.Resources["StatusBarActiveRailBrush"]!).Color;
                var amberBrush = ((ISolidColorBrush)view.Resources["StatusBarAmberBrush"]!).Color;
                var redBrush = ((ISolidColorBrush)view.Resources["StatusBarRedBrush"]!).Color;

                var accentPillBg = ((ISolidColorBrush)view.Resources["StatusBarAccentPillBackgroundBrush"]!).Color;
                var accentPillHoverBg = ((ISolidColorBrush)view.Resources["StatusBarAccentPillHoverBackgroundBrush"]!).Color;
                var accentPillFg = ((ISolidColorBrush)view.Resources["StatusBarAccentPillForegroundBrush"]!).Color;

                var amberPillBg = ((ISolidColorBrush)view.Resources["StatusBarAmberPillBackgroundBrush"]!).Color;
                var amberPillHoverBg = ((ISolidColorBrush)view.Resources["StatusBarAmberPillHoverBackgroundBrush"]!).Color;
                var amberPillFg = ((ISolidColorBrush)view.Resources["StatusBarAmberPillForegroundBrush"]!).Color;

                var volNormalFg = ((ISolidColorBrush)view.Resources["StatusBarVolumeForegroundBrush"]!).Color;
                var volNormalIconFg = ((ISolidColorBrush)view.Resources["StatusBarVolumeIconForegroundBrush"]!).Color;
                var volWarnFg = ((ISolidColorBrush)view.Resources["StatusBarVolumeWarningForegroundBrush"]!).Color;
                var volCritFg = ((ISolidColorBrush)view.Resources["StatusBarVolumeCriticalForegroundBrush"]!).Color;

                var fkeyBg = ((ISolidColorBrush)view.Resources["FKeyButtonBackgroundBrush"]!).Color;
                var fkeyHoverBg = ((ISolidColorBrush)view.Resources["FKeyButtonHoverBackgroundBrush"]!).Color;
                var fkeyPressedBg = ((ISolidColorBrush)view.Resources["FKeyButtonPressedBackgroundBrush"]!).Color;
                var fkeyFg = ((ISolidColorBrush)view.Resources["FKeyButtonForegroundBrush"]!).Color;
                var fkeyDisabledBg = ((ISolidColorBrush)view.Resources["FKeyButtonDisabledBackgroundBrush"]!).Color;
                var fkeyDisabledFg = ((ISolidColorBrush)view.Resources["FKeyButtonDisabledForegroundBrush"]!).Color;

                Assert.True(ThemeColorHelper.ContrastRatio(statusFg, statusBg) >= 4.5,
                    $"Status bar contrast failed for {themeName}");
                Assert.True(ThemeColorHelper.ContrastRatio(statusFg, statusHoverBg) >= 4.5,
                    $"Status bar hover contrast failed for {themeName}");

                Assert.True(ThemeColorHelper.ContrastRatio(accentPillFg, accentPillBg) >= 4.5,
                    $"Accent pill contrast failed for {themeName}");
                Assert.True(ThemeColorHelper.ContrastRatio(accentPillFg, accentPillHoverBg) >= 4.5,
                    $"Accent pill hover contrast failed for {themeName}");

                Assert.True(ThemeColorHelper.ContrastRatio(amberPillFg, amberPillBg) >= 4.5,
                    $"Amber pill contrast failed for {themeName}");
                Assert.True(ThemeColorHelper.ContrastRatio(amberPillFg, amberPillHoverBg) >= 4.5,
                    $"Amber pill hover contrast failed for {themeName}");

                var normalFillBg = ThemeColorHelper.Blend(statusBg, activeRail, 0.22);
                var normalHoverFillBg = ThemeColorHelper.Blend(statusHoverBg, activeRail, 0.22);
                Assert.True(ThemeColorHelper.ContrastRatio(volNormalFg, statusBg) >= 4.5,
                    $"Volume normal text contrast failed for {themeName}");
                Assert.True(ThemeColorHelper.ContrastRatio(volNormalFg, normalFillBg) >= 4.5,
                    $"Volume normal filled text contrast failed for {themeName}");
                Assert.True(ThemeColorHelper.ContrastRatio(volNormalFg, normalHoverFillBg) >= 4.5,
                    $"Volume normal hover-filled text contrast failed for {themeName}");
                Assert.True(ThemeColorHelper.ContrastRatio(volNormalIconFg, normalFillBg) >= 4.5,
                    $"Volume normal filled icon contrast failed for {themeName}");
                Assert.True(ThemeColorHelper.ContrastRatio(volNormalIconFg, normalHoverFillBg) >= 4.5,
                    $"Volume normal hover-filled icon contrast failed for {themeName}");

                var warnFillBg = ThemeColorHelper.Blend(statusBg, amberBrush, 0.26);
                var warnHoverFillBg = ThemeColorHelper.Blend(statusHoverBg, amberBrush, 0.26);
                Assert.True(ThemeColorHelper.ContrastRatio(volWarnFg, statusBg) >= 4.5,
                    $"Volume warning unfilled contrast failed for {themeName}");
                Assert.True(ThemeColorHelper.ContrastRatio(volWarnFg, statusHoverBg) >= 4.5,
                    $"Volume warning hover contrast failed for {themeName}");
                Assert.True(ThemeColorHelper.ContrastRatio(volWarnFg, warnFillBg) >= 4.5,
                    $"Volume warning filled contrast failed for {themeName}");
                Assert.True(ThemeColorHelper.ContrastRatio(volWarnFg, warnHoverFillBg) >= 4.5,
                    $"Volume warning hover-filled contrast failed for {themeName}");

                var critFillBg = ThemeColorHelper.Blend(statusBg, redBrush, 0.28);
                var critHoverFillBg = ThemeColorHelper.Blend(statusHoverBg, redBrush, 0.28);
                Assert.True(ThemeColorHelper.ContrastRatio(volCritFg, statusBg) >= 4.5,
                    $"Volume critical unfilled contrast failed for {themeName}");
                Assert.True(ThemeColorHelper.ContrastRatio(volCritFg, statusHoverBg) >= 4.5,
                    $"Volume critical hover contrast failed for {themeName}");
                Assert.True(ThemeColorHelper.ContrastRatio(volCritFg, critFillBg) >= 4.5,
                    $"Volume critical filled contrast failed for {themeName}");
                Assert.True(ThemeColorHelper.ContrastRatio(volCritFg, critHoverFillBg) >= 4.5,
                    $"Volume critical hover-filled contrast failed for {themeName}");

                Assert.True(ThemeColorHelper.ContrastRatio(fkeyFg, fkeyBg) >= 4.5,
                    $"F-key button contrast failed for {themeName}");
                Assert.True(ThemeColorHelper.ContrastRatio(fkeyFg, fkeyHoverBg) >= 4.5,
                    $"F-key hover button contrast failed for {themeName}");
                Assert.True(ThemeColorHelper.ContrastRatio(fkeyFg, fkeyPressedBg) >= 4.5,
                    $"F-key pressed button contrast failed for {themeName}");
                Assert.True(ThemeColorHelper.ContrastRatio(fkeyDisabledFg, fkeyDisabledBg) >= 3.2,
                    $"F-key disabled button contrast failed for {themeName}");

                Assert.True(BoundsInWindow(statusBar, view).Height is >= 29.0 and <= 31.0);
                Assert.True(fkeyButtons.All(b => b.Bounds.Height >= 26.0));
                Assert.True(FindNamed<Button>(view, "StatusBarSlowLinkPill").IsVisible);
                Assert.Contains("critical", FindNamed<ProgressBar>(view, "StatusBarVolumeGauge").Classes);
                Assert.False(FindNamed<TextBlock>(view, "StatusBarCryptoText").IsVisible);

                if (screenshotThemes.Contains(themeName))
                {
                    SaveScreenshot(view, $"ssh-filtered-{themeName}");
                }
            }

            // Also verify Non-PQC renders a light-green shield (no warning triangle, no text label) and capture screenshot.
            var nonPqcSnapshot = ConnectionCryptoSnapshot.Create(
                isRemote: true,
                new TlsNegotiatedCryptoInfo("TCP", "TLS 1.3", "TLS_AES_256_GCM_SHA384",
                    EphemeralCertificateAlgorithm.EcdsaP384, "SHA-384", "ECDHE", false, false, false),
                new SshNegotiatedCryptoInfo("curve25519-sha256", "ssh-ed25519", "aes256-gcm", "aes256-gcm", null, null));
            using var nonPqcVm = new MainViewModel(
                CreatePopulatedProvider(
                    totalBytes: 500L * 1024 * 1024 * 1024,
                    freeBytes: 60L * 1024 * 1024 * 1024), // 88% used -> warning amber pill
                new StubCryptoHandle(nonPqcSnapshot),
                new DialogService(),
                CreateSettings(slowLink: false, themeName: "dark"),
                ShippedThemes,
                serverKey: ServerScopeKey.ForRemote("legacy.internal", 22, "ops"));

            var nonPqcView = new MainView { DataContext = nonPqcVm, Width = 1120, Height = 600 };
            nonPqcView.Show();
            WaitUntil(() => !nonPqcVm.IsLoading && !nonPqcVm.Left.IsLoading && !nonPqcVm.Right.IsLoading
                && nonPqcVm.Left.Files.Count > 0 && nonPqcVm.StatusBar.HasVolumeSpace);
            DrainUi();

            var nonPqcIcon = FindNamed<TextBlock>(nonPqcView, "StatusBarCryptoIcon");
            Assert.Equal(UiIcons.ShieldHalved, nonPqcIcon.Text);
            Assert.Contains("warning", nonPqcIcon.Classes);
            Assert.False(FindNamed<TextBlock>(nonPqcView, "StatusBarCryptoText").IsVisible);
            Assert.Contains("warning", FindNamed<ProgressBar>(nonPqcView, "StatusBarVolumeGauge").Classes);
            SaveScreenshot(nonPqcView, "ssh-nonpqc-dark");
            nonPqcView.Close();

            view.Close();
            return true;
        });
    }

    [Fact]
    public void Status_bar_connection_button_is_clickable_in_mock_mode_and_narrow_window_keeps_volume_visible()
    {
        _avalonia.OnUiThread(() =>
        {
            // 1. Mock mode (no crypto indicator) still exposes clickable StatusBarConnectionInfo button.
            var mockProvider = CreatePopulatedProvider();
            using var mockVm = new MainViewModel(
                mockProvider,
                Disposable.Empty,
                new DialogService(),
                CreateSettings(slowLink: false, themeName: "dark"),
                ShippedThemes,
                serverKey: ServerScopeKey.Mock);

            var mockView = new MainView { DataContext = mockVm, Width = 960, Height = 520 };
            mockView.Show();
            WaitUntil(() => !mockVm.IsLoading && !mockVm.Left.IsLoading && mockVm.StatusBar.HasVolumeSpace);
            DrainUi();

            Assert.False(mockVm.StatusBar.HasCryptoIndicator);
            var connButton = FindNamed<Button>(mockView, "StatusBarConnectionInfo");
            Assert.True(connButton.IsVisible);
            Assert.Same(mockVm.StatusBar.ShowConnectionSecurityCommand, connButton.Command);
            mockView.Close();

            // 2. Narrow window with very long SSH target and very long filter preserves selection & volume pill.
            var sshProvider = CreatePopulatedProvider();
            using var sshVm = new MainViewModel(
                sshProvider,
                Disposable.Empty,
                new DialogService(),
                CreateSettings(slowLink: true, themeName: "dark"),
                ShippedThemes,
                serverKey: ServerScopeKey.ForRemote("very-long-production-host.internal.example.org", 2222, "deployment-automation-user"));

            var narrowView = new MainView { DataContext = sshVm, Width = 760, Height = 500 };
            narrowView.Show();
            WaitUntil(() => !sshVm.IsLoading && !sshVm.Left.IsLoading && sshVm.StatusBar.HasVolumeSpace);
            DrainUi();

            var leftFiles = FindNamed<PaneView>(narrowView, "LeftPane").GetVisualDescendants().OfType<CustomFilesView>().Single();
            leftFiles.Focus();
            DrainUi();
            narrowView.KeyTextInput("very_long_filter_pattern_that_must_truncate_cleanly");
            DrainUi();

            var connText = FindNamed<TextBlock>(narrowView, "StatusBarConnectionText");
            var filterPatternText = FindNamed<TextBlock>(narrowView, "StatusBarFilterPatternText");
            var selectionText = FindNamed<TextBlock>(narrowView, "StatusBarSelectionText");
            var volumeButton = FindNamed<Button>(narrowView, "StatusBarVolumeButton");
            var volumeBounds = BoundsInWindow(volumeButton, narrowView);

            Assert.True(connText.Bounds.Width <= 181.0, $"Expected clamped connection width, got {connText.Bounds.Width}");
            Assert.True(filterPatternText.Bounds.Width <= 101.0, $"Expected clamped filter pattern width, got {filterPatternText.Bounds.Width}");
            Assert.True(selectionText.Bounds.Width > 0.0, $"Expected visible selection summary width, got {selectionText.Bounds.Width}");
            Assert.True(volumeBounds.Width > 50.0, $"Expected visible volume button width, got {volumeBounds.Width}");
            Assert.True(volumeBounds.Right <= narrowView.Width + 0.5, $"Expected volume button inside window, got Right={volumeBounds.Right}");

            narrowView.Close();
            return true;
        });
    }

    private sealed class StubCryptoHandle(ConnectionCryptoSnapshot snapshot) : IServerCryptoInfo, IDisposable
    {
        public ConnectionCryptoSnapshot GetCryptoSnapshot(string? negotiatedTlsProtocol = null, string? negotiatedTlsCipherSuite = null) => snapshot;
        public void Dispose() { }
    }

    private sealed class VolumeTestFileProvider(IReadOnlyList<FileOrDirectory> entries, VolumeSpaceInfo volumeSpace)
        : FakeFileProvider(entries)
    {
        public override Task<VolumeSpaceInfo?> GetVolumeSpace(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult<VolumeSpaceInfo?>(volumeSpace);
    }
}
