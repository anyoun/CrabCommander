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
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CrabCommander.Common;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Xunit;

namespace CrabCommander.Tests;

internal static class PathBarTestHelpers
{
    internal sealed class RecordingDialogService : IDialogService
    {
        private readonly IDialogService _inner = new DialogService();
        public List<object> ShownDialogs { get; } = [];
        public IDialogManager DialogManager => _inner.DialogManager;
        public void Show(INotifyPropertyChanged? ownerViewModel, INotifyPropertyChanged viewModel) => ShownDialogs.Add(viewModel);
        public void Show<T>(INotifyPropertyChanged? ownerViewModel, INotifyPropertyChanged viewModel) => ShownDialogs.Add(viewModel);

        public Task<bool?> ShowDialogAsync(INotifyPropertyChanged? ownerViewModel, IModalDialogViewModel viewModel)
        {
            ShownDialogs.Add(viewModel);
            return Task.FromResult<bool?>(null);
        }

        public Task<bool?> ShowDialogAsync<T>(INotifyPropertyChanged? ownerViewModel, IModalDialogViewModel viewModel)
        {
            ShownDialogs.Add(viewModel);
            return Task.FromResult<bool?>(null);
        }

        public bool Activate(INotifyPropertyChanged viewModel) => false;
        public bool Close(INotifyPropertyChanged viewModel) => false;
        public object CreateViewModel(Type type) => _inner.CreateViewModel(type);
        public TViewModel CreateViewModel<TViewModel>() => _inner.CreateViewModel<TViewModel>();
    }

    internal sealed class CustomLocalProvider(string defaultPath) : IFileProvider
    {
        private readonly LocalFileProvider _inner = new();

        public Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) => _inner.GetFiles(fullPath);

        public Task<DirectoryListing> GetDirectoryListing(string fullPath) => _inner.GetDirectoryListing(fullPath);

        public Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken) =>
            _inner.GetDirectoryListing(fullPath, cancellationToken);

        public Task<TransferResult> TransferFiles(
            TransferRequest request,
            IProgress<TransferProgress>? progress = null,
            CancellationToken cancellationToken = default) =>
            _inner.TransferFiles(request, progress, cancellationToken);

        public string GetDefaultPathSync() => defaultPath;

        public Task<string> GetDefaultPath() => Task.FromResult(defaultPath);

        public Task<string> GetDefaultPath(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(defaultPath);
        }

        public Task Connect() => _inner.Connect();

        public Task<string> CreateDirectory(
            string parentPath,
            string name,
            CancellationToken cancellationToken = default) =>
            _inner.CreateDirectory(parentPath, name, cancellationToken);

        public Task<string> Rename(
            string sourceFullPath,
            string newName,
            CancellationToken cancellationToken = default) =>
            _inner.Rename(sourceFullPath, newName, cancellationToken);

        public Task<DeleteResult> DeleteFiles(
            DeleteRequest request,
            IProgress<DeleteProgress>? progress = null,
            CancellationToken cancellationToken = default) =>
            _inner.DeleteFiles(request, progress, cancellationToken);
    }

    internal sealed class GatedListingProvider(
        IFileProvider inner,
        Func<string, bool> shouldGate,
        TaskCompletionSource<bool> releaseGate,
        Action<string>? onGatedStart = null,
        Action<CancellationToken>? onGatedToken = null) : IFileProvider
    {
        public Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) => inner.GetFiles(fullPath);

        public Task<DirectoryListing> GetDirectoryListing(string fullPath) =>
            GetDirectoryListing(fullPath, CancellationToken.None);

        public async Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken)
        {
            if (shouldGate(fullPath))
            {
                onGatedStart?.Invoke(fullPath);
                onGatedToken?.Invoke(cancellationToken);
                await releaseGate.Task.WaitAsync(cancellationToken);
            }

            return await inner.GetDirectoryListing(fullPath, cancellationToken);
        }

        public Task<TransferResult> TransferFiles(
            TransferRequest request,
            IProgress<TransferProgress>? progress = null,
            CancellationToken cancellationToken = default) =>
            inner.TransferFiles(request, progress, cancellationToken);

        public string GetDefaultPathSync() => inner.GetDefaultPathSync();
        public Task<string> GetDefaultPath() => inner.GetDefaultPath();
        public Task<string> GetDefaultPath(CancellationToken cancellationToken) => inner.GetDefaultPath(cancellationToken);
        public Task<string> GetHomePath(CancellationToken cancellationToken = default) => inner.GetHomePath(cancellationToken);
        public Task Connect() => inner.Connect();

        public Task<string> CreateDirectory(
            string parentPath,
            string name,
            CancellationToken cancellationToken = default) =>
            inner.CreateDirectory(parentPath, name, cancellationToken);

        public Task<string> Rename(
            string sourceFullPath,
            string newName,
            CancellationToken cancellationToken = default) =>
            inner.Rename(sourceFullPath, newName, cancellationToken);

        public Task<DeleteResult> DeleteFiles(
            DeleteRequest request,
            IProgress<DeleteProgress>? progress = null,
            CancellationToken cancellationToken = default) =>
            inner.DeleteFiles(request, progress, cancellationToken);
    }

    internal static void WaitUntil(Func<bool> condition, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition())
            {
                return;
            }

            Thread.Sleep(10);
        }

        Dispatcher.UIThread.RunJobs();
        Assert.True(condition(), $"Condition was not met within {timeoutMs}ms.");
    }

    internal static T AwaitOnUiThread<T>(Task<T> task, int timeoutMs = 4000)
    {
        WaitUntil(() => task.IsCompleted, timeoutMs);
        return task.GetAwaiter().GetResult();
    }
}
