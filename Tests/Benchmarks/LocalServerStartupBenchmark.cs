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

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Security;
using CrabCommander.Common.Server;
using Xunit;
using Xunit.Abstractions;

namespace CrabCommander.Tests.Benchmarks;

/// <summary>
/// Measures end-to-end local gRPC server startup latency phase-by-phase:
/// ephemeral certificate generation, child process launch, UDS channel setup,
/// initial <see cref="FileGrpcClient.Connect()"/>, and the first RPCs
/// (<c>GetDefaultPath</c> + <c>GetFiles</c>).
/// </summary>
[Collection(UdsServerCollection.Name)]
[Trait("Category", "Benchmark")]
public class LocalServerStartupBenchmark : IDisposable
{
	private readonly ITestOutputHelper _output;
	private readonly string _probeDir;

	public LocalServerStartupBenchmark(ITestOutputHelper output)
	{
		_output = output;
		_probeDir = Path.Combine(Path.GetTempPath(), $"CrabCommander.StartupBench.{Guid.NewGuid():N}");
		System.IO.Directory.CreateDirectory(_probeDir);
		File.WriteAllText(Path.Combine(_probeDir, "probe.txt"), "ok");
	}

	public void Dispose()
	{
		try
		{
			System.IO.Directory.Delete(_probeDir, recursive: true);
		}
		catch (IOException)
		{
		}
	}

	[ServerHostFact(Timeout = 60000)]
	public async Task LocalServerStartup_PhaseBreakdown()
	{
		var certTimesMs = new List<double>();
		for (var i = 0; i < 5; i++)
		{
			var sw = Stopwatch.StartNew();
			using var certs = EphemeralCertificateSet.Generate();
			sw.Stop();
			certTimesMs.Add(sw.Elapsed.TotalMilliseconds);
			Assert.NotEmpty(certs.ServerPublicKeyPin);
		}

		const int iterations = 5;
		var samples = new List<StartupSample>(iterations);

		for (var i = 0; i < iterations; i++)
		{
			var totalSw = Stopwatch.StartNew();

			var sw = Stopwatch.StartNew();
			using var server = ServerHandle.CreateLocalServer();
			var createServerMs = sw.Elapsed.TotalMilliseconds;

			sw.Restart();
			using var client = FileGrpcClient.CreateLocalClient(server.Certificates, server);
			var createClientMs = sw.Elapsed.TotalMilliseconds;

			sw.Restart();
			await client.Connect();
			var connectMs = sw.Elapsed.TotalMilliseconds;

			sw.Restart();
			var defaultPath = await client.GetDefaultPath();
			var entries = (await client.GetFiles(_probeDir)).ToList();
			var firstRpcMs = sw.Elapsed.TotalMilliseconds;

			totalSw.Stop();

			Assert.False(string.IsNullOrEmpty(defaultPath));
			Assert.Contains(entries, entry => entry.Name == "probe.txt");

			samples.Add(new StartupSample(
				createServerMs,
				createClientMs,
				connectMs,
				firstRpcMs,
				totalSw.Elapsed.TotalMilliseconds));
		}

		var warm = samples.Skip(1).ToList();
		_output.WriteLine("=== Local Server Startup Benchmark ===");
		_output.WriteLine($"EphemeralCertificateSet.Generate: run1={certTimesMs[0]:F1}ms, warm median={Median(certTimesMs.Skip(1)):F1}ms, min={certTimesMs.Skip(1).Min():F1}ms");
		_output.WriteLine($"Run 1 (cold): createServer={samples[0].CreateServerMs:F1}ms | createClient={samples[0].CreateClientMs:F1}ms | connect={samples[0].ConnectMs:F1}ms | firstRpc={samples[0].FirstRpcMs:F1}ms | TOTAL={samples[0].TotalMs:F1}ms");
		for (var i = 1; i < samples.Count; i++)
		{
			var s = samples[i];
			_output.WriteLine($"Run {i + 1} (warm): createServer={s.CreateServerMs:F1}ms | createClient={s.CreateClientMs:F1}ms | connect={s.ConnectMs:F1}ms | firstRpc={s.FirstRpcMs:F1}ms | TOTAL={s.TotalMs:F1}ms");
		}

		_output.WriteLine(
			$"Warm summary (runs 2-{iterations}): " +
			$"createServer median={Median(warm.Select(x => x.CreateServerMs)):F1}ms | " +
			$"createClient median={Median(warm.Select(x => x.CreateClientMs)):F1}ms | " +
			$"connect median={Median(warm.Select(x => x.ConnectMs)):F1}ms | " +
			$"firstRpc median={Median(warm.Select(x => x.FirstRpcMs)):F1}ms | " +
			$"TOTAL min={warm.Min(x => x.TotalMs):F1}ms median={Median(warm.Select(x => x.TotalMs)):F1}ms max={warm.Max(x => x.TotalMs):F1}ms");

		Assert.All(samples, sample => Assert.True(sample.TotalMs < 15_000, $"Startup took {sample.TotalMs:F1}ms"));
	}

	private static double Median(IEnumerable<double> values)
	{
		var ordered = values.OrderBy(v => v).ToArray();
		return ordered.Length % 2 == 1
			? ordered[ordered.Length / 2]
			: (ordered[ordered.Length / 2 - 1] + ordered[ordered.Length / 2]) / 2.0;
	}

	private readonly record struct StartupSample(
		double CreateServerMs,
		double CreateClientMs,
		double ConnectMs,
		double FirstRpcMs,
		double TotalMs);
}
