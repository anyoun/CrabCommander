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
using System.Threading.Tasks;
using CrabCommander.Common;

namespace CrabCommander.UI.Services;

public sealed record FileClipboardPayload(
    IReadOnlyList<string> Paths,
    TransferKind Kind,
    string SourceServerKey,
    bool IsFromOsClipboard = false);

/// <summary>
/// Abstracts file-list and plain-text clipboard access for panes so copy/cut/paste and Copy Path(s)
/// interoperate with the OS clipboard on local panes and stay in-app on remote/mock panes.
/// </summary>
public interface IFileClipboardService
{
    FileClipboardPayload? CurrentInAppPayload { get; }

    event EventHandler? Changed;

    Task SetFilesAsync(
        IReadOnlyList<string> paths,
        TransferKind kind,
        string serverKey,
        bool writeToOsClipboard);

    Task<FileClipboardPayload?> GetFilesAsync(string currentServerKey, bool readFromOsClipboard);

    Task<bool> SetTextAsync(string text);

    Task<string?> GetTextAsync();

    Task ClearFilesAsync();
}
