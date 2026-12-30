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
using System.Globalization;
using System.Text;
using System.Text.Json;
using CrabCommander.Common;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Security;
using CrabCommander.Common.Server;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Models;
using CrabCommander.UI.ViewModels;
using Grpc.Core;
using Grpc.Net.Client;
using UI.Utils;

namespace CrabCommander.Benchmarks;

/// <summary>
/// Result of testing the default <see cref="FileGrpcClient"/> channel (4 MB <c>MaxReceiveMessageSize</c>).
/// </summary>
public sealed record DefaultChannelCheck(
	bool Succeeded,
	int Entries,
	string? StatusCode,
	string? ErrorMessage);

/// <summary>
/// Full result of running stages (a)–(f) on a single directory corpus.
/// </summary>
public sealed record ListingSuiteResult(
	Corpus Corpus,
	IReadOnlyList<ListingMeasurement> Measurements,
	DefaultChannelCheck DefaultChannelCheck,
	string Context,
	double? EvictionMoveRatio = null);

/// <summary>
/// One measured stage of a directory listing.
/// </summary>
public sealed record ListingMeasurement(
	string Stage,
	string CacheLabel,
	int Entries,
	long PayloadBytes,
	double FirstRunMs,
	double MinMs,
	double MedianMs,
	double P95Ms,
	int Iterations,
	long WireBytesClientToServer = 0,
	long WireBytesServerToClient = 0);

/// <summary>
/// Runs one stage of a listing N times and reports the distribution instead of a single number: a
/// single timing on a shared machine says nothing. Nothing here asserts a duration - speed is
/// recorded, correctness is asserted by the caller.
/// </summary>
public static class ListingBenchmarkHarness
{
	public const int DefaultWarmupRuns = 2;
	public const int DefaultIterations = 10;

	/// <summary>The link the issue asks the numbers to be judged against: a VPN over bad wifi or cell.</summary>
	public const double TargetLinkMegabitsPerSecond = 10.0;

	/// <summary>Reference point for a 100k directory listing.</summary>
	public const double Reference100kTargetMs = 700.0;

	/// <summary>
	/// Measures <paramref name="operation"/>: one isolated first run, then warmup runs that are
	/// discarded, then the warm runs the statistics come from. The first run is kept separately
	/// because on a freshly written corpus it is the only one that sees a tree the page cache has
	/// not already been asked for - and even then the cache is warm for the directory metadata
	/// written moments earlier, which is why it is labelled rather than called cold.
	/// </summary>
	public static async Task<ListingMeasurement> MeasureAsync(
		string stage,
		string cacheLabel,
		Func<Task<int>> operation,
		long payloadBytes = 0,
		int warmupRuns = DefaultWarmupRuns,
		int iterations = DefaultIterations,
		long wireBytesClientToServer = 0,
		long wireBytesServerToClient = 0)
	{
		var first = Stopwatch.StartNew();
		var entries = await operation();
		first.Stop();

		for (var i = 0; i < warmupRuns; i++)
		{
			await operation();
		}

		var samples = new List<double>(iterations);
		for (var i = 0; i < iterations; i++)
		{
			var run = Stopwatch.StartNew();
			await operation();
			run.Stop();
			samples.Add(run.Elapsed.TotalMilliseconds);
		}

		var ordered = samples.Order().ToArray();
		return new ListingMeasurement(
			stage,
			cacheLabel,
			entries,
			payloadBytes,
			first.Elapsed.TotalMilliseconds,
			ordered[0],
			Percentile(ordered, 0.50),
			Percentile(ordered, 0.95),
			iterations,
			wireBytesClientToServer,
			wireBytesServerToClient);
	}

	/// <summary>How long those bytes take on a link of <paramref name="megabitsPerSecond"/>.</summary>
	public static double DeriveTransferSeconds(long bytes, double megabitsPerSecond = TargetLinkMegabitsPerSecond) =>
		bytes * 8.0 / (megabitsPerSecond * 1_000_000.0);

	/// <summary>
	/// A best-effort attempt to get the corpus out of the page cache: a second tree of the same shape
	/// is written and a large unrelated file is read straight through. It is not <c>drop_caches</c>
	/// (unprivileged) and it will often not change the number at all; the caller is expected to
	/// compare and to say "did not move" rather than to relabel a warm run as cold.
	/// </summary>
	public static async Task<Corpus> EvictionAttemptAsync(string workRoot, int fileCount, int seed)
	{
		var distractor = Path.Combine(workRoot, "distractor");
		var corpus = DirectoryTreeGenerator.Generate(distractor, fileCount, seed + 1);

		var ballast = Path.Combine(workRoot, "ballast.bin");
		var buffer = new byte[4 * 1024 * 1024];
		using (var file = File.Create(ballast))
		{
			for (var i = 0; i < 32; i++)
			{
				await file.WriteAsync(buffer);
			}
		}

		await using var read = File.OpenRead(ballast);
		while (await read.ReadAsync(buffer) > 0)
		{
			// Reading it is the point; where the bytes go does not matter.
		}

		return corpus;
	}

	/// <summary>The protobuf size of a listing: the payload the wire carries, minus HTTP/2 and gRPC
	/// framing and minus any compression, which is stated wherever these numbers are quoted.</summary>
	public static long PayloadBytes(IEnumerable<FileOrDirectory> files) =>
		new GetFilesResponse { Files = { files } }.CalculateSize();

	/// <summary>The uncompressed wire protobuf size after eliding redundant <c>FullPath</c> fields.</summary>
	public static long WirePayloadBytes(string listingFullPath, IEnumerable<FileOrDirectory> files)
	{
		var response = new GetFilesResponse { FullPath = listingFullPath };
		foreach (var entry in files)
		{
			var expected = FileSystemPath.Combine(listingFullPath, entry.Name);
			if (string.Equals(entry.FullPath, expected, StringComparison.Ordinal))
			{
				var wire = new FileOrDirectory { Name = entry.Name };
				if (entry.LastWriteTime is not null)
				{
					wire.LastWriteTime = entry.LastWriteTime;
				}
				switch (entry.FSTypeCase)
				{
					case FileOrDirectory.FSTypeOneofCase.File:
						wire.File = entry.File;
						break;
					case FileOrDirectory.FSTypeOneofCase.Directory:
						wire.Directory = entry.Directory;
						break;
				}
				response.Files.Add(wire);
			}
			else
			{
				response.Files.Add(entry);
			}
		}

		return response.CalculateSize();
	}

	/// <summary>
	/// Creates an uncapped UDS gRPC channel (<see cref="GrpcChannelOptions.MaxReceiveMessageSize"/> = null)
	/// using the same mTLS SPKI pinning as <see cref="ChannelHelper.CreateLocalChannel"/> so 100k+
	/// baseline measurements can run without hitting the default 4 MB client receive cap.
	/// </summary>
	public static GrpcChannel CreateUncappedLocalChannel(EphemeralCertificateSet certificates)
	{
		var udsEndPoint = new System.Net.Sockets.UnixDomainSocketEndPoint(ChannelHelper.UDS_PATH);
		var connectionFactory = new UnixDomainSocketsConnectionFactory(udsEndPoint);
		var handler = ChannelHelper.CreateTlsHandler(certificates);
		handler.ConnectCallback = connectionFactory.ConnectAsync;

		return GrpcChannel.ForAddress("https://localhost", new GrpcChannelOptions
		{
			HttpHandler = handler,
			MaxReceiveMessageSize = null,
			CompressionProviders = ChannelHelper.CreateCompressionProviders(),
		});
	}

	/// <summary>
	/// Creates an uncapped TCP gRPC channel (<see cref="GrpcChannelOptions.MaxReceiveMessageSize"/> = null)
	/// using the same mTLS SPKI pinning as <see cref="ChannelHelper.CreateRemoteChannel"/>.
	/// </summary>
	public static GrpcChannel CreateUncappedRemoteChannel(Uri address, EphemeralCertificateSet certificates)
	{
		return GrpcChannel.ForAddress(address, new GrpcChannelOptions
		{
			HttpHandler = ChannelHelper.CreateTlsHandler(certificates),
			MaxReceiveMessageSize = null,
			CompressionProviders = ChannelHelper.CreateCompressionProviders(),
		});
	}

	/// <summary>Prints a markdown table a human can read in the test or CLI output.</summary>
	public static string Describe(IEnumerable<ListingMeasurement> measurements)
	{
		var text = new StringBuilder();
		text.AppendLine("| stage | cache | entries | payload B | wire S->C B | first run ms | min ms | median ms | p95 ms | warm runs |");
		text.AppendLine("|---|---|---:|---:|---:|---:|---:|---:|---:|---:|");
		foreach (var m in measurements)
		{
			text.AppendLine(CultureInfo.InvariantCulture,
				$"| {m.Stage} | {m.CacheLabel} | {m.Entries} | {m.PayloadBytes} | {m.WireBytesServerToClient} | {m.FirstRunMs:F1} | {m.MinMs:F2} | {m.MedianMs:F2} | {m.P95Ms:F2} | {m.Iterations} |");
		}

		foreach (var m in measurements.Where(m => m.PayloadBytes > 0))
		{
			var seconds = DeriveTransferSeconds(m.PayloadBytes);
			text.AppendLine(CultureInfo.InvariantCulture,
				$"- {m.Stage}: {m.PayloadBytes} payload bytes = {seconds * 1000:F0} ms theoretical at {TargetLinkMegabitsPerSecond:F0} Mbit/s ({m.PayloadBytes / 1024.0 / 1024.0:F2} MB)");
		}

		return text.ToString();
	}

	/// <summary>
	/// Writes the machine-readable report. Resolves <paramref name="reportPath"/> when supplied,
	/// otherwise <c>CRABCOMMANDER_BENCHMARK_REPORT</c>, otherwise
	/// <c>benchmarks/listing-&lt;timestamp&gt;.json</c> beside the binary. When the resolved target is
	/// an existing directory or ends with a directory separator, writes
	/// <c>listing-&lt;timestamp&gt;.json</c> inside that directory.
	/// </summary>
	public static async Task<string> WriteReportAsync(
		IEnumerable<ListingMeasurement> measurements,
		string? context = null,
		string? reportPath = null,
		object? metadata = null)
	{
		var path = ResolveReportPath(reportPath ?? Environment.GetEnvironmentVariable("CRABCOMMANDER_BENCHMARK_REPORT"));

		var report = new
		{
			generatedAtUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
			targetLinkMegabitsPerSecond = TargetLinkMegabitsPerSecond,
			reference100kTargetMs = Reference100kTargetMs,
			context,
			machine = new
			{
				os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
				architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
				processors = Environment.ProcessorCount,
				dotnetVersion = Environment.Version.ToString(),
			},
			metadata,
			stages = measurements.ToArray(),
		};

		await File.WriteAllTextAsync(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
		return path;
	}

	public static string ResolveReportPath(string? configuredPath)
	{
		var timestampName = $"listing-{DateTime.UtcNow:yyyyMMdd-HHmmss}.json";
		if (string.IsNullOrWhiteSpace(configuredPath))
		{
			var directory = Path.Combine(AppContext.BaseDirectory, "benchmarks");
			System.IO.Directory.CreateDirectory(directory);
			return Path.Combine(directory, timestampName);
		}

		var endsWithSeparator = configuredPath.EndsWith(Path.DirectorySeparatorChar)
			|| configuredPath.EndsWith(Path.AltDirectorySeparatorChar);
		if (endsWithSeparator || System.IO.Directory.Exists(configuredPath))
		{
			var directory = Path.GetFullPath(configuredPath);
			System.IO.Directory.CreateDirectory(directory);
			return Path.Combine(directory, timestampName);
		}

		var fullPath = Path.GetFullPath(configuredPath);
		var parent = Path.GetDirectoryName(fullPath);
		if (!string.IsNullOrEmpty(parent))
		{
			System.IO.Directory.CreateDirectory(parent);
		}

		return fullPath;
	}

	/// <summary>
	/// Runs all listing benchmark stages (a)–(f) for a corpus of <paramref name="fileCount"/> files.
	/// </summary>
	public static async Task<ListingSuiteResult> RunSuiteAsync(
		string workRoot,
		int fileCount,
		int seed = 20261024,
		int warmupRuns = DefaultWarmupRuns,
		int iterations = DefaultIterations,
		int? slowIterations = null,
		bool includeSlowLink = true,
		bool includeDegraded2Mbps = true,
		bool includeEvictionAttempt = false,
		Action<string>? log = null)
	{
		System.IO.Directory.CreateDirectory(workRoot);
		var corpusDir = Path.Combine(workRoot, $"corpus-{fileCount}");
		var corpus = DirectoryTreeGenerator.Generate(corpusDir, fileCount, seed);
		if (corpus.Files != fileCount)
		{
			throw new InvalidOperationException($"Expected {fileCount} files in corpus, got {corpus.Files}.");
		}

		log?.Invoke($"corpus: {corpus.Describe()}");
		var measurements = new List<ListingMeasurement>();
		var effectiveSlowIterations = slowIterations ?? (fileCount >= 50_000 ? 3 : 5);
		var effectiveSlowWarmup = fileCount >= 50_000 ? 1 : Math.Min(warmupRuns, 1);

		// (a) Raw BCL enumeration
		measurements.Add(await MeasureAsync(
			"a. EnumerateFileSystemInfos",
			"fresh tree, warm page cache",
			() => Task.FromResult(new DirectoryInfo(corpus.Directory).EnumerateFileSystemInfos().Count()),
			warmupRuns: warmupRuns,
			iterations: iterations));

		// (b) LocalFileProvider.GetDirectoryListing (enumerate + convert + sort)
		var provider = new LocalFileProvider();
		var providerListing = await provider.GetDirectoryListing(corpus.Directory);
		var providerBytes = PayloadBytes(providerListing.Entries);
		var localProviderMeasurement = await MeasureAsync(
			"b. LocalFileProvider.GetDirectoryListing (convert + sort)",
			"warm",
			async () => (await provider.GetDirectoryListing(corpus.Directory)).Entries.Count,
			payloadBytes: providerBytes,
			warmupRuns: warmupRuns,
			iterations: iterations);
		measurements.Add(localProviderMeasurement);

		// (c1) Client/UI processing: FileViewModel construction (FileTyper.GetCategory) + FileColumnSorter.Sort
		var entriesForUi = providerListing.Entries;
		var uiSort = new TabSortSpec(FileColumnIds.Name, SortDirection.Ascending);
		measurements.Add(await MeasureAsync(
			"c1. Client/UI FileViewModel + FileColumnSorter.Sort",
			"warm (in-memory)",
			() =>
			{
				var viewModels = new List<FileViewModel>(entriesForUi.Count);
				foreach (var entry in entriesForUi)
				{
					viewModels.Add(new FileViewModel(entry, new ActionCommand<FileViewModel>(_ => { })));
				}

				var sorted = FileColumnSorter.Sort(viewModels, uiSort, FileColumns.DefaultColumns);
				return Task.FromResult(sorted.Count);
			},
			warmupRuns: warmupRuns,
			iterations: iterations));

		// (c2) Client/UI filter pass: FuzzyMatcher.Match
		var prebuiltViewModels = entriesForUi
			.Select(e => new FileViewModel(e, new ActionCommand<FileViewModel>(_ => { })))
			.ToList();
		measurements.Add(await MeasureAsync(
			"c2. Client/UI FuzzyMatcher.Match filter pass",
			"warm (in-memory)",
			() =>
			{
				var matched = 0;
				foreach (var vm in prebuiltViewModels)
				{
					if (FuzzyMatcher.Match("report", vm.Name) is not null)
					{
						matched++;
					}
				}

				if (matched == 0)
				{
					throw new InvalidOperationException("Expected at least one FuzzyMatcher match on 'report'.");
				}

				return Task.FromResult(prebuiltViewModels.Count);
			},
			warmupRuns: warmupRuns,
			iterations: iterations));

		var capabilities = RuntimeCapabilities.ProbeLocal();
		DefaultChannelCheck defaultCheck;
		if (capabilities.CanRunServerMtls)
		{
			// (d) Local gRPC over UDS using default FileGrpcClient channel (always-on zstd listing compression)
			using (var udsServer = ServerHandle.CreateLocalServer())
			{
				using (var defaultClient = FileGrpcClient.CreateLocalClient(udsServer.Certificates, udsServer))
				{
					await defaultClient.Connect();
					try
					{
						var defaultListing = await defaultClient.GetDirectoryListing(corpus.Directory);
						defaultCheck = new DefaultChannelCheck(true, defaultListing.Entries.Count, StatusCode.OK.ToString(), null);
						log?.Invoke($"default UDS channel ({fileCount}): OK ({defaultListing.Entries.Count} entries)");
					}
					catch (RpcException ex)
					{
						defaultCheck = new DefaultChannelCheck(false, 0, ex.StatusCode.ToString(), ex.Status.Detail);
						log?.Invoke($"default UDS channel ({fileCount}): FAILED with {ex.StatusCode} ({ex.Status.Detail})");
					}
				}

				using var udsChannel = ChannelHelper.CreateLocalChannel(udsServer.Certificates);
				using var udsClient = new FileGrpcClient(udsChannel, $"local UDS ({ChannelHelper.UDS_PATH})", udsServer);
				await udsClient.Connect();
				var udsListing = await udsClient.GetDirectoryListing(corpus.Directory);
				var udsWirePayloadBytes = WirePayloadBytes(udsListing.FullPath, udsListing.Entries);
				measurements.Add(await MeasureAsync(
					defaultCheck.Succeeded
						? "d. local gRPC client over UDS (zstd)"
						: "d. local gRPC client over UDS (default failed)",
					"warm (channel open, zstd)",
					async () => (await udsClient.GetDirectoryListing(corpus.Directory)).Entries.Count,
					payloadBytes: udsWirePayloadBytes,
					warmupRuns: warmupRuns,
					iterations: iterations));
			}

			// (e) Loopback TCP gRPC (normal unthrottled, zstd) and (f) Simulated slow-link TCP gRPC (zstd)
			using (var tcpServer = ServerHandle.CreateTcpServer(0))
			{
				await tcpServer.WaitForReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
				var tcpPort = tcpServer.BoundTcpPort
					?? throw new InvalidOperationException("TCP server did not report BoundTcpPort.");

				var directUri = new Uri($"https://127.0.0.1:{tcpPort}");
				using (var directChannel = ChannelHelper.CreateRemoteChannel(directUri, tcpServer.Certificates))
				using (var directClient = new FileGrpcClient(directChannel, directUri.ToString(), tcpServer))
				{
					await directClient.Connect();
					var tcpListing = await directClient.GetDirectoryListing(corpus.Directory);
					var tcpWirePayloadBytes = WirePayloadBytes(tcpListing.FullPath, tcpListing.Entries);
					measurements.Add(await MeasureAsync(
						"e. loopback TCP gRPC (unthrottled, zstd)",
						"warm (channel open, zstd)",
						async () => (await directClient.GetDirectoryListing(corpus.Directory)).Entries.Count,
						payloadBytes: tcpWirePayloadBytes,
						warmupRuns: warmupRuns,
						iterations: iterations));
				}

				if (includeSlowLink)
				{
					measurements.Add(await MeasureSlowLinkTcpAsync(
						tcpServer,
						tcpPort,
						corpus.Directory,
						bandwidthMegabitsPerSecond: 10.0,
						oneWayLatencyMs: 20.0,
						stageName: "f1. simulated slow-link TCP gRPC (10 Mbit/s, 40 ms RTT, zstd)",
						warmupRuns: effectiveSlowWarmup,
						iterations: effectiveSlowIterations,
						log: log));

					if (includeDegraded2Mbps)
					{
						measurements.Add(await MeasureSlowLinkTcpAsync(
							tcpServer,
							tcpPort,
							corpus.Directory,
							bandwidthMegabitsPerSecond: 2.0,
							oneWayLatencyMs: 50.0,
							stageName: "f2. simulated degraded TCP gRPC (2 Mbit/s, 100 ms RTT, zstd)",
							warmupRuns: effectiveSlowWarmup,
							iterations: effectiveSlowIterations,
							log: log));
					}
				}
			}
		}
		else
		{
			var skipReason = capabilities.ServerTls13UnsupportedReason ?? "Local Server.Grpc hosting is not supported on this platform.";
			log?.Invoke($"skipping local gRPC stages (d)-(f): {skipReason}");
			defaultCheck = new DefaultChannelCheck(false, 0, "Skipped", skipReason);
		}

		double? evictionRatio = null;
		var contextParts = new List<string> { corpus.Describe() };
		if (!capabilities.CanRunServerMtls)
		{
			contextParts.Add($"local gRPC stages (d)-(f) skipped ({defaultCheck.ErrorMessage})");
		}
		else if (!defaultCheck.Succeeded)
		{
			contextParts.Add($"default 4 MB channel failed with {defaultCheck.StatusCode}: {defaultCheck.ErrorMessage}");
		}

		if (includeEvictionAttempt)
		{
			var eviction = await EvictionAttemptAsync(workRoot, corpus.Files, seed);
			log?.Invoke($"eviction attempt: wrote a second {eviction.Files}-file tree and read 128 MB through the cache");
			var afterEviction = await MeasureAsync(
				"b2. LocalFileProvider.GetDirectoryListing after eviction attempt",
				"warm (eviction attempted, no drop_caches)",
				async () => (await provider.GetDirectoryListing(corpus.Directory)).Entries.Count,
				payloadBytes: providerBytes,
				warmupRuns: warmupRuns,
				iterations: iterations);
			measurements.Add(afterEviction);

			evictionRatio = afterEviction.MinMs / Math.Max(localProviderMeasurement.MinMs, 0.001);
			contextParts.Add($"distractor tree {eviction.Describe()}");
			contextParts.Add($"eviction attempt moved warm listing by {evictionRatio.Value:F2}x");
		}

		foreach (var m in measurements)
		{
			if (m.Entries != corpus.Files)
			{
				throw new InvalidOperationException($"Stage '{m.Stage}' returned {m.Entries} entries, expected {corpus.Files}.");
			}
		}

		return new ListingSuiteResult(
			corpus,
			measurements,
			defaultCheck,
			string.Join(", ", contextParts),
			evictionRatio);
	}

	private static async Task<ListingMeasurement> MeasureSlowLinkTcpAsync(
		ServerHandle tcpServer,
		int tcpPort,
		string directory,
		double bandwidthMegabitsPerSecond,
		double oneWayLatencyMs,
		string stageName,
		int warmupRuns,
		int iterations,
		Action<string>? log)
	{
		await using var proxy = new SimulatedSlowLinkProxy(
			tcpPort,
			bandwidthMegabitsPerSecond: bandwidthMegabitsPerSecond,
			oneWayLatencyMs: oneWayLatencyMs);
		using var channel = ChannelHelper.CreateRemoteChannel(proxy.ListenUri, tcpServer.Certificates);
		using var client = new FileGrpcClient(channel, proxy.ListenUri.ToString(), tcpServer);
		await client.Connect();

		// Capture exact per-RPC wire bytes (TLS + HTTP/2 + gRPC framing) after TLS/HTTP2 handshake.
		proxy.ResetCounters();
		var probeListing = await client.GetDirectoryListing(directory);
		var wireC2S = proxy.BytesClientToServer;
		var wireS2C = proxy.BytesServerToClient;
		var payloadBytes = WirePayloadBytes(probeListing.FullPath, probeListing.Entries);
		log?.Invoke($"{stageName}: probe wire bytes C->S={wireC2S}, S->C={wireS2C}, wirePayload={payloadBytes}");

		return await MeasureAsync(
			stageName,
			$"warm (channel open, {bandwidthMegabitsPerSecond:F0} Mbit/s, {oneWayLatencyMs * 2:F0} ms RTT, {ZstdCompressionProvider.Name})",
			async () => (await client.GetDirectoryListing(directory)).Entries.Count,
			payloadBytes: payloadBytes,
			warmupRuns: warmupRuns,
			iterations: iterations,
			wireBytesClientToServer: wireC2S,
			wireBytesServerToClient: wireS2C);
	}

	private static double Percentile(double[] ordered, double fraction)
	{
		if (ordered.Length == 0)
		{
			return 0;
		}

		var index = (int)Math.Ceiling(fraction * ordered.Length) - 1;
		return ordered[Math.Clamp(index, 0, ordered.Length - 1)];
	}
}
