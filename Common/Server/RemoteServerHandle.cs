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
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;
using Renci.SshNet.Common;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Security;

namespace CrabCommander.Common.Server;

/// <summary>
/// Allows an active remote server handle to update whether remote thumbnail decoding may run
/// without an OS sandbox on subsequent restarts/reconnects.
/// </summary>
public interface IRemoteThumbnailSandboxConfigurable
{
	bool AllowUnsandboxedThumbnails { get; set; }
}

public sealed class RemoteServerHandle : IDisposable, IAsyncDisposable, IServerOutput, IServerStopped, IServerReadiness, IRemoteThumbnailSandboxConfigurable, IServerCryptoInfo
{
	private readonly static ILogger Logger = LoggerFactory.CreateLogger();

	private SshClient _sshClient;
	private SshCommand? _sshCommand;
	private Stream? _serverInputStream;
	private ForwardedPortLocal? _forwardedPort;
	private string? _remotePidFilePath;
	private int? _remoteProcessId;
	private readonly CancellationTokenSource _cts = new();
	private EphemeralCertificateSet? _certificates;
	private TaskCompletionSource<int?> _readyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

	// What this handle was deployed with, kept so a restart can put the same deployment back up
	// (including a full SSH reconnect after sleep or VPN loss) without the caller having to
	// re-supply credentials or host-key verification policy.
	private ConnectionInfo? _connectionInfo;
	private ISshHostKeyVerifier _hostKeyVerifier;
	private ISshHostKeyVerifier _sessionHostKeyVerifier;
	private string _host = string.Empty;
	private int _port;
	private string _username = string.Empty;
	private string? _password;
	private string? _privateKeyPath;
	private string _resolvedIp = string.Empty;
	private ConnectionTimeouts _timeouts = ConnectionTimeouts.Normal;
	private string? _remoteDirectory;
	private string? _targetPlatformOverride;
	private int _remotePort;
	private bool _allowUnsandboxedThumbnails;
	private SshNegotiatedCryptoInfo? _sshCrypto;
	private RemoteHostCapabilities? _remoteCapabilities;
	private RemoteServerRuntimeCapabilities? _remoteRuntimeCapabilities;

	private readonly object _stopGate = new();
	private bool _stopped;
	private bool _wasTransportDisconnect;

	/// <summary>
	/// Everything the remote server prints, kept so a server that never comes up can be shown
	/// saying why instead of only leaving an empty window behind.
	/// </summary>
	private readonly ServerOutput _output;

	public string ConnectionUri { get; private set; } = string.Empty;

	/// <summary>The loopback TCP port the remote <c>Server.Grpc</c> process bound for this session.</summary>
	public int BoundRemotePort { get; private set; }

	/// <inheritdoc />
	public bool HasStopped
	{
		get
		{
			lock (_stopGate)
				return _stopped;
		}
	}

	/// <inheritdoc />
	public Task WaitForReadyAsync(CancellationToken cancellationToken) => _readyTcs.Task.WaitAsync(cancellationToken);

	/// <summary>
	/// The ephemeral certificates this deployment runs under. The client connects with
	/// <see cref="EphemeralCertificateSet.ClientCertificate"/> and pins
	/// <see cref="EphemeralCertificateSet.ServerPublicKeyPin"/>.
	/// </summary>
	public EphemeralCertificateSet Certificates =>
		_certificates ?? throw new InvalidOperationException("Ephemeral certificates have not been initialized for this connection.");

	/// <inheritdoc />
	public Exception? ExitFailure { get; private set; }

	/// <inheritdoc />
	public ConnectionCryptoSnapshot GetCryptoSnapshot(
		string? negotiatedTlsProtocol = null,
		string? negotiatedTlsCipherSuite = null)
	{
		if (_certificates is null)
			return ConnectionCryptoSnapshot.Unknown;

		var localCapabilities = RuntimeCapabilities.ProbeLocal();
		var remoteSupportsMlDsa = _remoteRuntimeCapabilities?.SupportsMlDsa65 ?? _remoteCapabilities?.SupportsMlDsa65;
		var bothPqc = _certificates.Algorithm == EphemeralCertificateAlgorithm.MlDsa65;
		var kexSummary = bothPqc
			? "OpenSSL 3.5+ / PQC default hybrid PQ groups (e.g., X25519MLKEM768; negotiated group not exposed by .NET 10 SslStream)"
			: "Classical ECDHE / OS-managed (hybrid PQ TLS requires OpenSSL 3.5+ on client and server)";

		var tls = new TlsNegotiatedCryptoInfo(
			TransportKind: "TCP (mTLS over SSH tunnel)",
			Protocol: ConnectionCryptoSnapshot.FormatTlsProtocolLabel(negotiatedTlsProtocol),
			CipherSuite: negotiatedTlsCipherSuite,
			CertificateAlgorithm: _certificates.Algorithm,
			CertificatePinAlgorithm: "SHA-384 SPKI",
			KeyExchangeSummary: kexSummary,
			IsKeyExchangePostQuantum: bothPqc ? null : false,
			LocalSupportsMlDsa65: localCapabilities.SupportsMlDsa65,
			RemoteSupportsMlDsa65: remoteSupportsMlDsa);

		return ConnectionCryptoSnapshot.Create(isRemote: true, tls, _sshCrypto);
	}

	/// <inheritdoc />
	public bool CanRestart => true;

	/// <inheritdoc />
	public event EventHandler? Stopped;

	/// <summary>
	/// Whether remote <c>Server.Grpc</c> may launch <c>Decoder.Worker</c> without an OS sandbox
	/// for thumbnails on subsequent restarts/reconnects.
	/// </summary>
	public bool AllowUnsandboxedThumbnails
	{
		get => Volatile.Read(ref _allowUnsandboxedThumbnails);
		set => Volatile.Write(ref _allowUnsandboxedThumbnails, value);
	}

	/// <summary>The timeouts governing SSH, keepalive, startup, heartbeat, and idle exit.</summary>
	public ConnectionTimeouts Timeouts => _timeouts;

	/// <summary>True when the most recent server stop was caused by a dropped SSH/transport link.</summary>
	public bool WasTransportDisconnect
	{
		get
		{
			lock (_stopGate)
				return _wasTransportDisconnect;
		}
	}

	/// <summary>True when this session's ephemeral mTLS certificates have passed their validity window.</summary>
	public bool IsCertificateExpired(DateTime utcNow)
		=> _certificates is not null && utcNow.ToUniversalTime() > _certificates.ServerCertificate.NotAfter.ToUniversalTime();

	/// <summary>
	/// Puts the same deployment back up: reconnects SSH if needed (re-verifying the host key),
	/// generates a fresh certificate set, launches a fresh remote process, and opens a fresh
	/// forwarded port.
	/// </summary>
	public void Restart() => Restart(null, CancellationToken.None);

	public void Restart(
		Action<string, string?>? onStep,
		CancellationToken cancellationToken = default,
		Action<ConnectionCryptoSnapshot>? onCryptoUpdated = null)
	{
		cancellationToken.ThrowIfCancellationRequested();
		Logger.Info("Restarting the remote server...");

		var localCapabilities = RuntimeCapabilities.ProbeLocal();
		localCapabilities.EnsureLocalRequirementsMet();

		CloseServerInputStream();
		StopRemoteProcess();

		if (_forwardedPort is not null)
		{
			try
			{
				_forwardedPort.Stop();
			}
			catch (Exception ex)
			{
				Logger.Debug($"Error stopping forwarded port: {ex.Message}");
			}

			_forwardedPort.Dispose();
			_forwardedPort = null;
		}

		_sshCommand?.Dispose();
		_sshCommand = null;

		try
		{
			if (_sshClient.IsConnected)
				_sshClient.Disconnect();
		}
		catch (Exception ex)
		{
			Logger.Debug($"Error disconnecting stale SSH client before restart: {ex.Message}");
		}
		_sshClient.Dispose();

		lock (_stopGate)
		{
			_stopped = false;
			_wasTransportDisconnect = false;
			ExitFailure = null;
		}

		var (freshSsh, freshConnectionInfo, freshResolvedIp, freshSessionVerifier) = ConnectVerifiedSshClient(
			_host,
			_port,
			_username,
			_password,
			_privateKeyPath,
			_hostKeyVerifier,
			_timeouts,
			onStep,
			cancellationToken);

		_sshClient = freshSsh;
		_connectionInfo = freshConnectionInfo;
		_resolvedIp = freshResolvedIp;
		_sessionHostKeyVerifier = freshSessionVerifier;
		_sshCrypto = CaptureSshCrypto(freshConnectionInfo);
		onCryptoUpdated?.Invoke(ConnectionCryptoSnapshot.CreatePendingSsh(_sshCrypto));

		DeployAndStart(_connectionInfo, _remoteDirectory!, _targetPlatformOverride, _remotePort, AllowUnsandboxedThumbnails, onStep, cancellationToken, onCryptoUpdated);
	}

	/// <summary>
	/// Records that the server went away. One report per deployment: a restart clears the flag, and a
	/// callback left over from a superseded deployment is ignored rather than reported as a second
	/// stop.
	/// </summary>
	private void NoteServerStopped(SshCommand command, Exception? failure)
	{
		bool sshConnected;
		try
		{
			sshConnected = _sshClient.IsConnected;
		}
		catch
		{
			sshConnected = false;
		}

		lock (_stopGate)
		{
			if (!ReferenceEquals(command, _sshCommand) || _stopped)
				return;

			_stopped = true;
			ExitFailure = failure;
			_wasTransportDisconnect = !sshConnected || ErrorCatalog.Classify(failure) == ErrorClass.Transport;
			_readyTcs.TrySetResult(null);
		}

		Logger.Error(failure is null
			? "The remote server stopped."
			: $"The remote server stopped: {failure.Message}");
		Stopped?.Invoke(this, EventArgs.Empty);
	}

	private RemoteServerHandle(
		SshClient sshClient,
		EphemeralCertificateSet? certificates,
		ISshHostKeyVerifier hostKeyVerifier,
		ISshHostKeyVerifier sessionHostKeyVerifier,
		string host,
		int port,
		string username,
		string? password,
		string? privateKeyPath,
		string resolvedIp,
		ConnectionTimeouts timeouts)
	{
		_sshClient = sshClient;
		_certificates = certificates;
		_hostKeyVerifier = hostKeyVerifier;
		_sessionHostKeyVerifier = sessionHostKeyVerifier;
		_host = host;
		_port = port;
		_username = username;
		_password = password;
		_privateKeyPath = privateKeyPath;
		_resolvedIp = resolvedIp;
		_timeouts = timeouts;
		_output = new ServerOutput(
			new CapturingLogger(LoggerFactory.CreateLogger("RemoteServerHandle.stdout")),
			new CapturingLogger(LoggerFactory.CreateLogger("RemoteServerHandle.stderr")));
	}

	/// <inheritdoc />
	public string GetRecentOutput(int lines = 20) => _output.GetRecentOutput(lines);

	internal static string ResolveHostIpAddress(string host)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(host);
		var trimmed = host.Trim();
		if (IPAddress.TryParse(trimmed, out var literal))
			return literal.ToString();

		var addresses = Dns.GetHostAddresses(trimmed);
		foreach (var address in addresses)
		{
			if (address.AddressFamily == AddressFamily.InterNetwork)
				return address.ToString();
		}
		foreach (var address in addresses)
		{
			if (address.AddressFamily == AddressFamily.InterNetworkV6)
				return address.ToString();
		}

		throw new SocketException((int)SocketError.HostNotFound);
	}

	public static RemoteServerHandle CreateRemoteServer(
		string host,
		int port,
		string username,
		string? password,
		string? privateKeyPath,
		string remoteDirectory = "~/.crabcommander/",
		string? targetPlatformOverride = null,
		int remotePort = 0,
		Action<string, string?>? onStep = null,
		CancellationToken cancellationToken = default,
		bool allowUnsandboxedThumbnails = false,
		ISshHostKeyVerifier? hostKeyVerifier = null,
		ConnectionTimeouts? timeouts = null,
		Action<ConnectionCryptoSnapshot>? onCryptoUpdated = null)
	{
		cancellationToken.ThrowIfCancellationRequested();
		var localCapabilities = RuntimeCapabilities.ProbeLocal();
		localCapabilities.EnsureLocalRequirementsMet();

		var verifier = hostKeyVerifier ?? CompositeSshHostKeyVerifier.CreateDefault();
		var effectiveTimeouts = timeouts ?? ConnectionTimeouts.Normal;

		var (sshClient, connectionInfo, resolvedIp, sessionVerifier) = ConnectVerifiedSshClient(
			host,
			port,
			username,
			password,
			privateKeyPath,
			verifier,
			effectiveTimeouts,
			onStep,
			cancellationToken);

		var handle = new RemoteServerHandle(
			sshClient,
			certificates: null,
			verifier,
			sessionVerifier,
			host,
			port,
			username,
			password,
			privateKeyPath,
			resolvedIp,
			effectiveTimeouts);
		handle._sshCrypto = CaptureSshCrypto(connectionInfo);
		onCryptoUpdated?.Invoke(ConnectionCryptoSnapshot.CreatePendingSsh(handle._sshCrypto));
		try
		{
			handle.DeployAndStart(connectionInfo, remoteDirectory, targetPlatformOverride, remotePort, allowUnsandboxedThumbnails, onStep, cancellationToken, onCryptoUpdated);
			return handle;
		}
		catch (Exception)
		{
			handle.Dispose();
			throw;
		}
	}

	private static (SshClient SshClient, ConnectionInfo ConnectionInfo, string ResolvedIp, ISshHostKeyVerifier SessionVerifier) ConnectVerifiedSshClient(
		string host,
		int port,
		string username,
		string? password,
		string? privateKeyPath,
		ISshHostKeyVerifier verifier,
		ConnectionTimeouts timeouts,
		Action<string, string?>? onStep,
		CancellationToken cancellationToken)
	{
		onStep?.Invoke("ssh-connect", $"{username}@{host}:{port}");
		var resolvedIp = ResolveHostIpAddress(host);
		Logger.Info($"Connecting to remote host {host}:{port} ({resolvedIp}) via SSH...");

		ConnectionInfo connectionInfo;
		if (!string.IsNullOrEmpty(privateKeyPath))
		{
			var privateKeyFile = new PrivateKeyFile(privateKeyPath);
			connectionInfo = new ConnectionInfo(resolvedIp, port, username, new PrivateKeyAuthenticationMethod(username, privateKeyFile));
		}
		else if (!string.IsNullOrEmpty(password))
		{
			connectionInfo = new ConnectionInfo(resolvedIp, port, username, new PasswordAuthenticationMethod(username, password));
		}
		else
		{
			throw new ArgumentException("Either a password or a private key path must be provided for authentication.");
		}

		connectionInfo.Timeout = timeouts.SshConnectTimeout;
		SshKeyExchangePolicy.ConfigurePostQuantumPreference(connectionInfo);
		verifier.ConfigureConnection(connectionInfo, host, port);

		string? acceptedKeyType = null;
		byte[]? acceptedKeyBlob = null;
		var sshClient = new SshClient(connectionInfo)
		{
			KeepAliveInterval = timeouts.SshKeepAliveInterval,
		};
		sshClient.HostKeyReceived += (_, e) =>
		{
			verifier.VerifyHostKey(host, port, resolvedIp, e);
			if (e.CanTrust)
			{
				acceptedKeyType = e.HostKeyName;
				acceptedKeyBlob = e.HostKey.ToArray();
			}
		};

		try
		{
			using (cancellationToken.Register(() =>
			{
				try { sshClient.Dispose(); } catch { }
			}))
			{
				sshClient.Connect();
			}
		}
		catch (Exception) when (cancellationToken.IsCancellationRequested)
		{
			try { sshClient.Dispose(); } catch { }
			throw new OperationCanceledException(cancellationToken);
		}
		catch
		{
			var rejection = verifier.TakeRejectionException();
			try { sshClient.Dispose(); } catch { }
			if (rejection is not null)
				throw rejection;
			throw;
		}

		cancellationToken.ThrowIfCancellationRequested();
		Logger.Info($"SSH connection established successfully (KEX: {connectionInfo.CurrentKeyExchangeAlgorithm ?? "unknown"}).");
		onStep?.Invoke("ssh-connect", $"{username}@{host}:{port} · KEX: {connectionInfo.CurrentKeyExchangeAlgorithm ?? "unknown"}");

		ISshHostKeyVerifier sessionVerifier = acceptedKeyType is not null && acceptedKeyBlob is not null
			? new SessionPinnedHostKeyVerifier(acceptedKeyType, acceptedKeyBlob)
			: verifier;

		return (sshClient, connectionInfo, resolvedIp, sessionVerifier);
	}

	private void DeployAndStart(
		ConnectionInfo connectionInfo,
		string remoteDirectory,
		string? targetPlatformOverride,
		int remotePort,
		bool allowUnsandboxedThumbnails,
		Action<string, string?>? onStep = null,
		CancellationToken cancellationToken = default,
		Action<ConnectionCryptoSnapshot>? onCryptoUpdated = null)
	{
		cancellationToken.ThrowIfCancellationRequested();

		// Kept so Restart can put this same deployment back up.
		_connectionInfo = connectionInfo;
		_remoteDirectory = remoteDirectory;
		_targetPlatformOverride = targetPlatformOverride;
		_remotePort = remotePort;
		AllowUnsandboxedThumbnails = allowUnsandboxedThumbnails;
		BoundRemotePort = 0;
		_remoteProcessId = null;
		_remotePidFilePath = null;
		var readyTcs = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
		_readyTcs = readyTcs;

		// 1. Eagerly probe remote host capabilities before compiling/uploading binaries.
		onStep?.Invoke("detect-platform", "Checking remote host capabilities");
		var remoteCapabilities = RemoteHostCapabilities.ProbeOverSsh(_sshClient);
		cancellationToken.ThrowIfCancellationRequested();
		_remoteCapabilities = remoteCapabilities;
		_remoteRuntimeCapabilities = null;
		Logger.Info($"Remote host capabilities: {remoteCapabilities.FormatSummary()}");
		remoteCapabilities.EnsureSupported(targetPlatformOverride);

		string rid = targetPlatformOverride ?? remoteCapabilities.DetectedRid;
		Logger.Info($"Target Platform RID: {rid}");
		onStep?.Invoke("detect-platform", $"Target platform: {rid}");

		// Resolve tilde (~) in remote directory to actual remote home directory path
		if (remoteDirectory.StartsWith("~"))
		{
			string remoteHome = !rid.StartsWith("win", StringComparison.OrdinalIgnoreCase)
				&& !string.IsNullOrWhiteSpace(remoteCapabilities.HomeDirectory)
				? remoteCapabilities.HomeDirectory
				: "/";

			if (remoteDirectory == "~" || remoteDirectory == "~/")
			{
				remoteDirectory = remoteHome;
			}
			else
			{
				var subPath = remoteDirectory.Substring(1).TrimStart('/', '\\');
				remoteDirectory = remoteHome.EndsWith('/') ? $"{remoteHome}{subPath}" : $"{remoteHome}/{subPath}";
			}
		}

		// 2. Locate pre-compressed remote server bundle (.tar.zst or .tar.gz) or fall back to dev binary/compile
		cancellationToken.ThrowIfCancellationRequested();
		var precompiledBundlePath = FindPrecompiledBundle(rid);
		var binaryName = rid.StartsWith("win") ? "Server.Grpc.exe" : "Server.Grpc";
		string remoteBinaryPath;

		if (precompiledBundlePath is not null)
		{
			onStep?.Invoke("prepare-binary", $"Deploying {rid} server bundle");
			remoteBinaryPath = DeployRemoteBundle(
				connectionInfo,
				rid,
				remoteDirectory,
				precompiledBundlePath,
				remoteCapabilities,
				onStep,
				cancellationToken);
		}
		else
		{
			onStep?.Invoke("prepare-binary", $"Preparing {rid} server binary");
			string localBinaryPath = PrepareLocalBinary(rid);
			Logger.Info($"Local binary prepared at: {localBinaryPath}");

			// 3. Ensure remote directory exists
			Logger.Info($"Ensuring remote directory exists: {remoteDirectory}");
			_sshClient.RunCommand($"mkdir -p \"{remoteDirectory}\"");

			// Normalize remote binary path
			remoteBinaryPath = remoteDirectory.EndsWith('/') ? $"{remoteDirectory}{binaryName}" : $"{remoteDirectory}/{binaryName}";

			// 4. Check hashes / sizes to avoid copy
			bool needsUpload = true;
			var localHash = CalculateFileHash(localBinaryPath);

			Logger.Info($"Checking remote binary existence and hash...");
			var remoteHash = GetRemoteFileHash(_sshClient, remoteBinaryPath, remoteCapabilities.HashTool);

			if (remoteHash != null && remoteHash.Equals(localHash, StringComparison.OrdinalIgnoreCase))
			{
				Logger.Info("Remote file matches local file hash. Skipping upload.");
				needsUpload = false;
				onStep?.Invoke("prepare-binary", "Remote binary matches local build");
			}
			else
			{
				// Sizes are reported, never trusted: an interrupted earlier deploy can leave a same-size
				// binary behind and no hash was comparable here, so upload rather than run a stale server.
				try
				{
					using var sftp = ConnectVerifiedSftpClient(connectionInfo);
					if (sftp.Exists(remoteBinaryPath))
					{
						var remoteSize = sftp.GetAttributes(remoteBinaryPath).Size;
						var localSize = new FileInfo(localBinaryPath).Length;
						Logger.Info(remoteSize == localSize
							? "Remote binary size matches local, but no hash was comparable; re-uploading to be sure the deployed binary is the current build."
							: $"Remote binary is {remoteSize} bytes, local is {localSize} bytes; uploading.");
					}
					sftp.Disconnect();
				}
				catch (SshHostKeyMismatchException)
				{
					throw;
				}
				catch (Exception ex)
				{
					Logger.Debug($"Failed SFTP size check before upload: {ex.Message}");
				}
			}

			// 5. Upload binary if needed
			cancellationToken.ThrowIfCancellationRequested();
			if (needsUpload)
			{
				onStep?.Invoke("prepare-binary", "Uploading server binary over SFTP");
				UploadBinary(_sshClient, connectionInfo, localBinaryPath, remoteBinaryPath, localHash, _sessionHostKeyVerifier, _host, _port, _resolvedIp, remoteCapabilities.HasGzip, remoteCapabilities.HashTool);
			}

			// 6. Make executable (Unix/macOS)
			if (!rid.StartsWith("win"))
			{
				Logger.Info("Setting execute permissions...");
				_sshClient.RunCommand(BuildChmodExecutableCommand(remoteBinaryPath));
			}
		}

		// 6a. Query the deployed server's exact .NET crypto/TLS capabilities before generating certificates.
		var localCapabilities = RuntimeCapabilities.ProbeLocal();
		var isWindows = rid.StartsWith("win", StringComparison.OrdinalIgnoreCase);
		var useInvariantGlobalization = !isWindows && !remoteCapabilities.HasLibIcu;
		var remoteSupportsMlDsa65 = remoteCapabilities.SupportsMlDsa65 ?? false;
		if (!isWindows)
		{
			if (RemoteHostCapabilities.TryProbeServerCapabilities(
					_sshClient,
					remoteBinaryPath,
					out var serverCaps,
					out var probeExitStatus,
					out var probeError,
					invariantGlobalization: useInvariantGlobalization)
				&& serverCaps is not null)
			{
				Logger.Info(
					$"Remote Server.Grpc capability check: tls13={serverCaps.SupportsTls13}, mldsa65={serverCaps.SupportsMlDsa65}, ecdsap384={serverCaps.SupportsEcdsaP384}, rid={serverCaps.RuntimeIdentifier ?? "unknown"}.");
				if (!serverCaps.SupportsTls13 || (!serverCaps.SupportsMlDsa65 && !serverCaps.SupportsEcdsaP384))
				{
					throw new PlatformNotSupportedException(
						$"Remote Server.Grpc reported unsupported TLS/crypto runtime on {remoteCapabilities.OsName} ({serverCaps.OsDescription ?? rid}).");
				}
				remoteSupportsMlDsa65 = serverCaps.SupportsMlDsa65;
				_remoteRuntimeCapabilities = serverCaps;
			}
			else if (RemoteHostCapabilities.CreateCapabilityProbeFailure(probeExitStatus, probeError, rid) is { } probeFailure)
			{
				Logger.Error($"Remote Server.Grpc capability check failed: {probeFailure.Message}");
				throw probeFailure;
			}
			else if (remoteCapabilities.SupportsMlDsa65 is null)
			{
				Logger.Info("Remote Server.Grpc --check-capabilities unavailable; conservatively using ECDSA P-384 certificates.");
			}
		}

		var certAlgorithm = EphemeralCertificateSet.SelectAlgorithm(localCapabilities.SupportsMlDsa65, remoteSupportsMlDsa65);
		Logger.Info(certAlgorithm == EphemeralCertificateAlgorithm.MlDsa65
			? "Negotiated post-quantum ML-DSA-65 ephemeral mTLS certificates."
			: $"Negotiated ECDSA P-384 fallback mTLS certificates (localMlDsa={localCapabilities.SupportsMlDsa65}, remoteMlDsa={remoteSupportsMlDsa65}).");

		var previousCertificates = _certificates;
		var certificates = EphemeralCertificateSet.Generate(certAlgorithm);
		_certificates = certificates;
		previousCertificates?.Dispose();
		onCryptoUpdated?.Invoke(GetCryptoSnapshot());

		// 6b. When deploying individual binaries (dev/test path), also deploy co-located Decoder.Worker.
		// Unified .tar.zst/.tar.gz bundles already include Decoder.Worker inside <remoteDir>/server/.
		if (precompiledBundlePath is null)
		{
			TryDeployOptionalDecoderWorker(connectionInfo, rid, remoteDirectory, onStep, cancellationToken, remoteCapabilities.HasGzip, remoteCapabilities.HashTool);
		}

		// 7. Launch remote process asynchronously
		cancellationToken.ThrowIfCancellationRequested();
		onStep?.Invoke("start-server", remotePort > 0 ? $"Launching remote server on port {remotePort}" : "Launching remote server");
		// The script records its own pid before exec'ing the server, so Dispose can end the process this
		// handle started: closing the exec channel does not reliably stop a process that has detached
		// from it, and a server left behind keeps holding its port.
		if (!isWindows)
		{
			SweepStalePidFiles(_sshClient, remoteBinaryPath);
			_remotePidFilePath = RemoteLaunchCommand.UniquePidFilePath(remoteBinaryPath);
		}
		var runCmd = RemoteLaunchCommand.Build(
			remoteBinaryPath,
			remotePort,
			isWindows,
			_remotePidFilePath,
			AllowUnsandboxedThumbnails,
			idleTimeoutSeconds: (int)_timeouts.ServerIdleTimeout.TotalSeconds,
			certTimeoutSeconds: (int)_timeouts.CertificateReadTimeout.TotalSeconds,
			invariantGlobalization: useInvariantGlobalization);
		Logger.Info($"Launching remote server with command: {runCmd}");
		_sshCommand = _sshClient.CreateCommand(runCmd);
		
		// Run command in background and pipe logs. This callback is the only place that learns the
		// remote command ended, so it is where an unexpected stop is noticed. The command is captured
		// rather than read from the field: by the time this fires, _sshCommand may already be a newer
		// deployment's command.
		var launchedCommand = _sshCommand;
		launchedCommand.BeginExecute(ar =>
		{
			try
			{
				launchedCommand.EndExecute(ar);
				Exception? exitFailure = launchedCommand.ExitStatus == RuntimeCapabilities.UnsupportedEnvironmentExitCode
					? new PlatformNotSupportedException(BuildUnsupportedExitMessage(_output.GetRecentOutput(5)))
					: null;
				NoteServerStopped(launchedCommand, exitFailure);
			}
			catch (Exception ex)
			{
				if (!_cts.IsCancellationRequested)
				{
					Logger.Error($"Remote command execution ended with error: {ex.Message}");
					NoteServerStopped(launchedCommand, ex);
				}
			}
		}, null);

		// Hand the server its half of the ephemeral mTLS material over the exec channel's standard
		// input, and keep the stream open for the lifetime of this handle so the server's stdin-EOF
		// watchdog exits cleanly if the SSH session drops without calling Dispose().
		_serverInputStream = _sshCommand.CreateInputStream();
		CertificateFrame.Write(_serverInputStream,
			certificates.ServerCertificatePem,
			certificates.ServerPrivateKeyPem,
			certificates.ClientCertificatePem);

		// Pipe stdout and stderr asynchronously and watch stdout for CRABCOMMANDER_SERVER_READY[:port].
		var tail = string.Empty;
		var tailLock = new object();
		StreamLogger.StartLogStream(_output.StandardOutput, _sshCommand.OutputStream, _cts.Token, chunk =>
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
					readyTcs.TrySetResult(boundPort);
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
		StreamLogger.StartLogStream(_output.StandardError, _sshCommand.ExtendedOutputStream, _cts.Token);

		var actualRemotePort = remotePort;
		if (actualRemotePort == 0)
		{
			int? boundPort = null;
			using var waitReadyCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, cancellationToken);
			try
			{
				boundPort = readyTcs.Task
					.WaitAsync(FileGrpcClient.DefaultConnectTimeout, waitReadyCts.Token)
					.GetAwaiter()
					.GetResult();
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw new OperationCanceledException(cancellationToken);
			}
			catch (OperationCanceledException)
			{
			}
			catch (TimeoutException)
			{
			}

			cancellationToken.ThrowIfCancellationRequested();

			if (HasStopped || boundPort is not int parsedPort || parsedPort <= 0)
			{
				var recentOutput = _output.GetRecentOutput();
				var reason = HasStopped
					? "The remote server exited before reporting a listening port."
					: $"The remote server did not report a listening port within {FileGrpcClient.DefaultConnectTimeout.TotalSeconds:0.#} seconds.";
				var details = string.IsNullOrWhiteSpace(recentOutput)
					? string.Empty
					: $"{Environment.NewLine}{Environment.NewLine}What the server itself printed:{Environment.NewLine}{recentOutput.TrimEnd()}";
				throw new StartupException(
					$"{reason}{details}{Environment.NewLine}{Environment.NewLine}Its full output is in the log:{Environment.NewLine}{LoggerFactory.LogFilePath}",
					ExitFailure);
			}

			actualRemotePort = parsedPort;
		}

		BoundRemotePort = actualRemotePort;

		if (_remotePidFilePath != null)
			_remoteProcessId = ReadRemotePid(cancellationToken);

		// 8. Setup SSH Tunneling
		int localPort = GetFreeLocalPort();
		Logger.Info($"Setting up SSH local port forward: 127.0.0.1:{localPort} -> 127.0.0.1:{actualRemotePort}");
		_forwardedPort = new ForwardedPortLocal("127.0.0.1", (uint)localPort, "127.0.0.1", (uint)actualRemotePort);
		_sshClient.AddForwardedPort(_forwardedPort);
		_forwardedPort.Start();

		ConnectionUri = $"https://127.0.0.1:{localPort}";
		Logger.Info($"Remote server setup successfully. Client can connect to {ConnectionUri}");
	}

	private static void SweepStalePidFiles(SshClient ssh, string remoteBinaryPath)
	{
		try
		{
			var sweep = $"/bin/sh -c 'for f in \"{remoteBinaryPath}\".*.pid; do [ -e \"$f\" ] || continue; pid=$(cat \"$f\" 2>/dev/null); if [ -z \"$pid\" ] || ! kill -0 \"$pid\" 2>/dev/null; then rm -f \"$f\"; fi; done'";
			ssh.RunCommand(sweep);
		}
		catch (Exception ex)
		{
			Logger.Debug($"Stale PID file sweep skipped: {ex.Message}");
		}
	}

	private SftpClient ConnectVerifiedSftpClient(ConnectionInfo connectionInfo) =>
		ConnectVerifiedSftpClient(connectionInfo, _sessionHostKeyVerifier, _host, _port, _resolvedIp);

	private static SftpClient ConnectVerifiedSftpClient(
		ConnectionInfo connectionInfo,
		ISshHostKeyVerifier verifier,
		string host,
		int port,
		string resolvedIp)
	{
		verifier.ConfigureConnection(connectionInfo, host, port);
		var sftp = new SftpClient(connectionInfo);
		sftp.HostKeyReceived += (_, e) => verifier.VerifyHostKey(host, port, resolvedIp, e);
		try
		{
			sftp.Connect();
			return sftp;
		}
		catch
		{
			var rejection = verifier.TakeRejectionException();
			sftp.Dispose();
			if (rejection is not null)
				throw rejection;
			throw;
		}
	}

	/// <summary>
	/// Confirms a staged upload arrived intact before it replaces the deployed binary. Prefers a remote
	/// hash; when the remote has no hashing tool it falls back to a size check and says so in the log.
	/// </summary>
	private static void VerifyUploadedBinary(
		SshClient ssh,
		ConnectionInfo connectionInfo,
		string stagingPath,
		string localBinaryPath,
		string localHash,
		ISshHostKeyVerifier verifier,
		string host,
		int port,
		string resolvedIp,
		string? knownHashTool = null)
	{
		var remoteHash = GetRemoteFileHash(ssh, stagingPath, knownHashTool);
		if (remoteHash != null)
		{
			if (!remoteHash.Equals(localHash, StringComparison.OrdinalIgnoreCase))
				throw new InvalidOperationException($"Uploaded binary at {stagingPath} hashes to {remoteHash}, expected {localHash}; the transfer was discarded.");
			return;
		}

		try
		{
			using var sftp = ConnectVerifiedSftpClient(connectionInfo, verifier, host, port, resolvedIp);
			var remoteSize = sftp.GetAttributes(stagingPath).Size;
			sftp.Disconnect();
			var localSize = new FileInfo(localBinaryPath).Length;
			if (remoteSize != localSize)
				throw new InvalidOperationException($"Uploaded binary at {stagingPath} is {remoteSize} bytes, expected {localSize}; the transfer was discarded.");
			Logger.Info("Remote has no hashing tool available; the upload was verified by size only.");
		}
		catch (InvalidOperationException)
		{
			throw;
		}
		catch (SshHostKeyMismatchException)
		{
			throw;
		}
		catch (Exception ex)
		{
			Logger.Info($"Could not verify the upload: no usable remote hash and the SFTP size check failed ({ex.Message}).");
		}
	}

	/// <summary>
	/// Copies the local binary to the remote host and only then moves it over the deployed path, so a
	/// truncated or interrupted transfer can never leave a binary that a later run would trust.
	/// The payload is gzipped whenever the remote has a gzip to undo it: measured against the dropbear
	/// fixture, SSH.NET's sftp is the slow part (17 MB/s here, against 60 MB/s for OpenSSH's own sftp),
	/// and 40 MB compressing to 22 MB uploads and verifies faster than sending it raw
	/// (Tests/Integration/TransferThroughputProbeTests.cs).
	/// </summary>
	private static void UploadBinary(
		SshClient ssh,
		ConnectionInfo connectionInfo,
		string localBinaryPath,
		string remoteBinaryPath,
		string localHash,
		ISshHostKeyVerifier verifier,
		string host,
		int port,
		string resolvedIp,
		bool? knownHasGzip = null,
		string? knownHashTool = null)
	{
		var stagingPath = $"{remoteBinaryPath}.staging-{Guid.NewGuid():N}";
		var useGzip = knownHasGzip ?? (ssh.RunCommand("command -v gzip").ExitStatus == 0);
		string? localCompressedPath = null;

		try
		{
			var localUploadPath = localBinaryPath;
			if (useGzip)
			{
				localCompressedPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.gz");
				CompressFile(localBinaryPath, localCompressedPath);
				localUploadPath = localCompressedPath;
			}

			Logger.Info($"Uploading binary to staging path {stagingPath}{(useGzip ? " (gzipped)" : " (raw: remote has no gzip)")}...");
			using (var sftp = ConnectVerifiedSftpClient(connectionInfo, verifier, host, port, resolvedIp))
			{
				using var localStream = File.OpenRead(localUploadPath);
				sftp.UploadFile(localStream, stagingPath, true);
				sftp.Disconnect();
			}

			if (useGzip)
			{
				var inflated = ssh.RunCommand($"gzip -d -c \"{stagingPath}\" > \"{stagingPath}.raw\" && mv -f \"{stagingPath}.raw\" \"{stagingPath}\"");
				if (inflated.ExitStatus != 0)
					throw new InvalidOperationException($"Remote gzip could not expand {stagingPath}: {inflated.Error}");
			}

			VerifyUploadedBinary(ssh, connectionInfo, stagingPath, localBinaryPath, localHash, verifier, host, port, resolvedIp, knownHashTool);
			ssh.RunCommand($"mv -f \"{stagingPath}\" \"{remoteBinaryPath}\"");
			Logger.Info("Upload completed and verified.");
		}
		catch
		{
			ssh.RunCommand($"rm -f \"{stagingPath}\" \"{stagingPath}.raw\"");
			throw;
		}
		finally
		{
			if (localCompressedPath != null)
			{
				try { File.Delete(localCompressedPath); } catch { }
			}
		}
	}

	private static void CompressFile(string sourcePath, string targetPath)
	{
		using var source = File.OpenRead(sourcePath);
		using var target = File.Create(targetPath);
		using var gzip = new System.IO.Compression.GZipStream(target, System.IO.Compression.CompressionLevel.Fastest);
		source.CopyTo(gzip);
	}

	private static string PrepareLocalBinary(string rid)
	{
		// Try finding precompiled binary first
		var precompiled = FindPrecompiledBinary(rid);
		if (precompiled != null)
			return precompiled;

		// Check if source code exists to compile
		var sourceProj = FindSourceProject();
		if (sourceProj != null)
		{
			return CompileServer(sourceProj, rid);
		}

		throw new FileNotFoundException($"Could not find precompiled server binary for RID '{rid}', and the Server.Grpc source project is not available for compilation.");
	}

	private static string? FindSourceProject()
	{
		var dir = AppDomain.CurrentDomain.BaseDirectory;
		while (dir != null)
		{
			var projPath = Path.Combine(dir, "Server.Grpc", "Server.Grpc.csproj");
			if (File.Exists(projPath))
				return projPath;
			var parent = Path.GetDirectoryName(dir);
			if (parent == dir) break;
			dir = parent;
		}
		return null;
	}

	internal static string? FindPrecompiledBundle(string rid, string? baseDirectory = null)
	{
		var baseDir = baseDirectory ?? AppDomain.CurrentDomain.BaseDirectory;
		var serverBinariesDir = Path.Combine(baseDir, "ServerBinaries");
		var zstPath = Path.Combine(serverBinariesDir, $"{rid}.tar.zst");
		if (File.Exists(zstPath))
			return zstPath;

		var gzPath = Path.Combine(serverBinariesDir, $"{rid}.tar.gz");
		return File.Exists(gzPath) ? gzPath : null;
	}

	internal static void TranscodeZstToGzip(string sourceZstPath, string targetTarGzPath)
	{
		using var source = File.OpenRead(sourceZstPath);
		using var zstd = new ZstdSharp.DecompressionStream(source, bufferSize: 0, checkEndOfStream: true, leaveOpen: false);
		using var target = File.Create(targetTarGzPath);
		using var gzip = new System.IO.Compression.GZipStream(target, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: false);
		zstd.CopyTo(gzip);
	}

	internal static string ReadOrComputeBundleHash(string bundlePath)
	{
		var shaPath = bundlePath + ".sha256";
		if (File.Exists(shaPath))
		{
			var raw = File.ReadAllText(shaPath).Trim();
			var token = raw.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
			if (token is { Length: 64 } && token.All(Uri.IsHexDigit))
			{
				return token.ToLowerInvariant();
			}
		}

		return CalculateFileHash(bundlePath);
	}

	private string DeployRemoteBundle(
		ConnectionInfo connectionInfo,
		string rid,
		string remoteDirectory,
		string bundlePath,
		RemoteHostCapabilities remoteCapabilities,
		Action<string, string?>? onStep,
		CancellationToken cancellationToken) =>
		DeployRemoteBundleCore(
			_sshClient,
			connectionInfo,
			_sessionHostKeyVerifier,
			_host,
			_port,
			_resolvedIp,
			rid,
			remoteDirectory,
			bundlePath,
			remoteCapabilities,
			onStep,
			cancellationToken);

	internal static string DeployRemoteBundleCore(
		SshClient sshClient,
		ConnectionInfo connectionInfo,
		ISshHostKeyVerifier verifier,
		string host,
		int port,
		string resolvedIp,
		string rid,
		string remoteDirectory,
		string bundlePath,
		RemoteHostCapabilities remoteCapabilities,
		Action<string, string?>? onStep,
		CancellationToken cancellationToken)
	{
		var isZstBundle = bundlePath.EndsWith(".tar.zst", StringComparison.OrdinalIgnoreCase);
		var extractAsZst = isZstBundle && remoteCapabilities.HasZstd;

		if (!remoteCapabilities.HasTar || (!extractAsZst && !remoteCapabilities.HasGzip))
		{
			throw new StartupException(
				isZstBundle
					? $"Remote Linux host ({remoteCapabilities.OsName}/{remoteCapabilities.Architecture}) requires 'tar' and either 'zstd' or 'gzip' to extract the CrabCommander server bundle."
					: $"Remote Linux host ({remoteCapabilities.OsName}/{remoteCapabilities.Architecture}) requires 'tar' and 'gzip' to extract the CrabCommander server bundle.");
		}

		var normalizedDir = remoteDirectory.TrimEnd('/');
		if (string.IsNullOrEmpty(normalizedDir))
		{
			normalizedDir = "/";
		}

		var serverDir = normalizedDir == "/" ? "/server" : $"{normalizedDir}/server";
		var remoteBinaryPath = $"{serverDir}/Server.Grpc";
		var remoteHashFile = $"{serverDir}/.bundle.sha256";

		var mkdirCmd = sshClient.RunCommand(BuildPosixShellCommand("mkdir -p -- \"$1\"", normalizedDir));
		if (mkdirCmd.ExitStatus != 0)
		{
			throw new StartupException($"Could not create remote directory '{normalizedDir}': {mkdirCmd.Error?.Trim()}");
		}

		EnsureRemoteDirectoryExecutable(sshClient, normalizedDir);

		var localHash = ReadOrComputeBundleHash(bundlePath);
		var remoteHashCmd = sshClient.RunCommand(BuildPosixShellCommand("cat -- \"$1\" 2>/dev/null || true", remoteHashFile));
		var remoteHash = remoteHashCmd.Result.Trim().ToLowerInvariant();

		if (remoteHash == localHash)
		{
			var binariesExist = sshClient.RunCommand(BuildPosixShellCommand("test -x \"$1/Server.Grpc\" && test -x \"$1/Decoder.Worker\"", serverDir));
			if (binariesExist.ExitStatus == 0)
			{
				Logger.Info("Remote server bundle matches local build hash. Skipping upload.");
				onStep?.Invoke("prepare-binary", "Remote server bundle matches local build");
				return remoteBinaryPath;
			}
		}

		cancellationToken.ThrowIfCancellationRequested();
		onStep?.Invoke("prepare-binary", "Uploading pre-compressed server + decoder bundle over SFTP");

		var stagingExt = extractAsZst ? ".tar.zst" : ".tar.gz";
		var stagingArchive = normalizedDir == "/"
			? $"/server{stagingExt}.staging-{Guid.NewGuid():N}"
			: $"{normalizedDir}/server{stagingExt}.staging-{Guid.NewGuid():N}";
		var stagingDir = normalizedDir == "/"
			? $"/server.staging-{Guid.NewGuid():N}"
			: $"{normalizedDir}/server.staging-{Guid.NewGuid():N}";
		var oldDir = normalizedDir == "/" ? "/server.old" : $"{normalizedDir}/server.old";
		string? tempTranscodedPath = null;

		try
		{
			var uploadPath = bundlePath;
			var uploadHash = localHash;
			if (isZstBundle && !remoteCapabilities.HasZstd)
			{
				onStep?.Invoke("prepare-binary", "Transcoding server bundle from zstd to gzip for remote host");
				Logger.Info("Remote host lacks 'zstd'; transcoding .tar.zst server bundle to temporary .tar.gz before upload.");
				tempTranscodedPath = Path.Combine(Path.GetTempPath(), $"cc-bundle-{Guid.NewGuid():N}.tar.gz");
				TranscodeZstToGzip(bundlePath, tempTranscodedPath);
				uploadPath = tempTranscodedPath;
				uploadHash = CalculateFileHash(tempTranscodedPath);
			}

			using (var sftp = ConnectVerifiedSftpClient(connectionInfo, verifier, host, port, resolvedIp))
			{
				using var stream = File.OpenRead(uploadPath);
				sftp.UploadFile(stream, stagingArchive, true);
				sftp.Disconnect();
			}

			VerifyUploadedBinary(sshClient, connectionInfo, stagingArchive, uploadPath, uploadHash, verifier, host, port, resolvedIp, remoteCapabilities.HashTool);

			onStep?.Invoke("prepare-binary", "Extracting server + decoder bundle on remote host");
			var extractCmd = sshClient.RunCommand(BuildBundleExtractCommand(stagingDir, stagingArchive, localHash, oldDir, serverDir, isZstd: extractAsZst));
			if (extractCmd.ExitStatus != 0)
			{
				throw new StartupException($"Failed to extract remote server bundle in '{normalizedDir}': {extractCmd.Error?.Trim()}");
			}

			Logger.Info($"Deployed unified {rid} Server.Grpc + Decoder.Worker bundle to '{serverDir}'.");
			return remoteBinaryPath;
		}
		catch
		{
			try
			{
				sshClient.RunCommand(BuildPosixShellCommand("rm -rf -- \"$1\" \"$2\" \"$3\"", stagingArchive, stagingDir, $"{stagingDir}.tar"));
			}
			catch
			{
			}
			throw;
		}
		finally
		{
			if (tempTranscodedPath is not null)
			{
				try { File.Delete(tempTranscodedPath); } catch { }
			}
		}
	}

	internal static string BuildPosixShellCommand(string script, params string[] args)
	{
		if (args.Length == 0)
		{
			return $"/bin/sh -c {SingleQuoteShell(script)}";
		}

		var quotedArgs = string.Join(' ', args.Select(SingleQuoteShell));
		return $"/bin/sh -c {SingleQuoteShell(script)} _ {quotedArgs}";
	}

	internal static string BuildBundleExtractCommand(
		string stagingDir,
		string stagingArchive,
		string localHash,
		string oldDir,
		string serverDir,
		bool isZstd = false)
	{
		var extractStep = isZstd
			? "zstd -d -f -q -o \"$1.tar\" -- \"$2\" && tar -xf \"$1.tar\" -C \"$1\" && rm -f -- \"$1.tar\""
			: "tar -xzf \"$2\" -C \"$1\"";
		var script =
			"mkdir -p -- \"$1\" && " +
			extractStep + " && " +
			"chmod -- +x \"$1/Server.Grpc\" \"$1/Decoder.Worker\" && " +
			"printf '%s\\n' \"$3\" > \"$1/.bundle.sha256\" && " +
			"rm -f -- \"$2\" && " +
			"rm -rf -- \"$4\" && " +
			"(mv -- \"$5\" \"$4\" 2>/dev/null || true) && " +
			"mv -- \"$1\" \"$5\" && " +
			"rm -rf -- \"$4\"";
		return BuildPosixShellCommand(script, stagingDir, stagingArchive, localHash, oldDir, serverDir);
	}

	internal static string BuildExecutableProbeCommand(string remoteDirectory)
	{
		const string script =
			"probe=\"${1%/}/.cc-exec-probe-$$\"; " +
			"printf '#!/bin/sh\\nexit 0\\n' > \"$probe\" && " +
			"chmod -- +x \"$probe\" && " +
			"\"$probe\"; rc=$?; rm -f -- \"$probe\"; exit $rc";
		return BuildPosixShellCommand(script, remoteDirectory);
	}

	internal static string BuildChmodExecutableCommand(string remotePath) =>
		BuildPosixShellCommand("chmod -- +x \"$1\"", remotePath);

	private static void EnsureRemoteDirectoryExecutable(SshClient ssh, string remoteDirectory)
	{
		var result = ssh.RunCommand(BuildExecutableProbeCommand(remoteDirectory));
		if (result.ExitStatus != 0)
		{
			throw new StartupException(
				$"Remote directory '{remoteDirectory}' is not writable or is mounted 'noexec' (exit {result.ExitStatus}: {result.Error?.Trim()}). " +
				"Choose an executable Remote Deployment Directory in Advanced Settings (for example '/tmp/.crabcommander').");
		}
	}

	private static string SingleQuoteShell(string script) => $"'{script.Replace("'", "'\\''")}'";

	private static string? FindPrecompiledBinary(string rid)
	{
		var baseDir = AppDomain.CurrentDomain.BaseDirectory;
		var binaryName = rid.StartsWith("win") ? "Server.Grpc.exe" : "Server.Grpc";
		var path = Path.Combine(baseDir, "ServerBinaries", rid, binaryName);
		return File.Exists(path) ? path : null;
	}

	internal static string? FindDecoderWorkerSourceProject()
	{
		var dir = AppDomain.CurrentDomain.BaseDirectory;
		while (dir != null)
		{
			var projPath = Path.Combine(dir, "Decoder.Worker", "Decoder.Worker.csproj");
			if (File.Exists(projPath))
				return projPath;
			var parent = Path.GetDirectoryName(dir);
			if (parent == dir) break;
			dir = parent;
		}
		return null;
	}

	internal static string? FindPrecompiledDecoderWorker(string rid)
	{
		var baseDir = AppDomain.CurrentDomain.BaseDirectory;
		var binaryName = rid.StartsWith("win") ? "Decoder.Worker.exe" : "Decoder.Worker";
		var path = Path.Combine(baseDir, "ServerBinaries", rid, binaryName);
		return File.Exists(path) ? path : null;
	}

	private static string CompileDecoderWorker(string projectPath, string rid) =>
		PublishSelfContainedBinary(projectPath, rid, $"{rid}-worker", "Decoder.Worker", "Decoder.Worker ");

	private void TryDeployOptionalDecoderWorker(
		ConnectionInfo connectionInfo,
		string rid,
		string remoteDirectory,
		Action<string, string?>? onStep,
		CancellationToken cancellationToken,
		bool? knownHasGzip = null,
		string? knownHashTool = null)
	{
		try
		{
			cancellationToken.ThrowIfCancellationRequested();
			var localWorkerPath = FindPrecompiledDecoderWorker(rid);
			if (localWorkerPath is null)
			{
				var workerProj = FindDecoderWorkerSourceProject();
				if (workerProj is not null)
				{
					onStep?.Invoke("prepare-binary", $"Preparing {rid} thumbnail worker");
					localWorkerPath = CompileDecoderWorker(workerProj, rid);
				}
			}

			if (localWorkerPath is null)
			{
				Logger.Warn($"No precompiled Decoder.Worker or source project found for RID '{rid}'; remote server-side thumbnails will be unavailable.");
				return;
			}

			var workerName = rid.StartsWith("win") ? "Decoder.Worker.exe" : "Decoder.Worker";
			var remoteWorkerPath = remoteDirectory.EndsWith('/') ? $"{remoteDirectory}{workerName}" : $"{remoteDirectory}/{workerName}";
			var localHash = CalculateFileHash(localWorkerPath);
			var remoteHash = GetRemoteFileHash(_sshClient, remoteWorkerPath, knownHashTool);
			if (remoteHash is null || !remoteHash.Equals(localHash, StringComparison.OrdinalIgnoreCase))
			{
				onStep?.Invoke("prepare-binary", "Uploading thumbnail worker over SFTP");
				Logger.Info($"Uploading optional remote Decoder.Worker binary to '{remoteWorkerPath}'...");
				UploadBinary(_sshClient, connectionInfo, localWorkerPath, remoteWorkerPath, localHash, _sessionHostKeyVerifier, _host, _port, _resolvedIp, knownHasGzip, knownHashTool);
			}

			if (!rid.StartsWith("win"))
			{
				_sshClient.RunCommand(BuildChmodExecutableCommand(remoteWorkerPath));
			}
		}
		catch (OperationCanceledException)
		{
			throw;
		}
		catch (SshHostKeyMismatchException)
		{
			throw;
		}
		catch (Exception ex)
		{
			Logger.Warn($"Optional Decoder.Worker deployment skipped; server-side thumbnail generation will be unavailable: {ex.Message}");
		}
	}

	private static string CompileServer(string projectPath, string rid) =>
		PublishSelfContainedBinary(projectPath, rid, rid, "Server.Grpc", string.Empty);

	private static string PublishSelfContainedBinary(
		string projectPath,
		string rid,
		string outputSubdir,
		string binaryBaseName,
		string errorPrefix)
	{
		var tempOutDir = Path.Combine(Path.GetTempPath(), "CrabCommanderPublish", outputSubdir);
		if (System.IO.Directory.Exists(tempOutDir))
		{
			try
			{
				System.IO.Directory.Delete(tempOutDir, true);
			}
			catch { }
		}
		System.IO.Directory.CreateDirectory(tempOutDir);

		Logger.Info($"Compiling {binaryBaseName} binary for RID '{rid}' using dotnet publish...");

		var startInfo = new ProcessStartInfo
		{
			FileName = "dotnet",
			Arguments = $"publish \"{projectPath}\" -c Release -r {rid} -p:PublishSingleFile=true -p:SelfContained=true -p:IncludeNativeLibrariesForSelfExtract=true -p:UseSharedCompilation=false --disable-build-servers -nodeReuse:false -o \"{tempOutDir}\"",
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
			CreateNoWindow = true
		};

		using var proc = Process.Start(startInfo);
		if (proc == null)
			throw new Exception($"Failed to start {errorPrefix}dotnet publish process.");

		var stdoutTask = proc.StandardOutput.ReadToEndAsync();
		var stderrTask = proc.StandardError.ReadToEndAsync();
		proc.WaitForExit();
		// Bound pipe drain in case a background build server inherited the stdout/stderr descriptors.
		Task.WhenAll(stdoutTask, stderrTask).Wait(TimeSpan.FromSeconds(2));
		var stdout = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : string.Empty;
		var stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : string.Empty;

		if (proc.ExitCode != 0)
		{
			var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
			Logger.Error($"{binaryBaseName} compilation failed: {detail}");
			throw new Exception($"{errorPrefix}dotnet publish failed with exit status {proc.ExitCode}: {detail}");
		}

		var binaryName = rid.StartsWith("win") ? $"{binaryBaseName}.exe" : binaryBaseName;
		var binaryPath = Path.Combine(tempOutDir, binaryName);
		if (!File.Exists(binaryPath))
			throw new FileNotFoundException($"Compiled {binaryBaseName} binary not found at expected output path: {binaryPath}");

		return binaryPath;
	}

	private static string CalculateFileHash(string filePath)
	{
		using var sha256 = SHA256.Create();
		using var stream = File.OpenRead(filePath);
		var hashBytes = sha256.ComputeHash(stream);
		var sb = new StringBuilder();
		foreach (var b in hashBytes)
			sb.Append(b.ToString("x2"));
		return sb.ToString();
	}

	private static SshNegotiatedCryptoInfo CaptureSshCrypto(ConnectionInfo connectionInfo) =>
		new(
			KeyExchangeAlgorithm: connectionInfo.CurrentKeyExchangeAlgorithm,
			HostKeyAlgorithm: connectionInfo.CurrentHostKeyAlgorithm,
			ClientEncryption: connectionInfo.CurrentClientEncryption,
			ServerEncryption: connectionInfo.CurrentServerEncryption,
			ClientHmac: connectionInfo.CurrentClientHmacAlgorithm,
			ServerHmac: connectionInfo.CurrentServerHmacAlgorithm);

	private static string BuildUnsupportedExitMessage(string recentOutput)
	{
		var trimmed = recentOutput?.Trim();
		return string.IsNullOrWhiteSpace(trimmed)
			? "The remote server exited because the host does not meet TLS 1.3 or cryptography requirements."
			: trimmed;
	}

	private static string? GetRemoteFileHash(SshClient ssh, string remotePath, string? knownHashTool = null)
	{
		if (string.Equals(knownHashTool, "shasum", StringComparison.OrdinalIgnoreCase))
			return TryGetHashWithShasum(ssh, remotePath) ?? TryGetHashWithSha256Sum(ssh, remotePath);

		if (string.Equals(knownHashTool, "sha256sum", StringComparison.OrdinalIgnoreCase))
			return TryGetHashWithSha256Sum(ssh, remotePath) ?? TryGetHashWithShasum(ssh, remotePath);

		if (TryGetHashWithSha256Sum(ssh, remotePath) is { } linuxHash)
			return linuxHash;

		if (TryGetHashWithShasum(ssh, remotePath) is { } macHash)
			return macHash;

		// Try certutil (Windows)
		try
		{
			var cmd = ssh.RunCommand($"certutil -hashfile \"{remotePath}\" SHA256");
			if (cmd.ExitStatus == 0)
			{
				var lines = cmd.Result.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
				if (lines.Length >= 2)
				{
					var hash = lines[1].Replace(" ", "").Trim().ToLower();
					if (hash.Length == 64)
						return hash;
				}
			}
		}
		catch { }

		return null;
	}

	private static string? TryGetHashWithSha256Sum(SshClient ssh, string remotePath)
	{
		try
		{
			var cmd = ssh.RunCommand($"sha256sum \"{remotePath}\"");
			if (cmd.ExitStatus == 0)
			{
				var parts = cmd.Result.Split(' ', StringSplitOptions.RemoveEmptyEntries);
				if (parts.Length > 0 && parts[0].Length == 64)
					return parts[0].Trim().ToLower();
			}
		}
		catch { }

		return null;
	}

	private static string? TryGetHashWithShasum(SshClient ssh, string remotePath)
	{
		try
		{
			var cmd = ssh.RunCommand($"shasum -a 256 \"{remotePath}\"");
			if (cmd.ExitStatus == 0)
			{
				var parts = cmd.Result.Split(' ', StringSplitOptions.RemoveEmptyEntries);
				if (parts.Length > 0 && parts[0].Length == 64)
					return parts[0].Trim().ToLower();
			}
		}
		catch { }

		return null;
	}

	private static int GetFreeLocalPort()
	{
		var listener = new TcpListener(IPAddress.Loopback, 0);
		listener.Start();
		int port = ((IPEndPoint)listener.LocalEndpoint).Port;
		listener.Stop();
		return port;
	}

	/// <summary>
	/// Reads the pid the launch shell recorded, waiting briefly for it to appear. Without it there is
	/// nothing to reap on dispose, so the failure is logged rather than fatal.
	/// </summary>
	private int? ReadRemotePid(CancellationToken cancellationToken = default)
	{
		var deadline = DateTime.UtcNow.AddSeconds(5);
		while (DateTime.UtcNow < deadline && !HasStopped && !cancellationToken.IsCancellationRequested)
		{
			try
			{
				var command = _sshClient.RunCommand($"cat \"{_remotePidFilePath}\" 2>/dev/null");
				if (command.ExitStatus == 0 && int.TryParse(command.Result.Trim(), out var pid) && pid > 0)
					return pid;
			}
			catch (Exception ex)
			{
				Logger.Debug($"Waiting for {_remotePidFilePath}: {ex.Message}");
			}

			Thread.Sleep(50);
		}

		cancellationToken.ThrowIfCancellationRequested();
		Logger.Info($"No pid was recorded at {_remotePidFilePath}; the remote server will not be reaped on dispose.");
		return null;
	}

	private void CloseServerInputStream()
	{
		var stream = Interlocked.Exchange(ref _serverInputStream, null);
		if (stream is null)
			return;

		try
		{
			stream.Dispose();
		}
		catch (Exception ex)
		{
			Logger.Debug($"Error closing remote server input stream: {ex.Message}");
		}
	}

	/// <summary>
	/// Ends the remote server process, politely first and forcibly if it does not go. Disposal runs on
	/// cleanup paths, so failures are logged instead of thrown.
	/// </summary>
	private void StopRemoteProcess()
	{
		if (_remoteProcessId is not int pid || _sshClient is not { IsConnected: true })
			return;

		try
		{
			Logger.Info($"Stopping remote server process {pid}...");
			_sshClient.RunCommand($"kill {pid} 2>/dev/null");

			var deadline = DateTime.UtcNow.AddSeconds(5);
			while (DateTime.UtcNow < deadline && RemoteProcessExists(pid))
				Thread.Sleep(100);

			if (RemoteProcessExists(pid))
			{
				Logger.Info($"Remote process {pid} is still running; sending SIGKILL.");
				_sshClient.RunCommand($"kill -9 {pid} 2>/dev/null");
			}

			if (!string.IsNullOrEmpty(_remotePidFilePath))
				_sshClient.RunCommand($"rm -f \"{_remotePidFilePath}\"");
		}
		catch (Exception ex)
		{
			Logger.Info($"Could not stop remote process {pid}: {ex.Message}");
		}
	}

	private bool RemoteProcessExists(int pid)
	{
		try
		{
			return _sshClient.RunCommand($"kill -0 {pid} 2>/dev/null").ExitStatus == 0;
		}
		catch (Exception)
		{
			return false;
		}
	}

	/// <summary>Disposal is not repeatable: the first call tears down the connection and its token source.</summary>
	private int _disposed;

	private async ValueTask DisposeAsyncCore()
	{
		// Dispose is reachable twice - a using block plus an explicit call, or a caller cleaning up after
		// a failed deploy - and cancelling or disposing the token source a second time throws.
		if (Interlocked.Exchange(ref _disposed, 1) != 0)
			return;

		Logger.Info("Shutting down remote server handle...");
		_cts.Cancel();

		CloseServerInputStream();
		StopRemoteProcess();

		// Cancel remote execution by disposing command channel
		if (_sshCommand != null)
		{
			try
			{
				_sshCommand.Dispose();
			}
			catch (Exception ex)
			{
				Logger.Debug($"Error disposing remote command channel: {ex.Message}");
			}
		}

		if (_forwardedPort != null)
		{
			try
			{
				_forwardedPort.Stop();
			}
			catch (Exception ex)
			{
				Logger.Debug($"Error stopping forwarded port: {ex.Message}");
			}
		}

		if (_sshClient != null)
		{
			try
			{
				_sshClient.Disconnect();
				_sshClient.Dispose();
			}
			catch (Exception ex)
			{
				Logger.Debug($"Error disconnecting SSH client: {ex.Message}");
			}
		}

		_certificates?.Dispose();
		_cts.Dispose();
		Logger.Info("Remote server handle disposed.");
		await Task.CompletedTask.ConfigureAwait(false);
	}

	public async ValueTask DisposeAsync()
	{
		await DisposeAsyncCore().ConfigureAwait(false);
		GC.SuppressFinalize(this);
	}

	public void Dispose()
	{
		DisposeAsyncCore().AsTask().GetAwaiter().GetResult();
		GC.SuppressFinalize(this);
	}
}
