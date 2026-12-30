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

using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using CrabCommander.ReleaseBuilder;
using Xunit;
using ZstdSharp;

namespace CrabCommander.Tests;

public class ReleaseBuilderTests
{
	[Fact]
	public void ReleaseOptions_ParsesFlagsAndDefaults()
	{
		Assert.True(ReleaseOptions.TryParse([], out var defaults, out var err));
		Assert.Null(err);
		Assert.Equal("0.1.0", defaults.Version);
		Assert.Equal(["osx-arm64", "win-x64", "win-arm64", "linux-x64", "linux-arm64"], defaults.ClientRids);
		Assert.DoesNotContain("osx-x64", defaults.ClientRids);
		Assert.True(defaults.IncludeLinuxBundles);
		Assert.Contains("ServerBinaries/linux-*.tar.zst", ReleaseOptions.UsageText, StringComparison.Ordinal);
		Assert.DoesNotContain("osx-x64", ReleaseOptions.UsageText, StringComparison.Ordinal);

		Assert.True(ReleaseOptions.TryParse(
			["--version", "0.2.0", "--rids", "win-x64,osx-arm64", "--no-linux-bundles", "--dry-run", "--release-api-url", "https://api.github.com/repos/a/b/releases/latest"],
			out var custom,
			out err));
		Assert.Null(err);
		Assert.Equal("0.2.0", custom.Version);
		Assert.Equal(["win-x64", "osx-arm64"], custom.ClientRids);
		Assert.False(custom.IncludeLinuxBundles);
		Assert.True(custom.DryRun);
		Assert.Equal("https://api.github.com/repos/a/b/releases/latest", custom.ReleaseApiUrl);

		Assert.False(ReleaseOptions.TryParse(["--unknown"], out _, out _));
		Assert.False(ReleaseOptions.TryParse(["--version", "../1.0"], out _, out _));
		Assert.False(ReleaseOptions.TryParse(["--version", "1.0/2"], out _, out _));
		Assert.False(ReleaseOptions.TryParse(["--rids", "win-x64,../evil"], out _, out _));
		Assert.False(ReleaseOptions.TryParse(["--linux-rids", "linux-x64\\bad"], out _, out _));
	}

	[Fact]
	public void ReleasePipeline_SetsPosixExecutablesForAllNonWindowsRids()
	{
		var osx = ReleasePipeline.ResolveClientZipExecutables("osx-arm64");
		Assert.Contains("CrabCommander", osx);
		Assert.DoesNotContain("Server.Grpc", osx);
		Assert.Contains("Decoder.Worker", osx);

		var linux = ReleasePipeline.ResolveClientZipExecutables("linux-x64");
		Assert.Contains("CrabCommander", linux);
		Assert.Contains("Server.Grpc", linux);
		Assert.Contains("Decoder.Worker", linux);

		Assert.Empty(ReleasePipeline.ResolveClientZipExecutables("win-x64"));
		Assert.Empty(ReleasePipeline.ResolveClientZipExecutables("win-arm64"));

		foreach (var osxRid in new[] { "osx-arm64", "osx-x64" })
		{
			var stage = ReleasePipeline.ResolveExpectedClientStageFiles(osxRid, noAppHost: false);
			Assert.Contains("CrabCommander", stage);
			Assert.Contains("Decoder.Worker", stage);
			Assert.DoesNotContain("Server.Grpc", stage);
			Assert.DoesNotContain("Server.Grpc.dll", stage);

			var noAppHostStage = ReleasePipeline.ResolveExpectedClientStageFiles(osxRid, noAppHost: true);
			Assert.DoesNotContain("Server.Grpc.dll", noAppHostStage);
			Assert.Contains("CrabCommander.dll", noAppHostStage);
			Assert.Contains("Decoder.Worker.dll", noAppHostStage);
		}

		Assert.Contains("Server.Grpc", ReleasePipeline.ResolveExpectedClientStageFiles("linux-x64", noAppHost: false));
		Assert.Contains("Server.Grpc.exe", ReleasePipeline.ResolveExpectedClientStageFiles("win-x64", noAppHost: false));

		foreach (var osxRid in new[] { "osx-arm64", "osx-x64" })
		{
			var forbidden = ReleasePipeline.ResolveForbiddenClientStageFiles(osxRid);
			Assert.Contains("Server.Grpc", forbidden);
			Assert.Contains("Server.Grpc.dll", forbidden);
		}

		Assert.Empty(ReleasePipeline.ResolveForbiddenClientStageFiles("linux-x64"));
		Assert.Empty(ReleasePipeline.ResolveForbiddenClientStageFiles("win-x64"));
	}

	[Fact]
	public void ReleasePipeline_ValidateStage_RejectsMacOsForbiddenServerFiles()
	{
		var tempRoot = Path.Combine(Path.GetTempPath(), $"cc-osx-forbidden-{Guid.NewGuid():N}");
		System.IO.Directory.CreateDirectory(tempRoot);

		try
		{
			File.WriteAllText(Path.Combine(tempRoot, "CrabCommander"), "bin");
			File.WriteAllText(Path.Combine(tempRoot, "Decoder.Worker"), "worker");

			var forbidden = ReleasePipeline.ResolveForbiddenClientStageFiles("osx-arm64");
			ReleasePipeline.ValidateStage(tempRoot, ["CrabCommander", "Decoder.Worker"], forbidden);

			foreach (var unexpected in new[] { "Server.Grpc", "Server.Grpc.dll" })
			{
				var path = Path.Combine(tempRoot, unexpected);
				File.WriteAllText(path, "unexpected");
				Assert.Throws<InvalidOperationException>(() =>
					ReleasePipeline.ValidateStage(tempRoot, ["CrabCommander", "Decoder.Worker"], forbidden));
				File.Delete(path);
			}

			ReleasePipeline.ValidateStage(tempRoot, ["CrabCommander", "Decoder.Worker"], forbidden);
		}
		finally
		{
			if (System.IO.Directory.Exists(tempRoot)) System.IO.Directory.Delete(tempRoot, recursive: true);
		}
	}

	[Fact]
	public async Task ProcessRunner_CapturesOutputAndThrowsStructuredExceptionOnFailure()
	{
		var ok = await ProcessRunner.CaptureAsync("dotnet", ["--version"]);
		Assert.Equal(0, ok.ExitCode);
		Assert.False(string.IsNullOrWhiteSpace(ok.StandardOutput));

		var ex = await Assert.ThrowsAsync<CommandFailedException>(() =>
			ProcessRunner.RunAsync("dotnet", ["nonexistent-subcommand-xyz"]));
		Assert.NotEqual(0, ex.ExitCode);
		Assert.Contains("dotnet nonexistent-subcommand-xyz", ex.CommandLine, StringComparison.Ordinal);
	}

	[Fact]
	public void ArchiveBuilder_CreatesTarGzTarZstAndPortableZipWithPosixModesAndStorePrecompressed()
	{
		var tempRoot = Path.Combine(Path.GetTempPath(), $"cc-arc-{Guid.NewGuid():N}");
		var stage = Path.Combine(tempRoot, "stage");
		System.IO.Directory.CreateDirectory(Path.Combine(stage, "ServerBinaries"));

		try
		{
			File.WriteAllText(Path.Combine(stage, "CrabCommander"), "bin");
			File.WriteAllText(Path.Combine(stage, "Server.Grpc"), "srv");
			File.WriteAllText(Path.Combine(stage, "COPYING.md"), "AGPLv3");

			var tarGz = Path.Combine(tempRoot, "bundle.tar.gz");
			var executables = new HashSet<string>(StringComparer.Ordinal) { "Server.Grpc" };
			ArchiveBuilder.CreateTarGz(stage, tarGz, executables);

			using (var fs = File.OpenRead(tarGz))
			using (var gz = new GZipStream(fs, CompressionMode.Decompress))
			using (var tar = new TarReader(gz))
			{
				var modes = new Dictionary<string, UnixFileMode>();
				while (tar.GetNextEntry() is { } entry)
				{
					modes[entry.Name] = entry.Mode;
				}
				Assert.True(modes["Server.Grpc"].HasFlag(UnixFileMode.UserExecute));
				Assert.False(modes["COPYING.md"].HasFlag(UnixFileMode.UserExecute));
			}

			var tarZst = Path.Combine(tempRoot, "bundle.tar.zst");
			ArchiveBuilder.CreateTarZst(stage, tarZst, executables, compressionLevel: 19);
			Assert.True(new FileInfo(tarZst).Length > 0);

			using (var fs = File.OpenRead(tarZst))
			using (var zstd = new DecompressionStream(fs))
			using (var tar = new TarReader(zstd))
			{
				var modes = new Dictionary<string, UnixFileMode>();
				var contents = new Dictionary<string, string>();
				while (tar.GetNextEntry() is { } entry)
				{
					modes[entry.Name] = entry.Mode;
					using var reader = new StreamReader(entry.DataStream!);
					contents[entry.Name] = reader.ReadToEnd();
				}
				Assert.True(modes["Server.Grpc"].HasFlag(UnixFileMode.UserExecute));
				Assert.False(modes["COPYING.md"].HasFlag(UnixFileMode.UserExecute));
				Assert.Equal("srv", contents["Server.Grpc"]);
				Assert.Equal("AGPLv3", contents["COPYING.md"]);
			}

			File.Copy(tarGz, Path.Combine(stage, "ServerBinaries", "linux-x64.tar.gz"));
			File.Copy(tarZst, Path.Combine(stage, "ServerBinaries", "linux-x64.tar.zst"));
			var zipPath = Path.Combine(tempRoot, "CrabCommander-0.1.0-osx-arm64.zip");
			ArchiveBuilder.CreatePortableZip(
				stage,
				"CrabCommander-0.1.0-osx-arm64",
				zipPath,
				new HashSet<string>(StringComparer.Ordinal) { "CrabCommander", "Server.Grpc" },
				preferExternal7z: false);

			using (var zip = ZipFile.OpenRead(zipPath))
			{
				var exeEntry = zip.GetEntry("CrabCommander-0.1.0-osx-arm64/CrabCommander")!;
				var docEntry = zip.GetEntry("CrabCommander-0.1.0-osx-arm64/COPYING.md")!;
				var gzEntry = zip.GetEntry("CrabCommander-0.1.0-osx-arm64/ServerBinaries/linux-x64.tar.gz")!;
				var zstEntry = zip.GetEntry("CrabCommander-0.1.0-osx-arm64/ServerBinaries/linux-x64.tar.zst")!;

				Assert.Equal(ArchiveBuilder.PosixExecutableAttributes, exeEntry.ExternalAttributes);
				Assert.Equal(ArchiveBuilder.PosixRegularAttributes, docEntry.ExternalAttributes);
				// Pre-compressed .tar.gz and .tar.zst must be stored without re-compression (CompressedLength == Length)
				Assert.Equal(gzEntry.Length, gzEntry.CompressedLength);
				Assert.Equal(zstEntry.Length, zstEntry.CompressedLength);
			}

			if (ArchiveBuilder.FindExternal7z() is not null)
			{
				var zip7zPath = Path.Combine(tempRoot, "CrabCommander-0.1.0-linux-x64-7z.zip");
				ArchiveBuilder.CreatePortableZip(
					stage,
					"CrabCommander-0.1.0-linux-x64",
					zip7zPath,
					new HashSet<string>(StringComparer.Ordinal) { "CrabCommander", "Server.Grpc" },
					preferExternal7z: true);

				using var zip7z = ZipFile.OpenRead(zip7zPath);
				var exe7z = zip7z.GetEntry("CrabCommander-0.1.0-linux-x64/CrabCommander")!;
				var gz7z = zip7z.GetEntry("CrabCommander-0.1.0-linux-x64/ServerBinaries/linux-x64.tar.gz")!;
				var zst7z = zip7z.GetEntry("CrabCommander-0.1.0-linux-x64/ServerBinaries/linux-x64.tar.zst")!;
				Assert.Equal(0b111_101_101, (exe7z.ExternalAttributes >> 16) & 0x1FF);
				Assert.Equal(gz7z.Length, gz7z.CompressedLength);
				Assert.Equal(zst7z.Length, zst7z.CompressedLength);
			}

			var sumsPath = Path.Combine(tempRoot, "SHA256SUMS");
			ArchiveBuilder.WriteSha256Sums([zipPath], sumsPath);
			var sumsText = File.ReadAllText(sumsPath);
			Assert.Contains("CrabCommander-0.1.0-osx-arm64.zip", sumsText, StringComparison.Ordinal);

			var singleShaPath = tarZst + ".sha256";
			ArchiveBuilder.WriteSha256File(tarZst, singleShaPath);
			Assert.Contains("bundle.tar.zst", File.ReadAllText(singleShaPath), StringComparison.Ordinal);
		}
		finally
		{
			if (System.IO.Directory.Exists(tempRoot)) System.IO.Directory.Delete(tempRoot, recursive: true);
		}
	}

	[Fact]
	public void ArchiveBuilder_CreatePortableZip_MatchesRootNameFastPath_StoresCaseInsensitivePrecompressedAndPreservesModes()
	{
		var tempRoot = Path.Combine(Path.GetTempPath(), $"cc-release-fastpath-{Guid.NewGuid():N}");
		var bundleSrc = Path.Combine(tempRoot, "bundle-src");
		const string rootFolderName = "CrabCommander-0.1.0-linux-x64";
		var stageDir = Path.Combine(tempRoot, rootFolderName);
		try
		{
			System.IO.Directory.CreateDirectory(bundleSrc);
			File.WriteAllText(Path.Combine(bundleSrc, "Server.Grpc"), "srv");

			var tarZst = Path.Combine(tempRoot, "bundle.tar.zst");
			ArchiveBuilder.CreateTarZst(
				bundleSrc,
				tarZst,
				new HashSet<string>(StringComparer.Ordinal) { "Server.Grpc" });

			System.IO.Directory.CreateDirectory(Path.Combine(stageDir, "ServerBinaries"));
			File.WriteAllText(Path.Combine(stageDir, "CrabCommander"), "bin");
			File.WriteAllText(Path.Combine(stageDir, "COPYING.md"), "AGPLv3");
			File.Copy(tarZst, Path.Combine(stageDir, "ServerBinaries", "linux-x64.tar.zst"));
			File.Copy(tarZst, Path.Combine(stageDir, "ServerBinaries", "UPPER.ZST"));

			var executables = new HashSet<string>(StringComparer.Ordinal) { "CrabCommander" };

			var zipDotNetPath = Path.Combine(tempRoot, "dotnet.zip");
			ArchiveBuilder.CreatePortableZip(stageDir, rootFolderName, zipDotNetPath, executables, preferExternal7z: false);
			using (var zip = ZipFile.OpenRead(zipDotNetPath))
			{
				var exe = zip.GetEntry($"{rootFolderName}/CrabCommander")!;
				var doc = zip.GetEntry($"{rootFolderName}/COPYING.md")!;
				var lowerZst = zip.GetEntry($"{rootFolderName}/ServerBinaries/linux-x64.tar.zst")!;
				var upperZst = zip.GetEntry($"{rootFolderName}/ServerBinaries/UPPER.ZST")!;
				Assert.Equal(ArchiveBuilder.PosixExecutableAttributes, exe.ExternalAttributes);
				Assert.Equal(ArchiveBuilder.PosixRegularAttributes, doc.ExternalAttributes);
				Assert.Equal(lowerZst.Length, lowerZst.CompressedLength);
				Assert.Equal(upperZst.Length, upperZst.CompressedLength);
			}

			if (ArchiveBuilder.FindExternal7z() is not null)
			{
				var zip7zPath = Path.Combine(tempRoot, "sevenzip.zip");
				ArchiveBuilder.CreatePortableZip(stageDir, rootFolderName, zip7zPath, executables, preferExternal7z: true);
				using var zip7z = ZipFile.OpenRead(zip7zPath);
				var exe = zip7z.GetEntry($"{rootFolderName}/CrabCommander")!;
				var doc = zip7z.GetEntry($"{rootFolderName}/COPYING.md")!;
				var lowerZst = zip7z.GetEntry($"{rootFolderName}/ServerBinaries/linux-x64.tar.zst")!;
				var upperZst = zip7z.GetEntry($"{rootFolderName}/ServerBinaries/UPPER.ZST")!;
				Assert.Equal(0b111_101_101, (exe.ExternalAttributes >> 16) & 0x1FF);
				Assert.Equal(0b110_100_100, (doc.ExternalAttributes >> 16) & 0x1FF);
				Assert.Equal(lowerZst.Length, lowerZst.CompressedLength);
				Assert.Equal(upperZst.Length, upperZst.CompressedLength);
			}
		}
		finally
		{
			if (System.IO.Directory.Exists(tempRoot)) System.IO.Directory.Delete(tempRoot, recursive: true);
		}
	}

	[Theory]
	[InlineData("ServerBinaries/linux-x64.tar.zst", true)]
	[InlineData("ServerBinaries/linux-arm64.TAR.ZST", true)]
	[InlineData("ServerBinaries/linux-x64.tar.gz", true)]
	[InlineData("archive.GZ", true)]
	[InlineData("CrabCommander.dll", false)]
	[InlineData("themes/dark.yaml", false)]
	public void ArchiveBuilder_IsPreCompressed_MatchesCaseInsensitively(string relPath, bool expected)
	{
		Assert.Equal(expected, ArchiveBuilder.IsPreCompressed(relPath));
	}

	[Fact]
	public void ReleasePipeline_StripReleaseExtrasAndValidateStage_RemovesAndRejectsDebugAndUnusedArtifacts()
	{
		var tempRoot = Path.Combine(Path.GetTempPath(), $"cc-strip-{Guid.NewGuid():N}");
		var stage = Path.Combine(tempRoot, "stage");
		var nativeDir = Path.Combine(stage, "runtimes", "linux-x64", "native");
		System.IO.Directory.CreateDirectory(nativeDir);

		try
		{
			string[] keepFiles =
			[
				"Server.Grpc",
				"Decoder.Worker",
				"THIRD-PARTY-NOTICES.md",
				"runtimes/linux-x64/native/libavutil.so.61",
				"runtimes/linux-x64/native/libavcodec.so.63",
				"runtimes/linux-x64/native/libavformat.so.63",
				"runtimes/linux-x64/native/libswresample.so.7",
				"runtimes/linux-x64/native/libswscale.so.10",
				"runtimes/linux-x64/native/FFmpeg-THIRD-PARTY-NOTICES.txt",
			];

			string[] stripFiles =
			[
				"Server.Grpc.pdb",
				"Avalonia.xml",
				"createdump",
				"createdump.exe",
				"libmscordaccore.so",
				"libmscordaccore.dylib",
				"mscordaccore.dll",
				"libmscordbi.so",
				"libmscordbi.dylib",
				"mscordbi.dll",
				"libcoreclrtraceptprovider.so",
				"runtimes/linux-x64/native/libavfilter.so.12",
				"runtimes/linux-x64/native/avfilter-12.dll",
				"runtimes/linux-x64/native/libavdevice.so.63",
				"runtimes/linux-x64/native/avdevice-63.dll",
				"runtimes/linux-x64/native/ffmpeg",
				"runtimes/linux-x64/native/ffmpeg.exe",
				"runtimes/linux-x64/native/ffprobe",
				"runtimes/linux-x64/native/ffprobe.exe",
			];

			foreach (var rel in keepFiles)
			{
				File.WriteAllText(Path.Combine(stage, rel), "keep");
			}

			// Stage starts clean without stripped files and passes validation.
			ReleasePipeline.ValidateStage(stage, ["Server.Grpc", "Decoder.Worker"]);

			// Each forbidden artifact independently causes ValidateStage to fail.
			foreach (var rel in stripFiles)
			{
				var full = Path.Combine(stage, rel);
				File.WriteAllText(full, "strip");
				Assert.Throws<InvalidOperationException>(() =>
					ReleasePipeline.ValidateStage(stage, ["Server.Grpc", "Decoder.Worker"]));
				File.Delete(full);
			}

			// Add all junk files at once, strip them, and verify only keepFiles remain.
			foreach (var rel in stripFiles)
			{
				File.WriteAllText(Path.Combine(stage, rel), "strip");
			}

			ReleasePipeline.StripReleaseExtras(stage);
			ReleasePipeline.ValidateStage(stage, ["Server.Grpc", "Decoder.Worker"]);

			foreach (var rel in keepFiles)
			{
				Assert.True(File.Exists(Path.Combine(stage, rel)), $"Expected '{rel}' to be preserved.");
			}

			foreach (var rel in stripFiles)
			{
				Assert.False(File.Exists(Path.Combine(stage, rel)), $"Expected '{rel}' to be stripped.");
			}
		}
		finally
		{
			if (System.IO.Directory.Exists(tempRoot)) System.IO.Directory.Delete(tempRoot, recursive: true);
		}
	}
}
