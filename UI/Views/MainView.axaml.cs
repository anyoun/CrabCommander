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
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using CrabCommander.UI.Themes;
using CrabCommander.UI.ViewModels;

namespace CrabCommander.UI.Views;

public partial class MainView : Window
{
    private MainViewModel? _boundViewModel;
    private PreviewWindow? _previewWindow;
    private NativeMenu? _nativeMenu;
    private bool _suppressPreviewCloseNotification;

    private WindowGeometryTracker? _mainGeometryTracker;
    private int? _mainInitialResolvedX;
    private int? _mainInitialResolvedY;
    private bool _mainRestoreMaximized;
    private bool _mainCanRestorePosition = true;
    private bool _mainGeometryAppliedWithScreens;
    private bool _mainGeometryConfigured;

    public bool? MainWindowCanRestorePositionOverride { get; set; }

    public PreviewWindow? ActivePreviewWindow => _previewWindow;

    public MainView()
    {
        InitializeComponent();
        ApplyChromeTheme(FileViewTheme.Default);
        StatusBarConnectionInfo.PointerEntered += (_, _) => _boundViewModel?.StatusBar.RefreshConnectionTooltip();
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        PositionChanged += (_, _) => RecordMainWindowBounds();
        Resized += (_, _) => RecordMainWindowBounds();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty || e.Property == ClientSizeProperty)
            {
                RecordMainWindowBounds();
            }
        };
        DataContextChanged += (_, _) => RebindViewModel(DataContext as MainViewModel);
        Opened += (_, _) =>
        {
            ApplyMainWindowGeometryOnOpened();
            if (DataContext is MainViewModel { TabsInitialized: true } vm)
            {
                (vm.LastFocusedPaneIsLeft ? LeftPane : RightPane).FocusFileList();
            }
        };
        Closing += (_, _) =>
        {
            CloseFloatingPreviewWindow();
            SaveMainWindowGeometry();
            (DataContext as MainViewModel)?.SaveTabSession();
        };
        Closed += (_, _) =>
        {
            RebindViewModel(null);
            DetachNativeMenuHandlers();
            (DataContext as MainViewModel)?.Dispose();
        };
    }

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (_boundViewModel is { HasOpenOverlay: true } &&
            e.Key == Key.F4 &&
            (e.KeyModifiers == KeyModifiers.None || e.KeyModifiers == KeyModifiers.Shift))
        {
            e.Handled = true;
        }
    }

    private void RebindViewModel(MainViewModel? next)
    {
        if (ReferenceEquals(_boundViewModel, next))
        {
            return;
        }

        CloseFloatingPreviewWindow();

        if (_boundViewModel is not null)
        {
            _boundViewModel.MenuStateChanged -= OnMenuStateChanged;
            _boundViewModel.ExitRequested -= OnExitRequested;
            _boundViewModel.ThemeChanged -= OnViewModelThemeChanged;
            _boundViewModel.StatusBar.FilterCleared -= OnStatusBarFilterCleared;
            _boundViewModel.Preview.FloatingPreviewShowRequested -= OnFloatingPreviewShowRequested;
            _boundViewModel.Preview.FloatingPreviewCloseRequested -= OnFloatingPreviewCloseRequested;
            _boundViewModel.AttachTopLevelProvider(null);
            _boundViewModel.IsTextInputFocused = null;
        }

        _boundViewModel = next;
        if (_boundViewModel is not null)
        {
            ApplyChromeTheme(_boundViewModel.CurrentTheme);
            _boundViewModel.AttachTopLevelProvider(() => TopLevel.GetTopLevel(this));
            _boundViewModel.IsTextInputFocused = () => TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox;
            _boundViewModel.MenuStateChanged += OnMenuStateChanged;
            _boundViewModel.ExitRequested += OnExitRequested;
            _boundViewModel.ThemeChanged += OnViewModelThemeChanged;
            _boundViewModel.StatusBar.FilterCleared += OnStatusBarFilterCleared;
            _boundViewModel.Preview.FloatingPreviewShowRequested += OnFloatingPreviewShowRequested;
            _boundViewModel.Preview.FloatingPreviewCloseRequested += OnFloatingPreviewCloseRequested;

            if (_boundViewModel.CanPersistMainWindowGeometry && !_mainGeometryConfigured)
            {
                ConfigureMainWindowGeometry(_boundViewModel);
            }
        }
        else
        {
            ApplyChromeTheme(FileViewTheme.Default);
        }

        RefreshMenus();
    }

    private void OnMenuStateChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            RefreshMenus();
        }
        else
        {
            Dispatcher.UIThread.Post(RefreshMenus);
        }
    }

    private void DetachNativeMenuHandlers()
    {
        if (_nativeMenu is not null)
        {
            _nativeMenu.NeedsUpdate -= OnNativeMenuNeedsUpdate;
        }
    }

    private void RefreshMenus()
    {
        if (_boundViewModel is null)
        {
            _nativeMenu?.Items.Clear();
            DetachCompactMenuHandlers();
            CompactMenuBar.ItemsSource = null;
            return;
        }

        var specs = _boundViewModel.BuildMenuBarSpecs();

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX) || !_boundViewModel.IsCompactMenuBarSupported)
        {
            if (_nativeMenu is null)
            {
                _nativeMenu = MenuBarBuilder.BuildNativeMenu(specs);
                _nativeMenu.NeedsUpdate += OnNativeMenuNeedsUpdate;
                NativeMenu.SetMenu(this, _nativeMenu);
            }
            else
            {
                MenuBarBuilder.PopulateNativeMenu(_nativeMenu, specs);
            }
        }
        else
        {
            _nativeMenu?.Items.Clear();
        }

        if (_boundViewModel.IsCompactMenuBarSupported)
        {
            if (IsAnyCompactSubmenuOpen())
            {
                return;
            }

            DetachCompactMenuHandlers();
            var items = MenuBarBuilder.BuildMenuItems(specs, topLevel: true);
            foreach (var item in items.OfType<MenuItem>())
            {
                item.SubmenuOpened += OnCompactTopLevelSubmenuOpened;
            }

            CompactMenuBar.ItemsSource = items;
        }
        else
        {
            DetachCompactMenuHandlers();
            CompactMenuBar.ItemsSource = null;
        }
    }

    private bool IsAnyCompactSubmenuOpen()
    {
        if (CompactMenuBar.ItemsSource is null)
        {
            return false;
        }

        foreach (var item in CompactMenuBar.ItemsSource)
        {
            if (item is MenuItem { IsSubMenuOpen: true })
            {
                return true;
            }
        }

        return false;
    }

    private void DetachCompactMenuHandlers()
    {
        if (CompactMenuBar.ItemsSource is null)
        {
            return;
        }

        foreach (var item in CompactMenuBar.ItemsSource.OfType<MenuItem>())
        {
            item.SubmenuOpened -= OnCompactTopLevelSubmenuOpened;
        }
    }

    private void OnCompactTopLevelSubmenuOpened(object? sender, RoutedEventArgs e)
    {
        if (_boundViewModel is null ||
            sender is not MenuItem { Header: string header } topItem ||
            !ReferenceEquals(e.Source, topItem))
        {
            return;
        }

        var spec = _boundViewModel.BuildMenuBarSpecs()
            .FirstOrDefault(s => string.Equals(s.Header, header, StringComparison.Ordinal));
        if (spec is not null)
        {
            topItem.ItemsSource = MenuBarBuilder.BuildMenuItems(spec.Children);
        }
    }

    private void OnNativeMenuNeedsUpdate(object? sender, EventArgs e)
    {
        if (_boundViewModel is null || sender is not NativeMenu nativeMenu)
        {
            return;
        }

        MenuBarBuilder.PopulateNativeMenu(nativeMenu, _boundViewModel.BuildMenuBarSpecs());
    }

    private void OnViewModelThemeChanged(object? sender, FileViewTheme theme) => ApplyChromeTheme(theme);

    private void OnStatusBarFilterCleared(object? sender, EventArgs e)
    {
        if (_boundViewModel is not null)
        {
            (_boundViewModel.LastFocusedPaneIsLeft ? LeftPane : RightPane).FocusFileList();
        }
    }

    internal void ApplyChromeTheme(FileViewTheme theme)
    {
        ArgumentNullException.ThrowIfNull(theme);

        var activeBg = ThemeColorHelper.ParseColor(theme.ActiveBackground, Colors.White);
        var activeFg = ThemeColorHelper.ParseColor(theme.ActiveForeground, Colors.Black);
        var inactiveFg = ThemeColorHelper.ParseColor(theme.InactiveForeground, Colors.DimGray);
        var accentRaw = ThemeColorHelper.ParseColor(theme.CursorOutline, activeFg);

        var isDark = ThemeColorHelper.ContrastRatio(activeBg, Colors.White) >
                     ThemeColorHelper.ContrastRatio(activeBg, Colors.Black);
        var fallbackContrastTarget = isDark ? Colors.White : Colors.Black;

        var statusBarBg = ThemeColorHelper.Blend(activeBg, activeFg, 0.08);
        var statusBarBorder = ThemeColorHelper.Blend(activeBg, activeFg, 0.20);
        var statusBarDivider = ThemeColorHelper.Blend(activeBg, activeFg, 0.16);
        var statusBarHoverBg = ThemeColorHelper.Blend(statusBarBg, activeFg, 0.09);
        var statusBarTrack = ThemeColorHelper.Blend(statusBarBg, activeFg, 0.14);

        var statusBarFg = ThemeColorHelper.EnsureContrastOverAll(
            activeFg,
            [statusBarBg, statusBarHoverBg, statusBarDivider],
            fallbackContrastTarget,
            4.5);
        var statusBarMutedFg = ThemeColorHelper.EnsureContrastOverAll(
            inactiveFg,
            [statusBarBg, statusBarHoverBg],
            statusBarFg,
            4.5);
        var statusBarRail = ThemeColorHelper.PickVisibleAccent(accentRaw, statusBarBg, statusBarFg, 3.0);

        var greenBase = ThemeColorHelper.ParseColor(isDark ? "#22C55E" : "#167936", statusBarFg);
        var lightGreenBase = ThemeColorHelper.ParseColor(isDark ? "#A7F3D0" : "#5EA870", statusBarFg);
        var amberBase = ThemeColorHelper.ParseColor(isDark ? "#F59E0B" : "#B45309", statusBarFg);
        var redBase = ThemeColorHelper.ParseColor(isDark ? "#F87171" : "#C62828", statusBarFg);

        var greenFg = ThemeColorHelper.EnsureContrastOverAll(
            greenBase,
            [statusBarBg, statusBarHoverBg],
            statusBarFg,
            4.5);
        var lightGreenFg = ThemeColorHelper.EnsureContrastOverAll(
            lightGreenBase,
            [statusBarBg, statusBarHoverBg],
            greenFg,
            isDark ? 4.5 : 3.0);
        var amberFg = ThemeColorHelper.EnsureContrastOverAll(
            amberBase,
            [statusBarBg, statusBarHoverBg],
            statusBarFg,
            4.5);
        var redFg = ThemeColorHelper.EnsureContrastOverAll(
            redBase,
            [statusBarBg, statusBarHoverBg],
            statusBarFg,
            4.5);
        var redPillBorder = ThemeColorHelper.Blend(statusBarBg, redBase, 0.48);

        var accentPillBg = ThemeColorHelper.Blend(statusBarBg, statusBarRail, 0.16);
        var accentPillHoverBg = ThemeColorHelper.Blend(statusBarBg, statusBarRail, 0.24);
        var accentPillBorder = ThemeColorHelper.Blend(statusBarBg, statusBarRail, 0.42);
        var accentPillFg = ThemeColorHelper.EnsureContrastOverAll(
            statusBarRail,
            [accentPillBg, accentPillHoverBg],
            statusBarFg,
            4.5);

        var amberPillBg = ThemeColorHelper.Blend(statusBarBg, amberBase, 0.16);
        var amberPillHoverBg = ThemeColorHelper.Blend(statusBarBg, amberBase, 0.24);
        var amberPillBorder = ThemeColorHelper.Blend(statusBarBg, amberBase, 0.45);
        var amberPillFg = ThemeColorHelper.EnsureContrastOverAll(
            amberBase,
            [amberPillBg, amberPillHoverBg],
            statusBarFg,
            4.5);

        var volumeNormalFillBg = ThemeColorHelper.Blend(statusBarBg, statusBarRail, 0.22);
        var volumeNormalHoverFillBg = ThemeColorHelper.Blend(statusBarHoverBg, statusBarRail, 0.22);
        var volumeWarningFillBg = ThemeColorHelper.Blend(statusBarBg, amberFg, 0.26);
        var volumeWarningHoverFillBg = ThemeColorHelper.Blend(statusBarHoverBg, amberFg, 0.26);
        var volumeCriticalFillBg = ThemeColorHelper.Blend(statusBarBg, redFg, 0.28);
        var volumeCriticalHoverFillBg = ThemeColorHelper.Blend(statusBarHoverBg, redFg, 0.28);

        var volumeNormalFg = ThemeColorHelper.EnsureContrastOverAll(
            statusBarFg,
            [statusBarBg, statusBarHoverBg, volumeNormalFillBg, volumeNormalHoverFillBg],
            fallbackContrastTarget,
            4.5);
        var volumeNormalIconFg = ThemeColorHelper.EnsureContrastOverAll(
            statusBarMutedFg,
            [statusBarBg, statusBarHoverBg, volumeNormalFillBg, volumeNormalHoverFillBg],
            fallbackContrastTarget,
            4.5);
        var volumeWarningFg = ThemeColorHelper.EnsureContrastOverAll(
            amberFg,
            [statusBarBg, statusBarHoverBg, volumeWarningFillBg, volumeWarningHoverFillBg],
            fallbackContrastTarget,
            4.5);
        var volumeCriticalFg = ThemeColorHelper.EnsureContrastOverAll(
            redFg,
            [statusBarBg, statusBarHoverBg, volumeCriticalFillBg, volumeCriticalHoverFillBg],
            fallbackContrastTarget,
            4.5);

        var fkeyBarBg = ThemeColorHelper.Blend(activeBg, activeFg, isDark ? 0.04 : 0.05);
        var fkeyBtnBg = isDark ? ThemeColorHelper.Blend(activeBg, activeFg, 0.11) : activeBg;
        var fkeyBtnHoverBg = isDark
            ? ThemeColorHelper.Blend(activeBg, activeFg, 0.17)
            : ThemeColorHelper.Blend(activeBg, activeFg, 0.06);
        var fkeyBtnPressedBg = isDark
            ? ThemeColorHelper.Blend(activeBg, activeFg, 0.22)
            : ThemeColorHelper.Blend(activeBg, activeFg, 0.11);
        var fkeyBtnBorder = ThemeColorHelper.Blend(fkeyBtnBg, activeFg, isDark ? 0.20 : 0.22);
        var fkeyBtnHoverBorder = ThemeColorHelper.Blend(fkeyBtnBg, activeFg, 0.34);
        var fkeyBtnFg = ThemeColorHelper.EnsureContrastOverAll(
            activeFg,
            [fkeyBtnBg, fkeyBtnHoverBg, fkeyBtnPressedBg],
            fallbackContrastTarget,
            4.5);
        var fkeyBtnDisabledBg = ThemeColorHelper.Blend(fkeyBarBg, fkeyBtnBg, 0.55);
        var fkeyBtnDisabledBorder = ThemeColorHelper.Blend(fkeyBtnDisabledBg, activeFg, 0.14);
        var fkeyBtnDisabledFg = ThemeColorHelper.EnsureContrast(
            ThemeColorHelper.Blend(fkeyBtnFg, fkeyBtnDisabledBg, 0.45),
            fkeyBtnDisabledBg,
            fkeyBtnFg,
            3.2);

        Resources["StatusBarBackgroundBrush"] = new SolidColorBrush(statusBarBg);
        Resources["StatusBarBorderBrush"] = new SolidColorBrush(statusBarBorder);
        Resources["StatusBarDividerBrush"] = new SolidColorBrush(statusBarDivider);
        Resources["StatusBarTopRailTrackBrush"] = new SolidColorBrush(statusBarBorder);
        Resources["StatusBarActiveRailBrush"] = new SolidColorBrush(statusBarRail);
        Resources["StatusBarHoverBackgroundBrush"] = new SolidColorBrush(statusBarHoverBg);
        Resources["StatusBarTrackBrush"] = new SolidColorBrush(statusBarTrack);
        Resources["StatusBarForegroundBrush"] = new SolidColorBrush(statusBarFg);
        Resources["StatusBarMutedForegroundBrush"] = new SolidColorBrush(statusBarMutedFg);

        Resources["StatusBarGreenBrush"] = new SolidColorBrush(greenFg);
        Resources["StatusBarLightGreenBrush"] = new SolidColorBrush(lightGreenFg);
        Resources["StatusBarAmberBrush"] = new SolidColorBrush(amberFg);
        Resources["StatusBarRedBrush"] = new SolidColorBrush(redFg);
        Resources["StatusBarRedPillBorderBrush"] = new SolidColorBrush(redPillBorder);

        Resources["StatusBarVolumeForegroundBrush"] = new SolidColorBrush(volumeNormalFg);
        Resources["StatusBarVolumeIconForegroundBrush"] = new SolidColorBrush(volumeNormalIconFg);
        Resources["StatusBarVolumeWarningForegroundBrush"] = new SolidColorBrush(volumeWarningFg);
        Resources["StatusBarVolumeCriticalForegroundBrush"] = new SolidColorBrush(volumeCriticalFg);

        Resources["StatusBarAccentPillBackgroundBrush"] = new SolidColorBrush(accentPillBg);
        Resources["StatusBarAccentPillHoverBackgroundBrush"] = new SolidColorBrush(accentPillHoverBg);
        Resources["StatusBarAccentPillBorderBrush"] = new SolidColorBrush(accentPillBorder);
        Resources["StatusBarAccentPillForegroundBrush"] = new SolidColorBrush(accentPillFg);

        Resources["StatusBarAmberPillBackgroundBrush"] = new SolidColorBrush(amberPillBg);
        Resources["StatusBarAmberPillHoverBackgroundBrush"] = new SolidColorBrush(amberPillHoverBg);
        Resources["StatusBarAmberPillBorderBrush"] = new SolidColorBrush(amberPillBorder);
        Resources["StatusBarAmberPillForegroundBrush"] = new SolidColorBrush(amberPillFg);

        Resources["FKeyBarBackgroundBrush"] = new SolidColorBrush(fkeyBarBg);
        Resources["FKeyBarBorderBrush"] = new SolidColorBrush(statusBarBorder);
        Resources["FKeyButtonBackgroundBrush"] = new SolidColorBrush(fkeyBtnBg);
        Resources["FKeyButtonHoverBackgroundBrush"] = new SolidColorBrush(fkeyBtnHoverBg);
        Resources["FKeyButtonPressedBackgroundBrush"] = new SolidColorBrush(fkeyBtnPressedBg);
        Resources["FKeyButtonBorderBrush"] = new SolidColorBrush(fkeyBtnBorder);
        Resources["FKeyButtonHoverBorderBrush"] = new SolidColorBrush(fkeyBtnHoverBorder);
        Resources["FKeyButtonForegroundBrush"] = new SolidColorBrush(fkeyBtnFg);
        Resources["FKeyButtonDisabledBackgroundBrush"] = new SolidColorBrush(fkeyBtnDisabledBg);
        Resources["FKeyButtonDisabledBorderBrush"] = new SolidColorBrush(fkeyBtnDisabledBorder);
        Resources["FKeyButtonDisabledForegroundBrush"] = new SolidColorBrush(fkeyBtnDisabledFg);

        Resources["StatusBarFontFamily"] = CustomFilesView.ResolveFontFamily(theme.FontFamily);
        Resources["StatusBarFontSize"] = theme.FontSize > 0 ? Math.Clamp(theme.FontSize, 10.0, 15.0) : 12.0;

        Resources["MenuBarBackgroundBrush"] = new SolidColorBrush(statusBarBg);
        Resources["MenuBarBorderBrush"] = new SolidColorBrush(statusBarBorder);
        Resources["MenuBarForegroundBrush"] = new SolidColorBrush(statusBarFg);
        Resources["MenuBarHoverBackgroundBrush"] = new SolidColorBrush(statusBarHoverBg);

        ChromeThemeResources.ApplyThemeResources(Resources, theme);
        var variant = isDark ? ThemeVariant.Dark : ThemeVariant.Light;
        RequestedThemeVariant = variant;

        if (Application.Current is { } app && app.CheckAccess())
        {
            ChromeThemeResources.ApplyThemeResources(app.Resources, theme);
            if (app.RequestedThemeVariant != variant)
            {
                app.RequestedThemeVariant = variant;
            }
        }
    }

    private void ConfigureMainWindowGeometry(MainViewModel vm)
    {
        _mainGeometryConfigured = true;
        _mainCanRestorePosition = MainWindowCanRestorePositionOverride ?? !WindowGeometryHelper.IsWaylandSession();

        var saved = vm.GetSavedMainWindowGeometry();
        var screens = WindowGeometryHelper.CollectScreenDescriptors(Screens);
        var hasExplicitSize = !saved.HasAnySavedValue &&
                              WindowGeometryHelper.IsValidDimension(Width) &&
                              WindowGeometryHelper.IsValidDimension(Height);
        var defaultWidth = hasExplicitSize ? Width : WindowGeometryHelper.DefaultMainWidth;
        var defaultHeight = hasExplicitSize ? Height : WindowGeometryHelper.DefaultMainHeight;

        var placement = WindowGeometryHelper.ResolvePlacement(
            saved,
            screens,
            ownerScreen: null,
            canRestorePosition: _mainCanRestorePosition,
            defaultWidth: defaultWidth,
            defaultHeight: defaultHeight);

        Width = placement.Width;
        Height = placement.Height;
        _mainInitialResolvedX = placement.X;
        _mainInitialResolvedY = placement.Y;
        _mainRestoreMaximized = saved.IsMaximized;
        _mainGeometryAppliedWithScreens = screens.Count > 0;

        if (_mainCanRestorePosition && placement.X.HasValue && placement.Y.HasValue)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint(placement.X.Value, placement.Y.Value);
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        _mainGeometryTracker = new WindowGeometryTracker(saved, placement, _mainCanRestorePosition);
    }

    private void ApplyMainWindowGeometryOnOpened()
    {
        if (_boundViewModel is not { CanPersistMainWindowGeometry: true })
        {
            return;
        }

        if (!_mainGeometryConfigured)
        {
            ConfigureMainWindowGeometry(_boundViewModel);
        }

        if (!_mainGeometryAppliedWithScreens)
        {
            var screens = WindowGeometryHelper.CollectScreenDescriptors(Screens);
            if (screens.Count > 0)
            {
                var saved = _boundViewModel.GetSavedMainWindowGeometry();
                var hasExplicitSize = !saved.HasAnySavedValue &&
                                      WindowGeometryHelper.IsValidDimension(Width) &&
                                      WindowGeometryHelper.IsValidDimension(Height);
                var defaultWidth = hasExplicitSize ? Width : WindowGeometryHelper.DefaultMainWidth;
                var defaultHeight = hasExplicitSize ? Height : WindowGeometryHelper.DefaultMainHeight;

                var placement = WindowGeometryHelper.ResolvePlacement(
                    saved,
                    screens,
                    ownerScreen: null,
                    canRestorePosition: _mainCanRestorePosition,
                    defaultWidth: defaultWidth,
                    defaultHeight: defaultHeight);

                Width = placement.Width;
                Height = placement.Height;
                _mainInitialResolvedX = placement.X;
                _mainInitialResolvedY = placement.Y;
                _mainGeometryAppliedWithScreens = true;
                _mainGeometryTracker = new WindowGeometryTracker(saved, placement, _mainCanRestorePosition);

                if (_mainCanRestorePosition && placement.X.HasValue && placement.Y.HasValue)
                {
                    Position = new PixelPoint(placement.X.Value, placement.Y.Value);
                }
            }
        }
        else if (_mainCanRestorePosition && _mainInitialResolvedX.HasValue && _mainInitialResolvedY.HasValue)
        {
            Position = new PixelPoint(_mainInitialResolvedX.Value, _mainInitialResolvedY.Value);
        }

        _mainGeometryTracker?.EnableTracking();
        if (_mainRestoreMaximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    private void RecordMainWindowBounds()
    {
        var state = WindowState;
        _mainGeometryTracker?.OnStateAndBoundsChanged(
            isNormalState: state == WindowState.Normal,
            isMaximized: state == WindowState.Maximized,
            isMinimized: state == WindowState.Minimized,
            posX: Position.X,
            posY: Position.Y,
            clientWidth: ClientSize.Width,
            clientHeight: ClientSize.Height);
    }

    private void SaveMainWindowGeometry()
    {
        if (_boundViewModel is not { CanPersistMainWindowGeometry: true } || _mainGeometryTracker is null)
        {
            return;
        }

        var state = WindowState;
        if (_mainGeometryTracker.TryBuildGeometryToSave(
            isNormalState: state == WindowState.Normal,
            isMaximized: state == WindowState.Maximized,
            isMinimized: state == WindowState.Minimized,
            currentPosX: Position.X,
            currentPosY: Position.Y,
            currentClientWidth: ClientSize.Width,
            currentClientHeight: ClientSize.Height,
            out var x,
            out var y,
            out var width,
            out var height,
            out var isMaximized))
        {
            _boundViewModel.SaveMainWindowGeometry(x, y, width, height, isMaximized);
        }
    }

    private void OnFloatingPreviewShowRequested(object? sender, EventArgs e)
    {
        if (_boundViewModel is null)
        {
            return;
        }

        if (_previewWindow is null)
        {
            _previewWindow = new PreviewWindow
            {
                DataContext = _boundViewModel.Preview.ViewModel,
            };
            _previewWindow.ConfigureGeometry(
                _boundViewModel.Preview.GetSavedWindowGeometry(),
                _boundViewModel.Preview.SaveWindowGeometry,
                ownerWindow: this);
            _previewWindow.Closed += (_, _) =>
            {
                _previewWindow = null;
                if (!_suppressPreviewCloseNotification)
                {
                    _boundViewModel?.Preview.CloseFloatingPreview();
                }
            };
        }

        var window = _previewWindow;
        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        window.Show();
        window.Activate();
        window.FocusPreviewContent();

        // Re-assert activation/focus after any synchronous post-command focus restoration
        // (e.g. CommandPaletteView.RestoreFocus running when the palette closes right after Execute).
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_previewWindow, window) && window.IsVisible)
            {
                window.Activate();
                window.FocusPreviewContent();
            }
        }, DispatcherPriority.Input);
    }

    private void OnFloatingPreviewCloseRequested(object? sender, EventArgs e) =>
        CloseFloatingPreviewWindow();

    private void CloseFloatingPreviewWindow()
    {
        if (_previewWindow is null)
        {
            return;
        }

        var win = _previewWindow;
        _previewWindow = null;
        _suppressPreviewCloseNotification = true;
        try
        {
            win.Close();
        }
        finally
        {
            _suppressPreviewCloseNotification = false;
        }
    }

    private void OnExitRequested(object? sender, EventArgs e) => Close();
}
