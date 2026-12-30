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

using System.Text.RegularExpressions;
using CrabCommander.CiRunner;
using CrabCommander.ReleaseBuilder;
using SharpYaml.Serialization;
using Xunit;

namespace CrabCommander.Tests;

public partial class GitHubActionsWorkflowTests
{
	private const string ExpectedSemVerRegex =
		@"^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$";

	private static readonly string RepoRoot = ValidationPipeline.FindRepoRoot();

	private static readonly string[] GitHubYamlPaths =
	[
		".github/workflows/ci.yml",
		".github/workflows/release.yml",
		".github/dependabot.yml",
	];

	// Required official actions; exact commit SHAs are validated only for 40-char hex pinning
	// format so weekly Dependabot SHA bumps stay green without lockstep test edits.
	private static readonly IReadOnlySet<string> RequiredActions =
		new HashSet<string>(StringComparer.Ordinal)
		{
			"actions/checkout",
			"actions/setup-dotnet",
			"actions/cache",
			"actions/upload-artifact",
			"actions/download-artifact",
			"actions/attest-build-provenance",
		};

	private static readonly string[] ExpectedServerBundles =
	[
		"linux-x64.tar.zst",
		"linux-x64.tar.zst.sha256",
		"linux-arm64.tar.zst",
		"linux-arm64.tar.zst.sha256",
	];

	[GeneratedRegex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+(/[A-Za-z0-9_.-]+)*@[0-9a-f]{40}$")]
	private static partial Regex PinnedActionRegex();

	[GeneratedRegex(@"\$\{\{\s*(inputs\.|github\.event\.inputs\.|github\.event\.pull_request\.|github\.event\.comment\.|github\.event\.head_commit\.|github\.repository\b|github\.ref_name\b|github\.head_ref\b)")]
	private static partial Regex UntrustedRunInterpolationRegex();

	[GeneratedRegex(@"expected_rids=\(([^)]+)\)")]
	private static partial Regex ExpectedRidsArrayRegex();

	[GeneratedRegex(@"semver_re='([^']+)'")]
	private static partial Regex SemVerAssignmentRegex();

	[Fact]
	public void AllGitHubYamlFiles_ExistParseAndPassLicenseHeaderChecker()
	{
		var fullPaths = GitHubYamlPaths.Select(p => Path.Combine(RepoRoot, p)).ToArray();
		foreach (var path in fullPaths)
		{
			Assert.True(File.Exists(path), $"Expected file does not exist: {path}");
			var doc = LoadYamlRoot(path);
			Assert.NotNull(doc);
		}

		var summary = LicenseHeaderChecker.Run(
			RepoRoot,
			new LicenseHeaderOptions { Check = true, Paths = fullPaths },
			new StringWriter(),
			new StringWriter());

		Assert.Equal(0, summary.ExitCode);
		Assert.Equal(0, summary.Missing);
		Assert.Equal(0, summary.Outdated);
		Assert.Equal(fullPaths.Length, summary.UpToDate);
	}

	[Fact]
	public void AllWorkflowFiles_PinExternalActionsDisableCheckoutCredentialsAndAvoidSetupDotnetCache()
	{
		var seenPins = new HashSet<string>(StringComparer.Ordinal);
		var checkoutCount = 0;

		foreach (var relPath in new[] { ".github/workflows/ci.yml", ".github/workflows/release.yml" })
		{
			var root = LoadYamlRoot(Path.Combine(RepoRoot, relPath));
			var usesRefs = new List<(string Uses, YamlMappingNode Mapping)>();
			CollectMappingsWithKey(root, "uses", (usesNode, mapping) =>
			{
				if (usesNode is YamlScalarNode { Value: not null } scalar)
				{
					usesRefs.Add((scalar.Value, mapping));
				}
			});

			Assert.NotEmpty(usesRefs);
			foreach (var (uses, mapping) in usesRefs)
			{
				if (uses.StartsWith("./", StringComparison.Ordinal))
				{
					continue;
				}

				Assert.True(
					IsPinnedActionReference(uses),
					$"Action reference '{uses}' in '{relPath}' must be pinned to a 40-char lowercase hex commit SHA.");

				var actionName = uses[..uses.IndexOf('@')];
				if (RequiredActions.Contains(actionName))
				{
					seenPins.Add(actionName);
				}

				if (string.Equals(actionName, "actions/checkout", StringComparison.Ordinal))
				{
					checkoutCount++;
					var withNode = GetMapping(mapping, "with");
					Assert.NotNull(withNode);
					Assert.Equal("false", GetScalar(withNode, "persist-credentials"));
				}

				if (string.Equals(actionName, "actions/setup-dotnet", StringComparison.Ordinal))
				{
					var withNode = GetMapping(mapping, "with");
					Assert.NotNull(withNode);
					Assert.Equal("global.json", GetScalar(withNode, "global-json-file"));
					var cacheValue = GetScalar(withNode, "cache");
					Assert.False(
						string.Equals(cacheValue, "true", StringComparison.OrdinalIgnoreCase),
						$"actions/setup-dotnet in '{relPath}' must not set cache: true (use actions/cache instead).");
				}
			}
		}

		Assert.Equal(2, checkoutCount);
		Assert.Equal(RequiredActions.OrderBy(k => k), seenPins.OrderBy(k => k));
	}

	[Fact]
	public void AllWorkflowFiles_EnforceLeastPrivilegePermissions()
	{
		foreach (var relPath in new[] { ".github/workflows/ci.yml", ".github/workflows/release.yml" })
		{
			var root = LoadYamlRoot(Path.Combine(RepoRoot, relPath));
			var topPermissions = GetMapping(root, "permissions");
			Assert.NotNull(topPermissions);
			Assert.Equal("read", GetScalar(topPermissions, "contents"));
			Assert.Single(topPermissions.Children);

			var jobs = GetMapping(root, "jobs");
			Assert.NotNull(jobs);

			foreach (var (jobKey, jobValue) in jobs.Children)
			{
				var jobName = ((YamlScalarNode)jobKey).Value ?? string.Empty;
				var jobMap = Assert.IsType<YamlMappingNode>(jobValue);
				var jobPermissions = GetMapping(jobMap, "permissions");

				if (relPath == ".github/workflows/release.yml" && jobName == "publish")
				{
					Assert.NotNull(jobPermissions);
					Assert.Equal(3, jobPermissions.Children.Count);
					Assert.Equal("write", GetScalar(jobPermissions, "contents"));
					Assert.Equal("write", GetScalar(jobPermissions, "id-token"));
					Assert.Equal("write", GetScalar(jobPermissions, "attestations"));
				}
				else
				{
					Assert.Null(jobPermissions);
				}
			}
		}
	}

	[Fact]
	public void AllWorkflowFiles_DoNotInterpolateUntrustedExpressionsInRunScripts()
	{
		foreach (var relPath in new[] { ".github/workflows/ci.yml", ".github/workflows/release.yml" })
		{
			var root = LoadYamlRoot(Path.Combine(RepoRoot, relPath));
			var runScripts = new List<(string Script, YamlMappingNode Step)>();
			CollectMappingsWithKey(root, "run", (runNode, mapping) =>
			{
				if (runNode is YamlScalarNode { Value: not null } scalar)
				{
					runScripts.Add((scalar.Value, mapping));
				}
			});

			Assert.NotEmpty(runScripts);
			foreach (var (script, _) in runScripts)
			{
				Assert.False(
					HasUntrustedRunInterpolation(script),
					$"Untrusted expression interpolated directly inside run: script in '{relPath}':\n{script}");
				Assert.DoesNotContain("${{", script, StringComparison.Ordinal);
			}
		}
	}

	[Fact]
	public void SecurityValidators_RejectMalformedPinsAndUntrustedExpressions()
	{
		Assert.True(IsPinnedActionReference("actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1"));
		Assert.False(IsPinnedActionReference("actions/checkout@v7.0.1"));
		Assert.False(IsPinnedActionReference("actions/checkout@main"));
		Assert.False(IsPinnedActionReference("actions/checkout@3d3c42e5"));
		Assert.False(IsPinnedActionReference("actions/checkout@3D3C42E5AAC5BA805825DA76410C181273BA90B1"));
		Assert.False(IsPinnedActionReference("actions/checkout"));

		Assert.True(HasUntrustedRunInterpolation("echo ${{ inputs.version }}"));
		Assert.True(HasUntrustedRunInterpolation("echo ${{ github.event.inputs.version }}"));
		Assert.True(HasUntrustedRunInterpolation("echo ${{ github.event.pull_request.title }}"));
		Assert.True(HasUntrustedRunInterpolation("echo ${{ github.event.comment.body }}"));
		Assert.True(HasUntrustedRunInterpolation("echo ${{ github.event.head_commit.message }}"));
		Assert.True(HasUntrustedRunInterpolation("echo ${{ github.repository }}"));
		Assert.True(HasUntrustedRunInterpolation("echo ${{ github.ref_name }}"));
		Assert.True(HasUntrustedRunInterpolation("echo ${{ github.head_ref }}"));
		Assert.False(HasUntrustedRunInterpolation("echo \"$VERSION\""));
		Assert.False(HasUntrustedRunInterpolation("echo \"$RELEASE_API_URL\""));
	}

	[Fact]
	public void CiWorkflow_ConfiguresThreeOsMatrixTriggersOpenSshAndCiRunner()
	{
		var root = LoadYamlRoot(Path.Combine(RepoRoot, ".github/workflows/ci.yml"));
		Assert.Equal("CI", GetScalar(root, "name"));

		var triggers = GetMapping(root, "on");
		Assert.NotNull(triggers);
		var push = GetMapping(triggers, "push");
		Assert.NotNull(push);
		Assert.Contains("main", GetScalarList(push, "branches"));
		Assert.True(HasKey(triggers, "pull_request"));
		Assert.True(HasKey(triggers, "workflow_dispatch"));
		Assert.True(HasKey(triggers, "workflow_call"));

		var concurrency = GetMapping(root, "concurrency");
		Assert.NotNull(concurrency);
		Assert.False(string.IsNullOrWhiteSpace(GetScalar(concurrency, "group")));
		Assert.Contains("pull_request", GetScalar(concurrency, "cancel-in-progress"), StringComparison.Ordinal);

		var topEnv = GetMapping(root, "env");
		Assert.NotNull(topEnv);
		Assert.Equal("true", GetScalar(topEnv, "DOTNET_NOLOGO"));
		Assert.Equal("1", GetScalar(topEnv, "DOTNET_CLI_TELEMETRY_OPTOUT"));

		var jobs = GetMapping(root, "jobs");
		Assert.NotNull(jobs);
		var validate = GetMapping(jobs, "validate");
		Assert.NotNull(validate);
		Assert.Equal("45", GetScalar(validate, "timeout-minutes"));
		var strategy = GetMapping(validate, "strategy");
		Assert.NotNull(strategy);
		Assert.Equal("false", GetScalar(strategy, "fail-fast"));

		var matrix = GetMapping(strategy, "matrix");
		Assert.NotNull(matrix);
		var includes = GetMappingSequence(matrix, "include");
		Assert.Equal(3, includes.Count);

		var osSet = includes.Select(m => GetScalar(m, "os") ?? string.Empty).ToArray();
		Assert.Equal(["ubuntu-24.04", "macos-15", "windows-2025"], osSet);

		var steps = GetMappingSequence(validate, "steps");
		var cacheStep = FindStepByUsesPrefix(steps, "actions/cache@");
		Assert.NotNull(cacheStep);
		var cacheWith = GetMapping(cacheStep, "with");
		Assert.Equal("~/.nuget/packages", GetScalar(cacheWith, "path"));
		Assert.Contains("**/packages.lock.json", GetScalar(cacheWith, "key") ?? string.Empty, StringComparison.Ordinal);

		var linuxPrep = steps.Single(s => GetScalar(s, "name") == "Prepare Linux host dependencies");
		var linuxRun = GetScalar(linuxPrep, "run") ?? string.Empty;
		Assert.Contains("DEBIAN_FRONTEND=noninteractive apt-get install", linuxRun, StringComparison.Ordinal);
		Assert.Contains("openssh-server", linuxRun, StringComparison.Ordinal);
		Assert.DoesNotContain("dropbear-bin", linuxRun, StringComparison.Ordinal);
		Assert.Contains("sudo mkdir -p /run/sshd", linuxRun, StringComparison.Ordinal);
		Assert.Contains("sysctl -n kernel.apparmor_restrict_unprivileged_userns", linuxRun, StringComparison.Ordinal);
		Assert.Contains("sysctl -w kernel.apparmor_restrict_unprivileged_userns=0", linuxRun, StringComparison.Ordinal);
		Assert.Contains("updatedb", linuxRun, StringComparison.Ordinal);
		Assert.Contains("mkdir -p \"$HOME/.cc-workdir\" && chmod 700 \"$HOME/.cc-workdir\"", linuxRun, StringComparison.Ordinal);
		Assert.DoesNotContain("mkdir -m 700 -p", linuxRun, StringComparison.Ordinal);
		Assert.Contains("CRABCOMMANDER_TEST_WORKDIR=", linuxRun, StringComparison.Ordinal);

		var winPrep = steps.Single(s => GetScalar(s, "name") == "Configure Windows long paths");
		Assert.Contains("core.longpaths true", GetScalar(winPrep, "run"), StringComparison.Ordinal);

		var ciRunnerSteps = steps.Where(s => (GetScalar(s, "run") ?? string.Empty).Contains("tools/CiRunner", StringComparison.Ordinal)).ToList();
		Assert.Equal(2, ciRunnerSteps.Count);
		foreach (var step in ciRunnerSteps)
		{
			Assert.Equal("${{ matrix.args }}", GetScalar(GetMapping(step, "env"), "CI_ARGS"));
		}

		var winCiStep = steps.Single(s => GetScalar(s, "name") == "Run unified CI validation (Windows)");
		Assert.Contains("if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }", GetScalar(winCiStep, "run") ?? string.Empty, StringComparison.Ordinal);

		var uploadStep = FindStepByUsesPrefix(steps, "actions/upload-artifact@");
		Assert.NotNull(uploadStep);
		Assert.Equal("always()", GetScalar(uploadStep, "if"));
		Assert.Equal("./ci-results", GetScalar(GetMapping(uploadStep, "with"), "path"));
	}

	[Fact]
	public void ReleaseWorkflow_ValidatesMetaFastFailsPackagesDefaultRidsSmokeTestsZstAndPublishesExactAssets()
	{
		var root = LoadYamlRoot(Path.Combine(RepoRoot, ".github/workflows/release.yml"));
		Assert.Equal("Release", GetScalar(root, "name"));

		var triggers = GetMapping(root, "on");
		Assert.NotNull(triggers);
		var push = GetMapping(triggers, "push");
		Assert.NotNull(push);
		Assert.Contains("v*.*.*", GetScalarList(push, "tags"));

		var dispatch = GetMapping(triggers, "workflow_dispatch");
		Assert.NotNull(dispatch);
		var inputs = GetMapping(dispatch, "inputs");
		Assert.NotNull(inputs);
		Assert.Equal("true", GetScalar(GetMapping(inputs, "version"), "required"));
		Assert.Equal("false", GetScalar(GetMapping(inputs, "publish_release"), "default"));
		Assert.Equal("true", GetScalar(GetMapping(inputs, "draft"), "default"));

		var concurrency = GetMapping(root, "concurrency");
		Assert.NotNull(concurrency);
		Assert.Equal("false", GetScalar(concurrency, "cancel-in-progress"));

		var topEnv = GetMapping(root, "env");
		Assert.NotNull(topEnv);
		Assert.Equal("true", GetScalar(topEnv, "DOTNET_NOLOGO"));
		Assert.Equal("1", GetScalar(topEnv, "DOTNET_CLI_TELEMETRY_OPTOUT"));

		var jobs = GetMapping(root, "jobs");
		Assert.NotNull(jobs);

		var validateMeta = GetMapping(jobs, "validate-meta");
		Assert.NotNull(validateMeta);
		Assert.Equal("10", GetScalar(validateMeta, "timeout-minutes"));
		Assert.False(HasKey(validateMeta, "needs"));
		var metaOutputs = GetMapping(validateMeta, "outputs");
		Assert.NotNull(metaOutputs);
		Assert.Equal("${{ steps.meta.outputs.version }}", GetScalar(metaOutputs, "version"));
		Assert.Equal("${{ steps.meta.outputs.tag }}", GetScalar(metaOutputs, "tag"));
		Assert.Equal("${{ steps.meta.outputs.is_prerelease }}", GetScalar(metaOutputs, "is_prerelease"));

		var metaSteps = GetMappingSequence(validateMeta, "steps");
		var resolveStep = metaSteps.Single(s => GetScalar(s, "id") == "meta");
		var resolveEnv = GetMapping(resolveStep, "env");
		Assert.NotNull(resolveEnv);
		Assert.Equal("${{ github.event_name }}", GetScalar(resolveEnv, "EVENT_NAME"));
		Assert.Equal("${{ github.ref_name }}", GetScalar(resolveEnv, "TAG_NAME"));
		Assert.Equal("${{ inputs.version }}", GetScalar(resolveEnv, "INPUT_VERSION"));
		var resolveRun = GetScalar(resolveStep, "run") ?? string.Empty;
		var semVerMatch = SemVerAssignmentRegex().Match(resolveRun);
		Assert.True(semVerMatch.Success, "validate-meta must define semver_re='...'.");
		Assert.Equal(ExpectedSemVerRegex, semVerMatch.Groups[1].Value);

		var verify = GetMapping(jobs, "verify");
		Assert.NotNull(verify);
		Assert.Equal("validate-meta", GetScalar(verify, "needs"));
		Assert.Equal("./.github/workflows/ci.yml", GetScalar(verify, "uses"));

		var package = GetMapping(jobs, "package");
		Assert.NotNull(package);
		Assert.Equal("45", GetScalar(package, "timeout-minutes"));
		Assert.Equal(["validate-meta", "verify"], GetScalarList(package, "needs"));
		var packageSteps = GetMappingSequence(package, "steps");

		var packageCacheStep = FindStepByUsesPrefix(packageSteps, "actions/cache@");
		Assert.NotNull(packageCacheStep);
		var packageCacheWith = GetMapping(packageCacheStep, "with");
		var packageCacheKey = GetScalar(packageCacheWith, "key") ?? string.Empty;
		var packageRestoreKeys = GetScalar(packageCacheWith, "restore-keys") ?? string.Empty;
		Assert.StartsWith("nuget-release-", packageCacheKey, StringComparison.Ordinal);
		Assert.Contains("**/packages.lock.json", packageCacheKey, StringComparison.Ordinal);
		Assert.Contains("nuget-release-${{ runner.os }}-${{ runner.arch }}-", packageRestoreKeys, StringComparison.Ordinal);
		Assert.Contains("nuget-${{ runner.os }}-${{ runner.arch }}-", packageRestoreKeys, StringComparison.Ordinal);

		var sevenZipStepIndex = FindStepIndex(packageSteps, "Install 7-Zip");
		var buildStepIndex = FindStepIndex(packageSteps, "Package release");
		Assert.True(sevenZipStepIndex >= 0 && sevenZipStepIndex < buildStepIndex, "Install 7-Zip must run before Package release.");
		var sevenZipRun = GetScalar(packageSteps[sevenZipStepIndex], "run") ?? string.Empty;
		Assert.Contains("DEBIAN_FRONTEND=noninteractive apt-get install -y p7zip-full", sevenZipRun, StringComparison.Ordinal);

		var buildStep = packageSteps[buildStepIndex];
		Assert.Equal("${{ needs.validate-meta.outputs.version }}", GetScalar(GetMapping(buildStep, "env"), "VERSION"));
		var buildRun = GetScalar(buildStep, "run") ?? string.Empty;
		var expectedClientRidsCsv = string.Join(',', ReleaseOptions.DefaultClientRids);
		var expectedLinuxRidsCsv = string.Join(',', ReleaseOptions.DefaultLinuxRids);
		Assert.Contains($"--rids \"{expectedClientRidsCsv}\"", buildRun, StringComparison.Ordinal);
		Assert.Contains($"--linux-rids \"{expectedLinuxRidsCsv}\"", buildRun, StringComparison.Ordinal);
		Assert.DoesNotContain("osx-x64", buildRun, StringComparison.Ordinal);

		var verifySumsStep = packageSteps.Single(s => GetScalar(s, "name") == "Verify checksums and archive list");
		var verifySumsRun = GetScalar(verifySumsStep, "run") ?? string.Empty;
		Assert.Contains("sha256sum -c SHA256SUMS", verifySumsRun, StringComparison.Ordinal);
		Assert.Contains("osx-x64", verifySumsRun, StringComparison.Ordinal);
		Assert.Equal(ReleaseOptions.DefaultClientRids, ParseExpectedRidsArray(verifySumsRun));

		var smokeTest = GetMapping(jobs, "smoke-test");
		Assert.NotNull(smokeTest);
		Assert.Equal("20", GetScalar(smokeTest, "timeout-minutes"));
		Assert.Equal(["validate-meta", "package"], GetScalarList(smokeTest, "needs"));
		var smokeIncludes = GetMappingSequence(GetMapping(GetMapping(smokeTest, "strategy"), "matrix"), "include");
		Assert.Equal(["linux-x64", "osx-arm64", "win-x64"], smokeIncludes.Select(m => GetScalar(m, "rid") ?? string.Empty).ToArray());
		Assert.Equal(["ubuntu-24.04", "macos-15", "windows-2025"], smokeIncludes.Select(m => GetScalar(m, "os") ?? string.Empty).ToArray());

		var smokeSteps = GetMappingSequence(smokeTest, "steps");
		var linuxSmoke = GetScalar(smokeSteps.Single(s => GetScalar(s, "name") == "Smoke test Linux archive"), "run") ?? string.Empty;
		var macSmoke = GetScalar(smokeSteps.Single(s => GetScalar(s, "name") == "Smoke test macOS archive"), "run") ?? string.Empty;
		var winSmoke = GetScalar(smokeSteps.Single(s => GetScalar(s, "name") == "Smoke test Windows archive"), "run") ?? string.Empty;

		Assert.Contains("Server.Grpc\" --check-capabilities", linuxSmoke, StringComparison.Ordinal);
		Assert.Contains("command -v zstd", linuxSmoke, StringComparison.Ordinal);
		Assert.Contains("DEBIAN_FRONTEND=noninteractive apt-get install -y zstd", linuxSmoke, StringComparison.Ordinal);
		Assert.Contains("zstd -dc \"${STAGE}/ServerBinaries/linux-x64.tar.zst\" | tar -tf - >/dev/null", linuxSmoke, StringComparison.Ordinal);
		Assert.Contains("zstd -dc \"${STAGE}/ServerBinaries/linux-arm64.tar.zst\" | tar -tf - >/dev/null", linuxSmoke, StringComparison.Ordinal);
		Assert.Contains("if test -e \"${STAGE}/Server.Grpc\"; then", macSmoke, StringComparison.Ordinal);
		Assert.DoesNotContain("! test -e \"${STAGE}/Server.Grpc\"", macSmoke, StringComparison.Ordinal);
		Assert.Contains("Server.Grpc.exe') --check-capabilities", winSmoke, StringComparison.Ordinal);

		foreach (var script in new[] { linuxSmoke, macSmoke, winSmoke })
		{
			Assert.DoesNotContain(".tar.gz", script, StringComparison.Ordinal);
			foreach (var bundle in ExpectedServerBundles)
			{
				Assert.Contains(bundle, script, StringComparison.Ordinal);
			}
		}

		var publish = GetMapping(jobs, "publish");
		Assert.NotNull(publish);
		Assert.Equal("15", GetScalar(publish, "timeout-minutes"));
		Assert.Equal(["validate-meta", "package", "smoke-test"], GetScalarList(publish, "needs"));
		var publishIf = GetScalar(publish, "if") ?? string.Empty;
		Assert.Contains("github.event_name == 'push'", publishIf, StringComparison.Ordinal);
		Assert.Contains("inputs.publish_release == true", publishIf, StringComparison.Ordinal);

		var publishSteps = GetMappingSequence(publish, "steps");
		var publishVerifyStep = publishSteps.Single(s => GetScalar(s, "name") == "Verify checksums and archive list");
		var publishVerifyRun = GetScalar(publishVerifyStep, "run") ?? string.Empty;
		Assert.Contains("sha256sum -c SHA256SUMS", publishVerifyRun, StringComparison.Ordinal);
		Assert.Equal(ReleaseOptions.DefaultClientRids, ParseExpectedRidsArray(publishVerifyRun));

		var attestStep = FindStepByUsesPrefix(publishSteps, "actions/attest-build-provenance@");
		Assert.NotNull(attestStep);
		Assert.Equal("dist/*", GetScalar(GetMapping(attestStep, "with"), "subject-path"));

		var ghStep = publishSteps.Single(s => GetScalar(s, "name") == "Create GitHub release");
		var ghEnv = GetMapping(ghStep, "env");
		Assert.NotNull(ghEnv);
		Assert.Equal("${{ github.repository }}", GetScalar(ghEnv, "GH_REPO"));
		Assert.Equal("${{ needs.validate-meta.outputs.version }}", GetScalar(ghEnv, "VERSION"));
		Assert.Equal("${{ needs.validate-meta.outputs.tag }}", GetScalar(ghEnv, "TAG"));
		Assert.Equal("${{ needs.validate-meta.outputs.is_prerelease }}", GetScalar(ghEnv, "IS_PRERELEASE"));
		Assert.Equal("${{ inputs.draft }}", GetScalar(ghEnv, "IS_DRAFT"));
		var ghRun = GetScalar(ghStep, "run") ?? string.Empty;
		Assert.Equal(ReleaseOptions.DefaultClientRids, ParseExpectedRidsArray(ghRun));
		Assert.Contains("dist/CrabCommander-${VERSION}-${rid}.zip", ghRun, StringComparison.Ordinal);
		Assert.Contains("assets+=(\"dist/SHA256SUMS\")", ghRun, StringComparison.Ordinal);
		Assert.Contains("gh release view \"$TAG\"", ghRun, StringComparison.Ordinal);
		Assert.Contains("gh release upload \"$TAG\" \"${assets[@]}\" --clobber", ghRun, StringComparison.Ordinal);
		Assert.Contains("if [[ \"$EVENT_NAME\" == \"push\" || \"$IS_DRAFT\" == \"false\" ]]; then", ghRun, StringComparison.Ordinal);
		Assert.Contains("edit_args=(--draft=false)", ghRun, StringComparison.Ordinal);
		Assert.Contains("edit_args+=(--prerelease=false)", ghRun, StringComparison.Ordinal);
		Assert.Contains("gh release edit \"$TAG\" \"${edit_args[@]}\"", ghRun, StringComparison.Ordinal);
		Assert.Contains("gh release create \"${args[@]}\"", ghRun, StringComparison.Ordinal);
		Assert.DoesNotContain("dist/CrabCommander-*.zip", ghRun, StringComparison.Ordinal);
	}

	[Theory]
	[InlineData("0.1.0", true)]
	[InlineData("1.2.3", true)]
	[InlineData("1.2.3-rc.1", true)]
	[InlineData("2.0.0-alpha-1.beta.2", true)]
	[InlineData("01.2.3", false)]
	[InlineData("1.02.3", false)]
	[InlineData("1.2.03", false)]
	[InlineData("1.2", false)]
	[InlineData("1.2.3-", false)]
	[InlineData("1.2.3-.rc", false)]
	[InlineData("1.2.3-rc..1", false)]
	[InlineData("1.2.3+build.1", false)]
	[InlineData("v1.2.3", false)]
	[InlineData("", false)]
	public void ReleaseWorkflow_SemVerRegex_MatchesStrictSemVer2(string candidate, bool expectedMatch)
	{
		var root = LoadYamlRoot(Path.Combine(RepoRoot, ".github/workflows/release.yml"));
		var validateMeta = GetMapping(GetMapping(root, "jobs"), "validate-meta");
		var resolveStep = GetMappingSequence(validateMeta, "steps").Single(s => GetScalar(s, "id") == "meta");
		var resolveRun = GetScalar(resolveStep, "run") ?? string.Empty;
		var pattern = SemVerAssignmentRegex().Match(resolveRun).Groups[1].Value;

		Assert.Equal(expectedMatch, Regex.IsMatch(candidate, pattern, RegexOptions.CultureInvariant));
	}

	[Fact]
	public void DependabotConfig_UpdatesGitHubActionsAndNuGetWeekly()
	{
		var root = LoadYamlRoot(Path.Combine(RepoRoot, ".github/dependabot.yml"));
		Assert.Equal("2", GetScalar(root, "version"));
		var updates = GetMappingSequence(root, "updates");
		Assert.Equal(2, updates.Count);

		var ghActions = updates.Single(u => GetScalar(u, "package-ecosystem") == "github-actions");
		Assert.Equal("/", GetScalar(ghActions, "directory"));
		Assert.Equal("weekly", GetScalar(GetMapping(ghActions, "schedule"), "interval"));

		var nuget = updates.Single(u => GetScalar(u, "package-ecosystem") == "nuget");
		Assert.Equal("/", GetScalar(nuget, "directory"));
		Assert.Equal("weekly", GetScalar(GetMapping(nuget, "schedule"), "interval"));
	}

	private static bool IsPinnedActionReference(string value) => PinnedActionRegex().IsMatch(value);

	private static bool HasUntrustedRunInterpolation(string script) => UntrustedRunInterpolationRegex().IsMatch(script);

	private static string[] ParseExpectedRidsArray(string script)
	{
		var match = ExpectedRidsArrayRegex().Match(script);
		Assert.True(match.Success, $"Expected 'expected_rids=(...)' declaration in script:\n{script}");
		return match.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
	}

	private static int FindStepIndex(IReadOnlyList<YamlMappingNode> steps, string stepName)
	{
		for (var i = 0; i < steps.Count; i++)
		{
			if (string.Equals(GetScalar(steps[i], "name"), stepName, StringComparison.Ordinal))
			{
				return i;
			}
		}

		return -1;
	}

	private static YamlMappingNode LoadYamlRoot(string path)
	{
		var yaml = new YamlStream();
		using var reader = new StreamReader(path);
		yaml.Load(reader);
		Assert.Single(yaml.Documents);
		return Assert.IsType<YamlMappingNode>(yaml.Documents[0].RootNode);
	}

	private static void CollectMappingsWithKey(
		YamlNode node,
		string targetKey,
		Action<YamlNode, YamlMappingNode> visitor)
	{
		switch (node)
		{
			case YamlMappingNode mapping:
				foreach (var (keyNode, valueNode) in mapping.Children)
				{
					if (keyNode is YamlScalarNode scalar && string.Equals(scalar.Value, targetKey, StringComparison.Ordinal))
					{
						visitor(valueNode, mapping);
					}
					CollectMappingsWithKey(valueNode, targetKey, visitor);
				}
				break;
			case YamlSequenceNode sequence:
				foreach (var child in sequence.Children)
				{
					CollectMappingsWithKey(child, targetKey, visitor);
				}
				break;
		}
	}

	private static YamlNode? TryGetValue(YamlMappingNode? mapping, string key)
	{
		if (mapping is null)
		{
			return null;
		}

		foreach (var (keyNode, valueNode) in mapping.Children)
		{
			if (keyNode is YamlScalarNode scalar && string.Equals(scalar.Value, key, StringComparison.Ordinal))
			{
				return valueNode;
			}
		}

		return null;
	}

	private static bool HasKey(YamlMappingNode? mapping, string key) => TryGetValue(mapping, key) is not null;

	private static YamlMappingNode? GetMapping(YamlMappingNode? mapping, string key) =>
		TryGetValue(mapping, key) as YamlMappingNode;

	private static string? GetScalar(YamlMappingNode? mapping, string key) =>
		(TryGetValue(mapping, key) as YamlScalarNode)?.Value;

	private static IReadOnlyList<string> GetScalarList(YamlMappingNode? mapping, string key)
	{
		var seq = TryGetValue(mapping, key) as YamlSequenceNode;
		if (seq is null)
		{
			return [];
		}

		return seq.Children.OfType<YamlScalarNode>().Select(s => s.Value ?? string.Empty).ToArray();
	}

	private static IReadOnlyList<YamlMappingNode> GetMappingSequence(YamlMappingNode? mapping, string key)
	{
		var seq = TryGetValue(mapping, key) as YamlSequenceNode;
		if (seq is null)
		{
			return [];
		}

		return seq.Children.OfType<YamlMappingNode>().ToArray();
	}

	private static YamlMappingNode? FindStepByUsesPrefix(IEnumerable<YamlMappingNode> steps, string prefix) =>
		steps.FirstOrDefault(s => (GetScalar(s, "uses") ?? string.Empty).StartsWith(prefix, StringComparison.Ordinal));
}
