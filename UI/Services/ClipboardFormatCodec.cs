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
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CrabCommander.Common;

namespace CrabCommander.UI.Services;

/// <summary>
/// Encodes and decodes OS-specific clipboard file-list and cut-intent payloads
/// (Windows <c>Preferred DropEffect</c>, Linux GNOME <c>x-special/gnome-copied-files</c>,
/// KDE <c>application/x-kde-cutselection</c>, and <c>text/uri-list</c>).
/// </summary>
public static class ClipboardFormatCodec
{
    public const string PreferredDropEffectFormatName = "Preferred DropEffect";
    public const string GnomeCopiedFilesFormatName = "x-special/gnome-copied-files";
    public const string KdeCutSelectionFormatName = "application/x-kde-cutselection";
    public const string UriListFormatName = "text/uri-list";

    public const int DropEffectCopy = 1;
    public const int DropEffectMove = 2;

    public static byte[] EncodeWindowsDropEffect(TransferKind kind)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, kind == TransferKind.Move ? DropEffectMove : DropEffectCopy);
        return bytes;
    }

    public static bool TryDecodeWindowsDropEffect(ReadOnlySpan<byte> bytes, out TransferKind kind)
    {
        if (bytes.Length < 4)
        {
            kind = TransferKind.Copy;
            return false;
        }

        var effect = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        kind = (effect & DropEffectMove) != 0 ? TransferKind.Move : TransferKind.Copy;
        return true;
    }

    public static byte[] EncodeGnomeCopiedFiles(IReadOnlyList<string> paths, TransferKind kind)
    {
        var action = kind == TransferKind.Move ? "cut" : "copy";
        var sb = new StringBuilder(action);
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            sb.Append('\n');
            sb.Append(ToFileUriString(path));
        }

        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    public static bool TryDecodeGnomeCopiedFiles(
        ReadOnlySpan<byte> bytes,
        out TransferKind kind,
        out IReadOnlyList<string> paths)
    {
        kind = TransferKind.Copy;
        paths = Array.Empty<string>();
        if (bytes.IsEmpty)
        {
            return false;
        }

        var text = Encoding.UTF8.GetString(bytes).Trim('\0', '\uFEFF');
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
        {
            return false;
        }

        var header = lines[0].Trim('\0', '\uFEFF', ' ', '\t');
        if (string.Equals(header, "cut", StringComparison.OrdinalIgnoreCase))
        {
            kind = TransferKind.Move;
        }
        else if (string.Equals(header, "copy", StringComparison.OrdinalIgnoreCase))
        {
            kind = TransferKind.Copy;
        }
        else
        {
            return false;
        }

        var parsed = new List<string>(lines.Length - 1);
        for (var i = 1; i < lines.Length; i++)
        {
            if (TryParseFileUri(lines[i], out var localPath))
            {
                parsed.Add(localPath);
            }
        }

        paths = parsed;
        return parsed.Count > 0;
    }

    public static byte[] EncodeKdeCutSelection(TransferKind kind) =>
        Encoding.UTF8.GetBytes(kind == TransferKind.Move ? "1" : "0");

    public static bool TryDecodeKdeCutSelection(ReadOnlySpan<byte> bytes, out bool isCut)
    {
        isCut = false;
        if (bytes.IsEmpty)
        {
            return false;
        }

        var value = Encoding.UTF8.GetString(bytes).Trim('\0', '\uFEFF', ' ', '\t', '\r', '\n');
        if (value == "1")
        {
            isCut = true;
            return true;
        }

        if (value == "0")
        {
            isCut = false;
            return true;
        }

        return false;
    }

    public static IReadOnlyList<string> ParseUriList(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Array.Empty<string>();
        }

        var cleaned = text.Trim('\0', '\uFEFF');
        var result = new List<string>();
        foreach (var rawLine in cleaned.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim('\0', '\uFEFF', ' ', '\t');
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (TryParseFileUri(line, out var localPath))
            {
                result.Add(localPath);
            }
        }

        return result;
    }

    public static string ToFileUriString(string path)
    {
        if (path.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(path, UriKind.Absolute, out var existing)
            && existing.IsFile)
        {
            return existing.AbsoluteUri;
        }

        if (TryEncodeAbsolutePath(path, out var absoluteUri))
        {
            return absoluteUri;
        }

        try
        {
            var full = Path.GetFullPath(path);
            if (TryEncodeAbsolutePath(full, out var fullUri))
            {
                return fullUri;
            }
        }
        catch
        {
        }

        var normalized = path.Replace('\\', '/');
        var escapedSegments = normalized.Split('/').Select(Uri.EscapeDataString);
        var joined = string.Join("/", escapedSegments);
        return joined.StartsWith('/') ? $"file://{joined}" : $"file:///{joined}";
    }

    private static bool TryEncodeAbsolutePath(string path, out string uri)
    {
        uri = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var normalized = path.Replace('\\', '/');

        if (normalized.StartsWith("//", StringComparison.Ordinal))
        {
            var segments = normalized[2..].Split('/');
            if (segments.Length > 0 && !string.IsNullOrEmpty(segments[0]))
            {
                var host = segments[0];
                var rest = string.Join('/', segments.Skip(1).Select(Uri.EscapeDataString));
                uri = rest.Length > 0 ? $"file://{host}/{rest}" : $"file://{host}/";
                return true;
            }
        }

        if (normalized.Length >= 2 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':')
        {
            var drive = normalized[..2];
            var remainder = normalized[2..].TrimStart('/');
            if (remainder.Length == 0)
            {
                uri = $"file:///{drive}/";
                return true;
            }

            var escaped = string.Join('/', remainder.Split('/').Select(Uri.EscapeDataString));
            uri = $"file:///{drive}/{escaped}";
            return true;
        }

        if (normalized.StartsWith('/'))
        {
            if (normalized == "/")
            {
                uri = "file:///";
                return true;
            }

            var remainder = normalized[1..];
            var escaped = remainder.Length == 0
                ? string.Empty
                : string.Join('/', remainder.Split('/').Select(Uri.EscapeDataString));
            uri = $"file:///{escaped}";
            return true;
        }

        return false;
    }

    private static bool TryParseFileUri(string rawLine, out string localPath) =>
        TryParseFileUri(rawLine, OperatingSystem.IsWindows(), out localPath);

    internal static bool TryParseFileUri(string rawLine, bool isWindows, out string localPath)
    {
        localPath = string.Empty;
        var trimmed = rawLine.Trim('\0', '\uFEFF', ' ', '\t', '\r', '\n');
        if (trimmed.Length == 0 || !trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && uri.IsFile)
        {
            if (!isWindows && !string.IsNullOrEmpty(uri.Host))
            {
                if (!string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                localPath = Uri.UnescapeDataString(uri.AbsolutePath);
                return !string.IsNullOrWhiteSpace(localPath);
            }

            localPath = uri.LocalPath;
            return !string.IsNullOrWhiteSpace(localPath);
        }

        return false;
    }
}
