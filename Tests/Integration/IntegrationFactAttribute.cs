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
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace CrabCommander.Tests.Integration;

/// <summary>What an integration test needs from the machine it runs on.</summary>
[Flags]
public enum IntegrationRequirements
{
	None = 0,

	/// <summary>A dropbear or unprivileged OpenSSH server to connect to.</summary>
	Dropbear = 1,

	/// <summary>An SFTP subsystem helper (external sftp-server for dropbear, or OpenSSH internal-sftp).</summary>
	SftpHelper = 2,

	/// <summary>The self-contained single-file Server.Grpc binary the remote deployment path uploads.</summary>
	ServerBinary = 4,
	/// <summary>A gzip binary, which the transfer probe compresses with before uploading.</summary>
	Gzip = 8,
	/// <summary>macOS host with usable /usr/bin/sandbox-exec (not running inside a nested sandbox).</summary>
	MacOsSeatbelt = 16,
	/// <summary>Windows host (for SChannel / CNG PQC / PKCS#12 container integration tests).</summary>
	Windows = 32,
	/// <summary>macOS host (for Network.framework TLS 1.3 client mTLS integration tests).</summary>
	MacOs = 64,
	/// <summary>macOS host with an active WindowServer GUI session (for Avalonia.Native / AppKit integration tests).</summary>
	MacOsDesktop = 128
}

/// <summary>
/// A fact that skips itself, with an actionable reason, when the machine cannot satisfy its requirements.
/// Skipping instead of failing keeps environmental gaps visible as named skips: a sandbox with no app host
/// cannot build the deployment binary, and a machine without dropbear cannot serve ssh.
/// </summary>
[XunitTestCaseDiscoverer("CrabCommander.Tests.Integration.IntegrationFactDiscoverer", "Tests")]
public sealed class IntegrationFactAttribute : FactAttribute
{
	public IntegrationRequirements Requirements { get; }

	public IntegrationFactAttribute(IntegrationRequirements requirements = IntegrationRequirements.None)
	{
		Requirements = requirements;

		if (requirements.HasFlag(IntegrationRequirements.Windows) && !OperatingSystem.IsWindows())
		{
			Skip = "Windows-only integration test (requires Windows SChannel / CNG).";
		}
		else if (requirements.HasFlag(IntegrationRequirements.MacOs) && !OperatingSystem.IsMacOS())
		{
			Skip = "macOS-only integration test (requires macOS Network.framework).";
		}
		else if (requirements.HasFlag(IntegrationRequirements.MacOsDesktop) && !OperatingSystem.IsMacOS())
		{
			Skip = "macOS-only integration test (requires macOS AppKit / Avalonia.Native GUI session).";
		}
		else if (requirements.HasFlag(IntegrationRequirements.Dropbear) && !DropbearServerFixture.IsSshServerAvailable)
		{
			Skip = DropbearServerFixture.DropbearMissingReason;
		}
		else if (requirements.HasFlag(IntegrationRequirements.SftpHelper) && !DropbearServerFixture.IsSftpAvailable)
		{
			Skip =
				"dropbear was compiled with an SFTPSERVER_PATH that does not exist on this machine, so it cannot " +
				"serve sftp. Expected something like /usr/lib/openssh/sftp-server; set $DROPBEAR_SFTPSERVER to override.";
		}
		else if (requirements.HasFlag(IntegrationRequirements.ServerBinary) && OperatingSystem.IsMacOS())
		{
			Skip = "Server.Grpc remote deployment integration tests target Linux hosts only (macOS servers are unsupported).";
		}
		else if (requirements.HasFlag(IntegrationRequirements.ServerBinary) && !ServerBinary.IsAvailable)
		{
			Skip = ServerBinary.SkipReason;
		}
		else if (requirements.HasFlag(IntegrationRequirements.Gzip) && !GzipAvailable)
			Skip = "No gzip binary on PATH; the transfer probe compresses locally with gzip.";
		else if (requirements.HasFlag(IntegrationRequirements.MacOsSeatbelt) && MacSeatbeltSkipReason.Value is { } macSkip)
			Skip = macSkip;
	}

	internal static string? EvaluateMacDesktopProbe(
		bool isMacOs,
		bool hasWindowServerSession,
		int displayLinkResult,
		bool hasDisplayLink)
	{
		if (!isMacOs)
		{
			return "macOS-only integration test (requires macOS AppKit / Avalonia.Native GUI session).";
		}

		if (!hasWindowServerSession)
		{
			return "No macOS WindowServer GUI session is available (CGSessionCopyCurrentDictionary returned null).";
		}

		if (displayLinkResult != 0 || !hasDisplayLink)
		{
			return $"No active awake macOS display is available for Avalonia.Native RenderTimer (CVDisplayLinkCreateWithActiveCGDisplays returned {displayLinkResult}; display may be asleep, locked, or headless).";
		}

		return null;
	}

	internal static string? ProbeMacDesktopLive()
	{
		if (!OperatingSystem.IsMacOS())
		{
			return EvaluateMacDesktopProbe(isMacOs: false, hasWindowServerSession: false, displayLinkResult: -1, hasDisplayLink: false);
		}

		try
		{
			var dict = CGSessionCopyCurrentDictionary();
			if (dict == IntPtr.Zero)
			{
				return EvaluateMacDesktopProbe(isMacOs: true, hasWindowServerSession: false, displayLinkResult: -1, hasDisplayLink: false);
			}

			CFRelease(dict);

			var displayLinkResult = CVDisplayLinkCreateWithActiveCGDisplays(out var displayLink);
			var hasDisplayLink = displayLink != IntPtr.Zero;
			if (hasDisplayLink)
			{
				CVDisplayLinkRelease(displayLink);
			}

			return EvaluateMacDesktopProbe(isMacOs: true, hasWindowServerSession: true, displayLinkResult, hasDisplayLink);
		}
		catch (Exception ex)
		{
			return $"Unable to probe macOS WindowServer GUI session: {ex.Message}";
		}
	}

	[DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
	private static extern IntPtr CGSessionCopyCurrentDictionary();

	[DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
	private static extern void CFRelease(IntPtr cf);

	[DllImport("/System/Library/Frameworks/CoreVideo.framework/CoreVideo")]
	private static extern int CVDisplayLinkCreateWithActiveCGDisplays(out IntPtr displayLinkOut);

	[DllImport("/System/Library/Frameworks/CoreVideo.framework/CoreVideo")]
	private static extern void CVDisplayLinkRelease(IntPtr displayLink);

	private static readonly Lazy<string?> MacSeatbeltSkipReason = new(ProbeMacSeatbelt);

	private static string? ProbeMacSeatbelt()
	{
		if (!OperatingSystem.IsMacOS())
		{
			return "macOS-only integration test (requires macOS Seatbelt / sandbox-exec).";
		}

		const string sandboxExecPath = "/usr/bin/sandbox-exec";
		if (!File.Exists(sandboxExecPath))
		{
			return $"{sandboxExecPath} was not found on this macOS host.";
		}

		try
		{
			var psi = new ProcessStartInfo(sandboxExecPath)
			{
				RedirectStandardError = true,
				RedirectStandardOutput = true,
				UseShellExecute = false,
				CreateNoWindow = true,
			};
			psi.ArgumentList.Add("-p");
			psi.ArgumentList.Add("(version 1)(allow default)");
			psi.ArgumentList.Add("/usr/bin/true");

			using var proc = Process.Start(psi);
			if (proc is null)
			{
				return null;
			}

			if (!proc.WaitForExit(5000))
			{
				try { proc.Kill(entireProcessTree: true); } catch { }
				return null;
			}

			if (proc.ExitCode == 0)
			{
				return null;
			}

			var stderr = proc.StandardError.ReadToEnd();
			if (stderr.Contains("Operation not permitted", StringComparison.OrdinalIgnoreCase))
			{
				return "Cannot nest /usr/bin/sandbox-exec inside an already-sandboxed process (sandbox_apply: Operation not permitted).";
			}

			return null;
		}
		catch
		{
			return null;
		}
	}

	private static bool GzipAvailable
	{
		get
		{
			foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(':', StringSplitOptions.RemoveEmptyEntries))
			{
				if (File.Exists(Path.Combine(directory, "gzip")))
					return true;
			}

			return false;
		}
	}
}

/// <summary>Where the pre-published, self-contained Server.Grpc binary is expected.</summary>
public static class ServerBinary
{
	public static string Rid { get; } =
		RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
			? (RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64")
			: RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
				? (RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "osx-arm64" : "osx-x64")
				: (RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "linux-arm64" : "linux-x64");

	public static string BinaryName => Rid.StartsWith("win", StringComparison.Ordinal) ? "Server.Grpc.exe" : "Server.Grpc";

	public static string DecoderWorkerBinaryName => Rid.StartsWith("win", StringComparison.Ordinal) ? "Decoder.Worker.exe" : "Decoder.Worker";

	/// <summary>Same layout RemoteServerHandle.FindPrecompiledBinary looks in.</summary>
	public static string Path { get; } = System.IO.Path.Combine(AppContext.BaseDirectory, "ServerBinaries", Rid, BinaryName);

	/// <summary>Same layout RemoteServerHandle.FindPrecompiledDecoderWorker looks in.</summary>
	public static string DecoderWorkerPath { get; } = System.IO.Path.Combine(AppContext.BaseDirectory, "ServerBinaries", Rid, DecoderWorkerBinaryName);


	/// <summary>True when the staged artifact is the sandbox shim (a script), not a real single-file build. Read from the file: a shim from an earlier run is still there in the next one.</summary>
	public static bool IsShim
	{
		get
		{
			if (!HasStagedBinary)
				return false;
	
			using var reader = new StreamReader(Path);
			return (reader.ReadLine() ?? string.Empty).StartsWith("#!", StringComparison.Ordinal);
		}
	}

	/// <summary>True when a real artifact was staged where RemoteServerHandle looks for one.</summary>
	public static bool HasStagedBinary => File.Exists(Path);

	/// <summary>The server assembly, which the test project references and so sits beside the test binary.</summary>
	private static string AssemblyPath { get; } = System.IO.Path.Combine(AppContext.BaseDirectory, "Server.Grpc.dll");

	/// <summary>The decoder worker assembly beside the test binary.</summary>
	private static string DecoderWorkerAssemblyPath { get; } = System.IO.Path.Combine(AppContext.BaseDirectory, "Decoder.Worker.dll");

	/// <summary>
	/// The shim can only stand in when there is an assembly to start and a muxer to start it with, so this
	/// asks the same question the launch would.
	/// </summary>
	public static bool CanProvideShim => File.Exists(AssemblyPath) && FindDotnetMuxer() is not null;

	public static bool IsAvailable => HasStagedBinary || NativeAppHost.IsAvailable || CanProvideShim;

	/// <summary>
	/// Stages the shim when there is no real artifact and no native app host to publish one with. Called
	/// once from the fixture, so the tests either run against a real deployment artifact or against the
	/// shim - never silently against nothing.
	/// </summary>
	public static void EnsureArtifact()
	{
		var muxer = FindDotnetMuxer();
		if (muxer is null)
			return;

		System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);

		if (!HasStagedBinary && CanProvideShim)
		{
			File.WriteAllText(Path, BuildShimScript(muxer, AssemblyPath));
			if (!OperatingSystem.IsWindows())
			{
				File.SetUnixFileMode(Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
					| UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
			}
		}

		if (!File.Exists(DecoderWorkerPath) && File.Exists(DecoderWorkerAssemblyPath))
		{
			File.WriteAllText(DecoderWorkerPath, BuildShimScript(muxer, DecoderWorkerAssemblyPath));
			if (!OperatingSystem.IsWindows())
			{
				File.SetUnixFileMode(DecoderWorkerPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
					| UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
			}
		}
	}

	/// <summary>Names the artifact a run used, so a shim run can never be read as a real single-file run.</summary>
	public static string DescribeArtifact() => IsShim
		? $"the sandbox shim at '{Path}' - not a single-file publish: it starts '{AssemblyPath}' with the dotnet muxer, so the deploy path is covered but single-file packaging is not"
		: HasStagedBinary
			? $"a pre-staged artifact at '{Path}'"
			: "the binary the SDK publishes during the test run";

	private static string? FindDotnetMuxer()
	{
		var muxerName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";

		// The muxer that started this process is the best guess (dotnet run, dotnet test).
		var currentProcess = Environment.ProcessPath;
		if (currentProcess != null && string.Equals(System.IO.Path.GetFileName(currentProcess), muxerName, StringComparison.OrdinalIgnoreCase))
			return currentProcess;

		var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
		if (!string.IsNullOrEmpty(dotnetRoot))
		{
			var candidate = System.IO.Path.Combine(dotnetRoot, muxerName);
			if (File.Exists(candidate))
				return candidate;
		}

		foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(':', StringSplitOptions.RemoveEmptyEntries))
		{
			var candidate = System.IO.Path.Combine(directory, muxerName);
			if (File.Exists(candidate))
				return candidate;
		}

		return null;
	}

	/// <summary>
	/// The shim a sandbox without an app host can deploy. A raw string literal keeps the script's own
	/// quoting intact.
	/// </summary>
	private static string BuildShimScript(string muxer, string assemblyPath) => $"""
		#!/bin/sh
		# Stand-in for the self-contained single-file Server.Grpc/Decoder.Worker a real deployment uploads. This sandbox
		# cannot publish one (UseAppHost=false, NETSDK1067), so the deploy tests stage this script instead
		# and only the artifact's packaging is faked: RemoteServerHandle uploads, verifies, chmods and
		# launches it through its normal path, and the binary behind it is the real assembly.
		# The image has no ICU and a fresh SSH session does not inherit the test process's environment.
		export DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1
		exec "{muxer}" "{assemblyPath}" "$@"
		""";

	public static string SkipReason =>
		$"Requires something RemoteServerHandle can deploy: a pre-staged single-file build at '{Path}', " +
		"a usable native app host to publish one with, or (this sandbox) the Server.Grpc assembly beside " +
		"the test binary plus a dotnet muxer to shim it with. None was found.";
}

public sealed class IntegrationFactDiscoverer : FactDiscoverer
{
	public IntegrationFactDiscoverer(IMessageSink diagnosticMessageSink)
		: base(diagnosticMessageSink)
	{
	}

	protected override IXunitTestCase CreateTestCase(
		ITestFrameworkDiscoveryOptions discoveryOptions,
		ITestMethod testMethod,
		IAttributeInfo factAttribute)
	{
		var requirements = IntegrationRequirements.None;
		foreach (var arg in factAttribute.GetConstructorArguments())
		{
			if (arg is IntegrationRequirements req)
			{
				requirements = req;
				break;
			}

			if (arg is int bits)
			{
				requirements = (IntegrationRequirements)bits;
				break;
			}
		}

		if (OperatingSystem.IsMacOS() && requirements.HasFlag(IntegrationRequirements.MacOsDesktop))
		{
			return new MacDesktopIntegrationTestCase(
				DiagnosticMessageSink,
				discoveryOptions.MethodDisplayOrDefault(),
				discoveryOptions.MethodDisplayOptionsOrDefault(),
				testMethod);
		}

		return base.CreateTestCase(discoveryOptions, testMethod, factAttribute);
	}
}

public sealed class MacDesktopIntegrationTestCase : XunitTestCase
{
	[Obsolete("Called by the de-serializer")]
	public MacDesktopIntegrationTestCase()
	{
	}

	public MacDesktopIntegrationTestCase(
		IMessageSink diagnosticMessageSink,
		TestMethodDisplay defaultMethodDisplay,
		TestMethodDisplayOptions defaultMethodDisplayOptions,
		ITestMethod testMethod,
		object[]? testMethodArguments = null)
		: base(diagnosticMessageSink, defaultMethodDisplay, defaultMethodDisplayOptions, testMethod, testMethodArguments)
	{
	}

	public override Task<RunSummary> RunAsync(
		IMessageSink diagnosticMessageSink,
		IMessageBus messageBus,
		object[] constructorArguments,
		ExceptionAggregator aggregator,
		CancellationTokenSource cancellationTokenSource)
	{
		if (string.IsNullOrEmpty(SkipReason) &&
			!string.Equals(Environment.GetEnvironmentVariable("CRABCOMMANDER_REQUIRE_MAC_DESKTOP"), "1", StringComparison.Ordinal))
		{
			if (IntegrationFactAttribute.ProbeMacDesktopLive() is { } liveSkip)
			{
				SkipReason = liveSkip;
			}
		}

		return base.RunAsync(diagnosticMessageSink, messageBus, constructorArguments, aggregator, cancellationTokenSource);
	}
}
