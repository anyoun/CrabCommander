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

using System.Diagnostics;

namespace CrabCommander.Common.Preview;

/// <summary>
/// Launches <c>Decoder.Worker</c> on macOS inside a custom Seatbelt profile (<c>/usr/bin/sandbox-exec</c>)
/// denying filesystem reads outside the worker bundle/system runtime, denying writes, network, and child exec.
/// </summary>
public sealed class MacSeatbeltLauncher : ISandboxLauncher
{
    private const string SandboxExecPath = "/usr/bin/sandbox-exec";

    public string BackendName => "macOS Seatbelt (sandbox-exec)";
    public bool IsSandboxed => true;

    public SandboxProbeResult Probe(WorkerLaunchSpec spec)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return new SandboxProbeResult(false, BackendName, "Not running on macOS.");
        }

        if (!File.Exists(SandboxExecPath))
        {
            return new SandboxProbeResult(false, BackendName, $"{SandboxExecPath} was not found.");
        }

        return new SandboxProbeResult(true, BackendName, $"Seatbelt available at {SandboxExecPath}.");
    }

    public ISandboxedProcess Spawn(WorkerLaunchSpec spec)
    {
        var dotnetRoot = ResolveMacDotnetRoot();
        var profile = BuildSeatbeltProfile(spec.WorkerDirectory, hostMuxerPath: spec.HostMuxerPath, dotnetRoot: dotnetRoot);
        var psi = new ProcessStartInfo(SandboxExecPath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = spec.WorkerDirectory,
        };
        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add(profile);
        if (spec.UsesDotnetMuxer)
        {
            psi.ArgumentList.Add(spec.HostMuxerPath!);
            psi.ArgumentList.Add(spec.WorkerExecutablePath);
        }
        else
        {
            psi.ArgumentList.Add(spec.WorkerExecutablePath);
        }

        psi.Environment["DOTNET_EnableDiagnostics"] = "0";
        psi.Environment["COMPlus_EnableDiagnostics"] = "0";
        psi.Environment["DOTNET_TieredPGO"] = "0";

        var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start macOS sandbox-exec worker.");

        if (spec.BelowNormalPriority)
        {
            try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
        }

        return new ProcessSandboxedProcess(proc);
    }

    internal static string? ResolveMacDotnetRoot()
    {
        var envRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrWhiteSpace(envRoot) && System.IO.Directory.Exists(envRoot))
        {
            return envRoot;
        }

        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) &&
            string.Equals(Path.GetFileName(processPath), "dotnet", StringComparison.Ordinal))
        {
            var dir = Path.GetDirectoryName(processPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                return dir;
            }
        }

        if (System.IO.Directory.Exists("/opt/homebrew/share/dotnet"))
        {
            return "/opt/homebrew/share/dotnet";
        }

        if (System.IO.Directory.Exists("/usr/local/share/dotnet"))
        {
            return "/usr/local/share/dotnet";
        }

        return null;
    }

    public static string BuildSeatbeltProfile(string workerDir, string? hostMuxerPath = null, string? dotnetRoot = null)
    {
        static string Escape(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");

        static string NormalizePath(string rawPath)
        {
            var trimmed = rawPath.TrimEnd('/');
            return string.IsNullOrEmpty(trimmed) ? "/" : trimmed;
        }

        static void AddWithPrivateMirror(System.Collections.Generic.List<string> list, string normalized)
        {
            if (!list.Contains(normalized))
            {
                list.Add(normalized);
            }

            // macOS symlinks /var -> /private/var, /tmp -> /private/tmp, /etc -> /private/etc.
            if (normalized.StartsWith("/var/", StringComparison.Ordinal) ||
                normalized.StartsWith("/tmp/", StringComparison.Ordinal) ||
                normalized.StartsWith("/etc/", StringComparison.Ordinal))
            {
                var mirror = "/private" + normalized;
                if (!list.Contains(mirror))
                {
                    list.Add(mirror);
                }
            }
        }

        static void AddUniquePaths(System.Collections.Generic.List<string> list, string? rawPath, bool isFile = false)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                return;
            }

            var normalized = NormalizePath(rawPath);
            AddWithPrivateMirror(list, normalized);

            try
            {
                var exists = isFile ? File.Exists(normalized) : System.IO.Directory.Exists(normalized);
                if (exists)
                {
                    FileSystemInfo? resolved = isFile
                        ? File.ResolveLinkTarget(normalized, returnFinalTarget: true)
                        : System.IO.Directory.ResolveLinkTarget(normalized, returnFinalTarget: true);
                    if (resolved is not null && !string.IsNullOrWhiteSpace(resolved.FullName))
                    {
                        AddWithPrivateMirror(list, NormalizePath(resolved.FullName));
                    }
                }
            }
            catch
            {
            }
        }

        var execLiterals = new System.Collections.Generic.List<string>();
        AddUniquePaths(execLiterals, workerDir.TrimEnd('/') + "/Decoder.Worker", isFile: true);

        var muxerPath = !string.IsNullOrWhiteSpace(hostMuxerPath) && Path.IsPathRooted(hostMuxerPath)
            ? hostMuxerPath
            : "/usr/local/share/dotnet/dotnet";
        AddUniquePaths(execLiterals, muxerPath, isFile: true);
        if (!string.IsNullOrWhiteSpace(dotnetRoot))
        {
            AddUniquePaths(execLiterals, dotnetRoot.TrimEnd('/') + "/dotnet", isFile: true);
        }

        var execAndReadSubpaths = new System.Collections.Generic.List<string>();
        AddUniquePaths(execAndReadSubpaths, workerDir);
        foreach (var execLiteral in execLiterals)
        {
            var lastSlash = execLiteral.LastIndexOf('/');
            if (lastSlash > 0)
            {
                AddUniquePaths(execAndReadSubpaths, execLiteral[..lastSlash]);
            }
            else if (lastSlash == 0)
            {
                AddUniquePaths(execAndReadSubpaths, "/");
            }
        }
        AddUniquePaths(execAndReadSubpaths, dotnetRoot);
        AddUniquePaths(execAndReadSubpaths, "/usr/lib");
        AddUniquePaths(execAndReadSubpaths, "/System/Library");
        AddUniquePaths(execAndReadSubpaths, "/System/Cryptexes");
        AddUniquePaths(execAndReadSubpaths, "/System/Volumes/Preboot/Cryptexes");
        AddUniquePaths(execAndReadSubpaths, "/Library/Frameworks");
        AddUniquePaths(execAndReadSubpaths, "/usr/local/share/dotnet");
        AddUniquePaths(execAndReadSubpaths, "/opt/homebrew");
        if (OperatingSystem.IsMacOS())
        {
            foreach (var macDevLibRoot in new[] { "/usr/local/opt", "/usr/local/Cellar", "/usr/local/lib" })
            {
                if (System.IO.Directory.Exists(macDevLibRoot))
                {
                    AddUniquePaths(execAndReadSubpaths, macDevLibRoot);
                }
            }
        }

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("(version 1)");
        sb.AppendLine("(deny default)");
        sb.AppendLine("(deny network*)");
        sb.AppendLine("(allow process-info* (target self))");
        sb.AppendLine("(allow signal (target self))");
        sb.AppendLine("(allow sysctl-read)");
        sb.AppendLine("(allow file-read-metadata)");
        sb.AppendLine("(allow file-ioctl (literal \"/dev/dtracehelper\"))");
        sb.AppendLine("(allow file-write-data (literal \"/dev/null\"))");
        sb.AppendLine("(allow mach-lookup");
        sb.AppendLine("    (global-name \"com.apple.system.logger\")");
        sb.AppendLine("    (global-name \"com.apple.system.notification_center\"))");
        sb.AppendLine("(allow ipc-posix-shm-read-data");
        sb.AppendLine("    (ipc-posix-name \"apple.shm.notification_center\"))");
        sb.AppendLine("(allow process-exec");
        for (var i = 0; i < execLiterals.Count; i++)
        {
            var suffix = i == execLiterals.Count - 1 ? "))" : ")";
            sb.Append("    (literal \"").Append(Escape(execLiterals[i])).Append('"').AppendLine(suffix);
        }

        sb.AppendLine("(allow file-map-executable");
        for (var i = 0; i < execAndReadSubpaths.Count; i++)
        {
            var suffix = i == execAndReadSubpaths.Count - 1 ? "))" : ")";
            sb.Append("    (subpath \"").Append(Escape(execAndReadSubpaths[i])).Append('"').AppendLine(suffix);
        }

        sb.AppendLine("(allow file-read*");
        sb.AppendLine("    (literal \"/\")");
        sb.AppendLine("    (literal \"/System\")");
        sb.AppendLine("    (literal \"/System/Volumes\")");
        sb.AppendLine("    (literal \"/System/Volumes/Preboot\")");
        foreach (var path in execAndReadSubpaths)
        {
            sb.Append("    (subpath \"").Append(Escape(path)).AppendLine("\")");
        }
        sb.AppendLine("    (subpath \"/usr/share\")");
        sb.AppendLine("    (subpath \"/Library/Preferences\")");
        sb.AppendLine("    (subpath \"/etc/dotnet\")");
        sb.AppendLine("    (subpath \"/private/etc/dotnet\")");
        sb.AppendLine("    (subpath \"/var/db/timezone\")");
        sb.AppendLine("    (subpath \"/private/var/db/timezone\")");
        sb.AppendLine("    (subpath \"/private/var/db/dyld\")");
        sb.AppendLine("    (literal \"/etc/localtime\")");
        sb.AppendLine("    (literal \"/private/etc/localtime\")");
        sb.AppendLine("    (literal \"/dev/null\")");
        sb.AppendLine("    (literal \"/dev/zero\")");
        sb.AppendLine("    (literal \"/dev/random\")");
        sb.Append("    (literal \"/dev/urandom\"))");
        return sb.ToString();
    }
}

/// <summary>
/// Explicit opt-in fallback used ONLY when the user enables <c>AllowUnsandboxedPreview</c> in
/// settings or in isolated dev containers lacking sandbox support.
/// </summary>
public sealed class UnsandboxedProcessLauncher : ISandboxLauncher
{
    public string BackendName => "Unsandboxed Child Process (User Opt-In)";
    public bool IsSandboxed => false;

    public SandboxProbeResult Probe(WorkerLaunchSpec spec) =>
        new(true, BackendName, "Running Decoder.Worker without OS container isolation (user opted in).");

    public ISandboxedProcess Spawn(WorkerLaunchSpec spec)
    {
        var psi = new ProcessStartInfo(spec.UsesDotnetMuxer ? spec.HostMuxerPath! : spec.WorkerExecutablePath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = spec.WorkerDirectory,
        };
        if (spec.UsesDotnetMuxer)
        {
            psi.ArgumentList.Add(spec.WorkerExecutablePath);
        }

        psi.Environment["DOTNET_EnableDiagnostics"] = "0";
        psi.Environment["COMPlus_EnableDiagnostics"] = "0";
        psi.Environment["DOTNET_TieredPGO"] = "0";

        var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to launch unsandboxed Decoder.Worker.");

        if (spec.BelowNormalPriority)
        {
            try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
        }

        return new ProcessSandboxedProcess(proc);
    }
}

public static class SandboxLauncherFactory
{
    public static ISandboxLauncher CreateDefault()
    {
        if (OperatingSystem.IsWindows())
        {
            return new WindowsAppContainerLauncher();
        }

        if (OperatingSystem.IsMacOS())
        {
            return new MacSeatbeltLauncher();
        }

        return new LinuxBwrapLauncher();
    }

    public static WorkerLaunchSpec? ResolveWorkerSpec(
        string? baseDirectory = null,
        long memoryLimitBytes = 1024L * 1024 * 1024,
        bool belowNormalPriority = false)
    {
        var appDir = baseDirectory ?? AppContext.BaseDirectory;
        var hostName = OperatingSystem.IsWindows() ? "Decoder.Worker.exe" : "Decoder.Worker";
        var dllName = "Decoder.Worker.dll";

        string? FindInDir(string dir)
        {
            var hostPath = Path.Combine(dir, hostName);
            if (File.Exists(hostPath))
            {
                return hostPath;
            }

            var dllPath = Path.Combine(dir, dllName);
            return File.Exists(dllPath) ? dllPath : null;
        }

        var candidate = FindInDir(appDir);
        if (candidate is null &&
            Path.GetDirectoryName(Environment.ProcessPath) is { Length: > 0 } procDir &&
            !string.Equals(procDir, appDir, StringComparison.Ordinal))
        {
            candidate = FindInDir(procDir);
        }

        if (candidate is null)
        {
            var tfmDir = Path.GetFileName(appDir.TrimEnd(Path.DirectorySeparatorChar));
            var configDir = System.IO.Directory.GetParent(appDir.TrimEnd(Path.DirectorySeparatorChar))?.Name ?? "Debug";
            var repoWorkerDir = Path.GetFullPath(Path.Combine(appDir, "..", "..", "..", "..", "Decoder.Worker", "bin", configDir, tfmDir));
            if (System.IO.Directory.Exists(repoWorkerDir))
            {
                candidate = FindInDir(repoWorkerDir);
            }
        }

        if (candidate is null)
        {
            return null;
        }

        var workerDir = Path.GetDirectoryName(candidate)!;
        var usesMuxer = candidate.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        var muxerPath = usesMuxer ? (Environment.ProcessPath is { } p && Path.GetFileNameWithoutExtension(p).Equals("dotnet", StringComparison.OrdinalIgnoreCase) ? p : "dotnet") : null;
        return new WorkerLaunchSpec(candidate, workerDir, muxerPath, memoryLimitBytes, belowNormalPriority);
    }
}
