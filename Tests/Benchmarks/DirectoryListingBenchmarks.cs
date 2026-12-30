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

using CrabCommander.Benchmarks;
using CrabCommander.Common.Security;
using Xunit;
using Xunit.Abstractions;

namespace CrabCommander.Tests.Benchmarks;

/// <summary>
/// Reproducible directory-listing baseline suite: 10k and 100k single-directory
/// corpora measured stage by stage — raw BCL enumeration, <see cref="Common.LocalFileProvider"/>,
/// client/UI materialisation/sorting/filtering, local UDS gRPC, loopback TCP gRPC, and simulated
/// slow-link TCP gRPC.
/// </summary>
[Collection(UdsServerCollection.Name)]
public class DirectoryListingBenchmarks
{
	private readonly ITestOutputHelper _output;

	public DirectoryListingBenchmarks(ITestOutputHelper output)
	{
		_output = output;
	}

	[BenchmarkFact]
	public async Task Listing_stages_on_a_10k_single_directory_corpus()
	{
		await RunCorpusBenchmarkAsync(10_000, includeEvictionAttempt: true);
	}

	[BenchmarkFact]
	public async Task Listing_stages_on_a_100k_single_directory_corpus()
	{
		await RunCorpusBenchmarkAsync(100_000, includeEvictionAttempt: false);
	}

	private async Task RunCorpusBenchmarkAsync(int fileCount, bool includeEvictionAttempt)
	{
		var workRoot = Path.Combine(Path.GetTempPath(), $"crabcommander-listing-bench-{fileCount}-{Guid.NewGuid():N}");
		System.IO.Directory.CreateDirectory(workRoot);

		try
		{
			var result = await ListingBenchmarkHarness.RunSuiteAsync(
				workRoot,
				fileCount: fileCount,
				includeSlowLink: true,
				includeDegraded2Mbps: fileCount <= 20_000,
				includeEvictionAttempt: includeEvictionAttempt,
				log: _output.WriteLine);

			foreach (var measurement in result.Measurements)
			{
				Assert.Equal(result.Corpus.Files, measurement.Entries);
			}

			_output.WriteLine(ListingBenchmarkHarness.Describe(result.Measurements));

			var report = await ListingBenchmarkHarness.WriteReportAsync(
				result.Measurements,
				result.Context,
				metadata: new
				{
					corpusFiles = result.Corpus.Files,
					corpusLogicalBytes = result.Corpus.Bytes,
					defaultChannelCheck = result.DefaultChannelCheck,
					evictionMoveRatio = result.EvictionMoveRatio,
				});
			_output.WriteLine($"report: {report}");
		}
		finally
		{
			try
			{
				System.IO.Directory.Delete(workRoot, true);
			}
			catch (IOException ex)
			{
				_output.WriteLine($"corpus cleanup failed (not a test failure): {ex.Message}");
			}
		}
	}

	/// <summary>
	/// The generator is what every number in this file is measured on, so it is checked even when the
	/// benchmarks themselves are skipped: same tree twice, unique names, no nested directories.
	/// </summary>
	[Fact]
	public void GeneratedCorpusIsDeterministicAndFlat()
	{
		var workRoot = Path.Combine(Path.GetTempPath(), $"crabcommander-corpus-check-{Guid.NewGuid():N}");

		try
		{
			var first = DirectoryTreeGenerator.Generate(Path.Combine(workRoot, "one"), 500, seed: 7);
			var second = DirectoryTreeGenerator.Generate(Path.Combine(workRoot, "two"), 500, seed: 7);

			Assert.Equal(500, first.Files);
			Assert.Equal(first.Files, second.Files);
			Assert.Equal(first.Bytes, second.Bytes);

			var firstNames = System.IO.Directory.GetFiles(first.Directory).Select(f => Path.GetFileName(f) ?? f).Order().ToArray();
			var secondNames = System.IO.Directory.GetFiles(second.Directory).Select(f => Path.GetFileName(f) ?? f).Order().ToArray();
			Assert.Equal(firstNames, secondNames);
			Assert.Equal(firstNames.Length, firstNames.Distinct().Count());
			Assert.Empty(System.IO.Directory.GetDirectories(first.Directory));

			// The mix has to be a mix: a corpus of one name shape would make the wire numbers meaningless.
			Assert.Contains(firstNames, name => name.Any(c => c > 127));
			Assert.True(firstNames.Max(name => name.Length) > firstNames.Min(name => name.Length) * 3);

			// And the same timestamps, so a re-run lists the same tree.
			var stamp = File.GetLastWriteTimeUtc(Path.Combine(first.Directory, firstNames[0]));
			Assert.Equal(stamp, File.GetLastWriteTimeUtc(Path.Combine(second.Directory, secondNames[0])));
		}
		finally
		{
			try
			{
				System.IO.Directory.Delete(workRoot, true);
			}
			catch (IOException)
			{
			}
		}
	}

	[Fact]
	public void GeneratedCorpusProducesExactCountWithoutCollisionDropoff()
	{
		var workRoot = Path.Combine(Path.GetTempPath(), $"crabcommander-corpus-exact-{Guid.NewGuid():N}");

		try
		{
			var corpus = DirectoryTreeGenerator.Generate(workRoot, DirectoryTreeGenerator.DefaultFileCount);

			Assert.Equal(DirectoryTreeGenerator.DefaultFileCount, corpus.Files);
			Assert.Equal(DirectoryTreeGenerator.DefaultFileCount, System.IO.Directory.GetFiles(workRoot).Length);
		}
		finally
		{
			try
			{
				System.IO.Directory.Delete(workRoot, true);
			}
			catch (IOException)
			{
			}
		}
	}

	[Fact]
	public async Task WriteReportAsync_WritesTimestampedFileWhenTargetIsDirectory()
	{
		var workRoot = Path.Combine(Path.GetTempPath(), $"crabcommander-report-dir-{Guid.NewGuid():N}");
		var existingDir = Path.Combine(workRoot, "existing-dir");
		System.IO.Directory.CreateDirectory(existingDir);

		try
		{
			var sample = new[]
			{
				new ListingMeasurement("test", "warm", 10, 100, 1.0, 0.5, 0.7, 0.9, 1)
			};

			var writtenExisting = await ListingBenchmarkHarness.WriteReportAsync(sample, "test", existingDir);
			Assert.Equal(Path.GetFullPath(existingDir), Path.GetDirectoryName(writtenExisting));
			Assert.StartsWith("listing-", Path.GetFileName(writtenExisting), StringComparison.Ordinal);
			Assert.EndsWith(".json", writtenExisting, StringComparison.Ordinal);
			Assert.True(File.Exists(writtenExisting));

			var trailingSepTarget = Path.Combine(workRoot, "new-dir") + Path.DirectorySeparatorChar;
			var writtenTrailing = await ListingBenchmarkHarness.WriteReportAsync(sample, "test", trailingSepTarget);
			Assert.Equal(Path.GetFullPath(Path.Combine(workRoot, "new-dir")), Path.GetDirectoryName(writtenTrailing));
			Assert.StartsWith("listing-", Path.GetFileName(writtenTrailing), StringComparison.Ordinal);
			Assert.True(File.Exists(writtenTrailing));
		}
		finally
		{
			try
			{
				System.IO.Directory.Delete(workRoot, true);
			}
			catch (IOException)
			{
			}
		}
	}

	[Fact]
	public async Task RunSuiteAsync_SkipsLocalGrpcStagesCleanlyOnMacOs()
	{
		if (RuntimeCapabilities.ProbeLocal().CanRunServerMtls)
			return;

		var workRoot = Path.Combine(Path.GetTempPath(), $"crabcommander-bench-macos-{Guid.NewGuid():N}");
		System.IO.Directory.CreateDirectory(workRoot);

		try
		{
			var result = await ListingBenchmarkHarness.RunSuiteAsync(
				workRoot,
				fileCount: 500,
				warmupRuns: 0,
				iterations: 1,
				includeSlowLink: false,
				includeDegraded2Mbps: false,
				includeEvictionAttempt: false,
				log: _output.WriteLine);

			Assert.False(result.DefaultChannelCheck.Succeeded);
			Assert.Equal("Skipped", result.DefaultChannelCheck.StatusCode);
			Assert.Contains(result.Measurements, m => m.Stage.StartsWith("a.", StringComparison.Ordinal));
			Assert.Contains(result.Measurements, m => m.Stage.StartsWith("b.", StringComparison.Ordinal));
			Assert.Contains(result.Measurements, m => m.Stage.StartsWith("c1.", StringComparison.Ordinal));
			Assert.Contains(result.Measurements, m => m.Stage.StartsWith("c2.", StringComparison.Ordinal));
			Assert.DoesNotContain(result.Measurements, m =>
				m.Stage.StartsWith("d.", StringComparison.Ordinal) ||
				m.Stage.StartsWith("e.", StringComparison.Ordinal) ||
				m.Stage.StartsWith("f1.", StringComparison.Ordinal) ||
				m.Stage.StartsWith("f2.", StringComparison.Ordinal));
			Assert.Contains("skipped", result.Context, StringComparison.OrdinalIgnoreCase);
		}
		finally
		{
			try
			{
				System.IO.Directory.Delete(workRoot, true);
			}
			catch (IOException)
			{
			}
		}
	}
}
