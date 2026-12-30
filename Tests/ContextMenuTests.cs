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
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reactive.Disposables;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Services;
using CrabCommander.UI.Themes;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Xunit;
using static CrabCommander.Tests.PathBarTestHelpers;

namespace CrabCommander.Tests;

[Collection(HeadlessAvaloniaCollection.Name)]
public class ContextMenuTests : IDisposable
{
    private readonly HeadlessAvaloniaFixture _avalonia;
    private readonly string _root;

    public ContextMenuTests(HeadlessAvaloniaFixture avalonia)
    {
        _avalonia = avalonia;
        _root = Path.Combine(Path.GetTempPath(), $"CrabCommander.ContextMenus.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public void BuildItemContextMenuSpecs_HasAllRequiredItems_AndPreviewRoutesToF3()
    {
        var filePath = Path.Combine(_root, "notes.txt");
        File.WriteAllText(filePath, "hello");
        var folderPath = System.IO.Directory.CreateDirectory(Path.Combine(_root, "sub")).FullName;

        _avalonia.OnUiThread(() =>
        {
            var provider = new CustomLocalProvider(_root);
            var clipboard = new StubClipboardService();
            var platform = new MockPlatformIntegrationService();
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                new DialogService(),
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local,
                clipboardService: clipboard,
                platformIntegrationService: platform);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            var fileVm = vm.Left.Files.First(f => f.Name == "notes.txt");
            vm.Left.CursorItem = fileVm;

            var fileSpecs = vm.Left.BuildItemContextMenuSpecs(hasClipboardItems: true)
                .Where(s => !s.IsSeparator)
                .ToList();

            Assert.Equal(
                ["Open", "Open With...", "Edit", "Preview", "Cut", "Copy", "Paste", "Rename...", "Delete", "Copy Path", "Properties", "Open Terminal Here"],
                fileSpecs.Select(s => s.Header).ToArray());

            Assert.Equal(UiIcons.FolderOpen, fileSpecs.Single(s => s.Header == "Open").IconGlyph);
            Assert.Null(fileSpecs.Single(s => s.Header == "Open With...").IconGlyph);
            Assert.Null(fileSpecs.Single(s => s.Header == "Copy Path").IconGlyph);
            Assert.Equal(UiIcons.Eye, fileSpecs.Single(s => s.Header == "Preview").IconGlyph);
            Assert.True(fileSpecs.Single(s => s.Header == "Delete").IsDestructive);
            Assert.Equal(UiIcons.TrashCan, fileSpecs.Single(s => s.Header == "Delete").IconGlyph);

            var builtContextMenu = MenuBarBuilder.BuildContextMenu(vm.Left.BuildItemContextMenuSpecs(hasClipboardItems: true));
            var builtItems = builtContextMenu.ItemsSource!.OfType<MenuItem>().ToList();
            Assert.NotNull(builtItems.Single(m => (string?)m.Header == "Open").Icon);
            Assert.Null(builtItems.Single(m => (string?)m.Header == "Open With...").Icon);
            Assert.Null(builtItems.Single(m => (string?)m.Header == "Copy Path").Icon);
            Assert.Contains("danger", builtItems.Single(m => (string?)m.Header == "Delete").Classes);

            // Paste is disabled on a file item, enabled on a folder item.
            Assert.False(fileSpecs.Single(s => s.Header == "Paste").IsEnabled);
            Assert.True(fileSpecs.Single(s => s.Header == "Preview").IsEnabled);
            Assert.True(fileSpecs.Single(s => s.Header == "Open With...").IsEnabled);

            // Preview routes directly to the real F3 PreviewController (not a duplicate dialog).
            fileSpecs.Single(s => s.Header == "Preview").Command!.Execute(null);
            Assert.True(vm.Preview.IsFloatingPreviewOpen);
            vm.Preview.CloseFloatingPreview();

            // Select folder: Open With / Edit / Preview disable, Paste enables.
            var folderVm = vm.Left.Files.First(f => f.Name == "sub");
            vm.Left.CursorItem = folderVm;
            var folderSpecs = vm.Left.BuildItemContextMenuSpecs(hasClipboardItems: true)
                .Where(s => !s.IsSeparator)
                .ToList();

            Assert.False(folderSpecs.Single(s => s.Header == "Open With...").IsEnabled);
            Assert.False(folderSpecs.Single(s => s.Header == "Edit").IsEnabled);
            Assert.False(folderSpecs.Single(s => s.Header == "Preview").IsEnabled);
            Assert.True(folderSpecs.Single(s => s.Header == "Paste").IsEnabled);

            // Paste into selected folder writes into the subfolder.
            clipboard.Payload = new FileClipboardPayload([filePath], TransferKind.Copy, ServerScopeKey.Local);
            folderSpecs.Single(s => s.Header == "Paste").Command!.Execute(null);
            WaitUntil(() => File.Exists(Path.Combine(folderPath, "notes.txt")));
            return true;
        });
    }

    [Fact]
    public void BuildEmptySpaceAndPathBarAndTabContextMenuSpecs_HaveExpectedStructureAndActions()
    {
        var dirA = System.IO.Directory.CreateDirectory(Path.Combine(_root, "dirA")).FullName;
        var dirB = System.IO.Directory.CreateDirectory(Path.Combine(_root, "dirB")).FullName;
        var dirC = System.IO.Directory.CreateDirectory(Path.Combine(_root, "dirC")).FullName;

        _avalonia.OnUiThread(() =>
        {
            var provider = new CustomLocalProvider(_root);
            var clipboard = new StubClipboardService();
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                new DialogService(),
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local,
                clipboardService: clipboard,
                isCompactMenuBarSupportedOverride: true);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            var emptySpecs = vm.Left.BuildEmptySpaceContextMenuSpecs(hasClipboardItems: true, isCompactMenuBarSupported: true, showMenuBar: true)
                .Where(s => !s.IsSeparator)
                .ToList();
            Assert.Equal(
                ["New Folder...", "New File...", "Paste", "Refresh", "Sort By", "View Options", "Open Terminal Here"],
                emptySpecs.Select(s => s.Header).ToArray());
            Assert.Contains(emptySpecs.Single(s => s.Header == "Sort By").Children, c => c.Header == "Name");
            Assert.Contains(emptySpecs.Single(s => s.Header == "View Options").Children, c => c.Header == "Show Menu Bar" && c.IsChecked);

            var pathSpecs = vm.Left.BuildPathBarContextMenuSpecs(hasClipboardText: true)
                .Where(s => !s.IsSeparator)
                .ToList();
            Assert.Equal(["Edit Path", "Copy Path", "Paste & Go", "Open Terminal Here"], pathSpecs.Select(s => s.Header).ToArray());
            Assert.Null(pathSpecs.Single(s => s.Header == "Copy Path").IconGlyph);

            // Tab management actions via tab context menu specs
            var tab1 = vm.Left.ActiveTab;
            var tab2 = vm.Left.OpenNewTab(dirA);
            var tab3 = vm.Left.OpenNewTab(dirB);
            vm.Left.SelectTab(tab2);
            var duplicated = vm.Left.DuplicateTab(tab2);
            Assert.Equal(4, vm.Left.Tabs.Count);

            var tab2Menu = vm.Left.BuildTabContextMenuSpecs(tab2).Where(s => !s.IsSeparator).ToList();
            Assert.Equal(["New Tab", "Duplicate Tab", "Reopen Closed Tab", "Pin Tab", "Close Tab", "Close Other Tabs", "Close Tabs to Right"],
                tab2Menu.Select(s => s.Header).ToArray());

            vm.Left.CloseTabsToRight(tab2);
            Assert.Equal(2, vm.Left.Tabs.Count);

            vm.Left.OpenNewTab(dirC);
            Assert.Equal(3, vm.Left.Tabs.Count);
            vm.Left.CloseOtherTabs(tab1);
            Assert.Single(vm.Left.Tabs);
            Assert.Same(tab1, vm.Left.ActiveTab);
            return true;
        });
    }

    [Fact]
    public async Task PlatformIntegrationService_UsesWindowsOpenAsAndPropertiesWithoutExplorerShellExtensions_AndFallsBackCleanly()
    {
        var runner = new FakeProcessRunner();
        runner.AvailableExecutables.Add("gnome-terminal");
        var propsCalled = false;

        var windowsSvc = new PlatformIntegrationService(
            runner,
            () => OSPlatform.Windows,
            fileExists: _ => true,
            directoryExists: _ => true,
            getEnvironmentVariable: _ => null,
            showWindowsProperties: _ => { propsCalled = true; return true; });

        var openWithWin = await windowsSvc.OpenWithAsync(@"C:\demo\file.txt", isLocal: true, _ => Task.FromResult<AppLauncherOption?>(null));
        Assert.Equal(PlatformActionOutcome.NativeSucceeded, openWithWin.Outcome);
        Assert.Single(runner.StartedProcesses);
        Assert.Equal("rundll32.exe", runner.StartedProcesses[0].FileName);
        Assert.Equal(["shell32.dll,OpenAs_RunDLL", @"C:\demo\file.txt"], runner.StartedProcesses[0].ArgumentList);

        var fileItem = new FileViewModel(new FileOrDirectory { Name = "file.txt", FullPath = @"C:\demo\file.txt", File = new() { SizeBytes = 10 } });
        var propsWin = await windowsSvc.ShowPropertiesAsync([fileItem], isLocal: true, () => Task.CompletedTask);
        Assert.Equal(PlatformActionOutcome.NativeSucceeded, propsWin.Outcome);
        Assert.True(propsCalled);

        // Multi-selection or unavailable native always falls back cleanly.
        var fallbackUsed = false;
        var linuxSvc = new PlatformIntegrationService(
            new FakeProcessRunner(),
            () => OSPlatform.Linux,
            fileExists: _ => false,
            directoryExists: _ => true,
            getEnvironmentVariable: _ => null);
        var propsFallback = await linuxSvc.ShowPropertiesAsync([fileItem], isLocal: true, () => { fallbackUsed = true; return Task.CompletedTask; });
        Assert.Equal(PlatformActionOutcome.FallbackUsed, propsFallback.Outcome);
        Assert.True(fallbackUsed);

        // Open Terminal Here resolves terminal on Linux and fails cleanly on remote paths.
        var linuxTermRunner = new FakeProcessRunner();
        linuxTermRunner.AvailableExecutables.Add("kitty");
        var linuxTermSvc = new PlatformIntegrationService(
            linuxTermRunner,
            () => OSPlatform.Linux,
            directoryExists: _ => true,
            getEnvironmentVariable: _ => null);
        var termOk = await linuxTermSvc.OpenTerminalHereAsync("/tmp", isLocal: true);
        Assert.Equal(PlatformActionOutcome.NativeSucceeded, termOk.Outcome);
        Assert.Equal("/usr/bin/kitty", linuxTermRunner.StartedProcesses.Single().FileName);

        var termRemote = await linuxTermSvc.OpenTerminalHereAsync("/remote", isLocal: false);
        Assert.Equal(PlatformActionOutcome.Failed, termRemote.Outcome);
    }

    [Fact]
    public async Task DesktopEntryParsing_OpenWithArguments_LinuxDbusEscaping_AndMacOpenGuardsWork()
    {
        // 1. .desktop parsing: Type=Application only, ignore [Desktop Action ...], preserve multi-arg Exec & Terminal=true
        var desktopApp = Path.Combine(_root, "org.gimp.GIMP.desktop");
        File.WriteAllText(desktopApp, """
            [Desktop Entry]
            Type=Application
            Name=GIMP
            Exec=flatpak run org.gimp.GIMP --file=%f %U
            Terminal=false

            [Desktop Action NewWindow]
            Name=New Window
            Exec=flatpak run org.gimp.GIMP --new-window
            """);
        Assert.True(PlatformIntegrationService.TryParseDesktopEntry(desktopApp, out var gimp));
        Assert.Equal("GIMP", gimp.DisplayName);
        Assert.Equal("flatpak", gimp.ExecutableOrCommand);
        Assert.Equal(["run", "org.gimp.GIMP", "--file=%f", "%U"], gimp.Arguments);
        Assert.False(gimp.RunInTerminal);

        var desktopLink = Path.Combine(_root, "docs.desktop");
        File.WriteAllText(desktopLink, """
            [Desktop Entry]
            Type=Link
            Name=Docs Link
            URL=https://example.com
            Exec=xdg-open %u
            """);
        Assert.False(PlatformIntegrationService.TryParseDesktopEntry(desktopLink, out _));

        // OpenWithDialogViewModel preserves Arguments from .desktop entries and quoted custom commands.
        var vmFromDesktop = new OpenWithDialogViewModel("/tmp/photo.png", [gimp]);
        Assert.Same(gimp, vmFromDesktop.ChosenApplication);
        var runner = new FakeProcessRunner();
        runner.AvailableExecutables.Add("flatpak");
        runner.AvailableExecutables.Add("kitty");
        var linuxSvc = new PlatformIntegrationService(
            runner,
            () => OSPlatform.Linux,
            fileExists: _ => true,
            directoryExists: _ => true,
            getEnvironmentVariable: _ => null);

        var startInfo = linuxSvc.BuildCustomOpenStartInfo(vmFromDesktop.ChosenApplication!, "/tmp/my photo.png", OSPlatform.Linux);
        Assert.NotNull(startInfo);
        Assert.Equal("/usr/bin/flatpak", startInfo!.FileName);
        Assert.Equal(["run", "org.gimp.GIMP", "--file=/tmp/my photo.png", "file:///tmp/my%20photo.png"], startInfo.ArgumentList);

        var vmCustom = new OpenWithDialogViewModel("/tmp/notes.txt", []);
        vmCustom.CustomCommand = "\"nvim\" --clean \"-c\" \"set readonly\"";
        Assert.Equal(["--clean", "-c", "set readonly"], vmCustom.ChosenApplication!.Arguments);

        // Terminal=true desktop entry wraps in available Unix terminal.
        var terminalDesktop = Path.Combine(_root, "nvim.desktop");
        File.WriteAllText(terminalDesktop, """
            [Desktop Entry]
            Type=Application
            Name=Neovim
            Exec=nvim %F
            Terminal=true
            """);
        Assert.True(PlatformIntegrationService.TryParseDesktopEntry(terminalDesktop, out var nvimOpt));
        Assert.True(nvimOpt.RunInTerminal);
        var termOpenInfo = linuxSvc.BuildCustomOpenStartInfo(nvimOpt, "/tmp/notes.txt", OSPlatform.Linux);
        Assert.NotNull(termOpenInfo);
        Assert.Equal("/usr/bin/kitty", termOpenInfo!.FileName);
        Assert.Equal(["--", "nvim", "/tmp/notes.txt"], termOpenInfo.ArgumentList);

        // 2. Linux ShowPropertiesAsync escapes '\' before '\'' for gdbus and skips dbus-send on comma URIs.
        var propRunner = new FakeProcessRunner { RunResultToReturn = new ProcessRunResult(false, 1, string.Empty, "nope") };
        propRunner.AvailableExecutables.Add("gdbus");
        propRunner.AvailableExecutables.Add("dbus-send");
        var propSvc = new PlatformIntegrationService(
            propRunner,
            () => OSPlatform.Linux,
            fileExists: _ => false,
            directoryExists: _ => true,
            getEnvironmentVariable: _ => null);

        var commaFile = new FileViewModel(new FileOrDirectory { Name = "Report, Final.pdf", FullPath = "/tmp/Report, Final.pdf", File = new() { SizeBytes = 5 } });
        var fallbackCalled = false;
        var propsComma = await propSvc.ShowPropertiesAsync([commaFile], isLocal: true, () => { fallbackCalled = true; return Task.CompletedTask; });
        Assert.Equal(PlatformActionOutcome.FallbackUsed, propsComma.Outcome);
        Assert.True(fallbackCalled);
        Assert.Single(propRunner.RunCommands); // gdbus ran, dbus-send was skipped for ','
        Assert.Equal("gdbus", Path.GetFileName(propRunner.RunCommands[0].FileName));

        var quoteFile = new FileViewModel(new FileOrDirectory { Name = @"a'b.txt", FullPath = @"/tmp/a'b.txt", File = new() { SizeBytes = 5 } });
        await propSvc.ShowPropertiesAsync([quoteFile], isLocal: true, () => Task.CompletedTask);
        var gdbusCall = propRunner.RunCommands[1];
        Assert.Contains(@"\'", gdbusCall.ArgumentList[^2]);

        // 3. macOS open -a inserts '--' guard before file & directory paths; $TERMINAL preserves args.
        var macRunner = new FakeProcessRunner();
        var macSvc = new PlatformIntegrationService(
            macRunner,
            () => OSPlatform.OSX,
            fileExists: p => p == "/usr/bin/open",
            directoryExists: _ => true,
            getEnvironmentVariable: _ => null);
        var macBundleInfo = macSvc.BuildCustomOpenStartInfo(new AppLauncherOption("TextEdit", "/System/Applications/TextEdit.app", IsMacAppBundle: true), "-leading-dash.txt", OSPlatform.OSX);
        Assert.NotNull(macBundleInfo);
        Assert.Equal(["-a", "/System/Applications/TextEdit.app", "--", "-leading-dash.txt"], macBundleInfo!.ArgumentList);

        await macSvc.OpenTerminalHereAsync("-dash-dir", isLocal: true);
        Assert.Equal(["-a", "Terminal", "--", "-dash-dir"], macRunner.StartedProcesses.Single().ArgumentList);

        var envTermRunner = new FakeProcessRunner();
        envTermRunner.AvailableExecutables.Add("kitty");
        var envTermSvc = new PlatformIntegrationService(
            envTermRunner,
            () => OSPlatform.Linux,
            directoryExists: _ => true,
            getEnvironmentVariable: name => name == "TERMINAL" ? "kitty --single-instance" : null);
        var envTermResult = await envTermSvc.OpenTerminalHereAsync("/tmp", isLocal: true);
        Assert.Equal(PlatformActionOutcome.NativeSucceeded, envTermResult.Outcome);
        Assert.Equal(["--single-instance"], envTermRunner.StartedProcesses.Single().ArgumentList);
    }

    [Fact]
    public void DialogViewModels_Properties_Shortcuts_And_About_ReportExpectedMetadata()
    {
        var fileA = new FileViewModel(new FileOrDirectory { Name = "notes.txt", FullPath = "/tmp/notes.txt", File = new() { SizeBytes = 512 } });
        var folderB = new FileViewModel(new FileOrDirectory { Name = "src", FullPath = "/tmp/src", Directory = new() });

        var singleProps = new PropertiesDialogViewModel([fileA], "/tmp");
        Assert.Equal("notes.txt Properties", singleProps.Title);
        Assert.Equal(1, singleProps.FileCount);
        Assert.Equal(0, singleProps.FolderCount);
        Assert.Equal("512 B (512 bytes)", singleProps.SizeDisplay);
        Assert.Contains(singleProps.Details, d => d.Label == "Location" && d.Value == "/tmp/notes.txt" && d.CanCopy);

        var largerFile = new FileViewModel(new FileOrDirectory { Name = "archive.bin", FullPath = "/tmp/archive.bin", File = new() { SizeBytes = 1536 } });
        var multiProps = new PropertiesDialogViewModel([fileA, largerFile, folderB], "/tmp");
        Assert.Equal("3 Items Properties", multiProps.Title);
        Assert.Equal(2, multiProps.FileCount);
        Assert.Equal(1, multiProps.FolderCount);
        Assert.Equal(2048, multiProps.TotalBytes);
        Assert.Equal($"2 KB ({2048:N0} bytes in files)", multiProps.SizeDisplay);

        var compactShortcuts = new KeyboardShortcutsDialogViewModel(isCompactMenuBarSupported: true);
        Assert.Contains(compactShortcuts.Shortcuts, s => s.Action == "Toggle Menu Bar");
        Assert.Contains(compactShortcuts.Shortcuts, s => s.Action == "Toggle & Advance");
        Assert.Contains(compactShortcuts.Shortcuts, s => s.Action == "Select Same Extension");
        Assert.Contains(compactShortcuts.Shortcuts, s => s.Action == "Move Tab Left / Right");

        var macShortcuts = new KeyboardShortcutsDialogViewModel(isCompactMenuBarSupported: false);
        Assert.DoesNotContain(macShortcuts.Shortcuts, s => s.Action == "Toggle Menu Bar");

        var asmName = new AssemblyName("CrabTestDynamicAssembly");
        var dynAsm = AssemblyBuilder.DefineDynamicAssembly(asmName, AssemblyBuilderAccess.Run);
        dynAsm.SetCustomAttribute(new CustomAttributeBuilder(
            typeof(AssemblyInformationalVersionAttribute).GetConstructor([typeof(string)])!,
            ["2.4.7+abc123"]));
        string? openedUrl = null;
        var about = new AboutDialogViewModel(dynAsm, url => openedUrl = url);
        Assert.Equal("About CrabCommander", about.Title);
        Assert.Equal("CrabCommander", about.ApplicationName);
        Assert.Equal("Version 2.4.7", about.VersionText);
        Assert.Contains("AGPL-3.0-or-later", about.LicenseNotice);
        Assert.Equal("https://github.com/anyoun/CrabCommander", about.RepositoryUrl);
        about.OpenRepositoryCommand.Execute().Subscribe();
        Assert.Equal("https://github.com/anyoun/CrabCommander", openedUrl);

        var defaultAbout = new AboutDialogViewModel(typeof(AboutDialogViewModel).Assembly);
        Assert.Equal("Version 0.1.0", defaultAbout.VersionText);
    }

    [Fact]
    public void HeadlessUi_AboutDialogView_RendersBindingsClicksLinkAndMeetsWcagContrastAcrossAllThemes()
    {
        var catalog = new ThemeCatalog(Path.Combine(AppContext.BaseDirectory, "themes"), userDirectory: null);
        string[] shippedThemes =
        [
            "Light",
            "catppuccin-mocha",
            "dark",
            "dark-mono",
            "gruvbox-dark",
            "high-contrast",
            "midnight",
            "nord",
            "paper",
            "solarized",
            "solarized-light",
        ];

        foreach (var themeName in shippedThemes)
        {
            var dict = new ResourceDictionary();
            ChromeThemeResources.ApplyThemeResources(dict, catalog.Get(themeName));
            var dialogBg = Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(dict["DialogSurfaceBackgroundBrush"]);
            var dialogHeaderBg = Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(dict["DialogHeaderBackgroundBrush"]);
            var dialogCardBg = Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(dict["DialogCardBackgroundBrush"]);
            var dialogSelectionBg = Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(dict["DialogSelectionBackgroundBrush"]);
            var link = Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(dict["DialogLinkBrush"]);
            var linkHover = Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(dict["DialogLinkHoverForegroundBrush"]);

            Assert.True(ThemeColorHelper.ContrastRatio(link.Color, dialogBg.Color) >= 4.5,
                $"Theme '{themeName}' DialogLinkBrush on DialogSurfaceBackgroundBrush is below 4.5:1.");
            Assert.True(ThemeColorHelper.ContrastRatio(link.Color, dialogHeaderBg.Color) >= 4.5,
                $"Theme '{themeName}' DialogLinkBrush on DialogHeaderBackgroundBrush is below 4.5:1.");
            Assert.True(ThemeColorHelper.ContrastRatio(link.Color, dialogCardBg.Color) >= 4.5,
                $"Theme '{themeName}' DialogLinkBrush on DialogCardBackgroundBrush is below 4.5:1.");
            Assert.True(ThemeColorHelper.ContrastRatio(linkHover.Color, dialogSelectionBg.Color) >= 4.5,
                $"Theme '{themeName}' DialogLinkHoverForegroundBrush on DialogSelectionBackgroundBrush is below 4.5:1.");
        }

        _avalonia.OnUiThread(() =>
        {
            string? openedUrl = null;
            var aboutVm = new AboutDialogViewModel(typeof(AboutDialogViewModel).Assembly, url => openedUrl = url);
            var window = new AboutDialogView { DataContext = aboutVm };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("About CrabCommander", window.Title);
            var linkButton = window.FindControl<Button>("RepositoryLinkButton");
            var linkText = window.FindControl<TextBlock>("RepositoryLinkText");
            Assert.NotNull(linkButton);
            Assert.NotNull(linkText);
            Assert.True(linkButton!.IsVisible);
            Assert.Equal("https://github.com/anyoun/CrabCommander", linkText!.Text);

            var allTexts = window.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            Assert.Contains("CrabCommander", allTexts);
            Assert.Contains("Version 0.1.0", allTexts);
            Assert.Contains(allTexts, t => t is not null && t.Contains("AGPL-3.0-or-later", StringComparison.Ordinal));

            var btnCenter = linkButton.TranslatePoint(new Point(linkButton.Bounds.Width * 0.5, linkButton.Bounds.Height * 0.5), window)!.Value;
            window.MouseDown(btnCenter, MouseButton.Left);
            window.MouseUp(btnCenter, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("https://github.com/anyoun/CrabCommander", openedUrl);

            window.Close();
            return true;
        });
    }

    [Fact]
    public void HeadlessUi_ContextMenuTriggers_OpenMenusOnFilePaneTabAndPathBar()
    {
        var filePath = Path.Combine(_root, "demo.txt");
        File.WriteAllText(filePath, "hello");

        var (fileMenuOpened, emptyMenuOpened, tabMenuOpened, pathMenuOpened) = _avalonia.OnUiThread(() =>
        {
            var provider = new CustomLocalProvider(_root);
            var clipboard = new StubClipboardService { Text = _root };
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                new DialogService(),
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local,
                clipboardService: clipboard);
            var view = new MainView { DataContext = vm, Width = 1000, Height = 620 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.Files.Count >= 2);

            var leftPane = view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == "LeftPane");
            var filesView = leftPane.FindControl<CustomFilesView>("CFW")!;
            var fileContainer = leftPane.FindControl<Grid>("FileListContainer")!;
            var pathBar = leftPane.FindControl<PathBreadcrumbBar>("PathBreadcrumbs")!;

            // Item ContextRequested with cursor on demo.txt
            vm.Left.CursorItem = vm.Left.Files.Single(f => f.Name == "demo.txt");
            filesView.RaiseEvent(new ContextRequestedEventArgs { RoutedEvent = Control.ContextRequestedEvent, Source = filesView });
            WaitUntil(() => filesView.ContextMenu is { IsOpen: true });
            var hasFileMenu = filesView.ContextMenu is { IsOpen: true };
            filesView.ContextMenu?.Close();
            Dispatcher.UIThread.RunJobs();

            // Empty space right-click below rows (handled by CustomFilesView or FileListContainer)
            var emptyPt = new Point(fileContainer.Bounds.Width * 0.5, Math.Max(40, fileContainer.Bounds.Height - 24));
            var emptyWinPt = fileContainer.TranslatePoint(emptyPt, view)!.Value;
            view.MouseDown(emptyWinPt, MouseButton.Right);
            view.MouseUp(emptyWinPt, MouseButton.Right);
            WaitUntil(() => fileContainer.ContextMenu is { IsOpen: true } || filesView.ContextMenu is { IsOpen: true });
            var emptyMenu = fileContainer.ContextMenu is { IsOpen: true } ? fileContainer.ContextMenu : filesView.ContextMenu;
            var hasEmptyMenu = emptyMenu is { IsOpen: true } &&
                emptyMenu.ItemsSource!.OfType<MenuItem>().Any(m => (string?)m.Header == "View Options");
            emptyMenu?.Close();
            Dispatcher.UIThread.RunJobs();

            // Tab right-click
            var tabBorder = leftPane.FindControl<ItemsControl>("TabsControl")!
                .GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("tabItem"));
            var tabCenter = tabBorder.TranslatePoint(new Point(tabBorder.Bounds.Width * 0.35, tabBorder.Bounds.Height * 0.5), view)!.Value;
            view.MouseDown(tabCenter, MouseButton.Right);
            view.MouseUp(tabCenter, MouseButton.Right);
            WaitUntil(() => tabBorder.ContextMenu is { IsOpen: true });
            var hasTabMenu = tabBorder.ContextMenu is { IsOpen: true };
            tabBorder.ContextMenu?.Close();
            Dispatcher.UIThread.RunJobs();

            // Path bar ContextRequested
            pathBar.RaiseEvent(new ContextRequestedEventArgs { RoutedEvent = Control.ContextRequestedEvent, Source = pathBar });
            WaitUntil(() => pathBar.ContextMenu is { IsOpen: true });
            var hasPathMenu = pathBar.ContextMenu is { IsOpen: true };
            pathBar.ContextMenu?.Close();
            Dispatcher.UIThread.RunJobs();

            view.Close();
            return (hasFileMenu, hasEmptyMenu, hasTabMenu, hasPathMenu);
        });

        Assert.True(fileMenuOpened);
        Assert.True(emptyMenuOpened);
        Assert.True(tabMenuOpened);
        Assert.True(pathMenuOpened);
    }

    [Fact]
    public void BuildCustomOpenStartInfo_MacOsAppBundles_HandlesArgsAndDashPrefixesWithoutMisorderingDoubleDash()
    {
        var macRunner = new FakeProcessRunner();
        var macSvc = new PlatformIntegrationService(
            macRunner,
            () => OSPlatform.OSX,
            fileExists: p => p == "/usr/bin/open",
            directoryExists: _ => true,
            getEnvironmentVariable: _ => null);

        // 1. Extra flag with regular path: '--' must NOT appear before '--args'.
        var sublimWithFlag = new AppLauncherOption("Sublime Text", "/Applications/Sublime Text.app", ["--new-window"], IsMacAppBundle: true);
        var infoFlag = macSvc.BuildCustomOpenStartInfo(sublimWithFlag, "/tmp/demo.txt", OSPlatform.OSX);
        Assert.NotNull(infoFlag);
        Assert.Equal(["-a", "/Applications/Sublime Text.app", "/tmp/demo.txt", "--args", "--new-window"], infoFlag!.ArgumentList);

        // 2. Extra flag with '-'-prefixed filename: prefixes './' when '--' is omitted before '--args'.
        var infoDash = macSvc.BuildCustomOpenStartInfo(sublimWithFlag, "-notes.txt", OSPlatform.OSX);
        Assert.NotNull(infoDash);
        Assert.Equal(["-a", "/Applications/Sublime Text.app", "./-notes.txt", "--args", "--new-window"], infoDash!.ArgumentList);

        // 3. Standalone '{file}' / '%f' with '--wait' or another flag stays before '--args' and translates '-w'/'--wait' to '-W'.
        var waitAndStandalone = new AppLauncherOption("TextEdit", "/System/Applications/TextEdit.app", ["--wait", "{file}"], IsMacAppBundle: true);
        var infoWaitOnly = macSvc.BuildCustomOpenStartInfo(waitAndStandalone, "/tmp/demo.txt", OSPlatform.OSX);
        Assert.NotNull(infoWaitOnly);
        Assert.Equal(["-W", "-a", "/System/Applications/TextEdit.app", "--", "/tmp/demo.txt"], infoWaitOnly!.ArgumentList);

        var standaloneWithFlag = new AppLauncherOption("Sublime Text", "/Applications/Sublime Text.app", ["-w", "--new-window", "%f"], IsMacAppBundle: true);
        var infoWaitAndFlag = macSvc.BuildCustomOpenStartInfo(standaloneWithFlag, "/tmp/demo.txt", OSPlatform.OSX);
        Assert.NotNull(infoWaitAndFlag);
        Assert.Equal(["-W", "-a", "/Applications/Sublime Text.app", "/tmp/demo.txt", "--args", "--new-window"], infoWaitAndFlag!.ArgumentList);

        // 4. Embedded placeholder inside a flag puts the flag under '--args' without duplicating filePath before '--args'.
        var embeddedArg = new AppLauncherOption("MyApp", "/Applications/MyApp.app", ["--file={file}"], IsMacAppBundle: true);
        var infoEmbedded = macSvc.BuildCustomOpenStartInfo(embeddedArg, "/tmp/demo.txt", OSPlatform.OSX);
        Assert.NotNull(infoEmbedded);
        Assert.Equal(["-a", "/Applications/MyApp.app", "--args", "--file=/tmp/demo.txt"], infoEmbedded!.ArgumentList);
    }

    [Fact]
    public void BuildCustomOpenStartInfo_LinuxRunInTerminal_ReturnsNullWhenNoTerminalAvailable()
    {
        var runner = new FakeProcessRunner();
        runner.AvailableExecutables.Add("vim");
        var linuxSvc = new PlatformIntegrationService(
            runner,
            () => OSPlatform.Linux,
            fileExists: _ => true,
            directoryExists: _ => true,
            getEnvironmentVariable: _ => null);

        var opt = new AppLauncherOption("Vim", "vim", ["--readonly", "%f"], RunInTerminal: true);
        Assert.Null(linuxSvc.BuildCustomOpenStartInfo(opt, "/tmp/demo.txt", OSPlatform.Linux));
    }

    [Fact]
    public void TryParseDesktopEntry_ValidatesTryExec_AndUnescapesDoublePercent()
    {
        var tryExecDesktop = Path.Combine(_root, "tryexec.desktop");
        File.WriteAllText(tryExecDesktop, """
            [Desktop Entry]
            Type=Application
            Name=TryExec App
            TryExec=custom-tryexec-bin
            Exec=custom-exec-bin %f
            """);

        Assert.False(PlatformIntegrationService.TryParseDesktopEntry(tryExecDesktop, out _, _ => null));
        Assert.True(PlatformIntegrationService.TryParseDesktopEntry(
            tryExecDesktop,
            out var parsedTryExec,
            cmd => cmd == "custom-tryexec-bin" ? "/usr/bin/custom-tryexec-bin" : null));
        Assert.Equal("TryExec App", parsedTryExec.DisplayName);

        var percentDesktop = Path.Combine(_root, "percent.desktop");
        File.WriteAllText(percentDesktop, """
            [Desktop Entry]
            Type=Application
            Name=Percent App
            Exec=mytool --format %%s --literal %%f %f
            """);
        Assert.True(PlatformIntegrationService.TryParseDesktopEntry(percentDesktop, out var percentOpt));
        var runner = new FakeProcessRunner();
        runner.AvailableExecutables.Add("mytool");
        var linuxSvc = new PlatformIntegrationService(runner, () => OSPlatform.Linux);
        var startInfo = linuxSvc.BuildCustomOpenStartInfo(percentOpt, "/tmp/demo.txt", OSPlatform.Linux);
        Assert.NotNull(startInfo);
        Assert.Equal(["--format", "%s", "--literal", "%f", "/tmp/demo.txt"], startInfo!.ArgumentList);
    }

    [Fact]
    public async Task ProcessRunner_RunAsync_KillsTimedOutProcessAndReturnsFailure()
    {
        var runner = new ProcessRunner();
        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1")
            : new ProcessStartInfo("/bin/sh", "-c \"sleep 30\"");

        var sw = Stopwatch.StartNew();
        var result = await runner.RunAsync(psi, TimeSpan.FromMilliseconds(200));
        sw.Stop();

        Assert.False(result.Succeeded);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Timed out process took too long to terminate: {sw.Elapsed}");
    }

    [Fact]
    public void GetLinuxApplicationDirectories_IncludesXdgFlatpakAndSnapDeduplicated()
    {
        var svc = new PlatformIntegrationService(
            new FakeProcessRunner(),
            () => OSPlatform.Linux,
            getEnvironmentVariable: name => name switch
            {
                "XDG_DATA_HOME" => "/custom/data-home",
                "XDG_DATA_DIRS" => "/opt/share:/usr/share/:/var/lib/flatpak/exports/share:",
                _ => null,
            });

        var dirs = svc.GetLinuxApplicationDirectories();

        Assert.Equal("/custom/data-home/applications", dirs[0]);
        Assert.Contains("/opt/share/applications", dirs);
        Assert.Contains("/usr/share/applications", dirs);
        Assert.Contains("/var/lib/flatpak/exports/share/applications", dirs);
        Assert.Contains("/var/lib/snapd/desktop/applications", dirs);
        Assert.Contains("/usr/local/share/applications", dirs);
        Assert.Equal(dirs.Count, dirs.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task PlatformIntegrationService_MacOs_ShowPropertiesOsascript_DiscoverApps_AndOpenWithFlow()
    {
        // 1. ShowPropertiesAsync on macOS passes path via osascript argv and falls back on failure/missing/multi/remote.
        var okRunner = new FakeProcessRunner { RunResultToReturn = new ProcessRunResult(true, 0, string.Empty, string.Empty) };
        var macSvc = new PlatformIntegrationService(
            okRunner,
            () => OSPlatform.OSX,
            fileExists: p => p == "/usr/bin/osascript",
            directoryExists: _ => true,
            getEnvironmentVariable: _ => null);

        var specialItem = new FileViewModel(new FileOrDirectory { Name = "it's \"quoted\".txt", FullPath = "/tmp/it's \"quoted\".txt", File = new() { SizeBytes = 10 } });
        var propOk = await macSvc.ShowPropertiesAsync([specialItem], isLocal: true, () => throw new InvalidOperationException("Fallback should not run"));
        Assert.Equal(PlatformActionOutcome.NativeSucceeded, propOk.Outcome);
        var osascriptCmd = Assert.Single(okRunner.RunCommands);
        Assert.Equal("/usr/bin/osascript", osascriptCmd.FileName);
        Assert.Equal("-e", osascriptCmd.ArgumentList[0]);
        Assert.Equal(specialItem.FullPath, osascriptCmd.ArgumentList[2]);

        var failRunner = new FakeProcessRunner { RunResultToReturn = new ProcessRunResult(false, 1, string.Empty, "finder denied") };
        var macFailSvc = new PlatformIntegrationService(
            failRunner,
            () => OSPlatform.OSX,
            fileExists: p => p == "/usr/bin/osascript",
            directoryExists: _ => true);
        var fallbackCount = 0;
        var propFail = await macFailSvc.ShowPropertiesAsync([specialItem], isLocal: true, () => { fallbackCount++; return Task.CompletedTask; });
        Assert.Equal(PlatformActionOutcome.FallbackUsed, propFail.Outcome);
        Assert.Equal(1, fallbackCount);

        var macMissingSvc = new PlatformIntegrationService(
            new FakeProcessRunner(),
            () => OSPlatform.OSX,
            fileExists: _ => false,
            directoryExists: _ => true);
        var propMissing = await macMissingSvc.ShowPropertiesAsync([specialItem], isLocal: true, () => { fallbackCount++; return Task.CompletedTask; });
        Assert.Equal(PlatformActionOutcome.FallbackUsed, propMissing.Outcome);
        Assert.Equal(2, fallbackCount);

        var secondItem = new FileViewModel(new FileOrDirectory { Name = "b.txt", FullPath = "/tmp/b.txt", File = new() { SizeBytes = 5 } });
        var propMulti = await macSvc.ShowPropertiesAsync([specialItem, secondItem], isLocal: true, () => { fallbackCount++; return Task.CompletedTask; });
        Assert.Equal(PlatformActionOutcome.FallbackUsed, propMulti.Outcome);
        Assert.Equal(3, fallbackCount);

        var propRemote = await macSvc.ShowPropertiesAsync([specialItem], isLocal: false, () => { fallbackCount++; return Task.CompletedTask; });
        Assert.Equal(PlatformActionOutcome.FallbackUsed, propRemote.Outcome);
        Assert.Equal(4, fallbackCount);

        // 2. DiscoverInstalledApplications(OSX) sorts case-insensitively, dedupes preferring first root, ignores non-.app & missing roots.
        var appsRoot1 = Path.Combine(_root, "mac-apps-1");
        var appsRoot2 = Path.Combine(_root, "mac-apps-2");
        var missingRoot = Path.Combine(_root, "mac-apps-missing");
        System.IO.Directory.CreateDirectory(Path.Combine(appsRoot1, "Zeta.app"));
        System.IO.Directory.CreateDirectory(Path.Combine(appsRoot1, "Alpha.app"));
        System.IO.Directory.CreateDirectory(Path.Combine(appsRoot1, "NotAnApp"));
        System.IO.Directory.CreateDirectory(Path.Combine(appsRoot2, "alpha.app"));
        System.IO.Directory.CreateDirectory(Path.Combine(appsRoot2, "Beta.app"));

        var openRunner = new FakeProcessRunner();
        var discoverSvc = new PlatformIntegrationService(
            openRunner,
            () => OSPlatform.OSX,
            fileExists: p => p == "/usr/bin/open",
            directoryExists: System.IO.Directory.Exists,
            macAppDirectories: [appsRoot1, missingRoot, appsRoot2]);

        var discovered = discoverSvc.DiscoverInstalledApplications(OSPlatform.OSX);
        Assert.Equal(["Alpha", "Beta", "Zeta"], discovered.Select(a => a.DisplayName).ToArray());
        Assert.Equal(Path.Combine(appsRoot1, "Alpha.app"), discovered[0].ExecutableOrCommand);
        Assert.All(discovered, a => Assert.True(a.IsMacAppBundle));

        // 3. OpenWithAsync on macOS passes discovered apps to picker, launches open -a <bundle> -- <file>, and handles cancellation.
        var openRes = await discoverSvc.OpenWithAsync(
            specialItem.FullPath,
            isLocal: true,
            apps => Task.FromResult<AppLauncherOption?>(apps.Single(a => a.DisplayName == "Beta")));
        Assert.Equal(PlatformActionOutcome.FallbackUsed, openRes.Outcome);
        var openCmd = Assert.Single(openRunner.StartedProcesses);
        Assert.Equal("/usr/bin/open", openCmd.FileName);
        Assert.Equal(["-a", Path.Combine(appsRoot2, "Beta.app"), "--", specialItem.FullPath], openCmd.ArgumentList);

        var cancelRes = await discoverSvc.OpenWithAsync(specialItem.FullPath, isLocal: true, _ => Task.FromResult<AppLauncherOption?>(null));
        Assert.Equal(PlatformActionOutcome.Cancelled, cancelRes.Outcome);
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

    private sealed class MockPlatformIntegrationService : IPlatformIntegrationService
    {
        public bool IsLocalPathSupported(IFileProvider? provider) => provider is LocalFileProvider or CustomLocalProvider;

        public Task<PlatformActionResult> OpenWithAsync(string path, bool isLocal, Func<IReadOnlyList<AppLauncherOption>, Task<AppLauncherOption?>> fallbackPicker) =>
            Task.FromResult(new PlatformActionResult(PlatformActionOutcome.NativeSucceeded));

        public Task<PlatformActionResult> ShowPropertiesAsync(IReadOnlyList<FileViewModel> items, bool isLocal, Func<Task> fallbackProperties) =>
            Task.FromResult(new PlatformActionResult(PlatformActionOutcome.NativeSucceeded));

        public Task<PlatformActionResult> OpenTerminalHereAsync(string directoryPath, bool isLocal) =>
            Task.FromResult(new PlatformActionResult(PlatformActionOutcome.NativeSucceeded));
    }

    private sealed class FakeProcessRunner : IProcessRunner
    {
        public HashSet<string> AvailableExecutables { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<ProcessStartInfo> StartedProcesses { get; } = [];
        public List<ProcessStartInfo> RunCommands { get; } = [];
        public ProcessRunResult RunResultToReturn { get; set; } = new(false, 1, string.Empty, string.Empty);

        public bool Start(ProcessStartInfo startInfo)
        {
            StartedProcesses.Add(startInfo);
            return true;
        }

        public Task<ProcessRunResult> RunAsync(ProcessStartInfo startInfo, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            RunCommands.Add(startInfo);
            return Task.FromResult(RunResultToReturn);
        }

        public string? FindExecutableInPath(string executableName) =>
            AvailableExecutables.Contains(executableName) ? $"/usr/bin/{executableName}" : null;
    }
}
