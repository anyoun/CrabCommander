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

using System.Net;
using System.Net.Sockets;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Server;
using CrabCommander.Tests.Benchmarks;
using Xunit;
using Xunit.Abstractions;

namespace CrabCommander.Tests.Integration;

/// <summary>
/// The remote half of the listing baseline: the same 10k-entry corpus, listed by
/// the real deployed server through the SSH tunnel the app opens (<see cref="RemoteServerHandle"/>),
/// with the tunnel's own deploy cost excluded from the measurement - the tunnel is opened once and
/// only the listing calls are timed. Report only; the entry count is asserted.
/// </summary>
[Collection(DropbearServerFixture.CollectionName)]
public class RemoteListingProbeTests
{
	private readonly DropbearServerFixture _server;
	private readonly ITestOutputHelper _output;

	public RemoteListingProbeTests(DropbearServerFixture server, ITestOutputHelper output)
	{
		_server = server;
		_output = output;
		_server.EnsureAvailable();
	}

	[BenchmarkFact(IntegrationRequirements.Dropbear | IntegrationRequirements.SftpHelper | IntegrationRequirements.ServerBinary)]
	public async Task Listing_over_the_deployment_tunnel_on_a_10k_corpus()
	{
		_output.WriteLine($"artifact under test: {ServerBinary.DescribeArtifact()}");

		var workRoot = Path.Combine(Path.GetTempPath(), $"crabcommander-remote-listing-{Guid.NewGuid():N}");
		System.IO.Directory.CreateDirectory(workRoot);

		try
		{
			var corpus = DirectoryTreeGenerator.Generate(Path.Combine(workRoot, "corpus"));
			_output.WriteLine($"corpus: {corpus.Describe()}");

			// The dropbear fixture serves this machine, so the "remote" server lists the same local
			// files - the listing crosses the real tunnel, the file system does not cross anything.
			using var remoteDirectory = _server.NewRemoteDirectory();
			using var handle = RemoteServerHandle.CreateRemoteServer(
				_server.Host,
				_server.Port,
				_server.Username,
				password: null,
				privateKeyPath: _server.PrivateKeyPath,
				remoteDirectory: remoteDirectory.Path,
				remotePort: GetFreePort(),
				hostKeyVerifier: _server.CreatePinnedHostKeyVerifier());

			using var client = FileGrpcClient.CreateRemoteClient(
				new Uri(handle.ConnectionUri),
				handle.Certificates,
				handle);
			await client.Connect();

			var probeListing = await client.GetDirectoryListing(corpus.Directory);
			var wireBytes = ListingBenchmarkHarness.WirePayloadBytes(probeListing.FullPath, probeListing.Entries);
			var dtoBytes = ListingBenchmarkHarness.PayloadBytes(probeListing.Entries);
			_output.WriteLine($"payload: wire={wireBytes} B, dto={dtoBytes} B, encoding={ZstdCompressionProvider.Name}");

			var measurement = await ListingBenchmarkHarness.MeasureAsync(
				"d. remote gRPC client over the SSH tunnel",
				"warm (tunnel open, measured after Connect, zstd)",
				async () => (await client.GetDirectoryListing(corpus.Directory)).Entries.Count,
				wireBytes);

			Assert.Equal(corpus.Files, measurement.Entries);

			var measurements = new List<ListingMeasurement> { measurement };
			_output.WriteLine(ListingBenchmarkHarness.Describe(measurements));
			_output.WriteLine($"tunnel: {handle.ConnectionUri}");

			var report = await ListingBenchmarkHarness.WriteReportAsync(
				measurements,
				$"remote stage over the dropbear deployment tunnel, {corpus.Describe()}, artifact {ServerBinary.DescribeArtifact()}");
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

	private static int GetFreePort()
	{
		var listener = new TcpListener(IPAddress.Loopback, 0);
		listener.Start();
		var port = ((IPEndPoint)listener.LocalEndpoint).Port;
		listener.Stop();
		return port;
	}
}
