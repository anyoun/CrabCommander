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
using Avalonia.Controls;
using Avalonia.Platform;

namespace CrabCommander.UI.Views;

/// <summary>Physical-pixel rectangle matching Avalonia <c>PixelRect</c> coordinates.</summary>
public readonly record struct ScreenRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public long IntersectArea(ScreenRect other)
    {
        if (IsEmpty || other.IsEmpty)
        {
            return 0;
        }

        var left = Math.Max(X, other.X);
        var top = Math.Max(Y, other.Y);
        var right = Math.Min(Right, other.Right);
        var bottom = Math.Min(Bottom, other.Bottom);
        if (right <= left || bottom <= top)
        {
            return 0;
        }

        return (long)(right - left) * (bottom - top);
    }

    public double DistanceSquaredToPoint(double px, double py)
    {
        var dx = px < X ? X - px : (px > Right ? px - Right : 0d);
        var dy = py < Y ? Y - py : (py > Bottom ? py - Bottom : 0d);
        return (dx * dx) + (dy * dy);
    }
}

/// <summary>Platform-independent screen metadata DTO for testable multi-monitor placement.</summary>
public sealed record ScreenDescriptor(ScreenRect WorkingArea, double Scaling, bool IsPrimary);

/// <summary>Raw persisted window geometry loaded from user settings.</summary>
public readonly record struct SavedWindowGeometry(
    double? X,
    double? Y,
    double? Width,
    double? Height,
    bool IsMaximized = false)
{
    public bool HasAnySavedValue => X.HasValue || Y.HasValue || Width.HasValue || Height.HasValue || IsMaximized;
}

/// <summary>Resolved startup size (logical DIPs) and optional position (physical pixels).</summary>
public readonly record struct ResolvedWindowPlacement(
    double Width,
    double Height,
    int? X,
    int? Y,
    bool UseCenterScreenStartup);

/// <summary>
/// Pure, platform-independent window placement and bounds-clamping logic across multi-monitor
/// topologies, mixed DPI scaling, disconnected displays, and Wayland compositors.
/// </summary>
public static class WindowGeometryHelper
{
    public const double DefaultWidth = 820;
    public const double DefaultHeight = 620;
    public const double DefaultMainWidth = 1100;
    public const double DefaultMainHeight = 720;
    public const double MinWidth = 360;
    public const double MinHeight = 260;
    public const double MinVisibleTitleBarHeightDips = 40;
    public const double MinVisibleHorizontalOverlapDips = 120;
    public const double MaxReasonableLogicalDimension = 16384;

    public static List<ScreenDescriptor> CollectScreenDescriptors(Screens? screens)
    {
        var descriptors = new List<ScreenDescriptor>();
        if (screens is null)
        {
            return descriptors;
        }

        try
        {
            foreach (var screen in screens.All)
            {
                var descriptor = ToDescriptor(screen);
                if (descriptor is not null)
                {
                    descriptors.Add(descriptor);
                }
            }
        }
        catch
        {
        }

        return descriptors;
    }

    public static ScreenDescriptor? ToDescriptor(Screen? screen)
    {
        if (screen is null)
        {
            return null;
        }

        var area = screen.WorkingArea;
        return new ScreenDescriptor(
            new ScreenRect(area.X, area.Y, area.Width, area.Height),
            screen.Scaling,
            screen.IsPrimary);
    }

    /// <summary>
    /// Wayland compositors forbid top-level clients from reading or setting global screen
    /// coordinates; in that environment, size is restored while position stays compositor-managed.
    /// </summary>
    public static bool IsWaylandSession(Func<string, string?>? getEnv = null, bool? isLinux = null)
    {
        if (!(isLinux ?? OperatingSystem.IsLinux()))
        {
            return false;
        }

        getEnv ??= Environment.GetEnvironmentVariable;
        var waylandDisplay = getEnv("WAYLAND_DISPLAY");
        if (string.IsNullOrWhiteSpace(waylandDisplay))
        {
            return false;
        }

        var sessionType = getEnv("XDG_SESSION_TYPE");
        return !string.Equals(sessionType, "x11", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsValidDimension(double? value)
        => value.HasValue && double.IsFinite(value.Value) && value.Value > 0 && value.Value <= MaxReasonableLogicalDimension;

    public static bool IsValidCoordinate(double? value)
        => value.HasValue && double.IsFinite(value.Value);

    public static ResolvedWindowPlacement ResolvePlacement(
        SavedWindowGeometry saved,
        IReadOnlyList<ScreenDescriptor> screens,
        ScreenDescriptor? ownerScreen = null,
        bool canRestorePosition = true,
        double defaultWidth = DefaultWidth,
        double defaultHeight = DefaultHeight)
    {
        var validScreens = NormalizeScreens(screens);
        var normalizedOwner = NormalizeScreen(ownerScreen);
        var fallbackScreen = SelectFallbackScreen(validScreens, normalizedOwner);

        var requestedWidth = IsValidDimension(saved.Width) ? saved.Width!.Value : defaultWidth;
        var requestedHeight = IsValidDimension(saved.Height) ? saved.Height!.Value : defaultHeight;

        if (fallbackScreen is null)
        {
            var fallbackW = Math.Clamp(requestedWidth, MinWidth, MaxReasonableLogicalDimension);
            var fallbackH = Math.Clamp(requestedHeight, MinHeight, MaxReasonableLogicalDimension);
            if (canRestorePosition && IsValidCoordinate(saved.X) && IsValidCoordinate(saved.Y))
            {
                return new ResolvedWindowPlacement(
                    fallbackW,
                    fallbackH,
                    (int)Math.Round(saved.X!.Value),
                    (int)Math.Round(saved.Y!.Value),
                    UseCenterScreenStartup: false);
            }

            return new ResolvedWindowPlacement(fallbackW, fallbackH, null, null, UseCenterScreenStartup: true);
        }

        if (!canRestorePosition)
        {
            var (clampedW, clampedH) = ClampLogicalSize(requestedWidth, requestedHeight, fallbackScreen);
            return new ResolvedWindowPlacement(clampedW, clampedH, null, null, UseCenterScreenStartup: true);
        }

        if (!IsValidCoordinate(saved.X) || !IsValidCoordinate(saved.Y))
        {
            var (clampedW, clampedH) = ClampLogicalSize(requestedWidth, requestedHeight, fallbackScreen);
            var (physW, physH) = ToPhysicalSize(clampedW, clampedH, fallbackScreen.Scaling);
            var area = fallbackScreen.WorkingArea;
            var centeredX = area.X + Math.Max(0, (area.Width - physW) / 2);
            var centeredY = area.Y + Math.Max(0, (area.Height - physH) / 2);
            centeredX = Math.Clamp(centeredX, area.X, Math.Max(area.X, area.Right - physW));
            centeredY = Math.Clamp(centeredY, area.Y, Math.Max(area.Y, area.Bottom - physH));
            return new ResolvedWindowPlacement(clampedW, clampedH, centeredX, centeredY, UseCenterScreenStartup: false);
        }

        var rawX = (int)Math.Round(saved.X!.Value);
        var rawY = (int)Math.Round(saved.Y!.Value);

        var (targetScreen, wasOffScreen) = SelectTargetScreen(
            rawX,
            rawY,
            requestedWidth,
            requestedHeight,
            validScreens,
            fallbackScreen);

        var (finalW, finalH) = ClampLogicalSize(requestedWidth, requestedHeight, targetScreen);
        var (finalPhysW, finalPhysH) = ToPhysicalSize(finalW, finalH, targetScreen.Scaling);
        var targetArea = targetScreen.WorkingArea;

        int clampedX;
        int clampedY;
        if (wasOffScreen)
        {
            clampedX = Math.Clamp(rawX, targetArea.X, Math.Max(targetArea.X, targetArea.Right - finalPhysW));
            clampedY = Math.Clamp(rawY, targetArea.Y, Math.Max(targetArea.Y, targetArea.Bottom - finalPhysH));
        }
        else
        {
            var minTitleBarPx = Math.Min(
                finalPhysH,
                Math.Max(1, (int)Math.Round(MinVisibleTitleBarHeightDips * targetScreen.Scaling)));
            var maxY = Math.Max(targetArea.Y, targetArea.Bottom - minTitleBarPx);
            clampedY = Math.Clamp(rawY, targetArea.Y, maxY);

            var minHorizPx = Math.Min(
                finalPhysW,
                Math.Max(1, (int)Math.Round(MinVisibleHorizontalOverlapDips * targetScreen.Scaling)));
            var minX = targetArea.X - (finalPhysW - minHorizPx);
            var maxX = targetArea.Right - minHorizPx;
            clampedX = minX <= maxX
                ? Math.Clamp(rawX, minX, maxX)
                : targetArea.X;
        }

        return new ResolvedWindowPlacement(finalW, finalH, clampedX, clampedY, UseCenterScreenStartup: false);
    }

    private static List<ScreenDescriptor> NormalizeScreens(IReadOnlyList<ScreenDescriptor>? screens)
    {
        var result = new List<ScreenDescriptor>();
        if (screens is null)
        {
            return result;
        }

        foreach (var s in screens)
        {
            var normalized = NormalizeScreen(s);
            if (normalized is not null)
            {
                result.Add(normalized);
            }
        }

        return result;
    }

    private static ScreenDescriptor? NormalizeScreen(ScreenDescriptor? screen)
    {
        if (screen is null || screen.WorkingArea.IsEmpty)
        {
            return null;
        }

        var scaling = double.IsFinite(screen.Scaling) && screen.Scaling > 0 ? screen.Scaling : 1.0;
        return screen with { Scaling = scaling };
    }

    private static ScreenDescriptor? SelectFallbackScreen(
        IReadOnlyList<ScreenDescriptor> validScreens,
        ScreenDescriptor? ownerScreen)
    {
        if (ownerScreen is not null)
        {
            return ownerScreen;
        }

        foreach (var s in validScreens)
        {
            if (s.IsPrimary)
            {
                return s;
            }
        }

        return validScreens.Count > 0 ? validScreens[0] : null;
    }

    private static (double Width, double Height) ClampLogicalSize(
        double requestedWidth,
        double requestedHeight,
        ScreenDescriptor screen)
    {
        var maxLogicalW = Math.Max(1.0, screen.WorkingArea.Width / screen.Scaling);
        var maxLogicalH = Math.Max(1.0, screen.WorkingArea.Height / screen.Scaling);
        var minW = Math.Min(MinWidth, maxLogicalW);
        var minH = Math.Min(MinHeight, maxLogicalH);
        return (
            Math.Clamp(requestedWidth, minW, maxLogicalW),
            Math.Clamp(requestedHeight, minH, maxLogicalH));
    }

    private static (int PhysicalWidth, int PhysicalHeight) ToPhysicalSize(
        double logicalWidth,
        double logicalHeight,
        double scaling)
        => (
            Math.Max(1, (int)Math.Round(logicalWidth * scaling)),
            Math.Max(1, (int)Math.Round(logicalHeight * scaling)));

    private static (ScreenDescriptor Screen, bool WasOffScreen) SelectTargetScreen(
        int rawX,
        int rawY,
        double requestedWidth,
        double requestedHeight,
        IReadOnlyList<ScreenDescriptor> screens,
        ScreenDescriptor fallbackScreen)
    {
        ScreenDescriptor? bestOverlapScreen = null;
        bool bestHasTitleOverlap = false;
        long bestOverlapArea = 0;
        bool bestIsFallback = false;
        bool bestIsPrimary = false;

        foreach (var screen in screens)
        {
            var (w, h) = ClampLogicalSize(requestedWidth, requestedHeight, screen);
            var (physW, physH) = ToPhysicalSize(w, h, screen.Scaling);
            var windowRect = new ScreenRect(rawX, rawY, physW, physH);
            var overlapArea = windowRect.IntersectArea(screen.WorkingArea);
            if (overlapArea <= 0)
            {
                continue;
            }

            var titleBarPx = Math.Min(
                physH,
                Math.Max(1, (int)Math.Round(MinVisibleTitleBarHeightDips * screen.Scaling)));
            var titleRect = new ScreenRect(rawX, rawY, physW, titleBarPx);
            var hasTitleOverlap = titleRect.IntersectArea(screen.WorkingArea) > 0;
            var isFallback = screen.WorkingArea == fallbackScreen.WorkingArea;

            var better = bestOverlapScreen is null
                || (hasTitleOverlap && !bestHasTitleOverlap)
                || (hasTitleOverlap == bestHasTitleOverlap && overlapArea > bestOverlapArea)
                || (hasTitleOverlap == bestHasTitleOverlap && overlapArea == bestOverlapArea && isFallback && !bestIsFallback)
                || (hasTitleOverlap == bestHasTitleOverlap && overlapArea == bestOverlapArea && isFallback == bestIsFallback && screen.IsPrimary && !bestIsPrimary);

            if (better)
            {
                bestOverlapScreen = screen;
                bestHasTitleOverlap = hasTitleOverlap;
                bestOverlapArea = overlapArea;
                bestIsFallback = isFallback;
                bestIsPrimary = screen.IsPrimary;
            }
        }

        if (bestOverlapScreen is not null)
        {
            return (bestOverlapScreen, WasOffScreen: false);
        }

        // Saved bounds no longer intersect any attached display: fall back to the nearest display.
        var (fallbackW, fallbackH) = ClampLogicalSize(requestedWidth, requestedHeight, fallbackScreen);
        var (fallbackPhysW, fallbackPhysH) = ToPhysicalSize(fallbackW, fallbackH, fallbackScreen.Scaling);
        var centerX = rawX + (fallbackPhysW / 2.0);
        var centerY = rawY + (fallbackPhysH / 2.0);

        ScreenDescriptor nearest = fallbackScreen;
        var nearestDist = double.MaxValue;
        var nearestIsFallback = false;
        var nearestIsPrimary = false;

        foreach (var screen in screens)
        {
            var dist = screen.WorkingArea.DistanceSquaredToPoint(centerX, centerY);
            var isFallback = screen.WorkingArea == fallbackScreen.WorkingArea;
            var better = dist < nearestDist
                || (Math.Abs(dist - nearestDist) < 0.01 && isFallback && !nearestIsFallback)
                || (Math.Abs(dist - nearestDist) < 0.01 && isFallback == nearestIsFallback && screen.IsPrimary && !nearestIsPrimary);
            if (better)
            {
                nearest = screen;
                nearestDist = dist;
                nearestIsFallback = isFallback;
                nearestIsPrimary = screen.IsPrimary;
            }
        }

        return (nearest, WasOffScreen: true);
    }
}

/// <summary>
/// Tracks the last known <c>WindowState.Normal</c> bounds so OS-frame resizing persists actual
/// <c>ClientSize</c>, minimized/maximized states never overwrite restore bounds, and Wayland
/// sessions save updated dimensions without clobbering stored coordinates.
/// </summary>
public sealed class WindowGeometryTracker
{
    private readonly bool _canTrackPosition;
    private bool _trackingEnabled;
    private double? _lastNormalX;
    private double? _lastNormalY;
    private double? _lastNormalWidth;
    private double? _lastNormalHeight;
    private bool _isMaximized;

    public WindowGeometryTracker(
        SavedWindowGeometry initialSaved,
        ResolvedWindowPlacement resolved,
        bool canTrackPosition)
    {
        _canTrackPosition = canTrackPosition;
        _isMaximized = initialSaved.IsMaximized;
        _lastNormalX = WindowGeometryHelper.IsValidCoordinate(initialSaved.X)
            ? initialSaved.X
            : resolved.X;
        _lastNormalY = WindowGeometryHelper.IsValidCoordinate(initialSaved.Y)
            ? initialSaved.Y
            : resolved.Y;
        _lastNormalWidth = WindowGeometryHelper.IsValidDimension(resolved.Width)
            ? resolved.Width
            : (WindowGeometryHelper.IsValidDimension(initialSaved.Width) ? initialSaved.Width : null);
        _lastNormalHeight = WindowGeometryHelper.IsValidDimension(resolved.Height)
            ? resolved.Height
            : (WindowGeometryHelper.IsValidDimension(initialSaved.Height) ? initialSaved.Height : null);
    }

    public void EnableTracking() => _trackingEnabled = true;

    public void OnBoundsChanged(
        bool isNormalState,
        int? posX,
        int? posY,
        double clientWidth,
        double clientHeight)
        => OnStateAndBoundsChanged(
            isNormalState,
            isMaximized: false,
            isMinimized: !isNormalState,
            posX,
            posY,
            clientWidth,
            clientHeight);

    public void OnStateAndBoundsChanged(
        bool isNormalState,
        bool isMaximized,
        bool isMinimized,
        int? posX,
        int? posY,
        double clientWidth,
        double clientHeight)
    {
        if (!_trackingEnabled)
        {
            return;
        }

        if (!isMinimized)
        {
            _isMaximized = isMaximized;
        }

        if (!isNormalState)
        {
            return;
        }

        if (WindowGeometryHelper.IsValidDimension(clientWidth) && WindowGeometryHelper.IsValidDimension(clientHeight))
        {
            _lastNormalWidth = clientWidth;
            _lastNormalHeight = clientHeight;
        }

        if (_canTrackPosition && posX.HasValue && posY.HasValue)
        {
            _lastNormalX = posX.Value;
            _lastNormalY = posY.Value;
        }
    }

    public bool TryBuildGeometryToSave(
        bool isNormalState,
        int? currentPosX,
        int? currentPosY,
        double currentClientWidth,
        double currentClientHeight,
        out double? x,
        out double? y,
        out double width,
        out double height)
        => TryBuildGeometryToSave(
            isNormalState,
            isMaximized: false,
            isMinimized: !isNormalState,
            currentPosX,
            currentPosY,
            currentClientWidth,
            currentClientHeight,
            out x,
            out y,
            out width,
            out height,
            out _);

    public bool TryBuildGeometryToSave(
        bool isNormalState,
        bool isMaximized,
        bool isMinimized,
        int? currentPosX,
        int? currentPosY,
        double currentClientWidth,
        double currentClientHeight,
        out double? x,
        out double? y,
        out double width,
        out double height,
        out bool saveMaximized)
    {
        if (_trackingEnabled && !isMinimized)
        {
            _isMaximized = isMaximized;
        }

        if (isNormalState)
        {
            if (WindowGeometryHelper.IsValidDimension(currentClientWidth) &&
                WindowGeometryHelper.IsValidDimension(currentClientHeight))
            {
                _lastNormalWidth = currentClientWidth;
                _lastNormalHeight = currentClientHeight;
            }

            if (_canTrackPosition && currentPosX.HasValue && currentPosY.HasValue)
            {
                _lastNormalX = currentPosX.Value;
                _lastNormalY = currentPosY.Value;
            }
        }

        if (!WindowGeometryHelper.IsValidDimension(_lastNormalWidth) ||
            !WindowGeometryHelper.IsValidDimension(_lastNormalHeight))
        {
            x = null;
            y = null;
            width = 0;
            height = 0;
            saveMaximized = _isMaximized;
            return false;
        }

        width = _lastNormalWidth!.Value;
        height = _lastNormalHeight!.Value;
        saveMaximized = _isMaximized;
        if (_canTrackPosition)
        {
            x = _lastNormalX;
            y = _lastNormalY;
        }
        else
        {
            x = null;
            y = null;
        }

        return true;
    }
}
