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
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reactive.Disposables;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// The window half of the text input dialog, run headlessly. Headless Avalonia has no pixels but it
/// does have the real visual tree, so what can be checked here is the binding (the box shows the
/// caller's text and opens with it selected) and the buttons' roles (which command each one is bound
/// to, and that one is the window's default and the other its cancel) - the parts a view-model test
/// cannot see.
/// </summary>
[Collection(HeadlessAvaloniaCollection.Name)]
public class TextInputViewTests
{
    private readonly HeadlessAvaloniaFixture _avalonia;

    public TextInputViewTests(HeadlessAvaloniaFixture avalonia) => _avalonia = avalonia;

    /// <summary>
    /// The box holds the caller's initial text and opens with all of it selected, so typing replaces
    /// it and Enter accepts it - the "F7 then Enter" case this dialog exists for. The window's
    /// <c>Opened</c> handler is what selects it, and it runs on <see cref="Window.Show"/>.
    /// </summary>
    [Fact]
    public void The_box_shows_the_initial_text_and_opens_with_all_of_it_selected()
    {
        var (text, selected, focused) = _avalonia.OnUiThread(() =>
        {
            var viewModel = new TextInputDialogViewModel("New folder", "Folder name:", "New folder");
            var view = new TextInputDialogView { DataContext = viewModel };
            view.Show();
            Dispatcher.UIThread.RunJobs();

            var box = view.GetVisualDescendants().OfType<TextBox>().Single();
            var seen = (box.Text, box.SelectedText, box.IsFocused);

            view.Close();
            return seen;
        });

        Assert.Equal("New folder", text);
        Assert.Equal("New folder", selected);
        Assert.True(focused);
    }

    /// <summary>
    /// Enter commits and Escape answers nothing, and both come from the buttons rather than the box:
    /// the confirm button is bound to the dialog's OK command and is the window's default button, the
    /// other is bound to Cancel and is its cancel button. Comparing the command objects keeps this
    /// honest - an unbound button with the right label would still pass a label-only check.
    /// </summary>
    [Fact]
    public void Enter_commits_and_Escape_cancels_through_the_two_buttons()
    {
        var (confirmBound, isDefault, hasAccent, cancelBound, isCancel, cancelBeforeConfirm) = _avalonia.OnUiThread(() =>
        {
            var viewModel = new TextInputDialogViewModel("New folder", "Folder name:", "New folder", "Create");
            var view = new TextInputDialogView { DataContext = viewModel };
            view.Show();
            Dispatcher.UIThread.RunJobs();

            var confirm = view.GetVisualDescendants().OfType<Button>().Single(b => (string?)b.Content == "Create");
            var cancel = view.GetVisualDescendants().OfType<Button>().Single(b => (string?)b.Content == "Cancel");
            var ordered = cancel.Bounds.X < confirm.Bounds.X;
            var seen = (ReferenceEquals(confirm.Command, viewModel.OkCommand), confirm.IsDefault, confirm.Classes.Contains("accent"),
                ReferenceEquals(cancel.Command, viewModel.CancelCommand), cancel.IsCancel, ordered);

            view.Close();
            return seen;
        });

        Assert.True(confirmBound, "the confirm button must run the dialog's OK command, so Enter commits");
        Assert.True(isDefault, "the confirm button must be the default button, so Enter reaches it");
        Assert.True(hasAccent, "the confirm button must carry the accent class");
        Assert.True(cancelBound, "the cancel button must run the dialog's Cancel command");
        Assert.True(isCancel, "the cancel button must be the cancel button, so Escape answers nothing");
        Assert.True(cancelBeforeConfirm, "Cancel should sit to the left of the primary confirm button");
    }

    [Fact]
    public void Validation_error_is_shown_inline_and_clears_when_text_changes()
    {
        var (initiallyVisible, errorVisible, errorText, clearedVisible) = _avalonia.OnUiThread(() =>
        {
            var viewModel = new TextInputDialogViewModel(
                "New folder",
                "Folder name:",
                "",
                "Create",
                text => string.IsNullOrWhiteSpace(text) ? "Name cannot be empty." : null);
            var view = new TextInputDialogView { DataContext = viewModel };
            view.Show();
            Dispatcher.UIThread.RunJobs();

            var errorLabel = view.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "ValidationErrorText");
            var before = errorLabel.IsVisible;

            viewModel.OkCommand.Execute().Subscribe();
            Dispatcher.UIThread.RunJobs();
            var duringError = (errorLabel.IsVisible, errorLabel.Text);

            viewModel.Text = "valid";
            Dispatcher.UIThread.RunJobs();
            var afterEdit = errorLabel.IsVisible;

            view.Close();
            return (before, duringError.IsVisible, duringError.Text, afterEdit);
        });

        Assert.False(initiallyVisible);
        Assert.True(errorVisible);
        Assert.Equal("Name cannot be empty.", errorText);
        Assert.False(clearedVisible);
    }

    [Fact]
    public void ViewLocator_LocatesWindowForEveryModalDialogViewModel()
    {
        var modalVmTypes = typeof(MainViewModel).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(IModalDialogViewModel).IsAssignableFrom(t))
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToArray();

        Assert.Contains(typeof(TextInputDialogViewModel), modalVmTypes);
        Assert.Contains(typeof(TransferConfirmViewModel), modalVmTypes);
        Assert.Contains(typeof(ErrorDialogViewModel), modalVmTypes);
        Assert.Contains(typeof(LoadingDialogViewModel), modalVmTypes);
        Assert.Contains(typeof(SettingsViewModel), modalVmTypes);
        Assert.Contains(typeof(ServerSelectorViewModel), modalVmTypes);

        _avalonia.OnUiThread(() =>
        {
            var locator = new ViewLocator();
            foreach (var vmType in modalVmTypes)
            {
                var vm = RuntimeHelpers.GetUninitializedObject(vmType);
                var definition = locator.Locate(vm);
                Assert.True(
                    typeof(Window).IsAssignableFrom(definition.ViewType),
                    $"Expected Window view type for {vmType.Name}, got {definition.ViewType.FullName}.");
                var created = locator.Create(vm);
                Assert.IsAssignableFrom<Window>(created);
            }

            return true;
        });
    }

    [Fact]
    public void PromptNewFolder_OpensTextInputDialogView_ThroughRealDialogService()
    {
        var rootDir = Path.Combine(Path.GetTempPath(), $"CrabRealDialogF7.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(rootDir);
        try
        {
            var provider = new LocalFileProvider();

            _avalonia.OnUiThread(() =>
            {
                var locator = new TrackingViewLocator();
                var dialogManager = new HeadlessDialogManager(locator, new DialogFactory());
                var dialogService = new DialogService(dialogManager);
                using var vm = new MainViewModel(provider, Disposable.Empty, dialogService, settingsService: null, themeCatalog: null);

                MainView? shownMain = null;
                TextInputDialogView? openedDialog = null;

                void PumpUntil(Func<bool> condition, int timeoutMs = 4000)
                {
                    var deadline = Environment.TickCount64 + timeoutMs;
                    while (Environment.TickCount64 < deadline)
                    {
                        Dispatcher.UIThread.RunJobs();
                        if (condition())
                        {
                            return;
                        }

                        Thread.Sleep(10);
                    }

                    Dispatcher.UIThread.RunJobs();
                    Assert.True(
                        condition(),
                        $"Condition was not met within {timeoutMs}ms. CreatedWindows=[{string.Join(", ", locator.CreatedWindows.Select(w => $"{w.GetType().Name}(visible={w.IsVisible})"))}]");
                }

                try
                {
                    dialogService.Show(null, vm);
                    PumpUntil(() =>
                    {
                        shownMain = locator.CreatedWindows.OfType<MainView>().LastOrDefault();
                        return shownMain is not null && !vm.IsLoading && !vm.Left.IsLoading;
                    });

                    vm.Left.SetListing(rootDir, Array.Empty<CrabCommander.FileOrDirectory>());
                    var promptTask = vm.Left.PromptNewFolder();

                    PumpUntil(() =>
                    {
                        openedDialog = locator.CreatedWindows.OfType<TextInputDialogView>().FirstOrDefault();
                        return (openedDialog is { IsVisible: true }) || promptTask.IsCompleted;
                    });
                    Assert.False(promptTask.IsCompleted, $"PromptNewFolder finished before dialog was handled: {promptTask.Exception}");
                    Assert.NotNull(openedDialog);
                    var dialogVm = Assert.IsType<TextInputDialogViewModel>(openedDialog!.DataContext);

                    dialogVm.Text = "FromRealDialog";
                    ((ICommand)dialogVm.OkCommand).Execute(null);

                    PumpUntil(() => promptTask.IsCompleted);
                    Assert.True(promptTask.IsCompletedSuccessfully, promptTask.Exception?.ToString());
                    Assert.True(System.IO.Directory.Exists(Path.Combine(rootDir, "FromRealDialog")));
                    Assert.Contains(vm.Left.Files, f => f.Name == "FromRealDialog");

                    return true;
                }
                finally
                {
                    openedDialog?.Close();
                    shownMain?.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            });
        }
        finally
        {
            try { System.IO.Directory.Delete(rootDir, recursive: true); } catch { }
        }
    }

    private sealed class TrackingViewLocator : ViewLocator
    {
        public List<Window> CreatedWindows { get; } = [];

        public override ViewDefinition Locate(object viewModel)
        {
            var def = base.Locate(viewModel);
            return new ViewDefinition(def.ViewType, () =>
            {
                var created = def.Create();
                if (created is Window w)
                {
                    CreatedWindows.Add(w);
                }
                return created;
            });
        }
    }

    private sealed class HeadlessDialogManager(TrackingViewLocator viewLocator, IDialogFactory dialogFactory)
        : DialogManager(viewLocator: viewLocator, dialogFactory: dialogFactory)
    {
        public override IView? FindViewByViewModel(INotifyPropertyChanged viewModel)
        {
            foreach (var w in viewLocator.CreatedWindows)
            {
                if (ReferenceEquals(w.DataContext, viewModel))
                {
                    return AsWrapper(w);
                }
            }

            return base.FindViewByViewModel(viewModel);
        }

        public override IView? GetMainWindow() =>
            viewLocator.CreatedWindows.Count > 0 ? AsWrapper(viewLocator.CreatedWindows[0]) : base.GetMainWindow();
    }
}
