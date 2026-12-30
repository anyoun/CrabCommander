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

namespace CrabCommander.Common.Security;

/// <summary>
/// Thrown when connecting to an SSH server whose host key is not yet in CrabCommander's trusted
/// hosts store or <c>known_hosts</c> (<c>StrictHostKeyChecking=ask</c>).
/// </summary>
public sealed class SshHostKeyUnknownException : Exception
{
	public SshHostKeyUnknownException(
		string host,
		int port,
		string resolvedIp,
		string keyType,
		byte[] publicKeyBlob,
		string fingerprintSha256)
		: base($"The authenticity of host '{host}:{port}' ({resolvedIp}) cannot be established. {keyType} key fingerprint is {fingerprintSha256}.")
	{
		Host = host;
		Port = port;
		ResolvedIp = resolvedIp;
		KeyType = keyType;
		PublicKeyBlob = publicKeyBlob;
		FingerprintSha256 = fingerprintSha256;
	}

	public string Host { get; }

	public int Port { get; }

	public string ResolvedIp { get; }

	public string KeyType { get; }

	public byte[] PublicKeyBlob { get; }

	public string FingerprintSha256 { get; }

	public string PublicKeyBase64 => Convert.ToBase64String(PublicKeyBlob);
}

/// <summary>
/// Thrown when an SSH server presents a host key that differs from a pinned key or is marked
/// <c>@revoked</c>. Always a hard refusal.
/// </summary>
public sealed class SshHostKeyMismatchException : Exception
{
	public SshHostKeyMismatchException(
		string host,
		int port,
		string resolvedIp,
		string presentedKeyType,
		string presentedFingerprintSha256,
		string expectedSummary,
		HostKeyMismatchSource mismatchSource,
		string? knownHostsPath,
		bool isRevoked)
		: base(BuildMessage(host, port, resolvedIp, presentedKeyType, presentedFingerprintSha256, expectedSummary, isRevoked))
	{
		Host = host;
		Port = port;
		ResolvedIp = resolvedIp;
		PresentedKeyType = presentedKeyType;
		PresentedFingerprintSha256 = presentedFingerprintSha256;
		ExpectedSummary = expectedSummary;
		MismatchSource = mismatchSource;
		KnownHostsPath = knownHostsPath;
		IsRevoked = isRevoked;
	}

	public string Host { get; }

	public int Port { get; }

	public string ResolvedIp { get; }

	public string PresentedKeyType { get; }

	public string PresentedFingerprintSha256 { get; }

	public string ExpectedSummary { get; }

	public HostKeyMismatchSource MismatchSource { get; }

	public string? KnownHostsPath { get; }

	public bool IsRevoked { get; }

	private static string BuildMessage(
		string host,
		int port,
		string resolvedIp,
		string presentedKeyType,
		string presentedFingerprintSha256,
		string expectedSummary,
		bool isRevoked)
	{
		if (isRevoked)
		{
			return $"REMOTE HOST IDENTIFICATION REVOKED for '{host}:{port}' ({resolvedIp})! "
				+ $"Presented {presentedKeyType} key {presentedFingerprintSha256} is marked {expectedSummary}.";
		}

		return $"WARNING: REMOTE HOST IDENTIFICATION HAS CHANGED for '{host}:{port}' ({resolvedIp})! "
			+ $"Presented {presentedKeyType} key fingerprint is {presentedFingerprintSha256}, "
			+ $"but expected: {expectedSummary}.";
	}
}
