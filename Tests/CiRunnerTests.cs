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

using System.Text;
using CrabCommander.CiRunner;

namespace CrabCommander.Tests;

public sealed class CiRunnerTests : IDisposable
{
	private readonly string _tempRoot;

	public CiRunnerTests()
	{
		_tempRoot = Path.Combine(Path.GetTempPath(), $"crab-cirunner-tests-{Guid.NewGuid():N}");
		System.IO.Directory.CreateDirectory(_tempRoot);
	}

	public void Dispose()
	{
		try
		{
			if (System.IO.Directory.Exists(_tempRoot))
			{
				System.IO.Directory.Delete(_tempRoot, recursive: true);
			}
		}
		catch
		{
			// Best-effort cleanup.
		}
	}

	[Fact]
	public void CiOptions_Defaults_AreDevFriendly()
	{
		Assert.True(CiOptions.TryParse([], out var options, out var error));
		Assert.Null(error);
		Assert.Equal(CiCommand.Validate, options.Command);
		Assert.False(options.StrictCi);
		Assert.Equal("Debug", options.Configuration);
		Assert.False(options.NoRestore);
		Assert.Null(options.NuGetConfig);
		Assert.False(options.NoAppHost);
		Assert.False(options.SkipIntegration);
		Assert.False(options.SkipLiveIndexers);
		Assert.False(options.AllowHeadlessMacOs);
		Assert.False(options.IncludeBenchmarks);
		Assert.Null(options.ResultsDir);
		Assert.Equal("240s", options.HangTimeout);
		Assert.False(options.KeepGoing);
		Assert.False(options.DryRun);
		Assert.False(options.ShowHelp);
	}

	[Fact]
	public void CiOptions_ParsesAllValidationFlags()
	{
		string[] args =
		[
			"--ci",
			"--configuration", "release",
			"--no-restore",
			"--nuget-config", "local.config",
			"--no-apphost",
			"--skip-integration",
			"--skip-live-indexers",
			"--allow-headless-macos",
			"--include-benchmarks",
			"--results-dir", "out/results",
			"--hang-timeout", "120s",
			"--keep-going",
			"--dry-run",
		];

		Assert.True(CiOptions.TryParse(args, out var options, out var error));
		Assert.Null(error);
		Assert.Equal(CiCommand.Validate, options.Command);
		Assert.True(options.StrictCi);
		Assert.Equal("Release", options.Configuration);
		Assert.True(options.NoRestore);
		Assert.Equal("local.config", options.NuGetConfig);
		Assert.True(options.NoAppHost);
		Assert.True(options.SkipIntegration);
		Assert.True(options.SkipLiveIndexers);
		Assert.True(options.AllowHeadlessMacOs);
		Assert.True(options.IncludeBenchmarks);
		Assert.Equal("out/results", options.ResultsDir);
		Assert.Equal("120s", options.HangTimeout);
		Assert.True(options.KeepGoing);
		Assert.True(options.DryRun);
	}

	[Fact]
	public void CiOptions_ParsesLicenseHeadersSubcommand()
	{
		string[] args = ["license-headers", "--check", "--dry-run", "--update", "-v", "Common", "UI/Program.cs"];

		Assert.True(CiOptions.TryParse(args, out var options, out var error));
		Assert.Null(error);
		Assert.Equal(CiCommand.LicenseHeaders, options.Command);
		Assert.True(options.LicenseHeaders.Check);
		Assert.True(options.LicenseHeaders.DryRun);
		Assert.True(options.LicenseHeaders.Update);
		Assert.True(options.LicenseHeaders.Verbose);
		Assert.Equal(["Common", "UI/Program.cs"], options.LicenseHeaders.Paths);
	}

	[Theory]
	[InlineData("--unknown")]
	[InlineData("--configuration")]
	[InlineData("--configuration", "Staging")]
	[InlineData("--nuget-config")]
	[InlineData("--results-dir")]
	[InlineData("--hang-timeout")]
	[InlineData("license-headers", "--bogus")]
	public void CiOptions_RejectsInvalidArguments(params string[] args)
	{
		Assert.False(CiOptions.TryParse(args, out _, out var error));
		Assert.False(string.IsNullOrWhiteSpace(error));
	}

	[Fact]
	public void CiOptions_ParsesHelpForBothCommands()
	{
		Assert.True(CiOptions.TryParse(["--help"], out var mainHelp, out _));
		Assert.True(mainHelp.ShowHelp);
		Assert.Equal(CiCommand.Validate, mainHelp.Command);

		Assert.True(CiOptions.TryParse(["license-headers", "-h"], out var subHelp, out _));
		Assert.True(subHelp.ShowHelp);
		Assert.Equal(CiCommand.LicenseHeaders, subHelp.Command);
	}

	[Fact]
	public void ValidationPipeline_BuildPlan_LinuxDevVsStrictCi()
	{
		var linuxEnv = new HostEnvironmentInfo
		{
			Os = HostOs.Linux,
			Architecture = "x64",
			DotNetSdkVersion = "10.0.100",
			BwrapPath = "/usr/bin/bwrap",
			BwrapUsable = true,
			SshServerPath = "/usr/sbin/dropbear",
			SshServerKind = "dropbear",
			SftpServerPath = "/usr/lib/openssh/sftp-server",
			GzipPath = "/usr/bin/gzip",
			SshKeygenPath = "/usr/bin/ssh-keygen",
			PlocatePath = "/usr/bin/plocate",
			PlocateDbReadable = true,
			DropbearWorkDirSafe = true,
		};

		var devPlan = new ValidationPipeline(_tempRoot, new CiOptions()).BuildPlan(linuxEnv);
		Assert.Equal(11, devPlan.Count);
		Assert.False(devPlan[3].IsSkipped); // Restore
		Assert.DoesNotContain("--locked-mode", devPlan[3].Commands[0].Arguments);
		Assert.False(devPlan[6].IsSkipped); // Server.Grpc --check-capabilities
		Assert.False(devPlan[9].IsSkipped); // Integration
		Assert.True(devPlan[10].IsSkipped); // Benchmarks
		Assert.Contains("-p:CrabCommanderCiRunnerSelfHosted=true", devPlan[5].Commands[0].Arguments);
		Assert.DoesNotContain("CRABCOMMANDER_LIVE_PLOCATE", devPlan[8].Commands[0].Environment.Keys);

		var ciOpts = new CiOptions
		{
			StrictCi = true,
			Configuration = "Release",
			NoRestore = true,
			NoAppHost = true,
			IncludeBenchmarks = true,
			ResultsDir = "artifacts",
			HangTimeout = "90s",
		};
		var ciPlan = new ValidationPipeline(_tempRoot, ciOpts).BuildPlan(linuxEnv);
		Assert.True(ciPlan[3].IsSkipped); // Restore skipped
		Assert.Contains("-p:UseAppHost=false", ciPlan[5].Commands[0].Arguments);
		Assert.Contains("Release", ciPlan[5].Commands[0].Arguments);
		Assert.Equal("1", ciPlan[8].Commands[0].Environment["CRABCOMMANDER_LIVE_PLOCATE"]);
		Assert.Contains("90s", ciPlan[8].Commands[0].Arguments);
		Assert.Contains("--results-directory", ciPlan[8].Commands[0].Arguments);
		Assert.False(ciPlan[10].IsSkipped); // Benchmarks enabled
		Assert.Equal("1", ciPlan[10].Commands[0].Environment["CRABCOMMANDER_BENCHMARKS"]);
		Assert.DoesNotContain("CRABCOMMANDER_SKIP_LIVE_INDEXERS", ciPlan[8].Commands[0].Environment.Keys);

		var skipLiveOpts = ciOpts with { SkipLiveIndexers = true, SkipIntegration = true };
		var skipLivePlan = new ValidationPipeline(_tempRoot, skipLiveOpts).BuildPlan(linuxEnv);
		Assert.DoesNotContain("CRABCOMMANDER_LIVE_PLOCATE", skipLivePlan[8].Commands[0].Environment.Keys);
		Assert.Equal("1", skipLivePlan[8].Commands[0].Environment["CRABCOMMANDER_SKIP_LIVE_INDEXERS"]);
		Assert.True(skipLivePlan[9].IsSkipped);
	}

	[Fact]
	public void ValidationPipeline_BuildPlan_MacOsSkipsServerCapabilitiesAndAppliesStrictEnv()
	{
		var macEnv = new HostEnvironmentInfo
		{
			Os = HostOs.MacOs,
			Architecture = "arm64",
			SandboxExecPath = "/usr/bin/sandbox-exec",
			CheckoutPath = "/Users/dev/CrabCommander",
			HasAwakeDisplay = true,
		};

		var strictPlan = new ValidationPipeline(_tempRoot, new CiOptions { StrictCi = true }).BuildPlan(macEnv);
		Assert.True(strictPlan[6].IsSkipped); // Server.Grpc unsupported on macOS
		Assert.Equal("1", strictPlan[8].Commands[0].Environment["CRABCOMMANDER_LIVE_SPOTLIGHT"]);
		Assert.Equal("1", strictPlan[9].Commands[0].Environment["CRABCOMMANDER_REQUIRE_MAC_DESKTOP"]);

		var headlessPlan = new ValidationPipeline(
			_tempRoot,
			new CiOptions { StrictCi = true, AllowHeadlessMacOs = true, SkipLiveIndexers = true }).BuildPlan(macEnv);
		Assert.DoesNotContain("CRABCOMMANDER_LIVE_SPOTLIGHT", headlessPlan[8].Commands[0].Environment.Keys);
		Assert.Equal("1", headlessPlan[8].Commands[0].Environment["CRABCOMMANDER_SKIP_LIVE_INDEXERS"]);
		Assert.DoesNotContain("CRABCOMMANDER_REQUIRE_MAC_DESKTOP", headlessPlan[9].Commands[0].Environment.Keys);
	}

	[Fact]
	public void ValidationPipeline_BuildPlan_WindowsAndRestoreNuGetConfig()
	{
		var winEnv = new HostEnvironmentInfo
		{
			Os = HostOs.Windows,
			Architecture = "x64",
			WindowsBuildNumber = 22631,
			EverythingPipeDetected = true,
		};

		var opts = new CiOptions { StrictCi = true, NuGetConfig = "local-nuget.config" };
		var plan = new ValidationPipeline(_tempRoot, opts).BuildPlan(winEnv);
		Assert.Contains("--locked-mode", plan[3].Commands[0].Arguments);
		Assert.Contains("--configfile", plan[3].Commands[0].Arguments);
		Assert.Contains("local-nuget.config", plan[3].Commands[0].Arguments);
		Assert.False(plan[6].IsSkipped);
		Assert.Equal("1", plan[7].Commands[0].Environment["EVERYTHING3_LIVE_TEST"]);

		var releasePlan = new ValidationPipeline(_tempRoot, opts with { Configuration = "Release" }).BuildPlan(winEnv);
		Assert.DoesNotContain("--locked-mode", releasePlan[3].Commands[0].Arguments);

		var noLivePlan = new ValidationPipeline(_tempRoot, opts with { SkipLiveIndexers = true }).BuildPlan(winEnv);
		Assert.DoesNotContain("EVERYTHING3_LIVE_TEST", noLivePlan[7].Commands[0].Environment.Keys);
		Assert.Equal("1", noLivePlan[7].Commands[0].Environment["CRABCOMMANDER_SKIP_LIVE_INDEXERS"]);
	}

	[Fact]
	public void HostEnvironmentProbe_StrictGates_FailFastOnMissingTools()
	{
		var brokenLinux = new HostEnvironmentInfo
		{
			Os = HostOs.Linux,
			Architecture = "x64",
			BwrapPath = null,
			BwrapUsable = false,
			SshServerPath = null,
			SftpServerPath = null,
			GzipPath = null,
			SshKeygenPath = null,
		};

		// Dev mode never fails strict gates.
		var devGate = HostEnvironmentProbe.EvaluateStrictGates(brokenLinux, new CiOptions { StrictCi = false });
		Assert.True(devGate.Passed);

		var strictLinuxGate = HostEnvironmentProbe.EvaluateStrictGates(brokenLinux, new CiOptions { StrictCi = true });
		Assert.False(strictLinuxGate.Passed);
		Assert.Equal(6, strictLinuxGate.Errors.Count);
		Assert.Contains(strictLinuxGate.Errors, e => e.Contains("plocate", StringComparison.OrdinalIgnoreCase));

		var strictLinuxSkipLive = HostEnvironmentProbe.EvaluateStrictGates(brokenLinux, new CiOptions { StrictCi = true, SkipLiveIndexers = true });
		Assert.False(strictLinuxSkipLive.Passed);
		Assert.Equal(5, strictLinuxSkipLive.Errors.Count);
		Assert.DoesNotContain(strictLinuxSkipLive.Errors, e => e.Contains("plocate", StringComparison.OrdinalIgnoreCase));

		var blindSpotMac = new HostEnvironmentInfo
		{
			Os = HostOs.MacOs,
			Architecture = "arm64",
			SandboxExecPath = null,
			SpotlightBlindSpotReason = HostEnvironmentProbe.GetSpotlightBlindSpotReason("/tmp/CrabCommander"),
			HasAwakeDisplay = false,
			DisplayDetail = "No active display link.",
		};
		Assert.NotNull(blindSpotMac.SpotlightBlindSpotReason);
		var strictMacGate = HostEnvironmentProbe.EvaluateStrictGates(blindSpotMac, new CiOptions { StrictCi = true });
		Assert.False(strictMacGate.Passed);
		Assert.Equal(3, strictMacGate.Errors.Count);
		Assert.Contains(strictMacGate.Errors, e => e.Contains("display", StringComparison.OrdinalIgnoreCase));

		var strictMacSkipLiveAndHeadless = HostEnvironmentProbe.EvaluateStrictGates(
			blindSpotMac with { SandboxExecPath = "/usr/bin/sandbox-exec" },
			new CiOptions { StrictCi = true, SkipLiveIndexers = true, AllowHeadlessMacOs = true });
		Assert.True(strictMacSkipLiveAndHeadless.Passed);

		var oldWindows = new HostEnvironmentInfo
		{
			Os = HostOs.Windows,
			Architecture = "x64",
			WindowsBuildNumber = 17134,
			EverythingPipeDetected = false,
		};
		var oldWinGate = HostEnvironmentProbe.EvaluateStrictGates(oldWindows, new CiOptions { StrictCi = true });
		Assert.False(oldWinGate.Passed);
		Assert.Equal(2, oldWinGate.Errors.Count);
		Assert.Contains(oldWinGate.Errors, e => e.Contains("Everything 1.5", StringComparison.OrdinalIgnoreCase));

		var winSkipLive = HostEnvironmentProbe.EvaluateStrictGates(
			oldWindows with { WindowsBuildNumber = 22631 },
			new CiOptions { StrictCi = true, SkipLiveIndexers = true });
		Assert.True(winSkipLive.Passed);

		var server2019 = oldWindows with { WindowsBuildNumber = 17763, EverythingPipeDetected = true };
		var s2019Gate = HostEnvironmentProbe.EvaluateStrictGates(server2019, new CiOptions { StrictCi = true });
		Assert.True(s2019Gate.Passed);
		Assert.Contains(s2019Gate.Warnings, w => w.Contains("20348", StringComparison.Ordinal));
	}

	[Fact]
	public void HostEnvironmentProbe_ProbeDropbearWorkDir_MatchesFixtureRules()
	{
		// Dropbear with private writable LocalApplicationData succeeds.
		var dbOk = HostEnvironmentProbe.ProbeDropbearWorkDir(
			sshKind: "dropbear",
			overrideDir: null,
			candidates: ["/home/runner/.local/share", "/home/runner"],
			tempPath: "/tmp",
			isPrivate: p => p.StartsWith("/home/runner", StringComparison.Ordinal),
			isWritable: _ => true,
			directoryExists: _ => true);
		Assert.True(dbOk.Safe);

		// Dropbear does NOT pass when LocalApplicationData is private but read-only (mirrors DropbearServerFixture).
		var dbReadOnly = HostEnvironmentProbe.ProbeDropbearWorkDir(
			sshKind: "dropbear",
			overrideDir: null,
			candidates: ["/home/runner/.local/share", "/home/runner"],
			tempPath: "/tmp",
			isPrivate: p => p.StartsWith("/home/runner", StringComparison.Ordinal),
			isWritable: p => p == "/home/runner",
			directoryExists: _ => true);
		Assert.False(dbReadOnly.Safe);

		// Dropbear fails when no candidate is private (does not fall back to tempPath or repoRoot).
		var dbNonPrivate = HostEnvironmentProbe.ProbeDropbearWorkDir(
			sshKind: "dropbear",
			overrideDir: null,
			candidates: ["/tmp/local", "/tmp/home"],
			tempPath: "/tmp",
			isPrivate: _ => false,
			isWritable: _ => true,
			directoryExists: _ => true);
		Assert.False(dbNonPrivate.Safe);

		// OpenSSH sshd falls back cleanly to writable tempPath when candidates are non-private.
		var sshdFallback = HostEnvironmentProbe.ProbeDropbearWorkDir(
			sshKind: "sshd",
			overrideDir: null,
			candidates: ["/tmp/local", "/tmp/home"],
			tempPath: "/tmp",
			isPrivate: _ => false,
			isWritable: p => p == "/tmp",
			directoryExists: _ => true);
		Assert.True(sshdFallback.Safe);

		// CRABCOMMANDER_TEST_WORKDIR override is checked for existence, privacy (dropbear), and writability.
		var overrideNonPrivateSshd = HostEnvironmentProbe.ProbeDropbearWorkDir(
			sshKind: "sshd",
			overrideDir: "/tmp/custom",
			candidates: [],
			tempPath: "/tmp",
			isPrivate: _ => false,
			isWritable: _ => true,
			directoryExists: _ => true);
		Assert.True(overrideNonPrivateSshd.Safe);

		var overrideNonPrivateDropbear = HostEnvironmentProbe.ProbeDropbearWorkDir(
			sshKind: "dropbear",
			overrideDir: "/tmp/custom",
			candidates: [],
			tempPath: "/tmp",
			isPrivate: _ => false,
			isWritable: _ => true,
			directoryExists: _ => true);
		Assert.False(overrideNonPrivateDropbear.Safe);

		var overrideReadOnly = HostEnvironmentProbe.ProbeDropbearWorkDir(
			sshKind: "dropbear",
			overrideDir: "/private/ro",
			candidates: [],
			tempPath: "/tmp",
			isPrivate: _ => true,
			isWritable: _ => false,
			directoryExists: _ => true);
		Assert.False(overrideReadOnly.Safe);
	}

	[Fact]
	public async Task ValidationPipeline_CopiesNestedScreenshotsEvenWhenStep9Fails()
	{
		WriteFile("Common/Sample.cs", string.Join('\n', LicenseHeaderChecker.RenderHeaderLines("slash")) + "\n\nnamespace Sample;\n");
		WriteFile("Tests/bin/Debug/net10.0/screenshots/main-ui.png", "root");
		WriteFile("Tests/bin/Debug/net10.0/screenshots/themes/dark.png", "dark");
		WriteFile("Tests/bin/Debug/net10.0/screenshots/search-suite-ux/bar.png", "bar");

		var resultsDir = Path.Combine(_tempRoot, "ci-results");
		var fakeRunner = new FakeCommandRunner { FailOnSubstring = "FullyQualifiedName!~Integration" };

		var pipeline = new ValidationPipeline(
			_tempRoot,
			new CiOptions { NoRestore = true, SkipIntegration = true, ResultsDir = resultsDir },
			fakeRunner,
			new StringWriter(),
			new StringWriter());

		var exitCode = await pipeline.ExecuteAsync();
		Assert.Equal(1, exitCode);
		Assert.Equal("root", File.ReadAllText(Path.Combine(resultsDir, "screenshots", "main-ui.png")));
		Assert.Equal("dark", File.ReadAllText(Path.Combine(resultsDir, "screenshots", "themes", "dark.png")));
		Assert.Equal("bar", File.ReadAllText(Path.Combine(resultsDir, "screenshots", "search-suite-ux", "bar.png")));
	}

	[Fact]
	public void HostEnvironmentProbe_DetectsSpotlightBlindSpots()
	{
		Assert.NotNull(HostEnvironmentProbe.GetSpotlightBlindSpotReason("/tmp/repo"));
		Assert.NotNull(HostEnvironmentProbe.GetSpotlightBlindSpotReason("/private/tmp/repo"));
		Assert.NotNull(HostEnvironmentProbe.GetSpotlightBlindSpotReason("/var/folders/repo"));
		Assert.NotNull(HostEnvironmentProbe.GetSpotlightBlindSpotReason("/Users/dev/.hidden/repo"));
		Assert.Null(HostEnvironmentProbe.GetSpotlightBlindSpotReason("/Users/dev/Projects/CrabCommander"));
	}

	[Fact]
	public async Task ValidationPipeline_DryRunAndExecutionFlow_WorkWithFakeRunner()
	{
		var fakeRunner = new FakeCommandRunner();
		var stdout = new StringWriter();
		var stderr = new StringWriter();

		var dryRunPipeline = new ValidationPipeline(
			_tempRoot,
			new CiOptions { DryRun = true, SkipIntegration = true },
			fakeRunner,
			stdout,
			stderr);
		var dryExit = await dryRunPipeline.ExecuteAsync();
		Assert.Equal(0, dryExit);
		Assert.Empty(fakeRunner.Calls);
		Assert.Contains("Execution Plan (dry run):", stdout.ToString());

		// Real run against a tiny compliant temp repo: fails stop subsequent steps unless --keep-going.
		WriteFile("Common/Sample.cs", string.Join('\n', LicenseHeaderChecker.RenderHeaderLines("slash")) + "\n\nnamespace Sample;\n");
		fakeRunner.FailOnSubstring = "format";

		var stopPipeline = new ValidationPipeline(
			_tempRoot,
			new CiOptions { NoRestore = true, SkipIntegration = true },
			fakeRunner,
			new StringWriter(),
			new StringWriter());
		var stopExit = await stopPipeline.ExecuteAsync();
		Assert.Equal(1, stopExit);
		Assert.DoesNotContain(fakeRunner.Calls, c => c.Args.Contains("build"));

		fakeRunner.Calls.Clear();
		var keepGoingOut = new StringWriter();
		var keepGoingPipeline = new ValidationPipeline(
			_tempRoot,
			new CiOptions { NoRestore = true, SkipIntegration = true, KeepGoing = true },
			fakeRunner,
			keepGoingOut,
			new StringWriter());
		var keepExit = await keepGoingPipeline.ExecuteAsync();
		Assert.Equal(1, keepExit);
		Assert.Contains(fakeRunner.Calls, c => c.Args.Contains("build"));
		Assert.Contains("FAIL", keepGoingOut.ToString());
	}

	[Fact]
	public void LicenseHeaderChecker_AddsChecksUpdatesAndPreservesFormats()
	{
		// Missing slash file with UTF-8 BOM and CRLF.
		var csPath = WriteFile("src/Hello.cs", "namespace Demo;\r\npublic class Hello {}\r\n", eolBom: true);

		// Missing XML file with XML declaration.
		var axamlPath = WriteFile("src/View.axaml", "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<Window />\n");

		// Missing Python file with shebang and PEP-263 coding cookie.
		var pyPath = WriteFile("scripts/tool.py", "#!/usr/bin/env python3\n# -*- coding: utf-8 -*-\nprint('hi')\n");

		// Outdated Crab Commander header.
		var outdatedPath = WriteFile(
			"src/Old.cs",
			"// Copyright (C) 2020 Will Thomas\n// This file is part of Crab Commander.\n\nnamespace Old;\n");

		// Excluded files that must be untouched.
		var mitPath = WriteFile("Everything3.Net/Client.cs", "// SPDX-License-Identifier: MIT\nnamespace E3;\n");
		var mitTestPath = WriteFile("Everything3.Net.Tests/CodecTests.cs", "// SPDX-License-Identifier: MIT\nnamespace E3T;\n");
		var sampleMediaPath = WriteFile("Common/SampleMedia/test.yaml", "key: value\n");
		var designerPath = WriteFile("src/Form.Designer.cs", "namespace Gen;\n");
		var generatedPath = WriteFile("src/Gen.g.cs", "namespace Gen;\n");
		var autoGenMarkerPath = WriteFile("src/Marked.cs", "// <auto-generated />\nnamespace Auto;\n");
		var binPath = WriteFile("bin/Ignored.cs", "namespace Ignored;\n");
		var thirdPartyPath = WriteFile("src/ThirdParty.cs", "// Copyright (C) 2024 Other Author\nnamespace Third;\n");
		var nonUtf8Path = Path.Combine(_tempRoot, "src", "Binary.cs");
		System.IO.Directory.CreateDirectory(Path.GetDirectoryName(nonUtf8Path)!);
		File.WriteAllBytes(nonUtf8Path, [0xFF, 0xFE, 0x00, 0x01]);

		// --check fails when missing/outdated exist.
		var checkStderr = new StringWriter();
		var initialCheck = LicenseHeaderChecker.Run(
			_tempRoot,
			new LicenseHeaderOptions { Check = true },
			new StringWriter(),
			checkStderr);
		Assert.Equal(1, initialCheck.ExitCode);
		Assert.Equal(3, initialCheck.Missing);
		Assert.Equal(1, initialCheck.Outdated);
		Assert.Contains("third-party copyright", checkStderr.ToString());

		// --dry-run modifies nothing.
		var dryRun = LicenseHeaderChecker.Run(
			_tempRoot,
			new LicenseHeaderOptions { DryRun = true, Update = true },
			new StringWriter(),
			new StringWriter());
		Assert.Equal(0, dryRun.ExitCode);
		Assert.DoesNotContain("GNU Affero", File.ReadAllText(axamlPath));

		// Default add (without --update) adds missing, skips outdated.
		var addOnly = LicenseHeaderChecker.Run(
			_tempRoot,
			new LicenseHeaderOptions(),
			new StringWriter(),
			new StringWriter());
		Assert.Equal(0, addOnly.ExitCode);
		Assert.Equal(3, addOnly.Added);
		Assert.Equal(0, addOnly.Updated);
		Assert.Equal(1, addOnly.Outdated);

		// Verify BOM & CRLF preserved on Hello.cs.
		var csBytes = File.ReadAllBytes(csPath);
		Assert.Equal([0xEF, 0xBB, 0xBF], csBytes[..3]);
		var csText = Encoding.UTF8.GetString(csBytes, 3, csBytes.Length - 3);
		Assert.Contains("// Copyright (C) 2023-2026 Will Thomas\r\n", csText);
		Assert.DoesNotMatch(@"(?<!\r)\n", csText);
		Assert.EndsWith("public class Hello {}\r\n", csText);

		// Verify XML declaration stays on line 1.
		var axamlText = File.ReadAllText(axamlPath);
		Assert.StartsWith("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n\n<!--\n", axamlText);
		Assert.EndsWith("<Window />\n", axamlText);

		// Verify shebang + PEP-263 stay at top of Python file.
		var pyText = File.ReadAllText(pyPath);
		Assert.StartsWith("#!/usr/bin/env python3\n# -*- coding: utf-8 -*-\n\n# Copyright (C) 2023-2026 Will Thomas\n", pyText);
		Assert.EndsWith("print('hi')\n", pyText);

		// Verify outdated was NOT rewritten yet.
		Assert.Contains("Copyright (C) 2020", File.ReadAllText(outdatedPath));

		// Run with --update to rewrite outdated header.
		var updateRun = LicenseHeaderChecker.Run(
			_tempRoot,
			new LicenseHeaderOptions { Update = true },
			new StringWriter(),
			new StringWriter());
		Assert.Equal(0, updateRun.ExitCode);
		Assert.Equal(1, updateRun.Updated);
		Assert.Contains("Copyright (C) 2023-2026 Will Thomas", File.ReadAllText(outdatedPath));
		Assert.DoesNotContain("Copyright (C) 2020", File.ReadAllText(outdatedPath));

		// Re-running --check is now clean and idempotent.
		var finalCheck = LicenseHeaderChecker.Run(
			_tempRoot,
			new LicenseHeaderOptions { Check = true },
			new StringWriter(),
			new StringWriter());
		Assert.Equal(0, finalCheck.ExitCode);
		Assert.Equal(4, finalCheck.UpToDate);
		Assert.Equal(0, finalCheck.Missing);
		Assert.Equal(0, finalCheck.Outdated);

		// Verify excluded files untouched.
		Assert.Equal("// SPDX-License-Identifier: MIT\nnamespace E3;\n", File.ReadAllText(mitPath));
		Assert.Equal("// SPDX-License-Identifier: MIT\nnamespace E3T;\n", File.ReadAllText(mitTestPath));
		Assert.Equal("key: value\n", File.ReadAllText(sampleMediaPath));
		Assert.Equal("namespace Gen;\n", File.ReadAllText(designerPath));
		Assert.Equal("namespace Gen;\n", File.ReadAllText(generatedPath));
		Assert.Equal("// <auto-generated />\nnamespace Auto;\n", File.ReadAllText(autoGenMarkerPath));
		Assert.Equal("namespace Ignored;\n", File.ReadAllText(binPath));
		Assert.Equal("// Copyright (C) 2024 Other Author\nnamespace Third;\n", File.ReadAllText(thirdPartyPath));
		Assert.Equal(new byte[] { 0xFF, 0xFE, 0x00, 0x01 }, File.ReadAllBytes(nonUtf8Path));
	}

	[Fact]
	public void LicenseHeaderChecker_SupportsExplicitPaths()
	{
		var fileA = WriteFile("a/One.cs", "namespace A;\n");
		var fileB = WriteFile("b/Two.cs", "namespace B;\n");

		var res = LicenseHeaderChecker.Run(
			_tempRoot,
			new LicenseHeaderOptions { Check = true, Paths = [fileA] },
			new StringWriter(),
			new StringWriter());

		Assert.Equal(1, res.ExitCode);
		Assert.Equal(1, res.Missing);
		Assert.DoesNotContain(res.Evaluations, e => e.FilePath == Path.GetFullPath(fileB));
	}

	[Fact]
	public void RepoPolicyChecker_EnforcesMitIsolationAndZeroAvaloniaLayering()
	{
		// Clean layout.
		WriteFile("Everything3.Net/Good.cs", "// SPDX-License-Identifier: MIT\nnamespace E3;\n");
		WriteFile("Everything3.Net/Auto.g.cs", "namespace Generated;\n");
		WriteFile("Everything3.Net/Everything3.Net.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
		WriteFile("Everything3.Net.Tests/GoodTests.cs", "// SPDX-License-Identifier: MIT\nnamespace E3T;\n");
		WriteFile("Everything3.Net.Tests/Everything3.Net.Tests.csproj",
			"<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><ProjectReference Include=\"..\\Everything3.Net\\Everything3.Net.csproj\" /></ItemGroup></Project>");
		WriteFile("Common/Common.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"SkiaSharp\" Version=\"3.0.0\" /></ItemGroup></Project>");
		WriteFile("tools/CiRunner/CiRunner.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");

		Assert.True(RepoPolicyChecker.Check(_tempRoot).IsClean);

		// Introduce violations across both rules (including real repo ProjectReference filenames).
		WriteFile("Everything3.Net/MissingSpdx.cs", "namespace Bad;\n");
		WriteFile("Everything3.Net.Tests/AgplMention.cs", "// SPDX-License-Identifier: MIT\n// AGPL-3.0\n");
		WriteFile("Everything3.Net/Everything3.Net.csproj",
			"<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"Grpc.Net.Client\" Version=\"1.0\" /><ProjectReference Include=\"..\\Common\\Common.csproj\" /></ItemGroup></Project>");
		WriteFile("Everything3.Net.Tests/Everything3.Net.Tests.csproj",
			"<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><ProjectReference Include=\"..\\UI\\UI.csproj\" /></ItemGroup></Project>");
		WriteFile("Server.Grpc/Server.Grpc.csproj",
			"<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"Avalonia\" Version=\"12.1.3\" /></ItemGroup></Project>");
		WriteFile("Decoder.Worker/Decoder.Worker.csproj",
			"<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><ProjectReference Include=\"..\\UI\\UI.csproj\" /></ItemGroup></Project>");
		WriteFile("tools/CiRunner/CiRunner.csproj",
			"<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><ProjectReference Include=\"..\\..\\UI.Desktop\\UI.Desktop.csproj\" /></ItemGroup></Project>");

		var result = RepoPolicyChecker.Check(_tempRoot);
		Assert.False(result.IsClean);
		Assert.Contains(result.Violations, v => v.Rule == "MIT-Isolation" && v.RelativePath == "Everything3.Net/MissingSpdx.cs");
		Assert.Contains(result.Violations, v => v.Rule == "MIT-Isolation" && v.RelativePath == "Everything3.Net.Tests/AgplMention.cs");
		Assert.Contains(result.Violations, v => v.Rule == "MIT-Isolation" && v.Message.Contains("Grpc"));
		Assert.Contains(result.Violations, v => v.Rule == "MIT-Isolation" && v.RelativePath == "Everything3.Net/Everything3.Net.csproj" && v.Message.Contains("Common.csproj"));
		Assert.Contains(result.Violations, v => v.Rule == "MIT-Isolation" && v.RelativePath == "Everything3.Net.Tests/Everything3.Net.Tests.csproj" && v.Message.Contains("UI.csproj"));
		Assert.Contains(result.Violations, v => v.Rule == "Zero-Avalonia" && v.RelativePath == "Server.Grpc/Server.Grpc.csproj");
		Assert.Contains(result.Violations, v => v.Rule == "Zero-Avalonia" && v.RelativePath == "Decoder.Worker/Decoder.Worker.csproj");
		Assert.Contains(result.Violations, v => v.Rule == "Zero-Avalonia" && v.RelativePath == "tools/CiRunner/CiRunner.csproj");
	}

	private string WriteFile(string relativePath, string content, bool eolBom = false)
	{
		var fullPath = Path.Combine(_tempRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
		System.IO.Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
		var bytes = Encoding.UTF8.GetBytes(content);
		if (eolBom)
		{
			bytes = [0xEF, 0xBB, 0xBF, .. bytes];
		}

		File.WriteAllBytes(fullPath, bytes);
		return fullPath;
	}

	private sealed class FakeCommandRunner : ICommandRunner
	{
		public List<(string FileName, IReadOnlyList<string> Args, IReadOnlyDictionary<string, string?>? Env)> Calls { get; } = [];
		public string? FailOnSubstring { get; set; }

		public Task<CommandResult> RunAsync(
			string fileName,
			IReadOnlyList<string> args,
			string workingDirectory,
			IReadOnlyDictionary<string, string?>? environment = null,
			bool streamOutput = false,
			string? logPrefix = null,
			CancellationToken cancellationToken = default)
		{
			Calls.Add((fileName, args.ToList(), environment));
			var joined = string.Join(' ', args);
			var exitCode = FailOnSubstring is not null && joined.Contains(FailOnSubstring, StringComparison.Ordinal)
				? 1
				: 0;
			return Task.FromResult(new CommandResult(exitCode, string.Empty, string.Empty));
		}
	}
}
