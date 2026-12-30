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

namespace CrabCommander.UI.Themes;

/// <summary>
/// Shared Font Awesome 6 Free Solid codepoints used in UI chrome (status bar, connection security
/// indicators, and volume indicators), pinned alongside <see cref="FileIcons"/> by <c>FileIconTests</c>.
/// </summary>
public static class UiIcons
{
	public const string HardDrive = "\uf0a0";            // fa-hard-drive
	public const string SdCard = "\uf7c2";               // fa-sd-card
	public const string NetworkWired = "\uf6ff";         // fa-network-wired
	public const string CompactDisc = "\uf51f";          // fa-compact-disc
	public const string Memory = "\uf538";               // fa-memory
	public const string ShieldHalved = "\uf132";         // fa-shield-halved
	public const string TriangleExclamation = "\uf071";  // fa-triangle-exclamation

	public const string FolderOpen = "\uf07c";           // fa-folder-open
	public const string FolderPlus = "\uf65e";           // fa-folder-plus
	public const string FileCirclePlus = "\ue494";       // fa-file-circle-plus
	public const string Pen = "\uf304";                  // fa-pen
	public const string PenToSquare = "\uf044";          // fa-pen-to-square
	public const string Eye = "\uf06e";                  // fa-eye
	public const string TrashCan = "\uf2ed";             // fa-trash-can
	public const string CircleInfo = "\uf05a";           // fa-circle-info
	public const string Scissors = "\uf0c4";             // fa-scissors
	public const string Copy = "\uf0c5";                 // fa-copy
	public const string Paste = "\uf0ea";                // fa-paste
	public const string RotateRight = "\uf2f9";          // fa-rotate-right
	public const string ArrowDownWideShort = "\uf160";   // fa-arrow-down-wide-short
	public const string Palette = "\uf53f";              // fa-palette
	public const string ArrowLeft = "\uf060";            // fa-arrow-left
	public const string ArrowRight = "\uf061";           // fa-arrow-right
	public const string ClockRotateLeft = "\uf1da";      // fa-clock-rotate-left
	public const string Star = "\uf005";                 // fa-star
	public const string Plus = "\u002b";                 // fa-plus
	public const string Xmark = "\uf00d";                // fa-xmark
	public const string Terminal = "\uf120";             // fa-terminal
	public const string Gear = "\uf013";                 // fa-gear
	public const string Keyboard = "\uf11c";             // fa-keyboard
	public const string MagnifyingGlass = "\uf002";      // fa-magnifying-glass
	public const string ArrowUpRightFromSquare = "\uf08e"; // fa-arrow-up-right-from-square
	public const string Thumbtack = "\uf08d";            // fa-thumbtack
}
