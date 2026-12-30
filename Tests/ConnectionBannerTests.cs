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
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Xunit;

namespace CrabCommander.Tests;

[Collection(HeadlessAvaloniaCollection.Name)]
public sealed class ConnectionBannerTests
{
	private readonly HeadlessAvaloniaFixture _avalonia;

	public ConnectionBannerTests(HeadlessAvaloniaFixture avalonia) => _avalonia = avalonia;

	[Fact]
	public void BannerViewModel_TransitionsAcrossReconnectingReconnectedAndDisconnected()
	{
		var reconnectClicks = 0;
		var cancelClicks = 0;
		var detailsClicks = 0;
		var banner = new ConnectionBannerViewModel(
			onReconnectNow: () => reconnectClicks++,
			onCancel: () => cancelClicks++,
			onShowDetails: () => detailsClicks++);

		Assert.Equal(ConnectionBannerState.Hidden, banner.State);
		Assert.False(banner.IsVisible);

		banner.SetReconnecting(2, 5, TimeSpan.FromSeconds(4));
		Assert.True(banner.IsVisible);
		Assert.True(banner.IsReconnecting);
		Assert.Equal("Connection lost", banner.Title);
		Assert.Contains("attempt 2 of 5", banner.Subtitle);
		Assert.DoesNotContain("—", banner.Title);
		Assert.DoesNotContain("—", banner.Subtitle);
		Assert.Contains("\n", banner.Message);

		banner.ReconnectNowCommand.Execute().Subscribe();
		banner.CancelCommand.Execute().Subscribe();
		Assert.Equal(1, reconnectClicks);
		Assert.Equal(1, cancelClicks);

		banner.SetReconnected();
		Assert.True(banner.IsReconnected);
		Assert.False(banner.IsReconnecting);

		banner.SetDisconnected("Disconnected from remote server.", "timeout", "Automatic reconnect paused after 5 attempts.");
		Assert.True(banner.IsDisconnected);
		Assert.True(banner.HasDetail);
		Assert.True(banner.HasSubtitle);
		banner.ShowDetailsCommand.Execute().Subscribe();
		Assert.Equal(1, detailsClicks);

		banner.Hide();
		Assert.False(banner.IsVisible);
	}

	[Fact]
	public void MainView_FloatingBottomCenterBanner_DoesNotShiftPaneBounds_WhenShown()
	{
		var (initiallyVisible, reconnectingVisible, titleText, subtitleText, horizAlign, vertAlign, leftBefore, leftAfter, rightBefore, rightAfter) = _avalonia.OnUiThread(() =>
		{
			var vm = new DesignTimeMainViewMode();
			var view = new MainView { DataContext = vm, Width = 1000, Height = 600 };
			view.Show();
			view.UpdateLayout();

			var border = view.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "ConnectionBannerBorder");
			var leftPane = view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == "LeftPane");
			var rightPane = view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == "RightPane");
			var before = border.IsVisible;
			var lBefore = leftPane.Bounds;
			var rBefore = rightPane.Bounds;

			vm.ConnectionBanner.SetReconnecting(1, 5, TimeSpan.FromSeconds(2));
			view.UpdateLayout();

			var after = border.IsVisible;
			var lAfter = leftPane.Bounds;
			var rAfter = rightPane.Bounds;
			var title = view.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "ConnectionBannerTitle").Text;
			var subtitle = view.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "ConnectionBannerSubtitle").Text;
			view.Close();
			return (before, after, title, subtitle, border.HorizontalAlignment, border.VerticalAlignment, lBefore, lAfter, rBefore, rAfter);
		});

		Assert.False(initiallyVisible);
		Assert.True(reconnectingVisible);
		Assert.Equal("Connection lost", titleText);
		Assert.Contains("attempt 1 of 5", subtitleText);
		Assert.DoesNotContain("—", subtitleText);
		Assert.Equal(HorizontalAlignment.Center, horizAlign);
		Assert.Equal(VerticalAlignment.Bottom, vertAlign);
		Assert.Equal(leftBefore, leftAfter);
		Assert.Equal(rightBefore, rightAfter);
	}

	[Fact]
	public void MainView_ConnectionBanner_UsesFontAwesomeIconsAndThemeBrushes()
	{
		var (lightBg, darkBg, hasAccentClass, recGlyph, recColor, discGlyph, discColor, okGlyph, okColor) = _avalonia.OnUiThread(() =>
		{
			var vm = new DesignTimeMainViewMode();
			vm.ConnectionBanner.SetReconnecting(1, 5, TimeSpan.FromSeconds(2));
			var view = new MainView { DataContext = vm, Width = 1000, Height = 600, RequestedThemeVariant = ThemeVariant.Light };
			view.Show();
			view.UpdateLayout();

			var border = view.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "ConnectionBannerBorder");
			var icon = view.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "ConnectionBannerIcon");
			var btn = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "BannerReconnectButton");
			var lBg = (border.Background as ISolidColorBrush)?.Color;
			var accentCls = btn.Classes.Contains("accent");
			var rGlyph = icon.Text;
			var rColor = (icon.Foreground as ISolidColorBrush)?.Color;

			view.RequestedThemeVariant = ThemeVariant.Dark;
			vm.ConnectionBanner.SetDisconnected("Disconnected from remote server.", subtitle: "Paused.");
			view.UpdateLayout();
			var dBg = (border.Background as ISolidColorBrush)?.Color;
			var dGlyph = icon.Text;
			var dColor = (icon.Foreground as ISolidColorBrush)?.Color;

			vm.ConnectionBanner.SetReconnected();
			view.UpdateLayout();
			var oGlyph = icon.Text;
			var oColor = (icon.Foreground as ISolidColorBrush)?.Color;

			view.Close();
			return (lBg, dBg, accentCls, rGlyph, rColor, dGlyph, dColor, oGlyph, oColor);
		});

		Assert.NotNull(lightBg);
		Assert.NotNull(darkBg);
		Assert.NotEqual(lightBg, darkBg);
		Assert.True(hasAccentClass);
		Assert.Equal("\uf021", recGlyph);
		Assert.Equal("\ue560", discGlyph);
		Assert.Equal("\uf058", okGlyph);
		Assert.NotNull(recColor);
		Assert.NotNull(discColor);
		Assert.NotNull(okColor);
		Assert.NotEqual(recColor, discColor);
		Assert.NotEqual(recColor, okColor);
	}

	[Fact]
	public void PaneView_DisplaysInlineErrorBanner_WhenShowErrorIsCalled()
	{
		var (visible, text) = _avalonia.OnUiThread(() =>
		{
			var vm = new DesignTimeMainViewMode();
			var paneView = new PaneView { DataContext = vm.Left };
			var host = new Window { Width = 600, Height = 400, Content = paneView };
			host.Show();
			vm.Left.ShowError("Directory could not be listed.");
			var banner = paneView.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PaneErrorBanner");
			var errorText = paneView.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "PaneErrorText").Text;
			host.Close();
			return (banner.IsVisible, errorText);
		});

		Assert.True(visible);
		Assert.Equal("Directory could not be listed.", text);
	}

	[Fact]
	public void ErrorPanelView_SetsIsCancelOnOk_OnlyWhenQuitIsHidden()
	{
		var (okCancelWhenNoQuit, okCancelWhenQuit) = _avalonia.OnUiThread(() =>
		{
			var okOnlyVm = new ErrorDialogViewModel("Title", "Summary", errorClass: ErrorClass.Filesystem, canQuit: false);
			var okOnlyView = new ErrorDialogView { DataContext = okOnlyVm };
			okOnlyView.Show();
			var okBtn1 = okOnlyView.GetVisualDescendants().OfType<Button>().Single(b => (string?)b.Content == ErrorDialogViewModel.OkLabel);
			var first = okBtn1.IsCancel;
			okOnlyView.Close();

			var quitVm = new ErrorDialogViewModel("Title", "Summary", errorClass: ErrorClass.Filesystem, canQuit: true);
			var quitView = new ErrorDialogView { DataContext = quitVm };
			quitView.Show();
			var okBtn2 = quitView.GetVisualDescendants().OfType<Button>().Single(b => (string?)b.Content == ErrorDialogViewModel.OkLabel);
			var second = okBtn2.IsCancel;
			quitView.Close();

			return (first, second);
		});

		Assert.True(okCancelWhenNoQuit);
		Assert.False(okCancelWhenQuit);
	}
}
