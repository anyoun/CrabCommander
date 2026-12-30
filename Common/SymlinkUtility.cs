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
using System.Runtime.InteropServices;

namespace CrabCommander.Common;

using Directory = System.IO.Directory;

/// <summary>
/// Helpers for inspecting, creating, resolving, and safely deleting symbolic links and Windows
/// junctions without following targets unless explicitly requested.
/// </summary>
public static class SymlinkUtility
{
	private const int MaxSymlinkHops = 40;
	private const int Win32PrivilegeNotHeldHResult = unchecked((int)0x80070522);

	/// <summary>
	/// Inspects <paramref name="path"/> without following it. Returns <c>true</c> when the entry is
	/// a symbolic link or reparse point, along with its raw link target (if available) and whether
	/// it is a directory link/junction.
	/// </summary>
	public static bool TryGetLinkInfo(string path, out string? linkTarget, out bool isDirectoryLink)
	{
		linkTarget = null;
		isDirectoryLink = false;

		if (!OsTrash.IsReparsePointOrSymlink(path))
		{
			return false;
		}

		try
		{
			var attrs = File.GetAttributes(path);
			isDirectoryLink = (attrs & FileAttributes.Directory) != 0;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
		}

		try
		{
			linkTarget = new FileInfo(path).LinkTarget ?? new DirectoryInfo(path).LinkTarget;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			linkTarget = null;
		}

		if (!isDirectoryLink && !OperatingSystem.IsWindows())
		{
			// On Unix, a symlink to an existing directory reports Directory.Exists == true;
			// broken symlinks default to false, which still works with File.CreateSymbolicLink.
			isDirectoryLink = Directory.Exists(path);
		}

		return true;
	}

	/// <summary>
	/// Creates a symbolic link at <paramref name="destinationPath"/> pointing to
	/// <paramref name="linkTarget"/>.
	/// </summary>
	public static void CreateSymbolicLink(string destinationPath, string linkTarget, bool isDirectoryLink)
	{
		if (OperatingSystem.IsWindows() && isDirectoryLink)
		{
			Directory.CreateSymbolicLink(destinationPath, linkTarget);
		}
		else
		{
			File.CreateSymbolicLink(destinationPath, linkTarget);
		}
	}

	/// <summary>
	/// Deletes an existing file, file symlink, broken symlink, directory symlink, or Windows
	/// junction without traversing into its target. Does not delete non-empty real directories.
	/// </summary>
	public static void DeleteEntryNoFollow(string path)
	{
		if (OsTrash.IsReparsePointOrSymlink(path))
		{
			if (Directory.Exists(path))
			{
				ClearReadOnlyAttribute(path);
				Directory.Delete(path, recursive: false);
			}
			else
			{
				ClearReadOnlyAttribute(path);
				File.Delete(path);
			}

			return;
		}

		if (Directory.Exists(path))
		{
			ClearReadOnlyAttribute(path);
			Directory.Delete(path, recursive: false);
			return;
		}

		ClearReadOnlyAttribute(path);
		File.Delete(path);
	}

	/// <summary>
	/// Resolves a symlink (or regular path) to its final real target path, detecting symlink loops
	/// and broken targets cleanly.
	/// </summary>
	public static bool TryResolveCanonicalPath(
		string path,
		out string canonicalPath,
		out bool isDirectory,
		out bool isLoop,
		out string? brokenTarget)
	{
		canonicalPath = string.Empty;
		isDirectory = false;
		isLoop = false;
		brokenTarget = null;

		var current = Path.GetFullPath(path);
		var visited = new HashSet<string>(TransferPaths.Comparer);
		string? lastLinkTarget = null;

		for (var hop = 0; hop < MaxSymlinkHops; hop++)
		{
			if (!OsTrash.EntryExistsOrIsSymlink(current))
			{
				brokenTarget = lastLinkTarget ?? current;
				return false;
			}

			if (!OsTrash.IsReparsePointOrSymlink(current))
			{
				if (Directory.Exists(current))
				{
					canonicalPath = Path.GetFullPath(current);
					isDirectory = true;
					return true;
				}

				if (File.Exists(current))
				{
					canonicalPath = Path.GetFullPath(current);
					isDirectory = false;
					return true;
				}

				brokenTarget = lastLinkTarget ?? current;
				return false;
			}

			if (!visited.Add(current))
			{
				isLoop = true;
				return false;
			}

			if (!TryGetLinkInfo(current, out var linkTarget, out _) || string.IsNullOrEmpty(linkTarget))
			{
				brokenTarget = current;
				return false;
			}

			lastLinkTarget = linkTarget;
			if (Path.IsPathRooted(linkTarget))
			{
				current = Path.GetFullPath(linkTarget);
			}
			else
			{
				var parentDir = Path.GetDirectoryName(current);
				current = string.IsNullOrEmpty(parentDir)
					? Path.GetFullPath(linkTarget)
					: Path.GetFullPath(linkTarget, parentDir);
			}
		}

		isLoop = true;
		return false;
	}

	/// <summary>
	/// Resolves all symlink components (including intermediate ancestor directories) to a canonical
	/// absolute path using POSIX <c>realpath(3)</c> on Unix platforms and a recursive managed walk
	/// otherwise. Fails closed (returns <c>false</c>) on missing paths, symlink loops, or access errors.
	/// </summary>
	public static bool TryGetRealPath(string path, out string realPath)
	{
		realPath = string.Empty;
		if (string.IsNullOrWhiteSpace(path))
		{
			return false;
		}

		try
		{
			if (OperatingSystem.IsMacOS())
			{
				return TryGetRealPathNative(
					MacRealPath(path, IntPtr.Zero),
					MacFree,
					out realPath);
			}

			if (OperatingSystem.IsLinux() || OperatingSystem.IsFreeBSD())
			{
				return TryGetRealPathNative(
					PosixRealPath(path, IntPtr.Zero),
					PosixFree,
					out realPath);
			}
		}
		catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
		{
		}

		return TryGetRealPathManaged(path, out realPath);
	}

	private static bool TryGetRealPathNative(IntPtr resultPtr, Action<IntPtr> freePtr, out string realPath)
	{
		realPath = string.Empty;
		if (resultPtr == IntPtr.Zero)
		{
			return false;
		}

		try
		{
			var raw = Marshal.PtrToStringUTF8(resultPtr);
			if (string.IsNullOrEmpty(raw))
			{
				return false;
			}

			var trimmed = raw.TrimEnd('/');
			realPath = trimmed.Length == 0 ? "/" : trimmed;
			return true;
		}
		finally
		{
			freePtr(resultPtr);
		}
	}

	internal static bool TryGetRealPathManaged(string path, out string realPath)
	{
		realPath = string.Empty;
		if (string.IsNullOrWhiteSpace(path) || path[0] != '/')
		{
			return false;
		}

		var trimmed = path.TrimEnd('/');
		if (trimmed.Length == 0)
		{
			realPath = "/";
			return true;
		}

		var pending = new LinkedList<string>(trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries));
		var resolved = "/";
		var hops = 0;

		try
		{
			while (pending.First is { } node)
			{
				var segment = node.Value;
				pending.RemoveFirst();

				if (segment == ".")
				{
					continue;
				}

				if (segment == "..")
				{
					if (resolved != "/")
					{
						var slash = resolved.LastIndexOf('/');
						resolved = slash <= 0 ? "/" : resolved[..slash];
					}
					continue;
				}

				var next = resolved == "/"
					? "/" + segment
					: resolved + "/" + segment;

				FileSystemInfo? target = Directory.ResolveLinkTarget(next, returnFinalTarget: true)
					?? File.ResolveLinkTarget(next, returnFinalTarget: true);

				if (target is not null && !string.IsNullOrEmpty(target.FullName))
				{
					if (++hops > MaxSymlinkHops)
					{
						return false;
					}

					var targetFull = Path.IsPathRooted(target.FullName)
						? target.FullName
						: Path.GetFullPath(target.FullName, resolved);
					var targetTrimmed = targetFull.TrimEnd('/');
					var targetSegments = targetTrimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
					resolved = "/";
					for (var i = targetSegments.Length - 1; i >= 0; i--)
					{
						pending.AddFirst(targetSegments[i]);
					}
				}
				else
				{
					resolved = next;
				}
			}

			if (!Path.Exists(resolved))
			{
				realPath = string.Empty;
				return false;
			}

			realPath = resolved;
			return true;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
		{
			realPath = string.Empty;
			return false;
		}
	}

	[DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "realpath", SetLastError = true)]
	private static extern IntPtr MacRealPath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr resolvedPath);

	[DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "free")]
	private static extern void MacFree(IntPtr ptr);

	[DllImport("libc", EntryPoint = "realpath", SetLastError = true)]
	private static extern IntPtr PosixRealPath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr resolvedPath);

	[DllImport("libc", EntryPoint = "free")]
	private static extern void PosixFree(IntPtr ptr);

	/// <summary>
	/// Formats a symlink creation failure with actionable Windows privilege guidance when
	/// <c>ERROR_PRIVILEGE_NOT_HELD</c> or an authorization error occurs.
	/// </summary>
	public static string FormatSymlinkCreationError(Exception ex, bool isWindows)
	{
		if (isWindows && (ex.HResult == Win32PrivilegeNotHeldHResult || ex is UnauthorizedAccessException))
		{
			return "Cannot preserve symbolic link without symlink privileges on Windows. " +
				"Enable Developer Mode in Windows Settings, run as Administrator, or enable " +
				"'Follow symlinks' in the transfer dialog to copy the target instead.";
		}

		return ex.Message;
	}

	private static void ClearReadOnlyAttribute(string path)
	{
		try
		{
			var attrs = File.GetAttributes(path);
			if ((attrs & FileAttributes.ReadOnly) != 0)
			{
				File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
			}
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
		}
	}
}
