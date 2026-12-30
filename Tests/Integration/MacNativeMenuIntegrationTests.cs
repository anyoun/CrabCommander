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
using System.Linq;
using System.Reflection;
using System.Text;
using Xunit;

namespace CrabCommander.Tests.Integration;

/// <summary>
/// macOS-only integration tests that launch a real <c>Avalonia.Native</c> (AppKit / Cocoa
/// <c>AvaloniaNativeMenuExporter</c>) subprocess on thread 1 to verify native menu export,
/// startup refreshes, and structural reconciliation end-to-end.
/// </summary>
public sealed class MacNativeMenuIntegrationTests : IDisposable
{
    private readonly string _tempDir;

    public MacNativeMenuIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"CrabMacNativeMenu.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [IntegrationFact(IntegrationRequirements.MacOsDesktop)]
    public void MacNative_MainView_StartupAndMenuStateRefreshes_SucceedWithRealCocoaMenuExporter()
    {
        RunScenario("startup-and-refresh");
    }

    [IntegrationFact(IntegrationRequirements.MacOsDesktop)]
    public void MacNative_PopulateNativeMenu_StructuralTransitions_SucceedWithRealCocoaMenuExporter()
    {
        RunScenario("structural-transitions");
    }

    [IntegrationFact(IntegrationRequirements.MacOsDesktop)]
    public void MacNative_Window_SwappingNativeMenuInstance_ThrowsAvaloniaNativeMismatchException()
    {
        RunScenario("verify-exporter-guard");
    }

    [Fact]
    public void EvaluateMacDesktopProbe_DistinguishesActiveDisplayAsleepDisplayAndHeadlessSession()
    {
        var nonMac = IntegrationFactAttribute.EvaluateMacDesktopProbe(isMacOs: false, hasWindowServerSession: false, displayLinkResult: -1, hasDisplayLink: false);
        Assert.NotNull(nonMac);
        Assert.Contains("macOS-only", nonMac, StringComparison.OrdinalIgnoreCase);

        var noSession = IntegrationFactAttribute.EvaluateMacDesktopProbe(isMacOs: true, hasWindowServerSession: false, displayLinkResult: 0, hasDisplayLink: true);
        Assert.NotNull(noSession);
        Assert.Contains("CGSessionCopyCurrentDictionary", noSession, StringComparison.Ordinal);

        var asleep = IntegrationFactAttribute.EvaluateMacDesktopProbe(isMacOs: true, hasWindowServerSession: true, displayLinkResult: -6661, hasDisplayLink: false);
        Assert.NotNull(asleep);
        Assert.Contains("-6661", asleep, StringComparison.Ordinal);
        Assert.Contains("asleep", asleep, StringComparison.OrdinalIgnoreCase);

        var nullLink = IntegrationFactAttribute.EvaluateMacDesktopProbe(isMacOs: true, hasWindowServerSession: true, displayLinkResult: 0, hasDisplayLink: false);
        Assert.NotNull(nullLink);
        Assert.Contains("CVDisplayLinkCreateWithActiveCGDisplays", nullLink, StringComparison.Ordinal);

        Assert.Null(IntegrationFactAttribute.EvaluateMacDesktopProbe(isMacOs: true, hasWindowServerSession: true, displayLinkResult: 0, hasDisplayLink: true));
    }

    private void RunScenario(string scenario)
    {
        var hostPath = ResolveHostAssemblyPath();
        Assert.True(File.Exists(hostPath), $"MacNativeTestHost assembly was not found at '{hostPath}'.");

        var muxer = ResolveDotnetMuxer();
        var psi = new ProcessStartInfo(muxer)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(hostPath);
        psi.ArgumentList.Add(scenario);
        psi.ArgumentList.Add(_tempDir);

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();

        using var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                lock (stdout) stdout.AppendLine(e.Data);
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                lock (stderr) stderr.AppendLine(e.Data);
            }
        };

        Assert.True(process.Start(), $"Failed to start '{muxer} {hostPath} {scenario}'.");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        const int timeoutMs = 30000;
        if (!process.WaitForExit(timeoutMs))
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            Assert.Fail(
                $"MacNativeTestHost scenario '{scenario}' timed out after {timeoutMs}ms.\n" +
                $"STDOUT:\n{stdout}\nSTDERR:\n{stderr}");
        }

        // Flush async output/error event handlers after exit.
        process.WaitForExit();

        var hint = process.ExitCode == 75
            ? " (macOS reported no active awake display for CVDisplayLink / Avalonia.Native RenderTimer error -6661)"
            : string.Empty;
        Assert.True(
            process.ExitCode == 0,
            $"MacNativeTestHost scenario '{scenario}' exited with code {process.ExitCode}{hint}.\n" +
            $"STDOUT:\n{stdout}\nSTDERR:\n{stderr}");
    }

    private static string ResolveHostAssemblyPath()
    {
        var meta = typeof(MacNativeMenuIntegrationTests).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => string.Equals(a.Key, "MacNativeTestHostPath", StringComparison.Ordinal));
        Assert.NotNull(meta);
        Assert.False(string.IsNullOrWhiteSpace(meta!.Value), "MacNativeTestHostPath metadata is empty.");
        return meta.Value!;
    }

    private static string ResolveDotnetMuxer()
    {
        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) &&
            string.Equals(Path.GetFileName(processPath), "dotnet", StringComparison.Ordinal) &&
            File.Exists(processPath))
        {
            return processPath;
        }

        var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrWhiteSpace(dotnetRoot))
        {
            var candidate = Path.Combine(dotnetRoot, "dotnet");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, "dotnet");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return "dotnet";
    }
}
