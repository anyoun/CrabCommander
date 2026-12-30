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
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using ZstdSharp;

namespace CrabCommander.ReleaseBuilder;

public static class ArchiveBuilder
{
	// POSIX S_IFREG | 0755 and S_IFREG | 0644 shifted into upper 16 bits of ZipArchiveEntry.ExternalAttributes
	internal const int PosixExecutableAttributes = (0x8000 | 0b111_101_101) << 16; // -rwxr-xr-x
	internal const int PosixRegularAttributes = (0x8000 | 0b110_100_100) << 16;    // -rw-r--r--
	private const int PosixExecutableModeBits = 0b111_101_101; // 0755

	private const UnixFileMode TarExecutableMode =
		UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
		UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
		UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

	private const UnixFileMode TarRegularMode =
		UnixFileMode.UserRead | UnixFileMode.UserWrite |
		UnixFileMode.GroupRead |
		UnixFileMode.OtherRead;

	/// <summary>
	/// Creates a gzip-compressed POSIX tar archive (<c>.tar.gz</c>) from <paramref name="sourceDirectory"/>,
	/// stamping <c>0755</c> permissions on executables regardless of the build host OS.
	/// </summary>
	public static void CreateTarGz(
		string sourceDirectory,
		string outputTarGzPath,
		IReadOnlySet<string> executableRelativePaths)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(sourceDirectory);
		ArgumentException.ThrowIfNullOrWhiteSpace(outputTarGzPath);

		EnsureParentDirectory(outputTarGzPath);

		using var outStream = File.Create(outputTarGzPath);
		using var gzip = new GZipStream(outStream, CompressionLevel.SmallestSize);
		WriteTarArchive(gzip, sourceDirectory, executableRelativePaths);
	}

	/// <summary>
	/// Creates a Zstandard-compressed POSIX tar archive (<c>.tar.zst</c>) from <paramref name="sourceDirectory"/>,
	/// stamping <c>0755</c> permissions on executables regardless of the build host OS.
	/// </summary>
	public static void CreateTarZst(
		string sourceDirectory,
		string outputTarZstPath,
		IReadOnlySet<string> executableRelativePaths,
		int compressionLevel = 19)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(sourceDirectory);
		ArgumentException.ThrowIfNullOrWhiteSpace(outputTarZstPath);

		EnsureParentDirectory(outputTarZstPath);

		using var outStream = File.Create(outputTarZstPath);
		using var zstd = new CompressionStream(outStream, level: compressionLevel, bufferSize: 0, leaveOpen: false);
		WriteTarArchive(zstd, sourceDirectory, executableRelativePaths);
	}

	private static void WriteTarArchive(
		Stream destination,
		string sourceDirectory,
		IReadOnlySet<string> executableRelativePaths)
	{
		var files = Directory.GetFiles(sourceDirectory, "*", SearchOption.AllDirectories)
			.OrderBy(f => Path.GetRelativePath(sourceDirectory, f), StringComparer.Ordinal)
			.ToArray();

		using var tar = new TarWriter(destination, TarEntryFormat.Pax, leaveOpen: false);

		foreach (var filePath in files)
		{
			var relPath = Path.GetRelativePath(sourceDirectory, filePath).Replace('\\', '/');
			var info = new FileInfo(filePath);
			using var fileStream = File.OpenRead(filePath);
			var entry = new PaxTarEntry(TarEntryType.RegularFile, relPath)
			{
				DataStream = fileStream,
				Mode = executableRelativePaths.Contains(relPath) ? TarExecutableMode : TarRegularMode,
				ModificationTime = info.LastWriteTimeUtc,
			};
			tar.WriteEntry(entry);
		}
	}

	/// <summary>
	/// Creates a portable <c>.zip</c> archive under a top-level <paramref name="rootFolderName"/> directory,
	/// preserving POSIX <c>0755</c> executable attributes and storing already-compressed <c>.zst</c> and
	/// <c>.gz</c> files uncompressed (level 0). Uses external <c>7z</c>/<c>7zz</c> with optimal Deflate
	/// (<c>-mm=Deflate -mx=9</c>) when available and requested, falling back to <see cref="ZipArchive"/>.
	/// </summary>
	/// <remarks>
	/// On POSIX hosts using external <c>7z</c>/<c>7zz</c>, file permissions inside
	/// <paramref name="stageDirectory"/> may be normalized in-place when its directory name matches
	/// <paramref name="rootFolderName"/>.
	/// </remarks>
	public static void CreatePortableZip(
		string stageDirectory,
		string rootFolderName,
		string outputZipPath,
		IReadOnlySet<string> posixExecutableRelativePaths,
		bool preferExternal7z = true)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(stageDirectory);
		ArgumentException.ThrowIfNullOrWhiteSpace(rootFolderName);
		ArgumentException.ThrowIfNullOrWhiteSpace(outputZipPath);

		var fullStageDir = Path.GetFullPath(stageDirectory);
		var fullOutputZipPath = Path.GetFullPath(outputZipPath);
		var normalizedRoot = rootFolderName.Trim('/');

		EnsureParentDirectory(fullOutputZipPath);

		if (File.Exists(fullOutputZipPath))
		{
			File.Delete(fullOutputZipPath);
		}

		var files = Directory.GetFiles(fullStageDir, "*", SearchOption.AllDirectories)
			.OrderBy(f => Path.GetRelativePath(fullStageDir, f), StringComparer.Ordinal)
			.ToArray();

		var canUse7z = preferExternal7z && (!OperatingSystem.IsWindows() || posixExecutableRelativePaths.Count == 0);
		var sevenZipPath = canUse7z ? FindExternal7z() : null;
		if (sevenZipPath is not null)
		{
			CreatePortableZipWith7z(sevenZipPath, fullStageDir, normalizedRoot, fullOutputZipPath, files, posixExecutableRelativePaths);
			return;
		}

		CreatePortableZipWithDotNet(fullStageDir, normalizedRoot, fullOutputZipPath, files, posixExecutableRelativePaths);
	}

	internal static bool IsPreCompressed(string relativePath) =>
		relativePath.EndsWith(".zst", StringComparison.OrdinalIgnoreCase) ||
		relativePath.EndsWith(".gz", StringComparison.OrdinalIgnoreCase);

	internal static string? FindExternal7z()
	{
		var pathEnv = Environment.GetEnvironmentVariable("PATH");
		if (string.IsNullOrWhiteSpace(pathEnv))
		{
			return null;
		}

		string[] candidates = OperatingSystem.IsWindows()
			? ["7z.exe", "7zz.exe", "7z", "7zz"]
			: ["7z", "7zz"];

		var dirs = pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		foreach (var candidate in candidates)
		{
			foreach (var dir in dirs)
			{
				var fullPath = Path.Combine(dir, candidate);
				if (!File.Exists(fullPath))
				{
					continue;
				}
				if (!OperatingSystem.IsWindows())
				{
					var mode = File.GetUnixFileMode(fullPath);
					const UnixFileMode anyExecute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
					if ((mode & anyExecute) == 0)
					{
						continue;
					}
				}
				return fullPath;
			}
		}

		return null;
	}

	private static void CreatePortableZipWithDotNet(
		string stageDirectory,
		string rootFolderName,
		string outputZipPath,
		string[] files,
		IReadOnlySet<string> posixExecutableRelativePaths)
	{
		using var zipStream = File.Create(outputZipPath);
		using var archive = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: false);

		foreach (var filePath in files)
		{
			var relPath = Path.GetRelativePath(stageDirectory, filePath).Replace('\\', '/');
			var entryName = $"{rootFolderName}/{relPath}";
			var compression = IsPreCompressed(relPath)
				? CompressionLevel.NoCompression
				: CompressionLevel.SmallestSize;

			var entry = archive.CreateEntry(entryName, compression);
			entry.ExternalAttributes = posixExecutableRelativePaths.Contains(relPath)
				? PosixExecutableAttributes
				: PosixRegularAttributes;
			entry.LastWriteTime = new DateTimeOffset(File.GetLastWriteTimeUtc(filePath));

			using var entryStream = entry.Open();
			using var fileStream = File.OpenRead(filePath);
			fileStream.CopyTo(entryStream);
		}
	}

	private static void CreatePortableZipWith7z(
		string sevenZipPath,
		string stageDirectory,
		string rootFolderName,
		string outputZipPath,
		string[] files,
		IReadOnlySet<string> posixExecutableRelativePaths)
	{
		var precompressedRelPaths = new List<string>();
		var presentExecutables = new List<string>();
		var hasRegularFiles = false;

		var normalizedStageDir = Path.TrimEndingDirectorySeparator(stageDirectory);
		var stageParent = Path.GetDirectoryName(normalizedStageDir);
		var matchesRootName = stageParent is not null &&
			string.Equals(Path.GetFileName(normalizedStageDir), rootFolderName, StringComparison.Ordinal);

		var wrapperDir = Path.Combine(Path.GetTempPath(), $"cc-zip7z-{Guid.NewGuid():N}");
		Directory.CreateDirectory(wrapperDir);
		try
		{
			var workingDir = matchesRootName ? stageParent! : wrapperDir;
			var targetRootDir = matchesRootName ? normalizedStageDir : Path.Combine(wrapperDir, rootFolderName);
			if (!matchesRootName)
			{
				Directory.CreateDirectory(targetRootDir);
			}

			foreach (var filePath in files)
			{
				var relPath = Path.GetRelativePath(normalizedStageDir, filePath).Replace('\\', '/');
				var isExecutable = posixExecutableRelativePaths.Contains(relPath);
				if (isExecutable)
				{
					presentExecutables.Add(relPath);
				}

				var effectivePath = filePath;
				if (!matchesRootName)
				{
					effectivePath = Path.Combine(targetRootDir, relPath.Replace('/', Path.DirectorySeparatorChar));
					EnsureParentDirectory(effectivePath);
					File.Copy(filePath, effectivePath, overwrite: true);
				}

				if (!OperatingSystem.IsWindows())
				{
					File.SetUnixFileMode(effectivePath, isExecutable ? TarExecutableMode : TarRegularMode);
				}

				if (IsPreCompressed(relPath))
				{
					precompressedRelPaths.Add(relPath);
				}
				else
				{
					hasRegularFiles = true;
				}
			}

			string? listFilePath = null;
			if (precompressedRelPaths.Count > 0)
			{
				listFilePath = Path.Combine(wrapperDir, "store-files.txt");
				var lines = precompressedRelPaths.Select(rel => $"{rootFolderName}/{rel}");
				File.WriteAllLines(listFilePath, lines, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
			}

			// Pass 1: compress all non-precompressed files using optimal Deflate.
			// Exclude pre-compressed paths using the exact list file so case matches IsPreCompressed on POSIX.
			if (hasRegularFiles)
			{
				var pass1Args = new List<string> { "a", "-tzip", "-mm=Deflate", "-mx=9", "-scsUTF-8" };
				if (listFilePath is not null)
				{
					pass1Args.Add($"-x@{listFilePath}");
				}
				pass1Args.Add(outputZipPath);
				pass1Args.Add(rootFolderName);
				Run7z(sevenZipPath, workingDir, pass1Args);
			}

			// Pass 2: store pre-compressed .zst/.gz files uncompressed (level 0).
			if (listFilePath is not null)
			{
				Run7z(sevenZipPath, workingDir, ["a", "-tzip", "-mx=0", "-scsUTF-8", outputZipPath, $"@{listFilePath}"]);
			}

			if (!hasRegularFiles && precompressedRelPaths.Count == 0)
			{
				// Empty stage directory: create a valid empty zip.
				using var emptyZip = new ZipArchive(File.Create(outputZipPath), ZipArchiveMode.Create, leaveOpen: false);
			}

			VerifyExternalZip(outputZipPath, rootFolderName, presentExecutables, precompressedRelPaths);
		}
		finally
		{
			try
			{
				Directory.Delete(wrapperDir, recursive: true);
			}
			catch
			{
			}
		}
	}

	private static void Run7z(string sevenZipPath, string workingDirectory, IReadOnlyList<string> args)
	{
		var psi = new ProcessStartInfo
		{
			FileName = sevenZipPath,
			WorkingDirectory = workingDirectory,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
			CreateNoWindow = true,
		};
		foreach (var arg in args)
		{
			psi.ArgumentList.Add(arg);
		}

		using var process = Process.Start(psi)
			?? throw new InvalidOperationException($"Failed to start external archiver '{sevenZipPath}'.");
		var stdoutTask = process.StandardOutput.ReadToEndAsync();
		var stderrTask = process.StandardError.ReadToEndAsync();
		process.WaitForExit();
		var stdout = stdoutTask.GetAwaiter().GetResult();
		var stderr = stderrTask.GetAwaiter().GetResult();

		if (process.ExitCode != 0)
		{
			var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
			throw new InvalidOperationException($"External archiver '{sevenZipPath}' failed with exit code {process.ExitCode}: {detail.Trim()}");
		}
	}

	private static void VerifyExternalZip(
		string zipPath,
		string rootFolderName,
		IReadOnlyList<string> presentExecutables,
		IReadOnlyList<string> precompressedRelPaths)
	{
		using var zip = ZipFile.OpenRead(zipPath);

		if (!OperatingSystem.IsWindows())
		{
			foreach (var relPath in presentExecutables)
			{
				var entryName = $"{rootFolderName}/{relPath}";
				var entry = zip.GetEntry(entryName)
					?? throw new InvalidOperationException($"External zip '{zipPath}' is missing expected executable entry '{entryName}'.");
				var mode = (entry.ExternalAttributes >> 16) & 0x1FF;
				if (mode != PosixExecutableModeBits)
				{
					throw new InvalidOperationException(
						$"External zip '{zipPath}' entry '{entryName}' has POSIX mode 0{Convert.ToString(mode, 8)}, expected 0755.");
				}
			}
		}

		foreach (var relPath in precompressedRelPaths)
		{
			var entryName = $"{rootFolderName}/{relPath}";
			var entry = zip.GetEntry(entryName)
				?? throw new InvalidOperationException($"External zip '{zipPath}' is missing expected pre-compressed entry '{entryName}'.");
			if (entry.CompressedLength != entry.Length)
			{
				throw new InvalidOperationException(
					$"External zip '{zipPath}' entry '{entryName}' was compressed ({entry.CompressedLength} != {entry.Length}) instead of stored.");
			}
		}
	}

	private static void EnsureParentDirectory(string filePath)
	{
		var dir = Path.GetDirectoryName(filePath);
		if (!string.IsNullOrEmpty(dir))
		{
			Directory.CreateDirectory(dir);
		}
	}

	public static string ComputeSha256Hex(string filePath)
	{
		using var stream = File.OpenRead(filePath);
		var hash = SHA256.HashData(stream);
		return Convert.ToHexStringLower(hash);
	}

	public static void WriteSha256File(string filePath, string sha256OutputPath)
	{
		var hex = ComputeSha256Hex(filePath);
		File.WriteAllText(sha256OutputPath, $"{hex}  {Path.GetFileName(filePath)}\n");
	}

	public static void WriteSha256Sums(IEnumerable<string> archivePaths, string outputPath)
	{
		var lines = archivePaths
			.Select(path => $"{ComputeSha256Hex(path)}  {Path.GetFileName(path)}")
			.ToArray();
		File.WriteAllText(outputPath, string.Join('\n', lines) + (lines.Length > 0 ? "\n" : string.Empty));
	}
}
