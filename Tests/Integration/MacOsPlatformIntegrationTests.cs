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
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CrabCommander.Common;
using CrabCommander.Common.Preview;
using CrabCommander.Common.Search;
using CrabCommander.Common.Search.Internal;
using CrabCommander.Common.Security;
using CrabCommander.Common.Settings;
using CrabCommander.Common.Startup;
using CrabCommander.UI.Services;
using Xunit;

namespace CrabCommander.Tests.Integration;

using Directory = System.IO.Directory;

/// <summary>
/// Live macOS OS-integration tests covering <see cref="OsTrash"/> (<c>NSFileManager</c>),
/// APFS case-only renames, live drives/volume space filtering, native <c>stat</c>/<c>lstat</c>
/// FIFO skipping in content search, <c>com.apple.quarantine</c> xattr detection,
/// <c>.command</c> terminal editor scripts, real <c>.app</c> discovery, and startup preflight.
/// </summary>
public sealed class MacOsPlatformIntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _testToken;
    private readonly List<string> _trashedPathsToClean = [];

    public MacOsPlatformIntegrationTests()
    {
        _testToken = $"CrabMacTest.{Guid.NewGuid():N}";
        _tempDir = Path.Combine(Path.GetTempPath(), _testToken);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        CleanupRecordedTrashEntries();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    private void RecordTrashedPath(string? resultingPath)
    {
        if (!string.IsNullOrWhiteSpace(resultingPath))
        {
            _trashedPathsToClean.Add(resultingPath);
        }
    }

    private void CleanupRecordedTrashEntries()
    {
        var trashRoot = Path.GetFullPath(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".Trash"));

        foreach (var path in _trashedPathsToClean)
        {
            try
            {
                var full = Path.GetFullPath(path);
                if (!FileSystemPath.IsSameOrDescendantPath(full, trashRoot))
                {
                    continue;
                }

                var fileName = Path.GetFileName(full);
                if (string.IsNullOrEmpty(fileName) || !fileName.Contains(_testToken, StringComparison.Ordinal))
                {
                    continue;
                }

                if (OsTrash.IsReparsePointOrSymlink(full) || File.Exists(full))
                {
                    File.Delete(full);
                }
                else if (Directory.Exists(full))
                {
                    Directory.Delete(full, recursive: true);
                }
            }
            catch
            {
            }
        }

        _trashedPathsToClean.Clear();
    }

    [IntegrationFact(IntegrationRequirements.MacOs)]
    public async Task MacOs_OsTrash_MovesFileDirectoryUnicodeCollisionAndBrokenSymlink_AndRejectsAlreadyTrashed()
    {
        var trashRoot = Path.GetFullPath(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".Trash"));

        // 1. Regular file moves into ~/.Trash with intact contents.
        var filePath = Path.Combine(_tempDir, $"{_testToken}-note.txt");
        await File.WriteAllTextAsync(filePath, "first-mac-trash-payload");
        var trashedFile1 = OsTrash.MoveToMacOsTrashWithResult(filePath);
        RecordTrashedPath(trashedFile1);

        Assert.False(File.Exists(filePath));
        Assert.NotNull(trashedFile1);
        Assert.True(FileSystemPath.IsSameOrDescendantPath(trashedFile1!, trashRoot));
        Assert.Equal("first-mac-trash-payload", await File.ReadAllTextAsync(trashedFile1!));

        // 2. Collision with the same filename produces a distinct second entry in ~/.Trash.
        await File.WriteAllTextAsync(filePath, "second-mac-trash-payload");
        var trashedFile2 = OsTrash.MoveToMacOsTrashWithResult(filePath);
        RecordTrashedPath(trashedFile2);

        Assert.False(File.Exists(filePath));
        Assert.NotNull(trashedFile2);
        Assert.NotEqual(trashedFile1, trashedFile2);
        Assert.Equal("first-mac-trash-payload", await File.ReadAllTextAsync(trashedFile1!));
        Assert.Equal("second-mac-trash-payload", await File.ReadAllTextAsync(trashedFile2!));

        // 3. Directory with nested content moves intact.
        var folderPath = Path.Combine(_tempDir, $"{_testToken}-folder");
        Directory.CreateDirectory(folderPath);
        await File.WriteAllTextAsync(Path.Combine(folderPath, "inside.txt"), "nested-payload");
        var trashedFolder = OsTrash.MoveToMacOsTrashWithResult(folderPath);
        RecordTrashedPath(trashedFolder);

        Assert.False(Directory.Exists(folderPath));
        Assert.NotNull(trashedFolder);
        Assert.Equal("nested-payload", await File.ReadAllTextAsync(Path.Combine(trashedFolder!, "inside.txt")));

        // 4. Unicode, spaces, and apostrophe filename.
        var unicodePath = Path.Combine(_tempDir, $"{_testToken} café's naïve note.txt");
        await File.WriteAllTextAsync(unicodePath, "unicode-payload");
        var trashedUnicode = OsTrash.MoveToMacOsTrashWithResult(unicodePath);
        RecordTrashedPath(trashedUnicode);

        Assert.False(File.Exists(unicodePath));
        Assert.NotNull(trashedUnicode);
        Assert.Equal("unicode-payload", await File.ReadAllTextAsync(trashedUnicode!));

        // 5. Broken symlink moves cleanly without resolving its dangling target.
        var brokenLink = Path.Combine(_tempDir, $"{_testToken}-dangling");
        var danglingTarget = Path.Combine(_tempDir, "does-not-exist-target");
        File.CreateSymbolicLink(brokenLink, danglingTarget);
        var trashedLink = OsTrash.MoveToMacOsTrashWithResult(brokenLink);
        RecordTrashedPath(trashedLink);

        Assert.False(OsTrash.EntryExistsOrIsSymlink(brokenLink));
        Assert.NotNull(trashedLink);
        Assert.True(OsTrash.IsReparsePointOrSymlink(trashedLink!));
        Assert.Equal(danglingTarget, new FileInfo(trashedLink!).LinkTarget);

        // 6. Attempting to trash an item already inside ~/.Trash throws InvalidOperationException.
        Assert.Throws<InvalidOperationException>(() => OsTrash.Default.MoveToTrash(trashedFile1!));

        // 7. Missing file throws FileNotFoundException.
        var missingPath = Path.Combine(_tempDir, $"{_testToken}-missing.txt");
        Assert.Throws<FileNotFoundException>(() => OsTrash.Default.MoveToTrash(missingPath));

        // 8. LocalFileProvider.DeleteFiles(UseTrash = true) routes through macOS Trash cleanly.
        var providerFile = Path.Combine(_tempDir, $"{_testToken}-provider.txt");
        await File.WriteAllTextAsync(providerFile, "provider-trash-payload");
        var provider = new LocalFileProvider(new RecordingMacTrashMover(RecordTrashedPath));
        var deleteResult = await provider.DeleteFiles(new DeleteRequest
        {
            FullPaths = [providerFile],
            UseTrash = true,
        });

        Assert.False(deleteResult.Failed);
        Assert.True(deleteResult.UsedTrash);
        Assert.Equal(1, deleteResult.FilesDeleted);
        Assert.False(File.Exists(providerFile));
    }

    [IntegrationFact(IntegrationRequirements.MacOs)]
    public async Task MacOs_LocalFileProvider_ApfsCaseOnlyRename_FilesDirectoriesAndSymlinks()
    {
        var provider = new LocalFileProvider();
        var workDir = Path.Combine(_tempDir, "case-rename");
        Directory.CreateDirectory(workDir);

        var filePath = Path.Combine(workDir, "alpha.txt");
        await File.WriteAllTextAsync(filePath, "apfs-case-file");

        var subDir = Path.Combine(workDir, "SubDir");
        Directory.CreateDirectory(subDir);
        await File.WriteAllTextAsync(Path.Combine(subDir, "inner.txt"), "apfs-case-dir");

        var linkPath = Path.Combine(workDir, "myLink");
        File.CreateSymbolicLink(linkPath, "alpha.txt");

        var renamedFile = await provider.Rename(filePath, "Alpha.txt");
        var renamedDir = await provider.Rename(subDir, "subdir");
        var renamedLink = await provider.Rename(linkPath, "MyLink");

        Assert.Equal(Path.Combine(workDir, "Alpha.txt"), renamedFile);
        Assert.Equal(Path.Combine(workDir, "subdir"), renamedDir);
        Assert.Equal(Path.Combine(workDir, "MyLink"), renamedLink);

        var exactNames = Directory.EnumerateFileSystemEntries(workDir)
            .Select(p => Path.GetFileName(p)!)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(["Alpha.txt", "MyLink", "subdir"], exactNames);
        Assert.Equal("apfs-case-file", await File.ReadAllTextAsync(renamedFile));
        Assert.Equal("apfs-case-dir", await File.ReadAllTextAsync(Path.Combine(renamedDir, "inner.txt")));
        Assert.Equal("alpha.txt", new FileInfo(renamedLink).LinkTarget);
    }

    [IntegrationFact(IntegrationRequirements.MacOs)]
    public async Task MacOs_LocalFileProvider_LiveDrivesAndVolumeSpace_FilterSystemMountsAndReportApfsCapacity()
    {
        var provider = new LocalFileProvider();
        var drives = await provider.GetDrives();

        var rootDrive = Assert.Single(drives, d => d.RootPath == "/");
        Assert.True(rootDrive.IsReady);
        Assert.NotNull(rootDrive.TotalBytes);
        Assert.True(rootDrive.TotalBytes > 0);
        Assert.NotNull(rootDrive.FreeBytes);
        Assert.True(rootDrive.FreeBytes >= 0);
        Assert.False(string.IsNullOrWhiteSpace(rootDrive.FileSystem));

        foreach (var drive in drives)
        {
            Assert.False(
                drive.RootPath.StartsWith("/System/Volumes/", StringComparison.Ordinal),
                $"Unexpected internal macOS mount: {drive.RootPath}");
            Assert.NotEqual("/dev", drive.RootPath);
            Assert.False(
                string.Equals(drive.FileSystem, "devfs", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(drive.FileSystem, "autofs", StringComparison.OrdinalIgnoreCase),
                $"Unexpected pseudo filesystem mount: {drive.RootPath} ({drive.FileSystem})");
        }

        var rootSpace = await provider.GetVolumeSpace("/");
        Assert.NotNull(rootSpace);
        Assert.True(rootSpace!.TotalBytes > 0);
        Assert.True(rootSpace.FreeBytes >= 0);

        var tempSpace = await provider.GetVolumeSpace(Path.GetTempPath());
        Assert.NotNull(tempSpace);
        Assert.True(tempSpace!.TotalBytes > 0);
    }

    [IntegrationFact(IntegrationRequirements.MacOs, Timeout = 15000)]
    public async Task MacOs_InternalFileWalker_NativeStatAndLstat_SkipFifoAndSymlinkToFifoDuringContentSearch()
    {
        var root = Path.Combine(_tempDir, "fifo-test");
        Directory.CreateDirectory(root);

        var fifoPath = Path.Combine(root, "pipe.fifo");
        await RunCommandOrThrowAsync("/usr/bin/mkfifo", fifoPath);

        var symlinkToFifo = Path.Combine(root, "link-to-pipe");
        File.CreateSymbolicLink(symlinkToFifo, fifoPath);

        var regularFile = Path.Combine(root, "match.txt");
        await File.WriteAllTextAsync(regularFile, "prefix mac_fifo_needle suffix\n");

        var externalDir = Path.Combine(_tempDir, "fifo-external");
        Directory.CreateDirectory(externalDir);
        var externalFile = Path.Combine(externalDir, "ext-match.txt");
        await File.WriteAllTextAsync(externalFile, "prefix mac_symlink_needle suffix\n");

        var symlinkToRegular = Path.Combine(root, "link-to-match.txt");
        File.CreateSymbolicLink(symlinkToRegular, externalFile);

        var searcher = new InternalContentSearcher();

        var noFollowHits = new List<string>();
        await foreach (var batch in searcher.SearchAsync(new SearchContentQuery
        {
            RootPaths = [root],
            Query = "mac_",
            FollowSymlinks = false,
            RespectIgnoreFiles = false,
        }))
        {
            noFollowHits.AddRange(batch.Files.Select(f => f.File.Name));
        }

        Assert.Contains("match.txt", noFollowHits);
        Assert.DoesNotContain("pipe.fifo", noFollowHits);
        Assert.DoesNotContain("link-to-pipe", noFollowHits);
        Assert.DoesNotContain("link-to-match.txt", noFollowHits);

        var followHits = new List<string>();
        await foreach (var batch in searcher.SearchAsync(new SearchContentQuery
        {
            RootPaths = [root],
            Query = "mac_",
            FollowSymlinks = true,
            RespectIgnoreFiles = false,
        }))
        {
            followHits.AddRange(batch.Files.Select(f => f.File.Name));
        }

        Assert.Contains("match.txt", followHits);
        Assert.Contains("link-to-match.txt", followHits);
        Assert.DoesNotContain("pipe.fifo", followHits);
        Assert.DoesNotContain("link-to-pipe", followHits);
    }

    [IntegrationFact(IntegrationRequirements.MacOs)]
    public async Task MacOs_UntrustedFileDetector_DetectsAndClearsQuarantineXattr_WithoutFalsePositives()
    {
        var filePath = Path.Combine(_tempDir, "download.txt");
        await File.WriteAllTextAsync(filePath, "hello mac quarantine");

        // 1. Clean file is not isolated.
        var clean = UntrustedFileDetector.Evaluate(filePath, "download.txt");
        Assert.False(clean.IsolateSingleWorker);

        // 2. Unrelated xattr does not trigger false positive.
        await RunCommandOrThrowAsync("/usr/bin/xattr", "-w", "com.apple.metadata:kMDItemWhereFroms", "https://example.com", filePath);
        var unrelated = UntrustedFileDetector.Evaluate(filePath, "download.txt");
        Assert.False(unrelated.IsolateSingleWorker);

        // 3. com.apple.quarantine triggers strict single-worker isolation.
        await RunCommandOrThrowAsync("/usr/bin/xattr", "-w", "com.apple.quarantine", "0081;00000000;Safari;", filePath);
        var quarantined = UntrustedFileDetector.Evaluate(filePath, "download.txt");
        Assert.True(quarantined.IsolateSingleWorker);
        Assert.Contains("com.apple.quarantine", quarantined.Reason, StringComparison.Ordinal);

        // 4. Clearing com.apple.quarantine returns evaluation to clean.
        await RunCommandOrThrowAsync("/usr/bin/xattr", "-d", "com.apple.quarantine", filePath);
        var cleared = UntrustedFileDetector.Evaluate(filePath, "download.txt");
        Assert.False(cleared.IsolateSingleWorker);
    }

    [IntegrationFact(IntegrationRequirements.MacOs)]
    public async Task MacOs_ExternalEditorLauncher_CommandScript_ExecutesCleanlyAndSelfDeletes_AndRespectsTerminalEnv()
    {
        var dirWithSpecialChars = Path.Combine(_tempDir, "o'malley dir");
        Directory.CreateDirectory(dirWithSpecialChars);

        var filePath = Path.Combine(dirWithSpecialChars, "$(echo nope) note's.txt");
        await File.WriteAllTextAsync(filePath, "editor-test");

        var capturePath = Path.Combine(_tempDir, "editor-capture.txt");
        var fakeEditorPath = Path.Combine(_tempDir, "fake-editor.sh");
        await File.WriteAllTextAsync(
            fakeEditorPath,
            $"#!/bin/sh\nprintf '%s\\n%s\\n' \"$(pwd -P)\" \"$1\" > {ExternalEditorLauncher.QuotePosixSingle(capturePath)}\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(fakeEditorPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        // 1. Generated .command script self-deletes, sets cwd safely, and passes literal filename without expansion.
        var scriptPath = Path.Combine(_tempDir, "o'malley.command");
        var editInfo = ExternalEditorLauncher.BuildEditStartInfo(
            filePath,
            ExternalEditorLauncher.FormatExecutableForCommandLine(fakeEditorPath),
            isWindows: false,
            isMacOs: true);
        var scriptContent = ExternalEditorLauncher.BuildMacTerminalCommandScript(editInfo, scriptPath);
        await File.WriteAllTextAsync(scriptPath, scriptContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        await RunCommandOrThrowAsync("/bin/sh", scriptPath);
        Assert.False(File.Exists(scriptPath));
        var capturedLines = await File.ReadAllLinesAsync(capturePath);
        Assert.Equal(2, capturedLines.Length);
        var canonicalDir = Directory.ResolveLinkTarget(dirWithSpecialChars, returnFinalTarget: true)?.FullName
            ?? Path.GetFullPath(dirWithSpecialChars);
        Assert.True(
            string.Equals(capturedLines[0], canonicalDir, StringComparison.Ordinal) ||
            string.Equals(capturedLines[0], "/private" + canonicalDir, StringComparison.Ordinal),
            $"Expected cwd '{canonicalDir}', got '{capturedLines[0]}'.");
        Assert.Equal(filePath, capturedLines[1]);

        // 2. EditAsync with isMacOs: true respects $TERMINAL override for terminal editors.
        var terminalCapturePath = Path.Combine(_tempDir, "terminal-capture.txt");
        var fakeTerminalPath = Path.Combine(_tempDir, "fake-terminal.sh");
        await File.WriteAllTextAsync(
            fakeTerminalPath,
            $"#!/bin/sh\nprintf '%s\\n' \"$@\" > {ExternalEditorLauncher.QuotePosixSingle(terminalCapturePath)}\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(fakeTerminalPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["TERMINAL"] = ExternalEditorLauncher.FormatExecutableForCommandLine(fakeTerminalPath),
        };
        var launcher = new ExternalEditorLauncher(
            k => env.TryGetValue(k, out var v) ? v : null,
            cmd => cmd == fakeEditorPath || cmd == fakeTerminalPath ? cmd : null,
            isWindows: false,
            isMacOs: true);

        await launcher.EditAsync(filePath, ExternalEditorLauncher.FormatExecutableForCommandLine(fakeEditorPath), runInTerminal: true);
        var termArgs = await File.ReadAllLinesAsync(terminalCapturePath);
        Assert.Equal(["-e", fakeEditorPath, filePath], termArgs);
    }

    [IntegrationFact(IntegrationRequirements.MacOs)]
    public void MacOs_PlatformIntegrationService_DiscoversRealSystemApps_AndShellFileOpenerChecksBundle()
    {
        var svc = new PlatformIntegrationService();
        var apps = svc.DiscoverInstalledApplications(OSPlatform.OSX);

        Assert.NotEmpty(apps);
        Assert.All(apps, app =>
        {
            Assert.True(app.IsMacAppBundle);
            Assert.EndsWith(".app", app.ExecutableOrCommand, StringComparison.OrdinalIgnoreCase);
            Assert.False(string.IsNullOrWhiteSpace(app.DisplayName));
        });

        var names = apps.Select(a => a.DisplayName).ToList();
        Assert.Equal(names.Count, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        var sorted = names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        Assert.Equal(sorted, names);
        Assert.Contains(apps, a => a.DisplayName is "TextEdit" or "Finder" or "Safari" or "Calculator");

        // Regular directory is not a launchable bundle and ShellFileOpener.Open rejects it.
        var plainDir = Path.Combine(_tempDir, "plain-folder");
        Directory.CreateDirectory(plainDir);
        Assert.False(ShellFileOpener.IsLaunchableBundle(plainDir, isDirectory: true, isMacOs: true));
        Assert.Throws<FileNotFoundException>(() => ShellFileOpener.Default.Open(plainDir));

        // Real .app bundle directory is recognized as launchable.
        var sampleApp = apps[0].ExecutableOrCommand;
        Assert.True(ShellFileOpener.IsLaunchableBundle(sampleApp, Directory.Exists(sampleApp), isMacOs: true));
    }

    [IntegrationFact(IntegrationRequirements.MacOs)]
    public void MacOs_ClientStartupPreflight_LiveMacRun_AndIdiomaticPaths()
    {
        var settingsDir = Path.Combine(_tempDir, "settings");
        Directory.CreateDirectory(settingsDir);

        var report = ClientStartupPreflight.Run(new StartupPreflightContext
        {
            BaseDirectory = AppContext.BaseDirectory,
            SettingsDirectory = settingsDir,
            IsFileLoggingActive = true,
            IsMacOs = true,
            IsWindows = false,
            ProbeCapabilities = RuntimeCapabilities.ProbeLocal,
        });

        Assert.False(report.HasErrors, string.Join("; ", report.Errors));
        Assert.DoesNotContain(report.Warnings, w => w.Contains("Server.Grpc", StringComparison.Ordinal));
        Assert.DoesNotContain(report.Warnings, w => w.Contains("sandbox-exec", StringComparison.Ordinal));
        Assert.Contains("osx-", report.CapabilitiesSummary, StringComparison.OrdinalIgnoreCase);

        Assert.EndsWith(
            Path.Combine("Library", "Application Support", "CrabCommander", "settings.db"),
            SettingsDbContext.DbPath,
            StringComparison.Ordinal);
    }

    private static async Task RunCommandOrThrowAsync(string executable, params string[] args)
    {
        var psi = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start '{executable}'.");
        var stderrTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        var stderr = await stderrTask;
        Assert.True(proc.ExitCode == 0, $"'{executable}' exited with {proc.ExitCode}: {stderr}");
    }

    private sealed class RecordingMacTrashMover(Action<string?> onTrashed) : ITrashMover
    {
        public void MoveToTrash(string fullPath)
        {
            var result = OsTrash.MoveToMacOsTrashWithResult(fullPath);
            onTrashed(result);
        }
    }
}
