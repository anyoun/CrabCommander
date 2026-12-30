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
using System.Threading;
using System.Threading.Tasks;
using CrabCommander.Common;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Server;
using CrabCommander.UI.ViewModels;
using Grpc.Core;
using Xunit;

namespace CrabCommander.Tests;

using Directory = System.IO.Directory;

/// <summary>
/// Unit coverage for path-scoped <see cref="IFileProvider.GetVolumeSpace"/> across
/// <see cref="LocalFileProvider"/>, <see cref="FakeFileProvider"/>, <see cref="InMemoryFileProvider"/>,
/// and <see cref="FileGrpcServer"/>.
/// </summary>
public class VolumeSpaceTests : IDisposable
{
    private readonly string _root;
    private readonly LocalFileProvider _provider = new();

    public VolumeSpaceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"CrabCommander.VolumeSpace.{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task LocalFileProvider_RealTempDirectory_ReturnsValidVolumeSpace()
    {
        var space = await _provider.GetVolumeSpace(_root);

        Assert.NotNull(space);
        Assert.False(string.IsNullOrWhiteSpace(space!.RootPath));
        Assert.True(space.TotalBytes > 0);
        Assert.InRange(space.FreeBytes, 0L, space.TotalBytes);
    }

    [Fact]
    public async Task LocalFileProvider_NestedFileAndNonexistentChild_ResolvesParentMountSpace()
    {
        var dirSpace = await _provider.GetVolumeSpace(_root);
        Assert.NotNull(dirSpace);

        var filePath = Path.Combine(_root, "sample.txt");
        await File.WriteAllTextAsync(filePath, "hello");

        var fileSpace = await _provider.GetVolumeSpace(filePath);
        Assert.NotNull(fileSpace);
        Assert.Equal(dirSpace!.RootPath, fileSpace!.RootPath);
        Assert.Equal(dirSpace.TotalBytes, fileSpace.TotalBytes);
        Assert.InRange(fileSpace.FreeBytes, 0L, fileSpace.TotalBytes);

        var nonexistentChild = Path.Combine(_root, "not-created-yet", "nested", "artifact.bin");
        var missingSpace = await _provider.GetVolumeSpace(nonexistentChild);
        Assert.NotNull(missingSpace);
        Assert.Equal(dirSpace.RootPath, missingSpace!.RootPath);
        Assert.Equal(dirSpace.TotalBytes, missingSpace.TotalBytes);
        Assert.InRange(missingSpace.FreeBytes, 0L, missingSpace.TotalBytes);
    }

    [Fact]
    public async Task LocalFileProvider_SymlinkToDirectory_ReturnsTargetVolumeInfo()
    {
        var targetDir = Path.Combine(_root, "target");
        Directory.CreateDirectory(targetDir);
        var linkPath = Path.Combine(_root, "link-to-target");

        try
        {
            Directory.CreateSymbolicLink(linkPath, targetDir);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            // Windows without Developer Mode or restricted environments may disallow symlink creation.
            return;
        }

        var targetSpace = await _provider.GetVolumeSpace(targetDir);
        var linkSpace = await _provider.GetVolumeSpace(linkPath);
        var nestedThroughLink = await _provider.GetVolumeSpace(Path.Combine(linkPath, "future-subdir", "file.txt"));

        Assert.NotNull(targetSpace);
        Assert.NotNull(linkSpace);
        Assert.NotNull(nestedThroughLink);
        Assert.False(string.IsNullOrWhiteSpace(linkSpace!.RootPath));
        Assert.Equal(targetSpace!.RootPath, linkSpace.RootPath);
        Assert.Equal(targetSpace.TotalBytes, linkSpace.TotalBytes);
        Assert.InRange(linkSpace.FreeBytes, 0L, linkSpace.TotalBytes);
        Assert.Equal(targetSpace.RootPath, nestedThroughLink!.RootPath);
        Assert.Equal(targetSpace.TotalBytes, nestedThroughLink.TotalBytes);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("invalid\0path")]
    public async Task LocalFileProvider_EmptyOrInvalidPath_ReturnsNull(string path)
    {
        var space = await _provider.GetVolumeSpace(path);
        Assert.Null(space);
    }

    [Fact]
    public async Task LocalFileProvider_NullPath_ReturnsNull()
    {
        var space = await _provider.GetVolumeSpace(null!);
        Assert.Null(space);
    }

    [Fact]
    public async Task FakeFileProvider_UsesLongestPrefixDriveMatch()
    {
        var fake = new FakeFileProvider([])
        {
            Drives =
            [
                new DriveVolume("/", "/", "Root", "Fixed", 100_000, 40_000, true),
                new DriveVolume("/mnt/projects", "/mnt/projects", "Projects", "Fixed", 500_000, 250_000, true),
                new DriveVolume("/mnt/unready", "/mnt/unready", "Unready", "Removable", 900_000, 900_000, false),
                new DriveVolume("/mnt/nocap", "/mnt/nocap", "NoCap", "Network", null, null, true),
                new DriveVolume(@"D:\", @"D:\", "Data", "Fixed", 1_000_000, 300_000, true),
            ],
        };

        var projectsSpace = await fake.GetVolumeSpace("/mnt/projects/app/src");
        Assert.Equal(new VolumeSpaceInfo("/mnt/projects", 500_000, 250_000), projectsSpace);

        // Segment boundaries prevent /mnt/projects from matching /mnt/projects-other.
        var siblingSpace = await fake.GetVolumeSpace("/mnt/projects-other/app");
        Assert.Equal(new VolumeSpaceInfo("/", 100_000, 40_000), siblingSpace);

        // Unready and zero/null-capacity mounts are skipped in favor of parent ready mount.
        var unreadyFallback = await fake.GetVolumeSpace("/mnt/unready/file.txt");
        Assert.Equal(new VolumeSpaceInfo("/", 100_000, 40_000), unreadyFallback);

        var noCapFallback = await fake.GetVolumeSpace("/mnt/nocap/file.txt");
        Assert.Equal(new VolumeSpaceInfo("/", 100_000, 40_000), noCapFallback);

        var windowsSpace = await fake.GetVolumeSpace(@"d:\backups\2026");
        Assert.Equal(new VolumeSpaceInfo(@"D:\", 1_000_000, 300_000), windowsSpace);

        Assert.Null(await fake.GetVolumeSpace(string.Empty));
    }

    [Fact]
    public void DriveVolumeMatcher_HandlesDriveLettersUncPathsAndMatchesDrivePickerParity()
    {
        IReadOnlyList<DriveVolume> drives =
        [
            new DriveVolume("/", "/", "Root", "Fixed", 100_000, 40_000, true),
            new DriveVolume("/mnt/data", "/mnt/data", "Data", "Fixed", 500_000, 200_000, true),
            new DriveVolume(@"C:\", @"C:\", "Windows", "Fixed", 800_000, 400_000, true),
            new DriveVolume(@"\\fileserver\share", @"\\fileserver\share", "Share", "Network", 900_000, 300_000, true),
        ];

        // Bare drive letter "C:" matches "C:\" in both matcher and DrivePickerViewModel
        Assert.Equal(2, DriveVolumeMatcher.FindLongestPrefixIndex("C:", drives));
        Assert.Equal(2, DrivePickerViewModel.FindCurrentDriveIndex("C:", drives));
        Assert.Equal(2, DriveVolumeMatcher.FindLongestPrefixIndex(@"c:\Users\deploy", drives));
        Assert.Equal(2, DrivePickerViewModel.FindCurrentDriveIndex(@"c:\Users\deploy", drives));

        // UNC paths match case-insensitively with segment boundaries
        Assert.Equal(3, DriveVolumeMatcher.FindLongestPrefixIndex(@"\\FILESERVER\Share\Projects", drives));
        Assert.Equal(3, DrivePickerViewModel.FindCurrentDriveIndex(@"\\FILESERVER\Share\Projects", drives));
        Assert.Equal(-1, DriveVolumeMatcher.FindLongestPrefixIndex(@"\\fileserver\share2\file", drives));

        // Unix segment boundaries
        Assert.Equal(1, DriveVolumeMatcher.FindLongestPrefixIndex("/mnt/data/logs", drives));
        Assert.Equal(0, DriveVolumeMatcher.FindLongestPrefixIndex("/mnt/database/logs", drives));
    }

    [Fact]
    public async Task FakeFileProvider_UsesVolumeSpaceResolverWhenConfigured()
    {
        var fake = new FakeFileProvider([])
        {
            Drives =
            [
                new DriveVolume("/", "/", "Root", "Fixed", 100_000, 40_000, true),
            ],
            VolumeSpaceResolver = path => path.StartsWith("/custom", StringComparison.Ordinal)
                ? new VolumeSpaceInfo("/custom", 800_000, 123_456)
                : null,
        };

        Assert.Equal(new VolumeSpaceInfo("/custom", 800_000, 123_456), await fake.GetVolumeSpace("/custom/file"));
        Assert.Null(await fake.GetVolumeSpace("/other/file"));
    }

    [Fact]
    public async Task InMemoryFileProvider_DefaultDrivesWithoutCapacity_ReturnsNull()
    {
        var provider = new InMemoryFileProvider(Path.Combine(_root, "missing-filesystem.yaml"));
        Assert.Null(await provider.GetVolumeSpace("/"));
        Assert.Null(await provider.GetVolumeSpace("/Users/neo"));
        Assert.Null(await provider.GetVolumeSpace(""));
    }

    [Fact]
    public async Task FileGrpcServer_GetVolumeSpace_MapsPresentAndUnavailable()
    {
        var fake = new FakeFileProvider([])
        {
            VolumeSpaceResolver = path => path == "/mnt/data"
                ? new VolumeSpaceInfo("/mnt/data", 2_000_000, 750_000)
                : null,
        };
        var grpcServer = new FileGrpcServer(fake);

        var present = await grpcServer.GetVolumeSpace(
            new GetVolumeSpaceRequest { Path = "/mnt/data" },
            new StubServerCallContext());
        Assert.True(present.HasAvailable && present.Available);
        Assert.Equal("/mnt/data", present.RootPath);
        Assert.Equal(2_000_000L, present.TotalBytes);
        Assert.Equal(750_000L, present.FreeBytes);

        var missing = await grpcServer.GetVolumeSpace(
            new GetVolumeSpaceRequest { Path = "/missing" },
            new StubServerCallContext());
        Assert.True(missing.HasAvailable);
        Assert.False(missing.Available);
    }

    private sealed class StubServerCallContext : ServerCallContext
    {
        protected override string MethodCore => "GetVolumeSpace";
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
}

[Collection(UdsServerCollection.Name)]
public class VolumeSpaceGrpcTests : IDisposable
{
    private readonly string _root;

    public VolumeSpaceGrpcTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"CrabCommander.VolumeSpaceGrpc.{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
        }
    }

    [ServerHostFact(Timeout = 60000)]
    public async Task Uds_GetVolumeSpace_ReturnsValidSpaceForTempDirectory()
    {
        using var server = ServerHandle.CreateLocalServer();
        using var client = FileGrpcClient.CreateLocalClient(server.Certificates);
        await client.Connect();

        var space = await client.GetVolumeSpace(_root);

        Assert.NotNull(space);
        Assert.False(string.IsNullOrWhiteSpace(space!.RootPath));
        Assert.True(space.TotalBytes > 0);
        Assert.InRange(space.FreeBytes, 0L, space.TotalBytes);
    }

    [ServerHostFact(Timeout = 60000)]
    public async Task Tcp_GetVolumeSpace_ReturnsValidSpaceAndHandlesEmptyPath()
    {
        using var server = ServerHandle.CreateTcpServer(0);
        await server.WaitForReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        var port = Assert.IsType<int>(server.BoundTcpPort);

        using var client = FileGrpcClient.CreateRemoteClient(
            new Uri($"https://127.0.0.1:{port}"),
            server.Certificates,
            server);
        await client.Connect();

        var childPath = Path.Combine(_root, "not-yet-created", "file.txt");
        var space = await client.GetVolumeSpace(childPath);

        Assert.NotNull(space);
        Assert.False(string.IsNullOrWhiteSpace(space!.RootPath));
        Assert.True(space.TotalBytes > 0);
        Assert.InRange(space.FreeBytes, 0L, space.TotalBytes);

        Assert.Null(await client.GetVolumeSpace(string.Empty));
    }
}
