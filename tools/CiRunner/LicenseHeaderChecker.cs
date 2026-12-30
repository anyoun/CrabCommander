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
using System.Text;
using System.Text.RegularExpressions;

namespace CrabCommander.CiRunner;

public enum LicenseFileStatus
{
	UpToDate,
	Missing,
	Outdated,
	Skipped,
}

public sealed record LicenseFileEvaluation(
	string FilePath,
	string RelativePath,
	LicenseFileStatus Status,
	string Reason = "",
	byte[]? NewBytes = null);

public sealed record LicenseCheckSummary(
	int UpToDate,
	int Missing,
	int Outdated,
	int Updated,
	int Added,
	int Skipped,
	int ExitCode,
	IReadOnlyList<LicenseFileEvaluation> Evaluations);

public static partial class LicenseHeaderChecker
{
	public static readonly IReadOnlyList<string> NoticeLines =
	[
		"Copyright (C) 2023-2026 Will Thomas",
		"",
		"This file is part of Crab Commander.",
		"",
		"Crab Commander is free software: you can redistribute it and/or modify",
		"it under the terms of the GNU Affero General Public License as",
		"published by the Free Software Foundation, either version 3 of the",
		"License, or (at your option) any later version.",
		"",
		"Crab Commander is distributed in the hope that it will be useful,",
		"but WITHOUT ANY WARRANTY; without even the implied warranty of",
		"MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the",
		"GNU Affero General Public License for more details.",
		"",
		"You should have received a copy of the GNU Affero General Public License",
		"along with Crab Commander.  If not, see <https://www.gnu.org/licenses/>.",
	];

	public static readonly IReadOnlyDictionary<string, string> CommentStyleByExtension =
		new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
		{
			[".cs"] = "slash",
			[".proto"] = "slash",
			[".axaml"] = "xml",
			[".props"] = "xml",
			[".targets"] = "xml",
			[".csproj"] = "xml",
			[".manifest"] = "xml",
			[".config"] = "xml",
			[".py"] = "hash",
			[".sh"] = "hash",
			[".yaml"] = "hash",
			[".yml"] = "hash",
		};

	public static readonly IReadOnlySet<string> ExcludedDirs =
		new HashSet<string>(StringComparer.Ordinal)
		{
			".git",
			"bin",
			"obj",
			"dist",
			".local",
			".vs",
			".idea",
			"__pycache__",
			"node_modules",
		};

	public static readonly IReadOnlyList<string> ExcludedRelativePrefixes =
	[
		"Common/SampleMedia",
		// Standalone MIT-licensed library and tests (carry SPDX-License-Identifier: MIT).
		"Everything3.Net",
		"Everything3.Net.Tests",
	];

	public static readonly IReadOnlyList<string> ExcludedSuffixes =
	[
		".designer.cs",
		".g.cs",
		".g.i.cs",
	];

	private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];
	private static readonly UTF8Encoding StrictUtf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

	[GeneratedRegex(@"^[ \t]*#.*?coding[:=][ \t]*[-\w.]+")]
	private static partial Regex Pep263Regex();

	[GeneratedRegex(@"^\s*<\?xml\b[^>]*\?>")]
	private static partial Regex XmlDeclRegex();

	public static IReadOnlyList<string> RenderHeaderLines(string style)
	{
		return style switch
		{
			"slash" => NoticeLines.Select(line => line.Length > 0 ? $"// {line}" : "//").ToList(),
			"hash" => NoticeLines.Select(line => line.Length > 0 ? $"# {line}" : "#").ToList(),
			"xml" => ["<!--", .. NoticeLines.Select(line => line.Length > 0 ? $"  {line}" : string.Empty), "-->"],
			_ => throw new ArgumentException($"Unsupported comment style: {style}", nameof(style)),
		};
	}

	public static string? GetExcludedReason(string relPosix)
	{
		var normalized = relPosix.Replace('\\', '/');
		var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
		foreach (var part in parts)
		{
			if (ExcludedDirs.Contains(part))
			{
				return $"excluded directory '{part}'";
			}
		}

		foreach (var prefix in ExcludedRelativePrefixes)
		{
			if (string.Equals(normalized, prefix, StringComparison.Ordinal) ||
				normalized.StartsWith(prefix + "/", StringComparison.Ordinal))
			{
				return $"excluded path '{prefix}'";
			}
		}

		var lower = normalized.ToLowerInvariant();
		foreach (var suffix in ExcludedSuffixes)
		{
			if (lower.EndsWith(suffix, StringComparison.Ordinal))
			{
				return $"generated suffix '{suffix}'";
			}
		}

		return null;
	}

	public static string? GetStyle(string filePath)
	{
		var ext = Path.GetExtension(filePath);
		return string.IsNullOrEmpty(ext)
			? null
			: CommentStyleByExtension.GetValueOrDefault(ext);
	}

	public static LicenseCheckSummary Run(
		string repoRoot,
		LicenseHeaderOptions options,
		TextWriter? stdout = null,
		TextWriter? stderr = null)
	{
		stdout ??= Console.Out;
		stderr ??= Console.Error;

		var resolvedRoot = Path.GetFullPath(repoRoot);
		var candidates = GatherCandidateFiles(resolvedRoot, options.Paths);

		var upToDate = 0;
		var missing = 0;
		var outdated = 0;
		var updated = 0;
		var added = 0;
		var skipped = 0;
		var evaluations = new List<LicenseFileEvaluation>();

		foreach (var filePath in candidates)
		{
			var ev = EvaluateFile(filePath, resolvedRoot, update: options.Update, stderr: stderr);
			if (ev is null)
			{
				continue;
			}

			evaluations.Add(ev);

			switch (ev.Status)
			{
				case LicenseFileStatus.UpToDate:
					upToDate++;
					if (options.Verbose)
					{
						stdout.WriteLine($"ok: {ev.RelativePath}");
					}
					break;

				case LicenseFileStatus.Skipped:
					skipped++;
					if (options.Verbose)
					{
						stdout.WriteLine($"skip ({ev.Reason}): {ev.RelativePath}");
					}
					break;

				case LicenseFileStatus.Outdated:
					outdated++;
					if (options.Check)
					{
						stdout.WriteLine($"outdated: {ev.RelativePath}");
					}
					else if (!options.Update)
					{
						stdout.WriteLine($"outdated (skipped; pass --update to rewrite): {ev.RelativePath}");
					}
					else if (options.DryRun)
					{
						stdout.WriteLine($"would update: {ev.RelativePath}");
					}
					else
					{
						File.WriteAllBytes(ev.FilePath, ev.NewBytes!);
						updated++;
						stdout.WriteLine($"updated: {ev.RelativePath}");
					}
					break;

				case LicenseFileStatus.Missing:
					missing++;
					if (options.Check)
					{
						stdout.WriteLine($"missing: {ev.RelativePath}");
					}
					else if (options.DryRun)
					{
						stdout.WriteLine($"would add: {ev.RelativePath}");
					}
					else
					{
						File.WriteAllBytes(ev.FilePath, ev.NewBytes!);
						added++;
						stdout.WriteLine($"added: {ev.RelativePath}");
					}
					break;
			}
		}

		int exitCode;
		if (options.Check)
		{
			var failures = missing + outdated;
			stdout.WriteLine($"Summary: {upToDate} up-to-date, {missing} missing, {outdated} outdated, {skipped} skipped.");
			exitCode = failures > 0 ? 1 : 0;
		}
		else if (options.DryRun)
		{
			var updateNote = options.Update ? "would update" : "would skip";
			stdout.WriteLine($"Dry run: {missing} would be added, {outdated} outdated ({updateNote}), {upToDate} up-to-date, {skipped} skipped.");
			exitCode = 0;
		}
		else
		{
			stdout.WriteLine($"Summary: {added} added, {updated} updated, {upToDate} up-to-date, {outdated - updated} outdated skipped, {skipped} excluded/skipped.");
			exitCode = 0;
		}

		return new LicenseCheckSummary(upToDate, missing, outdated, updated, added, skipped, exitCode, evaluations);
	}

	public static LicenseFileEvaluation? EvaluateFile(
		string filePath,
		string repoRoot,
		bool update,
		TextWriter? stderr = null)
	{
		var resolvedFile = Path.GetFullPath(filePath);
		var resolvedRoot = Path.GetFullPath(repoRoot);
		var relPosix = GetRelativePosixPath(resolvedRoot, resolvedFile);

		var excluded = GetExcludedReason(relPosix);
		if (excluded is not null)
		{
			return new LicenseFileEvaluation(resolvedFile, relPosix, LicenseFileStatus.Skipped, excluded);
		}

		var style = GetStyle(resolvedFile);
		if (style is null)
		{
			return null;
		}

		var raw = File.ReadAllBytes(resolvedFile);
		var hasBom = raw.Length >= 3 && raw[0] == Utf8Bom[0] && raw[1] == Utf8Bom[1] && raw[2] == Utf8Bom[2];
		var payload = hasBom ? raw.AsSpan(3) : raw.AsSpan();

		string text;
		try
		{
			text = StrictUtf8NoBom.GetString(payload);
		}
		catch (DecoderFallbackException)
		{
			return new LicenseFileEvaluation(resolvedFile, relPosix, LicenseFileStatus.Skipped, "non-UTF-8 file");
		}

		var headForAutoGen = text.Length > 500 ? text[..500] : text;
		if (headForAutoGen.Contains("<auto-generated", StringComparison.OrdinalIgnoreCase))
		{
			return new LicenseFileEvaluation(resolvedFile, relPosix, LicenseFileStatus.Skipped, "auto-generated marker");
		}

		if (HasThirdPartyCopyright(text))
		{
			stderr?.WriteLine($"warning: skipping '{relPosix}' (third-party copyright notice detected)");
			return new LicenseFileEvaluation(resolvedFile, relPosix, LicenseFileStatus.Skipped, "third-party copyright");
		}

		var eol = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
		var expectedHeader = RenderHeaderLines(style);
		var (preamble, rest) = ExtractPreamble(text, style);
		var (leadingBlock, remainder) = ExtractLeadingCommentBlock(rest, style);

		if (leadingBlock is not null && leadingBlock.SequenceEqual(expectedHeader, StringComparer.Ordinal))
		{
			return new LicenseFileEvaluation(resolvedFile, relPosix, LicenseFileStatus.UpToDate);
		}

		if (leadingBlock is not null && LooksLikeCrabCommanderHeader(leadingBlock))
		{
			if (!update)
			{
				return new LicenseFileEvaluation(resolvedFile, relPosix, LicenseFileStatus.Outdated);
			}

			var updatedText = ComposeDocument(preamble, expectedHeader, remainder, eol);
			return new LicenseFileEvaluation(
				resolvedFile,
				relPosix,
				LicenseFileStatus.Outdated,
				NewBytes: EncodeWithBom(updatedText, hasBom));
		}

		var newText = ComposeDocument(preamble, expectedHeader, rest, eol);
		return new LicenseFileEvaluation(
			resolvedFile,
			relPosix,
			LicenseFileStatus.Missing,
			NewBytes: EncodeWithBom(newText, hasBom));
	}

	private static byte[] EncodeWithBom(string text, bool hasBom)
	{
		var encoded = StrictUtf8NoBom.GetBytes(text);
		if (!hasBom)
		{
			return encoded;
		}

		var withBom = new byte[Utf8Bom.Length + encoded.Length];
		Utf8Bom.CopyTo(withBom, 0);
		encoded.CopyTo(withBom, Utf8Bom.Length);
		return withBom;
	}

	private static string GetRelativePosixPath(string repoRoot, string filePath)
	{
		var comparison = OperatingSystem.IsWindows()
			? StringComparison.OrdinalIgnoreCase
			: StringComparison.Ordinal;

		var normalizedRoot = Path.TrimEndingDirectorySeparator(repoRoot);
		var prefix = normalizedRoot + Path.DirectorySeparatorChar;
		if (filePath.StartsWith(prefix, comparison))
		{
			return filePath[prefix.Length..].Replace('\\', '/');
		}

		return filePath.Replace('\\', '/');
	}

	private static IReadOnlyList<string> GatherCandidateFiles(string repoRoot, IReadOnlyList<string> rawPaths)
	{
		var set = new HashSet<string>(
			OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

		if (rawPaths.Count == 0)
		{
			var repoFiles = DiscoverRepoFiles(repoRoot);
			if (repoFiles is not null)
			{
				set.UnionWith(repoFiles);
			}
			else
			{
				set.UnionWith(WalkFiles(repoRoot));
			}
		}
		else
		{
			var normalizedRoot = Path.TrimEndingDirectorySeparator(repoRoot);
			var comparison = OperatingSystem.IsWindows()
				? StringComparison.OrdinalIgnoreCase
				: StringComparison.Ordinal;

			foreach (var raw in rawPaths)
			{
				var resolved = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
				if (string.Equals(resolved, normalizedRoot, comparison))
				{
					var repoFiles = DiscoverRepoFiles(repoRoot);
					if (repoFiles is not null)
					{
						set.UnionWith(repoFiles);
						continue;
					}
				}

				set.UnionWith(WalkFiles(Path.GetFullPath(raw)));
			}
		}

		return set.OrderBy(p => p, StringComparer.Ordinal).ToList();
	}

	private static List<string>? DiscoverRepoFiles(string repoRoot)
	{
		var gitEntry = Path.Combine(repoRoot, ".git");
		if (!Directory.Exists(gitEntry) && !File.Exists(gitEntry))
		{
			return null;
		}

		try
		{
			var psi = new ProcessStartInfo("git")
			{
				WorkingDirectory = repoRoot,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				UseShellExecute = false,
				CreateNoWindow = true,
			};
			psi.ArgumentList.Add("ls-files");
			psi.ArgumentList.Add("-z");
			psi.ArgumentList.Add("--cached");
			psi.ArgumentList.Add("--others");
			psi.ArgumentList.Add("--exclude-standard");

			using var process = Process.Start(psi);
			if (process is null)
			{
				return null;
			}

			using var stdoutMs = new MemoryStream();
			var stdoutTask = process.StandardOutput.BaseStream.CopyToAsync(stdoutMs);
			var stderrTask = process.StandardError.ReadToEndAsync();
			Task.WhenAll(stdoutTask, stderrTask).GetAwaiter().GetResult();
			process.WaitForExit();

			if (process.ExitCode != 0)
			{
				return null;
			}

			var bytes = stdoutMs.ToArray();
			var files = new List<string>();
			var start = 0;
			for (var i = 0; i < bytes.Length; i++)
			{
				if (bytes[i] != 0)
				{
					continue;
				}

				if (i > start)
				{
					var rel = Encoding.UTF8.GetString(bytes, start, i - start);
					var full = Path.GetFullPath(Path.Combine(repoRoot, rel));
					if (File.Exists(full) && !IsSymlink(full))
					{
						files.Add(full);
					}
				}

				start = i + 1;
			}

			return files;
		}
		catch
		{
			return null;
		}
	}

	private static List<string> WalkFiles(string target)
	{
		if (IsSymlink(target))
		{
			return [];
		}

		if (File.Exists(target))
		{
			return [Path.GetFullPath(target)];
		}

		if (!Directory.Exists(target))
		{
			return [];
		}

		var collected = new List<string>();
		var stack = new Stack<string>();
		stack.Push(Path.GetFullPath(target));

		while (stack.Count > 0)
		{
			var dir = stack.Pop();
			IEnumerable<string> subDirs;
			IEnumerable<string> files;
			try
			{
				subDirs = Directory.EnumerateDirectories(dir).OrderBy(p => p, StringComparer.Ordinal);
				files = Directory.EnumerateFiles(dir).OrderBy(p => p, StringComparer.Ordinal);
			}
			catch
			{
				continue;
			}

			foreach (var file in files)
			{
				if (!IsSymlink(file))
				{
					collected.Add(Path.GetFullPath(file));
				}
			}

			foreach (var subDir in subDirs.Reverse())
			{
				var name = Path.GetFileName(subDir);
				if (!ExcludedDirs.Contains(name) && !IsSymlink(subDir))
				{
					stack.Push(subDir);
				}
			}
		}

		return collected;
	}

	private static bool IsSymlink(string path)
	{
		try
		{
			var attrs = File.GetAttributes(path);
			return (attrs & FileAttributes.ReparsePoint) != 0;
		}
		catch
		{
			return true;
		}
	}

	internal static (string Preamble, string Body) ExtractPreamble(string text, string style)
	{
		if (style == "hash")
		{
			var lines = SplitLines(text, keepEnds: true);
			var idx = 0;
			if (idx < lines.Count && lines[idx].StartsWith("#!", StringComparison.Ordinal))
			{
				idx++;
				if (idx < lines.Count && Pep263Regex().IsMatch(TrimLineEnding(lines[idx])))
				{
					idx++;
				}
			}
			else if (idx < lines.Count && Pep263Regex().IsMatch(TrimLineEnding(lines[idx])))
			{
				idx++;
			}

			if (idx == 0)
			{
				return (string.Empty, text);
			}

			var preamble = string.Concat(lines.Take(idx)).TrimEnd('\r', '\n');
			var rest = string.Concat(lines.Skip(idx));
			return (preamble, rest);
		}

		if (style == "xml")
		{
			var match = XmlDeclRegex().Match(text);
			if (match.Success)
			{
				return (match.Value.Trim(), text[match.Length..]);
			}
		}

		return (string.Empty, text);
	}

	internal static string StripLeadingBlankLines(string text)
	{
		var lines = SplitLines(text, keepEnds: true);
		var idx = 0;
		while (idx < lines.Count && string.IsNullOrWhiteSpace(lines[idx]))
		{
			idx++;
		}

		return idx == 0 ? text : string.Concat(lines.Skip(idx));
	}

	internal static (IReadOnlyList<string>? Block, string Remainder) ExtractLeadingCommentBlock(string rest, string style)
	{
		var trimmed = StripLeadingBlankLines(rest);
		if (trimmed.Length == 0)
		{
			return (null, string.Empty);
		}

		if (style is "slash" or "hash")
		{
			var prefix = style == "slash" ? "//" : "#";
			var lines = SplitLines(trimmed, keepEnds: true);
			var block = new List<string>();
			var idx = 0;

			while (idx < lines.Count)
			{
				var rawLine = TrimLineEnding(lines[idx]);
				var isComment =
					rawLine == prefix ||
					rawLine.StartsWith(prefix + " ", StringComparison.Ordinal) ||
					rawLine.StartsWith(prefix + "\t", StringComparison.Ordinal) ||
					(style == "slash" && rawLine.StartsWith("//", StringComparison.Ordinal) && !rawLine.StartsWith("///", StringComparison.Ordinal)) ||
					(style == "hash" && rawLine.StartsWith('#') && !rawLine.StartsWith("#!", StringComparison.Ordinal));

				if (isComment)
				{
					block.Add(rawLine);
					idx++;
				}
				else
				{
					break;
				}
			}

			if (block.Count == 0)
			{
				return (null, trimmed);
			}

			return (block, string.Concat(lines.Skip(idx)));
		}

		if (style == "xml")
		{
			if (!trimmed.StartsWith("<!--", StringComparison.Ordinal))
			{
				return (null, trimmed);
			}

			var endIdx = trimmed.IndexOf("-->", StringComparison.Ordinal);
			if (endIdx < 0)
			{
				return (null, trimmed);
			}

			var endPos = endIdx + 3;
			var blockText = trimmed[..endPos];
			var remainder = trimmed[endPos..];
			if (remainder.StartsWith("\r\n", StringComparison.Ordinal))
			{
				remainder = remainder[2..];
			}
			else if (remainder.StartsWith('\n'))
			{
				remainder = remainder[1..];
			}

			var blockLines = SplitLines(blockText, keepEnds: false);
			return (blockLines, remainder);
		}

		return (null, trimmed);
	}

	private static bool LooksLikeCrabCommanderHeader(IReadOnlyList<string> blockLines)
	{
		var joined = string.Join('\n', blockLines).ToLowerInvariant();
		return joined.Contains("copyright", StringComparison.Ordinal) &&
			(joined.Contains("crab commander", StringComparison.Ordinal) ||
			 joined.Contains("will thomas", StringComparison.Ordinal));
	}

	private static bool HasThirdPartyCopyright(string text)
	{
		var firstLines = SplitLines(text, keepEnds: false).Take(30);
		var head = string.Join('\n', firstLines).ToLowerInvariant();
		return head.Contains("copyright", StringComparison.Ordinal) &&
			!head.Contains("will thomas", StringComparison.Ordinal) &&
			!head.Contains("crab commander", StringComparison.Ordinal);
	}

	private static string ComposeDocument(
		string preamble,
		IReadOnlyList<string> headerLines,
		string body,
		string eol)
	{
		var parts = new List<string>(2);
		if (!string.IsNullOrEmpty(preamble))
		{
			parts.Add(preamble);
		}

		parts.Add(string.Join(eol, headerLines));
		var cleanBody = StripLeadingBlankLines(body);
		var separator = eol + eol;
		if (!string.IsNullOrEmpty(cleanBody))
		{
			return string.Join(separator, parts) + separator + cleanBody;
		}

		return string.Join(separator, parts) + eol;
	}

	private static string TrimLineEnding(string line) => line.TrimEnd('\r', '\n');

	private static List<string> SplitLines(string text, bool keepEnds)
	{
		var result = new List<string>();
		var start = 0;
		for (var i = 0; i < text.Length; i++)
		{
			var ch = text[i];
			if (ch == '\r')
			{
				var end = i + 1 < text.Length && text[i + 1] == '\n' ? i + 2 : i + 1;
				result.Add(keepEnds ? text[start..end] : text[start..i]);
				i = end - 1;
				start = end;
			}
			else if (ch == '\n')
			{
				result.Add(keepEnds ? text[start..(i + 1)] : text[start..i]);
				start = i + 1;
			}
		}

		if (start < text.Length)
		{
			result.Add(text[start..]);
		}

		return result;
	}
}
