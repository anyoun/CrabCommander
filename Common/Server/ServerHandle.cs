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

using System.Diagnostics;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Security;

namespace CrabCommander.Common.Server;

// Controls a local or remote server instance
public sealed class ServerHandle : IAsyncDisposable, IDisposable, IServerOutput, IServerStopped, IServerReadiness, IServerCryptoInfo
{
	private readonly static ILogger Logger = LoggerFactory.CreateLogger();

	private readonly static string ServerAppHostName = OperatingSystem.IsWindows() ? "Server.Grpc.exe" : "Server.Grpc";
	private const string ServerAssemblyName = "Server.Grpc.dll";

	private readonly Process _process;
	private readonly CancellationTokenSource _cts;
	private readonly EphemeralCertificateSet _certificates;
	private readonly TaskCompletionSource _readyTcs;
	private readonly string _transportKind;

	/// <summary>
	/// Everything the server prints, kept so a server that never comes up can be shown saying why
	/// instead of only leaving an empty window behind.
	/// </summary>
	private readonly ServerOutput _output;

	private bool _stopping;
	private int _stopped;
	private int _disposed;

	private ServerHandle(
		Process process,
		CancellationTokenSource cts,
		EphemeralCertificateSet certificates,
		ServerOutput output,
		TaskCompletionSource readyTcs,
		string transportKind)
	{
		_process = process;
		_cts = cts;
		_certificates = certificates;
		_output = output;
		_readyTcs = readyTcs;
		_transportKind = transportKind;

		// The server is a child process, so its death is notice-able: raise Exited rather than leaving
		// the app to find out from the next call failing on a transport error, which says the
		// connection broke when what happened is that the server exited.
		process.EnableRaisingEvents = true;
		process.Exited += (_, _) => NoteStopped();
		if (process.HasExited)
			NoteStopped();
	}

	/// <summary>The TCP port Kestrel actually bound when started in TCP mode, if reported by the ready sentinel.</summary>
	public int? BoundTcpPort { get; private set; }

	/// <summary>
	/// The ephemeral certificates this server was started with. A client connect to this server only
	/// if it presents the matching client certificate and pins this server's key.
	/// </summary>
	public EphemeralCertificateSet Certificates => _certificates;

	/// <inheritdoc />
	public string GetRecentOutput(int lines = 20) => _output.GetRecentOutput(lines);

	/// <inheritdoc />
	public Exception? ExitFailure { get; private set; }

	/// <inheritdoc />
	public bool CanRestart => true;

	/// <inheritdoc />
	public bool HasStopped => Volatile.Read(ref _stopped) != 0 || _process.HasExited;

	/// <inheritdoc />
	public Task WaitForReadyAsync(CancellationToken cancellationToken) => _readyTcs.Task.WaitAsync(cancellationToken);

	/// <inheritdoc />
	public event EventHandler? Stopped;

	/// <inheritdoc />
	public ConnectionCryptoSnapshot GetCryptoSnapshot(
		string? negotiatedTlsProtocol = null,
		string? negotiatedTlsCipherSuite = null)
	{
		var localCapabilities = RuntimeCapabilities.ProbeLocal();
		var kexMayBePostQuantum = localCapabilities.SupportsMlDsa65;
		var kexSummary = kexMayBePostQuantum
			? OperatingSystem.IsLinux()
				? "OpenSSL 3.5+ default hybrid PQ groups (e.g., X25519MLKEM768; negotiated group not exposed by .NET 10 SslStream)"
				: "OS CNG/SChannel default groups (negotiated group not exposed by .NET 10 SslStream)"
			: "Classical ECDHE / OS-managed (hybrid PQ TLS groups require OpenSSL 3.5+ or Windows CNG PQC)";

		var tls = new TlsNegotiatedCryptoInfo(
			TransportKind: _transportKind,
			Protocol: ConnectionCryptoSnapshot.FormatTlsProtocolLabel(negotiatedTlsProtocol),
			CipherSuite: negotiatedTlsCipherSuite,
			CertificateAlgorithm: _certificates.Algorithm,
			CertificatePinAlgorithm: "SHA-384 SPKI",
			KeyExchangeSummary: kexSummary,
			IsKeyExchangePostQuantum: kexMayBePostQuantum ? null : false,
			LocalSupportsMlDsa65: localCapabilities.SupportsMlDsa65);

		return ConnectionCryptoSnapshot.Create(isRemote: false, tls);
	}

	/// <summary>
	/// Records that the server went away. Killing the process ourselves during shutdown must not read
	/// as a failure, which is what <see cref="_stopping"/> is for.
	/// </summary>
	private void NoteStopped()
	{
		_readyTcs.TrySetResult();

		if (_stopping || Interlocked.Exchange(ref _stopped, 1) != 0)
			return;

		ExitFailure = _process.ExitCode switch
		{
			0 => null,
			RuntimeCapabilities.UnsupportedEnvironmentExitCode => new PlatformNotSupportedException(
				string.IsNullOrWhiteSpace(_output.GetRecentOutput(5))
					? $"The local server exited with code {_process.ExitCode} due to an unsupported TLS/crypto runtime."
					: _output.GetRecentOutput(5).Trim()),
			_ => new InvalidOperationException($"The server exited with code {_process.ExitCode}."),
		};

		Logger.Error(ExitFailure is null
			? "The local server stopped."
			: $"The local server stopped: {ExitFailure.Message}");
		Stopped?.Invoke(this, EventArgs.Empty);
	}

	public static ServerHandle CreateLocalServer()
	{
		RemoveStaleSocketFile(ChannelHelper.UDS_PATH);
		return CreateServer(["--uds_path", ChannelHelper.UDS_PATH], transportKind: "UDS (mTLS)");
	}

	// A server that was killed (or crashed) leaves its socket file behind, and the server cannot bind
	// over an existing path, so clear it out before starting a new one.
	private static void RemoveStaleSocketFile(string path)
	{
		try
		{
			if (File.Exists(path))
			{
				Logger.Info($"Removing stale socket file '{path}'.");
				File.Delete(path);
			}
		}
		catch (Exception ex)
		{
			// Log the exception in full: the message alone drops the type, the stack and any inner
			// exception, and the path is already in the text.
			Logger.Warn($"Could not remove stale socket file '{path}': {ex}");
		}
	}

	public static ServerHandle CreateRemoteServer()
	{
		return CreateServer(["--tcp_port", ChannelHelper.TCP_PORT.ToString()], transportKind: "TCP (mTLS)");
	}

	/// <summary>
	/// Starts a local TCP server process; pass port <c>0</c> to let the OS assign an ephemeral free port
	/// and read the chosen port from <see cref="BoundTcpPort"/> once ready.
	/// </summary>
	public static ServerHandle CreateTcpServer(int port = 0, bool allowUnsandboxedThumbnails = false) =>
		CreateTcpServer(port, allowUnsandboxedThumbnails, certificateAlgorithm: null);

	internal static ServerHandle CreateTcpServer(
		int port,
		bool allowUnsandboxedThumbnails,
		EphemeralCertificateAlgorithm? certificateAlgorithm)
	{
		return allowUnsandboxedThumbnails
			? CreateServer(["--tcp_port", port.ToString(), "--allow-unsandboxed-thumbnails"], certificateAlgorithm, "TCP (mTLS)")
			: CreateServer(["--tcp_port", port.ToString()], certificateAlgorithm, "TCP (mTLS)");
	}

	internal void CloseStandardInput()
	{
		try
		{
			_process.StandardInput.Close();
		}
		catch
		{
		}
	}

	private static ServerHandle CreateServer(
		string[] args,
		EphemeralCertificateAlgorithm? certificateAlgorithm = null,
		string transportKind = "TCP (mTLS)")
	{
		Logger.Info($"Starting gRpc server...");

		// Eagerly check local TLS 1.3 / crypto server capabilities before spawning the server process.
		var capabilities = RuntimeCapabilities.ProbeLocal();
		capabilities.EnsureServerRequirementsMet();
		var selectedAlgorithm = certificateAlgorithm ?? capabilities.PreferredCertificateAlgorithm;

		var startInfo = BuildServerStartInfo(AppDomain.CurrentDomain.BaseDirectory, args);

		// Start the child process before generating ephemeral certificates so OS process spawn and
		// CLR initialization overlap with key generation; the child blocks reading stdin until we
		// write the certificate frame below.
		var serverProc = Process.Start(startInfo)
			?? throw new Exception("Could not start gRpc server.");

		EphemeralCertificateSet? certificates = null;
		try
		{
			certificates = EphemeralCertificateSet.Generate(selectedAlgorithm);
			CertificateFrame.Write(serverProc.StandardInput.BaseStream,
				certificates.ServerCertificatePem,
				certificates.ServerPrivateKeyPem,
				certificates.ClientCertificatePem);
		}
		catch
		{
			try { serverProc.Kill(); } catch { }
			certificates?.Dispose();
			throw;
		}

		Logger.Info("Server is running.");

		Logger.Info("Starting to read server output stream...");
		var cts = new CancellationTokenSource();
		var readyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var output = new ServerOutput(
			new CapturingLogger(LoggerFactory.CreateLogger("ServerHandle.stdout")),
			new CapturingLogger(LoggerFactory.CreateLogger("ServerHandle.stderr")));
		var handle = new ServerHandle(serverProc, cts, certificates, output, readyTcs, transportKind);

		var tail = string.Empty;
		var tailLock = new object();
		StreamLogger.StartLogStream(output.StandardOutput, serverProc.StandardOutput.BaseStream, cts.Token, chunk =>
		{
			if (readyTcs.Task.IsCompleted)
				return;

			lock (tailLock)
			{
				if (readyTcs.Task.IsCompleted)
					return;

				tail += chunk;
				if (ServerReadySentinel.TryParseReadySentinel(tail, out var boundPort))
				{
					handle.BoundTcpPort = boundPort;
					readyTcs.TrySetResult();
					tail = string.Empty;
				}
				else
				{
					var lastNewline = tail.LastIndexOf('\n');
					if (lastNewline >= 0)
					{
						tail = tail[(lastNewline + 1)..];
					}
					else if (tail.Length > 2048)
					{
						tail = tail[^2048..];
					}
				}
			}
		});
		StreamLogger.StartLogStream(output.StandardError, serverProc.StandardError.BaseStream, cts.Token);

		Logger.Info("Server has been launched.");

		return handle;
	}

	/// <summary>
	/// Builds the <see cref="ProcessStartInfo"/> used to launch the local gRPC server child process
	/// without creating a console window on Windows.
	/// </summary>
	internal static ProcessStartInfo BuildServerStartInfo(string baseDir, string[] args)
	{
		var startInfo = new ProcessStartInfo
		{
			WorkingDirectory = baseDir,
			UseShellExecute = false,
			CreateNoWindow = true,
			RedirectStandardInput = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
		};

		// Prefer the native app host next to the application. Builds with UseAppHost=false - which
		// sandboxes and containers that block the shared memory the SDK's CreateAppHost task needs
		// require - only emit the managed assembly, so start that with the dotnet muxer instead.
		var appHostPath = Path.Combine(baseDir, ServerAppHostName);
		if (File.Exists(appHostPath))
		{
			startInfo.FileName = appHostPath;
		}
		else
		{
			var assemblyPath = Path.Combine(baseDir, ServerAssemblyName);
			if (!File.Exists(assemblyPath))
			{
				throw new FileNotFoundException($"Could not find the gRpc server next to the application: neither '{appHostPath}' nor '{assemblyPath}' exists.");
			}

			Logger.Info($"Native app host '{ServerAppHostName}' not found, starting '{ServerAssemblyName}' with the dotnet muxer.");
			startInfo.FileName = ResolveDotnetMuxer();
			startInfo.ArgumentList.Add(assemblyPath);
		}

		foreach (var a in args)
			startInfo.ArgumentList.Add(a);

		if (!startInfo.Environment.ContainsKey("DOTNET_EnableDiagnostics"))
			startInfo.Environment["DOTNET_EnableDiagnostics"] = "0";
		if (!startInfo.Environment.ContainsKey("DOTNET_TieredPGO"))
			startInfo.Environment["DOTNET_TieredPGO"] = "0";

		return startInfo;
	}

	// Locates the dotnet muxer, which starts the managed server assembly on builds without a native app host.
	private static string ResolveDotnetMuxer()
	{
		var muxerName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";

		// The muxer that started this process is the best guess (dotnet run, dotnet test).
		var currentProcess = Environment.ProcessPath;
		if (currentProcess != null && string.Equals(Path.GetFileName(currentProcess), muxerName, StringComparison.OrdinalIgnoreCase))
			return currentProcess;

		var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
		if (!string.IsNullOrEmpty(dotnetRoot))
		{
			var candidate = Path.Combine(dotnetRoot, muxerName);
			if (File.Exists(candidate))
				return candidate;
		}

		return muxerName; // Rely on a PATH lookup.
	}

	private async ValueTask DisposeAsyncCore()
	{
		if (Interlocked.Exchange(ref _disposed, 1) != 0)
		{
			return;
		}

		_stopping = true;
		Logger.Info("Killing server...");
		CloseStandardInput();
		try
		{
			if (!_process.HasExited)
			{
				_process.Kill(entireProcessTree: true);
			}
		}
		catch (InvalidOperationException)
		{
		}
		catch (Exception ex)
		{
			Logger.Debug($"Error killing server process: {ex.Message}");
		}

		try
		{
			using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
			await _process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
		}
		catch (OperationCanceledException)
		{
			Logger.Warn("Timed out waiting for local server process to exit during shutdown.");
		}
		catch (InvalidOperationException)
		{
		}

		try
		{
			await _cts.CancelAsync().ConfigureAwait(false);
		}
		catch (ObjectDisposedException)
		{
		}

		_certificates.Dispose();
		_process.Dispose();
		_cts.Dispose();
		Logger.Info("Done");
	}

	async ValueTask IAsyncDisposable.DisposeAsync()
	{
		// Perform async cleanup.
		await DisposeAsyncCore().ConfigureAwait(false);

		// Suppress finalization.
		GC.SuppressFinalize(this);
	}

	public void Dispose()
	{
		DisposeAsyncCore().AsTask().GetAwaiter().GetResult();
		GC.SuppressFinalize(this);
	}
}
