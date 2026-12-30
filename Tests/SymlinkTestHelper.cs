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
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace CrabCommander.Tests;

internal static class SymlinkTestHelper
{
    private static readonly Lazy<(bool Supported, string? SkipReason)> SymlinkProbe = new(ProbeSymlinkSupport);

    public static bool CanCreateSymbolicLinks => SymlinkProbe.Value.Supported;

    public static string? SkipReason => SymlinkProbe.Value.SkipReason;

    public static void CreateDirectorySymlinkOrJunction(string linkPath, string targetPath)
    {
        try
        {
            System.IO.Directory.CreateSymbolicLink(linkPath, targetPath);
            return;
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is IOException or UnauthorizedAccessException)
        {
            CreateWindowsJunction(linkPath, targetPath);
        }
    }

    private static (bool Supported, string? SkipReason) ProbeSymlinkSupport()
    {
        var probeDir = Path.Combine(Path.GetTempPath(), $"cc-symlink-probe-{Guid.NewGuid():N}");
        try
        {
            System.IO.Directory.CreateDirectory(probeDir);
            var target = Path.Combine(probeDir, "target.txt");
            var link = Path.Combine(probeDir, "link.txt");
            File.WriteAllText(target, "probe");
            File.CreateSymbolicLink(link, target);
            return (true, null);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return (
                false,
                OperatingSystem.IsWindows()
                    ? "Symbolic link creation requires Windows Developer Mode or administrator privileges."
                    : $"Symbolic link creation is unavailable: {ex.Message}");
        }
        finally
        {
            try
            {
                if (System.IO.Directory.Exists(probeDir))
                {
                    System.IO.Directory.Delete(probeDir, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private static void CreateWindowsJunction(string linkPath, string targetPath)
    {
        var psi = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add("mklink");
        psi.ArgumentList.Add("/J");
        psi.ArgumentList.Add(linkPath);
        psi.ArgumentList.Add(targetPath);

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start cmd.exe to create NTFS junction.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        Task.WaitAll(stdoutTask, stderrTask);
        proc.WaitForExit();

        if (proc.ExitCode != 0)
        {
            throw new IOException(
                $"Failed to create NTFS junction '{linkPath}' -> '{targetPath}' (exit {proc.ExitCode}): {stderrTask.Result} {stdoutTask.Result}".Trim());
        }
    }
}

public sealed class SymlinkFactAttribute : FactAttribute
{
    public SymlinkFactAttribute()
    {
        if (!SymlinkTestHelper.CanCreateSymbolicLinks)
        {
            Skip = SymlinkTestHelper.SkipReason;
        }
    }
}

public sealed class SymlinkServerHostFactAttribute : FactAttribute
{
    public SymlinkServerHostFactAttribute()
    {
        if (OperatingSystem.IsMacOS())
        {
            Skip = "Server.Grpc is not supported on macOS (server-side SslStream does not support TLS 1.3).";
        }
        else if (!SymlinkTestHelper.CanCreateSymbolicLinks)
        {
            Skip = SymlinkTestHelper.SkipReason;
        }
    }
}
