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
using System.Threading;
using System.Threading.Tasks;
using CrabCommander.Common;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Security;
using CrabCommander.Common.Server;
using CrabCommander.UI.Themes;
using HanumanInstitute.MvvmDialogs;

namespace CrabCommander.UI.ViewModels;

/// <summary>
/// Runs asynchronous server launch and restart pipelines alongside a <see cref="LoadingDialogViewModel"/>,
/// mapping lifecycle stages to step states and guaranteeing resource cleanup on cancellation or failure.
/// </summary>
internal static class ServerLaunchRunner
{
	private static readonly ILogger Logger = LoggerFactory.CreateLogger();

	public const string StepLaunchServer = "launch-server";
	public const string StepWaitReady = "wait-ready";
	public const string StepConnectClient = "connect-client";

	public const string StepSshConnect = "ssh-connect";
	public const string StepDetectPlatform = "detect-platform";
	public const string StepPrepareBinary = "prepare-binary";
	public const string StepStartServer = "start-server";

	public static LoadingDialogViewModel CreateLocalLoadingDialog(
		string title,
		string headline,
		FileViewTheme? theme = null)
	{
		var vm = new LoadingDialogViewModel(title, headline, [
			(StepLaunchServer, "Start local server process", "Generating ephemeral mTLS keys & launching Server.Grpc"),
			(StepWaitReady, "Wait for secure local socket", "Waiting for UDS listener to bind"),
			(StepConnectClient, "Establish encrypted mTLS connection", "Verifying mTLS heartbeat"),
		], theme);
		vm.SetSecuritySummary("Local encryption · mTLS (TLS 1.3 over UDS)");
		return vm;
	}

	public static LoadingDialogViewModel CreateRemoteLoadingDialog(
		string title,
		string headline,
		string endpointSummary,
		bool includeSshConnect = true,
		FileViewTheme? theme = null)
	{
		LoadingDialogViewModel vm;
		if (includeSshConnect)
		{
			vm = new LoadingDialogViewModel(title, headline, [
				(StepSshConnect, "Step 1: Connect over SSH tunnel", endpointSummary),
				(StepDetectPlatform, "Detect remote platform", null),
				(StepPrepareBinary, "Prepare server binary", null),
				(StepStartServer, "Start remote server & tunnel", null),
				(StepConnectClient, "Step 2: Establish ephemeral mTLS channel", "Verifying mTLS heartbeat"),
			], theme);
		}
		else
		{
			vm = new LoadingDialogViewModel(title, headline, [
				(StepDetectPlatform, "Detect remote platform", null),
				(StepPrepareBinary, "Prepare server binary", null),
				(StepStartServer, "Start remote server & tunnel", null),
				(StepConnectClient, "Step 2: Establish ephemeral mTLS channel", "Verifying mTLS heartbeat"),
			], theme);
		}

		vm.SetSecuritySummary("2-step encryption · 1. SSH tunnel → 2. ephemeral mTLS (TLS 1.3)");
		return vm;
	}

	public static async Task<T> RunWithLoadingDialogAsync<T>(
		IDialogService dialogService,
		INotifyPropertyChanged owner,
		LoadingDialogViewModel loadingVm,
		Func<CancellationToken, Task<T>> work)
	{
		var workTask = Task.Run(async () =>
		{
			var succeeded = false;
			try
			{
				var result = await work(loadingVm.CancellationToken);
				succeeded = true;
				return result;
			}
			finally
			{
				loadingVm.Finish(succeeded);
			}
		});

		try
		{
			await dialogService.ShowDialogAsync(owner, loadingVm);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			Logger.Debug($"Could not show loading dialog: {ex.Message}");
		}

		return await workTask;
	}

	public static async Task<(ServerHandle Server, FileGrpcClient Client)> StartAndConnectLocalAsync(
		LoadingDialogViewModel loadingVm,
		Action? beforeCreate,
		CancellationToken cancellationToken)
	{
		ServerHandle? localServer = null;
		FileGrpcClient? localClient = null;
		var activeStep = StepLaunchServer;

		try
		{
			loadingVm.StartStep(StepLaunchServer);
			cancellationToken.ThrowIfCancellationRequested();
			beforeCreate?.Invoke();

			localServer = ServerHandle.CreateLocalServer();
			localClient = FileGrpcClient.CreateLocalClient(localServer.Certificates, localServer);
			cancellationToken.ThrowIfCancellationRequested();
			loadingVm.CompleteStep(StepLaunchServer);

			activeStep = StepWaitReady;
			loadingVm.StartStep(StepWaitReady);
			if (localServer is IServerReadiness readiness)
			{
				await readiness.WaitForReadyAsync(cancellationToken);
			}

			cancellationToken.ThrowIfCancellationRequested();
			loadingVm.CompleteStep(StepWaitReady);

			activeStep = StepConnectClient;
			loadingVm.StartStep(StepConnectClient);
			await localClient.Connect(FileGrpcClient.DefaultConnectTimeout, cancellationToken);
			var snapshot = localServer.GetCryptoSnapshot(localClient.NegotiatedTlsProtocol, localClient.NegotiatedTlsCipherSuite);
			loadingVm.SetSecuritySummary(snapshot.FormatInlineTransportSummary(), snapshot.Severity);
			loadingVm.CompleteStep(StepConnectClient);

			return (localServer, localClient);
		}
		catch (OperationCanceledException)
		{
			loadingVm.FailStep(activeStep, "Cancelled");
			localClient?.Dispose();
			localServer?.Dispose();
			throw;
		}
		catch (Exception ex)
		{
			loadingVm.FailStep(activeStep, ex.Message);
			localClient?.Dispose();
			localServer?.Dispose();
			throw;
		}
	}

	public static RemoteStepTracker CreateRemoteStepTracker(LoadingDialogViewModel loadingVm) =>
		new(loadingVm);

	internal sealed class RemoteStepTracker(LoadingDialogViewModel loadingVm)
	{
		private readonly object _gate = new();
		private string? _activeStep;

		public void OnStep(string stepId, string? detail)
		{
			lock (_gate)
			{
				if (_activeStep is not null && !string.Equals(_activeStep, stepId, StringComparison.Ordinal))
				{
					loadingVm.CompleteStep(_activeStep);
				}

				if (string.Equals(_activeStep, stepId, StringComparison.Ordinal))
				{
					loadingVm.UpdateStepDetail(stepId, detail);
				}
				else
				{
					_activeStep = stepId;
					loadingVm.StartStep(stepId, detail);
				}
			}
		}

		public void CompleteCurrent()
		{
			lock (_gate)
			{
				if (_activeStep is not null)
				{
					loadingVm.CompleteStep(_activeStep);
					_activeStep = null;
				}
			}
		}

		public void FailCurrent(string? detail)
		{
			lock (_gate)
			{
				if (_activeStep is not null)
				{
					loadingVm.FailStep(_activeStep, detail);
				}
			}
		}
	}
}
