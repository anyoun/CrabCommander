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
using CrabCommander.UI.ViewModels;

namespace CrabCommander.UI.Utils;

/// <summary>
/// Options controlling wildcard pattern matching in <see cref="IPaneSelectionController"/>.
/// </summary>
public readonly record struct WildcardPatternOptions(string Pattern, bool IncludeFolders, bool CaseSensitive);

/// <summary>
/// Iterative, non-backtracking wildcard matcher supporting <c>*</c>, <c>?</c>, and
/// semicolon-separated pattern lists (e.g. <c>*.png; *.jpg</c>).
/// </summary>
public static class WildcardMatcher
{
	/// <summary>Returns <see langword="true"/> if <paramref name="patternList"/> contains at least one non-empty segment.</summary>
	public static bool HasValidPattern(string? patternList)
	{
		if (string.IsNullOrWhiteSpace(patternList))
		{
			return false;
		}

		var remaining = patternList.AsSpan();
		while (true)
		{
			var semi = remaining.IndexOf(';');
			var segment = (semi >= 0 ? remaining[..semi] : remaining).Trim();
			if (!segment.IsEmpty)
			{
				return true;
			}

			if (semi < 0)
			{
				return false;
			}

			remaining = remaining[(semi + 1)..];
		}
	}

	/// <summary>Returns <see langword="true"/> if <paramref name="name"/> matches any non-empty semicolon-delimited pattern in <paramref name="patternList"/>.</summary>
	public static bool IsMatch(string? patternList, string? name, bool caseSensitive = false)
	{
		if (string.IsNullOrEmpty(patternList) || name is null)
		{
			return false;
		}

		var remaining = patternList.AsSpan();
		var input = name.AsSpan();

		while (true)
		{
			var semi = remaining.IndexOf(';');
			ReadOnlySpan<char> segment;
			if (semi >= 0)
			{
				segment = remaining[..semi].Trim();
				remaining = remaining[(semi + 1)..];
			}
			else
			{
				segment = remaining.Trim();
			}

			if (!segment.IsEmpty && IsMatchSingle(segment, input, caseSensitive))
			{
				return true;
			}

			if (semi < 0)
			{
				return false;
			}
		}
	}

	/// <summary>Matches a single wildcard pattern containing <c>*</c> and <c>?</c> against <paramref name="input"/>.</summary>
	public static bool IsMatchSingle(ReadOnlySpan<char> pattern, ReadOnlySpan<char> input, bool caseSensitive)
	{
		var p = 0;
		var i = 0;
		var starP = -1;
		var starI = 0;

		while (i < input.Length)
		{
			if (p < pattern.Length && pattern[p] == '*')
			{
				starP = p;
				starI = i;
				p++;
			}
			else if (p < pattern.Length && (pattern[p] == '?' || CharsEqual(pattern[p], input[i], caseSensitive)))
			{
				p++;
				i++;
			}
			else if (starP != -1)
			{
				p = starP + 1;
				starI++;
				i = starI;
			}
			else
			{
				return false;
			}
		}

		while (p < pattern.Length && pattern[p] == '*')
		{
			p++;
		}

		return p == pattern.Length;
	}

	private static bool CharsEqual(char a, char b, bool caseSensitive) =>
		a == b || (!caseSensitive && char.ToUpperInvariant(a) == char.ToUpperInvariant(b));
}

/// <summary>
/// View-owned selection operations exposed by a pane's file list to its <see cref="CrabCommander.UI.ViewModels.PaneViewModel"/>.
/// </summary>
internal interface IPaneSelectionController
{
	void SelectAll();
	void DeselectAll();
	void InvertSelection();
	void SelectByPattern(WildcardPatternOptions options);
	void DeselectByPattern(WildcardPatternOptions options);
	void SelectSameExtension();
	void ToggleSelectionAndAdvance();
	/// <summary>Returns the current non-negative finite vertical scroll offset in DIPs (or <c>0</c> if unavailable).</summary>
	double GetScrollOffsetY();
	/// <summary>
	/// Restores cursor position, marked multi-selection (reconciling any stale marks), and vertical scroll offset.
	/// Applies immediately when no collection-replacement render callback is pending.
	/// </summary>
	/// <returns><see langword="true"/> if cursor, marked selection, or scroll offset was updated.</returns>
	bool RestoreViewState(
		FileViewModel? cursorItem,
		IReadOnlyCollection<FileViewModel>? markedItems,
		double? scrollOffsetY,
		bool ensureCursorVisible = true);
}
