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
using System.Text;
using CrabCommander.Common;

namespace CrabCommander.UI.Utils;

public sealed record BreadcrumbSegment(string Name, string FullPath, bool IsCurrent);

public sealed record BreadcrumbOverflowResult(int FirstVisibleIndex, bool HasOverflow);

public static class PathBreadcrumbParser
{
    public static IReadOnlyList<BreadcrumbSegment> Parse(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return Array.Empty<BreadcrumbSegment>();
        }

        var trimmed = path.Trim();
        if (trimmed.Length == 0)
        {
            return Array.Empty<BreadcrumbSegment>();
        }

        if (FileSystemPath.IsComputerRoot(trimmed))
        {
            return [new BreadcrumbSegment(FileSystemPath.ComputerRootDisplayName, FileSystemPath.ComputerRootPath, IsCurrent: true)];
        }

        if (IsUncPath(trimmed))
        {
            return ParseUncPath(trimmed);
        }

        if (IsDrivePath(trimmed))
        {
            return ParseDrivePath(trimmed);
        }

        return ParseUnixPath(trimmed);
    }

    public static BreadcrumbOverflowResult ComputeOverflow(
        IReadOnlyList<double> segmentWidths,
        double availableWidth,
        double overflowButtonWidth,
        double separatorWidth)
    {
        if (segmentWidths is null || segmentWidths.Count == 0)
        {
            return new BreadcrumbOverflowResult(0, false);
        }

        if (availableWidth <= 0)
        {
            return new BreadcrumbOverflowResult(segmentWidths.Count - 1, segmentWidths.Count > 1);
        }

        var totalWidth = SumRangeWidth(segmentWidths, 0, separatorWidth);
        if (totalWidth <= availableWidth)
        {
            return new BreadcrumbOverflowResult(0, false);
        }

        for (var firstVisible = 1; firstVisible < segmentWidths.Count; firstVisible++)
        {
            var needed = overflowButtonWidth + separatorWidth + SumRangeWidth(segmentWidths, firstVisible, separatorWidth);
            if (needed <= availableWidth)
            {
                return new BreadcrumbOverflowResult(firstVisible, true);
            }
        }

        return new BreadcrumbOverflowResult(segmentWidths.Count - 1, segmentWidths.Count > 1);
    }

    private static double SumRangeWidth(IReadOnlyList<double> segmentWidths, int startIndex, double separatorWidth)
    {
        var total = 0d;
        for (var i = startIndex; i < segmentWidths.Count; i++)
        {
            if (i > startIndex)
            {
                total += separatorWidth;
            }
            total += segmentWidths[i];
        }
        return total;
    }

    private static bool IsUncPath(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal) ||
        path.StartsWith("//", StringComparison.Ordinal);

    private static bool IsDrivePath(string path) =>
        path.Length >= 2 &&
        char.IsAsciiLetter(path[0]) &&
        path[1] == ':';

    private static IReadOnlyList<BreadcrumbSegment> ParseUnixPath(string path)
    {
        var segments = new List<BreadcrumbSegment>();
        var isRooted = path.StartsWith('/');
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (isRooted)
        {
            segments.Add(new BreadcrumbSegment("/", "/", parts.Length == 0));
        }

        var builder = new StringBuilder(path.Length);
        if (isRooted)
        {
            builder.Append('/');
        }

        for (var i = 0; i < parts.Length; i++)
        {
            if (builder.Length > 0 && builder[^1] != '/')
            {
                builder.Append('/');
            }
            builder.Append(parts[i]);
            segments.Add(new BreadcrumbSegment(parts[i], builder.ToString(), i == parts.Length - 1));
        }

        return segments;
    }

    private static IReadOnlyList<BreadcrumbSegment> ParseDrivePath(string path)
    {
        var sep = path.Contains('/') && !path.Contains('\\') ? '/' : '\\';
        var rootLabel = $"{char.ToUpperInvariant(path[0])}:{sep}";
        var rest = path[2..].TrimStart('\\', '/');
        var parts = rest.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);

        var segments = new List<BreadcrumbSegment>(1 + parts.Length)
        {
            new(rootLabel, rootLabel, parts.Length == 0),
        };

        var builder = new StringBuilder(path.Length);
        builder.Append(rootLabel);

        for (var i = 0; i < parts.Length; i++)
        {
            if (builder.Length > 0 && builder[^1] != sep)
            {
                builder.Append(sep);
            }
            builder.Append(parts[i]);
            segments.Add(new BreadcrumbSegment(parts[i], builder.ToString(), i == parts.Length - 1));
        }

        return segments;
    }

    private static IReadOnlyList<BreadcrumbSegment> ParseUncPath(string path)
    {
        var sep = path.StartsWith("//", StringComparison.Ordinal) ? '/' : '\\';
        var prefix = $"{sep}{sep}";
        var trimmed = path.TrimStart('\\', '/');
        var parts = trimmed.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length == 0)
        {
            return [new BreadcrumbSegment(prefix, prefix, true)];
        }

        var segments = new List<BreadcrumbSegment>(parts.Length);
        if (parts.Length == 1)
        {
            var serverPath = prefix + parts[0];
            segments.Add(new BreadcrumbSegment(serverPath, serverPath, true));
            return segments;
        }

        var shareRoot = $"{prefix}{parts[0]}{sep}{parts[1]}";
        segments.Add(new BreadcrumbSegment(shareRoot, shareRoot, parts.Length == 2));

        var builder = new StringBuilder(path.Length);
        builder.Append(shareRoot);
        for (var i = 2; i < parts.Length; i++)
        {
            builder.Append(sep).Append(parts[i]);
            segments.Add(new BreadcrumbSegment(parts[i], builder.ToString(), i == parts.Length - 1));
        }

        return segments;
    }
}
