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
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CrabCommander.Common.Search;
using CrabCommander.Common.Search.Internal;
using DomainSearch = CrabCommander.Common.Search;
using SharpYaml.Serialization;
using Google.Protobuf.WellKnownTypes;

namespace CrabCommander.Common
{
    public class YamlEntry
    {
        public string Name { get; set; } = string.Empty;
        public bool IsDirectory { get; set; }
        public long Size { get; set; }
        /// <summary>Whether the mock entry is executable; optional in the yaml, defaults to false.</summary>
        public bool Executable { get; set; }
        /// <summary>Optional simulated transfer duration in milliseconds for mock copy/move operations.</summary>
        public int TransferDelayMs { get; set; }
        public string? LinkTarget { get; set; }
        public List<YamlEntry>? Children { get; set; }
    }

    public class InMemoryFileProvider : IFileProvider
    {
        public class FileNode
        {
            public string Name { get; set; } = string.Empty;
            public string FullPath { get; set; } = string.Empty;
            public bool IsDirectory { get; set; }
            /// <summary>The mock equivalent of the executable bit; set from the yaml where wanted.</summary>
            public bool IsExecutable { get; set; }
            public long Size { get; set; }
            /// <summary>Optional simulated transfer duration in milliseconds for mock copy/move operations.</summary>
            public int TransferDelayMs { get; set; }
            public Timestamp LastWriteTime { get; set; } = new();
            public List<FileNode>? Children { get; set; }
            public FileNode? Parent { get; set; }
            public byte[]? BackingBytes { get; set; }
            public string? LinkTarget { get; set; }
            public bool IsSymlink => LinkTarget is not null;

            public FileOrDirectory ToDto()
            {
                var dto = new FileOrDirectory
                {
                    Name = Name,
                    FullPath = FullPath,
                    LastWriteTime = LastWriteTime
                };
                if (IsDirectory)
                    dto.Directory = new CrabCommander.Directory();
                else
                    dto.File = new PlainFile { SizeBytes = Size, IsExecutable = IsExecutable };
                return dto;
            }
        }

        private readonly object _sync = new();
        private readonly FileNode _root;
        private readonly Dictionary<string, FileNode> _nodes = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, byte[]> _cannedByFileName = new(StringComparer.OrdinalIgnoreCase);
        private readonly InternalContentSearcher _contentSearcher = new();

        // Minimal 1x1 transparent PNG fallback when SampleMedia files are not present on disk.
        private static readonly byte[] FallbackPngBytes =
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
            0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
            0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
            0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
            0x89, 0x00, 0x00, 0x00, 0x0A, 0x49, 0x44, 0x41,
            0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
            0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00,
            0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE,
            0x42, 0x60, 0x82,
        ];

        public InMemoryFileProvider(string yamlFilePath = "filesystem.yaml")
        {
            _root = new FileNode { Name = "/", FullPath = "/", IsDirectory = true, Children = new List<FileNode>() };
            _nodes["/"] = _root;

            if (File.Exists(yamlFilePath))
            {
                var yaml = File.ReadAllText(yamlFilePath);
                var serializer = new Serializer();
                var entries = serializer.Deserialize<List<YamlEntry>>(yaml);
                if (entries != null)
                {
                    foreach (var entry in entries)
                    {
                        AddEntry(_root, entry);
                    }
                }
            }

            GenerateLargeTestDirectories();
        }

        /// <summary>
        /// Creates several directories with thousands of files so that scrolling
        /// behaviour can be exercised without a giant YAML file.
        /// </summary>
        private void GenerateLargeTestDirectories()
        {
            var random = new Random(42); // fixed seed for reproducible sizes
            var extensions = new[] { ".js", ".ts", ".json", ".css", ".map", ".d.ts", ".md", ".txt", ".log", ".xml" };

            // Helper: ensure a directory node exists and is indexed.
            FileNode EnsureDir(FileNode parent, string name)
            {
                var fullPath = parent.FullPath == "/" ? $"/{name}" : $"{parent.FullPath}/{name}";
                if (_nodes.TryGetValue(fullPath, out var existing) && existing.IsDirectory)
                    return existing;
                var dir = new FileNode
                {
                    Name = name,
                    FullPath = fullPath,
                    IsDirectory = true,
                    LastWriteTime = Timestamp.FromDateTime(DateTime.UtcNow),
                    Parent = parent,
                    Children = new List<FileNode>(),
                };
                parent.Children?.Add(dir);
                _nodes[fullPath] = dir;
                return dir;
            }

            void AddFile(FileNode parent, string name, long size)
            {
                var fullPath = $"{parent.FullPath}/{name}";
                var file = new FileNode
                {
                    Name = name,
                    FullPath = fullPath,
                    IsDirectory = false,
                    Size = size,
                    LastWriteTime = Timestamp.FromDateTime(DateTime.UtcNow.AddMinutes(-random.Next(0, 525600))),
                    Parent = parent,
                };
                parent.Children?.Add(file);
                _nodes[fullPath] = file;
            }

            // --- /Users/neo/Projects/big-app/node_modules  (2000 files across sub-packages) ---
            var projects = EnsureDir(
                _nodes.TryGetValue("/Users/neo", out var neo) ? neo : _root, "Projects");
            var bigApp = EnsureDir(projects, "big-app");
            var nodeModules = EnsureDir(bigApp, "node_modules");
            for (int i = 0; i < 200; i++)
            {
                var pkg = EnsureDir(nodeModules, $"package-{i:D3}");
                for (int j = 0; j < 10; j++)
                {
                    var ext = extensions[random.Next(extensions.Length)];
                    AddFile(pkg, $"file-{j:D2}{ext}", random.Next(100, 500_000));
                }
            }

            // --- /Users/neo/Projects/big-app/build-output  (5000 flat files) ---
            var buildOutput = EnsureDir(bigApp, "build-output");
            for (int i = 0; i < 5000; i++)
            {
                var ext = extensions[random.Next(extensions.Length)];
                AddFile(buildOutput, $"chunk-{i:D5}{ext}", random.Next(1_000, 2_000_000));
            }

            // --- /var/log/app-logs  (1500 flat log files) ---
            var varDir = EnsureDir(_root, "var");
            var logDir = EnsureDir(varDir, "log");
            var appLogs = EnsureDir(logDir, "app-logs");
            for (int i = 0; i < 1500; i++)
            {
                AddFile(appLogs, $"app-{i:D4}.log", random.Next(500, 10_000_000));
            }

            // --- /Samples (real public-domain sample media when present beside the binary) ---
            var sampleMediaDir = Path.Combine(AppContext.BaseDirectory, "SampleMedia");
            if (System.IO.Directory.Exists(sampleMediaDir))
            {
                var samplesDir = EnsureDir(_root, "Samples");
                foreach (var filePath in System.IO.Directory.GetFiles(sampleMediaDir).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    var name = Path.GetFileName(filePath);
                    var bytes = File.ReadAllBytes(filePath);
                    _cannedByFileName[name] = bytes;
                    var fullPath = $"{samplesDir.FullPath}/{name}";
                    var node = new FileNode
                    {
                        Name = name,
                        FullPath = fullPath,
                        IsDirectory = false,
                        Size = bytes.LongLength,
                        BackingBytes = bytes,
                        LastWriteTime = Timestamp.FromDateTime(File.GetLastWriteTimeUtc(filePath)),
                        Parent = samplesDir,
                    };
                    samplesDir.Children?.Add(node);
                    _nodes[fullPath] = node;
                }
            }
        }

        private void AddEntry(FileNode parent, YamlEntry entry)
        {
            var fullPath = parent.FullPath == "/" ? $"/{entry.Name}" : $"{parent.FullPath}/{entry.Name}";
            var node = new FileNode
            {
                Name = entry.Name,
                FullPath = fullPath,
                IsDirectory = entry.IsDirectory,
                IsExecutable = entry.Executable,
                Size = entry.Size,
                TransferDelayMs = entry.TransferDelayMs,
                LinkTarget = entry.LinkTarget,
                LastWriteTime = Timestamp.FromDateTime(DateTime.UtcNow),
                Parent = parent,
                Children = entry.IsDirectory && entry.LinkTarget is null ? new List<FileNode>() : null
            };
            
            parent.Children?.Add(node);
            _nodes[fullPath] = node;

            if (entry.Children != null)
            {
                foreach (var child in entry.Children)
                {
                    AddEntry(node, child);
                }
            }
        }

        /// <summary>Adds a virtual symbolic link node for testing or mock filesystem setups.</summary>
        public FileNode AddSymlink(string fullPath, string linkTarget, bool isDirectory = false)
        {
            lock (_sync)
            {
                var normalized = TransferPaths.Normalize(fullPath);
                var parentPath = FileSystemPath.GetParentDirectory(normalized) ?? "/";
                var parent = ResolveDirectory(parentPath);
                if (_nodes.TryGetValue(normalized, out var existing))
                {
                    RemoveNode(existing);
                }

                var node = new FileNode
                {
                    Name = TransferPaths.FileName(normalized),
                    FullPath = normalized,
                    IsDirectory = isDirectory,
                    LinkTarget = linkTarget,
                    LastWriteTime = Timestamp.FromDateTime(DateTime.UtcNow),
                    Parent = parent,
                    Children = null,
                };
                parent.Children?.Add(node);
                _nodes[normalized] = node;
                return node;
            }
        }

        public bool TryGetNode(string fullPath, out FileNode? node)
        {
            lock (_sync)
            {
                return _nodes.TryGetValue(TransferPaths.Normalize(fullPath), out node);
            }
        }

        public async Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath)
            => (await GetDirectoryListing(fullPath)).Entries;

        public Task<DirectoryListing> GetDirectoryListing(string fullPath)
        {
            var normalized = TransferPaths.Normalize(fullPath);
            lock (_sync)
            {
                if (_nodes.TryGetValue(normalized, out var node))
                {
                    if (!node.IsDirectory)
                    {
                        throw new IOException($"Path is not a directory: '{fullPath}'.");
                    }

                    var entries = node.Children?.Select(n => n.ToDto()).ToList() ?? [];
                    return Task.FromResult(new DirectoryListing(node.FullPath, node.Parent?.FullPath, entries));
                }
            }

            throw new DirectoryNotFoundException($"Directory does not exist: '{fullPath}'.");
        }

        public Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return GetDirectoryListing(fullPath);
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

            var nameError = FileNameRules.ValidateEntryName(name, isWindows: false);
            if (nameError is not null)
            {
                throw new ArgumentException(nameError, nameof(name));
            }

            var normalizedParent = TransferPaths.Normalize(parentPath);
            lock (_sync)
            {
                if (!_nodes.TryGetValue(normalizedParent, out var parentNode) || !parentNode.IsDirectory)
                {
                    throw new DirectoryNotFoundException($"Parent directory does not exist: '{parentPath}'.");
                }

                var fullPath = parentNode.FullPath == "/" ? $"/{name}" : $"{parentNode.FullPath}/{name}";
                if (_nodes.ContainsKey(fullPath))
                {
                    throw new PathAlreadyExistsException($"An item named '{name}' already exists in '{parentNode.FullPath}'.");
                }

                var created = new FileNode
                {
                    Name = name,
                    FullPath = fullPath,
                    IsDirectory = true,
                    LastWriteTime = Timestamp.FromDateTime(DateTime.UtcNow),
                    Parent = parentNode,
                    Children = new List<FileNode>(),
                };
                parentNode.Children ??= new List<FileNode>();
                parentNode.Children.Add(created);
                Index(created);
                return Task.FromResult(fullPath);
            }
        }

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

            if (FileSystemPath.ContainsParentTraversalSegment(sourceFullPath))
            {
                throw new ArgumentException($"Source path cannot contain '..' segments: '{sourceFullPath}'.", nameof(sourceFullPath));
            }

            var normalizedSource = TransferPaths.Normalize(sourceFullPath);
            if (FileSystemPath.IsRootPath(normalizedSource))
            {
                throw new ArgumentException($"Cannot rename filesystem root '{sourceFullPath}'.", nameof(sourceFullPath));
            }

            var nameError = FileNameRules.ValidateEntryName(newName, isWindows: false);
            if (nameError is not null)
            {
                throw new ArgumentException(nameError, nameof(newName));
            }

            lock (_sync)
            {
                if (!_nodes.TryGetValue(normalizedSource, out var node))
                {
                    throw new FileNotFoundException($"Item not found: '{sourceFullPath}'.", sourceFullPath);
                }

                if (node.Parent is null)
                {
                    throw new ArgumentException($"Cannot rename root '{sourceFullPath}'.", nameof(sourceFullPath));
                }

                if (string.Equals(node.Name, newName, StringComparison.Ordinal))
                {
                    return Task.FromResult(node.FullPath);
                }

                var newFullPath = node.Parent.FullPath == "/"
                    ? $"/{newName}"
                    : $"{node.Parent.FullPath}/{newName}";

                if (_nodes.TryGetValue(newFullPath, out var existing) && !ReferenceEquals(existing, node))
                {
                    throw new PathAlreadyExistsException($"An item named '{newName}' already exists in '{node.Parent.FullPath}'.");
                }

                // Reject exact ordinal sibling collision even if _nodes is case-insensitive.
                if (node.Parent.Children is not null && node.Parent.Children.Any(c =>
                    !ReferenceEquals(c, node) && string.Equals(c.Name, newName, StringComparison.Ordinal)))
                {
                    throw new PathAlreadyExistsException($"An item named '{newName}' already exists in '{node.Parent.FullPath}'.");
                }

                Unindex(node);
                node.Name = newName;
                RewriteNodeFullPaths(node, newFullPath);
                Index(node);
                return Task.FromResult(newFullPath);
            }
        }

        private static void RewriteNodeFullPaths(FileNode node, string newFullPath)
        {
            node.FullPath = newFullPath;
            if (node.Children is null)
            {
                return;
            }

            foreach (var child in node.Children)
            {
                var childPath = newFullPath == "/" ? $"/{child.Name}" : $"{newFullPath}/{child.Name}";
                RewriteNodeFullPaths(child, childPath);
            }
        }

        public Task<TreeSizeSummary> CalculateSize(
            IReadOnlyList<string> fullPaths,
            IProgress<TreeSizeSummary>? progress = null,
            CancellationToken cancellationToken = default)
        {
            return Task.Run(() => CalculateSizeCore(fullPaths, progress, cancellationToken), CancellationToken.None);
        }

        private TreeSizeSummary CalculateSizeCore(
            IReadOnlyList<string> fullPaths,
            IProgress<TreeSizeSummary>? progress,
            CancellationToken cancellationToken)
        {
            var files = 0;
            var directories = 0;
            var bytes = 0L;
            var inaccessible = 0;
            var visited = 0;

            void CountRecursive(FileNode node)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                bool isDirectory;
                long size = 0;
                List<FileNode>? children = null;
                lock (_sync)
                {
                    isDirectory = node.IsDirectory;
                    if (!isDirectory)
                    {
                        size = node.Size;
                    }
                    else if (node.Children is not null)
                    {
                        children = node.Children.ToList();
                    }
                }

                if (!isDirectory)
                {
                    files++;
                    bytes += size;
                }
                else
                {
                    directories++;
                    if (children is not null)
                    {
                        foreach (var child in children)
                        {
                            CountRecursive(child);
                            if (cancellationToken.IsCancellationRequested)
                            {
                                return;
                            }
                        }
                    }
                }

                visited++;
                if (visited % 64 == 0)
                {
                    progress?.Report(new TreeSizeSummary(files, directories, bytes, Completed: false, inaccessible));
                }
            }

            foreach (var target in DeduplicateNormalizedPaths(fullPaths))
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return new TreeSizeSummary(files, directories, bytes, Completed: false, inaccessible);
                }

                FileNode? node;
                lock (_sync)
                {
                    _nodes.TryGetValue(target, out node);
                }

                if (node is null)
                {
                    inaccessible++;
                    continue;
                }

                CountRecursive(node);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return new TreeSizeSummary(files, directories, bytes, Completed: false, inaccessible);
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

                if (FileSystemPath.ContainsParentTraversalSegment(raw))
                {
                    throw new ArgumentException($"Delete path cannot contain '..' segments: '{raw}'.", nameof(request));
                }

                var norm = TransferPaths.Normalize(raw);
                if (FileSystemPath.IsRootPath(norm))
                {
                    throw new ArgumentException($"Refusing to delete filesystem root '{norm}'.", nameof(request));
                }
            }

            return Task.Run(() => DeleteCore(rawPaths, progress, cancellationToken), CancellationToken.None);
        }

        private DeleteResult DeleteCore(
            IReadOnlyList<string> rawPaths,
            IProgress<DeleteProgress>? progress,
            CancellationToken cancellationToken)
        {
            var targets = DeduplicateNormalizedPaths(rawPaths);
            var totalItems = 0;
            lock (_sync)
            {
                foreach (var target in targets)
                {
                    if (_nodes.TryGetValue(target, out var node))
                    {
                        totalItems += CountTotalNodes(node);
                    }
                    else
                    {
                        totalItems += 1;
                    }
                }
            }

            var filesDeleted = 0;
            var directoriesDeleted = 0;
            var bytesDeleted = 0L;
            var itemsDone = 0;
            var cancelled = false;
            var failures = new List<DeleteFailure>();
            var deletedRoots = new List<string>();

            void Report(string currentPath, bool completed)
                => progress?.Report(new DeleteProgress
                {
                    CurrentPath = currentPath,
                    ItemsDone = itemsDone,
                    ItemsTotal = totalItems,
                    Completed = completed,
                });

            bool DeleteNodeBottomUp(FileNode node, string expectedFullPath)
            {
                cancellationToken.ThrowIfCancellationRequested();

                bool isDir;
                List<(FileNode Child, string FullPath)>? children = null;
                lock (_sync)
                {
                    if (!IsNodeLiveAt(node, expectedFullPath))
                    {
                        return false;
                    }

                    isDir = node.IsDirectory;
                    if (isDir && node.Children is not null)
                    {
                        children = node.Children.Select(c => (c, c.FullPath)).ToList();
                    }
                }

                if (isDir && children is not null)
                {
                    var failuresBefore = failures.Count;
                    foreach (var (child, childFullPath) in children)
                    {
                        DeleteNodeBottomUp(child, childFullPath);
                    }

                    if (failures.Count > failuresBefore)
                    {
                        return false;
                    }

                    var removed = false;
                    var notEmpty = false;
                    lock (_sync)
                    {
                        if (IsNodeLiveAt(node, expectedFullPath))
                        {
                            if ((node.Children?.Count ?? 0) > 0)
                            {
                                notEmpty = true;
                            }
                            else
                            {
                                RemoveNode(node);
                                removed = true;
                            }
                        }
                    }

                    if (notEmpty)
                    {
                        failures.Add(new DeleteFailure(expectedFullPath, $"Directory '{expectedFullPath}' is not empty."));
                        return false;
                    }

                    if (!removed)
                    {
                        return false;
                    }

                    directoriesDeleted++;
                }
                else
                {
                    long size = 0;
                    var removed = false;
                    lock (_sync)
                    {
                        if (IsNodeLiveAt(node, expectedFullPath))
                        {
                            size = node.Size;
                            RemoveNode(node);
                            removed = true;
                        }
                    }

                    if (!removed)
                    {
                        return false;
                    }

                    filesDeleted++;
                    bytesDeleted += size;
                }

                itemsDone++;
                Report(expectedFullPath, completed: false);
                return true;
            }

            try
            {
                foreach (var target in targets)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    FileNode? node;
                    lock (_sync)
                    {
                        _nodes.TryGetValue(target, out node);
                    }

                    if (node is null)
                    {
                        failures.Add(new DeleteFailure(target, $"Item not found: '{target}'."));
                        itemsDone++;
                        Report(target, completed: false);
                        continue;
                    }

                    if (DeleteNodeBottomUp(node, target))
                    {
                        deletedRoots.Add(target);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }

            if (!cancelled)
            {
                Report(string.Empty, completed: true);
            }

            return new DeleteResult
            {
                FilesDeleted = filesDeleted,
                DirectoriesDeleted = directoriesDeleted,
                BytesDeleted = bytesDeleted,
                ItemsTotal = totalItems,
                Cancelled = cancelled,
                UsedTrash = false,
                Failures = failures,
                DeletedRootPaths = deletedRoots,
            };
        }

        private static int CountTotalNodes(FileNode node)
        {
            if (!node.IsDirectory || node.Children is null)
            {
                return 1;
            }

            var count = 1;
            foreach (var child in node.Children)
            {
                count += CountTotalNodes(child);
            }

            return count;
        }

        private static List<string> DeduplicateNormalizedPaths(IReadOnlyList<string> rawPaths)
        {
            var normalized = new List<string>(rawPaths.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in rawPaths)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                var norm = TransferPaths.Normalize(raw);
                if (seen.Add(norm))
                {
                    normalized.Add(norm);
                }
            }

            var filtered = new List<string>(normalized.Count);
            foreach (var candidate in normalized)
            {
                var covered = normalized.Any(other =>
                    !string.Equals(other, candidate, StringComparison.OrdinalIgnoreCase)
                    && FileSystemPath.IsSameOrDescendantPath(candidate, other));
                if (!covered)
                {
                    filtered.Add(candidate);
                }
            }

            return filtered;
        }

        /// <summary>
        /// The in-memory equivalent of the local provider's transfer: the same shared plan
        /// decides the destinations and collisions, then the node tree is rewritten. Runs on
        /// a pool thread like the local provider, so a cancellation comes back as a result.
        /// </summary>
        public Task<TransferResult> TransferFiles(
            TransferRequest request,
            IProgress<TransferProgress>? progress = null,
            CancellationToken cancellationToken = default)
            => Task.Run(() => Transfer(request, progress, cancellationToken), CancellationToken.None);

        private sealed class TransferOutcome(IEnumerable<string> skippedPaths)
        {
            public int FilesTransferred { get; set; }
            public int DirectoriesTransferred { get; set; }
            public long BytesTransferred { get; set; }
            public List<string> Skipped { get; } = new(skippedPaths);
            public List<TransferFailure> Failures { get; } = new();

            public TransferResult ToResult(int filesTotal, bool cancelled = false) => new()
            {
                FilesTransferred = FilesTransferred,
                DirectoriesTransferred = DirectoriesTransferred,
                BytesTransferred = BytesTransferred,
                FilesTotal = filesTotal,
                Skipped = Skipped.Count,
                SkippedPaths = Skipped,
                Failures = Failures,
                Cancelled = cancelled,
            };
        }

        private TransferResult Transfer(
            TransferRequest request,
            IProgress<TransferProgress>? progress,
            CancellationToken cancellationToken)
        {
            bool Exists(string path) => _nodes.ContainsKey(path);

            bool IsDestinationDirectory(string path)
                => _nodes.TryGetValue(path, out var node) && node.IsDirectory && !node.IsSymlink;

            bool IsSourceDirectory(string path)
            {
                if (!_nodes.TryGetValue(path, out var node))
                {
                    return false;
                }

                if (!node.IsSymlink)
                {
                    return node.IsDirectory;
                }

                return request.FollowSymlinks
                    && TryResolveSymlinkTarget(node, out var target, out _)
                    && target is { IsDirectory: true };
            }

            TransferPlan plan;
            int filesTotal = 0;
            long bytesTotal = 0L;
            FileNode targetDirectory;
            lock (_sync)
            {
                plan = TransferPlan.Create(
                    request,
                    exists: Exists,
                    isDirectory: IsDestinationDirectory,
                    normalize: TransferPaths.Normalize,
                    isSourceDirectory: IsSourceDirectory);

                var countAncestors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in plan.Items)
                {
                    if (_nodes.TryGetValue(item.Source, out var source))
                    {
                        var (files, bytes) = CountNode(source, request.FollowSymlinks, countAncestors);
                        filesTotal += files;
                        bytesTotal += bytes;
                    }
                }

                targetDirectory = ResolveDirectory(plan.TargetDirectory);
            }

            var reporter = new TransferReporter(progress, filesTotal, bytesTotal);

            // The plan skipped what it could decide up front; a merge into an existing
            // directory can only be decided as the walk finds the entries.
            var outcome = new TransferOutcome(plan.SkippedPaths);
            var activeAncestors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                foreach (var item in plan.Items)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    FileNode? source;
                    FileNode itemTargetDirectory;
                    string itemTargetDirectoryPath;
                    lock (_sync)
                    {
                        if (!IsNodeLiveAt(targetDirectory, plan.TargetDirectory))
                        {
                            outcome.Failures.Add(new TransferFailure(
                                item.Source,
                                item.Destination,
                                $"Destination directory '{plan.TargetDirectory}' no longer exists."));
                            break;
                        }

                        if (!_nodes.TryGetValue(item.Source, out source))
                        {
                            outcome.Failures.Add(new TransferFailure(
                                item.Source,
                                item.Destination,
                                $"Source '{item.Source}' no longer exists."));
                            break;
                        }

                        var itemParentPath = FileSystemPath.GetParentDirectory(item.Destination);
                        try
                        {
                            itemTargetDirectory = string.IsNullOrEmpty(itemParentPath) || TransferPaths.IsSamePath(itemParentPath, plan.TargetDirectory)
                                ? targetDirectory
                                : ResolveDirectory(itemParentPath);
                            itemTargetDirectoryPath = itemTargetDirectory.FullPath;
                        }
                        catch (IOException ex)
                        {
                            outcome.Failures.Add(new TransferFailure(item.Source, item.Destination, ex.Message));
                            break;
                        }
                    }

                    var ok = ApplyNode(
                        source, itemTargetDirectory, itemTargetDirectoryPath, item, request.Kind, request.Collision,
                        request.FollowSymlinks, activeAncestors, Exists, IsDestinationDirectory,
                        outcome, reporter, cancellationToken);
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

            return outcome.ToResult(filesTotal);
        }

        private const int TransferDelaySliceMs = 80;

        private static bool SubtreeHasTransferDelay(FileNode node)
        {
            if (node.TransferDelayMs > 0 && !node.IsSymlink)
            {
                return true;
            }

            if (!node.IsDirectory || node.IsSymlink || node.Children is null)
            {
                return false;
            }

            foreach (var child in node.Children)
            {
                if (SubtreeHasTransferDelay(child))
                {
                    return true;
                }
            }

            return false;
        }

        private static void SimulateTransferDelay(
            string currentPath,
            long totalBytes,
            int delayMs,
            TransferReporter reporter,
            CancellationToken cancellationToken)
        {
            if (delayMs <= 0)
            {
                return;
            }

            var slices = Math.Max(1, (delayMs + TransferDelaySliceMs - 1) / TransferDelaySliceMs);
            var remainingMs = delayMs;
            var bytesReported = 0L;

            for (var i = 0; i < slices; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var remainingSlices = slices - i;
                var sliceMs = remainingSlices == 1
                    ? remainingMs
                    : Math.Min(remainingMs, Math.Max(1, remainingMs / remainingSlices));

                if (cancellationToken.WaitHandle.WaitOne(sliceMs))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                remainingMs -= sliceMs;

                if (totalBytes > 0)
                {
                    var remainingBytes = totalBytes - bytesReported;
                    var delta = remainingSlices == 1
                        ? remainingBytes
                        : remainingBytes / remainingSlices;
                    if (delta > 0)
                    {
                        bytesReported += delta;
                        reporter.ReportBytesProgress(currentPath, delta);
                    }
                }
            }
        }

        private bool ApplyNode(
            FileNode source,
            FileNode targetDirectory,
            string targetDirectoryPath,
            TransferPlanItem resolved,
            TransferKind kind,
            TransferCollisionPolicy policy,
            bool followSymlinks,
            HashSet<string> activeAncestors,
            Func<string, bool> exists,
            Func<string, bool> isDestinationDirectory,
            TransferOutcome outcome,
            TransferReporter reporter,
            CancellationToken cancellationToken)
        {
            var sourceFullPath = resolved.Source;
            var destinationPath = resolved.Destination;
            var overwrite = resolved.Overwrite;

            bool sourceIsSymlink;
            bool sourceIsDirectory;
            long sourceSize;
            int sourceDelayMs;
            bool sourceIsExecutable;
            byte[]? sourceBackingBytes;
            lock (_sync)
            {
                if (!IsNodeLiveAt(targetDirectory, targetDirectoryPath))
                {
                    outcome.Failures.Add(new TransferFailure(
                        sourceFullPath,
                        destinationPath,
                        $"Destination directory '{targetDirectoryPath}' no longer exists."));
                    return false;
                }

                if (!IsNodeLiveAt(source, sourceFullPath))
                {
                    outcome.Failures.Add(new TransferFailure(
                        sourceFullPath,
                        destinationPath,
                        $"Source '{sourceFullPath}' no longer exists."));
                    return false;
                }

                sourceIsSymlink = source.IsSymlink;
                sourceIsDirectory = source.IsDirectory;
                sourceSize = source.Size;
                sourceDelayMs = source.TransferDelayMs;
                sourceIsExecutable = source.IsExecutable;
                sourceBackingBytes = source.BackingBytes;
            }

            if (sourceIsSymlink)
            {
                if (!followSymlinks)
                {
                    lock (_sync)
                    {
                        if (!IsNodeLiveAt(targetDirectory, targetDirectoryPath))
                        {
                            outcome.Failures.Add(new TransferFailure(
                                sourceFullPath,
                                destinationPath,
                                $"Destination directory '{targetDirectoryPath}' no longer exists."));
                            return false;
                        }

                        if (kind == TransferKind.Move && !IsNodeLiveAt(source, sourceFullPath))
                        {
                            outcome.Failures.Add(new TransferFailure(
                                sourceFullPath,
                                destinationPath,
                                $"Source '{sourceFullPath}' no longer exists."));
                            return false;
                        }

                        if (overwrite)
                        {
                            if (_nodes.TryGetValue(destinationPath, out var existing))
                            {
                                if (existing.IsDirectory && !existing.IsSymlink)
                                {
                                    outcome.Failures.Add(new TransferFailure(
                                        sourceFullPath,
                                        destinationPath,
                                        $"Cannot overwrite directory '{destinationPath}' with '{sourceFullPath}'."));
                                    return false;
                                }

                                RemoveNode(existing);
                            }
                        }
                        else if (_nodes.ContainsKey(destinationPath))
                        {
                            outcome.Failures.Add(new TransferFailure(
                                sourceFullPath,
                                destinationPath,
                                $"Destination '{destinationPath}' already exists."));
                            return false;
                        }

                        var linkCopy = new FileNode
                        {
                            Name = TransferPaths.FileName(destinationPath),
                            FullPath = destinationPath,
                            IsDirectory = sourceIsDirectory,
                            IsExecutable = sourceIsExecutable,
                            Size = 0,
                            LinkTarget = source.LinkTarget,
                            LastWriteTime = Timestamp.FromDateTime(DateTime.UtcNow),
                            Parent = targetDirectory,
                            Children = null,
                        };

                        targetDirectory.Children?.Add(linkCopy);
                        _nodes[destinationPath] = linkCopy;

                        if (kind == TransferKind.Move)
                            RemoveNode(source);

                        outcome.FilesTransferred += 1;
                    }

                    reporter.ItemDone(sourceFullPath, 1, 0);
                    return true;
                }

                FileNode? target;
                string targetFullPath;
                string? sourceLinkTarget;
                bool targetIsDirectory;
                long targetSize;
                int targetDelayMs;
                bool targetIsExecutable;
                byte[]? targetBackingBytes;
                lock (_sync)
                {
                    if (!TryResolveSymlinkTarget(source, out target, out var isLoop) || target is null)
                    {
                        var message = isLoop
                            ? $"Cannot follow symbolic link '{sourceFullPath}': symbolic link loop detected."
                            : $"Cannot follow broken symbolic link '{sourceFullPath}': target '{source.LinkTarget}' does not exist.";
                        outcome.Failures.Add(new TransferFailure(sourceFullPath, destinationPath, message));
                        return false;
                    }

                    targetFullPath = target.FullPath;
                    sourceLinkTarget = source.LinkTarget;
                    targetIsDirectory = target.IsDirectory;
                    targetSize = target.Size;
                    targetDelayMs = target.TransferDelayMs;
                    targetIsExecutable = target.IsExecutable;
                    targetBackingBytes = target.BackingBytes;

                    if (targetIsDirectory)
                    {
                        if (!IsNodeLiveAt(targetDirectory, targetDirectoryPath))
                        {
                            outcome.Failures.Add(new TransferFailure(
                                sourceFullPath,
                                destinationPath,
                                $"Destination directory '{targetDirectoryPath}' no longer exists."));
                            return false;
                        }

                        if (!IsNodeLiveAt(source, sourceFullPath))
                        {
                            outcome.Failures.Add(new TransferFailure(
                                sourceFullPath,
                                destinationPath,
                                $"Source '{sourceFullPath}' no longer exists."));
                            return false;
                        }

                        if (activeAncestors.Contains(target.FullPath) ||
                            TransferPaths.IsSamePath(target.FullPath, destinationPath) ||
                            TransferPaths.IsInside(destinationPath, target.FullPath))
                        {
                            outcome.Failures.Add(new TransferFailure(
                                sourceFullPath,
                                destinationPath,
                                $"Cannot follow symbolic link '{sourceFullPath}': directory cycle detected via '{target.FullPath}'."));
                            return false;
                        }
                    }
                }

                if (targetIsDirectory)
                {
                    var dirOk = ApplyNode(
                        target,
                        targetDirectory,
                        targetDirectoryPath,
                        new TransferPlanItem(targetFullPath, destinationPath, overwrite, IsDirectory: true),
                        TransferKind.Copy,
                        policy,
                        followSymlinks: true,
                        activeAncestors,
                        exists,
                        isDestinationDirectory,
                        outcome,
                        reporter,
                        cancellationToken);
                    if (!dirOk)
                    {
                        return false;
                    }

                    if (kind == TransferKind.Move)
                    {
                        lock (_sync)
                        {
                            if (!IsNodeLiveAt(source, sourceFullPath))
                            {
                                outcome.Failures.Add(new TransferFailure(
                                    sourceFullPath,
                                    destinationPath,
                                    $"Source '{sourceFullPath}' no longer exists."));
                                return false;
                            }

                            if (!string.Equals(source.LinkTarget, sourceLinkTarget, StringComparison.Ordinal)
                                || !TryResolveSymlinkTarget(source, out var reResolved, out _)
                                || !ReferenceEquals(reResolved, target))
                            {
                                outcome.Failures.Add(new TransferFailure(
                                    sourceFullPath,
                                    destinationPath,
                                    $"Symbolic link '{sourceFullPath}' changed target during transfer; source link was not removed."));
                                return false;
                            }

                            RemoveNode(source);
                        }
                    }

                    return true;
                }

                SimulateTransferDelay(sourceFullPath, targetSize, targetDelayMs, reporter, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();

                lock (_sync)
                {
                    if (!IsNodeLiveAt(targetDirectory, targetDirectoryPath))
                    {
                        outcome.Failures.Add(new TransferFailure(
                            sourceFullPath,
                            destinationPath,
                            $"Destination directory '{targetDirectoryPath}' no longer exists."));
                        return false;
                    }

                    if (!IsNodeLiveAt(source, sourceFullPath))
                    {
                        outcome.Failures.Add(new TransferFailure(
                            sourceFullPath,
                            destinationPath,
                            $"Source '{sourceFullPath}' no longer exists."));
                        return false;
                    }

                    if (!string.Equals(source.LinkTarget, sourceLinkTarget, StringComparison.Ordinal))
                    {
                        outcome.Failures.Add(new TransferFailure(
                            sourceFullPath,
                            destinationPath,
                            $"Symbolic link '{sourceFullPath}' changed target during transfer."));
                        return false;
                    }

                    if (!IsNodeLiveAt(target, targetFullPath))
                    {
                        outcome.Failures.Add(new TransferFailure(
                            sourceFullPath,
                            destinationPath,
                            $"Symbolic link target '{targetFullPath}' no longer exists."));
                        return false;
                    }

                    if (!TryResolveSymlinkTarget(source, out var reResolved, out _) || !ReferenceEquals(reResolved, target))
                    {
                        outcome.Failures.Add(new TransferFailure(
                            sourceFullPath,
                            destinationPath,
                            $"Symbolic link '{sourceFullPath}' changed target during transfer."));
                        return false;
                    }

                    if (overwrite)
                    {
                        if (_nodes.TryGetValue(destinationPath, out var existingDest))
                        {
                            if (existingDest.IsDirectory && !existingDest.IsSymlink)
                            {
                                outcome.Failures.Add(new TransferFailure(
                                    sourceFullPath,
                                    destinationPath,
                                    $"Cannot overwrite directory '{destinationPath}' with '{sourceFullPath}'."));
                                return false;
                            }

                            RemoveNode(existingDest);
                        }
                    }
                    else if (_nodes.ContainsKey(destinationPath))
                    {
                        outcome.Failures.Add(new TransferFailure(
                            sourceFullPath,
                            destinationPath,
                            $"Destination '{destinationPath}' already exists."));
                        return false;
                    }

                    var derefFile = new FileNode
                    {
                        Name = TransferPaths.FileName(destinationPath),
                        FullPath = destinationPath,
                        IsDirectory = false,
                        IsExecutable = targetIsExecutable,
                        Size = targetSize,
                        TransferDelayMs = targetDelayMs,
                        BackingBytes = targetBackingBytes,
                        LastWriteTime = Timestamp.FromDateTime(DateTime.UtcNow),
                        Parent = targetDirectory,
                        Children = null,
                    };

                    targetDirectory.Children?.Add(derefFile);
                    _nodes[destinationPath] = derefFile;

                    if (kind == TransferKind.Move)
                        RemoveNode(source);

                    outcome.FilesTransferred += 1;
                    outcome.BytesTransferred += targetSize;
                }

                reporter.ItemDone(sourceFullPath, 1, targetSize);
                return true;
            }

            if (!sourceIsDirectory)
            {
                SimulateTransferDelay(sourceFullPath, sourceSize, sourceDelayMs, reporter, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();

                lock (_sync)
                {
                    if (!IsNodeLiveAt(targetDirectory, targetDirectoryPath))
                    {
                        outcome.Failures.Add(new TransferFailure(
                            sourceFullPath,
                            destinationPath,
                            $"Destination directory '{targetDirectoryPath}' no longer exists."));
                        return false;
                    }

                    if (!IsNodeLiveAt(source, sourceFullPath))
                    {
                        outcome.Failures.Add(new TransferFailure(
                            sourceFullPath,
                            destinationPath,
                            $"Source '{sourceFullPath}' no longer exists."));
                        return false;
                    }

                    if (overwrite)
                    {
                        if (_nodes.TryGetValue(destinationPath, out var existing))
                        {
                            if (existing.IsDirectory && !existing.IsSymlink)
                            {
                                outcome.Failures.Add(new TransferFailure(
                                    sourceFullPath,
                                    destinationPath,
                                    $"Cannot overwrite directory '{destinationPath}' with '{sourceFullPath}'."));
                                return false;
                            }

                            RemoveNode(existing);
                        }
                    }
                    else if (_nodes.ContainsKey(destinationPath))
                    {
                        outcome.Failures.Add(new TransferFailure(
                            sourceFullPath,
                            destinationPath,
                            $"Destination '{destinationPath}' already exists."));
                        return false;
                    }

                    var copy = new FileNode
                    {
                        Name = TransferPaths.FileName(destinationPath),
                        FullPath = destinationPath,
                        IsDirectory = false,
                        IsExecutable = sourceIsExecutable,
                        Size = sourceSize,
                        TransferDelayMs = sourceDelayMs,
                        BackingBytes = sourceBackingBytes,
                        LastWriteTime = Timestamp.FromDateTime(DateTime.UtcNow),
                        Parent = targetDirectory,
                        Children = null,
                    };

                    targetDirectory.Children?.Add(copy);
                    _nodes[destinationPath] = copy;

                    if (kind == TransferKind.Move)
                        RemoveNode(source);

                    outcome.FilesTransferred += 1;
                    outcome.BytesTransferred += sourceSize;
                }

                reporter.ItemDone(sourceFullPath, 1, sourceSize);
                return true;
            }

            var fastPathMoved = false;
            var fastPathFiles = 0;
            var fastPathBytes = 0L;
            var fastPathDestination = destinationPath;
            var addedAncestor = false;
            FileNode? destination = null;
            List<(FileNode Node, string FullPath)>? children = null;

            try
            {
                lock (_sync)
                {
                    if (!IsNodeLiveAt(targetDirectory, targetDirectoryPath))
                    {
                        outcome.Failures.Add(new TransferFailure(
                            sourceFullPath,
                            destinationPath,
                            $"Destination directory '{targetDirectoryPath}' no longer exists."));
                        return false;
                    }

                    if (!IsNodeLiveAt(source, sourceFullPath))
                    {
                        outcome.Failures.Add(new TransferFailure(
                            sourceFullPath,
                            destinationPath,
                            $"Source '{sourceFullPath}' no longer exists."));
                        return false;
                    }

                    if (followSymlinks)
                    {
                        if (!activeAncestors.Add(sourceFullPath))
                        {
                            outcome.Failures.Add(new TransferFailure(
                                sourceFullPath,
                                destinationPath,
                                $"Cannot follow symbolic link '{sourceFullPath}': directory cycle detected."));
                            return false;
                        }

                        addedAncestor = true;
                    }

                    if (overwrite && _nodes.TryGetValue(destinationPath, out var existingNonDir) && existingNonDir.IsSymlink)
                    {
                        RemoveNode(existingNonDir);
                    }

                    if (kind == TransferKind.Move && !followSymlinks && !_nodes.ContainsKey(destinationPath) && !SubtreeHasTransferDelay(source))
                    {
                        // The whole subtree moves in one step; count it as done at once.
                        (fastPathFiles, fastPathBytes) = CountNode(source, followSymlinks: false, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

                        Unindex(source);
                        source.Parent?.Children?.Remove(source);
                        source.Parent = targetDirectory;
                        source.Name = TransferPaths.FileName(destinationPath);
                        RewriteNodeFullPaths(source, destinationPath);
                        targetDirectory.Children?.Add(source);
                        Index(source);

                        fastPathDestination = source.FullPath;
                        outcome.FilesTransferred += fastPathFiles;
                        outcome.DirectoriesTransferred += 1;
                        outcome.BytesTransferred += fastPathBytes;
                        fastPathMoved = true;
                    }
                    else
                    {
                        try
                        {
                            destination = ResolveDirectory(destinationPath, targetDirectory);
                        }
                        catch (IOException ex)
                        {
                            outcome.Failures.Add(new TransferFailure(sourceFullPath, destinationPath, ex.Message));
                            return false;
                        }

                        outcome.DirectoriesTransferred += 1;
                        children = (source.Children ?? new List<FileNode>())
                            .Select(c => (c, c.FullPath))
                            .ToList();
                    }
                }

                if (fastPathMoved)
                {
                    reporter.ItemDone(fastPathDestination, fastPathFiles, fastPathBytes);
                    return true;
                }

                foreach (var (child, childFullPath) in children!)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    TransferPlanItem? resolvedChild;
                    lock (_sync)
                    {
                        if (!IsNodeLiveAt(child, childFullPath))
                        {
                            outcome.Failures.Add(new TransferFailure(
                                childFullPath,
                                TransferPaths.Combine(destinationPath, TransferPaths.FileName(childFullPath)),
                                $"Source '{childFullPath}' no longer exists."));
                            return false;
                        }

                        var childIsDir = child.IsSymlink
                            ? (followSymlinks && TryResolveSymlinkTarget(child, out var childTarget, out _) && childTarget is { IsDirectory: true })
                            : child.IsDirectory;

                        var verb = kind == TransferKind.Move ? "move" : "copy";
                        try
                        {
                            resolvedChild = TransferCollisionRules.Resolve(
                                child.FullPath,
                                destinationPath,
                                child.Name,
                                childIsDir,
                                policy,
                                taken: candidate => exists(candidate),
                                isDirectory: isDestinationDirectory,
                                verb: verb);
                        }
                        catch (InvalidOperationException ex)
                        {
                            outcome.Failures.Add(new TransferFailure(
                                childFullPath,
                                TransferPaths.Combine(destinationPath, child.Name),
                                ex.Message));
                            return false;
                        }
                        if (resolvedChild is null)
                        {
                            // Skip: leave what is already there and leave this node where it is.
                            outcome.Skipped.Add(child.FullPath);
                            continue;
                        }
                    }

                    var childOk = ApplyNode(
                        child,
                        destination!,
                        destinationPath,
                        resolvedChild,
                        kind,
                        policy,
                        followSymlinks,
                        activeAncestors,
                        exists,
                        isDestinationDirectory,
                        outcome,
                        reporter,
                        cancellationToken);
                    if (!childOk)
                    {
                        return false;
                    }
                }

                var removedSource = false;
                lock (_sync)
                {
                    if (kind == TransferKind.Move && IsNodeLiveAt(source, sourceFullPath) && (source.Children?.Count ?? 0) == 0)
                    {
                        RemoveNode(source);
                        removedSource = true;
                    }
                }

                if (removedSource)
                {
                    reporter.ItemDone(sourceFullPath, 0, 0);
                }

                return true;
            }
            finally
            {
                if (addedAncestor)
                {
                    activeAncestors.Remove(sourceFullPath);
                }
            }
        }

        private bool IsNodeLiveAt(FileNode node, string expectedPath) =>
            _nodes.TryGetValue(expectedPath, out var current)
            && ReferenceEquals(current, node)
            && string.Equals(node.FullPath, expectedPath, StringComparison.OrdinalIgnoreCase);

        private bool TryResolveSymlinkTarget(FileNode symlink, out FileNode? target, out bool isLoop)
        {
            target = null;
            isLoop = false;

            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var current = symlink;
            for (var hop = 0; hop < 40; hop++)
            {
                if (!current.IsSymlink)
                {
                    target = current;
                    return true;
                }

                if (!visited.Add(current.FullPath))
                {
                    isLoop = true;
                    return false;
                }

                if (string.IsNullOrEmpty(current.LinkTarget))
                {
                    return false;
                }

                var candidatePath = ResolveMockLinkPath(current.Parent?.FullPath ?? "/", current.LinkTarget);
                if (!_nodes.TryGetValue(candidatePath, out var next))
                {
                    return false;
                }

                current = next;
            }

            isLoop = true;
            return false;
        }

        private static string ResolveMockLinkPath(string baseDirectory, string linkTarget)
        {
            var raw = linkTarget.Replace('\\', '/');
            var combined = raw.StartsWith('/')
                ? raw
                : TransferPaths.Combine(baseDirectory, raw);

            var stack = new List<string>();
            foreach (var segment in combined.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (segment == ".")
                {
                    continue;
                }

                if (segment == "..")
                {
                    if (stack.Count > 0)
                    {
                        stack.RemoveAt(stack.Count - 1);
                    }
                    continue;
                }

                stack.Add(segment);
            }

            return "/" + string.Join('/', stack);
        }

        private (int Files, long Bytes) CountNode(FileNode node, bool followSymlinks, HashSet<string> activeAncestors)
        {
            if (node.IsSymlink)
            {
                if (!followSymlinks)
                {
                    return (1, 0);
                }

                if (!TryResolveSymlinkTarget(node, out var target, out _) || target is null)
                {
                    return (1, 0);
                }

                return CountNode(target, followSymlinks: true, activeAncestors);
            }

            if (!node.IsDirectory)
                return (1, node.Size);

            if (followSymlinks && !activeAncestors.Add(node.FullPath))
                return (0, 0);

            try
            {
                var files = 0;
                var bytes = 0L;
                foreach (var child in node.Children ?? new List<FileNode>())
                {
                    var (childFiles, childBytes) = CountNode(child, followSymlinks, activeAncestors);
                    files += childFiles;
                    bytes += childBytes;
                }

                return (files, bytes);
            }
            finally
            {
                if (followSymlinks)
                {
                    activeAncestors.Remove(node.FullPath);
                }
            }
        }

        /// <summary>Finds a directory node, creating the missing directories along <paramref name="path"/>.</summary>
        private FileNode ResolveDirectory(string path, FileNode? parent = null)
        {
            var normalized = TransferPaths.Normalize(path);
            if (_nodes.TryGetValue(normalized, out var existing))
            {
                if (existing.IsDirectory && !existing.IsSymlink)
                    return existing;

                throw new IOException(existing.IsSymlink
                    ? $"Cannot create directory '{normalized}' because a symbolic link already exists with that name."
                    : $"Cannot create directory '{normalized}' because a file already exists with that name.");
            }

            var current = normalized.StartsWith('/') ? _root : (parent ?? _root);
            foreach (var segment in normalized.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                var childPath = TransferPaths.Combine(current.FullPath, segment);
                if (_nodes.TryGetValue(childPath, out var child))
                {
                    if (child.IsDirectory && !child.IsSymlink)
                    {
                        current = child;
                        continue;
                    }

                    throw new IOException(child.IsSymlink
                        ? $"Cannot create directory '{childPath}' because a symbolic link already exists with that name."
                        : $"Cannot create directory '{childPath}' because a file already exists with that name.");
                }

                var created = new FileNode
                {
                    Name = segment,
                    FullPath = childPath,
                    IsDirectory = true,
                    LastWriteTime = Timestamp.FromDateTime(DateTime.UtcNow),
                    Parent = current,
                    Children = new List<FileNode>(),
                };
                current.Children?.Add(created);
                _nodes[childPath] = created;
                current = created;
            }

            return current;
        }

        private void RemoveNode(FileNode node)
        {
            Unindex(node);
            node.Parent?.Children?.Remove(node);
            node.Parent = null;
        }

        private void Unindex(FileNode node)
        {
            _nodes.Remove(node.FullPath);
            foreach (var child in node.Children ?? new List<FileNode>())
            {
                Unindex(child);
            }
        }

        private void Index(FileNode node)
        {
            _nodes[node.FullPath] = node;
            foreach (var child in node.Children ?? new List<FileNode>())
            {
                Index(child);
            }
        }

        public Task<string> GetDefaultPath()
        {
            return Task.FromResult("/");
        }

        public Task<string> GetDefaultPath(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return GetDefaultPath();
        }

        public Task<string> GetHomePath(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                if (_nodes.TryGetValue("/Users/neo", out var neo) && neo.IsDirectory)
                {
                    return Task.FromResult(neo.FullPath);
                }
            }

            return GetDefaultPath(cancellationToken);
        }

        public string GetDefaultPathSync()
        {
            return "/";
        }

        public Task Connect()
        {
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<DriveVolume>> GetDrives()
        {
            return Task.FromResult<IReadOnlyList<DriveVolume>>(
            [
                new DriveVolume("/", "/", "In-Memory", "Fixed", null, null, true),
            ]);
        }

        public Task<IReadOnlyList<DriveVolume>> GetDrives(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return GetDrives();
        }

        public async Task<VolumeSpaceInfo?> GetVolumeSpace(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            var drives = await GetDrives(cancellationToken).ConfigureAwait(false);
            return DriveVolumeMatcher.ResolveVolumeSpaceFromDrives(path, drives);
        }

        public Task<FileRangeResult> ReadFileRange(
            string fullPath,
            long offset,
            int length,
            CancellationToken cancellationToken = default)
        {
            if (offset < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(offset));
            }

            string nodeName;
            long nodeSize;
            byte[]? nodeBackingBytes;
            long mtimeTicks;
            lock (_sync)
            {
                if (!_nodes.TryGetValue(fullPath, out var node) || node.IsDirectory)
                {
                    throw new FileNotFoundException($"Mock file not found: '{fullPath}'", fullPath);
                }

                nodeName = node.Name;
                nodeSize = node.Size;
                nodeBackingBytes = node.BackingBytes;
                mtimeTicks = node.LastWriteTime.ToDateTime().Ticks;
            }

            var clamped = Math.Clamp(length, 1, 1_048_576);
            var effectiveBytes = nodeBackingBytes ?? TryGetCannedSampleBytes(nodeName);
            if (effectiveBytes is { } backing)
            {
                if (offset >= backing.LongLength)
                {
                    return Task.FromResult(new FileRangeResult([], backing.LongLength, Eof: true, mtimeTicks));
                }

                var take = (int)Math.Min(clamped, backing.LongLength - offset);
                var slice = new byte[take];
                Array.Copy(backing, offset, slice, 0, take);
                return Task.FromResult(new FileRangeResult(slice, backing.LongLength, offset + take >= backing.LongLength, mtimeTicks));
            }

            var totalSize = Math.Max(0, nodeSize);
            if (offset >= totalSize)
            {
                return Task.FromResult(new FileRangeResult([], totalSize, Eof: true, mtimeTicks));
            }

            var count = (int)Math.Min(clamped, totalSize - offset);
            var text = System.Text.Encoding.UTF8.GetBytes($"[Mock content for {nodeName}, {totalSize} bytes]\n");
            var buf = new byte[count];
            for (var i = 0; i < count; i++)
            {
                buf[i] = text[(int)((offset + i) % text.Length)];
            }

            return Task.FromResult(new FileRangeResult(buf, totalSize, offset + count >= totalSize, mtimeTicks));
        }

        private byte[]? TryGetCannedSampleBytes(string fileName)
        {
            var ext = Path.GetExtension(fileName);
            if (string.IsNullOrEmpty(ext))
            {
                return null;
            }

            return ext.ToLowerInvariant() switch
            {
                ".png" or ".webp" or ".gif" or ".bmp" or ".ico" =>
                    _cannedByFileName.TryGetValue("sample_diagram.png", out var png) ? png : FallbackPngBytes,
                ".jpg" or ".jpeg" =>
                    _cannedByFileName.TryGetValue("sample_photo.jpg", out var jpg)
                        ? jpg
                        : (_cannedByFileName.TryGetValue("sample_diagram.png", out var pngFallback) ? pngFallback : FallbackPngBytes),
                ".pdf" =>
                    _cannedByFileName.GetValueOrDefault("sample_doc.pdf"),
                ".mp4" or ".mkv" or ".webm" or ".mov" or ".avi" or ".m4v" =>
                    _cannedByFileName.GetValueOrDefault("sample_clip.mp4"),
                ".zip" or ".tar" or ".tgz" or ".nupkg" or ".jar" or ".whl" =>
                    _cannedByFileName.GetValueOrDefault("sample_archive.zip"),
                ".bin" or ".exe" or ".dll" or ".so" or ".dylib" or ".dat" =>
                    _cannedByFileName.GetValueOrDefault("sample_binary.bin"),
                _ => null,
            };
        }

        public Task<SearchCapabilities> GetSearchCapabilities(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(SearchCapabilities.InternalOnlyDefault);
        }

        public async IAsyncEnumerable<SearchFilesBatch> SearchFiles(
            SearchFilesQuery query,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(query);
            cancellationToken.ThrowIfCancellationRequested();

            var roots = ResolveSearchRoots(query.RootPaths, query.FollowSymlinks, cancellationToken);
            var stopwatch = Stopwatch.StartNew();
            using var timeoutCts = query.TimeoutMs > 0
                ? new CancellationTokenSource(query.TimeoutMs)
                : null;
            using var linkedCts = timeoutCts is not null
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token)
                : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var walkCt = linkedCts.Token;

            var filter = InternalFileWalker.CompiledSearchFilter.FromFilesQuery(query, isWindowsHost: false);
            var ignoreMatcher = query.RespectIgnoreFiles ? new GitIgnoreMatcher(caseSensitive: true) : null;
            var visitedDirs = query.FollowSymlinks
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : null;

            long entriesScanned = 0;
            long matchesFound = 0;
            var truncated = false;
            var truncationReason = string.Empty;
            var pending = new List<DomainSearch.SearchFileHit>(64);

            foreach (var match in EnumerateSearchCandidates(
                roots,
                filter,
                ignoreMatcher,
                visitedDirs,
                query.Recursive,
                query.MaxDepth,
                query.FollowSymlinks,
                timeoutCts,
                () => entriesScanned++,
                reason =>
                {
                    if (!truncated)
                    {
                        truncated = true;
                        truncationReason = reason;
                    }
                },
                cancellationToken,
                walkCt))
            {
                if (query.MaxResults > 0 && matchesFound >= query.MaxResults)
                {
                    if (!truncated)
                    {
                        truncated = true;
                        truncationReason = "max_results";
                    }
                    break;
                }

                matchesFound++;
                var (rankScore, matchedIndices) = SearchRanker.Score(
                    match.LogicalFullPath,
                    match.LogicalName,
                    match.EffectiveIsDirectory,
                    filter.PrimaryQuery,
                    filter.NameTermGroups,
                    filter.ActiveDirectoryHint);

                pending.Add(new DomainSearch.SearchFileHit(match.Dto, rankScore, matchedIndices));
                if (pending.Count >= 64)
                {
                    var batch = pending.ToArray();
                    pending.Clear();
                    yield return new SearchFilesBatch(
                        batch,
                        BuildStats(entriesScanned, matchesFound, 0, 0, 0, 0, stopwatch.ElapsedMilliseconds, truncated, truncationReason),
                        IsFinal: false);
                    await Task.Yield();
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (timeoutCts is { IsCancellationRequested: true } && !truncated)
            {
                truncated = true;
                truncationReason = "timeout";
            }

            var finalHits = pending.Count > 0 ? pending.ToArray() : Array.Empty<DomainSearch.SearchFileHit>();
            yield return new SearchFilesBatch(
                finalHits,
                BuildStats(entriesScanned, matchesFound, 0, 0, 0, 0, stopwatch.ElapsedMilliseconds, truncated, truncationReason),
                IsFinal: true);
        }

        public async IAsyncEnumerable<SearchContentBatch> SearchContent(
            SearchContentQuery query,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(query);
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrEmpty(query.Query))
            {
                yield return new SearchContentBatch(
                    Array.Empty<DomainSearch.SearchContentFileResult>(),
                    new DomainSearch.SearchProgressStats(),
                    IsFinal: true);
                yield break;
            }

            if (query.IsRegex)
            {
                var regexError = ValidateContentRegex(query);
                if (regexError is not null)
                {
                    yield return new SearchContentBatch(
                        Array.Empty<DomainSearch.SearchContentFileResult>(),
                        new DomainSearch.SearchProgressStats() with { Warnings = [regexError] },
                        IsFinal: true);
                    yield break;
                }
            }

            var roots = ResolveSearchRoots(query.RootPaths, query.FollowSymlinks, cancellationToken);
            var stopwatch = Stopwatch.StartNew();
            using var timeoutCts = query.TimeoutMs > 0
                ? new CancellationTokenSource(query.TimeoutMs)
                : null;
            using var linkedCts = timeoutCts is not null
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token)
                : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var searchCt = linkedCts.Token;

            var filter = InternalFileWalker.CompiledSearchFilter.FromContentQuery(query, isWindowsHost: false);
            var ignoreMatcher = query.RespectIgnoreFiles ? new GitIgnoreMatcher(caseSensitive: true) : null;
            var visitedDirs = query.FollowSymlinks
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : null;

            long filesStarted = 0;
            long entriesScanned = 0;
            long matchesFound = 0;
            long inaccessibleCount = 0;
            long skippedBinaryCount = 0;
            long skippedLargeFileCount = 0;
            long oversizedLinesSkipped = 0;
            var truncated = false;
            var truncationReason = string.Empty;
            var pending = new List<DomainSearch.SearchContentFileResult>(16);

            foreach (var match in EnumerateSearchCandidates(
                roots,
                filter,
                ignoreMatcher,
                visitedDirs,
                query.Recursive,
                query.MaxDepth,
                query.FollowSymlinks,
                timeoutCts,
                onScanned: null,
                reason =>
                {
                    if (!truncated)
                    {
                        truncated = true;
                        truncationReason = reason;
                    }
                },
                cancellationToken,
                searchCt))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (timeoutCts is { IsCancellationRequested: true })
                {
                    if (!truncated)
                    {
                        truncated = true;
                        truncationReason = "timeout";
                    }
                    break;
                }

                if (match.EffectiveIsDirectory)
                {
                    continue;
                }

                if (match.IsUnresolvedSymlink)
                {
                    inaccessibleCount++;
                    continue;
                }

                if (query.MaxFileSizeBytes > 0 && match.EffectiveSize > query.MaxFileSizeBytes)
                {
                    skippedLargeFileCount++;
                    continue;
                }

                if (query.MaxFiles > 0 && filesStarted >= query.MaxFiles)
                {
                    if (!truncated)
                    {
                        truncated = true;
                        truncationReason = "max_files";
                    }
                    break;
                }

                if (query.MaxTotalMatches > 0 && matchesFound >= query.MaxTotalMatches)
                {
                    if (!truncated)
                    {
                        truncated = true;
                        truncationReason = "max_total_matches";
                    }
                    break;
                }

                filesStarted++;
                entriesScanned++;

                var remainingTotal = query.MaxTotalMatches > 0
                    ? (int)Math.Max(1, query.MaxTotalMatches - matchesFound)
                    : query.MaxTotalMatches;
                var perFileQuery = query.MaxTotalMatches > 0
                    ? query with { MaxTotalMatches = remainingTotal }
                    : query;

                using var stream = OpenNodeReadStream(match.ContentNode);
                var outcome = await _contentSearcher.SearchStreamAsync(
                    stream,
                    match.Dto,
                    perFileQuery,
                    searchCt).ConfigureAwait(false);

                if (outcome.OversizedLinesSkipped > 0)
                {
                    oversizedLinesSkipped += outcome.OversizedLinesSkipped;
                }

                if (outcome.SkippedBinary)
                {
                    skippedBinaryCount++;
                    continue;
                }

                if (outcome.FileResult is not null)
                {
                    matchesFound += outcome.FileResult.TotalMatchesInFile;
                    pending.Add(outcome.FileResult);

                    if (pending.Count >= 16)
                    {
                        var batch = pending.ToArray();
                        pending.Clear();
                        yield return new SearchContentBatch(
                            batch,
                            BuildStats(entriesScanned, matchesFound, inaccessibleCount, skippedBinaryCount, skippedLargeFileCount, oversizedLinesSkipped, stopwatch.ElapsedMilliseconds, truncated, truncationReason),
                            IsFinal: false);
                    }

                    if (query.MaxTotalMatches > 0 && matchesFound >= query.MaxTotalMatches)
                    {
                        if (!truncated)
                        {
                            truncated = true;
                            truncationReason = "max_total_matches";
                        }
                        break;
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (timeoutCts is { IsCancellationRequested: true } && !truncated)
            {
                truncated = true;
                truncationReason = "timeout";
            }

            var finalFiles = pending.Count > 0 ? pending.ToArray() : Array.Empty<DomainSearch.SearchContentFileResult>();
            yield return new SearchContentBatch(
                finalFiles,
                BuildStats(entriesScanned, matchesFound, inaccessibleCount, skippedBinaryCount, skippedLargeFileCount, oversizedLinesSkipped, stopwatch.ElapsedMilliseconds, truncated, truncationReason),
                IsFinal: true);
        }

        private List<FileNode> ResolveSearchRoots(
            IReadOnlyList<string> rawRootPaths,
            bool followSymlinks,
            CancellationToken cancellationToken)
        {
            var roots = new List<FileNode>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (rawRootPaths.Count == 0)
            {
                roots.Add(_root);
                return roots;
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
                    throw new DirectoryNotFoundException($"Path '{raw}' is only supported on Windows hosts.");
                }

                var normalized = TransferPaths.Normalize(raw);
                FileNode effective;
                lock (_sync)
                {
                    if (!_nodes.TryGetValue(normalized, out var node))
                    {
                        throw new DirectoryNotFoundException($"Search root directory does not exist: '{raw}'.");
                    }

                    effective = node;
                    if (node.IsSymlink)
                    {
                        if (!followSymlinks
                            || !TryResolveSymlinkTarget(node, out var target, out var isLoop)
                            || isLoop
                            || target is null
                            || !target.IsDirectory)
                        {
                            throw new DirectoryNotFoundException($"Search root directory does not exist: '{raw}'.");
                        }

                        effective = target;
                    }
                    else if (!node.IsDirectory)
                    {
                        throw new DirectoryNotFoundException($"Search root directory does not exist: '{raw}'.");
                    }
                }

                if (seen.Add(effective.FullPath))
                {
                    roots.Add(effective);
                }
            }

            return roots;
        }

        private IEnumerable<InMemoryCandidateMatch> EnumerateSearchCandidates(
            List<FileNode> roots,
            InternalFileWalker.CompiledSearchFilter filter,
            GitIgnoreMatcher? ignoreMatcher,
            HashSet<string>? visitedDirs,
            bool recursive,
            int maxDepth,
            bool followSymlinks,
            CancellationTokenSource? timeoutCts,
            Action? onScanned,
            Action<string> onTruncated,
            CancellationToken outerCt,
            CancellationToken walkCt)
        {
            var queue = new Queue<(string SearchRoot, FileNode DirNode, string LogicalDirPath, int Depth, GitIgnoreMatcher.GitIgnoreScope? Scope)>();

            foreach (var root in roots)
            {
                GitIgnoreMatcher.GitIgnoreScope? scope;
                lock (_sync)
                {
                    visitedDirs?.Add(root.FullPath);
                    scope = EnterInMemoryIgnoreScope(ignoreMatcher, root, root.FullPath, parentScope: null);
                }
                queue.Enqueue((root.FullPath, root, root.FullPath, 0, scope));
            }

            while (queue.Count > 0)
            {
                outerCt.ThrowIfCancellationRequested();
                if (walkCt.IsCancellationRequested)
                {
                    if (timeoutCts is { IsCancellationRequested: true })
                    {
                        onTruncated("timeout");
                    }
                    yield break;
                }

                var (searchRoot, dirNode, logicalDirPath, depth, scope) = queue.Dequeue();
                List<FileNode>? children;
                lock (_sync)
                {
                    if (depth > 0 && ignoreMatcher is not null)
                    {
                        scope = EnterInMemoryIgnoreScope(ignoreMatcher, dirNode, logicalDirPath, scope);
                    }

                    children = dirNode.Children is { Count: > 0 } list ? list.ToList() : null;
                }

                var entryDepth = depth + 1;
                var canDescend = recursive && (maxDepth <= 0 || entryDepth < maxDepth);
                if (children is null)
                {
                    continue;
                }

                foreach (var child in children)
                {
                    outerCt.ThrowIfCancellationRequested();
                    if (walkCt.IsCancellationRequested)
                    {
                        if (timeoutCts is { IsCancellationRequested: true })
                        {
                            onTruncated("timeout");
                        }
                        yield break;
                    }

                    onScanned?.Invoke();

                    if (!filter.IncludeHidden && InternalFileWalker.IsHiddenEntry(child.Name, FileAttributes.Normal))
                    {
                        continue;
                    }

                    FileNode effectiveNode;
                    bool isReparse;
                    var isUnresolvedSymlink = false;
                    lock (_sync)
                    {
                        isReparse = child.IsSymlink;
                        if (isReparse && !followSymlinks && !filter.ExplicitlyIncludesSymlinks)
                        {
                            continue;
                        }

                        effectiveNode = child;
                        if (isReparse && followSymlinks)
                        {
                            if (TryResolveSymlinkTarget(child, out var resolvedTarget, out var isLoop)
                                && !isLoop
                                && resolvedTarget is not null)
                            {
                                effectiveNode = resolvedTarget;
                            }
                            else
                            {
                                isUnresolvedSymlink = true;
                            }
                        }
                    }

                    var logicalChildPath = logicalDirPath == "/" ? $"/{child.Name}" : $"{logicalDirPath}/{child.Name}";
                    var relPath = InternalFileWalker.ComputeRelativePath(searchRoot, logicalChildPath);

                    if (ignoreMatcher is not null && scope is not null
                        && ignoreMatcher.IsSingleEntryIgnored(scope, logicalChildPath, effectiveNode.IsDirectory))
                    {
                        continue;
                    }

                    if (filter.IsExcludedPath(relPath, child.Name, logicalChildPath))
                    {
                        continue;
                    }

                    if (effectiveNode.IsDirectory && canDescend && filter.CanDescendIntoPath(relPath))
                    {
                        if (!isReparse)
                        {
                            queue.Enqueue((searchRoot, effectiveNode, logicalChildPath, entryDepth, scope));
                        }
                        else if (followSymlinks && !isUnresolvedSymlink && visitedDirs is not null && visitedDirs.Add(effectiveNode.FullPath))
                        {
                            queue.Enqueue((searchRoot, effectiveNode, logicalChildPath, entryDepth, scope));
                        }
                    }

                    var effectiveSize = effectiveNode.IsDirectory
                        ? 0L
                        : (effectiveNode.BackingBytes?.LongLength ?? effectiveNode.Size);
                    var mtimeTicks = effectiveNode.LastWriteTime.ToDateTime().ToUniversalTime().Ticks;
                    var candidate = new InternalFileWalker.CandidateEntry(
                        child.Name,
                        logicalChildPath,
                        effectiveNode.IsDirectory,
                        isReparse ? FileAttributes.ReparsePoint : FileAttributes.Normal,
                        effectiveSize,
                        mtimeTicks,
                        IsExecutable: effectiveNode.IsExecutable);

                    if (!filter.MatchesEntry(in candidate, relPath, isReparse))
                    {
                        continue;
                    }

                    var dto = BuildSearchDto(child, effectiveNode, logicalChildPath, effectiveSize);
                    yield return new InMemoryCandidateMatch(
                        dto,
                        effectiveNode,
                        logicalChildPath,
                        child.Name,
                        effectiveNode.IsDirectory,
                        effectiveSize,
                        isUnresolvedSymlink);
                }
            }
        }

        private static FileOrDirectory BuildSearchDto(
            FileNode rawNode,
            FileNode effectiveNode,
            string logicalFullPath,
            long effectiveSize)
        {
            var dto = new FileOrDirectory
            {
                Name = rawNode.Name,
                FullPath = logicalFullPath,
                LastWriteTime = effectiveNode.LastWriteTime,
            };
            if (effectiveNode.IsDirectory)
            {
                dto.Directory = new CrabCommander.Directory();
            }
            else
            {
                dto.File = new PlainFile
                {
                    SizeBytes = effectiveSize,
                    IsExecutable = effectiveNode.IsExecutable,
                };
            }

            return dto;
        }

        private static GitIgnoreMatcher.GitIgnoreScope? EnterInMemoryIgnoreScope(
            GitIgnoreMatcher? matcher,
            FileNode dirNode,
            string logicalDirPath,
            GitIgnoreMatcher.GitIgnoreScope? parentScope)
        {
            if (matcher is null || dirNode.Children is null || dirNode.Children.Count == 0)
            {
                return parentScope;
            }

            var scope = parentScope;
            foreach (var ignoreName in new[] { ".gitignore", ".ignore" })
            {
                var ignoreNode = dirNode.Children.FirstOrDefault(c =>
                    !c.IsDirectory && !c.IsSymlink && string.Equals(c.Name, ignoreName, StringComparison.Ordinal));
                if (ignoreNode?.BackingBytes is { Length: > 0 } bytes)
                {
                    var text = Encoding.UTF8.GetString(bytes);
                    var lines = text.Split('\n');
                    scope = matcher.AddRules(logicalDirPath, lines, scope);
                }
            }

            return scope;
        }

        private Stream OpenNodeReadStream(FileNode node)
        {
            var effectiveBytes = node.BackingBytes ?? TryGetCannedSampleBytes(node.Name);
            if (effectiveBytes is { } backing)
            {
                return new MemoryStream(backing, writable: false);
            }

            var totalSize = Math.Max(0L, node.Size);
            if (totalSize == 0)
            {
                return new MemoryStream(Array.Empty<byte>(), writable: false);
            }

            var pattern = Encoding.UTF8.GetBytes($"[Mock content for {node.Name}, {totalSize} bytes]\n");
            return new MockContentStream(pattern, totalSize);
        }

        private static string? ValidateContentRegex(SearchContentQuery query)
        {
            try
            {
                var ignoreCase = query.CaseSensitivity switch
                {
                    CaseSensitivityMode.Insensitive => true,
                    CaseSensitivityMode.Sensitive => false,
                    _ => !query.Query.Any(char.IsUpper),
                };
                var options = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;
                if (ignoreCase)
                {
                    options |= RegexOptions.IgnoreCase;
                }

                _ = new Regex(query.Query, options, TimeSpan.FromMilliseconds(250));
                return null;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                return $"Invalid regular expression: {ex.Message}";
            }
        }

        private static DomainSearch.SearchProgressStats BuildStats(
            long entriesScanned,
            long matchesFound,
            long inaccessibleCount,
            long skippedBinaryCount,
            long skippedLargeFileCount,
            long oversizedLinesSkipped,
            long elapsedMs,
            bool truncated,
            string truncationReason)
            => new(
                EntriesScanned: entriesScanned,
                MatchesFound: matchesFound,
                InaccessibleCount: inaccessibleCount,
                SkippedBinaryCount: skippedBinaryCount,
                SkippedLargeFileCount: skippedLargeFileCount,
                OversizedLinesSkipped: oversizedLinesSkipped,
                ElapsedMs: elapsedMs,
                EngineUsed: "internal",
                FallbackReason: string.Empty,
                Truncated: truncated,
                TruncationReason: truncationReason,
                Warnings: Array.Empty<string>());

        private readonly record struct InMemoryCandidateMatch(
            FileOrDirectory Dto,
            FileNode ContentNode,
            string LogicalFullPath,
            string LogicalName,
            bool EffectiveIsDirectory,
            long EffectiveSize,
            bool IsUnresolvedSymlink);

        private sealed class MockContentStream(byte[] pattern, long length) : Stream
        {
            private long _position;

            public override bool CanRead => true;
            public override bool CanSeek => true;
            public override bool CanWrite => false;
            public override long Length => length;
            public override long Position
            {
                get => _position;
                set => _position = Math.Clamp(value, 0L, length);
            }

            public override int Read(byte[] buffer, int offset, int count)
                => Read(buffer.AsSpan(offset, count));

            public override int Read(Span<byte> buffer)
            {
                if (_position >= length || buffer.Length == 0 || pattern.Length == 0)
                {
                    return 0;
                }

                var toRead = (int)Math.Min(buffer.Length, length - _position);
                for (var i = 0; i < toRead; i++)
                {
                    buffer[i] = pattern[(int)((_position + i) % pattern.Length)];
                }

                _position += toRead;
                return toRead;
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return ValueTask.FromResult(Read(buffer.Span));
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Task.FromResult(Read(buffer, offset, count));
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                var target = origin switch
                {
                    SeekOrigin.Begin => offset,
                    SeekOrigin.Current => _position + offset,
                    SeekOrigin.End => length + offset,
                    _ => throw new ArgumentOutOfRangeException(nameof(origin)),
                };
                if (target < 0)
                {
                    throw new IOException("Attempted to seek before the beginning of the stream.");
                }

                _position = Math.Min(target, length);
                return _position;
            }

            public override void Flush() { }
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
