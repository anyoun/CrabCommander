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

using System.Formats.Tar;
using System.IO.Compression;
using CrabCommander.DecoderWorker;

namespace CrabCommander.DecoderWorkerHost;

public static class ArchiveDecoder
{
    public static ListArchiveReply List(ReadRangeStream stream, string fileName, int maxEntries)
    {
        var cap = Math.Clamp(maxEntries <= 0 ? 5000 : maxEntries, 1, 20_000);
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        stream.Seek(0, SeekOrigin.Begin);

        return ext switch
        {
            ".zip" or ".nupkg" or ".jar" or ".whl" => ListZip(stream, cap),
            ".tar" => ListTar(stream, cap, "TAR"),
            ".tgz" or ".gz" when fileName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) || ext == ".tgz"
                => ListTarGz(stream, cap),
            _ => ListZip(stream, cap),
        };
    }

    private static ListArchiveReply ListZip(Stream stream, int maxEntries)
    {
        var reply = new ListArchiveReply { FormatName = "ZIP" };
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        foreach (var entry in zip.Entries)
        {
            if (reply.Entries.Count >= maxEntries)
            {
                reply.Truncated = true;
                break;
            }

            var isDir = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');
            reply.Entries.Add(new ArchiveEntryItem
            {
                Path = entry.FullName,
                SizeBytes = entry.Length,
                CompressedBytes = entry.CompressedLength,
                IsDirectory = isDir,
                ModifiedUtcTicks = entry.LastWriteTime.UtcDateTime.Ticks,
            });
        }
        return reply;
    }

    private static ListArchiveReply ListTarGz(Stream stream, int maxEntries)
    {
        using var gzip = new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true);
        return ListTar(gzip, maxEntries, "TAR.GZ");
    }

    private static ListArchiveReply ListTar(Stream stream, int maxEntries, string formatName)
    {
        var reply = new ListArchiveReply { FormatName = formatName };
        using var reader = new TarReader(stream, leaveOpen: true);
        while (reader.GetNextEntry() is { } entry)
        {
            if (reply.Entries.Count >= maxEntries)
            {
                reply.Truncated = true;
                break;
            }

            reply.Entries.Add(new ArchiveEntryItem
            {
                Path = entry.Name,
                SizeBytes = entry.Length,
                CompressedBytes = entry.Length,
                IsDirectory = entry.EntryType == TarEntryType.Directory,
                ModifiedUtcTicks = entry.ModificationTime.UtcDateTime.Ticks,
            });
        }
        return reply;
    }
}
