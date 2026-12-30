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

using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using CrabCommander.Common;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Security;
using CrabCommander.Common.Server;
using CrabCommander.Common.Settings;
using CrabCommander.Common.Updates;
using CrabCommander.UI.Themes;
using CrabCommander.UI.Utils;
using HanumanInstitute.MvvmDialogs;
using ReactiveUI;
using Splat;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reactive.Disposables;
using System.Threading;
using System.Threading.Tasks;

namespace CrabCommander.UI.ViewModels;

public class ServerSelectorViewModel : ViewModelBase, IModalDialogViewModel, IDisposable
{
	public static bool DefaultShowMockServerOption =>
#if DEBUG
		true;
#else
		false;
#endif

	public bool ShowMockServerOption { get; }

	public bool MockServerChecked
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public bool LocalServerChecked
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public bool RemoteServerChecked
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public string SshHost
	{
		get;
		set
		{
			if (string.Equals(field, value, StringComparison.Ordinal))
			{
				return;
			}
			this.RaiseAndSetIfChanged(ref field, value);
			if (!_suppressSandboxRefresh)
			{
				RefreshPerServerSandboxOption();
			}
		}
	} = "localhost";

	public int SshPort
	{
		get;
		set
		{
			if (field == value)
			{
				return;
			}
			this.RaiseAndSetIfChanged(ref field, value);
			if (!_suppressSandboxRefresh)
			{
				RefreshPerServerSandboxOption();
			}
		}
	} = 22;

	public string SshUsername
	{
		get;
		set
		{
			if (string.Equals(field, value, StringComparison.Ordinal))
			{
				return;
			}
			this.RaiseAndSetIfChanged(ref field, value);
			if (!_suppressSandboxRefresh)
			{
				RefreshPerServerSandboxOption();
			}
		}
	} = string.Empty;

	public string SshAuthType
	{
		get;
		set
		{
			this.RaiseAndSetIfChanged(ref field, value);
			this.RaisePropertyChanged(nameof(IsPasswordAuthChecked));
			this.RaisePropertyChanged(nameof(IsPrivateKeyAuthChecked));
		}
	} = "Password";

	public bool IsPasswordAuthChecked
	{
		get => SshAuthType == "Password";
		set
		{
			if (value)
				SshAuthType = "Password";
		}
	}

	public bool IsPrivateKeyAuthChecked
	{
		get => SshAuthType == "PrivateKey";
		set
		{
			if (value)
				SshAuthType = "PrivateKey";
		}
	}

	public string SshPassword
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	} = string.Empty;

	private string _sshPrivateKeyPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "id_rsa");
	public string SshPrivateKeyPath
	{
		get => _sshPrivateKeyPath;
		set
		{
			this.RaiseAndSetIfChanged(ref _sshPrivateKeyPath, value);
			this.RaisePropertyChanged(nameof(PrivateKeyFileExists));
		}
	}

	public bool PrivateKeyFileExists
	{
		get
		{
			if (string.IsNullOrWhiteSpace(SshPrivateKeyPath)) return false;
			return File.Exists(ExpandTilde(SshPrivateKeyPath));
		}
	}

	private static string ExpandTilde(string path)
	{
		if (path.StartsWith("~"))
		{
			return Path.Combine(
				Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
				path.Substring(1).TrimStart('/', '\\')
			);
		}
		return path;
	}

	public string RemoteDirectory
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	} = "~/.crabcommander/";

	public string TargetPlatformOverride
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	} = "Auto-detect";

	public bool SlowLinkMode
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public bool AllowUnsandboxedRemoteThumbnails
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public string[] TargetPlatforms { get; } = { "Auto-detect", "linux-x64", "linux-arm64" };

	private bool _useInProcessLocalProvider = OperatingSystem.IsMacOS();

	internal bool UseInProcessLocalProvider
	{
		get => _useInProcessLocalProvider;
		set
		{
			if (_useInProcessLocalProvider == value)
				return;
			_useInProcessLocalProvider = value;
			this.RaisePropertyChanged();
			this.RaisePropertyChanged(nameof(LocalOptionLabel));
		}
	}

	public string LocalOptionLabel => UseInProcessLocalProvider
		? "Local Filesystem (Browse this machine directly)"
		: "Local Server (Run on this machine)";

	internal static string NormalizeTargetPlatformOverride(string? value, IReadOnlyList<string> allowedPlatforms)
	{
		if (string.IsNullOrWhiteSpace(value))
			return "Auto-detect";

		var trimmed = value.Trim();
		foreach (var platform in allowedPlatforms)
		{
			if (string.Equals(platform, trimmed, StringComparison.OrdinalIgnoreCase))
				return platform;
		}

		return "Auto-detect";
	}

	public string StatusText
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	} = string.Empty;

	public bool IsBusy
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public bool? DialogResult
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public ReactiveCommand<System.Reactive.Unit, System.Reactive.Unit> LaunchCommand { get; }

	public ReactiveCommand<System.Reactive.Unit, System.Reactive.Unit> ManageTrustedHostsCommand { get; }

	public ReactiveCommand<System.Reactive.Unit, System.Reactive.Unit> CheckForUpdatesCommand { get; }

	public ReactiveCommand<System.Reactive.Unit, System.Reactive.Unit> DownloadUpdateCommand { get; }

	public ReactiveCommand<System.Reactive.Unit, System.Reactive.Unit> OpenReleaseNotesCommand { get; }

	public ReactiveCommand<System.Reactive.Unit, System.Reactive.Unit> OpenDownloadedFolderCommand { get; }

	public ReactiveCommand<System.Reactive.Unit, System.Reactive.Unit> DismissUpdateBannerCommand { get; }

	public UpdateAvailableInfo? AvailableUpdate
	{
		get;
		private set
		{
			this.RaiseAndSetIfChanged(ref field, value);
			this.RaisePropertyChanged(nameof(HasUpdateBanner));
			this.RaisePropertyChanged(nameof(UpdateBannerTitle));
		}
	}

	public bool HasUpdateBanner => AvailableUpdate is not null && !_updateBannerDismissed;

	public bool HasUpdateFeedConfigured =>
		!string.IsNullOrWhiteSpace(ReleaseUpdateService.ResolveFeedUrl(_settingsService.Current));

	public string UpdateBannerTitle => AvailableUpdate is null
		? string.Empty
		: $"Update available: {AvailableUpdate.TagName}";

	public string UpdateStatusText
	{
		get;
		private set => this.RaiseAndSetIfChanged(ref field, value);
	} = string.Empty;

	public bool IsCheckingUpdates
	{
		get;
		private set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public bool IsDownloadingUpdate
	{
		get;
		private set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public string? DownloadedUpdatePath
	{
		get;
		private set
		{
			this.RaiseAndSetIfChanged(ref field, value);
			this.RaisePropertyChanged(nameof(HasDownloadedUpdate));
		}
	}

	public bool HasDownloadedUpdate => !string.IsNullOrEmpty(DownloadedUpdatePath);

	private bool _updateBannerDismissed;
	private readonly ReleaseUpdateService _updateService;
	private readonly bool _ownsUpdateService;
	private readonly CancellationTokenSource _lifecycleCts = new();
	private int _disposed;

	private readonly static Common.ILogger Logger = Common.LoggerFactory.CreateLogger();

	[Splat.DependencyInjectionConstructor]
	public ServerSelectorViewModel(IDialogService dialogService)
		: this(dialogService, Locator.Current.GetService<SettingsService>() ?? new SettingsService(), null, null) { }

	public ServerSelectorViewModel(
		IDialogService dialogService,
		SettingsService settingsService,
		bool? showMockServerOption = null,
		ReleaseUpdateService? updateService = null)
	{
		_settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
		_serverPreferences = new ServerPreferencesStore(_settingsService.DbContextFactory);
		_dialogService = dialogService;
		_ownsUpdateService = updateService is null;
		_updateService = updateService ?? new ReleaseUpdateService();
		ShowMockServerOption = showMockServerOption ?? DefaultShowMockServerOption;
		MockServerChecked = ShowMockServerOption;
		LocalServerChecked = !ShowMockServerOption;
		PopulateFromSettings(_settingsService.Current);

		CheckForUpdatesCommand = ReactiveCommand.CreateFromTask(() => CheckForUpdatesAsync(force: true));
		DownloadUpdateCommand = ReactiveCommand.CreateFromTask(DownloadUpdateAsync);
		OpenReleaseNotesCommand = ReactiveCommand.Create(() =>
		{
			var url = AvailableUpdate?.ReleaseNotesUrl;
			if (ReleaseUpdateService.IsAllowedUpdateUri(url))
			{
				OpenShellTarget(url!.Trim());
			}
			else if (!string.IsNullOrWhiteSpace(url))
			{
				Logger.Warn($"Blocked opening release notes with disallowed URI: '{url}'.");
			}
		});
		OpenDownloadedFolderCommand = ReactiveCommand.Create(() =>
		{
			var dir = Path.GetDirectoryName(DownloadedUpdatePath);
			if (!string.IsNullOrWhiteSpace(dir) && System.IO.Directory.Exists(dir))
			{
				OpenShellTarget(dir);
			}
		});
		DismissUpdateBannerCommand = ReactiveCommand.Create(() =>
		{
			_updateBannerDismissed = true;
			this.RaisePropertyChanged(nameof(HasUpdateBanner));
		});

		ManageTrustedHostsCommand = ReactiveCommand.CreateFromTask(async () =>
		{
			await _dialogService.ShowDialogAsync(
				this,
				new TrustedHostsViewModel(CreateTrustedHostKeyStore(), SshHost, SshPort));
		});

		LaunchCommand = ReactiveCommand.CreateFromTask(async () =>
		{
			IsBusy = true;
			StatusText = "Initializing...";
			
			try
			{
				IFileProvider fileProvider;
				IDisposable serverHandle;
				string serverKey;
				if (MockServerChecked)
				{
					if (!ShowMockServerOption)
					{
						throw new InvalidOperationException("Mock server is disabled in Release builds.");
					}

					serverHandle = Disposable.Empty;
					var yamlPath = File.Exists("filesystem.yaml")
						? "filesystem.yaml"
						: Path.Combine(AppContext.BaseDirectory, "filesystem.yaml");
					fileProvider = new InMemoryFileProvider(yamlPath);
					serverKey = ServerScopeKey.Mock;
				}
				else if (LocalServerChecked)
				{
					if (UseInProcessLocalProvider)
					{
						StatusText = "Opening local filesystem...";
						serverHandle = Disposable.Empty;
						fileProvider = new LocalFileProvider();
						serverKey = ServerScopeKey.Local;
					}
					else
					{
						StatusText = "Starting local server...";
						using var loadingVm = ServerLaunchRunner.CreateLocalLoadingDialog(
							"Starting Local Server",
							"Starting local server...",
							ResolveActiveTheme());
						var (localServer, localClient) = await ServerLaunchRunner.RunWithLoadingDialogAsync(
							_dialogService,
							this,
							loadingVm,
							ct => ServerLaunchRunner.StartAndConnectLocalAsync(loadingVm, beforeCreate: null, ct));
						serverHandle = localServer;
						fileProvider = localClient;
						serverKey = ServerScopeKey.Local;
					}
				}
				else if (RemoteServerChecked)
				{
					if (SshAuthType == "PrivateKey" && !PrivateKeyFileExists)
					{
						throw new FileNotFoundException($"Private key file not found at: {SshPrivateKeyPath}");
					}

					StatusText = "Connecting and deploying remote server...";
					var remotePair = await ConnectRemoteWithHostKeyPromptAsync();
					if (remotePair is null)
					{
						return;
					}

					serverHandle = remotePair.Value.Handle;
					fileProvider = remotePair.Value.Client;
					serverKey = ServerScopeKey.ForRemote(SshHost, SshPort, SshUsername);
					_serverPreferences.SetAllowUnsandboxedThumbnails(serverKey, AllowUnsandboxedRemoteThumbnails);
				}
				else
				{
					throw new NotImplementedException();
				}

				if (MockServerChecked)
				{
					StatusText = "Connecting client...";
					await fileProvider.Connect();
				}

				DialogResult = true;

				// Cancel any in-flight background update check before persisting settings and launching MainViewModel.
				CancelLifecycleOperations();

				// Persist last-used values (password intentionally excluded)
				SaveToSettings(_settingsService.Current);
				_settingsService.Save();
				
				dialogService
					.Show(null, new MainViewModel(
						fileProvider,
						serverHandle,
						dialogService,
						_settingsService,
						Locator.Current.GetService<ThemeCatalog>(),
						serverKey,
						alreadyConnected: true));
				
				dialogService.Close(this);
				Dispose();
			}
			catch (OperationCanceledException)
			{
				StatusText = string.Empty;
			}
			catch (Exception ex)
			{
				Logger.Error($"Failed to launch server: {ex}");

				// The dialog is where the failure is read, so the picker does not repeat it:
				// the status line is only what is left if the dialog cannot be shown.
				await ShowFailure(ex);
			}
			finally
			{
				IsBusy = false;
			}
		});

		if (Application.Current is not null && updateService is null)
		{
			_ = CheckForUpdatesAsync(force: false);
		}
	}

	public async Task CheckForUpdatesAsync(bool force, CancellationToken cancellationToken = default)
	{
		if (IsCheckingUpdates || Volatile.Read(ref _disposed) != 0)
		{
			return;
		}

		CancellationToken lifecycleToken;
		try
		{
			lifecycleToken = _lifecycleCts.Token;
		}
		catch (ObjectDisposedException)
		{
			return;
		}

		using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifecycleToken);
		IsCheckingUpdates = true;
		if (force)
		{
			UpdateStatusText = "Checking for updates...";
		}

		try
		{
			var result = await _updateService.CheckForUpdatesAsync(_settingsService.Current, force, cancellationToken: linkedCts.Token);
			if (linkedCts.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
			{
				return;
			}

			if (result.Status == UpdateCheckStatus.UpToDate)
			{
				_settingsService.Current.LastUpdateCheckUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
				if (!string.IsNullOrWhiteSpace(result.UpdatedETag))
				{
					_settingsService.Current.LastUpdateETag = result.UpdatedETag;
				}
				_settingsService.Save();
			}
			else if (result.Status == UpdateCheckStatus.UpdateAvailable)
			{
				_settingsService.Current.LastUpdateCheckUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
				// Clear any previously cached ETag so the next check does not get a 304 Not Modified
				// and falsely assume we are UpToDate while still running the older version.
				_settingsService.Current.LastUpdateETag = string.Empty;
				_settingsService.Save();
			}

			if (result.Status == UpdateCheckStatus.UpdateAvailable && result.Update is not null)
			{
				_updateBannerDismissed = false;
				AvailableUpdate = result.Update;
				UpdateStatusText = string.Empty;
			}
			else if (force)
			{
				UpdateStatusText = result.Message ?? "No updates found.";
			}
		}
		catch (OperationCanceledException)
		{
		}
		catch (Exception ex)
		{
			Logger.Debug($"Update check failed: {ex.Message}");
			if (force && !linkedCts.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
			{
				UpdateStatusText = $"Update check failed: {ex.Message}";
			}
		}
		finally
		{
			IsCheckingUpdates = false;
		}
	}

	private async Task DownloadUpdateAsync()
	{
		if (AvailableUpdate is null || IsDownloadingUpdate || Volatile.Read(ref _disposed) != 0)
		{
			return;
		}

		CancellationToken lifecycleToken;
		try
		{
			lifecycleToken = _lifecycleCts.Token;
		}
		catch (ObjectDisposedException)
		{
			return;
		}

		IsDownloadingUpdate = true;
		DownloadedUpdatePath = null;
		UpdateStatusText = $"Downloading {AvailableUpdate.AssetName}...";
		try
		{
			var lastPercent = -1;
			var progress = new Progress<double>(pct =>
			{
				var percent = (int)Math.Clamp(Math.Round(pct * 100.0), 0, 100);
				if (percent == lastPercent)
				{
					return;
				}
				lastPercent = percent;
				UpdateStatusText = $"Downloading {AvailableUpdate.AssetName}... {percent}%";
			});
			var downloadsDir = ReleaseUpdateService.ResolveDefaultDownloadsDirectory();
			var path = await _updateService.DownloadAndVerifyUpdateAsync(AvailableUpdate, downloadsDir, progress, lifecycleToken);
			if (lifecycleToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
			{
				return;
			}
			DownloadedUpdatePath = path;
			UpdateStatusText = $"Verified (SHA-256) and saved to {path}. Extract to replace your app folder (settings are preserved).";
		}
		catch (OperationCanceledException) when (lifecycleToken.IsCancellationRequested)
		{
		}
		catch (Exception ex)
		{
			Logger.Warn($"Update download/verification failed: {ex.Message}");
			if (!lifecycleToken.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
			{
				UpdateStatusText = $"Update download failed: {ex.Message}";
			}
		}
		finally
		{
			IsDownloadingUpdate = false;
		}
	}

	private void CancelLifecycleOperations()
	{
		try
		{
			_lifecycleCts.Cancel();
		}
		catch (ObjectDisposedException)
		{
		}
	}

	public void Dispose()
	{
		if (Interlocked.Exchange(ref _disposed, 1) != 0)
		{
			return;
		}

		CancelLifecycleOperations();
		_lifecycleCts.Dispose();
		if (_ownsUpdateService)
		{
			_updateService.Dispose();
		}
	}

	private static void OpenShellTarget(string target)
	{
		try
		{
			using var _ = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
		}
		catch (Exception ex)
		{
			Logger.Warn($"Could not open '{target}': {ex.Message}");
		}
	}

	private readonly SettingsService _settingsService;

	private readonly ServerPreferencesStore _serverPreferences;

	private readonly IDialogService _dialogService;

	private bool _suppressSandboxRefresh;

	private string? _lastSandboxLookupKey;

	private void RefreshPerServerSandboxOption()
	{
		if (_serverPreferences is null || string.IsNullOrWhiteSpace(SshHost))
		{
			_lastSandboxLookupKey = null;
			AllowUnsandboxedRemoteThumbnails = false;
			return;
		}

		var key = ServerScopeKey.ForRemote(SshHost, SshPort, SshUsername);
		if (string.Equals(_lastSandboxLookupKey, key, StringComparison.Ordinal))
		{
			return;
		}

		_lastSandboxLookupKey = key;
		AllowUnsandboxedRemoteThumbnails = _serverPreferences.GetAllowUnsandboxedThumbnails(key);
	}

	private FileViewTheme ResolveActiveTheme()
	{
		var catalog = Locator.Current.GetService<ThemeCatalog>() ?? new ThemeCatalog();
		return catalog.Get(catalog.ResolveName(_settingsService.Current.ThemeName));
	}

	private TrustedHostKeyStore CreateTrustedHostKeyStore() =>
		new(_settingsService.DbContextFactory);

	private async Task<(RemoteServerHandle Handle, FileGrpcClient Client)?> ConnectRemoteWithHostKeyPromptAsync()
	{
		string? platformOverride = TargetPlatformOverride == "Auto-detect" ? null : TargetPlatformOverride;
		var endpointSummary = $"{SshUsername}@{SshHost}:{SshPort}";
		var store = CreateTrustedHostKeyStore();
		var knownHosts = new KnownHostsReader();
		var timeouts = ConnectionTimeouts.ForSlowLink(SlowLinkMode);

		while (true)
		{
			try
			{
				using var loadingVm = ServerLaunchRunner.CreateRemoteLoadingDialog(
					"Connecting to Remote Server",
					$"Connecting to {SshHost}...",
					endpointSummary,
					theme: ResolveActiveTheme());
				var tracker = ServerLaunchRunner.CreateRemoteStepTracker(loadingVm);

				return await ServerLaunchRunner.RunWithLoadingDialogAsync(
					_dialogService,
					this,
					loadingVm,
					async ct =>
					{
						RemoteServerHandle? createdHandle = null;
						FileGrpcClient? createdClient = null;
						try
						{
							var verifier = new CompositeSshHostKeyVerifier(store, knownHosts);
							createdHandle = RemoteServerHandle.CreateRemoteServer(
								SshHost,
								SshPort,
								SshUsername,
								SshAuthType == "Password" ? SshPassword : null,
								SshAuthType == "PrivateKey" ? ExpandTilde(SshPrivateKeyPath) : null,
								RemoteDirectory,
								platformOverride,
								onStep: tracker.OnStep,
								cancellationToken: ct,
								allowUnsandboxedThumbnails: AllowUnsandboxedRemoteThumbnails,
								hostKeyVerifier: verifier,
								timeouts: timeouts,
								onCryptoUpdated: snapshot => loadingVm.SetSecuritySummary(snapshot.FormatInlineTransportSummary(), snapshot.Severity));
							tracker.CompleteCurrent();

							ct.ThrowIfCancellationRequested();
							var certName = createdHandle.Certificates.Algorithm == EphemeralCertificateAlgorithm.MlDsa65
								? "ML-DSA-65"
								: "ECDSA P-384";
							tracker.OnStep(ServerLaunchRunner.StepConnectClient, $"Verifying {certName} mTLS heartbeat");
							var uri = new Uri(createdHandle.ConnectionUri);
							createdClient = new FileGrpcClient(
								ChannelHelper.CreateRemoteChannel(uri, createdHandle.Certificates),
								uri.ToString(),
								createdHandle);
							await createdClient.Connect(timeouts.GrpcConnectTimeout, ct);
							var finalCrypto = createdHandle.GetCryptoSnapshot(createdClient.NegotiatedTlsProtocol, createdClient.NegotiatedTlsCipherSuite);
							loadingVm.SetSecuritySummary(finalCrypto.FormatInlineTransportSummary(), finalCrypto.Severity);
							tracker.CompleteCurrent();
							return (createdHandle, createdClient);
						}
						catch (OperationCanceledException)
						{
							tracker.FailCurrent("Cancelled");
							createdClient?.Dispose();
							createdHandle?.Dispose();
							throw;
						}
						catch (Exception ex)
						{
							tracker.FailCurrent(ex.Message);
							createdClient?.Dispose();
							createdHandle?.Dispose();
							throw;
						}
					});
			}
			catch (SshHostKeyUnknownException unknown)
			{
				var prompt = new TrustedHostKeyViewModel(unknown);
				var trusted = await _dialogService.ShowDialogAsync(this, prompt);
				if (trusted != true)
				{
					StatusText = $"Connection aborted: SSH host key for {unknown.Host}:{unknown.Port} was not trusted.";
					return null;
				}

				store.Remember(unknown.Host, unknown.Port, unknown.KeyType, unknown.PublicKeyBlob);
				StatusText = "Host key remembered; reconnecting...";
			}
		}
	}

	/// <summary>
	/// Shows a failed launch in the reusable error dialog, so the user reads the whole failure and
	/// not a line of status text. The picker's own line is left empty while the dialog is up - two
	/// copies of the same failure, one behind the other, is how the line and the dialog came to
	/// disagree - and is filled in only if the dialog cannot be shown at all.
	/// </summary>
	private async Task ShowFailure(Exception ex)
	{
		StatusText = string.Empty;

		try
		{
			var mismatch = ex as SshHostKeyMismatchException;
			var dialog = new ErrorDialogViewModel(
				mismatch is not null ? "SSH Host Key Verification Failed" : "Could not connect to a server",
				mismatch is not null
					? $"SSH host key verification failed for {mismatch.Host}:{mismatch.Port} ({mismatch.ResolvedIp})."
					: LaunchFailure.Summary(LocalServerChecked, RemoteServerChecked),
				LaunchFailure.Describe(ex),
				ErrorCatalog.Classify(ex),
				canQuit: true,
				canRetryOverride: mismatch is not null ? false : null,
				canManageTrustedHosts: mismatch is not null);
			var result = await _dialogService.ShowDialogAsync(this, dialog);

			if (mismatch is not null && dialog.Choice == ErrorDialogChoice.ManageTrustedHosts)
			{
				await _dialogService.ShowDialogAsync(
					this,
					new TrustedHostsViewModel(CreateTrustedHostKeyStore(), mismatch.Host, mismatch.Port));
				return;
			}

			// Quit on the failure dialog means leaving the application, not closing the dialog:
			// the picker is still open behind it, and it is the one thing the user has just said
			// they cannot get past.
			if (result is null)
			{
				RequestShutdown();
			}
		}
		catch (Exception dialogFailure)
		{
			Logger.Error($"Could not show the failure dialog: {dialogFailure}");
			StatusText = $"Error: {LaunchFailure.Describe(ex)}";
		}
	}

	/// <summary>
	/// Leaves the application, which is what Quit asks for. Closing the dialog on its own left the
	/// picker up, so the button read as another OK.
	/// </summary>
	private static void RequestShutdown()
	{
		if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
		{
			desktop.Shutdown();
		}
	}

	private void PopulateFromSettings(UserSettings s)
	{
		_suppressSandboxRefresh = true;
		try
		{
			SshHost = string.IsNullOrEmpty(s.SshHost) ? "localhost" : s.SshHost;
			SshPort = s.SshPort;
			SshUsername = s.SshUsername;
			SshAuthType = s.SshAuthType;
			SshPrivateKeyPath = s.SshPrivateKeyPath;
			RemoteDirectory = s.RemoteDirectory;
			TargetPlatformOverride = NormalizeTargetPlatformOverride(s.TargetPlatformOverride, TargetPlatforms);
			SlowLinkMode = s.SlowLinkMode;
		}
		finally
		{
			_suppressSandboxRefresh = false;
		}

		RefreshPerServerSandboxOption();
	}

	private void SaveToSettings(UserSettings s)
	{
		s.SshHost = SshHost;
		s.SshPort = SshPort;
		s.SshUsername = SshUsername;
		s.SshAuthType = SshAuthType;
		s.SshPrivateKeyPath = SshPrivateKeyPath;
		s.RemoteDirectory = RemoteDirectory;
		s.TargetPlatformOverride = NormalizeTargetPlatformOverride(TargetPlatformOverride, TargetPlatforms);
		s.SlowLinkMode = SlowLinkMode;
		// SshPassword intentionally not saved.
	}
}
