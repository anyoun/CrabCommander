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

using System.Runtime.InteropServices;

namespace CrabCommander.Common.Preview;

public sealed record TrustEvaluation(bool IsolateSingleWorker, string Reason);

/// <summary>
/// Detects Mark of the Web / OS quarantine attributes and high-risk document formats so those files
/// default to strict single-use sandbox worker isolation.
/// </summary>
public static class UntrustedFileDetector
{
    private static readonly HashSet<string> HighRiskExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf",
        ".htm",
        ".html",
        ".xhtml",
        ".mht",
        ".mhtml",
        ".svg",
        ".svgz",
    };

    public static TrustEvaluation Evaluate(string? localPath, string? fileName, bool forceStrictSetting = false)
    {
        if (forceStrictSetting)
        {
            return new TrustEvaluation(true, "Setting: isolate every previewed file");
        }

        var ext = Path.GetExtension(fileName ?? localPath ?? string.Empty);
        if (!string.IsNullOrEmpty(ext) && HighRiskExtensions.Contains(ext))
        {
            return new TrustEvaluation(true, $"High-risk format ({ext})");
        }

        if (!string.IsNullOrWhiteSpace(localPath) && File.Exists(localPath))
        {
            if (HasMarkOfTheWeb(localPath, out var reason))
            {
                return new TrustEvaluation(true, reason);
            }
        }

        return new TrustEvaluation(false, string.Empty);
    }

    public static bool HasMarkOfTheWeb(string localPath, out string reason)
    {
        reason = string.Empty;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var adsPath = localPath + ":Zone.Identifier";
                if (File.Exists(adsPath))
                {
                    var text = File.ReadAllText(adsPath);
                    if (IsUntrustedZoneIdentifierContent(text))
                    {
                        reason = "Mark of the Web (Zone.Identifier)";
                        return true;
                    }
                }
            }
            else if (OperatingSystem.IsLinux())
            {
                if (LinuxHasXattr(localPath, "user.xdg.origin.url") ||
                    LinuxHasXattr(localPath, "user.xdg.referrer.url"))
                {
                    reason = "Origin metadata (user.xdg.origin.url)";
                    return true;
                }
            }
            else if (OperatingSystem.IsMacOS())
            {
                if (MacHasXattr(localPath, "com.apple.quarantine"))
                {
                    reason = "macOS quarantine (com.apple.quarantine)";
                    return true;
                }
            }
        }
        catch
        {
            // Ignore unreadable metadata rather than failing preview.
        }

        return false;
    }

    public static bool IsUntrustedZoneIdentifierContent(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return false;
        }

        foreach (var rawLine in content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            var eq = line.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var key = line[..eq].Trim();
            if (!key.Equals("ZoneId", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = line[(eq + 1)..].Trim();
            if (int.TryParse(value, out var zoneId) && zoneId is 2 or 3 or 4)
            {
                return true;
            }
        }

        return false;
    }

    private static bool LinuxHasXattr(string path, string attrName)
    {
        var size = linux_getxattr(path, attrName, null, 0);
        return size >= 0;
    }

    private static bool MacHasXattr(string path, string attrName)
    {
        var size = mac_getxattr(path, attrName, null, 0, 0, 0);
        return size >= 0;
    }

    [DllImport("libc", EntryPoint = "getxattr", SetLastError = true)]
    private static extern nint linux_getxattr(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        byte[]? value,
        nuint size);

    [DllImport("libc", EntryPoint = "getxattr", SetLastError = true)]
    private static extern nint mac_getxattr(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        byte[]? value,
        nuint size,
        uint position,
        int options);
}
