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
using System.Linq;
using System.Reactive.Disposables;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.Common.Security;
using CrabCommander.Common.Server;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Utils;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Google.Protobuf.WellKnownTypes;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CrabCommander.Tests;

public class StatusBarViewModelTests
{
	private static readonly Timestamp FixedTime =
		Timestamp.FromDateTime(new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc));

	private static FileOrDirectory MakeDir(string name, string fullPath = "/workspace") => new()
	{
		Name = name,
		FullPath = $"{fullPath.TrimEnd('/')}/{name}",
		LastWriteTime = FixedTime,
		Directory = new CrabCommander.Directory(),
	};

	private static FileOrDirectory MakeFile(string name, long sizeBytes, string fullPath = "/workspace") => new()
	{
		Name = name,
		FullPath = $"{fullPath.TrimEnd('/')}/{name}",
		LastWriteTime = FixedTime,
		File = new PlainFile { SizeBytes = sizeBytes },
	};

	private static MainViewModel CreateViewModel(
		IFileProvider? provider = null,
		IDisposable? serverHandle = null,
		IDialogService? dialogService = null,
		SettingsService? settingsService = null,
		string? serverKey = ServerScopeKey.Local) =>
		new(
			provider ?? new FakeFileProvider([]),
			serverHandle ?? Disposable.Empty,
			dialogService ?? new DialogService(),
			settingsService,
			themeCatalog: null,
			serverKey: serverKey,
			alreadyConnected: true);

	private static void WaitUntil(Func<bool> condition, int timeoutMs = 4000)
	{
		var deadline = Environment.TickCount64 + timeoutMs;
		while (Environment.TickCount64 < deadline)
		{
			if (condition())
			{
				return;
			}

			Thread.Sleep(10);
		}

		Assert.True(condition(), $"Condition was not met within {timeoutMs}ms.");
	}

	[Theory]
	[InlineData(ServerScopeKey.Local, "Local")]
	[InlineData(ServerScopeKey.Mock, "Mock")]
	[InlineData("ssh://user@host:22", "SSH: user@host")]
	[InlineData("ssh://host:2222", "SSH: host:2222")]
	[InlineData("ssh://alice@example.org:2222", "SSH: alice@example.org:2222")]
	public void ConnectionTargetFormatting_CoversLocalMockAndSshTargets(string serverKey, string expected)
	{
		using var vm = CreateViewModel(serverKey: serverKey);

		Assert.Equal(expected, vm.StatusBar.ConnectionTargetText);
		Assert.Equal(expected, vm.StatusBar.ConnectionLabel);
		Assert.Equal(StatusBarConnectionState.Connected, vm.StatusBar.ConnectionState);
		Assert.True(vm.StatusBar.IsConnected);
		Assert.False(vm.StatusBar.IsReconnecting);
		Assert.False(vm.StatusBar.IsDisconnected);
	}

	[Fact]
	public void ConnectionState_TracksReconnectingDisconnectedAndRecovered()
	{
		using var vm = CreateViewModel(serverKey: "ssh://alice@prod:2222");
		var target = "SSH: alice@prod:2222";

		Assert.Equal(target, vm.StatusBar.ConnectionLabel);

		vm.ConnectionBanner.SetReconnecting(1, 3, TimeSpan.FromSeconds(2), "Connection lost");
		Assert.Equal(StatusBarConnectionState.Reconnecting, vm.StatusBar.ConnectionState);
		Assert.True(vm.StatusBar.IsReconnecting);
		Assert.False(vm.StatusBar.IsDisconnected);
		Assert.Equal($"{target} · Reconnecting", vm.StatusBar.ConnectionLabel);

		vm.ConnectionBanner.SetDisconnected("Disconnected", "Timed out");
		Assert.Equal(StatusBarConnectionState.Disconnected, vm.StatusBar.ConnectionState);
		Assert.True(vm.StatusBar.IsDisconnected);
		Assert.False(vm.StatusBar.IsReconnecting);
		Assert.Equal($"{target} · Disconnected", vm.StatusBar.ConnectionLabel);

		vm.ConnectionBanner.Hide();
		Assert.Equal(StatusBarConnectionState.Connected, vm.StatusBar.ConnectionState);
		Assert.True(vm.StatusBar.IsConnected);
		Assert.Equal(target, vm.StatusBar.ConnectionLabel);
	}

	[Fact]
	public void CryptoIndicators_ForwardAllSeveritiesQuietly()
	{
		// None
		using (var vm = CreateViewModel())
		{
			Assert.False(vm.StatusBar.HasCryptoIndicator);
			Assert.Equal(ConnectionCryptoSeverity.None, vm.StatusBar.CryptoSeverity);
			Assert.False(vm.StatusBar.IsCryptoPostQuantum);
			Assert.False(vm.StatusBar.IsCryptoWarning);
			Assert.False(vm.StatusBar.IsCryptoDanger);
			Assert.Same(vm.ShowConnectionSecurityCommand, vm.StatusBar.ShowConnectionSecurityCommand);
		}

		// PostQuantum
		var pqcSnapshot = ConnectionCryptoSnapshot.Create(
			isRemote: true,
			new TlsNegotiatedCryptoInfo(
				"TCP (mTLS over SSH tunnel)",
				"TLS 1.3",
				"TLS_AES_256_GCM_SHA384",
				EphemeralCertificateAlgorithm.MlDsa65,
				"SHA-384 SPKI",
				"X25519MLKEM768",
				IsKeyExchangePostQuantum: true),
			new SshNegotiatedCryptoInfo("mlkem768x25519-sha256", "ssh-ed25519", "chacha20", "chacha20", "implicit", "implicit"));
		using (var handle = new StubCryptoServerHandle(pqcSnapshot))
		using (var vm = CreateViewModel(serverHandle: handle, serverKey: "ssh://user@host:22"))
		{
			Assert.True(vm.StatusBar.HasCryptoIndicator);
			Assert.Equal(ConnectionCryptoSeverity.PostQuantum, vm.StatusBar.CryptoSeverity);
			Assert.True(vm.StatusBar.IsCryptoPostQuantum);
			Assert.False(vm.StatusBar.IsCryptoWarning);
			Assert.False(vm.StatusBar.IsCryptoDanger);
			Assert.Equal("\uf132", vm.StatusBar.CryptoIconGlyph);
			Assert.Equal(vm.ConnectionCryptoSummary, vm.StatusBar.CryptoBadgeText);
			Assert.False(vm.StatusBar.ShowCryptoBadgeText);
			Assert.Contains("Post-Quantum Encrypted", vm.StatusBar.CryptoTooltip);
			Assert.Contains("TLS_AES_256_GCM_SHA384", vm.StatusBar.CryptoTooltip);
			Assert.Contains("Click for full security details", vm.StatusBar.CryptoTooltip);
		}

		// NonPqcWarning: quiet light-green shield (still encrypted, could be better)
		var nonPqcSnapshot = ConnectionCryptoSnapshot.Create(
			isRemote: true,
			new TlsNegotiatedCryptoInfo(
				"TCP (mTLS over SSH tunnel)",
				"TLS 1.3",
				"TLS_AES_256_GCM_SHA384",
				EphemeralCertificateAlgorithm.EcdsaP384,
				"SHA-384 SPKI",
				"ECDHE",
				IsKeyExchangePostQuantum: false),
			new SshNegotiatedCryptoInfo("curve25519-sha256", "ssh-ed25519", "aes256-gcm", "aes256-gcm", "implicit", "implicit"));
		using (var handle = new StubCryptoServerHandle(nonPqcSnapshot))
		using (var vm = CreateViewModel(serverHandle: handle, serverKey: "ssh://user@host:22"))
		{
			Assert.True(vm.StatusBar.HasCryptoIndicator);
			Assert.Equal(ConnectionCryptoSeverity.NonPqcWarning, vm.StatusBar.CryptoSeverity);
			Assert.True(vm.StatusBar.IsCryptoWarning);
			Assert.Equal("\uf132", vm.StatusBar.CryptoIconGlyph);
			Assert.False(vm.StatusBar.ShowCryptoBadgeText);
			Assert.Contains("Non-PQC fallback", vm.StatusBar.CryptoTooltip);
			Assert.Contains("ECDHE", vm.StatusBar.CryptoTooltip);
		}

		// P256Danger
		var p256Snapshot = ConnectionCryptoSnapshot.Create(
			isRemote: true,
			new TlsNegotiatedCryptoInfo(
				"TCP (mTLS over SSH tunnel)",
				"TLS 1.3",
				"TLS_AES_256_GCM_SHA384",
				EphemeralCertificateAlgorithm.EcdsaP384,
				"SHA-384 SPKI",
				"ECDHE",
				IsKeyExchangePostQuantum: false),
			new SshNegotiatedCryptoInfo("curve25519-sha256", "ecdsa-sha2-nistp256", "aes256-gcm", "aes256-gcm", "implicit", "implicit"));
		using (var handle = new StubCryptoServerHandle(p256Snapshot))
		using (var vm = CreateViewModel(serverHandle: handle, serverKey: "ssh://user@host:22"))
		{
			Assert.True(vm.StatusBar.HasCryptoIndicator);
			Assert.Equal(ConnectionCryptoSeverity.P256Danger, vm.StatusBar.CryptoSeverity);
			Assert.True(vm.StatusBar.IsCryptoDanger);
			Assert.Equal("\uf071", vm.StatusBar.CryptoIconGlyph);
			Assert.True(vm.StatusBar.ShowCryptoBadgeText);
			Assert.Contains("NIST P-256", vm.StatusBar.CryptoTooltip);
		}
	}

	[Fact]
	public void ConnectionTooltip_IncludesRemoteHeartbeatAndLocalTransportDetails()
	{
		var pqcSnapshot = ConnectionCryptoSnapshot.Create(
			isRemote: true,
			new TlsNegotiatedCryptoInfo(
				"TCP (mTLS over SSH tunnel)",
				"TLS 1.3",
				"TLS_AES_256_GCM_SHA384",
				EphemeralCertificateAlgorithm.MlDsa65,
				"SHA-384 SPKI",
				"X25519MLKEM768",
				IsKeyExchangePostQuantum: true),
			new SshNegotiatedCryptoInfo("mlkem768x25519-sha256", "ssh-ed25519", "chacha20", "chacha20", "implicit", "implicit"));

		// Remote SSH with recorded heartbeat & latency
		using (var handle = new StubCryptoServerHandle(pqcSnapshot))
		using (var vm = CreateViewModel(serverHandle: handle, serverKey: "ssh://deploy@prod-01:22"))
		{
			var since = new DateTimeOffset(2026, 12, 13, 19, 0, 0, TimeSpan.Zero);
			var lastHb = new DateTimeOffset(2026, 12, 13, 19, 5, 10, TimeSpan.Zero);
			var now = lastHb.AddSeconds(8);
			vm.RecordHeartbeatTelemetry(
				since,
				lastHb,
				TimeSpan.FromMilliseconds(18),
				missedCount: 1,
				TimeSpan.FromSeconds(15),
				missedThreshold: 3);

			vm.StatusBar.RefreshConnectionTooltip(now);
			var tip = vm.StatusBar.ConnectionTooltip;
			Assert.Contains("Connected · SSH: deploy@prod-01", tip);
			Assert.Contains("Last heartbeat: 8s ago", tip);
			Assert.Contains("18 ms", tip);
			Assert.Contains("Missed heartbeats: 1/3", tip);
			Assert.Contains("Interval: 15s", tip);
		}

		// Local server with crypto snapshot
		var localSnapshot = ConnectionCryptoSnapshot.Create(
			isRemote: false,
			new TlsNegotiatedCryptoInfo(
				"Unix domain socket (mTLS)",
				"TLS 1.3",
				"TLS_AES_256_GCM_SHA384",
				EphemeralCertificateAlgorithm.MlDsa65,
				"SHA-384 SPKI",
				"X25519MLKEM768",
				IsKeyExchangePostQuantum: true));
		using (var localHandle = new StubCryptoServerHandle(localSnapshot))
		using (var vm = CreateViewModel(serverHandle: localHandle, serverKey: ServerScopeKey.Local))
		{
			Assert.Contains("Connected · Local", vm.StatusBar.ConnectionTooltip);
			Assert.Contains("Connected since:", vm.StatusBar.ConnectionTooltip);
			Assert.Contains("Local mTLS:", vm.StatusBar.ConnectionTooltip);
		}
	}

	[Fact]
	public async Task SlowLinkMode_InitializesFromSettingsAndUpdatesWhenSaved()
	{
		var tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"CrabCommander.StatusBar.{Guid.NewGuid():N}");
		System.IO.Directory.CreateDirectory(tempDir);
		try
		{
			var dbPath = System.IO.Path.Combine(tempDir, "settings.db");
			var settings = new SettingsService(() => new SettingsDbContext(
				new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options));
			settings.Load();
			settings.Current.SlowLinkMode = true;
			settings.Save();

			var nextSlowLink = false;
			var dialogs = new CapturingDialogService(model =>
			{
				if (model is SettingsViewModel svm)
				{
					svm.SlowLinkMode = nextSlowLink;
					return true;
				}
				return false;
			});

			using var vm = CreateViewModel(dialogService: dialogs, settingsService: settings);
			Assert.True(vm.IsSlowLinkMode);
			Assert.True(vm.StatusBar.IsSlowLinkMode);

			nextSlowLink = false;
			await vm.OpenSettings();
			Assert.False(vm.IsSlowLinkMode);
			Assert.False(vm.StatusBar.IsSlowLinkMode);

			nextSlowLink = true;
			await vm.OpenSettings();
			Assert.True(vm.IsSlowLinkMode);
			Assert.True(vm.StatusBar.IsSlowLinkMode);
		}
		finally
		{
			try { System.IO.Directory.Delete(tempDir, recursive: true); } catch { }
		}
	}

	[Fact]
	public void SelectionSummaryText_UnmarkedUnfiltered_FormatsEmptyDirsAndFilesCorrectly()
	{
		using var vm = CreateViewModel();

		// 1. Empty folder (with ".." row present — strictly excluded!)
		vm.Left.SetListing("/workspace/empty", [], parentPath: "/workspace");
		Assert.Equal(0, vm.Left.TotalItemCount);
		Assert.Equal("Empty", vm.StatusBar.SelectionSummaryText);

		// 2. Dirs + files (bullet middle-dot separator, never comma)
		vm.Left.SetListing("/workspace",
		[
			MakeDir("docs"),
			MakeDir("src"),
			MakeFile("a.txt", 512),
			MakeFile("b.txt", 1024),
			MakeFile("c.bin", 0),
		], parentPath: "/");
		Assert.Equal(2, vm.Left.TotalDirectoryCount);
		Assert.Equal(3, vm.Left.TotalFileCount);
		Assert.Equal(5, vm.Left.TotalItemCount);
		Assert.Equal(1536, vm.Left.TotalFileBytes);
		Assert.Equal("2 folders · 3 files · 1.5 KB", vm.StatusBar.SelectionSummaryText);
		Assert.DoesNotContain(",", vm.StatusBar.SelectionSummaryText);

		// 3. Dirs only (singular and plural)
		vm.Left.SetListing("/workspace/dirs", [MakeDir("only")], parentPath: "/workspace");
		Assert.Equal("1 folder", vm.StatusBar.SelectionSummaryText);

		vm.Left.SetListing("/workspace/dirs2", [MakeDir("d1"), MakeDir("d2")], parentPath: "/workspace");
		Assert.Equal("2 folders", vm.StatusBar.SelectionSummaryText);

		// 4. Files only (singular and plural)
		vm.Left.SetListing("/workspace/file1", [MakeFile("one.txt", 512)], parentPath: "/workspace");
		Assert.Equal("1 file · 512 B", vm.StatusBar.SelectionSummaryText);

		vm.Left.SetListing("/workspace/files2", [MakeFile("one.txt", 1024), MakeFile("two.txt", 1024)], parentPath: "/workspace");
		Assert.Equal("2 files · 2 KB", vm.StatusBar.SelectionSummaryText);
	}

	[Fact]
	public void SelectionSummaryText_MarkedItems_ExcludesParentAndFormatsAllCombinations()
	{
		using var vm = CreateViewModel();
		vm.Left.SetListing("/workspace",
		[
			MakeDir("alpha"),
			MakeDir("beta"),
			MakeFile("readme.md", 512),
			MakeFile("data.bin", 1024),
		], parentPath: "/");

		var marked = new List<FileViewModel>();
		vm.Left.MarkedItems = new ListAdaptor(marked);

		var parentRow = Assert.IsType<ParentDirectoryFileViewModel>(vm.Left.Files[0]);
		var alphaDir = vm.Left.Files.Single(f => f.Name == "alpha");
		var betaDir = vm.Left.Files.Single(f => f.Name == "beta");
		var readme = vm.Left.Files.Single(f => f.Name == "readme.md");
		var data = vm.Left.Files.Single(f => f.Name == "data.bin");

		// Including ".." in MarkedItems must be ignored completely.
		marked.Add(parentRow);
		vm.Left.NotifyMarkedSelectionChanged();
		Assert.Equal(0, vm.Left.MarkedItemCount);
		Assert.Equal("2 folders · 2 files · 1.5 KB", vm.StatusBar.SelectionSummaryText);

		// Marked files only
		marked.Add(readme);
		marked.Add(data);
		vm.Left.NotifyMarkedSelectionChanged();
		Assert.Equal("2 of 4 selected · 1.5 KB", vm.StatusBar.SelectionSummaryText);

		// Marked files + dirs
		marked.Add(alphaDir);
		vm.Left.NotifyMarkedSelectionChanged();
		Assert.Equal("3 of 4 selected · 1.5 KB (+1 folder)", vm.StatusBar.SelectionSummaryText);

		// Marked dirs only
		marked.Clear();
		marked.Add(alphaDir);
		marked.Add(betaDir);
		vm.Left.NotifyMarkedSelectionChanged();
		Assert.Equal("2 of 4 selected (2 folders)", vm.StatusBar.SelectionSummaryText);
	}

	[Fact]
	public void SelectionSummaryText_Filtered_CoversUnmarkedMarkedAndZeroMatches()
	{
		using var vm = CreateViewModel();
		vm.Left.SetListing("/workspace",
		[
			MakeDir("app_dir"),
			MakeDir("other_dir"),
			MakeFile("app_one.txt", 512),
			MakeFile("app_two.txt", 1024),
			MakeFile("notes.md", 2048),
		], parentPath: "/");

		var marked = new List<FileViewModel>();
		vm.Left.MarkedItems = new ListAdaptor(marked);

		// Filter matching 1 dir + 2 files ("app")
		Assert.True(vm.Left.HandleText("app"));
		Assert.True(vm.StatusBar.HasActiveFilter);
		Assert.Equal("app", vm.StatusBar.FilterPatternText);
		Assert.Equal("(3/5)", vm.StatusBar.FilterCountText);
		Assert.Equal("3 of 5 shown · 1 folder · 2 files · 1.5 KB", vm.StatusBar.SelectionSummaryText);

		// Filtered + marked files + dir
		var appDir = vm.Left.Files.Single(f => f.Name == "app_dir");
		var appOne = vm.Left.Files.Single(f => f.Name == "app_one.txt");
		marked.Add(appDir);
		marked.Add(appOne);
		vm.Left.NotifyMarkedSelectionChanged();
		Assert.Equal("2 of 3 shown selected (5 total) · 512 B (+1 folder)", vm.StatusBar.SelectionSummaryText);

		// Clear marked items, then filter to files only ("txt" -> app_one & app_two)
		marked.Clear();
		vm.Left.NotifyMarkedSelectionChanged();
		vm.Left.ClearFilter();
		Assert.True(vm.Left.HandleText("txt"));
		Assert.Equal("2 of 5 shown · 1.5 KB", vm.StatusBar.SelectionSummaryText);

		// Filtered dirs only ("_dir")
		vm.Left.ClearFilter();
		Assert.True(vm.Left.HandleText("_dir"));
		Assert.Equal("2 of 5 shown · 2 folders", vm.StatusBar.SelectionSummaryText);

		// Filtered 0 matches
		vm.Left.ClearFilter();
		Assert.True(vm.Left.HandleText("zzzzz"));
		Assert.Equal("(0/5)", vm.StatusBar.FilterCountText);
		Assert.Equal("0 of 5 shown", vm.StatusBar.SelectionSummaryText);

		// ClearFilterCommand clears filter and raises FilterCleared
		var filterClearedRaised = false;
		vm.StatusBar.FilterCleared += (_, _) => filterClearedRaised = true;
		vm.StatusBar.ClearFilterCommand.Execute(null);
		Assert.True(filterClearedRaised);
		Assert.False(vm.StatusBar.HasActiveFilter);
		Assert.Equal("2 folders · 3 files · 3.5 KB", vm.StatusBar.SelectionSummaryText);
	}

	[Fact]
	public void ActivePaneSwitching_UpdatesRailAndActivePaneTelemetry()
	{
		using var vm = CreateViewModel();
		vm.Left.SetListing("/left", [MakeFile("left.txt", 100)], parentPath: "/");
		vm.Right.SetListing("/right", [MakeDir("sub"), MakeFile("right.txt", 2048)], parentPath: "/");

		Assert.True(vm.StatusBar.IsLeftPaneActive);
		Assert.False(vm.StatusBar.IsRightPaneActive);
		Assert.Equal("1 file · 100 B", vm.StatusBar.SelectionSummaryText);

		vm.Right.HasFocus = true;
		Assert.False(vm.StatusBar.IsLeftPaneActive);
		Assert.True(vm.StatusBar.IsRightPaneActive);
		Assert.Equal("1 folder · 1 file · 2 KB", vm.StatusBar.SelectionSummaryText);

		vm.Left.HasFocus = true;
		Assert.True(vm.StatusBar.IsLeftPaneActive);
		Assert.False(vm.StatusBar.IsRightPaneActive);
		Assert.Equal("1 file · 100 B", vm.StatusBar.SelectionSummaryText);
	}

	[Fact]
	public async Task ActiveTransferPill_TracksCopyMoveDeleteTrashPriorityAndRate()
	{
		var provider = new ControlledOperationProvider();
		using var vm = CreateViewModel(provider);
		vm.Left.SetListing("/src", [MakeFile("a.bin", 1024), MakeFile("b.bin", 1024)], parentPath: "/");
		vm.Right.SetListing("/dst", [MakeFile("c.bin", 512)], parentPath: "/");

		// 1. Copy on Right (while Left is active -> opposite pane surfaces!)
		provider.ResetTransferGate();
		var rightCopyTask = vm.Right.Transfer(
			vm.Left,
			TransferKind.Copy,
			"/src",
			TransferCollisionPolicy.Overwrite,
			["/dst/c.bin"]);

		await provider.TransferStarted.Task;
		provider.ReportTransferProgress(new TransferProgress
		{
			CurrentPath = "/dst/c.bin",
			FilesDone = 1,
			FilesTotal = 2,
			BytesDone = 512,
			BytesTotal = 1024,
		});

		WaitUntil(() => vm.StatusBar.HasActiveTransfer && vm.StatusBar.TransferSummaryText == "Copy 1/2");
		Assert.Equal(50.0, vm.StatusBar.TransferPercent);

		// Wait past 0.2s stopwatch threshold and report another byte progress so rate appears.
		await Task.Delay(250);
		provider.ReportTransferProgress(new TransferProgress
		{
			CurrentPath = "/dst/c.bin",
			FilesDone = 1,
			FilesTotal = 2,
			BytesDone = 1024 * 1024,
			BytesTotal = 2 * 1024 * 1024,
		});
		WaitUntil(() => vm.StatusBar.TransferSummaryText.Contains("Copy 1/2 · ") && vm.StatusBar.TransferSummaryText.EndsWith("/s"));

		// Active pane priority: start a Move on Left while Right is still transferring -> Left wins!
		var leftMoveTask = vm.Left.Transfer(
			vm.Right,
			TransferKind.Move,
			"/dst",
			TransferCollisionPolicy.Overwrite,
			["/src/a.bin", "/src/b.bin"]);
		WaitUntil(() => vm.StatusBar.TransferSummaryText.StartsWith("Move 0/2"));

		provider.CompleteTransfer();
		await Task.WhenAll(rightCopyTask, leftMoveTask);
		Assert.False(vm.StatusBar.HasActiveTransfer);
		Assert.Equal(PaneOperationKind.None, vm.Left.ActiveOperationKind);
		Assert.Equal(PaneOperationKind.None, vm.Right.ActiveOperationKind);

		// 2. Delete & Trash verbs (re-seed listing since Transfer's finally refreshed from FakeFileProvider)
		vm.Left.SetListing("/src", [MakeFile("a.bin", 1024)], parentPath: "/");
		provider.ResetDeleteGate();
		var deleteItems = vm.Left.Files.Where(f => f is not ParentDirectoryFileViewModel).Take(1).ToList();
		Assert.NotEmpty(deleteItems);
		var deleteTask = vm.Left.DeleteItemsAsync(deleteItems, useTrash: false);
		await provider.DeleteStarted.Task;
		provider.ReportDeleteProgress(new DeleteProgress
		{
			CurrentPath = "/src/a.bin",
			ItemsDone = 1,
			ItemsTotal = 2,
		});
		WaitUntil(() => vm.StatusBar.HasActiveTransfer && vm.StatusBar.TransferSummaryText == "Delete 1/2");
		provider.CompleteDelete();
		await deleteTask;
		Assert.False(vm.StatusBar.HasActiveTransfer);

		provider.ResetDeleteGate();
		var trashTask = vm.Left.DeleteItemsAsync(deleteItems, useTrash: true);
		await provider.DeleteStarted.Task;
		provider.ReportDeleteProgress(new DeleteProgress
		{
			CurrentPath = "/src/a.bin",
			ItemsDone = 1,
			ItemsTotal = 3,
		});
		WaitUntil(() => vm.StatusBar.HasActiveTransfer && vm.StatusBar.TransferSummaryText == "Trash 1/3");
		provider.CompleteDelete();
		await trashTask;
		Assert.False(vm.StatusBar.HasActiveTransfer);
	}

	[Fact]
	public void VolumeSpace_FormatsSummaryPercentWarningAndCriticalThresholds()
	{
		var provider = new VolumeAwareFileProvider();
		using var vm = CreateViewModel(provider);

		// 50% used -> normal
		provider.SetVolume("/vol1", totalBytes: 1000L * 1024 * 1024 * 1024, freeBytes: 500L * 1024 * 1024 * 1024);
		vm.Left.SetListing("/vol1", [], parentPath: "/");
		Assert.True(vm.StatusBar.HasVolumeSpace);
		Assert.Equal("Free: 500 GB / 1000 GB", vm.StatusBar.VolumeSummaryText);
		Assert.Equal(50.0, vm.StatusBar.VolumeUsedPercent, precision: 2);
		Assert.False(vm.StatusBar.IsVolumeWarning);
		Assert.False(vm.StatusBar.IsVolumeCritical);
		Assert.Contains("/vol1", vm.StatusBar.VolumeTooltip);
		Assert.Contains("50% used", vm.StatusBar.VolumeTooltip);

		// Exactly 85% used -> NOT warning (> 85%)
		provider.SetVolume("/vol85", totalBytes: 1000, freeBytes: 150);
		vm.Left.SetListing("/vol85", [], parentPath: "/");
		Assert.Equal(85.0, vm.StatusBar.VolumeUsedPercent, precision: 2);
		Assert.False(vm.StatusBar.IsVolumeWarning);
		Assert.False(vm.StatusBar.IsVolumeCritical);

		// 90% used -> warning (> 85% && <= 95%)
		provider.SetVolume("/vol90", totalBytes: 1000, freeBytes: 100);
		vm.Left.SetListing("/vol90", [], parentPath: "/");
		Assert.Equal(90.0, vm.StatusBar.VolumeUsedPercent, precision: 2);
		Assert.True(vm.StatusBar.IsVolumeWarning);
		Assert.False(vm.StatusBar.IsVolumeCritical);

		// 95% used -> still warning (<= 95%)
		provider.SetVolume("/vol95", totalBytes: 1000, freeBytes: 50);
		vm.Left.SetListing("/vol95", [], parentPath: "/");
		Assert.Equal(95.0, vm.StatusBar.VolumeUsedPercent, precision: 2);
		Assert.True(vm.StatusBar.IsVolumeWarning);
		Assert.False(vm.StatusBar.IsVolumeCritical);

		// 96% used -> critical (> 95%)
		provider.SetVolume("/vol96", totalBytes: 1000, freeBytes: 40);
		vm.Left.SetListing("/vol96", [], parentPath: "/");
		Assert.Equal(96.0, vm.StatusBar.VolumeUsedPercent, precision: 2);
		Assert.False(vm.StatusBar.IsVolumeWarning);
		Assert.True(vm.StatusBar.IsVolumeCritical);

		// Null volume space -> hidden
		provider.SetNullVolume();
		vm.Left.SetListing("/vol-null", [], parentPath: "/");
		Assert.False(vm.StatusBar.HasVolumeSpace);
		Assert.Equal(string.Empty, vm.StatusBar.VolumeSummaryText);
	}

	[Fact]
	public async Task OperationTelemetry_NeverPublishesGenericTransferLabel()
	{
		var provider = new ControlledOperationProvider();
		using var vm = CreateViewModel(provider);
		vm.Left.SetListing("/src", [MakeFile("a.bin", 1024)], parentPath: "/");
		vm.Right.SetListing("/dst", [MakeFile("b.bin", 1024)], parentPath: "/");

		var observedSummaries = new List<string>();
		vm.StatusBar.PropertyChanged += (_, e) =>
		{
			if (e.PropertyName == nameof(StatusBarViewModel.TransferSummaryText))
			{
				observedSummaries.Add(vm.StatusBar.TransferSummaryText);
			}
		};

		provider.ResetTransferGate();
		var copyTask = vm.Left.Transfer(vm.Right, TransferKind.Copy, "/dst", TransferCollisionPolicy.Overwrite, ["/src/a.bin"]);
		await provider.TransferStarted.Task;
		provider.CompleteTransfer();
		await copyTask;

		vm.Left.SetListing("/src", [MakeFile("a.bin", 1024)], parentPath: "/");
		provider.ResetDeleteGate();
		var item = vm.Left.Files.Single(f => f.Name == "a.bin");
		var deleteTask = vm.Left.DeleteItemsAsync([item], useTrash: false);
		await provider.DeleteStarted.Task;
		provider.CompleteDelete();
		await deleteTask;

		Assert.NotEmpty(observedSummaries);
		Assert.DoesNotContain(observedSummaries, s => s.StartsWith("Transfer", StringComparison.Ordinal));
	}

	[Fact]
	public async Task ServerStoppedWithoutAutoReconnect_UpdatesStatusBarToDisconnectedUntilReattach()
	{
		var stoppingServer = new FakeStoppingServer();
		var dialogs = new CapturingDialogService(_ => false);
		using var vm = CreateViewModel(serverHandle: stoppingServer, dialogService: dialogs, serverKey: ServerScopeKey.Local);

		Assert.Equal(StatusBarConnectionState.Connected, vm.StatusBar.ConnectionState);
		Assert.Equal("Local", vm.StatusBar.ConnectionLabel);

		await vm.HandleServerStoppedAsync(stoppingServer);

		Assert.True(vm.IsServerDisconnected);
		Assert.Equal(StatusBarConnectionState.Disconnected, vm.StatusBar.ConnectionState);
		Assert.Equal("Local · Disconnected", vm.StatusBar.ConnectionLabel);
		Assert.Contains("Disconnected · Local", vm.StatusBar.ConnectionTooltip);

		vm.Reattach(new FakeFileProvider([]));

		Assert.False(vm.IsServerDisconnected);
		Assert.Equal(StatusBarConnectionState.Connected, vm.StatusBar.ConnectionState);
		Assert.Equal("Local", vm.StatusBar.ConnectionLabel);
	}

	[Fact]
	public void InitialConnectFailure_UpdatesStatusBarToDisconnected()
	{
		using var vm = CreateViewModel(serverKey: ServerScopeKey.Local);
		Assert.Equal(StatusBarConnectionState.Connected, vm.StatusBar.ConnectionState);

		vm.HandleConnectionResult(Task.FromException(new System.IO.IOException("Connection refused")));

		Assert.True(vm.IsServerDisconnected);
		Assert.Equal(StatusBarConnectionState.Disconnected, vm.StatusBar.ConnectionState);
		Assert.Equal("Local · Disconnected", vm.StatusBar.ConnectionLabel);
		Assert.Contains("Disconnected · Local", vm.StatusBar.ConnectionTooltip);
	}

	[Fact]
	public async Task SlowLinkMode_ToggleEagerlyUpdatesConnectionTooltip()
	{
		var tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"CrabCommander.SlowLinkTip.{Guid.NewGuid():N}");
		System.IO.Directory.CreateDirectory(tempDir);
		try
		{
			var dbPath = System.IO.Path.Combine(tempDir, "settings.db");
			var settings = new SettingsService(() => new SettingsDbContext(
				new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options));
			settings.Load();
			settings.Current.SlowLinkMode = false;
			settings.Save();

			var nextSlowLink = true;
			var dialogs = new CapturingDialogService(model =>
			{
				if (model is SettingsViewModel svm)
				{
					svm.SlowLinkMode = nextSlowLink;
					return true;
				}
				return false;
			});

			using var vm = CreateViewModel(dialogService: dialogs, settingsService: settings, serverKey: "ssh://deploy@prod-01:22");
			vm.RecordHeartbeatTelemetry(
				DateTimeOffset.UtcNow.AddMinutes(-1),
				DateTimeOffset.UtcNow,
				TimeSpan.FromMilliseconds(12),
				missedCount: 0,
				TimeSpan.FromSeconds(15),
				missedThreshold: 3);

			Assert.DoesNotContain("(slow link)", vm.StatusBar.ConnectionTooltip);

			nextSlowLink = true;
			await vm.OpenSettings();

			var expectedSlowInterval = ConnectionTimeouts.ForSlowLink(true).HeartbeatInterval;
			var expectedSeconds = Math.Max(1, (int)Math.Round(expectedSlowInterval.TotalSeconds));
			Assert.Equal(expectedSlowInterval, vm.HeartbeatInterval);
			Assert.Contains($"Interval: {expectedSeconds}s (slow link)", vm.StatusBar.ConnectionTooltip);
		}
		finally
		{
			try { System.IO.Directory.Delete(tempDir, recursive: true); } catch { }
		}
	}

	[Fact]
	public async Task PaneViewModel_ConcurrentRefreshVolumeSpaceAndDispose_NeverThrowsObjectDisposedException()
	{
		var provider = new VolumeAwareFileProvider();
		provider.SetVolume("/vol", 1_000_000, 500_000);

		for (var i = 0; i < 100; i++)
		{
			using var vm = CreateViewModel(provider);
			vm.Left.SetListing("/vol", [], parentPath: "/");

			using var startGate = new ManualResetEventSlim(false);
			var t1 = Task.Run(() =>
			{
				startGate.Wait();
				for (var j = 0; j < 10; j++)
				{
					vm.Left.RefreshVolumeSpace(force: true);
				}
			});
			var t2 = Task.Run(() =>
			{
				startGate.Wait();
				vm.Left.Dispose();
			});

			startGate.Set();
			await Task.WhenAll(t1, t2);
		}
	}

	[Fact(Timeout = 15000)]
	public async Task ConcurrentTransfers_CompletePromptlyWithoutUiPumpEvenAfterConnectContinuation()
	{
		// Reproduce the cross-test condition where MainViewModel's default Connect().ContinueWithOnUi
		// lazily binds Dispatcher.UIThread to an unpumped thread when Application.Current is null.
		using var unconnectedVm = new MainViewModel(
			new FakeFileProvider([]),
			Disposable.Empty,
			new DialogService(),
			settingsService: null,
			themeCatalog: null);

		// Concurrent transfers completed simultaneously trigger overlapping navigation/cleanup paths;
		// without Application.Current they must never block on an unpumped Dispatcher.UIThread.
		var provider = new ControlledOperationProvider();
		using var vm = CreateViewModel(provider);
		vm.Left.SetListing("/src", [MakeFile("a.bin", 1024), MakeFile("b.bin", 1024)], parentPath: "/");
		vm.Right.SetListing("/dst", [MakeFile("c.bin", 512)], parentPath: "/");

		for (var i = 0; i < 10; i++)
		{
			provider.ResetTransferGate();
			var rightCopyTask = vm.Right.Transfer(
				vm.Left,
				TransferKind.Copy,
				"/src",
				TransferCollisionPolicy.Overwrite,
				["/dst/c.bin"]);
			await provider.TransferStarted.Task;

			var leftMoveTask = vm.Left.Transfer(
				vm.Right,
				TransferKind.Move,
				"/dst",
				TransferCollisionPolicy.Overwrite,
				["/src/a.bin", "/src/b.bin"]);

			provider.CompleteTransfer();
			await Task.WhenAll(rightCopyTask, leftMoveTask);

			Assert.False(vm.StatusBar.HasActiveTransfer);
			Assert.Equal(PaneOperationKind.None, vm.Left.ActiveOperationKind);
			Assert.Equal(PaneOperationKind.None, vm.Right.ActiveOperationKind);
		}
	}

	private sealed class FakeStoppingServer : IServerStopped, IDisposable
	{
		public Exception? ExitFailure => new InvalidOperationException("Simulated server crash");
		public bool CanRestart => true;
		public event EventHandler? Stopped;
		public void RaiseStopped() => Stopped?.Invoke(this, EventArgs.Empty);
		public void Dispose() { }
	}

	private sealed class ListAdaptor(List<FileViewModel> items) : IQueryAdaptor<FileViewModel>
	{
		public IEnumerable<FileViewModel> GetItems() => items;
	}

	private sealed class StubCryptoServerHandle(ConnectionCryptoSnapshot snapshot) : IServerCryptoInfo, IDisposable
	{
		public ConnectionCryptoSnapshot GetCryptoSnapshot(string? negotiatedTlsProtocol = null, string? negotiatedTlsCipherSuite = null) => snapshot;
		public void Dispose() { }
	}

	private sealed class VolumeAwareFileProvider : FakeFileProvider
	{
		private VolumeSpaceInfo? _space;

		public VolumeAwareFileProvider() : base([]) { }

		public void SetVolume(string rootPath, long totalBytes, long freeBytes) =>
			_space = new VolumeSpaceInfo(rootPath, totalBytes, freeBytes);

		public void SetNullVolume() => _space = null;

		public override Task<VolumeSpaceInfo?> GetVolumeSpace(string path, CancellationToken cancellationToken = default) =>
			Task.FromResult(_space);
	}

	private sealed class ControlledOperationProvider : FakeFileProvider
	{
		private IProgress<TransferProgress>? _transferProgress;
		private IProgress<DeleteProgress>? _deleteProgress;
		private TaskCompletionSource _transferCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private TaskCompletionSource _deleteCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public TaskCompletionSource TransferStarted { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
		public TaskCompletionSource DeleteStarted { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public ControlledOperationProvider() : base([]) { }

		public void ResetTransferGate()
		{
			TransferStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			_transferCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		}

		public void ReportTransferProgress(TransferProgress p) => _transferProgress?.Report(p);

		public void CompleteTransfer() => _transferCompletion.TrySetResult();

		public void ResetDeleteGate()
		{
			DeleteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			_deleteCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		}

		public void ReportDeleteProgress(DeleteProgress p) => _deleteProgress?.Report(p);

		public void CompleteDelete() => _deleteCompletion.TrySetResult();

		public override async Task<TransferResult> TransferFiles(
			TransferRequest request,
			IProgress<TransferProgress>? progress = null,
			CancellationToken cancellationToken = default)
		{
			Transfers.Add(request);
			if (request.Kind == TransferKind.Copy)
			{
				_transferProgress = progress;
				TransferStarted.TrySetResult();
			}

			await _transferCompletion.Task.WaitAsync(cancellationToken);
			return new TransferResult
			{
				FilesTotal = request.SourcePaths.Count,
				FilesTransferred = request.SourcePaths.Count,
			};
		}

		public override async Task<DeleteResult> DeleteFiles(
			DeleteRequest request,
			IProgress<DeleteProgress>? progress = null,
			CancellationToken cancellationToken = default)
		{
			DeleteRequests.Add(request);
			_deleteProgress = progress;
			DeleteStarted.TrySetResult();

			await _deleteCompletion.Task.WaitAsync(cancellationToken);
			return new DeleteResult
			{
				FilesDeleted = request.FullPaths.Count,
				ItemsTotal = request.FullPaths.Count,
				UsedTrash = request.UseTrash,
				DeletedRootPaths = request.FullPaths.ToList(),
			};
		}
	}

	private sealed class CapturingDialogService(Func<IModalDialogViewModel, bool?> onShow) : IDialogService
	{
		private readonly IDialogService _inner = new DialogService();

		public IDialogManager DialogManager => _inner.DialogManager;

		public void Show(INotifyPropertyChanged? ownerViewModel, INotifyPropertyChanged viewModel) { }
		public void Show<T>(INotifyPropertyChanged? ownerViewModel, INotifyPropertyChanged viewModel) { }

		public Task<bool?> ShowDialogAsync(INotifyPropertyChanged? ownerViewModel, IModalDialogViewModel viewModel) =>
			Task.FromResult(onShow(viewModel));

		public Task<bool?> ShowDialogAsync<T>(INotifyPropertyChanged? ownerViewModel, IModalDialogViewModel viewModel) =>
			Task.FromResult(onShow(viewModel));

		public bool Activate(INotifyPropertyChanged viewModel) => false;
		public bool Close(INotifyPropertyChanged viewModel) => false;
		public object CreateViewModel(System.Type type) => _inner.CreateViewModel(type);
		public TViewModel CreateViewModel<TViewModel>() => _inner.CreateViewModel<TViewModel>();
	}
}

[Collection(HeadlessAvaloniaCollection.Name)]
public class StatusBarMarkedSelectionTests
{
	private readonly HeadlessAvaloniaFixture _avalonia;

	public StatusBarMarkedSelectionTests(HeadlessAvaloniaFixture avalonia) => _avalonia = avalonia;

	[Fact]
	public void CustomFilesView_MarkedItems_NeverFallsBackToCursorAndNotifiesStatusBar()
	{
		var now = Timestamp.FromDateTime(new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc));
		var provider = new FakeFileProvider(
		[
			new FileOrDirectory { Name = "a.txt", FullPath = "/workspace/a.txt", LastWriteTime = now, File = new PlainFile { SizeBytes = 100 } },
			new FileOrDirectory { Name = "b.txt", FullPath = "/workspace/b.txt", LastWriteTime = now, File = new PlainFile { SizeBytes = 200 } },
		]);

		var result = _avalonia.OnUiThread(() =>
		{
			using var vm = new MainViewModel(
				provider,
				Disposable.Empty,
				new DialogService(),
				settingsService: null,
				themeCatalog: null,
				serverKey: ServerScopeKey.Local,
				alreadyConnected: true);
			vm.Left.SetListing("/workspace", provider.GetFiles("/workspace").GetAwaiter().GetResult(), parentPath: "/");

			var paneView = new PaneView { DataContext = vm.Left };
			var window = new Window { Content = paneView, Width = 640, Height = 400 };
			window.Show();
			Dispatcher.UIThread.RunJobs();

			var filesView = paneView.GetVisualDescendants().OfType<CustomFilesView>().Single();
			var markedChangedCount = 0;
			filesView.MarkedSelectionChanged += (_, _) => markedChangedCount++;

			// 0 marked: PickedItems has cursor (".."), MarkedItems is empty!
			var initialPicked = filesView.PickedItems.GetItems().Select(f => f.Name).ToArray();
			var initialMarked = filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray();
			var initialSummary = vm.StatusBar.SelectionSummaryText;

			// Move down to a.txt and press Space to mark it
			filesView.Focus();
			Dispatcher.UIThread.RunJobs();
			window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
			window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
			Dispatcher.UIThread.RunJobs();
			var afterSpaceMarked = filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray();
			var afterSpaceSummary = vm.StatusBar.SelectionSummaryText;

			// Press Space again to unmark
			window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
			Dispatcher.UIThread.RunJobs();
			var afterUnmarkMarked = filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray();
			var afterUnmarkSummary = vm.StatusBar.SelectionSummaryText;

			window.Close();
			return (initialPicked, initialMarked, initialSummary, afterSpaceMarked, afterSpaceSummary, afterUnmarkMarked, afterUnmarkSummary, markedChangedCount);
		});

		Assert.Equal([".."], result.initialPicked);
		Assert.Empty(result.initialMarked);
		Assert.Equal("2 files · 300 B", result.initialSummary);
		Assert.Equal(["a.txt"], result.afterSpaceMarked);
		Assert.Equal("1 of 2 selected · 100 B", result.afterSpaceSummary);
		Assert.Empty(result.afterUnmarkMarked);
		Assert.Equal("2 files · 300 B", result.afterUnmarkSummary);
		Assert.Equal(2, result.markedChangedCount);
	}
}
