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

using System.Globalization;
using System.Text;
using Renci.SshNet;

namespace CrabCommander.Common.Server;

/// <summary>
/// Runtime capabilities reported directly by a deployed <c>Server.Grpc --check-capabilities</c> invocation.
/// </summary>
public sealed record RemoteServerRuntimeCapabilities(
	bool SupportsMlDsa65,
	bool SupportsEcdsaP384,
	bool SupportsTls13,
	bool SupportsCustomCipherSuitesPolicy,
	string? RuntimeIdentifier,
	string? OsDescription);

/// <summary>
/// Pre-deployment capability snapshot gathered over SSH before compiling, uploading, or launching
/// <c>Server.Grpc</c> on a remote host.
/// </summary>
public sealed record RemoteHostCapabilities(
	string DetectedRid,
	string OsName,
	string Architecture,
	string HomeDirectory,
	string OpenSslRawVersion,
	Version? OpenSslVersion,
	bool IsLibreSsl,
	bool HasLibSsl,
	string LibcKind,
	bool HasGzip,
	string? HashTool,
	bool HasBwrap,
	bool SupportsTls13,
	bool? SupportsMlDsa65,
	bool IsRemoteWindows,
	string? UnsupportedReason,
	bool HasTar = false,
	bool HasLibIcu = false,
	bool HasZstd = false)
{
	private static readonly Version MinimumOpenSslTls13Version = new(1, 1, 1);
	private static readonly Version MinimumOpenSslMlDsaVersion = new(3, 5, 0);
	private static readonly Version MinimumLibreSslTls13Version = new(3, 2, 0);

	internal const string PosixProbeScript =
		"printf 'CC_PROBE_OS=%s\\n' \"$(uname -s 2>/dev/null || echo unknown)\"\n" +
		"printf 'CC_PROBE_ARCH=%s\\n' \"$(uname -m 2>/dev/null || echo unknown)\"\n" +
		"printf 'CC_PROBE_HOME=%s\\n' \"${HOME:-/}\"\n" +
		"printf 'CC_PROBE_OPENSSL=%s\\n' \"$(openssl version 2>/dev/null || true)\"\n" +
		"libssl=''\n" +
		"if command -v ldconfig >/dev/null 2>&1; then\n" +
		"  libssl=$(ldconfig -p 2>/dev/null | grep -E 'libssl\\.so\\.(3|1\\.1)' | head -n 1 || true)\n" +
		"elif [ -x /sbin/ldconfig ]; then\n" +
		"  libssl=$(/sbin/ldconfig -p 2>/dev/null | grep -E 'libssl\\.so\\.(3|1\\.1)' | head -n 1 || true)\n" +
		"elif [ -x /usr/sbin/ldconfig ]; then\n" +
		"  libssl=$(/usr/sbin/ldconfig -p 2>/dev/null | grep -E 'libssl\\.so\\.(3|1\\.1)' | head -n 1 || true)\n" +
		"fi\n" +
		"if [ -z \"$libssl\" ]; then\n" +
		"  for p in /lib/*/libssl.so.3 /usr/lib/*/libssl.so.3 /lib64/libssl.so.3 /usr/lib64/libssl.so.3 /lib/*/libssl.so.1.1 /usr/lib/*/libssl.so.1.1 /lib64/libssl.so.1.1 /usr/lib64/libssl.so.1.1; do\n" +
		"    if [ -e \"$p\" ]; then libssl=\"$p\"; break; fi\n" +
		"  done\n" +
		"fi\n" +
		"printf 'CC_PROBE_LIBSSL=%s\\n' \"$libssl\"\n" +
		"printf 'CC_PROBE_LDD=%s\\n' \"$( (ldd --version 2>&1 || true) | head -n 1 )\"\n" +
		"if command -v gzip >/dev/null 2>&1; then echo 'CC_PROBE_GZIP=1'; else echo 'CC_PROBE_GZIP=0'; fi\n" +
		"if command -v zstd >/dev/null 2>&1; then echo 'CC_PROBE_ZSTD=1'; else echo 'CC_PROBE_ZSTD=0'; fi\n" +
		"if command -v tar >/dev/null 2>&1; then echo 'CC_PROBE_TAR=1'; else echo 'CC_PROBE_TAR=0'; fi\n" +
		"libicu=''\n" +
		"if command -v ldconfig >/dev/null 2>&1; then\n" +
		"  libicu=$(ldconfig -p 2>/dev/null | grep -E 'libicuuc\\.so' | head -n 1 || true)\n" +
		"elif [ -x /sbin/ldconfig ]; then\n" +
		"  libicu=$(/sbin/ldconfig -p 2>/dev/null | grep -E 'libicuuc\\.so' | head -n 1 || true)\n" +
		"elif [ -x /usr/sbin/ldconfig ]; then\n" +
		"  libicu=$(/usr/sbin/ldconfig -p 2>/dev/null | grep -E 'libicuuc\\.so' | head -n 1 || true)\n" +
		"fi\n" +
		"if [ -z \"$libicu\" ]; then\n" +
		"  for d in /lib /usr/lib /usr/local/lib /lib/x86_64-linux-gnu /usr/lib/x86_64-linux-gnu /lib/aarch64-linux-gnu /usr/lib/aarch64-linux-gnu /lib64 /usr/lib64; do\n" +
		"    for f in \"$d\"/libicuuc.so*; do\n" +
		"      if [ -e \"$f\" ]; then libicu=\"$f\"; break 2; fi\n" +
		"    done\n" +
		"  done\n" +
		"fi\n" +
		"printf 'CC_PROBE_LIBICU=%s\\n' \"$libicu\"\n" +
		"if command -v sha256sum >/dev/null 2>&1; then echo 'CC_PROBE_HASH=sha256sum'; elif command -v shasum >/dev/null 2>&1; then echo 'CC_PROBE_HASH=shasum'; else echo 'CC_PROBE_HASH=none'; fi\n" +
		"if command -v bwrap >/dev/null 2>&1; then echo 'CC_PROBE_BWRAP=1'; else echo 'CC_PROBE_BWRAP=0'; fi";

	/// <summary>Human-readable summary for SSH connection logs.</summary>
	public string FormatSummary()
	{
		if (IsRemoteWindows)
			return "Windows remote host (unsupported for SSH deployment)";

		var crypto = OsName.Equals("Darwin", StringComparison.OrdinalIgnoreCase)
			? "AppleCrypto/SecureTransport"
			: !string.IsNullOrWhiteSpace(OpenSslRawVersion)
				? OpenSslRawVersion
				: HasLibSsl ? "libssl present (openssl CLI absent)" : "missing libssl";
		var pq = SupportsMlDsa65 switch
		{
			true => "ML-DSA-65 ready",
			false => "ECDSA P-384 fallback",
			null => "ECDSA P-384 default (pending Server.Grpc probe)",
		};
		return $"{OsName}/{Architecture} ({DetectedRid}), libc={LibcKind}, crypto={crypto}, {pq}, gzip={(HasGzip ? "yes" : "no")}, zstd={(HasZstd ? "yes" : "no")}, tar={(HasTar ? "yes" : "no")}, icu={(HasLibIcu ? "yes" : "no")}, bwrap={(HasBwrap ? "yes" : "no")}";
	}

	/// <summary>
	/// Throws <see cref="PlatformNotSupportedException"/> with an actionable message if the remote host
	/// cannot run <c>Server.Grpc</c> or TLS 1.3 mTLS.
	/// </summary>
	public void EnsureSupported(string? targetPlatformOverride = null)
	{
		if (!string.IsNullOrWhiteSpace(targetPlatformOverride)
			&& (targetPlatformOverride.StartsWith("win", StringComparison.OrdinalIgnoreCase)
				|| targetPlatformOverride.StartsWith("osx", StringComparison.OrdinalIgnoreCase)))
		{
			throw new PlatformNotSupportedException(
				$"Target platform '{targetPlatformOverride}' is not supported: remote SSH deployment targets Linux (linux-x64 / linux-arm64, glibc, OpenSSL 1.1.1+) hosts only.");
		}

		if (!string.IsNullOrEmpty(UnsupportedReason))
			throw new PlatformNotSupportedException(UnsupportedReason);

		if (!SupportsTls13)
		{
			throw new PlatformNotSupportedException(
				"Remote host does not support TLS 1.3 (requires OpenSSL 1.1.1+ such as Ubuntu 22.04+, Debian 12+, or Debian 13 Trixie).");
		}
	}

	/// <summary>
	/// Probes remote host OS, architecture, libc, OpenSSL/libssl, and helper tools in a single SSH round-trip.
	/// </summary>
	public static RemoteHostCapabilities ProbeOverSsh(SshClient sshClient)
	{
		ArgumentNullException.ThrowIfNull(sshClient);

		var probeCmdText = $"/bin/sh -c {SingleQuote(PosixProbeScript)}";
		var probeCmd = sshClient.RunCommand(probeCmdText);
		if (probeCmd.ExitStatus == 0 && probeCmd.Result.Contains("CC_PROBE_OS=", StringComparison.Ordinal))
			return ParseShellProbeOutput(probeCmd.Result);

		// Fall back to checking if the target is a Windows SSH host so we can surface a clear message.
		try
		{
			var winCmd = sshClient.RunCommand("cmd.exe /c echo %PROCESSOR_ARCHITECTURE%");
			if (winCmd.ExitStatus == 0 && !string.IsNullOrWhiteSpace(winCmd.Result))
			{
				return new RemoteHostCapabilities(
					DetectedRid: "win-x64",
					OsName: "Windows",
					Architecture: winCmd.Result.Trim(),
					HomeDirectory: "/",
					OpenSslRawVersion: string.Empty,
					OpenSslVersion: null,
					IsLibreSsl: false,
					HasLibSsl: false,
					LibcKind: "windows",
					HasGzip: false,
					HashTool: null,
					HasBwrap: false,
					SupportsTls13: false,
					SupportsMlDsa65: false,
					IsRemoteWindows: true,
					UnsupportedReason: "Remote Windows SSH servers are not supported; remote SSH deployment targets Linux (x64/arm64, glibc, OpenSSL 1.1.1+) hosts.");
			}
		}
		catch
		{
		}

		var stderr = probeCmd.Error?.Trim();
		throw new PlatformNotSupportedException(
			string.IsNullOrWhiteSpace(stderr)
				? "Unable to probe remote host capabilities over SSH (/bin/sh probe failed)."
				: $"Unable to probe remote host capabilities over SSH: {stderr}");
	}

	/// <summary>
	/// Queries the deployed <c>Server.Grpc</c> binary with <c>--check-capabilities</c> so the client
	/// learns the exact .NET cryptography capabilities (<c>MLDsa.IsSupported</c>) of the remote host
	/// before generating certificates.
	/// </summary>
	public static bool TryProbeServerCapabilities(
		SshClient sshClient,
		string remoteBinaryPath,
		out RemoteServerRuntimeCapabilities? capabilities,
		bool invariantGlobalization = false) =>
		TryProbeServerCapabilities(sshClient, remoteBinaryPath, out capabilities, out _, out _, invariantGlobalization);

	/// <summary>
	/// Queries the deployed <c>Server.Grpc</c> binary with <c>--check-capabilities</c>, surfacing
	/// the process exit status and stderr/stdout when the probe exits non-zero.
	/// </summary>
	public static bool TryProbeServerCapabilities(
		SshClient sshClient,
		string remoteBinaryPath,
		out RemoteServerRuntimeCapabilities? capabilities,
		out int? exitStatus,
		out string? errorOutput,
		bool invariantGlobalization = false)
	{
		capabilities = null;
		exitStatus = null;
		errorOutput = null;
		ArgumentNullException.ThrowIfNull(sshClient);
		ArgumentException.ThrowIfNullOrWhiteSpace(remoteBinaryPath);

		try
		{
			var cmd = sshClient.RunCommand(BuildServerCapabilitiesCommand(remoteBinaryPath, invariantGlobalization));
			exitStatus = cmd.ExitStatus;
			if (cmd.ExitStatus != 0)
			{
				var stderr = cmd.Error?.Trim();
				var stdout = cmd.Result?.Trim();
				errorOutput = !string.IsNullOrWhiteSpace(stderr)
					? stderr
					: string.IsNullOrWhiteSpace(stdout) ? null : stdout;
				return false;
			}

			return TryParseServerCapabilitiesOutput(cmd.Result, out capabilities);
		}
		catch (Exception ex)
		{
			errorOutput = ex.Message;
			return false;
		}
	}

	internal static string BuildServerCapabilitiesCommand(string remoteBinaryPath, bool invariantGlobalization = false)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(remoteBinaryPath);
		var envPrefix = invariantGlobalization ? "export DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1; " : string.Empty;
		var script = $"{envPrefix}\"$1\" --check-capabilities";
		return $"/bin/sh -c {SingleQuote(script)} _ {SingleQuote(remoteBinaryPath)}";
	}

	internal static Exception? CreateCapabilityProbeFailure(int? exitStatus, string? errorOutput, string rid)
	{
		if (exitStatus is null or 0)
			return null;

		var detail = string.IsNullOrWhiteSpace(errorOutput)
			? $"exit status {exitStatus}"
			: errorOutput.Trim();
		if (exitStatus == Security.RuntimeCapabilities.UnsupportedEnvironmentExitCode)
		{
			return new PlatformNotSupportedException(
				$"Remote Server.Grpc ({rid}) reported an unsupported runtime environment: {detail}");
		}

		return new PlatformNotSupportedException(
			$"Remote Server.Grpc ({rid}) failed its capability check (exit status {exitStatus}): {detail}. " +
			"Ensure the target platform matches the remote host architecture and required runtime libraries (e.g., glibc / OpenSSL 1.1.1+ on Linux).");
	}

	/// <summary>Parses tagged <c>CC_PROBE_*</c> lines from the single-shot POSIX shell probe.</summary>
	public static RemoteHostCapabilities ParseShellProbeOutput(string stdout)
	{
		var fields = new Dictionary<string, string>(StringComparer.Ordinal);
		if (!string.IsNullOrEmpty(stdout))
		{
			var lines = stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
			foreach (var rawLine in lines)
			{
				var idx = rawLine.IndexOf("CC_PROBE_", StringComparison.Ordinal);
				if (idx < 0)
					continue;

				var line = rawLine[idx..];
				var eq = line.IndexOf('=');
				if (eq <= 0)
					continue;

				var key = line[..eq].Trim();
				var value = line[(eq + 1)..].Trim();
				fields[key] = value;
			}
		}

		var osName = fields.GetValueOrDefault("CC_PROBE_OS", "unknown");
		var arch = fields.GetValueOrDefault("CC_PROBE_ARCH", "unknown");
		var home = fields.GetValueOrDefault("CC_PROBE_HOME", "/");
		if (string.IsNullOrWhiteSpace(home))
			home = "/";

		var openSslRaw = fields.GetValueOrDefault("CC_PROBE_OPENSSL", string.Empty);
		var libSsl = fields.GetValueOrDefault("CC_PROBE_LIBSSL", string.Empty);
		var lddLine = fields.GetValueOrDefault("CC_PROBE_LDD", string.Empty);
		var hasGzip = fields.GetValueOrDefault("CC_PROBE_GZIP") == "1";
		var hasZstd = fields.GetValueOrDefault("CC_PROBE_ZSTD") == "1";
		var hasTar = fields.GetValueOrDefault("CC_PROBE_TAR") == "1";
		var hasLibIcu = !string.IsNullOrWhiteSpace(fields.GetValueOrDefault("CC_PROBE_LIBICU", string.Empty));
		var hashToolRaw = fields.GetValueOrDefault("CC_PROBE_HASH", "none");
		string? hashTool = hashToolRaw is "sha256sum" or "shasum" ? hashToolRaw : null;
		var hasBwrap = fields.GetValueOrDefault("CC_PROBE_BWRAP") == "1";
		var hasLibSsl = !string.IsNullOrWhiteSpace(libSsl);

		var libcKind = "unknown";
		if (osName.Equals("Darwin", StringComparison.OrdinalIgnoreCase))
			libcKind = "libSystem";
		else if (lddLine.Contains("musl", StringComparison.OrdinalIgnoreCase))
			libcKind = "musl";
		else if (lddLine.Contains("glibc", StringComparison.OrdinalIgnoreCase)
			|| lddLine.Contains("GNU libc", StringComparison.OrdinalIgnoreCase)
			|| lddLine.Contains("GNU C Library", StringComparison.OrdinalIgnoreCase))
			libcKind = "glibc";

		TryParseOpenSslVersion(openSslRaw, out var openSslVersion, out var isLibreSsl);

		var unsupportedReasons = new List<string>();
		var detectedRid = ResolveRid(osName, arch, unsupportedReasons);

		if (osName.Equals("Linux", StringComparison.OrdinalIgnoreCase) && libcKind == "musl")
		{
			unsupportedReasons.Add(
				"Remote Linux host uses musl libc (e.g., Alpine Linux), which is not supported by CrabCommander's glibc Server.Grpc build (requires a glibc distribution such as Ubuntu 22.04+, Debian 12+, or Debian 13 Trixie).");
		}

		bool supportsTls13;
		bool? supportsMlDsa65;

		if (osName.Equals("Darwin", StringComparison.OrdinalIgnoreCase))
		{
			// .NET server-side SslStream on macOS (SecureTransport) does not support TLS 1.3.
			supportsTls13 = false;
			supportsMlDsa65 = false;
			unsupportedReasons.Add(
				"Remote macOS SSH servers are not supported (.NET server-side SslStream on macOS does not support TLS 1.3); remote SSH deployment targets Linux (linux-x64 / linux-arm64, glibc, OpenSSL 1.1.1+) hosts.");
		}
		else if (isLibreSsl && openSslVersion is not null)
		{
			supportsTls13 = openSslVersion >= MinimumLibreSslTls13Version;
			supportsMlDsa65 = false;
			if (!supportsTls13)
			{
				unsupportedReasons.Add(
					$"Remote host has {openSslRaw}, which is too old for TLS 1.3 mTLS (requires OpenSSL 1.1.1+ or LibreSSL 3.2+).");
			}
		}
		else if (openSslVersion is not null)
		{
			supportsTls13 = openSslVersion >= MinimumOpenSslTls13Version;
			supportsMlDsa65 = openSslVersion >= MinimumOpenSslMlDsaVersion;
			if (!supportsTls13)
			{
				unsupportedReasons.Add(
					$"Remote host has {openSslRaw}, which is too old for TLS 1.3 mTLS (requires OpenSSL 1.1.1+ such as Ubuntu 22.04+, Debian 12+, or Debian 13 Trixie; OpenSSL 3.5+ enables post-quantum ML-DSA-65).");
			}
		}
		else if (hasLibSsl)
		{
			// libssl.so.3 or libssl.so.1.1 is present even without the openssl CLI tool.
			supportsTls13 = true;
			supportsMlDsa65 = null;
		}
		else if (osName.Equals("Linux", StringComparison.OrdinalIgnoreCase))
		{
			supportsTls13 = false;
			supportsMlDsa65 = false;
			unsupportedReasons.Add(
				"Remote Linux host is missing OpenSSL (libssl3 / libssl1.1), which is required for TLS 1.3 mTLS (e.g., Ubuntu 22.04+, Debian 12+, or Debian 13 Trixie).");
		}
		else
		{
			supportsTls13 = false;
			supportsMlDsa65 = false;
		}

		return new RemoteHostCapabilities(
			DetectedRid: detectedRid,
			OsName: osName,
			Architecture: arch,
			HomeDirectory: home,
			OpenSslRawVersion: openSslRaw,
			OpenSslVersion: openSslVersion,
			IsLibreSsl: isLibreSsl,
			HasLibSsl: hasLibSsl,
			LibcKind: libcKind,
			HasGzip: hasGzip,
			HashTool: hashTool,
			HasBwrap: hasBwrap,
			SupportsTls13: supportsTls13,
			SupportsMlDsa65: supportsMlDsa65,
			IsRemoteWindows: false,
			UnsupportedReason: unsupportedReasons.Count > 0 ? string.Join(" ", unsupportedReasons) : null,
			HasTar: hasTar,
			HasLibIcu: hasLibIcu,
			HasZstd: hasZstd);
	}

	/// <summary>Parses <c>Server.Grpc --check-capabilities</c> output.</summary>
	public static bool TryParseServerCapabilitiesOutput(
		string stdout,
		out RemoteServerRuntimeCapabilities? capabilities)
	{
		capabilities = null;
		if (string.IsNullOrWhiteSpace(stdout))
			return false;

		var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		foreach (var rawLine in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
		{
			var eq = rawLine.IndexOf('=');
			if (eq <= 0)
				continue;

			map[rawLine[..eq].Trim()] = rawLine[(eq + 1)..].Trim();
		}

		if (!TryParseBool(map.GetValueOrDefault("mldsa65"), out var mldsa65)
			|| !TryParseBool(map.GetValueOrDefault("ecdsap384"), out var ecdsaP384)
			|| !TryParseBool(map.GetValueOrDefault("tls13"), out var tls13))
		{
			return false;
		}

		TryParseBool(map.GetValueOrDefault("cipher_policy"), out var cipherPolicy);
		capabilities = new RemoteServerRuntimeCapabilities(
			SupportsMlDsa65: mldsa65,
			SupportsEcdsaP384: ecdsaP384,
			SupportsTls13: tls13,
			SupportsCustomCipherSuitesPolicy: cipherPolicy,
			RuntimeIdentifier: map.GetValueOrDefault("rid"),
			OsDescription: map.GetValueOrDefault("os"));
		return true;
	}

	/// <summary>Parses <c>openssl version</c> output such as <c>OpenSSL 3.0.2 15 Mar 2022</c> or <c>OpenSSL 1.1.1f</c>.</summary>
	public static bool TryParseOpenSslVersion(string? raw, out Version? version, out bool isLibreSsl)
	{
		version = null;
		isLibreSsl = false;
		if (string.IsNullOrWhiteSpace(raw))
			return false;

		var parts = raw.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
		if (parts.Length < 2)
			return false;

		if (parts[0].Equals("LibreSSL", StringComparison.OrdinalIgnoreCase))
			isLibreSsl = true;
		else if (!parts[0].Equals("OpenSSL", StringComparison.OrdinalIgnoreCase))
			return false;

		var verToken = parts[1];
		var dashIdx = verToken.IndexOf('-');
		if (dashIdx >= 0)
			verToken = verToken[..dashIdx];

		var sb = new StringBuilder(verToken.Length);
		foreach (var ch in verToken)
		{
			if (char.IsAsciiDigit(ch) || ch == '.')
				sb.Append(ch);
			else
				break;
		}

		var numericPart = sb.ToString().TrimEnd('.');
		return Version.TryParse(numericPart, out version);
	}

	private static string ResolveRid(string osName, string arch, List<string> unsupportedReasons)
	{
		if (osName.Equals("Linux", StringComparison.OrdinalIgnoreCase))
		{
			if (arch.Equals("x86_64", StringComparison.OrdinalIgnoreCase)
				|| arch.Equals("amd64", StringComparison.OrdinalIgnoreCase))
				return "linux-x64";

			if (arch.Equals("aarch64", StringComparison.OrdinalIgnoreCase)
				|| arch.Equals("arm64", StringComparison.OrdinalIgnoreCase))
				return "linux-arm64";

			unsupportedReasons.Add(
				$"Remote Linux architecture '{arch}' is not supported (supported targets: x86_64/linux-x64 and aarch64/linux-arm64).");
			return "linux-x64";
		}

		if (osName.Equals("Darwin", StringComparison.OrdinalIgnoreCase))
		{
			if (arch.Equals("arm64", StringComparison.OrdinalIgnoreCase)
				|| arch.Equals("aarch64", StringComparison.OrdinalIgnoreCase))
				return "osx-arm64";

			if (arch.Equals("x86_64", StringComparison.OrdinalIgnoreCase)
				|| arch.Equals("amd64", StringComparison.OrdinalIgnoreCase))
				return "osx-x64";

			unsupportedReasons.Add(
				$"Remote macOS architecture '{arch}' is not supported (supported targets: arm64/osx-arm64 and x86_64/osx-x64).");
			return "osx-x64";
		}

		unsupportedReasons.Add(
			$"Remote operating system '{osName}' ({arch}) is not supported; remote SSH deployment targets Linux (x64/arm64, glibc, OpenSSL 1.1.1+) hosts.");
		return "linux-x64";
	}

	private static bool TryParseBool(string? text, out bool value)
	{
		if (string.Equals(text, "true", StringComparison.OrdinalIgnoreCase) || text == "1")
		{
			value = true;
			return true;
		}
		if (string.Equals(text, "false", StringComparison.OrdinalIgnoreCase) || text == "0")
		{
			value = false;
			return true;
		}
		value = false;
		return false;
	}

	private static string SingleQuote(string script) => $"'{script.Replace("'", "'\\''")}'";
}
