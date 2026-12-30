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
using System.Globalization;
using System.Windows.Input;
using CrabCommander.Common;
using CrabCommander.Common.Security;
using CrabCommander.Common.Settings;
using ReactiveUI;
using UI.Utils;

namespace CrabCommander.UI.ViewModels;

public enum StatusBarConnectionState
{
	Connected,
	Reconnecting,
	Disconnected,
}

/// <summary>
/// View model backing the slim 30 px (2 px active-pane top rail + 28 px telemetry row) bottom
/// status bar: connection target &amp; state, quiet PQC indicator, Slow Link pill, active-pane
/// selection &amp; folder tally, active filter pill, compact operation pill, and volume free-space gauge.
/// </summary>
public sealed class StatusBarViewModel : ReactiveObject, IDisposable
{
	private readonly MainViewModel _main;
	private bool _disposed;

	private StatusBarConnectionState _connectionState;
	private string _connectionTargetText = string.Empty;
	private string _connectionLabel = string.Empty;
	private string _connectionTooltip = string.Empty;

	private bool _hasCryptoIndicator;
	private ConnectionCryptoSeverity _cryptoSeverity;
	private string _cryptoIconGlyph = string.Empty;
	private string _cryptoBadgeText = string.Empty;
	private bool _showCryptoBadgeText;
	private string _cryptoTooltip = string.Empty;

	private bool _isSlowLinkMode;
	private bool _isRightPaneActive;

	private string _selectionSummaryText = string.Empty;
	private bool _hasActiveFilter;
	private string _filterPatternText = string.Empty;
	private string _filterCountText = string.Empty;

	private bool _hasActiveTransfer;
	private string _transferSummaryText = string.Empty;
	private double _transferPercent;
	private string _transferTooltip = string.Empty;

	private bool _hasVolumeSpace;
	private string _volumeSummaryText = string.Empty;
	private double _volumeUsedPercent;
	private bool _isVolumeWarning;
	private bool _isVolumeCritical;
	private string _volumeTooltip = string.Empty;

	public StatusBarViewModel(MainViewModel main)
	{
		_main = main ?? throw new ArgumentNullException(nameof(main));

		ShowConnectionSecurityCommand = main.ShowConnectionSecurityCommand;
		OpenSettingsCommand = main.OpenSettingsCommand;
		OpenDrivePickerCommand = main.ShowDrivePickerCommand;
		ClearFilterCommand = new ActionCommand<object>(_ =>
		{
			ActivePane.ClearFilter();
			FilterCleared?.Invoke(this, EventArgs.Empty);
		});

		_main.PropertyChanged += OnMainPropertyChanged;
		_main.HeartbeatTelemetryChanged += OnHeartbeatTelemetryChanged;
		_main.ConnectionBanner.PropertyChanged += OnConnectionBannerPropertyChanged;
		_main.Left.StatusTelemetryChanged += OnLeftTelemetryChanged;
		_main.Right.StatusTelemetryChanged += OnRightTelemetryChanged;
		_main.Left.PropertyChanged += OnPanePropertyChanged;
		_main.Right.PropertyChanged += OnPanePropertyChanged;
		_main.Left.SearchContext.PropertyChanged += OnSearchContextPropertyChanged;
		_main.Right.SearchContext.PropertyChanged += OnSearchContextPropertyChanged;

		RefreshAll();
	}

	/// <summary>Raised after the active pane's filter is cleared from the status bar pill so the view can refocus the list.</summary>
	public event EventHandler? FilterCleared;

	private PaneViewModel ActivePane => _main.ActivePane;

	public StatusBarConnectionState ConnectionState
	{
		get => _connectionState;
		private set
		{
			if (_connectionState == value)
			{
				return;
			}

			_connectionState = value;
			this.RaisePropertyChanged();
			this.RaisePropertyChanged(nameof(IsConnected));
			this.RaisePropertyChanged(nameof(IsReconnecting));
			this.RaisePropertyChanged(nameof(IsDisconnected));
		}
	}

	public bool IsConnected => ConnectionState == StatusBarConnectionState.Connected;

	public bool IsReconnecting => ConnectionState == StatusBarConnectionState.Reconnecting;

	public bool IsDisconnected => ConnectionState == StatusBarConnectionState.Disconnected;

	public string ConnectionTargetText
	{
		get => _connectionTargetText;
		private set => this.RaiseAndSetIfChanged(ref _connectionTargetText, value);
	}

	public string ConnectionLabel
	{
		get => _connectionLabel;
		private set => this.RaiseAndSetIfChanged(ref _connectionLabel, value);
	}

	public string ConnectionTooltip
	{
		get => _connectionTooltip;
		private set => this.RaiseAndSetIfChanged(ref _connectionTooltip, value);
	}

	public bool HasCryptoIndicator
	{
		get => _hasCryptoIndicator;
		private set => this.RaiseAndSetIfChanged(ref _hasCryptoIndicator, value);
	}

	public ConnectionCryptoSeverity CryptoSeverity
	{
		get => _cryptoSeverity;
		private set
		{
			if (_cryptoSeverity == value)
			{
				return;
			}

			_cryptoSeverity = value;
			this.RaisePropertyChanged();
			this.RaisePropertyChanged(nameof(IsCryptoPostQuantum));
			this.RaisePropertyChanged(nameof(IsCryptoWarning));
			this.RaisePropertyChanged(nameof(IsCryptoDanger));
		}
	}

	public string CryptoIconGlyph
	{
		get => _cryptoIconGlyph;
		private set => this.RaiseAndSetIfChanged(ref _cryptoIconGlyph, value);
	}

	public string CryptoBadgeText
	{
		get => _cryptoBadgeText;
		private set => this.RaiseAndSetIfChanged(ref _cryptoBadgeText, value);
	}

	public bool ShowCryptoBadgeText
	{
		get => _showCryptoBadgeText;
		private set => this.RaiseAndSetIfChanged(ref _showCryptoBadgeText, value);
	}

	public string CryptoTooltip
	{
		get => _cryptoTooltip;
		private set => this.RaiseAndSetIfChanged(ref _cryptoTooltip, value);
	}

	public bool IsCryptoPostQuantum => CryptoSeverity == ConnectionCryptoSeverity.PostQuantum;

	public bool IsCryptoWarning => CryptoSeverity == ConnectionCryptoSeverity.NonPqcWarning;

	public bool IsCryptoDanger => CryptoSeverity == ConnectionCryptoSeverity.P256Danger;

	public ICommand ShowConnectionSecurityCommand { get; }

	public bool IsSlowLinkMode
	{
		get => _isSlowLinkMode;
		private set => this.RaiseAndSetIfChanged(ref _isSlowLinkMode, value);
	}

	public ICommand OpenSettingsCommand { get; }

	public bool IsLeftPaneActive => !IsRightPaneActive;

	public bool IsRightPaneActive
	{
		get => _isRightPaneActive;
		private set
		{
			if (_isRightPaneActive == value)
			{
				return;
			}

			_isRightPaneActive = value;
			this.RaisePropertyChanged();
			this.RaisePropertyChanged(nameof(IsLeftPaneActive));
		}
	}

	public string SelectionSummaryText
	{
		get => _selectionSummaryText;
		private set => this.RaiseAndSetIfChanged(ref _selectionSummaryText, value);
	}

	public bool HasActiveFilter
	{
		get => _hasActiveFilter;
		private set => this.RaiseAndSetIfChanged(ref _hasActiveFilter, value);
	}

	public string FilterPatternText
	{
		get => _filterPatternText;
		private set => this.RaiseAndSetIfChanged(ref _filterPatternText, value);
	}

	public string FilterCountText
	{
		get => _filterCountText;
		private set => this.RaiseAndSetIfChanged(ref _filterCountText, value);
	}

	public ICommand ClearFilterCommand { get; }

	public bool HasActiveTransfer
	{
		get => _hasActiveTransfer;
		private set => this.RaiseAndSetIfChanged(ref _hasActiveTransfer, value);
	}

	public string TransferSummaryText
	{
		get => _transferSummaryText;
		private set => this.RaiseAndSetIfChanged(ref _transferSummaryText, value);
	}

	public double TransferPercent
	{
		get => _transferPercent;
		private set => this.RaiseAndSetIfChanged(ref _transferPercent, value);
	}

	public string TransferTooltip
	{
		get => _transferTooltip;
		private set => this.RaiseAndSetIfChanged(ref _transferTooltip, value);
	}

	public bool HasVolumeSpace
	{
		get => _hasVolumeSpace;
		private set => this.RaiseAndSetIfChanged(ref _hasVolumeSpace, value);
	}

	public string VolumeSummaryText
	{
		get => _volumeSummaryText;
		private set => this.RaiseAndSetIfChanged(ref _volumeSummaryText, value);
	}

	public double VolumeUsedPercent
	{
		get => _volumeUsedPercent;
		private set => this.RaiseAndSetIfChanged(ref _volumeUsedPercent, value);
	}

	public bool IsVolumeWarning
	{
		get => _isVolumeWarning;
		private set => this.RaiseAndSetIfChanged(ref _isVolumeWarning, value);
	}

	public bool IsVolumeCritical
	{
		get => _isVolumeCritical;
		private set => this.RaiseAndSetIfChanged(ref _isVolumeCritical, value);
	}

	public string VolumeTooltip
	{
		get => _volumeTooltip;
		private set => this.RaiseAndSetIfChanged(ref _volumeTooltip, value);
	}

	public ICommand OpenDrivePickerCommand { get; }

	internal void NotifyActivePaneChanged()
	{
		if (_disposed)
		{
			return;
		}

		RefreshActivePane();
		RefreshSelectionAndFilter();
		RefreshTransfer();
		RefreshVolume();
	}

	private void OnMainPropertyChanged(object? sender, PropertyChangedEventArgs e)
	{
		if (_disposed)
		{
			return;
		}

		switch (e.PropertyName)
		{
			case nameof(MainViewModel.IsReconnecting):
			case nameof(MainViewModel.IsServerDisconnected):
				RefreshConnection();
				break;

			case nameof(MainViewModel.ConnectionCrypto):
			case nameof(MainViewModel.ConnectionCryptoSeverity):
			case nameof(MainViewModel.HasConnectionCryptoIndicator):
			case nameof(MainViewModel.ConnectionCryptoIconGlyph):
			case nameof(MainViewModel.ConnectionCryptoSummary):
			case nameof(MainViewModel.ConnectionCryptoTooltip):
				RefreshCrypto();
				break;

			case nameof(MainViewModel.IsSlowLinkMode):
				RefreshSlowLink();
				break;

			case nameof(MainViewModel.ActivePane):
			case nameof(MainViewModel.LastFocusedPaneIsLeft):
				NotifyActivePaneChanged();
				break;
		}
	}

	private void OnHeartbeatTelemetryChanged(object? sender, EventArgs e)
	{
		if (_disposed)
		{
			return;
		}

		RefreshConnection();
	}

	private void OnConnectionBannerPropertyChanged(object? sender, PropertyChangedEventArgs e)
	{
		if (_disposed)
		{
			return;
		}

		if (e.PropertyName is nameof(ConnectionBannerViewModel.State)
			or nameof(ConnectionBannerViewModel.IsDisconnected)
			or nameof(ConnectionBannerViewModel.IsReconnecting)
			or nameof(ConnectionBannerViewModel.Subtitle)
			or null
			or "")
		{
			RefreshConnection();
		}
	}

	private void OnLeftTelemetryChanged(object? sender, EventArgs e)
	{
		if (_disposed)
		{
			return;
		}

		if (ReferenceEquals(ActivePane, _main.Left))
		{
			RefreshSelectionAndFilter();
			RefreshVolume();
		}

		RefreshTransfer();
	}

	private void OnRightTelemetryChanged(object? sender, EventArgs e)
	{
		if (_disposed)
		{
			return;
		}

		if (ReferenceEquals(ActivePane, _main.Right))
		{
			RefreshSelectionAndFilter();
			RefreshVolume();
		}

		RefreshTransfer();
	}

	private void OnPanePropertyChanged(object? sender, PropertyChangedEventArgs e)
	{
		if (_disposed || sender is not PaneViewModel pane)
		{
			return;
		}

		if (e.PropertyName == nameof(PaneViewModel.HasFocus))
		{
			NotifyActivePaneChanged();
			return;
		}

		if (e.PropertyName is nameof(PaneViewModel.HasFilter)
			or nameof(PaneViewModel.Filter)
			or nameof(PaneViewModel.IsComputerRoot)
			or nameof(PaneViewModel.ListingMode)
			or nameof(PaneViewModel.IsInlineSearchMode))
		{
			if (ReferenceEquals(ActivePane, pane))
			{
				RefreshSelectionAndFilter();
			}
			return;
		}

		if (e.PropertyName is nameof(PaneViewModel.IsTransferring) or nameof(PaneViewModel.TransferStatus))
		{
			RefreshTransfer();
		}
	}

	private void OnSearchContextPropertyChanged(object? sender, PropertyChangedEventArgs e)
	{
		if (_disposed || !ReferenceEquals(sender, ActivePane.SearchContext))
		{
			return;
		}

		if (e.PropertyName is nameof(Models.PaneSearchContext.StatusSummaryText)
			or nameof(Models.PaneSearchContext.IsCachedSnapshot)
			or nameof(Models.PaneSearchContext.IsSearching))
		{
			RefreshSelectionAndFilter();
		}
	}

	private void RefreshAll()
	{
		RefreshConnection();
		RefreshCrypto();
		RefreshSlowLink();
		RefreshActivePane();
		RefreshSelectionAndFilter();
		RefreshTransfer();
		RefreshVolume();
	}

	/// <summary>Rebuilds the connection/heartbeat tooltip using the current (or provided) UTC clock.</summary>
	public void RefreshConnectionTooltip(DateTimeOffset? nowUtc = null)
	{
		ConnectionTooltip = FormatConnectionTooltip(ConnectionTargetText, ConnectionState, nowUtc ?? DateTimeOffset.UtcNow);
	}

	private void RefreshConnection()
	{
		var target = FormatConnectionTarget(_main.ServerKey);
		ConnectionTargetText = target;

		StatusBarConnectionState state;
		string label;
		if (_main.ConnectionBanner.IsDisconnected || (_main.IsServerDisconnected && !_main.IsReconnecting))
		{
			state = StatusBarConnectionState.Disconnected;
			label = $"{target} · Disconnected";
		}
		else if (_main.IsReconnecting)
		{
			state = StatusBarConnectionState.Reconnecting;
			label = $"{target} · Reconnecting";
		}
		else
		{
			state = StatusBarConnectionState.Connected;
			label = target;
		}

		ConnectionState = state;
		ConnectionLabel = label;
		ConnectionTooltip = FormatConnectionTooltip(target, state, DateTimeOffset.UtcNow);
	}

	private void RefreshCrypto()
	{
		var snapshot = _main.ConnectionCrypto;
		var severity = _main.ConnectionCryptoSeverity;

		HasCryptoIndicator = _main.HasConnectionCryptoIndicator;
		CryptoSeverity = severity;
		// Keep both PQC and Non-PQC quiet as a shield (rich green vs light green); only surface warning text on P-256 danger.
		CryptoIconGlyph = _main.ConnectionCryptoIconGlyph;
		CryptoBadgeText = _main.ConnectionCryptoSummary;
		ShowCryptoBadgeText = severity == ConnectionCryptoSeverity.P256Danger;
		CryptoTooltip = FormatCryptoTooltip(snapshot, severity);
	}

	private string FormatConnectionTooltip(string target, StatusBarConnectionState state, DateTimeOffset nowUtc)
	{
		var stateWord = state switch
		{
			StatusBarConnectionState.Disconnected => "Disconnected",
			StatusBarConnectionState.Reconnecting => "Reconnecting",
			_ => "Connected",
		};

		var lines = new List<string> { $"{stateWord} · {target}" };

		if (state != StatusBarConnectionState.Connected &&
			_main.ConnectionBanner.HasSubtitle &&
			!string.IsNullOrWhiteSpace(_main.ConnectionBanner.Subtitle))
		{
			lines.Add(_main.ConnectionBanner.Subtitle);
		}

		var isRemote = ServerPreferencesStore.IsRemoteServerKey(_main.ServerKey) ||
		               target.StartsWith("SSH:", StringComparison.Ordinal);

		if (isRemote)
		{
			if (_main.LastHeartbeatUtc is { } lastHb)
			{
				var age = FormatRelativeAge(nowUtc - lastHb);
				var timeText = lastHb.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
				var latencySuffix = _main.LastHeartbeatLatency is { } rtt
					? $" · {Math.Max(1, (int)Math.Round(rtt.TotalMilliseconds))} ms"
					: string.Empty;
				lines.Add($"Last heartbeat: {age} ({timeText}){latencySuffix}");
			}
			else if (_main.HeartbeatInterval is { } pendingInterval)
			{
				lines.Add(string.Create(
					CultureInfo.InvariantCulture,
					$"Last heartbeat: pending (every {FormatInterval(pendingInterval)})"));
			}

			if (_main.MissedHeartbeatCount > 0)
			{
				var threshold = _main.MissedHeartbeatsBeforeReconnect > 0
					? $"/{_main.MissedHeartbeatsBeforeReconnect}"
					: string.Empty;
				lines.Add($"Missed heartbeats: {_main.MissedHeartbeatCount}{threshold}");
			}

			var sessionParts = new List<string>(2);
			if (_main.ConnectedSinceUtc is { } since)
			{
				sessionParts.Add($"Connected since: {since.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)}");
			}
			if (_main.HeartbeatInterval is { } interval)
			{
				var slowNote = IsSlowLinkMode ? " (slow link)" : string.Empty;
				sessionParts.Add($"Interval: {FormatInterval(interval)}{slowNote}");
			}
			if (sessionParts.Count > 0)
			{
				lines.Add(string.Join(" · ", sessionParts));
			}
		}
		else
		{
			if (_main.ConnectedSinceUtc is { } since)
			{
				lines.Add($"Connected since: {since.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)}");
			}

			if (_main.HasConnectionCryptoIndicator)
			{
				lines.Add($"Transport: {_main.ConnectionCrypto.FormatInlineTransportSummary()}");
			}
		}

		return string.Join(Environment.NewLine, lines);
	}

	private static string FormatCryptoTooltip(ConnectionCryptoSnapshot snapshot, ConnectionCryptoSeverity severity)
	{
		if (severity == ConnectionCryptoSeverity.None)
		{
			return string.Empty;
		}

		var headline = severity switch
		{
			ConnectionCryptoSeverity.PostQuantum => "Post-Quantum Encrypted (PQC)",
			ConnectionCryptoSeverity.NonPqcWarning => "Encrypted (Non-PQC fallback)",
			ConnectionCryptoSeverity.P256Danger => "Encrypted (NIST P-256 warning)",
			_ => "Connection Security",
		};

		var lines = new List<string>
		{
			headline,
			snapshot.FormatInlineTransportSummary(),
		};

		if (snapshot.Tls is { } tls)
		{
			var cipher = string.IsNullOrWhiteSpace(tls.CipherSuite) ? "pending" : tls.CipherSuite;
			lines.Add($"Cipher: {cipher} · KEX: {tls.KeyExchangeSummary}");
		}

		foreach (var reason in snapshot.NonPqcReasons)
		{
			if (!string.IsNullOrWhiteSpace(reason))
			{
				lines.Add($"• {reason}");
			}
		}

		lines.Add("Click for full security details");
		return string.Join(Environment.NewLine, lines);
	}

	private static string FormatRelativeAge(TimeSpan age)
	{
		if (age < TimeSpan.FromSeconds(1))
		{
			return "just now";
		}

		if (age < TimeSpan.FromMinutes(1))
		{
			return string.Create(CultureInfo.InvariantCulture, $"{(int)age.TotalSeconds}s ago");
		}

		if (age < TimeSpan.FromHours(1))
		{
			return string.Create(CultureInfo.InvariantCulture, $"{(int)age.TotalMinutes}m ago");
		}

		return string.Create(CultureInfo.InvariantCulture, $"{(int)age.TotalHours}h ago");
	}

	private static string FormatInterval(TimeSpan interval)
	{
		var seconds = Math.Max(1, (int)Math.Round(interval.TotalSeconds));
		return string.Create(CultureInfo.InvariantCulture, $"{seconds}s");
	}

	private void RefreshSlowLink()
	{
		IsSlowLinkMode = _main.IsSlowLinkMode;
		RefreshConnectionTooltip();
	}

	private void RefreshActivePane()
	{
		IsRightPaneActive = ReferenceEquals(_main.ActivePane, _main.Right);
	}

	private void RefreshSelectionAndFilter()
	{
		var pane = ActivePane;
		SelectionSummaryText = FormatSelectionSummary(pane);
		HasActiveFilter = pane.HasFilter;
		FilterPatternText = pane.Filter;
		FilterCountText = $"({pane.VisibleItemCount}/{pane.TotalItemCount})";
	}

	private void RefreshTransfer()
	{
		var active = ActivePane;
		var opposite = _main.GetOppositePane(active);

		PaneViewModel? transferPane = null;
		if (IsPaneOperating(active))
		{
			transferPane = active;
		}
		else if (IsPaneOperating(opposite))
		{
			transferPane = opposite;
		}

		if (transferPane is null)
		{
			HasActiveTransfer = false;
			TransferSummaryText = string.Empty;
			TransferPercent = 0;
			TransferTooltip = string.Empty;
			return;
		}

		var telemetry = transferPane.OperationTelemetry;

		HasActiveTransfer = true;
		var verb = telemetry.Kind switch
		{
			PaneOperationKind.Copy => "Copy",
			PaneOperationKind.Move => "Move",
			PaneOperationKind.Delete => "Delete",
			PaneOperationKind.Trash => "Trash",
			_ => "Transfer",
		};

		var itemsDone = telemetry.ItemsDone;
		var itemsTotal = telemetry.ItemsTotal;
		var countPart = itemsTotal > 0
			? $"{verb} {itemsDone}/{itemsTotal}"
			: (itemsDone > 0 ? $"{verb} {itemsDone}" : verb);

		if (telemetry.BytesPerSecond is { } bps && bps > 0)
		{
			var rounded = Math.Max(1L, (long)Math.Round(bps));
			TransferSummaryText = $"{countPart} · {ByteSizeFormatter.Format(rounded)}/s";
		}
		else
		{
			TransferSummaryText = countPart;
		}

		TransferPercent = Math.Clamp(telemetry.Percent, 0.0, 100.0);

		var status = transferPane.TransferStatus;
		if (telemetry.BytesTotal > 0)
		{
			var bytesLine = $"{ByteSizeFormatter.Format(telemetry.BytesDone)} / {ByteSizeFormatter.Format(telemetry.BytesTotal)}";
			TransferTooltip = string.IsNullOrWhiteSpace(status) ? bytesLine : $"{status}\n{bytesLine}";
		}
		else
		{
			TransferTooltip = status;
		}
	}

	private static bool IsPaneOperating(PaneViewModel pane) =>
		pane.IsTransferring || pane.OperationTelemetry.Kind != PaneOperationKind.None;

	private void RefreshVolume()
	{
		var volume = ActivePane.VolumeSpace;
		if (volume is not { TotalBytes: > 0, FreeBytes: >= 0 })
		{
			HasVolumeSpace = false;
			VolumeSummaryText = string.Empty;
			VolumeUsedPercent = 0;
			IsVolumeWarning = false;
			IsVolumeCritical = false;
			VolumeTooltip = string.Empty;
			return;
		}

		var freeText = ByteSizeFormatter.Format(volume.FreeBytes);
		var totalText = ByteSizeFormatter.Format(volume.TotalBytes);
		var usedPercent = Math.Clamp(100.0 * (volume.TotalBytes - volume.FreeBytes) / volume.TotalBytes, 0.0, 100.0);

		HasVolumeSpace = true;
		VolumeSummaryText = $"Free: {freeText} / {totalText}";
		VolumeUsedPercent = usedPercent;
		IsVolumeWarning = usedPercent > 85.0 && usedPercent <= 95.0;
		IsVolumeCritical = usedPercent > 95.0;
		VolumeTooltip = string.Create(
			CultureInfo.InvariantCulture,
			$"{volume.RootPath} — {freeText} free of {totalText} ({usedPercent:0}% used). Click to switch drive.");
	}

	public static string FormatConnectionTarget(string? serverKey)
	{
		if (string.Equals(serverKey, ServerScopeKey.Local, StringComparison.OrdinalIgnoreCase))
		{
			return "Local";
		}

		if (string.Equals(serverKey, ServerScopeKey.Mock, StringComparison.OrdinalIgnoreCase))
		{
			return "Mock";
		}

		if (!string.IsNullOrWhiteSpace(serverKey)
			&& serverKey.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase)
			&& Uri.TryCreate(serverKey, UriKind.Absolute, out var uri)
			&& !string.IsNullOrWhiteSpace(uri.Host))
		{
			var userPrefix = string.IsNullOrEmpty(uri.UserInfo) ? string.Empty : $"{uri.UserInfo}@";
			var portSuffix = uri.Port > 0 && uri.Port != 22 ? $":{uri.Port}" : string.Empty;
			return $"SSH: {userPrefix}{uri.Host}{portSuffix}";
		}

		return string.IsNullOrWhiteSpace(serverKey) ? "Unknown" : serverKey;
	}

	public static string FormatSelectionSummary(PaneViewModel pane)
	{
		var baseSummary = FormatBaseSelectionSummary(pane);
		if (pane.IsInlineSearchMode && !string.IsNullOrWhiteSpace(pane.SearchContext.StatusSummaryText))
		{
			var status = pane.SearchContext.StatusSummaryText.Trim();
			if (pane.SearchContext.IsCachedSnapshot)
			{
				return $"{status} · {baseSummary}";
			}

			if (pane.SearchContext.IsSearching)
			{
				return pane.TotalItemCount > 0 ? $"{status} · {baseSummary}" : status;
			}

			if (status.StartsWith("Cancelled", StringComparison.Ordinal)
				|| status.StartsWith("Search failed", StringComparison.Ordinal))
			{
				return pane.MarkedItemCount > 0 || pane.HasFilter
					? $"{status} · {baseSummary}"
					: (pane.TotalFileBytes > 0 ? $"{status} · {ByteSizeFormatter.Format(pane.TotalFileBytes)}" : status);
			}
		}

		return baseSummary;
	}

	private static string FormatBaseSelectionSummary(PaneViewModel pane)
	{
		var hasFilter = pane.HasFilter;
		var marked = pane.MarkedItemCount;
		var total = pane.TotalItemCount;
		var shown = pane.VisibleItemCount;

		var isComputerRoot = pane.IsComputerRoot;

		if (marked > 0)
		{
			var prefix = hasFilter
				? $"{marked} of {shown} shown selected ({total} total)"
				: $"{marked} of {total} selected";

			if (pane.MarkedFileCount > 0 && pane.MarkedDirectoryCount > 0)
			{
				return $"{prefix} · {ByteSizeFormatter.Format(pane.MarkedFileBytes)} (+{FormatDirCount(pane.MarkedDirectoryCount, isComputerRoot)})";
			}

			if (pane.MarkedFileCount > 0)
			{
				return $"{prefix} · {ByteSizeFormatter.Format(pane.MarkedFileBytes)}";
			}

			return $"{prefix} ({FormatDirCount(pane.MarkedDirectoryCount, isComputerRoot)})";
		}

		if (hasFilter)
		{
			if (shown == 0)
			{
				return $"0 of {total} shown";
			}

			if (pane.VisibleDirectoryCount > 0 && pane.VisibleFileCount > 0)
			{
				return $"{shown} of {total} shown · {FormatDirCount(pane.VisibleDirectoryCount, isComputerRoot)} · {FormatFileCount(pane.VisibleFileCount)} · {ByteSizeFormatter.Format(pane.VisibleFileBytes)}";
			}

			if (pane.VisibleDirectoryCount > 0)
			{
				return $"{shown} of {total} shown · {FormatDirCount(pane.VisibleDirectoryCount, isComputerRoot)}";
			}

			return $"{shown} of {total} shown · {ByteSizeFormatter.Format(pane.VisibleFileBytes)}";
		}

		if (total == 0)
		{
			return "Empty";
		}

		if (pane.TotalDirectoryCount > 0 && pane.TotalFileCount > 0)
		{
			return $"{FormatDirCount(pane.TotalDirectoryCount, isComputerRoot)} · {FormatFileCount(pane.TotalFileCount)} · {ByteSizeFormatter.Format(pane.TotalFileBytes)}";
		}

		if (pane.TotalDirectoryCount > 0)
		{
			return FormatDirCount(pane.TotalDirectoryCount, isComputerRoot);
		}

		return $"{FormatFileCount(pane.TotalFileCount)} · {ByteSizeFormatter.Format(pane.TotalFileBytes)}";
	}

	private static string FormatDirCount(int count, bool isComputerRoot) => isComputerRoot
		? (count == 1 ? "1 drive" : $"{count} drives")
		: (count == 1 ? "1 folder" : $"{count} folders");

	private static string FormatFileCount(int count) => count == 1 ? "1 file" : $"{count} files";

	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}

		_disposed = true;
		_main.PropertyChanged -= OnMainPropertyChanged;
		_main.HeartbeatTelemetryChanged -= OnHeartbeatTelemetryChanged;
		_main.ConnectionBanner.PropertyChanged -= OnConnectionBannerPropertyChanged;
		_main.Left.StatusTelemetryChanged -= OnLeftTelemetryChanged;
		_main.Right.StatusTelemetryChanged -= OnRightTelemetryChanged;
		_main.Left.PropertyChanged -= OnPanePropertyChanged;
		_main.Right.PropertyChanged -= OnPanePropertyChanged;
		_main.Left.SearchContext.PropertyChanged -= OnSearchContextPropertyChanged;
		_main.Right.SearchContext.PropertyChanged -= OnSearchContextPropertyChanged;
	}
}
