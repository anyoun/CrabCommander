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
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace CrabCommander.Common.Search.Internal;

using Directory = System.IO.Directory;

/// <summary>
/// Bounded-parallel managed filesystem walker implementing <see cref="SearchFilesQuery"/> and
/// shared directory traversal / metadata filtering for <see cref="InternalContentSearcher"/>.
/// </summary>
public sealed class InternalFileWalker
{
    private const int BatchSize = 64;
    private const int BatchFlushIntervalMs = 50;

    internal static readonly EnumerationOptions WalkEnumerationOptions = new()
    {
        IgnoreInaccessible = true,
        ReturnSpecialDirectories = false,
        RecurseSubdirectories = false,
        AttributesToSkip = 0,
    };

    private readonly Func<CancellationToken, Task<IReadOnlyList<DriveVolume>>> _driveEnumerator;

    internal bool IsWindowsHost { get; init; } = OperatingSystem.IsWindows();

    internal Func<CancellationToken, Task<IReadOnlyList<DriveVolume>>>? DriveEnumerator { get; init; }

    public InternalFileWalker(Func<CancellationToken, Task<IReadOnlyList<DriveVolume>>>? driveEnumerator = null)
    {
        _driveEnumerator = driveEnumerator ?? DefaultDriveEnumeratorAsync;
    }

    public async IAsyncEnumerable<SearchFilesBatch> SearchAsync(
        SearchFilesQuery query,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();

        var resolvedRoots = await ResolveRootPathsAsync(
            query.RootPaths,
            IsWindowsHost,
            DriveEnumerator ?? _driveEnumerator,
            cancellationToken).ConfigureAwait(false);

        var stopwatch = Stopwatch.StartNew();
        using var timeoutCts = query.TimeoutMs > 0
            ? new CancellationTokenSource(query.TimeoutMs)
            : null;
        using var linkedCts = timeoutCts is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var walkCt = linkedCts.Token;

        var filter = CompiledSearchFilter.FromFilesQuery(query, IsWindowsHost);
        var resultsChannel = Channel.CreateBounded<SearchFileHit>(new BoundedChannelOptions(512)
        {
            SingleWriter = false,
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });

        var state = new WalkCounters();
        var workerTask = RunWalkAsync(
            resolvedRoots,
            filter,
            query.Recursive,
            query.MaxDepth,
            query.RespectIgnoreFiles,
            query.FollowSymlinks,
            query.MaxResults,
            IsWindowsHost,
            state,
            resultsChannel.Writer,
            walkCt);

        var pendingBatch = new List<SearchFileHit>(BatchSize);
        var lastFlushTicks = Environment.TickCount64;
        var reader = resultsChannel.Reader;

        try
        {
            while (await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (reader.TryRead(out var hit))
                {
                    pendingBatch.Add(hit);
                    var nowTicks = Environment.TickCount64;
                    if (pendingBatch.Count >= BatchSize || nowTicks - lastFlushTicks >= BatchFlushIntervalMs)
                    {
                        var batch = pendingBatch.ToArray();
                        pendingBatch.Clear();
                        lastFlushTicks = nowTicks;

                        yield return new SearchFilesBatch(
                            batch,
                            state.Snapshot(stopwatch.ElapsedMilliseconds),
                            IsFinal: false);
                    }
                }
            }

            await workerTask.ConfigureAwait(false);
        }
        finally
        {
            if (!workerTask.IsCompleted)
            {
                linkedCts.Cancel();
                try
                {
                    await workerTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (timeoutCts is { IsCancellationRequested: true } && !state.Truncated)
        {
            state.MarkTruncated("timeout");
        }

        var finalHits = pendingBatch.Count > 0 ? pendingBatch.ToArray() : Array.Empty<SearchFileHit>();
        yield return new SearchFilesBatch(
            finalHits,
            state.Snapshot(stopwatch.ElapsedMilliseconds),
            IsFinal: true);
        cancellationToken.ThrowIfCancellationRequested();
    }

    internal static async Task<IReadOnlyList<string>> ResolveRootPathsAsync(
        IReadOnlyList<string> rawRootPaths,
        bool isWindowsHost,
        Func<CancellationToken, Task<IReadOnlyList<DriveVolume>>> driveEnumerator,
        CancellationToken cancellationToken)
    {
        var roots = new List<string>();
        var seen = new HashSet<string>(isWindowsHost ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        if (rawRootPaths.Count == 0)
        {
            if (isWindowsHost)
            {
                var drives = await driveEnumerator(cancellationToken).ConfigureAwait(false);
                foreach (var drive in drives)
                {
                    if (!drive.IsReady || string.IsNullOrWhiteSpace(drive.RootPath) || FileSystemPath.IsComputerRoot(drive.RootPath))
                    {
                        continue;
                    }

                    if (seen.Add(drive.RootPath))
                    {
                        roots.Add(drive.RootPath);
                    }
                }

                return roots;
            }

            return ["/"];
        }

        foreach (var raw in rawRootPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            if (FileSystemPath.IsComputerRoot(raw))
            {
                if (!isWindowsHost)
                {
                    throw new DirectoryNotFoundException($"Path '{raw}' is only supported on Windows hosts.");
                }

                var drives = await driveEnumerator(cancellationToken).ConfigureAwait(false);
                foreach (var drive in drives)
                {
                    if (!drive.IsReady || string.IsNullOrWhiteSpace(drive.RootPath) || FileSystemPath.IsComputerRoot(drive.RootPath))
                    {
                        continue;
                    }

                    if (seen.Add(drive.RootPath))
                    {
                        roots.Add(drive.RootPath);
                    }
                }

                continue;
            }

            if (!Directory.Exists(raw))
            {
                throw new DirectoryNotFoundException($"Search root directory does not exist: '{raw}'.");
            }

            var full = Path.GetFullPath(raw);
            if (seen.Add(full))
            {
                roots.Add(full);
            }
        }

        return roots;
    }

    internal static async Task RunWalkAsync(
        IReadOnlyList<string> roots,
        CompiledSearchFilter filter,
        bool recursive,
        int maxDepth,
        bool respectIgnoreFiles,
        bool followSymlinks,
        int maxResults,
        bool isWindowsHost,
        WalkCounters state,
        ChannelWriter<SearchFileHit> writer,
        CancellationToken ct)
    {
        if (roots.Count == 0)
        {
            writer.TryComplete();
            return;
        }

        var workChannel = Channel.CreateUnbounded<DirWorkItem>(new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = false,
        });

        var visitedDirs = followSymlinks
            ? new ConcurrentDictionary<string, byte>(isWindowsHost ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            : null;

        var ignoreMatcher = respectIgnoreFiles ? new GitIgnoreMatcher(caseSensitive: !isWindowsHost) : null;

        foreach (var root in roots)
        {
            if (followSymlinks && visitedDirs is not null)
            {
                if (SymlinkUtility.TryResolveCanonicalPath(root, out var canonicalRoot, out var isDir, out var isLoop, out _)
                    && isDir
                    && !isLoop)
                {
                    visitedDirs.TryAdd(canonicalRoot, 0);
                }
                else
                {
                    visitedDirs.TryAdd(root, 0);
                }
            }

            var rootIgnoreScope = ignoreMatcher?.CreateRootScope(root);
            Interlocked.Increment(ref state.PendingDirsValue);
            workChannel.Writer.TryWrite(new DirWorkItem(root, root, Depth: 0, rootIgnoreScope));
        }

        if (Volatile.Read(ref state.PendingDirsValue) == 0)
        {
            workChannel.Writer.TryComplete();
            writer.TryComplete();
            return;
        }

        var degree = Math.Clamp(Environment.ProcessorCount, 2, 8);
        var workers = new Task[degree];

        for (var w = 0; w < degree; w++)
        {
            workers[w] = Task.Run(async () =>
            {
                try
                {
                    while (await workChannel.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
                    {
                        while (workChannel.Reader.TryRead(out var dirItem))
                        {
                            try
                            {
                                await ProcessDirectoryAsync(
                                    dirItem,
                                    filter,
                                    recursive,
                                    maxDepth,
                                    ignoreMatcher,
                                    followSymlinks,
                                    maxResults,
                                    visitedDirs,
                                    state,
                                    workChannel.Writer,
                                    writer,
                                    ct).ConfigureAwait(false);
                            }
                            finally
                            {
                                if (Interlocked.Decrement(ref state.PendingDirsValue) == 0)
                                {
                                    workChannel.Writer.TryComplete();
                                }
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
            }, CancellationToken.None);
        }

        try
        {
            await Task.WhenAll(workers).ConfigureAwait(false);
            writer.TryComplete();
        }
        catch (Exception ex)
        {
            writer.TryComplete(ex);
        }
    }

    private static async ValueTask ProcessDirectoryAsync(
        DirWorkItem dirItem,
        CompiledSearchFilter filter,
        bool recursive,
        int maxDepth,
        GitIgnoreMatcher? ignoreMatcher,
        bool followSymlinks,
        int maxResults,
        ConcurrentDictionary<string, byte>? visitedDirs,
        WalkCounters state,
        ChannelWriter<DirWorkItem> workWriter,
        ChannelWriter<SearchFileHit> resultWriter,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested || state.Truncated)
        {
            return;
        }

        var scope = ignoreMatcher is not null && dirItem.Depth > 0
            ? ignoreMatcher.EnterDirectory(dirItem.DirectoryPath, dirItem.IgnoreScope)
            : dirItem.IgnoreScope;

        var entryDepth = dirItem.Depth + 1;
        var canDescend = recursive && (maxDepth <= 0 || entryDepth < maxDepth);

        List<CandidateEntry>? entries = null;
        try
        {
            var enumerable = new FileSystemEnumerable<CandidateEntry>(
                dirItem.DirectoryPath,
                (ref FileSystemEntry entry) =>
                {
                    var name = entry.FileName.ToString();
                    var fullPath = entry.ToFullPath();
                    var isDir = entry.IsDirectory;
                    var attrs = entry.Attributes;
                    var len = isDir ? 0L : GetSafeLength(ref entry);
                    var ticks = GetSafeLastWriteUtcTicks(ref entry);
                    return new CandidateEntry(name, fullPath, isDir, attrs, len, ticks);
                },
                WalkEnumerationOptions);

            entries = new List<CandidateEntry>();
            foreach (var entry in enumerable)
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                entries.Add(entry);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            Interlocked.Increment(ref state.InaccessibleCountValue);
            return;
        }

        if (entries is null || entries.Count == 0)
        {
            return;
        }

        for (var i = 0; i < entries.Count; i++)
        {
            if (ct.IsCancellationRequested || state.Truncated)
            {
                return;
            }

            var item = entries[i];
            Interlocked.Increment(ref state.EntriesScannedValue);

            if ((item.Attributes & FileAttributes.Device) != 0)
            {
                continue;
            }

            if (!item.IsDirectory
                && (item.Attributes & FileAttributes.ReparsePoint) == 0
                && item.SizeBytes == 0
                && !OperatingSystem.IsWindows()
                && IsSpecialNonRegularFile(item.FullPath, followSymlinks: false))
            {
                continue;
            }

            if (!filter.IncludeHidden && IsHiddenEntry(item.Name, item.Attributes))
            {
                continue;
            }

            var isReparse = (item.Attributes & FileAttributes.ReparsePoint) != 0;
            if (isReparse && !followSymlinks && !filter.ExplicitlyIncludesSymlinks)
            {
                continue;
            }

            var relPath = ComputeRelativePath(dirItem.SearchRoot, item.FullPath);

            // Evaluate gitignore BEFORE descending or emitting
            if (ignoreMatcher is not null && scope is not null && ignoreMatcher.IsSingleEntryIgnored(scope, item.FullPath, item.IsDirectory))
            {
                continue;
            }

            // Exclude path globs (-path:) prune directories early before descending
            if (filter.IsExcludedPath(relPath, item.Name, item.FullPath))
            {
                continue;
            }

            // Enqueue subdirectory for traversal if allowed
            if (item.IsDirectory && canDescend && filter.CanDescendIntoPath(relPath))
            {
                if (!isReparse)
                {
                    Interlocked.Increment(ref state.PendingDirsValue);
                    workWriter.TryWrite(new DirWorkItem(dirItem.SearchRoot, item.FullPath, entryDepth, scope));
                }
                else if (followSymlinks && visitedDirs is not null)
                {
                    if (SymlinkUtility.TryResolveCanonicalPath(item.FullPath, out var canonical, out var resolvedIsDir, out var isLoop, out _)
                        && resolvedIsDir
                        && !isLoop
                        && visitedDirs.TryAdd(canonical, 0))
                    {
                        Interlocked.Increment(ref state.PendingDirsValue);
                        workWriter.TryWrite(new DirWorkItem(dirItem.SearchRoot, item.FullPath, entryDepth, scope));
                    }
                }
            }

            // If symlink and !followSymlinks, only keep if symlinks explicitly requested (never follow)
            if (isReparse && !followSymlinks && !filter.ExplicitlyIncludesSymlinks)
            {
                continue;
            }

            if (!filter.MatchesEntry(in item, relPath, isReparse))
            {
                continue;
            }

            if (maxResults > 0)
            {
                var countAfter = Interlocked.Increment(ref state.MatchesFoundValue);
                if (countAfter > maxResults)
                {
                    Interlocked.Decrement(ref state.MatchesFoundValue);
                    state.MarkTruncated("max_results");
                    return;
                }
            }
            else
            {
                Interlocked.Increment(ref state.MatchesFoundValue);
            }

            var protoEntry = BuildFileOrDirectory(in item);
            var (rankScore, matchedIndices) = SearchRanker.Score(
                item.FullPath,
                item.Name,
                item.IsDirectory,
                filter.PrimaryQuery,
                filter.NameTermGroups,
                filter.ActiveDirectoryHint);

            await resultWriter.WriteAsync(new SearchFileHit(protoEntry, rankScore, matchedIndices), ct).ConfigureAwait(false);
        }
    }

    internal static FileOrDirectory BuildFileOrDirectory(in CandidateEntry item)
    {
        var mtime = LocalFileProvider.ToSafeTimestamp(new DateTime(item.LastWriteUtcTicks, DateTimeKind.Utc));
        if (item.IsDirectory)
        {
            return new FileOrDirectory
            {
                Name = item.Name,
                FullPath = item.FullPath,
                LastWriteTime = mtime,
                Directory = new CrabCommander.Directory(),
            };
        }

        return new FileOrDirectory
        {
            Name = item.Name,
            FullPath = item.FullPath,
            LastWriteTime = mtime,
            File = new PlainFile
            {
                SizeBytes = item.SizeBytes,
                IsExecutable = item.IsExecutable ?? ResolveIsExecutable(item.FullPath, item.Name),
            },
        };
    }

    private static bool ResolveIsExecutable(string fullPath, string name)
    {
        if (OperatingSystem.IsWindows())
        {
            return FileTypes.IsWindowsExecutableExtension(Path.GetExtension(name.AsSpan()));
        }

        try
        {
            const UnixFileMode execute =
                UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            return (File.GetUnixFileMode(fullPath) & execute) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    internal static bool IsHiddenEntry(string name, FileAttributes attributes)
    {
        if ((attributes & FileAttributes.Hidden) != 0)
        {
            return true;
        }

        return name.Length > 0 && name[0] == '.';
    }

    internal static string ComputeRelativePath(string rootPath, string fullPath)
    {
        var normRoot = rootPath.Replace('\\', '/').TrimEnd('/');
        var normFull = fullPath.Replace('\\', '/');
        if (normRoot.Length == 0)
        {
            return normFull.TrimStart('/');
        }

        if (normFull.Length > normRoot.Length && normFull[normRoot.Length] == '/')
        {
            return normFull[(normRoot.Length + 1)..];
        }

        return normFull.TrimStart('/');
    }

    private static long GetSafeLength(ref FileSystemEntry entry)
    {
        try
        {
            return Math.Max(0L, entry.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0L;
        }
    }

    private static long GetSafeLastWriteUtcTicks(ref FileSystemEntry entry)
    {
        try
        {
            return entry.LastWriteTimeUtc.UtcTicks;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
            return DateTime.UnixEpoch.Ticks;
        }
    }

    internal static Task<IReadOnlyList<DriveVolume>> DefaultDriveEnumeratorAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var drives = new List<DriveVolume>();
        foreach (var d in SafeDriveInfo.GetDrives())
        {
            if (!d.IsReady)
            {
                continue;
            }

            long? total = null;
            long? free = null;
            var format = string.Empty;
            var label = string.Empty;
            try
            {
                total = d.TotalSize;
                free = d.AvailableFreeSpace;
                format = d.DriveFormat;
                label = d.VolumeLabel;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
            }

            drives.Add(new DriveVolume(d.Name, d.RootDirectory.FullName, label, d.DriveType.ToString(), total, free, d.IsReady, format));
        }

        return Task.FromResult<IReadOnlyList<DriveVolume>>(drives);
    }

    private const ushort UnixFileTypeMask = 0xF000;
    private const ushort UnixFileTypeReg = 0x8000;
    private const ushort UnixFileTypeDir = 0x4000;
    private const ushort UnixFileTypeLnk = 0xA000;
    private const int LinuxAtFdcwd = -100;
    private const int LinuxAtSymlinkNofollow = 0x100;
    private const uint LinuxStatxType = 0x0001u;

    internal static bool IsSpecialNonRegularFile(string path, bool followSymlinks)
    {
        if (OperatingSystem.IsWindows())
        {
            return false;
        }

        return TryGetUnixFileType(path, followSymlinks, out var fileType)
            && fileType is not (UnixFileTypeReg or UnixFileTypeDir or UnixFileTypeLnk);
    }

    internal static bool IsRegularFileForContentRead(string path, bool followSymlinks)
    {
        if (OperatingSystem.IsWindows())
        {
            return true;
        }

        return !TryGetUnixFileType(path, followSymlinks, out var fileType)
            || fileType == UnixFileTypeReg;
    }

    private static bool TryGetUnixFileType(string path, bool followSymlinks, out ushort fileType)
    {
        fileType = 0;
        var buf = ArrayPool<byte>.Shared.Rent(256);
        try
        {
            Array.Clear(buf, 0, 256);
            if (OperatingSystem.IsLinux())
            {
                var flags = followSymlinks ? 0 : LinuxAtSymlinkNofollow;
                if (LinuxStatx(LinuxAtFdcwd, path, flags, LinuxStatxType, buf) == 0)
                {
                    var mode = BitConverter.ToUInt16(buf, 28);
                    fileType = (ushort)(mode & UnixFileTypeMask);
                    return true;
                }

                return false;
            }

            if (OperatingSystem.IsMacOS())
            {
                int rc;
                if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
                {
                    rc = followSymlinks ? MacArm64Stat(path, buf) : MacArm64Lstat(path, buf);
                }
                else
                {
                    rc = followSymlinks ? MacX64Stat64(path, buf) : MacX64Lstat64(path, buf);
                }

                if (rc == 0)
                {
                    var mode = BitConverter.ToUInt16(buf, 4);
                    fileType = (ushort)(mode & UnixFileTypeMask);
                    return true;
                }

                return false;
            }

            return false;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int LinuxStatx(int dirfd, string pathname, int flags, uint mask, byte[] statxbuf);

    [DllImport("libSystem.B.dylib", EntryPoint = "stat", SetLastError = true)]
    private static extern int MacArm64Stat(string path, byte[] buf);

    [DllImport("libSystem.B.dylib", EntryPoint = "lstat", SetLastError = true)]
    private static extern int MacArm64Lstat(string path, byte[] buf);

    [DllImport("libSystem.B.dylib", EntryPoint = "stat$INODE64", SetLastError = true)]
    private static extern int MacX64Stat64(string path, byte[] buf);

    [DllImport("libSystem.B.dylib", EntryPoint = "lstat$INODE64", SetLastError = true)]
    private static extern int MacX64Lstat64(string path, byte[] buf);

    internal readonly record struct DirWorkItem(
        string SearchRoot,
        string DirectoryPath,
        int Depth,
        GitIgnoreMatcher.GitIgnoreScope? IgnoreScope);

    internal readonly record struct CandidateEntry(
        string Name,
        string FullPath,
        bool IsDirectory,
        FileAttributes Attributes,
        long SizeBytes,
        long LastWriteUtcTicks,
        bool? IsExecutable = null);

    internal sealed class WalkCounters
    {
        public int PendingDirsValue;
        public long EntriesScannedValue;
        public long MatchesFoundValue;
        public long InaccessibleCountValue;
        public long SkippedBinaryCountValue;
        public long SkippedLargeFileCountValue;
        public long OversizedLinesSkippedValue;

        private int _truncatedFlag;
        private string _truncationReason = string.Empty;
        private readonly ConcurrentQueue<string> _warnings = new();

        public bool Truncated => Volatile.Read(ref _truncatedFlag) != 0;

        public void MarkTruncated(string reason)
        {
            if (Interlocked.Exchange(ref _truncatedFlag, 1) == 0)
            {
                _truncationReason = reason;
            }
        }

        public void AddWarning(string warning)
        {
            if (!string.IsNullOrWhiteSpace(warning) && _warnings.Count < 32)
            {
                _warnings.Enqueue(warning);
            }
        }

        public SearchProgressStats Snapshot(long elapsedMs, string fallbackReason = "") =>
            new(
                EntriesScanned: Interlocked.Read(ref EntriesScannedValue),
                MatchesFound: Interlocked.Read(ref MatchesFoundValue),
                InaccessibleCount: Interlocked.Read(ref InaccessibleCountValue),
                SkippedBinaryCount: Interlocked.Read(ref SkippedBinaryCountValue),
                SkippedLargeFileCount: Interlocked.Read(ref SkippedLargeFileCountValue),
                OversizedLinesSkipped: Interlocked.Read(ref OversizedLinesSkippedValue),
                ElapsedMs: elapsedMs,
                EngineUsed: "internal",
                FallbackReason: fallbackReason,
                Truncated: Truncated,
                TruncationReason: _truncationReason,
                Warnings: _warnings.ToArray());
    }

    internal sealed class CompiledSearchFilter
    {
        private readonly PatternMatchMode _matchMode;
        private readonly CaseSensitivityMode _caseSensitivity;
        private readonly bool _isWindowsHost;
        private readonly bool _foldersOnly;
        private readonly bool _filesOnly;
        private readonly IReadOnlyList<string> _includeGlobs;
        private readonly IReadOnlyList<string> _excludeNameGlobs;
        private readonly IReadOnlyList<string> _includePathPrefixes;
        private readonly IReadOnlyList<string> _excludePathGlobs;
        private readonly HashSet<string> _includeTypes;
        private readonly HashSet<string> _excludeTypes;
        private readonly long? _minSizeBytes;
        private readonly long? _maxSizeBytes;
        private readonly long? _minModifiedUtcTicks;
        private readonly long? _maxModifiedUtcTicks;
        private readonly Regex? _primaryRegex;

        public string PrimaryQuery { get; }
        public IReadOnlyList<IReadOnlyList<string>> NameTermGroups { get; }
        public string ActiveDirectoryHint { get; }
        public bool IncludeHidden { get; }
        public bool ExplicitlyIncludesSymlinks { get; }

        private CompiledSearchFilter(
            string primaryQuery,
            PatternMatchMode matchMode,
            CaseSensitivityMode caseSensitivity,
            bool isWindowsHost,
            bool foldersOnly,
            bool filesOnly,
            bool includeHidden,
            IReadOnlyList<string> includeGlobs,
            IReadOnlyList<IReadOnlyList<string>> nameTermGroups,
            IReadOnlyList<string> includePathPrefixes,
            IReadOnlyList<string> excludePathGlobs,
            IReadOnlyList<string> excludeNameGlobs,
            HashSet<string> includeTypes,
            HashSet<string> excludeTypes,
            long? minSizeBytes,
            long? maxSizeBytes,
            long? minModifiedUtcTicks,
            long? maxModifiedUtcTicks,
            string activeDirectoryHint)
        {
            PrimaryQuery = primaryQuery;
            _matchMode = matchMode;
            _caseSensitivity = caseSensitivity;
            _isWindowsHost = isWindowsHost;
            _foldersOnly = foldersOnly;
            _filesOnly = filesOnly;
            IncludeHidden = includeHidden;
            _includeGlobs = includeGlobs;
            NameTermGroups = nameTermGroups;
            _includePathPrefixes = includePathPrefixes;
            _excludePathGlobs = excludePathGlobs;
            _excludeNameGlobs = excludeNameGlobs;
            _includeTypes = includeTypes;
            _excludeTypes = excludeTypes;
            _minSizeBytes = minSizeBytes;
            _maxSizeBytes = maxSizeBytes;
            _minModifiedUtcTicks = minModifiedUtcTicks;
            _maxModifiedUtcTicks = maxModifiedUtcTicks;
            ActiveDirectoryHint = activeDirectoryHint;

            ExplicitlyIncludesSymlinks = _includeTypes.Contains("symlinks");

            if (_matchMode == PatternMatchMode.Regex && !string.IsNullOrEmpty(primaryQuery))
            {
                var ignoreCase = IsIgnoreCase(primaryQuery, _caseSensitivity);
                var opts = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;
                if (ignoreCase)
                {
                    opts |= RegexOptions.IgnoreCase;
                }

                try
                {
                    _primaryRegex = new Regex(primaryQuery, opts, TimeSpan.FromMilliseconds(250));
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
                {
                    _primaryRegex = null;
                }
            }
        }

        public static CompiledSearchFilter FromFilesQuery(SearchFilesQuery query, bool isWindowsHost) =>
            new(
                primaryQuery: query.Query,
                matchMode: query.MatchMode,
                caseSensitivity: query.CaseSensitivity,
                isWindowsHost: isWindowsHost,
                foldersOnly: query.FoldersOnly,
                filesOnly: false,
                includeHidden: query.IncludeHidden,
                includeGlobs: query.IncludeGlobs,
                nameTermGroups: query.NameTermGroups,
                includePathPrefixes: query.IncludePathPrefixes,
                excludePathGlobs: query.ExcludeGlobs,
                excludeNameGlobs: query.ExcludeNameGlobs,
                includeTypes: ParseTypeSet(query.TypeFilter),
                excludeTypes: ParseTypeSet(query.ExcludeTypeFilter),
                minSizeBytes: query.MinSizeBytes,
                maxSizeBytes: query.MaxSizeBytes,
                minModifiedUtcTicks: query.MinModifiedUtcTicks,
                maxModifiedUtcTicks: query.MaxModifiedUtcTicks,
                activeDirectoryHint: query.ActiveDirectoryHint);

        public static CompiledSearchFilter FromContentQuery(SearchContentQuery query, bool isWindowsHost) =>
            new(
                primaryQuery: string.Empty,
                matchMode: PatternMatchMode.Glob,
                caseSensitivity: query.CaseSensitivity,
                isWindowsHost: isWindowsHost,
                foldersOnly: false,
                filesOnly: true,
                includeHidden: query.IncludeHidden,
                includeGlobs: query.IncludeGlobs,
                nameTermGroups: query.NameTermGroups,
                includePathPrefixes: query.IncludePathPrefixes,
                excludePathGlobs: query.ExcludeGlobs,
                excludeNameGlobs: query.ExcludeNameGlobs,
                includeTypes: ParseTypeSet(query.TypeFilter),
                excludeTypes: ParseTypeSet(query.ExcludeTypeFilter),
                minSizeBytes: query.MinSizeBytes,
                maxSizeBytes: query.MaxSizeBytes,
                minModifiedUtcTicks: query.MinModifiedUtcTicks,
                maxModifiedUtcTicks: query.MaxModifiedUtcTicks,
                activeDirectoryHint: string.Empty);

        private bool ShouldIgnorePathCase(string pattern) =>
            _isWindowsHost || IsIgnoreCase(pattern, _caseSensitivity);

        public bool IsExcludedPath(string relativePath, string entryName, string? fullPath = null)
        {
            if (_excludePathGlobs.Count == 0)
            {
                return false;
            }

            var normRel = relativePath.Replace('\\', '/').Trim('/');
            var normFull = string.IsNullOrEmpty(fullPath) ? string.Empty : fullPath.Replace('\\', '/').TrimEnd('/');

            foreach (var raw in _excludePathGlobs)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                var pattern = raw.Replace('\\', '/').Trim();
                var ignoreCase = ShouldIgnorePathCase(pattern);
                var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (pattern.Contains('*') || pattern.Contains('?'))
                {
                    var trimmedPattern = pattern.Trim('/');
                    if (FileSystemName.MatchesSimpleExpression(trimmedPattern, normRel, ignoreCase: ignoreCase)
                        || FileSystemName.MatchesSimpleExpression(trimmedPattern, entryName, ignoreCase: ignoreCase))
                    {
                        return true;
                    }

                    if (trimmedPattern.StartsWith("**/", StringComparison.Ordinal))
                    {
                        var withoutPrefix = trimmedPattern[3..];
                        if (FileSystemName.MatchesSimpleExpression(withoutPrefix, normRel, ignoreCase: ignoreCase))
                        {
                            return true;
                        }
                    }

                    continue;
                }

                var isRooted = pattern.StartsWith('/');
                var normalized = pattern.Trim('/');
                if (normalized.Length == 0)
                {
                    continue;
                }

                if (isRooted && normFull.Length > 0)
                {
                    var rooted = "/" + normalized;
                    if (string.Equals(normFull, rooted, comparison)
                        || normFull.StartsWith(rooted + "/", comparison))
                    {
                        return true;
                    }
                }

                if (normalized.Contains('/'))
                {
                    if (string.Equals(normRel, normalized, comparison)
                        || normRel.StartsWith(normalized + "/", comparison))
                    {
                        return true;
                    }

                    if (normFull.Length > 0 && !isRooted)
                    {
                        var token = "/" + normalized;
                        var idx = normFull.IndexOf(token, comparison);
                        if (idx >= 0)
                        {
                            var end = idx + token.Length;
                            if (end == normFull.Length || normFull[end] == '/')
                            {
                                return true;
                            }
                        }
                    }
                }
                else
                {
                    if (ContainsPathSegment(normRel, normalized, comparison))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        public bool CanDescendIntoPath(string relativePath)
        {
            if (_includePathPrefixes.Count == 0)
            {
                return true;
            }

            var normRel = relativePath.Replace('\\', '/').Trim('/');
            if (normRel.Length == 0)
            {
                return true;
            }

            foreach (var raw in _includePathPrefixes)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                var prefix = raw.Replace('\\', '/').Trim('/');
                if (prefix.Length == 0)
                {
                    return true;
                }

                var wildcardIdx = prefix.IndexOfAny(['*', '?']);
                if (wildcardIdx >= 0)
                {
                    var slashBeforeWildcard = prefix.LastIndexOf('/', wildcardIdx);
                    if (slashBeforeWildcard <= 0)
                    {
                        return true;
                    }

                    prefix = prefix[..slashBeforeWildcard];
                }

                var comparison = ShouldIgnorePathCase(prefix)
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                if (string.Equals(normRel, prefix, comparison)
                    || normRel.StartsWith(prefix + "/", comparison)
                    || prefix.StartsWith(normRel + "/", comparison))
                {
                    return true;
                }
            }

            return false;
        }

        public bool MatchesEntry(in CandidateEntry item, string relativePath, bool isReparsePoint)
        {
            if (_foldersOnly && !item.IsDirectory)
            {
                return false;
            }

            if (_filesOnly && item.IsDirectory)
            {
                return false;
            }

            if (_includePathPrefixes.Count > 0 && !MatchesIncludePathPrefixes(relativePath))
            {
                return false;
            }

            if (_minSizeBytes.HasValue || _maxSizeBytes.HasValue)
            {
                if (item.IsDirectory)
                {
                    return false;
                }

                if (_minSizeBytes.HasValue && item.SizeBytes < _minSizeBytes.Value)
                {
                    return false;
                }

                if (_maxSizeBytes.HasValue && item.SizeBytes > _maxSizeBytes.Value)
                {
                    return false;
                }
            }

            if (_minModifiedUtcTicks.HasValue && item.LastWriteUtcTicks < _minModifiedUtcTicks.Value)
            {
                return false;
            }

            if (_maxModifiedUtcTicks.HasValue && item.LastWriteUtcTicks > _maxModifiedUtcTicks.Value)
            {
                return false;
            }

            if (_includeTypes.Count > 0 || _excludeTypes.Count > 0)
            {
                var category = ResolveCategory(item.Name, item.IsDirectory, item.FullPath, item.IsExecutable);
                if (_includeTypes.Count > 0 && !MatchesAnyType(_includeTypes, item.IsDirectory, isReparsePoint, category))
                {
                    return false;
                }

                if (_excludeTypes.Count > 0 && MatchesAnyType(_excludeTypes, item.IsDirectory, isReparsePoint, category))
                {
                    return false;
                }
            }

            if (_excludeNameGlobs.Count > 0 && MatchesAnyGlob(_excludeNameGlobs, item.Name))
            {
                return false;
            }

            if (_includeGlobs.Count > 0 && !MatchesAnyGlob(_includeGlobs, item.Name))
            {
                return false;
            }

            if (NameTermGroups.Count > 0)
            {
                foreach (var group in NameTermGroups)
                {
                    if (group.Count == 0)
                    {
                        continue;
                    }

                    var anyInGroup = false;
                    foreach (var term in group)
                    {
                        if (MatchesNameTerm(term, item.Name))
                        {
                            anyInGroup = true;
                            break;
                        }
                    }

                    if (!anyInGroup)
                    {
                        return false;
                    }
                }
            }
            else if (!string.IsNullOrEmpty(PrimaryQuery))
            {
                if (!MatchesPrimaryQuery(item.Name))
                {
                    return false;
                }
            }

            return true;
        }

        private bool MatchesIncludePathPrefixes(string relativePath)
        {
            var normRel = relativePath.Replace('\\', '/').Trim('/');

            foreach (var raw in _includePathPrefixes)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                var prefix = raw.Replace('\\', '/').Trim('/');
                if (prefix.Length == 0)
                {
                    return true;
                }

                var ignoreCase = ShouldIgnorePathCase(prefix);
                var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (prefix.Contains('*') || prefix.Contains('?'))
                {
                    if (FileSystemName.MatchesSimpleExpression(prefix, normRel, ignoreCase: ignoreCase))
                    {
                        return true;
                    }
                }
                else
                {
                    if (string.Equals(normRel, prefix, comparison)
                        || normRel.StartsWith(prefix + "/", comparison))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private bool MatchesPrimaryQuery(string name)
        {
            var ignoreCase = IsIgnoreCase(PrimaryQuery, _caseSensitivity);
            return _matchMode switch
            {
                PatternMatchMode.Glob => FileSystemName.MatchesSimpleExpression(PrimaryQuery, name, ignoreCase),
                PatternMatchMode.Substring => name.Contains(
                    PrimaryQuery,
                    ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal),
                PatternMatchMode.Fuzzy => FuzzyMatcher.TryMatch(PrimaryQuery, name, out _),
                PatternMatchMode.Regex => _primaryRegex is not null && TryRegexMatch(_primaryRegex, name),
                _ => false,
            };
        }

        private bool MatchesNameTerm(string term, string name)
        {
            if (string.IsNullOrEmpty(term))
            {
                return true;
            }

            var ignoreCase = IsIgnoreCase(term, _caseSensitivity);
            var hasWildcard = term.Contains('*') || term.Contains('?');

            return _matchMode switch
            {
                PatternMatchMode.Glob => hasWildcard
                    ? FileSystemName.MatchesSimpleExpression(term, name, ignoreCase)
                    : name.Contains(term, ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal),
                PatternMatchMode.Substring => name.Contains(
                    term,
                    ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal),
                PatternMatchMode.Fuzzy => FuzzyMatcher.TryMatch(term, name, out _),
                PatternMatchMode.Regex => MatchesTermRegex(term, name, ignoreCase),
                _ => false,
            };
        }

        private static bool MatchesTermRegex(string pattern, string name, bool ignoreCase)
        {
            try
            {
                var opts = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;
                if (ignoreCase)
                {
                    opts |= RegexOptions.IgnoreCase;
                }

                return Regex.IsMatch(name, pattern, opts, TimeSpan.FromMilliseconds(250));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or RegexMatchTimeoutException)
            {
                return false;
            }
        }

        private static bool IsPureExtensionGlob(string glob) =>
            glob.Length > 2
            && glob.StartsWith("*.", StringComparison.Ordinal)
            && glob.IndexOfAny(['*', '?', '/', '\\'], 2) < 0;

        private bool MatchesAnyGlob(IReadOnlyList<string> globs, string name)
        {
            foreach (var glob in globs)
            {
                if (string.IsNullOrWhiteSpace(glob))
                {
                    continue;
                }

                var ignoreCase = IsPureExtensionGlob(glob) || IsIgnoreCase(glob, _caseSensitivity);
                if (FileSystemName.MatchesSimpleExpression(glob, name, ignoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool TryRegexMatch(Regex regex, string input)
        {
            try
            {
                return regex.IsMatch(input);
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        }

        private static bool IsIgnoreCase(string pattern, CaseSensitivityMode mode) => mode switch
        {
            CaseSensitivityMode.Insensitive => true,
            CaseSensitivityMode.Sensitive => false,
            _ => !pattern.Any(char.IsUpper),
        };

        private static bool ContainsPathSegment(string relativePath, string segment, StringComparison comparison)
        {
            var start = 0;
            while (start <= relativePath.Length)
            {
                var slash = relativePath.IndexOf('/', start);
                var len = (slash < 0 ? relativePath.Length : slash) - start;
                if (len == segment.Length && string.Compare(relativePath, start, segment, 0, len, comparison) == 0)
                {
                    return true;
                }

                if (slash < 0)
                {
                    break;
                }

                start = slash + 1;
            }

            return false;
        }

        private static HashSet<string> ParseTypeSet(string? typeFilter)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(typeFilter))
            {
                return set;
            }

            foreach (var raw in typeFilter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var normalized = NormalizeTypeToken(raw);
                if (normalized.Length > 0)
                {
                    set.Add(normalized);
                }
            }

            return set;
        }

        private static string NormalizeTypeToken(string token) => token.ToLowerInvariant() switch
        {
            "file" or "files" => "files",
            "dir" or "dirs" or "folder" or "folders" or "directory" or "directories" => "dirs",
            "symlink" or "symlinks" or "link" or "links" => "symlinks",
            "img" or "image" or "images" or "photo" or "photos" => "image",
            "vid" or "video" or "videos" => "video",
            "aud" or "audio" or "music" => "audio",
            "doc" or "docs" or "document" or "documents" => "document",
            "spreadsheet" or "spreadsheets" or "sheet" => "spreadsheet",
            "presentation" or "presentations" => "presentation",
            "archive" or "archives" => "archive",
            "code" => "code",
            "exe" or "exec" or "executable" or "executables" => "executable",
            "lib" or "library" or "libraries" => "library",
            "generic" or "genericfile" or "other" => "generic",
            _ => token.ToLowerInvariant(),
        };

        private static FileTypeCategory ResolveCategory(
            string name,
            bool isDirectory,
            string fullPath,
            bool? isExecutableOverride)
        {
            if (isDirectory)
            {
                return FileTypeCategory.Directory;
            }

            var ext = Path.GetExtension(name.AsSpan());
            if (FileTypes.IsLibraryExtension(ext))
            {
                return FileTypeCategory.Library;
            }

            var cat = FileTypes.FromExtension(ext);
            if ((cat == FileTypeCategory.GenericFile || FileTypes.IsScriptExtension(ext))
                && (isExecutableOverride ?? ResolveIsExecutable(fullPath, name)))
            {
                return FileTypeCategory.Executable;
            }

            return cat;
        }

        private static bool MatchesAnyType(
            HashSet<string> types,
            bool isDirectory,
            bool isReparsePoint,
            FileTypeCategory category)
        {
            if (isReparsePoint && types.Contains("symlinks"))
            {
                return true;
            }

            if (isDirectory && types.Contains("dirs"))
            {
                return true;
            }

            if (!isDirectory && types.Contains("files"))
            {
                return true;
            }

            var catKey = category switch
            {
                FileTypeCategory.Directory => "dirs",
                FileTypeCategory.GenericFile => "generic",
                FileTypeCategory.Image => "image",
                FileTypeCategory.Video => "video",
                FileTypeCategory.Audio => "audio",
                FileTypeCategory.Document => "document",
                FileTypeCategory.Spreadsheet => "spreadsheet",
                FileTypeCategory.Presentation => "presentation",
                FileTypeCategory.Archive => "archive",
                FileTypeCategory.Code => "code",
                FileTypeCategory.Executable => "executable",
                FileTypeCategory.Library => "library",
                _ => string.Empty,
            };

            return catKey.Length > 0 && types.Contains(catKey);
        }
    }
}
