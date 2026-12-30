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
using System.IO;
using System.Linq;

namespace CrabCommander.Common;

/// <summary>Which way a transfer moves data: a move is a copy that also removes the source.</summary>
public enum TransferKind
{
	Copy,
	Move,
}

/// <summary>What to do when the destination path already exists. Never overwrite by accident.</summary>
public enum TransferCollisionPolicy
{
	Skip,
	Overwrite,
	Rename,
}

/// <summary>One batched copy or move: everything selected in one pane, into the other pane.</summary>
public sealed class TransferRequest
{
	public required IReadOnlyList<string> SourcePaths { get; init; }

	public required string TargetDirectory { get; init; }

	public TransferKind Kind { get; init; } = TransferKind.Copy;

	public TransferCollisionPolicy Collision { get; init; } = TransferCollisionPolicy.Skip;

	public bool FollowSymlinks { get; init; } = false;

	/// <summary>
	/// Optional base directory from which each source's relative folder structure is preserved
	/// under <see cref="TargetDirectory"/>. When null/empty or invalid, items transfer flat into
	/// <see cref="TargetDirectory"/>.
	/// </summary>
	public string? RelativeRootDirectory { get; init; } = null;
}

/// <summary>A progress report. Files are the unit that always moves; bytes are free extras.</summary>
public sealed class TransferProgress
{
	public string CurrentPath { get; init; } = string.Empty;

	public int FilesDone { get; init; }

	public int FilesTotal { get; init; }

	public long BytesDone { get; init; }

	public long BytesTotal { get; init; }

	public bool Completed { get; init; }

	public int Percent => FilesTotal <= 0 ? 0 : (int)Math.Clamp(FilesDone * 100L / FilesTotal, 0, 100);
}

public sealed class TransferResult
{
	public int FilesTransferred { get; init; }

	public int DirectoriesTransferred { get; init; }

	public int Skipped { get; init; }

	public int FilesTotal { get; init; }

	public long BytesTransferred { get; init; }

	public bool Cancelled { get; init; }

	public IReadOnlyList<string> SkippedPaths { get; init; } = Array.Empty<string>();

	/// <summary>
	/// The items that stopped the batch, named. A batch that fails on its fortieth item has already
	/// moved thirty-nine, and the caller cannot say which file it was from "the copy failed": the
	/// name is the only part of the failure a user can act on.
	/// </summary>
	public IReadOnlyList<TransferFailure> Failures { get; init; } = Array.Empty<TransferFailure>();

	/// <summary>Whether this batch stopped on an item instead of running to the end.</summary>
	public bool Failed => Failures.Count > 0;

	public bool IsNoOp => FilesTransferred == 0 && DirectoriesTransferred == 0;
}

/// <summary>
/// One item that stopped a batch: which item, where it was going, and what the file system said
/// about it. The message is the provider's own, kept verbatim - it is the line the user pastes
/// into a bug report.
/// </summary>
public sealed record TransferFailure(string Source, string Destination, string Message);

/// <summary>One source resolved to its destination, with the collision already decided.</summary>
public sealed record TransferPlanItem(string Source, string Destination, bool Overwrite, bool IsDirectory);

/// <summary>
/// The batch resolved up front: every source checked, every destination named, so a
/// collision decision cannot arrive halfway through a transfer.
/// </summary>
public sealed class TransferPlan
{
	public required IReadOnlyList<TransferPlanItem> Items { get; init; }

	public string TargetDirectory { get; init; } = string.Empty;

	public int SkippedCount { get; init; }

	public IReadOnlyList<string> SkippedPaths { get; init; } = Array.Empty<string>();

	public static TransferPlan Create(
		TransferRequest request,
		Func<string, bool> exists,
		Func<string, bool> isDirectory,
		Func<string, string>? normalize = null,
		Func<string, bool>? isSourceDirectory = null)
	{
		normalize ??= TransferPaths.Normalize;
		isSourceDirectory ??= isDirectory;
		var verb = request.Kind == TransferKind.Move ? "move" : "copy";
		var target = normalize(request.TargetDirectory);
		if (target.Length == 0)
			throw new InvalidOperationException($"Cannot {verb}: no destination directory was given.");

		var items = new List<TransferPlanItem>();
		var skippedPaths = new List<string>();
		var isWindowsTransfer = TransferPaths.IsWindowsOrNormalizedUncPath(request.TargetDirectory)
			|| request.SourcePaths.Any(TransferPaths.IsWindowsOrNormalizedUncPath)
			|| (!string.IsNullOrWhiteSpace(request.RelativeRootDirectory) && TransferPaths.IsWindowsOrNormalizedUncPath(request.RelativeRootDirectory));
		var pathComparer = isWindowsTransfer ? StringComparer.OrdinalIgnoreCase : TransferPaths.Comparer;
		var pathComparison = isWindowsTransfer ? StringComparison.OrdinalIgnoreCase : TransferPaths.Comparison;
		var reserved = new HashSet<string>(pathComparer);
		var relativeRoot = TryNormalizeRelativeRoot(request.RelativeRootDirectory, normalize);

		var validatedSources = new List<(string Source, bool IsDirectory)>();
		var seenSources = new HashSet<string>(pathComparer);
		var relativeSourceDirectories = new List<string>();
		foreach (var raw in request.SourcePaths)
		{
			if (string.IsNullOrWhiteSpace(raw))
				continue;

			var source = normalize(raw);
			if (!seenSources.Add(source))
				continue;

			if (!exists(source))
				throw new FileNotFoundException($"Cannot {verb} '{source}': the source no longer exists.");
			if (TransferPaths.IsSamePath(source, target, pathComparison))
				throw new InvalidOperationException($"Cannot {verb} '{source}' onto itself.");

			var sourceIsDirectory = isSourceDirectory(source);
			if (sourceIsDirectory && TransferPaths.IsInside(target, source, pathComparison))
				throw new InvalidOperationException($"Cannot {verb} '{source}' into itself: '{target}' is inside the source directory.");

			var name = TransferPaths.FileName(source);
			if (name.Length == 0)
				throw new InvalidOperationException($"Cannot {verb} '{source}': it has no file name.");

			validatedSources.Add((source, sourceIsDirectory));
			if (sourceIsDirectory
				&& relativeRoot is not null
				&& !TransferPaths.IsSamePath(source, relativeRoot, pathComparison)
				&& TransferPaths.IsInside(source, relativeRoot, pathComparison))
			{
				relativeSourceDirectories.Add(source);
			}
		}

		foreach (var (source, sourceIsDirectory) in validatedSources)
		{
			if (relativeSourceDirectories.Count > 0)
			{
				var coveredByAncestor = false;
				for (var i = 0; i < relativeSourceDirectories.Count; i++)
				{
					if (TransferPaths.IsInside(source, relativeSourceDirectories[i], pathComparison))
					{
						coveredByAncestor = true;
						break;
					}
				}

				if (coveredByAncestor)
				{
					continue;
				}
			}

			var name = TransferPaths.FileName(source);
			var effectiveTarget = relativeRoot is not null
				? ResolveRelativeTargetDirectory(source, target, relativeRoot, pathComparison)
				: target;

			var resolved = TransferCollisionRules.Resolve(
				source,
				effectiveTarget,
				name,
				sourceIsDirectory,
				request.Collision,
				taken: candidate => reserved.Contains(candidate) || exists(candidate),
				isDirectory: isDirectory,
				verb: verb);
			if (resolved is null)
			{
				// The policy said skip: the source stays where it is and the batch carries on.
				skippedPaths.Add(source);
				continue;
			}

			reserved.Add(resolved.Destination);
			items.Add(resolved);
		}

		return new TransferPlan
		{
			Items = items,
			TargetDirectory = target,
			SkippedCount = skippedPaths.Count,
			SkippedPaths = skippedPaths,
		};
	}

	private static string? TryNormalizeRelativeRoot(string? rawRelativeRoot, Func<string, string> normalize)
	{
		if (string.IsNullOrWhiteSpace(rawRelativeRoot)
			|| FileSystemPath.IsComputerRoot(rawRelativeRoot)
			|| FileSystemPath.ContainsParentTraversalSegment(rawRelativeRoot))
		{
			return null;
		}

		var normalized = normalize(rawRelativeRoot);
		if (string.IsNullOrWhiteSpace(normalized)
			|| FileSystemPath.IsComputerRoot(normalized)
			|| FileSystemPath.ContainsParentTraversalSegment(normalized))
		{
			return null;
		}

		return TransferPaths.Normalize(normalized);
	}

	private static string ResolveRelativeTargetDirectory(
		string source,
		string target,
		string normalizedRelativeRoot,
		StringComparison pathComparison)
	{
		var normSource = TransferPaths.Normalize(source);
		var comparison = TransferPaths.IsWindowsOrNormalizedUncPath(normalizedRelativeRoot) || TransferPaths.IsWindowsOrNormalizedUncPath(normSource)
			? StringComparison.OrdinalIgnoreCase
			: pathComparison;

		if (normSource.Length == 0 || string.Equals(normSource, normalizedRelativeRoot, comparison))
		{
			return target;
		}

		var prefix = normalizedRelativeRoot == "/" || normalizedRelativeRoot.EndsWith('/')
			? normalizedRelativeRoot
			: normalizedRelativeRoot + "/";
		if (!normSource.StartsWith(prefix, comparison) || normSource.Length <= prefix.Length)
		{
			return target;
		}

		var relativeSubpath = normSource[prefix.Length..];
		var segments = relativeSubpath.Split('/', StringSplitOptions.RemoveEmptyEntries);
		if (segments.Length <= 1)
		{
			return target;
		}

		foreach (var segment in segments)
		{
			if (segment is "." or "..")
			{
				return target;
			}
		}

		var destinationDir = target;
		for (var i = 0; i < segments.Length - 1; i++)
		{
			destinationDir = TransferPaths.Combine(destinationDir, segments[i]);
		}

		return destinationDir;
	}
}

/// <summary>
/// Every existing path is checked the same way here, so the plan and the directory walk cannot
/// disagree about what counts as a collision.
/// </summary>
public static class TransferPaths
{
	public static bool Exists(string path) => OsTrash.EntryExistsOrIsSymlink(path);

	public static bool IsDirectory(string path) => System.IO.Directory.Exists(path);

	/// <summary>
	/// True only when <paramref name="path"/> is a real directory (not a symlink or junction).
	/// Used so directory transfers never merge into an existing destination symlink.
	/// </summary>
	public static bool IsRealDirectory(string path)
		=> System.IO.Directory.Exists(path) && !OsTrash.IsReparsePointOrSymlink(path);

	public static readonly StringComparison Comparison = OperatingSystem.IsWindows()
		? StringComparison.OrdinalIgnoreCase
		: StringComparison.Ordinal;

	public static readonly StringComparer Comparer = OperatingSystem.IsWindows()
		? StringComparer.OrdinalIgnoreCase
		: StringComparer.Ordinal;

	/// <summary>Trims trailing separators and unifies them to '/', so local and in-memory
	/// paths compare the same way. The root "/" and a drive root "C:/" survive.</summary>
	public static string Normalize(string path)
	{
		if (string.IsNullOrWhiteSpace(path))
			return string.Empty;

		var unified = path.Replace('\\', '/');
		while (unified.Length > 1 && unified.EndsWith('/'))
			unified = unified[..^1];
		if (unified.Length > 1 && unified.EndsWith(':'))
			unified += "/";
		return unified;
	}

	public static string FileName(string path)
	{
		var normalized = Normalize(path);
		var separator = normalized.LastIndexOf('/');
		return separator < 0 ? normalized : normalized[(separator + 1)..];
	}

	public static string Combine(string directory, string name)
	{
		if (string.IsNullOrWhiteSpace(directory))
			return name;

		var useBackslash = directory.Contains('\\', StringComparison.Ordinal);
		var parent = Normalize(directory);
		if (parent.Length == 0)
			return name;
		if (useBackslash)
		{
			var winParent = parent.Replace('/', '\\');
			return winParent.EndsWith('\\') ? winParent + name : winParent + "\\" + name;
		}

		return parent == "/" ? "/" + name : parent + "/" + name;
	}

	internal static bool IsWindowsOrNormalizedUncPath(string? path) =>
		FileSystemPath.IsWindowsPath(path)
		|| (!string.IsNullOrWhiteSpace(path)
			&& path.StartsWith("//", StringComparison.Ordinal)
			&& path.Length > 2
			&& path[2] != '/');

	public static bool IsSamePath(string left, string right)
	{
		var comparison = IsWindowsOrNormalizedUncPath(left) || IsWindowsOrNormalizedUncPath(right)
			? StringComparison.OrdinalIgnoreCase
			: Comparison;
		return IsSamePath(left, right, comparison);
	}

	internal static bool IsSamePath(string left, string right, StringComparison comparison)
		=> string.Equals(Normalize(left), Normalize(right), comparison);

	/// <summary>True when <paramref name="candidate"/> sits strictly below <paramref name="directory"/>.</summary>
	public static bool IsInside(string candidate, string directory)
	{
		var comparison = IsWindowsOrNormalizedUncPath(candidate) || IsWindowsOrNormalizedUncPath(directory)
			? StringComparison.OrdinalIgnoreCase
			: Comparison;
		return IsInside(candidate, directory, comparison);
	}

	internal static bool IsInside(string candidate, string directory, StringComparison comparison)
	{
		var inner = Normalize(candidate);
		var outer = Normalize(directory);
		if (outer.Length == 0 || IsSamePath(inner, outer, comparison))
			return false;

		var prefix = outer == "/" ? "/" : outer + "/";
		return inner.StartsWith(prefix, comparison);
	}

	/// <summary>"report.txt" -> "report (1).txt", the naming Total Commander uses.</summary>
	public static string MakeUniqueName(string name, Func<string, bool> taken)
	{
		var extension = Path.GetExtension(name);
		var stem = extension.Length > 0 ? name[..^extension.Length] : name;
		for (var index = 1; ; index++)
		{
			var candidate = $"{stem} ({index}){extension}";
			if (!taken(candidate))
				return candidate;
		}
	}
}

/// <summary>
/// The collision rules, shared by the batch plan and by every directory walk inside a transfer.
/// <para>
/// A directory that lands on a directory of the same name merges instead of colliding, which is
/// what Total Commander does: the entries inside it are resolved one by one, so each colliding
/// file still gets its own policy decision. Anything else (a file on a file, a file on a
/// directory, a directory on a file) is decided by the policy.
/// </para>
/// </summary>
public static class TransferCollisionRules
{
	/// <summary>
	/// Names the destination for one source and decides whether it may replace what is there.
	/// </summary>
	/// <param name="taken">True when the path is already occupied - including by an earlier source of the same batch.</param>
	/// <returns><c>null</c> when the policy is <see cref="TransferCollisionPolicy.Skip"/> and the destination is taken.</returns>
	public static TransferPlanItem? Resolve(
		string source,
		string destinationDirectory,
		string name,
		bool sourceIsDirectory,
		TransferCollisionPolicy policy,
		Func<string, bool> taken,
		Func<string, bool> isDirectory,
		string verb = "transfer")
	{
		var destination = TransferPaths.Combine(destinationDirectory, name);
		if (!taken(destination))
			return new TransferPlanItem(source, destination, Overwrite: false, sourceIsDirectory);

		var samePath = TransferPaths.IsSamePath(source, destination);
		if (samePath)
		{
			switch (policy)
			{
				case TransferCollisionPolicy.Rename:
					return new TransferPlanItem(
						source,
						TransferPaths.Combine(destinationDirectory, TransferPaths.MakeUniqueName(
							name,
							candidate => taken(TransferPaths.Combine(destinationDirectory, candidate)))),
						Overwrite: false,
						sourceIsDirectory);

				case TransferCollisionPolicy.Overwrite:
					throw new InvalidOperationException($"Cannot {verb} '{source}' onto itself.");

				default:
					return null;
			}
		}

		if (sourceIsDirectory && isDirectory(destination))
		{
			// A merge, not a collision: the directory itself is kept and its entries are
			// resolved individually as the walk descends into it.
			return new TransferPlanItem(source, destination, Overwrite: false, IsDirectory: true);
		}

		switch (policy)
		{
			case TransferCollisionPolicy.Overwrite:
				if (!sourceIsDirectory && isDirectory(destination))
					throw new InvalidOperationException($"Cannot {verb} the file '{source}': '{destination}' is a directory.");
				return new TransferPlanItem(source, destination, Overwrite: true, sourceIsDirectory);

			case TransferCollisionPolicy.Rename:
				return new TransferPlanItem(
					source,
					TransferPaths.Combine(destinationDirectory, TransferPaths.MakeUniqueName(
						name,
						candidate => taken(TransferPaths.Combine(destinationDirectory, candidate)))),
					Overwrite: false,
					sourceIsDirectory);

			default:
				return null;
		}
	}
}

/// <summary>Accumulates the running totals, so every provider reports progress identically.</summary>
public sealed class TransferReporter
{
	private readonly IProgress<TransferProgress>? _progress;
	private readonly int _filesTotal;
	private readonly long _bytesTotal;
	private int _filesDone;
	private long _bytesDone;
	private long _currentItemReportedBytes;

	public TransferReporter(IProgress<TransferProgress>? progress, int filesTotal, long bytesTotal)
	{
		_progress = progress;
		_filesTotal = filesTotal;
		_bytesTotal = bytesTotal;
	}

	/// <summary>
	/// Reports incremental byte progress for the currently transferring item so
	/// <see cref="ItemDone"/> only adds any remaining bytes without double-counting.
	/// </summary>
	public void ReportBytesProgress(string path, long bytesDelta)
	{
		if (bytesDelta <= 0)
		{
			return;
		}

		var maxBytes = _bytesTotal > 0 ? _bytesTotal : 0;
		if (_bytesDone >= maxBytes)
		{
			return;
		}

		var applied = Math.Min(bytesDelta, maxBytes - _bytesDone);
		if (applied <= 0)
		{
			return;
		}

		_bytesDone += applied;
		_currentItemReportedBytes += applied;
		Report(path, completed: false);
	}

	public void ItemDone(string path, int files, long bytes)
	{
		_filesDone += files;
		var remaining = bytes - _currentItemReportedBytes;
		_currentItemReportedBytes = 0;
		if (remaining > 0)
		{
			_bytesDone += remaining;
			if (_bytesTotal > 0 && _bytesDone > _bytesTotal)
			{
				_bytesDone = _bytesTotal;
			}
		}

		Report(path, completed: false);
	}

	public void Complete(string path = "") => Report(path, completed: true);

	private void Report(string path, bool completed)
		=> _progress?.Report(new TransferProgress
		{
			CurrentPath = path,
			FilesDone = _filesDone,
			FilesTotal = _filesTotal,
			BytesDone = _bytesDone,
			BytesTotal = _bytesTotal,
			Completed = completed,
		});
}
