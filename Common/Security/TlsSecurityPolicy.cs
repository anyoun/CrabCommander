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

using System.Net.Security;
using System.Security.Authentication;

namespace CrabCommander.Common.Security;

/// <summary>
/// Shared TLS transport policy for client–server gRPC connections.
///
/// Enforces TLS 1.3 exclusively (required for post-quantum ML-DSA certificates and preventing
/// downgrade to TLS 1.2 classical key exchange; on OpenSSL 3.5+, TLS 1.3 automatically negotiates
/// hybrid post-quantum key exchange such as <c>X25519MLKEM768</c>; on macOS, clients enable
/// .NET 10's <c>System.Net.Security.UseNetworkFramework</c> for native TLS 1.3, while
/// <c>Server.Grpc</c> is unsupported on macOS because server-side <c>SslStream</c> lacks TLS 1.3)
/// and restricts symmetric suites on Linux hosts to 256-bit AEAD ciphers with at least 128 bits of
/// post-quantum security.
/// </summary>
public static class TlsSecurityPolicy
{
	public const SslProtocols AllowedProtocols = SslProtocols.Tls13;

	public static readonly TlsCipherSuite[] AllowedCipherSuites =
	[
		TlsCipherSuite.TLS_AES_256_GCM_SHA384,
		TlsCipherSuite.TLS_CHACHA20_POLY1305_SHA256,
	];

	/// <summary>
	/// Whether the current OS supports custom <see cref="CipherSuitesPolicy"/> enforcement in .NET
	/// (supported on Linux/OpenSSL; unsupported on Windows SChannel and macOS AppleCrypto).
	/// </summary>
	public static bool SupportsCustomCipherSuitesPolicy => OperatingSystem.IsLinux();

	/// <summary>
	/// Returns a <see cref="CipherSuitesPolicy"/> restricting TLS 1.3 to 256-bit suites on Linux,
	/// or <see langword="null"/> on Windows and macOS where SChannel / AppleCrypto reject custom
	/// <see cref="CipherSuitesPolicy"/> instances and govern TLS 1.3 cipher selection at the OS level.
	/// </summary>
	public static CipherSuitesPolicy? CreateCipherSuitesPolicy() =>
		OperatingSystem.IsLinux() ? new CipherSuitesPolicy(AllowedCipherSuites) : null;
}
