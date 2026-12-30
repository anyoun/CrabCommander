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
using Avalonia.Media;

namespace CrabCommander.UI.Themes;

/// <summary>
/// Shared color parsing, opaque blending, and WCAG contrast helpers for theme-aware chrome controls.
/// </summary>
internal static class ThemeColorHelper
{
    public static Color ParseColor(string? value, Color fallback) =>
        !string.IsNullOrWhiteSpace(value) && Color.TryParse(value, out var parsed) ? parsed : fallback;

    public static Color Blend(Color from, Color to, double ratio)
    {
        var clamped = Math.Clamp(ratio, 0.0, 1.0);
        var r = (byte)Math.Round(from.R + (to.R - from.R) * clamped);
        var g = (byte)Math.Round(from.G + (to.G - from.G) * clamped);
        var b = (byte)Math.Round(from.B + (to.B - from.B) * clamped);
        return Color.FromRgb(r, g, b);
    }

    public static double ContrastRatio(Color first, Color second)
    {
        static double Luminance(Color color)
        {
            static double Linearize(byte channel)
            {
                var v = channel / 255.0;
                return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
            }

            return 0.2126 * Linearize(color.R) + 0.7152 * Linearize(color.G) + 0.0722 * Linearize(color.B);
        }

        var l1 = Luminance(first);
        var l2 = Luminance(second);
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }

    public static Color PickVisibleAccent(Color accent, Color background, Color fallback, double minContrast = 3.0) =>
        ContrastRatio(accent, background) >= minContrast ? accent : fallback;

    public static Color EnsureContrast(Color foreground, Color background, Color fallback, double minContrast = 4.5)
    {
        if (ContrastRatio(foreground, background) >= minContrast)
        {
            return foreground;
        }

        var target = ContrastRatio(fallback, background) >= minContrast
            ? fallback
            : ContrastRatio(Colors.White, background) >= ContrastRatio(Colors.Black, background)
                ? Colors.White
                : Colors.Black;

        var low = 0.0;
        var high = 1.0;
        var best = target;

        for (var i = 0; i < 12; i++)
        {
            var mid = (low + high) / 2.0;
            var candidate = Blend(foreground, target, mid);
            if (ContrastRatio(candidate, background) >= minContrast)
            {
                best = candidate;
                high = mid;
            }
            else
            {
                low = mid;
            }
        }

        return best;
    }

    public static Color EnsureContrastOverAll(
        Color foreground,
        ReadOnlySpan<Color> backgrounds,
        Color fallback,
        double minContrast = 4.5)
    {
        if (backgrounds.IsEmpty)
        {
            return foreground;
        }

        if (MeetsAll(foreground, backgrounds, minContrast))
        {
            return foreground;
        }

        Color target;
        if (MeetsAll(fallback, backgrounds, minContrast))
        {
            target = fallback;
        }
        else
        {
            var whiteMin = MinContrast(Colors.White, backgrounds);
            var blackMin = MinContrast(Colors.Black, backgrounds);
            target = whiteMin >= blackMin ? Colors.White : Colors.Black;
        }

        var low = 0.0;
        var high = 1.0;
        var best = target;

        for (var i = 0; i < 14; i++)
        {
            var mid = (low + high) / 2.0;
            var candidate = Blend(foreground, target, mid);
            if (MeetsAll(candidate, backgrounds, minContrast))
            {
                best = candidate;
                high = mid;
            }
            else
            {
                low = mid;
            }
        }

        return best;

        static bool MeetsAll(Color fg, ReadOnlySpan<Color> bgs, double min)
        {
            foreach (var bg in bgs)
            {
                if (ContrastRatio(fg, bg) < min)
                {
                    return false;
                }
            }

            return true;
        }

        static double MinContrast(Color fg, ReadOnlySpan<Color> bgs)
        {
            var min = double.MaxValue;
            foreach (var bg in bgs)
            {
                var ratio = ContrastRatio(fg, bg);
                if (ratio < min)
                {
                    min = ratio;
                }
            }

            return min;
        }
    }
}
