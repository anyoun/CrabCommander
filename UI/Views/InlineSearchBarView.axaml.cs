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
using System.ComponentModel;
using System.Reactive;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.UI.ViewModels;

namespace CrabCommander.UI.Views;

public partial class InlineSearchBarView : UserControl
{
    private bool _updatingFromVm;
    private bool _autocompleteRefreshPending;
    private PaneViewModel? _boundPane;

    public InlineSearchBarView()
    {
        InitializeComponent();

        QueryBox.InnerTextBox.AddHandler(KeyDownEvent, OnQueryKeyDown, RoutingStrategies.Tunnel);
        QueryBox.InnerTextBox.GotFocus += OnQueryBoxGotFocus;
        QueryBox.InnerTextBox.LostFocus += OnQueryBoxLostFocus;
        QueryBox.GetObservable(SyntaxHighlightedSearchBox.TextProperty).Subscribe(Observer.Create<string>(OnQueryTextChanged));
        QueryBox.GetObservable(SyntaxHighlightedSearchBox.CaretIndexProperty).Subscribe(Observer.Create<int>(OnQueryCaretChanged));
        DataContextChanged += (_, _) => BindPane();
        ActualThemeVariantChanged += (_, _) => UpdateValidationAlertTheme();
        UpdateValidationAlertTheme();
    }

    public SyntaxHighlightedSearchBox SearchBox => QueryBox;

    private void BindPane()
    {
        if (_boundPane is not null)
        {
            _boundPane.SearchContext.PropertyChanged -= OnSearchContextPropertyChanged;
            _boundPane.PropertyChanged -= OnPanePropertyChanged;
        }

        _boundPane = DataContext as PaneViewModel;
        if (_boundPane is not null)
        {
            _boundPane.SearchContext.PropertyChanged += OnSearchContextPropertyChanged;
            _boundPane.PropertyChanged += OnPanePropertyChanged;
            SyncFromActiveSpec();
        }
    }

    private void OnPanePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PaneViewModel.IsInlineSearchMode) or nameof(PaneViewModel.ActiveTab))
        {
            SyncFromActiveSpec();
        }
    }

    private void OnSearchContextPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == "ActiveSpec")
        {
            SyncFromActiveSpec();
        }
    }

    private void SyncFromActiveSpec()
    {
        if (_updatingFromVm || _boundPane is null || !_boundPane.IsInlineSearchMode)
        {
            return;
        }

        var raw = _boundPane.SearchContext.ActiveSpec?.RawQuery ?? string.Empty;
        if (!string.Equals(QueryBox.Text, raw, StringComparison.Ordinal))
        {
            SyncQueryTextFromVm(raw);
        }
        else
        {
            _boundPane.SearchBar.UpdateActiveOptionStates(raw);
        }
    }

    public void SyncQueryTextFromVm(string text, int? caretIndex = null)
    {
        _autocompleteRefreshPending = false;
        _boundPane?.SearchBar.ClosePopups();
        _updatingFromVm = true;
        try
        {
            var safe = text ?? string.Empty;
            var caret = caretIndex ?? safe.Length;
            QueryBox.SetTextAndCaret(safe, caret);
            _boundPane?.SearchBar.UpdateActiveOptionStates(safe);
        }
        finally
        {
            _updatingFromVm = false;
        }
    }

    private void UpdateValidationAlertTheme()
    {
        var isDark = ActualThemeVariant == ThemeVariant.Dark;
        ValidationAlertBorder.Background = new SolidColorBrush(Color.Parse(isDark ? "#3B171A" : "#FFEBEE"));
        ValidationAlertBorder.BorderBrush = new SolidColorBrush(Color.Parse(isDark ? "#EF9A9A" : "#C62828"));
    }

    private void OnQueryBoxGotFocus(object? sender, FocusChangedEventArgs e)
    {
        if (DataContext is PaneViewModel pane)
        {
            pane.NotifyInlineSearchInputFocused();
        }
    }

    private void OnQueryBoxLostFocus(object? sender, FocusChangedEventArgs e)
    {
        if (DataContext is PaneViewModel pane)
        {
            pane.NotifyInlineSearchInputLostFocus();
        }
    }

    public void FocusSearchBox(bool selectAll = false)
    {
        Dispatcher.UIThread.Post(() => QueryBox.FocusInput(selectAll), DispatcherPriority.Input);
    }

    public void SetQueryText(string text, int? caretIndex = null, bool executeImmediately = false)
    {
        SyncQueryTextFromVm(text, caretIndex);

        if (DataContext is PaneViewModel pane)
        {
            pane.UpdateInlineSearchQueryText(QueryBox.Text, executeImmediately);
        }
    }

    private void OnQueryTextChanged(string text)
    {
        if (_updatingFromVm || DataContext is not PaneViewModel pane)
        {
            return;
        }

        pane.SearchBar.UpdateActiveOptionStates(text);
        pane.UpdateInlineSearchQueryText(text, executeImmediately: false);
        _autocompleteRefreshPending = true;
        pane.SearchBar.UpdateAutocomplete(text, QueryBox.CaretIndex, openIfEmpty: false);
        Dispatcher.UIThread.Post(() =>
        {
            if (_autocompleteRefreshPending && !_updatingFromVm && DataContext is PaneViewModel p)
            {
                _autocompleteRefreshPending = false;
                p.SearchBar.UpdateAutocomplete(QueryBox.Text, QueryBox.CaretIndex, openIfEmpty: false);
            }
        }, DispatcherPriority.Input);
    }

    private void OnQueryCaretChanged(int caret)
    {
        if (_autocompleteRefreshPending && !_updatingFromVm && DataContext is PaneViewModel pane)
        {
            _autocompleteRefreshPending = false;
            pane.SearchBar.UpdateAutocomplete(QueryBox.Text, caret, openIfEmpty: false);
        }
    }

    private void OnQueryKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not PaneViewModel pane)
        {
            return;
        }

        if (e.Key == Key.F1)
        {
            pane.SearchBar.IsReferenceFlyoutOpen = !pane.SearchBar.IsReferenceFlyoutOpen;
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Space && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            pane.SearchBar.UpdateAutocomplete(QueryBox.Text, QueryBox.CaretIndex, openIfEmpty: true);
            e.Handled = true;
            return;
        }

        if (pane.SearchBar.IsAutocompleteOpen)
        {
            switch (e.Key)
            {
                case Key.Down:
                    pane.SearchBar.MoveSuggestionSelection(1);
                    e.Handled = true;
                    return;
                case Key.Up:
                    pane.SearchBar.MoveSuggestionSelection(-1);
                    e.Handled = true;
                    return;
                case Key.Tab:
                case Key.Enter:
                    if (CommitAutocomplete(pane))
                    {
                        e.Handled = true;
                        return;
                    }
                    break;
                case Key.Escape:
                    _autocompleteRefreshPending = false;
                    pane.SearchBar.IsAutocompleteOpen = false;
                    e.Handled = true;
                    return;
            }
        }

        switch (e.Key)
        {
            case Key.Tab:
                pane.SearchBar.UpdateAutocomplete(QueryBox.Text, QueryBox.CaretIndex, openIfEmpty: true);
                e.Handled = true;
                break;
            case Key.Enter:
                pane.UpdateInlineSearchQueryText(QueryBox.Text, executeImmediately: true);
                e.Handled = true;
                break;
            case Key.Escape:
                if (pane.SearchBar.IsReferenceFlyoutOpen)
                {
                    pane.SearchBar.IsReferenceFlyoutOpen = false;
                }
                else
                {
                    pane.RequestFocus();
                }
                e.Handled = true;
                break;
        }
    }

    private bool CommitAutocomplete(PaneViewModel pane)
    {
        if (pane.SearchBar.CommitSelectedSuggestion(QueryBox.Text) is not { } committed)
        {
            return false;
        }

        SetQueryText(committed.NewText, committed.NewCaret);
        if (committed.NewCaret > 0 && committed.NewCaret <= committed.NewText.Length && committed.NewText[committed.NewCaret - 1] == ':')
        {
            pane.SearchBar.UpdateAutocomplete(committed.NewText, committed.NewCaret, openIfEmpty: true);
        }

        return true;
    }

    private void OnAutocompletePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Source is not Visual source || source.FindAncestorOfType<ListBoxItem>() is null)
        {
            return;
        }

        if (DataContext is PaneViewModel pane && CommitAutocomplete(pane))
        {
            FocusSearchBox();
            e.Handled = true;
        }
    }

    private void OnOptionsMenuOpening(object? sender, EventArgs e)
    {
        if (DataContext is not PaneViewModel pane)
        {
            return;
        }

        pane.SearchBar.UpdateActiveOptionStates(QueryBox.Text);
        SubfoldersMenuItem.IsChecked = !pane.SearchBar.IsSubfoldersDisabled;
        GitIgnoreMenuItem.IsChecked = pane.SearchBar.IsGitIgnoreDisabled;
        HiddenMenuItem.IsChecked = pane.SearchBar.IsHiddenIncluded;
        SymlinksMenuItem.IsChecked = pane.SearchBar.IsSymlinksFollowed;
        CaseSensitiveMenuItem.IsChecked = pane.SearchBar.IsCaseSensitive;
        BinaryMenuItem.IsChecked = pane.SearchBar.IsBinaryIncluded;
        pane.RefreshRecentSearchQueries();

        RecentSearchesMenuItem.Items.Clear();
        if (pane.SearchBar.RecentQueries.Count == 0)
        {
            RecentSearchesMenuItem.IsEnabled = false;
            return;
        }

        RecentSearchesMenuItem.IsEnabled = true;
        foreach (var query in pane.SearchBar.RecentQueries)
        {
            var captured = query;
            var item = new MenuItem
            {
                Header = new TextBlock
                {
                    Text = captured,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = 360,
                },
            };
            item.Click += (_, _) =>
            {
                SetQueryText(captured, captured.Length, executeImmediately: true);
                FocusSearchBox();
            };
            RecentSearchesMenuItem.Items.Add(item);
        }
    }

    private void OnClearQueryClick(object? sender, RoutedEventArgs e)
    {
        _boundPane?.SearchBar.ClosePopups();
        SetQueryText(string.Empty, 0, executeImmediately: false);
        FocusSearchBox();
    }

    private void OnInsertTagClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string tag } || DataContext is not PaneViewModel pane)
        {
            return;
        }

        var current = QueryBox.Text ?? string.Empty;
        var caret = Math.Clamp(QueryBox.CaretIndex, 0, current.Length);
        var needsLeadingSpace = caret > 0 && !char.IsWhiteSpace(current[caret - 1]);
        var insert = (needsLeadingSpace ? " " : string.Empty) + tag;
        var next = current.Insert(caret, insert);
        var nextCaret = caret + insert.Length;

        SetQueryText(next, nextCaret);
        FocusSearchBox();
        if (nextCaret > 0 && nextCaret <= next.Length && next[nextCaret - 1] == ':')
        {
            pane.SearchBar.UpdateAutocomplete(next, nextCaret, openIfEmpty: true);
        }
    }

    private void OnToggleSubfoldersClick(object? sender, RoutedEventArgs e) =>
        ToggleFacet("subfolders", "false", vm => vm.IsSubfoldersDisabled);
    private void OnToggleGitIgnoreClick(object? sender, RoutedEventArgs e) =>
        ToggleFacet("gitignore", "false", vm => vm.IsGitIgnoreDisabled);
    private void OnToggleHiddenClick(object? sender, RoutedEventArgs e) =>
        ToggleFacet("hidden", "true", vm => vm.IsHiddenIncluded);
    private void OnToggleSymlinksClick(object? sender, RoutedEventArgs e) =>
        ToggleFacet("symlinks", "true", vm => vm.IsSymlinksFollowed);
    private void OnToggleCaseSensitiveClick(object? sender, RoutedEventArgs e) =>
        ToggleFacet("case", "true", vm => vm.IsCaseSensitive);
    private void OnToggleBinaryClick(object? sender, RoutedEventArgs e) =>
        ToggleFacet("binary", "true", vm => vm.IsBinaryIncluded);

    private void ToggleFacet(string key, string value, Func<InlineSearchBarViewModel, bool> isActive)
    {
        if (DataContext is not PaneViewModel pane)
        {
            return;
        }

        var current = QueryBox.Text ?? string.Empty;
        pane.SearchBar.UpdateActiveOptionStates(current);
        var active = isActive(pane.SearchBar);
        var (next, caret) = InlineSearchBarViewModel.SetOrToggleFacet(current, key, active ? null : value);
        SetQueryText(next, caret, executeImmediately: true);
        FocusSearchBox();
    }

    internal static bool HasExactFacetToken(string queryText, string key, string value)
    {
        var target = $"{key}:{value}";
        foreach (var token in InlineSearchBarViewModel.TokenizePreservingQuotes(queryText))
        {
            if (string.Equals(token, target, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private void OnShowReferenceClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PaneViewModel pane)
        {
            pane.SearchBar.IsReferenceFlyoutOpen = true;
        }
    }

    private void OnSaveSearchClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PaneViewModel pane)
        {
            pane.RequestBookmarkCurrentSearch();
        }
    }

    private void OnDoneClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PaneViewModel pane)
        {
            _ = pane.ExitInlineSearchAsync();
        }
    }

    private void OnGroupedModeClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PaneViewModel pane)
        {
            pane.SetInlineSearchGrouped(true);
        }
    }

    private void OnFlatModeClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PaneViewModel pane)
        {
            pane.SetInlineSearchGrouped(false);
        }
    }
}
