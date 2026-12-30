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
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace CrabCommander.Common;

using Directory = System.IO.Directory;

/// <summary>Moves a local filesystem entry to the operating system's Trash / Recycle Bin.</summary>
public interface ITrashMover
{
	void MoveToTrash(string fullPath);
}

/// <summary>
/// Cross-platform OS Trash / Recycle Bin implementation:
/// <list type="bullet">
/// <item><description>Linux (and other Unix): FreeDesktop.org Trash v1.0 (<c>~/.local/share/Trash</c> or <c>$XDG_DATA_HOME/Trash</c>)</description></item>
/// <item><description>Windows: <c>SHFileOperationW</c> with <c>FO_DELETE | FOF_ALLOWUNDO</c></description></item>
/// <item><description>macOS: <c>NSFileManager.trashItemAtURL:resultingItemURL:error:</c></description></item>
/// </list>
/// </summary>
public sealed class OsTrash : ITrashMover
{
	public static OsTrash Default { get; } = new();

	private readonly string? _linuxTrashRootOverride;

	public OsTrash(string? linuxTrashRootOverride = null)
	{
		_linuxTrashRootOverride = linuxTrashRootOverride;
	}

	public void MoveToTrash(string fullPath)
	{
		if (string.IsNullOrWhiteSpace(fullPath))
		{
			throw new ArgumentException("Path cannot be empty.", nameof(fullPath));
		}

		if (FileSystemPath.ContainsParentTraversalSegment(fullPath))
		{
			throw new ArgumentException($"Path cannot contain '..' segments: '{fullPath}'.", nameof(fullPath));
		}

		var resolved = Path.GetFullPath(TrimTrailingSeparatorsExceptRoot(fullPath));
		if (FileSystemPath.IsRootPath(resolved))
		{
			throw new ArgumentException($"Refusing to move filesystem root '{resolved}' to Trash.", nameof(fullPath));
		}

		if (!EntryExistsOrIsSymlink(resolved))
		{
			throw new FileNotFoundException($"Item not found: '{resolved}'.", resolved);
		}

		if (OperatingSystem.IsWindows())
		{
			MoveToWindowsRecycleBin(resolved);
		}
		else if (OperatingSystem.IsMacOS())
		{
			MoveToMacOsTrash(resolved);
		}
		else
		{
			MoveToFreeDesktopTrash(resolved);
		}
	}

	internal static string TrimTrailingSeparatorsExceptRoot(string path)
	{
		if (FileSystemPath.IsRootPath(path))
		{
			return path;
		}

		return path.TrimEnd('/', '\\');
	}

	internal static bool EntryExistsOrIsSymlink(string path)
	{
		if (Path.Exists(path))
		{
			return true;
		}

		try
		{
			return new FileInfo(path).LinkTarget is not null || new DirectoryInfo(path).LinkTarget is not null;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return false;
		}
	}

	internal static bool IsReparsePointOrSymlink(string path)
	{
		try
		{
			var attrs = File.GetAttributes(path);
			if ((attrs & FileAttributes.ReparsePoint) != 0)
			{
				return true;
			}
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
		}

		try
		{
			return new FileInfo(path).LinkTarget is not null || new DirectoryInfo(path).LinkTarget is not null;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return false;
		}
	}

	internal static void MoveEntryAtomic(string sourcePath, string destinationPath)
	{
		if (OperatingSystem.IsWindows())
		{
			if (Directory.Exists(sourcePath))
			{
				Directory.Move(sourcePath, destinationPath);
			}
			else
			{
				File.Move(sourcePath, destinationPath, overwrite: false);
			}

			return;
		}

		if (Directory.Exists(sourcePath))
		{
			Directory.Move(sourcePath, destinationPath);
			return;
		}

		if (File.Exists(sourcePath))
		{
			File.Move(sourcePath, destinationPath, overwrite: false);
			return;
		}

		// Broken symlinks return false for both File.Exists and Directory.Exists; rename(2)
		// moves the symlink entry itself atomically without touching or resolving any target.
		if (UnixNative.Rename(sourcePath, destinationPath) != 0)
		{
			var errno = Marshal.GetLastWin32Error();
			throw new IOException(
				$"Could not move '{sourcePath}' to '{destinationPath}' (errno {errno}).",
				errno);
		}
	}

	private void MoveToFreeDesktopTrash(string fullPath)
	{
		var trashRoot = ResolveLinuxTrashRoot();
		if (FileSystemPath.IsSameOrDescendantPath(fullPath, trashRoot))
		{
			throw new InvalidOperationException(
				$"'{fullPath}' is already inside the Trash folder. Use permanent delete (Shift+F8) instead.");
		}

		var filesDir = Path.Combine(trashRoot, "files");
		var infoDir = Path.Combine(trashRoot, "info");
		Directory.CreateDirectory(trashRoot);
		Directory.CreateDirectory(filesDir);
		Directory.CreateDirectory(infoDir);
		if (!OperatingSystem.IsWindows())
		{
			TrySetTrashDirectoryPermissions(trashRoot);
			TrySetTrashDirectoryPermissions(filesDir);
			TrySetTrashDirectoryPermissions(infoDir);
		}

		var baseName = Path.GetFileName(fullPath);
		if (string.IsNullOrEmpty(baseName))
		{
			throw new ArgumentException($"Invalid path for Trash: '{fullPath}'.", nameof(fullPath));
		}

		var (candidateName, infoPath, infoStream) = ReserveTrashInfoFile(filesDir, infoDir, baseName);
		var destFilesPath = Path.Combine(filesDir, candidateName);
		var committed = false;

		try
		{
			var trashInfoContent =
				"[Trash Info]\n" +
				$"Path={EncodeFreeDesktopTrashPath(fullPath)}\n" +
				$"DeletionDate={DateTime.Now:yyyy-MM-ddTHH:mm:ss}\n";
			using (var writer = new StreamWriter(infoStream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
			{
				writer.Write(trashInfoContent);
			}

			try
			{
				MoveEntryAtomic(fullPath, destFilesPath);
				committed = true;
			}
			catch (IOException ex) when (ex.HResult == 18
				|| ex.Message.Contains("Invalid cross-device link", StringComparison.OrdinalIgnoreCase)
				|| ex.Message.Contains("(errno 18)", StringComparison.OrdinalIgnoreCase))
			{
				throw new IOException(
					$"Cannot move '{fullPath}' to Trash because it is on a different filesystem. Use permanent delete (Shift+F8) instead.",
					ex);
			}
		}
		finally
		{
			if (!committed)
			{
				try
				{
					infoStream.Dispose();
				}
				catch
				{
				}

				try
				{
					if (File.Exists(infoPath))
					{
						File.Delete(infoPath);
					}
				}
				catch
				{
				}
			}
		}
	}

	private string ResolveLinuxTrashRoot()
	{
		if (!string.IsNullOrWhiteSpace(_linuxTrashRootOverride))
		{
			return Path.GetFullPath(_linuxTrashRootOverride);
		}

		var xdgDataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
		var dataRoot = !string.IsNullOrWhiteSpace(xdgDataHome)
			? xdgDataHome
			: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
		return Path.GetFullPath(Path.Combine(dataRoot, "Trash"));
	}

	[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
	private static void TrySetTrashDirectoryPermissions(string path)
	{
		try
		{
			File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
		}
		catch
		{
		}
	}

	private static (string CandidateName, string InfoPath, FileStream Stream) ReserveTrashInfoFile(
		string filesDir,
		string infoDir,
		string baseName)
	{
		var ext = Path.GetExtension(baseName);
		var hasExt = !string.IsNullOrEmpty(ext) && !baseName.StartsWith('.') && ext.Length < baseName.Length;
		var stem = hasExt ? baseName[..^ext.Length] : baseName;

		for (long suffix = 1; ; suffix++)
		{
			var candidate = suffix == 1
				? baseName
				: (hasExt ? $"{stem}.{suffix}{ext}" : $"{baseName}.{suffix}");

			var destFile = Path.Combine(filesDir, candidate);
			if (EntryExistsOrIsSymlink(destFile))
			{
				continue;
			}

			var infoPath = Path.Combine(infoDir, $"{candidate}.trashinfo");
			try
			{
				var stream = new FileStream(infoPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
				return (candidate, infoPath, stream);
			}
			catch (IOException) when (File.Exists(infoPath))
			{
				continue;
			}
		}
	}

	internal static string EncodeFreeDesktopTrashPath(string fullPath)
	{
		var segments = fullPath.Split('/');
		for (var i = 0; i < segments.Length; i++)
		{
			if (segments[i].Length > 0)
			{
				segments[i] = Uri.EscapeDataString(segments[i]);
			}
		}

		return string.Join('/', segments);
	}

	private static void MoveToWindowsRecycleBin(string fullPath)
	{
		var doubleNullPath = fullPath + "\0\0";
		const uint FO_DELETE = 0x0003;
		const ushort FOF_SILENT = 0x0004;
		const ushort FOF_NOCONFIRMATION = 0x0010;
		const ushort FOF_ALLOWUNDO = 0x0040;
		const ushort FOF_NOERRORUI = 0x0400;
		const ushort flags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_SILENT;

		int result;
		bool aborted;
		if (IntPtr.Size == 8)
		{
			var op = new SHFILEOPSTRUCT64
			{
				hwnd = IntPtr.Zero,
				wFunc = FO_DELETE,
				pFrom = doubleNullPath,
				pTo = null,
				fFlags = flags,
			};
			result = WindowsNative.SHFileOperation64(ref op);
			aborted = op.fAnyOperationsAborted != 0;
		}
		else
		{
			var op = new SHFILEOPSTRUCT32
			{
				hwnd = IntPtr.Zero,
				wFunc = FO_DELETE,
				pFrom = doubleNullPath,
				pTo = null,
				fFlags = flags,
			};
			result = WindowsNative.SHFileOperation32(ref op);
			aborted = op.fAnyOperationsAborted != 0;
		}

		if (result != 0 || aborted)
		{
			throw new IOException(
				$"Could not move '{fullPath}' to the Recycle Bin (Windows shell error 0x{result:X}).");
		}
	}

	private static void MoveToMacOsTrash(string fullPath)
	{
		_ = MoveToMacOsTrashWithResult(fullPath);
	}

	internal static string? MoveToMacOsTrashWithResult(string fullPath)
	{
		var userTrashRoot = Path.GetFullPath(Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
			".Trash"));
		if (IsSameOrDescendantWithCanonicalCheck(fullPath, userTrashRoot))
		{
			throw new InvalidOperationException(
				$"'{fullPath}' is already inside the Trash folder. Use permanent delete (Shift+F8) instead.");
		}

		if (MacNative.objc_getClass("NSFileManager") == IntPtr.Zero)
		{
			NativeLibrary.TryLoad("/System/Library/Frameworks/Foundation.framework/Foundation", out _);
		}

		var pool = MacNative.objc_msgSend(MacNative.objc_getClass("NSAutoreleasePool"), MacNative.sel_registerName("new"));
		try
		{
			var nsStringClass = MacNative.objc_getClass("NSString");
			var pathBytes = Encoding.UTF8.GetBytes(fullPath + "\0");
			var pathPtr = Marshal.AllocHGlobal(pathBytes.Length);
			IntPtr nsPath;
			try
			{
				Marshal.Copy(pathBytes, 0, pathPtr, pathBytes.Length);
				nsPath = MacNative.objc_msgSend_IntPtr(
					nsStringClass,
					MacNative.sel_registerName("stringWithUTF8String:"),
					pathPtr);
			}
			finally
			{
				Marshal.FreeHGlobal(pathPtr);
			}

			var isDir = Directory.Exists(fullPath) && !IsReparsePointOrSymlink(fullPath);
			var nsUrlClass = MacNative.objc_getClass("NSURL");
			var fileUrl = MacNative.objc_msgSend_IntPtr_Bool(
				nsUrlClass,
				MacNative.sel_registerName("fileURLWithPath:isDirectory:"),
				nsPath,
				isDir);

			var fileManagerClass = MacNative.objc_getClass("NSFileManager");
			var defaultManager = MacNative.objc_msgSend(
				fileManagerClass,
				MacNative.sel_registerName("defaultManager"));

			IntPtr resultingUrl = IntPtr.Zero;
			IntPtr nsError = IntPtr.Zero;
			var ok = MacNative.objc_msgSend_Trash(
				defaultManager,
				MacNative.sel_registerName("trashItemAtURL:resultingItemURL:error:"),
				fileUrl,
				ref resultingUrl,
				ref nsError);

			if (!ok)
			{
				var reason = "Unknown macOS Trash error.";
				if (nsError != IntPtr.Zero)
				{
					var desc = MacNative.objc_msgSend(nsError, MacNative.sel_registerName("localizedDescription"));
					if (desc != IntPtr.Zero)
					{
						var utf8Ptr = MacNative.objc_msgSend(desc, MacNative.sel_registerName("UTF8String"));
						if (utf8Ptr != IntPtr.Zero)
						{
							reason = Marshal.PtrToStringUTF8(utf8Ptr) ?? reason;
						}
					}
				}

				throw new IOException($"Could not move '{fullPath}' to Trash: {reason}");
			}

			if (resultingUrl != IntPtr.Zero)
			{
				var resultNsPath = MacNative.objc_msgSend(resultingUrl, MacNative.sel_registerName("path"));
				if (resultNsPath != IntPtr.Zero)
				{
					var utf8Ptr = MacNative.objc_msgSend(resultNsPath, MacNative.sel_registerName("UTF8String"));
					if (utf8Ptr != IntPtr.Zero)
					{
						return Marshal.PtrToStringUTF8(utf8Ptr);
					}
				}
			}

			return null;
		}
		finally
		{
			if (pool != IntPtr.Zero)
			{
				MacNative.objc_msgSend(pool, MacNative.sel_registerName("drain"));
			}
		}
	}

	internal static bool IsSameOrDescendantWithCanonicalCheck(string candidatePath, string trashRoot)
	{
		if (FileSystemPath.IsSameOrDescendantPath(candidatePath, trashRoot))
		{
			return true;
		}

		try
		{
			// Resolve the parent directory (not the leaf symlink itself) using full ancestor
			// canonicalization (realpath(3) on Unix/macOS) so a symlink outside Trash pointing into
			// Trash can still be trashed, while an entry physically inside a symlinked home/.Trash
			// ancestor or nested subdirectory is rejected.
			var parent = Path.GetDirectoryName(candidatePath);
			var name = Path.GetFileName(candidatePath);
			var resolvedParent = parent is not null && SymlinkUtility.TryGetRealPath(parent, out var canonicalParent)
				? canonicalParent
				: parent;
			var resolvedCandidate = resolvedParent is not null && !string.IsNullOrEmpty(name)
				? Path.Combine(resolvedParent, name)
				: candidatePath;
			var resolvedTrash = SymlinkUtility.TryGetRealPath(trashRoot, out var canonicalTrash)
				? canonicalTrash
				: trashRoot;
			return FileSystemPath.IsSameOrDescendantPath(resolvedCandidate, resolvedTrash);
		}
		catch
		{
			return false;
		}
	}

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct SHFILEOPSTRUCT64
	{
		public IntPtr hwnd;
		public uint wFunc;
		[MarshalAs(UnmanagedType.LPWStr)]
		public string pFrom;
		[MarshalAs(UnmanagedType.LPWStr)]
		public string? pTo;
		public ushort fFlags;
		public int fAnyOperationsAborted;
		public IntPtr hNameMappings;
		[MarshalAs(UnmanagedType.LPWStr)]
		public string? lpszProgressTitle;
	}

	[StructLayout(LayoutKind.Sequential, Pack = 1, CharSet = CharSet.Unicode)]
	private struct SHFILEOPSTRUCT32
	{
		public IntPtr hwnd;
		public uint wFunc;
		[MarshalAs(UnmanagedType.LPWStr)]
		public string pFrom;
		[MarshalAs(UnmanagedType.LPWStr)]
		public string? pTo;
		public ushort fFlags;
		public int fAnyOperationsAborted;
		public IntPtr hNameMappings;
		[MarshalAs(UnmanagedType.LPWStr)]
		public string? lpszProgressTitle;
	}

	private static class WindowsNative
	{
		[DllImport("shell32.dll", EntryPoint = "SHFileOperationW", CharSet = CharSet.Unicode, SetLastError = true)]
		internal static extern int SHFileOperation64(ref SHFILEOPSTRUCT64 lpFileOp);

		[DllImport("shell32.dll", EntryPoint = "SHFileOperationW", CharSet = CharSet.Unicode, SetLastError = true)]
		internal static extern int SHFileOperation32(ref SHFILEOPSTRUCT32 lpFileOp);
	}

	private static class UnixNative
	{
		[DllImport("libc", EntryPoint = "rename", SetLastError = true)]
		internal static extern int Rename(
			[MarshalAs(UnmanagedType.LPUTF8Str)] string oldpath,
			[MarshalAs(UnmanagedType.LPUTF8Str)] string newpath);
	}

	private static class MacNative
	{
		[DllImport("/usr/lib/libobjc.dylib", EntryPoint = "objc_getClass")]
		internal static extern IntPtr objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

		[DllImport("/usr/lib/libobjc.dylib", EntryPoint = "sel_registerName")]
		internal static extern IntPtr sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

		[DllImport("/usr/lib/libobjc.dylib", EntryPoint = "objc_msgSend")]
		internal static extern IntPtr objc_msgSend(IntPtr receiver, IntPtr selector);

		[DllImport("/usr/lib/libobjc.dylib", EntryPoint = "objc_msgSend")]
		internal static extern IntPtr objc_msgSend_IntPtr(IntPtr receiver, IntPtr selector, IntPtr arg1);

		[DllImport("/usr/lib/libobjc.dylib", EntryPoint = "objc_msgSend")]
		internal static extern IntPtr objc_msgSend_IntPtr_Bool(
			IntPtr receiver,
			IntPtr selector,
			IntPtr arg1,
			[MarshalAs(UnmanagedType.I1)] bool arg2);

		[DllImport("/usr/lib/libobjc.dylib", EntryPoint = "objc_msgSend")]
		[return: MarshalAs(UnmanagedType.I1)]
		internal static extern bool objc_msgSend_Trash(
			IntPtr receiver,
			IntPtr selector,
			IntPtr url,
			ref IntPtr resultingUrl,
			ref IntPtr error);
	}
}
