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

namespace CrabCommander.Common;

/// <summary>
/// OS-independent helpers for manipulating paths coming from either POSIX (Linux/macOS) or
/// Windows file servers. Unlike <see cref="System.IO.Path"/>, these never rewrite <c>/</c> into
/// <c>\</c> or strip/normalize roots using the *client* OS's rules when talking to a server on a
/// different platform.
/// </summary>
public static class FileSystemPath
{
	public const string ComputerRootPath = "computer://";
	public const string ComputerRootDisplayName = "This PC";

	public static bool IsComputerRoot(string? path)
	{
		if (string.IsNullOrWhiteSpace(path))
		{
			return false;
		}

		var trimmed = path.Trim();
		return string.Equals(trimmed, ComputerRootPath, StringComparison.OrdinalIgnoreCase)
			|| string.Equals(trimmed, "computer:///", StringComparison.OrdinalIgnoreCase)
			|| string.Equals(trimmed, "computer:", StringComparison.OrdinalIgnoreCase);
	}

	public static string? GetParentDirectory(string? path)
	{
		if (string.IsNullOrWhiteSpace(path) || IsComputerRoot(path))
		{
			return null;
		}

		// Windows UNC paths (\\server\share\dir)
		if (path.StartsWith(@"\\", StringComparison.Ordinal))
		{
			var trimmedUnc = path.TrimEnd('/', '\\');
			if (trimmedUnc.Length <= 2)
			{
				return null;
			}

			var segments = trimmedUnc[2..].Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
			if (segments.Length <= 2)
			{
				// Already at \\server or \\server\share.
				return null;
			}

			var lastUncSep = trimmedUnc.LastIndexOfAny(['/', '\\']);
			return lastUncSep > 2 ? trimmedUnc[..lastUncSep] : null;
		}

		// Windows drive-letter paths (C:\, C:\Users\neo, C:/Users/neo)
		if (path.Length >= 2 && char.IsLetter(path[0]) && path[1] == ':')
		{
			var sep = path.Contains('\\')
				? '\\'
				: path.Contains('/')
					? '/'
					: '\\';
			var trimmedDrive = path.TrimEnd('/', '\\');
			if (trimmedDrive.Length == 2)
			{
				return null;
			}

			var lastDriveSep = trimmedDrive.LastIndexOfAny(['/', '\\']);
			if (lastDriveSep < 0)
			{
				return trimmedDrive[..2];
			}

			return lastDriveSep <= 2
				? $"{trimmedDrive[..2]}{sep}"
				: trimmedDrive[..lastDriveSep];
		}

		// POSIX paths (/etc, /home/neo, /)
		if (path[0] == '/')
		{
			var trimmedPosix = path.TrimEnd('/');
			if (trimmedPosix.Length == 0)
			{
				return null;
			}

			var lastSlash = trimmedPosix.LastIndexOf('/');
			return lastSlash <= 0 ? "/" : trimmedPosix[..lastSlash];
		}

		// Relative path fallback
		var trimmedRelative = path.TrimEnd('/', '\\');
		var lastSep = trimmedRelative.LastIndexOfAny(['/', '\\']);
		return lastSep > 0 ? trimmedRelative[..lastSep] : null;
	}

	public static string GetFileName(string? path)
	{
		if (string.IsNullOrEmpty(path) || IsComputerRoot(path))
		{
			return string.Empty;
		}

		var trimmed = path.TrimEnd('/', '\\');
		if (trimmed.Length == 0)
		{
			return string.Empty;
		}

		if (trimmed.Length == 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
		{
			return string.Empty;
		}

		var lastSep = trimmed.LastIndexOfAny(['/', '\\']);
		return lastSep >= 0 ? trimmed[(lastSep + 1)..] : trimmed;
	}

	/// <summary>
	/// Combines <paramref name="directory"/> and a child entry <paramref name="name"/> using
	/// <paramref name="directory"/>'s own path separator conventions (<c>/</c> vs <c>\</c>) rather
	/// than the host OS's <see cref="System.IO.Path.Combine(string, string)"/>.
	/// </summary>
	public static string Combine(string? directory, string? name)
	{
		if (string.IsNullOrEmpty(directory))
		{
			return name ?? string.Empty;
		}

		if (string.IsNullOrEmpty(name))
		{
			return directory;
		}

		var lastChar = directory[^1];
		if (lastChar == '/' || lastChar == '\\')
		{
			return string.Concat(directory, name);
		}

		var lastSlash = directory.LastIndexOf('/');
		var lastBackslash = directory.LastIndexOf('\\');
		char sep;
		if (lastBackslash > lastSlash)
		{
			sep = '\\';
		}
		else if (lastSlash >= 0)
		{
			sep = '/';
		}
		else
		{
			sep = IsWindowsPath(directory) ? '\\' : '/';
		}

		return string.Concat(directory, new ReadOnlySpan<char>(in sep), name);
	}

	/// <summary>
	/// Infers whether <paramref name="path"/> belongs to a Windows server (UNC or drive-letter) or
	/// a POSIX server, falling back to the current OS when the path is empty or relative.
	/// </summary>
	public static bool IsWindowsPath(string? path)
	{
		if (string.IsNullOrWhiteSpace(path))
		{
			return OperatingSystem.IsWindows();
		}

		if (path.StartsWith(@"\\", StringComparison.Ordinal))
		{
			return true;
		}

		if (path.Length >= 2 && char.IsLetter(path[0]) && path[1] == ':')
		{
			return true;
		}

		if (path[0] == '/')
		{
			return false;
		}

		return OperatingSystem.IsWindows();
	}

	/// <summary>
	/// Returns <c>true</c> when <paramref name="path"/> represents a filesystem root
	/// (<c>/</c>, <c>C:\</c>, <c>C:</c>, a UNC share root <c>\\server\share</c>, or <c>computer://</c>).
	/// </summary>
	public static bool IsRootPath(string? path)
	{
		if (string.IsNullOrWhiteSpace(path))
		{
			return false;
		}

		if (IsComputerRoot(path))
		{
			return true;
		}

		if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
		{
			var trimmedUnc = path.TrimEnd('/', '\\');
			if (trimmedUnc.Length <= 2)
			{
				return true;
			}

			var segments = trimmedUnc[2..].Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
			return segments.Length <= 2;
		}

		if (path.Length >= 2 && char.IsLetter(path[0]) && path[1] == ':')
		{
			var trimmedDrive = path.TrimEnd('/', '\\');
			return trimmedDrive.Length == 2;
		}

		if (path[0] == '/')
		{
			return path.TrimEnd('/').Length == 0;
		}

		return false;
	}

	/// <summary>Returns <c>true</c> if any path segment in <paramref name="path"/> is <c>".."</c>.</summary>
	public static bool ContainsParentTraversalSegment(string? path)
	{
		if (string.IsNullOrEmpty(path))
		{
			return false;
		}

		foreach (var segment in path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
		{
			if (segment == "..")
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// Returns <c>true</c> when <paramref name="candidatePath"/> is the same path as, or sits inside,
	/// <paramref name="ancestorPath"/>, using OS-aware case sensitivity and segment boundaries.
	/// </summary>
	public static bool IsSameOrDescendantPath(string? candidatePath, string? ancestorPath)
	{
		if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(ancestorPath))
		{
			return false;
		}

		var candidate = NormalizeUnified(candidatePath);
		var ancestor = NormalizeUnified(ancestorPath);
		if (candidate.Length == 0 || ancestor.Length == 0)
		{
			return false;
		}

		var comparison = IsWindowsPath(ancestorPath) || IsWindowsPath(candidatePath)
			? StringComparison.OrdinalIgnoreCase
			: StringComparison.Ordinal;

		if (string.Equals(candidate, ancestor, comparison))
		{
			return true;
		}

		var prefix = ancestor == "/" ? "/" : ancestor + "/";
		return candidate.StartsWith(prefix, comparison);
	}

	/// <summary>
	/// Rewrites <paramref name="path"/> when it equals or descends from <paramref name="oldPrefix"/>,
	/// replacing that prefix with <paramref name="newPrefix"/> while preserving separator conventions.
	/// </summary>
	public static bool TryRewritePathPrefix(
		string? path,
		string? oldPrefix,
		string? newPrefix,
		out string rewritten)
	{
		rewritten = string.Empty;
		if (string.IsNullOrWhiteSpace(path)
			|| string.IsNullOrWhiteSpace(oldPrefix)
			|| string.IsNullOrWhiteSpace(newPrefix)
			|| !IsSameOrDescendantPath(path, oldPrefix))
		{
			return false;
		}

		var normPath = NormalizeUnified(path);
		var normOld = NormalizeUnified(oldPrefix);
		var comparison = IsWindowsPath(oldPrefix) || IsWindowsPath(path)
			? StringComparison.OrdinalIgnoreCase
			: StringComparison.Ordinal;

		if (string.Equals(normPath, normOld, comparison))
		{
			rewritten = newPrefix;
			return true;
		}

		var suffixStart = normOld == "/" ? 1 : normOld.Length + 1;
		var suffix = normPath[suffixStart..];
		var sep = newPrefix.Contains('\\') ? '\\' : '/';
		if (sep == '\\')
		{
			suffix = suffix.Replace('/', '\\');
		}

		var trimmedNew = newPrefix is "/" ? "/" : newPrefix.TrimEnd('/', '\\');
		rewritten = trimmedNew == "/"
			? "/" + suffix
			: trimmedNew + sep + suffix;
		return true;
	}

	private static string NormalizeUnified(string path)
	{
		if (IsComputerRoot(path))
		{
			return ComputerRootPath;
		}

		var unified = path.Trim().Replace('\\', '/');
		while (unified.Length > 1 && unified.EndsWith('/'))
		{
			unified = unified[..^1];
		}

		if (unified.Length == 2 && char.IsLetter(unified[0]) && unified[1] == ':')
		{
			unified += "/";
		}

		return unified;
	}

	/// <summary>
	/// Trims outer whitespace and strips one matching pair of surrounding single or double quotes
	/// (e.g. from OS "Copy as path" actions).
	/// </summary>
	public static string StripSurroundingQuotes(string? input)
	{
		if (string.IsNullOrWhiteSpace(input))
		{
			return string.Empty;
		}

		var trimmed = input.Trim();
		if (trimmed.Length >= 2 &&
			((trimmed[0] == '"' && trimmed[^1] == '"') ||
			 (trimmed[0] == '\'' && trimmed[^1] == '\'')))
		{
			trimmed = trimmed[1..^1].Trim();
		}

		return trimmed;
	}

	/// <summary>Returns <c>true</c> when <paramref name="rawInput"/> uses <c>~</c> home-directory syntax.</summary>
	public static bool UsesHomeShortcut(string? rawInput)
	{
		var input = StripSurroundingQuotes(rawInput);
		return input == "~"
			|| input.StartsWith("~/", StringComparison.Ordinal)
			|| input.StartsWith("~\\", StringComparison.Ordinal);
	}

	/// <summary>
	/// Resolves user-entered path bar text into a normalized absolute path without touching the
	/// client OS's <see cref="System.IO.Path.GetFullPath(string)"/>, so POSIX and Windows remote
	/// servers behave consistently regardless of client OS.
	/// </summary>
	public static string? ResolveUserInputPath(
		string? rawInput,
		string? currentDirectory,
		string? homeDirectory = null)
	{
		var input = StripSurroundingQuotes(rawInput);
		if (string.IsNullOrEmpty(input))
		{
			return null;
		}

		if (IsComputerRoot(input))
		{
			return ComputerRootPath;
		}

		if (input.StartsWith("computer:", StringComparison.OrdinalIgnoreCase))
		{
			return null;
		}

		if (string.Equals(input, ComputerRootDisplayName, StringComparison.OrdinalIgnoreCase) &&
			(IsComputerRoot(currentDirectory) ||
			 IsWindowsPath(currentDirectory) ||
			 (!string.IsNullOrWhiteSpace(homeDirectory) && IsWindowsPath(homeDirectory))))
		{
			return ComputerRootPath;
		}

		bool isWindows;
		string combined;

		if (UsesHomeShortcut(input))
		{
			if (string.IsNullOrWhiteSpace(homeDirectory))
			{
				return null;
			}

			var trimmedHome = homeDirectory.Trim();
			isWindows = IsWindowsPath(trimmedHome);
			var remainder = input.Length == 1 ? string.Empty : input[2..];
			if (remainder.Length == 0)
			{
				combined = trimmedHome;
			}
			else
			{
				var sep = isWindows ? '\\' : '/';
				combined = trimmedHome.TrimEnd('/', '\\') is { Length: > 0 } homeBase
					? $"{homeBase}{sep}{remainder}"
					: $"{sep}{remainder}";
			}
		}
		else if (input.StartsWith(@"\\", StringComparison.Ordinal))
		{
			isWindows = true;
			combined = input;
		}
		else if (IsForwardSlashUncInput(input, currentDirectory))
		{
			isWindows = true;
			combined = @"\\" + input[2..];
		}
		else if (input.Length >= 2 && char.IsLetter(input[0]) && input[1] == ':')
		{
			isWindows = true;
			if (input.Length == 2)
			{
				combined = input + @"\";
			}
			else if (input[2] is not ('\\' or '/'))
			{
				combined = $"{input[..2]}\\{input[2..]}";
			}
			else
			{
				combined = input;
			}
		}
		else if (input[0] == '/')
		{
			isWindows = false;
			combined = input;
		}
		else if (input[0] == '\\' && IsWindowsPath(currentDirectory) && TryGetWindowsRoot(currentDirectory, out var windowsRoot))
		{
			isWindows = true;
			combined = $"{windowsRoot}{input[1..]}";
		}
		else
		{
			if (string.IsNullOrWhiteSpace(currentDirectory) || IsComputerRoot(currentDirectory))
			{
				return null;
			}

			var trimmedCurrent = currentDirectory.Trim();
			isWindows = IsWindowsPath(trimmedCurrent);
			var sep = isWindows ? '\\' : '/';
			var baseDir = trimmedCurrent;
			if (!isWindows && baseDir != "/")
			{
				baseDir = baseDir.TrimEnd('/');
			}
			else if (isWindows && !IsRootPath(baseDir))
			{
				baseDir = baseDir.TrimEnd('/', '\\');
			}

			combined = baseDir.EndsWith(sep) || (isWindows && baseDir.EndsWith('/'))
				? $"{baseDir}{input}"
				: $"{baseDir}{sep}{input}";
		}

		return NormalizeResolvedPath(combined, isWindows);
	}

	/// <summary>
	/// Splits partial path bar input into the parent directory to query, the child directory name
	/// prefix to filter, and the typed directory prefix to preserve when inserting completions.
	/// </summary>
	public static bool TrySplitForCompletion(
		string? rawInput,
		string? currentDirectory,
		string? homeDirectory,
		out string parentDirectory,
		out string namePrefix,
		out string displayBase,
		out char separator,
		out bool isWindows)
	{
		parentDirectory = string.Empty;
		namePrefix = string.Empty;
		displayBase = string.Empty;
		separator = '/';
		isWindows = false;

		var input = StripSurroundingQuotes(rawInput);
		if (string.IsNullOrEmpty(input)
			|| IsComputerRoot(input)
			|| input.StartsWith("computer:", StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}

		isWindows = InferInputIsWindows(input, currentDirectory, homeDirectory);
		separator = isWindows ? '\\' : '/';

		if (input == "~")
		{
			var resolvedHome = ResolveUserInputPath("~", currentDirectory, homeDirectory);
			if (string.IsNullOrEmpty(resolvedHome))
			{
				return false;
			}

			parentDirectory = resolvedHome;
			namePrefix = string.Empty;
			displayBase = $"~{separator}";
			return true;
		}

		if (input is "." or "..")
		{
			var resolvedDot = ResolveUserInputPath(input, currentDirectory, homeDirectory);
			if (string.IsNullOrEmpty(resolvedDot))
			{
				return false;
			}

			parentDirectory = resolvedDot;
			namePrefix = string.Empty;
			displayBase = $"{input}{separator}";
			return true;
		}

		if (input.Length == 2 && char.IsLetter(input[0]) && input[1] == ':')
		{
			var resolvedDrive = ResolveUserInputPath(input, currentDirectory, homeDirectory);
			if (string.IsNullOrEmpty(resolvedDrive))
			{
				return false;
			}

			parentDirectory = resolvedDrive;
			namePrefix = string.Empty;
			displayBase = resolvedDrive;
			return true;
		}

		var lastSep = isWindows ? input.LastIndexOfAny(['/', '\\']) : input.LastIndexOf('/');
		if (lastSep < 0)
		{
			if (isWindows && input.Length > 2 && char.IsLetter(input[0]) && input[1] == ':')
			{
				var driveRoot = $"{input[..2]}\\";
				parentDirectory = driveRoot;
				namePrefix = input[2..];
				displayBase = driveRoot;
				return true;
			}

			var resolvedCurrent = ResolveUserInputPath(".", currentDirectory, homeDirectory);
			if (string.IsNullOrEmpty(resolvedCurrent))
			{
				return false;
			}

			parentDirectory = resolvedCurrent;
			namePrefix = input;
			displayBase = string.Empty;
			return true;
		}

		var trailingSegment = input[(lastSep + 1)..];
		if (trailingSegment is "." or "..")
		{
			var resolvedDotDir = ResolveUserInputPath(input, currentDirectory, homeDirectory);
			if (string.IsNullOrEmpty(resolvedDotDir))
			{
				return false;
			}

			parentDirectory = resolvedDotDir;
			namePrefix = string.Empty;
			displayBase = $"{input}{separator}";
			return true;
		}

		var rawDirPart = input[..(lastSep + 1)];
		var resolvedParent = ResolveUserInputPath(rawDirPart, currentDirectory, homeDirectory);
		if (string.IsNullOrEmpty(resolvedParent))
		{
			return false;
		}

		parentDirectory = resolvedParent;
		namePrefix = trailingSegment;
		displayBase = rawDirPart;
		return true;
	}

	private static bool IsForwardSlashUncInput(string input, string? currentDirectory) =>
		input.StartsWith("//", StringComparison.Ordinal)
		&& input.Length > 2
		&& input[2] != '/'
		&& (IsWindowsPath(currentDirectory) || IsComputerRoot(currentDirectory));

	private static bool TryGetWindowsRoot(string? path, out string root)
	{
		root = string.Empty;
		if (string.IsNullOrWhiteSpace(path))
		{
			return false;
		}

		var trimmed = path.Trim();
		if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
			(trimmed.StartsWith("//", StringComparison.Ordinal) && trimmed.Length > 2 && trimmed[2] != '/'))
		{
			var parts = trimmed[2..].Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
			if (parts.Length >= 2)
			{
				root = $@"\\{parts[0]}\{parts[1]}\";
			}
			else if (parts.Length == 1)
			{
				root = $@"\\{parts[0]}\";
			}
			else
			{
				root = @"\\";
			}

			return true;
		}

		if (trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
		{
			root = $"{trimmed[..2]}\\";
			return true;
		}

		return false;
	}

	private static bool InferInputIsWindows(string input, string? currentDirectory, string? homeDirectory)
	{
		if (UsesHomeShortcut(input) && !string.IsNullOrWhiteSpace(homeDirectory))
		{
			return IsWindowsPath(homeDirectory);
		}

		if (input.StartsWith(@"\\", StringComparison.Ordinal) ||
			IsForwardSlashUncInput(input, currentDirectory) ||
			(input.Length >= 2 && char.IsLetter(input[0]) && input[1] == ':'))
		{
			return true;
		}

		if (input[0] == '/')
		{
			return false;
		}

		return IsWindowsPath(currentDirectory);
	}

	private static string NormalizeResolvedPath(string path, bool isWindows)
	{
		string rootPrefix;
		string remainder;
		var stack = new System.Collections.Generic.List<string>();

		if (isWindows && path.StartsWith(@"\\", StringComparison.Ordinal))
		{
			var parts = path[2..].Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
			if (parts.Length == 0)
			{
				return @"\\";
			}

			if (parts.Length == 1)
			{
				return $@"\\{parts[0]}";
			}

			rootPrefix = $@"\\{parts[0]}\{parts[1]}";
			for (var i = 2; i < parts.Length; i++)
			{
				ApplySegment(parts[i], stack);
			}

			return stack.Count == 0 ? rootPrefix : $@"{rootPrefix}\{string.Join('\\', stack)}";
		}

		if (isWindows && path.Length >= 2 && char.IsLetter(path[0]) && path[1] == ':')
		{
			rootPrefix = $"{path[..2]}\\";
			remainder = path.Length > 2 ? path[2..] : string.Empty;
			foreach (var segment in remainder.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
			{
				ApplySegment(segment, stack);
			}

			return stack.Count == 0 ? rootPrefix : $"{rootPrefix}{string.Join('\\', stack)}";
		}

		rootPrefix = "/";
		remainder = path.TrimStart('/');
		var splitChars = isWindows ? new[] { '/', '\\' } : new[] { '/' };
		foreach (var segment in remainder.Split(splitChars, StringSplitOptions.RemoveEmptyEntries))
		{
			ApplySegment(segment, stack);
		}

		return stack.Count == 0 ? rootPrefix : $"{rootPrefix}{string.Join('/', stack)}";
	}

	private static void ApplySegment(string segment, System.Collections.Generic.List<string> stack)
	{
		if (segment == ".")
		{
			return;
		}

		if (segment == "..")
		{
			if (stack.Count > 0)
			{
				stack.RemoveAt(stack.Count - 1);
			}
			return;
		}

		stack.Add(segment);
	}
}
