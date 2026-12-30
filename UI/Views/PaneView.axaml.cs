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
using System.Linq;
using System.Reactive.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.UI.Themes;
using CrabCommander.UI.ViewModels;
using ReactiveUI;

namespace CrabCommander.UI.Views
{
	public partial class PaneView : UserControl
	{
		private static readonly ILogger Logger = LoggerFactory.CreateLogger();
		private const double DragReorderThreshold = 6.0;

		private IDisposable? _paneSubscriptions;
		private PaneViewModel? _boundPane;
		private PaneTabViewModel? _dragTab;
		private Border? _hoveredTabBorder;
		private Point _dragStartPoint;
		private bool _isDraggingTab;
		private int _contextMenuRequestVersion;

		public PaneView()
		{
			InitializeComponent();
			CFW.AttachedToVisualTree += (sender, args) =>
			{
				if (DataContext is PaneViewModel pane ? pane.ShouldTakeInitialFocus(TakeInitialFocus) : TakeInitialFocus)
					CFW.Focus();
			};

			CFW.ColumnLayoutChanged += (_, _) => ColumnHeaderBar.SetColumns(CFW.ResolvedColumns);
			CFW.ThumbnailZoomRequested += OnThumbnailZoomRequested;
			ColumnHeaderBar.ColumnClicked += (_, columnId) => (DataContext as PaneViewModel)?.ToggleSort(columnId);

			TabsControl.AddHandler(PointerPressedEvent, OnTabsPointerPressed, RoutingStrategies.Tunnel);
			TabsControl.AddHandler(ContextRequestedEvent, OnTabsContextRequested);
			TabsControl.AddHandler(PointerMovedEvent, OnTabsPointerMoved, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
			TabsControl.AddHandler(PointerReleasedEvent, OnTabsPointerReleased, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
			TabsControl.PointerExited += OnTabsPointerExited;
			TabScrollViewer.AddHandler(PointerWheelChangedEvent, OnTabStripPointerWheelChanged, RoutingStrategies.Tunnel);
			AddHandler(PointerPressedEvent, OnPanePointerPressed, RoutingStrategies.Tunnel);
			AddHandler(KeyDownEvent, OnPaneKeyDown, RoutingStrategies.Tunnel);
			PathDisplayBorder.PointerPressed += OnPathDisplayPointerPressed;
			PathTextBox.AddHandler(KeyDownEvent, OnPathTextBoxKeyDown, RoutingStrategies.Tunnel);
			PathTextBox.LostFocus += OnPathTextBoxLostFocus;

			if (HistoryFlyout is { } flyout)
			{
				flyout.Opened += (_, _) =>
				{
					(DataContext as PaneViewModel)?.RefreshHistoryMenu();
					Dispatcher.UIThread.Post(() =>
					{
						if (FindHistoryList() is { } list)
						{
							if (list.ItemCount > 0 && list.SelectedIndex < 0)
							{
								list.SelectedIndex = 0;
							}
							list.Focus();
						}
					}, DispatcherPriority.Loaded);
				};
				flyout.Closed += (_, _) => FocusFileList();
			}

			DataContextChanged += (sender, args) => BindPane();
			UpdateChromeAppearance(FileViewTheme.Default, isFocused: false);
			BindPane();
		}

		public bool TakeInitialFocus { get; set; }

		/// <summary>Moves keyboard focus to this pane's file list control.</summary>
		public void FocusFileList() =>
			Dispatcher.UIThread.Post(() =>
			{
				if (DataContext is not PaneViewModel { IsEditingPath: true })
				{
					CFW.Focus();
				}
			}, DispatcherPriority.Input);

		/// <summary>Pushes the pane's theme, columns, focus, and active-tab sort state into child views.</summary>
		private void BindPane()
		{
			_paneSubscriptions?.Dispose();
			_paneSubscriptions = null;

			if (_boundPane is not null)
			{
				_boundPane.DetachSelectionController(CFW);
				CFW.MarkedSelectionChanged -= OnMarkedSelectionChanged;
				_boundPane.FocusRequested -= OnPaneFocusRequested;
				_boundPane.HistoryPopupRequested -= OnPaneHistoryPopupRequested;
				_boundPane.CursorSelectionRequested -= OnPaneCursorSelectionRequested;
				_boundPane.PathEditRequested -= OnPanePathEditRequested;
				_boundPane.PathCompletionApplied -= OnPanePathCompletionApplied;
				_boundPane.ThumbnailsUpdated -= OnPaneThumbnailsUpdated;
				_boundPane.ClipboardStateChanged -= OnPaneClipboardStateChanged;
				_boundPane.SearchBarFocusRequested -= OnPaneSearchBarFocusRequested;
				_boundPane = null;
			}

			if (DataContext is PaneViewModel pane)
			{
				_boundPane = pane;
				pane.AttachSelectionController(CFW);
				CFW.ThumbnailLoader = pane.ThumbnailLoader;
				CFW.MarkedSelectionChanged += OnMarkedSelectionChanged;
				_boundPane.FocusRequested += OnPaneFocusRequested;
				_boundPane.HistoryPopupRequested += OnPaneHistoryPopupRequested;
				_boundPane.CursorSelectionRequested += OnPaneCursorSelectionRequested;
				_boundPane.PathEditRequested += OnPanePathEditRequested;
				_boundPane.PathCompletionApplied += OnPanePathCompletionApplied;
				_boundPane.SearchBarFocusRequested += OnPaneSearchBarFocusRequested;
				_boundPane.ThumbnailsUpdated += OnPaneThumbnailsUpdated;
				_boundPane.ClipboardStateChanged += OnPaneClipboardStateChanged;
				var composite = new System.Reactive.Disposables.CompositeDisposable
				{
					pane.WhenAnyValue(p => p.Theme).Subscribe(theme =>
					{
						CFW.SetTheme(theme);
						ColumnHeaderBar.SetTheme(theme);
					}),
					pane.WhenAnyValue(p => p.HasFocus).Subscribe(ColumnHeaderBar.SetPaneFocused),
					pane.WhenAnyValue(p => p.Theme, p => p.HasFocus)
						.DistinctUntilChanged()
						.Subscribe(state => UpdateChromeAppearance(state.Item1, state.Item2)),
					pane.WhenAnyValue(p => p.Columns).Subscribe(columns =>
					{
						CFW.Columns = columns;
						ColumnHeaderBar.SetColumns(CFW.ResolvedColumns);
					}),
					pane.WhenAnyValue(p => p.ActiveSort).Subscribe(ColumnHeaderBar.SetSort),
					pane.WhenAnyValue(p => p.ActiveTab).Subscribe(ScrollActiveTabIntoView),
				};
				_paneSubscriptions = composite;
			}
		}

		private void OnPaneThumbnailsUpdated(object? sender, EventArgs e) => CFW.InvalidateVisual();

		private void OnPaneClipboardStateChanged(object? sender, EventArgs e) => CFW.InvalidateVisual();

		private void OnMarkedSelectionChanged(object? sender, EventArgs e) =>
			(DataContext as PaneViewModel)?.NotifyMarkedSelectionChanged();

		protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
		{
			base.OnAttachedToVisualTree(e);
			if (DataContext is PaneViewModel pane)
			{
				pane.AttachSelectionController(CFW);
			}
		}

		protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
		{
			_boundPane?.DetachSelectionController(CFW);
			base.OnDetachedFromVisualTree(e);
		}

		private void OnThumbnailZoomRequested(object? sender, int delta) =>
			(DataContext as PaneViewModel)?.StepThumbnailSize(delta);

		internal void UpdateChromeAppearance(FileViewTheme theme, bool isFocused)
		{
			ArgumentNullException.ThrowIfNull(theme);
			UpdateTabAndNavBarAppearance(theme, isFocused);
			UpdateGridBarAppearance(theme, isFocused);
		}

		private void UpdateTabAndNavBarAppearance(FileViewTheme theme, bool isFocused)
		{
			var fallbackBg = isFocused ? Colors.White : Colors.LightGray;
			var fallbackFg = isFocused ? Colors.Black : Colors.DimGray;
			var baseBg = ThemeColorHelper.ParseColor(isFocused ? theme.ActiveBackground : theme.InactiveBackground, fallbackBg);
			var baseFg = ThemeColorHelper.ParseColor(isFocused ? theme.ActiveForeground : theme.InactiveForeground, fallbackFg);
			var activeFg = ThemeColorHelper.ParseColor(theme.ActiveForeground, baseFg);
			var inactiveFg = ThemeColorHelper.ParseColor(theme.InactiveForeground, baseFg);
			var accentRaw = ThemeColorHelper.ParseColor(theme.CursorOutline, activeFg);

			var tabStripBg = ThemeColorHelper.Blend(baseBg, activeFg, isFocused ? 0.08 : 0.05);
			var tabStripBorder = ThemeColorHelper.Blend(baseBg, activeFg, 0.20);
			var tabDivider = ThemeColorHelper.Blend(baseBg, activeFg, 0.16);
			var tabHoverBg = ThemeColorHelper.Blend(tabStripBg, activeFg, 0.08);
			var tabHoverFgRaw = ThemeColorHelper.Blend(baseFg, activeFg, 0.50);
			var tabCloseHoverBg = ThemeColorHelper.Blend(baseBg, activeFg, 0.18);
			var mutedAccent = ThemeColorHelper.Blend(baseBg, inactiveFg, 0.45);
			var tabActiveAccent = isFocused ? ThemeColorHelper.PickVisibleAccent(accentRaw, baseBg, activeFg) : mutedAccent;
			var navBarBorder = ThemeColorHelper.Blend(baseBg, activeFg, 0.16);

			var tabActiveFg = ThemeColorHelper.EnsureContrast(baseFg, baseBg, activeFg, 4.5);
			var tabInactiveFg = ThemeColorHelper.EnsureContrast(inactiveFg, tabStripBg, activeFg, 4.5);
			var tabHoverFg = ThemeColorHelper.EnsureContrast(tabHoverFgRaw, tabHoverBg, activeFg, 4.5);
			var tabPinActiveFg = ThemeColorHelper.EnsureContrast(isFocused ? accentRaw : inactiveFg, baseBg, tabActiveFg, 4.5);
			var tabPinInactiveFg = tabInactiveFg;

			var tabStripBgBrush = new SolidColorBrush(tabStripBg);
			var navBgBrush = new SolidColorBrush(baseBg);
			var navBorderBrush = new SolidColorBrush(navBarBorder);
			var navFgBrush = new SolidColorBrush(tabActiveFg);
			var activeAccentBrush = new SolidColorBrush(tabActiveAccent);

			TabBar.Resources["TabStripBackgroundBrush"] = tabStripBgBrush;
			TabBar.Resources["TabStripBorderBrush"] = new SolidColorBrush(tabStripBorder);
			TabBar.Resources["TabDividerBrush"] = new SolidColorBrush(tabDivider);
			TabBar.Resources["TabActiveBackgroundBrush"] = navBgBrush;
			TabBar.Resources["TabActiveForegroundBrush"] = navFgBrush;
			TabBar.Resources["TabInactiveForegroundBrush"] = new SolidColorBrush(tabInactiveFg);
			TabBar.Resources["TabHoverBackgroundBrush"] = new SolidColorBrush(tabHoverBg);
			TabBar.Resources["TabHoverForegroundBrush"] = new SolidColorBrush(tabHoverFg);
			TabBar.Resources["TabPinActiveForegroundBrush"] = new SolidColorBrush(tabPinActiveFg);
			TabBar.Resources["TabPinInactiveForegroundBrush"] = new SolidColorBrush(tabPinInactiveFg);
			TabBar.Resources["TabCloseHoverBackgroundBrush"] = new SolidColorBrush(tabCloseHoverBg);
			TabBar.Resources["TabActiveAccentBrush"] = activeAccentBrush;
			TabBar.Resources["TabFontFamily"] = CustomFilesView.ResolveFontFamily(theme.FontFamily);
			TabBar.Resources["TabFontSize"] = theme.FontSize > 0 ? Math.Clamp(theme.FontSize, 10.0, 18.0) : 12.0;
			TabBar.Background = tabStripBgBrush;

			Resources["NavBarBackgroundBrush"] = navBgBrush;
			Resources["NavBarBorderBrush"] = navBorderBrush;
			Resources["NavBarForegroundBrush"] = navFgBrush;
			Resources["NavBarAccentBrush"] = activeAccentBrush;
			NavigationBar.Background = navBgBrush;
			NavigationBar.BorderBrush = navBorderBrush;
			NavigationBar.SetValue(TextBlock.ForegroundProperty, navFgBrush);
			InlineSearchBar.SetValue(TextBlock.ForegroundProperty, navFgBrush);
		}

		private void UpdateGridBarAppearance(FileViewTheme theme, bool isFocused)
		{
			var fallbackBg = isFocused ? Colors.White : Colors.LightGray;
			var fallbackFg = isFocused ? Colors.Black : Colors.DimGray;
			var bgColor = ThemeColorHelper.ParseColor(isFocused ? theme.ActiveBackground : theme.InactiveBackground, fallbackBg);
			var fgColor = ThemeColorHelper.ParseColor(isFocused ? theme.ActiveForeground : theme.InactiveForeground, fallbackFg);
			var activeFgColor = ThemeColorHelper.ParseColor(theme.ActiveForeground, fgColor);
			// Match FileColumnHeaderBar's exact theme blend over the pane background.
			var tintedBg = ThemeColorHelper.Blend(bgColor, activeFgColor, isFocused ? 0.06 : 0.04);
			var borderColor = ThemeColorHelper.Blend(bgColor, activeFgColor, 0.22);
			var fgBrush = new SolidColorBrush(fgColor);

			ThumbnailGridBar.Background = new SolidColorBrush(tintedBg);
			ThumbnailGridBar.BorderBrush = new SolidColorBrush(borderColor);
			ThumbnailGridBar.Resources["GridBarForegroundBrush"] = fgBrush;
			ThumbnailGridBar.SetValue(TextBlock.ForegroundProperty, fgBrush);
			ThumbnailGridBar.Height = ColumnHeaderBar.HeaderHeight;
		}

		private void OnTabStripPointerWheelChanged(object? sender, PointerWheelEventArgs e)
		{
			var maxOffset = Math.Max(0, TabScrollViewer.Extent.Width - TabScrollViewer.Viewport.Width);
			if (maxOffset <= 0)
			{
				return;
			}

			var wheelDelta = Math.Abs(e.Delta.X) > double.Epsilon ? e.Delta.X : e.Delta.Y;
			if (Math.Abs(wheelDelta) <= double.Epsilon)
			{
				return;
			}

			var nextX = Math.Clamp(TabScrollViewer.Offset.X - wheelDelta * 48.0, 0, maxOffset);
			TabScrollViewer.Offset = new Vector(nextX, TabScrollViewer.Offset.Y);
			e.Handled = true;
		}

		private void ScrollActiveTabIntoView(PaneTabViewModel? activeTab)
		{
			if (activeTab is null)
			{
				return;
			}

			Dispatcher.UIThread.Post(() =>
			{
				var activeBorder = TabsControl.GetVisualDescendants()
					.OfType<Border>()
					.FirstOrDefault(b => b.Classes.Contains("tabItem") && ReferenceEquals(b.DataContext, activeTab));
				activeBorder?.BringIntoView();
			}, DispatcherPriority.Loaded);
		}

		private void OnPaneSearchBarFocusRequested(object? sender, bool selectAll)
		{
			if (_boundPane?.SearchContext.ActiveSpec?.RawQuery is { } q && InlineSearchBar.SearchBox.Text != q)
			{
				InlineSearchBar.SetQueryText(q, q.Length, executeImmediately: false);
			}

			InlineSearchBar.FocusSearchBox(selectAll);
		}

		private void OnStarterHintClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
		{
			if (sender is Button { Tag: string query })
			{
				InlineSearchBar.SetQueryText(query, query.Length, executeImmediately: true);
				InlineSearchBar.FocusSearchBox();
			}
		}

		private void OnIncludeHiddenHintClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
		{
			var current = InlineSearchBar.SearchBox.Text ?? string.Empty;
			var (next, caret) = InlineSearchBarViewModel.SetOrToggleFacet(current, "hidden", "true");
			InlineSearchBar.SetQueryText(next, caret, executeImmediately: true);
			InlineSearchBar.FocusSearchBox();
		}

		private void OnIgnoreGitIgnoreHintClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
		{
			var current = InlineSearchBar.SearchBox.Text ?? string.Empty;
			var (next, caret) = InlineSearchBarViewModel.SetOrToggleFacet(current, "gitignore", "false");
			InlineSearchBar.SetQueryText(next, caret, executeImmediately: true);
			InlineSearchBar.FocusSearchBox();
		}

		private void OnPaneFocusRequested(object? sender, EventArgs e) => FocusFileList();

		private void OnPaneCursorSelectionRequested(object? sender, FileViewModel item) => CFW.TrySelectItem(item);

		private void OnPanePathEditRequested(object? sender, EventArgs e) =>
			Dispatcher.UIThread.Post(() =>
			{
				if (DataContext is PaneViewModel { IsEditingPath: true })
				{
					PathTextBox.Focus();
					PathTextBox.SelectAll();
				}
			}, DispatcherPriority.Input);

		private void OnPanePathCompletionApplied(object? sender, EventArgs e) =>
			Dispatcher.UIThread.Post(() =>
			{
				if (DataContext is PaneViewModel { IsEditingPath: true })
				{
					var len = PathTextBox.Text?.Length ?? 0;
					PathTextBox.SelectionStart = len;
					PathTextBox.SelectionEnd = len;
					PathTextBox.CaretIndex = len;
				}
			}, DispatcherPriority.Input);

		private void OnPathDisplayPointerPressed(object? sender, PointerPressedEventArgs e)
		{
			if (DataContext is not PaneViewModel pane)
			{
				return;
			}

			if (e.Source is Visual source && source.FindAncestorOfType<Button>(includeSelf: true) is not null)
			{
				return;
			}

			if (e.GetCurrentPoint(PathDisplayBorder).Properties.IsLeftButtonPressed)
			{
				e.Handled = true;
				pane.BeginEditPath();
			}
		}

		private void OnPathTextBoxKeyDown(object? sender, KeyEventArgs e)
		{
			if (DataContext is not PaneViewModel pane)
			{
				return;
			}

			if (e.Key is Key.Enter or Key.Return && e.KeyModifiers == KeyModifiers.None)
			{
				e.Handled = true;
				_ = pane.SubmitEditablePathAsync();
			}
			else if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
			{
				e.Handled = true;
				pane.CancelEditPath(focusFileList: true);
			}
			else if (e.Key == Key.Tab && (e.KeyModifiers == KeyModifiers.None || e.KeyModifiers == KeyModifiers.Shift))
			{
				e.Handled = true;
				_ = pane.CompleteEditablePathAsync(reverse: e.KeyModifiers == KeyModifiers.Shift);
			}
		}

		private void OnPathTextBoxLostFocus(object? sender, RoutedEventArgs e)
		{
			if (DataContext is PaneViewModel { IsEditingPath: true } pane)
			{
				pane.CancelEditPath(focusFileList: false);
			}
		}

		private Flyout? HistoryFlyout => HistoryButton.Flyout as Flyout;

		private ListBox? FindHistoryList() => (HistoryFlyout?.Content as Border)?.Child as ListBox;

		private void OnPaneHistoryPopupRequested(object? sender, EventArgs e) =>
			Dispatcher.UIThread.Post(() =>
			{
				if (HistoryButton.IsEnabled)
				{
					HistoryFlyout?.ShowAt(HistoryButton);
				}
			}, DispatcherPriority.Input);

		private void OnPaneKeyDown(object? sender, KeyEventArgs e)
		{
			if (e.Key == Key.Escape
				&& e.KeyModifiers == KeyModifiers.None
				&& DataContext is PaneViewModel pane
				&& !pane.IsEditingPath
				&& !pane.HasFilter)
			{
				if (pane.IsLoading)
				{
					pane.CancelNavigation();
					e.Handled = true;
				}
				else if (pane.IsInlineSearchMode && pane.SearchContext.IsSearching)
				{
					pane.Search.CancelSearch();
					e.Handled = true;
				}
			}
		}

		private void OnPanePointerPressed(object? sender, PointerPressedEventArgs e)
		{
			if (DataContext is not PaneViewModel pane)
			{
				return;
			}

			var kind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
			if (kind == PointerUpdateKind.XButton1Pressed)
			{
				pane.GoBack();
				e.Handled = true;
			}
			else if (kind == PointerUpdateKind.XButton2Pressed)
			{
				pane.GoForward();
				e.Handled = true;
			}
		}

		private void OnHistoryListKeyDown(object? sender, KeyEventArgs e)
		{
			if (sender is ListBox list && e.Key == Key.Enter && list.SelectedItem is NavigationHistoryItem item)
			{
				item.JumpCommand.Execute(null);
				HistoryFlyout?.Hide();
				e.Handled = true;
			}
			else if (e.Key == Key.Escape)
			{
				HistoryFlyout?.Hide();
				e.Handled = true;
			}
		}

		private void OnHistoryListPointerReleased(object? sender, PointerReleasedEventArgs e)
		{
			var listItem = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
			if (listItem?.DataContext is NavigationHistoryItem item)
			{
				item.JumpCommand.Execute(null);
				HistoryFlyout?.Hide();
				e.Handled = true;
			}
		}

		private void OnTabsPointerPressed(object? sender, PointerPressedEventArgs e)
		{
			if (DataContext is not PaneViewModel pane)
			{
				return;
			}

			var sourceVisual = e.Source as Visual;
			if (sourceVisual?.FindAncestorOfType<Button>(includeSelf: true) is { Name: "TabCloseButton" })
			{
				return;
			}

			var tabBorder = sourceVisual?.GetSelfAndVisualAncestors()
				.OfType<Border>()
				.FirstOrDefault(b => b.Classes.Contains("tabItem") && b.DataContext is PaneTabViewModel);
			if (tabBorder?.DataContext is not PaneTabViewModel tab)
			{
				return;
			}

			var point = e.GetCurrentPoint(TabsControl);
			if (point.Properties.IsRightButtonPressed)
			{
				OpenTabContextMenu(tabBorder, pane, tab);
				e.Handled = true;
				return;
			}

			if (point.Properties.IsMiddleButtonPressed)
			{
				pane.CloseTab(tab);
				e.Handled = true;
				return;
			}

			if (point.Properties.IsLeftButtonPressed)
			{
				_dragTab = tab;
				_dragStartPoint = point.Position;
				_isDraggingTab = false;
			}
		}

		private void OnTabsPointerMoved(object? sender, PointerEventArgs e)
		{
			if (e.Route == RoutingStrategies.Tunnel)
			{
				if (e.Pointer.Type == PointerType.Touch || _isDraggingTab)
				{
					SetHoveredTabBorder(null);
				}
				else
				{
					var hoveredTab = (e.Source as Visual)?.GetSelfAndVisualAncestors()
						.OfType<Border>()
						.FirstOrDefault(b => b.Classes.Contains("tabItem"));
					SetHoveredTabBorder(hoveredTab);
				}
			}

			if (_dragTab is null || DataContext is not PaneViewModel pane)
			{
				return;
			}

			var point = e.GetCurrentPoint(TabsControl);
			if (!point.Properties.IsLeftButtonPressed)
			{
				ClearDragState();
				return;
			}

			if (!_isDraggingTab)
			{
				if (Math.Abs(point.Position.X - _dragStartPoint.X) < DragReorderThreshold)
				{
					return;
				}

				_isDraggingTab = true;
				SetHoveredTabBorder(null);
			}

			var currentIndex = pane.Tabs.IndexOf(_dragTab);
			if (currentIndex < 0)
			{
				ClearDragState();
				return;
			}

			var tabContainers = TabsControl.GetVisualDescendants()
				.OfType<Border>()
				.Where(b => b.Classes.Contains("tabItem") && b.DataContext is PaneTabViewModel)
				.ToList();

			var pointerX = point.Position.X;
			foreach (var container in tabContainers)
			{
				if (container.DataContext is not PaneTabViewModel targetTab || ReferenceEquals(targetTab, _dragTab))
				{
					continue;
				}

				if (targetTab.IsPinned != _dragTab.IsPinned)
				{
					continue;
				}

				var topLeft = container.TranslatePoint(new Point(0, 0), TabsControl);
				if (topLeft is null)
				{
					continue;
				}

				var midpointX = topLeft.Value.X + container.Bounds.Width / 2;
				var targetIndex = pane.Tabs.IndexOf(targetTab);
				if (targetIndex < 0)
				{
					continue;
				}

				if ((currentIndex < targetIndex && pointerX > midpointX)
					|| (currentIndex > targetIndex && pointerX < midpointX))
				{
					pane.MoveTab(currentIndex, targetIndex);
					break;
				}
			}
		}

		private void OnTabsPointerExited(object? sender, PointerEventArgs e) => SetHoveredTabBorder(null);

		private void SetHoveredTabBorder(Border? border)
		{
			if (ReferenceEquals(_hoveredTabBorder, border))
			{
				return;
			}

			_hoveredTabBorder?.Classes.Set("closeReady", false);
			_hoveredTabBorder = border;
			_hoveredTabBorder?.Classes.Set("closeReady", true);
		}

		private void OnTabsPointerReleased(object? sender, PointerReleasedEventArgs e) => ClearDragState();

		private void ClearDragState()
		{
			_dragTab = null;
			_isDraggingTab = false;
			SetHoveredTabBorder(null);
		}

		private void OnTabsContextRequested(object? sender, ContextRequestedEventArgs e)
		{
			if (e.TryGetPosition(TabsControl, out _))
			{
				e.Handled = true;
				return;
			}

			if (DataContext is not PaneViewModel pane)
			{
				return;
			}

			var tabBorder = (e.Source as Visual)?.GetSelfAndVisualAncestors()
				.OfType<Border>()
				.FirstOrDefault(b => b.Classes.Contains("tabItem") && b.DataContext is PaneTabViewModel);
			var target = tabBorder ?? (Control)TabsControl;
			var tab = tabBorder?.DataContext as PaneTabViewModel ?? pane.ActiveTab;
			OpenTabContextMenu(target, pane, tab);
			e.Handled = true;
		}

		private static void OpenTabContextMenu(Control target, PaneViewModel pane, PaneTabViewModel tab) =>
			MenuBarBuilder.OpenTransientContextMenu(target, pane.BuildTabContextMenuSpecs(tab));

		private void OnFileListContainerPointerPressed(object? sender, PointerPressedEventArgs e)
		{
			if (e.Handled || DataContext is not PaneViewModel pane)
			{
				return;
			}

			if (!e.GetCurrentPoint(FileListContainer).Properties.IsRightButtonPressed)
			{
				return;
			}

			CFW.Focus();
			e.Handled = true;
			_ = OpenEmptySpaceContextMenuAsync(pane);
		}

		private void OnFileListContainerContextRequested(object? sender, ContextRequestedEventArgs e)
		{
			if (e.TryGetPosition(FileListContainer, out _))
			{
				e.Handled = true;
				return;
			}

			if (DataContext is PaneViewModel pane)
			{
				e.Handled = true;
				_ = OpenEmptySpaceContextMenuAsync(pane);
			}
		}

		private async System.Threading.Tasks.Task OpenEmptySpaceContextMenuAsync(PaneViewModel pane)
		{
			var version = ++_contextMenuRequestVersion;
			try
			{
				var hasClipboard = await pane.HasClipboardFilesAsync();
				if (version != _contextMenuRequestVersion ||
				    !this.IsAttachedToVisualTree() ||
				    !FileListContainer.IsAttachedToVisualTree() ||
				    !FileListContainer.IsEffectivelyVisible ||
				    !ReferenceEquals(DataContext, pane))
				{
					return;
				}

				var main = this.FindAncestorOfType<MainView>()?.DataContext as MainViewModel;
				var isCompactSupported = main?.IsCompactMenuBarSupported ?? !OperatingSystem.IsMacOS();
				var showMenuBar = main?.ShowMenuBar ?? true;
				MenuBarBuilder.OpenTransientContextMenu(
					FileListContainer,
					pane.BuildEmptySpaceContextMenuSpecs(hasClipboard, isCompactSupported, showMenuBar));
			}
			catch (Exception ex)
			{
				Logger.Warn($"Failed to open pane context menu: {ex.Message}");
			}
		}
	}
}
