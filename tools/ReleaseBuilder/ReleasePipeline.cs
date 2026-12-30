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

namespace CrabCommander.ReleaseBuilder;

public sealed class ReleasePipeline(string repoRoot, ReleaseOptions options)
{
	private static readonly IReadOnlySet<string> LinuxExecutables =
		new HashSet<string>(StringComparer.Ordinal) { "Server.Grpc", "Decoder.Worker" };

	private static readonly IReadOnlySet<string> PosixClientExecutables =
		new HashSet<string>(StringComparer.Ordinal) { "CrabCommander", "Server.Grpc", "Decoder.Worker" };

	private static readonly IReadOnlySet<string> MacOsClientExecutables =
		new HashSet<string>(StringComparer.Ordinal) { "CrabCommander", "Decoder.Worker" };

	private static readonly IReadOnlySet<string> EmptySet =
		new HashSet<string>(StringComparer.Ordinal);

	private static readonly string[] MacOsForbiddenClientFiles =
		["Server.Grpc", "Server.Grpc.exe", "Server.Grpc.dll", "Server.Grpc.deps.json", "Server.Grpc.runtimeconfig.json"];

	internal static string[] ResolveForbiddenClientStageFiles(string rid) =>
		rid.StartsWith("osx-", StringComparison.OrdinalIgnoreCase)
			? MacOsForbiddenClientFiles
			: [];

	internal static IReadOnlySet<string> ResolveClientZipExecutables(string rid) =>
		rid.StartsWith("win", StringComparison.OrdinalIgnoreCase)
			? EmptySet
			: rid.StartsWith("osx-", StringComparison.OrdinalIgnoreCase)
				? MacOsClientExecutables
				: PosixClientExecutables;

	public static string FindRepoRoot(string? startDirectory = null)
	{
		var dir = startDirectory ?? Environment.CurrentDirectory;
		while (!string.IsNullOrEmpty(dir))
		{
			if (File.Exists(Path.Combine(dir, "CrabCommander.sln")))
			{
				return dir;
			}
			dir = Path.GetDirectoryName(dir);
		}

		throw new DirectoryNotFoundException("Could not locate CrabCommander.sln from the current directory.");
	}

	public async Task<int> ExecuteAsync(CancellationToken cancellationToken = default)
	{
		var outputRoot = Path.IsPathRooted(options.OutputDirectory)
			? options.OutputDirectory
			: Path.Combine(repoRoot, options.OutputDirectory);

		var licensePath = Path.Combine(repoRoot, "COPYING.md");
		var thirdPartyNoticesPath = Path.Combine(repoRoot, "THIRD-PARTY-NOTICES.md");
		var readmeInstallPath = Path.Combine(repoRoot, "docs", "README-INSTALL.txt");
		if (!File.Exists(licensePath))
			throw new FileNotFoundException("Missing repository COPYING.md file.", licensePath);
		if (!File.Exists(thirdPartyNoticesPath))
			throw new FileNotFoundException("Missing repository THIRD-PARTY-NOTICES.md file.", thirdPartyNoticesPath);
		if (!File.Exists(readmeInstallPath))
			throw new FileNotFoundException("Missing docs/README-INSTALL.txt.", readmeInstallPath);

		Console.WriteLine($"CrabCommander ReleaseBuilder v{options.Version}");
		Console.WriteLine($"Repository:   {repoRoot}");
		Console.WriteLine($"Output:       {outputRoot}");
		Console.WriteLine($"Client RIDs:  {string.Join(", ", options.ClientRids)}");
		Console.WriteLine($"Linux RIDs:   {(options.IncludeLinuxBundles ? string.Join(", ", options.LinuxRids) : "(skipped)")}");
		if (!string.IsNullOrWhiteSpace(options.ReleaseApiUrl))
		{
			Console.WriteLine($"Release API:  {options.ReleaseApiUrl}");
		}

		if (options.DryRun)
		{
			Console.WriteLine("Dry-run checks passed:");
			Console.WriteLine($"  - COPYING.md present: {licensePath}");
			Console.WriteLine($"  - Third-party notices present: {thirdPartyNoticesPath}");
			Console.WriteLine($"  - Install guide present: {readmeInstallPath}");
			foreach (var linuxRid in options.IncludeLinuxBundles ? options.LinuxRids : [])
			{
				Console.WriteLine($"  - Would publish & pack {linuxRid}.tar.zst + .sha256 (Server.Grpc + Decoder.Worker)");
			}
			foreach (var rid in options.ClientRids)
			{
				Console.WriteLine($"  - Would publish & pack CrabCommander-{options.Version}-{rid}.zip");
			}
			Console.WriteLine($"  - Would generate {Path.Combine(outputRoot, "SHA256SUMS")}");
			return 0;
		}

		Directory.CreateDirectory(outputRoot);

		// Restore in Release configuration once so Debug-only packages (AvaloniaUI.DiagnosticsSupport)
		// are excluded from project.assets.json. Per-RID dotnet publish intentionally omits --no-restore
		// so cross-RID self-contained runtime packs resolve cleanly.
		await RestoreReleaseAsync(cancellationToken).ConfigureAwait(false);

		var remoteBundles = new List<(string ArchivePath, string ShaPath)>();
		var remoteRoot = Path.Combine(outputRoot, "remote");
		if (options.IncludeLinuxBundles)
		{
			foreach (var linuxRid in options.LinuxRids)
			{
				var bundle = await BuildLinuxBundleAsync(linuxRid, remoteRoot, thirdPartyNoticesPath, cancellationToken).ConfigureAwait(false);
				remoteBundles.Add(bundle);
			}
		}

		var createdZips = new List<string>();
		foreach (var rid in options.ClientRids)
		{
			var zipPath = await BuildClientZipAsync(rid, outputRoot, licensePath, thirdPartyNoticesPath, readmeInstallPath, remoteBundles, cancellationToken)
				.ConfigureAwait(false);
			createdZips.Add(zipPath);
		}

		if (options.IncludeLinuxBundles)
		{
			DeleteDirectoryWithinParent(remoteRoot, outputRoot);
		}

		var shaSumsPath = Path.Combine(outputRoot, "SHA256SUMS");
		ArchiveBuilder.WriteSha256Sums(createdZips, shaSumsPath);

		Console.WriteLine();
		Console.WriteLine("Release artifacts generated:");
		foreach (var zip in createdZips)
		{
			var sizeMb = new FileInfo(zip).Length / (1024.0 * 1024.0);
			Console.WriteLine($"  - {Path.GetFileName(zip)} ({sizeMb:F2} MB)");
		}
		Console.WriteLine($"  - {Path.GetFileName(shaSumsPath)}");
		return 0;
	}

	private async Task RestoreReleaseAsync(CancellationToken cancellationToken)
	{
		Console.WriteLine("Restoring solution for Release configuration...");
		var args = new List<string> { "restore", "CrabCommander.sln", "-p:Configuration=Release", "-p:RestorePackagesWithLockFile=false" };
		if (!string.IsNullOrWhiteSpace(options.NuGetConfigPath))
		{
			args.Add("--configfile");
			args.Add(options.NuGetConfigPath);
		}
		await ProcessRunner.RunAsync("dotnet", args, repoRoot, streamOutput: true, logPrefix: "restore", cancellationToken: cancellationToken)
			.ConfigureAwait(false);
	}

	private async Task<(string ArchivePath, string ShaPath)> BuildLinuxBundleAsync(
		string linuxRid,
		string remoteRoot,
		string thirdPartyNoticesPath,
		CancellationToken cancellationToken)
	{
		var stageDir = Path.Combine(remoteRoot, linuxRid);
		RecreateDirectory(stageDir, remoteRoot);

		Console.WriteLine($"Publishing unified Linux bundle ({linuxRid})...");
		await PublishProjectAsync("Server.Grpc/Server.Grpc.csproj", linuxRid, stageDir, linuxRid, cancellationToken).ConfigureAwait(false);
		await PublishProjectAsync("Decoder.Worker/Decoder.Worker.csproj", linuxRid, stageDir, linuxRid, cancellationToken).ConfigureAwait(false);

		StripReleaseExtras(stageDir);
		File.Copy(thirdPartyNoticesPath, Path.Combine(stageDir, "THIRD-PARTY-NOTICES.md"), overwrite: true);
		ValidateStage(stageDir, options.NoAppHost
			? new[] { "Server.Grpc.dll", "Decoder.Worker.dll" }
			: new[] { "Server.Grpc", "Decoder.Worker", "Server.Grpc.dll", "Decoder.Worker.dll" });

		var tarZstPath = Path.Combine(remoteRoot, $"{linuxRid}.tar.zst");
		var shaPath = tarZstPath + ".sha256";
		Console.WriteLine($"Packing {Path.GetFileName(tarZstPath)}...");
		ArchiveBuilder.CreateTarZst(stageDir, tarZstPath, LinuxExecutables);
		ArchiveBuilder.WriteSha256File(tarZstPath, shaPath);
		DeleteDirectoryWithinParent(stageDir, remoteRoot);
		return (tarZstPath, shaPath);
	}

	internal static string[] ResolveExpectedClientStageFiles(string rid, bool noAppHost)
	{
		var isMacOs = rid.StartsWith("osx-", StringComparison.OrdinalIgnoreCase);
		if (noAppHost)
		{
			return isMacOs
				? ["CrabCommander.dll", "Decoder.Worker.dll"]
				: ["CrabCommander.dll", "Server.Grpc.dll", "Decoder.Worker.dll"];
		}

		if (rid.StartsWith("win", StringComparison.OrdinalIgnoreCase))
			return ["CrabCommander.exe", "Server.Grpc.exe", "Decoder.Worker.exe", "CrabCommander.dll", "Server.Grpc.dll", "Decoder.Worker.dll"];

		return isMacOs
			? ["CrabCommander", "Decoder.Worker", "CrabCommander.dll", "Decoder.Worker.dll"]
			: ["CrabCommander", "Server.Grpc", "Decoder.Worker", "CrabCommander.dll", "Server.Grpc.dll", "Decoder.Worker.dll"];
	}

	private async Task<string> BuildClientZipAsync(
		string rid,
		string outputRoot,
		string licensePath,
		string thirdPartyNoticesPath,
		string readmeInstallPath,
		IReadOnlyList<(string ArchivePath, string ShaPath)> remoteBundles,
		CancellationToken cancellationToken)
	{
		var folderName = $"CrabCommander-{options.Version}-{rid}";
		var stageDir = Path.Combine(outputRoot, folderName);
		RecreateDirectory(stageDir, outputRoot);

		var isMacOs = rid.StartsWith("osx-", StringComparison.OrdinalIgnoreCase);

		Console.WriteLine($"Publishing portable client ({rid})...");
		await PublishProjectAsync("UI.Desktop/UI.Desktop.csproj", rid, stageDir, rid, cancellationToken).ConfigureAwait(false);
		if (!isMacOs)
		{
			await PublishProjectAsync("Server.Grpc/Server.Grpc.csproj", rid, stageDir, rid, cancellationToken).ConfigureAwait(false);
		}
		await PublishProjectAsync("Decoder.Worker/Decoder.Worker.csproj", rid, stageDir, rid, cancellationToken).ConfigureAwait(false);

		StripReleaseExtras(stageDir);

		if (remoteBundles.Count > 0)
		{
			var serverBinariesDir = Path.Combine(stageDir, "ServerBinaries");
			Directory.CreateDirectory(serverBinariesDir);
			foreach (var (archivePath, shaPath) in remoteBundles)
			{
				File.Copy(archivePath, Path.Combine(serverBinariesDir, Path.GetFileName(archivePath)), overwrite: true);
				File.Copy(shaPath, Path.Combine(serverBinariesDir, Path.GetFileName(shaPath)), overwrite: true);
			}
		}

		File.Copy(licensePath, Path.Combine(stageDir, "COPYING.md"), overwrite: true);
		File.Copy(thirdPartyNoticesPath, Path.Combine(stageDir, "THIRD-PARTY-NOTICES.md"), overwrite: true);
		File.Copy(readmeInstallPath, Path.Combine(stageDir, "README-INSTALL.txt"), overwrite: true);

		var expected = ResolveExpectedClientStageFiles(rid, options.NoAppHost);
		ValidateStage(stageDir, expected, ResolveForbiddenClientStageFiles(rid));

		var zipPath = Path.Combine(outputRoot, $"{folderName}.zip");
		var executables = ResolveClientZipExecutables(rid);
		Console.WriteLine($"Packing {Path.GetFileName(zipPath)}...");
		ArchiveBuilder.CreatePortableZip(stageDir, folderName, zipPath, executables);
		DeleteDirectoryWithinParent(stageDir, outputRoot);
		return zipPath;
	}

	private async Task PublishProjectAsync(
		string projectRelativePath,
		string rid,
		string outputDir,
		string logPrefix,
		CancellationToken cancellationToken)
	{
		var args = new List<string>
		{
			"publish",
			projectRelativePath,
			"-c", "Release",
			"-r", rid,
			"--self-contained", "true",
			"-p:Configuration=Release",
			$"-p:Version={options.Version}",
			$"-p:InformationalVersion={options.Version}",
			"-p:DebugType=none",
			"-p:DebugSymbols=false",
			"-p:PublishReadyToRun=false",
			"-p:RestorePackagesWithLockFile=false",
			"-p:SatelliteResourceLanguages=en",
			"-o", outputDir,
		};

		if (options.NoAppHost)
		{
			args.Add("-p:UseAppHost=false");
		}
		if (!string.IsNullOrWhiteSpace(options.ReleaseApiUrl))
		{
			args.Add($"-p:CrabCommanderReleaseApiUrl={options.ReleaseApiUrl}");
		}
		if (!string.IsNullOrWhiteSpace(options.NuGetConfigPath))
		{
			args.Add("--configfile");
			args.Add(options.NuGetConfigPath);
		}

		await ProcessRunner.RunAsync("dotnet", args, repoRoot, streamOutput: true, logPrefix: logPrefix, cancellationToken: cancellationToken)
			.ConfigureAwait(false);
	}

	private static readonly HashSet<string> StrippedExactFileNames = new(StringComparer.OrdinalIgnoreCase)
	{
		"createdump",
		"createdump.exe",
		"libmscordaccore.so",
		"libmscordaccore.dylib",
		"mscordaccore.dll",
		"libmscordbi.so",
		"libmscordbi.dylib",
		"mscordbi.dll",
		"libcoreclrtraceptprovider.so",
		"ffmpeg",
		"ffmpeg.exe",
		"ffprobe",
		"ffprobe.exe",
	};

	internal static void StripReleaseExtras(string directory)
	{
		foreach (var filePath in Directory.GetFiles(directory, "*", SearchOption.AllDirectories))
		{
			var name = Path.GetFileName(filePath);
			if (IsForbiddenStageArtifact(name))
			{
				File.Delete(filePath);
			}
		}
	}

	// Single predicate shared by StripReleaseExtras and ValidateStage so deleted and forbidden
	// artifacts cannot drift. Stripping createdump/mscord* intentionally trades crash-dump tooling
	// for smaller portable bundles (~4.8 MB raw saved per stage).
	private static bool IsForbiddenStageArtifact(string fileName) =>
		fileName.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase) ||
		fileName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) ||
		StrippedExactFileNames.Contains(fileName) ||
		fileName.StartsWith("createdump", StringComparison.OrdinalIgnoreCase) ||
		fileName.Contains("mscordaccore", StringComparison.OrdinalIgnoreCase) ||
		fileName.Contains("mscordbi", StringComparison.OrdinalIgnoreCase) ||
		fileName.Contains("libcoreclrtraceptprovider", StringComparison.OrdinalIgnoreCase) ||
		fileName.Contains("avfilter", StringComparison.OrdinalIgnoreCase) ||
		fileName.Contains("avdevice", StringComparison.OrdinalIgnoreCase);

	internal static void ValidateStage(string stageDir, IEnumerable<string> requiredFiles, IEnumerable<string>? forbiddenFiles = null)
	{
		var forbiddenSet = forbiddenFiles is null
			? null
			: new HashSet<string>(forbiddenFiles, StringComparer.OrdinalIgnoreCase);

		foreach (var filePath in Directory.GetFiles(stageDir, "*", SearchOption.AllDirectories))
		{
			var name = Path.GetFileName(filePath);
			if (IsForbiddenStageArtifact(name))
			{
				throw new InvalidOperationException($"Stage directory '{stageDir}' still contains forbidden release artifact '{name}'.");
			}
			if (forbiddenSet is not null && forbiddenSet.Contains(name))
			{
				throw new InvalidOperationException($"Stage directory '{stageDir}' unexpectedly contains platform-forbidden file '{name}'.");
			}
		}

		var diagDll = Path.Combine(stageDir, "AvaloniaUI.DiagnosticsSupport.Avalonia.dll");
		if (File.Exists(diagDll))
		{
			throw new InvalidOperationException($"Release stage '{stageDir}' unexpectedly contains Debug-only '{Path.GetFileName(diagDll)}'.");
		}

		foreach (var required in requiredFiles)
		{
			var path = Path.Combine(stageDir, required);
			if (!File.Exists(path))
			{
				throw new FileNotFoundException($"Expected release artifact '{required}' was not emitted in '{stageDir}'.", path);
			}
		}
	}

	private static void DeleteDirectoryWithinParent(string path, string expectedParent)
	{
		var fullParent = Path.GetFullPath(expectedParent);
		var fullParentPrefix = fullParent.EndsWith(Path.DirectorySeparatorChar)
			? fullParent
			: fullParent + Path.DirectorySeparatorChar;
		var fullPath = Path.GetFullPath(path);
		var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
		if (!fullPath.StartsWith(fullParentPrefix, pathComparison))
		{
			throw new InvalidOperationException($"Refusing to delete staging directory '{fullPath}' outside '{fullParent}'.");
		}

		if (Directory.Exists(fullPath))
		{
			Directory.Delete(fullPath, recursive: true);
		}
	}

	private static void RecreateDirectory(string path, string expectedParent)
	{
		DeleteDirectoryWithinParent(path, expectedParent);
		Directory.CreateDirectory(Path.GetFullPath(path));
	}
}
