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

namespace CrabCommander.CiRunner;

public enum StepStatus
{
	Passed,
	Failed,
	Skipped,
	Planned,
}

public sealed record PlannedCommand(
	string FileName,
	IReadOnlyList<string> Arguments,
	IReadOnlyDictionary<string, string?> Environment);

public sealed record PlannedStep(
	int Number,
	string Name,
	bool IsSkipped,
	string? SkipReason,
	IReadOnlyList<PlannedCommand> Commands);

public sealed record StepResult(
	int Number,
	string Name,
	StepStatus Status,
	TimeSpan Duration,
	string? Detail = null);

public sealed class ValidationPipeline
{
	private readonly string _repoRoot;
	private readonly CiOptions _options;
	private readonly ICommandRunner _commandRunner;
	private readonly TextWriter _stdout;
	private readonly TextWriter _stderr;

	public ValidationPipeline(
		string repoRoot,
		CiOptions options,
		ICommandRunner? commandRunner = null,
		TextWriter? stdout = null,
		TextWriter? stderr = null)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);
		_repoRoot = Path.GetFullPath(repoRoot);
		_options = options ?? throw new ArgumentNullException(nameof(options));
		_commandRunner = commandRunner ?? ProcessCommandRunner.Default;
		_stdout = stdout ?? Console.Out;
		_stderr = stderr ?? Console.Error;
	}

	public static string FindRepoRoot(string? startDirectory = null)
	{
		var candidates = new[]
		{
			startDirectory ?? Environment.CurrentDirectory,
			AppContext.BaseDirectory,
		};

		foreach (var start in candidates)
		{
			if (string.IsNullOrWhiteSpace(start))
			{
				continue;
			}

			var dir = new DirectoryInfo(Path.GetFullPath(start));
			while (dir is not null)
			{
				if (File.Exists(Path.Combine(dir.FullName, "CrabCommander.sln")))
				{
					return dir.FullName;
				}

				dir = dir.Parent;
			}
		}

		throw new DirectoryNotFoundException("Could not locate repository root containing CrabCommander.sln.");
	}

	public IReadOnlyList<PlannedStep> BuildPlan(HostEnvironmentInfo env)
	{
		var envOverrides = HostEnvironmentProbe.BuildEnvironmentOverrides(env, _options);
		var noAppHost = _options.NoAppHost ||
			string.Equals(Environment.GetEnvironmentVariable("CRABCOMMANDER_NO_APPHOST"), "1", StringComparison.Ordinal);

		var steps = new List<PlannedStep>();

		// 1. Preflight & Strict Tool Gate
		steps.Add(new PlannedStep(1, "Preflight & Strict Tool Gate", false, null, []));

		// 2. License Headers (AGPLv3+)
		steps.Add(new PlannedStep(2, "License Headers (AGPLv3+)", false, null, []));

		// 3. Repo Policy & Layering Invariants
		steps.Add(new PlannedStep(3, "Repo Policy & Layering Invariants", false, null, []));

		// 4. Restore
		if (_options.NoRestore)
		{
			steps.Add(new PlannedStep(4, "Restore", true, "--no-restore specified", []));
		}
		else
		{
			var restoreArgs = new List<string> { "restore", "CrabCommander.sln" };
			if (_options.StrictCi && !string.Equals(_options.Configuration, "Release", StringComparison.OrdinalIgnoreCase))
			{
				restoreArgs.Add("--locked-mode");
			}
			if (!string.IsNullOrWhiteSpace(_options.NuGetConfig))
			{
				restoreArgs.Add("--configfile");
				restoreArgs.Add(_options.NuGetConfig);
			}

			steps.Add(new PlannedStep(4, "Restore", false, null, [new PlannedCommand("dotnet", restoreArgs, new Dictionary<string, string?>())]));
		}

		// 5. Format Verification
		steps.Add(new PlannedStep(5, "Format Verification", false, null,
		[
			new PlannedCommand(
				"dotnet",
				["format", "Everything3.Net/Everything3.Net.csproj", "--verify-no-changes", "--no-restore"],
				new Dictionary<string, string?>()),
			new PlannedCommand(
				"dotnet",
				["format", "Everything3.Net.Tests/Everything3.Net.Tests.csproj", "--verify-no-changes", "--no-restore"],
				new Dictionary<string, string?>()),
		]));

		// 6. Solution Build
		var buildArgs = new List<string>
		{
			"build",
			"CrabCommander.sln",
			"-c",
			_options.Configuration,
			"--no-restore",
			"-m:1",
			"-p:CrabCommanderCiRunnerSelfHosted=true",
		};
		if (noAppHost)
		{
			buildArgs.Add("-p:UseAppHost=false");
		}
		steps.Add(new PlannedStep(6, "Solution Build", false, null, [new PlannedCommand("dotnet", buildArgs, new Dictionary<string, string?>())]));

		// 7. Server.Grpc --check-capabilities
		if (env.Os == HostOs.MacOs)
		{
			steps.Add(new PlannedStep(
				7,
				"Server.Grpc --check-capabilities",
				true,
				"Server.Grpc is not supported on macOS (server-side SslStream lacks TLS 1.3).",
				[]));
		}
		else
		{
			var serverDll = Path.Combine("Server.Grpc", "bin", _options.Configuration, "net10.0", "Server.Grpc.dll");
			steps.Add(new PlannedStep(
				7,
				"Server.Grpc --check-capabilities",
				false,
				null,
				[new PlannedCommand("dotnet", [serverDll, "--check-capabilities"], new Dictionary<string, string?>())]));
		}

		// 8. Everything3.Net.Tests
		steps.Add(new PlannedStep(
			8,
			"Everything3.Net.Tests",
			false,
			null,
			[new PlannedCommand(
				"dotnet",
				BuildTestArgs("Everything3.Net.Tests/Everything3.Net.Tests.csproj", _options.HangTimeout, filter: null, trxName: "Everything3.Net.Tests.trx"),
				envOverrides)]));

		// 9. Tests (Unit, UI, Theme & Host Sandbox/Indexer)
		steps.Add(new PlannedStep(
			9,
			"Tests (Unit, UI, Theme & Host Probe)",
			false,
			null,
			[new PlannedCommand(
				"dotnet",
				BuildTestArgs("Tests/Tests.csproj", _options.HangTimeout, filter: "FullyQualifiedName!~Integration", trxName: "Tests.UnitAndUi.trx"),
				envOverrides)]));

		// 10. Tests (Integration)
		if (_options.SkipIntegration)
		{
			steps.Add(new PlannedStep(10, "Tests (Integration)", true, "--skip-integration specified", []));
		}
		else
		{
			steps.Add(new PlannedStep(
				10,
				"Tests (Integration)",
				false,
				null,
				[new PlannedCommand(
					"dotnet",
					BuildTestArgs("Tests/Tests.csproj", _options.HangTimeout, filter: "FullyQualifiedName~Integration", trxName: "Tests.Integration.trx"),
					envOverrides)]));
		}

		// 11. Benchmarks (optional)
		if (!_options.IncludeBenchmarks)
		{
			steps.Add(new PlannedStep(11, "Benchmarks", true, "Pass --include-benchmarks to run opt-in benchmark tests.", []));
		}
		else
		{
			var benchEnv = new Dictionary<string, string?>(envOverrides, StringComparer.Ordinal)
			{
				["CRABCOMMANDER_BENCHMARKS"] = "1",
			};
			steps.Add(new PlannedStep(
				11,
				"Benchmarks",
				false,
				null,
				[new PlannedCommand(
					"dotnet",
					BuildTestArgs("Tests/Tests.csproj", "15m", filter: "FullyQualifiedName~Benchmarks|FullyQualifiedName~RemoteListingProbeTests", trxName: "Tests.Benchmarks.trx"),
					benchEnv)]));
		}

		return steps;
	}

	public async Task<int> ExecuteAsync(CancellationToken cancellationToken = default)
	{
		var env = HostEnvironmentProbe.Probe(_repoRoot);
		var plan = BuildPlan(env);

		PrintEnvironmentHeader(env);

		if (_options.DryRun)
		{
			PrintDryRunPlan(plan, env);
			return 0;
		}

		if (!string.IsNullOrWhiteSpace(_options.ResultsDir))
		{
			Directory.CreateDirectory(_options.ResultsDir);
		}

		var results = new List<StepResult>(plan.Count);
		var aborted = false;

		foreach (var step in plan)
		{
			cancellationToken.ThrowIfCancellationRequested();

			if (aborted)
			{
				results.Add(new StepResult(step.Number, step.Name, StepStatus.Skipped, TimeSpan.Zero, "Previous step failed."));
				continue;
			}

			if (step.IsSkipped)
			{
				_stdout.WriteLine($"[{step.Number:D2}/{plan.Count:D2}] SKIP  {step.Name} ({step.SkipReason})");
				results.Add(new StepResult(step.Number, step.Name, StepStatus.Skipped, TimeSpan.Zero, step.SkipReason));
				continue;
			}

			_stdout.WriteLine($"[{step.Number:D2}/{plan.Count:D2}] RUN   {step.Name}");
			var sw = Stopwatch.StartNew();
			StepResult result;

			try
			{
				result = step.Number switch
				{
					1 => RunPreflight(step, env),
					2 => RunLicenseCheck(step),
					3 => RunRepoPolicyCheck(step),
					_ => await RunPlannedCommandsAsync(step, cancellationToken).ConfigureAwait(false),
				};
			}
			catch (OperationCanceledException)
			{
				sw.Stop();
				results.Add(new StepResult(step.Number, step.Name, StepStatus.Failed, sw.Elapsed, "Canceled."));
				PrintSummaryTable(results);
				throw;
			}

			sw.Stop();
			result = result with { Duration = sw.Elapsed };
			results.Add(result);

			var statusTag = result.Status switch
			{
				StepStatus.Passed => "PASS",
				StepStatus.Skipped => "SKIP",
				_ => "FAIL",
			};
			var suffix = string.IsNullOrWhiteSpace(result.Detail) ? string.Empty : $" — {result.Detail}";
			_stdout.WriteLine($"[{step.Number:D2}/{plan.Count:D2}] {statusTag,-5} {step.Name} ({FormatDuration(result.Duration)}){suffix}");

			if (step.Number == 9 && !string.IsNullOrWhiteSpace(_options.ResultsDir))
			{
				CopyScreenshotsIfPresent();
			}

			if (result.Status == StepStatus.Failed && !_options.KeepGoing)
			{
				aborted = true;
			}
		}

		PrintSummaryTable(results);
		return results.Any(r => r.Status == StepStatus.Failed) ? 1 : 0;
	}

	private StepResult RunPreflight(PlannedStep step, HostEnvironmentInfo env)
	{
		var gate = HostEnvironmentProbe.EvaluateStrictGates(env, _options);
		foreach (var warning in gate.Warnings)
		{
			_stdout.WriteLine($"  warning: {warning}");
		}

		if (!gate.Passed)
		{
			foreach (var err in gate.Errors)
			{
				_stderr.WriteLine($"  error: {err}");
			}

			return new StepResult(step.Number, step.Name, StepStatus.Failed, TimeSpan.Zero, $"{gate.Errors.Count} strict CI gate error(s).");
		}

		return new StepResult(step.Number, step.Name, StepStatus.Passed, TimeSpan.Zero);
	}

	private StepResult RunLicenseCheck(PlannedStep step)
	{
		var summary = LicenseHeaderChecker.Run(
			_repoRoot,
			new LicenseHeaderOptions { Check = true },
			_stdout,
			_stderr);
		return summary.ExitCode == 0
			? new StepResult(step.Number, step.Name, StepStatus.Passed, TimeSpan.Zero)
			: new StepResult(step.Number, step.Name, StepStatus.Failed, TimeSpan.Zero, $"{summary.Missing} missing, {summary.Outdated} outdated.");
	}

	private StepResult RunRepoPolicyCheck(PlannedStep step)
	{
		var policy = RepoPolicyChecker.Check(_repoRoot);
		if (policy.IsClean)
		{
			_stdout.WriteLine("  All MIT isolation and zero-Avalonia layering invariants passed.");
			return new StepResult(step.Number, step.Name, StepStatus.Passed, TimeSpan.Zero);
		}

		foreach (var v in policy.Violations)
		{
			_stderr.WriteLine($"  [{v.Rule}] {v.RelativePath}: {v.Message}");
		}

		return new StepResult(
			step.Number,
			step.Name,
			StepStatus.Failed,
			TimeSpan.Zero,
			$"{policy.Violations.Count} policy violation(s).");
	}

	private async Task<StepResult> RunPlannedCommandsAsync(PlannedStep step, CancellationToken cancellationToken)
	{
		foreach (var cmd in step.Commands)
		{
			_stdout.WriteLine($"  > {ProcessRunner.FormatCommandLine(cmd.FileName, cmd.Arguments)}");
			var res = await _commandRunner.RunAsync(
				cmd.FileName,
				cmd.Arguments,
				_repoRoot,
				cmd.Environment,
				streamOutput: true,
				logPrefix: null,
				cancellationToken).ConfigureAwait(false);

			if (res.ExitCode != 0)
			{
				return new StepResult(
					step.Number,
					step.Name,
					StepStatus.Failed,
					TimeSpan.Zero,
					$"Exit code {res.ExitCode}.");
			}
		}

		return new StepResult(step.Number, step.Name, StepStatus.Passed, TimeSpan.Zero);
	}

	private List<string> BuildTestArgs(string projectPath, string hangTimeout, string? filter, string trxName)
	{
		var args = new List<string>
		{
			"test",
			projectPath,
			"-c",
			_options.Configuration,
			"--no-restore",
			"--no-build",
			"-m:1",
			"--blame-hang-timeout",
			hangTimeout,
		};

		if (!string.IsNullOrWhiteSpace(filter))
		{
			args.Add("--filter");
			args.Add(filter);
		}

		if (!string.IsNullOrWhiteSpace(_options.ResultsDir))
		{
			args.Add("--logger");
			args.Add($"trx;LogFileName={trxName}");
			args.Add("--results-directory");
			args.Add(_options.ResultsDir);
		}

		return args;
	}

	private void CopyScreenshotsIfPresent()
	{
		if (string.IsNullOrWhiteSpace(_options.ResultsDir))
		{
			return;
		}

		var sourceDir = Path.Combine(_repoRoot, "Tests", "bin", _options.Configuration, "net10.0", "screenshots");
		if (!Directory.Exists(sourceDir))
		{
			return;
		}

		var destDir = Path.Combine(_options.ResultsDir, "screenshots");
		Directory.CreateDirectory(destDir);
		foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
		{
			var relativePath = Path.GetRelativePath(sourceDir, file);
			var destFile = Path.Combine(destDir, relativePath);
			var destParent = Path.GetDirectoryName(destFile);
			if (!string.IsNullOrEmpty(destParent))
			{
				Directory.CreateDirectory(destParent);
			}
			File.Copy(file, destFile, overwrite: true);
		}

		_stdout.WriteLine($"  Copied screenshots to '{destDir}'.");
	}

	private void PrintEnvironmentHeader(HostEnvironmentInfo env)
	{
		_stdout.WriteLine($"CrabCommander CiRunner — {env.Os} ({env.Architecture}), .NET SDK {env.DotNetSdkVersion ?? "unknown"}, mode={(_options.StrictCi ? "ci-strict" : "dev")}, config={_options.Configuration}");
	}

	private void PrintDryRunPlan(IReadOnlyList<PlannedStep> plan, HostEnvironmentInfo env)
	{
		var gate = HostEnvironmentProbe.EvaluateStrictGates(env, _options);
		if (gate.Warnings.Count > 0)
		{
			_stdout.WriteLine("Environment diagnostics:");
			foreach (var warning in gate.Warnings)
			{
				_stdout.WriteLine($"  warning: {warning}");
			}
		}

		if (gate.Errors.Count > 0)
		{
			_stdout.WriteLine("Strict CI gate errors:");
			foreach (var err in gate.Errors)
			{
				_stdout.WriteLine($"  error: {err}");
			}
		}

		_stdout.WriteLine();
		_stdout.WriteLine("Execution Plan (dry run):");
		foreach (var step in plan)
		{
			if (step.IsSkipped)
			{
				_stdout.WriteLine($"  {step.Number,2}. [SKIP] {step.Name} — {step.SkipReason}");
				continue;
			}

			_stdout.WriteLine($"  {step.Number,2}. [RUN ] {step.Name}");
			foreach (var cmd in step.Commands)
			{
				var envPrefix = cmd.Environment.Count == 0
					? string.Empty
					: string.Join(' ', cmd.Environment.Select(kv => $"{kv.Key}={kv.Value}")) + " ";
				_stdout.WriteLine($"      $ {envPrefix}{ProcessRunner.FormatCommandLine(cmd.FileName, cmd.Arguments)}");
			}
		}
	}

	private void PrintSummaryTable(IReadOnlyList<StepResult> results)
	{
		_stdout.WriteLine();
		var stepWidth = Math.Max(4, results.Max(r => r.Name.Length + 4));
		_stdout.WriteLine($"{"Step".PadRight(stepWidth)}  {"Status",-7}  {"Duration",9}");
		_stdout.WriteLine($"{new string('-', stepWidth)}  {new string('-', 7)}  {new string('-', 9)}");
		foreach (var r in results)
		{
			var label = $"{r.Number:D2}. {r.Name}";
			var status = r.Status switch
			{
				StepStatus.Passed => "PASS",
				StepStatus.Failed => "FAIL",
				StepStatus.Skipped => "SKIP",
				_ => "PLAN",
			};
			_stdout.WriteLine($"{label.PadRight(stepWidth)}  {status,-7}  {FormatDuration(r.Duration),9}");
		}
	}

	private static string FormatDuration(TimeSpan elapsed)
	{
		if (elapsed.TotalSeconds < 60)
		{
			return $"{elapsed.TotalSeconds:F2}s";
		}

		return $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds:D2}s";
	}
}
