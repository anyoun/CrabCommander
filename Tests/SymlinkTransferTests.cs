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
using System.Reactive.Disposables;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using CrabCommander.Common;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Server;
using CrabCommander.UI.Models;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// Coverage for symlink transfers: preserving symlinks/junctions by default in Copy/Move, optional
/// FollowSymlinks dereferencing with cycle detection and broken-link error reporting,
/// InMemoryFileProvider parity, gRPC wire propagation, and UI/ViewModel wiring.
/// </summary>
[Collection(HeadlessAvaloniaCollection.Name)]
public class SymlinkTransferTests : IDisposable
{
    private readonly HeadlessAvaloniaFixture _avalonia;
    private readonly string _root;
    private readonly LocalFileProvider _provider = new();

    public SymlinkTransferTests(HeadlessAvaloniaFixture avalonia)
    {
        _avalonia = avalonia;
        _root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        System.IO.Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (System.IO.Directory.Exists(_root))
            {
                System.IO.Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
        }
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

    [SymlinkFact]
    public async Task LocalCopy_DefaultPreservesFileAndDirectorySymlinks_WithoutDereferencing()
    {
        var external = Dir("external");
        var externalFile = WriteFile(external, "real.txt", "secret-content");
        var externalDir = Dir(Path.Combine("external", "folder"));
        WriteFile(externalDir, "nested.txt", "nested-content");

        var source = Dir("source");
        var target = Dir("target");
        var fileLink = Path.Combine(source, "link-file.txt");
        var dirLink = Path.Combine(source, "link-dir");
        File.CreateSymbolicLink(fileLink, externalFile);
        System.IO.Directory.CreateSymbolicLink(dirLink, externalDir);

        var result = await _provider.TransferFiles(new TransferRequest
        {
            SourcePaths = [fileLink, dirLink],
            TargetDirectory = target,
            Kind = TransferKind.Copy,
            Collision = TransferCollisionPolicy.Skip,
        });

        Assert.False(result.Failed);
        Assert.Equal(2, result.FilesTransferred);
        Assert.Equal(0, result.DirectoriesTransferred);

        var copiedFileLink = Path.Combine(target, "link-file.txt");
        var copiedDirLink = Path.Combine(target, "link-dir");
        Assert.Equal(externalFile, new FileInfo(copiedFileLink).LinkTarget);
        Assert.Equal(externalDir, new DirectoryInfo(copiedDirLink).LinkTarget);
        Assert.True(OsTrash.IsReparsePointOrSymlink(copiedFileLink));
        Assert.True(OsTrash.IsReparsePointOrSymlink(copiedDirLink));
    }

    [SymlinkFact]
    public async Task LocalCopy_DefaultPreservesBrokenSymlinks_AndListingDoesNotThrow()
    {
        var source = Dir("source");
        var target = Dir("target");
        var missingTarget = Path.Combine(_root, "does-not-exist.txt");
        var brokenLink = Path.Combine(source, "broken.txt");
        File.CreateSymbolicLink(brokenLink, missingTarget);

        var result = await _provider.TransferFiles(new TransferRequest
        {
            SourcePaths = [brokenLink],
            TargetDirectory = target,
            Kind = TransferKind.Copy,
        });

        Assert.False(result.Failed);
        Assert.Equal(1, result.FilesTransferred);

        var copiedBroken = Path.Combine(target, "broken.txt");
        Assert.True(OsTrash.EntryExistsOrIsSymlink(copiedBroken));
        Assert.Equal(missingTarget, new FileInfo(copiedBroken).LinkTarget);

        var listing = await _provider.GetDirectoryListing(target);
        var entry = Assert.Single(listing.Entries);
        Assert.Equal("broken.txt", entry.Name);
        Assert.True(entry.File.SizeBytes >= 0);
    }

    [SymlinkFact]
    public async Task LocalCopy_DefaultPreservesCyclicSymlinkInsideDirectory_WithoutHanging()
    {
        var source = Dir("source");
        var target = Dir("target");
        WriteFile(source, "hello.txt", "hello");
        var loopLink = Path.Combine(source, "back-to-source");
        System.IO.Directory.CreateSymbolicLink(loopLink, source);

        var result = await _provider.TransferFiles(new TransferRequest
        {
            SourcePaths = [source],
            TargetDirectory = target,
            Kind = TransferKind.Copy,
        });

        Assert.False(result.Failed);
        Assert.Equal(2, result.FilesTransferred);
        Assert.Equal(1, result.DirectoriesTransferred);
        var copiedLoop = Path.Combine(target, "source", "back-to-source");
        Assert.True(OsTrash.IsReparsePointOrSymlink(copiedLoop));
        Assert.Equal(source, new DirectoryInfo(copiedLoop).LinkTarget);
    }

    [Fact]
    public async Task LocalCopy_DestinationDirectorySymlink_NeverMergesIntoTarget()
    {
        var victimTarget = Dir("victim-target");
        WriteFile(victimTarget, "keep.txt", "untouched");

        var source = Dir("source");
        var incomingSubdir = Dir(Path.Combine("source", "sub"));
        WriteFile(incomingSubdir, "payload.txt", "payload");

        var target = Dir("target");
        var destDirLink = Path.Combine(target, "sub");
        SymlinkTestHelper.CreateDirectorySymlinkOrJunction(destDirLink, victimTarget);

        // Skip leaves the symlink untouched and does not traverse into victim-target.
        var skipResult = await _provider.TransferFiles(new TransferRequest
        {
            SourcePaths = [incomingSubdir],
            TargetDirectory = target,
            Kind = TransferKind.Copy,
            Collision = TransferCollisionPolicy.Skip,
        });
        Assert.Equal(1, skipResult.Skipped);
        Assert.False(File.Exists(Path.Combine(victimTarget, "payload.txt")));

        // Overwrite replaces the link itself with a real directory; victim-target stays intact.
        var overwriteResult = await _provider.TransferFiles(new TransferRequest
        {
            SourcePaths = [incomingSubdir],
            TargetDirectory = target,
            Kind = TransferKind.Copy,
            Collision = TransferCollisionPolicy.Overwrite,
        });
        Assert.False(overwriteResult.Failed);
        Assert.False(OsTrash.IsReparsePointOrSymlink(destDirLink));
        Assert.True(File.Exists(Path.Combine(destDirLink, "payload.txt")));
        Assert.False(File.Exists(Path.Combine(victimTarget, "payload.txt")));
        Assert.True(File.Exists(Path.Combine(victimTarget, "keep.txt")));
    }

    [SymlinkFact]
    public async Task LocalCopy_FollowSymlinks_DereferencesFileDirectoryAndDiamondLinks()
    {
        var external = Dir("external");
        var sharedFile = WriteFile(external, "shared.txt", "12345");
        var externalDir = Dir(Path.Combine("external", "tree"));
        WriteFile(externalDir, "leaf.txt", "leaf!");

        var source = Dir("source");
        var target = Dir("target");
        File.CreateSymbolicLink(Path.Combine(source, "link1.txt"), sharedFile);
        File.CreateSymbolicLink(Path.Combine(source, "link2.txt"), sharedFile);
        System.IO.Directory.CreateSymbolicLink(Path.Combine(source, "tree-link"), externalDir);

        var result = await _provider.TransferFiles(new TransferRequest
        {
            SourcePaths = [source],
            TargetDirectory = target,
            Kind = TransferKind.Copy,
            FollowSymlinks = true,
        });

        Assert.False(result.Failed);
        Assert.Equal(3, result.FilesTransferred);
        Assert.Equal(15, result.BytesTransferred);

        var copiedDir = Path.Combine(target, "source");
        Assert.False(OsTrash.IsReparsePointOrSymlink(Path.Combine(copiedDir, "link1.txt")));
        Assert.False(OsTrash.IsReparsePointOrSymlink(Path.Combine(copiedDir, "link2.txt")));
        Assert.False(OsTrash.IsReparsePointOrSymlink(Path.Combine(copiedDir, "tree-link")));
        Assert.Equal("12345", await File.ReadAllTextAsync(Path.Combine(copiedDir, "link1.txt")));
        Assert.Equal("12345", await File.ReadAllTextAsync(Path.Combine(copiedDir, "link2.txt")));
        Assert.Equal("leaf!", await File.ReadAllTextAsync(Path.Combine(copiedDir, "tree-link", "leaf.txt")));
    }

    [SymlinkFact]
    public async Task LocalCopy_FollowSymlinks_DetectsDirectoryCyclesAndSymlinkLoops()
    {
        var source = Dir("source");
        var target = Dir("target");
        var sub = Dir(Path.Combine("source", "sub"));
        var cycleLink = Path.Combine(sub, "up");
        System.IO.Directory.CreateSymbolicLink(cycleLink, source);

        var cycleResult = await _provider.TransferFiles(new TransferRequest
        {
            SourcePaths = [source],
            TargetDirectory = target,
            Kind = TransferKind.Copy,
            FollowSymlinks = true,
        });

        Assert.True(cycleResult.Failed);
        var cycleFailure = Assert.Single(cycleResult.Failures);
        Assert.Contains("cycle", cycleFailure.Message, StringComparison.OrdinalIgnoreCase);

        var loopA = Path.Combine(_root, "loop-a");
        var loopB = Path.Combine(_root, "loop-b");
        File.CreateSymbolicLink(loopA, loopB);
        File.CreateSymbolicLink(loopB, loopA);

        var loopResult = await _provider.TransferFiles(new TransferRequest
        {
            SourcePaths = [loopA],
            TargetDirectory = target,
            Kind = TransferKind.Copy,
            FollowSymlinks = true,
        });

        Assert.True(loopResult.Failed);
        var loopFailure = Assert.Single(loopResult.Failures);
        Assert.Contains("loop", loopFailure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SymlinkFact]
    public async Task LocalCopy_FollowSymlinks_BrokenSymlinkReportsExplicitFailure()
    {
        var source = Dir("source");
        var target = Dir("target");
        var broken = Path.Combine(source, "broken.txt");
        File.CreateSymbolicLink(broken, Path.Combine(_root, "missing.txt"));

        var result = await _provider.TransferFiles(new TransferRequest
        {
            SourcePaths = [broken],
            TargetDirectory = target,
            Kind = TransferKind.Copy,
            FollowSymlinks = true,
        });

        Assert.True(result.Failed);
        var failure = Assert.Single(result.Failures);
        Assert.Equal(broken, failure.Source);
        Assert.Contains("broken symbolic link", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(OsTrash.EntryExistsOrIsSymlink(Path.Combine(target, "broken.txt")));
    }

    [SymlinkFact]
    public async Task LocalMove_FollowSymlinks_DereferencesIntoDestinationAndLeavesExternalTargetsIntact()
    {
        var external = Dir("external");
        var externalFile = WriteFile(external, "ext.txt", "ext-data");
        var externalDir = Dir(Path.Combine("external", "extdir"));
        var externalNested = WriteFile(externalDir, "inside.txt", "inside-data");

        var source = Dir("source");
        var target = Dir("target");
        var fileLink = Path.Combine(source, "f.txt");
        var dirLink = Path.Combine(source, "d");
        File.CreateSymbolicLink(fileLink, externalFile);
        System.IO.Directory.CreateSymbolicLink(dirLink, externalDir);

        var result = await _provider.TransferFiles(new TransferRequest
        {
            SourcePaths = [fileLink, dirLink],
            TargetDirectory = target,
            Kind = TransferKind.Move,
            FollowSymlinks = true,
        });

        Assert.False(result.Failed);
        Assert.False(OsTrash.EntryExistsOrIsSymlink(fileLink));
        Assert.False(OsTrash.EntryExistsOrIsSymlink(dirLink));

        // External link targets must remain intact on disk.
        Assert.True(File.Exists(externalFile));
        Assert.True(File.Exists(externalNested));
        Assert.Equal("ext-data", await File.ReadAllTextAsync(Path.Combine(target, "f.txt")));
        Assert.Equal("inside-data", await File.ReadAllTextAsync(Path.Combine(target, "d", "inside.txt")));
        Assert.False(OsTrash.IsReparsePointOrSymlink(Path.Combine(target, "d")));
    }

    [Fact]
    public void FormatSymlinkCreationError_WindowsPrivilegeError_IncludesActionableGuidance()
    {
        var privilegeEx = new IOException("A required privilege is not held by the client.")
        {
            HResult = unchecked((int)0x80070522),
        };

        var message = SymlinkUtility.FormatSymlinkCreationError(privilegeEx, isWindows: true);
        Assert.Contains("Developer Mode", message);
        Assert.Contains("Follow symlinks", message);

        var unixMessage = SymlinkUtility.FormatSymlinkCreationError(privilegeEx, isWindows: false);
        Assert.Equal("A required privilege is not held by the client.", unixMessage);
    }

    [Fact]
    public async Task InMemoryProvider_PreserveVsFollowSymlinks_HandlesLinksCyclesAndBrokenLinks()
    {
        var fs = new InMemoryFileProvider(yamlFilePath: Path.Combine(_root, "nonexistent.yaml"));
        await fs.CreateDirectory("/", "ext");
        await fs.CreateDirectory("/ext", "sub");
        await fs.CreateDirectory("/", "src");
        await fs.CreateDirectory("/", "dstPreserve");
        await fs.CreateDirectory("/", "dstFollow");
        await fs.CreateDirectory("/", "dstBroken");
        await fs.CreateDirectory("/", "dstLoop");

        // Add symlinks in /src.
        fs.AddSymlink("/src/link-to-sub", "/ext/sub", isDirectory: true);
        fs.AddSymlink("/src/broken", "/ext/missing.txt", isDirectory: false);
        fs.AddSymlink("/src/loop-a", "/src/loop-b", isDirectory: false);
        fs.AddSymlink("/src/loop-b", "/src/loop-a", isDirectory: false);

        var preserved = await fs.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/src/link-to-sub", "/src/broken"],
            TargetDirectory = "/dstPreserve",
            Kind = TransferKind.Copy,
            FollowSymlinks = false,
        });
        Assert.False(preserved.Failed);
        Assert.Equal(2, preserved.FilesTransferred);
        Assert.True(fs.TryGetNode("/dstPreserve/link-to-sub", out var copiedLink) && copiedLink!.IsSymlink);
        Assert.Equal("/ext/sub", copiedLink.LinkTarget);
        Assert.True(fs.TryGetNode("/dstPreserve/broken", out var copiedBroken) && copiedBroken!.IsSymlink);

        var followed = await fs.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/src/link-to-sub"],
            TargetDirectory = "/dstFollow",
            Kind = TransferKind.Move,
            FollowSymlinks = true,
        });
        Assert.False(followed.Failed);
        Assert.False(fs.TryGetNode("/src/link-to-sub", out _));
        Assert.True(fs.TryGetNode("/ext/sub", out _));
        Assert.True(fs.TryGetNode("/dstFollow/link-to-sub", out var realDir) && realDir!.IsDirectory && !realDir.IsSymlink);

        var brokenResult = await fs.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/src/broken"],
            TargetDirectory = "/dstBroken",
            Kind = TransferKind.Copy,
            FollowSymlinks = true,
        });
        Assert.True(brokenResult.Failed);
        Assert.Contains("broken symbolic link", brokenResult.Failures[0].Message, StringComparison.OrdinalIgnoreCase);

        var loopResult = await fs.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/src/loop-a"],
            TargetDirectory = "/dstLoop",
            Kind = TransferKind.Copy,
            FollowSymlinks = true,
        });
        Assert.True(loopResult.Failed);
        Assert.Contains("loop", loopResult.Failures[0].Message, StringComparison.OrdinalIgnoreCase);
    }

    [SymlinkServerHostFact(Timeout = 90000)]
    public async Task GrpcTransfer_PropagatesFollowSymlinksFlagOverWire()
    {
        using var server = ServerHandle.CreateTcpServer(0);
        await server.WaitForReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        var port = Assert.IsType<int>(server.BoundTcpPort);
        var address = new UriBuilder("https", "127.0.0.1", port).Uri;
        using var channel = ChannelHelper.CreateRemoteChannel(address, server.Certificates);
        using var client = new FileGrpcClient(channel);
        await client.Connect();

        var external = Dir("grpc-ext");
        var extFile = WriteFile(external, "data.txt", "wire-payload");
        var source = Dir("grpc-src");
        var link = Path.Combine(source, "link.txt");
        File.CreateSymbolicLink(link, extFile);

        var preserveTarget = Dir("grpc-preserve");
        var preserveResult = await client.TransferFiles(new TransferRequest
        {
            SourcePaths = [link],
            TargetDirectory = preserveTarget,
            Kind = TransferKind.Copy,
            FollowSymlinks = false,
        });
        Assert.False(preserveResult.Failed);
        Assert.True(OsTrash.IsReparsePointOrSymlink(Path.Combine(preserveTarget, "link.txt")));

        var followTarget = Dir("grpc-follow");
        var followResult = await client.TransferFiles(new TransferRequest
        {
            SourcePaths = [link],
            TargetDirectory = followTarget,
            Kind = TransferKind.Copy,
            FollowSymlinks = true,
        });
        Assert.False(followResult.Failed);
        var derefPath = Path.Combine(followTarget, "link.txt");
        Assert.False(OsTrash.IsReparsePointOrSymlink(derefPath));
        Assert.Equal("wire-payload", await File.ReadAllTextAsync(derefPath));
    }

    [Fact]
    public async Task PaneViewModel_Transfer_ForwardsFollowSymlinksFlagToProvider()
    {
        var provider = new FakeFileProvider([]);
        using var main = new MainViewModel(provider, Disposable.Empty, new DialogService(), settingsService: null, themeCatalog: null);

        await main.Left.Transfer(
            main.Right,
            TransferKind.Copy,
            "/destination",
            TransferCollisionPolicy.Skip,
            ["/link.txt"],
            followSymlinks: true);

        var request = Assert.Single(provider.Transfers);
        Assert.True(request.FollowSymlinks);
    }

    [Fact]
    public void TransferConfirmView_FollowSymlinksCheckBox_BindsToViewModel()
    {
        _avalonia.OnUiThread(() =>
        {
            var vm = new TransferConfirmViewModel(new TransferOptions
            {
                SourcePaths = ["/source/link.txt"],
                DestinationDirectory = "/target",
                Kind = TransferKind.Copy,
            });
            var view = new TransferConfirmView { DataContext = vm };

            try
            {
                view.Show();
                Dispatcher.UIThread.RunJobs();

                var checkBox = FindVisualCheckBox(view, "Follow symlinks (copy link targets instead of links)");
                Assert.NotNull(checkBox);
                Assert.False(checkBox!.IsChecked);

                checkBox.IsChecked = true;
                Dispatcher.UIThread.RunJobs();
                Assert.True(vm.FollowSymlinks);
                return true;
            }
            finally
            {
                view.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    private static CheckBox? FindVisualCheckBox(Avalonia.Visual root, string contentText)
    {
        if (root is CheckBox cb && string.Equals(cb.Content?.ToString(), contentText, StringComparison.Ordinal))
        {
            return cb;
        }

        foreach (var child in Avalonia.VisualTree.VisualExtensions.GetVisualChildren(root))
        {
            var found = FindVisualCheckBox(child, contentText);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    [Fact]
    public void TransferPaths_NormalizedUncPaths_UseCaseInsensitiveComparisonCrossPlatform()
    {
        Assert.True(TransferPaths.IsWindowsOrNormalizedUncPath("//Server/Share/File.txt"));
        Assert.True(TransferPaths.IsWindowsOrNormalizedUncPath(@"\\Server\Share\File.txt"));
        Assert.False(TransferPaths.IsWindowsOrNormalizedUncPath("///var/log"));
        Assert.False(TransferPaths.IsWindowsOrNormalizedUncPath("/var/log"));

        Assert.True(TransferPaths.IsSamePath("//Server/Share/File.txt", "//server/share/file.txt"));
        Assert.True(TransferPaths.IsSamePath(@"\\Server\Share\File.txt", "//server/share/file.txt"));
        Assert.True(TransferPaths.IsInside("//Server/Share/Sub/File.txt", "//server/share"));
        Assert.False(TransferPaths.IsInside("//Server/Share", "//server/share"));
    }
}
