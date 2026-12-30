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
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using CrabCommander.Common;
using CrabCommander.Common.Settings;

namespace CrabCommander.UI.Services;

internal interface IOsClipboardBackend
{
    Task SetDataAsync(IAsyncDataTransfer dataTransfer);

    Task SetTextAsync(string text);

    Task<string?> TryGetTextAsync();

    Task ClearAsync();

    Task<IAsyncDataTransfer?> TryGetDataAsync();
}

/// <summary>
/// Avalonia 12 <see cref="IClipboard"/> / <see cref="DataTransfer"/> implementation supporting
/// <see cref="DataFormat.File"/> plus platform cut-intent markers, with an in-app fallback payload
/// for remote/mock panes and headless test hosts.
/// </summary>
public sealed class AvaloniaFileClipboardService : IFileClipboardService
{
    private sealed class AvaloniaClipboardBackend(IClipboard clipboard) : IOsClipboardBackend
    {
        public Task SetDataAsync(IAsyncDataTransfer dataTransfer) => clipboard.SetDataAsync(dataTransfer);

        public Task SetTextAsync(string text) => clipboard.SetTextAsync(text);

        public Task<string?> TryGetTextAsync() => clipboard.TryGetTextAsync();

        public Task ClearAsync() => clipboard.ClearAsync();

        public Task<IAsyncDataTransfer?> TryGetDataAsync() => clipboard.TryGetDataAsync();
    }

    private static readonly DataFormat<byte[]> PreferredDropEffectFormat =
        DataFormat.CreateBytesPlatformFormat(ClipboardFormatCodec.PreferredDropEffectFormatName);

    private static readonly DataFormat<byte[]> GnomeCopiedFilesFormat =
        DataFormat.CreateBytesPlatformFormat(ClipboardFormatCodec.GnomeCopiedFilesFormatName);

    private static readonly DataFormat<byte[]> KdeCutSelectionFormat =
        DataFormat.CreateBytesPlatformFormat(ClipboardFormatCodec.KdeCutSelectionFormatName);

    private static readonly DataFormat<byte[]> UriListFormat =
        DataFormat.CreateBytesPlatformFormat(ClipboardFormatCodec.UriListFormatName);

    private readonly Func<IOsClipboardBackend?> _getClipboard;
    private readonly Func<IStorageProvider?> _getStorageProvider;
    private FileClipboardPayload? _currentInAppPayload;
    private bool _wroteOsFileClipboard;

    public AvaloniaFileClipboardService(Func<TopLevel?> getTopLevel)
        : this(
            () => getTopLevel()?.Clipboard is { } clipboard ? new AvaloniaClipboardBackend(clipboard) : null,
            () => getTopLevel()?.StorageProvider)
    {
    }

    internal AvaloniaFileClipboardService(
        Func<IOsClipboardBackend?> getClipboard,
        Func<IStorageProvider?> getStorageProvider)
    {
        _getClipboard = getClipboard;
        _getStorageProvider = getStorageProvider;
    }

    public FileClipboardPayload? CurrentInAppPayload => _currentInAppPayload;

    public event EventHandler? Changed;

    public async Task SetFilesAsync(
        IReadOnlyList<string> paths,
        TransferKind kind,
        string serverKey,
        bool writeToOsClipboard)
    {
        var copy = paths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        _currentInAppPayload = copy.Count == 0
            ? null
            : new FileClipboardPayload(copy, kind, serverKey, IsFromOsClipboard: false);
        _wroteOsFileClipboard = false;
        Changed?.Invoke(this, EventArgs.Empty);

        if (!writeToOsClipboard || copy.Count == 0)
        {
            return;
        }

        var clipboard = _getClipboard();
        var storage = _getStorageProvider();
        if (clipboard is null || storage is null)
        {
            return;
        }

        try
        {
            // Ownership of DataTransfer passes to Avalonia IClipboard.SetDataAsync; do NOT dispose it here.
            var transfer = new DataTransfer();
            var addedStorageItem = false;

            foreach (var path in copy)
            {
                IStorageItem? item = await storage.TryGetFileFromPathAsync(path);
                item ??= await storage.TryGetFolderFromPathAsync(path);
                if (item is not null)
                {
                    transfer.Add(DataTransferItem.CreateFile(item));
                    addedStorageItem = true;
                }
            }

            if (OperatingSystem.IsWindows())
            {
                var marker = new DataTransferItem();
                marker.Set(PreferredDropEffectFormat, ClipboardFormatCodec.EncodeWindowsDropEffect(kind));
                transfer.Add(marker);
            }
            else if (OperatingSystem.IsLinux())
            {
                var gnome = new DataTransferItem();
                gnome.Set(GnomeCopiedFilesFormat, ClipboardFormatCodec.EncodeGnomeCopiedFiles(copy, kind));
                transfer.Add(gnome);

                var kde = new DataTransferItem();
                kde.Set(KdeCutSelectionFormat, ClipboardFormatCodec.EncodeKdeCutSelection(kind));
                transfer.Add(kde);
            }

            if (addedStorageItem || OperatingSystem.IsLinux())
            {
                await clipboard.SetDataAsync(transfer);
                _wroteOsFileClipboard = true;
            }
        }
        catch
        {
            // Headless or restricted clipboard providers still retain _currentInAppPayload.
        }
    }

    public async Task<FileClipboardPayload?> GetFilesAsync(string currentServerKey, bool readFromOsClipboard)
    {
        if (!readFromOsClipboard)
        {
            if (_currentInAppPayload is not null &&
                string.Equals(_currentInAppPayload.SourceServerKey, currentServerKey, StringComparison.Ordinal))
            {
                return _currentInAppPayload;
            }

            var osOnRemote = await TryReadOsClipboardAsync();
            if (osOnRemote is not null)
            {
                return osOnRemote;
            }

            return _currentInAppPayload;
        }

        var osPayload = await TryReadOsClipboardAsync();
        if (osPayload is not null)
        {
            return osPayload;
        }

        return _currentInAppPayload;
    }

    public async Task<bool> SetTextAsync(string text)
    {
        var clipboard = _getClipboard();
        if (clipboard is null)
        {
            return false;
        }

        try
        {
            await clipboard.SetTextAsync(text);
            if (_wroteOsFileClipboard)
            {
                _currentInAppPayload = null;
                _wroteOsFileClipboard = false;
                Changed?.Invoke(this, EventArgs.Empty);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<string?> GetTextAsync()
    {
        var clipboard = _getClipboard();
        if (clipboard is null)
        {
            return null;
        }

        try
        {
            return await clipboard.TryGetTextAsync();
        }
        catch
        {
            return null;
        }
    }

    public async Task ClearFilesAsync()
    {
        var shouldClearOs = _wroteOsFileClipboard;
        _currentInAppPayload = null;
        _wroteOsFileClipboard = false;
        Changed?.Invoke(this, EventArgs.Empty);

        if (shouldClearOs && _getClipboard() is { } clipboard)
        {
            try
            {
                await clipboard.ClearAsync();
            }
            catch
            {
            }
        }
    }

    private async Task<FileClipboardPayload?> TryReadOsClipboardAsync()
    {
        var clipboard = _getClipboard();
        if (clipboard is null)
        {
            return null;
        }

        try
        {
            using var data = await clipboard.TryGetDataAsync();
            if (data is null)
            {
                return null;
            }

            var paths = new List<string>();
            TransferKind? detectedKind = null;

            foreach (var item in data.Items)
            {
                if (await item.TryGetFileAsync() is { } storageItem)
                {
                    var localPath = storageItem.TryGetLocalPath();
                    if (!string.IsNullOrWhiteSpace(localPath))
                    {
                        paths.Add(localPath);
                    }
                }

                if (await item.TryGetRawAsync(PreferredDropEffectFormat) is byte[] dropEffectBytes &&
                    ClipboardFormatCodec.TryDecodeWindowsDropEffect(dropEffectBytes, out var winKind))
                {
                    detectedKind = winKind;
                }

                if (await item.TryGetRawAsync(GnomeCopiedFilesFormat) is byte[] gnomeBytes &&
                    ClipboardFormatCodec.TryDecodeGnomeCopiedFiles(gnomeBytes, out var gnomeKind, out var gnomePaths))
                {
                    detectedKind ??= gnomeKind;
                    if (paths.Count == 0)
                    {
                        paths.AddRange(gnomePaths);
                    }
                }

                if (await item.TryGetRawAsync(KdeCutSelectionFormat) is byte[] kdeBytes &&
                    ClipboardFormatCodec.TryDecodeKdeCutSelection(kdeBytes, out var kdeCut))
                {
                    detectedKind ??= kdeCut ? TransferKind.Move : TransferKind.Copy;
                }

                if (paths.Count == 0 && await item.TryGetRawAsync(UriListFormat) is byte[] uriBytes)
                {
                    paths.AddRange(ClipboardFormatCodec.ParseUriList(Encoding.UTF8.GetString(uriBytes)));
                }
            }

            var distinctPaths = paths
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
                .ToList();
            if (distinctPaths.Count == 0)
            {
                return null;
            }

            if (detectedKind is null &&
                _currentInAppPayload is { SourceServerKey: ServerScopeKey.Local } inApp &&
                PathsMatch(inApp.Paths, distinctPaths))
            {
                detectedKind = inApp.Kind;
            }

            return new FileClipboardPayload(
                distinctPaths,
                detectedKind ?? TransferKind.Copy,
                ServerScopeKey.Local,
                IsFromOsClipboard: true);
        }
        catch
        {
            return null;
        }
    }

    private static bool PathsMatch(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var set = new HashSet<string>(a.Select(TransferPaths.Normalize), comparer);
        return b.All(p => set.Contains(TransferPaths.Normalize(p)));
    }
}
