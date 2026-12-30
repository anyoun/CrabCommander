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
using System.Threading;
using System.Threading.Tasks;
using CrabCommander.Common;
using Xunit;

// The generated protocol types live in the CrabCommander namespace and include a Directory
// message, which shadows System.IO.Directory, so the class is spelled out here.

namespace CrabCommander.Tests;

/// <summary>
/// Transfer coverage for the local provider: the batch plan, the collision policies, directory
/// copies (empty directories included), moves, the rejections, cancellation, and progress.
/// </summary>
public class FileProviderTests : IDisposable
{
    private readonly string _root;
    private readonly LocalFileProvider _provider = new();

    public FileProviderTests()
    {
        _root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        System.IO.Directory.CreateDirectory(_root);
    }

    private string Dir(string name)
    {
        var path = Path.Combine(_root, name);
        System.IO.Directory.CreateDirectory(path);
        return path;
    }

    private string WriteFile(string directory, string name, string content)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, content);
        return path;
    }

    private Task<TransferResult> Transfer(
        IEnumerable<string> sources,
        string target,
        TransferKind kind = TransferKind.Copy,
        TransferCollisionPolicy collision = TransferCollisionPolicy.Skip,
        IProgress<TransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => _provider.TransferFiles(
            new TransferRequest
            {
                SourcePaths = sources.ToList(),
                TargetDirectory = target,
                Kind = kind,
                Collision = collision,
            },
            progress,
            cancellationToken);

    [Fact]
    public async Task CopyBatch_CopiesEveryFileAndReportsTheTotals()
    {
        var source = Dir("source");
        var target = Dir("target");
        var first = WriteFile(source, "one.txt", "Hello Crab 1!");
        var second = WriteFile(source, "two.txt", "Hello Crab 2!");

        var result = await Transfer(new[] { first, second }, target);

        Assert.Equal(2, result.FilesTransferred);
        Assert.Equal(2, result.FilesTotal);
        Assert.Equal(26, result.BytesTransferred);
        Assert.Equal(0, result.DirectoriesTransferred);
        Assert.Equal(0, result.Skipped);
        Assert.False(result.Cancelled);
        Assert.Equal("Hello Crab 1!", await File.ReadAllTextAsync(Path.Combine(target, "one.txt")));
        Assert.Equal("Hello Crab 2!", await File.ReadAllTextAsync(Path.Combine(target, "two.txt")));
    }

    [Fact]
    public async Task CopyDirectory_CopiesTheTreeAndKeepsEmptyDirectories()
    {
        var source = Dir("source");
        var target = Dir("target");
        WriteFile(source, "top.txt", "top");
        var nested = Dir(Path.Combine("source", "nested"));
        WriteFile(nested, "deep.txt", "deep!!");
        Dir(Path.Combine("source", "empty"));

        var result = await Transfer(new[] { source }, target);

        Assert.Equal(2, result.FilesTransferred);
        Assert.Equal(3, result.DirectoriesTransferred);
        Assert.Equal(9, result.BytesTransferred);
        var copied = Path.Combine(target, "source");
        Assert.Equal("top", await File.ReadAllTextAsync(Path.Combine(copied, "top.txt")));
        Assert.Equal("deep!!", await File.ReadAllTextAsync(Path.Combine(copied, "nested", "deep.txt")));
        Assert.True(System.IO.Directory.Exists(Path.Combine(copied, "empty")));
    }

    [Fact]
    public async Task CopyExistingFile_WithTheSkipPolicy_LeavesTheDestinationAlone()
    {
        var source = Dir("source");
        var target = Dir("target");
        var incoming = WriteFile(source, "report.txt", "new");
        var existing = WriteFile(target, "report.txt", "old");

        var result = await Transfer(new[] { incoming }, target);

        Assert.Equal(0, result.FilesTransferred);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(new[] { incoming }, result.SkippedPaths);
        Assert.True(result.IsNoOp);
        Assert.Equal("old", await File.ReadAllTextAsync(existing));
    }

    [Fact]
    public async Task CopyExistingFile_WithTheOverwritePolicy_ReplacesTheDestination()
    {
        var source = Dir("source");
        var target = Dir("target");
        var incoming = WriteFile(source, "report.txt", "new");
        var existing = WriteFile(target, "report.txt", "old");

        var result = await Transfer(new[] { incoming }, target, collision: TransferCollisionPolicy.Overwrite);

        Assert.Equal(1, result.FilesTransferred);
        Assert.Equal(0, result.Skipped);
        Assert.Equal("new", await File.ReadAllTextAsync(existing));
    }

    [Fact]
    public async Task CopyExistingFile_WithTheRenamePolicy_KeepsBothCopies()
    {
        var source = Dir("source");
        var target = Dir("target");
        var incoming = WriteFile(source, "report.txt", "new");
        var existing = WriteFile(target, "report.txt", "old");

        var result = await Transfer(new[] { incoming }, target, collision: TransferCollisionPolicy.Rename);

        Assert.Equal(1, result.FilesTransferred);
        Assert.Equal(0, result.Skipped);
        Assert.Equal("old", await File.ReadAllTextAsync(existing));
        Assert.Equal("new", await File.ReadAllTextAsync(Path.Combine(target, "report (1).txt")));
    }

    [Fact]
    public async Task CopyBatch_WithTwoSourcesOfTheSameName_RenamesTheSecond()
    {
        var first = Dir("first");
        var second = Dir("second");
        var target = Dir("target");
        var incoming = WriteFile(first, "report.txt", "first");
        var other = WriteFile(second, "report.txt", "second");

        var result = await Transfer(new[] { incoming, other }, target, collision: TransferCollisionPolicy.Rename);

        Assert.Equal(2, result.FilesTransferred);
        Assert.Equal(0, result.Skipped);
        Assert.Equal("first", await File.ReadAllTextAsync(Path.Combine(target, "report.txt")));
        Assert.Equal("second", await File.ReadAllTextAsync(Path.Combine(target, "report (1).txt")));
    }

    [Fact]
    public void Plan_WithoutADestination_Throws()
    {
        var failure = Assert.Throws<InvalidOperationException>(() => TransferPlan.Create(
            new TransferRequest { SourcePaths = new[] { "/somewhere/file.txt" }, TargetDirectory = "  " },
            exists: _ => true,
            isDirectory: _ => false));

        Assert.Contains("no destination directory", failure.Message);
    }

    [Fact]
    public async Task Copy_MissingSource_Throws()
    {
        var target = Dir("target");
        var missing = Path.Combine(_root, "gone.txt");

        var failure = await Assert.ThrowsAsync<FileNotFoundException>(() => Transfer(new[] { missing }, target));

        Assert.Contains("no longer exists", failure.Message);
    }

    [Fact]
    public async Task Copy_DirectoryOntoItself_Throws()
    {
        var source = Dir("source");
        WriteFile(source, "one.txt", "one");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Transfer(new[] { source }, source));

        Assert.Contains("onto itself", failure.Message);
    }

    [Fact]
    public async Task Copy_DirectoryIntoItself_Throws()
    {
        var source = Dir("source");
        WriteFile(source, "one.txt", "one");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Transfer(new[] { source }, Path.Combine(source, "inside")));

        Assert.Contains("into itself", failure.Message);
    }

    [Fact]
    public async Task MoveFile_LeavesTheDestinationAndRemovesTheSource()
    {
        var source = Dir("source");
        var target = Dir("target");
        var file = WriteFile(source, "one.txt", "one!");

        var result = await Transfer(new[] { file }, target, TransferKind.Move);

        Assert.Equal(1, result.FilesTransferred);
        Assert.False(File.Exists(file));
        Assert.Equal("one!", await File.ReadAllTextAsync(Path.Combine(target, "one.txt")));
    }

    [Fact]
    public async Task MoveFile_AcrossDirectories_ReportsTheMoveAndTheZeroFolders()
    {
        var first = Dir("first");
        var second = Dir("second");
        var file = WriteFile(first, "one.txt", "one!");

        var result = await Transfer(new[] { file }, second, TransferKind.Move);

        Assert.Equal(1, result.FilesTransferred);
        Assert.Equal(0, result.DirectoriesTransferred);
        Assert.Equal(4, result.BytesTransferred);
        Assert.Empty(System.IO.Directory.GetFileSystemEntries(first));
    }

    [Fact]
    public async Task MoveDirectory_MovesTheWholeTreeInOneGo()
    {
        var source = Dir("source");
        var target = Dir("target");
        var nested = Dir(Path.Combine("source", "nested"));
        WriteFile(nested, "deep.txt", "deep!");

        var result = await Transfer(new[] { source }, target, TransferKind.Move);

        Assert.Equal(1, result.FilesTransferred);
        Assert.Equal(1, result.DirectoriesTransferred);
        Assert.False(System.IO.Directory.Exists(source));
        Assert.Equal("deep!", await File.ReadAllTextAsync(Path.Combine(target, "source", "nested", "deep.txt")));
    }

    [Fact]
    public async Task MoveDirectory_MergingIntoAnExistingDestination_LeavesNoEmptySource()
    {
        var source = Dir("source");
        var target = Dir("target");
        WriteFile(source, "incoming.txt", "incoming");
        var occupied = Dir(Path.Combine("target", "source"));
        WriteFile(occupied, "already-there.txt", "already");

        var result = await Transfer(new[] { source }, target, TransferKind.Move);

        Assert.Equal(1, result.FilesTransferred);
        Assert.False(System.IO.Directory.Exists(source));
        Assert.Equal("incoming", await File.ReadAllTextAsync(Path.Combine(occupied, "incoming.txt")));
        Assert.Equal("already", await File.ReadAllTextAsync(Path.Combine(occupied, "already-there.txt")));
    }

    [Fact]
    public async Task MoveFile_MergingIntoAnExistingDirectory_RenamesTheIncomingFile()
    {
        var source = Dir("source");
        var target = Dir("target");
        var incoming = WriteFile(source, "report.txt", "new");
        WriteFile(target, "report.txt", "old");

        var result = await Transfer(new[] { incoming }, target, TransferKind.Move, TransferCollisionPolicy.Rename);

        Assert.Equal(1, result.FilesTransferred);
        Assert.False(File.Exists(incoming));
        Assert.Equal("old", await File.ReadAllTextAsync(Path.Combine(target, "report.txt")));
        Assert.Equal("new", await File.ReadAllTextAsync(Path.Combine(target, "report (1).txt")));
    }

    [Fact]
    public async Task CancelledTransfer_ReportsWhatItHadDoneInsteadOfThrowing()
    {
        var source = Dir("source");
        var target = Dir("target");
        var file = WriteFile(source, "one.txt", "one");
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var result = await Transfer(new[] { file }, target, cancellationToken: cancellation.Token);

        Assert.True(result.Cancelled);
        Assert.Equal(0, result.FilesTransferred);
        Assert.Equal(1, result.FilesTotal);
        Assert.False(File.Exists(Path.Combine(target, "one.txt")));
    }

    [Fact]
    public async Task Progress_CountsUpMonotonicallyAndEndsCompleted()
    {
        var source = Dir("source");
        var target = Dir("target");
        var collector = new ProgressCollector();

        var result = await Transfer(
            new[] { WriteFile(source, "one.txt", "one"), WriteFile(source, "two.txt", "two") },
            target,
            progress: collector);

        Assert.Equal(2, result.FilesTransferred);
        Assert.NotEmpty(collector.Reports);
        Assert.True(collector.Reports[^1].Completed);
        Assert.Equal(2, collector.Reports[^1].FilesDone);
        Assert.All(collector.Reports, report =>
        {
            Assert.Equal(2, report.FilesTotal);
            Assert.InRange(report.FilesDone, 0, report.FilesTotal);
        });
        Assert.Equal(collector.Reports.Select(r => r.FilesDone).OrderBy(done => done), collector.Reports.Select(r => r.FilesDone));
    }

    /// <summary>
    /// Collects synchronously, on the transferring thread, so a report can never arrive after the
    /// call it belongs to has returned.
    /// </summary>
    private sealed class ProgressCollector : IProgress<TransferProgress>
    {
        private readonly Action<TransferProgress>? _onReport;

        public ProgressCollector(Action<TransferProgress>? onReport = null) => _onReport = onReport;

        public List<TransferProgress> Reports { get; } = new();

        public void Report(TransferProgress value)
        {
            Reports.Add(value);
            _onReport?.Invoke(value);
        }
    }

    [Fact]
    public async Task MoveFile_WithSkipPolicy_LeavesTargetAndPreservesSource()
    {
        var source = Dir("source");
        var target = Dir("target");
        var incoming = WriteFile(source, "report.txt", "new");
        var existing = WriteFile(target, "report.txt", "old");

        var result = await Transfer(new[] { incoming }, target, TransferKind.Move, TransferCollisionPolicy.Skip);

        Assert.Equal(0, result.FilesTransferred);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(new[] { incoming }, result.SkippedPaths);
        Assert.True(File.Exists(incoming));
        Assert.Equal("old", await File.ReadAllTextAsync(existing));
    }

    [Fact]
    public async Task MoveFile_WithOverwritePolicy_ReplacesTargetAndRemovesSource()
    {
        var source = Dir("source");
        var target = Dir("target");
        var incoming = WriteFile(source, "report.txt", "new");
        var existing = WriteFile(target, "report.txt", "old");

        var result = await Transfer(new[] { incoming }, target, TransferKind.Move, TransferCollisionPolicy.Overwrite);

        Assert.Equal(1, result.FilesTransferred);
        Assert.Equal(0, result.Skipped);
        Assert.False(File.Exists(incoming));
        Assert.Equal("new", await File.ReadAllTextAsync(existing));
    }

    [Fact]
    public async Task MoveDirectory_WithSkipPolicy_PreservesConflictingFilesAndLeavesNonEmptySource()
    {
        var source = Dir("source");
        var target = Dir("target");
        var conflict = WriteFile(source, "conflict.txt", "incoming-conflict");
        var unique = WriteFile(source, "unique.txt", "incoming-unique");
        var occupied = Dir(Path.Combine("target", "source"));
        var existing = WriteFile(occupied, "conflict.txt", "already-there");

        var result = await Transfer(new[] { source }, target, TransferKind.Move, TransferCollisionPolicy.Skip);

        Assert.Equal(1, result.FilesTransferred);
        Assert.Equal(1, result.Skipped);
        Assert.Contains(conflict, result.SkippedPaths);
        Assert.True(File.Exists(conflict));
        Assert.True(System.IO.Directory.Exists(source));
        Assert.False(File.Exists(unique));
        Assert.Equal("already-there", await File.ReadAllTextAsync(existing));
        Assert.Equal("incoming-unique", await File.ReadAllTextAsync(Path.Combine(occupied, "unique.txt")));
    }

    [Fact]
    public async Task Transfer_CancelledMidOperation_PreservesStateAndReportsPartialTotals()
    {
        var source = Dir("source");
        var target = Dir("target");
        var f1 = WriteFile(source, "one.txt", "1");
        var f2 = WriteFile(source, "two.txt", "2");
        var f3 = WriteFile(source, "three.txt", "3");

        using var cts = new CancellationTokenSource();
        var collector = new ProgressCollector(report =>
        {
            if (report.FilesDone == 1)
            {
                cts.Cancel();
            }
        });

        var result = await Transfer(new[] { f1, f2, f3 }, target, progress: collector, cancellationToken: cts.Token);

        Assert.True(result.Cancelled);
        Assert.Equal(1, result.FilesTransferred);
        Assert.Equal(3, result.FilesTotal);
        Assert.True(File.Exists(Path.Combine(target, "one.txt")));
        Assert.False(File.Exists(Path.Combine(target, "three.txt")));
    }

    [Fact]
    public async Task CopyDirectory_WithOverwritePolicy_ReplacesNestedConflictingFiles()
    {
        var source = Dir("source");
        var target = Dir("target");
        var nestedSource = Dir(Path.Combine("source", "nested"));
        WriteFile(nestedSource, "file.txt", "new");
        var nestedTarget = Dir(Path.Combine("target", "source", "nested"));
        var existing = WriteFile(nestedTarget, "file.txt", "old");

        var result = await Transfer(new[] { source }, target, collision: TransferCollisionPolicy.Overwrite);

        Assert.Equal(1, result.FilesTransferred);
        Assert.Equal(0, result.Skipped);
        Assert.Equal("new", await File.ReadAllTextAsync(existing));
    }

    [Fact]
    public async Task CopyDirectory_WithRenamePolicy_RenamesNestedCollisions()
    {
        var source = Dir("source");
        var target = Dir("target");
        WriteFile(source, "file.txt", "new");
        var occupied = Dir(Path.Combine("target", "source"));
        var existing = WriteFile(occupied, "file.txt", "old");

        var result = await Transfer(new[] { source }, target, collision: TransferCollisionPolicy.Rename);

        Assert.Equal(1, result.FilesTransferred);
        Assert.Equal(0, result.Skipped);
        Assert.Equal("old", await File.ReadAllTextAsync(existing));
        Assert.Equal("new", await File.ReadAllTextAsync(Path.Combine(occupied, "file (1).txt")));
    }

    [Fact]
    public async Task CopyFile_OntoExistingDirectory_WithOverwrite_ThrowsInvalidOperation()
    {
        var source = Dir("source");
        var target = Dir("target");
        var file = WriteFile(source, "clash", "content");
        Dir(Path.Combine("target", "clash"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Transfer(new[] { file }, target, collision: TransferCollisionPolicy.Overwrite));

        Assert.Contains("is a directory", ex.Message);
    }

    [Fact]
    public async Task CopyFile_WithRenamePolicy_AdvancesPastExistingNumberedDuplicates()
    {
        var source = Dir("source");
        var target = Dir("target");
        var incoming = WriteFile(source, "report.txt", "v3");
        WriteFile(target, "report.txt", "v1");
        WriteFile(target, "report (1).txt", "v2");

        var result = await Transfer(new[] { incoming }, target, collision: TransferCollisionPolicy.Rename);

        Assert.Equal(1, result.FilesTransferred);
        Assert.Equal(0, result.Skipped);
        Assert.Equal("v3", await File.ReadAllTextAsync(Path.Combine(target, "report (2).txt")));
    }

    [Fact]
    public async Task CopyFile_IntoSameDirectory_WithRenamePolicy_CreatesDuplicate()
    {
        var source = Dir("source");
        var file = WriteFile(source, "photo.jpg", "image");

        var result = await Transfer(new[] { file }, source, collision: TransferCollisionPolicy.Rename);

        Assert.Equal(1, result.FilesTransferred);
        Assert.Equal(0, result.Skipped);
        Assert.Equal("image", await File.ReadAllTextAsync(Path.Combine(source, "photo (1).jpg")));
    }

    [Fact]
    public async Task Transfer_NonExistentTargetDirectory_CreatesDirectoryHierarchy()
    {
        var source = Dir("source");
        var file = WriteFile(source, "test.txt", "hello");
        var target = Path.Combine(_root, "nested", "target", "dir");

        var result = await Transfer(new[] { file }, target);

        Assert.Equal(1, result.FilesTransferred);
        Assert.True(System.IO.Directory.Exists(target));
        Assert.Equal("hello", await File.ReadAllTextAsync(Path.Combine(target, "test.txt")));
    }

    [Fact]
    public async Task Transfer_EmptySourceBatch_ReturnsNoOp()
    {
        var target = Dir("target");

        var result = await Transfer(Array.Empty<string>(), target);

        Assert.True(result.IsNoOp);
        Assert.Equal(0, result.FilesTransferred);
        Assert.Equal(0, result.FilesTotal);
    }

    [Fact]
    public async Task Transfer_SourceBatchWithWhitespaceEntries_IgnoresWhitespaceAndCopiesValid()
    {
        var source = Dir("source");
        var target = Dir("target");
        var file = WriteFile(source, "valid.txt", "valid");

        var result = await Transfer(new[] { "", "   ", file }, target);

        Assert.Equal(1, result.FilesTransferred);
        Assert.Equal("valid", await File.ReadAllTextAsync(Path.Combine(target, "valid.txt")));
    }

    [Fact]
    public async Task Transfer_ZeroByteFile_ReportsZeroBytesAndTransfersFile()
    {
        var source = Dir("source");
        var target = Dir("target");
        var empty = WriteFile(source, "empty.txt", "");

        var result = await Transfer(new[] { empty }, target);

        Assert.Equal(1, result.FilesTransferred);
        Assert.Equal(0, result.BytesTransferred);
        Assert.True(File.Exists(Path.Combine(target, "empty.txt")));
    }

    [Fact]
    public async Task Move_DirectoryOntoItself_And_IntoItself_Throws()
    {
        var source = Dir("source");
        WriteFile(source, "one.txt", "one");

        var ontoSelf = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Transfer(new[] { source }, source, TransferKind.Move));
        Assert.Contains("onto itself", ontoSelf.Message);

        var intoSelf = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Transfer(new[] { source }, Path.Combine(source, "sub"), TransferKind.Move));
        Assert.Contains("into itself", intoSelf.Message);
    }

    [Fact]
    public async Task Copy_FileIntoSameDirectory_WithOverwrite_Throws()
    {
        var source = Dir("source");
        var file = WriteFile(source, "one.txt", "one");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Transfer(new[] { file }, source, TransferKind.Copy, TransferCollisionPolicy.Overwrite));

        Assert.Contains("onto itself", failure.Message);
        Assert.Equal("one", await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task Move_FileIntoSameDirectory_WithOverwrite_Throws()
    {
        var source = Dir("source");
        var file = WriteFile(source, "one.txt", "one");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Transfer(new[] { file }, source, TransferKind.Move, TransferCollisionPolicy.Overwrite));

        Assert.Contains("onto itself", failure.Message);
        Assert.Equal("one", await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task Copy_FileIntoSameDirectory_WithRename_CreatesUniqueCopy()
    {
        var source = Dir("source");
        var file = WriteFile(source, "one.txt", "one");

        var result = await Transfer(new[] { file }, source, TransferKind.Copy, TransferCollisionPolicy.Rename);

        Assert.Equal(1, result.FilesTransferred);
        Assert.Equal("one", await File.ReadAllTextAsync(file));
        Assert.Equal("one", await File.ReadAllTextAsync(Path.Combine(source, "one (1).txt")));
    }

    [Fact]
    public async Task Copy_FileIntoSameDirectory_WithSkip_SkipsFile()
    {
        var source = Dir("source");
        var file = WriteFile(source, "one.txt", "one");

        var result = await Transfer(new[] { file }, source, TransferKind.Copy, TransferCollisionPolicy.Skip);

        Assert.Equal(0, result.FilesTransferred);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(new[] { file }, result.SkippedPaths);
    }

    [Fact]
    public async Task Copy_DirectoryIntoSameParent_WithOverwrite_Throws()
    {
        var parent = Dir("parent");
        var source = Dir(Path.Combine("parent", "folder"));
        WriteFile(source, "one.txt", "one");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Transfer(new[] { source }, parent, TransferKind.Copy, TransferCollisionPolicy.Overwrite));

        Assert.Contains("onto itself", failure.Message);
        Assert.Equal("one", await File.ReadAllTextAsync(Path.Combine(source, "one.txt")));
    }

    [Fact]
    public async Task Copy_DirectoryIntoSameParent_WithRename_CreatesUniqueCopy()
    {
        var parent = Dir("parent");
        var source = Dir(Path.Combine("parent", "folder"));
        WriteFile(source, "one.txt", "one");

        var result = await Transfer(new[] { source }, parent, TransferKind.Copy, TransferCollisionPolicy.Rename);

        Assert.Equal(1, result.FilesTransferred);
        Assert.Equal("one", await File.ReadAllTextAsync(Path.Combine(parent, "folder (1)", "one.txt")));
    }

    [Fact]
    public void Plan_SourceWithoutFileName_Throws()
    {
        var failure = Assert.Throws<InvalidOperationException>(() => TransferPlan.Create(
            new TransferRequest { SourcePaths = new[] { "/" }, TargetDirectory = "/target" },
            exists: _ => true,
            isDirectory: _ => false));

        Assert.Contains("has no file name", failure.Message);
    }

    [Fact]
    public async Task Progress_DuringDirectoryTransfer_EmitsAccuratePathsAndBytes()
    {
        var source = Dir("source");
        var target = Dir("target");
        WriteFile(source, "a.txt", "123");
        WriteFile(source, "b.txt", "4567");
        var collector = new ProgressCollector();

        var result = await Transfer(new[] { source }, target, progress: collector);

        Assert.Equal(2, result.FilesTransferred);
        Assert.NotEmpty(collector.Reports);
        Assert.True(collector.Reports[^1].Completed);
        Assert.Equal(2, collector.Reports[^1].FilesDone);
        Assert.Equal(7, collector.Reports[^1].BytesDone);
    }

    [Fact]
    public async Task Progress_DuringFastPathMove_EmitsSubtreeTotals()
    {
        var source = Dir("source");
        var target = Dir("target");
        WriteFile(source, "a.txt", "123");
        WriteFile(source, "b.txt", "4567");
        var collector = new ProgressCollector();

        var result = await Transfer(new[] { source }, target, TransferKind.Move, progress: collector);

        Assert.Equal(2, result.FilesTransferred);
        Assert.NotEmpty(collector.Reports);
        Assert.True(collector.Reports[^1].Completed);
        Assert.Equal(2, collector.Reports[^1].FilesDone);
        Assert.Equal(7, collector.Reports[^1].BytesDone);
    }

    [Fact]
    public async Task CopyThatFailsOnAnItem_StopsThereNamesItAndKeepsWhatGotThrough()
    {
        // The second item cannot land: the destination already holds a *file* named like the
        // incoming folder, so creating that folder fails on a real IO error with the first file
        // already copied. Case 6 is about the user being told which item it was and how far the
        // batch got, instead of only that "the copy failed".
        var source = Dir("source");
        var target = Dir("target");
        WriteFile(source, "one.txt", "one");
        var folder = Dir(Path.Combine("source", "two.txt"));
        WriteFile(folder, "deep.txt", "deep");
        var occupied = WriteFile(target, "two.txt", "in the way");

        var result = await Transfer(
            new[] { Path.Combine(source, "one.txt"), folder },
            target,
            collision: TransferCollisionPolicy.Overwrite);

        Assert.True(result.Failed);
        Assert.Equal(1, result.FilesTransferred);
        Assert.Equal(2, result.FilesTotal);

        var failure = Assert.Single(result.Failures);
        Assert.Equal(folder, failure.Source);
        Assert.Equal(Path.Combine(target, "two.txt"), failure.Destination);
        Assert.False(string.IsNullOrWhiteSpace(failure.Message));

        // What the batch got through stays, and the item that stopped it is left as it was.
        Assert.Equal("one", await File.ReadAllTextAsync(Path.Combine(target, "one.txt")));
        Assert.Equal("in the way", await File.ReadAllTextAsync(occupied));
    }

    [Fact]
    public async Task Copy_DirectoryFailingOnNestedFile_ReportsExactFailingFileAndPriorProgress()
    {
        var source = Dir("source");
        var folder = Dir(Path.Combine("source", "folder"));
        WriteFile(folder, "01-ok.txt", "ok");
        var nestedSource = Dir(Path.Combine("source", "folder", "sub"));
        var blockedFile = WriteFile(nestedSource, "02-blocked.txt", "blocked");

        var target = Dir("target");
        Dir(Path.Combine("target", "folder", "sub", "02-blocked.txt"));

        var result = await Transfer(
            new[] { folder },
            target,
            collision: TransferCollisionPolicy.Overwrite);

        Assert.True(result.Failed);
        Assert.Equal(1, result.FilesTransferred);
        Assert.Equal(2, result.DirectoriesTransferred);
        Assert.Equal("ok".Length, result.BytesTransferred);
        Assert.Equal(2, result.FilesTotal);

        var failure = Assert.Single(result.Failures);
        Assert.Equal(blockedFile, failure.Source);
        Assert.Equal(Path.Combine(target, "folder", "sub", "02-blocked.txt"), failure.Destination);
        Assert.False(string.IsNullOrWhiteSpace(failure.Message));
        Assert.Equal("ok", await File.ReadAllTextAsync(Path.Combine(target, "folder", "01-ok.txt")));
    }

    [Fact]
    public async Task CopyThatRunsToTheEnd_ReportsNoFailure()
    {
        var source = Dir("source");
        var target = Dir("target");

        var result = await Transfer(new[] { WriteFile(source, "one.txt", "one") }, target);

        Assert.False(result.Failed);
        Assert.Empty(result.Failures);
    }

    public void Dispose()
    {
        if (System.IO.Directory.Exists(_root))
        {
            System.IO.Directory.Delete(_root, true);
        }
    }
}
