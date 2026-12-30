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
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using CrabCommander.Common.Security;
using Renci.SshNet;
using Xunit;

namespace CrabCommander.Tests.Integration;

/// <summary>
/// Provides a throwaway SSH server for the integration tests.
///
/// dropbear is used instead of OpenSSH: it runs unprivileged, needs no system configuration and no root,
/// which is what makes the fixture work in a sandbox that has no sshd. Constraints that matter here, all of
/// them verified against dropbear v2026.94:
///   * dropbear has no in-process SFTP server - it execs the path baked in at compile time, so the fixture
///     reports whether that helper exists on this machine.
///   * dropbearkey writes dropbear's own key format, which OpenSSH's libcrypto (and therefore SSH.NET)
///     refuses to load, so the client key is generated with ssh-keygen.
///   * -D points dropbear at an isolated authorized_keys directory, which replaces ~/.ssh/authorized_keys
///     rather than adding to it. The directory must not sit anywhere group/world writable (so not /tmp, and
///     not the test output directory either when the checkout lives in /tmp), which dropbear reports as a
///     plain "Permission denied (publickey)"; WorkDirectoryGuard picks a private base for it and the
///     fixture skips with an actionable reason when there is none.
/// </summary>
public sealed class DropbearServerFixture : IAsyncLifetime
{
	public const string CollectionName = "dropbear";

	public const string DropbearMissingReason =
		"No dropbear binary or usable unprivileged OpenSSH sshd found (checked $DROPBEAR_PATH, $SSHD_PATH, " +
		"/usr/local/bin, /usr/bin, /usr/sbin, /sandbox/bin, and $PATH). Install dropbear or openssh-server to run these tests.";

	public string Host { get; } = "127.0.0.1";

	public int Port { get; private set; }

	public string Username { get; } = Environment.UserName;

	/// <summary>OpenSSH-format private key, as required by SSH.NET.</summary>
	public string PrivateKeyPath { get; private set; } = string.Empty;

	/// <summary>Host key algorithm presented by this fixture's SSH server instance.</summary>
	public string? HostKeyName { get; private set; }

	/// <summary>Raw OpenSSH wire-format host key blob presented by this fixture's SSH server instance.</summary>
	public byte[]? HostKey { get; private set; }

	public string? DropbearPath { get; private set; }

	/// <summary>Path to an unprivileged OpenSSH <c>sshd</c> fallback when dropbear is absent.</summary>
	public string? OpenSshPath { get; private set; }

	/// <summary>Active SSH daemon path (either dropbear or OpenSSH <c>sshd</c>).</summary>
	public string? ServerPath => DropbearPath ?? OpenSshPath;

	/// <summary>True when running against the OpenSSH <c>sshd</c> fallback instead of dropbear.</summary>
	public bool UsesOpenSsh => DropbearPath is null && OpenSshPath is not null;

	/// <summary>True when either dropbear or a usable unprivileged OpenSSH <c>sshd</c> is available.</summary>
	public static bool IsSshServerAvailable => LocateDropbear() is not null || LocateUsableOpenSshDaemon() is not null;

	/// <summary>True when SFTP is available (external helper for dropbear, or internal-sftp for OpenSSH).</summary>
	public static bool IsSftpAvailable =>
		LocateDropbear() is not null
			? LocateSftpServer().Length > 0
			: LocateUsableOpenSshDaemon() is not null;

	/// <summary>dropbearkey, which is what writes a dropbear-format host key.</summary>
	public string? DropbearKeyPath { get; private set; }

	/// <summary>Path dropbear was compiled to exec for the sftp subsystem, empty when it is missing.</summary>
	public string SftpServerPath { get; private set; } = string.Empty;

	/// <summary>Non-null when the fixture could not start; tests that need it are skipped with this text.</summary>
	public string? Unavailable { get; private set; }

	/// <summary>
	/// The fixture's scratch directory, below a base nobody else can write to: dropbear silently refuses the
	/// authorized_keys directory when any directory above it is group or world writable. See WorkDirectoryGuard.
	/// </summary>
	public string WorkDirectory { get; private set; } = string.Empty;

	private Process? _server;
	private StreamWriter? _serverLineLog;
	private readonly List<string> _serverLog = [];

	/// <summary>
	/// A throwaway directory on the "remote" that deletes itself: a deployment leaves an uploaded binary and a
	/// pidfile behind, and nothing else wants them. The path is generated hex, so it needs no quoting.
	/// </summary>
	public RemoteDirectoryScope NewRemoteDirectory() => new(this, $"/tmp/crabcommander-test-{Guid.NewGuid():N}");

	public sealed class RemoteDirectoryScope : IDisposable
	{
		private readonly DropbearServerFixture _server;

		public string Path { get; }

		internal RemoteDirectoryScope(DropbearServerFixture server, string path)
		{
			_server = server;
			Path = path;
			_server.RunRemoteCommand($"mkdir -p {Path}");
		}

		public void Dispose()
		{
			// Cleanup must not mask the failure being reported, so a failed rm is swallowed.
			try
			{
				_server.RunRemoteCommand($"rm -rf {Path}");
			}
			catch (Exception)
			{
			}
		}
	}

	public async Task InitializeAsync()
	{
		// Stage the deploy artifact before any test runs: a real pre-staged binary is left alone, an app
		// host is left to publish one, and otherwise the shim described by ServerBinary stands in.
		ServerBinary.EnsureArtifact();

		DropbearPath = LocateDropbear();
		if (DropbearPath is null)
		{
			OpenSshPath = LocateUsableOpenSshDaemon();
			if (OpenSshPath is null)
			{
				Unavailable = DropbearMissingReason;
				return;
			}
		}

		if (DropbearPath is not null)
		{
			SftpServerPath = LocateSftpServer();
			DropbearKeyPath = LocateDropbearKey(DropbearPath);
			if (DropbearKeyPath is null)
			{
				Unavailable = $"Found '{DropbearPath}' but no dropbearkey beside it, so the host key cannot be generated.";
				return;
			}
		}
		else
		{
			SftpServerPath = "internal-sftp";
		}

		try
		{
			var (workDirectoryBase, reason) = LocateWorkDirectoryBase(requirePrivateAncestor: DropbearPath is not null);
			if (workDirectoryBase is null)
			{
				Unavailable = reason;
				return;
			}

			WorkDirectory = Path.Combine(workDirectoryBase, "dropbear-fixture", Guid.NewGuid().ToString("N"));
			System.IO.Directory.CreateDirectory(WorkDirectory);
			SetPermissions(WorkDirectory, "700");

			var hostKeyPath = Path.Combine(WorkDirectory, "hostkey");
			var clientKeyPath = Path.Combine(WorkDirectory, "id_ed25519");
			var authorizedKeysPath = Path.Combine(WorkDirectory, "authorized_keys");
			var sshKeygen = LocateSshKeygen() ?? "ssh-keygen";

			// Client key in OpenSSH format; host key via dropbearkey or ssh-keygen depending on daemon.
			RunTool(sshKeygen, $"-t ed25519 -N \"\" -f \"{clientKeyPath}\" -q");
			File.Copy($"{clientKeyPath}.pub", authorizedKeysPath, true);
			SetPermissions(authorizedKeysPath, "600");

			Port = GetFreePort();
			if (DropbearPath is not null)
			{
				RunTool(DropbearKeyPath!, $"-t ed25519 -f \"{hostKeyPath}\"");
				await StartServerAsync(DropbearPath, hostKeyPath);
			}
			else
			{
				RunTool(sshKeygen, $"-t ed25519 -N \"\" -f \"{hostKeyPath}\" -q");
				await StartOpenSshServerAsync(OpenSshPath!, hostKeyPath, authorizedKeysPath);
			}

			PrivateKeyPath = clientKeyPath;
			var (keyName, keyBlob) = ProbeHostKey(Host, Port, Username, PrivateKeyPath);
			HostKeyName = keyName;
			HostKey = keyBlob;
		}
		catch (Exception ex)
		{
			Unavailable = $"Failed to start the SSH fixture: {ex.Message}{Environment.NewLine}{ServerLog}";
			await DisposeAsync();
		}
	}

	private async Task StartServerAsync(string dropbearPath, string hostKeyPath)
	{
		var pidPath = Path.Combine(WorkDirectory, "dropbear.pid");
		var logPath = Path.Combine(WorkDirectory, "dropbear.log");

		// -F: stay in the foreground so we own the process. -E: log to stderr. -s: no password auth.
		// -D: isolated authorized_keys directory. -P: keep the pidfile out of the unwritable /var/run.
		var startInfo = new ProcessStartInfo
		{
			FileName = dropbearPath,
			Arguments = $"-F -E -s -r \"{hostKeyPath}\" -p {Host}:{Port} -D \"{WorkDirectory}\" -P \"{pidPath}\"",
			RedirectStandardError = true,
			RedirectStandardOutput = true,
			UseShellExecute = false,
			CreateNoWindow = true
		};

		await StartDaemonProcessAsync(startInfo, logPath, "dropbear", Host, Port);
	}

	private async Task StartOpenSshServerAsync(string sshdPath, string hostKeyPath, string authorizedKeysPath)
	{
		var pidPath = Path.Combine(WorkDirectory, "sshd.pid");
		var configPath = Path.Combine(WorkDirectory, "sshd_config");
		var logPath = Path.Combine(WorkDirectory, "sshd.log");

		WriteOpenSshConfig(configPath, Host, Port, hostKeyPath, pidPath, authorizedKeysPath, kexAlgorithms: null);

		var startInfo = new ProcessStartInfo
		{
			FileName = sshdPath,
			Arguments = $"-D -e -f \"{configPath}\"",
			RedirectStandardError = true,
			RedirectStandardOutput = true,
			UseShellExecute = false,
			CreateNoWindow = true
		};

		await StartDaemonProcessAsync(startInfo, logPath, "sshd", Host, Port);
	}

	private async Task StartDaemonProcessAsync(ProcessStartInfo startInfo, string logPath, string label, string host, int port)
	{
		_server = Process.Start(startInfo)
			?? throw new InvalidOperationException($"Could not start '{startInfo.FileName}'.");
		_serverLineLog = new StreamWriter(logPath, append: true) { AutoFlush = true };
		_server.ErrorDataReceived += OnServerData;
		_server.OutputDataReceived += OnServerData;
		_server.BeginErrorReadLine();
		_server.BeginOutputReadLine();

		var deadline = DateTime.UtcNow.AddSeconds(15);
		while (DateTime.UtcNow < deadline)
		{
			if (_server.HasExited)
				throw new InvalidOperationException($"{label} exited with code {_server.ExitCode}.{Environment.NewLine}{ServerLog}");

			if (CanConnect(host, port))
				return;

			await Task.Delay(100);
		}

		throw new TimeoutException($"{label} never accepted a connection on {host}:{port}.{Environment.NewLine}{ServerLog}");
	}

	private static void WriteOpenSshConfig(
		string configPath,
		string host,
		int port,
		string hostKeyPath,
		string pidPath,
		string authorizedKeysPath,
		string? kexAlgorithms)
	{
		var lines = new List<string>
		{
			$"Port {port}",
			$"ListenAddress {host}",
			$"HostKey \"{hostKeyPath}\"",
			$"PidFile \"{pidPath}\"",
			$"AuthorizedKeysFile \"{authorizedKeysPath}\"",
			"StrictModes no",
			"UsePAM no",
			"PasswordAuthentication no",
			"KbdInteractiveAuthentication no",
			"PubkeyAuthentication yes",
			"AllowTcpForwarding yes",
			"Subsystem sftp internal-sftp",
		};
		if (!string.IsNullOrWhiteSpace(kexAlgorithms))
		{
			lines.Add($"KexAlgorithms {kexAlgorithms}");
		}

		File.WriteAllLines(configPath, lines);
	}

	/// <summary>
	/// Starts an additional throwaway OpenSSH <c>sshd</c> instance with a custom host key type/bits
	/// and optional <c>KexAlgorithms</c> override (for example, to test NIST P-256 or classical KEX
	/// detection end-to-end).
	/// </summary>
	public async Task<EphemeralOpenSshServer> StartCustomOpenSshAsync(
		string hostKeyType,
		int? hostKeyBits = null,
		string? kexAlgorithms = null)
	{
		var sshdPath = OpenSshPath ?? LocateUsableOpenSshDaemon()
			?? throw new InvalidOperationException("No usable unprivileged OpenSSH sshd is available on this host.");
		var sshKeygen = LocateSshKeygen()
			?? throw new InvalidOperationException("ssh-keygen was not found on this host.");

		var scratchDir = Path.Combine(WorkDirectory, $"custom-sshd-{Guid.NewGuid():N}");
		System.IO.Directory.CreateDirectory(scratchDir);
		SetPermissions(scratchDir, "700");

		var hostKeyPath = Path.Combine(scratchDir, "hostkey");
		var authorizedKeysPath = Path.Combine(WorkDirectory, "authorized_keys");
		var pidPath = Path.Combine(scratchDir, "sshd.pid");
		var configPath = Path.Combine(scratchDir, "sshd_config");

		var keygenArgs = hostKeyBits.HasValue
			? $"-t {hostKeyType} -b {hostKeyBits.Value} -N \"\" -f \"{hostKeyPath}\" -q"
			: $"-t {hostKeyType} -N \"\" -f \"{hostKeyPath}\" -q";
		RunTool(sshKeygen, keygenArgs);

		var port = GetFreePort();
		WriteOpenSshConfig(configPath, Host, port, hostKeyPath, pidPath, authorizedKeysPath, kexAlgorithms);

		var startInfo = new ProcessStartInfo
		{
			FileName = sshdPath,
			Arguments = $"-D -e -f \"{configPath}\"",
			RedirectStandardError = true,
			RedirectStandardOutput = true,
			UseShellExecute = false,
			CreateNoWindow = true,
		};

		var proc = Process.Start(startInfo)
			?? throw new InvalidOperationException($"Could not start '{sshdPath}'.");
		var logs = new List<string>();
		proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (logs) logs.Add(e.Data); };
		proc.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (logs) logs.Add(e.Data); };
		proc.BeginErrorReadLine();
		proc.BeginOutputReadLine();

		try
		{
			var deadline = DateTime.UtcNow.AddSeconds(15);
			while (DateTime.UtcNow < deadline)
			{
				if (proc.HasExited)
				{
					string logDump;
					lock (logs) logDump = string.Join(Environment.NewLine, logs);
					throw new InvalidOperationException($"Custom sshd exited with code {proc.ExitCode}.{Environment.NewLine}{logDump}");
				}

				if (CanConnect(Host, port))
				{
					var (keyName, keyBlob) = ProbeHostKey(Host, port, Username, PrivateKeyPath);
					return new EphemeralOpenSshServer(proc, scratchDir, Host, port, Username, PrivateKeyPath, keyName, keyBlob);
				}

				await Task.Delay(100);
			}

			throw new TimeoutException($"Custom sshd never accepted a connection on {Host}:{port}.");
		}
		catch
		{
			try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
			proc.Dispose();
			try { System.IO.Directory.Delete(scratchDir, true); } catch { }
			throw;
		}
	}

	public sealed class EphemeralOpenSshServer : IAsyncDisposable
	{
		private readonly Process _process;
		private readonly string _scratchDir;

		internal EphemeralOpenSshServer(
			Process process,
			string scratchDir,
			string host,
			int port,
			string username,
			string privateKeyPath,
			string? hostKeyName,
			byte[]? hostKey)
		{
			_process = process;
			_scratchDir = scratchDir;
			Host = host;
			Port = port;
			Username = username;
			PrivateKeyPath = privateKeyPath;
			HostKeyName = hostKeyName;
			HostKey = hostKey;
		}

		public string Host { get; }
		public int Port { get; }
		public string Username { get; }
		public string PrivateKeyPath { get; }
		public string? HostKeyName { get; }
		public byte[]? HostKey { get; }

		public ISshHostKeyVerifier CreatePinnedHostKeyVerifier()
		{
			if (string.IsNullOrEmpty(HostKeyName) || HostKey is null)
				throw new InvalidOperationException("The custom sshd host key has not been probed.");

			return new SessionPinnedHostKeyVerifier(HostKeyName, HostKey);
		}

		public ValueTask DisposeAsync()
		{
			try
			{
				if (!_process.HasExited)
				{
					_process.Kill(entireProcessTree: true);
					_process.WaitForExit(5000);
				}
			}
			catch
			{
			}

			_process.Dispose();
			try { System.IO.Directory.Delete(_scratchDir, true); } catch { }
			return ValueTask.CompletedTask;
		}
	}

	private void OnServerData(object sender, DataReceivedEventArgs e)
	{
		if (e.Data is null)
			return;

		// fexecve is blocked by this sandbox's seccomp policy; dropbear falls back and keeps going.
		lock (_serverLog)
			_serverLog.Add(e.Data);

		_serverLineLog?.WriteLine(e.Data);
	}

	/// <summary>The server's own log, for diagnostics in assertion messages.</summary>
	public string ServerLog
	{
		get
		{
			lock (_serverLog)
				return string.Join(Environment.NewLine, _serverLog);
		}
	}

	public ISshHostKeyVerifier CreatePinnedHostKeyVerifier()
	{
		if (string.IsNullOrEmpty(HostKeyName) || HostKey is null)
			throw new InvalidOperationException("The dropbear fixture host key has not been probed yet.");

		return new SessionPinnedHostKeyVerifier(HostKeyName, HostKey);
	}

	private static (string? KeyName, byte[]? KeyBlob) ProbeHostKey(string host, int port, string username, string privateKeyPath)
	{
		string? hostKeyName = null;
		byte[]? hostKey = null;

		var connectionInfo = new ConnectionInfo(
			host, port, username,
			new PrivateKeyAuthenticationMethod(username, new PrivateKeyFile(privateKeyPath)));

		using var client = new SshClient(connectionInfo);
		client.HostKeyReceived += (_, e) =>
		{
			hostKeyName = e.HostKeyName;
			hostKey = e.HostKey.ToArray();
			e.CanTrust = false;
		};

		try
		{
			client.Connect();
		}
		catch when (hostKey is not null)
		{
		}

		return (hostKeyName, hostKey);
	}

	/// <summary>Runs a command on the test server through SSH.NET - the same client the production code uses.</summary>
	public string RunRemoteCommand(string command)
	{
		var connectionInfo = new ConnectionInfo(
			Host, Port, Username,
			new PrivateKeyAuthenticationMethod(Username, new PrivateKeyFile(PrivateKeyPath)));

		using var client = new SshClient(connectionInfo);
		client.Connect();
		using var cmd = client.RunCommand(command);

		if (cmd.ExitStatus != 0)
			throw new InvalidOperationException($"Remote command '{command}' exited with {cmd.ExitStatus}: {cmd.Error}");

		return cmd.Result;
	}

	/// <summary>Fails the calling test with the fixture's diagnostics when the server could not be started.</summary>
	public void EnsureAvailable()
	{
		if (Unavailable is not null)
			Assert.Fail(Unavailable);
	}

	public async Task DisposeAsync()
	{
		if (_server is { HasExited: false })
		{
			try
			{
				_server.Kill(entireProcessTree: true);
				_server.WaitForExit(5000);
			}
			catch
			{
				// Best effort: the process may have exited between the check and the kill.
			}
		}

		_server?.Dispose();
		_server = null;
		_serverLineLog?.Dispose();
		_serverLineLog = null;

		try
		{
			if (WorkDirectory.Length > 0 && System.IO.Directory.Exists(WorkDirectory))
				System.IO.Directory.Delete(WorkDirectory, true);
		}
		catch
		{
			// Leaving a temp directory behind is not worth failing a test run over.
		}

		await Task.CompletedTask;
	}

	/// <summary>
	/// Chooses the base directory for the work directory. Dropbear requires the work directory to sit
	/// below private directories only; OpenSSH <c>sshd</c> runs with <c>StrictModes no</c> so it can
	/// safely fall back to <see cref="Path.GetTempPath"/> when no writable private base exists (such as
	/// inside a read-only home sandbox).
	/// </summary>
	private static (string? Base, string? Reason) LocateWorkDirectoryBase(bool requirePrivateAncestor)
	{
		var fromEnvironment = Environment.GetEnvironmentVariable(WorkDirectoryGuard.OverrideVariable);
		if (!string.IsNullOrWhiteSpace(fromEnvironment))
		{
			if (!System.IO.Directory.Exists(fromEnvironment))
				return (null, $"${WorkDirectoryGuard.OverrideVariable} points at '{fromEnvironment}', which does not exist.");

			if (!requirePrivateAncestor || WorkDirectoryGuard.IsPrivate(fromEnvironment))
				return (fromEnvironment, null);

			return (null, WorkDirectoryGuard.UnsafeOverrideReason);
		}

		var found = WorkDirectoryGuard.Find(
		[
			Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
			Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
		]);

		if (found is not null && IsWritableDirectory(found))
			return (found, null);

		if (!requirePrivateAncestor)
			return (Path.GetTempPath(), null);

		return (null, WorkDirectoryGuard.NoPrivateBaseReason);
	}

	private static bool IsWritableDirectory(string directory)
	{
		var probePath = Path.Combine(directory, $".cc-write-probe-{Guid.NewGuid():N}");
		try
		{
			System.IO.Directory.CreateDirectory(probePath);
			System.IO.Directory.Delete(probePath);
			return true;
		}
		catch
		{
			return false;
		}
	}

	private static bool CanConnect(string host, int port)
	{
		try
		{
			using var client = new TcpClient();
			client.Connect(host, port);
			return true;
		}
		catch
		{
			return false;
		}
	}

	private static int GetFreePort()
	{
		var listener = new TcpListener(IPAddress.Loopback, 0);
		listener.Start();
		var port = ((IPEndPoint)listener.LocalEndpoint).Port;
		listener.Stop();
		return port;
	}

	public static string? LocateDropbear()
	{
		var fromEnvironment = Environment.GetEnvironmentVariable("DROPBEAR_PATH");
		if (!string.IsNullOrWhiteSpace(fromEnvironment) && File.Exists(fromEnvironment))
			return fromEnvironment;

		string[] candidates =
		[
			"/usr/local/bin/dropbear",
			"/usr/bin/dropbear",
			"/usr/sbin/dropbear",
			"/sandbox/bin/dropbear"
		];

		foreach (var candidate in candidates)
		{
			if (File.Exists(candidate))
				return candidate;
		}

		var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
		foreach (var directory in path.Split(':', StringSplitOptions.RemoveEmptyEntries))
		{
			var candidate = Path.Combine(directory, "dropbear");
			if (File.Exists(candidate))
				return candidate;
		}

		return null;
	}

	private static readonly Lazy<string?> CachedUsableOpenSshDaemon = new(ProbeUsableOpenSshDaemon);

	public static string? LocateOpenSshDaemon()
	{
		if (OperatingSystem.IsWindows())
			return null;

		var fromEnvironment = Environment.GetEnvironmentVariable("SSHD_PATH");
		if (!string.IsNullOrWhiteSpace(fromEnvironment) && File.Exists(fromEnvironment))
			return fromEnvironment;

		string[] candidates =
		[
			"/usr/sbin/sshd",
			"/usr/bin/sshd",
			"/usr/local/sbin/sshd",
			"/usr/local/bin/sshd"
		];

		foreach (var candidate in candidates)
		{
			if (File.Exists(candidate))
				return candidate;
		}

		var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
		foreach (var directory in path.Split(':', StringSplitOptions.RemoveEmptyEntries))
		{
			var candidate = Path.Combine(directory, "sshd");
			if (File.Exists(candidate))
				return candidate;
		}

		return null;
	}

	public static string? LocateUsableOpenSshDaemon() => CachedUsableOpenSshDaemon.Value;

	private static string? LocateSshKeygen()
	{
		string[] candidates = ["/usr/bin/ssh-keygen", "/usr/local/bin/ssh-keygen"];
		foreach (var candidate in candidates)
		{
			if (File.Exists(candidate))
				return candidate;
		}

		var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
		foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
		{
			var candidate = Path.Combine(directory, "ssh-keygen");
			if (File.Exists(candidate))
				return candidate;
		}

		return null;
	}

	private static string? ProbeUsableOpenSshDaemon()
	{
		var sshdPath = LocateOpenSshDaemon();
		var sshKeygen = LocateSshKeygen();
		if (sshdPath is null || sshKeygen is null)
			return null;

		var probeDir = Path.Combine(Path.GetTempPath(), $"crabcommander-sshd-probe-{Guid.NewGuid():N}");
		try
		{
			System.IO.Directory.CreateDirectory(probeDir);
			SetPermissions(probeDir, "700");

			var hostKeyPath = Path.Combine(probeDir, "host_key");
			var configPath = Path.Combine(probeDir, "sshd_config");
			var pidPath = Path.Combine(probeDir, "sshd.pid");
			var authKeysPath = Path.Combine(probeDir, "authorized_keys");
			File.WriteAllText(authKeysPath, string.Empty);
			SetPermissions(authKeysPath, "600");

			RunTool(sshKeygen, $"-t ed25519 -N \"\" -f \"{hostKeyPath}\" -q");
			WriteOpenSshConfig(configPath, "127.0.0.1", 22999, hostKeyPath, pidPath, authKeysPath, kexAlgorithms: null);
			RunTool(sshdPath, $"-t -f \"{configPath}\"");
			return sshdPath;
		}
		catch
		{
			return null;
		}
		finally
		{
			try
			{
				if (System.IO.Directory.Exists(probeDir))
					System.IO.Directory.Delete(probeDir, true);
			}
			catch
			{
			}
		}
	}
	/// <summary>dropbearkey ships beside dropbear; it is the only writer of dropbear-format host keys.</summary>
	public static string? LocateDropbearKey(string? dropbearPath)
	{
		var fromEnvironment = Environment.GetEnvironmentVariable("DROPBEARKEY_PATH");
		if (!string.IsNullOrWhiteSpace(fromEnvironment) && File.Exists(fromEnvironment))
			return fromEnvironment;

		if (dropbearPath is not null)
		{
			var sibling = Path.Combine(Path.GetDirectoryName(dropbearPath) ?? string.Empty, "dropbearkey");
			if (File.Exists(sibling))
				return sibling;
		}

		string[] candidates = ["/usr/local/bin/dropbearkey", "/usr/bin/dropbearkey", "/sandbox/bin/dropbearkey"];
		foreach (var candidate in candidates)
		{
			if (File.Exists(candidate))
				return candidate;
		}

		var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
		foreach (var directory in path.Split(':', StringSplitOptions.RemoveEmptyEntries))
		{
			var candidate = Path.Combine(directory, "dropbearkey");
			if (File.Exists(candidate))
				return candidate;
		}

		return null;
	}

	/// <summary>
	/// dropbear has no internal sftp server: it execs SFTPSERVER_PATH, baked in at compile time.
	/// This image has no /usr/lib/sftp-server, so the build points at OpenSSH's helper.
	/// </summary>
	public static string LocateSftpServer()
	{
		var fromEnvironment = Environment.GetEnvironmentVariable("DROPBEAR_SFTPSERVER");
		if (!string.IsNullOrWhiteSpace(fromEnvironment) && File.Exists(fromEnvironment))
			return fromEnvironment;

		string[] candidates =
		[
			"/usr/libexec/openssh/sftp-server",
			"/usr/lib/openssh/sftp-server",
			"/usr/lib/sftp-server",
			"/usr/libexec/sftp-server"
		];

		foreach (var candidate in candidates)
		{
			if (File.Exists(candidate))
				return candidate;
		}

		return string.Empty;
	}

	private static void SetPermissions(string path, string mode) => RunTool("chmod", $"{mode} \"{path}\"");

	private static string RunTool(string fileName, string arguments)
	{
		var startInfo = new ProcessStartInfo
		{
			FileName = fileName,
			Arguments = arguments,
			RedirectStandardError = true,
			RedirectStandardOutput = true,
			UseShellExecute = false,
			CreateNoWindow = true
		};

		using var process = Process.Start(startInfo)
			?? throw new InvalidOperationException($"Could not start '{fileName}'.");
		var stdout = process.StandardOutput.ReadToEnd();
		var stderr = process.StandardError.ReadToEnd();
		process.WaitForExit();

		if (process.ExitCode != 0)
			throw new InvalidOperationException($"'{fileName} {arguments}' exited with {process.ExitCode}: {stderr.Trim()}");

		return stdout;
	}
}

/// <summary>
/// Shares one dropbear server across the integration test classes. Exclusive like the local-server
/// collection: these tests start and stop real server processes over a forwarded port and assert on
/// what is left running, so another collection's server would be counted (or its port taken).
/// </summary>
[CollectionDefinition(DropbearServerFixture.CollectionName, DisableParallelization = true)]
public sealed class DropbearCollection : ICollectionFixture<DropbearServerFixture>
{
}
