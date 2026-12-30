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

using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using CrabCommander.Common.Security;
using CrabCommander.Common.Server;
using Grpc.Net.Client;
using Grpc.Net.Compression;

namespace CrabCommander.Common.gRpc;

public static class ChannelHelper
{
	private readonly static ILogger Logger = LoggerFactory.CreateLogger();

	static ChannelHelper()
	{
		// The socket lives in a dedicated per-process directory created owner-only (0700): binding a
		// unix socket creates the file with the process umask, so the directory that holds it is locked
		// down here and the server tightens the socket itself to 0600 once it is listening.
		var socketDirectoryName = $"CrabCommander.{Guid.NewGuid():N}";
		UDS_DIRECTORY = Path.GetFullPath(ChooseSocketDirectory(Path.GetTempPath(), ShortSocketRoot(), socketDirectoryName));
		System.IO.Directory.CreateDirectory(UDS_DIRECTORY);
		if (!OperatingSystem.IsWindows())
			File.SetUnixFileMode(UDS_DIRECTORY, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
		UDS_PATH = Path.Combine(UDS_DIRECTORY, SocketFileName);
		AppDomain.CurrentDomain.ProcessExit += (_, _) => CleanupSocketDirectory(UDS_DIRECTORY);
	}

	internal static void CleanupSocketDirectory(string directory)
	{
		try
		{
			if (System.IO.Directory.Exists(directory))
				System.IO.Directory.Delete(directory, recursive: true);
		}
		catch
		{
		}
	}

	/// <summary>The socket file the local server binds and the client connects to.</summary>
	public const string SocketFileName = "crabcommander.sock";

	/// <summary>
	/// The longest socket path that can be bound. macOS caps <c>sun_path</c> at 104 bytes including
	/// the terminator and .NET refuses a longer path before the bind is ever attempted - which reads
	/// as a local server that cannot start at all, not as a connection that failed - so the whole
	/// path is kept under that with a little room to spare.
	/// </summary>
	public const int MaxSocketPathLength = 100;

	/// <summary>
	/// Header used by <see cref="FileGrpcClient"/> and <c>FileGrpcServer</c> to negotiate
	/// per-call directory-listing response compression.
	/// </summary>
	public const string ListingCompressionHeader = "cc-listing-encoding";
	public const string TlsProtocolHeader = "x-cc-tls-protocol";
	public const string TlsCipherSuiteHeader = "x-cc-tls-cipher";

	/// <summary>
	/// Where the socket's directory goes. The preferred root is the platform temp directory, but a
	/// macOS TMPDIR is already <c>/var/folders/&lt;28 chars&gt;/T/</c> before this app's name is added,
	/// and with the directory and socket names on top the path passes the platform limit and the
	/// server dies on startup. When that happens the shorter root is used instead; if even that
	/// exceeds <see cref="MaxSocketPathLength"/> (for example on Windows with a long username),
	/// the leaf directory name is compacted so the socket path always fits.
	/// </summary>
	public static string ChooseSocketDirectory(string preferredRoot, string shortRoot, string name)
	{
		var preferred = Path.Combine(preferredRoot, name);
		if (Path.Combine(preferred, SocketFileName).Length <= MaxSocketPathLength)
			return preferred;

		var fallback = Path.Combine(shortRoot, name);
		if (Path.Combine(fallback, SocketFileName).Length <= MaxSocketPathLength)
			return fallback;

		var compactName = CompactDirectoryName(name);
		return Path.Combine(shortRoot, compactName);
	}

	private static string CompactDirectoryName(string name)
	{
		var dot = name.LastIndexOf('.');
		var suffix = dot >= 0 && dot + 1 < name.Length ? name[(dot + 1)..] : name;
		if (suffix.Length > 12)
			suffix = suffix[..12];
		return $"cc.{suffix}";
	}

	// A root short enough to hold the socket path however long the platform temp directory is.
	private static string ShortSocketRoot()
	{
		if (!OperatingSystem.IsWindows())
			return "/tmp";

		var temp = Path.GetTempPath();
		var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
		if (!string.IsNullOrWhiteSpace(localAppData))
		{
			var shortLocal = Path.Combine(localAppData, "cc");
			if (shortLocal.Length < temp.Length)
				return shortLocal;
		}
		return temp;
	}

	public const int TCP_PORT = 4084;

	/// <summary>
	/// Raised from gRPC's 4 MB default so large directory-listing or bulk responses do not fail
	/// with <c>StatusCode.ResourceExhausted</c>.
	/// </summary>
	public const int DefaultMaxReceiveMessageSize = 64 * 1024 * 1024;

	/// <summary>
	/// Compression providers registered on client channels and servers. Client and server are
	/// always deployed as a paired release, so CrabCommander uses a single compression algorithm
	/// (<c>zstd</c>) for directory listings with no legacy <c>gzip</c>/<c>deflate</c> fallback.
	/// </summary>
	public static IList<ICompressionProvider> CreateCompressionProviders() =>
	[
		new ZstdCompressionProvider(CompressionLevel.Optimal),
	];

	public readonly static string UDS_DIRECTORY;

	public readonly static string UDS_PATH;

	/// <summary>
	/// A channel to a server reached over TCP (a loopback listener, or one behind an SSH tunnel). The
	/// address must be <c>https</c>; the transport is mutual TLS with the certificates generated for
	/// this connection.
	/// </summary>
	public static GrpcChannel CreateRemoteChannel(Uri address, EphemeralCertificateSet certificates)
	{
		Logger.Debug($"Creating channel for {address}...");
		return GrpcChannel.ForAddress(address, new GrpcChannelOptions
		{
			HttpHandler = CreateTlsHandler(certificates),
			MaxReceiveMessageSize = DefaultMaxReceiveMessageSize,
			CompressionProviders = CreateCompressionProviders(),
		});
	}

	public static GrpcChannel CreateLocalChannel(EphemeralCertificateSet certificates)
	{
		Logger.Debug($"Creating channel for {UDS_PATH}...");
		var udsEndPoint = new UnixDomainSocketEndPoint(UDS_PATH);
		var connectionFactory = new UnixDomainSocketsConnectionFactory(udsEndPoint);
		var socketsHttpHandler = CreateTlsHandler(certificates);
		socketsHttpHandler.ConnectCallback = connectionFactory.ConnectAsync;

		// https, not http: the unix socket connection is wrapped in the same mutual TLS as the TCP one,
		// so anything that can reach the socket still has to hold the client certificate.
		return GrpcChannel.ForAddress("https://localhost", new GrpcChannelOptions
		{
			HttpHandler = socketsHttpHandler,
			MaxReceiveMessageSize = DefaultMaxReceiveMessageSize,
			CompressionProviders = CreateCompressionProviders(),
		});
	}

	// The client presents its own certificate and accepts the server only when the server's key
	// matches the pin generated alongside it. No chain is built and the machine trust store is never
	// consulted, so a certificate from anywhere else is refused even if it is otherwise valid.
	public static SocketsHttpHandler CreateTlsHandler(EphemeralCertificateSet certificates)
	{
		var sslOptions = new SslClientAuthenticationOptions
		{
			EnabledSslProtocols = TlsSecurityPolicy.AllowedProtocols,
			ClientCertificates = new X509CertificateCollection { certificates.ClientCertificate },
			RemoteCertificateValidationCallback = (_, certificate, _, _) =>
				ValidateServerCertificate(certificate, certificates.ServerPublicKeyPin),
		};
		if (TlsSecurityPolicy.CreateCipherSuitesPolicy() is { } cipherSuitesPolicy)
		{
			sslOptions.CipherSuitesPolicy = cipherSuitesPolicy;
		}

		return new SocketsHttpHandler
		{
			UseProxy = false,
			UseCookies = false,
			AllowAutoRedirect = false,
			SslOptions = sslOptions,
		};
	}

	internal static bool ValidateServerCertificate(
		X509Certificate? certificate,
		ReadOnlySpan<byte> expectedPin,
		DateTime? utcNow = null)
	{
		if (certificate is null)
			return false;

		var now = utcNow ?? DateTime.UtcNow;
		if (certificate is X509Certificate2 certificate2)
		{
			return PeerCertificateValidation.IsExpectedPeer(
				certificate2,
				expectedPin,
				PeerCertificateValidation.ServerAuthenticationEku,
				now);
		}

		using var owned = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
		return PeerCertificateValidation.IsExpectedPeer(
			owned,
			expectedPin,
			PeerCertificateValidation.ServerAuthenticationEku,
			now);
	}
}

// From: https://learn.microsoft.com/en-us/aspnet/core/grpc/interprocess-uds?view=aspnetcore-9.0
public class UnixDomainSocketsConnectionFactory(EndPoint endPoint)
{
	public async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext _,
		CancellationToken cancellationToken = default)
	{
		var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

		try
		{
			await socket.ConnectAsync(endPoint, cancellationToken).ConfigureAwait(false);
			return new NetworkStream(socket, true);
		}
		catch
		{
			socket.Dispose();
			throw;
		}
	}
}
