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
using System.IO;
using CrabCommander.Common;

namespace CrabCommander.Common.Search.Adapters;

internal static class AdapterEntryStat
{
    public static FileOrDirectory? TryStat(string fullPath, bool followSymlinks)
    {
        try
        {
            var attrs = File.GetAttributes(fullPath);
            if (!followSymlinks && (attrs & FileAttributes.ReparsePoint) != 0)
            {
                return null;
            }

            var isDir = (attrs & FileAttributes.Directory) != 0;
            var name = Path.GetFileName(fullPath);
            if (string.IsNullOrEmpty(name))
            {
                name = fullPath;
            }

            if (isDir)
            {
                var info = new DirectoryInfo(fullPath);
                return new FileOrDirectory
                {
                    Name = name,
                    FullPath = fullPath,
                    LastWriteTime = LocalFileProvider.ToSafeTimestamp(info.LastWriteTimeUtc),
                    Directory = new Directory(),
                };
            }

            var fileInfo = new FileInfo(fullPath);
            return new FileOrDirectory
            {
                Name = name,
                FullPath = fullPath,
                LastWriteTime = LocalFileProvider.ToSafeTimestamp(fileInfo.LastWriteTimeUtc),
                File = new PlainFile
                {
                    SizeBytes = Math.Max(0L, fileInfo.Length),
                    IsExecutable = ResolveIsExecutable(fileInfo),
                },
            };
        }
        catch
        {
            return null;
        }
    }

    private static bool ResolveIsExecutable(FileInfo fileInfo)
    {
        if (OperatingSystem.IsWindows())
        {
            return FileTypes.IsWindowsExecutableExtension(Path.GetExtension(fileInfo.Name.AsSpan()));
        }

        try
        {
            const UnixFileMode execute =
                UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            return (fileInfo.UnixFileMode & execute) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
