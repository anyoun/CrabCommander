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
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace CrabCommander.Common.Security;

/// <summary>
/// Read-only reader for OpenSSH <c>known_hosts</c> files.
///
/// CrabCommander never writes to or modifies the user's <c>known_hosts</c> files; instead it reads
/// them so hosts already trusted by <c>ssh</c> work out of the box (and <c>@revoked</c> / changed
/// keys are still refused), while newly trusted keys are persisted in <c>settings.db</c>.
/// </summary>
public sealed class KnownHostsReader
{
	private readonly static ILogger Logger = LoggerFactory.CreateLogger();

	private readonly IReadOnlyList<string> _paths;

	public KnownHostsReader() : this(GetDefaultPaths()) { }

	public KnownHostsReader(IEnumerable<string> paths)
	{
		ArgumentNullException.ThrowIfNull(paths);
		var list = new List<string>();
		foreach (var path in paths)
		{
			if (!string.IsNullOrWhiteSpace(path))
				list.Add(path);
		}
		_paths = list;
	}

	public IReadOnlyList<string> Paths => _paths;

	public static IReadOnlyList<string> GetDefaultPaths()
	{
		var paths = new List<string>();
		var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		if (!string.IsNullOrWhiteSpace(home))
		{
			paths.Add(Path.Combine(home, ".ssh", "known_hosts"));
		}

		if (!OperatingSystem.IsWindows())
		{
			paths.Add("/etc/ssh/ssh_known_hosts");
		}

		return paths;
	}

	public KnownHostsLookupResult Lookup(string host, int port, string? resolvedIp = null)
	{
		var normalizedHost = TrustedHostKeyStore.NormalizeHost(host);
		var normalizedIp = string.IsNullOrWhiteSpace(resolvedIp)
			? null
			: TrustedHostKeyStore.NormalizeHost(resolvedIp);

		var matching = new List<KnownHostKeyRecord>();
		var revoked = new List<KnownHostKeyRecord>();
		var existingPaths = new List<string>();

		foreach (var path in _paths)
		{
			if (!File.Exists(path))
				continue;

			existingPaths.Add(path);
			ReadFile(path, normalizedHost, port, normalizedIp, matching, revoked);
		}

		return new KnownHostsLookupResult(matching, revoked, existingPaths);
	}

	private static void ReadFile(
		string path,
		string normalizedHost,
		int port,
		string? normalizedIp,
		List<KnownHostKeyRecord> matching,
		List<KnownHostKeyRecord> revoked)
	{
		IEnumerable<string> lines;
		try
		{
			lines = File.ReadLines(path);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			Logger.Warn($"Could not read known_hosts file '{path}': {ex.Message}");
			return;
		}

		var lineNumber = 0;
		foreach (var rawLine in lines)
		{
			lineNumber++;
			var trimmed = rawLine.Trim();
			if (trimmed.Length == 0 || trimmed.StartsWith('#'))
				continue;

			if (!TryParseLine(trimmed, out var marker, out var patternsField, out var keyType, out var keyBlob))
				continue;

			if (string.Equals(marker, "@cert-authority", StringComparison.OrdinalIgnoreCase))
			{
				// OpenSSH CA host certificates are not evaluated here; skip rather than misreading.
				Logger.Debug($"Skipping unsupported @cert-authority entry in '{path}' line {lineNumber}.");
				continue;
			}

			var isRevoked = string.Equals(marker, "@revoked", StringComparison.OrdinalIgnoreCase);
			if (marker is not null && !isRevoked)
				continue;

			var matchesHost = MatchesHostField(patternsField, normalizedHost, port);
			var matchesRevokedIp = isRevoked
				&& normalizedIp is not null
				&& !string.Equals(normalizedIp, normalizedHost, StringComparison.Ordinal)
				&& MatchesHostField(patternsField, normalizedIp, port);

			if (!matchesHost && !matchesRevokedIp)
				continue;

			var record = new KnownHostKeyRecord(
				path,
				lineNumber,
				SshHostKeyValidator.NormalizeKeyType(keyType),
				keyBlob,
				SshHostKeyValidator.FormatSha256Fingerprint(keyBlob));

			if (isRevoked)
				revoked.Add(record);
			else
				matching.Add(record);
		}
	}

	private static bool TryParseLine(
		string line,
		out string? marker,
		out string patternsField,
		out string keyType,
		out byte[] keyBlob)
	{
		marker = null;
		patternsField = string.Empty;
		keyType = string.Empty;
		keyBlob = [];

		var tokens = SplitWhitespaceTokens(line, maxTokens: 4);
		if (tokens.Count < 3)
			return false;

		var index = 0;
		if (tokens[0].StartsWith('@'))
		{
			marker = tokens[0];
			index = 1;
			if (tokens.Count < 4)
				return false;
		}

		patternsField = tokens[index];
		keyType = tokens[index + 1];
		var base64Key = tokens[index + 2];
		if (string.IsNullOrWhiteSpace(patternsField) || string.IsNullOrWhiteSpace(keyType) || string.IsNullOrWhiteSpace(base64Key))
			return false;

		try
		{
			keyBlob = Convert.FromBase64String(base64Key);
			return keyBlob.Length > 0;
		}
		catch (FormatException)
		{
			return false;
		}
	}

	private static List<string> SplitWhitespaceTokens(string line, int maxTokens)
	{
		var tokens = new List<string>(maxTokens);
		var i = 0;
		while (i < line.Length && tokens.Count < maxTokens)
		{
			while (i < line.Length && char.IsWhiteSpace(line[i]))
				i++;
			if (i >= line.Length)
				break;

			var start = i;
			while (i < line.Length && !char.IsWhiteSpace(line[i]))
				i++;
			tokens.Add(line[start..i]);
		}
		return tokens;
	}

	internal static bool MatchesHostField(string patternsField, string normalizedHost, int port)
	{
		if (patternsField.StartsWith("|1|", StringComparison.Ordinal))
			return MatchesHashedHost(patternsField, normalizedHost, port);

		var matchedPositive = false;
		foreach (var rawPattern in patternsField.Split(',', StringSplitOptions.RemoveEmptyEntries))
		{
			var pattern = rawPattern.Trim();
			if (pattern.Length == 0)
				continue;

			var negated = pattern.StartsWith('!');
			if (negated)
				pattern = pattern[1..];

			if (!TryParseHostPortPattern(pattern, out var hostPattern, out var patternPort))
				continue;

			if (patternPort != port)
				continue;

			if (WildcardMatches(hostPattern, normalizedHost))
			{
				if (negated)
					return false;
				matchedPositive = true;
			}
		}

		return matchedPositive;
	}

	private static bool MatchesHashedHost(string entry, string normalizedHost, int port)
	{
		// Format: |1|<base64-salt>|<base64-hmac-sha1>
		var parts = entry.Split('|');
		if (parts.Length != 4 || parts[1] != "1")
			return false;

		byte[] salt;
		byte[] expectedDigest;
		try
		{
			salt = Convert.FromBase64String(parts[2]);
			expectedDigest = Convert.FromBase64String(parts[3]);
		}
		catch (FormatException)
		{
			return false;
		}

		var candidate = port == 22 ? normalizedHost : $"[{normalizedHost}]:{port}";
		var candidateBytes = Encoding.UTF8.GetBytes(candidate);
		var actualDigest = HMACSHA1.HashData(salt, candidateBytes);
		return actualDigest.Length == expectedDigest.Length
			&& CryptographicOperations.FixedTimeEquals(actualDigest, expectedDigest);
	}

	private static bool TryParseHostPortPattern(string pattern, out string hostPattern, out int port)
	{
		hostPattern = string.Empty;
		port = 22;

		if (pattern.StartsWith('['))
		{
			var closeBracket = pattern.IndexOf(']');
			if (closeBracket <= 1 || closeBracket + 1 >= pattern.Length || pattern[closeBracket + 1] != ':')
				return false;

			hostPattern = pattern[1..closeBracket].ToLowerInvariant();
			return int.TryParse(pattern[(closeBracket + 2)..], out port) && port is > 0 and <= 65535;
		}

		hostPattern = pattern.ToLowerInvariant();
		return hostPattern.Length > 0;
	}

	private static bool WildcardMatches(string pattern, string text)
	{
		var p = 0;
		var t = 0;
		var star = -1;
		var match = 0;

		while (t < text.Length)
		{
			if (p < pattern.Length && (pattern[p] == '?' || pattern[p] == text[t]))
			{
				p++;
				t++;
			}
			else if (p < pattern.Length && pattern[p] == '*')
			{
				star = p++;
				match = t;
			}
			else if (star != -1)
			{
				p = star + 1;
				t = ++match;
			}
			else
			{
				return false;
			}
		}

		while (p < pattern.Length && pattern[p] == '*')
			p++;

		return p == pattern.Length;
	}
}

public sealed record KnownHostKeyRecord(
	string SourcePath,
	int LineNumber,
	string KeyType,
	byte[] PublicKeyBlob,
	string FingerprintSha256);

public sealed record KnownHostsLookupResult(
	IReadOnlyList<KnownHostKeyRecord> MatchingEntries,
	IReadOnlyList<KnownHostKeyRecord> RevokedEntries,
	IReadOnlyList<string> ExistingPaths);
