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
using System.Formats.Tar;
using System.IO.Compression;
using CrabCommander.Common.Server;
using CrabCommander.ReleaseBuilder;
using Xunit;

namespace CrabCommander.Tests;

public class RemoteHostCapabilitiesTests
{
	[Fact]
	public void ParseShellProbeOutput_DebianTrixieOpenSsl35_SupportsMlDsa65()
	{
		const string output = """
			Welcome to Debian GNU/Linux 13 (trixie)!
			CC_PROBE_OS=Linux
			CC_PROBE_ARCH=x86_64
			CC_PROBE_HOME=/home/trixie
			CC_PROBE_OPENSSL=OpenSSL 3.5.10 1 Dec 2026 (Library: OpenSSL 3.5.10 1 Dec 2026)
			CC_PROBE_LIBSSL=libssl.so.3 (libc6,x86-64) => /lib/x86_64-linux-gnu/libssl.so.3
			CC_PROBE_LDD=ldd (Debian GLIBC 2.41-12+deb13u6) 2.41
			CC_PROBE_GZIP=1
			CC_PROBE_HASH=sha256sum
			CC_PROBE_BWRAP=1
			""";

		var caps = RemoteHostCapabilities.ParseShellProbeOutput(output);

		Assert.Equal("linux-x64", caps.DetectedRid);
		Assert.Equal("/home/trixie", caps.HomeDirectory);
		Assert.Equal("glibc", caps.LibcKind);
		Assert.True(caps.SupportsTls13);
		Assert.True(caps.SupportsMlDsa65);
		Assert.True(caps.HasGzip);
		Assert.Equal("sha256sum", caps.HashTool);
		Assert.True(caps.HasBwrap);
		Assert.Null(caps.UnsupportedReason);
		caps.EnsureSupported();
	}

	[Theory]
	[InlineData("x86_64", "linux-x64", "OpenSSL 3.0.2 15 Mar 2022", "ldd (Ubuntu GLIBC 2.35-0ubuntu3.8) 2.35")]
	[InlineData("x86_64", "linux-x64", "OpenSSL 3.0.13 30 Jan 2024", "ldd (Ubuntu GLIBC 2.39-0ubuntu8) 2.39")]
	[InlineData("aarch64", "linux-arm64", "OpenSSL 3.0.15 3 Sep 2024", "ldd (Debian GLIBC 2.36-9+deb12u7) 2.36")]
	[InlineData("x86_64", "linux-x64", "OpenSSL 1.1.1f  31 Mar 2020", "ldd (Ubuntu GLIBC 2.31-0ubuntu9) 2.31")]
	public void ParseShellProbeOutput_SemiOldLinuxDistros_AreSupportedWithEcdsaFallback(
		string arch,
		string expectedRid,
		string openSslVersion,
		string lddLine)
	{
		var output = $"""
			CC_PROBE_OS=Linux
			CC_PROBE_ARCH={arch}
			CC_PROBE_HOME=/home/user
			CC_PROBE_OPENSSL={openSslVersion}
			CC_PROBE_LIBSSL=/usr/lib/libssl.so.3
			CC_PROBE_LDD={lddLine}
			CC_PROBE_GZIP=1
			CC_PROBE_HASH=sha256sum
			CC_PROBE_BWRAP=0
			""";

		var caps = RemoteHostCapabilities.ParseShellProbeOutput(output);

		Assert.Equal(expectedRid, caps.DetectedRid);
		Assert.Equal("glibc", caps.LibcKind);
		Assert.True(caps.SupportsTls13);
		Assert.False(caps.SupportsMlDsa65);
		Assert.Null(caps.UnsupportedReason);
		caps.EnsureSupported();
	}

	[Fact]
	public void ParseShellProbeOutput_MinimalLinuxWithoutOpenSslCli_UsesLibSslPresence()
	{
		const string withLibSsl = """
			CC_PROBE_OS=Linux
			CC_PROBE_ARCH=x86_64
			CC_PROBE_HOME=/home/user
			CC_PROBE_OPENSSL=
			CC_PROBE_LIBSSL=/lib/x86_64-linux-gnu/libssl.so.3
			CC_PROBE_LDD=ldd (Debian GLIBC 2.36) 2.36
			CC_PROBE_GZIP=0
			CC_PROBE_HASH=none
			CC_PROBE_BWRAP=0
			""";

		var capsWithLibSsl = RemoteHostCapabilities.ParseShellProbeOutput(withLibSsl);
		Assert.True(capsWithLibSsl.SupportsTls13);
		Assert.Null(capsWithLibSsl.SupportsMlDsa65);
		Assert.False(capsWithLibSsl.HasGzip);
		Assert.Null(capsWithLibSsl.HashTool);
		capsWithLibSsl.EnsureSupported();

		const string withoutLibSsl = """
			CC_PROBE_OS=Linux
			CC_PROBE_ARCH=x86_64
			CC_PROBE_HOME=/home/user
			CC_PROBE_OPENSSL=
			CC_PROBE_LIBSSL=
			CC_PROBE_LDD=ldd (Debian GLIBC 2.36) 2.36
			CC_PROBE_GZIP=1
			CC_PROBE_HASH=sha256sum
			CC_PROBE_BWRAP=0
			""";

		var capsWithoutLibSsl = RemoteHostCapabilities.ParseShellProbeOutput(withoutLibSsl);
		Assert.False(capsWithoutLibSsl.SupportsTls13);
		var ex = Assert.Throws<PlatformNotSupportedException>(() => capsWithoutLibSsl.EnsureSupported());
		Assert.Contains("libssl", ex.Message, StringComparison.OrdinalIgnoreCase);
	}

	[Fact]
	public void ParseShellProbeOutput_TooOldOpenSsl_FailsFastWithActionableError()
	{
		const string output = """
			CC_PROBE_OS=Linux
			CC_PROBE_ARCH=x86_64
			CC_PROBE_HOME=/home/legacy
			CC_PROBE_OPENSSL=OpenSSL 1.0.2u  20 Dec 2019
			CC_PROBE_LIBSSL=
			CC_PROBE_LDD=ldd (GNU libc) 2.23
			CC_PROBE_GZIP=1
			CC_PROBE_HASH=sha256sum
			CC_PROBE_BWRAP=0
			""";

		var caps = RemoteHostCapabilities.ParseShellProbeOutput(output);
		Assert.False(caps.SupportsTls13);
		var ex = Assert.Throws<PlatformNotSupportedException>(() => caps.EnsureSupported());
		Assert.Contains("OpenSSL 1.1.1+", ex.Message, StringComparison.Ordinal);
	}

	[Fact]
	public void ParseShellProbeOutput_MuslAndUnsupportedArch_FailFast()
	{
		const string muslOutput = """
			CC_PROBE_OS=Linux
			CC_PROBE_ARCH=x86_64
			CC_PROBE_HOME=/home/alpine
			CC_PROBE_OPENSSL=OpenSSL 3.3.2 3 Sep 2024
			CC_PROBE_LIBSSL=/lib/libssl.so.3
			CC_PROBE_LDD=musl libc (x86_64)
			CC_PROBE_GZIP=1
			CC_PROBE_HASH=sha256sum
			CC_PROBE_BWRAP=0
			""";

		var muslCaps = RemoteHostCapabilities.ParseShellProbeOutput(muslOutput);
		Assert.Equal("musl", muslCaps.LibcKind);
		var muslEx = Assert.Throws<PlatformNotSupportedException>(() => muslCaps.EnsureSupported());
		Assert.Contains("musl", muslEx.Message, StringComparison.OrdinalIgnoreCase);

		const string s390xOutput = """
			CC_PROBE_OS=Linux
			CC_PROBE_ARCH=s390x
			CC_PROBE_HOME=/home/mainframe
			CC_PROBE_OPENSSL=OpenSSL 3.0.2 15 Mar 2022
			CC_PROBE_LIBSSL=/lib/libssl.so.3
			CC_PROBE_LDD=ldd (Ubuntu GLIBC 2.35) 2.35
			CC_PROBE_GZIP=1
			CC_PROBE_HASH=sha256sum
			CC_PROBE_BWRAP=0
			""";

		var archCaps = RemoteHostCapabilities.ParseShellProbeOutput(s390xOutput);
		var archEx = Assert.Throws<PlatformNotSupportedException>(() => archCaps.EnsureSupported());
		Assert.Contains("s390x", archEx.Message, StringComparison.Ordinal);
	}

	[Fact]
	public void EnsureSupported_RejectsRemoteWindowsOverride()
	{
		const string linuxOutput = """
			CC_PROBE_OS=Linux
			CC_PROBE_ARCH=x86_64
			CC_PROBE_HOME=/home/user
			CC_PROBE_OPENSSL=OpenSSL 3.0.2 15 Mar 2022
			CC_PROBE_LIBSSL=/lib/x86_64-linux-gnu/libssl.so.3
			CC_PROBE_LDD=ldd (Ubuntu GLIBC 2.35) 2.35
			CC_PROBE_GZIP=1
			CC_PROBE_HASH=sha256sum
			CC_PROBE_BWRAP=0
			""";

		var caps = RemoteHostCapabilities.ParseShellProbeOutput(linuxOutput);
		var winEx = Assert.Throws<PlatformNotSupportedException>(() => caps.EnsureSupported("win-x64"));
		Assert.Contains("Linux", winEx.Message, StringComparison.Ordinal);

		var osxEx = Assert.Throws<PlatformNotSupportedException>(() => caps.EnsureSupported("osx-arm64"));
		Assert.Contains("Linux", osxEx.Message, StringComparison.Ordinal);
	}

	[Theory]
	[InlineData("arm64", "osx-arm64")]
	[InlineData("x86_64", "osx-x64")]
	public void ParseShellProbeOutput_Darwin_IsRejectedAsUnsupportedServerHost(string arch, string expectedRid)
	{
		var output = $"""
			CC_PROBE_OS=Darwin
			CC_PROBE_ARCH={arch}
			CC_PROBE_HOME=/Users/tester
			CC_PROBE_OPENSSL=LibreSSL 3.3.6
			CC_PROBE_LIBSSL=
			CC_PROBE_LDD=
			CC_PROBE_GZIP=1
			CC_PROBE_HASH=shasum
			CC_PROBE_BWRAP=0
			""";

		var caps = RemoteHostCapabilities.ParseShellProbeOutput(output);

		Assert.Equal(expectedRid, caps.DetectedRid);
		Assert.Equal("libSystem", caps.LibcKind);
		Assert.Equal("shasum", caps.HashTool);
		Assert.False(caps.SupportsTls13);
		Assert.False(caps.SupportsMlDsa65);
		Assert.False(string.IsNullOrWhiteSpace(caps.UnsupportedReason));
		Assert.Contains("macOS", caps.UnsupportedReason, StringComparison.Ordinal);
		Assert.Throws<PlatformNotSupportedException>(() => caps.EnsureSupported());
		Assert.Throws<PlatformNotSupportedException>(() => caps.EnsureSupported(expectedRid));
	}

	[Fact]
	public void CreateCapabilityProbeFailure_SurfacesNonZeroProbeExitCodes()
	{
		Assert.Null(RemoteHostCapabilities.CreateCapabilityProbeFailure(null, null, "linux-x64"));
		Assert.Null(RemoteHostCapabilities.CreateCapabilityProbeFailure(0, null, "linux-x64"));

		var unsupported = Assert.IsType<PlatformNotSupportedException>(
			RemoteHostCapabilities.CreateCapabilityProbeFailure(2, "Unsupported host runtime: TLS 1.3 missing", "linux-x64"));
		Assert.Contains("unsupported runtime environment", unsupported.Message, StringComparison.OrdinalIgnoreCase);
		Assert.Contains("TLS 1.3 missing", unsupported.Message, StringComparison.Ordinal);

		var abiMismatch = Assert.IsType<PlatformNotSupportedException>(
			RemoteHostCapabilities.CreateCapabilityProbeFailure(126, "Exec format error", "linux-arm64"));
		Assert.Contains("exit status 126", abiMismatch.Message, StringComparison.Ordinal);
		Assert.Contains("Exec format error", abiMismatch.Message, StringComparison.Ordinal);
	}

	[Fact]
	public void TryParseServerCapabilitiesOutput_RejectsMalformedInput()
	{
		Assert.False(RemoteHostCapabilities.TryParseServerCapabilitiesOutput(string.Empty, out _));
		Assert.False(RemoteHostCapabilities.TryParseServerCapabilitiesOutput("garbage=true", out _));
	}

	[Fact]
	public void ParseShellProbeOutput_ParsesTarAndLibIcuFlags()
	{
		const string withIcu = """
			CC_PROBE_OS=Linux
			CC_PROBE_ARCH=x86_64
			CC_PROBE_HOME=/home/user
			CC_PROBE_OPENSSL=OpenSSL 3.0.13 30 Jan 2024
			CC_PROBE_LIBSSL=/lib/x86_64-linux-gnu/libssl.so.3
			CC_PROBE_LDD=ldd (Ubuntu GLIBC 2.39) 2.39
			CC_PROBE_GZIP=1
			CC_PROBE_TAR=1
			CC_PROBE_LIBICU=/lib/x86_64-linux-gnu/libicuuc.so.74
			CC_PROBE_HASH=sha256sum
			CC_PROBE_BWRAP=1
			""";

		var capsWith = RemoteHostCapabilities.ParseShellProbeOutput(withIcu);
		Assert.True(capsWith.HasTar);
		Assert.True(capsWith.HasLibIcu);

		const string withoutIcu = """
			CC_PROBE_OS=Linux
			CC_PROBE_ARCH=aarch64
			CC_PROBE_HOME=/home/user
			CC_PROBE_OPENSSL=OpenSSL 3.0.13 30 Jan 2024
			CC_PROBE_LIBSSL=/lib/aarch64-linux-gnu/libssl.so.3
			CC_PROBE_LDD=ldd (Debian GLIBC 2.36) 2.36
			CC_PROBE_GZIP=1
			CC_PROBE_TAR=0
			CC_PROBE_LIBICU=
			CC_PROBE_HASH=sha256sum
			CC_PROBE_BWRAP=0
			""";

		var capsWithout = RemoteHostCapabilities.ParseShellProbeOutput(withoutIcu);
		Assert.False(capsWithout.HasTar);
		Assert.False(capsWithout.HasLibIcu);
		Assert.False(capsWithout.HasZstd);
		Assert.Contains("zstd=no", capsWithout.FormatSummary(), StringComparison.Ordinal);
	}

	[Fact]
	public void ParseShellProbeOutput_ParsesZstdFlagAndIncludesInSummary()
	{
		const string withZstd = """
			CC_PROBE_OS=Linux
			CC_PROBE_ARCH=x86_64
			CC_PROBE_HOME=/home/user
			CC_PROBE_OPENSSL=OpenSSL 3.0.13 30 Jan 2024
			CC_PROBE_LIBSSL=/lib/x86_64-linux-gnu/libssl.so.3
			CC_PROBE_LDD=ldd (Ubuntu GLIBC 2.39) 2.39
			CC_PROBE_GZIP=1
			CC_PROBE_ZSTD=1
			CC_PROBE_TAR=1
			CC_PROBE_HASH=sha256sum
			CC_PROBE_BWRAP=1
			""";

		var caps = RemoteHostCapabilities.ParseShellProbeOutput(withZstd);
		Assert.True(caps.HasZstd);
		Assert.Contains("zstd=yes", caps.FormatSummary(), StringComparison.Ordinal);
		Assert.Contains("CC_PROBE_ZSTD=1", RemoteHostCapabilities.PosixProbeScript, StringComparison.Ordinal);

		var withoutZstd = withZstd.Replace("CC_PROBE_ZSTD=1", "CC_PROBE_ZSTD=0", StringComparison.Ordinal);
		var capsNoZstd = RemoteHostCapabilities.ParseShellProbeOutput(withoutZstd);
		Assert.False(capsNoZstd.HasZstd);
		Assert.Contains("zstd=no", capsNoZstd.FormatSummary(), StringComparison.Ordinal);
	}

	[Fact]
	public void FindPrecompiledBundle_PrefersTarZstOverTarGz()
	{
		var tempRoot = Path.Combine(Path.GetTempPath(), $"cc-find-bundle-{Guid.NewGuid():N}");
		var binDir = Path.Combine(tempRoot, "ServerBinaries");
		System.IO.Directory.CreateDirectory(binDir);

		try
		{
			Assert.Null(RemoteServerHandle.FindPrecompiledBundle("linux-x64", tempRoot));

			var gzPath = Path.Combine(binDir, "linux-x64.tar.gz");
			File.WriteAllText(gzPath, "gz");
			Assert.Equal(gzPath, RemoteServerHandle.FindPrecompiledBundle("linux-x64", tempRoot));

			var zstPath = Path.Combine(binDir, "linux-x64.tar.zst");
			File.WriteAllText(zstPath, "zst");
			Assert.Equal(zstPath, RemoteServerHandle.FindPrecompiledBundle("linux-x64", tempRoot));
		}
		finally
		{
			if (System.IO.Directory.Exists(tempRoot)) System.IO.Directory.Delete(tempRoot, recursive: true);
		}
	}

	[Fact]
	public void TranscodeZstToGzip_PreservesArchiveContentsAndPosixModes()
	{
		var tempRoot = Path.Combine(Path.GetTempPath(), $"cc-transcode-{Guid.NewGuid():N}");
		var srcDir = Path.Combine(tempRoot, "src");
		System.IO.Directory.CreateDirectory(srcDir);

		try
		{
			File.WriteAllText(Path.Combine(srcDir, "Server.Grpc"), "server-payload");
			File.WriteAllText(Path.Combine(srcDir, "Decoder.Worker"), "worker-payload");
			File.WriteAllText(Path.Combine(srcDir, "THIRD-PARTY-NOTICES.md"), "notices");

			var zstPath = Path.Combine(tempRoot, "linux-x64.tar.zst");
			var gzPath = Path.Combine(tempRoot, "linux-x64.tar.gz");
			ArchiveBuilder.CreateTarZst(
				srcDir,
				zstPath,
				new HashSet<string>(StringComparer.Ordinal) { "Server.Grpc", "Decoder.Worker" },
				compressionLevel: 3);

			RemoteServerHandle.TranscodeZstToGzip(zstPath, gzPath);

			using var fs = File.OpenRead(gzPath);
			using var gz = new GZipStream(fs, CompressionMode.Decompress);
			using var tar = new TarReader(gz);
			var contents = new Dictionary<string, string>(StringComparer.Ordinal);
			var modes = new Dictionary<string, UnixFileMode>(StringComparer.Ordinal);
			while (tar.GetNextEntry() is { } entry)
			{
				modes[entry.Name] = entry.Mode;
				using var reader = new StreamReader(entry.DataStream!);
				contents[entry.Name] = reader.ReadToEnd();
			}

			Assert.Equal("server-payload", contents["Server.Grpc"]);
			Assert.Equal("worker-payload", contents["Decoder.Worker"]);
			Assert.Equal("notices", contents["THIRD-PARTY-NOTICES.md"]);
			Assert.True(modes["Server.Grpc"].HasFlag(UnixFileMode.UserExecute));
			Assert.True(modes["Decoder.Worker"].HasFlag(UnixFileMode.UserExecute));
			Assert.False(modes["THIRD-PARTY-NOTICES.md"].HasFlag(UnixFileMode.UserExecute));
		}
		finally
		{
			if (System.IO.Directory.Exists(tempRoot)) System.IO.Directory.Delete(tempRoot, recursive: true);
		}
	}

	[Fact]
	public void RemoteLaunchCommand_SetsInvariantGlobalizationWhenRequested()
	{
		var normal = RemoteLaunchCommand.Build("/home/u/.crabcommander/server/Server.Grpc", 4084, windows: false, invariantGlobalization: false);
		Assert.DoesNotContain("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT", normal, StringComparison.Ordinal);

		var invariant = RemoteLaunchCommand.Build("/home/u/.crabcommander/server/Server.Grpc", 4084, windows: false, invariantGlobalization: true);
		Assert.Contains("export DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1;", invariant, StringComparison.Ordinal);
	}

	[Fact]
	public void BuildServerCapabilitiesCommand_SupportsInvariantGlobalizationAndUnsafePathCharacters()
	{
		var normal = RemoteHostCapabilities.BuildServerCapabilitiesCommand("/home/u/.crabcommander/server/Server.Grpc", invariantGlobalization: false);
		Assert.DoesNotContain("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT", normal, StringComparison.Ordinal);
		Assert.Contains("\"$1\" --check-capabilities", normal, StringComparison.Ordinal);

		var trickyPath = "/tmp/dir with $(id) `uname` \"q\" 'sq'/Server.Grpc";
		var invariant = RemoteHostCapabilities.BuildServerCapabilitiesCommand(trickyPath, invariantGlobalization: true);
		Assert.Contains("export DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1; \"$1\" --check-capabilities", invariant, StringComparison.Ordinal);
		Assert.Contains("'\\''sq'\\''", invariant, StringComparison.Ordinal);
	}

	[Fact]
	public void RemoteBundleShellHelpers_UsePositionalArgsWithoutDoubleQuotedInterpolation()
	{
		var extract = RemoteServerHandle.BuildBundleExtractCommand(
			"/tmp/a$(id)/server.staging",
			"/tmp/a$(id)/server.tar.gz",
			"abc123",
			"/tmp/a$(id)/server.old",
			"/tmp/a$(id)/server");
		Assert.Contains("\"$1\"", extract, StringComparison.Ordinal);
		Assert.Contains("\"$2\"", extract, StringComparison.Ordinal);
		Assert.Contains("tar -xzf \"$2\" -C \"$1\"", extract, StringComparison.Ordinal);
		Assert.DoesNotContain("zstd", extract, StringComparison.Ordinal);
		Assert.DoesNotContain("$(id)/server\"", extract, StringComparison.Ordinal);
		Assert.Contains("chmod -- +x", extract, StringComparison.Ordinal);
		Assert.DoesNotContain("chmod +x --", extract, StringComparison.Ordinal);

		var extractZst = RemoteServerHandle.BuildBundleExtractCommand(
			"/tmp/a$(id)/server.staging",
			"/tmp/a$(id)/server.tar.zst",
			"def456",
			"/tmp/a$(id)/server.old",
			"/tmp/a$(id)/server",
			isZstd: true);
		Assert.Contains("zstd -d -f -q -o \"$1.tar\" -- \"$2\" && tar -xf \"$1.tar\" -C \"$1\" && rm -f -- \"$1.tar\"", extractZst, StringComparison.Ordinal);
		Assert.DoesNotContain("pipefail", extractZst, StringComparison.Ordinal);
		Assert.DoesNotContain("$(id)/server\"", extractZst, StringComparison.Ordinal);

		var probe = RemoteServerHandle.BuildExecutableProbeCommand("/tmp/my $dir/crab");
		Assert.Contains("probe=\"${1%/}/.cc-exec-probe-$$\";", probe, StringComparison.Ordinal);
		Assert.DoesNotContain("my $dir/crab/", probe, StringComparison.Ordinal);
		Assert.Contains("chmod -- +x", probe, StringComparison.Ordinal);
		Assert.DoesNotContain("chmod +x --", probe, StringComparison.Ordinal);

		var chmod = RemoteServerHandle.BuildChmodExecutableCommand("/tmp/my $dir/\"q\" 'sq'/-server");
		Assert.Contains("chmod -- +x \"$1\"", chmod, StringComparison.Ordinal);
		Assert.DoesNotContain("chmod +x --", chmod, StringComparison.Ordinal);
		Assert.DoesNotContain("/tmp/my $dir/\"q\" 'sq'/-server\"", chmod, StringComparison.Ordinal);
		Assert.Contains("'\\''sq'\\''", chmod, StringComparison.Ordinal);
	}

	[Fact]
	public async Task BuildExecutableProbeCommand_ExecutesSafelyWithSpecialCharactersOnPosix()
	{
		if (OperatingSystem.IsWindows())
		{
			return;
		}

		var root = Path.Combine(Path.GetTempPath(), $"cc-probe-$test-{Guid.NewGuid():N}");
		System.IO.Directory.CreateDirectory(root);
		try
		{
			var cmd = RemoteServerHandle.BuildExecutableProbeCommand(root);
			Assert.StartsWith("/bin/sh ", cmd, StringComparison.Ordinal);
			var argsPart = cmd["/bin/sh ".Length..];
			var result = await CrabCommander.ReleaseBuilder.ProcessRunner.CaptureAsync("/bin/sh", ["-c", $"exec /bin/sh {argsPart}"]);
			Assert.Equal(0, result.ExitCode);
		}
		finally
		{
			if (System.IO.Directory.Exists(root)) System.IO.Directory.Delete(root, recursive: true);
		}
	}

	[Fact]
	public async Task BuildBundleExtractCommand_ZstdExtractsSafelyOnPosixWhenZstdAvailable()
	{
		if (OperatingSystem.IsWindows())
		{
			return;
		}

		var zstdCheck = await ProcessRunner.CaptureAsync("/bin/sh", ["-c", "command -v zstd"]);
		if (zstdCheck.ExitCode != 0)
		{
			return;
		}

		var root = Path.Combine(Path.GetTempPath(), $"cc-ext-zst-{Guid.NewGuid():N}");
		var srcDir = Path.Combine(root, "src");
		System.IO.Directory.CreateDirectory(srcDir);
		try
		{
			File.WriteAllText(Path.Combine(srcDir, "Server.Grpc"), "#!/bin/sh\nexit 0\n");
			File.WriteAllText(Path.Combine(srcDir, "Decoder.Worker"), "#!/bin/sh\nexit 0\n");
			File.WriteAllText(Path.Combine(srcDir, "THIRD-PARTY-NOTICES.md"), "ok");

			var stagingArchive = Path.Combine(root, "server.tar.zst.staging");
			var stagingDir = Path.Combine(root, "server.staging");
			var oldDir = Path.Combine(root, "server.old");
			var serverDir = Path.Combine(root, "server");
			ArchiveBuilder.CreateTarZst(
				srcDir,
				stagingArchive,
				new HashSet<string>(StringComparer.Ordinal) { "Server.Grpc", "Decoder.Worker" },
				compressionLevel: 3);

			const string expectedHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
			var cmd = RemoteServerHandle.BuildBundleExtractCommand(stagingDir, stagingArchive, expectedHash, oldDir, serverDir, isZstd: true);
			Assert.StartsWith("/bin/sh ", cmd, StringComparison.Ordinal);
			var argsPart = cmd["/bin/sh ".Length..];
			var result = await ProcessRunner.CaptureAsync("/bin/sh", ["-c", $"exec /bin/sh {argsPart}"]);
			Assert.Equal(0, result.ExitCode);

			Assert.True(File.Exists(Path.Combine(serverDir, "Server.Grpc")));
			Assert.True(File.Exists(Path.Combine(serverDir, "Decoder.Worker")));
			Assert.Equal(expectedHash, File.ReadAllText(Path.Combine(serverDir, ".bundle.sha256")).Trim());
			Assert.False(File.Exists(stagingArchive));
			Assert.False(File.Exists($"{stagingDir}.tar"));
			Assert.False(System.IO.Directory.Exists(oldDir));
		}
		finally
		{
			if (System.IO.Directory.Exists(root)) System.IO.Directory.Delete(root, recursive: true);
		}
	}
}
