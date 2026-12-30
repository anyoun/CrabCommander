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
using System.Net.Sockets;
using System.Reactive.Disposables;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Security;
using CrabCommander.Common.Server;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Commands;
using CrabCommander.UI.Models;
using CrabCommander.UI.Services;
using CrabCommander.UI.Themes;
using CrabCommander.UI.Utils;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Net.Client;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using static CrabCommander.Tests.PathBarTestHelpers;

namespace CrabCommander.Tests;

/// <summary>
/// Acceptance and unit tests for the Windows synthetic <c>This PC</c> (<c>computer://</c>)
/// root across <see cref="FileSystemPath"/>, <see cref="DriveVolumeMatcher"/>,
/// <see cref="BookmarkStore"/>, <see cref="LocalFileProvider"/>, <see cref="FileGrpcServer"/>,
/// and UI ViewModels.
/// </summary>
[Collection(HeadlessAvaloniaCollection.Name)]
public class ThisPcTests : IDisposable
{
    private readonly HeadlessAvaloniaFixture _avalonia;
    private readonly string _root;
    private readonly string _dbPath;

    public ThisPcTests(HeadlessAvaloniaFixture avalonia)
    {
        _avalonia = avalonia;
        _root = Path.Combine(Path.GetTempPath(), $"CrabCommander.ThisPc.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(_root, "settings.db");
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
        catch (IOException)
        {
        }
    }

    private SettingsDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={_dbPath}").Options);

    private SettingsService CreateSettingsService()
    {
        var service = new SettingsService(CreateDbContext);
        service.Load();
        return service;
    }

    // -------------------------------------------------------------------------
    // 1. FileSystemPath, DriveVolumeMatcher, and BookmarkStore
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("computer://", true)]
    [InlineData("computer:///", true)]
    [InlineData("computer:", true)]
    [InlineData("  COMPUTER://  ", true)]
    [InlineData("COMPUTER:///", true)]
    [InlineData("Computer:", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("/", false)]
    [InlineData(@"C:\", false)]
    [InlineData("computer://extra", false)]
    [InlineData("This PC", false)]
    public void FileSystemPath_IsComputerRoot_And_IsRootPath_MatchExpectedVariants(string? path, bool expected)
    {
        Assert.Equal(expected, FileSystemPath.IsComputerRoot(path));
        if (expected)
        {
            Assert.True(FileSystemPath.IsRootPath(path));
            Assert.Equal(string.Empty, FileSystemPath.GetFileName(path));
            Assert.Null(FileSystemPath.GetParentDirectory(path));
        }
    }

    [Theory]
    [InlineData(@"C:\")]
    [InlineData("C:/")]
    [InlineData("C:")]
    public void FileSystemPath_GetParentDirectory_KeepsWindowsDriveRootNull(string driveRoot)
    {
        Assert.True(FileSystemPath.IsRootPath(driveRoot));
        Assert.Null(FileSystemPath.GetParentDirectory(driveRoot));
    }

    [Theory]
    [InlineData("computer://", "/home/neo", "/home/neo", "computer://")]
    [InlineData("computer:///", "/home/neo", "/home/neo", "computer://")]
    [InlineData("computer:", "/home/neo", "/home/neo", "computer://")]
    [InlineData("  COMPUTER://  ", "/etc", null, "computer://")]
    [InlineData("computer://foo", @"C:\Users\neo", @"C:\Users\neo", null)]
    [InlineData("computer://W", @"C:\Users\neo", @"C:\Users\neo", null)]
    [InlineData("computer:foo", @"C:\Users\neo", @"C:\Users\neo", null)]
    [InlineData("COMPUTER://bar", "/home/neo", "/home/neo", null)]
    [InlineData("This PC", "computer://", null, "computer://")]
    [InlineData("this pc", @"C:\Users\neo", @"C:\Users\neo", "computer://")]
    [InlineData("THIS PC", "/home/neo", @"C:\Users\neo", "computer://")]
    [InlineData("This PC", "/home/neo", "/home/neo", "/home/neo/This PC")]
    [InlineData("foo", "computer://", @"C:\Users\neo", null)]
    [InlineData(".", "computer://", @"C:\Users\neo", null)]
    [InlineData("..", "computer://", @"C:\Users\neo", null)]
    [InlineData("sub/dir", "computer://", @"C:\Users\neo", null)]
    [InlineData("C:", "computer://", @"C:\Users\neo", @"C:\")]
    [InlineData(@"C:\Users\neo\", "computer://", @"C:\Users\neo", @"C:\Users\neo")]
    [InlineData(@"\\fileserver\share\docs\", "computer://", @"C:\Users\neo", @"\\fileserver\share\docs")]
    [InlineData("//fileserver/share/docs", "computer://", @"C:\Users\neo", @"\\fileserver\share\docs")]
    [InlineData("~", "computer://", @"C:\Users\neo", @"C:\Users\neo")]
    [InlineData(@"~\Desktop", "computer://", @"C:\Users\neo", @"C:\Users\neo\Desktop")]
    public void FileSystemPath_ResolveUserInputPath_HandlesComputerRootAndThisPc(
        string? rawInput,
        string? currentDirectory,
        string? homeDirectory,
        string? expected)
    {
        Assert.Equal(expected, FileSystemPath.ResolveUserInputPath(rawInput, currentDirectory, homeDirectory));
    }

    [Theory]
    [InlineData("computer://", @"C:\")]
    [InlineData("computer:///", @"C:\")]
    [InlineData("computer:", @"C:\")]
    [InlineData("computer://W", @"C:\Users\neo")]
    [InlineData("computer://foo/bar", @"C:\Users\neo")]
    [InlineData("computer:foo", @"C:\Users\neo")]
    [InlineData("foo", "computer://")]
    [InlineData(".", "computer://")]
    [InlineData("..", "computer://")]
    public void FileSystemPath_TrySplitForCompletion_ReturnsFalseForComputerRootAndRelativeInputsOnComputerRoot(
        string rawInput,
        string currentDirectory)
    {
        Assert.False(FileSystemPath.TrySplitForCompletion(
            rawInput,
            currentDirectory,
            @"C:\Users\neo",
            out _,
            out _,
            out _,
            out _,
            out _));
    }

    [Fact]
    public void DriveVolumeMatcher_NormalizesAndMatchesComputerRoot()
    {
        Assert.Equal(FileSystemPath.ComputerRootPath, DriveVolumeMatcher.NormalizeForPrefixMatch("computer://"));
        Assert.Equal(FileSystemPath.ComputerRootPath, DriveVolumeMatcher.NormalizeForPrefixMatch("computer:///"));
        Assert.Equal(FileSystemPath.ComputerRootPath, DriveVolumeMatcher.NormalizeForPrefixMatch("computer:"));

        IReadOnlyList<DriveVolume> drives =
        [
            new("This PC", FileSystemPath.ComputerRootPath, "This PC", "Virtual", null, null, true),
            new(@"C:\", @"C:\", "Windows", "Fixed", 500_000_000_000L, 120_000_000_000L, true, "NTFS"),
            new(@"D:\", @"D:\", "Data", "Fixed", 1_000_000_000_000L, 400_000_000_000L, true, "NTFS"),
        ];

        Assert.Equal(0, DriveVolumeMatcher.FindLongestPrefixIndex("computer://", drives));
        Assert.Equal(0, DriveVolumeMatcher.FindLongestPrefixIndex("computer:///", drives));
        Assert.Equal(1, DriveVolumeMatcher.FindLongestPrefixIndex(@"C:\Windows", drives));
        Assert.Null(DriveVolumeMatcher.ResolveVolumeSpaceFromDrives(FileSystemPath.ComputerRootPath, drives));
    }

    [Fact]
    public void BookmarkStore_DefaultsComputerRootBookmarkNameToThisPc()
    {
        var store = new BookmarkStore(CreateDbContext);

        store.Save(ServerScopeKey.Local, [new SavedBookmark(string.Empty, FileSystemPath.ComputerRootPath)]);
        var loaded = store.Load(ServerScopeKey.Local);

        var bookmark = Assert.Single(loaded);
        Assert.Equal(FileSystemPath.ComputerRootDisplayName, bookmark.Name);
        Assert.Equal(FileSystemPath.ComputerRootPath, bookmark.Path);
    }

    // -------------------------------------------------------------------------
    // 2. LocalFileProvider & FileGrpcServer cross-platform computer:// tests
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("computer://")]
    [InlineData("computer:///")]
    [InlineData("computer:")]
    public async Task LocalFileProvider_ComputerRoot_OnNonWindowsHost_ThrowsDirectoryNotFound(string computerPath)
    {
        var provider = new LocalFileProvider
        {
            IsWindowsHost = false,
            DriveEnumeratorOverride = () =>
            [
                new DriveVolume(@"C:\", @"C:\", "Windows", "Fixed", 100, 50, true, "NTFS"),
            ],
        };

        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => provider.GetDirectoryListing(computerPath));
    }

    [Fact]
    public async Task LocalFileProvider_ComputerRoot_OnWindowsHost_EnumeratesDrivesWithMetadataAndFormattedNames()
    {
        IReadOnlyList<DriveVolume> sampleDrives =
        [
            new(@"C:\", @"C:\", "Windows", "Fixed", 512_000_000_000L, 128_000_000_000L, true, "NTFS"),
            new(@"D:\", @"D:\", string.Empty, "Fixed", 1_000_000_000_000L, 600_000_000_000L, true, "ReFS"),
            new(@"E:\", @"E:\", string.Empty, "Removable", 32_000_000_000L, 10_000_000_000L, true, "FAT32"),
            new(@"F:\", @"F:\", string.Empty, "CDRom", null, null, false, string.Empty),
            new(@"R:\", @"R:\", string.Empty, "Ram", 1_073_741_824L, 536_870_912L, true, "FAT32"),
            new(@"U:\", @"U:\", string.Empty, "Unknown", null, null, false, string.Empty),
            new(@"\\fileserver\share", @"\\fileserver\share", "Shared", "Network", 2_000_000_000_000L, 500_000_000_000L, true, "SMB"),
        ];

        var provider = new LocalFileProvider
        {
            IsWindowsHost = true,
            DriveEnumeratorOverride = () => sampleDrives,
        };

        var drives = await provider.GetDrives();
        Assert.Equal(7, drives.Count);
        Assert.Equal("NTFS", drives[0].FileSystem);
        Assert.Equal("FAT32", drives[2].FileSystem);

        var listing = await provider.GetDirectoryListing("computer:///");
        Assert.Equal(FileSystemPath.ComputerRootPath, listing.FullPath);
        Assert.Null(listing.ParentPath);
        Assert.Equal(7, listing.Entries.Count);

        Assert.Equal(
            ["Windows (C:)", "Local Disk (D:)", "Removable (E:)", "CD-ROM (F:)", "RAM Disk (R:)", "Drive (U:)", @"\\fileserver\share"],
            listing.Entries.Select(e => e.Name).ToArray());
        Assert.Equal(
            [@"C:\", @"D:\", @"E:\", @"F:\", @"R:\", @"U:\", @"\\fileserver\share"],
            listing.Entries.Select(e => e.FullPath).ToArray());

        var cEntry = listing.Entries[0];
        Assert.Equal(FileOrDirectory.FSTypeOneofCase.Directory, cEntry.FSTypeCase);
        Assert.Equal(DateTime.UnixEpoch, cEntry.LastWriteTime.ToDateTime());
        Assert.NotNull(cEntry.Directory.DriveInfo);
        Assert.Equal("Windows", cEntry.Directory.DriveInfo.Label);
        Assert.Equal("Fixed", cEntry.Directory.DriveInfo.DriveType);
        Assert.Equal("NTFS", cEntry.Directory.DriveInfo.FileSystem);
        Assert.True(cEntry.Directory.DriveInfo.HasTotalBytes);
        Assert.Equal(512_000_000_000L, cEntry.Directory.DriveInfo.TotalBytes);
        Assert.True(cEntry.Directory.DriveInfo.HasFreeBytes);
        Assert.Equal(128_000_000_000L, cEntry.Directory.DriveInfo.FreeBytes);
        Assert.True(cEntry.Directory.DriveInfo.IsReady);

        var fEntry = listing.Entries[3];
        Assert.NotNull(fEntry.Directory.DriveInfo);
        Assert.False(fEntry.Directory.DriveInfo.IsReady);
        Assert.False(fEntry.Directory.DriveInfo.HasTotalBytes);
        Assert.False(fEntry.Directory.DriveInfo.HasFreeBytes);
    }

    [Fact]
    public async Task LocalFileProvider_WindowsDriveRoot_ReturnsComputerRootParentOnlyWhenWindowsHost()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var driveRoot = Path.GetPathRoot(_root)!;

        var windowsProvider = new LocalFileProvider { IsWindowsHost = true };
        var winListing = await windowsProvider.GetDirectoryListing(driveRoot);
        Assert.Equal(FileSystemPath.ComputerRootPath, winListing.ParentPath);

        var nonWindowsProvider = new LocalFileProvider { IsWindowsHost = false };
        var nonWinListing = await nonWindowsProvider.GetDirectoryListing(driveRoot);
        Assert.Null(nonWinListing.ParentPath);
    }

    [Fact]
    public async Task FileGrpcServer_PreservesComputerRootListingDriveMetadataAndDriveFileSystems()
    {
        var local = new LocalFileProvider
        {
            IsWindowsHost = true,
            DriveEnumeratorOverride = () =>
            [
                new DriveVolume(@"C:\", @"C:\", "OS", "Fixed", 500_000_000_000L, 120_000_000_000L, true, "NTFS"),
            ],
        };
        var grpcServer = new FileGrpcServer(local);
        var context = new StubServerCallContext();

        var listingResp = await grpcServer.GetFiles(new GetFilesRequest { FullPath = FileSystemPath.ComputerRootPath }, context);
        Assert.Equal(FileSystemPath.ComputerRootPath, listingResp.FullPath);
        Assert.False(listingResp.HasParentPath && !string.IsNullOrEmpty(listingResp.ParentPath));
        var entry = Assert.Single(listingResp.Files);
        Assert.Equal("OS (C:)", entry.Name);
        Assert.Equal(@"C:\", entry.FullPath);
        Assert.NotNull(entry.Directory?.DriveInfo);
        Assert.Equal("NTFS", entry.Directory.DriveInfo.FileSystem);
        Assert.Equal(500_000_000_000L, entry.Directory.DriveInfo.TotalBytes);
        Assert.Equal(120_000_000_000L, entry.Directory.DriveInfo.FreeBytes);

        var drivesResp = await grpcServer.GetDrives(new GetDrivesRequest(), context);
        var wireDrive = Assert.Single(drivesResp.Drives);
        Assert.Equal("NTFS", wireDrive.FileSystem);

        var spaceResp = await grpcServer.GetVolumeSpace(new GetVolumeSpaceRequest { Path = FileSystemPath.ComputerRootPath }, context);
        Assert.True(spaceResp.HasAvailable);
        Assert.False(spaceResp.Available);
    }

    [Fact]
    public async Task LocalFileProvider_ComputerRoot_EnforcesAllReadOnlyGuards()
    {
        var provider = new LocalFileProvider { IsWindowsHost = true };
        var tempFile = Path.Combine(_root, "sample.txt");
        await File.WriteAllTextAsync(tempFile, "payload");

        var createDirEx = await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            provider.CreateDirectory(FileSystemPath.ComputerRootPath, "NewFolder"));
        Assert.Contains(FileSystemPath.ComputerRootPath, createDirEx.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("This PC", createDirEx.Message, StringComparison.Ordinal);

        var renameEx = await Assert.ThrowsAsync<ArgumentException>(() =>
            provider.Rename(FileSystemPath.ComputerRootPath, "Renamed"));
        Assert.Contains(FileSystemPath.ComputerRootPath, renameEx.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("This PC", renameEx.Message, StringComparison.Ordinal);

        var deleteEx = await Assert.ThrowsAsync<ArgumentException>(() =>
            provider.DeleteFiles(new DeleteRequest
            {
                FullPaths = [FileSystemPath.ComputerRootPath],
                UseTrash = true,
            }));
        Assert.Contains(FileSystemPath.ComputerRootPath, deleteEx.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("This PC", deleteEx.Message, StringComparison.Ordinal);

        var transferTargetEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.TransferFiles(new TransferRequest
            {
                SourcePaths = [tempFile],
                TargetDirectory = FileSystemPath.ComputerRootPath,
                Kind = TransferKind.Copy,
                Collision = TransferCollisionPolicy.Skip,
            }));
        Assert.Contains(FileSystemPath.ComputerRootPath, transferTargetEx.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("This PC", transferTargetEx.Message, StringComparison.Ordinal);

        var transferSourceEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.TransferFiles(new TransferRequest
            {
                SourcePaths = [FileSystemPath.ComputerRootPath],
                TargetDirectory = _root,
                Kind = TransferKind.Copy,
                Collision = TransferCollisionPolicy.Skip,
            }));
        Assert.Contains(FileSystemPath.ComputerRootPath, transferSourceEx.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("This PC", transferSourceEx.Message, StringComparison.Ordinal);

        var winRootEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.TransferFiles(new TransferRequest
            {
                SourcePaths = [@"C:\"],
                TargetDirectory = _root,
                Kind = TransferKind.Move,
                Collision = TransferCollisionPolicy.Skip,
            }));
        Assert.Contains("filesystem root", winRootEx.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(FileSystemPath.ComputerRootPath, winRootEx.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("This PC", winRootEx.Message, StringComparison.Ordinal);

        var posixRootEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.TransferFiles(new TransferRequest
            {
                SourcePaths = ["/"],
                TargetDirectory = _root,
                Kind = TransferKind.Copy,
                Collision = TransferCollisionPolicy.Skip,
            }));
        Assert.Contains("filesystem root", posixRootEx.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(FileSystemPath.ComputerRootPath, posixRootEx.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("This PC", posixRootEx.Message, StringComparison.Ordinal);

        Assert.Null(await provider.GetVolumeSpace("computer://"));
        Assert.Null(await provider.GetVolumeSpace("computer:///"));
        Assert.Null(await provider.GetVolumeSpace("computer:"));

        var readEx = await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            provider.ReadFileRange(FileSystemPath.ComputerRootPath, 0, 64));
        Assert.Contains(FileSystemPath.ComputerRootPath, readEx.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("This PC", readEx.Message, StringComparison.Ordinal);

        var size = await provider.CalculateSize([FileSystemPath.ComputerRootPath]);
        Assert.True(size.Completed);
        Assert.Equal(0, size.FilesCount);
        Assert.Equal(0, size.DirectoriesCount);
        Assert.Equal(0L, size.TotalBytes);
        Assert.Equal(0, size.InaccessibleCount);
    }

    // -------------------------------------------------------------------------
    // 3. UI Helpers, Columns, ViewModels, Navigation & Read-Only Guards
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("computer://", "This PC")]
    [InlineData("computer:///", "This PC")]
    [InlineData("computer:", "This PC")]
    public void PaneTabViewModel_And_PathBreadcrumbParser_HandleComputerRoot(string path, string expectedTitle)
    {
        Assert.Equal(expectedTitle, PaneTabViewModel.FormatTitle(path));

        var segments = PathBreadcrumbParser.Parse(path);
        var single = Assert.Single(segments);
        Assert.Equal(new BreadcrumbSegment("This PC", FileSystemPath.ComputerRootPath, IsCurrent: true), single);
    }

    [Fact]
    public void FileColumns_ThisPcColumns_And_NumericDriveSorting_CompareByRawBytes()
    {
        Assert.Equal(
            [FileColumns.Name, FileColumns.Type, FileColumns.FileSystem, FileColumns.FreeSpace, FileColumns.TotalSize],
            FileColumns.ThisPcColumns);

        const long GiB = 1024L * 1024 * 1024;
        const long TiB = 1024L * GiB;

        var provider = CreateWindowsTreeProvider(
        [
            MakeDriveEntry(@"C:\", "Windows (C:)", "Windows", "Fixed", "NTFS", totalBytes: 100 * GiB, freeBytes: 20 * GiB),
            MakeDriveEntry(@"D:\", "Data (D:)", "Data", "Fixed", "ReFS", totalBytes: 1 * TiB, freeBytes: 100 * GiB),
            MakeDriveEntry(@"E:\", "USB (E:)", "USB", "Removable", "exFAT", totalBytes: 20 * GiB, freeBytes: 5 * GiB),
            MakeDriveEntry(@"F:\", "CD-ROM (F:)", string.Empty, "CDRom", string.Empty, totalBytes: null, freeBytes: null, isReady: false),
        ]);

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null, ServerScopeKey.Local);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.NavigateToPath(FileSystemPath.ComputerRootPath);
            WaitUntil(() => vm.Left.CurrentPath == FileSystemPath.ComputerRootPath && !vm.Left.IsLoading);

            var entries = vm.Left.Files.ToList();
            Assert.Equal(4, entries.Count);

            var ascFree = FileColumnSorter.Sort(
                entries,
                new TabSortSpec(FileColumnIds.FreeSpace, SortDirection.Ascending),
                FileColumns.ThisPcColumns);
            Assert.Equal([@"F:\", @"E:\", @"C:\", @"D:\"], ascFree.Select(e => e.FullPath).ToArray());

            var descFree = FileColumnSorter.Sort(
                entries,
                new TabSortSpec(FileColumnIds.FreeSpace, SortDirection.Descending),
                FileColumns.ThisPcColumns);
            Assert.Equal([@"D:\", @"C:\", @"E:\", @"F:\"], descFree.Select(e => e.FullPath).ToArray());

            // 20 GiB ("20 GB") must sort before 100 GiB ("100 GB") < 1 TiB ("1 TB"), not lexicographically.
            var ascTotal = FileColumnSorter.Sort(
                entries,
                new TabSortSpec(FileColumnIds.TotalSize, SortDirection.Ascending),
                FileColumns.ThisPcColumns);
            Assert.Equal([@"F:\", @"E:\", @"C:\", @"D:\"], ascTotal.Select(e => e.FullPath).ToArray());
            return true;
        });
    }

    [Fact]
    public void PaneViewModel_NavigatesBetweenThisPcAndDriveRoot_SwitchingColumnsAndBackspacing()
    {
        const long GiB = 1024L * 1024 * 1024;
        var provider = CreateWindowsTreeProvider(
        [
            MakeDriveEntry(@"C:\", "Windows (C:)", "Windows", "Fixed", "NTFS", totalBytes: 500 * GiB, freeBytes: 120 * GiB),
            MakeDriveEntry(@"E:\", "USB (E:)", "USB", "Removable", "FAT32", totalBytes: 32 * GiB, freeBytes: 16 * GiB),
        ]);

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null, ServerScopeKey.Local);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            Assert.False(vm.Left.IsComputerRoot);
            Assert.Equal(FileColumns.DefaultColumns, vm.Left.Columns);

            vm.Left.NavigateToPath(FileSystemPath.ComputerRootPath);
            WaitUntil(() => vm.Left.CurrentPath == FileSystemPath.ComputerRootPath && !vm.Left.IsLoading);

            Assert.True(vm.Left.IsComputerRoot);
            Assert.Equal(FileColumns.ThisPcColumns, vm.Left.Columns);
            Assert.Equal("This PC", vm.Left.CurrentDriveLabel);
            Assert.DoesNotContain(vm.Left.Files, f => f is ParentDirectoryFileViewModel);
            Assert.Equal(2, vm.Left.Files.Count);

            var cDrive = Assert.IsType<DriveFileViewModel>(vm.Left.Files[0]);
            Assert.Equal(@"C:\", cDrive.FullPath);
            Assert.Equal("Windows (C:)", cDrive.Name);
            Assert.Equal(UiIcons.HardDrive, cDrive.Icon);
            Assert.Equal(FileTypeCategory.Directory, cDrive.Category);
            Assert.True(cDrive.IsDirectory);
            Assert.Equal("Local Disk", cDrive.DriveTypeLabel);
            Assert.Equal("NTFS", cDrive.FileSystemName);
            Assert.Equal(120 * GiB, cDrive.FreeBytes);
            Assert.Equal(500 * GiB, cDrive.TotalBytes);
            Assert.Equal(ByteSizeFormatter.Format(120 * GiB), cDrive.FreeSpace);
            Assert.Equal(ByteSizeFormatter.Format(500 * GiB), cDrive.TotalSize);
            Assert.Equal(500 * GiB, cDrive.SizeBytes);

            var usbDrive = Assert.IsType<DriveFileViewModel>(vm.Left.Files[1]);
            Assert.Equal("Removable", usbDrive.DriveTypeLabel);
            Assert.Equal("FAT32", usbDrive.FileSystemName);

            // Pressing Enter on DriveFileViewModel navigates into C:\ and restores DefaultColumns.
            vm.Left.CursorItem = cDrive;
            Assert.True(vm.Left.HandleEnter());
            WaitUntil(() => vm.Left.CurrentPath == @"C:\" && !vm.Left.IsLoading);

            Assert.False(vm.Left.IsComputerRoot);
            Assert.Equal(FileColumns.DefaultColumns, vm.Left.Columns);
            var dotDot = Assert.IsType<ParentDirectoryFileViewModel>(vm.Left.Files[0]);
            Assert.Equal(FileSystemPath.ComputerRootPath, dotDot.FullPath);

            // Backspace from C:\ returns to computer:// when server reports ParentPath = "computer://".
            vm.Left.HandleBackspace();
            WaitUntil(() => vm.Left.CurrentPath == FileSystemPath.ComputerRootPath && !vm.Left.IsLoading);

            Assert.True(vm.Left.IsComputerRoot);
            Assert.Equal(FileColumns.ThisPcColumns, vm.Left.Columns);
            return true;
        });
    }

    [Fact]
    public void DrivePickerViewModel_PrependsAndHighlightsThisPc_WhenWindowsDrivesExist()
    {
        var winDrives = new List<DriveVolume>
        {
            new(@"C:\", @"C:\", "Windows", "Fixed", 500_000_000_000L, 200_000_000_000L, true, "NTFS"),
            new(@"D:\", @"D:\", "Data", "Fixed", 1_000_000_000_000L, 400_000_000_000L, true, "NTFS"),
        };
        var posixDrives = new List<DriveVolume>
        {
            new("/", "/", "Root", "Fixed", 100_000_000_000L, 40_000_000_000L, true, "ext4"),
            new("/mnt/data", "/mnt/data", "Data", "Fixed", 200_000_000_000L, 80_000_000_000L, true, "ext4"),
        };

        var winProvider = CreateWindowsTreeProvider(
            [MakeDriveEntry(@"C:\", "Windows (C:)", "Windows", "Fixed", "NTFS", 500_000_000_000L, 200_000_000_000L)],
            winDrives);
        var posixProvider = new FakeFileProvider([]) { Drives = posixDrives };

        _avalonia.OnUiThread(() =>
        {
            using (var vm = new MainViewModel(winProvider, Disposable.Empty, new DialogService(), null, null, ServerScopeKey.Local))
            {
                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);
                vm.Left.NavigateToPath(FileSystemPath.ComputerRootPath);
                WaitUntil(() => vm.Left.CurrentPath == FileSystemPath.ComputerRootPath && !vm.Left.IsLoading);

                _ = vm.DrivePicker.OpenAsync(vm.Left, "Left");
                WaitUntil(() => vm.DrivePicker.IsOpen && !vm.DrivePicker.IsLoading && vm.DrivePicker.Items.Count == 3);

                var thisPcItem = vm.DrivePicker.Items[0];
                Assert.True(thisPcItem.IsComputerRoot);
                Assert.Equal(FileSystemPath.ComputerRootPath, thisPcItem.RootPath);
                Assert.Equal("This PC", thisPcItem.DisplayLabel);
                Assert.Equal("All drives", thisPcItem.Subtitle);
                Assert.False(thisPcItem.HasLetterBadge);
                Assert.True(thisPcItem.ShowDriveIcon);
                Assert.True(thisPcItem.IsFixedIcon);
                Assert.True(thisPcItem.IsCurrentDrive);
                Assert.Same(thisPcItem, vm.DrivePicker.SelectedItem);
                Assert.False(vm.DrivePicker.Items[1].IsCurrentDrive);
                Assert.False(vm.DrivePicker.Items[2].IsCurrentDrive);

                vm.DrivePicker.Close();
            }

            using (var posixVm = new MainViewModel(posixProvider, Disposable.Empty, new DialogService(), null, null, ServerScopeKey.Local))
            {
                WaitUntil(() => !posixVm.IsLoading && !posixVm.Left.IsLoading);
                _ = posixVm.DrivePicker.OpenAsync(posixVm.Left, "Left");
                WaitUntil(() => posixVm.DrivePicker.IsOpen && !posixVm.DrivePicker.IsLoading && posixVm.DrivePicker.Items.Count == 2);

                Assert.DoesNotContain(posixVm.DrivePicker.Items, i => i.IsComputerRoot);
                posixVm.DrivePicker.Close();
            }

            return true;
        });
    }

    [Fact]
    public void BookmarksViewModel_BookmarksAndNavigatesToComputerRoot()
    {
        var settings = CreateSettingsService();
        var provider = CreateWindowsTreeProvider(
        [
            MakeDriveEntry(@"C:\", "Windows (C:)", "Windows", "Fixed", "NTFS", 500_000_000_000L, 200_000_000_000L),
        ]);

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), settings, null, ServerScopeKey.Local);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.NavigateToPath(FileSystemPath.ComputerRootPath);
            WaitUntil(() => vm.Left.CurrentPath == FileSystemPath.ComputerRootPath && !vm.Left.IsLoading);

            vm.Left.ToggleBookmark();
            Assert.True(vm.Left.IsCurrentPathBookmarked);
            Assert.Equal("★", vm.Left.BookmarkStarGlyph);

            vm.Left.NavigateToPath(@"C:\");
            WaitUntil(() => vm.Left.CurrentPath == @"C:\" && !vm.Left.IsLoading);
            Assert.False(vm.Left.IsCurrentPathBookmarked);

            vm.Bookmarks.Open(vm.Left);
            var item = Assert.Single(vm.Bookmarks.FilteredItems);
            Assert.Equal("This PC", item.Name);
            Assert.Equal(FileSystemPath.ComputerRootPath, item.Path);

            Assert.True(vm.Bookmarks.RunSelected());
            WaitUntil(() => vm.Left.CurrentPath == FileSystemPath.ComputerRootPath && !vm.Left.IsLoading);
            Assert.True(vm.Left.IsCurrentPathBookmarked);
            return true;
        });
    }

    [Fact]
    public void UiReadOnlyGuards_DisableMutatingCommandsContextMenusAndActionsOnComputerRoot()
    {
        var provider = CreateWindowsTreeProvider(
        [
            MakeDriveEntry(@"C:\", "Windows (C:)", "Windows", "Fixed", "NTFS", 500_000_000_000L, 200_000_000_000L),
        ]);
        var clipboard = new StubClipboardService
        {
            Payload = new FileClipboardPayload([@"C:\Users\readme.txt"], TransferKind.Copy, ServerScopeKey.Local),
        };
        var platform = new SpyPlatformIntegrationService();
        var dialogs = new RecordingDialogService();

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                dialogs,
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local,
                clipboardService: clipboard,
                platformIntegrationService: platform);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            vm.Left.NavigateToPath(FileSystemPath.ComputerRootPath);
            vm.Right.NavigateToPath(@"C:\Users");
            WaitUntil(() => vm.Left.CurrentPath == FileSystemPath.ComputerRootPath
                           && vm.Right.CurrentPath == @"C:\Users"
                           && !vm.Left.IsLoading
                           && !vm.Right.IsLoading);

            var driveItem = Assert.IsType<DriveFileViewModel>(Assert.Single(vm.Left.Files));
            vm.Left.CursorItem = driveItem;
            vm.Left.HasFocus = true;
            vm.Right.HasFocus = false;

            // Context menu on DriveFileViewModel: read-only guards disable mutating items & Open With/Terminal.
            var itemSpecs = vm.Left.BuildItemContextMenuSpecs(hasClipboardItems: true)
                .Where(s => !s.IsSeparator)
                .ToDictionary(s => s.Header, s => s.IsEnabled);

            Assert.True(itemSpecs["Open"]);
            Assert.False(itemSpecs["Open With..."]);
            Assert.False(itemSpecs["Edit"]);
            Assert.False(itemSpecs["Cut"]);
            Assert.False(itemSpecs["Copy"]);
            Assert.False(itemSpecs["Paste"]);
            Assert.False(itemSpecs["Rename..."]);
            Assert.False(itemSpecs["Delete"]);
            Assert.True(itemSpecs["Copy Path"]);
            Assert.True(itemSpecs["Properties"]);
            Assert.False(itemSpecs["Open Terminal Here"]);

            // Empty space context menu on computer:// disables New Folder, New File, Paste, Open Terminal Here.
            var emptySpecs = vm.Left.BuildEmptySpaceContextMenuSpecs(
                    hasClipboardItems: true,
                    isCompactMenuBarSupported: true,
                    showMenuBar: true)
                .Where(s => !s.IsSeparator)
                .ToDictionary(s => s.Header, s => s.IsEnabled);

            Assert.False(emptySpecs["New Folder..."]);
            Assert.False(emptySpecs["New File..."]);
            Assert.False(emptySpecs["Paste"]);
            Assert.True(emptySpecs["Refresh"]);
            Assert.False(emptySpecs["Open Terminal Here"]);

            // MainViewModel commands when active pane (Left) is computer://
            Assert.True(vm.OpenFileCommand.CanExecute(null));
            Assert.False(vm.CopyFilesCommand.CanExecute(null));
            Assert.False(vm.MoveFilesCommand.CanExecute(null));
            Assert.False(vm.NewFolderCommand.CanExecute(null));
            Assert.False(vm.NewFileAndEditCommand.CanExecute(null));
            Assert.False(vm.RenameFileCommand.CanExecute(null));
            Assert.False(vm.DeleteFilesCommand.CanExecute(null));
            Assert.False(vm.PermanentDeleteFilesCommand.CanExecute(null));
            Assert.False(vm.ClipboardCopyCommand.CanExecute(null));
            Assert.False(vm.ClipboardCutCommand.CanExecute(null));
            Assert.False(vm.ClipboardPasteCommand.CanExecute(null));
            Assert.False(vm.ClipboardPasteMoveCommand.CanExecute(null));
            Assert.False(vm.EditFileCommand.CanExecute(null));
            Assert.False(vm.OpenWithCommand.CanExecute(null));
            Assert.False(vm.OpenTerminalHereCommand.CanExecute(null));

            // Direct calls on computer:// must early-return cleanly without hitting provider, dialogs, or platform,
            // and TransferStatus messages must cite "This PC" rather than computer://.
            vm.CopyFiles();
            Assert.Contains(FileSystemPath.ComputerRootDisplayName, vm.Left.TransferStatus, StringComparison.Ordinal);
            Assert.DoesNotContain(FileSystemPath.ComputerRootPath, vm.Left.TransferStatus, StringComparison.Ordinal);

            vm.MoveFiles();
            Assert.Contains(FileSystemPath.ComputerRootDisplayName, vm.Left.TransferStatus, StringComparison.Ordinal);
            Assert.DoesNotContain(FileSystemPath.ComputerRootPath, vm.Left.TransferStatus, StringComparison.Ordinal);

            vm.Left.PromptNewFolder().GetAwaiter().GetResult();
            Assert.Contains(FileSystemPath.ComputerRootDisplayName, vm.Left.TransferStatus, StringComparison.Ordinal);
            Assert.DoesNotContain(FileSystemPath.ComputerRootPath, vm.Left.TransferStatus, StringComparison.Ordinal);

            vm.Left.PromptNewFileAndEditAsync().GetAwaiter().GetResult();
            Assert.Contains(FileSystemPath.ComputerRootDisplayName, vm.Left.TransferStatus, StringComparison.Ordinal);
            Assert.DoesNotContain(FileSystemPath.ComputerRootPath, vm.Left.TransferStatus, StringComparison.Ordinal);

            vm.Left.PromptRename().GetAwaiter().GetResult();
            Assert.Contains(FileSystemPath.ComputerRootDisplayName, vm.Left.TransferStatus, StringComparison.Ordinal);
            Assert.DoesNotContain(FileSystemPath.ComputerRootPath, vm.Left.TransferStatus, StringComparison.Ordinal);

            vm.Left.PromptDelete().GetAwaiter().GetResult();
            Assert.Contains(FileSystemPath.ComputerRootDisplayName, vm.Left.TransferStatus, StringComparison.Ordinal);
            Assert.DoesNotContain(FileSystemPath.ComputerRootPath, vm.Left.TransferStatus, StringComparison.Ordinal);

            vm.Left.CopyPickedToClipboardAsync(TransferKind.Copy).GetAwaiter().GetResult();
            Assert.Contains(FileSystemPath.ComputerRootDisplayName, vm.Left.TransferStatus, StringComparison.Ordinal);
            Assert.DoesNotContain(FileSystemPath.ComputerRootPath, vm.Left.TransferStatus, StringComparison.Ordinal);

            vm.Left.PasteFromClipboardAsync(forceMove: false).GetAwaiter().GetResult();
            Assert.Contains(FileSystemPath.ComputerRootDisplayName, vm.Left.TransferStatus, StringComparison.Ordinal);
            Assert.DoesNotContain(FileSystemPath.ComputerRootPath, vm.Left.TransferStatus, StringComparison.Ordinal);

            vm.Left.EditActiveFileAsync().GetAwaiter().GetResult();
            Assert.Contains(FileSystemPath.ComputerRootDisplayName, vm.Left.TransferStatus, StringComparison.Ordinal);
            Assert.DoesNotContain(FileSystemPath.ComputerRootPath, vm.Left.TransferStatus, StringComparison.Ordinal);

            vm.Left.OpenWithActiveFileAsync().GetAwaiter().GetResult();
            Assert.Contains(FileSystemPath.ComputerRootDisplayName, vm.Left.TransferStatus, StringComparison.Ordinal);
            Assert.DoesNotContain(FileSystemPath.ComputerRootPath, vm.Left.TransferStatus, StringComparison.Ordinal);

            vm.Left.OpenTerminalHereAsync().GetAwaiter().GetResult();
            Assert.Contains(FileSystemPath.ComputerRootDisplayName, vm.Left.TransferStatus, StringComparison.Ordinal);
            Assert.DoesNotContain(FileSystemPath.ComputerRootPath, vm.Left.TransferStatus, StringComparison.Ordinal);

            Assert.Empty(provider.Transfers);
            Assert.Empty(provider.CreatedDirectories);
            Assert.Empty(provider.RenamedEntries);
            Assert.Empty(provider.DeleteRequests);
            Assert.Empty(dialogs.ShownDialogs);
            Assert.Equal(0, platform.OpenWithCalls);
            Assert.Equal(0, platform.OpenTerminalCalls);
            Assert.Equal([@"C:\Users\readme.txt"], clipboard.Payload!.Paths);

            // When active pane is C:\Users (file selected) and opposite pane is computer://,
            // F5 Copy and F6 Move must ALSO be guarded because target is computer://!
            var fileInRight = vm.Right.Files.First(f => !f.IsDirectory);
            vm.Right.CursorItem = fileInRight;
            vm.Left.HasFocus = false;
            vm.Right.HasFocus = true;

            Assert.False(vm.CopyFilesCommand.CanExecute(null));
            Assert.False(vm.MoveFilesCommand.CanExecute(null));
            vm.CopyFiles();
            vm.MoveFiles();
            Assert.Empty(provider.Transfers);
            Assert.Empty(dialogs.ShownDialogs);
            Assert.Contains(FileSystemPath.ComputerRootDisplayName, vm.Right.TransferStatus, StringComparison.Ordinal);
            Assert.DoesNotContain(FileSystemPath.ComputerRootPath, vm.Right.TransferStatus, StringComparison.Ordinal);

            return true;
        });
    }

    [Fact]
    public void PaneViewModel_NormalizesIncompatibleSortsAcrossComputerRootAndDirectory_WhilePreservingCompatibleSorts()
    {
        const long GiB = 1024L * 1024 * 1024;
        var provider = CreateWindowsTreeProvider(
        [
            MakeDriveEntry(@"C:\", "Windows (C:)", "Windows", "Fixed", "NTFS", totalBytes: 500 * GiB, freeBytes: 120 * GiB),
            MakeDriveEntry(@"D:\", "Data (D:)", "Data", "Fixed", "NTFS", totalBytes: 1000 * GiB, freeBytes: 400 * GiB),
        ]);

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null, ServerScopeKey.Local);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            // 1. FreeSpace sort on computer:// resets to Name Ascending when navigating or opening a tab into C:\Users.
            vm.Left.NavigateToPath(FileSystemPath.ComputerRootPath);
            WaitUntil(() => vm.Left.CurrentPath == FileSystemPath.ComputerRootPath && !vm.Left.IsLoading);
            vm.Left.SetSort(new TabSortSpec(FileColumnIds.FreeSpace, SortDirection.Descending));
            Assert.Equal(new TabSortSpec(FileColumnIds.FreeSpace, SortDirection.Descending), vm.Left.ActiveSort);

            var dirTab = vm.Left.OpenNewTab(@"C:\Users");
            WaitUntil(() => vm.Left.CurrentPath == @"C:\Users" && !vm.Left.IsLoading);
            Assert.Equal(new TabSortSpec(FileColumnIds.Name, SortDirection.Ascending), vm.Left.ActiveSort);
            Assert.Equal(new TabSortSpec(FileColumnIds.Name, SortDirection.Ascending), dirTab.Sort);

            vm.Left.NavigateToPath(FileSystemPath.ComputerRootPath);
            WaitUntil(() => vm.Left.CurrentPath == FileSystemPath.ComputerRootPath && !vm.Left.IsLoading);
            vm.Left.SetSort(new TabSortSpec(FileColumnIds.FreeSpace, SortDirection.Descending));

            vm.Left.NavigateToPath(@"C:\Users");
            WaitUntil(() => vm.Left.CurrentPath == @"C:\Users" && !vm.Left.IsLoading);
            Assert.Equal(new TabSortSpec(FileColumnIds.Name, SortDirection.Ascending), vm.Left.ActiveSort);

            // 2. Size / Modified / Extension sorts on C:\Users reset to Name Ascending when entering computer://.
            foreach (var dirOnlyColumn in new[] { FileColumnIds.Size, FileColumnIds.Modified, FileColumnIds.Extension })
            {
                vm.Left.SetSort(new TabSortSpec(dirOnlyColumn, SortDirection.Descending));
                vm.Left.NavigateToPath(FileSystemPath.ComputerRootPath);
                WaitUntil(() => vm.Left.CurrentPath == FileSystemPath.ComputerRootPath && !vm.Left.IsLoading);
                Assert.Equal(new TabSortSpec(FileColumnIds.Name, SortDirection.Ascending), vm.Left.ActiveSort);

                vm.Left.NavigateToPath(@"C:\Users");
                WaitUntil(() => vm.Left.CurrentPath == @"C:\Users" && !vm.Left.IsLoading);
            }

            // 3. Compatible sorts (Name, Type) are preserved in both directions.
            var typeDesc = new TabSortSpec(FileColumnIds.Type, SortDirection.Descending);
            vm.Left.SetSort(typeDesc);
            vm.Left.NavigateToPath(FileSystemPath.ComputerRootPath);
            WaitUntil(() => vm.Left.CurrentPath == FileSystemPath.ComputerRootPath && !vm.Left.IsLoading);
            Assert.Equal(typeDesc, vm.Left.ActiveSort);

            var nameDesc = new TabSortSpec(FileColumnIds.Name, SortDirection.Descending);
            vm.Left.SetSort(nameDesc);
            vm.Left.NavigateToPath(@"C:\Users");
            WaitUntil(() => vm.Left.CurrentPath == @"C:\Users" && !vm.Left.IsLoading);
            Assert.Equal(nameDesc, vm.Left.ActiveSort);

            return true;
        });
    }

    [Fact]
    public void PaneViewModel_SyncsColumnsAndSortImmediately_OnTabSwitchOpenNewTabAndCancelNavigation()
    {
        const long GiB = 1024L * 1024 * 1024;
        var baseProvider = CreateWindowsTreeProvider(
        [
            MakeDriveEntry(@"C:\", "Windows (C:)", "Windows", "Fixed", "NTFS", totalBytes: 500 * GiB, freeBytes: 120 * GiB),
        ]);
        var gatedProvider = new GatedListingProvider(baseProvider);

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(gatedProvider, Disposable.Empty, new DialogService(), null, null, ServerScopeKey.Local);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            var dirTab = vm.Left.ActiveTab;
            vm.Left.SetSort(new TabSortSpec(FileColumnIds.Size, SortDirection.Descending));

            // Gate async listings so we can observe immediate Columns / ActiveSort state before listings complete.
            gatedProvider.GateNextListing();
            var pcTab = vm.Left.OpenNewTab(FileSystemPath.ComputerRootPath);
            Assert.Equal(FileColumns.ThisPcColumns, vm.Left.Columns);
            Assert.Equal(new TabSortSpec(FileColumnIds.Name, SortDirection.Ascending), vm.Left.ActiveSort);
            gatedProvider.ReleaseGate();
            WaitUntil(() => vm.Left.CurrentPath == FileSystemPath.ComputerRootPath && !vm.Left.IsLoading);

            vm.Left.SetSort(new TabSortSpec(FileColumnIds.FreeSpace, SortDirection.Descending));

            // SelectTab from computer:// -> directory updates Columns & ActiveSort immediately before listing finishes.
            gatedProvider.GateNextListing();
            vm.Left.SelectTab(dirTab);
            Assert.Equal(FileColumns.DefaultColumns, vm.Left.Columns);
            Assert.Equal(new TabSortSpec(FileColumnIds.Size, SortDirection.Descending), vm.Left.ActiveSort);
            gatedProvider.ReleaseGate();
            WaitUntil(() => vm.Left.CurrentPath == @"C:\Users" && !vm.Left.IsLoading);

            // SelectTab back to computer:// updates Columns & ActiveSort immediately before listing finishes.
            gatedProvider.GateNextListing();
            vm.Left.SelectTab(pcTab);
            Assert.Equal(FileColumns.ThisPcColumns, vm.Left.Columns);
            Assert.Equal(new TabSortSpec(FileColumnIds.FreeSpace, SortDirection.Descending), vm.Left.ActiveSort);
            gatedProvider.ReleaseGate();
            WaitUntil(() => vm.Left.CurrentPath == FileSystemPath.ComputerRootPath && !vm.Left.IsLoading);

            // Cancelling an in-flight navigation from computer:// -> C:\Users restores ThisPcColumns & FreeSpace sort.
            gatedProvider.GateNextListing();
            vm.Left.NavigateToPath(@"C:\Users");
            vm.Left.CancelNavigation();
            gatedProvider.ReleaseGate();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(FileSystemPath.ComputerRootPath, vm.Left.CurrentPath);
            Assert.Equal(FileColumns.ThisPcColumns, vm.Left.Columns);
            Assert.Equal(new TabSortSpec(FileColumnIds.FreeSpace, SortDirection.Descending), vm.Left.ActiveSort);

            // Cancelling an in-flight navigation from C:\Users -> computer:// restores DefaultColumns & Size sort.
            vm.Left.SelectTab(dirTab);
            WaitUntil(() => vm.Left.CurrentPath == @"C:\Users" && !vm.Left.IsLoading);
            gatedProvider.GateNextListing();
            vm.Left.NavigateToPath(FileSystemPath.ComputerRootPath);
            vm.Left.CancelNavigation();
            gatedProvider.ReleaseGate();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(@"C:\Users", vm.Left.CurrentPath);
            Assert.Equal(FileColumns.DefaultColumns, vm.Left.Columns);
            Assert.Equal(new TabSortSpec(FileColumnIds.Size, SortDirection.Descending), vm.Left.ActiveSort);

            return true;
        });
    }

    [Fact]
    public void PropertiesDialogViewModel_DisplaysDriveMetadataCapacityAndDashForModified()
    {
        const long GiB = 1024L * 1024 * 1024;
        var provider = CreateWindowsTreeProvider(
        [
            MakeDriveEntry(@"C:\", "Windows (C:)", "Windows", "Fixed", "NTFS", totalBytes: 500 * GiB, freeBytes: 120 * GiB),
            MakeDriveEntry(@"D:\", "Data (D:)", "Data", "Fixed", "ReFS", totalBytes: 1000 * GiB, freeBytes: 400 * GiB),
            MakeDriveEntry(@"F:\", "CD-ROM (F:)", string.Empty, "CDRom", string.Empty, totalBytes: null, freeBytes: null, isReady: false),
        ]);

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null, ServerScopeKey.Local);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.NavigateToPath(FileSystemPath.ComputerRootPath);
            WaitUntil(() => vm.Left.CurrentPath == FileSystemPath.ComputerRootPath && !vm.Left.IsLoading);

            var cDrive = Assert.IsType<DriveFileViewModel>(vm.Left.Files[0]);
            var dDrive = Assert.IsType<DriveFileViewModel>(vm.Left.Files[1]);
            var fDrive = Assert.IsType<DriveFileViewModel>(vm.Left.Files[2]);

            var singleProps = new PropertiesDialogViewModel([cDrive], FileSystemPath.ComputerRootPath);
            Assert.Equal("Windows (C:) Properties", singleProps.Title);
            Assert.Equal(UiIcons.HardDrive, singleProps.IconGlyph);
            Assert.Equal("Local Disk (NTFS)", singleProps.ItemType);
            Assert.Equal($"{ByteSizeFormatter.Format(120 * GiB)} free of {ByteSizeFormatter.Format(500 * GiB)}", singleProps.SizeDisplay);
            Assert.Equal("—", singleProps.ModifiedDisplay);
            Assert.DoesNotContain("1970-01-01", singleProps.ModifiedDisplay, StringComparison.Ordinal);

            var unreadyProps = new PropertiesDialogViewModel([fDrive], FileSystemPath.ComputerRootPath);
            Assert.Equal("CD-ROM", unreadyProps.ItemType);
            Assert.Equal("Not ready", unreadyProps.SizeDisplay);
            Assert.Equal("—", unreadyProps.ModifiedDisplay);

            var multiProps = new PropertiesDialogViewModel([cDrive, dDrive], FileSystemPath.ComputerRootPath);
            Assert.Equal("2 Drives Properties", multiProps.Title);
            Assert.Equal("2 drives", multiProps.ItemType);
            Assert.Equal($"{ByteSizeFormatter.Format(520 * GiB)} free of {ByteSizeFormatter.Format(1500 * GiB)}", multiProps.SizeDisplay);
            Assert.Equal("—", multiProps.ModifiedDisplay);

            return true;
        });
    }

    [Fact]
    public void SubmitEditablePathAsync_WhenResolutionFailsOnComputerRootOrOpenDirectory_DoesNotClaimNoDirectoryIsOpen()
    {
        const long GiB = 1024L * 1024 * 1024;
        var provider = CreateWindowsTreeProvider(
        [
            MakeDriveEntry(@"C:\", "Windows (C:)", "Windows", "Fixed", "NTFS", totalBytes: 500 * GiB, freeBytes: 120 * GiB),
        ]);

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null, ServerScopeKey.Local);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            // While on computer://, relative input and malformed computer://subpath fail without claiming no directory is open.
            vm.Left.NavigateToPath(FileSystemPath.ComputerRootPath);
            WaitUntil(() => vm.Left.CurrentPath == FileSystemPath.ComputerRootPath && !vm.Left.IsLoading);

            foreach (var badInput in new[] { "Users", "computer://subpath" })
            {
                vm.Left.BeginEditPath();
                vm.Left.EditablePathText = badInput;
                Assert.False(AwaitOnUiThread(vm.Left.SubmitEditablePathAsync()));
                Assert.True(vm.Left.HasError);
                Assert.Contains(badInput, vm.Left.ErrorMessage, StringComparison.Ordinal);
                Assert.Contains("This PC", vm.Left.ErrorMessage, StringComparison.Ordinal);
                Assert.DoesNotContain("no current directory is open", vm.Left.ErrorMessage, StringComparison.OrdinalIgnoreCase);
                vm.Left.CancelEditPath();
            }

            // While on a normal directory, malformed computer: input also does not claim no directory is open.
            vm.Left.NavigateToPath(@"C:\Users");
            WaitUntil(() => vm.Left.CurrentPath == @"C:\Users" && !vm.Left.IsLoading);

            vm.Left.BeginEditPath();
            vm.Left.EditablePathText = "computer:bad";
            Assert.False(AwaitOnUiThread(vm.Left.SubmitEditablePathAsync()));
            Assert.True(vm.Left.HasError);
            Assert.Contains("computer:bad", vm.Left.ErrorMessage, StringComparison.Ordinal);
            Assert.DoesNotContain("no current directory is open", vm.Left.ErrorMessage, StringComparison.OrdinalIgnoreCase);
            vm.Left.CancelEditPath();

            return true;
        });
    }

    [Fact]
    public void StatusBarViewModel_OnComputerRoot_FormatsDriveCountsInsteadOfFolderCounts()
    {
        const long GiB = 1024L * 1024 * 1024;
        var provider = CreateWindowsTreeProvider(
        [
            MakeDriveEntry(@"C:\", "Windows (C:)", "Windows", "Fixed", "NTFS", totalBytes: 500 * GiB, freeBytes: 120 * GiB),
            MakeDriveEntry(@"D:\", "Data (D:)", "Data", "Fixed", "NTFS", totalBytes: 1000 * GiB, freeBytes: 400 * GiB),
        ]);

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null, ServerScopeKey.Local);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            // Plural drives on computer://
            vm.Left.NavigateToPath(FileSystemPath.ComputerRootPath);
            WaitUntil(() => vm.Left.CurrentPath == FileSystemPath.ComputerRootPath && !vm.Left.IsLoading);
            Assert.Equal("2 drives", vm.StatusBar.SelectionSummaryText);

            // Filtered singular drive on computer://
            Assert.True(vm.Left.HandleText("Windows"));
            Assert.Equal("1 of 2 shown · 1 drive", vm.StatusBar.SelectionSummaryText);

            // Marked drive on computer://
            var cDrive = Assert.Single(vm.Left.Files);
            vm.Left.MarkedItems = new StaticQueryAdaptor([cDrive]);
            vm.Left.NotifyMarkedSelectionChanged();
            Assert.Equal("1 of 1 shown selected (2 total) (1 drive)", vm.StatusBar.SelectionSummaryText);

            // Clearing filter and marking
            vm.Left.MarkedItems = new StaticQueryAdaptor([]);
            vm.Left.NotifyMarkedSelectionChanged();
            vm.Left.ClearFilter();
            Assert.Equal("2 drives", vm.StatusBar.SelectionSummaryText);

            // Returning to a regular folder switches back to "folder" / "folders".
            vm.Left.NavigateToPath(@"C:\");
            WaitUntil(() => vm.Left.CurrentPath == @"C:\" && !vm.Left.IsLoading);
            Assert.Equal("1 folder", vm.StatusBar.SelectionSummaryText);

            return true;
        });
    }

    [Fact]
    public void MainViewModel_MenuBarAndPropertiesGating_RespectsHasActionableItemOnParentAndDrives()
    {
        const long GiB = 1024L * 1024 * 1024;
        var provider = CreateWindowsTreeProvider(
        [
            MakeDriveEntry(@"C:\", "Windows (C:)", "Windows", "Fixed", "NTFS", totalBytes: 500 * GiB, freeBytes: 120 * GiB),
        ]);

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                new DialogService(),
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local,
                isCompactMenuBarSupportedOverride: true);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            // 1. In C:\Users with ".." focused, Open is enabled while actionable item actions & Properties are disabled.
            vm.Left.NavigateToPath(@"C:\Users");
            WaitUntil(() => vm.Left.CurrentPath == @"C:\Users" && !vm.Left.IsLoading);
            var parentRow = Assert.IsType<ParentDirectoryFileViewModel>(vm.Left.Files.First(f => f is ParentDirectoryFileViewModel));
            vm.Left.PickedItems = new StaticQueryAdaptor([parentRow]);
            vm.Left.CursorItem = parentRow;

            Assert.True(vm.Left.HasActivatableItem);
            Assert.False(vm.Left.HasActionableItem);
            Assert.False(vm.ShowPropertiesCommand.CanExecute(null));

            var parentFileMenu = vm.BuildMenuBarSpecs().Single(s => s.Header == "File").Children;
            var parentEditMenu = vm.BuildMenuBarSpecs().Single(s => s.Header == "Edit").Children;
            Assert.True(parentFileMenu.Single(c => c.Header == "Open").IsEnabled);
            foreach (var header in new[] { "Copy to Other Pane", "Move to Other Pane", "Rename...", "Delete", "Delete Permanently", "Properties" })
            {
                Assert.False(parentFileMenu.Single(c => c.Header == header).IsEnabled);
            }
            foreach (var header in new[] { "Cut", "Copy", "Copy Path(s)" })
            {
                Assert.False(parentEditMenu.Single(c => c.Header == header).IsEnabled);
            }

            // 2. In computer:// with a drive focused, Properties and Copy Path(s) stay enabled while mutating items stay disabled.
            vm.Left.NavigateToPath(FileSystemPath.ComputerRootPath);
            WaitUntil(() => vm.Left.CurrentPath == FileSystemPath.ComputerRootPath && !vm.Left.IsLoading);
            var driveRow = Assert.IsType<DriveFileViewModel>(vm.Left.Files.Single());
            vm.Left.PickedItems = new StaticQueryAdaptor([driveRow]);
            vm.Left.CursorItem = driveRow;

            Assert.True(vm.Left.HasActionableItem);
            Assert.True(vm.ShowPropertiesCommand.CanExecute(null));

            var driveFileMenu = vm.BuildMenuBarSpecs().Single(s => s.Header == "File").Children;
            var driveEditMenu = vm.BuildMenuBarSpecs().Single(s => s.Header == "Edit").Children;
            Assert.True(driveFileMenu.Single(c => c.Header == "Open").IsEnabled);
            Assert.True(driveFileMenu.Single(c => c.Header == "Properties").IsEnabled);
            Assert.True(driveEditMenu.Single(c => c.Header == "Copy Path(s)").IsEnabled);
            foreach (var header in new[] { "Copy to Other Pane", "Move to Other Pane", "Rename...", "Delete", "Delete Permanently" })
            {
                Assert.False(driveFileMenu.Single(c => c.Header == header).IsEnabled);
            }
            foreach (var header in new[] { "Cut", "Copy" })
            {
                Assert.False(driveEditMenu.Single(c => c.Header == header).IsEnabled);
            }

            return true;
        });
    }

    [Fact]
    public void PathBreadcrumbBar_WhenAtComputerRoot_RendersThisPcRootBreadcrumb()
    {
        const long GiB = 1024L * 1024 * 1024;
        var provider = CreateWindowsTreeProvider(
        [
            MakeDriveEntry(@"C:\", "Windows (C:)", "Windows", "Fixed", "NTFS", totalBytes: 500 * GiB, freeBytes: 120 * GiB),
        ]);

        var result = _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null, ServerScopeKey.Local);
            var view = new MainView { DataContext = vm, Width = 1024, Height = 640 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.NavigateToPath(FileSystemPath.ComputerRootPath);
            WaitUntil(() => vm.Left.CurrentPath == FileSystemPath.ComputerRootPath && !vm.Left.IsLoading);
            Dispatcher.UIThread.RunJobs();

            var leftPane = view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == "LeftPane");
            var breadcrumbBar = leftPane.GetVisualDescendants().OfType<PathBreadcrumbBar>().Single();
            var rootGroup = breadcrumbBar.FindControl<Border>("RootDriveSplitGroup")!;
            var rootLabel = breadcrumbBar.FindControl<TextBlock>("RootDriveLabelText")!;
            var segmentsPanel = breadcrumbBar.FindControl<StackPanel>("SegmentsPanel")!;
            var trailingChevron = breadcrumbBar.FindControl<Viewbox>("RootTrailingChevron")!;

            var snapshot = (
                rootGroupVisible: rootGroup.IsVisible,
                rootLabelText: rootLabel.Text,
                rootWeight: rootLabel.FontWeight,
                childCount: segmentsPanel.Children.Count,
                trailingVisible: trailingChevron.IsVisible);

            view.Close();
            return snapshot;
        });

        Assert.True(result.rootGroupVisible);
        Assert.Equal("This PC", result.rootLabelText);
        Assert.Equal(FontWeight.SemiBold, result.rootWeight);
        Assert.Equal(0, result.childCount);
        Assert.False(result.trailingVisible);
    }

    [ServerHostFact(Timeout = 30000)]
    public async Task FileGrpcClient_ComputerRoot_RoundTripsDriveVolumeMetadataAndUnelidedFullPaths()
    {
        var provider = new LocalFileProvider
        {
            IsWindowsHost = true,
            DriveEnumeratorOverride = () =>
            [
                new DriveVolume(@"C:\", @"C:\", "Windows", "Fixed", 500_000_000_000L, 120_000_000_000L, true, "NTFS"),
                new DriveVolume(@"F:\", @"F:\", string.Empty, "CDRom", null, null, false, string.Empty),
            ],
        };

        var socketDir = ChannelHelper.ChooseSocketDirectory(
            Path.GetTempPath(),
            OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp",
            $"cc-thispc-{Guid.NewGuid():N}"[..20]);
        System.IO.Directory.CreateDirectory(socketDir);
        var socketPath = Path.Combine(socketDir, "s.sock");
        try
        {
            using var certs = EphemeralCertificateSet.Generate();
            await using var app = await StartInProcessUdsMtlsServerAsync(socketPath, certs, provider);
            using var channel = CreateUdsMtlsChannel(socketPath, certs);
            using var client = new FileGrpcClient(channel, $"in-process UDS '{socketPath}'");

            var listing = await client.GetDirectoryListing(FileSystemPath.ComputerRootPath);
            Assert.Equal(FileSystemPath.ComputerRootPath, listing.FullPath);
            Assert.Null(listing.ParentPath);
            Assert.Equal(2, listing.Entries.Count);

            var cDrive = listing.Entries[0];
            Assert.Equal("Windows (C:)", cDrive.Name);
            Assert.Equal(@"C:\", cDrive.FullPath);
            Assert.NotNull(cDrive.Directory?.DriveInfo);
            Assert.Equal("Windows", cDrive.Directory.DriveInfo.Label);
            Assert.Equal("Fixed", cDrive.Directory.DriveInfo.DriveType);
            Assert.Equal("NTFS", cDrive.Directory.DriveInfo.FileSystem);
            Assert.True(cDrive.Directory.DriveInfo.HasTotalBytes);
            Assert.Equal(500_000_000_000L, cDrive.Directory.DriveInfo.TotalBytes);
            Assert.True(cDrive.Directory.DriveInfo.HasFreeBytes);
            Assert.Equal(120_000_000_000L, cDrive.Directory.DriveInfo.FreeBytes);
            Assert.True(cDrive.Directory.DriveInfo.IsReady);

            var fDrive = listing.Entries[1];
            Assert.Equal("CD-ROM (F:)", fDrive.Name);
            Assert.Equal(@"F:\", fDrive.FullPath);
            Assert.NotNull(fDrive.Directory?.DriveInfo);
            Assert.False(fDrive.Directory.DriveInfo.IsReady);
            Assert.False(fDrive.Directory.DriveInfo.HasTotalBytes);
            Assert.False(fDrive.Directory.DriveInfo.HasFreeBytes);

            var drives = await client.GetDrives();
            Assert.Equal(2, drives.Count);
            Assert.Equal("NTFS", drives[0].FileSystem);

            var space = await client.GetVolumeSpace(FileSystemPath.ComputerRootPath);
            Assert.Null(space);
        }
        finally
        {
            try
            {
                if (System.IO.Directory.Exists(socketDir))
                {
                    System.IO.Directory.Delete(socketDir, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static FileOrDirectory MakeDriveEntry(
        string rootPath,
        string displayName,
        string label,
        string driveType,
        string fileSystem,
        long? totalBytes,
        long? freeBytes,
        bool isReady = true)
    {
        var info = new DriveVolumeMetadata
        {
            Label = label,
            DriveType = driveType,
            FileSystem = fileSystem,
            IsReady = isReady,
        };
        if (totalBytes.HasValue)
        {
            info.TotalBytes = totalBytes.Value;
        }
        if (freeBytes.HasValue)
        {
            info.FreeBytes = freeBytes.Value;
        }

        return new FileOrDirectory
        {
            Name = displayName,
            FullPath = rootPath,
            LastWriteTime = Timestamp.FromDateTime(DateTime.UnixEpoch),
            Directory = new CrabCommander.Directory
            {
                DriveInfo = info,
            },
        };
    }

    private static WindowsTreeProvider CreateWindowsTreeProvider(
        IReadOnlyList<FileOrDirectory> computerEntries,
        IReadOnlyList<DriveVolume>? drives = null)
    {
        var now = Timestamp.FromDateTime(new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc));
        var resolvedDrives = drives ??
        [
            new DriveVolume(@"C:\", @"C:\", "Windows", "Fixed", 500_000_000_000L, 120_000_000_000L, true, "NTFS"),
            new DriveVolume(@"D:\", @"D:\", "Data", "Fixed", 1_000_000_000_000L, 400_000_000_000L, true, "NTFS"),
        ];

        var listings = new Dictionary<string, DirectoryListing>(StringComparer.OrdinalIgnoreCase)
        {
            [FileSystemPath.ComputerRootPath] = new(FileSystemPath.ComputerRootPath, null, computerEntries),
            [@"C:\"] = new(@"C:\", FileSystemPath.ComputerRootPath,
            [
                new FileOrDirectory
                {
                    Name = "Users",
                    FullPath = @"C:\Users",
                    LastWriteTime = now,
                    Directory = new CrabCommander.Directory(),
                },
            ]),
            [@"C:\Users"] = new(@"C:\Users", @"C:\",
            [
                new FileOrDirectory
                {
                    Name = "readme.txt",
                    FullPath = @"C:\Users\readme.txt",
                    LastWriteTime = now,
                    File = new PlainFile { SizeBytes = 42 },
                },
            ]),
        };

        return new WindowsTreeProvider(listings, resolvedDrives);
    }

    private static void WaitUntil(Func<bool> condition, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition())
            {
                return;
            }

            Thread.Sleep(10);
        }

        Dispatcher.UIThread.RunJobs();
        Assert.True(condition(), $"Condition was not met within {timeoutMs}ms.");
    }

    private sealed class GatedListingProvider(IFileProvider inner) : IFileProvider
    {
        private TaskCompletionSource<bool>? _gate;

        public void GateNextListing() =>
            _gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseGate()
        {
            var gate = Interlocked.Exchange(ref _gate, null);
            gate?.TrySetResult(true);
        }

        public Task Connect() => inner.Connect();
        public string GetDefaultPathSync() => inner.GetDefaultPathSync();
        public Task<string> GetDefaultPath() => inner.GetDefaultPath();
        public Task<string> GetDefaultPath(CancellationToken cancellationToken) => inner.GetDefaultPath(cancellationToken);
        public Task<IReadOnlyList<DriveVolume>> GetDrives() => inner.GetDrives();
        public Task<IReadOnlyList<DriveVolume>> GetDrives(CancellationToken cancellationToken) => inner.GetDrives(cancellationToken);
        public Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) => inner.GetFiles(fullPath);
        public Task<DirectoryListing> GetDirectoryListing(string fullPath) => inner.GetDirectoryListing(fullPath);

        public async Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken)
        {
            var gate = Volatile.Read(ref _gate);
            if (gate is not null)
            {
                await gate.Task.WaitAsync(cancellationToken);
            }

            return await inner.GetDirectoryListing(fullPath, cancellationToken);
        }

        public Task<TransferResult> TransferFiles(
            TransferRequest request,
            IProgress<TransferProgress>? progress = null,
            CancellationToken cancellationToken = default) =>
            inner.TransferFiles(request, progress, cancellationToken);

        public Task<string> CreateDirectory(string parentPath, string name, CancellationToken cancellationToken = default) =>
            inner.CreateDirectory(parentPath, name, cancellationToken);

        public Task<string> Rename(string sourceFullPath, string newName, CancellationToken cancellationToken = default) =>
            inner.Rename(sourceFullPath, newName, cancellationToken);

        public Task<DeleteResult> DeleteFiles(
            DeleteRequest request,
            IProgress<DeleteProgress>? progress = null,
            CancellationToken cancellationToken = default) =>
            inner.DeleteFiles(request, progress, cancellationToken);

        public Task<TreeSizeSummary> CalculateSize(
            IReadOnlyList<string> fullPaths,
            IProgress<TreeSizeSummary>? progress = null,
            CancellationToken cancellationToken = default) =>
            inner.CalculateSize(fullPaths, progress, cancellationToken);

        public Task<VolumeSpaceInfo?> GetVolumeSpace(string path, CancellationToken cancellationToken = default) =>
            inner.GetVolumeSpace(path, cancellationToken);

        public Task<FileRangeResult> ReadFileRange(
            string fullPath,
            long offset,
            int length,
            CancellationToken cancellationToken = default) =>
            inner.ReadFileRange(fullPath, offset, length, cancellationToken);
    }

    private sealed class WindowsTreeProvider(
        IReadOnlyDictionary<string, DirectoryListing> listings,
        IReadOnlyList<DriveVolume> drives) : IFileProvider
    {
        private readonly FakeFileProvider _inner = new([]);

        public List<TransferRequest> Transfers => _inner.Transfers;
        public List<(string ParentPath, string Name)> CreatedDirectories => _inner.CreatedDirectories;
        public List<(string SourceFullPath, string NewName)> RenamedEntries => _inner.RenamedEntries;
        public List<DeleteRequest> DeleteRequests => _inner.DeleteRequests;

        public Task Connect() => _inner.Connect();

        public string GetDefaultPathSync() => @"C:\Users";

        public Task<string> GetDefaultPath() => Task.FromResult(@"C:\Users");

        public Task<string> GetDefaultPath(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(@"C:\Users");
        }

        public Task<IReadOnlyList<DriveVolume>> GetDrives() => Task.FromResult(drives);

        public Task<IReadOnlyList<DriveVolume>> GetDrives(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(drives);
        }

        public Task<DirectoryListing> GetDirectoryListing(string fullPath)
        {
            if (FileSystemPath.IsComputerRoot(fullPath)
                && listings.TryGetValue(FileSystemPath.ComputerRootPath, out var pcListing))
            {
                return Task.FromResult(pcListing);
            }

            return listings.TryGetValue(fullPath, out var listing)
                ? Task.FromResult(listing)
                : Task.FromResult(new DirectoryListing(fullPath, FileSystemPath.GetParentDirectory(fullPath), []));
        }

        public Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return GetDirectoryListing(fullPath);
        }

        public async Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) =>
            (await GetDirectoryListing(fullPath)).Entries;

        public Task<TransferResult> TransferFiles(
            TransferRequest request,
            IProgress<TransferProgress>? progress = null,
            CancellationToken cancellationToken = default) =>
            _inner.TransferFiles(request, progress, cancellationToken);

        public Task<string> CreateDirectory(string parentPath, string name, CancellationToken cancellationToken = default) =>
            _inner.CreateDirectory(parentPath, name, cancellationToken);

        public Task<string> Rename(string sourceFullPath, string newName, CancellationToken cancellationToken = default) =>
            _inner.Rename(sourceFullPath, newName, cancellationToken);

        public Task<DeleteResult> DeleteFiles(
            DeleteRequest request,
            IProgress<DeleteProgress>? progress = null,
            CancellationToken cancellationToken = default) =>
            _inner.DeleteFiles(request, progress, cancellationToken);

        public Task<TreeSizeSummary> CalculateSize(
            IReadOnlyList<string> fullPaths,
            IProgress<TreeSizeSummary>? progress = null,
            CancellationToken cancellationToken = default) =>
            _inner.CalculateSize(fullPaths, progress, cancellationToken);

        public Task<VolumeSpaceInfo?> GetVolumeSpace(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult(DriveVolumeMatcher.ResolveVolumeSpaceFromDrives(path, drives));

        public Task<FileRangeResult> ReadFileRange(
            string fullPath,
            long offset,
            int length,
            CancellationToken cancellationToken = default) =>
            _inner.ReadFileRange(fullPath, offset, length, cancellationToken);
    }

    private sealed class StubClipboardService : IFileClipboardService
    {
        public FileClipboardPayload? Payload { get; set; }
        public FileClipboardPayload? CurrentInAppPayload => Payload;
        public string? Text { get; set; }
        public event EventHandler? Changed;

        public Task SetFilesAsync(IReadOnlyList<string> paths, TransferKind kind, string serverKey, bool writeToOsClipboard)
        {
            Payload = new FileClipboardPayload(paths, kind, serverKey);
            Changed?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }

        public Task<FileClipboardPayload?> GetFilesAsync(string currentServerKey, bool readFromOsClipboard) =>
            Task.FromResult(Payload);

        public Task<bool> SetTextAsync(string text)
        {
            Text = text;
            return Task.FromResult(true);
        }

        public Task<string?> GetTextAsync() => Task.FromResult(Text);

        public Task ClearFilesAsync()
        {
            Payload = null;
            Changed?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }
    }

    private sealed class SpyPlatformIntegrationService : IPlatformIntegrationService
    {
        public int OpenWithCalls { get; private set; }
        public int OpenTerminalCalls { get; private set; }

        public bool IsLocalPathSupported(IFileProvider? provider) => true;

        public Task<PlatformActionResult> OpenWithAsync(
            string path,
            bool isLocal,
            Func<IReadOnlyList<AppLauncherOption>, Task<AppLauncherOption?>> fallbackPicker)
        {
            OpenWithCalls++;
            return Task.FromResult(new PlatformActionResult(PlatformActionOutcome.NativeSucceeded));
        }

        public Task<PlatformActionResult> ShowPropertiesAsync(
            IReadOnlyList<FileViewModel> items,
            bool isLocal,
            Func<Task> fallbackProperties) =>
            Task.FromResult(new PlatformActionResult(PlatformActionOutcome.NativeSucceeded));

        public Task<PlatformActionResult> OpenTerminalHereAsync(string directoryPath, bool isLocal)
        {
            OpenTerminalCalls++;
            return Task.FromResult(new PlatformActionResult(PlatformActionOutcome.NativeSucceeded));
        }
    }

    private sealed class StubServerCallContext : ServerCallContext
    {
        protected override string MethodCore => "ThisPcTest";
        protected override string HostCore => "localhost";
        protected override string PeerCore => "127.0.0.1";
        protected override DateTime DeadlineCore => DateTime.UtcNow.AddMinutes(1);
        protected override Metadata RequestHeadersCore { get; } = [];
        protected override CancellationToken CancellationTokenCore => CancellationToken.None;
        protected override Metadata ResponseTrailersCore { get; } = [];
        protected override Status StatusCore { get; set; }
        protected override WriteOptions? WriteOptionsCore { get; set; }
        protected override AuthContext AuthContextCore => new(null, new Dictionary<string, List<AuthProperty>>());

        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options)
            => throw new NotSupportedException();

        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders)
            => Task.CompletedTask;
    }

    private static async Task<WebApplication> StartInProcessUdsMtlsServerAsync(
        string socketPath,
        EphemeralCertificateSet certs,
        IFileProvider provider)
    {
        using var clientCert = EphemeralCertificateSet.LoadCertificate(certs.ClientCertificatePem);
        var expectedClientPin = PeerCertificateValidation.ComputeSubjectPublicKeyInfoPin(clientCert);
        var serverCert = EphemeralCertificateSet.LoadServerCertificate(certs.ServerCertificatePem, certs.ServerPrivateKeyPem);

        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore();
        builder.Services.AddRoutingCore();
        builder.Services.AddGrpc(o =>
        {
            o.CompressionProviders.Clear();
            foreach (var p in ChannelHelper.CreateCompressionProviders())
            {
                o.CompressionProviders.Add(p);
            }
        });
        builder.Services.AddSingleton(provider);
        builder.Logging.ClearProviders();

        builder.WebHost.ConfigureKestrel(options =>
        {
            options.ListenUnixSocket(socketPath, listenOptions =>
            {
                listenOptions.Protocols = HttpProtocols.Http2;
                listenOptions.UseHttps(httpsOptions =>
                {
                    httpsOptions.ServerCertificate = serverCert;
                    httpsOptions.SslProtocols = TlsSecurityPolicy.AllowedProtocols;
                    httpsOptions.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                    httpsOptions.ClientCertificateValidation = (certificate, _, _) =>
                        PeerCertificateValidation.IsExpectedPeer(
                            certificate,
                            expectedClientPin,
                            PeerCertificateValidation.ClientAuthenticationEku,
                            DateTime.UtcNow);
                });
            });
        });

        var app = builder.Build();
        app.MapGrpcService<FileGrpcServer>();
        app.Lifetime.ApplicationStopped.Register(serverCert.Dispose);
        await app.StartAsync();
        return app;
    }

    private static GrpcChannel CreateUdsMtlsChannel(string socketPath, EphemeralCertificateSet certs)
    {
        var factory = new UnixDomainSocketsConnectionFactory(new UnixDomainSocketEndPoint(socketPath));
        var handler = ChannelHelper.CreateTlsHandler(certs);
        handler.ConnectCallback = factory.ConnectAsync;
        return GrpcChannel.ForAddress("https://localhost", new GrpcChannelOptions
        {
            HttpHandler = handler,
            MaxReceiveMessageSize = ChannelHelper.DefaultMaxReceiveMessageSize,
            CompressionProviders = ChannelHelper.CreateCompressionProviders(),
        });
    }

    private sealed class StaticQueryAdaptor(IEnumerable<FileViewModel> items) : IQueryAdaptor<FileViewModel>
    {
        private readonly IReadOnlyList<FileViewModel> _items = items.ToList();
        public IEnumerable<FileViewModel> GetItems() => _items;
    }
}
