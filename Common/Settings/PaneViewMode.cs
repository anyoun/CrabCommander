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

namespace CrabCommander.Common.Settings;

/// <summary>
/// Display mode for a pane tab's file listing.
/// </summary>
public enum PaneViewMode
{
    Details = 0,
    Thumbnails = 1,
    ThumbnailsOverlay = 2,
}

/// <summary>
/// Serialization, bucket-size quantization, and zoom stepping helpers for <see cref="PaneViewMode"/>.
/// </summary>
public static class PaneViewModeCodec
{
    public const int DefaultThumbnailSize = 128;

    public static IReadOnlyList<int> ThumbnailBuckets { get; } = [64, 128, 256, 512];

    public static IReadOnlyList<int> ThumbnailRequestBuckets { get; } = [64, 128, 256, 512, 1024];

    public static bool IsThumbnailMode(this PaneViewMode mode) =>
        mode is PaneViewMode.Thumbnails or PaneViewMode.ThumbnailsOverlay;

    public static string ToStorageString(PaneViewMode mode) => mode switch
    {
        PaneViewMode.Thumbnails => "thumbnails",
        PaneViewMode.ThumbnailsOverlay => "thumbnails-overlay",
        _ => "details",
    };

    public static PaneViewMode Parse(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "thumbnails" => PaneViewMode.Thumbnails,
        "thumbnails-overlay" => PaneViewMode.ThumbnailsOverlay,
        _ => PaneViewMode.Details,
    };

    /// <summary>
    /// Clamps and snaps an arbitrary pixel size to the nearest supported bucket (<c>64, 128, 256, 512</c>).
    /// </summary>
    public static int QuantizeThumbnailSize(int requestedSize)
    {
        if (requestedSize <= 0)
        {
            return DefaultThumbnailSize;
        }

        var best = ThumbnailBuckets[0];
        var bestDistance = Math.Abs(requestedSize - best);
        for (var i = 1; i < ThumbnailBuckets.Count; i++)
        {
            var bucket = ThumbnailBuckets[i];
            var distance = Math.Abs(requestedSize - bucket);
            if (distance < bestDistance)
            {
                best = bucket;
                bestDistance = distance;
            }
        }

        return best;
    }

    /// <summary>
    /// Resolves the physical pixel bucket to request for a logical DIP preset given the display's
    /// <paramref name="renderScaling"/> factor (e.g. 2.0 on macOS Retina), avoiding upscaled fuzziness.
    /// </summary>
    public static int ResolveRequestBucketSize(int logicalBucketSize, double renderScaling)
    {
        var quantized = QuantizeThumbnailSize(logicalBucketSize);
        var scale = double.IsNaN(renderScaling) || double.IsInfinity(renderScaling)
            ? 1.0
            : Math.Clamp(renderScaling, 1.0, 4.0);
        var targetPx = (int)Math.Ceiling(quantized * scale);

        for (var i = 0; i < ThumbnailRequestBuckets.Count; i++)
        {
            var bucket = ThumbnailRequestBuckets[i];
            if (bucket >= targetPx)
            {
                return bucket;
            }
        }

        return ThumbnailRequestBuckets[^1];
    }

    /// <summary>
    /// Steps to the next larger (<paramref name="delta"/> &gt; 0) or smaller (&lt; 0) thumbnail bucket.
    /// </summary>
    public static int StepThumbnailSize(int currentSize, int delta)
    {
        var quantized = QuantizeThumbnailSize(currentSize);
        var idx = 0;
        for (var i = 0; i < ThumbnailBuckets.Count; i++)
        {
            if (ThumbnailBuckets[i] == quantized)
            {
                idx = i;
                break;
            }
        }

        var nextIdx = Math.Clamp(idx + Math.Sign(delta), 0, ThumbnailBuckets.Count - 1);
        return ThumbnailBuckets[nextIdx];
    }
}
