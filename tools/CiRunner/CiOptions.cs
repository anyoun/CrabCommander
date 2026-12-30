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

namespace CrabCommander.CiRunner;

public enum CiCommand
{
	Validate,
	LicenseHeaders,
}

public sealed record LicenseHeaderOptions
{
	public bool Check { get; init; }
	public bool DryRun { get; init; }
	public bool Update { get; init; }
	public bool Verbose { get; init; }
	public bool ShowHelp { get; init; }
	public IReadOnlyList<string> Paths { get; init; } = [];
}

public sealed record CiOptions
{
	public CiCommand Command { get; init; } = CiCommand.Validate;
	public bool StrictCi { get; init; }
	public string Configuration { get; init; } = "Debug";
	public bool NoRestore { get; init; }
	public string? NuGetConfig { get; init; }
	public bool NoAppHost { get; init; }
	public bool SkipIntegration { get; init; }
	public bool SkipLiveIndexers { get; init; }
	public bool AllowHeadlessMacOs { get; init; }
	public bool IncludeBenchmarks { get; init; }
	public string? ResultsDir { get; init; }
	public string HangTimeout { get; init; } = "240s";
	public bool KeepGoing { get; init; }
	public bool DryRun { get; init; }
	public bool ShowHelp { get; init; }
	public LicenseHeaderOptions LicenseHeaders { get; init; } = new();

	public const string UsageText = """
		CrabCommander CI Validation Runner

		Usage:
		  dotnet run --project tools/CiRunner -- [options]
		  dotnet run --project tools/CiRunner -- license-headers [options] [paths...]

		Validation Options:
		  --ci                       Strict CI runner mode (fails fast on missing host tools; enables live indexer/desktop checks).
		  --configuration <cfg>      Build configuration: Debug or Release (default: Debug).
		  --no-restore               Skip dotnet restore.
		  --nuget-config <path>      Pass --configfile <path> to dotnet restore.
		  --no-apphost               Pass -p:UseAppHost=false to dotnet build.
		  --skip-integration         Skip host-platform integration test suite.
		  --skip-live-indexers       Do not force live plocate/Spotlight/Everything 1.5 tests in --ci mode.
		  --allow-headless-macos     Do not set CRABCOMMANDER_REQUIRE_MAC_DESKTOP=1 on macOS in --ci mode.
		  --include-benchmarks       Run opt-in benchmark tests (sets CRABCOMMANDER_BENCHMARKS=1).
		  --results-dir <dir>        Write TRX test logs and copy screenshots into <dir>.
		  --hang-timeout <duration>  Blame hang timeout for dotnet test (default: 240s).
		  --keep-going               Continue executing remaining steps after a failure.
		  --dry-run                  Print the execution plan without running build/test commands.
		  -h, --help                 Show this help text.

		License Header Options (subcommand: license-headers):
		  --check                    Verify all eligible files have the exact expected header; exit 1 if any are missing or outdated.
		  --dry-run                  Show which files would be modified without writing any changes.
		  --update                   Rewrite existing outdated Crab Commander license headers.
		  -v, --verbose              Print up-to-date and skipped files as well.
		  -h, --help                 Show this help text.
		""";

	public static bool TryParse(IReadOnlyList<string> args, out CiOptions options, out string? error)
	{
		error = null;
		options = new CiOptions();

		if (args.Count > 0 && string.Equals(args[0], "license-headers", StringComparison.Ordinal))
		{
			if (!TryParseLicenseHeaders(args.Skip(1).ToList(), out var lhOptions, out error))
			{
				return false;
			}

			options = new CiOptions
			{
				Command = CiCommand.LicenseHeaders,
				ShowHelp = lhOptions.ShowHelp,
				LicenseHeaders = lhOptions,
			};
			return true;
		}

		var strictCi = false;
		var configuration = "Debug";
		var noRestore = false;
		string? nugetConfig = null;
		var noAppHost = false;
		var skipIntegration = false;
		var skipLiveIndexers = false;
		var allowHeadlessMacOs = false;
		var includeBenchmarks = false;
		string? resultsDir = null;
		var hangTimeout = "240s";
		var keepGoing = false;
		var dryRun = false;
		var showHelp = false;

		for (var i = 0; i < args.Count; i++)
		{
			var arg = args[i];
			switch (arg)
			{
				case "-h":
				case "--help":
					showHelp = true;
					break;
				case "--ci":
					strictCi = true;
					break;
				case "--configuration":
				case "-c":
					if (!TryReadValue(args, ref i, arg, out var cfg, out error))
					{
						return false;
					}
					if (string.Equals(cfg, "Debug", StringComparison.OrdinalIgnoreCase))
					{
						configuration = "Debug";
					}
					else if (string.Equals(cfg, "Release", StringComparison.OrdinalIgnoreCase))
					{
						configuration = "Release";
					}
					else
					{
						error = $"Invalid value '{cfg}' for {arg}. Expected 'Debug' or 'Release'.";
						return false;
					}
					break;
				case "--no-restore":
					noRestore = true;
					break;
				case "--nuget-config":
					if (!TryReadValue(args, ref i, arg, out nugetConfig, out error))
					{
						return false;
					}
					break;
				case "--no-apphost":
					noAppHost = true;
					break;
				case "--skip-integration":
					skipIntegration = true;
					break;
				case "--skip-live-indexers":
					skipLiveIndexers = true;
					break;
				case "--allow-headless-macos":
					allowHeadlessMacOs = true;
					break;
				case "--include-benchmarks":
					includeBenchmarks = true;
					break;
				case "--results-dir":
					if (!TryReadValue(args, ref i, arg, out resultsDir, out error))
					{
						return false;
					}
					break;
				case "--hang-timeout":
					if (!TryReadValue(args, ref i, arg, out var timeout, out error))
					{
						return false;
					}
					if (string.IsNullOrWhiteSpace(timeout))
					{
						error = $"Option '{arg}' requires a non-empty duration value.";
						return false;
					}
					hangTimeout = timeout.Trim();
					break;
				case "--keep-going":
					keepGoing = true;
					break;
				case "--dry-run":
					dryRun = true;
					break;
				default:
					error = $"Unknown option '{arg}'.";
					return false;
			}
		}

		options = new CiOptions
		{
			Command = CiCommand.Validate,
			StrictCi = strictCi,
			Configuration = configuration,
			NoRestore = noRestore,
			NuGetConfig = nugetConfig,
			NoAppHost = noAppHost,
			SkipIntegration = skipIntegration,
			SkipLiveIndexers = skipLiveIndexers,
			AllowHeadlessMacOs = allowHeadlessMacOs,
			IncludeBenchmarks = includeBenchmarks,
			ResultsDir = resultsDir,
			HangTimeout = hangTimeout,
			KeepGoing = keepGoing,
			DryRun = dryRun,
			ShowHelp = showHelp,
		};
		return true;
	}

	private static bool TryParseLicenseHeaders(
		IReadOnlyList<string> args,
		out LicenseHeaderOptions options,
		out string? error)
	{
		error = null;
		options = new LicenseHeaderOptions();

		var check = false;
		var dryRun = false;
		var update = false;
		var verbose = false;
		var showHelp = false;
		var paths = new List<string>();
		var stopOptions = false;

		for (var i = 0; i < args.Count; i++)
		{
			var arg = args[i];
			if (!stopOptions && arg == "--")
			{
				stopOptions = true;
				continue;
			}

			if (!stopOptions && arg.StartsWith('-'))
			{
				switch (arg)
				{
					case "-h":
					case "--help":
						showHelp = true;
						break;
					case "--check":
						check = true;
						break;
					case "--dry-run":
						dryRun = true;
						break;
					case "--update":
						update = true;
						break;
					case "-v":
					case "--verbose":
						verbose = true;
						break;
					default:
						error = $"Unknown option '{arg}' for subcommand 'license-headers'.";
						return false;
				}
			}
			else
			{
				paths.Add(arg);
			}
		}

		options = new LicenseHeaderOptions
		{
			Check = check,
			DryRun = dryRun,
			Update = update,
			Verbose = verbose,
			ShowHelp = showHelp,
			Paths = paths,
		};
		return true;
	}

	private static bool TryReadValue(
		IReadOnlyList<string> args,
		ref int index,
		string optionName,
		out string value,
		out string? error)
	{
		if (index + 1 >= args.Count || string.IsNullOrEmpty(args[index + 1]))
		{
			value = string.Empty;
			error = $"Option '{optionName}' requires a value.";
			return false;
		}

		index++;
		value = args[index];
		error = null;
		return true;
	}
}
