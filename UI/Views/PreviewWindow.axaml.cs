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

namespace CrabCommander.UI.Views;

public partial class PreviewWindow : Window
{
    private Action<double?, double?, double, double>? _saveGeometry;
    private WindowGeometryTracker? _tracker;
    private int? _initialResolvedX;
    private int? _initialResolvedY;
    private bool _canRestorePosition = true;

    public PreviewWindow()
    {
        InitializeComponent();
        PositionChanged += (_, _) => RecordNormalBounds();
        Resized += (_, _) => RecordNormalBounds();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty || e.Property == ClientSizeProperty)
            {
                RecordNormalBounds();
            }
        };
        Opened += (_, _) =>
        {
            if (_canRestorePosition && _initialResolvedX.HasValue && _initialResolvedY.HasValue)
            {
                Position = new PixelPoint(_initialResolvedX.Value, _initialResolvedY.Value);
            }

            _tracker?.EnableTracking();
            Activate();
            FocusPreviewContent();
        };
        Closing += (_, _) => SaveCurrentGeometry();
    }

    public void FocusPreviewContent()
    {
        if (PreviewContent is not null && PreviewContent.Focusable)
        {
            PreviewContent.Focus();
        }
        else
        {
            Focus();
        }
    }

    public void ConfigureGeometry(
        (double? X, double? Y, double? Width, double? Height) saved,
        Action<double?, double?, double, double> saveGeometry,
        Window? ownerWindow = null,
        bool? canRestorePositionOverride = null)
    {
        _saveGeometry = saveGeometry;
        _canRestorePosition = canRestorePositionOverride ?? !WindowGeometryHelper.IsWaylandSession();

        var screensSource = ownerWindow?.Screens ?? Screens;
        var screens = WindowGeometryHelper.CollectScreenDescriptors(screensSource);
        var ownerScreen = ownerWindow is not null
            ? WindowGeometryHelper.ToDescriptor(ownerWindow.Screens?.ScreenFromWindow(ownerWindow))
            : null;

        var savedGeometry = new SavedWindowGeometry(saved.X, saved.Y, saved.Width, saved.Height);
        var placement = WindowGeometryHelper.ResolvePlacement(
            savedGeometry,
            screens,
            ownerScreen,
            canRestorePosition: _canRestorePosition);

        Width = placement.Width;
        Height = placement.Height;
        _initialResolvedX = placement.X;
        _initialResolvedY = placement.Y;

        if (_canRestorePosition && placement.X.HasValue && placement.Y.HasValue)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint(placement.X.Value, placement.Y.Value);
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        _tracker = new WindowGeometryTracker(savedGeometry, placement, _canRestorePosition);
    }

    private void RecordNormalBounds()
    {
        _tracker?.OnBoundsChanged(
            WindowState == WindowState.Normal,
            Position.X,
            Position.Y,
            ClientSize.Width,
            ClientSize.Height);
    }

    private void SaveCurrentGeometry()
    {
        if (_saveGeometry is null || _tracker is null)
        {
            return;
        }

        if (_tracker.TryBuildGeometryToSave(
            WindowState == WindowState.Normal,
            Position.X,
            Position.Y,
            ClientSize.Width,
            ClientSize.Height,
            out var x,
            out var y,
            out var width,
            out var height))
        {
            _saveGeometry(x, y, width, height);
        }
    }
}
