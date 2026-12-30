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

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace CrabCommander.Common.Preview;

/// <summary>
/// Launches <c>Decoder.Worker</c> inside an unprivileged Bubblewrap (<c>bwrap</c>) sandbox on Linux:
/// isolated network/PID/IPC/user namespaces, empty rootfs with only read-only OS runtime + worker
/// binary directories mounted, and <c>--die-with-parent</c>.
/// </summary>
public sealed class LinuxBwrapLauncher : ISandboxLauncher
{
    internal const string MissingBwrapDetail =
        "Bubblewrap (bwrap) was not found in PATH. Install 'bubblewrap', or opt out per remote server in Server Selector / Settings (or enable unsandboxed local preview in Settings).";

    public string BackendName => "Linux Bubblewrap (bwrap)";
    public bool IsSandboxed => true;

    public SandboxProbeResult Probe(WorkerLaunchSpec spec)
    {
        if (!OperatingSystem.IsLinux())
        {
            return new SandboxProbeResult(false, BackendName, "Not running on Linux.");
        }

        var bwrap = FindBwrap();
        if (bwrap is null)
        {
            return new SandboxProbeResult(
                false,
                BackendName,
                MissingBwrapDetail);
        }

        try
        {
            var probeArgs = new List<string>
            {
                "--unshare-all",
                "--clearenv",
                "--die-with-parent",
                "--dev", "/dev",
                "--proc", "/proc",
            };
            AddReadOnlySystemBinds(probeArgs);
            probeArgs.Add("--remount-ro");
            probeArgs.Add("/");
            var probeCmd = File.Exists("/bin/true") ? "/bin/true" : "/usr/bin/true";
            if (!File.Exists(probeCmd))
            {
                return new SandboxProbeResult(true, BackendName, $"Found {bwrap}.");
            }

            probeArgs.Add("--");
            probeArgs.Add(probeCmd);

            var psi = new ProcessStartInfo(bwrap)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in probeArgs)
            {
                psi.ArgumentList.Add(arg);
            }

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return new SandboxProbeResult(false, BackendName, "Could not start bwrap probe process.");
            }

            var stderr = proc.StandardError.ReadToEnd();
            if (!proc.WaitForExit(3000))
            {
                proc.Kill(true);
                return new SandboxProbeResult(false, BackendName, "bwrap probe timed out.");
            }

            return proc.ExitCode == 0
                ? new SandboxProbeResult(true, BackendName, $"Bubblewrap active ({bwrap}).")
                : new SandboxProbeResult(
                    false,
                    BackendName,
                    FormatProbeFailureDetail(proc.ExitCode, stderr));
        }
        catch (Exception ex)
        {
            return new SandboxProbeResult(false, BackendName, $"Bubblewrap probe failed: {ex.Message}");
        }
    }

    public static string FormatProbeFailureDetail(int exitCode, string? stderr)
    {
        var trimmed = (stderr ?? string.Empty).Trim();
        var baseMessage = string.IsNullOrEmpty(trimmed)
            ? $"Bubblewrap namespace probe failed (exit {exitCode})."
            : $"Bubblewrap namespace probe failed (exit {exitCode}): {trimmed}";

        if (!IsUserNamespacePermissionFailure(trimmed))
        {
            return baseMessage;
        }

        return baseMessage + Environment.NewLine
            + "Hint: On Ubuntu 24.04+, AppArmor restricts unprivileged user namespaces by default. "
            + "Allow bwrap without weakening host sysctl by adding /etc/apparmor.d/bwrap with:" + Environment.NewLine
            + "  abi <abi/4.0>," + Environment.NewLine
            + "  include <tunables/global>" + Environment.NewLine
            + "  profile bwrap /usr/bin/bwrap flags=(unconfined) {" + Environment.NewLine
            + "      userns," + Environment.NewLine
            + "      include if exists <local/bwrap>" + Environment.NewLine
            + "  }" + Environment.NewLine
            + "and running `sudo systemctl reload apparmor`. "
            + "On locked-down containers where user namespaces cannot be enabled, you can opt out of sandboxing "
            + "for this specific server in Settings or the Server Selector's Advanced Settings.";
    }

    private static bool IsUserNamespacePermissionFailure(string stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr))
        {
            return false;
        }

        if (stderr.Contains("uid map", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("gid map", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("RTM_NEWADDR", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("loopback", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("unprivileged", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("user namespace", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("new namespace", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("apparmor", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("unshare", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (stderr.Contains("execvp", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("Can't bind", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("Can't open", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("Can't mount", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return stderr.Contains("permission denied", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("operation not permitted", StringComparison.OrdinalIgnoreCase);
    }

    public ISandboxedProcess Spawn(WorkerLaunchSpec spec)
    {
        var bwrap = FindBwrap()
            ?? throw new InvalidOperationException("Bubblewrap (bwrap) executable not found.");

        var psi = new ProcessStartInfo(bwrap)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var arg in BuildArguments(spec))
        {
            psi.ArgumentList.Add(arg);
        }

        var proc = StartOnDedicatedThread(psi);

        if (spec.BelowNormalPriority)
        {
            try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
        }

        return new ProcessSandboxedProcess(proc);
    }

    // bwrap --die-with-parent sets prctl(PR_SET_PDEATHSIG, SIGKILL), which Linux delivers when the
    // *spawning OS thread* exits — not when the whole parent process exits. Spawning from a single
    // long-lived background thread prevents premature SIGKILL (137) when ThreadPool workers retire,
    // while still killing sandboxed children if the parent process itself exits or crashes.
    private sealed class DedicatedSpawner
    {
        private readonly BlockingCollection<(ProcessStartInfo StartInfo, TaskCompletionSource<Process> Completion)> _queue = new();

        public DedicatedSpawner()
        {
            var thread = new Thread(RunLoop)
            {
                IsBackground = true,
                Name = "CrabCommander-BwrapSpawner",
            };
            thread.Start();
        }

        public Process Start(ProcessStartInfo psi)
        {
            var tcs = new TaskCompletionSource<Process>(TaskCreationOptions.RunContinuationsAsynchronously);
            _queue.Add((psi, tcs));
            return tcs.Task.GetAwaiter().GetResult();
        }

        private void RunLoop()
        {
            foreach (var (psi, tcs) in _queue.GetConsumingEnumerable())
            {
                try
                {
                    var proc = Process.Start(psi)
                        ?? throw new InvalidOperationException("Failed to launch sandboxed Decoder.Worker via bwrap.");
                    tcs.TrySetResult(proc);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }
        }
    }

    private static readonly Lazy<DedicatedSpawner> Spawner = new(() => new DedicatedSpawner());

    private static Process StartOnDedicatedThread(ProcessStartInfo psi) => Spawner.Value.Start(psi);

    public static IReadOnlyList<string> BuildArguments(WorkerLaunchSpec spec)
    {
        var args = new List<string>
        {
            "--unshare-all",
            "--clearenv",
            "--die-with-parent",
            "--new-session",
            "--dev", "/dev",
            "--proc", "/proc",
            "--tmpfs", "/tmp",
            "--ro-bind", spec.WorkerDirectory, spec.WorkerDirectory,
        };

        AddReadOnlySystemBinds(args);

        if (Environment.GetEnvironmentVariable("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT") is { Length: > 0 } inv)
        {
            args.Add("--setenv");
            args.Add("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT");
            args.Add(inv);
        }

        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } dotnetRoot)
        {
            if (System.IO.Directory.Exists(dotnetRoot))
            {
                args.Add("--ro-bind");
                args.Add(dotnetRoot);
                args.Add(dotnetRoot);
            }
            args.Add("--setenv");
            args.Add("DOTNET_ROOT");
            args.Add(dotnetRoot);
        }

        // Lock down the ephemeral root tmpfs (including synthetic parent directories such as
        // /home/runner when WorkerDirectory lives under $HOME) without affecting sub-mounts like /tmp.
        args.Add("--remount-ro");
        args.Add("/");

        args.Add("--setenv");
        args.Add("DOTNET_BUNDLE_EXTRACT_BASE_DIR");
        args.Add("/tmp/cc-extract");
        args.Add("--setenv");
        args.Add("DOTNET_EnableDiagnostics");
        args.Add("0");
        args.Add("--setenv");
        args.Add("DOTNET_TieredPGO");
        args.Add("0");

        args.Add("--chdir");
        args.Add(spec.WorkerDirectory);
        args.Add("--");

        if (spec.UsesDotnetMuxer)
        {
            args.Add(spec.HostMuxerPath!);
            args.Add(spec.WorkerExecutablePath);
        }
        else
        {
            args.Add(spec.WorkerExecutablePath);
        }

        return args;
    }

    private static void AddReadOnlySystemBinds(List<string> args)
    {
        foreach (var dir in new[] { "/usr", "/bin", "/lib", "/lib64", "/etc/ld.so.cache", "/etc/alternatives", "/etc/fonts" })
        {
            if (System.IO.Directory.Exists(dir) || File.Exists(dir))
            {
                args.Add("--ro-bind");
                args.Add(dir);
                args.Add(dir);
            }
        }
    }

    public static string? FindBwrap()
    {
        foreach (var fixedPath in new[] { "/usr/bin/bwrap", "/bin/bwrap" })
        {
            if (File.Exists(fixedPath))
            {
                return fixedPath;
            }
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return null;
        }

        foreach (var segment in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(segment, "bwrap");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}
