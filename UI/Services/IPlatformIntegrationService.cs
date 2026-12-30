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
using CrabCommander.UI.ViewModels;

namespace CrabCommander.UI.Services;

public enum PlatformActionOutcome
{
    NativeSucceeded,
    FallbackUsed,
    Cancelled,
    Failed,
}

public sealed record PlatformActionResult(PlatformActionOutcome Outcome, string? Message = null);

public interface IPlatformIntegrationService
{
    bool IsLocalPathSupported(IFileProvider? provider);

    Task<PlatformActionResult> OpenWithAsync(
        string path,
        bool isLocal,
        Func<IReadOnlyList<AppLauncherOption>, Task<AppLauncherOption?>> fallbackPicker);

    Task<PlatformActionResult> ShowPropertiesAsync(
        IReadOnlyList<FileViewModel> items,
        bool isLocal,
        Func<Task> fallbackProperties);

    Task<PlatformActionResult> OpenTerminalHereAsync(string directoryPath, bool isLocal);
}
