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
using System.Diagnostics;
using System.Reactive;
using System.Reflection;
using CrabCommander.Common;
using CrabCommander.Common.Updates;
using HanumanInstitute.MvvmDialogs;
using ReactiveUI;

namespace CrabCommander.UI.ViewModels;

public class AboutDialogViewModel : ViewModelBase, IModalDialogViewModel, ICloseable
{
    public const string PublicRepositoryUrl = "https://github.com/anyoun/CrabCommander";

    private static readonly ILogger Logger = LoggerFactory.CreateLogger();

    public string Title => "About CrabCommander";

    public string ApplicationName => "CrabCommander";

    public string VersionText { get; }

    public string Description =>
        "A fast, dual-pane cross-platform file manager built with .NET and Avalonia, supporting local and remote SSH gRPC browsing.";

    public string LicenseNotice => "Licensed under the GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later).";

    public string RepositoryUrl => PublicRepositoryUrl;

    public bool? DialogResult { get; set; }

    public event EventHandler? RequestClose;

    public ReactiveCommand<Unit, Unit> OpenRepositoryCommand { get; }

    public ReactiveCommand<Unit, Unit> CloseCommand { get; }

    public AboutDialogViewModel(Assembly? entryAssembly = null, Action<string>? urlOpener = null)
    {
        var version = ReleaseUpdateService.GetCurrentVersion(entryAssembly);
        VersionText = $"Version {version}";
        var opener = urlOpener ?? OpenUrlSafely;
        OpenRepositoryCommand = ReactiveCommand.Create(() => opener(RepositoryUrl));
        CloseCommand = ReactiveCommand.Create(() =>
        {
            DialogResult = true;
            RequestClose?.Invoke(this, EventArgs.Empty);
        });
    }

    private static void OpenUrlSafely(string url)
    {
        if (!ReleaseUpdateService.IsAllowedUpdateUri(url))
        {
            Logger.Warn($"Blocked opening disallowed repository URI: '{url}'.");
            return;
        }

        try
        {
            using var _ = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Logger.Warn($"Could not open '{url}': {ex.Message}");
        }
    }
}
