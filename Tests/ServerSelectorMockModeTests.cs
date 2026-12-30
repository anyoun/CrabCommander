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

using System.Net;
using System.Text;
using Avalonia.Controls;
using Avalonia.Threading;
using CrabCommander.Common.Settings;
using CrabCommander.Common.Updates;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CrabCommander.Tests;

[Collection(HeadlessAvaloniaCollection.Name)]
public class ServerSelectorMockModeTests
{
	private readonly HeadlessAvaloniaFixture _avalonia;

	public ServerSelectorMockModeTests(HeadlessAvaloniaFixture avalonia) => _avalonia = avalonia;
	private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
			handler(request, cancellationToken);
	}

	private static IDialogService CreateDialogService() =>
		new DialogService(new DialogManager(viewLocator: new ViewLocator(), dialogFactory: new DialogFactory()));

	private static SettingsService CreateTempSettingsService(string dbPath)
	{
		var options = new DbContextOptionsBuilder<SettingsDbContext>()
			.UseSqlite($"Data Source={dbPath};Pooling=False")
			.Options;
		var svc = new SettingsService(() => new SettingsDbContext(options));
		svc.Load();
		return svc;
	}

	private static void DeleteTempDb(string dbPath)
	{
		foreach (var candidate in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
		{
			try
			{
				if (File.Exists(candidate))
				{
					File.Delete(candidate);
				}
			}
			catch (IOException)
			{
			}
		}
	}

	[Fact]
	public void ReleaseMode_HidesMockServerAndDefaultsToLocalServer()
	{
		var dbPath = Path.Combine(Path.GetTempPath(), $"cc-sel-{Guid.NewGuid():N}.db");
		try
		{
			var settings = CreateTempSettingsService(dbPath);
			using var vm = new ServerSelectorViewModel(CreateDialogService(), settings, showMockServerOption: false);

			Assert.False(vm.ShowMockServerOption);
			Assert.False(vm.MockServerChecked);
			Assert.True(vm.LocalServerChecked);
		}
		finally
		{
			DeleteTempDb(dbPath);
		}
	}

	[Fact]
	public void DebugMode_ShowsMockServerByDefault()
	{
		var dbPath = Path.Combine(Path.GetTempPath(), $"cc-sel-{Guid.NewGuid():N}.db");
		try
		{
			var settings = CreateTempSettingsService(dbPath);
			using var vm = new ServerSelectorViewModel(CreateDialogService(), settings, showMockServerOption: true);

			Assert.True(vm.ShowMockServerOption);
			Assert.True(vm.MockServerChecked);
			Assert.False(vm.LocalServerChecked);
		}
		finally
		{
			DeleteTempDb(dbPath);
		}
	}

	[Fact]
	public async Task CheckForUpdatesAsync_ClearsETagOnUpdateAvailableAndCachesOnUpToDate()
	{
		const string newerJson = """
			{
			  "tag_name": "v0.2.0",
			  "html_url": "https://releases.example.com/neo/CrabCommander/releases/tag/v0.2.0",
			  "draft": false,
			  "assets": [
			    { "name": "CrabCommander-0.2.0-win-x64.zip", "browser_download_url": "https://dl.example/win-x64.zip", "size": 10 }
			  ]
			}
			""";
		const string currentJson = """
			{
			  "tag_name": "v0.1.0",
			  "html_url": "https://releases.example.com/neo/CrabCommander/releases/tag/v0.1.0",
			  "draft": false,
			  "assets": [
			    { "name": "CrabCommander-0.1.0-win-x64.zip", "browser_download_url": "https://dl.example/win-x64.zip", "size": 10 }
			  ]
			}
			""";

		var body = newerJson;
		var requestCount = 0;
		var handler = new DelegateHandler((req, _) =>
		{
			requestCount++;
			if (req.Headers.IfNoneMatch.Any())
			{
				return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
			}
			var msg = new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = new StringContent(body, Encoding.UTF8, "application/json"),
			};
			msg.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"etag-v2\"");
			return Task.FromResult(msg);
		});

		var dbPath = Path.Combine(Path.GetTempPath(), $"cc-sel-etag-{Guid.NewGuid():N}.db");
		try
		{
			var settings = CreateTempSettingsService(dbPath);
			settings.Current.LastUpdateETag = "\"stale-etag\"";
			settings.Current.UpdateFeedUrl = "https://releases.example.com/api/v1/repos/neo/CrabCommander/releases/latest";
			using var updateService = new ReleaseUpdateService(handler)
			{
				CurrentVersionOverride = new SemVersion(0, 1, 0),
				RidOverride = "win-x64",
			};
			using var vm = new ServerSelectorViewModel(CreateDialogService(), settings, showMockServerOption: false, updateService: updateService);

			await vm.CheckForUpdatesAsync(force: true);
			Assert.Equal(1, requestCount);
			Assert.NotNull(vm.AvailableUpdate);
			Assert.Equal(string.Empty, settings.Current.LastUpdateETag);

			// Simulate 24h elapsed with a fresh ViewModel: non-forced check still runs, omits
			// If-None-Match, and surfaces UpdateAvailable instead of 304 -> UpToDate.
			settings.Current.LastUpdateCheckUtc = string.Empty;
			using var vm2 = new ServerSelectorViewModel(CreateDialogService(), settings, showMockServerOption: false, updateService: updateService);
			await vm2.CheckForUpdatesAsync(force: false);
			Assert.Equal(2, requestCount);
			Assert.NotNull(vm2.AvailableUpdate);

			// When latest matches current version, ETag is persisted
			body = currentJson;
			await vm2.CheckForUpdatesAsync(force: true);
			Assert.Equal(3, requestCount);
			Assert.Equal("\"etag-v2\"", settings.Current.LastUpdateETag);
		}
		finally
		{
			DeleteTempDb(dbPath);
		}
	}

	[Fact]
	public async Task Dispose_CancelsInFlightUpdateCheckBeforeMutatingSettings()
	{
		var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var handler = new DelegateHandler(async (_, ct) =>
		{
			started.TrySetResult();
			try
			{
				await Task.Delay(TimeSpan.FromSeconds(10), ct);
			}
			catch (OperationCanceledException)
			{
				cancelled.TrySetResult();
				throw;
			}
			return new HttpResponseMessage(HttpStatusCode.OK);
		});

		var dbPath = Path.Combine(Path.GetTempPath(), $"cc-sel-disp-{Guid.NewGuid():N}.db");
		try
		{
			var settings = CreateTempSettingsService(dbPath);
			settings.Current.LastUpdateCheckUtc = string.Empty;
			settings.Current.UpdateFeedUrl = "https://releases.example.com/api/v1/repos/neo/CrabCommander/releases/latest";
			using var updateService = new ReleaseUpdateService(handler);
			var vm = new ServerSelectorViewModel(CreateDialogService(), settings, showMockServerOption: false, updateService: updateService);

			var checkTask = vm.CheckForUpdatesAsync(force: false);
			await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
			vm.Dispose();
			await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
			await checkTask;

			Assert.Equal(string.Empty, settings.Current.LastUpdateCheckUtc);
		}
		finally
		{
			DeleteTempDb(dbPath);
		}
	}

	[Fact]
	public void HasUpdateFeedConfigured_ReflectsResolvedFeedUrl()
	{
		var previousEnv = Environment.GetEnvironmentVariable(ReleaseUpdateService.UpdateUrlEnvVar);
		var dbPath = Path.Combine(Path.GetTempPath(), $"cc-sel-feed-{Guid.NewGuid():N}.db");
		try
		{
			Environment.SetEnvironmentVariable(ReleaseUpdateService.UpdateUrlEnvVar, null);
			var settings = CreateTempSettingsService(dbPath);
			settings.Current.UpdateFeedUrl = string.Empty;
			using var vmEmpty = new ServerSelectorViewModel(CreateDialogService(), settings, showMockServerOption: false);
			Assert.False(vmEmpty.HasUpdateFeedConfigured);

			settings.Current.UpdateFeedUrl = "https://api.github.com/repos/anyoun/CrabCommander/releases/latest";
			using var vmConfigured = new ServerSelectorViewModel(CreateDialogService(), settings, showMockServerOption: false);
			Assert.True(vmConfigured.HasUpdateFeedConfigured);
		}
		finally
		{
			Environment.SetEnvironmentVariable(ReleaseUpdateService.UpdateUrlEnvVar, previousEnv);
			DeleteTempDb(dbPath);
		}
	}

	[Fact]
	public void HeadlessUi_ServerSelectorView_CheckForUpdatesButtonVisibility_TracksHasUpdateFeedConfigured()
	{
		var previousEnv = Environment.GetEnvironmentVariable(ReleaseUpdateService.UpdateUrlEnvVar);
		var dbPath = Path.Combine(Path.GetTempPath(), $"cc-sel-feed-ui-{Guid.NewGuid():N}.db");
		try
		{
			Environment.SetEnvironmentVariable(ReleaseUpdateService.UpdateUrlEnvVar, null);
			var settings = CreateTempSettingsService(dbPath);

			_avalonia.OnUiThread(() =>
			{
				settings.Current.UpdateFeedUrl = string.Empty;
				using var vmEmpty = new ServerSelectorViewModel(CreateDialogService(), settings, showMockServerOption: false);
				var viewEmpty = new ServerSelectorView { DataContext = vmEmpty };
				viewEmpty.Show();
				Dispatcher.UIThread.RunJobs();
				var btnEmpty = viewEmpty.FindControl<Button>("CheckForUpdatesButton");
				Assert.NotNull(btnEmpty);
				Assert.False(btnEmpty!.IsVisible);
				viewEmpty.Close();

				settings.Current.UpdateFeedUrl = "https://api.github.com/repos/anyoun/CrabCommander/releases/latest";
				using var vmConfigured = new ServerSelectorViewModel(CreateDialogService(), settings, showMockServerOption: false);
				var viewConfigured = new ServerSelectorView { DataContext = vmConfigured };
				viewConfigured.Show();
				Dispatcher.UIThread.RunJobs();
				var btnConfigured = viewConfigured.FindControl<Button>("CheckForUpdatesButton");
				Assert.NotNull(btnConfigured);
				Assert.True(btnConfigured!.IsVisible);
				viewConfigured.Close();
				return true;
			});
		}
		finally
		{
			Environment.SetEnvironmentVariable(ReleaseUpdateService.UpdateUrlEnvVar, previousEnv);
			DeleteTempDb(dbPath);
		}
	}
}
