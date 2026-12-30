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
using Renci.SshNet;
using Renci.SshNet.Common;

namespace CrabCommander.Common.Security;

/// <summary>
/// Verifies an SSH/SFTP server's host key before credentials or mTLS material are sent.
/// </summary>
public interface ISshHostKeyVerifier
{
	void ConfigureConnection(ConnectionInfo connectionInfo, string host, int port);

	void VerifyHostKey(string host, int port, string resolvedIp, HostKeyEventArgs e);

	Exception? TakeRejectionException();
}

/// <summary>
/// Hybrid SSH host-key verifier: checks both <see cref="TrustedHostKeyStore"/> (<c>settings.db</c>)
/// and read-only <see cref="KnownHostsReader"/> (<c>~/.ssh/known_hosts</c>). Rejects mismatches and
/// revoked keys outright, and raises <see cref="SshHostKeyUnknownException"/> for unknown hosts.
/// </summary>
public sealed class CompositeSshHostKeyVerifier : ISshHostKeyVerifier
{
	private readonly static ILogger Logger = LoggerFactory.CreateLogger();

	private readonly TrustedHostKeyStore _store;
	private readonly KnownHostsReader _knownHostsReader;
	private Exception? _rejectionException;

	public CompositeSshHostKeyVerifier(TrustedHostKeyStore store, KnownHostsReader knownHostsReader)
	{
		_store = store ?? throw new ArgumentNullException(nameof(store));
		_knownHostsReader = knownHostsReader ?? throw new ArgumentNullException(nameof(knownHostsReader));
	}

	public static CompositeSshHostKeyVerifier CreateDefault() =>
		new(new TrustedHostKeyStore(), new KnownHostsReader());

	public void ConfigureConnection(ConnectionInfo connectionInfo, string host, int port)
	{
		ArgumentNullException.ThrowIfNull(connectionInfo);
		var pinnedTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		var appEntries = _store.GetForHost(host, port);
		foreach (var entry in appEntries)
		{
			pinnedTypes.Add(entry.KeyType);
		}

		var knownHosts = _knownHostsReader.Lookup(host, port);
		foreach (var entry in knownHosts.MatchingEntries)
		{
			pinnedTypes.Add(entry.KeyType);
		}

		SshHostKeyValidator.RestrictHostKeyAlgorithms(connectionInfo, pinnedTypes);
	}

	public void VerifyHostKey(string host, int port, string resolvedIp, HostKeyEventArgs e)
	{
		ArgumentNullException.ThrowIfNull(e);
		_rejectionException = null;

		try
		{
			var appEntries = _store.GetForHost(host, port);
			var knownHostsResult = _knownHostsReader.Lookup(host, port, resolvedIp);
			var result = SshHostKeyValidator.Evaluate(e.HostKeyName, e.HostKey, appEntries, knownHostsResult);

			switch (result.Verdict)
			{
				case HostKeyVerdict.Match:
					e.CanTrust = true;
					if (result.MatchedInAppSettings)
					{
						try
						{
							_store.TouchLastVerified(host, port, result.PresentedKeyType);
						}
						catch (Exception touchEx)
						{
							Logger.Warn($"Could not update LastVerifiedUtc for {host}:{port}: {touchEx.Message}");
						}
					}
					return;

				case HostKeyVerdict.Revoked:
				case HostKeyVerdict.Mismatch:
					e.CanTrust = false;
					_rejectionException = new SshHostKeyMismatchException(
						host,
						port,
						resolvedIp,
						result.PresentedKeyType,
						result.PresentedFingerprintSha256,
						result.ExpectedSummary,
						result.MismatchSource,
						result.KnownHostsPath,
						isRevoked: result.Verdict == HostKeyVerdict.Revoked);
					return;

				case HostKeyVerdict.Unknown:
				default:
					e.CanTrust = false;
					_rejectionException = new SshHostKeyUnknownException(
						host,
						port,
						resolvedIp,
						result.PresentedKeyType,
						e.HostKey.ToArray(),
						result.PresentedFingerprintSha256);
					return;
			}
		}
		catch (Exception ex)
		{
			// Fail closed on any store/validation failure.
			e.CanTrust = false;
			_rejectionException = ex;
		}
	}

	public Exception? TakeRejectionException()
	{
		var ex = _rejectionException;
		_rejectionException = null;
		return ex;
	}
}

/// <summary>
/// Pins the single SSH host key accepted by the primary <see cref="SshClient"/> connection so all
/// secondary <see cref="SftpClient"/> handshakes in the same deployment session verify against the
/// exact same peer key.
/// </summary>
public sealed class SessionPinnedHostKeyVerifier : ISshHostKeyVerifier
{
	private readonly string _expectedKeyType;
	private readonly byte[] _expectedKeyBlob;
	private readonly string _expectedFingerprint;
	private Exception? _rejectionException;

	public SessionPinnedHostKeyVerifier(string expectedKeyType, byte[] expectedKeyBlob)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(expectedKeyType);
		ArgumentNullException.ThrowIfNull(expectedKeyBlob);

		_expectedKeyType = SshHostKeyValidator.NormalizeKeyType(expectedKeyType);
		_expectedKeyBlob = expectedKeyBlob.ToArray();
		_expectedFingerprint = SshHostKeyValidator.FormatSha256Fingerprint(_expectedKeyBlob);
	}

	public void ConfigureConnection(ConnectionInfo connectionInfo, string host, int port) =>
		SshHostKeyValidator.RestrictHostKeyAlgorithms(connectionInfo, [_expectedKeyType]);

	public void VerifyHostKey(string host, int port, string resolvedIp, HostKeyEventArgs e)
	{
		ArgumentNullException.ThrowIfNull(e);
		_rejectionException = null;

		var presentedType = SshHostKeyValidator.NormalizeKeyType(e.HostKeyName);
		var presentedFingerprint = SshHostKeyValidator.FormatSha256Fingerprint(e.HostKey);
		if (string.Equals(presentedType, _expectedKeyType, StringComparison.Ordinal)
			&& SshHostKeyValidator.KeyBlobsEqual(e.HostKey, _expectedKeyBlob))
		{
			e.CanTrust = true;
			return;
		}

		e.CanTrust = false;
		_rejectionException = new SshHostKeyMismatchException(
			host,
			port,
			resolvedIp,
			presentedType,
			presentedFingerprint,
			$"{_expectedKeyType} {_expectedFingerprint} (active SSH session)",
			HostKeyMismatchSource.AppSettings,
			knownHostsPath: null,
			isRevoked: false);
	}

	public Exception? TakeRejectionException()
	{
		var ex = _rejectionException;
		_rejectionException = null;
		return ex;
	}
}
