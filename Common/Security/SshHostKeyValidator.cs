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
using System.Linq;
using System.Security.Cryptography;
using CrabCommander.Common.Settings;
using Renci.SshNet;

namespace CrabCommander.Common.Security;

public enum HostKeyVerdict
{
	Match,
	Unknown,
	Mismatch,
	Revoked,
}

public enum HostKeyMismatchSource
{
	None,
	AppSettings,
	KnownHosts,
	Both,
}

public sealed record HostKeyVerificationResult(
	HostKeyVerdict Verdict,
	HostKeyMismatchSource MismatchSource,
	string PresentedKeyType,
	string PresentedFingerprintSha256,
	string ExpectedSummary,
	string? KnownHostsPath,
	bool MatchedInAppSettings);

/// <summary>
/// Pure SSH host-key verification policy, fingerprint formatting, and algorithm-downgrade protection.
/// </summary>
public static class SshHostKeyValidator
{
	public static string FormatSha256Fingerprint(byte[] keyBlob)
	{
		ArgumentNullException.ThrowIfNull(keyBlob);
		var hash = SHA256.HashData(keyBlob);
		return "SHA256:" + Convert.ToBase64String(hash).TrimEnd('=');
	}

	/// <summary>
	/// Normalizes RSA SHA-2 signature algorithm names (<c>rsa-sha2-256</c>, <c>rsa-sha2-512</c>) to
	/// the <c>ssh-rsa</c> wire key family used in <c>known_hosts</c> and <c>settings.db</c>.
	/// </summary>
	public static string NormalizeKeyType(string keyType)
	{
		if (string.IsNullOrWhiteSpace(keyType))
			return string.Empty;

		var trimmed = keyType.Trim().ToLowerInvariant();
		return trimmed is "rsa-sha2-256" or "rsa-sha2-512" ? "ssh-rsa" : trimmed;
	}

	public static HostKeyVerificationResult Evaluate(
		string presentedKeyType,
		byte[] presentedKeyBlob,
		IReadOnlyList<TrustedSshHostKeyEntry> appEntries,
		KnownHostsLookupResult knownHostsResult)
	{
		ArgumentNullException.ThrowIfNull(presentedKeyBlob);
		ArgumentNullException.ThrowIfNull(appEntries);
		ArgumentNullException.ThrowIfNull(knownHostsResult);

		var normalizedType = NormalizeKeyType(presentedKeyType);
		var presentedFingerprint = FormatSha256Fingerprint(presentedKeyBlob);

		foreach (var revoked in knownHostsResult.RevokedEntries)
		{
			if (KeyBlobsEqual(revoked.PublicKeyBlob, presentedKeyBlob))
			{
				return new HostKeyVerificationResult(
					HostKeyVerdict.Revoked,
					HostKeyMismatchSource.KnownHosts,
					normalizedType,
					presentedFingerprint,
					$"revoked in {revoked.SourcePath}:{revoked.LineNumber}",
					revoked.SourcePath,
					MatchedInAppSettings: false);
			}
		}

		var appMatched = false;
		var appMismatched = false;
		var expectedSummaries = new List<string>();
		if (appEntries.Count > 0)
		{
			foreach (var entry in appEntries)
			{
				byte[]? storedBlob;
				try
				{
					storedBlob = Convert.FromBase64String(entry.PublicKeyBase64);
				}
				catch (FormatException)
				{
					storedBlob = null;
				}

				if (storedBlob is not null
					&& string.Equals(NormalizeKeyType(entry.KeyType), normalizedType, StringComparison.Ordinal)
					&& KeyBlobsEqual(storedBlob, presentedKeyBlob))
				{
					appMatched = true;
				}
				else
				{
					expectedSummaries.Add($"{entry.KeyType} {entry.FingerprintSha256} (CrabCommander trusted hosts)");
				}
			}

			// Algorithm-downgrade protection: if this host:port already has pinned key(s) in
			// CrabCommander's store and none of them matched the presented (keyType, blob),
			// treat it as a hard Mismatch rather than an Unknown prompt.
			if (!appMatched)
				appMismatched = true;
		}

		var knownHostsMatched = false;
		var knownHostsMismatched = false;
		string? mismatchKnownHostsPath = null;
		if (knownHostsResult.MatchingEntries.Count > 0)
		{
			foreach (var entry in knownHostsResult.MatchingEntries)
			{
				if (string.Equals(NormalizeKeyType(entry.KeyType), normalizedType, StringComparison.Ordinal)
					&& KeyBlobsEqual(entry.PublicKeyBlob, presentedKeyBlob))
				{
					knownHostsMatched = true;
				}
				else
				{
					mismatchKnownHostsPath ??= entry.SourcePath;
					expectedSummaries.Add($"{entry.KeyType} {entry.FingerprintSha256} ({entry.SourcePath}:{entry.LineNumber})");
				}
			}

			if (!knownHostsMatched)
				knownHostsMismatched = true;
		}

		if (appMismatched || knownHostsMismatched)
		{
			var source = (appMismatched, knownHostsMismatched) switch
			{
				(true, true) => HostKeyMismatchSource.Both,
				(true, false) => HostKeyMismatchSource.AppSettings,
				(false, true) => HostKeyMismatchSource.KnownHosts,
				_ => HostKeyMismatchSource.None,
			};

			return new HostKeyVerificationResult(
				HostKeyVerdict.Mismatch,
				source,
				normalizedType,
				presentedFingerprint,
				string.Join("; ", expectedSummaries.Distinct(StringComparer.Ordinal)),
				mismatchKnownHostsPath,
				MatchedInAppSettings: appMatched);
		}

		if (appMatched || knownHostsMatched)
		{
			return new HostKeyVerificationResult(
				HostKeyVerdict.Match,
				HostKeyMismatchSource.None,
				normalizedType,
				presentedFingerprint,
				string.Empty,
				null,
				MatchedInAppSettings: appMatched);
		}

		return new HostKeyVerificationResult(
			HostKeyVerdict.Unknown,
			HostKeyMismatchSource.None,
			normalizedType,
			presentedFingerprint,
			string.Empty,
			null,
			MatchedInAppSettings: false);
	}

	/// <summary>
	/// Restricts <see cref="ConnectionInfo.HostKeyAlgorithms"/> to algorithms already pinned for the
	/// target host so a MITM cannot force a weaker/unpinned algorithm to bypass an existing pin.
	/// </summary>
	public static void RestrictHostKeyAlgorithms(ConnectionInfo connectionInfo, IReadOnlyCollection<string> pinnedKeyTypes)
	{
		ArgumentNullException.ThrowIfNull(connectionInfo);
		ArgumentNullException.ThrowIfNull(pinnedKeyTypes);

		if (pinnedKeyTypes.Count == 0 || connectionInfo.HostKeyAlgorithms.Count == 0)
			return;

		var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var keyType in pinnedKeyTypes)
		{
			var normalized = NormalizeKeyType(keyType);
			if (normalized == "ssh-rsa")
			{
				allowed.Add("rsa-sha2-512");
				allowed.Add("rsa-sha2-256");
				allowed.Add("ssh-rsa");
			}
			else if (!string.IsNullOrEmpty(normalized))
			{
				allowed.Add(normalized);
			}
		}

		var matchingKeys = connectionInfo.HostKeyAlgorithms.Keys
			.Where(allowed.Contains)
			.ToList();
		if (matchingKeys.Count == 0)
			return;

		var keysToRemove = connectionInfo.HostKeyAlgorithms.Keys
			.Where(k => !allowed.Contains(k))
			.ToList();
		foreach (var key in keysToRemove)
		{
			connectionInfo.HostKeyAlgorithms.Remove(key);
		}
	}

	internal static bool KeyBlobsEqual(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right) =>
		left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
}
