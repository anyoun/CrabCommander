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
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using CrabCommander.Common.Security;
using CrabCommander.Common.Server;
using Xunit;

namespace CrabCommander.Tests;

public class RuntimeCapabilitiesTests
{
	[Fact]
	public void ProbeLocal_ReturnsUsableMtlsCapabilitiesOnCurrentHost()
	{
		var capabilities = RuntimeCapabilities.ProbeLocal();

		Assert.True(capabilities.SupportsTls13);
		Assert.True(capabilities.SupportsEcdsaP384);
		Assert.True(capabilities.CanRunMtls);
		Assert.Equal(!OperatingSystem.IsMacOS(), capabilities.SupportsServerTls13);
		Assert.Equal(!OperatingSystem.IsMacOS(), capabilities.CanRunServerMtls);
		Assert.Equal(OperatingSystem.IsLinux(), capabilities.SupportsCustomCipherSuitesPolicy);
		Assert.Equal(capabilities.PreferredCertificateAlgorithm, EphemeralCertificateSet.PreferredLocalAlgorithm);
		if (!MLDsa.IsSupported)
		{
			Assert.False(capabilities.SupportsMlDsa65);
		}
		capabilities.EnsureLocalRequirementsMet();
		if (OperatingSystem.IsMacOS())
		{
			Assert.Contains("TLS 1.3=client-only", capabilities.FormatSummary(), StringComparison.Ordinal);
			Assert.Throws<PlatformNotSupportedException>(() => capabilities.EnsureServerRequirementsMet());
		}
		else
		{
			capabilities.EnsureServerRequirementsMet();
			Assert.Contains("TLS 1.3=yes", capabilities.FormatSummary(), StringComparison.Ordinal);
		}
	}

	[Fact]
	public void ProbeLocalCore_SupportsClientOnlyTls13_WhenServerTls13IsUnavailable()
	{
		var macClientOnly = RuntimeCapabilities.ProbeLocalCore(
			isMlDsaSupported: () => false,
			isEcdsaP384Supported: () => true,
			probeTls13: () => (true, null),
			supportsCustomCipherSuitesPolicy: () => false,
			osDescription: "Darwin 25.0.0",
			runtimeIdentifier: "osx-arm64",
			probeServerTls13: () => (false, "Server.Grpc is not supported on macOS"));

		Assert.True(macClientOnly.SupportsTls13);
		Assert.True(macClientOnly.CanRunMtls);
		Assert.False(macClientOnly.SupportsServerTls13);
		Assert.False(macClientOnly.CanRunServerMtls);
		Assert.Contains("TLS 1.3=client-only", macClientOnly.FormatSummary(), StringComparison.Ordinal);
		macClientOnly.EnsureLocalRequirementsMet();
		var serverEx = Assert.Throws<PlatformNotSupportedException>(() => macClientOnly.EnsureServerRequirementsMet());
		Assert.Contains("macOS", serverEx.Message, StringComparison.Ordinal);
	}

	[Fact]
	public void ProbeLocalCore_SelectsMlDsa65WhenSupported_AndEcdsaP384FallbackOtherwise()
	{
		var pqcHost = RuntimeCapabilities.ProbeLocalCore(
			isMlDsaSupported: () => true,
			isEcdsaP384Supported: () => true,
			probeTls13: () => (true, null),
			supportsCustomCipherSuitesPolicy: () => true,
			osDescription: "Debian GNU/Linux 13 (trixie)",
			runtimeIdentifier: "linux-x64");

		Assert.Equal(EphemeralCertificateAlgorithm.MlDsa65, pqcHost.PreferredCertificateAlgorithm);
		Assert.True(pqcHost.CanRunMtls);
		Assert.Contains("ML-DSA-65", pqcHost.FormatSummary(), StringComparison.Ordinal);

		var ubuntu22Host = RuntimeCapabilities.ProbeLocalCore(
			isMlDsaSupported: () => false,
			isEcdsaP384Supported: () => true,
			probeTls13: () => (true, null),
			supportsCustomCipherSuitesPolicy: () => true,
			osDescription: "Ubuntu 22.04.5 LTS",
			runtimeIdentifier: "linux-x64");

		Assert.Equal(EphemeralCertificateAlgorithm.EcdsaP384, ubuntu22Host.PreferredCertificateAlgorithm);
		Assert.True(ubuntu22Host.CanRunMtls);
		Assert.Contains("ECDSA P-384", ubuntu22Host.FormatSummary(), StringComparison.Ordinal);
		ubuntu22Host.EnsureLocalRequirementsMet();
	}

	[Fact]
	public void EnsureLocalRequirementsMet_ThrowsWhenTls13OrAllAlgorithmsUnsupported()
	{
		var noTls13 = RuntimeCapabilities.ProbeLocalCore(
			isMlDsaSupported: () => false,
			isEcdsaP384Supported: () => true,
			probeTls13: () => (false, "Windows 10 build 19045 lacks TLS 1.3"),
			supportsCustomCipherSuitesPolicy: () => false,
			osDescription: "Microsoft Windows 10.0.19045",
			runtimeIdentifier: "win-x64");

		Assert.False(noTls13.CanRunMtls);
		var tlsEx = Assert.Throws<PlatformNotSupportedException>(() => noTls13.EnsureLocalRequirementsMet());
		Assert.Contains("19045", tlsEx.Message, StringComparison.Ordinal);

		var noCertAlg = RuntimeCapabilities.ProbeLocalCore(
			isMlDsaSupported: () => false,
			isEcdsaP384Supported: () => false,
			probeTls13: () => (true, null),
			supportsCustomCipherSuitesPolicy: () => false,
			osDescription: "Custom OS",
			runtimeIdentifier: "linux-x64");

		Assert.False(noCertAlg.CanRunMtls);
		Assert.Throws<PlatformNotSupportedException>(() => noCertAlg.EnsureLocalRequirementsMet());
	}

	[Fact]
	public void FormatMachineReadable_RoundTripsThroughServerCapabilitiesParser()
	{
		var host = RuntimeCapabilities.ProbeLocalCore(
			isMlDsaSupported: () => false,
			isEcdsaP384Supported: () => true,
			probeTls13: () => (true, null),
			supportsCustomCipherSuitesPolicy: () => true,
			osDescription: "Ubuntu 22.04 LTS",
			runtimeIdentifier: "linux-x64");

		var formatted = host.FormatMachineReadable();
		Assert.True(RemoteHostCapabilities.TryParseServerCapabilitiesOutput(formatted, out var parsed));
		Assert.NotNull(parsed);
		Assert.False(parsed!.SupportsMlDsa65);
		Assert.True(parsed.SupportsEcdsaP384);
		Assert.True(parsed.SupportsTls13);
		Assert.True(parsed.SupportsCustomCipherSuitesPolicy);
		Assert.Equal("linux-x64", parsed.RuntimeIdentifier);
		Assert.Equal("Ubuntu 22.04 LTS", parsed.OsDescription);
	}

	[Fact]
	public void GrpcServerHost_SupportsCheckCapabilitiesFlag()
	{
		var ok = global::Server.Grpc.GrpcServerHost.TryParseArgs(
			["--check-capabilities"],
			out _, out _, out _, out _, out _,
			out var checkCapabilities, out var showHelp, out var error);

		Assert.True(ok);
		Assert.True(checkCapabilities);
		Assert.False(showHelp);
		Assert.Null(error);

		var originalOut = Console.Out;
		using var capture = new StringWriter();
		Console.SetOut(capture);
		try
		{
			var exitCode = global::Server.Grpc.GrpcServerHost.Main(["--check-capabilities"]);
			Assert.Equal(0, exitCode);
		}
		finally
		{
			Console.SetOut(originalOut);
		}

		Assert.True(RemoteHostCapabilities.TryParseServerCapabilitiesOutput(capture.ToString(), out var parsed));
		Assert.NotNull(parsed);
		Assert.Equal(!OperatingSystem.IsMacOS(), parsed!.SupportsTls13);
	}

	[Fact]
	public async Task RunLoopbackHandshakeProbeAsync_FailsFastWhenOneSideThrowsWithoutClosing()
	{
		// Case 1: Server throws immediately while client reads without respecting ct (verifies EOF unblocks peer).
		var sw = Stopwatch.StartNew();
		var serverFaultResult = await RuntimeCapabilities.RunLoopbackHandshakeProbeAsync(
			(_, _) => Task.FromException<bool>(new InvalidOperationException("simulated server fault")),
			async (stream, _) =>
			{
				var buf = new byte[16];
				var read = await stream.ReadAsync(buf, CancellationToken.None);
				return read > 0;
			},
			TimeSpan.FromSeconds(5));
		sw.Stop();
		Assert.False(serverFaultResult);
		Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Expected fast fail on server fault, took {sw.Elapsed}.");

		// Case 2: Client throws immediately while server reads without respecting ct.
		sw.Restart();
		var clientFaultResult = await RuntimeCapabilities.RunLoopbackHandshakeProbeAsync(
			async (stream, _) =>
			{
				var buf = new byte[16];
				var read = await stream.ReadAsync(buf, CancellationToken.None);
				return read > 0;
			},
			(_, _) => Task.FromException<bool>(new InvalidOperationException("simulated client fault")),
			TimeSpan.FromSeconds(5));
		sw.Stop();
		Assert.False(clientFaultResult);
		Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Expected fast fail on client fault, took {sw.Elapsed}.");

		// Case 3: Healthy exchange completes and returns true.
		var okResult = await RuntimeCapabilities.RunLoopbackHandshakeProbeAsync(
			async (stream, ct) =>
			{
				await stream.WriteAsync(new byte[] { 1 }, ct);
				var buf = new byte[1];
				return await stream.ReadAsync(buf, ct) == 1 && buf[0] == 2;
			},
			async (stream, ct) =>
			{
				var buf = new byte[1];
				if (await stream.ReadAsync(buf, ct) != 1 || buf[0] != 1)
				{
					return false;
				}
				await stream.WriteAsync(new byte[] { 2 }, ct);
				return true;
			},
			TimeSpan.FromSeconds(5));
		Assert.True(okResult);
	}
}
