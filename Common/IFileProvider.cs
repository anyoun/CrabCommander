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

using System.Linq;
using CrabCommander.Common.Search;

namespace CrabCommander.Common
{
	/// <summary>
	/// The server-resolved listing for a directory, including its canonical path and the server's
	/// parent directory path (or <c>null</c> at the filesystem root).
	/// </summary>
	public sealed record DirectoryListing(
		string FullPath,
		string? ParentPath,
		IReadOnlyList<FileOrDirectory> Entries);

	public sealed record DriveVolume(
		string Name,
		string RootPath,
		string Label,
		string DriveType,
		long? TotalBytes,
		long? FreeBytes,
		bool IsReady,
		string FileSystem = "")
	{
		/// <summary>Formats a raw <see cref="DriveType"/> string into a human-friendly label.</summary>
		public static string FormatDriveTypeDisplayName(string? driveType)
		{
			if (string.IsNullOrWhiteSpace(driveType))
			{
				return "Drive";
			}

			var trimmed = driveType.Trim();
			if (string.Equals(trimmed, "Fixed", StringComparison.OrdinalIgnoreCase))
			{
				return "Local Disk";
			}

			if (string.Equals(trimmed, "CDRom", StringComparison.OrdinalIgnoreCase))
			{
				return "CD-ROM";
			}

			if (string.Equals(trimmed, "Ram", StringComparison.OrdinalIgnoreCase))
			{
				return "RAM Disk";
			}

			if (string.Equals(trimmed, "Unknown", StringComparison.OrdinalIgnoreCase))
			{
				return "Drive";
			}

			return trimmed;
		}
	}

	public sealed record VolumeSpaceInfo(
		string RootPath,
		long TotalBytes,
		long FreeBytes);

	public sealed record FileRangeResult(
		byte[] Data,
		long TotalSize,
		bool Eof,
		long MtimeUtcTicks);

	public enum ServerThumbnailStatus
	{
		Ok = 0,
		Unsupported = 1,
		Unavailable = 2,
		Failed = 3,
	}

	public sealed record ServerThumbnailResult(
		ServerThumbnailStatus Status,
		int Width,
		int Height,
		byte[] WebpBytes,
		long FileSize,
		long MtimeUtcTicks,
		string? ErrorMessage = null);

	public interface IFileProvider
	{
		public Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath);

		public async Task<DirectoryListing> GetDirectoryListing(string fullPath)
		{
			var entries = (await GetFiles(fullPath)).ToList();
			return new DirectoryListing(fullPath, FileSystemPath.GetParentDirectory(fullPath), entries);
		}

		public Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			return GetDirectoryListing(fullPath);
		}

		/// <summary>
		/// Copies or moves a whole batch in one call. Progress arrives while it runs and the
		/// token cancels between items; the result reports what happened, including a
		/// cancellation, so the caller never has to guess.
		/// </summary>
		public Task<TransferResult> TransferFiles(
			TransferRequest request,
			IProgress<TransferProgress>? progress = null,
			CancellationToken cancellationToken = default);

		public string GetDefaultPathSync();
		public Task<string> GetDefaultPath();
		public Task<string> GetDefaultPath(CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			return GetDefaultPath();
		}
		public Task<string> GetHomePath(CancellationToken cancellationToken = default)
		{
			cancellationToken.ThrowIfCancellationRequested();
			return GetDefaultPath(cancellationToken);
		}
		public Task Connect();

		public Task<IReadOnlyList<DriveVolume>> GetDrives() => Task.FromResult<IReadOnlyList<DriveVolume>>([]);
		public Task<IReadOnlyList<DriveVolume>> GetDrives(CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			return GetDrives();
		}

		public Task<VolumeSpaceInfo?> GetVolumeSpace(string path, CancellationToken cancellationToken = default)
			=> Task.FromResult<VolumeSpaceInfo?>(null);

		public Task<FileRangeResult> ReadFileRange(
			string fullPath,
			long offset,
			int length,
			CancellationToken cancellationToken = default)
			=> Task.FromResult(new FileRangeResult([], 0, true, 0));

		public Task<ServerThumbnailResult> GenerateThumbnail(
			string fullPath,
			int bucketSize,
			CancellationToken cancellationToken = default)
			=> Task.FromResult(new ServerThumbnailResult(
				ServerThumbnailStatus.Unavailable,
				0,
				0,
				[],
				0,
				0,
				"Server-side thumbnail generation is not supported by this provider."));

		public Task<string> CreateDirectory(
			string parentPath,
			string name,
			CancellationToken cancellationToken = default);

		public Task<string> Rename(
			string sourceFullPath,
			string newName,
			CancellationToken cancellationToken = default);

		public Task<DeleteResult> DeleteFiles(
			DeleteRequest request,
			IProgress<DeleteProgress>? progress = null,
			CancellationToken cancellationToken = default);

		public Task<TreeSizeSummary> CalculateSize(
			IReadOnlyList<string> fullPaths,
			IProgress<TreeSizeSummary>? progress = null,
			CancellationToken cancellationToken = default)
			=> Task.FromResult(new TreeSizeSummary(0, 0, 0, Completed: true));

		public Task<SearchCapabilities> GetSearchCapabilities(CancellationToken cancellationToken = default)
		{
			cancellationToken.ThrowIfCancellationRequested();
			return Task.FromResult(SearchCapabilities.InternalOnlyDefault);
		}

		public Task<SearchCapabilities> GetSearchCapabilities(
			SearchProbeOptions options,
			CancellationToken cancellationToken = default)
		{
			cancellationToken.ThrowIfCancellationRequested();
			return GetSearchCapabilities(cancellationToken);
		}

		public IAsyncEnumerable<SearchFilesBatch> SearchFiles(
			SearchFilesQuery query,
			CancellationToken cancellationToken = default)
			=> AsyncEnumerable.Empty<SearchFilesBatch>();

		public IAsyncEnumerable<SearchContentBatch> SearchContent(
			SearchContentQuery query,
			CancellationToken cancellationToken = default)
			=> AsyncEnumerable.Empty<SearchContentBatch>();
	}
}
