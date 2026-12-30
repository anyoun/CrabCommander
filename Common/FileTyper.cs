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

namespace CrabCommander.Common
{
	/// <summary>
	/// Decides what a listing entry is. The extension -> category database lives in
	/// <see cref="FileTypes"/>; this class owns the two rules that are not a plain extension
	/// lookup: the executable/library split, and "a directory is a directory".
	/// </summary>
	public static class FileTyper
	{
		public static FileTypeCategory GetCategory(FileOrDirectory file)
		{
			switch (file.FSTypeCase)
			{
				case FileOrDirectory.FSTypeOneofCase.File:
					break;
				case FileOrDirectory.FSTypeOneofCase.Directory:
					return FileTypeCategory.Directory;
				case FileOrDirectory.FSTypeOneofCase.None:
				default:
					throw new ArgumentOutOfRangeException(nameof(file));
			}

			var nameOrPath = !string.IsNullOrEmpty(file.Name) ? file.Name : file.FullPath;
			var ext = Path.GetExtension(nameOrPath.AsSpan());

			// A shared library is loaded rather than launched, on every platform, so this is
			// decided before the executable rule: an executable .so stays a library.
			if (FileTypes.IsLibraryExtension(ext))
			{
				return FileTypeCategory.Library;
			}

			var extensionCategory = FileTypes.FromExtension(ext);

			// Only extensionless/unknown binaries (GenericFile) and runnable scripts become
			// Executable when marked executable. Known non-runnable extensions (media, documents,
			// archives, non-script source/config) ignore a stray +x bit (e.g., FAT32/exFAT/SMB
			// mounts or extracted archives).
			if (LaunchesOnDoubleClick(ext, file)
				&& (extensionCategory == FileTypeCategory.GenericFile || FileTypes.IsScriptExtension(ext)))
			{
				return FileTypeCategory.Executable;
			}

			return extensionCategory;
		}

		/// <summary>
		/// Whether double-clicking the entry would launch something. Whenever the provider populated
		/// <see cref="PlainFile.IsExecutable"/>, trust the server's OS rule (Unix mode bit on
		/// Linux/macOS, Windows executable extension on Windows); only fall back to the client's
		/// extension rule when an older peer left <c>is_executable</c> unset.
		/// </summary>
		private static bool LaunchesOnDoubleClick(ReadOnlySpan<char> extension, FileOrDirectory file)
		{
			if (file.File is { HasIsExecutable: true })
			{
				return file.File.IsExecutable;
			}

			return OperatingSystem.IsWindows() && FileTypes.IsWindowsExecutableExtension(extension);
		}
	}

	public enum FileTypeCategory
	{
		GenericFile,

		Directory,

		Image,

		Video,

		Audio,

		Document,

		Spreadsheet,

		Presentation,

		Archive,

		Code,

		Executable,

		/// <summary>A shared library (.so, .dll, .dylib, ...): loaded, never launched.</summary>
		Library,
	}
}
