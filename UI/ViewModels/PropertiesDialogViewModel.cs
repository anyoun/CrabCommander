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
using System.Linq;
using System.Reactive;
using CrabCommander.Common;
using CrabCommander.UI.Themes;
using HanumanInstitute.MvvmDialogs;
using ReactiveUI;

namespace CrabCommander.UI.ViewModels;

public sealed record PropertyEntry(string Label, string Value, bool IsMonospace = false, bool CanCopy = false);

public class PropertiesDialogViewModel : ViewModelBase, IModalDialogViewModel, ICloseable
{
    public string Title { get; }

    public string IconGlyph { get; }

    public string ItemName { get; }

    public string ItemType { get; }

    public string FullPath { get; }

    public string SizeDisplay { get; }

    public string ModifiedDisplay { get; }

    public int ItemCount { get; }

    public int FileCount { get; }

    public int FolderCount { get; }

    public long TotalBytes { get; }

    public IReadOnlyList<PropertyEntry> Details { get; }

    public bool? DialogResult { get; set; }

    public event EventHandler? RequestClose;

    public ReactiveCommand<Unit, Unit> CloseCommand { get; }

    public PropertiesDialogViewModel(IReadOnlyList<FileViewModel> items, string? currentDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(items);

        ItemCount = items.Count;
        FileCount = items.Count(i => !i.IsDirectory);
        FolderCount = items.Count(i => i.IsDirectory);
        TotalBytes = items.Where(i => !i.IsDirectory).Sum(i => Math.Max(0L, i.SizeBytes));

        if (items.Count == 1)
        {
            var item = items[0];
            Title = $"{item.Name} Properties";
            IconGlyph = item.Icon;
            ItemName = item.Name;
            FullPath = item.FullPath;

            if (item is DriveFileViewModel drive)
            {
                ItemType = string.IsNullOrWhiteSpace(drive.FileSystemName)
                    ? drive.DriveTypeLabel
                    : $"{drive.DriveTypeLabel} ({drive.FileSystemName})";
                SizeDisplay = FormatDriveCapacity(drive);
                ModifiedDisplay = "—";
            }
            else
            {
                ItemType = item is ParentDirectoryFileViewModel
                    ? "Parent Folder"
                    : item.IsDirectory
                        ? "Folder"
                        : string.IsNullOrEmpty(item.Extension)
                            ? "File"
                            : $"{item.Extension.ToUpperInvariant()} File";
                SizeDisplay = item.IsDirectory
                    ? "Folder"
                    : $"{ByteSizeFormatter.Format(Math.Max(0L, item.SizeBytes))} ({Math.Max(0L, item.SizeBytes):N0} bytes)";
                ModifiedDisplay = item.LastWriteTimeUtc == DateTime.MinValue
                    ? "Unknown"
                    : item.LastWriteTime;
            }
        }
        else if (items.Count > 1 && items.All(static i => i is DriveFileViewModel))
        {
            var drives = items.Cast<DriveFileViewModel>().ToList();
            Title = $"{drives.Count} Drives Properties";
            IconGlyph = UiIcons.HardDrive;
            ItemName = $"{drives.Count} selected drives";
            ItemType = $"{drives.Count} drives";
            FullPath = currentDirectory ?? string.Empty;

            var totalCapacity = drives.Where(d => d.TotalBytes.HasValue).Sum(d => Math.Max(0L, d.TotalBytes!.Value));
            var totalFree = drives.Where(d => d.FreeBytes.HasValue).Sum(d => Math.Max(0L, d.FreeBytes!.Value));
            var hasTotal = drives.Any(d => d.TotalBytes.HasValue);
            var hasFree = drives.Any(d => d.FreeBytes.HasValue);
            SizeDisplay = hasTotal && hasFree
                ? $"{ByteSizeFormatter.Format(totalFree)} free of {ByteSizeFormatter.Format(totalCapacity)}"
                : hasTotal
                    ? ByteSizeFormatter.Format(totalCapacity)
                    : "—";
            ModifiedDisplay = "—";
        }
        else
        {
            Title = $"{items.Count} Items Properties";
            IconGlyph = UiIcons.FolderOpen;
            ItemName = $"{items.Count} selected items";
            ItemType = $"{FileCount} file(s), {FolderCount} folder(s)";
            FullPath = currentDirectory ?? string.Empty;
            SizeDisplay = $"{ByteSizeFormatter.Format(TotalBytes)} ({TotalBytes:N0} bytes in files)";
            ModifiedDisplay = "Multiple items";
        }

        Details =
        [
            new("Name", ItemName),
            new("Type", ItemType),
            new("Location", FullPath, IsMonospace: true, CanCopy: !string.IsNullOrWhiteSpace(FullPath)),
            new("Size", SizeDisplay, IsMonospace: true),
            new("Modified", ModifiedDisplay, IsMonospace: true),
        ];

        CloseCommand = ReactiveCommand.Create(() =>
        {
            DialogResult = true;
            RequestClose?.Invoke(this, EventArgs.Empty);
        });
    }

    private static string FormatDriveCapacity(DriveFileViewModel drive)
    {
        if (!drive.IsReady)
        {
            return "Not ready";
        }

        if (drive.FreeBytes is not null && drive.TotalBytes is not null)
        {
            return $"{drive.FreeSpace} free of {drive.TotalSize}";
        }

        if (drive.TotalBytes is not null)
        {
            return drive.TotalSize;
        }

        if (drive.FreeBytes is not null)
        {
            return $"{drive.FreeSpace} free";
        }

        return "—";
    }
}
