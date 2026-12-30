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
using System.Globalization;
using System.Linq;
using CrabCommander.Common.Settings;
using CrabCommander.UI.ViewModels;

namespace CrabCommander.UI.Models;

/// <summary>Horizontal text alignment inside a file-list column and its header.</summary>
public enum FileColumnAlignment
{
    Left,
    Right,
}

/// <summary>
/// Declarative descriptor for one column in the file list: its stable id (used for persistence),
/// header label, alignment, sizing hint, cell formatter, and sort comparer. Additional built-in or
/// user-configured columns plug into this same model without changing view rendering logic.
/// </summary>
public sealed class FileColumnDefinition
{
    public FileColumnDefinition(
        string id,
        string title,
        FileColumnAlignment alignment,
        SortDirection defaultSortDirection,
        bool isStarSized,
        double minWidth,
        Func<FileViewModel, string> formatCell,
        IComparer<FileViewModel> comparer)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("A column definition requires a non-empty id.", nameof(id));
        }

        Id = id;
        Title = title ?? id;
        Alignment = alignment;
        DefaultSortDirection = defaultSortDirection;
        IsStarSized = isStarSized;
        MinWidth = minWidth;
        FormatCell = formatCell ?? throw new ArgumentNullException(nameof(formatCell));
        Comparer = comparer ?? throw new ArgumentNullException(nameof(comparer));
    }

    public string Id { get; }

    public string Title { get; }

    public FileColumnAlignment Alignment { get; }

    public SortDirection DefaultSortDirection { get; }

    public bool IsStarSized { get; }

    public double MinWidth { get; }

    public Func<FileViewModel, string> FormatCell { get; }

    public IComparer<FileViewModel> Comparer { get; }
}

/// <summary>Concrete horizontal pixel/DIP span resolved for a column within the file view.</summary>
public readonly record struct ResolvedFileColumn(FileColumnDefinition Column, double X, double Width);

/// <summary>Catalog of built-in file list columns and standard column sets.</summary>
public static class FileColumns
{
    public static FileColumnDefinition Name { get; } = new(
        FileColumnIds.Name,
        "Name",
        FileColumnAlignment.Left,
        SortDirection.Ascending,
        isStarSized: true,
        minWidth: 100,
        formatCell: static f => f.Name,
        comparer: Comparer<FileViewModel>.Create(CompareNames));

    public static FileColumnDefinition Size { get; } = new(
        FileColumnIds.Size,
        "Size",
        FileColumnAlignment.Right,
        SortDirection.Descending,
        isStarSized: false,
        minWidth: 68,
        formatCell: static f => f.Size,
        comparer: Comparer<FileViewModel>.Create(static (a, b) => a.SizeBytes.CompareTo(b.SizeBytes)));

    public static FileColumnDefinition Modified { get; } = new(
        FileColumnIds.Modified,
        "Modified",
        FileColumnAlignment.Right,
        SortDirection.Descending,
        isStarSized: false,
        minWidth: 136,
        formatCell: static f => f.LastWriteTime,
        comparer: Comparer<FileViewModel>.Create(static (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc)));

    public static FileColumnDefinition Extension { get; } = new(
        FileColumnIds.Extension,
        "Ext",
        FileColumnAlignment.Left,
        SortDirection.Ascending,
        isStarSized: false,
        minWidth: 56,
        formatCell: static f => f.Extension,
        comparer: Comparer<FileViewModel>.Create(static (a, b) =>
            string.Compare(a.Extension, b.Extension, StringComparison.OrdinalIgnoreCase)));

    public static FileColumnDefinition Type { get; } = new(
        FileColumnIds.Type,
        "Type",
        FileColumnAlignment.Left,
        SortDirection.Ascending,
        isStarSized: false,
        minWidth: 84,
        formatCell: static f => f.TypeName,
        comparer: Comparer<FileViewModel>.Create(static (a, b) =>
            string.Compare(a.TypeName, b.TypeName, StringComparison.OrdinalIgnoreCase)));

    public static FileColumnDefinition Location { get; } = new(
        FileColumnIds.Location,
        "Location",
        FileColumnAlignment.Left,
        SortDirection.Ascending,
        isStarSized: false,
        minWidth: 120,
        formatCell: static f => f is SearchResultFileViewModel sr ? sr.Location : string.Empty,
        comparer: Comparer<FileViewModel>.Create(static (a, b) =>
            string.Compare(
                (a as SearchResultFileViewModel)?.Location ?? string.Empty,
                (b as SearchResultFileViewModel)?.Location ?? string.Empty,
                StringComparison.OrdinalIgnoreCase)));

    public static FileColumnDefinition Hits { get; } = new(
        FileColumnIds.Hits,
        "Hits",
        FileColumnAlignment.Right,
        SortDirection.Descending,
        isStarSized: false,
        minWidth: 52,
        formatCell: static f => f is SearchResultFileViewModel sr && sr.HitCount > 0
            ? sr.HitCount.ToString(CultureInfo.InvariantCulture)
            : string.Empty,
        comparer: Comparer<FileViewModel>.Create(static (a, b) =>
            ((a as SearchResultFileViewModel)?.HitCount ?? 0).CompareTo((b as SearchResultFileViewModel)?.HitCount ?? 0)));

    public static FileColumnDefinition FileSystem { get; } = new(
        FileColumnIds.FileSystem,
        "File system",
        FileColumnAlignment.Left,
        SortDirection.Ascending,
        isStarSized: false,
        minWidth: 80,
        formatCell: static f => f is DriveFileViewModel drive ? drive.FileSystemName : string.Empty,
        comparer: Comparer<FileViewModel>.Create(static (a, b) =>
            string.Compare(
                (a as DriveFileViewModel)?.FileSystemName ?? string.Empty,
                (b as DriveFileViewModel)?.FileSystemName ?? string.Empty,
                StringComparison.OrdinalIgnoreCase)));

    public static FileColumnDefinition FreeSpace { get; } = new(
        FileColumnIds.FreeSpace,
        "Free space",
        FileColumnAlignment.Right,
        SortDirection.Descending,
        isStarSized: false,
        minWidth: 84,
        formatCell: static f => f is DriveFileViewModel drive ? drive.FreeSpace : string.Empty,
        comparer: Comparer<FileViewModel>.Create(static (a, b) =>
            ((a as DriveFileViewModel)?.FreeBytes ?? -1L).CompareTo((b as DriveFileViewModel)?.FreeBytes ?? -1L)));

    public static FileColumnDefinition TotalSize { get; } = new(
        FileColumnIds.TotalSize,
        "Total size",
        FileColumnAlignment.Right,
        SortDirection.Descending,
        isStarSized: false,
        minWidth: 84,
        formatCell: static f => f is DriveFileViewModel drive ? drive.TotalSize : string.Empty,
        comparer: Comparer<FileViewModel>.Create(static (a, b) =>
            ((a as DriveFileViewModel)?.TotalBytes ?? -1L).CompareTo((b as DriveFileViewModel)?.TotalBytes ?? -1L)));

    /// <summary>Default visible columns for dual-pane browsing.</summary>
    public static IReadOnlyList<FileColumnDefinition> DefaultColumns { get; } = [Name, Size, Modified];

    /// <summary>Columns displayed when inline file-name/metadata search is active.</summary>
    public static IReadOnlyList<FileColumnDefinition> FileSearchColumns { get; } = [Name, Location, Size, Modified];

    /// <summary>Columns displayed when inline content search is active.</summary>
    public static IReadOnlyList<FileColumnDefinition> ContentSearchColumns { get; } = [Name, Location, Hits, Size, Modified];

    /// <summary>Columns displayed when browsing the synthetic This PC (<c>computer://</c>) root.</summary>
    public static IReadOnlyList<FileColumnDefinition> ThisPcColumns { get; } = [Name, Type, FileSystem, FreeSpace, TotalSize];

    /// <summary>All built-in columns available for display and sorting.</summary>
    public static IReadOnlyList<FileColumnDefinition> AllBuiltIn { get; } =
        [Name, Size, Modified, Extension, Type, Location, Hits, FileSystem, FreeSpace, TotalSize];

    /// <summary>Resolves a built-in column definition by id, or null if unknown.</summary>
    public static FileColumnDefinition? FindBuiltIn(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        foreach (var column in AllBuiltIn)
        {
            if (string.Equals(column.Id, id, StringComparison.OrdinalIgnoreCase))
            {
                return column;
            }
        }

        return null;
    }

    internal static int CompareNames(FileViewModel a, FileViewModel b)
    {
        var aName = a.Name;
        var bName = b.Name;
        var cmp = string.Compare(aName, bName, StringComparison.OrdinalIgnoreCase);
        return cmp != 0 ? cmp : string.CompareOrdinal(aName, bName);
    }
}

/// <summary>
/// Sorts directory entries according to any <see cref="FileColumnDefinition"/> while keeping the
/// <c>..</c> parent row first and grouping directories ahead of plain files.
/// </summary>
public static class FileColumnSorter
{
    public static IReadOnlyList<FileViewModel> Sort(
        IReadOnlyList<FileViewModel> entries,
        TabSortSpec sort,
        IReadOnlyList<FileColumnDefinition> columns)
    {
        if (!sort.IsSorted || entries.Count <= 1)
        {
            return entries;
        }

        var column = FindColumn(sort.ColumnId, columns);
        if (column is null)
        {
            return entries;
        }

        var count = entries.Count;
        var hasMatchLines = false;
        for (var i = 0; i < count; i++)
        {
            if (entries[i] is SearchMatchLineFileViewModel or SearchMoreMatchesRowViewModel)
            {
                hasMatchLines = true;
                break;
            }
        }

        if (hasMatchLines)
        {
            return SortGroupedSearchResults(entries, column, sort.Direction == SortDirection.Descending);
        }

        var parentCount = 0;
        for (var i = 0; i < count; i++)
        {
            if (entries[i] is ParentDirectoryFileViewModel)
            {
                parentCount++;
            }
        }

        if (count - parentCount <= 1)
        {
            return entries;
        }

        var result = new FileViewModel[count];
        if (parentCount == 0)
        {
            if (entries is ICollection<FileViewModel> collection)
            {
                collection.CopyTo(result, 0);
            }
            else
            {
                for (var i = 0; i < count; i++)
                {
                    result[i] = entries[i];
                }
            }
        }
        else
        {
            var parentIdx = 0;
            var sortableIdx = parentCount;
            for (var i = 0; i < count; i++)
            {
                var entry = entries[i];
                if (entry is ParentDirectoryFileViewModel)
                {
                    result[parentIdx++] = entry;
                }
                else
                {
                    result[sortableIdx++] = entry;
                }
            }
        }

        var descending = sort.Direction == SortDirection.Descending;
        var sortableSpan = result.AsSpan(parentCount);
        if (ReferenceEquals(column, FileColumns.Name))
        {
            sortableSpan.Sort(new NameEntryComparer(descending));
        }
        else if (ReferenceEquals(column, FileColumns.Size))
        {
            sortableSpan.Sort(new SizeEntryComparer(descending));
        }
        else if (ReferenceEquals(column, FileColumns.Modified))
        {
            sortableSpan.Sort(new ModifiedEntryComparer(descending));
        }
        else
        {
            sortableSpan.Sort(new CustomColumnEntryComparer(column.Comparer, descending));
        }

        return result;
    }

    private static IReadOnlyList<FileViewModel> SortGroupedSearchResults(
        IReadOnlyList<FileViewModel> entries,
        FileColumnDefinition column,
        bool descending)
    {
        var parents = new List<FileViewModel>(entries.Count);
        var childrenByParent = new Dictionary<SearchResultFileViewModel, List<SearchMatchLineFileViewModel>>(
            ReferenceEqualityComparer.Instance);
        var moreMatchesByParent = new Dictionary<SearchResultFileViewModel, SearchMoreMatchesRowViewModel>(
            ReferenceEqualityComparer.Instance);

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry is ParentDirectoryFileViewModel)
            {
                continue;
            }

            if (entry is SearchMatchLineFileViewModel matchLine)
            {
                if (!childrenByParent.TryGetValue(matchLine.ParentResult, out var list))
                {
                    list = [];
                    childrenByParent[matchLine.ParentResult] = list;
                }

                list.Add(matchLine);
            }
            else if (entry is SearchMoreMatchesRowViewModel moreMatches)
            {
                moreMatchesByParent[moreMatches.ParentResult] = moreMatches;
            }
            else
            {
                parents.Add(entry);
            }
        }

        var parentArray = parents.ToArray();
        if (parentArray.Length > 1)
        {
            var span = parentArray.AsSpan();
            if (ReferenceEquals(column, FileColumns.Name))
            {
                span.Sort(new NameEntryComparer(descending));
            }
            else if (ReferenceEquals(column, FileColumns.Size))
            {
                span.Sort(new SizeEntryComparer(descending));
            }
            else if (ReferenceEquals(column, FileColumns.Modified))
            {
                span.Sort(new ModifiedEntryComparer(descending));
            }
            else
            {
                span.Sort(new CustomColumnEntryComparer(column.Comparer, descending));
            }
        }

        var parentSet = new HashSet<SearchResultFileViewModel>(ReferenceEqualityComparer.Instance);
        var flattened = new List<FileViewModel>(entries.Count);
        foreach (var parent in parentArray)
        {
            flattened.Add(parent);
            if (parent is SearchResultFileViewModel sr)
            {
                parentSet.Add(sr);
                if (childrenByParent.TryGetValue(sr, out var childLines))
                {
                    flattened.AddRange(childLines);
                }

                if (moreMatchesByParent.TryGetValue(sr, out var moreRow))
                {
                    flattened.Add(moreRow);
                }
            }
        }

        foreach (var (parentResult, childLines) in childrenByParent)
        {
            if (!parentSet.Contains(parentResult))
            {
                flattened.AddRange(childLines);
                if (moreMatchesByParent.TryGetValue(parentResult, out var orphanMore))
                {
                    flattened.Add(orphanMore);
                }
            }
        }

        foreach (var (parentResult, moreRow) in moreMatchesByParent)
        {
            if (!parentSet.Contains(parentResult) && !childrenByParent.ContainsKey(parentResult))
            {
                flattened.Add(moreRow);
            }
        }

        return flattened;
    }

    private readonly struct NameEntryComparer(bool descending) : IComparer<FileViewModel>
    {
        public int Compare(FileViewModel? a, FileViewModel? b)
        {
            if (ReferenceEquals(a, b)) return 0;
            if (a is null) return -1;
            if (b is null) return 1;

            var aDir = a.IsDirectory;
            var bDir = b.IsDirectory;
            if (aDir != bDir)
            {
                return aDir ? -1 : 1;
            }

            var cmp = FileColumns.CompareNames(a, b);
            return descending ? -cmp : cmp;
        }
    }

    private readonly struct SizeEntryComparer(bool descending) : IComparer<FileViewModel>
    {
        public int Compare(FileViewModel? a, FileViewModel? b)
        {
            if (ReferenceEquals(a, b)) return 0;
            if (a is null) return -1;
            if (b is null) return 1;

            var aDir = a.IsDirectory;
            var bDir = b.IsDirectory;
            if (aDir != bDir)
            {
                return aDir ? -1 : 1;
            }

            var cmp = a.SizeBytes.CompareTo(b.SizeBytes);
            if (cmp != 0)
            {
                return descending ? -cmp : cmp;
            }

            return FileColumns.CompareNames(a, b);
        }
    }

    private readonly struct ModifiedEntryComparer(bool descending) : IComparer<FileViewModel>
    {
        public int Compare(FileViewModel? a, FileViewModel? b)
        {
            if (ReferenceEquals(a, b)) return 0;
            if (a is null) return -1;
            if (b is null) return 1;

            var aDir = a.IsDirectory;
            var bDir = b.IsDirectory;
            if (aDir != bDir)
            {
                return aDir ? -1 : 1;
            }

            var cmp = a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc);
            if (cmp != 0)
            {
                return descending ? -cmp : cmp;
            }

            return FileColumns.CompareNames(a, b);
        }
    }

    private readonly struct CustomColumnEntryComparer(IComparer<FileViewModel> columnComparer, bool descending)
        : IComparer<FileViewModel>
    {
        public int Compare(FileViewModel? a, FileViewModel? b)
        {
            if (ReferenceEquals(a, b)) return 0;
            if (a is null) return -1;
            if (b is null) return 1;

            var aDir = a.IsDirectory;
            var bDir = b.IsDirectory;
            if (aDir != bDir)
            {
                return aDir ? -1 : 1;
            }

            var cmp = columnComparer.Compare(a, b);
            if (cmp != 0)
            {
                return descending ? (cmp < 0 ? 1 : -1) : (cmp < 0 ? -1 : 1);
            }

            return FileColumns.CompareNames(a, b);
        }
    }

    private static FileColumnDefinition? FindColumn(string columnId, IReadOnlyList<FileColumnDefinition> columns)
    {
        foreach (var col in columns)
        {
            if (string.Equals(col.Id, columnId, StringComparison.OrdinalIgnoreCase))
            {
                return col;
            }
        }

        return FileColumns.FindBuiltIn(columnId);
    }
}
