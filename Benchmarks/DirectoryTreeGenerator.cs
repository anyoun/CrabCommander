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

using Microsoft.Win32.SafeHandles;

namespace CrabCommander.Benchmarks;

/// <summary>What a generated corpus turned out to be, so a run can say what it measured.</summary>
/// <param name="Directory">Where the entries were written.</param>
/// <param name="Files">How many files were created.</param>
/// <param name="Bytes">Their total logical size, which is what a transfer would have to move.</param>
public readonly record struct Corpus(string Directory, int Files, long Bytes)
{
	public string Describe() => $"{Files} files, {Bytes / 1024.0 / 1024.0:F1} MB, in {Directory}";
}

/// <summary>
/// Builds the directory the listing benchmarks measure: a large single directory of deliberately
/// mixed names, from a fixed seed, with explicit timestamps, so two runs of the harness read the
/// same tree. The names carry shared prefixes and extensions on purpose - a listing of
/// <c>a1.txt</c>..<c>a10000.txt</c> would compress to nothing on the wire and would flatter the
/// transfer numbers, which is the opposite of what this corpus is for.
/// </summary>
public static class DirectoryTreeGenerator
{
	public const int DefaultFileCount = 10_000;

	/// <summary>Date the corpus is stamped with, so a re-generated tree lists identically.</summary>
	private static readonly DateTime Stamp = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

	/// <summary>Shared stems: many names differ only in their number, like a real directory of exports.</summary>
	private static readonly string[] Stems =
	[
		"report", "budget", "invoice", "screenshot", "notes", "meeting", "roadmap", "backup",
		"log", "export", "draft", "final", "config", "readme", "index"
	];

	private static readonly string[] Extensions =
	[
		".txt", ".cs", ".log", ".png", ".bin", ".json", ".md", ".csv", ".pdf", ".yaml"
	];

	/// <summary>Names with characters outside ASCII, which cost more bytes and compress unevenly.</summary>
	private static readonly string[] UnicodeStems =
	[
		"résumé", "отчёт", "報告書", "Entwürfe", "café-menu", "日本語メモ", "überblick", "naïve-notes"
	];

	/// <summary>Small sizes on purpose: the listing this measures carries names and sizes, not file
	/// contents, and a 100k-corpus of real payloads would spend disk on bytes no number here uses.
	/// Sparse-by-<c>SetLength</c> keeps generation of 10k-100k entries quick.</summary>
	private static readonly long[] Sizes = [0, 128, 512, 1024, 4096, 16 * 1024];

	/// <summary>
	/// Writes exactly <paramref name="fileCount"/> files into <paramref name="directory"/>, creating
	/// it when needed. Any collision on short-pattern names falls back to a deterministic unique
	/// counter suffix so the requested file count is always reached.
	/// </summary>
	public static Corpus Generate(string directory, int fileCount = DefaultFileCount, int seed = 20261024)
	{
		ArgumentOutOfRangeException.ThrowIfNegative(fileCount);

		System.IO.Directory.CreateDirectory(directory);
		var random = new Random(seed);
		var bytes = 0L;
		var names = new HashSet<string>(fileCount, StringComparer.Ordinal);
		var entries = new (string Path, long Size, DateTime Stamp)[fileCount];

		for (var i = 0; i < fileCount; i++)
		{
			var name = NameFor(random, i, out var stem, out var extension);
			if (!names.Add(name))
			{
				name = MakeUniqueName(names, stem, extension, i);
			}

			var path = Path.Combine(directory, name);
			var size = Sizes[random.Next(Sizes.Length)];
			var stamp = Stamp.AddSeconds(i % 86400);
			entries[i] = (path, size, stamp);
			bytes += size;
		}

		Parallel.For(0, entries.Length, i =>
		{
			var (path, size, stamp) = entries[i];
			using SafeFileHandle handle = File.OpenHandle(
				path,
				FileMode.Create,
				FileAccess.Write,
				FileShare.None,
				FileOptions.None);
			if (size > 0)
			{
				// The file only has to exist with a size: nothing reads its contents here.
				RandomAccess.SetLength(handle, size);
			}

			File.SetLastWriteTimeUtc(handle, stamp);
		});

		return new Corpus(directory, names.Count, bytes);
	}

	private static string MakeUniqueName(HashSet<string> names, string stem, string extension, int index)
	{
		var candidate = $"{stem}_{index % 250:D3}_{index:D6}{extension}";
		if (names.Add(candidate))
		{
			return candidate;
		}

		var disambiguator = 1;
		while (true)
		{
			candidate = $"{stem}_{index:D6}_{disambiguator}{extension}";
			if (names.Add(candidate))
			{
				return candidate;
			}

			disambiguator++;
		}
	}

	/// <summary>
	/// One name of the mix: mostly a shared stem plus a counter, every seventh one long and nested
	/// looking, every eleventh one non-ASCII, so prefix sharing, length and encoding all vary.
	/// </summary>
	private static string NameFor(Random random, int index, out string stem, out string extension)
	{
		stem = Stems[random.Next(Stems.Length)];
		extension = Extensions[random.Next(Extensions.Length)];

		if (index % 11 == 0)
		{
			var unicode = UnicodeStems[random.Next(UnicodeStems.Length)];
			return $"{unicode}-{stem}-{index:D5}{extension}";
		}

		if (index % 7 == 0)
		{
			// A long name: many directories in the wild are dominated by these.
			return $"{stem}-{index:D5}-{stem}-{index % 97:D2}-{new string('x', 24)}-{extension.TrimStart('.')}{extension}";
		}

		if (index % 3 == 0)
		{
			return $"{stem}_{index % 250:D3}{extension}";
		}

		return $"{stem}{index:D5}{extension}";
	}
}
