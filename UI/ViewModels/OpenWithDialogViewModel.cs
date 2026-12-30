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
using System.IO;
using System.Linq;
using System.Reactive;
using CrabCommander.Common;
using CrabCommander.UI.Services;
using HanumanInstitute.MvvmDialogs;
using ReactiveUI;

namespace CrabCommander.UI.ViewModels;

public class OpenWithDialogViewModel : ViewModelBase, IModalDialogViewModel, ICloseable
{
    private AppLauncherOption? _selectedApplication;
    private string _customCommand = string.Empty;

    public string Title { get; }

    public string FilePath { get; }

    public string FileName { get; }

    public IReadOnlyList<AppLauncherOption> Applications { get; }

    public bool HasApplications => Applications.Count > 0;

    public AppLauncherOption? SelectedApplication
    {
        get => _selectedApplication;
        set
        {
            this.RaiseAndSetIfChanged(ref _selectedApplication, value);
            if (value is not null && !string.IsNullOrEmpty(_customCommand))
            {
                _customCommand = string.Empty;
                this.RaisePropertyChanged(nameof(CustomCommand));
            }
            this.RaisePropertyChanged(nameof(CanConfirm));
        }
    }

    public string CustomCommand
    {
        get => _customCommand;
        set
        {
            this.RaiseAndSetIfChanged(ref _customCommand, value ?? string.Empty);
            if (!string.IsNullOrWhiteSpace(_customCommand) && _selectedApplication is not null)
            {
                _selectedApplication = null;
                this.RaisePropertyChanged(nameof(SelectedApplication));
            }
            this.RaisePropertyChanged(nameof(CanConfirm));
        }
    }

    public bool CanConfirm => SelectedApplication is not null || !string.IsNullOrWhiteSpace(CustomCommand);

    public AppLauncherOption? ChosenApplication
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(CustomCommand))
            {
                var tokens = ExternalEditorLauncher.ParseCommandLine(CustomCommand.Trim());
                if (tokens.Count == 0 || string.IsNullOrWhiteSpace(tokens[0]))
                {
                    return null;
                }

                var args = tokens.Count > 1 ? tokens.Skip(1).ToArray() : null;
                return new AppLauncherOption(tokens[0], tokens[0], args);
            }

            return SelectedApplication;
        }
    }

    public string? ChosenCommandOrApplication => ChosenApplication?.CommandDisplay;

    public bool? DialogResult { get; set; }

    public event EventHandler? RequestClose;

    public ReactiveCommand<Unit, Unit> OkCommand { get; }

    public ReactiveCommand<Unit, Unit> CancelCommand { get; }

    public OpenWithDialogViewModel(string filePath, IReadOnlyList<AppLauncherOption> applications)
    {
        FilePath = filePath;
        FileName = Path.GetFileName(filePath);
        Title = $"Open \"{FileName}\" With";
        Applications = applications ?? Array.Empty<AppLauncherOption>();
        if (Applications.Count > 0)
        {
            _selectedApplication = Applications[0];
        }

        OkCommand = ReactiveCommand.Create(() =>
        {
            if (!CanConfirm)
            {
                return;
            }
            DialogResult = true;
            RequestClose?.Invoke(this, EventArgs.Empty);
        });

        CancelCommand = ReactiveCommand.Create(() =>
        {
            DialogResult = false;
            RequestClose?.Invoke(this, EventArgs.Empty);
        });
    }
}
