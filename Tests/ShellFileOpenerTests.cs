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
using Xunit;

namespace CrabCommander.Tests;

public class ShellFileOpenerTests
{
    [Fact]
    public void BuildOpenStartInfo_UsesShellExecuteOnWindows()
    {
        var path = @"C:\Users\neo\Documents\Q4 Report.pdf";

        var startInfo = ShellFileOpener.BuildOpenStartInfo(path, isWindows: true, isMacOs: false);

        Assert.True(startInfo.UseShellExecute);
        Assert.Equal(path, startInfo.FileName);
        Assert.Empty(startInfo.ArgumentList);
        Assert.Equal(@"C:\Users\neo\Documents", startInfo.WorkingDirectory);
    }

    [Fact]
    public void BuildOpenStartInfo_PreservesWindowsDriveRootWorkingDirectory()
    {
        var path = @"D:\readme.txt";

        var startInfo = ShellFileOpener.BuildOpenStartInfo(path, isWindows: true, isMacOs: false);

        Assert.True(startInfo.UseShellExecute);
        Assert.Equal(path, startInfo.FileName);
        Assert.Equal(@"D:\", startInfo.WorkingDirectory);
    }

    [Fact]
    public void BuildOpenStartInfo_UsesOpenAndArgumentListOnMacOs()
    {
        var path = "/Users/neo/My \"Special\" File.png";

        var startInfo = ShellFileOpener.BuildOpenStartInfo(path, isWindows: false, isMacOs: true);

        Assert.False(startInfo.UseShellExecute);
        Assert.Equal("open", startInfo.FileName);
        Assert.Equal(new[] { path }, startInfo.ArgumentList);
        Assert.Equal("/Users/neo", startInfo.WorkingDirectory);
    }

    [Fact]
    public void BuildOpenStartInfo_UsesXdgOpenAndArgumentListOnLinux()
    {
        var path = "/home/neo/notes with spaces & $symbols.txt";

        var startInfo = ShellFileOpener.BuildOpenStartInfo(path, isWindows: false, isMacOs: false);

        Assert.False(startInfo.UseShellExecute);
        Assert.Equal("xdg-open", startInfo.FileName);
        Assert.Equal(new[] { path }, startInfo.ArgumentList);
        Assert.Equal("/home/neo", startInfo.WorkingDirectory);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void BuildOpenStartInfo_RejectsBlankPaths(string path)
    {
        Assert.ThrowsAny<ArgumentException>(() => ShellFileOpener.BuildOpenStartInfo(path, isWindows: false, isMacOs: false));
    }

    [Fact]
    public void Open_ThrowsArgumentExceptionForBlankPath()
    {
        Assert.ThrowsAny<ArgumentException>(() => ShellFileOpener.Default.Open("   "));
    }

    [Fact]
    public void Open_ThrowsFileNotFoundExceptionWhenFileDoesNotExist()
    {
        var missingPath = Path.Combine(Path.GetTempPath(), $"CrabCommander.Missing.{Guid.NewGuid():N}.txt");

        var ex = Assert.Throws<FileNotFoundException>(() => ShellFileOpener.Default.Open(missingPath));
        Assert.Equal(missingPath, ex.FileName);
    }

    [Theory]
    [InlineData("/Applications/Calculator.app", true, true, true)]
    [InlineData("/Applications/Calculator.app/", true, true, true)]
    [InlineData("/Applications/Calculator.app", false, true, false)]
    [InlineData("/Applications/Calculator.app", true, false, false)]
    [InlineData("/Users/neo/docs", true, true, false)]
    [InlineData("/Users/neo/.app", true, true, false)]
    [InlineData("/Users/neo/.app/", true, true, false)]
    [InlineData(".app", true, true, false)]
    public void IsLaunchableBundle_OnlyMatchesMacOsAppDirectories(string path, bool isDir, bool isMacOs, bool expected)
    {
        Assert.Equal(expected, ShellFileOpener.IsLaunchableBundle(path, isDir, isMacOs));
    }

    [Fact]
    public async Task RunAndWatchExitAsync_ThrowsWithExitCodeAndStderr_WhenLauncherFailsFast()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var psi = new System.Diagnostics.ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("echo 'No application registered' >&2; exit 3");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ShellFileOpener.RunAndWatchExitAsync(psi, "broken.xyz", TimeSpan.FromSeconds(2)));

        Assert.Contains("exit", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("3", ex.Message);
        Assert.Contains("No application registered", ex.Message);
    }

    [Fact]
    public async Task RunAndWatchExitAsync_ReturnsPromptly_WhenProcessStaysAlivePastEarlyExitWindow()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var psi = new System.Diagnostics.ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("sleep 2.5");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await ShellFileOpener.RunAndWatchExitAsync(psi, "gui-app.txt", TimeSpan.FromMilliseconds(80));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(1800), $"Took {sw.ElapsedMilliseconds}ms, expected early detach.");
    }

    [Fact]
    public async Task RunAndWatchExitAsync_ReturnsImmediatelyOnZeroExit_EvenWhenChildKeepsStderrOpen()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var psi = new System.Diagnostics.ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("(sleep 2.5 >&2) & exit 0");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await ShellFileOpener.RunAndWatchExitAsync(psi, "fast-zero.txt", TimeSpan.FromSeconds(4));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(1800), $"Took {sw.ElapsedMilliseconds}ms, expected zero-exit fast return without waiting on stderr.");
    }
}
