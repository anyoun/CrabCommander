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
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace CrabCommander.UI.Themes;

/// <summary>
/// Derives and publishes theme-aware contrast-checked brushes for popup menus, context menus,
/// command palette overlays, and modal dialogs from the active <see cref="FileViewTheme"/>.
/// </summary>
public static class ChromeThemeResources
{
    public static bool IsDarkTheme(FileViewTheme theme)
    {
        ArgumentNullException.ThrowIfNull(theme);
        var activeBg = ThemeColorHelper.ParseColor(theme.ActiveBackground, Colors.White);
        return ThemeColorHelper.ContrastRatio(activeBg, Colors.White) >
               ThemeColorHelper.ContrastRatio(activeBg, Colors.Black);
    }

    public static void EnsureInitialized(IResourceDictionary fallbackTarget, FileViewTheme? fallback = null)
    {
        ArgumentNullException.ThrowIfNull(fallbackTarget);
        var hostTarget = Application.Current is { } app && app.CheckAccess()
            ? app.Resources
            : fallbackTarget;
        if (!hostTarget.TryGetResource("DialogSurfaceBackgroundBrush", null, out _))
        {
            ApplyThemeResources(hostTarget, fallback ?? FileViewTheme.Dark);
        }
    }

    public static void ApplyThemeResources(IResourceDictionary target, FileViewTheme theme)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(theme);

        var activeBg = ThemeColorHelper.ParseColor(theme.ActiveBackground, Colors.White);
        var activeFg = ThemeColorHelper.ParseColor(theme.ActiveForeground, Colors.Black);
        var inactiveFg = ThemeColorHelper.ParseColor(theme.InactiveForeground, Colors.DimGray);
        var accentRaw = ThemeColorHelper.ParseColor(theme.CursorOutline, activeFg);

        var isDark = IsDarkTheme(theme);
        var fallbackContrastTarget = isDark ? Colors.White : Colors.Black;

        // Menu & ContextMenu popup tokens
        var menuPopupBg = isDark
            ? ThemeColorHelper.Blend(activeBg, activeFg, 0.08)
            : ThemeColorHelper.Blend(activeBg, Colors.White, 0.55);
        var menuPopupBorder = ThemeColorHelper.Blend(menuPopupBg, activeFg, isDark ? 0.24 : 0.20);
        var menuPopupHoverBg = ThemeColorHelper.Blend(menuPopupBg, accentRaw, isDark ? 0.24 : 0.16);
        var menuPopupFg = ThemeColorHelper.EnsureContrastOverAll(
            activeFg,
            [menuPopupBg, menuPopupHoverBg],
            fallbackContrastTarget,
            4.5);
        var menuPopupMutedFg = ThemeColorHelper.EnsureContrast(
            ThemeColorHelper.Blend(menuPopupFg, menuPopupBg, 0.35),
            menuPopupBg,
            menuPopupFg,
            3.8);
        var menuPopupDisabledFg = ThemeColorHelper.Blend(menuPopupFg, menuPopupBg, 0.55);
        var menuPopupSeparator = ThemeColorHelper.Blend(menuPopupBg, activeFg, 0.16);
        var dangerBase = ThemeColorHelper.ParseColor(isDark ? "#F87171" : "#C62828", menuPopupFg);
        var menuPopupDanger = ThemeColorHelper.EnsureContrastOverAll(
            dangerBase,
            [menuPopupBg, menuPopupHoverBg],
            menuPopupFg,
            4.5);

        // High-tech minimal dialog & command-palette tokens
        var dialogBg = isDark
            ? ThemeColorHelper.Blend(activeBg, activeFg, 0.05)
            : activeBg;
        var dialogHeaderBg = ThemeColorHelper.Blend(dialogBg, activeFg, isDark ? 0.06 : 0.04);
        var dialogCardBg = ThemeColorHelper.Blend(dialogBg, activeFg, isDark ? 0.09 : 0.045);
        var dialogBorder = ThemeColorHelper.Blend(dialogBg, activeFg, isDark ? 0.22 : 0.18);
        var dialogSubtleBorder = ThemeColorHelper.Blend(dialogBg, activeFg, isDark ? 0.13 : 0.10);
        var dialogFg = ThemeColorHelper.EnsureContrastOverAll(
            activeFg,
            [dialogBg, dialogHeaderBg, dialogCardBg],
            fallbackContrastTarget,
            4.5);
        var dialogMutedFg = ThemeColorHelper.EnsureContrastOverAll(
            inactiveFg,
            [dialogBg, dialogHeaderBg, dialogCardBg],
            dialogFg,
            4.5);
        var dialogAccent = ThemeColorHelper.PickVisibleAccent(accentRaw, dialogBg, dialogFg, 3.0);
        var dialogSelectionBg = ThemeColorHelper.Blend(dialogCardBg, dialogAccent, isDark ? 0.26 : 0.16);
        var dialogLink = ThemeColorHelper.EnsureContrastOverAll(
            dialogAccent,
            [dialogBg, dialogHeaderBg, dialogCardBg],
            dialogFg,
            4.5);
        var dialogLinkHoverFg = ThemeColorHelper.EnsureContrastOverAll(
            dialogLink,
            [dialogBg, dialogCardBg, dialogSelectionBg],
            fallbackContrastTarget,
            4.5);
        var dialogKeycapBg = ThemeColorHelper.Blend(dialogCardBg, activeFg, isDark ? 0.10 : 0.07);
        var dialogKeycapBorder = ThemeColorHelper.Blend(dialogCardBg, activeFg, isDark ? 0.25 : 0.22);

        var menuPopupBgBrush = new SolidColorBrush(menuPopupBg);
        var menuPopupBorderBrush = new SolidColorBrush(menuPopupBorder);
        var menuPopupHoverBgBrush = new SolidColorBrush(menuPopupHoverBg);
        var menuPopupFgBrush = new SolidColorBrush(menuPopupFg);
        var menuPopupMutedFgBrush = new SolidColorBrush(menuPopupMutedFg);
        var menuPopupDisabledFgBrush = new SolidColorBrush(menuPopupDisabledFg);
        var menuPopupSeparatorBrush = new SolidColorBrush(menuPopupSeparator);
        var menuPopupDangerBrush = new SolidColorBrush(menuPopupDanger);

        target["MenuPopupBackgroundBrush"] = menuPopupBgBrush;
        target["MenuPopupBorderBrush"] = menuPopupBorderBrush;
        target["MenuPopupHoverBackgroundBrush"] = menuPopupHoverBgBrush;
        target["MenuPopupForegroundBrush"] = menuPopupFgBrush;
        target["MenuPopupMutedForegroundBrush"] = menuPopupMutedFgBrush;
        target["MenuPopupDisabledForegroundBrush"] = menuPopupDisabledFgBrush;
        target["MenuPopupSeparatorBrush"] = menuPopupSeparatorBrush;
        target["MenuPopupDangerBrush"] = menuPopupDangerBrush;

        target["DialogSurfaceBackgroundBrush"] = new SolidColorBrush(dialogBg);
        target["DialogHeaderBackgroundBrush"] = new SolidColorBrush(dialogHeaderBg);
        target["DialogCardBackgroundBrush"] = new SolidColorBrush(dialogCardBg);
        target["DialogBorderBrush"] = new SolidColorBrush(dialogBorder);
        target["DialogSubtleBorderBrush"] = new SolidColorBrush(dialogSubtleBorder);
        target["DialogForegroundBrush"] = new SolidColorBrush(dialogFg);
        target["DialogMutedForegroundBrush"] = new SolidColorBrush(dialogMutedFg);
        target["DialogAccentBrush"] = new SolidColorBrush(dialogAccent);
        target["DialogLinkBrush"] = new SolidColorBrush(dialogLink);
        target["DialogLinkHoverForegroundBrush"] = new SolidColorBrush(dialogLinkHoverFg);
        target["DialogSelectionBackgroundBrush"] = new SolidColorBrush(dialogSelectionBg);
        target["DialogKeycapBackgroundBrush"] = new SolidColorBrush(dialogKeycapBg);
        target["DialogKeycapBorderBrush"] = new SolidColorBrush(dialogKeycapBorder);

        // Avalonia FluentTheme menu & flyout overrides so PopupRoot / MenuFlyoutPresenter follow FileViewTheme.
        target["MenuFlyoutPresenterBackground"] = menuPopupBgBrush;
        target["MenuFlyoutPresenterBorderBrush"] = menuPopupBorderBrush;
        target["MenuFlyoutPresenterBorderThemeThickness"] = new Thickness(1);
        target["MenuFlyoutPresenterThemePadding"] = new Thickness(0, 3);
        target["MenuFlyoutPresenterMinWidth"] = 160d;
        target["MenuFlyoutItemBackground"] = Brushes.Transparent;
        target["MenuFlyoutItemBackgroundPointerOver"] = menuPopupHoverBgBrush;
        target["MenuFlyoutItemBackgroundPressed"] = menuPopupHoverBgBrush;
        target["MenuFlyoutItemForeground"] = menuPopupFgBrush;
        target["MenuFlyoutItemForegroundPointerOver"] = menuPopupFgBrush;
        target["MenuFlyoutItemForegroundPressed"] = menuPopupFgBrush;
        target["MenuFlyoutItemForegroundDisabled"] = menuPopupDisabledFgBrush;
        target["MenuFlyoutItemKeyboardAcceleratorTextForeground"] = menuPopupMutedFgBrush;
        target["MenuFlyoutItemKeyboardAcceleratorTextForegroundPointerOver"] = menuPopupMutedFgBrush;
        target["MenuFlyoutItemKeyboardAcceleratorTextForegroundDisabled"] = menuPopupDisabledFgBrush;
        target["MenuFlyoutSubItemChevron"] = menuPopupMutedFgBrush;
        target["MenuFlyoutSubItemChevronPointerOver"] = menuPopupFgBrush;
        target["MenuFlyoutSeparatorBackground"] = menuPopupSeparatorBrush;
        target["MenuFlyoutItemThemePadding"] = new Thickness(8, 3, 10, 3);
        target["MenuFlyoutItemThemePaddingNarrow"] = new Thickness(8, 3, 10, 3);
        target["MenuFlyoutSeparatorThemePadding"] = new Thickness(6, 3);
        target["MenuBarItemPadding"] = new Thickness(6, 2);
    }
}
