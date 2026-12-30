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
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reactive.Disposables;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Commands;
using CrabCommander.UI.Utils;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Google.Protobuf.WellKnownTypes;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CrabCommander.Tests;

[Collection(HeadlessAvaloniaCollection.Name)]
public class ExternalEditorLauncherTests : IDisposable
{
    private readonly HeadlessAvaloniaFixture _avalonia;
    private readonly string _tempRoot;

    public ExternalEditorLauncherTests(HeadlessAvaloniaFixture avalonia)
    {
        _avalonia = avalonia;
        _tempRoot = Path.Combine(Path.GetTempPath(), $"CrabCommander.EditorTests.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(_tempRoot, true); } catch { }
    }

    private sealed class RecordingEditorLauncher : IExternalEditorLauncher
    {
        public List<(string FilePath, string? ConfiguredCommand, bool RunInTerminal)> Calls { get; } = [];
        public Func<string, Exception>? FailureFactory { get; init; }

        public Task EditAsync(
            string filePath,
            string? configuredCommand,
            bool runInTerminal = false,
            CancellationToken cancellationToken = default)
        {
            if (FailureFactory is not null)
            {
                throw FailureFactory(filePath);
            }

            Calls.Add((filePath, configuredCommand, runInTerminal));
            return Task.CompletedTask;
        }
    }

    private sealed class ScriptedDialogService(Func<IModalDialogViewModel, bool?> onShow) : IDialogService
    {
        private readonly IDialogService _inner = new DialogService();

        public List<object> ShownDialogs { get; } = [];
        public IDialogManager DialogManager => _inner.DialogManager;

        public void Show(INotifyPropertyChanged? ownerViewModel, INotifyPropertyChanged viewModel) => ShownDialogs.Add(viewModel);
        public void Show<T>(INotifyPropertyChanged? ownerViewModel, INotifyPropertyChanged viewModel) => ShownDialogs.Add(viewModel);

        public Task<bool?> ShowDialogAsync(INotifyPropertyChanged? ownerViewModel, IModalDialogViewModel viewModel)
        {
            ShownDialogs.Add(viewModel);
            return Task.FromResult(onShow(viewModel));
        }

        public Task<bool?> ShowDialogAsync<T>(INotifyPropertyChanged? ownerViewModel, IModalDialogViewModel viewModel)
        {
            ShownDialogs.Add(viewModel);
            return Task.FromResult(onShow(viewModel));
        }

        public bool Activate(INotifyPropertyChanged viewModel) => false;
        public bool Close(INotifyPropertyChanged viewModel) => false;
        public object CreateViewModel(System.Type type) => _inner.CreateViewModel(type);
        public TViewModel CreateViewModel<TViewModel>() => _inner.CreateViewModel<TViewModel>();
    }

    private sealed class StaticQueryAdaptor(IEnumerable<FileViewModel> items) : IQueryAdaptor<FileViewModel>
    {
        private readonly IReadOnlyList<FileViewModel> _items = items.ToList();
        public IEnumerable<FileViewModel> GetItems() => _items;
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

    [Fact]
    public void ParseCommandLine_HandlesQuotedPathsEscapesAndArgs()
    {
        var tokens = ExternalEditorLauncher.ParseCommandLine(
            "\"/Applications/Visual Studio Code.app/Contents/Resources/app/bin/code\" --wait --goto '{file}:10'");

        Assert.Equal(
            [
                "/Applications/Visual Studio Code.app/Contents/Resources/app/bin/code",
                "--wait",
                "--goto",
                "{file}:10",
            ],
            tokens);
    }

    [Theory]
    [InlineData("/usr/bin/hx")]
    [InlineData("/opt/My Editor/bin/ed")]
    [InlineData("/home/o'malley/bin/ed")]
    [InlineData("/tmp/quote\"dir/ed")]
    [InlineData(@"C:\Program Files\My Editor\editor.exe")]
    [InlineData(@"\\server\share\my editor.exe")]
    [InlineData(@"C:\Editor\nvim.exe")]
    public void FormatExecutableForCommandLine_RoundTripsThroughParseCommandLine(string executablePath)
    {
        var formatted = ExternalEditorLauncher.FormatExecutableForCommandLine(executablePath);
        var parsed = ExternalEditorLauncher.ParseCommandLine($"{formatted} --wait");
        Assert.Equal([executablePath, "--wait"], parsed);
    }

    [Fact]
    public void ResolveCommand_PrefersConfiguredSettingThenVisualThenEditor()
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["VISUAL"] = "code --wait",
            ["EDITOR"] = "vim",
        };
        string? GetEnv(string k) => env.TryGetValue(k, out var v) ? v : null;

        Assert.Equal("subl -w", ExternalEditorLauncher.ResolveCommand("  subl -w  ", GetEnv, isWindows: false));
        Assert.Equal("code --wait", ExternalEditorLauncher.ResolveCommand("", GetEnv, isWindows: false));

        env.Remove("VISUAL");
        Assert.Equal("vim", ExternalEditorLauncher.ResolveCommand("", GetEnv, isWindows: false));

        env.Remove("EDITOR");
        Assert.Null(ExternalEditorLauncher.ResolveCommand("", GetEnv, isWindows: false));

        // On Windows, blank setting falls back directly to OS default handler rather than Unix $EDITOR.
        Assert.Null(ExternalEditorLauncher.ResolveCommand("", _ => "vim", isWindows: true));
    }

    [Theory]
    [InlineData("\"\"")]
    [InlineData("''")]
    [InlineData("\"\" --wait")]
    [InlineData("\"   \"")]
    public void BuildEditStartInfo_RejectsEmptyOrBlankExecutableTokens(string commandLine)
    {
        Assert.Throws<InvalidOperationException>(() =>
            ExternalEditorLauncher.BuildEditStartInfo("/tmp/file.txt", commandLine, isWindows: false, isMacOs: false));
    }

    [Fact]
    public void BuildEditStartInfo_AppendsFileOrSubstitutesPlaceholderSafely()
    {
        var file = "/tmp/notes with $spaces & quotes \".txt";

        var appended = ExternalEditorLauncher.BuildEditStartInfo(file, "code --wait", isWindows: false, isMacOs: false);
        Assert.False(appended.UseShellExecute);
        Assert.Equal("code", appended.FileName);
        Assert.Equal(["--wait", file], appended.ArgumentList);
        Assert.Equal("/tmp", appended.WorkingDirectory);

        var placeholder = ExternalEditorLauncher.BuildEditStartInfo(file, "nvim \"+{file}\" --clean", isWindows: false, isMacOs: false);
        Assert.Equal("nvim", placeholder.FileName);
        Assert.Equal([$"+{file}", "--clean"], placeholder.ArgumentList);
    }

    [Fact]
    public void BuildEditStartInfo_HandlesMacAppBundlesWithFlagsPlaceholdersAndLeadingHyphens()
    {
        var file = "/tmp/notes.txt";

        var simple = ExternalEditorLauncher.BuildEditStartInfo(file, "\"/Applications/TextMate.app\"", isWindows: false, isMacOs: true);
        Assert.Equal("open", simple.FileName);
        Assert.Equal(["-a", "/Applications/TextMate.app", "--", file], simple.ArgumentList);

        var placeholderOnly = ExternalEditorLauncher.BuildEditStartInfo(file, "\"/Applications/TextEdit.app\" \"{file}\"", isWindows: false, isMacOs: true);
        Assert.Equal(["-a", "/Applications/TextEdit.app", "--", file], placeholderOnly.ArgumentList);

        var waitAndFlags = ExternalEditorLauncher.BuildEditStartInfo(file, "\"/Applications/Sublime Text.app\" -w --new-window", isWindows: false, isMacOs: true);
        Assert.Equal(["-W", "-a", "/Applications/Sublime Text.app", file, "--args", "--new-window"], waitAndFlags.ArgumentList);

        var gotoPlaceholder = ExternalEditorLauncher.BuildEditStartInfo(file, "\"/Applications/Sublime Text.app\" --wait \"{file}:10\"", isWindows: false, isMacOs: true);
        Assert.Equal(["-W", "-a", "/Applications/Sublime Text.app", "--args", $"{file}:10"], gotoPlaceholder.ArgumentList);

        var dashFileWithArgs = ExternalEditorLauncher.BuildEditStartInfo("-notes.txt", "\"/Applications/TextEdit.app\" --extra", isWindows: false, isMacOs: true);
        Assert.Equal(["-a", "/Applications/TextEdit.app", "./-notes.txt", "--args", "--extra"], dashFileWithArgs.ArgumentList);
    }

    [Theory]
    [InlineData("vim", new string[0], true)]
    [InlineData("/usr/bin/nvim", new[] { "+10" }, true)]
    [InlineData("nano", new string[0], true)]
    [InlineData("hx", new string[0], true)]
    [InlineData(@"C:\tools\vim.exe", new string[0], true)]
    [InlineData("emacs", new[] { "-nw" }, true)]
    [InlineData("emacsclient", new[] { "-t" }, true)]
    [InlineData("emacs", new string[0], false)]
    [InlineData("emacsclient", new[] { "-c" }, false)]
    [InlineData("code", new[] { "--wait" }, false)]
    [InlineData("subl", new[] { "-w" }, false)]
    [InlineData("kitty", new string[0], false)]
    public void IsTerminalEditor_DetectsTuiEditorsAndFlags(string executable, string[] args, bool expected)
    {
        Assert.Equal(expected, ExternalEditorLauncher.IsTerminalEditor(executable, args));
    }

    [Fact]
    public void TryBuildUnixTerminalStartInfo_RespectsTerminalEnvAndKnownFlags()
    {
        var editor = ExternalEditorLauncher.BuildEditStartInfo("/tmp/test.txt", "nvim +5", isWindows: false, isMacOs: false);

        // 1. $TERMINAL takes precedence (with gnome-terminal '--' separator)
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["TERMINAL"] = "gnome-terminal --title=Edit",
        };
        var gnome = ExternalEditorLauncher.TryBuildUnixTerminalStartInfo(
            editor,
            k => env.TryGetValue(k, out var v) ? v : null,
            cmd => cmd == "gnome-terminal" ? "/usr/bin/gnome-terminal" : null);
        Assert.NotNull(gnome);
        Assert.Equal("/usr/bin/gnome-terminal", gnome.FileName);
        Assert.Equal(["--title=Edit", "--", "nvim", "+5", "/tmp/test.txt"], gnome.ArgumentList);
        Assert.Equal("/tmp", gnome.WorkingDirectory);

        // 2. xfce4-terminal uses -x
        env["TERMINAL"] = "xfce4-terminal";
        var xfce = ExternalEditorLauncher.TryBuildUnixTerminalStartInfo(
            editor,
            k => env.TryGetValue(k, out var v) ? v : null,
            cmd => cmd == "xfce4-terminal" ? "/usr/bin/xfce4-terminal" : null);
        Assert.NotNull(xfce);
        Assert.Equal(["-x", "nvim", "+5", "/tmp/test.txt"], xfce.ArgumentList);

        // 3. wezterm uses start --
        env["TERMINAL"] = "wezterm";
        var wez = ExternalEditorLauncher.TryBuildUnixTerminalStartInfo(
            editor,
            k => env.TryGetValue(k, out var v) ? v : null,
            cmd => cmd == "wezterm" ? "/usr/bin/wezterm" : null);
        Assert.NotNull(wez);
        Assert.Equal(["start", "--", "nvim", "+5", "/tmp/test.txt"], wez.ArgumentList);

        // 4. Fallback priority picks x-terminal-emulator before xterm with -e
        var fallback = ExternalEditorLauncher.TryBuildUnixTerminalStartInfo(
            editor,
            _ => null,
            cmd => cmd switch
            {
                "x-terminal-emulator" => "/usr/bin/x-terminal-emulator",
                "xterm" => "/usr/bin/xterm",
                _ => null,
            });
        Assert.NotNull(fallback);
        Assert.Equal("/usr/bin/x-terminal-emulator", fallback.FileName);
        Assert.Equal(["-e", "nvim", "+5", "/tmp/test.txt"], fallback.ArgumentList);

        // 5. Returns null when no terminal emulator exists
        Assert.Null(ExternalEditorLauncher.TryBuildUnixTerminalStartInfo(editor, _ => null, _ => null));
    }

    [Fact]
    public void BuildMacTerminalCommandScript_SafelySingleQuotesSpecialCharacters()
    {
        var file = "/tmp/o'malley/$(whoami)/notes.txt";
        var editor = ExternalEditorLauncher.BuildEditStartInfo(file, "nvim '+10'", isWindows: false, isMacOs: true);
        var scriptPath = "/tmp/crab'test.command";

        var script = ExternalEditorLauncher.BuildMacTerminalCommandScript(editor, scriptPath);
        Assert.Contains("rm -f -- '/tmp/crab'\\''test.command'", script);
        Assert.Contains("cd -- '/tmp/o'\\''malley/$(whoami)' || exit 1", script);
        Assert.Contains("exec 'nvim' '+10' '/tmp/o'\\''malley/$(whoami)/notes.txt'", script);
    }

    [Fact]
    public async Task EditAsync_ThrowsFileNotFound_WhenTargetDoesNotExist()
    {
        var missing = Path.Combine(_tempRoot, "missing.txt");
        await Assert.ThrowsAsync<FileNotFoundException>(() => ExternalEditorLauncher.Default.EditAsync(missing, "vim"));
    }

    [Fact]
    public async Task EditAsync_TerminalAndFailurePaths_SurfaceActionableErrors()
    {
        var filePath = Path.Combine(_tempRoot, "notes.txt");
        await File.WriteAllTextAsync(filePath, "hello");

        // Missing terminal editor binary
        var missingEditorLauncher = new ExternalEditorLauncher(
            _ => null,
            _ => null,
            isWindows: false,
            isMacOs: false);
        await Assert.ThrowsAsync<FileNotFoundException>(() => missingEditorLauncher.EditAsync(filePath, "nvim"));

        // Found TUI editor, but no terminal emulator available
        var noTerminalLauncher = new ExternalEditorLauncher(
            _ => null,
            cmd => cmd == "nvim" ? "/usr/bin/nvim" : null,
            isWindows: false,
            isMacOs: false);
        var noTermEx = await Assert.ThrowsAsync<InvalidOperationException>(() => noTerminalLauncher.EditAsync(filePath, "nvim"));
        Assert.Contains("no terminal emulator was found", noTermEx.Message, StringComparison.OrdinalIgnoreCase);

        // Missing GUI binary throws Win32Exception
        var missingGui = Path.Combine(_tempRoot, "no-such-gui-editor");
        await Assert.ThrowsAsync<Win32Exception>(() => ExternalEditorLauncher.Default.EditAsync(filePath, missingGui));

        if (!OperatingSystem.IsWindows())
        {
            // Real process failing quickly surfaces exit code + stderr
            var failScript = Path.Combine(_tempRoot, "fail-editor.sh");
            await File.WriteAllTextAsync(failScript, "#!/bin/sh\necho \"cannot open $1\" >&2\nexit 7\n");
            File.SetUnixFileMode(failScript, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ExternalEditorLauncher.Default.EditAsync(filePath, ExternalEditorLauncher.FormatExecutableForCommandLine(failScript)));
            Assert.Contains("exited with code 7", ex.Message);
            Assert.Contains("cannot open", ex.Message);
        }
    }

    [Fact]
    public async Task EditActiveFileAsync_HandlesLocalFileSelectionsErrorsAndRemote()
    {
        var settingsPath = Path.Combine(_tempRoot, "settings.db");
        var settings = new SettingsService(() =>
            new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={settingsPath}").Options));
        settings.Load();
        settings.Current.ExternalEditorCommand = "hx";
        settings.Current.ExternalEditorUseTerminal = true;
        settings.Save();

        var filePath = Path.Combine(_tempRoot, "notes.md");
        var secondFilePath = Path.Combine(_tempRoot, "todo.md");
        await File.WriteAllTextAsync(filePath, "hello");
        await File.WriteAllTextAsync(secondFilePath, "world");

        var now = Timestamp.FromDateTime(DateTime.UtcNow);
        var fileEntry = new FileOrDirectory { Name = "notes.md", FullPath = filePath, LastWriteTime = now, File = new PlainFile { SizeBytes = 5 } };
        var secondEntry = new FileOrDirectory { Name = "todo.md", FullPath = secondFilePath, LastWriteTime = now, File = new PlainFile { SizeBytes = 5 } };
        var dirEntry = new FileOrDirectory { Name = "sub", FullPath = Path.Combine(_tempRoot, "sub"), LastWriteTime = now, Directory = new CrabCommander.Directory() };

        var provider = new FakeFileProvider([dirEntry, fileEntry, secondEntry]);
        var launcher = new RecordingEditorLauncher();
        var dialogs = new ScriptedDialogService(_ => false);

        using var localVm = new MainViewModel(
            provider, Disposable.Empty, dialogs, settings, themeCatalog: null,
            serverKey: ServerScopeKey.Local, externalEditorLauncher: launcher);
        localVm.Left.SetListing(_tempRoot, [dirEntry, fileEntry, secondEntry], parentPath: Path.GetDirectoryName(_tempRoot));

        var focusCount = 0;
        localVm.Left.FocusRequested += (_, _) => focusCount++;

        // 1. Selecting a file launches configured editor with ExternalEditorUseTerminal.
        var notesItem = localVm.Left.Files.Single(f => f.Name == "notes.md");
        var todoItem = localVm.Left.Files.Single(f => f.Name == "todo.md");
        var dirItem = localVm.Left.Files.Single(f => f.Name == "sub");
        var parentItem = Assert.IsType<ParentDirectoryFileViewModel>(localVm.Left.Files.First());

        localVm.Left.CursorItem = notesItem;
        await localVm.Left.EditActiveFileAsync();
        Assert.Equal([(filePath, "hx", true)], launcher.Calls);
        Assert.Empty(dialogs.ShownDialogs);

        // 2. Null cursor and no picked items -> distinct "No file selected" dialog + focus restored.
        localVm.Left.CursorItem = null;
        localVm.Left.PickedItems = new StaticQueryAdaptor([]);
        await localVm.Left.EditActiveFileAsync();
        var noneError = Assert.IsType<ErrorDialogViewModel>(dialogs.ShownDialogs.Last());
        Assert.Equal("No file selected", noneError.Title);
        Assert.Equal(1, focusCount);

        // 3. Parent directory ".." -> rejected + focus restored.
        localVm.Left.CursorItem = parentItem;
        await localVm.Left.EditActiveFileAsync();
        var parentError = Assert.IsType<ErrorDialogViewModel>(dialogs.ShownDialogs.Last());
        Assert.Equal("Select a file to edit", parentError.Title);
        Assert.Equal(2, focusCount);

        // 4. Directory -> rejected + focus restored.
        localVm.Left.CursorItem = dirItem;
        await localVm.Left.EditActiveFileAsync();
        var dirError = Assert.IsType<ErrorDialogViewModel>(dialogs.ShownDialogs.Last());
        Assert.Equal("Select a file to edit", dirError.Title);
        Assert.Equal(3, focusCount);

        // 5. Single PickedItems item overrides directory cursor.
        localVm.Left.PickedItems = new StaticQueryAdaptor([todoItem]);
        await localVm.Left.EditActiveFileAsync();
        Assert.Equal(2, launcher.Calls.Count);
        Assert.Equal((secondFilePath, "hx", true), launcher.Calls[1]);

        // 6. Multi-selection -> rejected cleanly + focus restored.
        localVm.Left.PickedItems = new StaticQueryAdaptor([notesItem, todoItem]);
        await localVm.Left.EditActiveFileAsync();
        var multiError = Assert.IsType<ErrorDialogViewModel>(dialogs.ShownDialogs.Last());
        Assert.Equal("Select a single file to edit", multiError.Title);
        Assert.Equal(4, focusCount);

        // 7. Launcher exception -> caught and shown as ErrorDialogViewModel + focus restored.
        localVm.Left.PickedItems = new StaticQueryAdaptor([]);
        localVm.Left.CursorItem = notesItem;
        var failingLauncher = new RecordingEditorLauncher { FailureFactory = _ => new InvalidOperationException("bad command") };
        var failDialogs = new ScriptedDialogService(_ => false);
        using var failVm = new MainViewModel(
            provider, Disposable.Empty, failDialogs, settings, themeCatalog: null,
            serverKey: ServerScopeKey.Local, externalEditorLauncher: failingLauncher);
        failVm.Left.SetListing(_tempRoot, [fileEntry]);
        failVm.Left.CursorItem = failVm.Left.Files.Single(f => f.Name == "notes.md");
        var failFocus = 0;
        failVm.Left.FocusRequested += (_, _) => failFocus++;
        await failVm.Left.EditActiveFileAsync();
        var launchError = Assert.IsType<ErrorDialogViewModel>(Assert.Single(failDialogs.ShownDialogs));
        Assert.Equal("Could not edit file", launchError.Title);
        Assert.Contains("bad command", launchError.Summary);
        Assert.Equal(1, failFocus);

        // 8. Remote session rejects external editor cleanly.
        var remoteDialogs = new ScriptedDialogService(_ => false);
        using var remoteVm = new MainViewModel(
            provider, Disposable.Empty, remoteDialogs, settings, themeCatalog: null,
            serverKey: "ssh://remote:22", externalEditorLauncher: launcher);
        remoteVm.Left.SetListing(_tempRoot, [fileEntry]);
        remoteVm.Left.CursorItem = remoteVm.Left.Files.Single(f => f.Name == "notes.md");
        await remoteVm.Left.EditActiveFileAsync();

        Assert.Equal(2, launcher.Calls.Count);
        var remoteError = Assert.IsType<ErrorDialogViewModel>(Assert.Single(remoteDialogs.ShownDialogs));
        Assert.Equal("Cannot edit file", remoteError.Title);
    }

    [Fact]
    public async Task PromptNewFileAndEditAsync_CoversCreationErrorsCancelAndValidation()
    {
        var provider = new LocalFileProvider();
        var launcher = new RecordingEditorLauncher();
        var nextName = "fresh.txt";
        var dialogAnswer = true;
        var dialogs = new ScriptedDialogService(model =>
        {
            if (model is TextInputDialogViewModel input)
            {
                input.Text = nextName;
                return dialogAnswer;
            }
            return false;
        });

        using var vm = new MainViewModel(
            provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
            serverKey: ServerScopeKey.Local, externalEditorLauncher: launcher);
        vm.Left.SetListing(_tempRoot, await provider.GetFiles(_tempRoot));

        var focusCount = 0;
        vm.Left.FocusRequested += (_, _) => focusCount++;

        // 1. Creates a brand-new empty file, restores focus after refresh, and launches editor.
        await vm.Left.PromptNewFileAndEditAsync();
        var freshPath = Path.Combine(_tempRoot, "fresh.txt");
        Assert.True(File.Exists(freshPath));
        Assert.Equal(string.Empty, await File.ReadAllTextAsync(freshPath));
        Assert.Equal(freshPath, Assert.Single(launcher.Calls).FilePath);
        Assert.Equal(1, focusCount);

        // 2. If file already exists, opens it without truncating existing content.
        var existingPath = Path.Combine(_tempRoot, "existing.txt");
        await File.WriteAllTextAsync(existingPath, "keep me");
        nextName = "existing.txt";
        await vm.Left.PromptNewFileAndEditAsync();
        Assert.Equal("keep me", await File.ReadAllTextAsync(existingPath));
        Assert.Equal(2, launcher.Calls.Count);
        Assert.Equal(existingPath, launcher.Calls[1].FilePath);

        // 3. Cancel creates nothing and restores focus.
        dialogAnswer = false;
        nextName = "cancelled.txt";
        await vm.Left.PromptNewFileAndEditAsync();
        Assert.False(File.Exists(Path.Combine(_tempRoot, "cancelled.txt")));
        Assert.Equal(2, launcher.Calls.Count);

        // 4. Existing directory is rejected cleanly.
        dialogAnswer = true;
        System.IO.Directory.CreateDirectory(Path.Combine(_tempRoot, "folder"));
        nextName = "folder";
        await vm.Left.PromptNewFileAndEditAsync();
        var folderErr = Assert.IsType<ErrorDialogViewModel>(dialogs.ShownDialogs.Last());
        Assert.Equal("Cannot create file", folderErr.Title);

        // 5. Invalid filenames (../x, a/b, ..) are rejected cleanly, and whitespace names are not trimmed on Unix.
        foreach (var bad in new[] { "../x", "a/b", ".." })
        {
            nextName = bad;
            await vm.Left.PromptNewFileAndEditAsync();
            var invalidErr = Assert.IsType<ErrorDialogViewModel>(dialogs.ShownDialogs.Last());
            Assert.Equal("Invalid file name", invalidErr.Title);
        }

        if (!OperatingSystem.IsWindows())
        {
            nextName = " notes.txt ";
            await vm.Left.PromptNewFileAndEditAsync();
            var spacedPath = Path.Combine(_tempRoot, " notes.txt ");
            Assert.True(File.Exists(spacedPath));
            Assert.False(File.Exists(Path.Combine(_tempRoot, "notes.txt")));
            Assert.Equal(spacedPath, launcher.Calls.Last().FilePath);

            nextName = " ..";
            await vm.Left.PromptNewFileAndEditAsync();
            var spacedDotsPath = Path.Combine(_tempRoot, " ..");
            Assert.True(File.Exists(spacedDotsPath));
            Assert.Equal(spacedDotsPath, launcher.Calls.Last().FilePath);
        }

        // 6. Launcher failure wording distinguishes newly created vs already-existing files.
        var failDialogs = new ScriptedDialogService(model =>
        {
            if (model is TextInputDialogViewModel input)
            {
                input.Text = nextName;
                return true;
            }
            return false;
        });
        var failLauncher = new RecordingEditorLauncher { FailureFactory = _ => new InvalidOperationException("boom") };
        using var failVm = new MainViewModel(
            provider, Disposable.Empty, failDialogs, settingsService: null, themeCatalog: null,
            serverKey: ServerScopeKey.Local, externalEditorLauncher: failLauncher);
        failVm.Left.SetListing(_tempRoot, await provider.GetFiles(_tempRoot));

        nextName = "brandnew.txt";
        await failVm.Left.PromptNewFileAndEditAsync();
        var createdFailErr = Assert.IsType<ErrorDialogViewModel>(failDialogs.ShownDialogs.Last());
        Assert.StartsWith("Created 'brandnew.txt', but could not open it in external editor.", createdFailErr.Summary);

        nextName = "existing.txt";
        await failVm.Left.PromptNewFileAndEditAsync();
        var existingFailErr = Assert.IsType<ErrorDialogViewModel>(failDialogs.ShownDialogs.Last());
        Assert.StartsWith("Could not open 'existing.txt' in external editor.", existingFailErr.Summary);

        // 7. Remote session refuses cleanly.
        var remoteDialogs = new ScriptedDialogService(_ => false);
        using var remoteVm = new MainViewModel(
            provider, Disposable.Empty, remoteDialogs, settingsService: null, themeCatalog: null,
            serverKey: "ssh://remote:22", externalEditorLauncher: launcher);
        remoteVm.Left.SetListing(_tempRoot, []);
        await remoteVm.Left.PromptNewFileAndEditAsync();
        var remoteErr = Assert.IsType<ErrorDialogViewModel>(Assert.Single(remoteDialogs.ShownDialogs));
        Assert.Equal("Cannot create file", remoteErr.Title);
    }

    [Fact]
    public async Task PromptNewFileAndEditAsync_IgnoresRequestWhileTransferring()
    {
        var now = Timestamp.FromDateTime(DateTime.UtcNow);
        var fileEntry = new FileOrDirectory
        {
            Name = "alpha.txt",
            FullPath = Path.Combine(_tempRoot, "alpha.txt"),
            LastWriteTime = now,
            File = new PlainFile { SizeBytes = 3 },
        };
        await File.WriteAllTextAsync(fileEntry.FullPath, "abc");

        var tcs = new TaskCompletionSource<TransferResult>();
        var provider = new ControlledTransferProvider([fileEntry], (_, _) => tcs.Task);
        var launcher = new RecordingEditorLauncher();
        var dialogs = new ScriptedDialogService(_ => true);

        using var vm = new MainViewModel(
            provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
            serverKey: ServerScopeKey.Local, externalEditorLauncher: launcher);
        vm.Left.SetListing(_tempRoot, [fileEntry]);

        var dstDir = Path.Combine(_tempRoot, "dst");
        System.IO.Directory.CreateDirectory(dstDir);
        vm.Right.SetListing(dstDir, []);

        var transferTask = vm.Left.Transfer(
            vm.Left,
            TransferKind.Copy,
            dstDir,
            TransferCollisionPolicy.Skip,
            [fileEntry.FullPath]);
        Assert.True(vm.Left.IsTransferring);

        await vm.Left.PromptNewFileAndEditAsync();
        Assert.Empty(dialogs.ShownDialogs);
        Assert.Empty(launcher.Calls);

        tcs.SetResult(new TransferResult { FilesTransferred = 1, FilesTotal = 1 });
        await transferTask;
    }

    private sealed class ControlledTransferProvider(
        IEnumerable<FileOrDirectory> entries,
        Func<TransferRequest, CancellationToken, Task<TransferResult>> onTransfer)
        : FakeFileProvider(entries)
    {
        public override Task<TransferResult> TransferFiles(
            TransferRequest request,
            IProgress<TransferProgress>? progress = null,
            CancellationToken cancellationToken = default) => onTransfer(request, cancellationToken);
    }

    [Fact]
    public async Task OpenSettings_RoundTripsAndCancelsExternalEditorPreferences()
    {
        var settingsPath = Path.Combine(_tempRoot, "settings.db");
        var settings = new SettingsService(() =>
            new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={settingsPath}").Options));
        settings.Load();
        settings.Current.ExternalEditorCommand = "hx";
        settings.Current.ExternalEditorUseTerminal = false;
        settings.Save();

        var answer = true;
        var nextCmd = "  nvim --clean  ";
        var nextTerm = true;
        var expectedInitialCmd = "hx";
        var expectedInitialTerm = false;
        var dialogs = new ScriptedDialogService(model =>
        {
            if (model is SettingsViewModel svm)
            {
                Assert.Equal(expectedInitialCmd, svm.ExternalEditorCommand);
                Assert.Equal(expectedInitialTerm, svm.ExternalEditorUseTerminal);
                svm.ExternalEditorCommand = nextCmd;
                svm.ExternalEditorUseTerminal = nextTerm;
                return answer;
            }
            return false;
        });

        using var vm = new MainViewModel(
            new FakeFileProvider([]), Disposable.Empty, dialogs, settings, themeCatalog: null,
            serverKey: ServerScopeKey.Local);

        await vm.OpenSettings();
        Assert.Equal("nvim --clean", settings.Current.ExternalEditorCommand);
        Assert.True(settings.Current.ExternalEditorUseTerminal);

        // Cancel preserves saved values
        answer = false;
        expectedInitialCmd = "nvim --clean";
        expectedInitialTerm = true;
        nextCmd = "code";
        nextTerm = false;
        await vm.OpenSettings();
        Assert.Equal("nvim --clean", settings.Current.ExternalEditorCommand);
        Assert.True(settings.Current.ExternalEditorUseTerminal);
    }

    [Fact]
    public void MainView_HeadlessKeyBindingsAndOverlays_DispatchAndSuppressF4AndShiftF4()
    {
        var filePath = Path.Combine(_tempRoot, "alpha.txt");
        File.WriteAllText(filePath, "abc");

        var (calls, createdExists) = _avalonia.OnUiThread(() =>
        {
            var provider = new LocalFileProvider();
            var launcher = new RecordingEditorLauncher();
            var dialogs = new ScriptedDialogService(model =>
            {
                if (model is TextInputDialogViewModel input)
                {
                    input.Text = "beta.txt";
                    return true;
                }
                return false;
            });

            using var vm = new MainViewModel(
                provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
                serverKey: ServerScopeKey.Local, externalEditorLauncher: launcher);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            try
            {
                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);
                vm.Left.NavigateToPath(_tempRoot);
                WaitUntil(() => !vm.Left.IsLoading && vm.Left.Files.Any(f => f.Name == "alpha.txt"));

                var leftList = view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == "LeftPane")
                    .GetVisualDescendants().OfType<CustomFilesView>().Single();
                leftList.Focus();
                Dispatcher.UIThread.RunJobs();

                view.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
                WaitUntil(() => vm.Left.CursorItem?.Name == "alpha.txt");

                // 1. F4 invokes EditActiveFileAsync
                view.KeyPress(Key.F4, RawInputModifiers.None, PhysicalKey.F4, null);
                WaitUntil(() => launcher.Calls.Count == 1);

                // 2. Shift+F4 invokes PromptNewFileAndEditAsync
                view.KeyPress(Key.F4, RawInputModifiers.Shift, PhysicalKey.F4, null);
                WaitUntil(() => launcher.Calls.Count == 2);

                // 3. F4 / Shift+F4 are suppressed while Palette, Bookmarks, or DrivePicker is open
                vm.Palette.Open();
                Dispatcher.UIThread.RunJobs();
                view.KeyPress(Key.F4, RawInputModifiers.None, PhysicalKey.F4, null);
                view.KeyPress(Key.F4, RawInputModifiers.Shift, PhysicalKey.F4, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(2, launcher.Calls.Count);

                // Running Edit file from the Command Palette executes cleanly and closes the palette.
                vm.Palette.Query = "Edit file";
                Dispatcher.UIThread.RunJobs();
                var editRow = vm.Palette.Items.First(i => i.Command.Id == CommandIds.EditFile);
                vm.Palette.SelectedIndex = vm.Palette.Items.IndexOf(editRow);
                Assert.True(vm.Palette.RunSelected());
                WaitUntil(() => launcher.Calls.Count == 3);
                Assert.False(vm.Palette.IsOpen);

                vm.Bookmarks.Open(vm.Left);
                Dispatcher.UIThread.RunJobs();
                view.KeyPress(Key.F4, RawInputModifiers.None, PhysicalKey.F4, null);
                view.KeyPress(Key.F4, RawInputModifiers.Shift, PhysicalKey.F4, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(3, launcher.Calls.Count);
                vm.Bookmarks.Close();

                _ = vm.OpenDrivePickerForPane(vm.Left);
                Dispatcher.UIThread.RunJobs();
                if (vm.DrivePicker.IsOpen)
                {
                    view.KeyPress(Key.F4, RawInputModifiers.None, PhysicalKey.F4, null);
                    view.KeyPress(Key.F4, RawInputModifiers.Shift, PhysicalKey.F4, null);
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal(3, launcher.Calls.Count);
                    vm.DrivePicker.Close();
                }

                return (launcher.Calls.Select(c => c.FilePath).ToList(),
                        File.Exists(Path.Combine(_tempRoot, "beta.txt")));
            }
            finally
            {
                view.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });

        var betaPath = Path.Combine(_tempRoot, "beta.txt");
        Assert.True(createdExists);
        Assert.Equal([filePath, betaPath, betaPath], calls);
    }
}
