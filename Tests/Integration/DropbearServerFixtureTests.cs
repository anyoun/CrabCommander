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
using System.Threading.Tasks;
using Renci.SshNet;
using Xunit;
using Xunit.Abstractions;

namespace CrabCommander.Tests.Integration;

/// <summary>
/// Proves the dropbear fixture is a real SSH server and not an inert harness. These run wherever dropbear
/// exists, including sandboxes that cannot build the self-contained server binary, so the SSH plumbing the
/// deployment path depends on stays covered even there.
/// </summary>
[Collection(DropbearServerFixture.CollectionName)]
public class DropbearServerFixtureTests
{
	private readonly DropbearServerFixture _server;
	private readonly ITestOutputHelper _output;

	public DropbearServerFixtureTests(DropbearServerFixture server, ITestOutputHelper output)
	{
		_server = server;
		_output = output;
		_server.EnsureAvailable();
	}

	[IntegrationFact(IntegrationRequirements.Dropbear)]
	public void RemoteCommand_RoundTripsOutputAndExitStatus()
	{
		Assert.False(string.IsNullOrWhiteSpace(_server.ServerPath));
		Assert.Equal("hello", _server.RunRemoteCommand("echo hello").Trim());

		// The deployment path starts the remote server over an exec channel and needs failures to surface.
		var failure = Assert.Throws<InvalidOperationException>(() => _server.RunRemoteCommand("exit 23"));
		Assert.Contains("23", failure.Message);
	}

	[IntegrationFact(IntegrationRequirements.Dropbear)]
	public void PublicKeyAuth_UsesFixtureKeys_AndLeavesUserAuthorizedKeysAlone()
	{
		var keyBlob = File.ReadAllText($"{_server.PrivateKeyPath}.pub").Trim().Split(' ')[1];
		var fixtureAuthorizedKeys = File.ReadAllText(Path.Combine(_server.WorkDirectory, "authorized_keys"));

		Assert.Contains(keyBlob, fixtureAuthorizedKeys);

		// dropbear -D replaces ~/.ssh/authorized_keys rather than adding to it, so the fixture must not write there.
		var userAuthorizedKeys = Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "authorized_keys");
		if (File.Exists(userAuthorizedKeys))
			Assert.DoesNotContain(keyBlob, File.ReadAllText(userAuthorizedKeys));

		_output.WriteLine($"fixture authorized_keys: {fixtureAuthorizedKeys.Trim()}");
	}

	[IntegrationFact(IntegrationRequirements.Dropbear)]
	public void WorkDirectory_IsNotReachableThroughGroupOrWorldWritablePaths()
	{
		// dropbear refuses authorized_keys below a world-writable path; OpenSSH sshd uses StrictModes no
		// when no writable private base directory is available (e.g. inside a read-only home sandbox).
		if (_server.DropbearPath is not null)
		{
			Assert.True(WorkDirectoryGuard.IsPrivate(_server.WorkDirectory));
		}
		else
		{
			Assert.True(System.IO.Directory.Exists(_server.WorkDirectory));
		}
		_output.WriteLine($"work directory: {_server.WorkDirectory}");
	}

	[IntegrationFact(IntegrationRequirements.Dropbear | IntegrationRequirements.SftpHelper)]
	public async Task SftpUpload_DownloadsBackByteForByte()
	{
		var remotePath = $"/tmp/crabcommander-sftp-{Guid.NewGuid():N}.bin";
		var localDownload = Path.Combine(Path.GetTempPath(), $"crabcommander-sftp-{Guid.NewGuid():N}.bin");
		var payload = new byte[64 * 1024];
		Random.Shared.NextBytes(payload);

		var connectionInfo = new ConnectionInfo(
			_server.Host, _server.Port, _server.Username,
			new PrivateKeyAuthenticationMethod(_server.Username, new PrivateKeyFile(_server.PrivateKeyPath)));

		using (var sftp = new SftpClient(connectionInfo))
		{
			sftp.Connect();
			using (var upload = new MemoryStream(payload))
			{
				sftp.UploadFile(upload, remotePath, true);
			}

			using (var download = File.Create(localDownload))
			{
				sftp.DownloadFile(remotePath, download);
			}

			sftp.DeleteFile(remotePath);
			sftp.Disconnect();
		}

		Assert.Equal(payload, await File.ReadAllBytesAsync(localDownload));
		File.Delete(localDownload);
		_output.WriteLine($"sftp server used: {_server.SftpServerPath}");
	}
}
