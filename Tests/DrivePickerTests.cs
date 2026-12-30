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
using System.Reactive.Disposables;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Server;
using CrabCommander.Common.Settings;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// Covers cross-platform <see cref="LocalFileProvider.ShouldIncludeDrive"/> filtering,
/// gRPC <c>GetDrives</c> round-trip serialization, <see cref="DrivePickerViewModel"/> capacity &amp;
/// prefix logic, and headless <c>Alt+F1</c>/<c>Alt+F2</c>/letter-jump UI behavior.
/// </summary>
[Collection(HeadlessAvaloniaCollection.Name)]
public class DrivePickerTests
{
    private readonly HeadlessAvaloniaFixture _avalonia;

    public DrivePickerTests(HeadlessAvaloniaFixture avalonia)
    {
        _avalonia = avalonia;
    }

    [Fact]
    public void ShouldIncludeDrive_FiltersPseudoFilesystems_AcrossPlatforms()
    {
        // Windows: ready drives included, unready optical/card slots excluded.
        Assert.True(LocalFileProvider.ShouldIncludeDrive(@"C:\", "NTFS", System.IO.DriveType.Fixed, true, isWindows: true, isMacOs: false));
        Assert.False(LocalFileProvider.ShouldIncludeDrive(@"E:\", string.Empty, System.IO.DriveType.CDRom, false, isWindows: true, isMacOs: false));

        // Linux: root '/' is always included even inside container overlay mounts.
        Assert.True(LocalFileProvider.ShouldIncludeDrive("/", "overlay", System.IO.DriveType.Fixed, true, isWindows: false, isMacOs: false));

        // Linux: pseudo filesystems and synthetic mounts are excluded.
        Assert.False(LocalFileProvider.ShouldIncludeDrive("/proc", "proc", System.IO.DriveType.Fixed, true, isWindows: false, isMacOs: false));
        Assert.False(LocalFileProvider.ShouldIncludeDrive("/sys/fs/cgroup", "cgroup2", System.IO.DriveType.Fixed, true, isWindows: false, isMacOs: false));
        Assert.False(LocalFileProvider.ShouldIncludeDrive("/dev/shm", "tmpfs", System.IO.DriveType.Ram, true, isWindows: false, isMacOs: false));
        Assert.False(LocalFileProvider.ShouldIncludeDrive("/snap/core22/123", "squashfs", System.IO.DriveType.Fixed, true, isWindows: false, isMacOs: false));
        Assert.False(LocalFileProvider.ShouldIncludeDrive("/run/user/1000", "tmpfs", System.IO.DriveType.Fixed, true, isWindows: false, isMacOs: false));

        // Linux: genuine mounted drives and desktop removable /run/media/* mounts are included; snapshots & container internals excluded.
        Assert.True(LocalFileProvider.ShouldIncludeDrive("/mnt/data", "ext4", System.IO.DriveType.Fixed, true, isWindows: false, isMacOs: false));
        Assert.True(LocalFileProvider.ShouldIncludeDrive("/run/media/will/USB-Backup", "exfat", System.IO.DriveType.Removable, true, isWindows: false, isMacOs: false));
        Assert.False(LocalFileProvider.ShouldIncludeDrive("/tank/.zfs/snapshot/2026-11-29", "zfs", System.IO.DriveType.Fixed, true, isWindows: false, isMacOs: false));
        Assert.False(LocalFileProvider.ShouldIncludeDrive("/home/.snapshots/42/snapshot", "btrfs", System.IO.DriveType.Fixed, true, isWindows: false, isMacOs: false));
        Assert.False(LocalFileProvider.ShouldIncludeDrive("/var/lib/docker/overlay2", "ext4", System.IO.DriveType.Fixed, true, isWindows: false, isMacOs: false));
        Assert.False(LocalFileProvider.ShouldIncludeDrive("/etc/hosts", "ext4", System.IO.DriveType.Fixed, true, isWindows: false, isMacOs: false));

        // Sort tier puts '/' and Windows roots first, user/removable mounts next, and long/deep paths last.
        Assert.Equal(0, LocalFileProvider.GetDriveSortTier(new DriveVolume("/", "/", "", "Fixed", null, null, true)));
        Assert.Equal(1, LocalFileProvider.GetDriveSortTier(new DriveVolume("/mnt/data", "/mnt/data", "", "Fixed", null, null, true)));
        Assert.Equal(1, LocalFileProvider.GetDriveSortTier(new DriveVolume("/run/media/will/USB", "/run/media/will/USB", "", "Removable", null, null, true)));
        Assert.Equal(3, LocalFileProvider.GetDriveSortTier(new DriveVolume("/srv/zfs/tank/datasets/long-archive-volume", "/srv/zfs/tank/datasets/long-archive-volume", "", "Fixed", null, null, true)));

        // macOS: root '/' and '/Volumes/*' included; internal system mounts & pseudo formats excluded.
        Assert.True(LocalFileProvider.ShouldIncludeDrive("/", "apfs", System.IO.DriveType.Fixed, true, isWindows: false, isMacOs: true));
        Assert.True(LocalFileProvider.ShouldIncludeDrive("/Volumes/ExternalSSD", "apfs", System.IO.DriveType.Removable, true, isWindows: false, isMacOs: true));
        Assert.False(LocalFileProvider.ShouldIncludeDrive("/System/Volumes/Data", "apfs", System.IO.DriveType.Fixed, true, isWindows: false, isMacOs: true));
        Assert.False(LocalFileProvider.ShouldIncludeDrive("/Volumes/Dev", "devfs", System.IO.DriveType.Fixed, true, isWindows: false, isMacOs: true));
    }

    [ServerHostFact(Timeout = 30000)]
    public async Task FileGrpcClient_GetDrives_ReturnsServerVolumesEndToEnd()
    {
        using var server = ServerHandle.CreateTcpServer(0);
        await server.WaitForReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        var port = Assert.IsType<int>(server.BoundTcpPort);

        using var client = FileGrpcClient.CreateRemoteClient(
            new Uri($"https://127.0.0.1:{port}"),
            server.Certificates,
            server);
        await client.Connect();

        var drives = await client.GetDrives();
        Assert.NotEmpty(drives);
        Assert.All(drives, d => Assert.False(string.IsNullOrWhiteSpace(d.RootPath)));
    }

    [Fact]
    public async Task FileGrpcServer_GetDrives_MapsOptionalCapacityAndVolumeFields()
    {
        var fake = new FakeFileProvider([])
        {
            Drives =
            [
                new DriveVolume(@"C:\", @"C:\", "Windows", "Fixed", 500_000_000_000L, 125_000_000_000L, true),
                new DriveVolume("/mnt/net", "/mnt/net", string.Empty, "Network", null, null, true),
            ],
        };
        var grpcServer = new FileGrpcServer(fake);

        var response = await grpcServer.GetDrives(new GetDrivesRequest(), new StubServerCallContext());

        Assert.Equal(2, response.Drives.Count);
        Assert.Equal(@"C:\", response.Drives[0].RootPath);
        Assert.Equal("Windows", response.Drives[0].Label);
        Assert.True(response.Drives[0].HasTotalBytes);
        Assert.Equal(500_000_000_000L, response.Drives[0].TotalBytes);
        Assert.True(response.Drives[0].HasFreeBytes);
        Assert.Equal(125_000_000_000L, response.Drives[0].FreeBytes);

        Assert.Equal("/mnt/net", response.Drives[1].RootPath);
        Assert.False(response.Drives[1].HasTotalBytes);
        Assert.False(response.Drives[1].HasFreeBytes);
    }

    [Fact]
    public void DrivePickerViewModel_CalculatesLongestPrefixCapacityAndLetterJump()
    {
        var drives = new List<DriveVolume>
        {
            new("/", "/", "System", "Fixed", 100L * 1024 * 1024 * 1024, 40L * 1024 * 1024 * 1024, true),
            new("/mnt/projects", "/mnt/projects", "Projects", "Fixed", 2000L * 1024 * 1024 * 1024, 500L * 1024 * 1024 * 1024, true),
            new(@"D:\", @"D:\", "DataDisk", "Fixed", 1024L * 1024 * 1024 * 1024, 256L * 1024 * 1024 * 1024, true),
        };

        Assert.Equal(1, DrivePickerViewModel.FindCurrentDriveIndex("/mnt/projects/app", drives));
        Assert.Equal(0, DrivePickerViewModel.FindCurrentDriveIndex("/etc", drives));
        Assert.Equal(2, DrivePickerViewModel.FindCurrentDriveIndex(@"d:\backups", drives));

        Assert.Equal("256 GB", DrivePickerViewModel.FormatBytes(256L * 1024 * 1024 * 1024));
        Assert.Equal("512 B", DrivePickerViewModel.FormatBytes(512));

        Assert.Equal("/mnt/projects", PaneViewModel.ComputeDriveLabel("/mnt/projects/app", drives));
        Assert.Equal("/", PaneViewModel.ComputeDriveLabel("/etc", drives));
        Assert.Equal(@"C:\", PaneViewModel.ComputeDriveLabel(@"C:\Users\neo"));

        var provider = CreateMultiDriveProvider(drives);
        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.NavigateToPath("/mnt/projects/app");
            WaitUntil(() => vm.Left.CurrentPath == "/mnt/projects/app" && !vm.Left.IsLoading);

            _ = vm.DrivePicker.OpenAsync(vm.Left, "Left");
            WaitUntil(() => vm.DrivePicker.IsOpen && !vm.DrivePicker.IsLoading && vm.DrivePicker.Items.Count == 4);
            Assert.True(vm.DrivePicker.IsOpen);
            Assert.Equal("Select Drive — Left", vm.DrivePicker.Title);
            Assert.Equal(4, vm.DrivePicker.Items.Count);
            Assert.True(vm.DrivePicker.Items[0].IsComputerRoot);
            Assert.True(vm.DrivePicker.Items[2].IsCurrentDrive);
            Assert.Equal(vm.DrivePicker.Items[2], vm.DrivePicker.SelectedItem);
            Assert.InRange(vm.DrivePicker.Items[2].UsedPercent, 74.9, 75.1);
            Assert.Equal("500 GB free / 2 TB", vm.DrivePicker.Items[2].SpaceSummary);
            Assert.False(vm.DrivePicker.Items[1].HasLetterBadge);
            Assert.True(vm.DrivePicker.Items[1].IsFixedIcon);
            Assert.True(vm.DrivePicker.Items[3].HasLetterBadge);
            Assert.Equal("D:", vm.DrivePicker.Items[3].LetterBadge);

            // Duplicate Linux label (equal to RootPath) is cleaned so DisplayLabel shows path once and Subtitle only shows DriveType.
            var linuxNoLabelItem = new DriveItemViewModel(
                new DriveVolume("/mnt/data", "/mnt/data", "/mnt/data", "Fixed", 1000, 500, true),
                isCurrentDrive: false);
            Assert.Equal("/mnt/data", linuxNoLabelItem.DisplayLabel);
            Assert.Equal("Fixed", linuxNoLabelItem.Subtitle);

            var jumped = vm.DrivePicker.TryJumpToLetterAsync('d').GetAwaiter().GetResult();
            Assert.True(jumped);
            Assert.False(vm.DrivePicker.IsOpen);
            WaitUntil(() => vm.Left.CurrentPath == @"D:\" && !vm.Left.IsLoading);
            return true;
        });
    }

    [Fact]
    public void DrivePicker_FiltersFuzzyWithMruMemory_AndPersistsPerServer()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"CrabCommander.DriveHistory.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "settings.db");

        try
        {
            SettingsDbContext CreateContext() => new(
                new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options);

            var settings = new SettingsService(CreateContext);
            settings.Load();
            Assert.True(SettingsDbContext.CurrentSchemaVersion >= 8);

            var store = new DriveHistoryStore(CreateContext);
            store.Record("ssh://remote-a:22", "/mnt/usb", "usb", new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero));
            store.Record("ssh://remote-b:22", "/srv/other", "other", new DateTimeOffset(2026, 11, 29, 11, 0, 0, TimeSpan.Zero));

            Assert.Single(store.Load("ssh://remote-a:22"));
            Assert.Equal("/mnt/usb", store.Load("ssh://remote-a:22")["/mnt/usb"].RootPath);

            var drives = new List<DriveVolume>
            {
                new("/", "/", "/", "Fixed", 100_000, 40_000, true),
                new("/mnt/usb", "/mnt/usb", "/mnt/usb", "Removable", 100_000, 90_000, true),
                new("/mnt/nas", "/mnt/nas", "/mnt/nas", "Network", 100_000, 50_000, true),
            };
            var provider = CreateMultiDriveProvider(drives);

            _avalonia.OnUiThread(() =>
            {
                using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), settings, null, "ssh://remote-a:22");
                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

                // Empty query surfaces MRU drive (/mnt/usb) first.
                _ = vm.DrivePicker.OpenAsync(vm.Left, "Left");
                WaitUntil(() => vm.DrivePicker.IsOpen && !vm.DrivePicker.IsLoading && vm.DrivePicker.Items.Count == 3);
                Assert.Equal("/mnt/usb", vm.DrivePicker.Items[0].RootPath);

                // Type-to-filter matches 'nas' -> only /mnt/nas (or best match first), then record usage on /mnt/nas.
                vm.DrivePicker.Query = "nas";
                Assert.Single(vm.DrivePicker.Items);
                Assert.Equal("/mnt/nas", vm.DrivePicker.Items[0].RootPath);

                vm.DrivePicker.RunSelectedAsync().GetAwaiter().GetResult();
                Assert.False(vm.DrivePicker.IsOpen);

                // Re-opening now ranks /mnt/nas ahead of /mnt/usb by recency across reloads.
                _ = vm.DrivePicker.OpenAsync(vm.Left, "Left");
                WaitUntil(() => vm.DrivePicker.IsOpen && !vm.DrivePicker.IsLoading && vm.DrivePicker.Items.Count == 3);
                Assert.Equal("/mnt/nas", vm.DrivePicker.Items[0].RootPath);
                Assert.Equal("/mnt/usb", vm.DrivePicker.Items[1].RootPath);
                vm.DrivePicker.Close();
                return true;
            });
        }
        finally
        {
            try { System.IO.Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void AltF1_AndAltF2_OpenDrivePicker_FilterAndSingleClickSelect_AndEscapeRestoresFocus()
    {
        var drives = new List<DriveVolume>
        {
            new(@"C:\", @"C:\", "OS", "Fixed", 512L * 1024 * 1024 * 1024, 180L * 1024 * 1024 * 1024, true),
            new(@"D:\", @"D:\", "Data", "Fixed", 1024L * 1024 * 1024 * 1024, 640L * 1024 * 1024 * 1024, true),
        };
        var provider = CreateMultiDriveProvider(drives);

        var (leftTitle, filterFocusedOnOpen, focusAfterEsc, rightTitle, rightPathAfterFilter, leftPathAfterClick, focusAfterClick) =
            _avalonia.OnUiThread(() =>
            {
                using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
                var view = new MainView { DataContext = vm, Width = 1000, Height = 560 };
                view.Show();

                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);
                var leftList = view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == "LeftPane")
                    .GetVisualDescendants().OfType<CustomFilesView>().Single();
                var rightList = view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == "RightPane")
                    .GetVisualDescendants().OfType<CustomFilesView>().Single();
                leftList.Focus();
                Dispatcher.UIThread.RunJobs();

                // Alt+F1 opens drive picker for Left pane and focuses FilterBox.
                view.KeyPress(Key.F1, RawInputModifiers.Alt, PhysicalKey.F1, null);
                WaitUntil(() => vm.DrivePicker.IsOpen && !vm.DrivePicker.IsLoading && vm.DrivePicker.Items.Count == 3);
                Dispatcher.UIThread.RunJobs();
                var picker = view.GetVisualDescendants().OfType<DrivePickerView>().Single();
                var filterBox = picker.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "FilterBox");
                var capturedLeftTitle = vm.DrivePicker.Title;
                var isFilterFocused = filterBox.IsFocused;

                // Escape closes and restores focus to left file list.
                filterBox.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Escape,
                    Source = filterBox,
                });
                Dispatcher.UIThread.RunJobs();
                var escapedFocus = leftList.IsFocused;

                // Focus right pane, open with Alt+F2, filter 'd' and press Enter -> navigates to D:\.
                rightList.Focus();
                Dispatcher.UIThread.RunJobs();
                view.KeyPress(Key.F2, RawInputModifiers.Alt, PhysicalKey.F2, null);
                WaitUntil(() => vm.DrivePicker.IsOpen && !vm.DrivePicker.IsLoading && vm.DrivePicker.Items.Count == 3);
                Dispatcher.UIThread.RunJobs();
                var capturedRightTitle = vm.DrivePicker.Title;

                vm.DrivePicker.Query = "d";
                Dispatcher.UIThread.RunJobs();
                filterBox.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Enter,
                    Source = filterBox,
                });
                WaitUntil(() => !vm.DrivePicker.IsOpen && vm.Right.CurrentPath == @"D:\" && !vm.Right.IsLoading);
                Dispatcher.UIThread.RunJobs();
                var pathAfterFilterEnter = vm.Right.CurrentPath;

                // Open on Left pane and verify SINGLE-CLICK (PointerReleased on ListBoxItem) immediately opens C:\.
                leftList.Focus();
                Dispatcher.UIThread.RunJobs();
                view.KeyPress(Key.F1, RawInputModifiers.Alt, PhysicalKey.F1, null);
                WaitUntil(() => vm.DrivePicker.IsOpen && !vm.DrivePicker.IsLoading && vm.DrivePicker.Items.Count == 3);
                Dispatcher.UIThread.RunJobs();

                var driveList = picker.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "DriveList");
                var cContainer = driveList.GetVisualDescendants().OfType<ListBoxItem>()
                    .Single(li => (li.DataContext as DriveItemViewModel)?.RootPath == @"C:\");
                var pointer = new Avalonia.Input.Pointer(1, PointerType.Mouse, true);
                var ptrProps = new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonReleased);
                cContainer.RaiseEvent(new PointerReleasedEventArgs(
                    cContainer,
                    pointer,
                    cContainer,
                    new Avalonia.Point(4, 4),
                    0,
                    ptrProps,
                    KeyModifiers.None,
                    MouseButton.Left));

                WaitUntil(() => !vm.DrivePicker.IsOpen && vm.Left.CurrentPath == @"C:\" && !vm.Left.IsLoading);
                Dispatcher.UIThread.RunJobs();
                var pathAfterClick = vm.Left.CurrentPath;
                var clickFocus = leftList.IsFocused;

                view.Close();
                return (capturedLeftTitle, isFilterFocused, escapedFocus, capturedRightTitle, pathAfterFilterEnter, pathAfterClick, clickFocus);
            });

        Assert.Equal("Select Drive — Left", leftTitle);
        Assert.True(filterFocusedOnOpen);
        Assert.True(focusAfterEsc);
        Assert.Equal("Select Drive — Right", rightTitle);
        Assert.Equal(@"D:\", rightPathAfterFilter);
        Assert.Equal(@"C:\", leftPathAfterClick);
        Assert.True(focusAfterClick);
    }

    [Fact]
    public async Task LocalFileProvider_ConcurrentGetDrivesAndGetVolumeSpace_IsThreadSafe()
    {
        var provider = new LocalFileProvider();
        var tempPath = Path.GetTempPath();

        var rawMountCount = SafeDriveInfo.GetDrives().Length;
        if (rawMountCount > 128)
        {
            var rawTasks = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                for (var i = 0; i < 2; i++)
                {
                    Assert.NotEmpty(SafeDriveInfo.GetDrives());
                }
            }));

            var drivesTask = Task.Run(async () =>
            {
                var drives = await provider.GetDrives();
                Assert.NotEmpty(drives);
            });

            var spaceTask = Task.Run(async () =>
            {
                var space = await provider.GetVolumeSpace(tempPath);
                Assert.NotNull(space);
                Assert.True(space!.TotalBytes > 0);
            });

            await Task.WhenAll(rawTasks.Append(drivesTask).Append(spaceTask));
            return;
        }

        var sw = Stopwatch.StartNew();
        var warmup = await provider.GetDrives();
        Assert.NotEmpty(warmup);
        var warmupMs = sw.ElapsedMilliseconds;

        var isSlowMountTable = warmupMs >= 200;
        var workerCount = isSlowMountTable ? 2 : 8;
        var maxIterations = isSlowMountTable ? 1 : 25;
        var budget = Stopwatch.StartNew();

        var tasks = Enumerable.Range(0, workerCount).Select(_ => Task.Run(async () =>
        {
            for (var i = 0; i < maxIterations; i++)
            {
                if (i >= 1 && budget.Elapsed >= TimeSpan.FromSeconds(3))
                {
                    break;
                }

                var drives = await provider.GetDrives();
                Assert.NotEmpty(drives);

                var space = await provider.GetVolumeSpace(tempPath);
                Assert.NotNull(space);
                Assert.True(space!.TotalBytes > 0);
            }
        }));

        await Task.WhenAll(tasks);
    }

    private static FakeFileProvider CreateMultiDriveProvider(IReadOnlyList<DriveVolume> drives)
    {
        var now = Timestamp.FromDateTime(new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc));
        FileOrDirectory Dir(string path, string name) => new()
        {
            Name = name,
            FullPath = path,
            LastWriteTime = now,
            Directory = new CrabCommander.Directory(),
        };

        return new MultiDriveProvider(drives, new Dictionary<string, List<FileOrDirectory>>(StringComparer.OrdinalIgnoreCase)
        {
            ["/foo/bar"] = [Dir("/mnt/projects", "projects")],
            ["/mnt/projects"] = [Dir("/mnt/projects/app", "app")],
            ["/mnt/projects/app"] = [],
            [@"/" ] = [],
            [@"C:\"] = [Dir(@"C:\Users", "Users")],
            [@"D:\"] = [Dir(@"D:\Backups", "Backups")],
        });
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

    private sealed class MultiDriveProvider(
        IReadOnlyList<DriveVolume> drives,
        IReadOnlyDictionary<string, List<FileOrDirectory>> map) : FakeFileProvider([])
    {
        public override Task<IReadOnlyList<DriveVolume>> GetDrives() => Task.FromResult(drives);

        public override Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) =>
            Task.FromResult<IEnumerable<FileOrDirectory>>(
                map.TryGetValue(fullPath, out var list) ? list : []);
    }

    private sealed class StubServerCallContext : ServerCallContext
    {
        protected override string MethodCore => "GetDrives";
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
