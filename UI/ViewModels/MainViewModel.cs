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
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reactive.Disposables;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Threading;
using CrabCommander.Common;
using CrabCommander.Common.Search;
using CrabCommander.Common.Preview;
using CrabCommander.Common.Security;
using CrabCommander.Common.Server;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Commands;
using CrabCommander.UI.Preview;
using CrabCommander.UI.Services;
using CrabCommander.UI.Themes;
using CrabCommander.UI.Utils;
using CrabCommander.UI.Views;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using ReactiveUI;
using UI.Utils;

namespace CrabCommander.UI.ViewModels;

public class MainViewModel : ViewModelBase, IDisposable
{
	private readonly static ILogger Logger = LoggerFactory.CreateLogger();

	private IDisposable _serverHandle;

	private IFileProvider _fileProvider;

	private readonly IDialogService _dialogService;

	private readonly SettingsService? _settingsService;

	internal SettingsService? SettingsService => _settingsService;

	private readonly TabSessionStore _tabStore;

	private readonly string _serverKey;

	private readonly object _saveLock = new();

	private readonly object _persistLock = new();

	private readonly Timer? _debounceSaveTimer;

	private readonly Timer? _checkpointTimer;

	private PaneViewModel _lastFocusedPane;

	private SavedPaneTabs? _latestSnapshot;

	private long _snapshotVersion;

	private long _persistedVersion;

	private bool _tabsInitialized;

	private bool _tabsDirty;

	private bool _disposed;

	private bool _showMenuBar = true;

	private bool _autoRefreshLocalFolders = true;

	private CancellationTokenSource? _heartbeatCts;
	private CancellationTokenSource? _reconnectLoopCts;
	private CancellationTokenSource? _reconnectDelayCts;
	private CancellationTokenSource? _cryptoBannerDismissCts;
	private readonly CancellationTokenSource _disposeCts = new();
	private int _isReconnecting;
	private int _serverStoppedDialogOpen;
	private string? _lastCryptoNoticeKey;
	private Func<Avalonia.Controls.TopLevel?>? _topLevelProvider;
	private const int MaxRecentSelectionPatterns = 10;
	private readonly List<string> _recentSelectionPatterns = [];

	protected MainViewModel()
	{
		_serverHandle = Disposable.Empty;
		var fileProvider = DesignTimeUtils.CreateDesignTimeFileProvider();
		_fileProvider = fileProvider;
		var emptyDialogService = new DialogService();
		_dialogService = emptyDialogService;
		_tabStore = new TabSessionStore(dbFactory: null);
		_serverKey = ServerScopeKey.Mock;
		ShellFileOpener = Common.ShellFileOpener.Default;
		ExternalEditorLauncher = Common.ExternalEditorLauncher.Default;
		ClipboardService = new AvaloniaFileClipboardService(() => _topLevelProvider?.Invoke());
		PlatformIntegration = new PlatformIntegrationService();
		IsCompactMenuBarSupported = !CommandGestures.IsMacOs;
		_showMenuBar = true;
		_autoRefreshLocalFolders = true;
		ConnectionBanner = CreateConnectionBanner();
		Commands = new CommandRegistry();
		Palette = new CommandPaletteViewModel(Commands, new CommandHistoryStore(dbFactory: null));
		Bookmarks = new BookmarksViewModel(new BookmarkStore(dbFactory: null), _serverKey);
		DrivePicker = new DrivePickerViewModel(
			() => _fileProvider,
			new DriveHistoryStore(dbFactory: null),
			_serverKey,
			OnDrivesLoaded);
		JumpToAnywhere = new JumpToAnywhereViewModel(
			() => _fileProvider,
			new JumpFrecencyStore(dbFactory: null),
			settingsService: null,
			_serverKey,
			() => ActivePane,
			() => GetOppositePane(ActivePane));
		WireOverlayMutualExclusion();
		ThumbnailL1Cache = new BitmapL1Cache();
		Left = new PaneViewModel(fileProvider, emptyDialogService, this);
		Right = new PaneViewModel(fileProvider, emptyDialogService, this);
		_lastFocusedPane = Left;
		Preview = CreatePreviewController(null, null);
		Themes = CreateThemes(null, null);
		CreateCommands();
		StatusBar = new StatusBarViewModel(this);
	}

	public MainViewModel(IFileProvider fileProvider, IDisposable serverHandle, IDialogService dialogService,
		SettingsService? settingsService, ThemeCatalog? themeCatalog, string? serverKey = null,
		bool alreadyConnected = false, IShellFileOpener? shellFileOpener = null,
		ISandboxLauncher? previewSandboxLauncher = null,
		string? thumbnailCacheRoot = null,
		IFileClipboardService? clipboardService = null,
		IExternalEditorLauncher? externalEditorLauncher = null,
		IPlatformIntegrationService? platformIntegrationService = null,
		bool? isCompactMenuBarSupportedOverride = null)
	{
		_serverHandle = serverHandle;
		_fileProvider = fileProvider;
		_dialogService = dialogService;
		_settingsService = settingsService;
		_tabStore = new TabSessionStore(settingsService?.DbContextFactory);
		_serverKey = !string.IsNullOrWhiteSpace(serverKey)
			? serverKey
			: fileProvider is LocalFileProvider
				? ServerScopeKey.Local
				: fileProvider is InMemoryFileProvider
					? ServerScopeKey.Mock
					: "unknown";
		ShellFileOpener = shellFileOpener ?? Common.ShellFileOpener.Default;
		ExternalEditorLauncher = externalEditorLauncher ?? Common.ExternalEditorLauncher.Default;
		ClipboardService = clipboardService ?? new AvaloniaFileClipboardService(() => _topLevelProvider?.Invoke());
		PlatformIntegration = platformIntegrationService ?? new PlatformIntegrationService();
		IsCompactMenuBarSupported = isCompactMenuBarSupportedOverride ?? !CommandGestures.IsMacOs;
		_showMenuBar = settingsService?.Current.ShowMenuBar ?? true;
		_autoRefreshLocalFolders = settingsService?.Current.AutoRefreshLocalFolders ?? true;
		ConnectionBanner = CreateConnectionBanner();

		WatchServerStops(serverHandle);
		SubscribeCryptoUpdates(fileProvider);
		RefreshConnectionCrypto(showBanner: false);

		Commands = new CommandRegistry();
		Palette = new CommandPaletteViewModel(
			Commands,
			settingsService is null
				? new CommandHistoryStore(dbFactory: null)
				: new CommandHistoryStore(settingsService.DbContextFactory));
		Bookmarks = new BookmarksViewModel(
			new BookmarkStore(settingsService?.DbContextFactory),
			_serverKey);
		DrivePicker = new DrivePickerViewModel(
			() => _fileProvider,
			new DriveHistoryStore(settingsService?.DbContextFactory),
			_serverKey,
			OnDrivesLoaded);
		JumpToAnywhere = new JumpToAnywhereViewModel(
			() => _fileProvider,
			new JumpFrecencyStore(settingsService?.DbContextFactory),
			settingsService,
			_serverKey,
			() => ActivePane,
			() => GetOppositePane(ActivePane),
			tryOpenFileDirectly: async path =>
			{
				if (!CanOpenFilesLocally)
				{
					JumpToAnywhere?.SetToast("Direct open is only available for local sessions.");
					return false;
				}

				try
				{
					await ShellFileOpener.OpenAsync(path);
					return true;
				}
				catch (Exception ex)
				{
					JumpToAnywhere?.SetToast($"Could not open file: {ex.Message}");
					return false;
				}
			});
		WireOverlayMutualExclusion();

		var l1Cap = settingsService?.Current.ThumbnailMemoryCacheEntries ?? BitmapL1Cache.DefaultCapacity;
		var l2BudgetMb = settingsService?.Current.ThumbnailDiskBudgetMb ?? ThumbnailCache.DefaultDiskBudgetMb;
		ThumbnailL1Cache = new BitmapL1Cache(l1Cap);
		_thumbnailCacheRoot = thumbnailCacheRoot;
		if (thumbnailCacheRoot is not null || settingsService is not null)
		{
			ThumbnailCache = new ThumbnailCache(_serverKey, l2BudgetMb * 1024L * 1024L, thumbnailCacheRoot);
			Thumbnails = new ThumbnailPipeline(
				ThumbnailCache,
				() => _fileProvider,
				isRemoteProvider: !string.Equals(_serverKey, ServerScopeKey.Local, StringComparison.Ordinal),
				launcher: previewSandboxLauncher);
		}

		var searchHistoryStore = new SearchHistoryStore(settingsService?.DbContextFactory);
		Left = new PaneViewModel(fileProvider, dialogService, this, settingsService: settingsService, searchHistoryStore: searchHistoryStore, serverKey: _serverKey);
		Right = new PaneViewModel(fileProvider, dialogService, this, settingsService: settingsService, searchHistoryStore: searchHistoryStore, serverKey: _serverKey);
		_lastFocusedPane = Left;
		Preview = CreatePreviewController(settingsService, previewSandboxLauncher);

		Left.TabsStateChanged += (_, _) =>
		{
			MarkTabsDirty();
			RefreshCommandStates();
		};
		Right.TabsStateChanged += (_, _) =>
		{
			MarkTabsDirty();
			RefreshCommandStates();
		};
		Left.BookmarkSearchRequested += (_, _) => Bookmarks.Open(Left);
		Right.BookmarkSearchRequested += (_, _) => Bookmarks.Open(Right);
		Left.PropertyChanged += OnPaneCommandStatePropertyChanged;
		Right.PropertyChanged += OnPaneCommandStatePropertyChanged;
		Left.StatusTelemetryChanged += (_, _) => RefreshCommandStates();
		Right.StatusTelemetryChanged += (_, _) => RefreshCommandStates();
		ClipboardService.Changed += OnClipboardServiceChanged;
		Left.CursorItemChanged += (_, _) =>
		{
			Preview.NotifyActivePaneOrSelectionChanged(Left);
			RefreshCommandStates();
		};
		Right.CursorItemChanged += (_, _) =>
		{
			Preview.NotifyActivePaneOrSelectionChanged(Right);
			RefreshCommandStates();
		};

		if (_tabStore.IsPersistent)
		{
			_debounceSaveTimer = new Timer(_ => FlushPendingTabSave(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
			_checkpointTimer = new Timer(_ => FlushPendingTabSave(), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
		}

		IsSlowLinkMode = settingsService?.Current.SlowLinkMode == true;
		Themes = CreateThemes(settingsService, themeCatalog);
		CreateCommands();
		RefreshCommandStates();
		StatusBar = new StatusBarViewModel(this);

		if (alreadyConnected)
		{
			HandleConnectionResult(Task.CompletedTask);
		}
		else
		{
			fileProvider.Connect().ContinueWithOnUi(HandleConnectionResult);
		}
	}

	/// <summary>
	/// What the panes do once the provider has answered, successfully or not. A provider that
	/// cannot be reached has nothing to list, so both panes say what went wrong instead of showing
	/// two empty directories - the difference between "this directory is empty" and "the app could
	/// not ask" is the whole point of the message.
	/// </summary>
	public void HandleConnectionResult(Task connection)
	{
		if (_disposed)
		{
			return;
		}

		IsLoading = false;
		if (connection.IsFaulted)
		{
			IsServerDisconnected = true;
			var message = FailureText.Describe(connection.Exception!);
			Left.ShowError(message);
			Right.ShowError(message);
			return;
		}

		var saved = _tabStore.Load(_serverKey);
		if (saved is not null && (saved.Left.Count > 0 || saved.Right.Count > 0))
		{
			_lastFocusedPane = saved.LeftIsFocused ? Left : Right;
			_ = Left.RestoreTabsAsync(saved.Left);
			_ = Right.RestoreTabsAsync(saved.Right);
			(saved.LeftIsFocused ? Left : Right).RequestFocus();
		}
		else
		{
			if (string.IsNullOrEmpty(Left.CurrentPath) && !Left.IsInlineSearchMode)
			{
				Left.Initialize();
			}

			if (string.IsNullOrEmpty(Right.CurrentPath) && !Right.IsInlineSearchMode)
			{
				Right.Initialize();
			}
		}

		IsServerDisconnected = false;
		_tabsInitialized = true;
		MarkTabsDirty();
		ConnectedSinceUtc ??= DateTimeOffset.UtcNow;
		RefreshConnectionCrypto();
		StartHeartbeatMonitorIfRemote();
		HeartbeatTelemetryChanged?.Invoke(this, EventArgs.Empty);
	}

	/// <summary>
	/// Delay before an amber non-PQC notice banner dismisses automatically (NIST P-256 danger
	/// banners remain visible until manually dismissed).
	/// </summary>
	internal TimeSpan NonPqcBannerAutoDismissDelay { get; set; } = TimeSpan.FromSeconds(6);

	/// <summary>
	/// Duration the transient "Reconnected" banner stays visible before handing back to any
	/// non-PQC / NIST P-256 notice banner.
	/// </summary>
	internal TimeSpan ReconnectedBannerDuration { get; set; } = TimeSpan.FromSeconds(3);

	/// <summary>
	/// Negotiated transport-cryptography posture and algorithms for the current connection
	/// (surfaced in the bottom status bar).
	/// </summary>
	public ConnectionCryptoSnapshot ConnectionCrypto
	{
		get;
		private set
		{
			if (Equals(field, value))
			{
				return;
			}

			this.RaiseAndSetIfChanged(ref field, value);
			this.RaisePropertyChanged(nameof(ConnectionCryptoSeverity));
			this.RaisePropertyChanged(nameof(HasConnectionCryptoIndicator));
			this.RaisePropertyChanged(nameof(ConnectionCryptoIconGlyph));
			this.RaisePropertyChanged(nameof(ConnectionCryptoTooltip));
			this.RaisePropertyChanged(nameof(IsNonPqcConnection));
			this.RaisePropertyChanged(nameof(ConnectionCryptoSummary));
			this.RaisePropertyChanged(nameof(ConnectionCryptoDetails));
		}
	} = ConnectionCryptoSnapshot.Unknown;

	/// <summary>Severity tier for the future status-bar security icon.</summary>
	public ConnectionCryptoSeverity ConnectionCryptoSeverity => ConnectionCrypto.Severity;

	/// <summary>True when an encrypted local/remote transport is active and should show a status-bar icon.</summary>
	public bool HasConnectionCryptoIndicator => ConnectionCrypto.Severity != ConnectionCryptoSeverity.None;

	/// <summary>Font Awesome 6 Free Solid glyph for the status-bar security icon (quiet shield for PQC / non-PQC, warning for P-256 danger).</summary>
	public string ConnectionCryptoIconGlyph => ConnectionCrypto.Severity switch
	{
		ConnectionCryptoSeverity.PostQuantum or ConnectionCryptoSeverity.NonPqcWarning => UiIcons.ShieldHalved,
		ConnectionCryptoSeverity.P256Danger => UiIcons.TriangleExclamation,
		_ => string.Empty,
	};

	/// <summary>Tooltip shown when hovering the status-bar security icon.</summary>
	public string ConnectionCryptoTooltip => ConnectionCrypto.Severity switch
	{
		ConnectionCryptoSeverity.PostQuantum => "Connection to server is encrypted (post-quantum). Click for details.",
		ConnectionCryptoSeverity.NonPqcWarning => "Connection to server is encrypted (non-PQC fallback). Click for details.",
		ConnectionCryptoSeverity.P256Danger => "Connection to server is encrypted using NIST P-256 (weakened curve). Click for details.",
		_ => "No active transport encryption.",
	};

	/// <summary>True when any active transport layer uses non-PQC / classical fallback algorithms (or NIST P-256).</summary>
	public bool IsNonPqcConnection => ConnectionCrypto.HighlightNonPqc;

	/// <summary>Compact status-bar badge label summarizing PQC vs non-PQC posture.</summary>
	public string ConnectionCryptoSummary => ConnectionCrypto.ShortBadgeText;

	/// <summary>Multi-line breakdown of exact negotiated TLS, certificate, and SSH algorithms.</summary>
	public string ConnectionCryptoDetails => ConnectionCrypto.FormatDetailedReport();

	public void RefreshConnectionCrypto() => RefreshConnectionCrypto(showBanner: true);

	private void RefreshConnectionCrypto(bool showBanner)
	{
		if (_disposed)
		{
			return;
		}

		if (_serverHandle is IServerCryptoInfo cryptoInfo)
		{
			var grpcClient = _fileProvider as FileGrpcClient;
			ConnectionCrypto = cryptoInfo.GetCryptoSnapshot(
				grpcClient?.NegotiatedTlsProtocol,
				grpcClient?.NegotiatedTlsCipherSuite);
		}
		else
		{
			ConnectionCrypto = ConnectionCryptoSnapshot.Unknown;
		}

		if (showBanner)
		{
			MaybeShowNonPqcCryptoBanner();
		}
	}

	/// <summary>Opens the buried Connection Security Details modal showing exact negotiated SSH &amp; mTLS methods.</summary>
	public async Task ShowConnectionSecurityAsync()
	{
		if (_disposed)
		{
			return;
		}

		try
		{
			await _dialogService.ShowDialogAsync(this, new ConnectionSecurityDialogViewModel(ConnectionCrypto));
		}
		catch (Exception ex)
		{
			Logger.Error($"Could not show connection security dialog: {ex.Message}");
		}
	}

	private void MaybeShowNonPqcCryptoBanner()
	{
		if (_disposed || IsLoading || !ConnectionCrypto.HighlightNonPqc)
		{
			return;
		}

		if (ConnectionBanner.IsReconnecting || ConnectionBanner.IsDisconnected || ConnectionBanner.IsReconnected)
		{
			return;
		}

		var noticeKey = $"{ConnectionCrypto.Severity}|{ConnectionCrypto.ShortBadgeText}|{string.Join(';', ConnectionCrypto.NonPqcReasons)}";
		if (string.Equals(_lastCryptoNoticeKey, noticeKey, StringComparison.Ordinal))
		{
			return;
		}

		_lastCryptoNoticeKey = noticeKey;
		CancelCryptoBannerAutoDismiss();

		var subtitle = ConnectionCrypto.NonPqcReasons.Count > 0
			? ConnectionCrypto.NonPqcReasons[0]
			: ConnectionCrypto.FormatInlineTransportSummary();

		if (ConnectionCrypto.Severity == ConnectionCryptoSeverity.P256Danger)
		{
			ConnectionBanner.SetCryptoDanger(
				"Connection uses NIST P-256 (weakened curve)",
				subtitle,
				ConnectionCrypto.FormatDetailedReport());
			return;
		}

		ConnectionBanner.SetCryptoWarning(
			"Connection is encrypted without full post-quantum crypto",
			subtitle,
			ConnectionCrypto.FormatDetailedReport());

		ScheduleCryptoBannerAutoDismiss(noticeKey);
	}

	private void ScheduleCryptoBannerAutoDismiss(string noticeKey)
	{
		var delay = NonPqcBannerAutoDismissDelay;
		if (delay <= TimeSpan.Zero)
		{
			return;
		}

		var cts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
		var old = Interlocked.Exchange(ref _cryptoBannerDismissCts, cts);
		old?.Cancel();
		old?.Dispose();

		_ = Task.Run(async () =>
		{
			try
			{
				await Task.Delay(delay, cts.Token).ConfigureAwait(false);
				if (cts.Token.IsCancellationRequested || _disposed)
				{
					return;
				}

				void DismissIfStillCurrent()
				{
					if (!_disposed
						&& !cts.Token.IsCancellationRequested
						&& ConnectionBanner.IsCryptoWarning
						&& string.Equals(_lastCryptoNoticeKey, noticeKey, StringComparison.Ordinal))
					{
						ConnectionBanner.Hide();
					}
				}

				if (Application.Current is not null)
				{
					Dispatcher.UIThread.Post(DismissIfStillCurrent);
				}
				else
				{
					DismissIfStillCurrent();
				}
			}
			catch (OperationCanceledException)
			{
			}
		}, CancellationToken.None);
	}

	private void CancelCryptoBannerAutoDismiss()
	{
		var old = Interlocked.Exchange(ref _cryptoBannerDismissCts, null);
		if (old is null)
		{
			return;
		}

		try { old.Cancel(); } catch { }
		old.Dispose();
	}

	private void SubscribeCryptoUpdates(IFileProvider fileProvider)
	{
		if (fileProvider is FileGrpcClient grpcClient)
		{
			grpcClient.NegotiatedTlsUpdated += OnNegotiatedTlsUpdated;
		}
	}

	private void UnsubscribeCryptoUpdates(IFileProvider fileProvider)
	{
		if (fileProvider is FileGrpcClient grpcClient)
		{
			grpcClient.NegotiatedTlsUpdated -= OnNegotiatedTlsUpdated;
		}
	}

	private void OnNegotiatedTlsUpdated(object? sender, EventArgs e)
	{
		if (_disposed)
		{
			return;
		}

		if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
		{
			RefreshConnectionCrypto();
		}
		else
		{
			Dispatcher.UIThread.Post(RefreshConnectionCrypto);
		}
	}

	/// <summary>Inline banner docked above both panes showing reconnect status.</summary>
	public ConnectionBannerViewModel ConnectionBanner { get; }

	/// <summary>True while automatic remote reconnection is in flight.</summary>
	public bool IsReconnecting => Volatile.Read(ref _isReconnecting) != 0 || ConnectionBanner.IsReconnecting;

	/// <summary>True after the backing server stopped unexpectedly without automatic reconnection.</summary>
	public bool IsServerDisconnected
	{
		get;
		private set => this.RaiseAndSetIfChanged(ref field, value);
	}

	/// <summary>True when Slow Link mode is enabled in settings.</summary>
	public bool IsSlowLinkMode
	{
		get;
		private set => this.RaiseAndSetIfChanged(ref field, value);
	}

	/// <summary>Bottom status bar view model tracking connection, selection, filter, transfers, and volume space.</summary>
	public StatusBarViewModel StatusBar { get; }

	/// <summary>UTC timestamp when the current connection became ready.</summary>
	public DateTimeOffset? ConnectedSinceUtc { get; private set; }

	/// <summary>UTC timestamp of the most recent successful remote heartbeat.</summary>
	public DateTimeOffset? LastHeartbeatUtc { get; private set; }

	/// <summary>Measured round-trip latency of the most recent successful remote heartbeat.</summary>
	public TimeSpan? LastHeartbeatLatency { get; private set; }

	/// <summary>Consecutive missed remote heartbeats since the last successful probe.</summary>
	public int MissedHeartbeatCount { get; private set; }

	/// <summary>Configured remote heartbeat polling interval, if remote monitoring is active.</summary>
	public TimeSpan? HeartbeatInterval { get; private set; }

	/// <summary>Configured missed-heartbeat threshold before triggering automatic reconnect.</summary>
	public int MissedHeartbeatsBeforeReconnect { get; private set; }

	/// <summary>Raised when connection uptime or heartbeat health telemetry changes.</summary>
	public event EventHandler? HeartbeatTelemetryChanged;

	internal void RecordHeartbeatTelemetry(
		DateTimeOffset? connectedSinceUtc,
		DateTimeOffset? lastHeartbeatUtc,
		TimeSpan? latency,
		int missedCount,
		TimeSpan? interval,
		int missedThreshold)
	{
		ConnectedSinceUtc = connectedSinceUtc;
		LastHeartbeatUtc = lastHeartbeatUtc;
		LastHeartbeatLatency = latency;
		MissedHeartbeatCount = missedCount;
		HeartbeatInterval = interval;
		MissedHeartbeatsBeforeReconnect = missedThreshold;
		HeartbeatTelemetryChanged?.Invoke(this, EventArgs.Empty);
	}

	/// <summary>Currently active file view theme across both panes.</summary>
	public FileViewTheme CurrentTheme { get; private set; } = FileViewTheme.Default;

	/// <summary>Raised whenever the active theme changes (including live preview).</summary>
	public event EventHandler<FileViewTheme>? ThemeChanged;

	/// <summary>
	/// Every command the app knows about, defined once. The bottom strip, the window key bindings
	/// and the palette all bind to these descriptors; adding a command is one registration here.
	/// </summary>
	public CommandRegistry Commands { get; }

	/// <summary>The Ctrl+Shift+P (Cmd+Shift+P on macOS) command palette.</summary>
	public CommandPaletteViewModel Palette { get; }

	/// <summary>Per-server folder bookmarks and the Ctrl+D hotlist overlay.</summary>
	public BookmarksViewModel Bookmarks { get; }

	/// <summary>Server-side drive and volume picker overlay (Alt+F1 / Alt+F2).</summary>
	public DrivePickerViewModel DrivePicker { get; }

	/// <summary>Resizable centered Jump to Anywhere overlay (Ctrl/Cmd+P).</summary>
	public JumpToAnywhereViewModel JumpToAnywhere { get; }

	private readonly string? _thumbnailCacheRoot;

	/// <summary>Headless sandboxed preview controller shared between F3 PreviewWindow and Ctrl+Q Quick View.</summary>
	public PreviewController Preview { get; }

	/// <summary>Client-side L1 decoded bitmap LRU cache for folder thumbnails.</summary>
	public BitmapL1Cache ThumbnailL1Cache { get; }

	/// <summary>Client-side per-server L2 WebP thumbnail cache, or null in design-time mode.</summary>
	public ThumbnailCache? ThumbnailCache { get; }

	/// <summary>Reusable multi-worker thumbnail generator pipeline, or null in design-time mode.</summary>
	public ThumbnailPipeline? Thumbnails { get; }

	private PreviewController CreatePreviewController(SettingsService? settingsService, ISandboxLauncher? sandboxLauncher) =>
		new(
			() => _fileProvider,
			() => ActivePane,
			() => Left,
			() => Right,
			() => CanOpenFilesLocally,
			ShellFileOpener,
			settingsService,
			sandboxLauncher,
			resolveSpec: null,
			showFailureDialog: (title, summary, detail, errorClass, canRetry) =>
				ShowFailureAsync(title, summary, detail, errorClass, canRetry));

	private void WireOverlayMutualExclusion()
	{
		Bookmarks.BeforeOpen += (_, _) =>
		{
			CancelPathEditing();
			Palette.Close();
			DrivePicker.Close();
			JumpToAnywhere.Close();
		};
		DrivePicker.BeforeOpen += (_, _) =>
		{
			CancelPathEditing();
			Palette.Close();
			Bookmarks.Close();
			JumpToAnywhere.Close();
		};
		JumpToAnywhere.BeforeOpen += (_, _) =>
		{
			CancelPathEditing();
			Palette.Close();
			Bookmarks.Close();
			DrivePicker.Close();
		};
	}

	private void OnDrivesLoaded(IReadOnlyList<DriveVolume> drives)
	{
		Left.UpdateKnownDrives(drives);
		Right.UpdateKnownDrives(drives);
	}

	internal Task OpenDrivePickerForPane(PaneViewModel pane)
	{
		CancelPathEditing();
		var label = ReferenceEquals(pane, Left) ? "Left" : "Right";
		return DrivePicker.OpenAsync(pane, label);
	}

	/// <summary>The file list theme the two panes paint with, and how it is chosen and saved.</summary>
	public ThemeManager Themes { get; }

	private ThemeManager CreateThemes(SettingsService? settingsService, ThemeCatalog? themeCatalog)
	{
		var themes = new ThemeManager(
			themeCatalog ?? new ThemeCatalog(),
			settingsService,
			theme =>
			{
				CurrentTheme = theme;
				Left.Theme = theme;
				Right.Theme = theme;
				ThemeChanged?.Invoke(this, theme);
				RefreshCommandStates();
			});
		themes.ApplySavedTheme();
		return themes;
	}

	/// <summary>
	/// Registers every command, then binds the ones that already have a gesture or a button.
	/// </summary>
	private void CreateCommands()
	{
		CommandDescriptor RegisterPaneCommand(
			string id,
			string title,
			string category,
			string gesture,
			Action execute,
			Func<bool>? canExecute = null) =>
			Commands.Register(new CommandDescriptor(
				id,
				title,
				category,
				gesture,
				() =>
				{
					if (!IsEditingPaneText)
					{
						execute();
					}
				},
				() => !IsEditingPaneText && (canExecute?.Invoke() ?? true)));

		var copy = RegisterPaneCommand(
			CommandIds.CopyFiles, "Copy files", "File", "F5", CopyFiles,
			() => !ActivePane.IsComputerRoot
				&& !GetOppositePane(ActivePane).IsComputerRoot
				&& !GetOppositePane(ActivePane).IsInlineSearchMode);
		var move = RegisterPaneCommand(
			CommandIds.MoveFiles, "Move files", "File", "F6", MoveFiles,
			() => !ActivePane.IsComputerRoot
				&& !GetOppositePane(ActivePane).IsComputerRoot
				&& !GetOppositePane(ActivePane).IsInlineSearchMode);
		var settings = Commands.Register(new CommandDescriptor(
			CommandIds.OpenSettings, "Open settings", "Application", "F9 / Ctrl+OemComma", () => _ = OpenSettings()));
		var connectionSecurity = Commands.Register(new CommandDescriptor(
			CommandIds.ShowConnectionSecurity, "Show connection security details", "Application", string.Empty, () => _ = ShowConnectionSecurityAsync()));
		var palette = Commands.Register(new CommandDescriptor(
			CommandIds.ShowCommandPalette, "Show command palette", "Application", CommandGestures.Palette, OpenCommandPalette));
		var exit = Commands.Register(new CommandDescriptor(
			CommandIds.ExitApplication, "Exit", "Application", "Alt+F4", ExitApplication));
		var newTab = RegisterPaneCommand(
			CommandIds.NewTab, "New tab", "Tabs", CommandGestures.NewTab, () => ActivePane.OpenNewTab());
		var closeTab = RegisterPaneCommand(
			CommandIds.CloseTab, "Close tab", "Tabs", CommandGestures.CloseTab, () => ActivePane.CloseActiveTab(),
			() => ActivePane.CanCloseActiveTab);
		var nextTab = RegisterPaneCommand(
			CommandIds.NextTab, "Next tab", "Tabs", CommandGestures.NextTab, () => ActivePane.SelectNextTab(),
			() => ActivePane.Tabs.Count > 1);
		var previousTab = RegisterPaneCommand(
			CommandIds.PreviousTab, "Previous tab", "Tabs", CommandGestures.PreviousTab, () => ActivePane.SelectPreviousTab(),
			() => ActivePane.Tabs.Count > 1);
		var moveTabLeft = RegisterPaneCommand(
			CommandIds.MoveTabLeft, "Move tab left", "Tabs", CommandGestures.MoveTabLeft, () => ActivePane.MoveActiveTabLeft(),
			() => ActivePane.CanMoveActiveTabLeft);
		var moveTabRight = RegisterPaneCommand(
			CommandIds.MoveTabRight, "Move tab right", "Tabs", CommandGestures.MoveTabRight, () => ActivePane.MoveActiveTabRight(),
			() => ActivePane.CanMoveActiveTabRight);
		var togglePinTab = RegisterPaneCommand(
			CommandIds.TogglePinTab, "Toggle pin tab", "Tabs", string.Empty, () => ActivePane.TogglePinTab());
		var reopenClosedTab = RegisterPaneCommand(
			CommandIds.ReopenClosedTab, "Reopen closed tab", "Tabs", CommandGestures.ReopenClosedTab,
			() => ActivePane.ReopenClosedTab(), () => ActivePane.CanReopenClosedTab);
		var swapPanes = RegisterPaneCommand(
			CommandIds.SwapPanes, "Swap panes", "Navigation", CommandGestures.SwapPanes,
			() => SwapPanes(), () => CanSwapPanes);
		var openFolderInOppositePane = RegisterPaneCommand(
			CommandIds.OpenFolderInOppositePane, "Open active folder in opposite pane", "Navigation", CommandGestures.OpenFolderInOppositePane,
			() => _ = OpenFolderInOppositePaneAsync(), () => CanOpenFolderInOppositePane);
		var navigateBack = RegisterPaneCommand(
			CommandIds.NavigateBack, "Back", "Navigation", CommandGestures.NavigateBack, () => ActivePane.GoBack(),
			() => ActivePane.CanGoBack);
		var navigateForward = RegisterPaneCommand(
			CommandIds.NavigateForward, "Forward", "Navigation", CommandGestures.NavigateForward, () => ActivePane.GoForward(),
			() => ActivePane.CanGoForward);
		var refresh = RegisterPaneCommand(
			CommandIds.Refresh, "Refresh", "Navigation", CommandGestures.Refresh, () => ActivePane.Refresh());
		var showHistory = RegisterPaneCommand(
			CommandIds.ShowHistory, "Show folder history", "Navigation", CommandGestures.History,
			() =>
			{
				CloseAllOverlays();
				ActivePane.RequestOpenHistory();
			},
			() => ActivePane.HasHistory);
		var editPath = Commands.Register(new CommandDescriptor(
			CommandIds.EditPath, "Edit path", "Navigation", CommandGestures.EditPath,
			() =>
			{
				CloseAllOverlays();
				ActivePane.BeginEditPath();
			}));
		var showBookmarks = Commands.Register(new CommandDescriptor(
			CommandIds.ShowBookmarks, "Show bookmarks", "Navigation", CommandGestures.ShowBookmarks,
			() =>
			{
				CancelPathEditing();
				Bookmarks.Open(ActivePane);
			}));
		var toggleBookmark = RegisterPaneCommand(
			CommandIds.ToggleBookmark, "Toggle bookmark for current folder", "Navigation", CommandGestures.ToggleBookmark,
			() => ActivePane.ToggleBookmark(), () => !string.IsNullOrWhiteSpace(ActivePane.CurrentPath));
		var showLeftDrivePicker = Commands.Register(new CommandDescriptor(
			CommandIds.ShowLeftDrivePicker, "Select drive for left pane", "Navigation", CommandGestures.LeftDrivePicker,
			() => _ = OpenDrivePickerForPane(Left)));
		var showRightDrivePicker = Commands.Register(new CommandDescriptor(
			CommandIds.ShowRightDrivePicker, "Select drive for right pane", "Navigation", CommandGestures.RightDrivePicker,
			() => _ = OpenDrivePickerForPane(Right)));
		var showDrivePicker = Commands.Register(new CommandDescriptor(
			CommandIds.ShowDrivePicker, "Select drive for active pane", "Navigation", string.Empty,
			() => _ = OpenDrivePickerForPane(ActivePane)));
		var jumpToAnywhere = Commands.Register(new CommandDescriptor(
			CommandIds.JumpToAnywhere, "Jump to anywhere", "Search", CommandGestures.JumpToAnywhere,
			() => _ = OpenJumpToAnywhereAsync().ContinueWith(
				t => Console.Error.WriteLine($"Jump to Anywhere open failed: {t.Exception?.GetBaseException().Message}"),
				TaskContinuationOptions.OnlyOnFaulted)));
		var findFiles = Commands.Register(new CommandDescriptor(
			CommandIds.FindFiles, "Find files in pane", "Search", $"{CommandGestures.FindFiles} / Alt+F7",
			() =>
			{
				if (!HasOpenOverlay)
				{
					ActivePane.OpenOrFocusInlineSearch(seedContentPrefix: false);
				}
			}));
		var fullTextSearch = Commands.Register(new CommandDescriptor(
			CommandIds.FullTextSearch, "Full-text search in pane", "Search", CommandGestures.FullTextSearch,
			() =>
			{
				if (!HasOpenOverlay)
				{
					ActivePane.OpenOrFocusInlineSearch(seedContentPrefix: true);
				}
			}));

		var openFile = RegisterPaneCommand(
			CommandIds.OpenFile, "Open", "File", "Enter", () => ActivePane.HandleEnter(),
			() => ActivePane.HasActivatableItem);
		var viewFile = RegisterPaneCommand(
			CommandIds.ViewFile, "View file", "File", "F3", () => Preview.ToggleFloatingPreview());
		var toggleQuickView = RegisterPaneCommand(
			CommandIds.ToggleQuickView, "Toggle Quick View", "File", CommandGestures.ToggleQuickView, () => Preview.ToggleQuickView());
		var renameFile = RegisterPaneCommand(
			CommandIds.RenameFile, "Rename", "File", CommandGestures.Rename, RenameActiveItem,
			() => !ActivePane.IsComputerRoot);
		var newFolder = RegisterPaneCommand(
			CommandIds.NewFolder, "New folder", "File", "F7", CreateNewFolder,
			() => !ActivePane.IsComputerRoot && !ActivePane.IsInlineSearchMode);
		var deleteFiles = RegisterPaneCommand(
			CommandIds.DeleteFiles, "Delete", "File", CommandGestures.Delete, DeleteActiveItems,
			() => !ActivePane.IsComputerRoot);
		var permanentDeleteFiles = RegisterPaneCommand(
			CommandIds.PermanentDeleteFiles, "Delete permanently", "File", CommandGestures.PermanentDelete, PermanentDeleteActiveItems,
			() => !ActivePane.IsComputerRoot);
		var clipboardCopy = RegisterPaneCommand(
			CommandIds.ClipboardCopy, "Copy to clipboard", "File", CommandGestures.ClipboardCopy,
			() => _ = ActivePane.CopyPickedToClipboardAsync(TransferKind.Copy),
			() => !ActivePane.IsComputerRoot);
		var clipboardCut = RegisterPaneCommand(
			CommandIds.ClipboardCut, "Cut to clipboard", "File", CommandGestures.ClipboardCut,
			() => _ = ActivePane.CopyPickedToClipboardAsync(TransferKind.Move),
			() => !ActivePane.IsComputerRoot);
		var clipboardPaste = RegisterPaneCommand(
			CommandIds.ClipboardPaste, "Paste from clipboard", "File", CommandGestures.ClipboardPaste,
			() => _ = ActivePane.PasteFromClipboardAsync(forceMove: false),
			() => !ActivePane.IsComputerRoot && !ActivePane.IsInlineSearchMode);
		var clipboardPasteMove = RegisterPaneCommand(
			CommandIds.ClipboardPasteMove, "Move items from clipboard", "File", CommandGestures.ClipboardPasteMove,
			() => _ = ActivePane.PasteFromClipboardAsync(forceMove: true),
			() => !ActivePane.IsComputerRoot && !ActivePane.IsInlineSearchMode);
		var copyPaths = RegisterPaneCommand(
			CommandIds.CopyPaths, "Copy path(s)", "File", CommandGestures.CopyPaths,
			() => _ = ActivePane.CopyPickedPathsAsync());

		var selectAll = RegisterPaneCommand(
			CommandIds.SelectAll, "Select all", "Selection", CommandGestures.SelectAll,
			() => ActivePane.SelectAll());
		var deselectAll = RegisterPaneCommand(
			CommandIds.DeselectAll, "Deselect all", "Selection", CommandGestures.DeselectAll,
			() => ActivePane.DeselectAll());
		var invertSelection = RegisterPaneCommand(
			CommandIds.InvertSelection, "Invert selection", "Selection", CommandGestures.InvertSelection,
			() => ActivePane.InvertSelection());
		var selectByPattern = RegisterPaneCommand(
			CommandIds.SelectByPattern, "Select by pattern...", "Selection", CommandGestures.SelectByPattern,
			() => _ = ActivePane.PromptSelectByPatternAsync());
		var deselectByPattern = RegisterPaneCommand(
			CommandIds.DeselectByPattern, "Deselect by pattern...", "Selection", CommandGestures.DeselectByPattern,
			() => _ = ActivePane.PromptDeselectByPatternAsync());
		var selectSameExtension = RegisterPaneCommand(
			CommandIds.SelectSameExtension, "Select same extension", "Selection", CommandGestures.SelectSameExtension,
			() => ActivePane.SelectSameExtension());
		var toggleSelectionAndAdvance = RegisterPaneCommand(
			CommandIds.ToggleSelectionAndAdvance, "Toggle selection and advance", "Selection", CommandGestures.ToggleSelectionAndAdvance,
			() => ActivePane.ToggleSelectionAndAdvance());

		var viewDetails = RegisterPaneCommand(
			CommandIds.ViewDetails, "Details list view", "View", CommandGestures.ViewDetails,
			() => ActivePane.SetViewMode(PaneViewMode.Details));
		var viewThumbnails = RegisterPaneCommand(
			CommandIds.ViewThumbnails, "Thumbnail grid view (names below)", "View", CommandGestures.ViewThumbnails,
			() => ActivePane.SetViewMode(PaneViewMode.Thumbnails),
			() => !ActivePane.IsInlineSearchMode);
		var viewThumbnailsOverlay = RegisterPaneCommand(
			CommandIds.ViewThumbnailsOverlay, "Thumbnail grid view (names overlay)", "View", CommandGestures.ViewThumbnailsOverlay,
			() => ActivePane.SetViewMode(PaneViewMode.ThumbnailsOverlay),
			() => !ActivePane.IsInlineSearchMode);
		RegisterPaneCommand(
			CommandIds.ToggleViewMode, "Toggle Details / Thumbnail grid view", "View", string.Empty,
			() => ActivePane.ToggleViewMode(),
			() => !ActivePane.IsInlineSearchMode);
		RegisterPaneCommand(
			CommandIds.ToggleThumbnailOverlay, "Toggle thumbnail name overlay", "View", string.Empty,
			() => ActivePane.ToggleThumbnailOverlay(), () => ActivePane.IsThumbnailView);
		RegisterPaneCommand(
			CommandIds.ThumbnailZoomIn, "Increase thumbnail size", "View", string.Empty,
			() => ActivePane.StepThumbnailSize(1), () => ActivePane.IsThumbnailView);
		RegisterPaneCommand(
			CommandIds.ThumbnailZoomOut, "Decrease thumbnail size", "View", string.Empty,
			() => ActivePane.StepThumbnailSize(-1), () => ActivePane.IsThumbnailView);

		var editFile = RegisterPaneCommand(
			CommandIds.EditFile, "Edit file", "File", "F4",
			() =>
			{
				if (HasOpenOverlay)
				{
					return;
				}
				_ = ActivePane.EditActiveFileAsync();
			},
			() => CanOpenFilesLocally && !ActivePane.IsComputerRoot);
		var newFileAndEdit = RegisterPaneCommand(
			CommandIds.NewFileAndEdit, "New file & edit", "File", "Shift+F4",
			() =>
			{
				if (HasOpenOverlay)
				{
					return;
				}
				_ = ActivePane.PromptNewFileAndEditAsync();
			},
			() => CanOpenFilesLocally && !ActivePane.IsComputerRoot && !ActivePane.IsInlineSearchMode);
		var toggleMenuBar = Commands.Register(new CommandDescriptor(
			CommandIds.ToggleMenuBar, "Toggle menu bar", "View", CommandGestures.ToggleMenuBar,
			ToggleMenuBar, () => IsCompactMenuBarSupported));
		var duplicateTab = RegisterPaneCommand(
			CommandIds.DuplicateTab, "Duplicate tab", "Tabs", string.Empty,
			() => ActivePane.DuplicateTab());
		var closeOtherTabs = RegisterPaneCommand(
			CommandIds.CloseOtherTabs, "Close other tabs", "Tabs", string.Empty,
			() => ActivePane.CloseOtherTabs(), () => ActivePane.CanCloseOtherTabs(ActivePane.ActiveTab));
		var closeTabsToRight = RegisterPaneCommand(
			CommandIds.CloseTabsToRight, "Close tabs to right", "Tabs", string.Empty,
			() => ActivePane.CloseTabsToRight(), () => ActivePane.CanCloseTabsToRight(ActivePane.ActiveTab));
		var openWith = RegisterPaneCommand(
			CommandIds.OpenWith, "Open with...", "File", string.Empty,
			() => _ = ActivePane.OpenWithActiveFileAsync(),
			() => CanOpenFilesLocally && !ActivePane.IsComputerRoot && ActivePane.HasSingleFileSelected);
		var showProperties = RegisterPaneCommand(
			CommandIds.ShowProperties, "Properties", "File", string.Empty,
			() => _ = ActivePane.ShowPropertiesAsync(),
			() => ActivePane.HasActionableItem);
		var openTerminalHere = Commands.Register(new CommandDescriptor(
			CommandIds.OpenTerminalHere, "Open terminal here", "Commands", string.Empty,
			() => _ = ActivePane.OpenTerminalHereAsync(),
			() => CanOpenFilesLocally && !string.IsNullOrWhiteSpace(ActivePane.CurrentPath) && !FileSystemPath.IsComputerRoot(ActivePane.CurrentPath)));
		var showKeyboardShortcuts = Commands.Register(new CommandDescriptor(
			CommandIds.ShowKeyboardShortcuts, "Keyboard shortcuts", "Help", string.Empty,
			() => _ = ShowKeyboardShortcutsAsync()));
		var showAbout = Commands.Register(new CommandDescriptor(
			CommandIds.ShowAbout, "About CrabCommander", "Help", string.Empty,
			() => _ = ShowAboutAsync()));
		var revealInFolder = RegisterPaneCommand(
			CommandIds.RevealInFolder, "Reveal in folder", "Search", CommandGestures.RevealInFolder,
			() => _ = ActivePane.RevealInFolder(ActivePane.CursorItem),
			() => ActivePane.IsInlineSearchMode && ActivePane.HasActivatableItem);
		var revealInOppositePane = RegisterPaneCommand(
			CommandIds.RevealInOppositePane, "Reveal in opposite pane", "Search", CommandGestures.RevealInOppositePane,
			() => _ = ActivePane.RevealInOppositePane(ActivePane.CursorItem),
			() => ActivePane.IsInlineSearchMode && ActivePane.HasActivatableItem);
		var bookmarkSearch = RegisterPaneCommand(
			CommandIds.BookmarkSearch, "Bookmark current search", "Search", string.Empty,
			() => ActivePane.ToggleBookmark(),
			() => ActivePane.IsInlineSearchMode && ActivePane.SearchContext.ActiveSpec is not null);

		RevealInFolderCommand = revealInFolder.Command;
		RevealInOppositePaneCommand = revealInOppositePane.Command;
		BookmarkSearchCommand = bookmarkSearch.Command;

		ToggleMenuBarCommand = toggleMenuBar.Command;
		DuplicateTabCommand = duplicateTab.Command;
		CloseOtherTabsCommand = closeOtherTabs.Command;
		CloseTabsToRightCommand = closeTabsToRight.Command;
		OpenWithCommand = openWith.Command;
		ShowPropertiesCommand = showProperties.Command;
		OpenTerminalHereCommand = openTerminalHere.Command;
		ShowKeyboardShortcutsCommand = showKeyboardShortcuts.Command;
		ShowAboutCommand = showAbout.Command;

		CopyFilesCommand = copy.Command;
		MoveFilesCommand = move.Command;
		OpenSettingsCommand = settings.Command;
		ShowConnectionSecurityCommand = connectionSecurity.Command;
		ShowCommandPaletteCommand = palette.Command;
		ExitCommand = exit.Command;
		NewTabCommand = newTab.Command;
		CloseTabCommand = closeTab.Command;
		NextTabCommand = nextTab.Command;
		PreviousTabCommand = previousTab.Command;
		MoveTabLeftCommand = moveTabLeft.Command;
		MoveTabRightCommand = moveTabRight.Command;
		TogglePinTabCommand = togglePinTab.Command;
		ReopenClosedTabCommand = reopenClosedTab.Command;
		SwapPanesCommand = swapPanes.Command;
		OpenFolderInOppositePaneCommand = openFolderInOppositePane.Command;
		NavigateBackCommand = navigateBack.Command;
		NavigateForwardCommand = navigateForward.Command;
		RefreshCommand = refresh.Command;
		ShowHistoryCommand = showHistory.Command;
		EditPathCommand = editPath.Command;
		ShowBookmarksCommand = showBookmarks.Command;
		ToggleBookmarkCommand = toggleBookmark.Command;
		ShowLeftDrivePickerCommand = showLeftDrivePicker.Command;
		ShowRightDrivePickerCommand = showRightDrivePicker.Command;
		ShowDrivePickerCommand = showDrivePicker.Command;
		ShowJumpToAnywhereCommand = jumpToAnywhere.Command;
		FindFilesCommand = findFiles.Command;
		FullTextSearchCommand = fullTextSearch.Command;
		OpenFileCommand = openFile.Command;
		ViewFileCommand = viewFile.Command;
		ShowFloatingPreviewCommand = new ActionCommand<object>(_ => Preview.ShowFloatingPreview());
		ToggleQuickViewCommand = toggleQuickView.Command;
		EditFileCommand = editFile.Command;
		NewFileAndEditCommand = newFileAndEdit.Command;
		RenameFileCommand = renameFile.Command;
		NewFolderCommand = newFolder.Command;
		DeleteFilesCommand = deleteFiles.Command;
		PermanentDeleteFilesCommand = permanentDeleteFiles.Command;
		ClipboardCopyCommand = clipboardCopy.Command;
		ClipboardCutCommand = clipboardCut.Command;
		ClipboardPasteCommand = clipboardPaste.Command;
		ClipboardPasteMoveCommand = clipboardPasteMove.Command;
		CopyPathsCommand = copyPaths.Command;
		SelectAllCommand = selectAll.Command;
		DeselectAllCommand = deselectAll.Command;
		InvertSelectionCommand = invertSelection.Command;
		SelectByPatternCommand = selectByPattern.Command;
		DeselectByPatternCommand = deselectByPattern.Command;
		SelectSameExtensionCommand = selectSameExtension.Command;
		ToggleSelectionAndAdvanceCommand = toggleSelectionAndAdvance.Command;
		ViewDetailsCommand = viewDetails.Command;
		ViewThumbnailsCommand = viewThumbnails.Command;
		ViewThumbnailsOverlayCommand = viewThumbnailsOverlay.Command;
	}

	public bool IsLoading
	{
		get;
		private set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public PaneViewModel Left { get; }

	public PaneViewModel Right { get; }

	/// <summary>F5 on the focused pane: copy the picked items into the other pane.</summary>
	public ICommand CopyFilesCommand { get; private set; } = null!;

	/// <summary>F6 on the focused pane: move the picked items into the other pane.</summary>
	public ICommand MoveFilesCommand { get; private set; } = null!;

	/// <summary>F9 (or Ctrl+,): open the settings dialog.</summary>
	public ICommand OpenSettingsCommand { get; private set; } = null!;

	/// <summary>Opens the buried Connection Security Details modal (wired to the status-bar icon and command palette).</summary>
	public ICommand ShowConnectionSecurityCommand { get; private set; } = null!;

	/// <summary>Ctrl+Shift+P (Cmd+Shift+P on macOS): open the command palette.</summary>
	public ICommand ShowCommandPaletteCommand { get; private set; } = null!;

	/// <summary>Alt+F4 or the Exit button: close the main window and shut down.</summary>
	public ICommand ExitCommand { get; private set; } = null!;

	/// <summary>Raised when <see cref="ExitApplication"/> asks the hosting window to close.</summary>
	public event EventHandler? ExitRequested;

	public ICommand NewTabCommand { get; private set; } = null!;

	public ICommand CloseTabCommand { get; private set; } = null!;

	public ICommand NextTabCommand { get; private set; } = null!;

	public ICommand PreviousTabCommand { get; private set; } = null!;

	public ICommand MoveTabLeftCommand { get; private set; } = null!;

	public ICommand MoveTabRightCommand { get; private set; } = null!;

	public ICommand TogglePinTabCommand { get; private set; } = null!;

	public ICommand ReopenClosedTabCommand { get; private set; } = null!;

	public ICommand SwapPanesCommand { get; private set; } = null!;

	public ICommand OpenFolderInOppositePaneCommand { get; private set; } = null!;

	public ICommand NavigateBackCommand { get; private set; } = null!;

	public ICommand NavigateForwardCommand { get; private set; } = null!;

	public ICommand RefreshCommand { get; private set; } = null!;

	public ICommand ShowHistoryCommand { get; private set; } = null!;

	public ICommand EditPathCommand { get; private set; } = null!;

	public ICommand ShowBookmarksCommand { get; private set; } = null!;

	public ICommand ToggleBookmarkCommand { get; private set; } = null!;

	public ICommand ShowLeftDrivePickerCommand { get; private set; } = null!;

	public ICommand ShowRightDrivePickerCommand { get; private set; } = null!;

	public ICommand ShowDrivePickerCommand { get; private set; } = null!;

	public ICommand ShowJumpToAnywhereCommand { get; private set; } = null!;

	public ICommand FindFilesCommand { get; private set; } = null!;

	public ICommand FullTextSearchCommand { get; private set; } = null!;

	public ICommand OpenFileCommand { get; private set; } = null!;

	public ICommand ClipboardCopyCommand { get; private set; } = null!;

	public ICommand ClipboardCutCommand { get; private set; } = null!;

	public ICommand ClipboardPasteCommand { get; private set; } = null!;

	public ICommand ClipboardPasteMoveCommand { get; private set; } = null!;

	public ICommand CopyPathsCommand { get; private set; } = null!;

	public ICommand SelectAllCommand { get; private set; } = null!;

	public ICommand DeselectAllCommand { get; private set; } = null!;

	public ICommand InvertSelectionCommand { get; private set; } = null!;

	public ICommand SelectByPatternCommand { get; private set; } = null!;

	public ICommand DeselectByPatternCommand { get; private set; } = null!;

	public ICommand SelectSameExtensionCommand { get; private set; } = null!;

	public ICommand ToggleSelectionAndAdvanceCommand { get; private set; } = null!;

	public string LastSelectionPattern { get; private set; } = "*";

	public bool LastSelectionIncludeFolders { get; private set; } = true;

	public bool LastSelectionCaseSensitive { get; private set; }

	public IReadOnlyList<string> RecentSelectionPatterns => _recentSelectionPatterns;

	public void RecordSelectionPattern(string pattern, bool includeFolders, bool caseSensitive)
	{
		LastSelectionIncludeFolders = includeFolders;
		LastSelectionCaseSensitive = caseSensitive;

		var trimmed = pattern?.Trim();
		if (!WildcardMatcher.HasValidPattern(trimmed))
		{
			return;
		}

		LastSelectionPattern = trimmed!;
		for (var i = _recentSelectionPatterns.Count - 1; i >= 0; i--)
		{
			if (string.Equals(_recentSelectionPatterns[i], trimmed, StringComparison.OrdinalIgnoreCase))
			{
				_recentSelectionPatterns.RemoveAt(i);
			}
		}

		_recentSelectionPatterns.Insert(0, trimmed!);
		if (_recentSelectionPatterns.Count > MaxRecentSelectionPatterns)
		{
			_recentSelectionPatterns.RemoveRange(
				MaxRecentSelectionPatterns,
				_recentSelectionPatterns.Count - MaxRecentSelectionPatterns);
		}
	}

	public ICommand ViewDetailsCommand { get; private set; } = null!;

	public ICommand ViewThumbnailsCommand { get; private set; } = null!;

	public ICommand ViewThumbnailsOverlayCommand { get; private set; } = null!;

	private void OpenCommandPalette()
	{
		CancelPathEditing();
		Bookmarks.Close();
		DrivePicker.Close();
		JumpToAnywhere.Close();
		Palette.Open();
	}

	internal Task OpenJumpToAnywhereAsync()
	{
		CancelPathEditing();
		return JumpToAnywhere.OpenAsync(ActivePane);
	}

	private void CancelPathEditing()
	{
		Left.CancelEditPath(focusFileList: false);
		Right.CancelEditPath(focusFileList: false);
	}

	/// <summary>
	/// The gesture that opens the palette, for the window to bind in XAML. The modifier depends on the
	/// platform (see <see cref="CommandGestures.PaletteGesture"/>), which is why the XAML does not spell
	/// the gesture out as a string.
	/// </summary>
	public KeyGesture PaletteGesture => CommandGestures.PaletteGesture;

	public KeyGesture NewTabGesture => CommandGestures.NewTabGesture;

	public KeyGesture CloseTabGesture => CommandGestures.CloseTabGesture;

	public KeyGesture NextTabGesture => CommandGestures.NextTabGesture;

	public KeyGesture PreviousTabGesture => CommandGestures.PreviousTabGesture;

	public KeyGesture MoveTabLeftGesture => CommandGestures.MoveTabLeftGesture;

	public KeyGesture MoveTabRightGesture => CommandGestures.MoveTabRightGesture;

	public KeyGesture ReopenClosedTabGesture => CommandGestures.ReopenClosedTabGesture;

	public KeyGesture SwapPanesGesture => CommandGestures.SwapPanesGesture;

	public KeyGesture OpenFolderInOppositePaneGesture => CommandGestures.OpenFolderInOppositePaneGesture;

	public KeyGesture NavigateBackGesture => CommandGestures.NavigateBackGesture;

	public KeyGesture NavigateForwardGesture => CommandGestures.NavigateForwardGesture;

	public KeyGesture RefreshGesture => CommandGestures.RefreshGesture;

	public KeyGesture HistoryGesture => CommandGestures.HistoryGesture;

	public KeyGesture EditPathGesture => CommandGestures.EditPathGesture;

	public KeyGesture EditPathAlternateGesture => CommandGestures.EditPathAlternateGesture;

	public KeyGesture ShowBookmarksGesture => CommandGestures.ShowBookmarksGesture;

	public KeyGesture ToggleBookmarkGesture => CommandGestures.ToggleBookmarkGesture;

	public KeyGesture LeftDrivePickerGesture => CommandGestures.LeftDrivePickerGesture;

	public KeyGesture RightDrivePickerGesture => CommandGestures.RightDrivePickerGesture;

	public KeyGesture JumpToAnywhereGesture => CommandGestures.JumpToAnywhereGesture;

	public KeyGesture FindFilesGesture => CommandGestures.FindGesture;

	public KeyGesture FindFilesAlternateGesture => CommandGestures.FindFilesAlternateGesture;

	public KeyGesture FullTextSearchGesture => CommandGestures.FullTextSearchGesture;

	public KeyGesture ViewDetailsGesture => CommandGestures.ViewDetailsGesture;

	public KeyGesture ViewThumbnailsGesture => CommandGestures.ViewThumbnailsGesture;

	public KeyGesture ViewThumbnailsOverlayGesture => CommandGestures.ViewThumbnailsOverlayGesture;

	public PaneViewModel ActivePane => Left.HasFocus ? Left : Right.HasFocus ? Right : _lastFocusedPane;

	public bool LastFocusedPaneIsLeft => ReferenceEquals(_lastFocusedPane, Left);

	internal bool TabsInitialized => _tabsInitialized;

	internal IShellFileOpener ShellFileOpener { get; }

	internal IExternalEditorLauncher ExternalEditorLauncher { get; }

	internal string ConfiguredExternalEditor => _settingsService?.Current.ExternalEditorCommand ?? string.Empty;

	internal bool ConfiguredExternalEditorUseTerminal => _settingsService?.Current.ExternalEditorUseTerminal ?? false;

	internal bool HasOpenOverlay => Palette.IsOpen || Bookmarks.IsOpen || DrivePicker.IsOpen || JumpToAnywhere.IsOpen;

	private bool IsEditingPaneText =>
		Left.IsEditingPath || Right.IsEditingPath || (!HasOpenOverlay && (IsTextInputFocused?.Invoke() == true));

	internal IFileClipboardService ClipboardService { get; }

	internal IPlatformIntegrationService PlatformIntegration { get; }

	public event EventHandler? MenuStateChanged;

	public bool IsCompactMenuBarSupported { get; }

	public bool ShowMenuBar
	{
		get => _showMenuBar;
		set
		{
			if (_showMenuBar == value)
			{
				return;
			}

			this.RaiseAndSetIfChanged(ref _showMenuBar, value);
			this.RaisePropertyChanged(nameof(IsCompactMenuBarVisible));

			if (_settingsService is not null)
			{
				_settingsService.Current.ShowMenuBar = value;
				_settingsService.Save();
			}

			MenuStateChanged?.Invoke(this, EventArgs.Empty);
		}
	}

	public bool IsCompactMenuBarVisible => IsCompactMenuBarSupported && ShowMenuBar;

	public bool AutoRefreshLocalFolders
	{
		get => _autoRefreshLocalFolders;
		set
		{
			if (_autoRefreshLocalFolders == value)
			{
				return;
			}

			this.RaiseAndSetIfChanged(ref _autoRefreshLocalFolders, value);

			if (_settingsService is not null)
			{
				_settingsService.Current.AutoRefreshLocalFolders = value;
			}

			Left?.UpdateDirectoryWatcher();
			Right?.UpdateDirectoryWatcher();
		}
	}

	public void ToggleMenuBar()
	{
		if (!IsCompactMenuBarSupported)
		{
			return;
		}

		ShowMenuBar = !ShowMenuBar;
	}

	public ICommand ToggleMenuBarCommand { get; private set; } = null!;

	public KeyGesture ToggleMenuBarGesture => CommandGestures.ToggleMenuBarGesture;

	public ICommand DuplicateTabCommand { get; private set; } = null!;

	public ICommand CloseOtherTabsCommand { get; private set; } = null!;

	public ICommand CloseTabsToRightCommand { get; private set; } = null!;

	public ICommand OpenWithCommand { get; private set; } = null!;

	public ICommand ShowPropertiesCommand { get; private set; } = null!;

	public ICommand OpenTerminalHereCommand { get; private set; } = null!;

	public ICommand ShowKeyboardShortcutsCommand { get; private set; } = null!;

	public ICommand ShowAboutCommand { get; private set; } = null!;

	public ICommand RevealInFolderCommand { get; private set; } = null!;

	public KeyGesture RevealInFolderGesture => CommandGestures.RevealInFolderGesture;

	public ICommand RevealInOppositePaneCommand { get; private set; } = null!;

	public KeyGesture RevealInOppositePaneGesture => CommandGestures.RevealInOppositePaneGesture;

	public ICommand BookmarkSearchCommand { get; private set; } = null!;

	public string EditFileButtonToolTip => ActivePane.IsComputerRoot
		? $"Cannot edit items in {FileSystemPath.ComputerRootDisplayName}"
		: (!CanOpenFilesLocally ? "Editing requires a local connection" : "Edit file (F4)");

	public string CopyFilesButtonToolTip => ActivePane.IsComputerRoot
		? $"Cannot copy items from {FileSystemPath.ComputerRootDisplayName}"
		: GetOppositePane(ActivePane).IsComputerRoot
			? $"Cannot copy items into {FileSystemPath.ComputerRootDisplayName}"
			: GetOppositePane(ActivePane).IsInlineSearchMode
				? "Cannot copy items into search results"
				: "Copy to other pane (F5)";

	public string MoveFilesButtonToolTip => ActivePane.IsComputerRoot
		? $"Cannot move items from {FileSystemPath.ComputerRootDisplayName}"
		: GetOppositePane(ActivePane).IsComputerRoot
			? $"Cannot move items into {FileSystemPath.ComputerRootDisplayName}"
			: GetOppositePane(ActivePane).IsInlineSearchMode
				? "Cannot move items into search results"
				: "Move to other pane (F6)";

	public string NewFolderButtonToolTip => ActivePane.IsComputerRoot
		? $"Cannot create folders in {FileSystemPath.ComputerRootDisplayName}"
		: ActivePane.IsInlineSearchMode
			? "Cannot create folders inside search results"
			: "New folder (F7)";

	public string DeleteFilesButtonToolTip => ActivePane.IsComputerRoot
		? $"Cannot delete items in {FileSystemPath.ComputerRootDisplayName}"
		: "Delete (F8 / Delete)";

	private void OnPaneCommandStatePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
	{
		if (e.PropertyName is nameof(PaneViewModel.CurrentPath)
			or nameof(PaneViewModel.IsComputerRoot)
			or nameof(PaneViewModel.ListingMode)
			or nameof(PaneViewModel.IsInlineSearchMode)
			or nameof(PaneViewModel.IsEditingPath)
			or nameof(PaneViewModel.IsLoading)
			or nameof(PaneViewModel.IsTransferring)
			or nameof(PaneViewModel.ViewMode))
		{
			RefreshCommandStates();
		}
	}

	internal void RefreshCommandStates()
	{
		Commands?.RaiseAllCanExecuteChanged();
		this.RaisePropertyChanged(nameof(EditFileButtonToolTip));
		this.RaisePropertyChanged(nameof(CopyFilesButtonToolTip));
		this.RaisePropertyChanged(nameof(MoveFilesButtonToolTip));
		this.RaisePropertyChanged(nameof(NewFolderButtonToolTip));
		this.RaisePropertyChanged(nameof(DeleteFilesButtonToolTip));
		MenuStateChanged?.Invoke(this, EventArgs.Empty);
	}

	internal string ServerKey => _serverKey;

	internal Func<bool>? IsTextInputFocused { get; set; }

	internal void AttachTopLevelProvider(Func<Avalonia.Controls.TopLevel?>? provider) =>
		_topLevelProvider = provider;

	internal bool CanOpenFilesLocally => string.Equals(_serverKey, ServerScopeKey.Local, StringComparison.Ordinal);

	internal PaneViewModel GetOppositePane(PaneViewModel pane) => ReferenceEquals(pane, Left) ? Right : Left;

	internal bool SupportsOsTrash => CanOpenFilesLocally;

	internal bool IsLastFocusedPane(PaneViewModel pane) => ReferenceEquals(_lastFocusedPane, pane);

	internal void NotifyPaneFocused(PaneViewModel pane)
	{
		var changed = !ReferenceEquals(_lastFocusedPane, pane);
		_lastFocusedPane = pane;
		this.RaisePropertyChanged(nameof(ActivePane));
		this.RaisePropertyChanged(nameof(LastFocusedPaneIsLeft));
		StatusBar?.NotifyActivePaneChanged();
		pane.RefreshVolumeSpace();

		if (changed)
		{
			MarkTabsDirty();
			Preview.NotifyActivePaneOrSelectionChanged(pane);
			RefreshCommandStates();
		}
	}

	/// <summary>F3: open or close the sandboxed preview window for the active item.</summary>
	public ICommand ViewFileCommand { get; private set; } = null!;

	/// <summary>Open or focus the sandboxed preview window for the active single file without toggling it shut.</summary>
	public ICommand ShowFloatingPreviewCommand { get; private set; } = null!;

	/// <summary>Ctrl+Q: toggle Quick View in the opposite pane.</summary>
	public ICommand ToggleQuickViewCommand { get; private set; } = null!;

	public KeyGesture ToggleQuickViewGesture => CommandGestures.ToggleQuickViewGesture;

	/// <summary>F4: open the active local file in the configured external editor.</summary>
	public ICommand EditFileCommand { get; private set; } = null!;

	/// <summary>Shift+F4: prompt for a new filename and open it in the external editor.</summary>
	public ICommand NewFileAndEditCommand { get; private set; } = null!;

	public KeyGesture NewFileAndEditGesture => CommandGestures.NewFileAndEditGesture;

	/// <summary>Shift+F6 / F2: rename the item under the cursor in the focused pane.</summary>
	public ICommand RenameFileCommand { get; private set; } = null!;

	public KeyGesture RenameGesture => CommandGestures.RenameGesture;

	public KeyGesture RenameAlternateGesture => CommandGestures.RenameAlternateGesture;

	/// <summary>F7: prompt for and create a new folder in the focused pane.</summary>
	public ICommand NewFolderCommand { get; private set; } = null!;

	/// <summary>F8 / Delete: move selected items to OS Trash (local) or delete permanently (remote/mock).</summary>
	public ICommand DeleteFilesCommand { get; private set; } = null!;

	/// <summary>Shift+F8 / Shift+Delete: permanently delete selected items after confirmation.</summary>
	public ICommand PermanentDeleteFilesCommand { get; private set; } = null!;

	public KeyGesture PermanentDeleteGesture => CommandGestures.PermanentDeleteGesture;

	public bool CanSwapPanes => !Left.IsTransferring && !Right.IsTransferring;

	/// <summary>
	/// Swaps the left and right panes' tab collections, active tabs, view states, filters, closed-tab
	/// stacks, and inline search state while keeping focus on the same physical pane and persisting the session.
	/// </summary>
	public bool SwapPanes()
	{
		if (!CanSwapPanes)
		{
			return false;
		}

		var focusedPane = ActivePane;
		var leftState = Left.CaptureSwapState();
		var rightState = Right.CaptureSwapState();

		Left.ApplySwapState(rightState);
		Right.ApplySwapState(leftState);

		StatusBar?.NotifyActivePaneChanged();
		Preview?.NotifyActivePaneOrSelectionChanged(focusedPane);
		focusedPane.RequestFocus();
		RefreshCommandStates();
		SaveTabSession();
		return true;
	}

	public bool CanOpenFolderInOppositePane =>
		!ActivePane.IsInlineSearchMode && !string.IsNullOrWhiteSpace(ActivePane.CurrentPath);

	/// <summary>Navigates the opposite pane to the active pane's current folder without moving focus.</summary>
	public Task OpenFolderInOppositePaneAsync()
	{
		var source = ActivePane;
		if (source.IsInlineSearchMode || string.IsNullOrWhiteSpace(source.CurrentPath))
		{
			return Task.CompletedTask;
		}

		var target = GetOppositePane(source);
		var task = target.NavigateWithoutStealingFocusAsync(source.CurrentPath);
		source.RequestFocus();
		return task;
	}

	public void CopyFiles() => TransferFiles(TransferKind.Copy);

	public void MoveFiles() => TransferFiles(TransferKind.Move);

	public void RenameActiveItem() => _ = ActivePane.PromptRename();

	public void CreateNewFolder() => _ = ActivePane.PromptNewFolder();

	public void DeleteActiveItems() => _ = ActivePane.PromptDelete(permanent: false);

	public void PermanentDeleteActiveItems() => _ = ActivePane.PromptDelete(permanent: true);

	internal Task RefreshOppositePaneIfSameDirectoryAsync(PaneViewModel sourcePane, string directoryPath)
	{
		var opposite = ReferenceEquals(sourcePane, Left) ? Right : Left;
		if (opposite.IsInlineSearchMode)
		{
			return Task.CompletedTask;
		}

		if (!string.IsNullOrWhiteSpace(opposite.CurrentPath)
			&& TransferPaths.IsSamePath(opposite.CurrentPath, directoryPath))
		{
			return opposite.RefreshWithoutFocusAsync();
		}

		return Task.CompletedTask;
	}

	internal async Task<IDisposable> SuspendDirectoryWatchersForPathsAsync(IReadOnlyList<string> affectedPaths)
	{
		if (affectedPaths.Count == 0)
		{
			return Disposable.Empty;
		}

		List<PaneViewModel>? suspended = null;
		foreach (var pane in new[] { Left, Right })
		{
			if (pane is not null && pane.IsWatchingOrPendingPathOrDescendant(affectedPaths))
			{
				await pane.SuspendDirectoryWatcherForMutationAsync();
				(suspended ??= []).Add(pane);
			}
		}

		if (suspended is null)
		{
			return Disposable.Empty;
		}

		return Disposable.Create(() =>
		{
			foreach (var pane in suspended)
			{
				pane.ResumeDirectoryWatcherAfterMutation();
			}
		});
	}

	internal async Task NotifyPathRenamedAsync(
		PaneViewModel sourcePane,
		string parentPath,
		string oldFullPath,
		string newFullPath,
		bool isDirectory)
	{
		var anyTabChanged = false;
		var refreshedOpposite = false;

		foreach (var pane in new[] { Left, Right })
		{
			if (!ReferenceEquals(pane, sourcePane) && pane.IsInlineSearchMode)
			{
				pane.ApplyRenameInPlaceInSearch(oldFullPath, newFullPath);
				refreshedOpposite = true;
			}

			pane.RewriteSearchHistorySnapshotsForRename(oldFullPath, newFullPath);

			if (!isDirectory)
			{
				continue;
			}

			foreach (var tab in pane.Tabs)
			{
				if (ReferenceEquals(tab, pane.ActiveTab))
				{
					var activePath = !string.IsNullOrEmpty(pane.CurrentPath) ? pane.CurrentPath : tab.Path;
					if (tab.RewritePathPrefix(oldFullPath, newFullPath))
					{
						anyTabChanged = true;
					}

					if (!pane.IsInlineSearchMode
						&& FileSystemPath.TryRewritePathPrefix(activePath, oldFullPath, newFullPath, out var rewrittenActive))
					{
						anyTabChanged = true;
						if (!ReferenceEquals(pane, sourcePane))
						{
							refreshedOpposite = true;
						}

						await pane.NavigateToRewrittenPathWithoutFocusAsync(rewrittenActive, clearFilter: false);
					}
				}
				else if (tab.RewritePathPrefix(oldFullPath, newFullPath))
				{
					anyTabChanged = true;
				}
			}
		}

		if (anyTabChanged)
		{
			MarkTabsDirty();
		}

		if (!refreshedOpposite)
		{
			await RefreshOppositePaneIfSameDirectoryAsync(sourcePane, parentPath);
		}
	}

	internal async Task NotifyPathsDeletedAsync(
		PaneViewModel sourcePane,
		string parentPath,
		IReadOnlyList<string> deletedRootPaths)
	{
		var anyTabChanged = false;
		var navigatedOpposite = false;

		if (deletedRootPaths.Count > 0)
		{
			foreach (var pane in new[] { Left, Right })
			{
				if (pane.IsInlineSearchMode && !ReferenceEquals(pane, sourcePane))
				{
					pane.PruneSearchResultsInPlace(deletedRootPaths);
					navigatedOpposite = true;
				}

				pane.PruneSearchSnapshotsAcrossTabs(deletedRootPaths);

				foreach (var tab in pane.Tabs)
				{
					var isActive = ReferenceEquals(tab, pane.ActiveTab);
					if (isActive && pane.IsInlineSearchMode)
					{
						var originPath = pane.GetTabOriginPath(tab);
						var rootPath = pane.SearchContext.ActiveSpec?.RootPath ?? pane.CurrentPath;

						if (!string.IsNullOrWhiteSpace(originPath) && IsPathAffectedByDeletedRoots(originPath, deletedRootPaths))
						{
							var survivingOrigin = await FindNearestSurvivingAncestorAsync(originPath, deletedRootPaths);
							pane.UpdateInlineSearchOriginForDeletedDirectory(survivingOrigin);
							anyTabChanged = true;
						}

						if (!string.IsNullOrWhiteSpace(rootPath) && IsPathAffectedByDeletedRoots(rootPath, deletedRootPaths))
						{
							var survivingRoot = await FindNearestSurvivingAncestorAsync(rootPath, deletedRootPaths);
							pane.UpdateInlineSearchRootForDeletedDirectory(survivingRoot);
							anyTabChanged = true;
						}

						continue;
					}

					if (!isActive && tab.SavedListingMode == CrabCommander.UI.Models.PaneListingMode.InlineSearch)
					{
						var originPath = pane.GetTabOriginPath(tab);
						var rootPath = tab.SavedSearchSpec?.RootPath ?? tab.Path;
						var originAffected = !string.IsNullOrWhiteSpace(originPath) && IsPathAffectedByDeletedRoots(originPath, deletedRootPaths);
						var rootAffected = !string.IsNullOrWhiteSpace(rootPath) && IsPathAffectedByDeletedRoots(rootPath, deletedRootPaths);
						if (originAffected || rootAffected)
						{
							var surviving = originAffected
								? await FindNearestSurvivingAncestorAsync(originPath, deletedRootPaths)
								: (!string.IsNullOrWhiteSpace(originPath)
									? originPath
									: await FindNearestSurvivingAncestorAsync(rootPath, deletedRootPaths));
							if (pane.ReconcileDeletedDirectoryForInactiveTab(tab, surviving))
							{
								anyTabChanged = true;
							}
						}

						continue;
					}

					var effectivePath = isActive && !string.IsNullOrEmpty(pane.CurrentPath)
						? pane.CurrentPath
						: tab.Path;

					if (string.IsNullOrWhiteSpace(effectivePath) || !IsPathAffectedByDeletedRoots(effectivePath, deletedRootPaths))
					{
						continue;
					}

					var survivingDir = await FindNearestSurvivingAncestorAsync(effectivePath, deletedRootPaths);
					if (isActive)
					{
						anyTabChanged = true;
						if (!ReferenceEquals(pane, sourcePane))
						{
							navigatedOpposite = true;
						}

						await pane.NavigateToRewrittenPathWithoutFocusAsync(survivingDir, clearFilter: true);
					}
					else if (tab.ReplacePathForDeletedDirectory(survivingDir))
					{
						anyTabChanged = true;
					}
				}
			}
		}

		if (anyTabChanged)
		{
			MarkTabsDirty();
		}

		if (!navigatedOpposite)
		{
			await RefreshOppositePaneIfSameDirectoryAsync(sourcePane, parentPath);
		}
	}

	private static bool IsPathAffectedByDeletedRoots(string path, IReadOnlyList<string> deletedRootPaths)
	{
		foreach (var deletedRoot in deletedRootPaths)
		{
			if (FileSystemPath.IsSameOrDescendantPath(path, deletedRoot))
			{
				return true;
			}
		}

		return false;
	}

	internal async Task<string> FindNearestSurvivingAncestorAsync(
		string path,
		IReadOnlyList<string> deletedRoots,
		CancellationToken cancellationToken = default)
	{
		using var linkedCts = cancellationToken.CanBeCanceled
			? CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken)
			: null;
		var ct = linkedCts?.Token ?? _disposeCts.Token;

		var candidate = FileSystemPath.GetParentDirectory(path);
		while (!string.IsNullOrWhiteSpace(candidate))
		{
			ct.ThrowIfCancellationRequested();

			var coveredByDeleted = false;
			foreach (var root in deletedRoots)
			{
				if (FileSystemPath.IsSameOrDescendantPath(candidate, root))
				{
					coveredByDeleted = true;
					break;
				}
			}

			if (!coveredByDeleted)
			{
				try
				{
					await _fileProvider.GetDirectoryListing(candidate, ct);
					return candidate;
				}
				catch (OperationCanceledException) when (ct.IsCancellationRequested)
				{
					if (cancellationToken.IsCancellationRequested)
					{
						throw;
					}

					return "/";
				}
				catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException or UnauthorizedAccessException or IOException)
				{
				}
			}

			candidate = FileSystemPath.GetParentDirectory(candidate);
		}

		try
		{
			return await _fileProvider.GetDefaultPath(ct);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch
		{
			return "/";
		}
	}

	/// <summary>
	/// Shows a calm, non-alarming failure dialog for expected filesystem operation errors
	/// (rename collisions, permission denied, locked files, partial delete failures) without stack traces.
	/// </summary>
	public async Task<bool> ShowOperationFailuresAsync(
		string title,
		string headline,
		string? summary,
		IReadOnlyList<OperationFailureItem> failures,
		bool canRetry = false)
	{
		var dialog = new OperationFailureDialogViewModel(title, headline, summary, failures, canRetry);
		if (_dialogService is DialogService && Application.Current is null)
		{
			return false;
		}
		try
		{
			await _dialogService.ShowDialogAsync(this, dialog);
		}
		catch (Exception ex)
		{
			Logger.Error($"Could not show the operation failure dialog: {ex.Message}");
			return false;
		}

		return dialog.Retried;
	}

	/// <summary>
	/// Closes the main window (which saves tabs and disposes the server), or shuts down the desktop
	/// lifetime directly if no window is subscribed to <see cref="ExitRequested"/>.
	/// </summary>
	public void ExitApplication()
	{
		if (ExitRequested is { } handlers)
		{
			handlers.Invoke(this, EventArgs.Empty);
			return;
		}

		if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
		{
			desktop.Shutdown();
		}
	}

	/// <summary>
	/// Shows a failure in the one dialog, so it reads the same wherever it came from. Returns what the
	/// user picked: the dialog cannot know what "the same thing" was, so retrying stays the caller's.
	/// </summary>
	public async Task<ErrorDialogChoice> ShowFailureAsync(
		string title,
		string summary,
		string? detail = null,
		ErrorClass errorClass = ErrorClass.Unknown,
		bool canRetry = true,
		bool canRestart = false,
		bool canQuit = false)
	{
		var dialog = new ErrorDialogViewModel(
			title,
			summary,
			detail,
			errorClass,
			canQuit,
			canRestart,
			canRetryOverride: canRetry ? null : false);

		if (_dialogService is DialogService && Application.Current is null)
		{
			return ErrorDialogChoice.None;
		}

		try
		{
			await _dialogService.ShowDialogAsync(this, dialog);
		}
		catch (Exception ex)
		{
			// Nothing to own a window (a test, or a failure before the window is up). The caller keeps
			// its own copy of the failure, so nothing is lost by not showing it.
			Logger.Error($"Could not show the failure dialog: {ex.Message}");
			return ErrorDialogChoice.None;
		}

		return dialog.Choice;
	}

	/// <summary>
	/// Watches the server behind this window and reports it when it stops. Without this the app only
	/// finds out from the next call that fails, which says the connection broke rather than that the
	/// server exited: the symptom instead of the cause.
	/// </summary>
	private void WatchServerStops(IDisposable serverHandle)
	{
		if (serverHandle is IServerStopped stopped)
		{
			stopped.Stopped += (_, _) =>
			{
				if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
				{
					_ = HandleServerStoppedAsync(stopped);
				}
				else
				{
					Dispatcher.UIThread.Post(() => _ = HandleServerStoppedAsync(stopped));
				}
			};
		}
	}

	internal async Task HandleServerStoppedAsync(IServerStopped stopped)
	{
		if (_disposed)
			return;

		if (ReferenceEquals(stopped, _serverHandle) && _serverHandle is RemoteServerHandle remote)
		{
			var trigger = ReconnectPolicy.ClassifyStop(
				remote.IsCertificateExpired(DateTime.UtcNow),
				remote.WasTransportDisconnect,
				stopped.ExitFailure);
			var action = ReconnectPolicy.Decide(trigger);
			if (action is ReconnectAction.AutoReconnect or ReconnectAction.ImmediateRedeploy)
			{
				await RunAutoReconnectAsync(remote, trigger);
				return;
			}
		}

		if (ReferenceEquals(stopped, _serverHandle))
		{
			StopHeartbeatMonitor();
			IsServerDisconnected = true;
		}

		await ReportServerStoppedAsync(stopped);
	}

	private async Task ReportServerStoppedAsync(IServerStopped stopped)
	{
		if (Interlocked.CompareExchange(ref _serverStoppedDialogOpen, 1, 0) != 0)
			return;

		try
		{
			var detail = new List<string>();

			if (stopped.ExitFailure is not null)
			{
				detail.Add(FailureText.Describe(stopped.ExitFailure));
			}

			if (_serverHandle is IServerOutput output)
			{
				var printed = output.GetRecentOutput();
				if (!string.IsNullOrWhiteSpace(printed))
				{
					detail.Add($"The last thing the server printed:{Environment.NewLine}{printed}");
				}
			}

			var choice = await ShowFailureAsync(
				"Server stopped",
				"The server stopped unexpectedly.",
				string.Join($"{Environment.NewLine}{Environment.NewLine}", detail),
				ErrorCatalog.Classify(stopped.ExitFailure),
				canRetry: false,
				canRestart: stopped.CanRestart);

			if (choice == ErrorDialogChoice.Restart)
			{
				await RestartServerAsync();
			}
		}
		finally
		{
			Volatile.Write(ref _serverStoppedDialogOpen, 0);
		}
	}

	private ConnectionBannerViewModel CreateConnectionBanner() => new(
		onReconnectNow: TriggerManualReconnect,
		onCancel: CancelAutoReconnect,
		onShowDetails: () =>
		{
			if (ConnectionBanner.IsCryptoNotice)
			{
				_ = ShowConnectionSecurityAsync();
				return;
			}

			if (!string.IsNullOrEmpty(ConnectionBanner.DetailText))
			{
				_ = ShowFailureAsync(
					"Connection lost",
					ConnectionBanner.Message,
					ConnectionBanner.DetailText,
					ErrorClass.Transport,
					canRetry: false);
			}
		},
		onDismiss: CancelCryptoBannerAutoDismiss);

	private void TriggerManualReconnect()
	{
		if (_disposed)
			return;

		var delayCts = Volatile.Read(ref _reconnectDelayCts);
		if (delayCts is not null)
		{
			try { delayCts.Cancel(); } catch { }
			return;
		}

		if (_serverHandle is RemoteServerHandle remote)
		{
			_ = RunAutoReconnectAsync(remote, ReconnectTrigger.TransportDrop, immediateFirstAttempt: true);
		}
	}

	private void CancelAutoReconnect()
	{
		var loopCts = Volatile.Read(ref _reconnectLoopCts);
		if (loopCts is not null)
		{
			try { loopCts.Cancel(); } catch { }
		}
	}

	private void StartHeartbeatMonitorIfRemote()
	{
		StopHeartbeatMonitor();
		if (_disposed || _serverHandle is not RemoteServerHandle remote || _fileProvider is not FileGrpcClient client)
			return;

		var timeouts = ConnectionTimeouts.ForSlowLink(_settingsService?.Current.SlowLinkMode == true);
		HeartbeatInterval = timeouts.HeartbeatInterval;
		MissedHeartbeatsBeforeReconnect = timeouts.MissedHeartbeatsBeforeReconnect;
		MissedHeartbeatCount = 0;
		HeartbeatTelemetryChanged?.Invoke(this, EventArgs.Empty);

		var cts = new CancellationTokenSource();
		_heartbeatCts = cts;
		var token = cts.Token;

		_ = Task.Run(async () =>
		{
			var missed = 0;
			using var timer = new PeriodicTimer(timeouts.HeartbeatInterval);
			try
			{
				while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
				{
					if (_disposed || IsReconnecting)
						continue;

					if (remote.IsCertificateExpired(DateTime.UtcNow))
					{
						if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
						{
							_ = RunAutoReconnectAsync(remote, ReconnectTrigger.CertificateExpired, immediateFirstAttempt: true);
						}
						else
						{
							Dispatcher.UIThread.Post(() => _ = RunAutoReconnectAsync(remote, ReconnectTrigger.CertificateExpired, immediateFirstAttempt: true));
						}
						break;
					}

					try
					{
						var sw = Stopwatch.StartNew();
						await client.SendHeartbeatAsync(timeouts.HeartbeatRpcTimeout, token).ConfigureAwait(false);
						sw.Stop();
						missed = 0;
						var now = DateTimeOffset.UtcNow;
						var elapsed = sw.Elapsed;
						PostHeartbeatUpdate(now, elapsed, missedCount: 0, timeouts, token);
					}
					catch (OperationCanceledException) when (token.IsCancellationRequested)
					{
						break;
					}
					catch (Exception ex)
					{
						missed++;
						Logger.Warn($"Remote heartbeat miss {missed}/{timeouts.MissedHeartbeatsBeforeReconnect}: {ex.Message}");
						PostHeartbeatUpdate(lastHeartbeatUtc: null, latency: null, missed, timeouts, token, recordSuccess: false);
						if (missed >= timeouts.MissedHeartbeatsBeforeReconnect)
						{
							if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
							{
								_ = RunAutoReconnectAsync(remote, ReconnectTrigger.HeartbeatFailed);
							}
							else
							{
								Dispatcher.UIThread.Post(() => _ = RunAutoReconnectAsync(remote, ReconnectTrigger.HeartbeatFailed));
							}
							break;
						}
					}
				}
			}
			catch (OperationCanceledException)
			{
			}
		}, CancellationToken.None);
	}

	private void PostHeartbeatUpdate(
		DateTimeOffset? lastHeartbeatUtc,
		TimeSpan? latency,
		int missedCount,
		ConnectionTimeouts timeouts,
		CancellationToken token,
		bool recordSuccess = true)
	{
		if (_disposed || token.IsCancellationRequested)
			return;

		void Apply()
		{
			if (_disposed || token.IsCancellationRequested)
				return;

			if (recordSuccess)
			{
				LastHeartbeatUtc = lastHeartbeatUtc;
				LastHeartbeatLatency = latency;
			}
			MissedHeartbeatCount = missedCount;
			HeartbeatInterval = timeouts.HeartbeatInterval;
			MissedHeartbeatsBeforeReconnect = timeouts.MissedHeartbeatsBeforeReconnect;
			HeartbeatTelemetryChanged?.Invoke(this, EventArgs.Empty);
		}

		if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
		{
			Apply();
		}
		else
		{
			Dispatcher.UIThread.Post(Apply);
		}
	}

	private void StopHeartbeatMonitor()
	{
		var cts = Interlocked.Exchange(ref _heartbeatCts, null);
		if (cts is null)
			return;

		try { cts.Cancel(); } catch { }
		cts.Dispose();
	}

	private async Task RunAutoReconnectAsync(
		RemoteServerHandle remote,
		ReconnectTrigger trigger,
		bool immediateFirstAttempt = false)
	{
		if (_disposed || Interlocked.CompareExchange(ref _isReconnecting, 1, 0) != 0)
			return;

		RaiseIsReconnectingChanged();
		StopHeartbeatMonitor();
		var loopCts = new CancellationTokenSource();
		_reconnectLoopCts = loopCts;
		var timeouts = ConnectionTimeouts.ForSlowLink(_settingsService?.Current.SlowLinkMode == true);
		var delays = timeouts.ReconnectBackoffDelays;
		var reason = trigger == ReconnectTrigger.CertificateExpired
			? "The session's certificates have expired; redeploying"
			: "Connection lost";

		Exception? lastError = null;
		try
		{
			for (var attempt = 1; attempt <= delays.Count; attempt++)
			{
				loopCts.Token.ThrowIfCancellationRequested();
				var delay = (attempt == 1 && (immediateFirstAttempt || trigger == ReconnectTrigger.CertificateExpired))
					? TimeSpan.Zero
					: delays[attempt - 1];

				if (delay > TimeSpan.Zero)
				{
					ConnectionBanner.SetReconnecting(attempt, delays.Count, delay, reason);
					using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(loopCts.Token);
					_reconnectDelayCts = delayCts;
					try
					{
						await Task.Delay(delay, delayCts.Token);
					}
					catch (OperationCanceledException) when (!loopCts.Token.IsCancellationRequested)
					{
						// User clicked "Reconnect now" — proceed immediately.
					}
					finally
					{
						Interlocked.CompareExchange(ref _reconnectDelayCts, null, delayCts);
					}
				}

				loopCts.Token.ThrowIfCancellationRequested();
				ConnectionBanner.SetAttemptingNow(
					"Reconnecting to remote server",
					$"Attempt {attempt} of {delays.Count}...");

				FileGrpcClient? replacement = null;
				try
				{
					SyncRemoteHandleSandboxPreferenceFromStore();
					replacement = await Task.Run(async () =>
					{
						remote.Restart(null, loopCts.Token);
						var client = FileGrpcClient.CreateRemoteClient(new Uri(remote.ConnectionUri), remote.Certificates, remote);
						await client.Connect(timeouts.GrpcConnectTimeout, loopCts.Token).ConfigureAwait(false);
						return client;
					}, loopCts.Token);

					Reattach(replacement);
					ConnectionBanner.SetReconnected();
					StartHeartbeatMonitorIfRemote();

					_ = Task.Run(async () =>
					{
						try
						{
							var duration = ReconnectedBannerDuration;
							if (duration > TimeSpan.Zero)
							{
								await Task.Delay(duration, _disposeCts.Token).ConfigureAwait(false);
							}

							if (_disposed || _disposeCts.IsCancellationRequested)
							{
								return;
							}

							if (Application.Current is not null)
							{
								Dispatcher.UIThread.Post(CompleteReconnectedBanner);
							}
							else
							{
								CompleteReconnectedBanner();
							}
						}
						catch (OperationCanceledException)
						{
						}
					}, CancellationToken.None);
					return;
				}
				catch (OperationCanceledException) when (loopCts.Token.IsCancellationRequested)
				{
					replacement?.Dispose();
					throw;
				}
				catch (Exception ex)
				{
					replacement?.Dispose();
					lastError = ex;
					Logger.Warn($"Auto-reconnect attempt {attempt}/{delays.Count} failed: {ex.Message}");

					if (ReconnectPolicy.ShouldAbortReconnect(ex))
					{
						ConnectionBanner.SetDisconnected(
							"Reconnection stopped",
							FailureText.Describe(ex),
							"Security or authentication check failed.");
						await ShowFailureAsync(
							"Reconnection stopped",
							FailureText.Describe(ex),
							ex.ToString(),
							ErrorCatalog.Classify(ex),
							canRetry: false);
						return;
					}
				}
			}

			ConnectionBanner.SetDisconnected(
				"Disconnected from remote server.",
				lastError is null ? null : FailureText.Describe(lastError),
				$"Automatic reconnect paused after {delays.Count} attempts.");
		}
		catch (OperationCanceledException)
		{
			ConnectionBanner.SetDisconnected(
				"Disconnected from remote server.",
				subtitle: "Automatic reconnect cancelled.");
		}
		finally
		{
			Interlocked.CompareExchange(ref _reconnectLoopCts, null, loopCts);
			loopCts.Dispose();
			Volatile.Write(ref _isReconnecting, 0);
			RaiseIsReconnectingChanged();
		}
	}

	private void RaiseIsReconnectingChanged()
	{
		if (_disposed)
		{
			return;
		}

		if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
		{
			this.RaisePropertyChanged(nameof(IsReconnecting));
		}
		else
		{
			Dispatcher.UIThread.Post(() =>
			{
				if (!_disposed)
				{
					this.RaisePropertyChanged(nameof(IsReconnecting));
				}
			});
		}
	}

	/// <summary>
	/// Puts a server back up and points both panes at a client for it. A restarted server comes up
	/// under fresh certificates - and, for a remote one, on a fresh port - so the client that was
	/// talking to the old deployment cannot be reused.
	/// </summary>
	private async Task RestartServerAsync()
	{
		IFileProvider replacement;

		try
		{
			switch (_serverHandle)
			{
				case RemoteServerHandle remote:
					using (var loadingVm = ServerLaunchRunner.CreateRemoteLoadingDialog(
						"Restarting Remote Server",
						"Restarting remote server...",
						string.Empty,
						includeSshConnect: false,
						theme: Left.Theme))
					{
						var tracker = ServerLaunchRunner.CreateRemoteStepTracker(loadingVm);
						replacement = await ServerLaunchRunner.RunWithLoadingDialogAsync(
							_dialogService,
							this,
							loadingVm,
							async ct =>
							{
								FileGrpcClient? client = null;
								try
								{
									SyncRemoteHandleSandboxPreferenceFromStore();
									remote.Restart(
										tracker.OnStep,
										ct,
										snapshot => loadingVm.SetSecuritySummary(snapshot.FormatInlineTransportSummary(), snapshot.Severity));
									tracker.CompleteCurrent();

									ct.ThrowIfCancellationRequested();
									var certName = remote.Certificates.Algorithm == EphemeralCertificateAlgorithm.MlDsa65
										? "ML-DSA-65"
										: "ECDSA P-384";
									tracker.OnStep(ServerLaunchRunner.StepConnectClient, $"Verifying {certName} mTLS heartbeat");
									client = FileGrpcClient.CreateRemoteClient(new Uri(remote.ConnectionUri), remote.Certificates, remote);
									await client.Connect(FileGrpcClient.DefaultConnectTimeout, ct);
									var finalCrypto = remote.GetCryptoSnapshot(client.NegotiatedTlsProtocol, client.NegotiatedTlsCipherSuite);
									loadingVm.SetSecuritySummary(finalCrypto.FormatInlineTransportSummary(), finalCrypto.Severity);
									tracker.CompleteCurrent();
									return client;
								}
								catch (OperationCanceledException)
								{
									tracker.FailCurrent("Cancelled");
									client?.Dispose();
									throw;
								}
								catch (Exception ex)
								{
									tracker.FailCurrent(ex.Message);
									client?.Dispose();
									throw;
								}
							});
					}
					break;

				case ServerHandle local:
					using (var loadingVm = ServerLaunchRunner.CreateLocalLoadingDialog(
						"Restarting Local Server",
						"Restarting local server...",
						Left.Theme))
					{
						var (fresh, client) = await ServerLaunchRunner.RunWithLoadingDialogAsync(
							_dialogService,
							this,
							loadingVm,
							ct => ServerLaunchRunner.StartAndConnectLocalAsync(loadingVm, local.Dispose, ct));
						_serverHandle = fresh;
						WatchServerStops(fresh);
						replacement = client;
					}
					break;

				default:
					return;
			}
		}
		catch (OperationCanceledException)
		{
			Logger.Info("Server restart was cancelled by the user.");
			return;
		}
		catch (Exception ex)
		{
			Logger.Error($"Could not restart the server: {ex}");
			await ShowFailureAsync(
				"Restart failed",
				$"The server could not be restarted. {FailureText.Describe(ex)}",
				ex.ToString(),
				ErrorCatalog.Classify(ex),
				canRetry: false);
			return;
		}

		ReattachAfterManualRestart(replacement);
	}

	internal void CompleteReconnectedBanner()
	{
		if (!_disposed && ConnectionBanner.IsReconnected)
		{
			ConnectionBanner.Hide();
			MaybeShowNonPqcCryptoBanner();
		}
	}

	internal void ReattachAfterManualRestart(IFileProvider fileProvider)
	{
		if (ConnectionBanner.IsReconnecting || ConnectionBanner.IsDisconnected || ConnectionBanner.IsReconnected)
		{
			ConnectionBanner.Hide();
		}

		Reattach(fileProvider);
	}

	/// <summary>Points both panes at the server that is up now.</summary>
	internal void Reattach(IFileProvider fileProvider)
	{
		if (!ReferenceEquals(_fileProvider, fileProvider))
		{
			UnsubscribeCryptoUpdates(_fileProvider);
			if (_fileProvider is IDisposable old)
			{
				old.Dispose();
			}
			SubscribeCryptoUpdates(fileProvider);
		}

		_fileProvider = fileProvider;
		_lastCryptoNoticeKey = null;
		IsServerDisconnected = false;
		ConnectedSinceUtc = DateTimeOffset.UtcNow;
		LastHeartbeatUtc = null;
		LastHeartbeatLatency = null;
		MissedHeartbeatCount = 0;
		Left.Reattach(fileProvider);
		Right.Reattach(fileProvider);
		RefreshConnectionCrypto();
		HeartbeatTelemetryChanged?.Invoke(this, EventArgs.Empty);
	}

	private void CloseAllOverlays()
	{
		Bookmarks.Close();
		DrivePicker.Close();
		Palette.Close();
		JumpToAnywhere.Close();
	}

	/// <summary>
	/// Shows the settings dialog. The theme is previewed live while it is open; OK saves the
	/// selection, Cancel puts the saved theme back.
	/// </summary>
	public async Task OpenSettings()
	{
		var serverPrefs = new ServerPreferencesStore(_settingsService?.DbContextFactory);
		var isRemote = ServerPreferencesStore.IsRemoteServerKey(_serverKey);
		IReadOnlyList<string> unsandboxedServers = _settingsService is null
			? Array.Empty<string>()
			: serverPrefs.GetAllUnsandboxedServers().Select(e => e.ServerKey).ToList();

		var defaultHostOs = isRemote
			? "linux"
			: (OperatingSystem.IsWindows() ? "windows" : (OperatingSystem.IsMacOS() ? "macos" : "linux"));
		var initialSearchCaps = SearchCapabilities.InternalOnlyDefault with { HostOs = defaultHostOs };

		var dialog = new SettingsViewModel(
			Themes.ThemeNames,
			Themes.ThemeName,
			Themes.Preview,
			_dialogService,
			_settingsService?.Current.IsolateEveryPreviewedFile ?? false,
			_settingsService?.Current.AllowUnsandboxedPreview ?? false,
			_settingsService?.Current.ThumbnailMemoryCacheEntries ?? ThumbnailL1Cache.Capacity,
			_settingsService?.Current.ThumbnailDiskBudgetMb ?? ThumbnailCache.DefaultDiskBudgetMb,
			FormatThumbnailUsage(),
			ClearAllThumbnailCaches,
			owner => _dialogService.ShowDialogAsync(owner, new TrustedHostsViewModel(
				new TrustedHostKeyStore(_settingsService?.DbContextFactory ?? (() => new SettingsDbContext())))),
			_settingsService?.Current.SlowLinkMode ?? false,
			_settingsService?.Current.ExternalEditorCommand ?? string.Empty,
			_settingsService?.Current.ExternalEditorUseTerminal ?? false,
			isRemote ? _serverKey : null,
			isRemote && serverPrefs.GetAllowUnsandboxedThumbnails(_serverKey),
			unsandboxedServers,
			key => serverPrefs.RevokeUnsandboxedThumbnails(key),
			_settingsService?.Current.AutoCheckUpdates ?? true,
			ShowMenuBar,
			IsCompactMenuBarSupported,
			indexedSearchBackendMode: _settingsService?.Current.IndexedSearchBackendMode ?? 0,
			customPlocatePath: _settingsService?.Current.CustomPlocatePath ?? string.Empty,
			customEverythingInstance: _settingsService?.Current.CustomEverythingInstance ?? string.Empty,
			jumpHardIgnoreDirs: _settingsService?.Current.JumpHardIgnoreDirs ?? JumpNoiseFilter.DefaultRawList,
			searchDefaultExcludeGlobs: _settingsService?.Current.SearchDefaultExcludeGlobs ?? string.Empty,
			searchMaxFileSizeMb: _settingsService?.Current.SearchMaxFileSizeMb ?? 10,
			probeSearchCapabilities: (opts, ct) => _fileProvider.GetSearchCapabilities(opts, ct),
			initialSearchCapabilities: initialSearchCaps,
			autoRefreshLocalFolders: AutoRefreshLocalFolders);

		using var reprobeCts = new CancellationTokenSource();
		var reprobeToken = reprobeCts.Token;
		_ = dialog.ReprobeSearchCapabilitiesAsync(forceRefresh: false, reprobeToken);

		bool? dialogResult;
		try
		{
			dialogResult = await _dialogService.ShowDialogAsync(this, dialog);
		}
		finally
		{
			try
			{
				reprobeCts.Cancel();
			}
			catch (ObjectDisposedException)
			{
			}
		}

		if (dialogResult == true)
		{
			var slowLinkChanged = IsSlowLinkMode != dialog.SlowLinkMode;
			Themes.Save(dialog.SelectedThemeName);
			ShowMenuBar = dialog.ShowMenuBar;
			AutoRefreshLocalFolders = dialog.AutoRefreshLocalFolders;
			IsSlowLinkMode = dialog.SlowLinkMode;
			ThumbnailL1Cache.Capacity = dialog.ThumbnailMemoryCacheEntries;
			if (ThumbnailCache is not null)
			{
				ThumbnailCache.MaxDiskBytes = dialog.ThumbnailDiskBudgetMb * 1024L * 1024L;
			}
			if (_settingsService is not null)
			{
				_settingsService.Current.IsolateEveryPreviewedFile = dialog.IsolateEveryPreviewedFile;
				_settingsService.Current.AllowUnsandboxedPreview = dialog.AllowUnsandboxedPreview;
				_settingsService.Current.ThumbnailMemoryCacheEntries = dialog.ThumbnailMemoryCacheEntries;
				_settingsService.Current.ThumbnailDiskBudgetMb = dialog.ThumbnailDiskBudgetMb;
				_settingsService.Current.SlowLinkMode = dialog.SlowLinkMode;
				_settingsService.Current.ExternalEditorCommand = dialog.ExternalEditorCommand.Trim();
				_settingsService.Current.ExternalEditorUseTerminal = dialog.ExternalEditorUseTerminal;
				_settingsService.Current.AutoCheckUpdates = dialog.AutoCheckUpdates;
				_settingsService.Current.IndexedSearchBackendMode = dialog.IndexedSearchBackendMode;
				_settingsService.Current.CustomPlocatePath = dialog.CustomPlocatePath.Trim();
				_settingsService.Current.CustomEverythingInstance = dialog.CustomEverythingInstance.Trim();
				_settingsService.Current.JumpHardIgnoreDirs = dialog.JumpHardIgnoreDirs;
				_settingsService.Current.SearchDefaultExcludeGlobs = dialog.SearchDefaultExcludeGlobs;
				_settingsService.Current.SearchMaxFileSizeMb = dialog.SearchMaxFileSizeMb;
				_settingsService.Current.AutoRefreshLocalFolders = dialog.AutoRefreshLocalFolders;
				_settingsService.Save();

				if (isRemote)
				{
					serverPrefs.SetAllowUnsandboxedThumbnails(_serverKey, dialog.AllowUnsandboxedRemoteThumbnails);
				}
			}

			if (isRemote && _serverHandle is IRemoteThumbnailSandboxConfigurable configurable)
			{
				configurable.AllowUnsandboxedThumbnails = dialog.AllowUnsandboxedRemoteThumbnails;
			}

			if (slowLinkChanged && !IsServerDisconnected && !IsReconnecting)
			{
				if (_serverHandle is RemoteServerHandle && _fileProvider is FileGrpcClient)
				{
					StartHeartbeatMonitorIfRemote();
				}
				else if (HeartbeatInterval is not null)
				{
					var timeouts = ConnectionTimeouts.ForSlowLink(IsSlowLinkMode);
					HeartbeatInterval = timeouts.HeartbeatInterval;
					MissedHeartbeatsBeforeReconnect = timeouts.MissedHeartbeatsBeforeReconnect;
					HeartbeatTelemetryChanged?.Invoke(this, EventArgs.Empty);
				}
			}
		}
		else
		{
			Themes.Revert();
		}
	}

	internal void SyncRemoteHandleSandboxPreferenceFromStore()
	{
		if (_serverHandle is not IRemoteThumbnailSandboxConfigurable configurable ||
			_settingsService is null ||
			!ServerPreferencesStore.IsRemoteServerKey(_serverKey))
		{
			return;
		}

		var store = new ServerPreferencesStore(_settingsService.DbContextFactory);
		configurable.AllowUnsandboxedThumbnails = store.GetAllowUnsandboxedThumbnails(_serverKey);
	}

	public bool CanPersistMainWindowGeometry => _settingsService is not null;

	public SavedWindowGeometry GetSavedMainWindowGeometry()
	{
		var s = _settingsService?.Current;
		return s is null
			? default
			: new SavedWindowGeometry(
				s.MainWindowX,
				s.MainWindowY,
				s.MainWindowWidth,
				s.MainWindowHeight,
				s.MainWindowMaximized);
	}

	public void SaveMainWindowGeometry(double? x, double? y, double width, double height, bool isMaximized)
	{
		if (_settingsService is null)
		{
			return;
		}

		if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0)
		{
			return;
		}

		if (x.HasValue && y.HasValue && double.IsFinite(x.Value) && double.IsFinite(y.Value))
		{
			_settingsService.Current.MainWindowX = x.Value;
			_settingsService.Current.MainWindowY = y.Value;
		}

		_settingsService.Current.MainWindowWidth = width;
		_settingsService.Current.MainWindowHeight = height;
		_settingsService.Current.MainWindowMaximized = isMaximized;
		_settingsService.Save();
	}

	private string FormatThumbnailUsage()
	{
		var stats = ThumbnailCache.GetStatsAcrossServers(_thumbnailCacheRoot);
		var mb = stats.TotalDiskBytes / (1024.0 * 1024.0);
		return $"Using {mb:0.0} MB across {stats.EntryCount} cached thumbnail{(stats.EntryCount == 1 ? "" : "s")}";
	}

	private string ClearAllThumbnailCaches()
	{
		ThumbnailL1Cache.Clear();
		ThumbnailCache?.Clear();
		ThumbnailCache.ClearAllServers(_thumbnailCacheRoot);
		Left.ResetThumbnails();
		Right.ResetThumbnails();
		return FormatThumbnailUsage();
	}

	private void TransferFiles(TransferKind kind)
	{
		var from = ActivePane;
		var to = ReferenceEquals(from, Left) ? Right : Left;
		// Don't wait for this to complete.
		_ = from.PromptTransfer(to, kind);
	}

	private SavedPaneTabs? CaptureCurrentSnapshot()
	{
		var left = Left.CaptureTabsSnapshot();
		var right = Right.CaptureTabsSnapshot();
		if (left.Count == 0 && right.Count == 0)
		{
			return null;
		}

		return new SavedPaneTabs(left, right, LastFocusedPaneIsLeft);
	}

	private void MarkTabsDirty()
	{
		if (_disposed || !_tabsInitialized)
		{
			return;
		}

		var snapshot = CaptureCurrentSnapshot();
		if (snapshot is null)
		{
			return;
		}

		lock (_saveLock)
		{
			_latestSnapshot = snapshot;
			_snapshotVersion += 1;
			_tabsDirty = true;
		}

		_debounceSaveTimer?.Change(TimeSpan.FromMilliseconds(300), Timeout.InfiniteTimeSpan);
	}

	private void FlushPendingTabSave()
	{
		SavedPaneTabs? snapshotToSave;
		long versionToSave;
		lock (_saveLock)
		{
			if (_disposed || !_tabsDirty || _latestSnapshot is null)
			{
				return;
			}

			snapshotToSave = _latestSnapshot;
			versionToSave = _snapshotVersion;
			_tabsDirty = false;
		}

		PersistSnapshot(snapshotToSave, versionToSave);
	}

	/// <summary>Flushes the current tab layout, ordering, and locations to the database immediately.</summary>
	public void SaveTabSession()
	{
		if (!_tabsInitialized)
		{
			return;
		}

		SavedPaneTabs? snapshotToSave = null;
		if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
		{
			snapshotToSave = CaptureCurrentSnapshot();
		}

		long versionToSave;
		lock (_saveLock)
		{
			if (snapshotToSave is not null)
			{
				_latestSnapshot = snapshotToSave;
				_snapshotVersion += 1;
			}
			else
			{
				snapshotToSave = _latestSnapshot;
			}

			if (snapshotToSave is null)
			{
				return;
			}

			versionToSave = _snapshotVersion;
			_tabsDirty = false;
		}

		PersistSnapshot(snapshotToSave, versionToSave);
	}

	private void PersistSnapshot(SavedPaneTabs snapshot, long version)
	{
		lock (_persistLock)
		{
			if (version <= _persistedVersion)
			{
				return;
			}

			_tabStore.Save(_serverKey, snapshot);
			_persistedVersion = version;
		}
	}

	private void OnClipboardServiceChanged(object? sender, EventArgs e)
	{
		Left.NotifyClipboardStateChanged();
		Right.NotifyClipboardStateChanged();
		RefreshCommandStates();
	}

	public Task ShowKeyboardShortcutsAsync() =>
		_dialogService.ShowDialogAsync(this, new KeyboardShortcutsDialogViewModel(IsCompactMenuBarSupported));

	public Task ShowAboutAsync() =>
		_dialogService.ShowDialogAsync(this, new AboutDialogViewModel());

	public IReadOnlyList<MenuItemSpec> BuildMenuBarSpecs()
	{
		var active = ActivePane;
		var hasPath = !string.IsNullOrWhiteSpace(active.CurrentPath);
		var isLocal = CanOpenFilesLocally;
		var isComputerRoot = active.IsComputerRoot;
		var isInlineSearch = active.IsInlineSearchMode;
		var opposite = GetOppositePane(active);
		var oppositeIsComputerRoot = opposite.IsComputerRoot;
		var oppositeIsInlineSearch = opposite.IsInlineSearchMode;
		var hasInAppClipboard = ClipboardService.CurrentInAppPayload is { Paths.Count: > 0 } payload &&
			string.Equals(payload.SourceServerKey, _serverKey, StringComparison.Ordinal);
		var hasPaste = hasInAppClipboard || isLocal;

		var viewChildren = new List<MenuItemSpec>
		{
			new()
			{
				Header = "Refresh",
				IconGlyph = UiIcons.RotateRight,
				InputGestureText = CommandGestures.Refresh,
				IsEnabled = hasPath,
				Command = RefreshCommand,
			},
			new()
			{
				Header = "Sort By",
				IconGlyph = UiIcons.ArrowDownWideShort,
				Children = active.BuildSortByMenuSpecs(),
			},
			MenuItemSpec.Separator(),
			new()
			{
				Header = "Details",
				InputGestureText = CommandGestures.ViewDetails,
				IsCheckable = true,
				IsChecked = active.IsDetailsView,
				Command = ViewDetailsCommand,
			},
			new()
			{
				Header = "Thumbnails",
				InputGestureText = CommandGestures.ViewThumbnails,
				IsCheckable = true,
				IsChecked = active.ViewMode == PaneViewMode.Thumbnails,
				IsEnabled = !isInlineSearch,
				Command = ViewThumbnailsCommand,
			},
			new()
			{
				Header = "Thumbnails (Overlay)",
				InputGestureText = CommandGestures.ViewThumbnailsOverlay,
				IsCheckable = true,
				IsChecked = active.ViewMode == PaneViewMode.ThumbnailsOverlay,
				IsEnabled = !isInlineSearch,
				Command = ViewThumbnailsOverlayCommand,
			},
		};

		if (IsCompactMenuBarSupported)
		{
			viewChildren.Add(MenuItemSpec.Separator());
			viewChildren.Add(new MenuItemSpec
			{
				Header = "Show Menu Bar",
				InputGestureText = CommandGestures.ToggleMenuBar,
				IsCheckable = true,
				IsChecked = ShowMenuBar,
				Command = ToggleMenuBarCommand,
			});
		}

		var themeChildren = Themes.ThemeNames
			.Select(name => new MenuItemSpec
			{
				Header = name,
				IsCheckable = true,
				IsChecked = string.Equals(Themes.ThemeName, name, StringComparison.OrdinalIgnoreCase),
				Command = new ActionCommand<object>(_ => Themes.Save(name)),
			})
			.ToList();

		viewChildren.Add(MenuItemSpec.Separator());
		viewChildren.Add(new MenuItemSpec
		{
			Header = "Theme",
			IconGlyph = UiIcons.Palette,
			Children = themeChildren,
		});

		return
		[
			new MenuItemSpec
			{
				Header = "File",
				Children =
				[
					new MenuItemSpec { Header = "Open", IconGlyph = UiIcons.FolderOpen, InputGestureText = "Enter", IsEnabled = active.HasActivatableItem, Command = OpenFileCommand },
					new MenuItemSpec { Header = "Open With...", IsEnabled = !isComputerRoot && isLocal && active.HasSingleFileSelected, Command = OpenWithCommand },
					new MenuItemSpec { Header = "Edit", IconGlyph = UiIcons.Pen, InputGestureText = "F4", IsEnabled = !isComputerRoot && isLocal && active.HasSingleFileSelected, Command = EditFileCommand },
					new MenuItemSpec { Header = "Preview", IconGlyph = UiIcons.Eye, InputGestureText = "F3", BindNativeGesture = false, IsEnabled = active.HasSingleFileSelected, Command = ShowFloatingPreviewCommand },
					new MenuItemSpec { Header = "Quick View", InputGestureText = CommandGestures.ToggleQuickView, IsCheckable = true, IsChecked = Preview.IsQuickViewOpen, Command = ToggleQuickViewCommand },
					MenuItemSpec.Separator(),
					new MenuItemSpec { Header = "New Folder...", IconGlyph = UiIcons.FolderPlus, InputGestureText = "F7", IsEnabled = !isComputerRoot && !isInlineSearch && hasPath, Command = NewFolderCommand },
					new MenuItemSpec { Header = "New File...", IconGlyph = UiIcons.FileCirclePlus, InputGestureText = "Shift+F4", IsEnabled = !isComputerRoot && !isInlineSearch && isLocal && hasPath, Command = NewFileAndEditCommand },
					MenuItemSpec.Separator(),
					new MenuItemSpec { Header = "Copy to Other Pane", InputGestureText = "F5", IsEnabled = !isComputerRoot && !oppositeIsComputerRoot && !oppositeIsInlineSearch && active.HasActionableItem, Command = CopyFilesCommand },
					new MenuItemSpec { Header = "Move to Other Pane", InputGestureText = "F6", IsEnabled = !isComputerRoot && !oppositeIsComputerRoot && !oppositeIsInlineSearch && active.HasActionableItem, Command = MoveFilesCommand },
					MenuItemSpec.Separator(),
					new MenuItemSpec { Header = "Rename...", IconGlyph = UiIcons.PenToSquare, InputGestureText = CommandGestures.Rename, IsEnabled = !isComputerRoot && active.HasActionableItem, Command = RenameFileCommand },
					new MenuItemSpec { Header = "Delete", IconGlyph = UiIcons.TrashCan, IsDestructive = true, InputGestureText = CommandGestures.Delete, IsEnabled = !isComputerRoot && active.HasActionableItem, Command = DeleteFilesCommand },
					new MenuItemSpec { Header = "Delete Permanently", IconGlyph = UiIcons.TrashCan, IsDestructive = true, InputGestureText = CommandGestures.PermanentDelete, IsEnabled = !isComputerRoot && active.HasActionableItem, Command = PermanentDeleteFilesCommand },
					MenuItemSpec.Separator(),
					new MenuItemSpec { Header = "Properties", IconGlyph = UiIcons.CircleInfo, IsEnabled = active.HasActionableItem, Command = ShowPropertiesCommand },
					MenuItemSpec.Separator(),
					new MenuItemSpec { Header = "Exit", InputGestureText = "Alt+F4", Command = ExitCommand },
				],
			},
			new MenuItemSpec
			{
				Header = "Edit",
				Children =
				[
					new MenuItemSpec { Header = "Cut", IconGlyph = UiIcons.Scissors, InputGestureText = CommandGestures.ClipboardCut, IsEnabled = !isComputerRoot && active.HasActionableItem, Command = ClipboardCutCommand },
					new MenuItemSpec { Header = "Copy", IconGlyph = UiIcons.Copy, InputGestureText = CommandGestures.ClipboardCopy, IsEnabled = !isComputerRoot && active.HasActionableItem, Command = ClipboardCopyCommand },
					new MenuItemSpec { Header = "Paste", IconGlyph = UiIcons.Paste, InputGestureText = CommandGestures.ClipboardPaste, IsEnabled = !isComputerRoot && !isInlineSearch && hasPath && hasPaste, Command = ClipboardPasteCommand },
					new MenuItemSpec { Header = "Move Here (Paste)", InputGestureText = CommandGestures.ClipboardPasteMove, IsEnabled = !isComputerRoot && !isInlineSearch && hasPath && hasPaste, Command = ClipboardPasteMoveCommand },
					MenuItemSpec.Separator(),
					new MenuItemSpec { Header = "Copy Path(s)", InputGestureText = CommandGestures.CopyPaths, IsEnabled = active.HasActionableItem, Command = CopyPathsCommand },
					MenuItemSpec.Separator(),
					new MenuItemSpec { Header = "Select All", InputGestureText = CommandGestures.SelectAll, Command = SelectAllCommand },
					new MenuItemSpec { Header = "Deselect All", InputGestureText = CommandGestures.DeselectAll, Command = DeselectAllCommand },
					new MenuItemSpec { Header = "Invert Selection", InputGestureText = CommandGestures.InvertSelection, Command = InvertSelectionCommand },
					new MenuItemSpec { Header = "Select by Pattern...", InputGestureText = CommandGestures.SelectByPattern, Command = SelectByPatternCommand },
					new MenuItemSpec { Header = "Deselect by Pattern...", InputGestureText = CommandGestures.DeselectByPattern, Command = DeselectByPatternCommand },
					new MenuItemSpec { Header = "Select Same Extension", InputGestureText = CommandGestures.SelectSameExtension, Command = SelectSameExtensionCommand },
				],
			},
			new MenuItemSpec
			{
				Header = "View",
				Children = viewChildren,
			},
			new MenuItemSpec
			{
				Header = "Go",
				Children =
				[
					new MenuItemSpec { Header = "Back", IconGlyph = UiIcons.ArrowLeft, InputGestureText = CommandGestures.NavigateBack, IsEnabled = active.CanGoBack, Command = NavigateBackCommand },
					new MenuItemSpec { Header = "Forward", IconGlyph = UiIcons.ArrowRight, InputGestureText = CommandGestures.NavigateForward, IsEnabled = active.CanGoForward, Command = NavigateForwardCommand },
					MenuItemSpec.Separator(),
					new MenuItemSpec { Header = "Jump to Anywhere...", IconGlyph = UiIcons.MagnifyingGlass, InputGestureText = CommandGestures.JumpToAnywhere, Command = ShowJumpToAnywhereCommand },
					new MenuItemSpec { Header = "Find Files in Pane", IconGlyph = UiIcons.MagnifyingGlass, InputGestureText = CommandGestures.FindFiles, Command = FindFilesCommand },
					new MenuItemSpec { Header = "Full-Text Search in Pane", IconGlyph = UiIcons.MagnifyingGlass, InputGestureText = CommandGestures.FullTextSearch, Command = FullTextSearchCommand },
					new MenuItemSpec { Header = "Reveal in Folder", IconGlyph = UiIcons.FolderOpen, InputGestureText = CommandGestures.RevealInFolder, IsEnabled = isInlineSearch && active.HasActivatableItem, Command = RevealInFolderCommand },
					new MenuItemSpec { Header = "Reveal in Opposite Pane", IconGlyph = UiIcons.ArrowUpRightFromSquare, InputGestureText = CommandGestures.RevealInOppositePane, IsEnabled = isInlineSearch && active.HasActivatableItem, Command = RevealInOppositePaneCommand },
					MenuItemSpec.Separator(),
					new MenuItemSpec { Header = "Folder History...", IconGlyph = UiIcons.ClockRotateLeft, InputGestureText = CommandGestures.History, IsEnabled = active.HasHistory, Command = ShowHistoryCommand },
					new MenuItemSpec { Header = "Edit Path", InputGestureText = CommandGestures.EditPath, Command = EditPathCommand },
					MenuItemSpec.Separator(),
					new MenuItemSpec { Header = "Bookmarks...", IconGlyph = UiIcons.Star, InputGestureText = CommandGestures.ShowBookmarks, Command = ShowBookmarksCommand },
					new MenuItemSpec { Header = "Toggle Bookmark", InputGestureText = CommandGestures.ToggleBookmark, IsEnabled = hasPath, Command = ToggleBookmarkCommand },
					MenuItemSpec.Separator(),
					new MenuItemSpec { Header = "Select Drive (Left Pane)...", IconGlyph = UiIcons.HardDrive, InputGestureText = CommandGestures.LeftDrivePicker, Command = ShowLeftDrivePickerCommand },
					new MenuItemSpec { Header = "Select Drive (Right Pane)...", IconGlyph = UiIcons.HardDrive, InputGestureText = CommandGestures.RightDrivePicker, Command = ShowRightDrivePickerCommand },
					MenuItemSpec.Separator(),
					new MenuItemSpec { Header = "Swap Panes", InputGestureText = CommandGestures.SwapPanes, IsEnabled = CanSwapPanes, Command = SwapPanesCommand },
					new MenuItemSpec { Header = "Open Folder in Opposite Pane", InputGestureText = CommandGestures.OpenFolderInOppositePane, IsEnabled = CanOpenFolderInOppositePane, Command = OpenFolderInOppositePaneCommand },
				],
			},
			new MenuItemSpec
			{
				Header = "Tabs",
				Children =
				[
					new MenuItemSpec { Header = "New Tab", IconGlyph = UiIcons.Plus, InputGestureText = CommandGestures.NewTab, Command = NewTabCommand },
					new MenuItemSpec { Header = "Duplicate Tab", Command = DuplicateTabCommand },
					new MenuItemSpec { Header = "Reopen Closed Tab", InputGestureText = CommandGestures.ReopenClosedTab, IsEnabled = active.CanReopenClosedTab, Command = ReopenClosedTabCommand },
					MenuItemSpec.Separator(),
					new MenuItemSpec { Header = active.ActiveTab.IsPinned ? "Unpin Tab" : "Pin Tab", IconGlyph = UiIcons.Thumbtack, Command = TogglePinTabCommand },
					MenuItemSpec.Separator(),
					new MenuItemSpec { Header = "Close Tab", IconGlyph = UiIcons.Xmark, InputGestureText = CommandGestures.CloseTab, IsEnabled = active.CanCloseActiveTab, Command = CloseTabCommand },
					new MenuItemSpec { Header = "Close Other Tabs", IsEnabled = active.CanCloseOtherTabs(active.ActiveTab), Command = CloseOtherTabsCommand },
					new MenuItemSpec { Header = "Close Tabs to Right", IsEnabled = active.CanCloseTabsToRight(active.ActiveTab), Command = CloseTabsToRightCommand },
					MenuItemSpec.Separator(),
					new MenuItemSpec { Header = "Next Tab", InputGestureText = CommandGestures.NextTab, IsEnabled = active.Tabs.Count > 1, Command = NextTabCommand },
					new MenuItemSpec { Header = "Previous Tab", InputGestureText = CommandGestures.PreviousTab, IsEnabled = active.Tabs.Count > 1, Command = PreviousTabCommand },
					new MenuItemSpec { Header = "Move Tab Left", InputGestureText = CommandGestures.MoveTabLeft, IsEnabled = active.CanMoveActiveTabLeft, Command = MoveTabLeftCommand },
					new MenuItemSpec { Header = "Move Tab Right", InputGestureText = CommandGestures.MoveTabRight, IsEnabled = active.CanMoveActiveTabRight, Command = MoveTabRightCommand },
				],
			},
			new MenuItemSpec
			{
				Header = "Commands",
				Children =
				[
					new MenuItemSpec { Header = "Command Palette...", IconGlyph = UiIcons.MagnifyingGlass, InputGestureText = CommandGestures.Palette, Command = ShowCommandPaletteCommand },
					MenuItemSpec.Separator(),
					new MenuItemSpec { Header = "Open Terminal Here", IconGlyph = UiIcons.Terminal, IsEnabled = !FileSystemPath.IsComputerRoot(active.CurrentPath) && isLocal && hasPath, Command = OpenTerminalHereCommand },
					new MenuItemSpec { Header = "Connection Security...", Command = ShowConnectionSecurityCommand },
					new MenuItemSpec { Header = "Settings...", IconGlyph = UiIcons.Gear, InputGestureText = "F9 / Ctrl+,", Command = OpenSettingsCommand },
				],
			},
			new MenuItemSpec
			{
				Header = "Help",
				Children =
				[
					new MenuItemSpec { Header = "Keyboard Shortcuts...", IconGlyph = UiIcons.Keyboard, Command = ShowKeyboardShortcutsCommand },
					new MenuItemSpec { Header = "About CrabCommander", Command = ShowAboutCommand },
				],
			},
		];
	}

	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}

		SaveTabSession();
		_disposed = true;
		CancelCryptoBannerAutoDismiss();
		UnsubscribeCryptoUpdates(_fileProvider);
		ClipboardService.Changed -= OnClipboardServiceChanged;
		try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }
		_disposeCts.Dispose();
		StopHeartbeatMonitor();
		CancelAutoReconnect();
		DrivePicker.Close();
		JumpToAnywhere.Close();
		JumpToAnywhere.Dispose();
		Left.CancelNavigation();
		Right.CancelNavigation();
		_debounceSaveTimer?.Dispose();
		_checkpointTimer?.Dispose();
		StatusBar.Dispose();
		Left.Dispose();
		Right.Dispose();
		Preview.Dispose();
		if (Thumbnails is not null)
		{
			_ = Thumbnails.DisposeAsync();
		}
		Left.ThumbnailLoader.Dispose();
		Right.ThumbnailLoader.Dispose();
		ThumbnailL1Cache.Dispose();
		ThumbnailCache?.Dispose();
		_serverHandle.Dispose();
	}
}

public class DesignTimeMainViewMode : MainViewModel
{

}
