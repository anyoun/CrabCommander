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

using System.Globalization;
using System.Text.Json;
using CrabCommander.Benchmarks;

var counts = new List<int> { 10_000, 100_000 };
string? reportPath = null;
var warmup = ListingBenchmarkHarness.DefaultWarmupRuns;
var iterations = ListingBenchmarkHarness.DefaultIterations;
int? slowIterations = null;
var includeSlowLink = true;
var include2Mbps100k = false;
var includeEviction = false;
var runSearchMode = false;

for (var i = 0; i < args.Length; i++)
{
	switch (args[i])
	{
		case "--search":
			runSearchMode = true;
			break;
		case "--counts" when i + 1 < args.Length:
			counts = args[++i]
				.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
				.Select(s => int.Parse(s, CultureInfo.InvariantCulture))
				.ToList();
			break;
		case "--report" when i + 1 < args.Length:
			reportPath = args[++i];
			break;
		case "--warmup" when i + 1 < args.Length:
			warmup = int.Parse(args[++i], CultureInfo.InvariantCulture);
			break;
		case "--iterations" when i + 1 < args.Length:
			iterations = int.Parse(args[++i], CultureInfo.InvariantCulture);
			break;
		case "--slow-iterations" when i + 1 < args.Length:
			slowIterations = int.Parse(args[++i], CultureInfo.InvariantCulture);
			break;
		case "--skip-slow":
			includeSlowLink = false;
			break;
		case "--include-2mbps-100k":
			include2Mbps100k = true;
			break;
		case "--eviction":
			includeEviction = true;
			break;
		case "--help":
		case "-h":
			Console.WriteLine(
				"Usage: Benchmarks [--search] [--counts 10000,100000] [--report <file-or-dir>] [--warmup 2] [--iterations 10] [--slow-iterations N] [--skip-slow] [--include-2mbps-100k] [--eviction]");
			return 0;
		default:
			Console.Error.WriteLine($"Unknown argument: {args[i]}");
			return 1;
	}
}

var workRoot = Path.Combine(Path.GetTempPath(), $"crabcommander-bench-cli-{Guid.NewGuid():N}");
Directory.CreateDirectory(workRoot);

try
{
	if (runSearchMode)
	{
		var searchRuns = new List<object>();
		foreach (var count in counts)
		{
			Console.WriteLine($"=== Running search benchmark suite for {count:N0} files ===");
			var searchResults = await SearchBenchmarkHarness.RunSuiteAsync(
				workRoot,
				fileCount: count,
				iterations: Math.Max(1, iterations),
				warmupIterations: Math.Max(0, warmup),
				log: Console.WriteLine);
			Console.WriteLine(SearchBenchmarkHarness.Describe(searchResults));
			searchRuns.Add(new { corpusFiles = count, measurements = searchResults });
		}

		if (!string.IsNullOrWhiteSpace(reportPath))
		{
			var resolvedPath = ListingBenchmarkHarness.ResolveReportPath(reportPath);
			var report = new
			{
				generatedAtUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
				mode = "search",
				runs = searchRuns,
			};
			await File.WriteAllTextAsync(
				resolvedPath,
				JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
			Console.WriteLine($"Search benchmark report written to: {resolvedPath}");
		}

		return 0;
	}

	var suiteResults = new List<ListingSuiteResult>();
	foreach (var count in counts)
	{
		Console.WriteLine($"=== Running benchmark suite for {count:N0} files ===");
		var result = await ListingBenchmarkHarness.RunSuiteAsync(
			workRoot,
			fileCount: count,
			warmupRuns: warmup,
			iterations: iterations,
			slowIterations: slowIterations,
			includeSlowLink: includeSlowLink,
			includeDegraded2Mbps: count <= 20_000 || include2Mbps100k,
			includeEvictionAttempt: includeEviction,
			log: Console.WriteLine);

		suiteResults.Add(result);
		Console.WriteLine();
		Console.WriteLine(ListingBenchmarkHarness.Describe(result.Measurements));

		if (count >= 100_000)
		{
			var localProvider = result.Measurements.FirstOrDefault(m => m.Stage.StartsWith("b.", StringComparison.Ordinal));
			var uds = result.Measurements.FirstOrDefault(m => m.Stage.StartsWith("d.", StringComparison.Ordinal));
			var ui = result.Measurements.FirstOrDefault(m => m.Stage.StartsWith("c1.", StringComparison.Ordinal));
			var slow10 = result.Measurements.FirstOrDefault(m => m.Stage.StartsWith("f1.", StringComparison.Ordinal));

			Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
				$"100k comparison vs ~{ListingBenchmarkHarness.Reference100kTargetMs:F0} ms reference:"));
			var defaultChannelLabel = result.DefaultChannelCheck.Succeeded
				? "OK"
				: string.Equals(result.DefaultChannelCheck.StatusCode, "Skipped", StringComparison.Ordinal)
					? $"SKIPPED ({result.DefaultChannelCheck.ErrorMessage})"
					: $"FAILED ({result.DefaultChannelCheck.StatusCode})";
			Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
				$"  - Default 4 MB channel: {defaultChannelLabel}"));
			if (localProvider is not null)
			{
				Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
					$"  - LocalFileProvider: {localProvider.MedianMs:F2} ms ({localProvider.MedianMs / ListingBenchmarkHarness.Reference100kTargetMs:F2}x of 700 ms)"));
			}

			if (uds is not null)
			{
				Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
					$"  - Local UDS gRPC (uncapped): {uds.MedianMs:F2} ms ({uds.MedianMs / ListingBenchmarkHarness.Reference100kTargetMs:F2}x of 700 ms)"));
			}

			if (ui is not null)
			{
				Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
					$"  - Client/UI FileViewModel+Sort: {ui.MedianMs:F2} ms ({ui.MedianMs / ListingBenchmarkHarness.Reference100kTargetMs:F2}x of 700 ms)"));
			}

			if (uds is not null && ui is not null)
			{
				var endToEndLocal = uds.MedianMs + ui.MedianMs;
				Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
					$"  - Local UDS gRPC + UI combined: {endToEndLocal:F2} ms ({endToEndLocal / ListingBenchmarkHarness.Reference100kTargetMs:F2}x of 700 ms)"));
			}

			if (slow10 is not null)
			{
				Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
					$"  - Simulated 10 Mbit/s 40ms RTT TCP gRPC: {slow10.MedianMs:F2} ms ({slow10.MedianMs / ListingBenchmarkHarness.Reference100kTargetMs:F2}x of 700 ms)"));
			}

			Console.WriteLine();
		}
	}

	if (suiteResults.Count == 1)
	{
		var single = suiteResults[0];
		var written = await ListingBenchmarkHarness.WriteReportAsync(
			single.Measurements,
			single.Context,
			reportPath,
			metadata: new
			{
				corpusFiles = single.Corpus.Files,
				corpusLogicalBytes = single.Corpus.Bytes,
				defaultChannelCheck = single.DefaultChannelCheck,
				evictionMoveRatio = single.EvictionMoveRatio,
			});
		Console.WriteLine($"Report written to: {written}");
	}
	else if (suiteResults.Count > 1)
	{
		var resolvedPath = ListingBenchmarkHarness.ResolveReportPath(
			reportPath ?? Environment.GetEnvironmentVariable("CRABCOMMANDER_BENCHMARK_REPORT"));
		var combinedReport = new
		{
			generatedAtUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
			targetLinkMegabitsPerSecond = ListingBenchmarkHarness.TargetLinkMegabitsPerSecond,
			reference100kTargetMs = ListingBenchmarkHarness.Reference100kTargetMs,
			machine = new
			{
				os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
				architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
				processors = Environment.ProcessorCount,
				dotnetVersion = Environment.Version.ToString(),
			},
			runs = suiteResults.Select(r => new
			{
				corpusFiles = r.Corpus.Files,
				corpusLogicalBytes = r.Corpus.Bytes,
				context = r.Context,
				defaultChannelCheck = r.DefaultChannelCheck,
				evictionMoveRatio = r.EvictionMoveRatio,
				stages = r.Measurements,
			}).ToArray(),
		};

		await File.WriteAllTextAsync(
			resolvedPath,
			JsonSerializer.Serialize(combinedReport, new JsonSerializerOptions { WriteIndented = true }));
		Console.WriteLine($"Combined report written to: {resolvedPath}");
	}

	return 0;
}
finally
{
	try
	{
		Directory.Delete(workRoot, recursive: true);
	}
	catch (IOException ex)
	{
		Console.Error.WriteLine($"Warning: failed to clean up '{workRoot}': {ex.Message}");
	}
}
