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

using System.Net;
using System.Security.Cryptography.X509Certificates;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Preview;
using CrabCommander.Common.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CrabCommander.Common.Server;

public class ServerBuilder
{
	/// <summary>
	/// Sentinel written to stdout once Kestrel has bound its listener and Unix socket permissions
	/// have been tightened, allowing local launchers to connect without blind polling.
	/// </summary>
	public const string ReadySentinel = ServerReadySentinel.ReadySentinel;

	public int? TcpPort { get; set; }

	public string? UdsPath { get; set; }

	/// <summary>
	/// When true (the default), a background reader watches the certificate frame's input stream for
	/// EOF and stops the application if the launching client or SSH tunnel disconnects unexpectedly.
	/// </summary>
	public bool WatchStdinForExit { get; set; } = true;

	public bool AllowUnsandboxedThumbnails { get; set; }

	/// <summary>
	/// Maximum time to wait for the launching client to write the <c>CCMTLS/1</c> certificate frame
	/// to standard input before failing fast rather than hanging indefinitely.
	/// </summary>
	public TimeSpan CertificateReadTimeout { get; set; } = TimeSpan.FromSeconds(30);

	/// <summary>
	/// Optional server-side idle timeout; when set, the server exits cleanly if no RPCs are active
	/// and no activity occurs within this duration (detecting half-open sleep/VPN disconnects).
	/// </summary>
	public TimeSpan? IdleTimeout { get; set; }

	internal Stream? InputStream { get; set; }
	internal ISandboxLauncher? ThumbnailSandboxLauncher { get; set; }
	internal WorkerLaunchSpec? ThumbnailWorkerSpec { get; set; }

	public static string FormatReadyLine(int? boundTcpPort) =>
		ServerReadySentinel.FormatReadyLine(boundTcpPort);

	/// <summary>
	/// Scans complete lines (terminated by <c>\n</c>) in <paramref name="text"/> for the server ready
	/// sentinel and optional bound TCP port (<c>CRABCOMMANDER_SERVER_READY:&lt;port&gt;</c>). Requiring
	/// a complete line prevents partial stdout reads from truncating a multi-digit port number.
	/// </summary>
	public static bool TryParseReadySentinel(string text, out int? tcpPort) =>
		ServerReadySentinel.TryParseReadySentinel(text, out tcpPort);

	internal static int? ResolveBoundTcpPort(IEnumerable<string>? addresses, int configuredPort)
	{
		if (addresses is not null)
		{
			foreach (var address in addresses)
			{
				if (Uri.TryCreate(address, UriKind.Absolute, out var uri)
					&& (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
					&& uri.Port > 0)
				{
					return uri.Port;
				}
			}
		}

		return configuredPort > 0 ? configuredPort : null;
	}

	internal static Thread StartStdinEofWatchdog(Stream inputStream, Action onEof, CancellationToken stoppingToken)
	{
		var thread = new Thread(() =>
		{
			var buffer = new byte[64];
			try
			{
				while (!stoppingToken.IsCancellationRequested)
				{
					var read = inputStream.Read(buffer, 0, buffer.Length);
					if (read <= 0)
						break;
				}
			}
			catch (IOException)
			{
			}
			catch (ObjectDisposedException)
			{
			}

			if (!stoppingToken.IsCancellationRequested)
				onEof();
		})
		{
			Name = "StdinEofWatchdog",
			IsBackground = true,
		};
		thread.Start();
		return thread;
	}

	public WebApplication Build()
	{
		if (TcpPort == null && UdsPath == null)
			throw new ArgumentException("One of TcpPort and UDS path must be supplied.");

		// The client generates the ephemeral mTLS material and hands it over standard input before the
		// listener is bound: nothing is read from disk, from the command line or from the environment.
		// Reading blocks until the frame arrives, so a server started without a client dies here rather
		// than quietly serving anything.
		var inputStream = InputStream ?? Console.OpenStandardInput();
		var frame = CertificateFrame.Read(inputStream, CertificateReadTimeout);
		var serverCertificate = EphemeralCertificateSet.LoadServerCertificate(frame.ServerCertificatePem, frame.ServerPrivateKeyPem);
		try
		{
			var expectedClientPin = ClientCertificatePin(frame.ClientCertificatePem);

			if (TcpPort != null)
			{
				Console.WriteLine($"Starting up on port {TcpPort}...");
			}
			else
			{
				Console.WriteLine($"Starting up on UDS \"{UdsPath}\"...");
			}

			var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
			builder.WebHost.UseKestrelCore();
			builder.Services.AddRoutingCore();
			builder.Services.AddGrpc(options =>
			{
				// Scope response compression to directory-listing RPCs (GetFiles / GetFilesStream)
				// via per-call headers rather than enabling ResponseCompressionAlgorithm globally,
				// so non-listing RPCs (WebP thumbnails, ReadFileRange chunks, TransferFiles) stay
				// uncompressed (identity). Leave ResponseCompressionLevel unset so Zstd uses Optimal
				// (level 3) when FileGrpcServer enables zstd on listing responses.
				options.CompressionProviders.Clear();
				foreach (var provider in ChannelHelper.CreateCompressionProviders())
				{
					options.CompressionProviders.Add(provider);
				}
			});

			builder.Services.AddSingleton<IFileProvider, LocalFileProvider>();
			var activityTracker = new ServerActivityTracker();
			builder.Services.AddSingleton(activityTracker);
			var thumbLauncher = ThumbnailSandboxLauncher
				?? (AllowUnsandboxedThumbnails ? new UnsandboxedProcessLauncher() : SandboxLauncherFactory.CreateDefault());
			var thumbService = new ServerThumbnailService(thumbLauncher, ThumbnailWorkerSpec);
			if (thumbService.IsAvailable)
			{
				Console.WriteLine($"Server thumbnail service ready ({thumbService.BackendName}).");
			}
			else
			{
				Console.Error.WriteLine($"Server thumbnail service unavailable ({thumbService.BackendName}): {thumbService.ProbeResult.Detail}");
			}
			builder.Services.AddSingleton<IServerThumbnailGenerator>(thumbService);

			builder.Logging.AddProvider(new StderrLoggerProvider(LogLevel.Warning));

			builder.WebHost.ConfigureKestrel(options =>
			{
				options.AddServerHeader = false;
				options.ConfigureEndpointDefaults(endpointOptions =>
				{
					endpointOptions.Protocols = HttpProtocols.Http2;
				});
				if (TcpPort.HasValue)
				{
					// Loopback only: the listener is reached through a local pipe or an SSH tunnel, never
					// from the network, and the certificate it presents is only meaningful to its own client.
					options.Listen(IPAddress.Loopback, TcpPort.Value, listenOptions =>
					{
						listenOptions.Protocols = HttpProtocols.Http2;
						ConfigureMutualTls(listenOptions, serverCertificate, expectedClientPin);
					});
				}

				if (UdsPath != null)
				{
					options.ListenUnixSocket(UdsPath, listenOptions =>
					{
						listenOptions.Protocols = HttpProtocols.Http2;
						ConfigureMutualTls(listenOptions, serverCertificate, expectedClientPin);
					});
				}
			});

			var app = builder.Build();
			app.MapGrpcService<FileGrpcServer>();

			// Once the listener is bound the socket file exists, so tighten its mode to owner-only before
			// signaling readiness to the client. Mutual TLS is the real gate; this is defence in depth.
			app.Lifetime.ApplicationStarted.Register(() =>
			{
				if (UdsPath != null && !OperatingSystem.IsWindows())
					RestrictSocketPermissions(UdsPath);

				int? boundTcpPort = null;
				if (TcpPort is int configuredPort)
				{
					var addresses = app.Services.GetService<IServer>()
						?.Features.Get<IServerAddressesFeature>()
						?.Addresses;
					boundTcpPort = ResolveBoundTcpPort(addresses, configuredPort);
				}

				Console.WriteLine(FormatReadyLine(boundTcpPort));
				Console.Out.Flush();
			});

			app.Lifetime.ApplicationStopped.Register(serverCertificate.Dispose);

			if (WatchStdinForExit)
			{
				StartStdinEofWatchdog(
					inputStream,
					() =>
					{
						Console.WriteLine("Standard input closed; stopping server.");
						app.Lifetime.StopApplication();
					},
					app.Lifetime.ApplicationStopping);
			}

			if (IdleTimeout is TimeSpan idleTimeout && idleTimeout > TimeSpan.Zero)
			{
				StartIdleTimeoutWatchdog(
					activityTracker,
					idleTimeout,
					() =>
					{
						Console.WriteLine($"No client activity for {idleTimeout.TotalSeconds:0.#}s; stopping idle server.");
						app.Lifetime.StopApplication();
					},
					app.Lifetime.ApplicationStopping);
			}

			Console.WriteLine("Finished building server.");
			return app;
		}
		catch
		{
			serverCertificate.Dispose();
			throw;
		}
	}

	internal static void StartIdleTimeoutWatchdog(
		ServerActivityTracker tracker,
		TimeSpan idleTimeout,
		Action onIdle,
		CancellationToken stoppingToken)
	{
		var checkInterval = idleTimeout < TimeSpan.FromSeconds(10)
			? TimeSpan.FromMilliseconds(Math.Max(25, idleTimeout.TotalMilliseconds / 4))
			: TimeSpan.FromSeconds(5);

		_ = Task.Run(async () =>
		{
			using var timer = new PeriodicTimer(checkInterval);
			try
			{
				while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
				{
					if (tracker.IsIdleFor(idleTimeout))
					{
						onIdle();
						break;
					}
				}
			}
			catch (OperationCanceledException)
			{
			}
		}, CancellationToken.None);
	}

	// Binding a unix socket creates the file with the process umask, so tighten it to owner-only once
	// the server is listening. The containing directory is created owner-only by the launcher.
	private static void RestrictSocketPermissions(string udsPath)
	{
		if (OperatingSystem.IsWindows())
			return;

		try
		{
			File.SetUnixFileMode(udsPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
		}
		catch (Exception ex)
		{
			Console.WriteLine($"Could not tighten permissions on the unix socket \"{udsPath}\": {ex}");
		}
	}

	private static byte[] ClientCertificatePin(string clientCertificatePem)
	{
		using var clientCertificate = EphemeralCertificateSet.LoadCertificate(clientCertificatePem);
		return PeerCertificateValidation.ComputeSubjectPublicKeyInfoPin(clientCertificate);
	}

	// The server presents the certificate the client just generated and insists on a client
	// certificate in return; the client's key is authenticated by its pin, never by a chain or a store.
	private static void ConfigureMutualTls(ListenOptions listenOptions, X509Certificate2 serverCertificate, byte[] expectedClientPin)
	{
		var cipherSuitesPolicy = TlsSecurityPolicy.CreateCipherSuitesPolicy();
		listenOptions.UseHttps(httpsOptions =>
		{
			httpsOptions.ServerCertificate = serverCertificate;
			httpsOptions.SslProtocols = TlsSecurityPolicy.AllowedProtocols;
			httpsOptions.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
			httpsOptions.ClientCertificateValidation = (certificate, _, _) =>
				PeerCertificateValidation.IsExpectedPeer(
					certificate,
					expectedClientPin,
					PeerCertificateValidation.ClientAuthenticationEku,
					DateTime.UtcNow);
			if (cipherSuitesPolicy is not null)
			{
				httpsOptions.OnAuthenticate = (_, sslOptions) =>
					sslOptions.CipherSuitesPolicy = cipherSuitesPolicy;
			}
		});
	}

	private sealed class StderrLoggerProvider(LogLevel minLevel) : ILoggerProvider
	{
		public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) =>
			new StderrLogger(categoryName, minLevel);

		public void Dispose()
		{
		}

		private sealed class StderrLogger(string categoryName, LogLevel minLevel) : Microsoft.Extensions.Logging.ILogger
		{
			public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

			public bool IsEnabled(LogLevel logLevel) => logLevel >= minLevel && logLevel != LogLevel.None;

			public void Log<TState>(
				LogLevel logLevel,
				EventId eventId,
				TState state,
				Exception? exception,
				Func<TState, Exception?, string> formatter)
			{
				if (!IsEnabled(logLevel))
					return;

				var message = formatter(state, exception);
				if (string.IsNullOrEmpty(message) && exception is null)
					return;

				Console.Error.WriteLine($"{logLevel}: {categoryName}[{eventId.Id}] {message}");
				if (exception is not null)
					Console.Error.WriteLine(exception);
			}
		}
	}
}
