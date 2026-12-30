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
using System.Linq;
using System.Reactive.Disposables;
using CrabCommander.Common;
using CrabCommander.UI.Commands;
using CrabCommander.UI.ViewModels;
using HanumanInstitute.MvvmDialogs.Avalonia;

namespace CrabCommander.Tests;

/// <summary>
/// The registry is the one place a command is defined: the bottom strip, the key bindings and the
/// palette all bind to the same descriptor, so this is where "every command is registered once"
/// is pinned down.
/// </summary>
public class CommandRegistryTests
{
    private static MainViewModel CreateViewModel()
        => new(new FakeFileProvider([]), Disposable.Empty, new DialogService(), settingsService: null, themeCatalog: null);

    [Fact]
    public void EveryRegisteredCommand_HasAUniqueIdAndATitle()
    {
        using var vm = CreateViewModel();

        var ids = vm.Commands.Ids;

        Assert.NotEmpty(ids);
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.All(vm.Commands.Commands, command => Assert.False(string.IsNullOrWhiteSpace(command.Title)));
        Assert.All(vm.Commands.Commands, command => Assert.False(string.IsNullOrWhiteSpace(command.Category)));
    }

    [Fact]
    public void RegisteringTheSameIdTwice_IsRejected()
    {
        var registry = new CommandRegistry();
        registry.Register(new CommandDescriptor("copy.files", "Copy files", "File", "F5", () => { }));

        var failure = Assert.Throws<InvalidOperationException>(() =>
            registry.Register(new CommandDescriptor("copy.files", "Something else", "File", "F5", () => { })));

        Assert.Contains("copy.files", failure.Message);
    }

    /// <summary>
    /// The palette entry for F5/F6/F9 has to be the command the existing binding uses, not a
    /// second command that happens to do the same thing — otherwise the palette drifts.
    /// </summary>
    [Fact]
    public void TheBottomStripAndBindings_UseTheSameCommandObjectsAsThePalette()
    {
        using var vm = CreateViewModel();

        Assert.Same(vm.CopyFilesCommand, vm.Commands.Get(CommandIds.CopyFiles).Command);
        Assert.Same(vm.MoveFilesCommand, vm.Commands.Get(CommandIds.MoveFiles).Command);
        Assert.Same(vm.OpenSettingsCommand, vm.Commands.Get(CommandIds.OpenSettings).Command);
        Assert.Same(vm.ShowCommandPaletteCommand, vm.Commands.Get(CommandIds.ShowCommandPalette).Command);
        Assert.Same(vm.ShowJumpToAnywhereCommand, vm.Commands.Get(CommandIds.JumpToAnywhere).Command);
        Assert.Same(vm.ExitCommand, vm.Commands.Get(CommandIds.ExitApplication).Command);
        Assert.Same(vm.NavigateBackCommand, vm.Commands.Get(CommandIds.NavigateBack).Command);
        Assert.Same(vm.NavigateForwardCommand, vm.Commands.Get(CommandIds.NavigateForward).Command);
        Assert.Same(vm.RefreshCommand, vm.Commands.Get(CommandIds.Refresh).Command);
        Assert.Same(vm.ShowHistoryCommand, vm.Commands.Get(CommandIds.ShowHistory).Command);
        Assert.Same(vm.EditPathCommand, vm.Commands.Get(CommandIds.EditPath).Command);
        Assert.Same(vm.ShowBookmarksCommand, vm.Commands.Get(CommandIds.ShowBookmarks).Command);
        Assert.Same(vm.ToggleBookmarkCommand, vm.Commands.Get(CommandIds.ToggleBookmark).Command);
        Assert.Same(vm.ShowLeftDrivePickerCommand, vm.Commands.Get(CommandIds.ShowLeftDrivePicker).Command);
        Assert.Same(vm.ShowRightDrivePickerCommand, vm.Commands.Get(CommandIds.ShowRightDrivePicker).Command);
        Assert.Same(vm.ShowDrivePickerCommand, vm.Commands.Get(CommandIds.ShowDrivePicker).Command);
        Assert.Same(vm.OpenFileCommand, vm.Commands.Get(CommandIds.OpenFile).Command);
        Assert.Same(vm.ViewFileCommand, vm.Commands.Get(CommandIds.ViewFile).Command);
        Assert.Same(vm.ToggleQuickViewCommand, vm.Commands.Get(CommandIds.ToggleQuickView).Command);
        Assert.Same(vm.RenameFileCommand, vm.Commands.Get(CommandIds.RenameFile).Command);
        Assert.True(vm.Commands.Get(CommandIds.RenameFile).IsEnabled);
        Assert.Same(vm.NewFolderCommand, vm.Commands.Get(CommandIds.NewFolder).Command);
        Assert.True(vm.Commands.Get(CommandIds.NewFolder).IsEnabled);
        Assert.Same(vm.DeleteFilesCommand, vm.Commands.Get(CommandIds.DeleteFiles).Command);
        Assert.True(vm.Commands.Get(CommandIds.DeleteFiles).IsEnabled);
        Assert.Same(vm.PermanentDeleteFilesCommand, vm.Commands.Get(CommandIds.PermanentDeleteFiles).Command);
        Assert.True(vm.Commands.Get(CommandIds.PermanentDeleteFiles).IsEnabled);
        Assert.Same(vm.ClipboardCopyCommand, vm.Commands.Get(CommandIds.ClipboardCopy).Command);
        Assert.Same(vm.ClipboardCutCommand, vm.Commands.Get(CommandIds.ClipboardCut).Command);
        Assert.Same(vm.ClipboardPasteCommand, vm.Commands.Get(CommandIds.ClipboardPaste).Command);
        Assert.Same(vm.ClipboardPasteMoveCommand, vm.Commands.Get(CommandIds.ClipboardPasteMove).Command);
        Assert.Same(vm.CopyPathsCommand, vm.Commands.Get(CommandIds.CopyPaths).Command);
        Assert.Same(vm.SelectAllCommand, vm.Commands.Get(CommandIds.SelectAll).Command);
        Assert.Same(vm.DeselectAllCommand, vm.Commands.Get(CommandIds.DeselectAll).Command);
        Assert.Same(vm.InvertSelectionCommand, vm.Commands.Get(CommandIds.InvertSelection).Command);
        Assert.Same(vm.SelectByPatternCommand, vm.Commands.Get(CommandIds.SelectByPattern).Command);
        Assert.Same(vm.DeselectByPatternCommand, vm.Commands.Get(CommandIds.DeselectByPattern).Command);
        Assert.Same(vm.SelectSameExtensionCommand, vm.Commands.Get(CommandIds.SelectSameExtension).Command);
        Assert.Same(vm.ToggleSelectionAndAdvanceCommand, vm.Commands.Get(CommandIds.ToggleSelectionAndAdvance).Command);
    }

    /// <summary>F4 and Shift+F4 are enabled for local sessions and disabled for non-local sessions.</summary>
    [Fact]
    public void EditCommands_AreEnabledOnLocalAndDisabledOnNonLocalSessions()
    {
        using var nonLocal = CreateViewModel();
        using var local = new MainViewModel(
            new FakeFileProvider([]),
            Disposable.Empty,
            new DialogService(),
            settingsService: null,
            themeCatalog: null,
            serverKey: CrabCommander.Common.Settings.ServerScopeKey.Local);

        foreach (var id in new[] { CommandIds.EditFile, CommandIds.NewFileAndEdit })
        {
            var disabledCommand = nonLocal.Commands.Get(id);
            Assert.False(disabledCommand.IsEnabled);
            Assert.False(disabledCommand.Command.CanExecute(null));

            var enabledCommand = local.Commands.Get(id);
            Assert.True(enabledCommand.IsEnabled);
            Assert.True(enabledCommand.Command.CanExecute(null));
        }

        Assert.Same(local.EditFileCommand, local.Commands.Get(CommandIds.EditFile).Command);
        Assert.Same(local.NewFileAndEditCommand, local.Commands.Get(CommandIds.NewFileAndEdit).Command);
    }

    [Fact]
    public void AnUnknownId_IsNotFound()
    {
        using var vm = CreateViewModel();

        Assert.Null(vm.Commands.Find("no.such.command"));
        Assert.Throws<KeyNotFoundException>(() => vm.Commands.Get("no.such.command"));
    }
}
