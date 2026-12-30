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
using System.Threading;
using System.Threading.Tasks;

namespace CrabCommander.Common.Search.Adapters;

/// <summary>
/// Exception raised when an external OS indexer fails at runtime (for example, <c>plocate</c>
/// returning exit code 1 with non-empty stderr or Everything IPC disconnecting), allowing
/// <see cref="SearchRouter"/> to fall back cleanly to <see cref="Internal.InternalFileWalker"/>
/// in <see cref="SearchBackendMode.Auto"/> mode.
/// </summary>
public sealed class IndexUnavailableException : Exception
{
    public IndexUnavailableException(string reasonCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        ReasonCode = reasonCode;
    }

    public string ReasonCode { get; }
}

/// <summary>
/// Abstraction for OS-native indexed file search adapters (<c>plocate</c>, Everything 1.5, Spotlight <c>mdfind</c>).
/// </summary>
public interface IIndexedSearchAdapter
{
    string EngineName { get; }

    Task<SearchToolStatus> ProbeAsync(
        SearchProbeOptions options,
        CancellationToken cancellationToken = default);

    bool CanHandle(SearchFilesQuery query, out string? fallbackReason);

    IAsyncEnumerable<SearchFilesBatch> SearchAsync(
        SearchFilesQuery query,
        CancellationToken cancellationToken = default);
}
