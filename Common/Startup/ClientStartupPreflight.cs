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

using System.Runtime.Versioning;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Security;
using CrabCommander.Common.Settings;

namespace CrabCommander.Common.Startup;

public sealed record StartupPreflightReport(
	IReadOnlyList<string> Errors,
	IReadOnlyList<string> Warnings,
	string CapabilitiesSummary)
{
	public bool HasErrors => Errors.Count > 0;
}

public sealed class StartupPreflightContext
{
	public string? BaseDirectory { get; init; }
	public string? SettingsDirectory { get; init; }
	public bool? IsFileLoggingActive { get; init; }
	public bool? IsMacOs { get; init; }
	public bool? IsWindows { get; init; }
	public bool? IsWindowsVersionAtLeast1803 { get; init; }
	public int? UdsPathLength { get; init; }
	public Func<string, bool>? FileExists { get; init; }
	public Func<string, bool>? DirectoryExists { get; init; }
	public Func<string, bool>? CanWriteDirectory { get; init; }
	public Func<string, UnixFileMode>? GetUnixFileMode { get; init; }
	public Func<LocalHostCapabilities>? ProbeCapabilities { get; init; }
}

/// <summary>
/// Runs fast, non-blocking startup diagnostics for client prerequisites (writable user directories,
/// co-located binaries, shipped themes, macOS/Windows platform constraints, and TLS capabilities).
/// </summary>
public static class ClientStartupPreflight
{
	public static StartupPreflightReport Run(StartupPreflightContext? context = null)
	{
		var errors = new List<string>();
		var warnings = new List<string>();

		var baseDir = context?.BaseDirectory ?? AppContext.BaseDirectory;
		var settingsDir = context?.SettingsDirectory ?? Path.GetDirectoryName(SettingsDbContext.DbPath) ?? string.Empty;
		var isFileLoggingActive = context?.IsFileLoggingActive ?? LoggerFactory.IsFileLoggingActive;
		var isMacOs = context?.IsMacOs ?? OperatingSystem.IsMacOS();
		var isWindows = context?.IsWindows ?? OperatingSystem.IsWindows();
		var fileExists = context?.FileExists ?? File.Exists;
		var dirExists = context?.DirectoryExists ?? System.IO.Directory.Exists;
		var canWriteDir = context?.CanWriteDirectory ?? ProbeDirectoryWritable;

		if (string.IsNullOrWhiteSpace(settingsDir) || !canWriteDir(settingsDir))
		{
			errors.Add($"Settings directory '{settingsDir}' is not writable; user settings cannot be saved.");
		}

		if (!isFileLoggingActive)
		{
			warnings.Add($"File logging is inactive (could not write '{LoggerFactory.LogFilePath}'); logging to console only.");
		}

		var serverHostName = isWindows ? "Server.Grpc.exe" : "Server.Grpc";
		var serverHostPath = Path.Combine(baseDir, serverHostName);
		var serverDllPath = Path.Combine(baseDir, "Server.Grpc.dll");
		if (!isMacOs && !fileExists(serverHostPath) && !fileExists(serverDllPath))
		{
			warnings.Add($"Co-located server binary '{serverHostName}' (or 'Server.Grpc.dll') was not found in '{baseDir}'. Local server mode will fail.");
		}

		var workerHostName = isWindows ? "Decoder.Worker.exe" : "Decoder.Worker";
		var workerHostPath = Path.Combine(baseDir, workerHostName);
		var workerDllPath = Path.Combine(baseDir, "Decoder.Worker.dll");
		if (!fileExists(workerHostPath) && !fileExists(workerDllPath))
		{
			warnings.Add($"Co-located decoder binary '{workerHostName}' (or 'Decoder.Worker.dll') was not found in '{baseDir}'. Thumbnails and previews may be unavailable.");
		}

		var themesDir = Path.Combine(baseDir, "themes");
		if (!dirExists(themesDir))
		{
			warnings.Add($"Shipped themes directory '{themesDir}' was not found; falling back to built-in default theme.");
		}

		if (isMacOs)
		{
			if (baseDir.Contains("/AppTranslocation/", StringComparison.OrdinalIgnoreCase))
			{
				warnings.Add(
					$"CrabCommander is running under macOS App Translocation ('{baseDir}'). " +
					"Move the extracted folder out of Downloads or run 'xattr -dr com.apple.quarantine .' in Terminal.");
			}

			CheckUnixExecuteBit(workerHostPath, workerHostName, fileExists, context?.GetUnixFileMode, warnings);

			if (!fileExists("/usr/bin/sandbox-exec"))
			{
				warnings.Add("macOS Seatbelt (/usr/bin/sandbox-exec) was not found; sandboxed thumbnail decoding will be unavailable.");
			}
		}

		if (isWindows)
		{
			var isWin1803 = context?.IsWindowsVersionAtLeast1803 ?? OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763);
			if (!isWin1803)
			{
				errors.Add("Windows 10 version 1803 (build 17763) or newer is required for AF_UNIX local server sockets.");
			}

			var udsLen = context?.UdsPathLength ?? ChannelHelper.UDS_PATH.Length;
			if (udsLen > 108)
			{
				errors.Add($"Local Unix socket path exceeds the 108-byte platform sun_path limit ({udsLen} chars).");
			}
		}

		var capabilities = (context?.ProbeCapabilities ?? RuntimeCapabilities.ProbeLocal)();
		if (!capabilities.CanRunMtls)
		{
			errors.Add("Local host does not meet TLS 1.3 mTLS requirements; local and remote gRPC connections will fail.");
		}

		return new StartupPreflightReport(errors, warnings, capabilities.FormatSummary());
	}

	[UnsupportedOSPlatform("windows")]
	private static UnixFileMode DefaultGetUnixFileMode(string path) => File.GetUnixFileMode(path);

	private static void CheckUnixExecuteBit(
		string binaryPath,
		string displayName,
		Func<string, bool> fileExists,
		Func<string, UnixFileMode>? getMode,
		List<string> warnings)
	{
		if (!fileExists(binaryPath))
		{
			return;
		}

		try
		{
			var mode = getMode is not null
				? getMode(binaryPath)
				: OperatingSystem.IsWindows()
					? UnixFileMode.UserExecute
					: DefaultGetUnixFileMode(binaryPath);
			if ((mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0)
			{
				warnings.Add($"Binary '{displayName}' is missing execute permissions (+x). Run 'chmod +x {displayName}' in the application directory.");
			}
		}
		catch (Exception ex)
		{
			warnings.Add($"Could not inspect execute permissions on '{displayName}': {ex.Message}");
		}
	}

	private static bool ProbeDirectoryWritable(string directoryPath)
	{
		try
		{
			System.IO.Directory.CreateDirectory(directoryPath);
			var probePath = Path.Combine(directoryPath, $".cc-write-probe-{Guid.NewGuid():N}");
			using (File.Create(probePath, 1, FileOptions.DeleteOnClose))
			{
			}
			return true;
		}
		catch
		{
			return false;
		}
	}
}
