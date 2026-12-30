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
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using Renci.SshNet;
using Xunit;
using Xunit.Abstractions;

namespace CrabCommander.Tests.Integration;

/// <summary>
/// Measures what an upload costs through SSH.NET, the client the deployment path uses: the raw bytes
/// against the same bytes gzipped first. Only the byte-for-byte result is asserted — the timings are
/// written to the test output because they are the input to the compression decision, and that
/// decision depends on the link: a bandwidth-bound transfer gains from fewer bytes, a CPU-bound one
/// loses to the compression pass.
/// </summary>
[Collection(DropbearServerFixture.CollectionName)]
public class TransferThroughputProbeTests
{
	private const int PayloadBytes = 40 * 1024 * 1024;

	private readonly DropbearServerFixture _server;
	private readonly ITestOutputHelper _output;

	public TransferThroughputProbeTests(DropbearServerFixture server, ITestOutputHelper output)
	{
		_server = server;
		_output = output;
		_server.EnsureAvailable();
	}

	[IntegrationFact(IntegrationRequirements.Dropbear | IntegrationRequirements.SftpHelper | IntegrationRequirements.Gzip)]
	public void RawAndCompressedUploadsDeliverTheSameBytes()
	{
		var payload = BuildAssemblyLikePayload(PayloadBytes);
		var payloadHash = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
		var rawRemote = RemotePath("raw");
		var gzRemote = RemotePath("gz");
		var gzLocal = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.gz");

		var compressTimer = Stopwatch.StartNew();
		using (var target = File.Create(gzLocal))
		using (var gzip = new GZipStream(target, CompressionLevel.Fastest))
			gzip.Write(payload);
		compressTimer.Stop();
		var gzBytes = new FileInfo(gzLocal).Length;

		var connectionInfo = new ConnectionInfo(_server.Host, _server.Port, _server.Username,
			new PrivateKeyAuthenticationMethod(_server.Username, new PrivateKeyFile(_server.PrivateKeyPath)));

		using var client = new SftpClient(connectionInfo);
		client.Connect();

		var rawTimer = Stopwatch.StartNew();
		using (var source = new MemoryStream(payload))
			client.UploadFile(source, rawRemote, true);
		rawTimer.Stop();

		var gzTimer = Stopwatch.StartNew();
		using (var source = File.OpenRead(gzLocal))
			client.UploadFile(source, gzRemote, true);
		gzTimer.Stop();
		client.Disconnect();

		var decompressTimer = Stopwatch.StartNew();
		_server.RunRemoteCommand($"gzip -d -c \"{gzRemote}\" > \"{gzRemote}.out\"");
		decompressTimer.Stop();

		foreach (var remote in new[] { rawRemote, $"{gzRemote}.out" })
		{
			var remoteHash = _server.RunRemoteCommand(
				$"(command -v sha256sum >/dev/null 2>&1 && sha256sum \"{remote}\") || shasum -a 256 \"{remote}\"")
				.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0]
				.Trim()
				.ToLowerInvariant();
			Assert.Equal(payloadHash, remoteHash);
		}

		var megabytes = PayloadBytes / 1024.0 / 1024.0;
		var rawPerSecond = megabytes / rawTimer.Elapsed.TotalSeconds;
		var ratio = (double)gzBytes / PayloadBytes;
		var breakEven = rawPerSecond * (1.0 - ratio);

		_output.WriteLine($"payload {megabytes:F0} MB, gzipped {gzBytes / 1024.0 / 1024.0:F0} MB ({ratio:P0} of the original)");
		_output.WriteLine($"local gzip {compressTimer.Elapsed.TotalSeconds:F2}s, remote gunzip {decompressTimer.Elapsed.TotalSeconds:F2}s");
		_output.WriteLine($"sftp raw {rawTimer.Elapsed.TotalSeconds:F2}s ({rawPerSecond:F0} MB/s)");
		_output.WriteLine($"sftp gz  {gzTimer.Elapsed.TotalSeconds:F2}s ({gzBytes / 1024.0 / 1024.0 / gzTimer.Elapsed.TotalSeconds:F0} MB/s)");
		_output.WriteLine($"compressing only pays below roughly {breakEven:F0} MB/s ({breakEven * 8:F0} Mbit/s) of effective link");

		_server.RunRemoteCommand($"rm -f \"{rawRemote}\" \"{gzRemote}\" \"{gzRemote}.out\"");
		File.Delete(gzLocal);
	}

	/// <summary>A payload with the shape of a deployed binary: assembly bytes repeated to size, which
	/// compresses like a real build rather than like random data or a text file.</summary>
	private static byte[] BuildAssemblyLikePayload(int size)
	{
		var source = File.ReadAllBytes(typeof(TransferThroughputProbeTests).Assembly.Location);
		var payload = new byte[size];
		for (var written = 0; written < size; written += source.Length)
			source.AsSpan(0, Math.Min(source.Length, size - written)).CopyTo(payload.AsSpan(written));
		return payload;
	}

	private static string RemotePath(string kind) => $"/tmp/crabcommander-probe-{kind}-{Guid.NewGuid():N}";
}
