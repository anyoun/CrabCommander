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
using System.Reactive;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.Common.Security;
using CrabCommander.Common.Server;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Commands;
using CrabCommander.UI.Themes;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Google.Protobuf.WellKnownTypes;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CrabCommander.Tests;

[Collection(HeadlessAvaloniaCollection.Name)]
public class ConnectionCryptoUiTests
{
	private readonly HeadlessAvaloniaFixture _avalonia;

	public ConnectionCryptoUiTests(HeadlessAvaloniaFixture avalonia) => _avalonia = avalonia;

	private static ConnectionCryptoSnapshot CreatePqcRemoteSnapshot() =>
		ConnectionCryptoSnapshot.Create(
			isRemote: true,
			new TlsNegotiatedCryptoInfo(
				TransportKind: "TCP (mTLS over SSH tunnel)",
				Protocol: "TLS 1.3",
				CipherSuite: "TLS_AES_256_GCM_SHA384",
				CertificateAlgorithm: EphemeralCertificateAlgorithm.MlDsa65,
				CertificatePinAlgorithm: "SHA-384 SPKI",
				KeyExchangeSummary: "OpenSSL 3.5+ default hybrid PQ groups (e.g., X25519MLKEM768; negotiated group not exposed by .NET 10 SslStream)",
				IsKeyExchangePostQuantum: null),
			new SshNegotiatedCryptoInfo(
				KeyExchangeAlgorithm: "mlkem768x25519-sha256",
				HostKeyAlgorithm: "ssh-ed25519",
				ClientEncryption: "chacha20-poly1305@openssh.com",
				ServerEncryption: "chacha20-poly1305@openssh.com",
				ClientHmac: "implicit",
				ServerHmac: "implicit"));

	private static ConnectionCryptoSnapshot CreateNonPqcRemoteSnapshot() =>
		ConnectionCryptoSnapshot.Create(
			isRemote: true,
			new TlsNegotiatedCryptoInfo(
				TransportKind: "TCP (mTLS over SSH tunnel)",
				Protocol: "TLS 1.3",
				CipherSuite: "TLS_AES_256_GCM_SHA384",
				CertificateAlgorithm: EphemeralCertificateAlgorithm.EcdsaP384,
				CertificatePinAlgorithm: "SHA-384 SPKI",
				KeyExchangeSummary: "AppleCrypto / SecureTransport ECDHE (macOS)",
				IsKeyExchangePostQuantum: false,
				LocalSupportsMlDsa65: true,
				RemoteSupportsMlDsa65: false),
			new SshNegotiatedCryptoInfo(
				KeyExchangeAlgorithm: "curve25519-sha256",
				HostKeyAlgorithm: "ssh-ed25519",
				ClientEncryption: "aes256-gcm@openssh.com",
				ServerEncryption: "aes256-gcm@openssh.com",
				ClientHmac: "implicit",
				ServerHmac: "implicit"));

	private static ConnectionCryptoSnapshot CreateP256RemoteSnapshot() =>
		ConnectionCryptoSnapshot.Create(
			isRemote: true,
			new TlsNegotiatedCryptoInfo(
				TransportKind: "TCP (mTLS over SSH tunnel)",
				Protocol: "TLS 1.3",
				CipherSuite: "TLS_AES_256_GCM_SHA384",
				CertificateAlgorithm: EphemeralCertificateAlgorithm.EcdsaP384,
				CertificatePinAlgorithm: "SHA-384 SPKI",
				KeyExchangeSummary: "Classical ECDHE / OS-managed (hybrid PQ TLS requires OpenSSL 3.5+ on client and server)",
				IsKeyExchangePostQuantum: false,
				LocalSupportsMlDsa65: true,
				RemoteSupportsMlDsa65: false),
			new SshNegotiatedCryptoInfo(
				KeyExchangeAlgorithm: "curve25519-sha256",
				HostKeyAlgorithm: "ecdsa-sha2-nistp256",
				ClientEncryption: "aes256-gcm@openssh.com",
				ServerEncryption: "aes256-gcm@openssh.com",
				ClientHmac: "implicit",
				ServerHmac: "implicit"));

	[Fact]
	public void MainViewModel_ExposesExpectedIconSeverityTooltipAndBannerBehavior()
	{
		// 1. PQC: shield icon, no banner.
		var pqc = CreatePqcRemoteSnapshot();
		using (var vm = CreateViewModelWithSnapshot(pqc))
		{
			Assert.Equal(ConnectionCryptoSeverity.PostQuantum, vm.ConnectionCryptoSeverity);
			Assert.True(vm.HasConnectionCryptoIndicator);
			Assert.Equal("\uf132", vm.ConnectionCryptoIconGlyph);
			Assert.Contains("encrypted", vm.ConnectionCryptoTooltip, StringComparison.OrdinalIgnoreCase);
			Assert.False(vm.ConnectionBanner.IsVisible);
		}

		// 2. Non-PQC: quiet shield icon, auto-dismissing CryptoWarning banner.
		var nonPqc = CreateNonPqcRemoteSnapshot();
		using (var vm = CreateViewModelWithSnapshot(nonPqc, autoDismissDelay: TimeSpan.FromMilliseconds(80)))
		{
			Assert.Equal(ConnectionCryptoSeverity.NonPqcWarning, vm.ConnectionCryptoSeverity);
			Assert.Equal(UiIcons.ShieldHalved, vm.ConnectionCryptoIconGlyph);
			Assert.True(vm.ConnectionBanner.IsVisible);
			Assert.True(vm.ConnectionBanner.IsCryptoWarning);
			Assert.True(vm.ConnectionBanner.CanDismiss);
			Assert.False(vm.ConnectionBanner.ShowReconnectButton);

			var deadline = Environment.TickCount64 + 3000;
			while (vm.ConnectionBanner.IsVisible && Environment.TickCount64 < deadline)
			{
				Thread.Sleep(20);
			}
			Assert.False(vm.ConnectionBanner.IsVisible);
		}

		// 3. NIST P-256: danger warning icon, manual-dismiss-only CryptoDanger banner.
		var p256 = CreateP256RemoteSnapshot();
		using (var vm = CreateViewModelWithSnapshot(p256, autoDismissDelay: TimeSpan.FromMilliseconds(40)))
		{
			Assert.Equal(ConnectionCryptoSeverity.P256Danger, vm.ConnectionCryptoSeverity);
			Assert.Equal("\uf071", vm.ConnectionCryptoIconGlyph);
			Assert.True(vm.ConnectionBanner.IsVisible);
			Assert.True(vm.ConnectionBanner.IsCryptoDanger);
			Assert.True(vm.ConnectionBanner.CanDismiss);
			Assert.Contains("NIST P-256", vm.ConnectionBanner.Title, StringComparison.Ordinal);

			Thread.Sleep(150);
			Assert.True(vm.ConnectionBanner.IsVisible);

			vm.ConnectionBanner.DismissCommand.Execute(Unit.Default).Subscribe();
			Assert.False(vm.ConnectionBanner.IsVisible);
		}
	}

	[Fact]
	public void LoadingDialogViewModel_FormatsSubtleTwoStepSecuritySummary()
	{
		using var loadingVm = ServerLaunchRunner.CreateRemoteLoadingDialog(
			"Connecting to Remote Server",
			"Connecting to prod.example...",
			"alice@prod.example:22",
			theme: FileViewTheme.Dark);

		Assert.True(loadingVm.HasSecuritySummary);
		Assert.Contains("2-step", loadingVm.SecuritySummary, StringComparison.OrdinalIgnoreCase);
		Assert.Contains("SSH", loadingVm.SecuritySummary, StringComparison.Ordinal);
		Assert.Contains("mTLS", loadingVm.SecuritySummary, StringComparison.Ordinal);

		var p256 = CreateP256RemoteSnapshot();
		loadingVm.SetSecuritySummary(p256.FormatInlineTransportSummary(), p256.Severity);
		Assert.Equal(ConnectionCryptoSeverity.P256Danger, loadingVm.SecuritySeverity);
		Assert.Equal("\uf071", loadingVm.SecurityIconGlyph);
		Assert.Contains("P-256", loadingVm.SecuritySummary, StringComparison.Ordinal);
	}

	[Fact]
	public void Render_crypto_ui_screenshots_and_status_bar_mockup()
	{
		var shipDir = Path.Combine(AppContext.BaseDirectory, "themes");
		var themes = new ThemeCatalog(shipDir, userDirectory: null);
		var prevCwd = Environment.CurrentDirectory;

		try
		{
			Environment.CurrentDirectory = AppContext.BaseDirectory;

			_avalonia.OnUiThread(() =>
			{
				// 1. Real MainView + Option C Non-PQC (amber) and P-256 (red) banners.
				var nonPqc = CreateNonPqcRemoteSnapshot();
				using (var vm = CreateViewModelWithSnapshot(nonPqc, themes, TimeSpan.FromMinutes(10)))
				{
					vm.Themes.Preview("dark");
					var view = ShowMainView(vm);
					AssertValidScreenshot(MainUiScreenshotTests.CaptureWindow(view, "ui-banner-non-pqc", "crypto-ui-preview"));
					view.Close();
				}

				var p256 = CreateP256RemoteSnapshot();
				using (var vm = CreateViewModelWithSnapshot(p256, themes, TimeSpan.FromMinutes(10)))
				{
					vm.Themes.Preview("dark");
					var view = ShowMainView(vm);
					AssertValidScreenshot(MainUiScreenshotTests.CaptureWindow(view, "ui-banner-p256", "crypto-ui-preview"));
					view.Close();
				}

				// 2. Real ConnectionSecurityDialogView (buried 2-step SSH + mTLS details modal).
				var secVm = new ConnectionSecurityDialogViewModel(p256);
				var secWindow = new ConnectionSecurityDialogView
				{
					DataContext = secVm,
					RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark,
				};
				secWindow.Show();
				DrainUi();
				AssertValidScreenshot(MainUiScreenshotTests.CaptureWindow(secWindow, "ui-security-details-dialog", "crypto-ui-preview"));
				secWindow.Close();

				// 3. Real LoadingDialogView (connection window) in PQC and Non-PQC states.
				using (var loadingPqc = ServerLaunchRunner.CreateRemoteLoadingDialog(
					"Connecting to Remote Server",
					"Connecting to prod.example...",
					"alice@prod.example:22",
					theme: FileViewTheme.Dark))
				{
					loadingPqc.CompleteStep(ServerLaunchRunner.StepSshConnect, "alice@prod.example:22 · KEX: mlkem768x25519-sha256");
					loadingPqc.CompleteStep(ServerLaunchRunner.StepDetectPlatform, "Target platform: linux-x64");
					loadingPqc.CompleteStep(ServerLaunchRunner.StepPrepareBinary, "Remote binary matches local build");
					loadingPqc.StartStep(ServerLaunchRunner.StepStartServer, "Launching remote server");
					var pqcSnap = CreatePqcRemoteSnapshot();
					loadingPqc.SetSecuritySummary(pqcSnap.FormatInlineTransportSummary(), pqcSnap.Severity);

					var win = new LoadingDialogView { DataContext = loadingPqc };
					win.Show();
					DrainUi();
					AssertValidScreenshot(MainUiScreenshotTests.CaptureWindow(win, "ui-connection-window-pqc", "crypto-ui-preview"));
					win.Close();
				}

				using (var loadingNonPqc = ServerLaunchRunner.CreateRemoteLoadingDialog(
					"Connecting to Remote Server",
					"Connecting to legacy-ubuntu22.local...",
					"alice@legacy-ubuntu22.local:22",
					theme: FileViewTheme.Dark))
				{
					loadingNonPqc.CompleteStep(ServerLaunchRunner.StepSshConnect, "alice@legacy-ubuntu22.local:22 · KEX: curve25519-sha256");
					loadingNonPqc.CompleteStep(ServerLaunchRunner.StepDetectPlatform, "Target platform: linux-arm64");
					loadingNonPqc.CompleteStep(ServerLaunchRunner.StepPrepareBinary, "Remote binary matches local build");
					loadingNonPqc.CompleteStep(ServerLaunchRunner.StepStartServer, "Tunnel ready on 127.0.0.1:49210");
					loadingNonPqc.StartStep(ServerLaunchRunner.StepConnectClient, "Verifying ECDSA P-384 mTLS heartbeat");
					loadingNonPqc.SetSecuritySummary(nonPqc.FormatInlineTransportSummary(), nonPqc.Severity);

					var win = new LoadingDialogView { DataContext = loadingNonPqc };
					win.Show();
					DrainUi();
					AssertValidScreenshot(MainUiScreenshotTests.CaptureWindow(win, "ui-connection-window-non-pqc", "crypto-ui-preview"));
					win.Close();
				}

				// 4. Mockup of the bottom status bar above the F3..Alt+F4 strip across all 3 icon states.
				AssertValidScreenshot(RenderStatusBarMockupWindow());
				return true;
			});
		}
		finally
		{
			Environment.CurrentDirectory = prevCwd;
		}
	}

	private static MainUiScreenshotTests.CapturedScreenshot RenderStatusBarMockupWindow()
	{
		var faFont = new FontFamily("avares://UI/Assets/Fonts/fa-solid-900.ttf#Font Awesome 6 Free Solid");
		var nunitoFont = new FontFamily("avares://UI/Assets/Fonts/Nunito-Regular.ttf#Nunito");

		Border BuildMockupRow(string heading, string hostLabel, string iconGlyph, Color iconColor, string tooltipPreview)
		{
			var statusBar = new Border
			{
				Background = Brush.Parse("#1F232A"),
				BorderBrush = Brush.Parse("#343A46"),
				BorderThickness = new Thickness(0, 1, 0, 1),
				Height = 30,
				Padding = new Thickness(10, 0),
				Child = new Grid
				{
					ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto,Auto"),
					Children =
					{
						new StackPanel
						{
							Orientation = Orientation.Horizontal,
							Spacing = 6,
							VerticalAlignment = VerticalAlignment.Center,
							Children =
							{
								new Border
								{
									Width = 8,
									Height = 8,
									CornerRadius = new CornerRadius(4),
									Background = Brush.Parse("#4ADE80"),
									VerticalAlignment = VerticalAlignment.Center,
								},
								new TextBlock
								{
									Text = hostLabel,
									Foreground = Brush.Parse("#E5E7EB"),
									FontFamily = nunitoFont,
									FontSize = 12,
									VerticalAlignment = VerticalAlignment.Center,
								},
							},
						},
						new Border
						{
							[Grid.ColumnProperty] = 1,
							Margin = new Thickness(8, 0, 0, 0),
							Padding = new Thickness(5, 2),
							CornerRadius = new CornerRadius(4),
							Background = iconColor == Color.Parse("#C62828") || iconColor == Color.Parse("#F87171")
								? Brush.Parse("#2AF87171")
								: iconColor == Color.Parse("#F59E0B")
									? Brush.Parse("#24F59E0B")
									: Brushes.Transparent,
							VerticalAlignment = VerticalAlignment.Center,
							Child = new TextBlock
							{
								Text = iconGlyph,
								FontFamily = faFont,
								FontSize = 12.5,
								Foreground = new SolidColorBrush(iconColor),
								VerticalAlignment = VerticalAlignment.Center,
							},
						},
						new TextBlock
						{
							[Grid.ColumnProperty] = 2,
							Text = "3 dirs, 14 files · 147.1 MB",
							Foreground = Brush.Parse("#9CA3AF"),
							FontFamily = nunitoFont,
							FontSize = 11.5,
							Margin = new Thickness(14, 0, 0, 0),
							VerticalAlignment = VerticalAlignment.Center,
						},
						new TextBlock
						{
							[Grid.ColumnProperty] = 3,
							Text = "Hidden: off",
							Foreground = Brush.Parse("#9CA3AF"),
							FontFamily = nunitoFont,
							FontSize = 11.5,
							Margin = new Thickness(0, 0, 14, 0),
							VerticalAlignment = VerticalAlignment.Center,
						},
						new TextBlock
						{
							[Grid.ColumnProperty] = 4,
							Text = "Free: 142.8 GB / 500 GB",
							Foreground = Brush.Parse("#9CA3AF"),
							FontFamily = nunitoFont,
							FontSize = 11.5,
							VerticalAlignment = VerticalAlignment.Center,
						},
					},
				},
			};

			var fKeyBar = new Grid
			{
				ColumnDefinitions = new ColumnDefinitions("*,*,*,*,*,*,*,*"),
				Children =
				{
					BuildFKey("F3 View", 0),
					BuildFKey("F4 Edit", 1),
					BuildFKey("F5 Copy", 2),
					BuildFKey("F6 Move", 3),
					BuildFKey("F7 NewFolder", 4),
					BuildFKey("F8 Delete", 5),
					BuildFKey("F9 Settings", 6),
					BuildFKey("Alt+F4 Exit", 7),
				},
			};

			var tooltipCard = new Border
			{
				HorizontalAlignment = HorizontalAlignment.Left,
				Margin = new Thickness(120, 0, 0, 4),
				Padding = new Thickness(8, 4),
				CornerRadius = new CornerRadius(4),
				Background = Brush.Parse("#2B303B"),
				BorderBrush = Brush.Parse("#4B5563"),
				BorderThickness = new Thickness(1),
				Child = new TextBlock
				{
					Text = $"Hover tooltip: \"{tooltipPreview}\"",
					Foreground = Brush.Parse("#D1D5DB"),
					FontFamily = nunitoFont,
					FontSize = 11,
				},
			};

			return new Border
			{
				BorderBrush = Brush.Parse("#343A46"),
				BorderThickness = new Thickness(1),
				CornerRadius = new CornerRadius(6),
				Padding = new Thickness(10),
				Background = Brush.Parse("#16191F"),
				Child = new StackPanel
				{
					Spacing = 6,
					Children =
					{
						new TextBlock
						{
							Text = heading,
							Foreground = Brush.Parse("#F3F4F6"),
							FontFamily = nunitoFont,
							FontSize = 12.5,
							FontWeight = FontWeight.SemiBold,
						},
						tooltipCard,
						new StackPanel
						{
							Spacing = 0,
							Children = { statusBar, fKeyBar },
						},
					},
				},
			};
		}

		static Button BuildFKey(string label, int col) => new()
		{
			[Grid.ColumnProperty] = col,
			Content = label,
			HorizontalAlignment = HorizontalAlignment.Stretch,
			HorizontalContentAlignment = HorizontalAlignment.Center,
			Focusable = false,
			FontSize = 12,
			Padding = new Thickness(4, 5),
		};

		var window = new Window
		{
			Title = "Status Bar Security Icon Mockup",
			Width = 880,
			SizeToContent = SizeToContent.Height,
			Background = Brush.Parse("#111318"),
			RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark,
			Content = new StackPanel
			{
				Margin = new Thickness(16),
				Spacing = 12,
				Children =
				{
					new TextBlock
					{
						Text = "Status Bar Security Indicator Mockup — Normal PQC vs Non-PQC vs NIST P-256",
						Foreground = Brush.Parse("#F9FAFB"),
						FontFamily = nunitoFont,
						FontSize = 15,
						FontWeight = FontWeight.SemiBold,
					},
					BuildMockupRow(
						"1. Normal PQC (ML-DSA-65 + mlkem768x25519-sha256) — small shield icon only",
						"SSH: prod.example",
						"\uf132",
						Color.Parse("#9CA3AF"),
						"Connection to server is encrypted (post-quantum). Click for details."),
					BuildMockupRow(
						"2. Non-PQC Fallback (ECDSA P-384 / classical KEX) — amber warning icon",
						"SSH: ubuntu-22.local",
						"\uf071",
						Color.Parse("#F59E0B"),
						"Connection to server is encrypted (non-PQC fallback). Click for details."),
					BuildMockupRow(
						"3. Weakened NIST P-256 Detected (SSH ecdsa-sha2-nistp256) — red warning icon",
						"SSH: legacy-host",
						"\uf071",
						Color.Parse("#F87171"),
						"Connection to server is encrypted using NIST P-256 (weakened curve). Click for details."),
				},
			},
		};

		window.Show();
		DrainUi();
		var shot = MainUiScreenshotTests.CaptureWindow(window, "ui-statusbar-mockup", "crypto-ui-preview");
		window.Close();
		return shot;
	}

	[Fact]
	public void ConnectionSecurityDialogViewModel_FormatsRowsHeadlinesAndClosesCleanly()
	{
		var pqc = new ConnectionSecurityDialogViewModel(CreatePqcRemoteSnapshot());
		Assert.True(pqc.IsRemote);
		Assert.True(pqc.HasTls);
		Assert.True(pqc.IsPostQuantum);
		Assert.False(pqc.HasWarnings);
		Assert.Equal("\uf132", pqc.IconGlyph);
		Assert.Equal("Step 2 — Ephemeral mTLS (gRPC channel)", pqc.MtlsSectionTitle);
		Assert.Contains("post-quantum", pqc.Headline, StringComparison.OrdinalIgnoreCase);
		Assert.Equal(4, pqc.SshRows.Count);
		Assert.Equal(6, pqc.TlsRows.Count);
		Assert.Contains(pqc.SshRows, r => r.Label == "Key exchange" && r.Value.Contains("mlkem768x25519-sha256", StringComparison.Ordinal));
		Assert.Contains(pqc.TlsRows, r => r.Label == "mTLS certificates" && r.Value.Contains("ML-DSA-65", StringComparison.Ordinal));

		var p256 = new ConnectionSecurityDialogViewModel(CreateP256RemoteSnapshot());
		Assert.True(p256.IsP256Danger);
		Assert.True(p256.HasWarnings);
		Assert.Equal("\uf071", p256.IconGlyph);
		Assert.Contains("NIST P-256", p256.Headline, StringComparison.Ordinal);
		Assert.Contains("ecdsa-sha2-nistp256", p256.FullReportText, StringComparison.Ordinal);

		var closeRaised = false;
		p256.RequestClose += (_, _) => closeRaised = true;
		p256.CloseCommand.Execute(Unit.Default).Subscribe();
		Assert.True(p256.DialogResult);
		Assert.True(closeRaised);

		var localSnapshot = ConnectionCryptoSnapshot.Create(
			isRemote: false,
			new TlsNegotiatedCryptoInfo(
				TransportKind: "Unix domain socket (mTLS)",
				Protocol: "TLS 1.3",
				CipherSuite: "TLS_AES_256_GCM_SHA384",
				CertificateAlgorithm: EphemeralCertificateAlgorithm.EcdsaP384,
				CertificatePinAlgorithm: "SHA-384 SPKI",
				KeyExchangeSummary: "Classical ECDHE",
				IsKeyExchangePostQuantum: false));
		var localVm = new ConnectionSecurityDialogViewModel(localSnapshot);
		Assert.False(localVm.IsRemote);
		Assert.True(localVm.IsNonPqcWarning);
		Assert.Empty(localVm.SshRows);
		Assert.Equal("Ephemeral mTLS (gRPC channel)", localVm.MtlsSectionTitle);

		var unknownVm = new ConnectionSecurityDialogViewModel(ConnectionCryptoSnapshot.Unknown);
		Assert.False(unknownVm.IsRemote);
		Assert.False(unknownVm.HasTls);
		Assert.Empty(unknownVm.SshRows);
		Assert.Empty(unknownVm.TlsRows);
		Assert.Contains("No active", unknownVm.Headline, StringComparison.Ordinal);
	}

	[Fact]
	public void MainViewModel_RegistersShowConnectionSecurityCommand_AndBannerDetailsOpensDialog()
	{
		var nonPqc = CreateNonPqcRemoteSnapshot();
		var dialogs = new CapturingDialogService(_ => true);
		using var vm = CreateViewModelWithSnapshot(nonPqc, autoDismissDelay: TimeSpan.FromMinutes(10), dialogService: dialogs);

		var descriptor = vm.Commands.Find(CommandIds.ShowConnectionSecurity);
		Assert.NotNull(descriptor);
		descriptor!.Command.Execute(null);
		vm.ShowConnectionSecurityCommand.Execute(null);
		vm.ConnectionBanner.ShowDetailsCommand.Execute(Unit.Default).Subscribe();

		var shown = dialogs.ShownDialogs.OfType<ConnectionSecurityDialogViewModel>().ToList();
		Assert.Equal(3, shown.Count);
		Assert.All(shown, d => Assert.Equal(nonPqc, d.Snapshot));
	}

	[Fact]
	public void MainViewModel_AutoReconnectAndManualRestart_ShowCryptoBannerAndClearStaleDisconnectedBanner()
	{
		// 1. Auto-reconnect on non-PQC keeps Reconnected visible until timer completes, then shows CryptoWarning.
		var nonPqc = CreateNonPqcRemoteSnapshot();
		using (var vm = CreateViewModelWithSnapshot(nonPqc, autoDismissDelay: TimeSpan.FromMinutes(10)))
		{
			vm.ConnectionBanner.DismissCommand.Execute(Unit.Default).Subscribe();
			Assert.False(vm.ConnectionBanner.IsVisible);

			vm.ConnectionBanner.SetAttemptingNow("Reconnecting to remote server", "Attempt 1 of 3...");
			vm.Reattach(CreateFakeFileProvider());
			vm.ConnectionBanner.SetReconnected();

			Assert.True(vm.ConnectionBanner.IsReconnected);
			Assert.False(vm.ConnectionBanner.IsCryptoWarning);

			// Heartbeat arriving while "Reconnected" is shown must not clobber it prematurely.
			vm.RefreshConnectionCrypto();
			Assert.True(vm.ConnectionBanner.IsReconnected);

			vm.CompleteReconnectedBanner();
			Assert.True(vm.ConnectionBanner.IsVisible);
			Assert.True(vm.ConnectionBanner.IsCryptoWarning);
		}

		// 2. Auto-reconnect on NIST P-256 restores CryptoDanger once Reconnected hides.
		var p256 = CreateP256RemoteSnapshot();
		using (var vm = CreateViewModelWithSnapshot(p256, autoDismissDelay: TimeSpan.FromMinutes(10)))
		{
			vm.ConnectionBanner.DismissCommand.Execute(Unit.Default).Subscribe();
			vm.ConnectionBanner.SetAttemptingNow("Reconnecting to remote server", "Attempt 1 of 3...");
			vm.Reattach(CreateFakeFileProvider());
			vm.ConnectionBanner.SetReconnected();
			vm.CompleteReconnectedBanner();

			Assert.True(vm.ConnectionBanner.IsVisible);
			Assert.True(vm.ConnectionBanner.IsCryptoDanger);
		}

		// 3. Manual restart clears stale Disconnected banner and restores non-PQC / P-256 notice (or hides for PQC).
		using (var vm = CreateViewModelWithSnapshot(p256, autoDismissDelay: TimeSpan.FromMinutes(10)))
		{
			vm.ConnectionBanner.SetDisconnected("Disconnected from remote server.");
			Assert.True(vm.ConnectionBanner.IsDisconnected);

			vm.ReattachAfterManualRestart(CreateFakeFileProvider());
			Assert.False(vm.ConnectionBanner.IsDisconnected);
			Assert.True(vm.ConnectionBanner.IsVisible);
			Assert.True(vm.ConnectionBanner.IsCryptoDanger);
		}

		var pqc = CreatePqcRemoteSnapshot();
		using (var vm = CreateViewModelWithSnapshot(pqc, autoDismissDelay: TimeSpan.FromMinutes(10)))
		{
			vm.ConnectionBanner.SetDisconnected("Disconnected from remote server.");
			vm.ReattachAfterManualRestart(CreateFakeFileProvider());
			Assert.False(vm.ConnectionBanner.IsVisible);
		}
	}

	[Fact]
	public void ConnectionSecurityDialogAndServerSelector_ReflectInProcessLocalFilesystemMode()
	{
		var dialogVm = new ConnectionSecurityDialogViewModel(ConnectionCryptoSnapshot.Unknown);
		Assert.Equal(ConnectionCryptoSeverity.None, dialogVm.Severity);
		Assert.Equal("\uf05a", dialogVm.IconGlyph);
		Assert.False(dialogVm.HasWarnings);
		Assert.Contains("in-process local filesystem", dialogVm.Subtitle, StringComparison.OrdinalIgnoreCase);

		var dbPath = Path.Combine(Path.GetTempPath(), $"CrabCommander.Test.{Guid.NewGuid():N}.db");
		try
		{
			var settings = new SettingsService(() =>
			{
				var opts = new DbContextOptionsBuilder<SettingsDbContext>()
					.UseSqlite($"Data Source={dbPath}")
					.Options;
				return new SettingsDbContext(opts);
			});
			settings.Load();

			using var selectorVm = new ServerSelectorViewModel(new DialogService(), settings);
			var changedProperties = new List<string?>();
			selectorVm.PropertyChanged += (_, e) => changedProperties.Add(e.PropertyName);

			selectorVm.UseInProcessLocalProvider = true;
			Assert.Equal("Local Filesystem (Browse this machine directly)", selectorVm.LocalOptionLabel);

			changedProperties.Clear();
			selectorVm.UseInProcessLocalProvider = false;
			Assert.Equal("Local Server (Run on this machine)", selectorVm.LocalOptionLabel);
			Assert.Contains(nameof(ServerSelectorViewModel.LocalOptionLabel), changedProperties);

			changedProperties.Clear();
			selectorVm.UseInProcessLocalProvider = true;
			Assert.Equal("Local Filesystem (Browse this machine directly)", selectorVm.LocalOptionLabel);
			Assert.Contains(nameof(ServerSelectorViewModel.LocalOptionLabel), changedProperties);
		}
		finally
		{
			try { File.Delete(dbPath); } catch { }
			try { File.Delete(dbPath + "-shm"); } catch { }
			try { File.Delete(dbPath + "-wal"); } catch { }
		}
	}

	private static void AssertValidScreenshot(MainUiScreenshotTests.CapturedScreenshot shot)
	{
		Assert.True(File.Exists(shot.SavedPath), $"Screenshot file was not written: {shot.SavedPath}");
		Assert.True(new FileInfo(shot.SavedPath).Length > 0, $"Screenshot file is empty: {shot.SavedPath}");
		Assert.True(shot.Width > 0 && shot.Height > 0, $"Screenshot has invalid dimensions {shot.Width}x{shot.Height}");
		Assert.True(shot.CountDistinctColors(new Rect(0, 0, shot.Width, shot.Height)) >= 4, $"Screenshot appears blank: {shot.SavedPath}");
	}

	private static FakeFileProvider CreateFakeFileProvider()
	{
		var now = Timestamp.FromDateTime(new DateTime(2026, 12, 12, 12, 0, 0, DateTimeKind.Utc));
		return new FakeFileProvider(
		[
			new FileOrDirectory { Name = "Documents", FullPath = "/Documents", LastWriteTime = now, Directory = new CrabCommander.Directory() },
			new FileOrDirectory { Name = "src", FullPath = "/src", LastWriteTime = now, Directory = new CrabCommander.Directory() },
			new FileOrDirectory { Name = "notes.txt", FullPath = "/notes.txt", LastWriteTime = now, File = new PlainFile { SizeBytes = 1024 } },
			new FileOrDirectory { Name = "archive.tar.zst", FullPath = "/archive.tar.zst", LastWriteTime = now, File = new PlainFile { SizeBytes = 4096 } },
		]);
	}

	private static MainViewModel CreateViewModelWithSnapshot(
		ConnectionCryptoSnapshot snapshot,
		ThemeCatalog? themes = null,
		TimeSpan? autoDismissDelay = null,
		IDialogService? dialogService = null)
	{
		var provider = CreateFakeFileProvider();
		var handle = new StubCryptoHandle(snapshot);
		var vm = new MainViewModel(
			provider,
			handle,
			dialogService ?? new DialogService(),
			settingsService: null,
			themeCatalog: themes,
			serverKey: "ssh:test@example",
			alreadyConnected: false);
		if (autoDismissDelay.HasValue)
		{
			vm.NonPqcBannerAutoDismissDelay = autoDismissDelay.Value;
		}
		vm.HandleConnectionResult(Task.CompletedTask);
		return vm;
	}

	private static MainView ShowMainView(MainViewModel vm)
	{
		var view = new MainView
		{
			DataContext = vm,
			Width = 960,
			Height = 520,
			RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark,
		};
		view.Show();
		DrainUi();
		return view;
	}

	private static void DrainUi()
	{
		for (var i = 0; i < 4; i++)
		{
			Dispatcher.UIThread.RunJobs();
			AvaloniaHeadlessPlatform.ForceRenderTimerTick();
			Dispatcher.UIThread.RunJobs();
		}
	}

	private sealed class StubCryptoHandle(ConnectionCryptoSnapshot snapshot) : IServerCryptoInfo, IDisposable
	{
		public ConnectionCryptoSnapshot GetCryptoSnapshot(string? negotiatedTlsProtocol = null, string? negotiatedTlsCipherSuite = null) => snapshot;
		public void Dispose() { }
	}

	private sealed class CapturingDialogService(Func<IModalDialogViewModel, bool?> onShow) : IDialogService
	{
		private readonly IDialogService _inner = new DialogService();

		public List<object> ShownDialogs { get; } = [];
		public IDialogManager DialogManager => _inner.DialogManager;

		public void Show(INotifyPropertyChanged? ownerViewModel, INotifyPropertyChanged viewModel) => ShownDialogs.Add(viewModel);
		public void Show<T>(INotifyPropertyChanged? ownerViewModel, INotifyPropertyChanged viewModel) => ShownDialogs.Add(viewModel);

		public Task<bool?> ShowDialogAsync(INotifyPropertyChanged? ownerViewModel, IModalDialogViewModel viewModel)
		{
			ShownDialogs.Add(viewModel);
			return Task.FromResult(onShow(viewModel));
		}

		public Task<bool?> ShowDialogAsync<T>(INotifyPropertyChanged? ownerViewModel, IModalDialogViewModel viewModel)
		{
			ShownDialogs.Add(viewModel);
			return Task.FromResult(onShow(viewModel));
		}

		public bool Activate(INotifyPropertyChanged viewModel) => false;
		public bool Close(INotifyPropertyChanged viewModel) => false;
		public object CreateViewModel(System.Type type) => _inner.CreateViewModel(type);
		public TViewModel CreateViewModel<TViewModel>() => _inner.CreateViewModel<TViewModel>();
	}
}
