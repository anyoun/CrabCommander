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
using System.Reactive;
using CrabCommander.UI.Commands;
using HanumanInstitute.MvvmDialogs;
using ReactiveUI;

namespace CrabCommander.UI.ViewModels;

public sealed record ShortcutReferenceItem(string Category, string Action, string Shortcut);

public class KeyboardShortcutsDialogViewModel : ViewModelBase, IModalDialogViewModel, ICloseable
{
    public string Title => "Keyboard Shortcuts";

    public IReadOnlyList<ShortcutReferenceItem> Shortcuts { get; }

    public bool? DialogResult { get; set; }

    public event EventHandler? RequestClose;

    public ReactiveCommand<Unit, Unit> CloseCommand { get; }

    public KeyboardShortcutsDialogViewModel(bool? isCompactMenuBarSupported = null)
    {
        var showMenuBarShortcut = isCompactMenuBarSupported ?? !CommandGestures.IsMacOs;
        var shortcuts = new List<ShortcutReferenceItem>
        {
            new("Files", "Open / Enter Folder", "Enter"),
            new("Files", "Preview File", "F3"),
            new("Files", "Toggle Quick View", CommandGestures.ToggleQuickView),
            new("Files", "Edit File", "F4"),
            new("Files", "New File & Edit", "Shift+F4"),
            new("Files", "Copy Files (Other Pane)", "F5"),
            new("Files", "Move Files (Other Pane)", "F6"),
            new("Files", "New Folder", "F7"),
            new("Files", "Delete", CommandGestures.Delete),
            new("Files", "Delete Permanently", CommandGestures.PermanentDelete),
            new("Files", "Rename", CommandGestures.Rename),
            new("Clipboard", "Cut", CommandGestures.ClipboardCut),
            new("Clipboard", "Copy", CommandGestures.ClipboardCopy),
            new("Clipboard", "Paste", CommandGestures.ClipboardPaste),
            new("Clipboard", "Move Here (Paste)", CommandGestures.ClipboardPasteMove),
            new("Clipboard", "Copy Path(s)", CommandGestures.CopyPaths),
            new("Selection", "Select All / Deselect All", $"{CommandGestures.SelectAll} / {CommandGestures.DeselectAll}"),
            new("Selection", "Toggle & Advance", "Insert"),
            new("Selection", "Invert / Pattern", "Num * / Num + / Num -"),
            new("Selection", "Select Same Extension", CommandGestures.SelectSameExtension),
            new("Navigation", "Back / Forward", $"{CommandGestures.NavigateBack} / {CommandGestures.NavigateForward}"),
            new("Navigation", "Edit Path", $"{CommandGestures.EditPath} / Alt+D"),
            new("Navigation", "Refresh", CommandGestures.Refresh),
            new("Navigation", "Bookmarks / History", $"{CommandGestures.ShowBookmarks} / {CommandGestures.History}"),
            new("Navigation", "Swap Panes", CommandGestures.SwapPanes),
            new("Navigation", "Open Folder in Opposite Pane", CommandGestures.OpenFolderInOppositePane),
            new("Search", "Jump to Anywhere", CommandGestures.JumpToAnywhere),
            new("Search", "Find Files in Pane", $"{CommandGestures.FindFiles} / Alt+F7"),
            new("Search", "Full-Text Search in Pane", CommandGestures.FullTextSearch),
            new("Search", "Reveal in Folder", CommandGestures.RevealInFolder),
            new("Search", "Reveal in Opposite Pane", CommandGestures.RevealInOppositePane),
            new("Tabs", "New Tab / Close Tab", $"{CommandGestures.NewTab} / {CommandGestures.CloseTab}"),
            new("Tabs", "Reopen Closed Tab", CommandGestures.ReopenClosedTab),
            new("Tabs", "Next / Previous Tab", $"{CommandGestures.NextTab} / {CommandGestures.PreviousTab}"),
            new("Tabs", "Move Tab Left / Right", $"{CommandGestures.MoveTabLeft} / {CommandGestures.MoveTabRight}"),
            new("View", "Details / Thumbnails", $"{CommandGestures.ViewDetails} / {CommandGestures.ViewThumbnails}"),
        };

        if (showMenuBarShortcut)
        {
            shortcuts.Add(new("View", "Toggle Menu Bar", CommandGestures.ToggleMenuBar));
        }

        shortcuts.Add(new("Commands", "Command Palette", CommandGestures.Palette));
        shortcuts.Add(new("Commands", "Settings", "F9 / Ctrl+,"));
        Shortcuts = shortcuts;

        CloseCommand = ReactiveCommand.Create(() =>
        {
            DialogResult = true;
            RequestClose?.Invoke(this, EventArgs.Empty);
        });
    }
}
