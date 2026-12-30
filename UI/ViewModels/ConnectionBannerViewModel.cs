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
using System.Reactive;
using ReactiveUI;

namespace CrabCommander.UI.ViewModels;

public enum ConnectionBannerState
{
	Hidden,
	Reconnecting,
	Disconnected,
	Reconnected,
	CryptoWarning,
	CryptoDanger,
}

/// <summary>
/// View model for the non-blocking floating banner anchored bottom-center in <see cref="Views.MainView"/>
/// during automatic SSH/server reconnection, recovery, and non-PQC / P-256 encryption alerts.
/// </summary>
public sealed class ConnectionBannerViewModel : ViewModelBase
{
	public ConnectionBannerViewModel(
		Action? onReconnectNow = null,
		Action? onCancel = null,
		Action? onShowDetails = null,
		Action? onDismiss = null)
	{
		ReconnectNowCommand = ReactiveCommand.Create(() => onReconnectNow?.Invoke());
		CancelCommand = ReactiveCommand.Create(() => onCancel?.Invoke());
		ShowDetailsCommand = ReactiveCommand.Create(() => onShowDetails?.Invoke());
		DismissCommand = ReactiveCommand.Create(() =>
		{
			Hide();
			onDismiss?.Invoke();
		});
	}

	public ConnectionBannerState State
	{
		get;
		private set
		{
			this.RaiseAndSetIfChanged(ref field, value);
			this.RaisePropertyChanged(nameof(IsVisible));
			this.RaisePropertyChanged(nameof(IsReconnecting));
			this.RaisePropertyChanged(nameof(IsDisconnected));
			this.RaisePropertyChanged(nameof(IsReconnected));
			this.RaisePropertyChanged(nameof(IsCryptoWarning));
			this.RaisePropertyChanged(nameof(IsCryptoDanger));
			this.RaisePropertyChanged(nameof(IsCryptoNotice));
			this.RaisePropertyChanged(nameof(ShowReconnectButton));
			this.RaisePropertyChanged(nameof(CanDismiss));
		}
	} = ConnectionBannerState.Hidden;

	public bool IsVisible => State != ConnectionBannerState.Hidden;

	public bool IsReconnecting => State == ConnectionBannerState.Reconnecting;

	public bool IsDisconnected => State == ConnectionBannerState.Disconnected;

	public bool IsReconnected => State == ConnectionBannerState.Reconnected;

	public bool IsCryptoWarning => State == ConnectionBannerState.CryptoWarning;

	public bool IsCryptoDanger => State == ConnectionBannerState.CryptoDanger;

	public bool IsCryptoNotice => IsCryptoWarning || IsCryptoDanger;

	public bool ShowReconnectButton => IsReconnecting || IsDisconnected;

	public bool CanDismiss => IsCryptoNotice;

	public string Title
	{
		get;
		private set
		{
			this.RaiseAndSetIfChanged(ref field, value);
			this.RaisePropertyChanged(nameof(Message));
		}
	} = string.Empty;

	public string Subtitle
	{
		get;
		private set
		{
			this.RaiseAndSetIfChanged(ref field, value);
			this.RaisePropertyChanged(nameof(HasSubtitle));
			this.RaisePropertyChanged(nameof(Message));
		}
	} = string.Empty;

	public bool HasSubtitle => !string.IsNullOrWhiteSpace(Subtitle);

	public string Message => string.IsNullOrWhiteSpace(Subtitle) ? Title : $"{Title}\n{Subtitle}";

	public string DetailText
	{
		get;
		private set
		{
			this.RaiseAndSetIfChanged(ref field, value);
			this.RaisePropertyChanged(nameof(HasDetail));
		}
	} = string.Empty;

	public bool HasDetail => !string.IsNullOrEmpty(DetailText);

	public ReactiveCommand<Unit, Unit> ReconnectNowCommand { get; }

	public ReactiveCommand<Unit, Unit> CancelCommand { get; }

	public ReactiveCommand<Unit, Unit> ShowDetailsCommand { get; }

	public ReactiveCommand<Unit, Unit> DismissCommand { get; }

	public void SetReconnecting(int attempt, int maxAttempts, TimeSpan nextDelay, string? reason = null)
	{
		Title = string.IsNullOrWhiteSpace(reason) ? "Connection lost" : reason;
		Subtitle = $"Reconnecting (attempt {attempt} of {maxAttempts}, trying in {Math.Ceiling(nextDelay.TotalSeconds):0}s)...";
		DetailText = string.Empty;
		State = ConnectionBannerState.Reconnecting;
	}

	public void SetAttemptingNow(string title = "Reconnecting to remote server...", string? subtitle = null)
	{
		Title = title;
		Subtitle = subtitle ?? string.Empty;
		DetailText = string.Empty;
		State = ConnectionBannerState.Reconnecting;
	}

	public void SetReconnected(string title = "Reconnected to remote server.", string? subtitle = null)
	{
		Title = title;
		Subtitle = subtitle ?? string.Empty;
		DetailText = string.Empty;
		State = ConnectionBannerState.Reconnected;
	}

	public void SetDisconnected(string title, string? detail = null, string? subtitle = null)
	{
		Title = title;
		Subtitle = subtitle ?? string.Empty;
		DetailText = detail ?? string.Empty;
		State = ConnectionBannerState.Disconnected;
	}

	public void SetCryptoWarning(string title, string? subtitle = null, string? detail = null)
	{
		Title = title;
		Subtitle = subtitle ?? string.Empty;
		DetailText = detail ?? string.Empty;
		State = ConnectionBannerState.CryptoWarning;
	}

	public void SetCryptoDanger(string title, string? subtitle = null, string? detail = null)
	{
		Title = title;
		Subtitle = subtitle ?? string.Empty;
		DetailText = detail ?? string.Empty;
		State = ConnectionBannerState.CryptoDanger;
	}

	public void Hide()
	{
		Title = string.Empty;
		Subtitle = string.Empty;
		DetailText = string.Empty;
		State = ConnectionBannerState.Hidden;
	}
}
