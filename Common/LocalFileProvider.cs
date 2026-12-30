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

using System.IO.Enumeration;
using System.Runtime.InteropServices;
using CrabCommander.Common.Search;
using CrabCommander.Common.Search.Internal;
using Google.Protobuf.WellKnownTypes;

namespace CrabCommander.Common;

// The generated FileService protobuf message named Directory shadows System.IO.Directory in
// this namespace, so the file system class is pinned by an alias declared here (an alias at
// compilation-unit level would lose to the type one namespace further out).
using Directory = System.IO.Directory;

public class LocalFileProvider : IFileProvider
{
	private static readonly ILogger Logger = LoggerFactory.CreateLogger();
	private static readonly CrabCommander.Directory SharedEmptyDirectory = new();
	private static readonly EnumerationOptions ListingEnumerationOptions = new()
	{
		AttributesToSkip = 0,
		IgnoreInaccessible = false,
	};
	private readonly ITrashMover _trashMover;
	private SearchRouter? _searchRouter;

	internal bool IsWindowsHost { get; init; } = OperatingSystem.IsWindows();

	internal Func<IReadOnlyList<DriveVolume>>? DriveEnumeratorOverride { get; init; }

	public LocalFileProvider() : this(null)
	{
	}

	public LocalFileProvider(ITrashMover? trashMover)
	{
		_trashMover = trashMover ?? OsTrash.Default;
	}

	private static FileOrDirectory ConvertFile(FileSystemInfo fsi)
	{
		if (fsi is DirectoryInfo)
		{
			return new FileOrDirectory
			{
				Name = fsi.Name,
				FullPath = fsi.FullName,
				LastWriteTime = ToSafeTimestamp(GetSafeLastWriteTime(fsi)),
				Directory = SharedEmptyDirectory,
			};
		}

		if (fsi is FileInfo fileInfo)
		{
			return new FileOrDirectory
			{
				Name = fileInfo.Name,
				FullPath = fileInfo.FullName,
				LastWriteTime = ToSafeTimestamp(GetSafeLastWriteTime(fileInfo)),
				File = new PlainFile
				{
					SizeBytes = GetSafeFileLength(fileInfo),
					IsExecutable = IsExecutable(fileInfo),
				},
			};
		}

		throw new ArgumentOutOfRangeException(nameof(fsi));
	}

	private static DateTime GetSafeLastWriteTime(FileSystemInfo fsi)
	{
		try
		{
			return fsi.LastWriteTimeUtc;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
		{
			return DateTime.UnixEpoch;
		}
	}

	private static long GetSafeFileLength(FileInfo file)
	{
		try
		{
			return Math.Max(0L, file.Length);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return 0;
		}
	}

	internal static Timestamp ToSafeTimestamp(DateTimeOffset value)
	{
		try
		{
			return Timestamp.FromDateTimeOffset(value);
		}
		catch (Exception ex) when (ex is ArgumentOutOfRangeException or ArgumentException)
		{
			return Timestamp.FromDateTime(DateTime.UnixEpoch);
		}
	}

	internal static Timestamp ToSafeTimestamp(DateTime value)
	{
		try
		{
			var utc = value.Kind switch
			{
				DateTimeKind.Utc => value,
				DateTimeKind.Local => value.ToUniversalTime(),
				_ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
			};
			return Timestamp.FromDateTime(utc);
		}
		catch (Exception ex) when (ex is ArgumentOutOfRangeException or ArgumentException)
		{
			return Timestamp.FromDateTime(DateTime.UnixEpoch);
		}
	}

	internal static Timestamp ReadSafeLastWriteTimestamp(Func<DateTimeOffset> reader)
	{
		try
		{
			return ToSafeTimestamp(reader());
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException or ArgumentException)
		{
			return Timestamp.FromDateTime(DateTime.UnixEpoch);
		}
	}

	internal static long ReadSafeFileLength(Func<long> reader)
	{
		try
		{
			return Math.Max(0L, reader());
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return 0;
		}
	}

	private static Timestamp GetSafeLastWriteTimestamp(ref FileSystemEntry entry)
	{
		try
		{
			return ToSafeTimestamp(entry.LastWriteTimeUtc);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException or ArgumentException)
		{
			return Timestamp.FromDateTime(DateTime.UnixEpoch);
		}
	}

	private static long GetSafeFileLength(ref FileSystemEntry entry)
	{
		try
		{
			return Math.Max(0L, entry.Length);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return 0;
		}
	}

	internal static FileOrDirectory ConvertFileSystemEntry(ref FileSystemEntry entry)
	{
		var name = entry.FileName.ToString();
		var entryFullPath = entry.ToFullPath();
		var mtime = GetSafeLastWriteTimestamp(ref entry);
		if (entry.IsDirectory)
		{
			return new FileOrDirectory
			{
				Name = name,
				FullPath = entryFullPath,
				LastWriteTime = mtime,
				Directory = SharedEmptyDirectory,
			};
		}

		return new FileOrDirectory
		{
			Name = name,
			FullPath = entryFullPath,
			LastWriteTime = mtime,
			File = new PlainFile
			{
				SizeBytes = GetSafeFileLength(ref entry),
				IsExecutable = FileTypes.IsWindowsExecutableExtension(Path.GetExtension(entry.FileName)),
			},
		};
	}

	/// <summary>
	/// The executable flag of a file, for the wire field the UI needs. A FileInfo handed out by
	/// <see cref="DirectoryInfo.EnumerateFileSystemInfos"/> has already been stat-ed for its
	/// length and write time, so reading the mode adds no extra file system round trip.
	/// On Windows the server decides from <see cref="FileTypes.IsWindowsExecutableExtension(ReadOnlySpan{char})"/> so
	/// any client OS receives accurate server-side executability.
	/// </summary>
	private static bool IsExecutable(FileInfo file)
	{
		if (OperatingSystem.IsWindows())
		{
			return FileTypes.IsWindowsExecutableExtension(Path.GetExtension(file.Name.AsSpan()));
		}

		try
		{
			const UnixFileMode execute =
				UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
			return (file.UnixFileMode & execute) != 0;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return false;
		}
	}

	public async Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath)
		=> (await GetDirectoryListing(fullPath)).Entries;

	public Task<DirectoryListing> GetDirectoryListing(string fullPath)
		=> Task.FromResult(GetDirectoryListingCore(fullPath, CancellationToken.None));

	public Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken)
	{
		if (cancellationToken.IsCancellationRequested)
		{
			return Task.FromCanceled<DirectoryListing>(cancellationToken);
		}

		return Task.Run(() => GetDirectoryListingCore(fullPath, cancellationToken), cancellationToken);
	}

	private DirectoryListing GetDirectoryListingCore(string fullPath, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();

		if (FileSystemPath.IsComputerRoot(fullPath))
		{
			if (!IsWindowsHost)
			{
				throw new DirectoryNotFoundException($"Path '{fullPath}' is only supported on Windows hosts.");
			}

			var drives = DriveEnumeratorOverride?.Invoke() ?? GetDrivesCore(cancellationToken);
			var driveEntries = new List<FileOrDirectory>(drives.Count);
			foreach (var drive in drives)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var metadata = new DriveVolumeMetadata
				{
					Label = drive.Label ?? string.Empty,
					DriveType = drive.DriveType ?? string.Empty,
					FileSystem = drive.FileSystem ?? string.Empty,
					IsReady = drive.IsReady,
				};
				if (drive.TotalBytes.HasValue)
				{
					metadata.TotalBytes = drive.TotalBytes.Value;
				}
				if (drive.FreeBytes.HasValue)
				{
					metadata.FreeBytes = drive.FreeBytes.Value;
				}

				driveEntries.Add(new FileOrDirectory
				{
					Name = FormatComputerDriveName(drive),
					FullPath = drive.RootPath ?? string.Empty,
					LastWriteTime = Timestamp.FromDateTime(DateTime.UnixEpoch),
					Directory = new CrabCommander.Directory
					{
						DriveInfo = metadata,
					},
				});
			}

			return new DirectoryListing(FileSystemPath.ComputerRootPath, ParentPath: null, driveEntries);
		}

		var directory = new DirectoryInfo(fullPath);
		var entries = new List<FileOrDirectory>(256);

		if (OperatingSystem.IsWindows())
		{
			// On Windows, FindNextFile already returns length, write time, and attributes, and
			// IsExecutable comes from the extension — so FileSystemEnumerable avoids 100k FileInfo
			// allocations without adding any syscalls.
			var enumerable = new FileSystemEnumerable<FileOrDirectory>(
				directory.FullName,
				(ref FileSystemEntry entry) => ConvertFileSystemEntry(ref entry),
				ListingEnumerationOptions);

			foreach (var item in enumerable)
			{
				cancellationToken.ThrowIfCancellationRequested();
				entries.Add(item);
			}
		}
		else
		{
			// On Unix, EnumerateFileSystemInfos carries FileStatus (st_mode, st_size, st_mtime)
			// inside FileInfo so UnixFileMode does not incur an extra stat() per entry.
			foreach (var fsi in directory.EnumerateFileSystemInfos())
			{
				cancellationToken.ThrowIfCancellationRequested();
				entries.Add(ConvertFile(fsi));
			}
		}

		cancellationToken.ThrowIfCancellationRequested();
		entries.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
		var parentPath = directory.Parent?.FullName;
		if (parentPath is null
			&& IsWindowsHost
			&& FileSystemPath.IsWindowsPath(directory.FullName)
			&& IsWindowsDriveLetterPath(directory.FullName))
		{
			parentPath = FileSystemPath.ComputerRootPath;
		}

		return new DirectoryListing(directory.FullName, parentPath, entries);
	}

	private static bool IsWindowsDriveLetterPath(string path) =>
		path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':';

	private static string FormatComputerDriveName(DriveVolume drive)
	{
		var root = drive.RootPath ?? string.Empty;
		if (IsWindowsDriveLetterPath(root))
		{
			var letter = char.ToUpperInvariant(root[0]);
			if (!string.IsNullOrWhiteSpace(drive.Label))
			{
				return $"{drive.Label.Trim()} ({letter}:)";
			}

			var typePrefix = DriveVolume.FormatDriveTypeDisplayName(drive.DriveType);
			return $"{typePrefix} ({letter}:)";
		}

		return !string.IsNullOrWhiteSpace(root) ? root : drive.Name;
	}

	public Task<string> CreateDirectory(
		string parentPath,
		string name,
		CancellationToken cancellationToken = default)
	{
		cancellationToken.ThrowIfCancellationRequested();

		if (string.IsNullOrWhiteSpace(parentPath))
		{
			throw new ArgumentException("Parent directory cannot be empty.", nameof(parentPath));
		}

		if (FileSystemPath.IsComputerRoot(parentPath))
		{
			throw new UnauthorizedAccessException($"Cannot create folders in '{FileSystemPath.ComputerRootPath}'.");
		}

		var nameError = FileNameRules.ValidateEntryName(name, isWindows: OperatingSystem.IsWindows());
		if (nameError is not null)
		{
			throw new ArgumentException(nameError, nameof(name));
		}

		var parentFullPath = Path.GetFullPath(parentPath);
		if (!Directory.Exists(parentFullPath))
		{
			throw new DirectoryNotFoundException($"Parent directory does not exist: '{parentPath}'.");
		}

		var resolvedTarget = Path.GetFullPath(Path.Combine(parentFullPath, name));
		var resolvedParent = FileSystemPath.GetParentDirectory(resolvedTarget);
		if (resolvedParent is null || !TransferPaths.IsSamePath(resolvedParent, parentFullPath))
		{
			throw new ArgumentException($"Invalid directory name '{name}'.", nameof(name));
		}

		if (EntryExistsOrIsSymlink(resolvedTarget))
		{
			throw new PathAlreadyExistsException($"An item named '{name}' already exists in '{parentFullPath}'.");
		}

		try
		{
			var created = Directory.CreateDirectory(resolvedTarget);
			return Task.FromResult(created.FullName);
		}
		catch (IOException ex) when (EntryExistsOrIsSymlink(resolvedTarget))
		{
			throw new PathAlreadyExistsException($"An item named '{name}' already exists in '{parentFullPath}'.", ex);
		}
	}

	private static bool EntryExistsOrIsSymlink(string path) => OsTrash.EntryExistsOrIsSymlink(path);

	public Task<string> Rename(
		string sourceFullPath,
		string newName,
		CancellationToken cancellationToken = default)
	{
		cancellationToken.ThrowIfCancellationRequested();

		if (string.IsNullOrWhiteSpace(sourceFullPath))
		{
			throw new ArgumentException("Source path cannot be empty.", nameof(sourceFullPath));
		}

		if (FileSystemPath.IsComputerRoot(sourceFullPath))
		{
			throw new ArgumentException($"Cannot rename '{FileSystemPath.ComputerRootPath}'.", nameof(sourceFullPath));
		}

		if (FileSystemPath.ContainsParentTraversalSegment(sourceFullPath))
		{
			throw new ArgumentException($"Source path cannot contain '..' segments: '{sourceFullPath}'.", nameof(sourceFullPath));
		}

		if (FileSystemPath.IsRootPath(sourceFullPath))
		{
			throw new ArgumentException($"Cannot rename filesystem root '{sourceFullPath}'.", nameof(sourceFullPath));
		}

		var nameError = FileNameRules.ValidateEntryName(newName, isWindows: OperatingSystem.IsWindows());
		if (nameError is not null)
		{
			throw new ArgumentException(nameError, nameof(newName));
		}

		var trimmedSource = OsTrash.TrimTrailingSeparatorsExceptRoot(sourceFullPath);
		var source = Path.GetFullPath(trimmedSource);
		if (FileSystemPath.IsRootPath(source))
		{
			throw new ArgumentException($"Cannot rename filesystem root '{source}'.", nameof(sourceFullPath));
		}

		if (!EntryExistsOrIsSymlink(source))
		{
			throw new FileNotFoundException($"Item not found: '{source}'.", source);
		}

		var parentDir = FileSystemPath.GetParentDirectory(source);
		if (string.IsNullOrEmpty(parentDir))
		{
			throw new ArgumentException($"Cannot determine parent directory for '{source}'.", nameof(sourceFullPath));
		}

		var oldName = FileSystemPath.GetFileName(source);
		if (string.Equals(oldName, newName, StringComparison.Ordinal))
		{
			return Task.FromResult(source);
		}

		var dest = Path.GetFullPath(Path.Combine(parentDir, newName));
		var destParent = FileSystemPath.GetParentDirectory(dest);
		if (destParent is null || !TransferPaths.IsSamePath(destParent, parentDir))
		{
			throw new ArgumentException($"Invalid target name '{newName}'.", nameof(newName));
		}

		foreach (var existingEntry in Directory.EnumerateFileSystemEntries(parentDir))
		{
			var existingName = Path.GetFileName(existingEntry);
			if (string.Equals(existingName, newName, StringComparison.Ordinal))
			{
				throw new PathAlreadyExistsException($"An item named '{newName}' already exists in '{parentDir}'.");
			}
		}

		var isCaseOnly = string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase);
		if (!isCaseOnly && EntryExistsOrIsSymlink(dest))
		{
			throw new PathAlreadyExistsException($"An item named '{newName}' already exists in '{parentDir}'.");
		}

		if (isCaseOnly && (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || EntryExistsOrIsSymlink(dest)))
		{
			var tempPath = AllocateTempSiblingPath(parentDir);
			OsTrash.MoveEntryAtomic(source, tempPath);
			try
			{
				OsTrash.MoveEntryAtomic(tempPath, dest);
			}
			catch
			{
				try
				{
					OsTrash.MoveEntryAtomic(tempPath, source);
				}
				catch
				{
				}

				throw;
			}
		}
		else
		{
			OsTrash.MoveEntryAtomic(source, dest);
		}

		return Task.FromResult(dest);
	}

	private static string AllocateTempSiblingPath(string parentDir)
	{
		while (true)
		{
			var candidate = Path.Combine(parentDir, $".cc_rename_{Guid.NewGuid():N}");
			if (!EntryExistsOrIsSymlink(candidate))
			{
				return candidate;
			}
		}
	}

	public Task<TreeSizeSummary> CalculateSize(
		IReadOnlyList<string> fullPaths,
		IProgress<TreeSizeSummary>? progress = null,
		CancellationToken cancellationToken = default)
		=> Task.Run(() => CalculateSizeCore(fullPaths, progress, cancellationToken), CancellationToken.None);

	private static TreeSizeSummary CalculateSizeCore(
		IReadOnlyList<string> fullPaths,
		IProgress<TreeSizeSummary>? progress,
		CancellationToken cancellationToken)
	{
		var files = 0;
		var directories = 0;
		var bytes = 0L;
		var inaccessible = 0;
		var lastReportTicks = Environment.TickCount64;
		var visitedSinceReport = 0;

		void MaybeReport()
		{
			visitedSinceReport++;
			var now = Environment.TickCount64;
			if (visitedSinceReport >= 64 || now - lastReportTicks >= 50)
			{
				visitedSinceReport = 0;
				lastReportTicks = now;
				progress?.Report(new TreeSizeSummary(files, directories, bytes, Completed: false, inaccessible));
			}
		}

		var nonComputerPaths = fullPaths.Where(p => !FileSystemPath.IsComputerRoot(p)).ToList();
		var targets = DeduplicatePaths(nonComputerPaths);
		foreach (var target in targets)
		{
			if (cancellationToken.IsCancellationRequested)
			{
				return new TreeSizeSummary(files, directories, bytes, Completed: false, inaccessible);
			}

			var stack = new Stack<string>();
			stack.Push(target);

			while (stack.Count > 0)
			{
				if (cancellationToken.IsCancellationRequested)
				{
					return new TreeSizeSummary(files, directories, bytes, Completed: false, inaccessible);
				}

				var current = stack.Pop();
				if (!EntryExistsOrIsSymlink(current))
				{
					inaccessible++;
					continue;
				}

				if (OsTrash.IsReparsePointOrSymlink(current))
				{
					// Never follow directory symlinks or junctions while sizing.
					files++;
					MaybeReport();
					continue;
				}

				if (Directory.Exists(current))
				{
					directories++;
					MaybeReport();
					try
					{
						foreach (var child in Directory.EnumerateFileSystemEntries(current))
						{
							if (cancellationToken.IsCancellationRequested)
							{
								return new TreeSizeSummary(files, directories, bytes, Completed: false, inaccessible);
							}

							stack.Push(child);
						}
					}
					catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
					{
						inaccessible++;
					}
				}
				else
				{
					try
					{
						bytes += new FileInfo(current).Length;
						files++;
						MaybeReport();
					}
					catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
					{
						inaccessible++;
					}
				}
			}
		}

		var final = new TreeSizeSummary(files, directories, bytes, Completed: true, inaccessible);
		progress?.Report(final);
		return final;
	}

	public Task<DeleteResult> DeleteFiles(
		DeleteRequest request,
		IProgress<DeleteProgress>? progress = null,
		CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(request);

		var rawPaths = request.FullPaths ?? Array.Empty<string>();
		foreach (var raw in rawPaths)
		{
			if (string.IsNullOrWhiteSpace(raw))
			{
				throw new ArgumentException("Delete path cannot be empty.", nameof(request));
			}

			if (FileSystemPath.IsComputerRoot(raw))
			{
				throw new ArgumentException($"Refusing to delete '{FileSystemPath.ComputerRootPath}'.", nameof(request));
			}

			if (FileSystemPath.ContainsParentTraversalSegment(raw))
			{
				throw new ArgumentException($"Delete path cannot contain '..' segments: '{raw}'.", nameof(request));
			}

			var trimmed = Path.GetFullPath(OsTrash.TrimTrailingSeparatorsExceptRoot(raw));
			if (FileSystemPath.IsRootPath(trimmed))
			{
				throw new ArgumentException($"Refusing to delete filesystem root '{trimmed}'.", nameof(request));
			}
		}

		return Task.Run(() => DeleteCore(rawPaths, request.UseTrash, progress, cancellationToken), CancellationToken.None);
	}

	private DeleteResult DeleteCore(
		IReadOnlyList<string> rawPaths,
		bool useTrash,
		IProgress<DeleteProgress>? progress,
		CancellationToken cancellationToken)
	{
		var targets = DeduplicatePaths(rawPaths);
		var modeLabel = useTrash ? "Trash" : "Permanent";
		Logger.Info($"Delete started ({modeLabel}) for {targets.Count} target(s): {string.Join(", ", targets.Take(5))}");

		var filesDeleted = 0;
		var directoriesDeleted = 0;
		var bytesDeleted = 0L;
		var failures = new List<DeleteFailure>();
		var deletedRoots = new List<string>();
		var itemsDone = 0;
		var itemsTotal = targets.Count;
		var cancelled = false;

		void Report(string currentPath, bool completed)
			=> progress?.Report(new DeleteProgress
			{
				CurrentPath = currentPath,
				ItemsDone = itemsDone,
				ItemsTotal = itemsTotal,
				Completed = completed,
			});

		if (useTrash)
		{
			foreach (var target in targets)
			{
				if (cancellationToken.IsCancellationRequested)
				{
					cancelled = true;
					break;
				}

				if (!EntryExistsOrIsSymlink(target))
				{
					failures.Add(new DeleteFailure(target, "Item not found."));
					itemsDone++;
					Report(target, completed: false);
					continue;
				}

				var isSymlink = OsTrash.IsReparsePointOrSymlink(target);
				var isDir = !isSymlink && Directory.Exists(target);
				var fileBytes = 0L;
				if (!isSymlink && !isDir && File.Exists(target))
				{
					try
					{
						fileBytes = new FileInfo(target).Length;
					}
					catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
					{
					}
				}

				try
				{
					_trashMover.MoveToTrash(target);
					if (isDir)
					{
						directoriesDeleted++;
					}
					else
					{
						filesDeleted++;
						bytesDeleted += fileBytes;
					}

					deletedRoots.Add(target);
				}
				catch (Exception ex) when (ex is not OperationCanceledException)
				{
					failures.Add(new DeleteFailure(target, ex.Message));
				}

				itemsDone++;
				Report(target, completed: false);
			}
		}
		else
		{
			var countSummary = CalculateSizeCore(targets, progress: null, cancellationToken);
			if (cancellationToken.IsCancellationRequested)
			{
				Logger.Info("Delete cancelled before starting permanent removal.");
				return new DeleteResult
				{
					FilesDeleted = 0,
					DirectoriesDeleted = 0,
					BytesDeleted = 0,
					ItemsTotal = 0,
					Cancelled = true,
					UsedTrash = false,
					Failures = failures,
					DeletedRootPaths = deletedRoots,
				};
			}

			itemsTotal = Math.Max(targets.Count, countSummary.FilesCount + countSummary.DirectoriesCount);

			bool DeleteEntryBottomUp(string path)
			{
				cancellationToken.ThrowIfCancellationRequested();

				if (!EntryExistsOrIsSymlink(path))
				{
					failures.Add(new DeleteFailure(path, "Item not found."));
					itemsDone++;
					Report(path, completed: false);
					return false;
				}

				if (OsTrash.IsReparsePointOrSymlink(path))
				{
					try
					{
						if (Directory.Exists(path))
						{
							ClearReadOnlyAttribute(path);
							Directory.Delete(path, recursive: false);
							directoriesDeleted++;
						}
						else
						{
							ClearReadOnlyAttribute(path);
							File.Delete(path);
							filesDeleted++;
						}

						itemsDone++;
						Report(path, completed: false);
						return true;
					}
					catch (Exception ex) when (ex is not OperationCanceledException)
					{
						failures.Add(new DeleteFailure(path, ex.Message));
						itemsDone++;
						Report(path, completed: false);
						return false;
					}
				}

				if (Directory.Exists(path))
				{
					List<string> children;
					try
					{
						children = Directory.EnumerateFileSystemEntries(path).ToList();
					}
					catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
					{
						failures.Add(new DeleteFailure(path, ex.Message));
						itemsDone++;
						Report(path, completed: false);
						return false;
					}

					var allChildrenDeleted = true;
					foreach (var child in children)
					{
						if (!DeleteEntryBottomUp(child))
						{
							allChildrenDeleted = false;
						}
					}

					if (!allChildrenDeleted)
					{
						// Leave parent failure unrecorded so the user only sees the failing child paths.
						itemsDone++;
						Report(path, completed: false);
						return false;
					}

					try
					{
						ClearReadOnlyAttribute(path);
						Directory.Delete(path, recursive: false);
						directoriesDeleted++;
						itemsDone++;
						Report(path, completed: false);
						return true;
					}
					catch (Exception ex) when (ex is not OperationCanceledException)
					{
						failures.Add(new DeleteFailure(path, ex.Message));
						itemsDone++;
						Report(path, completed: false);
						return false;
					}
				}

				try
				{
					var size = new FileInfo(path).Length;
					ClearReadOnlyAttribute(path);
					File.Delete(path);
					filesDeleted++;
					bytesDeleted += size;
					itemsDone++;
					Report(path, completed: false);
					return true;
				}
				catch (Exception ex) when (ex is not OperationCanceledException)
				{
					failures.Add(new DeleteFailure(path, ex.Message));
					itemsDone++;
					Report(path, completed: false);
					return false;
				}
			}

			try
			{
				foreach (var target in targets)
				{
					cancellationToken.ThrowIfCancellationRequested();
					if (DeleteEntryBottomUp(target))
					{
						deletedRoots.Add(target);
					}
				}
			}
			catch (OperationCanceledException)
			{
				cancelled = true;
			}
		}

		if (!cancelled)
		{
			Report(string.Empty, completed: true);
		}

		Logger.Info(
			$"Delete finished ({modeLabel}): cancelled={cancelled}, files={filesDeleted}, dirs={directoriesDeleted}, bytes={bytesDeleted}, failures={failures.Count}.");

		return new DeleteResult
		{
			FilesDeleted = filesDeleted,
			DirectoriesDeleted = directoriesDeleted,
			BytesDeleted = bytesDeleted,
			ItemsTotal = itemsTotal,
			Cancelled = cancelled,
			UsedTrash = useTrash,
			Failures = failures,
			DeletedRootPaths = deletedRoots,
		};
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

	internal static List<string> DeduplicatePaths(IReadOnlyList<string> rawPaths)
	{
		var normalized = new List<string>(rawPaths.Count);
		var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
		foreach (var raw in rawPaths)
		{
			if (string.IsNullOrWhiteSpace(raw) || FileSystemPath.IsComputerRoot(raw))
			{
				continue;
			}

			var full = Path.GetFullPath(OsTrash.TrimTrailingSeparatorsExceptRoot(raw));
			if (seen.Add(full))
			{
				normalized.Add(full);
			}
		}

		// Drop entries that sit inside another selected ancestor so parents aren't double-processed.
		var filtered = new List<string>(normalized.Count);
		foreach (var candidate in normalized)
		{
			var coveredByAncestor = normalized.Any(other =>
				!string.Equals(other, candidate, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
				&& FileSystemPath.IsSameOrDescendantPath(candidate, other));
			if (!coveredByAncestor)
			{
				filtered.Add(candidate);
			}
		}

		return filtered;
	}

	/// <summary>
	/// The transfer runs on a pool thread so a large copy does not freeze the caller, and so
	/// a cancelled token arrives as a completed <see cref="TransferResult"/> with
	/// <see cref="TransferResult.Cancelled"/> set instead of a thrown exception.
	/// </summary>
	public Task<TransferResult> TransferFiles(
		TransferRequest request,
		IProgress<TransferProgress>? progress = null,
		CancellationToken cancellationToken = default)
		=> Task.Run(() => Transfer(request, progress, cancellationToken), CancellationToken.None);

	private static TransferResult Transfer(
		TransferRequest request,
		IProgress<TransferProgress>? progress,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(request);
		if (FileSystemPath.IsComputerRoot(request.TargetDirectory))
		{
			throw new InvalidOperationException($"Cannot copy or move items into '{FileSystemPath.ComputerRootPath}'.");
		}

		if (request.SourcePaths is not null)
		{
			foreach (var raw in request.SourcePaths)
			{
				if (string.IsNullOrWhiteSpace(raw))
				{
					continue;
				}

				if (FileSystemPath.IsComputerRoot(raw))
				{
					throw new InvalidOperationException($"Cannot copy or move items from '{FileSystemPath.ComputerRootPath}'.");
				}

				if (FileSystemPath.IsRootPath(raw))
				{
					throw new InvalidOperationException($"Cannot copy or move filesystem root '{raw}'.");
				}
			}
		}

		var exists = TransferPaths.Exists;
		var isDestinationDirectory = TransferPaths.IsRealDirectory;
		Func<string, bool> isSourceDirectory = request.FollowSymlinks
			? IsFollowedSourceDirectory
			: TransferPaths.IsRealDirectory;

		var plan = TransferPlan.Create(
			request,
			exists: path => exists(path),
			isDirectory: path => isDestinationDirectory(path),
			normalize: Path.GetFullPath,
			isSourceDirectory: isSourceDirectory);

		var (filesTotal, bytesTotal) = (0, 0L);
		foreach (var item in plan.Items)
		{
			var (files, bytes) = CountTree(item.Source, request.FollowSymlinks);
			filesTotal += files;
			bytesTotal += bytes;
		}

		var reporter = new TransferReporter(progress, filesTotal, bytesTotal);
		Directory.CreateDirectory(plan.TargetDirectory);

		// The plan already skipped what it could decide up front; a merge into an existing
		// directory can only be decided as the walk finds the entries, so they land here too.
		// An item that fails is recorded and stops the batch where it is. The partial destination is
		// deliberately left alone rather than cleaned up - it is evidence - and the exact failing
		// item (even nested inside a directory) is named in the result alongside completed counts.
		var outcome = new TransferOutcome(plan.SkippedPaths);
		var activeAncestors = new HashSet<string>(TransferPaths.Comparer);

		try
		{
			foreach (var item in plan.Items)
			{
				cancellationToken.ThrowIfCancellationRequested();

				if (!EnsureDestinationParentDirectory(request.TargetDirectory, item, outcome))
				{
					break;
				}

				var ok = ApplyItem(
					item,
					request.Kind,
					request.Collision,
					request.FollowSymlinks,
					activeAncestors,
					outcome,
					reporter,
					cancellationToken);
				if (!ok)
				{
					break;
				}
			}
		}
		catch (OperationCanceledException)
		{
			return outcome.ToResult(filesTotal, cancelled: true);
		}

		reporter.Complete();

		return outcome.ToResult(filesTotal, cancelled: false);
	}

	private static bool EnsureDestinationParentDirectory(string targetDirectory, TransferPlanItem item, TransferOutcome outcome)
	{
		var rawParentDir = Path.GetDirectoryName(item.Destination);
		if (string.IsNullOrEmpty(rawParentDir))
		{
			return true;
		}

		try
		{
			var destRoot = Path.GetFullPath(targetDirectory);
			var parentDir = Path.GetFullPath(rawParentDir);
			if (!FileSystemPath.IsSameOrDescendantPath(parentDir, destRoot))
			{
				throw new IOException($"Destination path '{parentDir}' escapes target directory '{destRoot}'.");
			}

			if (string.Equals(parentDir, destRoot, TransferPaths.Comparison))
			{
				if (!Directory.Exists(destRoot))
				{
					Directory.CreateDirectory(destRoot);
				}

				return true;
			}

			var relative = Path.GetRelativePath(destRoot, parentDir);
			var segments = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
			var current = destRoot;
			foreach (var segment in segments)
			{
				if (segment is "." or "..")
				{
					throw new IOException($"Destination path '{parentDir}' escapes target directory '{destRoot}'.");
				}

				current = Path.Combine(current, segment);
				if (OsTrash.IsReparsePointOrSymlink(current))
				{
					throw new IOException($"Refusing to traverse symbolic link or junction in destination path '{current}'.");
				}

				if (File.Exists(current))
				{
					throw new IOException($"Destination path component '{current}' is a file, not a directory.");
				}

				if (!Directory.Exists(current))
				{
					Directory.CreateDirectory(current);
				}
			}

			return true;
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			outcome.Failures.Add(new TransferFailure(item.Source, item.Destination, ex.Message));
			return false;
		}
	}

	private static bool IsFollowedSourceDirectory(string path)
	{
		if (OsTrash.IsReparsePointOrSymlink(path))
		{
			return SymlinkUtility.TryResolveCanonicalPath(path, out _, out var isDir, out _, out _) && isDir;
		}

		return Directory.Exists(path);
	}

	private sealed class TransferOutcome(IReadOnlyList<string> initialSkipped)
	{
		public int FilesTransferred { get; set; }
		public int DirectoriesTransferred { get; set; }
		public long BytesTransferred { get; set; }
		public List<string> Skipped { get; } = new(initialSkipped);
		public List<TransferFailure> Failures { get; } = new();

		public TransferResult ToResult(int filesTotal, bool cancelled) => new()
		{
			FilesTransferred = FilesTransferred,
			DirectoriesTransferred = DirectoriesTransferred,
			BytesTransferred = BytesTransferred,
			FilesTotal = filesTotal,
			Skipped = Skipped.Count,
			SkippedPaths = Skipped,
			Cancelled = cancelled,
			Failures = Failures,
		};
	}

	private static bool ApplyItem(
		TransferPlanItem item,
		TransferKind kind,
		TransferCollisionPolicy policy,
		bool followSymlinks,
		HashSet<string> activeAncestors,
		TransferOutcome outcome,
		TransferReporter reporter,
		CancellationToken cancellationToken)
	{
		if (OsTrash.IsReparsePointOrSymlink(item.Source))
		{
			return followSymlinks
				? ApplyFollowedSymlink(item, kind, policy, activeAncestors, outcome, reporter, cancellationToken)
				: ApplyPreservedSymlink(item, kind, outcome, reporter);
		}

		return item.IsDirectory
			? ApplyDirectory(item, kind, policy, followSymlinks, activeAncestors, outcome, reporter, cancellationToken)
			: ApplyFile(item, kind, outcome, reporter);
	}

	private static bool ApplyPreservedSymlink(
		TransferPlanItem item,
		TransferKind kind,
		TransferOutcome outcome,
		TransferReporter reporter)
	{
		if (!SymlinkUtility.TryGetLinkInfo(item.Source, out var linkTarget, out var isDirectoryLink) ||
			string.IsNullOrEmpty(linkTarget))
		{
			outcome.Failures.Add(new TransferFailure(
				item.Source,
				item.Destination,
				$"Cannot read symbolic link target for '{item.Source}'."));
			return false;
		}

		try
		{
			if (item.Overwrite && TransferPaths.Exists(item.Destination))
			{
				SymlinkUtility.DeleteEntryNoFollow(item.Destination);
			}

			if (kind == TransferKind.Move)
			{
				try
				{
					OsTrash.MoveEntryAtomic(item.Source, item.Destination);
				}
				catch (IOException)
				{
					SymlinkUtility.CreateSymbolicLink(item.Destination, linkTarget, isDirectoryLink);
					SymlinkUtility.DeleteEntryNoFollow(item.Source);
				}
			}
			else
			{
				SymlinkUtility.CreateSymbolicLink(item.Destination, linkTarget, isDirectoryLink);
			}

			outcome.FilesTransferred += 1;
			reporter.ItemDone(item.Source, files: 1, bytes: 0);
			return true;
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			outcome.Failures.Add(new TransferFailure(
				item.Source,
				item.Destination,
				SymlinkUtility.FormatSymlinkCreationError(ex, OperatingSystem.IsWindows())));
			return false;
		}
	}

	private static bool ApplyFollowedSymlink(
		TransferPlanItem item,
		TransferKind kind,
		TransferCollisionPolicy policy,
		HashSet<string> activeAncestors,
		TransferOutcome outcome,
		TransferReporter reporter,
		CancellationToken cancellationToken)
	{
		if (!SymlinkUtility.TryResolveCanonicalPath(
			item.Source,
			out var canonicalTarget,
			out var targetIsDirectory,
			out var isLoop,
			out var brokenTarget))
		{
			var message = isLoop
				? $"Cannot follow symbolic link '{item.Source}': symbolic link loop detected."
				: $"Cannot follow broken symbolic link '{item.Source}': target '{brokenTarget}' does not exist.";
			outcome.Failures.Add(new TransferFailure(item.Source, item.Destination, message));
			return false;
		}

		if (targetIsDirectory)
		{
			var canonicalDest = Path.GetFullPath(item.Destination);
			if (activeAncestors.Contains(canonicalTarget) ||
				TransferPaths.IsSamePath(canonicalTarget, canonicalDest) ||
				TransferPaths.IsInside(canonicalDest, canonicalTarget))
			{
				outcome.Failures.Add(new TransferFailure(
					item.Source,
					item.Destination,
					$"Cannot follow symbolic link '{item.Source}': directory cycle detected via '{canonicalTarget}'."));
				return false;
			}

			try
			{
				if (item.Overwrite && OsTrash.IsReparsePointOrSymlink(item.Destination))
				{
					SymlinkUtility.DeleteEntryNoFollow(item.Destination);
				}
			}
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				outcome.Failures.Add(new TransferFailure(item.Source, item.Destination, ex.Message));
				return false;
			}

			// Always copy the dereferenced target tree so moving a symlink never deletes files inside
			// the external target directory. Only the source symlink itself is unlinked afterward.
			var ok = ApplyDirectory(
				new TransferPlanItem(canonicalTarget, item.Destination, item.Overwrite, IsDirectory: true),
				TransferKind.Copy,
				policy,
				followSymlinks: true,
				activeAncestors,
				outcome,
				reporter,
				cancellationToken);
			if (!ok)
			{
				return false;
			}

			if (kind == TransferKind.Move)
			{
				try
				{
					SymlinkUtility.DeleteEntryNoFollow(item.Source);
				}
				catch (Exception ex) when (ex is not OperationCanceledException)
				{
					outcome.Failures.Add(new TransferFailure(item.Source, item.Destination, ex.Message));
					return false;
				}
			}

			return true;
		}

		try
		{
			if (item.Overwrite && OsTrash.IsReparsePointOrSymlink(item.Destination))
			{
				SymlinkUtility.DeleteEntryNoFollow(item.Destination);
			}

			var size = new FileInfo(canonicalTarget).Length;
			File.Copy(canonicalTarget, item.Destination, item.Overwrite);

			if (kind == TransferKind.Move)
			{
				SymlinkUtility.DeleteEntryNoFollow(item.Source);
			}

			outcome.FilesTransferred += 1;
			outcome.BytesTransferred += size;
			reporter.ItemDone(item.Source, files: 1, bytes: size);
			return true;
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			outcome.Failures.Add(new TransferFailure(item.Source, item.Destination, ex.Message));
			return false;
		}
	}

	private static bool ApplyFile(
		TransferPlanItem item,
		TransferKind kind,
		TransferOutcome outcome,
		TransferReporter reporter)
	{
		try
		{
			if (item.Overwrite && OsTrash.IsReparsePointOrSymlink(item.Destination))
			{
				SymlinkUtility.DeleteEntryNoFollow(item.Destination);
			}

			var size = new FileInfo(item.Source).Length;
			if (kind == TransferKind.Move)
			{
				File.Move(item.Source, item.Destination, item.Overwrite);
			}
			else
			{
				File.Copy(item.Source, item.Destination, item.Overwrite);
			}

			outcome.FilesTransferred += 1;
			outcome.BytesTransferred += size;
			reporter.ItemDone(item.Source, files: 1, bytes: size);
			return true;
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			outcome.Failures.Add(new TransferFailure(item.Source, item.Destination, ex.Message));
			return false;
		}
	}

	private static bool ApplyDirectory(
		TransferPlanItem item,
		TransferKind kind,
		TransferCollisionPolicy policy,
		bool followSymlinks,
		HashSet<string> activeAncestors,
		TransferOutcome outcome,
		TransferReporter reporter,
		CancellationToken cancellationToken)
	{
		if (item.Overwrite && OsTrash.IsReparsePointOrSymlink(item.Destination))
		{
			try
			{
				SymlinkUtility.DeleteEntryNoFollow(item.Destination);
			}
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				outcome.Failures.Add(new TransferFailure(item.Source, item.Destination, ex.Message));
				return false;
			}
		}

		if (kind == TransferKind.Move && !followSymlinks && !TransferPaths.Exists(item.Destination))
		{
			try
			{
				var (subtreeFiles, subtreeBytes) = CountTree(item.Source, followSymlinks: false);
				// One system call moves the whole tree, so the subtree counts as done at once.
				Directory.Move(item.Source, item.Destination);
				outcome.FilesTransferred += subtreeFiles;
				outcome.DirectoriesTransferred += 1;
				outcome.BytesTransferred += subtreeBytes;
				reporter.ItemDone(item.Source, subtreeFiles, subtreeBytes);
				return true;
			}
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				outcome.Failures.Add(new TransferFailure(item.Source, item.Destination, ex.Message));
				return false;
			}
		}

		var canonicalSource = Path.GetFullPath(item.Source);
		if (followSymlinks && !activeAncestors.Add(canonicalSource))
		{
			outcome.Failures.Add(new TransferFailure(
				item.Source,
				item.Destination,
				$"Cannot follow symbolic link '{item.Source}': directory cycle detected."));
			return false;
		}

		try
		{
			IOrderedEnumerable<FileSystemInfo> entries;
			try
			{
				// Copy, or a move that has to merge into a directory that is already there: walk the
				// tree, creating the directories as we go so empty ones survive the copy.
				Directory.CreateDirectory(item.Destination);
				outcome.DirectoriesTransferred += 1;
				entries = new DirectoryInfo(item.Source).EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase);
			}
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				outcome.Failures.Add(new TransferFailure(item.Source, item.Destination, ex.Message));
				return false;
			}

			foreach (var entry in entries)
			{
				cancellationToken.ThrowIfCancellationRequested();

				var entryIsSourceDirectory = OsTrash.IsReparsePointOrSymlink(entry.FullName)
					? (followSymlinks && IsFollowedSourceDirectory(entry.FullName))
					: entry is DirectoryInfo;

				TransferPlanItem? resolved;
				try
				{
					resolved = TransferCollisionRules.Resolve(
						entry.FullName,
						item.Destination,
						entry.Name,
						entryIsSourceDirectory,
						policy,
						taken: TransferPaths.Exists,
						isDirectory: TransferPaths.IsRealDirectory);
				}
				catch (Exception ex) when (ex is not OperationCanceledException)
				{
					var destination = TransferPaths.Combine(item.Destination, entry.Name);
					outcome.Failures.Add(new TransferFailure(entry.FullName, destination, ex.Message));
					return false;
				}

				if (resolved is null)
				{
					// Skip: leave what is already there and leave this entry where it is.
					outcome.Skipped.Add(entry.FullName);
					continue;
				}

				var ok = ApplyItem(
					resolved,
					kind,
					policy,
					followSymlinks,
					activeAncestors,
					outcome,
					reporter,
					cancellationToken);
				if (!ok)
				{
					return false;
				}
			}

			if (kind == TransferKind.Move)
			{
				try
				{
					if (!Directory.EnumerateFileSystemEntries(item.Source).Any())
					{
						// Everything inside moved out; the source directory itself is now empty.
						Directory.Delete(item.Source);
						reporter.ItemDone(item.Source, 0, 0);
					}
				}
				catch (Exception ex) when (ex is not OperationCanceledException)
				{
					outcome.Failures.Add(new TransferFailure(item.Source, item.Destination, ex.Message));
					return false;
				}
			}

			return true;
		}
		finally
		{
			if (followSymlinks)
			{
				activeAncestors.Remove(canonicalSource);
			}
		}
	}

	private static (int Files, long Bytes) CountTree(string path, bool followSymlinks)
	{
		var visited = new HashSet<string>(TransferPaths.Comparer);
		return CountTreeCore(path, followSymlinks, visited);
	}

	private static (int Files, long Bytes) CountTreeCore(
		string path,
		bool followSymlinks,
		HashSet<string> activeAncestors)
	{
		try
		{
			if (OsTrash.IsReparsePointOrSymlink(path))
			{
				if (!followSymlinks)
				{
					return (1, 0);
				}

				if (!SymlinkUtility.TryResolveCanonicalPath(
					path,
					out var canonicalTarget,
					out var targetIsDirectory,
					out _,
					out _))
				{
					return (1, 0);
				}

				if (!targetIsDirectory)
				{
					return (1, new FileInfo(canonicalTarget).Length);
				}

				return CountRealDirectoryTree(canonicalTarget, followSymlinks: true, activeAncestors);
			}

			if (File.Exists(path))
			{
				return (1, new FileInfo(path).Length);
			}

			if (!Directory.Exists(path))
			{
				return (0, 0);
			}

			return CountRealDirectoryTree(path, followSymlinks, activeAncestors);
		}
		catch (IOException)
		{
			return (0, 0);
		}
		catch (UnauthorizedAccessException)
		{
			return (0, 0);
		}
	}

	private static (int Files, long Bytes) CountRealDirectoryTree(
		string directoryPath,
		bool followSymlinks,
		HashSet<string> activeAncestors)
	{
		var canonicalDir = Path.GetFullPath(directoryPath);
		if (!activeAncestors.Add(canonicalDir))
		{
			return (0, 0);
		}

		try
		{
			var files = 0;
			var bytes = 0L;
			foreach (var entry in new DirectoryInfo(directoryPath).EnumerateFileSystemInfos())
			{
				var (entryFiles, entryBytes) = CountTreeCore(entry.FullName, followSymlinks, activeAncestors);
				files += entryFiles;
				bytes += entryBytes;
			}

			return (files, bytes);
		}
		finally
		{
			activeAncestors.Remove(canonicalDir);
		}
	}

	public Task<string> GetDefaultPath()
	{
		return Task.FromResult(GetDefaultPathSync());
	}

	public Task<string> GetDefaultPath(CancellationToken cancellationToken)
	{
		if (cancellationToken.IsCancellationRequested)
		{
			return Task.FromCanceled<string>(cancellationToken);
		}

		return GetDefaultPath();
	}

	public Task<string> GetHomePath(CancellationToken cancellationToken = default)
	{
		if (cancellationToken.IsCancellationRequested)
		{
			return Task.FromCanceled<string>(cancellationToken);
		}

		var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		if (string.IsNullOrWhiteSpace(home))
		{
			home = Environment.GetEnvironmentVariable("HOME");
		}
		if (string.IsNullOrWhiteSpace(home))
		{
			home = Environment.GetEnvironmentVariable("USERPROFILE");
		}
		if (string.IsNullOrWhiteSpace(home))
		{
			home = GetDefaultPathSync();
		}

		return Task.FromResult(home);
	}

	public string GetDefaultPathSync()
	{
		switch (Environment.OSVersion.Platform)
		{
			case PlatformID.Win32S:
			case PlatformID.Win32Windows:
			case PlatformID.Win32NT:
			case PlatformID.WinCE:
			case PlatformID.Xbox:
				return @"C:\";
			case PlatformID.Unix:
			case PlatformID.MacOSX:
				return @"/";
			case PlatformID.Other:
			default:
				throw new ArgumentOutOfRangeException($"Unsupported platform: {Environment.OSVersion.Platform}.");

		}
	}

	public Task Connect() { return Task.CompletedTask; }

	private static readonly HashSet<string> LinuxPseudoFileSystems = new(StringComparer.OrdinalIgnoreCase)
	{
		"proc",
		"sysfs",
		"tmpfs",
		"devtmpfs",
		"devpts",
		"cgroup",
		"cgroup2",
		"pstore",
		"bpf",
		"tracefs",
		"debugfs",
		"securityfs",
		"hugetlbfs",
		"mqueue",
		"fusectl",
		"configfs",
		"ramfs",
		"squashfs",
		"overlay",
		"autofs",
		"nsfs",
		"efivarfs",
		"rpc_pipefs",
		"binfmt_misc",
		"fuse.portal",
		"fuse.gvfsd-fuse",
		"fuse.lxcfs",
		"fuse.snapfuse",
		"fuse.doc",
	};

	private static readonly string[] LinuxExcludedMountPrefixes =
	[
		"/proc",
		"/sys",
		"/dev",
		"/run",
		"/snap",
		"/boot/efi",
		"/var/lib/docker",
		"/var/lib/containers",
		"/var/lib/kubelet",
		"/var/lib/snapd",
		"/var/lib/lxcfs",
		"/etc",
	];

	private static readonly HashSet<string> MacOsPseudoFileSystems = new(StringComparer.OrdinalIgnoreCase)
	{
		"devfs",
		"autofs",
		"map",
		"nullfs",
	};

	public Task<IReadOnlyList<DriveVolume>> GetDrives()
		=> Task.FromResult(DriveEnumeratorOverride?.Invoke() ?? GetDrivesCore(CancellationToken.None));

	public Task<IReadOnlyList<DriveVolume>> GetDrives(CancellationToken cancellationToken)
	{
		if (cancellationToken.IsCancellationRequested)
		{
			return Task.FromCanceled<IReadOnlyList<DriveVolume>>(cancellationToken);
		}

		return Task.Run(() => DriveEnumeratorOverride?.Invoke() ?? GetDrivesCore(cancellationToken), cancellationToken);
	}

	private static IReadOnlyList<DriveVolume> GetDrivesCore(CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		var isWindows = OperatingSystem.IsWindows();
		var isMacOs = OperatingSystem.IsMacOS();
		var seenRoots = new HashSet<string>(isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
		var result = new List<DriveVolume>();

		foreach (var drive in SafeDriveInfo.GetDrives())
		{
			cancellationToken.ThrowIfCancellationRequested();
			string rootPath;
			try
			{
				rootPath = drive.RootDirectory.FullName;
			}
			catch
			{
				continue;
			}

			if (string.IsNullOrWhiteSpace(rootPath) || !seenRoots.Add(rootPath))
			{
				continue;
			}

			bool isReady = false;
			try
			{
				isReady = drive.IsReady;
			}
			catch
			{
				isReady = false;
			}

			string driveFormat = string.Empty;
			try
			{
				driveFormat = drive.DriveFormat;
			}
			catch
			{
				driveFormat = string.Empty;
			}

			var driveType = System.IO.DriveType.Unknown;
			try
			{
				driveType = drive.DriveType;
			}
			catch
			{
				driveType = System.IO.DriveType.Unknown;
			}

			if (!ShouldIncludeDrive(rootPath, driveFormat, driveType, isReady, isWindows, isMacOs))
			{
				continue;
			}

			string label = string.Empty;
			if (isReady)
			{
				try
				{
					label = drive.VolumeLabel ?? string.Empty;
				}
				catch
				{
					label = string.Empty;
				}
			}

			if (!isWindows &&
				(string.Equals(label, rootPath, StringComparison.Ordinal) ||
				 string.Equals(label, drive.Name, StringComparison.Ordinal) ||
				 (rootPath != "/" && label == "/")))
			{
				label = string.Empty;
			}

			long? totalBytes = null;
			long? freeBytes = null;
			if (isReady)
			{
				try
				{
					totalBytes = drive.TotalSize;
					freeBytes = drive.AvailableFreeSpace;
				}
				catch
				{
					totalBytes = null;
					freeBytes = null;
				}
			}

			result.Add(new DriveVolume(
				Name: drive.Name,
				RootPath: rootPath,
				Label: label,
				DriveType: driveType.ToString(),
				TotalBytes: totalBytes,
				FreeBytes: freeBytes,
				IsReady: isReady,
				FileSystem: driveFormat));
		}

		result.Sort(CompareDriveOrder);
		return result;
	}

	private static int CompareDriveOrder(DriveVolume a, DriveVolume b)
	{
		var tierCompare = GetDriveSortTier(a).CompareTo(GetDriveSortTier(b));
		if (tierCompare != 0)
		{
			return tierCompare;
		}

		var lengthBucketCompare = (a.RootPath.Length > 32 ? 1 : 0).CompareTo(b.RootPath.Length > 32 ? 1 : 0);
		if (lengthBucketCompare != 0)
		{
			return lengthBucketCompare;
		}

		return StringComparer.OrdinalIgnoreCase.Compare(a.RootPath, b.RootPath);
	}

	internal static int GetDriveSortTier(DriveVolume drive)
	{
		var root = drive.RootPath ?? string.Empty;
		if (root.Length >= 2 && root[1] == ':' || root == "/")
		{
			return 0;
		}

		var segments = CountPathSegments(root);
		if (root.Equals("/home", StringComparison.Ordinal) ||
			root.StartsWith("/media/", StringComparison.Ordinal) ||
			root.StartsWith("/run/media/", StringComparison.Ordinal) ||
			root.StartsWith("/Volumes/", StringComparison.Ordinal) ||
			string.Equals(drive.DriveType, "Removable", StringComparison.OrdinalIgnoreCase) ||
			string.Equals(drive.DriveType, "Network", StringComparison.OrdinalIgnoreCase) ||
			(root.StartsWith("/mnt/", StringComparison.Ordinal) && segments <= 2))
		{
			return 1;
		}

		if (segments <= 2 && root.Length <= 32)
		{
			return 2;
		}

		return 3;
	}

	private static int CountPathSegments(string path)
	{
		var count = 0;
		var inSegment = false;
		foreach (var ch in path)
		{
			if (ch is '/' or '\\')
			{
				inSegment = false;
			}
			else if (!inSegment)
			{
				inSegment = true;
				count++;
			}
		}

		return count;
	}

	internal static bool ShouldIncludeDrive(
		string rootPath,
		string driveFormat,
		System.IO.DriveType driveType,
		bool isReady,
		bool isWindows,
		bool isMacOs)
	{
		if (string.IsNullOrWhiteSpace(rootPath))
		{
			return false;
		}

		if (isWindows)
		{
			return isReady;
		}

		if (isMacOs)
		{
			if (MacOsPseudoFileSystems.Contains(driveFormat))
			{
				return false;
			}

			return rootPath == "/" || rootPath.StartsWith("/Volumes/", StringComparison.Ordinal);
		}

		if (rootPath == "/")
		{
			return true;
		}

		if (driveType is System.IO.DriveType.Ram or System.IO.DriveType.NoRootDirectory)
		{
			return false;
		}

		if (!string.IsNullOrWhiteSpace(driveFormat) && LinuxPseudoFileSystems.Contains(driveFormat))
		{
			return false;
		}

		if (rootPath.Contains("/.zfs/snapshot", StringComparison.Ordinal) ||
			rootPath.Contains("/.snapshots", StringComparison.Ordinal) ||
			rootPath.EndsWith("/.zfs", StringComparison.Ordinal))
		{
			return false;
		}

		if (!rootPath.StartsWith("/run/media/", StringComparison.Ordinal))
		{
			foreach (var prefix in LinuxExcludedMountPrefixes)
			{
				if (rootPath.Equals(prefix, StringComparison.Ordinal) ||
					rootPath.StartsWith(prefix + "/", StringComparison.Ordinal))
				{
					return false;
				}
			}
		}

		return isReady;
	}

	public Task<VolumeSpaceInfo?> GetVolumeSpace(string path, CancellationToken cancellationToken = default)
	{
		if (cancellationToken.IsCancellationRequested)
		{
			return Task.FromCanceled<VolumeSpaceInfo?>(cancellationToken);
		}

		if (string.IsNullOrWhiteSpace(path) || FileSystemPath.IsComputerRoot(path))
		{
			return Task.FromResult<VolumeSpaceInfo?>(null);
		}

		return Task.Run(() => GetVolumeSpaceCore(path, cancellationToken), cancellationToken);
	}

	private static VolumeSpaceInfo? GetVolumeSpaceCore(string path, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		if (FileSystemPath.IsComputerRoot(path))
		{
			return null;
		}

		try
		{
			var fullPath = OsTrash.TrimTrailingSeparatorsExceptRoot(Path.GetFullPath(path));
			var probe = ResolveProbeDirectory(fullPath, cancellationToken);
			if (string.IsNullOrEmpty(probe))
			{
				return null;
			}

			return OperatingSystem.IsWindows()
				? GetVolumeSpaceWindows(probe, cancellationToken)
				: GetVolumeSpaceUnix(probe, cancellationToken);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
		{
			return null;
		}
	}

	private static string? ResolveProbeDirectory(string fullPath, CancellationToken cancellationToken)
	{
		var current = fullPath;
		while (!string.IsNullOrEmpty(current))
		{
			cancellationToken.ThrowIfCancellationRequested();

			if (SymlinkUtility.TryResolveCanonicalPath(current, out var canonicalPath, out var isDirectory, out _, out _))
			{
				if (isDirectory)
				{
					return ResolveAncestorSymlinks(canonicalPath, cancellationToken);
				}

				var parentDir = Path.GetDirectoryName(canonicalPath);
				if (!string.IsNullOrEmpty(parentDir) && Directory.Exists(parentDir))
				{
					return ResolveAncestorSymlinks(parentDir, cancellationToken);
				}
			}

			var next = Path.GetDirectoryName(current);
			if (string.Equals(next, current, TransferPaths.Comparison))
			{
				break;
			}

			current = next;
		}

		return null;
	}

	private static string ResolveAncestorSymlinks(string existingDirectory, CancellationToken cancellationToken)
	{
		var current = OsTrash.TrimTrailingSeparatorsExceptRoot(Path.GetFullPath(existingDirectory));
		var visited = new HashSet<string>(TransferPaths.Comparer);

		for (var hop = 0; hop < 16; hop++)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (!visited.Add(current))
			{
				break;
			}

			var suffix = new Stack<string>();
			var probe = current;
			var replaced = false;

			while (!string.IsNullOrEmpty(probe))
			{
				cancellationToken.ThrowIfCancellationRequested();
				if (OsTrash.IsReparsePointOrSymlink(probe) &&
					SymlinkUtility.TryResolveCanonicalPath(probe, out var target, out var targetIsDir, out _, out _) &&
					targetIsDir)
				{
					var combined = target;
					while (suffix.Count > 0)
					{
						combined = Path.Combine(combined, suffix.Pop());
					}

					current = OsTrash.TrimTrailingSeparatorsExceptRoot(Path.GetFullPath(combined));
					replaced = true;
					break;
				}

				var parent = Path.GetDirectoryName(probe);
				if (string.IsNullOrEmpty(parent) || string.Equals(parent, probe, TransferPaths.Comparison))
				{
					break;
				}

				var segment = Path.GetFileName(probe);
				if (!string.IsNullOrEmpty(segment))
				{
					suffix.Push(segment);
				}

				probe = parent;
			}

			if (!replaced)
			{
				break;
			}
		}

		return current;
	}

	private static VolumeSpaceInfo? GetVolumeSpaceWindows(string probe, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();

		long totalBytes = 0;
		long freeBytes = 0;
		var gotSpace = false;

		if (WindowsNative.GetDiskFreeSpaceExW(probe, out var freeAvailable, out var total, out _) && total > 0)
		{
			totalBytes = (long)Math.Min(total, (ulong)long.MaxValue);
			freeBytes = (long)Math.Min(freeAvailable, (ulong)totalBytes);
			gotSpace = true;
		}

		if (!gotSpace)
		{
			try
			{
				var drive = new DriveInfo(probe);
				if (drive.IsReady && drive.TotalSize > 0 && drive.AvailableFreeSpace >= 0)
				{
					totalBytes = drive.TotalSize;
					freeBytes = Math.Min(drive.AvailableFreeSpace, totalBytes);
					gotSpace = true;
				}
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
			{
			}
		}

		if (!gotSpace || totalBytes <= 0 || freeBytes < 0)
		{
			return null;
		}

		var matchedDrive = FindLongestPrefixDrive(probe, cancellationToken);
		string? matchedRoot = null;
		if (matchedDrive is not null)
		{
			try
			{
				matchedRoot = matchedDrive.RootDirectory.FullName;
			}
			catch
			{
				matchedRoot = null;
			}
		}

		var rootPath = TryGetWindowsVolumePathName(probe)
			?? matchedRoot
			?? Path.GetPathRoot(probe)
			?? probe;
		return new VolumeSpaceInfo(rootPath, totalBytes, freeBytes);
	}

	private static string? TryGetWindowsVolumePathName(string probe)
	{
		const int ErrorInsufficientBuffer = 122;
		const int ErrorFilenameExcedRange = 206;

		var length = Math.Max(260, probe.Length + 16);
		for (var attempt = 0; attempt < 3; attempt++)
		{
			var buffer = new char[length];
			if (WindowsNative.GetVolumePathNameW(probe, buffer, (uint)buffer.Length))
			{
				var nulIndex = Array.IndexOf(buffer, '\0');
				var raw = nulIndex >= 0 ? new string(buffer, 0, nulIndex) : new string(buffer);
				var trimmed = raw.Trim();
				return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
			}

			var err = Marshal.GetLastWin32Error();
			if (err != ErrorInsufficientBuffer && err != ErrorFilenameExcedRange)
			{
				break;
			}

			length *= 2;
		}

		return null;
	}

	private static VolumeSpaceInfo? GetVolumeSpaceUnix(string probe, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();

		long totalBytes = 0;
		long freeBytes = 0;
		var gotSpace = false;

		try
		{
			var info = new DriveInfo(probe);
			var total = info.TotalSize;
			var free = info.AvailableFreeSpace;
			if (total > 0 && free >= 0)
			{
				totalBytes = total;
				freeBytes = Math.Min(free, totalBytes);
				gotSpace = true;
			}
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
		{
		}

		var matchedDrive = FindLongestPrefixDrive(probe, cancellationToken);
		string? matchedRoot = null;
		if (matchedDrive is not null)
		{
			try
			{
				matchedRoot = matchedDrive.RootDirectory.FullName;
			}
			catch
			{
				matchedRoot = null;
			}
		}

		if (!gotSpace && matchedDrive is not null)
		{
			try
			{
				if (matchedDrive.IsReady && matchedDrive.TotalSize > 0 && matchedDrive.AvailableFreeSpace >= 0)
				{
					totalBytes = matchedDrive.TotalSize;
					freeBytes = Math.Min(matchedDrive.AvailableFreeSpace, totalBytes);
					gotSpace = true;
				}
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
			{
			}
		}

		if (!gotSpace || totalBytes <= 0 || freeBytes < 0)
		{
			return null;
		}

		var rootPath = !string.IsNullOrWhiteSpace(matchedRoot)
			? matchedRoot
			: (Path.GetPathRoot(probe) ?? "/");
		return new VolumeSpaceInfo(rootPath, totalBytes, freeBytes);
	}

	private static DriveInfo? FindLongestPrefixDrive(string probe, CancellationToken cancellationToken)
	{
		DriveInfo[] drives;
		try
		{
			drives = SafeDriveInfo.GetDrives();
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
		{
			return null;
		}

		var index = DriveVolumeMatcher.FindLongestPrefixIndex(
			probe,
			drives,
			drive =>
			{
				cancellationToken.ThrowIfCancellationRequested();
				return TryGetRootDirectory(drive);
			});
		return index >= 0 ? drives[index] : null;
	}

	private static string? TryGetRootDirectory(DriveInfo drive)
	{
		try
		{
			return drive.RootDirectory.FullName;
		}
		catch
		{
			return null;
		}
	}

	private static class WindowsNative
	{
		[DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, SetLastError = true)]
		[return: MarshalAs(UnmanagedType.Bool)]
		internal static extern bool GetDiskFreeSpaceExW(
			string lpDirectoryName,
			out ulong lpFreeBytesAvailable,
			out ulong lpTotalNumberOfBytes,
			out ulong lpTotalNumberOfFreeBytes);

		[DllImport("kernel32.dll", EntryPoint = "GetVolumePathNameW", CharSet = CharSet.Unicode, SetLastError = true)]
		[return: MarshalAs(UnmanagedType.Bool)]
		internal static extern bool GetVolumePathNameW(
			string lpszFileName,
			[Out] char[] lpszVolumePathName,
			uint cchBufferLength);
	}

	public async Task<FileRangeResult> ReadFileRange(
		string fullPath,
		long offset,
		int length,
		CancellationToken cancellationToken = default)
	{
		if (string.IsNullOrWhiteSpace(fullPath))
		{
			throw new ArgumentException("Path cannot be empty.", nameof(fullPath));
		}

		if (FileSystemPath.IsComputerRoot(fullPath))
		{
			throw new UnauthorizedAccessException($"Cannot read '{FileSystemPath.ComputerRootPath}' as a file.");
		}

		if (offset < 0)
		{
			throw new ArgumentOutOfRangeException(nameof(offset));
		}

		var clampedLength = Math.Clamp(length, 1, 1_048_576);
		var info = new FileInfo(fullPath);
		if (!info.Exists)
		{
			throw new FileNotFoundException($"File not found: '{fullPath}'", fullPath);
		}

		var totalSize = info.Length;
		var mtimeTicks = info.LastWriteTimeUtc.Ticks;
		if (offset >= totalSize)
		{
			return new FileRangeResult([], totalSize, Eof: true, mtimeTicks);
		}

		var toRead = (int)Math.Min(clampedLength, totalSize - offset);
		var buffer = new byte[toRead];
		await using var stream = new FileStream(
			fullPath,
			FileMode.Open,
			FileAccess.Read,
			FileShare.ReadWrite | FileShare.Delete,
			bufferSize: Math.Min(65536, Math.Max(4096, toRead)),
			useAsync: true);
		stream.Seek(offset, SeekOrigin.Begin);

		var totalRead = 0;
		while (totalRead < toRead)
		{
			var n = await stream.ReadAsync(buffer.AsMemory(totalRead, toRead - totalRead), cancellationToken);
			if (n == 0)
			{
				break;
			}
			totalRead += n;
		}

		if (totalRead < buffer.Length)
		{
			Array.Resize(ref buffer, totalRead);
		}

		return new FileRangeResult(buffer, totalSize, offset + totalRead >= totalSize, mtimeTicks);
	}

	public Task<SearchCapabilities> GetSearchCapabilities(CancellationToken cancellationToken = default)
		=> GetSearchRouter().GetSearchCapabilities(cancellationToken);

	public Task<SearchCapabilities> GetSearchCapabilities(
		SearchProbeOptions options,
		CancellationToken cancellationToken = default)
		=> GetSearchRouter().GetSearchCapabilities(options, cancellationToken);

	public IAsyncEnumerable<SearchFilesBatch> SearchFiles(
		SearchFilesQuery query,
		CancellationToken cancellationToken = default)
		=> GetSearchRouter().SearchFiles(query, cancellationToken);

	public IAsyncEnumerable<SearchContentBatch> SearchContent(
		SearchContentQuery query,
		CancellationToken cancellationToken = default)
		=> GetSearchRouter().SearchContent(query, cancellationToken);

	private SearchRouter GetSearchRouter()
	{
		var existing = Volatile.Read(ref _searchRouter);
		if (existing is not null)
		{
			return existing;
		}

		Func<CancellationToken, Task<IReadOnlyList<DriveVolume>>> driveEnumerator = GetDrives;
		var walker = new InternalFileWalker(driveEnumerator) { IsWindowsHost = IsWindowsHost };
		var searcher = new InternalContentSearcher(driveEnumerator) { IsWindowsHost = IsWindowsHost };
		var created = new SearchRouter(walker, searcher);
		return Interlocked.CompareExchange(ref _searchRouter, created, null) ?? created;
	}
}
