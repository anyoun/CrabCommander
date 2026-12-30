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
using System.Runtime.InteropServices;

namespace CrabCommander.CiRunner;

public enum HostOs
{
	Linux,
	MacOs,
	Windows,
	Other,
}

public sealed record HostEnvironmentInfo
{
	public required HostOs Os { get; init; }
	public required string Architecture { get; init; }
	public string? DotNetSdkVersion { get; init; }
	public int WindowsBuildNumber { get; init; }

	// Linux tools
	public string? BwrapPath { get; init; }
	public bool BwrapUsable { get; init; }
	public string? SshServerPath { get; init; }
	public string? SshServerKind { get; init; }
	public string? SftpServerPath { get; init; }
	public string? GzipPath { get; init; }
	public string? SshKeygenPath { get; init; }
	public string? PlocatePath { get; init; }
	public bool PlocateDbReadable { get; init; }
	public bool DropbearWorkDirSafe { get; init; }
	public string? DropbearWorkDirDetail { get; init; }

	// macOS tools
	public string? SandboxExecPath { get; init; }
	public string? MdutilPath { get; init; }
	public string? MdfindPath { get; init; }
	public string? CheckoutPath { get; init; }
	public string? SpotlightBlindSpotReason { get; init; }
	public bool? HasAwakeDisplay { get; init; }
	public string? DisplayDetail { get; init; }

	// Windows tools
	public bool EverythingPipeDetected { get; init; }
	public string? EverythingPipeName { get; init; }

	public IReadOnlyList<string> Diagnostics { get; init; } = [];
}

public sealed record StrictGateResult(
	IReadOnlyList<string> Errors,
	IReadOnlyList<string> Warnings)
{
	public bool Passed => Errors.Count == 0;
}

public static partial class HostEnvironmentProbe
{
	private static readonly string[] SpotlightBlindSpotPrefixes =
	[
		"/tmp",
		"/private/tmp",
		"/var",
		"/private/var",
	];

	public static HostEnvironmentInfo Probe(string repoRoot)
	{
		var os = DetectOs();
		var arch = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
		var sdkVersion = ProbeDotNetSdkVersion(repoRoot);
		var diagnostics = new List<string>();

		if (os == HostOs.Linux)
		{
			var bwrap = FindExecutable("bwrap", ["/usr/bin/bwrap", "/usr/local/bin/bwrap"]);
			var bwrapUsable = bwrap is not null && ProbeBwrapUsable(bwrap);
			var (sshPath, sshKind) = FindSshServer();
			var sftpPath = FindSftpServer();
			var gzipPath = FindExecutable("gzip", ["/usr/bin/gzip", "/bin/gzip", "/usr/local/bin/gzip"]);
			var sshKeygen = FindExecutable("ssh-keygen", ["/usr/bin/ssh-keygen", "/usr/local/bin/ssh-keygen"]);
			var plocatePath = FindExecutable("plocate", ["/usr/bin/plocate", "/usr/local/bin/plocate"]);
			var plocateDbReadable = ProbePlocateDbReadable();
			var (workDirSafe, workDirDetail) = ProbeDropbearWorkDir(sshKind);

			if (bwrap is null)
			{
				diagnostics.Add("bwrap not found (Linux previewer sandbox tests will auto-skip in dev mode).");
			}
			else if (!bwrapUsable)
			{
				diagnostics.Add($"bwrap found at '{bwrap}' but '--unshare-all' probe failed (nested sandbox or restricted user namespaces).");
			}

			if (sshPath is null)
			{
				diagnostics.Add("No SSH server (dropbear or sshd) found.");
			}

			if (sftpPath is null)
			{
				diagnostics.Add("No sftp-server helper found.");
			}

			if (gzipPath is null)
			{
				diagnostics.Add("gzip not found on PATH.");
			}

			if (sshKeygen is null)
			{
				diagnostics.Add("ssh-keygen not found on PATH.");
			}

			if (plocatePath is null)
			{
				diagnostics.Add("plocate not found (live plocate tests will skip unless installed).");
			}
			else if (!plocateDbReadable)
			{
				diagnostics.Add("/var/lib/plocate/plocate.db is missing or not directly readable (setgid plocate may still succeed).");
			}

			if (!workDirSafe && workDirDetail is not null)
			{
				diagnostics.Add(workDirDetail);
			}

			return new HostEnvironmentInfo
			{
				Os = os,
				Architecture = arch,
				DotNetSdkVersion = sdkVersion,
				BwrapPath = bwrap,
				BwrapUsable = bwrapUsable,
				SshServerPath = sshPath,
				SshServerKind = sshKind,
				SftpServerPath = sftpPath,
				GzipPath = gzipPath,
				SshKeygenPath = sshKeygen,
				PlocatePath = plocatePath,
				PlocateDbReadable = plocateDbReadable,
				DropbearWorkDirSafe = workDirSafe,
				DropbearWorkDirDetail = workDirDetail,
				Diagnostics = diagnostics,
			};
		}

		if (os == HostOs.MacOs)
		{
			var sandboxExec = File.Exists("/usr/bin/sandbox-exec") ? "/usr/bin/sandbox-exec" : null;
			var mdutil = FindExecutable("mdutil", ["/usr/bin/mdutil"]);
			var mdfind = FindExecutable("mdfind", ["/usr/bin/mdfind"]);
			var blindSpot = GetSpotlightBlindSpotReason(repoRoot);
			var (hasDisplay, displayDetail) = ProbeMacDisplay();

			if (sandboxExec is null)
			{
				diagnostics.Add("/usr/bin/sandbox-exec not found.");
			}

			if (blindSpot is not null)
			{
				diagnostics.Add($"Spotlight blind spot: {blindSpot}");
			}

			if (hasDisplay == false && displayDetail is not null)
			{
				diagnostics.Add(displayDetail);
			}

			return new HostEnvironmentInfo
			{
				Os = os,
				Architecture = arch,
				DotNetSdkVersion = sdkVersion,
				SandboxExecPath = sandboxExec,
				MdutilPath = mdutil,
				MdfindPath = mdfind,
				CheckoutPath = Path.GetFullPath(repoRoot),
				SpotlightBlindSpotReason = blindSpot,
				HasAwakeDisplay = hasDisplay,
				DisplayDetail = displayDetail,
				Diagnostics = diagnostics,
			};
		}

		if (os == HostOs.Windows)
		{
			var build = Environment.OSVersion.Version.Build;
			var (pipeFound, pipeName) = ProbeEverythingNamedPipe();

			if (build < 17763)
			{
				diagnostics.Add($"Windows build {build} is below 17763 (AppContainer Win32k support required).");
			}
			else if (build < 20348)
			{
				diagnostics.Add($"Windows build {build} is below 20348 (TLS 1.3 SChannel requires Windows 11 / Server 2022+).");
			}

			if (!pipeFound)
			{
				diagnostics.Add("No running Everything 1.5 named pipe detected (live Everything tests will auto-skip in dev mode).");
			}

			return new HostEnvironmentInfo
			{
				Os = os,
				Architecture = arch,
				DotNetSdkVersion = sdkVersion,
				WindowsBuildNumber = build,
				EverythingPipeDetected = pipeFound,
				EverythingPipeName = pipeName,
				Diagnostics = diagnostics,
			};
		}

		return new HostEnvironmentInfo
		{
			Os = os,
			Architecture = arch,
			DotNetSdkVersion = sdkVersion,
			Diagnostics = ["Unsupported host OS detected."],
		};
	}

	public static StrictGateResult EvaluateStrictGates(HostEnvironmentInfo env, CiOptions options)
	{
		var errors = new List<string>();
		var warnings = new List<string>();

		if (!options.StrictCi)
		{
			warnings.AddRange(env.Diagnostics);
			return new StrictGateResult(errors, warnings);
		}

		switch (env.Os)
		{
			case HostOs.Linux:
				if (env.BwrapPath is null)
				{
					errors.Add("Strict CI (Linux): 'bwrap' (bubblewrap) is required but was not found.");
				}
				else if (!env.BwrapUsable)
				{
					errors.Add($"Strict CI (Linux): 'bwrap' at '{env.BwrapPath}' failed '--unshare-all' usability probe.");
				}

				if (env.SshServerPath is null)
				{
					errors.Add("Strict CI (Linux): an SSH server ('dropbear' or 'sshd') is required but was not found.");
				}

				if (env.SftpServerPath is null)
				{
					errors.Add("Strict CI (Linux): 'sftp-server' is required but was not found.");
				}

				if (env.GzipPath is null)
				{
					errors.Add("Strict CI (Linux): 'gzip' is required but was not found.");
				}

				if (env.SshKeygenPath is null)
				{
					errors.Add("Strict CI (Linux): 'ssh-keygen' is required but was not found.");
				}

				if (!options.SkipLiveIndexers && env.PlocatePath is null)
				{
					errors.Add("Strict CI (Linux): 'plocate' is required when live indexers are enabled. Install plocate (and run updatedb) or pass --skip-live-indexers.");
				}

				if (!env.DropbearWorkDirSafe && env.DropbearWorkDirDetail is not null)
				{
					warnings.Add(env.DropbearWorkDirDetail);
				}
				break;

			case HostOs.MacOs:
				if (env.SandboxExecPath is null)
				{
					errors.Add("Strict CI (macOS): '/usr/bin/sandbox-exec' is required but was not found.");
				}

				if (env.SpotlightBlindSpotReason is not null)
				{
					if (!options.SkipLiveIndexers)
					{
						errors.Add($"Strict CI (macOS): {env.SpotlightBlindSpotReason} Pass --skip-live-indexers or move the checkout outside Spotlight blind spots.");
					}
					else
					{
						warnings.Add($"Spotlight blind spot: {env.SpotlightBlindSpotReason}");
					}
				}

				if (!options.AllowHeadlessMacOs && env.HasAwakeDisplay == false)
				{
					errors.Add($"Strict CI (macOS): {env.DisplayDetail ?? "No awake macOS display is available."} Keep an active display session awake or pass --allow-headless-macos.");
				}
				break;

			case HostOs.Windows:
				if (env.WindowsBuildNumber < 17763)
				{
					errors.Add($"Strict CI (Windows): OS build {env.WindowsBuildNumber} is below 17763 (AppContainer Win32k required).");
				}
				else if (env.WindowsBuildNumber < 20348)
				{
					warnings.Add($"Windows build {env.WindowsBuildNumber} is below 20348 (TLS 1.3 SChannel requires Windows 11 / Server 2022+).");
				}

				if (!options.SkipLiveIndexers && !env.EverythingPipeDetected)
				{
					errors.Add("Strict CI (Windows): No running Everything 1.5 named pipe detected while live indexers are enabled. Start Everything 1.5 (matching integrity level) or pass --skip-live-indexers.");
				}
				break;
		}

		return new StrictGateResult(errors, warnings);
	}

	public static Dictionary<string, string?> BuildEnvironmentOverrides(HostEnvironmentInfo env, CiOptions options)
	{
		var overrides = new Dictionary<string, string?>(StringComparer.Ordinal);

		if (options.StrictCi)
		{
			switch (env.Os)
			{
				case HostOs.Linux:
					if (!options.SkipLiveIndexers)
					{
						overrides["CRABCOMMANDER_LIVE_PLOCATE"] = "1";
					}
					break;

				case HostOs.MacOs:
					if (!options.SkipLiveIndexers)
					{
						overrides["CRABCOMMANDER_LIVE_SPOTLIGHT"] = "1";
					}
					if (!options.AllowHeadlessMacOs)
					{
						overrides["CRABCOMMANDER_REQUIRE_MAC_DESKTOP"] = "1";
					}
					break;

				case HostOs.Windows:
					if (!options.SkipLiveIndexers)
					{
						overrides["EVERYTHING3_LIVE_TEST"] = "1";
					}
					break;
			}
		}

		if (options.SkipLiveIndexers)
		{
			overrides["CRABCOMMANDER_SKIP_LIVE_INDEXERS"] = "1";
		}

		if (options.IncludeBenchmarks)
		{
			overrides["CRABCOMMANDER_BENCHMARKS"] = "1";
		}

		return overrides;
	}

	public static string? GetSpotlightBlindSpotReason(string checkoutPath)
	{
		var normalized = (OperatingSystem.IsWindows() && checkoutPath.StartsWith('/'))
			? checkoutPath.Replace('\\', '/')
			: Path.GetFullPath(checkoutPath).Replace('\\', '/');
		foreach (var prefix in SpotlightBlindSpotPrefixes)
		{
			if (string.Equals(normalized, prefix, StringComparison.OrdinalIgnoreCase) ||
				normalized.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))
			{
				return $"Checkout path '{normalized}' is under Spotlight blind spot '{prefix}'.";
			}
		}

		var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
		foreach (var segment in segments)
		{
			if (segment.StartsWith('.'))
			{
				return $"Checkout path '{normalized}' contains dot-prefixed segment '{segment}' skipped by Spotlight.";
			}
		}

		return null;
	}

	private static HostOs DetectOs()
	{
		if (OperatingSystem.IsLinux())
		{
			return HostOs.Linux;
		}
		if (OperatingSystem.IsMacOS())
		{
			return HostOs.MacOs;
		}
		if (OperatingSystem.IsWindows())
		{
			return HostOs.Windows;
		}
		return HostOs.Other;
	}

	private static string? ProbeDotNetSdkVersion(string repoRoot)
	{
		try
		{
			var result = ProcessRunner.RunAsync("dotnet", ["--version"], repoRoot, throwOnNonZeroExit: false)
				.GetAwaiter()
				.GetResult();
			if (result.ExitCode == 0)
			{
				var version = result.StandardOutput.Trim();
				return string.IsNullOrEmpty(version) ? null : version;
			}
		}
		catch
		{
			// Ignore probe failures.
		}

		return null;
	}

	private static (string? Path, string? Kind) FindSshServer()
	{
		var dropbear = FindExecutableFromEnvAndPaths(
			"DROPBEAR_PATH",
			"dropbear",
			["/usr/local/bin/dropbear", "/usr/bin/dropbear", "/usr/sbin/dropbear", "/sandbox/bin/dropbear"]);
		if (dropbear is not null)
		{
			return (dropbear, "dropbear");
		}

		var sshd = FindExecutableFromEnvAndPaths(
			"SSHD_PATH",
			"sshd",
			["/usr/sbin/sshd", "/usr/bin/sshd", "/usr/local/sbin/sshd", "/usr/local/bin/sshd"]);
		if (sshd is not null)
		{
			return (sshd, "sshd");
		}

		return (null, null);
	}

	private static string? FindSftpServer()
	{
		return FindExecutableFromEnvAndPaths(
			"DROPBEAR_SFTPSERVER",
			"sftp-server",
			[
				"/usr/libexec/openssh/sftp-server",
				"/usr/lib/openssh/sftp-server",
				"/usr/lib/sftp-server",
				"/usr/libexec/sftp-server",
			]);
	}

	private static string? FindExecutableFromEnvAndPaths(string envVar, string name, string[] candidates)
	{
		var fromEnv = Environment.GetEnvironmentVariable(envVar);
		if (!string.IsNullOrWhiteSpace(fromEnv) && File.Exists(fromEnv))
		{
			return fromEnv;
		}

		return FindExecutable(name, candidates);
	}

	private static string? FindExecutable(string name, string[] candidates)
	{
		foreach (var candidate in candidates)
		{
			if (File.Exists(candidate))
			{
				return candidate;
			}
		}

		var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
		foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
		{
			var candidate = Path.Combine(dir, name);
			if (File.Exists(candidate))
			{
				return candidate;
			}

			if (OperatingSystem.IsWindows())
			{
				var exeCandidate = Path.Combine(dir, name + ".exe");
				if (File.Exists(exeCandidate))
				{
					return exeCandidate;
				}
			}
		}

		return null;
	}

	private static bool ProbeBwrapUsable(string bwrapPath)
	{
		try
		{
			var trueBin = File.Exists("/bin/true") ? "/bin/true" : "/usr/bin/true";
			var args = new List<string>
			{
				"--unshare-all",
				"--clearenv",
				"--die-with-parent",
				"--dev", "/dev",
				"--proc", "/proc",
			};

			foreach (var sysDir in new[] { "/usr", "/lib", "/lib64", "/bin", "/sbin", "/etc" })
			{
				if (Directory.Exists(sysDir))
				{
					args.Add("--ro-bind");
					args.Add(sysDir);
					args.Add(sysDir);
				}
			}

			args.Add("--");
			args.Add(trueBin);

			var result = ProcessRunner.RunAsync(bwrapPath, args, throwOnNonZeroExit: false)
				.GetAwaiter()
				.GetResult();
			return result.ExitCode == 0;
		}
		catch
		{
			return false;
		}
	}

	private static bool ProbePlocateDbReadable()
	{
		const string dbPath = "/var/lib/plocate/plocate.db";
		if (!File.Exists(dbPath))
		{
			return false;
		}

		try
		{
			using var fs = File.Open(dbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
			return true;
		}
		catch
		{
			return false;
		}
	}

	private static (bool Safe, string? Detail) ProbeDropbearWorkDir(string? sshKind) =>
		ProbeDropbearWorkDir(
			sshKind,
			Environment.GetEnvironmentVariable("CRABCOMMANDER_TEST_WORKDIR"),
			[
				Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
				Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
			],
			Path.GetTempPath());

	internal static (bool Safe, string? Detail) ProbeDropbearWorkDir(
		string? sshKind,
		string? overrideDir,
		IReadOnlyList<string> candidates,
		string tempPath,
		Func<string, bool>? isPrivate = null,
		Func<string, bool>? isWritable = null,
		Func<string, bool>? directoryExists = null)
	{
		var requirePrivateAncestor = !string.Equals(sshKind, "sshd", StringComparison.Ordinal);
		var checkPrivate = isPrivate ?? IsPosixPathPrivate;
		var checkWritable = isWritable ?? IsWritableDirectory;
		var checkExists = directoryExists ?? Directory.Exists;

		if (!string.IsNullOrWhiteSpace(overrideDir))
		{
			if (!checkExists(overrideDir))
			{
				return (false, $"CRABCOMMANDER_TEST_WORKDIR ('{overrideDir}') does not exist.");
			}

			if (requirePrivateAncestor && !checkPrivate(overrideDir))
			{
				return (false, $"CRABCOMMANDER_TEST_WORKDIR ('{overrideDir}') has group/world-writable ancestors.");
			}

			if (!checkWritable(overrideDir))
			{
				return (false, $"CRABCOMMANDER_TEST_WORKDIR ('{overrideDir}') is not writable.");
			}

			return (true, null);
		}

		foreach (var candidate in candidates)
		{
			if (!string.IsNullOrWhiteSpace(candidate) && checkExists(candidate) && checkPrivate(candidate))
			{
				if (checkWritable(candidate))
				{
					return (true, null);
				}

				break;
			}
		}

		if (!requirePrivateAncestor)
		{
			if (!string.IsNullOrWhiteSpace(tempPath) && checkExists(tempPath) && checkWritable(tempPath))
			{
				return (true, null);
			}

			return (false, "No writable temporary directory found for OpenSSH sshd work directory.");
		}

		return (false, "No writable private directory found for Dropbear authorized_keys (checked LocalApplicationData and UserProfile; set CRABCOMMANDER_TEST_WORKDIR to a writable mode 700 directory).");
	}

	private static bool IsWritableDirectory(string directory)
	{
		var probePath = Path.Combine(directory, $".cc-write-probe-{Guid.NewGuid():N}");
		try
		{
			Directory.CreateDirectory(probePath);
			Directory.Delete(probePath);
			return true;
		}
		catch
		{
			return false;
		}
	}

	private static bool IsPosixPathPrivate(string path)
	{
		try
		{
			var current = new DirectoryInfo(path);
			while (current is not null)
			{
				if (current.Exists)
				{
					var mode = current.UnixFileMode;
					if ((mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
					{
						return false;
					}
				}

				current = current.Parent;
			}

			return true;
		}
		catch (PlatformNotSupportedException)
		{
			return true;
		}
		catch
		{
			return false;
		}
	}

	private static (bool? HasAwakeDisplay, string? Detail) ProbeMacDisplay()
	{
		if (!OperatingSystem.IsMacOS())
		{
			return (null, null);
		}

		try
		{
			var session = CGSessionCopyCurrentDictionary();
			if (session == IntPtr.Zero)
			{
				return (false, "No macOS WindowServer GUI session is available (CGSessionCopyCurrentDictionary returned null).");
			}

			CFRelease(session);
			var rc = CVDisplayLinkCreateWithActiveCGDisplays(out var displayLink);
			if (rc == 0 && displayLink != IntPtr.Zero)
			{
				CVDisplayLinkRelease(displayLink);
				return (true, null);
			}

			return (false, $"macOS display link unavailable (CVDisplayLinkCreateWithActiveCGDisplays returned {rc}).");
		}
		catch (Exception ex)
		{
			return (null, $"Unable to probe macOS display state: {ex.Message}");
		}
	}

	private static (bool Found, string? PipeName) ProbeEverythingNamedPipe()
	{
		if (!OperatingSystem.IsWindows())
		{
			return (false, null);
		}

		try
		{
			var matches = Directory.GetFiles(@"\\.\pipe\", "Everything IPC*");
			if (matches.Length > 0)
			{
				return (true, Path.GetFileName(matches[0]));
			}
		}
		catch
		{
			// Fallback to direct existence check for standard instances.
		}

		string[] known = [@"\\.\pipe\Everything IPC", @"\\.\pipe\Everything IPC (1.5a)"];
		foreach (var candidate in known)
		{
			if (File.Exists(candidate))
			{
				return (true, Path.GetFileName(candidate));
			}
		}

		return (false, null);
	}

	[DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
	private static extern IntPtr CGSessionCopyCurrentDictionary();

	[DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
	private static extern void CFRelease(IntPtr cf);

	[DllImport("/System/Library/Frameworks/CoreVideo.framework/CoreVideo")]
	private static extern int CVDisplayLinkCreateWithActiveCGDisplays(out IntPtr displayLinkOut);

	[DllImport("/System/Library/Frameworks/CoreVideo.framework/CoreVideo")]
	private static extern void CVDisplayLinkRelease(IntPtr displayLink);
}
