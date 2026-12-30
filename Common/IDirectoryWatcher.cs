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

namespace CrabCommander.Common;

/// <summary>
/// Watches a single directory and raises coalesced change notifications when its direct children
/// change or when the underlying watcher reports a buffer overflow.
/// </summary>
public interface IDirectoryWatcher : IDisposable
{
    /// <summary>Directory path currently monitored by this watcher.</summary>
    string WatchedPath { get; }

    /// <summary>
    /// <c>true</c> when the underlying OS watcher started successfully and is actively monitoring.
    /// </summary>
    bool IsActive { get; }

    /// <summary>
    /// Raised (possibly on a background thread) after one or more filesystem changes or a watcher
    /// error/overflow have been coalesced by the debounce window.
    /// </summary>
    event EventHandler<DirectoryChangedEventArgs>? DirectoryChanged;
}

/// <summary>
/// Event payload describing a coalesced change in a watched directory.
/// </summary>
public sealed class DirectoryChangedEventArgs : EventArgs
{
    public DirectoryChangedEventArgs(string directoryPath, bool fromOverflow = false)
    {
        DirectoryPath = directoryPath;
        FromOverflow = fromOverflow;
    }

    public string DirectoryPath { get; }

    /// <summary>
    /// <c>true</c> when the notification was triggered by a watcher error or internal buffer
    /// overflow and callers should resync the full directory listing.
    /// </summary>
    public bool FromOverflow { get; }
}
