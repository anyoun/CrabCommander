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
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading.Tasks;
using CrabCommander.Common.Server;
using Renci.SshNet;
using Xunit;
using Xunit.Abstractions;

namespace CrabCommander.Tests.Integration;

/// <summary>
/// Covers the transfer step of a deployment against the fixture's SSH server, with no server binary involved.
///
/// The reason this exists separately: the property the staging file was added for is what a *failed* upload
/// must not do, and a deployment that succeeds cannot show it. Reflection is used because the transfer runs
/// inside RemoteServerHandle.DeployAndStart and there is no seam to reach it otherwise.
/// </summary>
[Collection(DropbearServerFixture.CollectionName)]
public class RemoteBinaryTransferTests
{
	private readonly DropbearServerFixture _server;
	private readonly ITestOutputHelper _output;

	public RemoteBinaryTransferTests(DropbearServerFixture server, ITestOutputHelper output)
	{
		_server = server;
		_output = output;
		_server.EnsureAvailable();
	}

	[IntegrationFact(IntegrationRequirements.Dropbear)]
	public async Task UploadBinary_WhenTheRemoteCopyDoesNotMatch_LeavesNoStagingFileAndKeepsTheDeployedOne()
	{
		var payload = RandomBytes(128 * 1024);
		var localPath = WriteLocalFile(payload);
		using var directory = _server.NewRemoteDirectory();
		var deployedPath = $"{directory.Path}/Server.Grpc";

		try
		{
			var connectionInfo = Connect();
			using var ssh = new SshClient(connectionInfo);
			ssh.Connect();

			// The deployment that is already working: the failed upload below must not touch it.
			var previous = "a-previously-deployed-binary"u8.ToArray();
			using (var sftp = new SftpClient(connectionInfo))
			{
				sftp.Connect();
				using var seed = new MemoryStream(previous);
				sftp.UploadFile(seed, deployedPath, true);
				sftp.Disconnect();
			}

			// A hash the transfer can never produce, so the upload succeeds and the verification fails.
			var failure = Assert.Throws<TargetInvocationException>(
				() => UploadBinary(ssh, connectionInfo, localPath, deployedPath, new string('0', 64)));
			Assert.Contains("hashes to", failure.InnerException?.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);

			// No half-written file may survive next to the deployed one, and the deployed one must be intact.
			Assert.Equal("Server.Grpc", _server.RunRemoteCommand($"ls -A {directory.Path}").Trim());
			Assert.Equal(Hash(previous), RemoteHash(deployedPath));
			_output.WriteLine($"kept {deployedPath} ({previous.Length} bytes) and left no staging file behind");
		}
		finally
		{
			File.Delete(localPath);
		}
	}

	[IntegrationFact(IntegrationRequirements.Dropbear)]
	public async Task UploadBinary_WhenTheHashesMatch_DeploysAndLeavesNoStagingFile()
	{
		var payload = RandomBytes(128 * 1024);
		var localPath = WriteLocalFile(payload);
		using var directory = _server.NewRemoteDirectory();
		var deployedPath = $"{directory.Path}/Server.Grpc";

		try
		{
			var connectionInfo = Connect();
			using var ssh = new SshClient(connectionInfo);
			ssh.Connect();

			UploadBinary(ssh, connectionInfo, localPath, deployedPath, Hash(payload));

			Assert.Equal(Hash(payload), RemoteHash(deployedPath));
			Assert.Equal("Server.Grpc", _server.RunRemoteCommand($"ls -A {directory.Path}").Trim());
			_output.WriteLine($"deployed {deployedPath} and left no staging file behind");
		}
		finally
		{
			File.Delete(localPath);
		}
	}

	/// <summary>The transfer step under test, reached the only way it can be: reflection.</summary>
	private void UploadBinary(SshClient ssh, ConnectionInfo connectionInfo, string localPath, string remotePath, string localHash)
	{
		var method = typeof(RemoteServerHandle).GetMethod("UploadBinary", BindingFlags.Static | BindingFlags.NonPublic);
		Assert.NotNull(method);
		method.Invoke(null, [ssh, connectionInfo, localPath, remotePath, localHash, _server.CreatePinnedHostKeyVerifier(), _server.Host, _server.Port, _server.Host, null, null]);
	}

	private string RemoteHash(string remotePath) =>
		_server.RunRemoteCommand($"(command -v sha256sum >/dev/null 2>&1 && sha256sum \"{remotePath}\") || shasum -a 256 \"{remotePath}\"")
			.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0]
			.Trim()
			.ToLowerInvariant();

	private ConnectionInfo Connect() => new(
		_server.Host, _server.Port, _server.Username,
		new PrivateKeyAuthenticationMethod(_server.Username, new PrivateKeyFile(_server.PrivateKeyPath)));

	private static byte[] RandomBytes(int count)
	{
		var bytes = new byte[count];
		Random.Shared.NextBytes(bytes);
		return bytes;
	}

	private static string WriteLocalFile(byte[] payload)
	{
		var path = Path.Combine(Path.GetTempPath(), $"crabcommander-upload-{Guid.NewGuid():N}.bin");
		File.WriteAllBytes(path, payload);
		return path;
	}

	private static string Hash(byte[] payload) => Convert.ToHexStringLower(SHA256.HashData(payload));
}
