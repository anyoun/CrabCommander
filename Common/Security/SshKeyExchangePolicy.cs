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

using Renci.SshNet;

namespace CrabCommander.Common.Security;

/// <summary>
/// Configures SSH key exchange preferences to prioritize hybrid post-quantum algorithms
/// (<c>mlkem768x25519-sha256</c>, <c>sntrup761x25519-sha512</c>) and strip legacy SHA-1
/// Diffie–Hellman suites while retaining modern classical fallbacks for older SSH servers.
/// </summary>
public static class SshKeyExchangePolicy
{
	public static readonly string[] PostQuantumKeyExchangeAlgorithms =
	[
		"mlkem768x25519-sha256",
		"sntrup761x25519-sha512",
		"sntrup761x25519-sha512@openssh.com",
	];

	public static readonly string[] DeprecatedKeyExchangeAlgorithms =
	[
		"diffie-hellman-group-exchange-sha1",
		"diffie-hellman-group14-sha1",
		"diffie-hellman-group1-sha1",
	];

	/// <summary>
	/// Returns <see langword="true"/> when <paramref name="algorithm"/> is one of the configured
	/// hybrid post-quantum SSH key exchange algorithms.
	/// </summary>
	public static bool IsPostQuantumKeyExchange(string? algorithm) =>
		!string.IsNullOrWhiteSpace(algorithm)
		&& PostQuantumKeyExchangeAlgorithms.Contains(algorithm.Trim(), StringComparer.OrdinalIgnoreCase);

	/// <summary>
	/// Reorders <see cref="ConnectionInfo.KeyExchangeAlgorithms"/> so supported post-quantum hybrid
	/// key exchanges are offered first, removes SHA-1 algorithms, and preserves remaining modern
	/// classical algorithms in their existing relative order.
	/// </summary>
	public static void ConfigurePostQuantumPreference(ConnectionInfo connectionInfo)
	{
		ArgumentNullException.ThrowIfNull(connectionInfo);

		if (connectionInfo.KeyExchangeAlgorithms.Count == 0)
			return;

		var deprecated = new HashSet<string>(DeprecatedKeyExchangeAlgorithms, StringComparer.OrdinalIgnoreCase);
		var existing = connectionInfo.KeyExchangeAlgorithms.ToList();

		connectionInfo.KeyExchangeAlgorithms.Clear();

		var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var preferredName in PostQuantumKeyExchangeAlgorithms)
		{
			foreach (var entry in existing)
			{
				if (!deprecated.Contains(entry.Key)
					&& string.Equals(entry.Key, preferredName, StringComparison.OrdinalIgnoreCase)
					&& added.Add(entry.Key))
				{
					connectionInfo.KeyExchangeAlgorithms.Add(entry.Key, entry.Value);
				}
			}
		}

		foreach (var entry in existing)
		{
			if (!deprecated.Contains(entry.Key) && added.Add(entry.Key))
			{
				connectionInfo.KeyExchangeAlgorithms.Add(entry.Key, entry.Value);
			}
		}
	}
}
