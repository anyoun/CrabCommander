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
using System.Runtime.InteropServices;
using Avalonia.Input;

namespace CrabCommander.UI.Commands;

/// <summary>The stable ids of the built-in commands. These are history keys, so they must not change.</summary>
public static class CommandIds
{
    public const string CopyFiles = "copy.files";
    public const string MoveFiles = "move.files";
    public const string OpenSettings = "settings.open";
    public const string ShowConnectionSecurity = "security.connection.details";
    public const string ShowCommandPalette = "palette.show";
    public const string ExitApplication = "app.exit";
    public const string OpenFile = "file.open";
    public const string ViewFile = "file.view";
    public const string ToggleQuickView = "file.quickview";
    public const string EditFile = "file.edit";
    public const string NewFileAndEdit = "file.new.edit";
    public const string RenameFile = "file.rename";
    public const string NewFolder = "folder.new";
    public const string DeleteFiles = "files.delete";
    public const string PermanentDeleteFiles = "files.delete.permanent";
    public const string ClipboardCopy = "clipboard.copy";
    public const string ClipboardCut = "clipboard.cut";
    public const string ClipboardPaste = "clipboard.paste";
    public const string ClipboardPasteMove = "clipboard.paste.move";
    public const string CopyPaths = "file.copyPath";
    public const string NewTab = "tab.new";
    public const string CloseTab = "tab.close";
    public const string NextTab = "tab.next";
    public const string PreviousTab = "tab.previous";
    public const string MoveTabLeft = "tab.move.left";
    public const string MoveTabRight = "tab.move.right";
    public const string NavigateBack = "nav.back";
    public const string NavigateForward = "nav.forward";
    public const string Refresh = "nav.refresh";
    public const string ShowHistory = "nav.history";
    public const string EditPath = "nav.editPath";
    public const string ShowBookmarks = "bookmarks.show";
    public const string ToggleBookmark = "bookmarks.toggle";
    public const string ShowLeftDrivePicker = "drives.left";
    public const string ShowRightDrivePicker = "drives.right";
    public const string ShowDrivePicker = "drives.active";
    public const string ViewDetails = "pane.view.details";
    public const string ViewThumbnails = "pane.view.thumbnails";
    public const string ViewThumbnailsOverlay = "pane.view.thumbnails.overlay";
    public const string ToggleViewMode = "pane.view.toggle";
    public const string ToggleThumbnailOverlay = "pane.view.thumbnails.toggle_overlay";
    public const string ThumbnailZoomIn = "pane.view.zoom_in";
    public const string ThumbnailZoomOut = "pane.view.zoom_out";
    public const string SelectAll = "selection.selectAll";
    public const string DeselectAll = "selection.deselectAll";
    public const string InvertSelection = "selection.invert";
    public const string SelectByPattern = "selection.selectByPattern";
    public const string DeselectByPattern = "selection.deselectByPattern";
    public const string SelectSameExtension = "selection.selectSameExtension";
    public const string ToggleSelectionAndAdvance = "selection.toggleAndAdvance";
    public const string ToggleMenuBar = "view.toggleMenuBar";
    public const string DuplicateTab = "tab.duplicate";
    public const string CloseOtherTabs = "tab.closeOthers";
    public const string CloseTabsToRight = "tab.closeToRight";
    public const string TogglePinTab = "tab.togglePin";
    public const string ReopenClosedTab = "tab.reopenClosed";
    public const string SwapPanes = "pane.swap";
    public const string OpenFolderInOppositePane = "pane.openInOpposite";
    public const string OpenWith = "file.openWith";
    public const string ShowProperties = "file.properties";
    public const string OpenTerminalHere = "tools.openTerminal";
    public const string ShowKeyboardShortcuts = "help.shortcuts";
    public const string ShowAbout = "help.about";
    public const string RevealInFolder = "search.revealInFolder";
    public const string RevealInOppositePane = "search.revealInOppositePane";
    public const string BookmarkSearch = "search.bookmark";
    public const string JumpToAnywhere = "search.jumpToAnywhere";
    public const string FindFiles = "search.findFiles";
    public const string FullTextSearch = "search.fullText";
}

/// <summary>
/// Gesture labels and the gestures that actually bind them. macOS uses the Command key (Avalonia's
/// <c>Meta</c>) where the other platforms use Ctrl, and the label has to match what is bound.
/// </summary>
public static class CommandGestures
{
    /// <summary>Ctrl+Shift+P, or Cmd+Shift+P on macOS, as shown in the palette.</summary>
    public static string Palette => IsMacOs ? "Cmd+Shift+P" : "Ctrl+Shift+P";

    /// <summary>Ctrl+T, or Cmd+T on macOS.</summary>
    public static string NewTab => IsMacOs ? "Cmd+T" : "Ctrl+T";

    /// <summary>Ctrl+W, or Cmd+W on macOS.</summary>
    public static string CloseTab => IsMacOs ? "Cmd+W" : "Ctrl+W";

    public static string NextTab => "Ctrl+Tab";

    public static string PreviousTab => "Ctrl+Shift+Tab";

    /// <summary>Ctrl+Shift+PageUp, or Cmd+Shift+PageUp on macOS.</summary>
    public static string MoveTabLeft => IsMacOs ? "Cmd+Shift+PageUp" : "Ctrl+Shift+PageUp";

    /// <summary>Ctrl+Shift+PageDown, or Cmd+Shift+PageDown on macOS.</summary>
    public static string MoveTabRight => IsMacOs ? "Cmd+Shift+PageDown" : "Ctrl+Shift+PageDown";

    /// <summary>Ctrl+Shift+T, or Cmd+Shift+T on macOS.</summary>
    public static string ReopenClosedTab => IsMacOs ? "Cmd+Shift+T" : "Ctrl+Shift+T";

    /// <summary>Ctrl+U, or Cmd+U on macOS.</summary>
    public static string SwapPanes => IsMacOs ? "Cmd+U" : "Ctrl+U";

    /// <summary>Alt+I (Opt+I on macOS).</summary>
    public static string OpenFolderInOppositePane => IsMacOs ? "Opt+I" : "Alt+I";

    public static string NavigateBack => "Alt+Left";

    public static string NavigateForward => "Alt+Right";

    /// <summary>Ctrl+R, or Cmd+R on macOS.</summary>
    public static string Refresh => IsMacOs ? "Cmd+R" : "Ctrl+R";

    public static string History => "Alt+Down";

    /// <summary>Ctrl+L (Cmd+L on macOS), or Alt+D.</summary>
    public static string EditPath => IsMacOs ? "Cmd+L" : "Ctrl+L";

    /// <summary>Ctrl+D, or Cmd+D on macOS.</summary>
    public static string ShowBookmarks => IsMacOs ? "Cmd+D" : "Ctrl+D";

    /// <summary>Ctrl+Shift+D, or Cmd+Shift+D on macOS.</summary>
    public static string ToggleBookmark => IsMacOs ? "Cmd+Shift+D" : "Ctrl+Shift+D";

    public static string LeftDrivePicker => "Alt+F1";

    public static string RightDrivePicker => "Alt+F2";

    public static string ToggleQuickView => "Ctrl+Q";

    /// <summary>Ctrl+F, or Cmd+F on macOS.</summary>
    public static string Find => IsMacOs ? "Cmd+F" : "Ctrl+F";

    /// <summary>Ctrl+Shift+R, or Cmd+Shift+R on macOS.</summary>
    public static string RevealInFolder => IsMacOs ? "Cmd+Shift+R" : "Ctrl+Shift+R";

    /// <summary>Ctrl+P, or Cmd+P on macOS.</summary>
    public static string JumpToAnywhere => IsMacOs ? "Cmd+P" : "Ctrl+P";

    /// <summary>Ctrl+F, or Cmd+F on macOS (also Alt+F7).</summary>
    public static string FindFiles => IsMacOs ? "Cmd+F" : "Ctrl+F";

    /// <summary>Ctrl+Shift+F, or Cmd+Shift+F on macOS.</summary>
    public static string FullTextSearch => IsMacOs ? "Cmd+Shift+F" : "Ctrl+Shift+F";

    /// <summary>Ctrl+Alt+R, or Cmd+Opt+R on macOS.</summary>
    public static string RevealInOppositePane => IsMacOs ? "Cmd+Opt+R" : "Ctrl+Alt+R";

    /// <summary>Ctrl+1, or Cmd+1 on macOS.</summary>
    public static string ViewDetails => IsMacOs ? "Cmd+1" : "Ctrl+1";

    /// <summary>Ctrl+2, or Cmd+2 on macOS.</summary>
    public static string ViewThumbnails => IsMacOs ? "Cmd+2" : "Ctrl+2";

    /// <summary>Ctrl+3, or Cmd+3 on macOS.</summary>
    public static string ViewThumbnailsOverlay => IsMacOs ? "Cmd+3" : "Ctrl+3";

    public static string Rename => "Shift+F6 / F2";

    public static string Delete => "F8 / Delete";

    public static string PermanentDelete => "Shift+F8 / Shift+Delete";

    public static string ClipboardCopy => IsMacOs ? "Cmd+C" : "Ctrl+C";

    public static string ClipboardCut => IsMacOs ? "Cmd+X" : "Ctrl+X";

    public static string ClipboardPaste => IsMacOs ? "Cmd+V" : "Ctrl+V";

    public static string ClipboardPasteMove => IsMacOs ? "Cmd+Opt+V" : "Ctrl+Alt+V";

    public static string CopyPaths => IsMacOs ? "Cmd+Shift+C" : "Ctrl+Shift+C";

    /// <summary>Ctrl+A, or Cmd+A on macOS.</summary>
    public static string SelectAll => IsMacOs ? "Cmd+A" : "Ctrl+A";

    /// <summary>Ctrl+Shift+A, or Cmd+Shift+A on macOS.</summary>
    public static string DeselectAll => IsMacOs ? "Cmd+Shift+A" : "Ctrl+Shift+A";

    public static string InvertSelection => "Num *";

    public static string SelectByPattern => "Num +";

    public static string DeselectByPattern => "Num -";

    /// <summary>Alt+Num +, or Opt+Num + on macOS.</summary>
    public static string SelectSameExtension => IsMacOs ? "Opt+Num +" : "Alt+Num +";

    public static string ToggleSelectionAndAdvance => "Insert";

    /// <summary>Ctrl+Shift+M, or Cmd+Shift+M on macOS.</summary>
    public static string ToggleMenuBar => IsMacOs ? "Cmd+Shift+M" : "Ctrl+Shift+M";

    /// <summary>
    /// The palette gesture the window binds in XAML. It is built from the platform's command modifier
    /// rather than parsed from the <see cref="Palette"/> string because a gesture string is parsed the
    /// same way everywhere ("Ctrl" is always <see cref="KeyModifiers.Control"/>) and
    /// <see cref="KeyGesture.Matches"/> compares modifiers exactly, so on macOS - where the Command key
    /// reports <see cref="KeyModifiers.Meta"/> - a "Ctrl+Shift+P" gesture would never match Cmd+Shift+P.
    /// </summary>
    public static KeyGesture PaletteGesture { get; } = new(Key.P, CommandModifier | KeyModifiers.Shift);

    public static KeyGesture ToggleMenuBarGesture { get; } = new(Key.M, CommandModifier | KeyModifiers.Shift);

    public static KeyGesture NewTabGesture { get; } = new(Key.T, CommandModifier);

    public static KeyGesture CloseTabGesture { get; } = new(Key.W, CommandModifier);

    public static KeyGesture CloseWindowGesture { get; } = new(Key.W, CommandModifier);

    public static KeyGesture NextTabGesture { get; } = new(Key.Tab, KeyModifiers.Control);

    public static KeyGesture PreviousTabGesture { get; } = new(Key.Tab, KeyModifiers.Control | KeyModifiers.Shift);

    public static KeyGesture MoveTabLeftGesture { get; } = new(Key.PageUp, CommandModifier | KeyModifiers.Shift);

    public static KeyGesture MoveTabRightGesture { get; } = new(Key.PageDown, CommandModifier | KeyModifiers.Shift);

    public static KeyGesture ReopenClosedTabGesture { get; } = new(Key.T, CommandModifier | KeyModifiers.Shift);

    public static KeyGesture SwapPanesGesture { get; } = new(Key.U, CommandModifier);

    public static KeyGesture OpenFolderInOppositePaneGesture { get; } = new(Key.I, KeyModifiers.Alt);

    public static KeyGesture NavigateBackGesture { get; } = new(Key.Left, KeyModifiers.Alt);

    public static KeyGesture NavigateForwardGesture { get; } = new(Key.Right, KeyModifiers.Alt);

    public static KeyGesture RefreshGesture { get; } = new(Key.R, CommandModifier);

    public static KeyGesture HistoryGesture { get; } = new(Key.Down, KeyModifiers.Alt);

    public static KeyGesture EditPathGesture { get; } = new(Key.L, CommandModifier);

    public static KeyGesture EditPathAlternateGesture { get; } = new(Key.D, KeyModifiers.Alt);

    public static KeyGesture ShowBookmarksGesture { get; } = new(Key.D, CommandModifier);

    public static KeyGesture ToggleBookmarkGesture { get; } = new(Key.D, CommandModifier | KeyModifiers.Shift);

    public static KeyGesture LeftDrivePickerGesture { get; } = new(Key.F1, KeyModifiers.Alt);

    public static KeyGesture RightDrivePickerGesture { get; } = new(Key.F2, KeyModifiers.Alt);

    public static KeyGesture ToggleQuickViewGesture { get; } = new(Key.Q, KeyModifiers.Control);

    public static KeyGesture FindGesture { get; } = new(Key.F, CommandModifier);

    public static KeyGesture RevealInFolderGesture { get; } = new(Key.R, CommandModifier | KeyModifiers.Shift);

    public static KeyGesture RevealInOppositePaneGesture { get; } = new(Key.R, CommandModifier | KeyModifiers.Alt);

    public static KeyGesture JumpToAnywhereGesture { get; } = new(Key.P, CommandModifier);

    public static KeyGesture FindFilesAlternateGesture { get; } = new(Key.F7, KeyModifiers.Alt);

    public static KeyGesture FullTextSearchGesture { get; } = new(Key.F, CommandModifier | KeyModifiers.Shift);

    public static KeyGesture ViewDetailsGesture { get; } = new(Key.D1, CommandModifier);

    public static KeyGesture ViewThumbnailsGesture { get; } = new(Key.D2, CommandModifier);

    public static KeyGesture ViewThumbnailsOverlayGesture { get; } = new(Key.D3, CommandModifier);

    public static KeyGesture RenameGesture { get; } = new(Key.F6, KeyModifiers.Shift);

    public static KeyGesture RenameAlternateGesture { get; } = new(Key.F2, KeyModifiers.None);

    public static KeyGesture PermanentDeleteGesture { get; } = new(Key.F8, KeyModifiers.Shift);

    public static KeyGesture DeleteAlternateGesture { get; } = new(Key.Delete, KeyModifiers.None);

    public static KeyGesture PermanentDeleteAlternateGesture { get; } = new(Key.Delete, KeyModifiers.Shift);

    public static KeyGesture NewFileAndEditGesture { get; } = new(Key.F4, KeyModifiers.Shift);

    public static KeyGesture ClipboardCopyGesture { get; } = new(Key.C, CommandModifier);

    public static KeyGesture ClipboardCutGesture { get; } = new(Key.X, CommandModifier);

    public static KeyGesture ClipboardPasteGesture { get; } = new(Key.V, CommandModifier);

    public static KeyGesture ClipboardPasteMoveGesture { get; } = new(Key.V, CommandModifier | KeyModifiers.Alt);

    public static KeyGesture CopyPathsGesture { get; } = new(Key.C, CommandModifier | KeyModifiers.Shift);

    public static KeyGesture SelectAllGesture { get; } = new(Key.A, CommandModifier);

    public static KeyGesture DeselectAllGesture { get; } = new(Key.A, CommandModifier | KeyModifiers.Shift);

    public static KeyGesture InvertSelectionGesture { get; } = new(Key.Multiply, KeyModifiers.None);

    public static KeyGesture SelectByPatternGesture { get; } = new(Key.Add, KeyModifiers.None);

    public static KeyGesture DeselectByPatternGesture { get; } = new(Key.Subtract, KeyModifiers.None);

    public static KeyGesture SelectSameExtensionGesture { get; } = new(Key.Add, KeyModifiers.Alt);

    public static KeyGesture ToggleSelectionAndAdvanceGesture { get; } = new(Key.Insert, KeyModifiers.None);

    /// <summary>The key that stands for Ctrl in this app's gestures: Cmd on macOS, Ctrl elsewhere.</summary>
    private static KeyModifiers CommandModifier => IsMacOs ? KeyModifiers.Meta : KeyModifiers.Control;

    /// <summary>True on macOS, where the Command key replaces Ctrl in this app's gestures.</summary>
    public static bool IsMacOs => RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
}
