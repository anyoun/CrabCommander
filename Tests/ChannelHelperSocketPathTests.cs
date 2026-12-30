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
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Security;

namespace CrabCommander.Tests;

/// <summary>
/// The local server binds a unix socket, and a socket path longer than the platform allows cannot be
/// bound at all: on macOS the local server never started, and the only thing that came back was the
/// length error. The directory is chosen so the whole path always fits, whoever's temp directory it
/// happens to be built in.
/// </summary>
public class ChannelHelperSocketPathTests
{
	// A real macOS TMPDIR shape - the one that put the socket path over the limit.
	private const string MacTempRoot = "/var/folders/zq/yyvy6bcx78d9328w9cn2qgn40000gn/T";

	private const string DirectoryName = "CrabCommander.de9b3fed4f2540c08e3483ec32c14e73";

	[Fact]
	public void ATempRootThatIsTooLongIsReplacedByAShortOne()
	{
		var chosen = ChannelHelper.ChooseSocketDirectory(MacTempRoot, "/tmp", DirectoryName);

		Assert.StartsWith("/tmp", chosen);
		Assert.True(Path.Combine(chosen, ChannelHelper.SocketFileName).Length <= ChannelHelper.MaxSocketPathLength);
	}

	[Fact]
	public void ATempRootThatFitsIsKept()
	{
		var chosen = ChannelHelper.ChooseSocketDirectory("/tmp", "/var/tmp", DirectoryName);

		Assert.StartsWith("/tmp", chosen);
	}

	/// <summary>
	/// The path this build actually uses: whatever the sandbox's own temp directory looks like, the
	/// server has to be able to bind here.
	/// </summary>
	[Fact]
	public void ThePathThisProcessUsesFitsThePlatform()
	{
		Assert.True(ChannelHelper.UDS_PATH.Length <= ChannelHelper.MaxSocketPathLength, ChannelHelper.UDS_PATH);
		Assert.EndsWith(ChannelHelper.SocketFileName, ChannelHelper.UDS_PATH);
	}

	[Fact]
	public void CreateTlsHandler_EnforcesTls13AndPostQuantumCipherSuites()
	{
		using var set = EphemeralCertificateSet.Generate();
		using var handler = ChannelHelper.CreateTlsHandler(set);

		Assert.Equal(SslProtocols.Tls13, handler.SslOptions.EnabledSslProtocols);
		if (OperatingSystem.IsLinux())
		{
			Assert.NotNull(handler.SslOptions.CipherSuitesPolicy);
			var allowed = handler.SslOptions.CipherSuitesPolicy!.AllowedCipherSuites.ToArray();
			Assert.Equal(
				[TlsCipherSuite.TLS_AES_256_GCM_SHA384, TlsCipherSuite.TLS_CHACHA20_POLY1305_SHA256],
				allowed);
			Assert.DoesNotContain(TlsCipherSuite.TLS_AES_128_GCM_SHA256, allowed);
		}
		else
		{
			Assert.Null(handler.SslOptions.CipherSuitesPolicy);
		}
	}

	[Fact]
	public void ValidateServerCertificate_HandlesBaseX509Certificate()
	{
		var now = new DateTime(2026, 10, 9, 12, 0, 0, DateTimeKind.Utc);
		using var set = EphemeralCertificateSet.Generate(now);
		using var other = EphemeralCertificateSet.Generate(now);
#pragma warning disable SYSLIB0057
		using var baseCertificate = new X509Certificate(set.ServerCertificate.RawData);
#pragma warning restore SYSLIB0057

		Assert.True(ChannelHelper.ValidateServerCertificate(baseCertificate, set.ServerPublicKeyPin, now));
		Assert.False(ChannelHelper.ValidateServerCertificate(baseCertificate, other.ServerPublicKeyPin, now));
		Assert.False(ChannelHelper.ValidateServerCertificate(null, set.ServerPublicKeyPin, now));
	}

	[Fact]
	public void CleanupSocketDirectory_DeletesExistingDirectoryAndIgnoresMissingPath()
	{
		var dir = Path.Combine(Path.GetTempPath(), $"CrabCommander.Test.{Guid.NewGuid():N}");
		System.IO.Directory.CreateDirectory(dir);
		File.WriteAllText(Path.Combine(dir, "dummy"), "test");

		ChannelHelper.CleanupSocketDirectory(dir);
		Assert.False(System.IO.Directory.Exists(dir));

		// Must not throw on an already-missing directory.
		ChannelHelper.CleanupSocketDirectory(dir);
	}

	[Fact]
	public void LongWindowsRoots_CompactDirectoryNameToStayUnderLimit()
	{
		const string longWinTemp = @"C:\Users\AdministratorLongName\AppData\Local\Temp";
		var chosen = ChannelHelper.ChooseSocketDirectory(longWinTemp, longWinTemp, DirectoryName);

		Assert.True(
			Path.Combine(chosen, ChannelHelper.SocketFileName).Length <= ChannelHelper.MaxSocketPathLength,
			$"Path exceeded limit: {chosen}");
	}
}
