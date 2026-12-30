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

namespace CrabCommander.ReleaseBuilder;

public sealed class ReleaseOptions
{
	public static readonly string[] DefaultClientRids = ["osx-arm64", "win-x64", "win-arm64", "linux-x64", "linux-arm64"];
	public static readonly string[] DefaultLinuxRids = ["linux-x64", "linux-arm64"];

	public string Version { get; init; } = "0.1.0";
	public string OutputDirectory { get; init; } = "dist";
	public IReadOnlyList<string> ClientRids { get; init; } = DefaultClientRids;
	public IReadOnlyList<string> LinuxRids { get; init; } = DefaultLinuxRids;
	public bool IncludeLinuxBundles { get; init; } = true;
	public string? ReleaseApiUrl { get; init; }
	public string? NuGetConfigPath { get; init; }
	public bool NoAppHost { get; init; }
	public bool DryRun { get; init; }
	public bool ShowHelp { get; init; }

	public static bool TryParse(string[] args, out ReleaseOptions options, out string? error)
	{
		options = new ReleaseOptions();
		error = null;

		var version = "0.1.0";
		var output = "dist";
		IReadOnlyList<string> clientRids = DefaultClientRids;
		IReadOnlyList<string> linuxRids = DefaultLinuxRids;
		var includeLinux = true;
		string? releaseApiUrl = null;
		string? nugetConfig = null;
		var noAppHost = false;
		var dryRun = false;
		var showHelp = false;

		for (var i = 0; i < args.Length; i++)
		{
			var arg = args[i];
			switch (arg)
			{
				case "-h" or "--help" or "-?":
					showHelp = true;
					break;
				case "--no-linux-bundles":
					includeLinux = false;
					break;
				case "--no-apphost":
					noAppHost = true;
					break;
				case "--dry-run":
					dryRun = true;
					break;
				case "--version" when TryNextValue(args, ref i, out var v):
					version = v;
					break;
				case "--output" when TryNextValue(args, ref i, out var o):
					output = o;
					break;
				case "--rids" when TryNextValue(args, ref i, out var r):
					clientRids = SplitCsv(r);
					if (clientRids.Count == 0)
					{
						error = "--rids requires at least one RID.";
						return false;
					}
					break;
				case "--linux-rids" when TryNextValue(args, ref i, out var lr):
					linuxRids = SplitCsv(lr);
					if (linuxRids.Count == 0)
					{
						error = "--linux-rids requires at least one Linux RID.";
						return false;
					}
					break;
				case "--release-api-url" when TryNextValue(args, ref i, out var apiUrl):
					releaseApiUrl = apiUrl;
					break;
				case "--nuget-config" when TryNextValue(args, ref i, out var cfg):
					nugetConfig = cfg;
					break;
				default:
					error = $"Unknown or incomplete option '{arg}'.";
					return false;
			}
		}

		var trimmedVersion = version.Trim();
		if (!IsSafePathSegment(trimmedVersion))
		{
			error = $"--version '{trimmedVersion}' must be a valid single path segment without '/', '\\', or '..'.";
			return false;
		}

		var trimmedOutput = output.Trim();
		if (string.IsNullOrWhiteSpace(trimmedOutput))
		{
			error = "--output cannot be empty.";
			return false;
		}

		foreach (var rid in clientRids)
		{
			if (!IsSafePathSegment(rid))
			{
				error = $"--rids entry '{rid}' must be a valid single path segment without '/', '\\', or '..'.";
				return false;
			}
		}

		foreach (var linuxRid in linuxRids)
		{
			if (!IsSafePathSegment(linuxRid))
			{
				error = $"--linux-rids entry '{linuxRid}' must be a valid single path segment without '/', '\\', or '..'.";
				return false;
			}
		}

		options = new ReleaseOptions
		{
			Version = trimmedVersion,
			OutputDirectory = trimmedOutput,
			ClientRids = clientRids,
			LinuxRids = linuxRids,
			IncludeLinuxBundles = includeLinux,
			ReleaseApiUrl = releaseApiUrl,
			NuGetConfigPath = nugetConfig,
			NoAppHost = noAppHost,
			DryRun = dryRun,
			ShowHelp = showHelp,
		};
		return true;
	}

	internal static bool IsSafePathSegment(string? value)
	{
		if (string.IsNullOrWhiteSpace(value))
		{
			return false;
		}

		if (!string.Equals(value, value.Trim(), StringComparison.Ordinal))
		{
			return false;
		}

		if (value is "." or ".." || value.Contains("..", StringComparison.Ordinal))
		{
			return false;
		}

		if (value.IndexOfAny(['/', '\\', ':', '\0']) >= 0 ||
			value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
		{
			return false;
		}

		return string.Equals(Path.GetFileName(value), value, StringComparison.Ordinal);
	}

	private static bool TryNextValue(string[] args, ref int index, out string value)
	{
		if (index + 1 < args.Length)
		{
			value = args[++index];
			return true;
		}
		value = string.Empty;
		return false;
	}

	private static string[] SplitCsv(string csv) =>
		csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

	public static string UsageText =>
		"""
		CrabCommander ReleaseBuilder
		Usage:
		  dotnet run --project tools/ReleaseBuilder -- [options]

		Options:
		  --version <semver>        Release version (default: 0.1.0)
		  --output <dir>            Output directory (default: dist)
		  --rids <csv>              Client RIDs (default: osx-arm64,win-x64,win-arm64,linux-x64,linux-arm64)
		  --linux-rids <csv>        Embedded remote Linux RIDs (default: linux-x64,linux-arm64)
		  --no-linux-bundles        Skip building/embedding ServerBinaries/linux-*.tar.zst
		  --release-api-url <url>   Embed CrabCommanderReleaseApiUrl metadata (GitHub or Gitea-compatible API)
		  --nuget-config <file>     Custom NuGet.Config passed to dotnet restore/publish
		  --no-apphost              Pass -p:UseAppHost=false (for restricted container sandboxes)
		  --dry-run                 Print planned steps and validate repo paths without building
		  --help, -h                Show this help text
		""";
}
