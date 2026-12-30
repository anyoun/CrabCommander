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

namespace CrabCommander.Common
{
	public class FakeFileProvider(IEnumerable<FileOrDirectory> files) : IFileProvider
	{
		private readonly List<FileOrDirectory> _files = files.ToList();

		/// <summary>Every transfer this provider was asked to run, in order.</summary>
		public List<TransferRequest> Transfers { get; } = new();

		/// <summary>The progress reports handed back to the caller of the last transfer.</summary>
		public List<TransferProgress> Progress { get; } = new();

		/// <summary>Every CreateDirectory call received by this provider, in order.</summary>
		public List<(string ParentPath, string Name)> CreatedDirectories { get; } = new();

		/// <summary>Every Rename call received by this provider, in order.</summary>
		public List<(string SourceFullPath, string NewName)> RenamedEntries { get; } = new();

		/// <summary>Every DeleteFiles request received by this provider, in order.</summary>
		public List<DeleteRequest> DeleteRequests { get; } = new();

		/// <summary>Every CalculateSize call received by this provider, in order.</summary>
		public List<IReadOnlyList<string>> CalculateSizeCalls { get; } = new();

		public virtual Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath)
		{
			return Task.FromResult(_files.AsEnumerable());
		}

		public virtual async Task<DirectoryListing> GetDirectoryListing(string fullPath)
		{
			var entries = (await GetFiles(fullPath)).ToList();
			return new DirectoryListing(fullPath, FileSystemPath.GetParentDirectory(fullPath), entries);
		}

		public virtual Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			return GetDirectoryListing(fullPath);
		}

		public virtual Task<TransferResult> TransferFiles(
			TransferRequest request,
			IProgress<TransferProgress>? progress = null,
			CancellationToken cancellationToken = default)
		{
			Transfers.Add(request);
			foreach (var source in request.SourcePaths)
			{
				Console.WriteLine($"FakeFileProvider.TransferFiles {request.Kind} {source} to {request.TargetDirectory} ({request.Collision})");
			}

			var report = new TransferProgress
			{
				FilesDone = request.SourcePaths.Count,
				FilesTotal = request.SourcePaths.Count,
				Completed = true,
			};
			Progress.Add(report);
			progress?.Report(report);

			return Task.FromResult(new TransferResult
			{
				FilesTransferred = request.SourcePaths.Count,
				FilesTotal = request.SourcePaths.Count,
			});
		}

		public Task<string> GetDefaultPath()
		{
			return Task.FromResult("/foo/bar");
		}

		public virtual Task<string> GetDefaultPath(CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			return GetDefaultPath();
		}
		
		public string GetDefaultPathSync()
		{
			return "/foo/bar";
		}

		public IReadOnlyList<DriveVolume> Drives { get; set; } =
		[
			new DriveVolume("/", "/", "Fake", "Fixed", null, null, true),
		];

		public virtual Task Connect()
		{
			return Task.CompletedTask;
		}

		public virtual Task<IReadOnlyList<DriveVolume>> GetDrives()
		{
			return Task.FromResult(Drives);
		}

		public virtual Task<IReadOnlyList<DriveVolume>> GetDrives(CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			return GetDrives();
		}

		public Func<string, VolumeSpaceInfo?>? VolumeSpaceResolver { get; set; }

		public virtual Task<VolumeSpaceInfo?> GetVolumeSpace(string path, CancellationToken cancellationToken = default)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (VolumeSpaceResolver is { } resolver)
			{
				return Task.FromResult(resolver(path));
			}

			return Task.FromResult(DriveVolumeMatcher.ResolveVolumeSpaceFromDrives(path, Drives));
		}

		public virtual Task<FileRangeResult> ReadFileRange(
			string fullPath,
			long offset,
			int length,
			CancellationToken cancellationToken = default)
		{
			return Task.FromResult(new FileRangeResult([], 0, Eof: true, 0));
		}

		public virtual Task<string> CreateDirectory(
			string parentPath,
			string name,
			CancellationToken cancellationToken = default)
		{
			CreatedDirectories.Add((parentPath, name));
			var fullPath = parentPath.EndsWith('/') || parentPath.EndsWith('\\')
				? $"{parentPath}{name}"
				: $"{parentPath}/{name}";
			_files.Add(new FileOrDirectory
			{
				Name = name,
				FullPath = fullPath,
				LastWriteTime = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.UtcNow),
				Directory = new CrabCommander.Directory(),
			});
			return Task.FromResult(fullPath);
		}

		public virtual Task<string> Rename(
			string sourceFullPath,
			string newName,
			CancellationToken cancellationToken = default)
		{
			cancellationToken.ThrowIfCancellationRequested();
			RenamedEntries.Add((sourceFullPath, newName));

			var existing = _files.FirstOrDefault(f => TransferPaths.IsSamePath(f.FullPath, sourceFullPath));
			if (existing is null)
			{
				throw new FileNotFoundException($"Item not found: '{sourceFullPath}'.", sourceFullPath);
			}

			var parent = FileSystemPath.GetParentDirectory(sourceFullPath);
			var newFullPath = string.IsNullOrEmpty(parent)
				? newName
				: (parent == "/" ? $"/{newName}" : $"{parent.TrimEnd('/', '\\')}/{newName}");

			if (!string.Equals(existing.Name, newName, StringComparison.Ordinal)
				&& _files.Any(f => !ReferenceEquals(f, existing) && TransferPaths.IsSamePath(f.FullPath, newFullPath)))
			{
				throw new PathAlreadyExistsException($"An item named '{newName}' already exists.");
			}

			existing.Name = newName;
			existing.FullPath = newFullPath;
			return Task.FromResult(newFullPath);
		}

		public virtual Task<TreeSizeSummary> CalculateSize(
			IReadOnlyList<string> fullPaths,
			IProgress<TreeSizeSummary>? progress = null,
			CancellationToken cancellationToken = default)
		{
			cancellationToken.ThrowIfCancellationRequested();
			CalculateSizeCalls.Add(fullPaths.ToList());

			var files = 0;
			var dirs = 0;
			var bytes = 0L;
			foreach (var path in fullPaths)
			{
				var match = _files.FirstOrDefault(f => TransferPaths.IsSamePath(f.FullPath, path));
				if (match is null)
				{
					continue;
				}

				if (match.FSTypeCase == FileOrDirectory.FSTypeOneofCase.Directory)
				{
					dirs++;
				}
				else
				{
					files++;
					bytes += match.File?.SizeBytes ?? 0;
				}
			}

			var summary = new TreeSizeSummary(files, dirs, bytes, Completed: true);
			progress?.Report(summary);
			return Task.FromResult(summary);
		}

		public virtual Task<DeleteResult> DeleteFiles(
			DeleteRequest request,
			IProgress<DeleteProgress>? progress = null,
			CancellationToken cancellationToken = default)
		{
			cancellationToken.ThrowIfCancellationRequested();
			DeleteRequests.Add(request);

			var filesDeleted = 0;
			var dirsDeleted = 0;
			var bytesDeleted = 0L;
			var deletedRoots = new List<string>();
			var failures = new List<DeleteFailure>();
			var total = request.FullPaths.Count;
			var done = 0;

			foreach (var path in request.FullPaths)
			{
				var match = _files.FirstOrDefault(f => TransferPaths.IsSamePath(f.FullPath, path));
				if (match is null)
				{
					failures.Add(new DeleteFailure(path, $"Item not found: '{path}'."));
				}
				else
				{
					if (match.FSTypeCase == FileOrDirectory.FSTypeOneofCase.Directory)
					{
						dirsDeleted++;
					}
					else
					{
						filesDeleted++;
						bytesDeleted += match.File?.SizeBytes ?? 0;
					}

					_files.Remove(match);
					deletedRoots.Add(match.FullPath);
				}

				done++;
				progress?.Report(new DeleteProgress
				{
					CurrentPath = path,
					ItemsDone = done,
					ItemsTotal = total,
					Completed = false,
				});
			}

			progress?.Report(new DeleteProgress
			{
				CurrentPath = string.Empty,
				ItemsDone = done,
				ItemsTotal = total,
				Completed = true,
			});

			return Task.FromResult(new DeleteResult
			{
				FilesDeleted = filesDeleted,
				DirectoriesDeleted = dirsDeleted,
				BytesDeleted = bytesDeleted,
				ItemsTotal = total,
				Cancelled = false,
				UsedTrash = request.UseTrash,
				Failures = failures,
				DeletedRootPaths = deletedRoots,
			});
		}
	}
}
