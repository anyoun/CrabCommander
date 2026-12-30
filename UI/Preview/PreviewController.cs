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
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Threading;
using CrabCommander.Common;
using CrabCommander.Common.Preview;
using CrabCommander.Common.Settings;
using CrabCommander.DecoderWorker;
using CrabCommander.UI.ViewModels;
using ReactiveUI;

namespace CrabCommander.UI.Preview;

/// <summary>
/// Optional jump-to-line navigation target passed when previewing a content search match line.
/// </summary>
public sealed record PreviewNavigationTarget(
    long? InitialByteOffset = null,
    int? HighlightLine = null,
    string? InitialFindQuery = null,
    string? MatchLineText = null);

/// <summary>
/// Orchestrates both the floating <c>F3</c> preview window and opposite-pane <c>Ctrl+Q</c> Quick View,
/// managing worker isolation, 100 ms cursor debounce, cancellation, and byte-range streaming.
/// </summary>
public sealed class PreviewController : ReactiveObject, IDisposable
{
    private readonly static ILogger Logger = LoggerFactory.CreateLogger();

    private readonly Func<IFileProvider> _getFileProvider;
    private readonly Func<PaneViewModel> _getActivePane;
    private readonly Func<PaneViewModel> _getLeftPane;
    private readonly Func<PaneViewModel> _getRightPane;
    private readonly Func<bool> _canOpenLocally;
    private readonly IShellFileOpener _shellFileOpener;
    private readonly SettingsService? _settingsService;
    private readonly ISandboxLauncher _defaultLauncher;
    private readonly Func<WorkerLaunchSpec?> _resolveSpec;
    private readonly Func<string, string, string?, ErrorClass, bool, Task<ErrorDialogChoice>>? _showFailureDialog;

    private WorkerSession? _warmWorker;
    private WorkerSession? _singleFileWorker;
    private ulong? _activeFileId;
    private WorkerSession? _activeFileWorker;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _pdfPageCts;
    private CancellationTokenSource? _scrubCts;
    private Timer? _debounceTimer;
    private long _debounceGeneration;
    private long _armedDebounceGeneration;
    private Timer? _scrubDebounceTimer;
    private long _pendingScrubTimestampMs;
    private FileViewModel? _currentItem;
    private bool _forceHexMode;
    private PreviewNavigationTarget? _currentTarget;
    private ErrorClass _lastErrorClass = ErrorClass.Unknown;
    private bool _sandboxSpawnFailed;
    private bool _allowSessionUnsandboxed;
    private bool _disposed;

    public PreviewController(
        Func<IFileProvider> getFileProvider,
        Func<PaneViewModel> getActivePane,
        Func<PaneViewModel> getLeftPane,
        Func<PaneViewModel> getRightPane,
        Func<bool> canOpenLocally,
        IShellFileOpener shellFileOpener,
        SettingsService? settingsService = null,
        ISandboxLauncher? sandboxLauncher = null,
        Func<WorkerLaunchSpec?>? resolveSpec = null,
        Func<string, string, string?, ErrorClass, bool, Task<ErrorDialogChoice>>? showFailureDialog = null)
    {
        _getFileProvider = getFileProvider;
        _getActivePane = getActivePane;
        _getLeftPane = getLeftPane;
        _getRightPane = getRightPane;
        _canOpenLocally = canOpenLocally;
        _shellFileOpener = shellFileOpener;
        _settingsService = settingsService;
        _defaultLauncher = sandboxLauncher ?? SandboxLauncherFactory.CreateDefault();
        _resolveSpec = resolveSpec ?? (() => SandboxLauncherFactory.ResolveWorkerSpec());
        _showFailureDialog = showFailureDialog;

        ViewModel = new PreviewViewModel(
            CloseAll,
            OpenExternally,
            () => _ = LoadMoreTextAsync(),
            () => _ = ToggleHexModeAsync(),
            EnableUnsandboxedOptIn,
            page => _ = NavigatePdfPageAsync(page),
            ScheduleVideoScrub,
            () => _ = LoadItemAsync(_currentItem, _forceHexMode, _currentTarget),
            () => _ = ShowCurrentErrorDialogAsync());
    }

    public PreviewViewModel ViewModel { get; }

    public bool IsQuickViewOpen
    {
        get;
        private set
        {
            if (field == value)
            {
                return;
            }
            this.RaiseAndSetIfChanged(ref field, value);
            RaiseQuickViewSideProperties();
        }
    }

    public bool QuickViewCoversLeftPane
    {
        get;
        private set
        {
            if (field == value)
            {
                return;
            }
            this.RaiseAndSetIfChanged(ref field, value);
            RaiseQuickViewSideProperties();
        }
    }

    public bool IsQuickViewOnLeft => IsQuickViewOpen && QuickViewCoversLeftPane;
    public bool IsQuickViewOnRight => IsQuickViewOpen && !QuickViewCoversLeftPane;

    public bool IsFloatingPreviewOpen
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool IsAnyPreviewOpen => IsQuickViewOpen || IsFloatingPreviewOpen;

    public event EventHandler? FloatingPreviewShowRequested;
    public event EventHandler? FloatingPreviewCloseRequested;

    public void ToggleFloatingPreview()
    {
        if (IsFloatingPreviewOpen)
        {
            CloseFloatingPreview();
            return;
        }

        if (IsQuickViewOpen)
        {
            IsQuickViewOpen = false;
        }

        CancelPendingDebouncedReload();
        IsFloatingPreviewOpen = true;
        FloatingPreviewShowRequested?.Invoke(this, EventArgs.Empty);
        _ = LoadActiveCandidateAsync(immediate: true);
    }

    public void ShowFloatingPreview()
    {
        if (IsQuickViewOpen)
        {
            IsQuickViewOpen = false;
        }

        CancelPendingDebouncedReload();
        IsFloatingPreviewOpen = true;
        FloatingPreviewShowRequested?.Invoke(this, EventArgs.Empty);
        _ = LoadActiveCandidateAsync(immediate: true);
    }

    public void CloseFloatingPreview()
    {
        if (!IsFloatingPreviewOpen)
        {
            return;
        }

        IsFloatingPreviewOpen = false;
        FloatingPreviewCloseRequested?.Invoke(this, EventArgs.Empty);
        if (!IsQuickViewOpen)
        {
            CancelAndResetActiveFile();
        }
    }

    public void ToggleQuickView()
    {
        if (IsQuickViewOpen)
        {
            IsQuickViewOpen = false;
            CancelPendingDebouncedReload();
            if (!IsFloatingPreviewOpen)
            {
                CancelAndResetActiveFile();
            }
            return;
        }

        if (IsFloatingPreviewOpen)
        {
            IsFloatingPreviewOpen = false;
            FloatingPreviewCloseRequested?.Invoke(this, EventArgs.Empty);
        }

        CancelPendingDebouncedReload();
        var activePane = _getActivePane();
        // Quick View ALWAYS sits in the opposite pane from the active pane.
        QuickViewCoversLeftPane = ReferenceEquals(activePane, _getRightPane());
        IsQuickViewOpen = true;
        _ = LoadActiveCandidateAsync(immediate: true);
    }

    public void CloseAll()
    {
        IsQuickViewOpen = false;
        if (IsFloatingPreviewOpen)
        {
            IsFloatingPreviewOpen = false;
            FloatingPreviewCloseRequested?.Invoke(this, EventArgs.Empty);
        }
        CancelAndResetActiveFile();
    }

    public void NotifyActivePaneOrSelectionChanged(PaneViewModel pane)
    {
        if (!IsQuickViewOpen || !ReferenceEquals(pane, _getActivePane()))
        {
            return;
        }

        QuickViewCoversLeftPane = ReferenceEquals(pane, _getRightPane());
        ScheduleDebouncedReload();
    }

    public void ScheduleDebouncedReload(int debounceMs = 100)
    {
        if (_disposed || !IsQuickViewOpen)
        {
            return;
        }

        var generation = Interlocked.Increment(ref _debounceGeneration);
        if (_debounceTimer is null)
        {
            _debounceTimer = new Timer(_ =>
            {
                if (_disposed || !IsQuickViewOpen)
                {
                    return;
                }

                var currentGen = Volatile.Read(ref _debounceGeneration);
                if (currentGen != Volatile.Read(ref _armedDebounceGeneration))
                {
                    return;
                }

                if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
                {
                    if (!_disposed && IsQuickViewOpen && Volatile.Read(ref _debounceGeneration) == currentGen)
                    {
                        _ = LoadActiveCandidateAsync(immediate: false);
                    }
                }
                else
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!_disposed && IsQuickViewOpen && Volatile.Read(ref _debounceGeneration) == currentGen)
                        {
                            _ = LoadActiveCandidateAsync(immediate: false);
                        }
                    });
                }
            }, null, Timeout.Infinite, Timeout.Infinite);
        }

        Volatile.Write(ref _armedDebounceGeneration, generation);
        _debounceTimer.Change(debounceMs, Timeout.Infinite);
    }

    internal void CancelPendingDebouncedReload()
    {
        Interlocked.Increment(ref _debounceGeneration);
        _debounceTimer?.Change(Timeout.Infinite, Timeout.Infinite);
    }

    public Task LoadActiveCandidateAsync(bool immediate = false)
    {
        if (immediate)
        {
            CancelPendingDebouncedReload();
        }

        if (_disposed || !IsAnyPreviewOpen)
        {
            return Task.CompletedTask;
        }

        var activePane = _getActivePane();
        var rawSelected = activePane.CursorItem;
        var item = activePane.GetPreviewCandidate();
        var target = BuildNavigationTarget(rawSelected, activePane);
        return LoadItemAsync(item, forceHex: false, target: target);
    }

    internal static (long StartOffset, int MaxLines) ComputeInitialTextPageWindow(PreviewNavigationTarget? target)
    {
        const long DeepOffsetThreshold = 200L * 1024L;
        const long DeepLookbackBytes = 8L * 1024L;
        var startOffset = target?.InitialByteOffset is { } deepOffset
            && (deepOffset >= DeepOffsetThreshold || (target.HighlightLine is > 1500 && deepOffset > 0))
            ? Math.Max(0, deepOffset - DeepLookbackBytes)
            : 0L;
        var maxLines = startOffset == 0 && target?.HighlightLine is > 1500
            ? Math.Clamp(target.HighlightLine.Value + 200, 2000, 4000)
            : 2000;
        return (startOffset, maxLines);
    }

    internal static PreviewNavigationTarget? BuildNavigationTarget(FileViewModel? selected, PaneViewModel? pane)
    {
        if (selected is not SearchMatchLineFileViewModel matchLine)
        {
            return null;
        }

        string? findQuery = null;
        if (pane?.SearchContext.ActiveSpec is { } spec)
        {
            var analyzed = PaneSearchViewModel.AnalyzeSpec(spec);
            if (!string.IsNullOrWhiteSpace(analyzed.EffectiveContentPattern) && !analyzed.IsContentRegex)
            {
                findQuery = analyzed.EffectiveContentPattern;
            }
        }

        return new PreviewNavigationTarget(
            InitialByteOffset: matchLine.AbsoluteByteOffset,
            HighlightLine: matchLine.LineNumber,
            InitialFindQuery: findQuery,
            MatchLineText: matchLine.LineText);
    }

    public Task LoadItemAsync(FileViewModel? item, bool forceHex = false) =>
        LoadItemAsync(item, forceHex, target: null);

    public async Task LoadItemAsync(FileViewModel? item, bool forceHex, PreviewNavigationTarget? target)
    {
        CancelPendingDebouncedReload();
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        await ReleaseCurrentFileAsync();
        _currentItem = item;
        _forceHexMode = forceHex;
        _currentTarget = target;

        if (item is null)
        {
            ViewModel.ShowFallback("No file selected", string.Empty, "Empty", "Select a file in the active pane to preview.");
            return;
        }

        if (item.IsDirectory)
        {
            ViewModel.ShowFallback(item.Name, item.FullPath, "Folder", $"Folder: {item.FullPath}\n\nFolder size summary coming soon.");
            return;
        }

        var canOpenLocally = _canOpenLocally() && File.Exists(item.FullPath);
        var isolateSetting = _settingsService?.Current.IsolateEveryPreviewedFile ?? false;
        var trust = UntrustedFileDetector.Evaluate(canOpenLocally ? item.FullPath : null, item.Name, isolateSetting);

        ViewModel.BeginLoading(item.Name, item.FullPath, item.SizeBytes, canOpenLocally, trust.Reason);

        var (launcher, probeError) = ResolveLauncher(out var canEnableOptIn);
        if (launcher is null)
        {
            ViewModel.IsSandboxed = false;
            ViewModel.IsUnsandboxedWarningVisible = false;
            ViewModel.SandboxStatusText = "Sandbox unavailable";
            var unavailableDetail = BuildContextDetail(item.FullPath, _defaultLauncher.BackendName, _resolveSpec());
            ViewModel.ShowError(probeError!, unavailableDetail, canEnableUnsandboxed: canEnableOptIn);
            return;
        }

        ViewModel.IsSandboxed = launcher.IsSandboxed;
        ViewModel.IsUnsandboxedWarningVisible = !launcher.IsSandboxed;
        ViewModel.SandboxStatusText = launcher.IsSandboxed
            ? $"Sandboxed ({launcher.BackendName})"
            : $"UNSANDBOXED ({launcher.BackendName})";

        WorkerLaunchSpec? spec = _resolveSpec();
        if (spec is null)
        {
            var missingDetail = BuildContextDetail(item.FullPath, launcher.BackendName, null);
            ViewModel.ShowError("Decoder.Worker executable was not found alongside the application.", missingDetail);
            return;
        }

        var workerAcquired = false;
        try
        {
            var session = await AcquireWorkerAsync(launcher, spec, trust.IsolateSingleWorker);
            workerAcquired = true;
            ct.ThrowIfCancellationRequested();

            IFileByteSource rawSource = canOpenLocally
                ? new LocalFileByteSource(item.FullPath)
                : new ProviderFileByteSource(_getFileProvider(), item.FullPath, item.Name, item.SizeBytes);
            IFileByteSource cachedSource = new BlockCachedByteSource(rawSource);
            if (!canOpenLocally)
            {
                // Warm block 0 and refresh ProviderFileByteSource.TotalSize to the authoritative size
                // (handles both mock pre-canned samples and remote files that changed since listing).
                _ = await cachedSource.ReadRangeAsync(0, 1, ct);
            }

            var fileId = await session.OpenFileAsync(cachedSource, item.Name, string.Empty, ct);
            _activeFileWorker = session;
            _activeFileId = fileId;

            if (forceHex)
            {
                ViewModel.MetadataSummary = $"Hex View ({PreviewViewModel.FormatByteSize(item.SizeBytes)})";
                var hexReply = await session.ReadTextPageAsync(fileId, 0, maxBytes: 128 * 1024, maxLines: 1000, highlightSyntax: false, cancellationToken: ct);
                ViewModel.SetTextPage(hexReply, append: false, forceHex: true);
                return;
            }

            var inspect = await session.InspectAsync(fileId, ct);
            ct.ThrowIfCancellationRequested();
            ViewModel.MetadataSummary = string.IsNullOrWhiteSpace(inspect.MetadataSummary)
                ? inspect.Kind.ToString()
                : inspect.MetadataSummary;

            switch (inspect.Kind)
            {
                case PreviewContentKind.Text:
                case PreviewContentKind.Hex:
                {
                    var (startOffset, maxLines) = ComputeInitialTextPageWindow(target);
                    var page = await session.ReadTextPageAsync(
                        fileId,
                        byteOffset: startOffset,
                        maxBytes: 256 * 1024,
                        maxLines: maxLines,
                        highlightSyntax: inspect.Kind == PreviewContentKind.Text,
                        cancellationToken: ct);
                    ct.ThrowIfCancellationRequested();
                    ViewModel.SetTextPage(page, append: false, forceHex: inspect.Kind == PreviewContentKind.Hex);
                    if (target is not null && inspect.Kind == PreviewContentKind.Text)
                    {
                        var approxInChunk = startOffset > 0 && target.InitialByteOffset is { } off
                            ? (int?)Math.Max(0, off - startOffset)
                            : null;
                        ViewModel.ApplyNavigationTarget(
                            target.HighlightLine,
                            target.InitialFindQuery,
                            chunkStartedAtZero: startOffset == 0,
                            matchLineText: target.MatchLineText,
                            approxTargetByteOffsetInChunk: approxInChunk);
                    }
                    break;
                }
                case PreviewContentKind.Image:
                {
                    var rendered = await session.RenderImageAsync(fileId, 1600, 1200, cancellationToken: ct);
                    ct.ThrowIfCancellationRequested();
                    ViewModel.SetImage(rendered);
                    break;
                }
                case PreviewContentKind.Archive:
                {
                    var archive = await session.ListArchiveAsync(fileId, 2000, ct);
                    ct.ThrowIfCancellationRequested();
                    ViewModel.SetArchive(archive);
                    break;
                }
                case PreviewContentKind.Pdf:
                {
                    var pageReply = await session.RenderPdfPageAsync(
                        fileId,
                        pageIndex: 0,
                        targetWidth: 1200,
                        targetHeight: 1600,
                        includeTextBoxes: true,
                        cancellationToken: ct);
                    ct.ThrowIfCancellationRequested();
                    ViewModel.SetPdfPage(pageReply);
                    break;
                }
                case PreviewContentKind.Video:
                {
                    ViewModel.BeginVideo(inspect.DurationMs, inspect.Width, inspect.Height, ViewModel.MetadataSummary);
                    _ = LoadContactSheetAsync(session, fileId, ct);
                    break;
                }
                default:
                {
                    // Fallback to hex dump for unknown files so inspectable bytes stay available.
                    var page = await session.ReadTextPageAsync(fileId, 0, 64 * 1024, 1000, highlightSyntax: false, cancellationToken: ct);
                    ct.ThrowIfCancellationRequested();
                    ViewModel.SetTextPage(page, append: false, forceHex: true);
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            var canOptIn = !workerAcquired && launcher.IsSandboxed;
            if (canOptIn)
            {
                _sandboxSpawnFailed = true;
            }

            var errorClass = ErrorCatalog.Classify(ex);
            _lastErrorClass = errorClass;
            var detail = BuildErrorDetail(ex, item.FullPath, launcher.BackendName, spec);
            Logger.Error($"Preview failed for '{item.FullPath}': {detail}");
            ViewModel.ShowError(
                $"Could not preview \"{item.Name}\": {ex.Message}",
                detail,
                canEnableUnsandboxed: canOptIn,
                errorClass: errorClass);
        }
    }

    public async Task ShowCurrentErrorDialogAsync()
    {
        if (_showFailureDialog is null || string.IsNullOrEmpty(ViewModel.ErrorMessage))
        {
            return;
        }

        var choice = await _showFailureDialog(
            "Preview error",
            ViewModel.ErrorMessage,
            ViewModel.HasErrorDetail ? ViewModel.ErrorDetail : ViewModel.CopyableErrorText,
            _lastErrorClass,
            ErrorCatalog.IsRetryable(_lastErrorClass));

        if (choice == ErrorDialogChoice.Retry && _currentItem is not null)
        {
            await LoadItemAsync(_currentItem, _forceHexMode, _currentTarget);
        }
    }

    private static string BuildContextDetail(string filePath, string backendName, WorkerLaunchSpec? spec) =>
        $"File: {filePath}{Environment.NewLine}" +
        $"Sandbox backend: {backendName}{Environment.NewLine}" +
        $"Worker path: {spec?.WorkerExecutablePath ?? "(not resolved)"}{Environment.NewLine}" +
        $"Log file: {LoggerFactory.LogFilePath}";

    private static string BuildErrorDetail(Exception ex, string filePath, string backendName, WorkerLaunchSpec? spec) =>
        $"{ex}{Environment.NewLine}{Environment.NewLine}" +
        BuildContextDetail(filePath, backendName, spec);

    public async Task LoadMoreTextAsync()
    {
        if (_activeFileWorker is null || !_activeFileId.HasValue || !ViewModel.CanLoadMoreText)
        {
            return;
        }

        try
        {
            var reply = await _activeFileWorker.ReadTextPageAsync(
                _activeFileId.Value,
                ViewModel.NextTextOffset,
                maxBytes: 256 * 1024,
                maxLines: 2000,
                highlightSyntax: ViewModel.IsTextMode && !_forceHexMode);
            ViewModel.SetTextPage(reply, append: true, forceHex: _forceHexMode || ViewModel.IsHexMode);
        }
        catch (Exception ex)
        {
            var detail = BuildErrorDetail(ex, _currentItem?.FullPath ?? string.Empty, _activeFileWorker.BackendName, _resolveSpec());
            Logger.Error($"LoadMoreText failed for '{_currentItem?.FullPath}': {detail}");
            ViewModel.ShowError(ex.Message, detail);
        }
    }

    public async Task NavigatePdfPageAsync(int pageIndex)
    {
        if (_activeFileWorker is not { } worker || _activeFileId is not { } fileId || !ViewModel.IsPdfMode)
        {
            return;
        }

        var clamped = Math.Clamp(pageIndex, 0, Math.Max(0, ViewModel.PdfPageCount - 1));
        if (clamped == ViewModel.PdfPageIndex)
        {
            return;
        }

        _pdfPageCts?.Cancel();
        _pdfPageCts?.Dispose();
        _pdfPageCts = new CancellationTokenSource();
        var ct = _pdfPageCts.Token;

        try
        {
            var reply = await worker.RenderPdfPageAsync(
                fileId,
                clamped,
                1200,
                1600,
                includeTextBoxes: true,
                cancellationToken: ct);
            if (!ct.IsCancellationRequested && ReferenceEquals(_activeFileWorker, worker) && _activeFileId == fileId)
            {
                ViewModel.SetPdfPage(reply);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            var detail = BuildErrorDetail(ex, _currentItem?.FullPath ?? string.Empty, worker.BackendName, _resolveSpec());
            Logger.Error($"NavigatePdfPage failed for '{_currentItem?.FullPath}' (page {clamped}): {detail}");
            ViewModel.ShowError(ex.Message, detail);
        }
    }

    public void ScheduleVideoScrub(long timestampMs)
    {
        if (_disposed || _activeFileWorker is null || !_activeFileId.HasValue || !ViewModel.IsVideoMode)
        {
            return;
        }

        Interlocked.Exchange(ref _pendingScrubTimestampMs, timestampMs);
        if (_scrubDebounceTimer is null)
        {
            _scrubDebounceTimer = new Timer(_ =>
            {
                if (_disposed || !ViewModel.IsVideoMode)
                {
                    return;
                }

                var targetMs = Interlocked.Read(ref _pendingScrubTimestampMs);
                if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
                {
                    _ = ScrubVideoAsync(targetMs);
                }
                else
                {
                    Dispatcher.UIThread.Post(() => _ = ScrubVideoAsync(targetMs));
                }
            }, null, 60, Timeout.Infinite);
        }
        else
        {
            _scrubDebounceTimer.Change(60, Timeout.Infinite);
        }
    }

    public async Task ScrubVideoAsync(long timestampMs)
    {
        if (_activeFileWorker is not { } worker || _activeFileId is not { } fileId || !ViewModel.IsVideoMode)
        {
            return;
        }

        _scrubCts?.Cancel();
        _scrubCts?.Dispose();
        _scrubCts = new CancellationTokenSource();
        var ct = _scrubCts.Token;

        try
        {
            var reply = await worker.ExtractVideoFrameAsync(
                fileId,
                timestampMs,
                1600,
                1200,
                exact: true,
                cancellationToken: ct);
            if (!ct.IsCancellationRequested && ReferenceEquals(_activeFileWorker, worker) && _activeFileId == fileId)
            {
                await RunOnUiThreadAsync(() =>
                {
                    if (!ct.IsCancellationRequested && ReferenceEquals(_activeFileWorker, worker) && _activeFileId == fileId)
                    {
                        ViewModel.SetVideoFrame(reply);
                    }
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.Warn($"ScrubVideoAsync failed at {timestampMs}ms for '{_currentItem?.FullPath}': {ex.Message}");
        }
    }

    private async Task LoadContactSheetAsync(WorkerSession session, ulong fileId, CancellationToken ct)
    {
        try
        {
            var sheet = await session.ExtractVideoContactSheetAsync(
                fileId,
                frameCount: PreviewViewModel.DefaultVideoContactSheetCount,
                thumbWidth: 320,
                thumbHeight: 320,
                cancellationToken: ct);
            if (!ct.IsCancellationRequested && ReferenceEquals(_activeFileWorker, session) && _activeFileId == fileId)
            {
                await RunOnUiThreadAsync(() =>
                {
                    if (!ct.IsCancellationRequested && ReferenceEquals(_activeFileWorker, session) && _activeFileId == fileId)
                    {
                        ViewModel.SetContactSheet(sheet);
                    }
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.Warn($"LoadContactSheetAsync failed for '{_currentItem?.FullPath}': {ex.Message}");
            if (!ct.IsCancellationRequested && ReferenceEquals(_activeFileWorker, session) && _activeFileId == fileId)
            {
                await RunOnUiThreadAsync(() =>
                {
                    if (!ct.IsCancellationRequested
                        && ReferenceEquals(_activeFileWorker, session)
                        && _activeFileId == fileId
                        && !ViewModel.ContactSheetFrames.Any(f => f.IsLoaded))
                    {
                        ViewModel.ShowError($"Could not decode video thumbnails: {ex.Message}");
                    }
                });
            }
        }
    }

    private static Task RunOnUiThreadAsync(Action action)
    {
        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }

    public Task ToggleHexModeAsync() => LoadItemAsync(_currentItem, forceHex: !_forceHexMode, _currentTarget);

    public void EnableUnsandboxedOptIn()
    {
        if (_settingsService is not null)
        {
            _settingsService.Current.AllowUnsandboxedPreview = true;
            _settingsService.Save();
        }
        else
        {
            _allowSessionUnsandboxed = true;
        }

        _ = LoadItemAsync(_currentItem, _forceHexMode, _currentTarget);
    }

    private (ISandboxLauncher? Launcher, string? Error) ResolveLauncher(out bool canEnableOptIn)
    {
        canEnableOptIn = false;
        var spec = _resolveSpec();
        if (spec is null)
        {
            const string missingMsg = "Decoder.Worker binary could not be located.";
            Logger.Error(missingMsg);
            return (null, missingMsg);
        }

        var allowed = (_settingsService?.Current.AllowUnsandboxedPreview ?? false) || _allowSessionUnsandboxed;
        if (_sandboxSpawnFailed && allowed)
        {
            return (new UnsandboxedProcessLauncher(), null);
        }

        var probe = _defaultLauncher.Probe(spec);
        if (probe.IsSupported)
        {
            return (_defaultLauncher, null);
        }

        if (allowed)
        {
            return (new UnsandboxedProcessLauncher(), null);
        }

        canEnableOptIn = true;
        var unavailableMsg = $"Preview sandbox unavailable ({probe.BackendName}: {probe.Detail}). Unsandboxed preview is disabled by default for safety. You can enable 'Allow unsandboxed preview' below or in Settings (F9).";
        Logger.Warn(unavailableMsg);
        return (null, unavailableMsg);
    }

    private async Task<WorkerSession> AcquireWorkerAsync(ISandboxLauncher launcher, WorkerLaunchSpec spec, bool isolateSingleWorker)
    {
        if (_singleFileWorker is not null)
        {
            await _singleFileWorker.DisposeAsync().ConfigureAwait(false);
            _singleFileWorker = null;
        }

        if (isolateSingleWorker)
        {
            _singleFileWorker = new WorkerSession(launcher, spec);
            await _singleFileWorker.WaitForReadyAsync().ConfigureAwait(false);
            return _singleFileWorker;
        }

        if (_warmWorker is not null && (_warmWorker.ShouldRecycle || _warmWorker.IsSandboxed != launcher.IsSandboxed))
        {
            await _warmWorker.DisposeAsync().ConfigureAwait(false);
            _warmWorker = null;
        }

        if (_warmWorker is null)
        {
            _warmWorker = new WorkerSession(launcher, spec);
            await _warmWorker.WaitForReadyAsync().ConfigureAwait(false);
        }

        return _warmWorker;
    }

    private async Task ReleaseCurrentFileAsync()
    {
        _pdfPageCts?.Cancel();
        _pdfPageCts?.Dispose();
        _pdfPageCts = null;
        _scrubDebounceTimer?.Dispose();
        _scrubDebounceTimer = null;
        _scrubCts?.Cancel();
        _scrubCts?.Dispose();
        _scrubCts = null;

        if (_activeFileWorker is not null && _activeFileId.HasValue)
        {
            await _activeFileWorker.CloseFileAsync(_activeFileId.Value, disposeSource: true).ConfigureAwait(false);
        }

        _activeFileId = null;
        _activeFileWorker = null;

        if (_singleFileWorker is not null)
        {
            await _singleFileWorker.DisposeAsync().ConfigureAwait(false);
            _singleFileWorker = null;
        }
    }

    private void CancelAndResetActiveFile()
    {
        CancelPendingDebouncedReload();
        _loadCts?.Cancel();
        _ = ReleaseCurrentFileAsync();
    }

    private void OpenExternally()
    {
        if (_currentItem is null || !_canOpenLocally())
        {
            return;
        }

        var fullPath = _currentItem.FullPath;
        if (!File.Exists(fullPath) && !ShellFileOpener.IsLaunchableBundle(fullPath, System.IO.Directory.Exists(fullPath), OperatingSystem.IsMacOS()))
        {
            return;
        }

        _ = OpenExternallyAsync(_currentItem);
    }

    internal async Task OpenExternallyAsync(FileViewModel item)
    {
        try
        {
            await _shellFileOpener.OpenAsync(item.FullPath);
        }
        catch (Exception ex) when (_showFailureDialog is not null)
        {
            await _showFailureDialog(
                "Could not open file",
                $"Could not open '{item.Name}'. {Utils.FailureText.Describe(ex)}",
                ex.ToString(),
                ErrorCatalog.Classify(ex),
                false);
        }
        catch
        {
        }
    }

    private void RaiseQuickViewSideProperties()
    {
        this.RaisePropertyChanged(nameof(IsQuickViewOnLeft));
        this.RaisePropertyChanged(nameof(IsQuickViewOnRight));
        this.RaisePropertyChanged(nameof(IsAnyPreviewOpen));
    }

    public (double? X, double? Y, double? Width, double? Height) GetSavedWindowGeometry()
    {
        var s = _settingsService?.Current;
        return s is null ? (null, null, null, null) : (s.PreviewWindowX, s.PreviewWindowY, s.PreviewWindowWidth, s.PreviewWindowHeight);
    }

    public void SaveWindowGeometry(double? x, double? y, double width, double height)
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
            _settingsService.Current.PreviewWindowX = x.Value;
            _settingsService.Current.PreviewWindowY = y.Value;
        }

        _settingsService.Current.PreviewWindowWidth = width;
        _settingsService.Current.PreviewWindowHeight = height;
        _settingsService.Save();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelPendingDebouncedReload();
        _debounceTimer?.Dispose();
        _scrubDebounceTimer?.Dispose();
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _pdfPageCts?.Cancel();
        _pdfPageCts?.Dispose();
        _scrubCts?.Cancel();
        _scrubCts?.Dispose();
        if (_singleFileWorker is not null)
        {
            _ = _singleFileWorker.DisposeAsync();
            _singleFileWorker = null;
        }
        if (_warmWorker is not null)
        {
            _ = _warmWorker.DisposeAsync();
            _warmWorker = null;
        }
        ViewModel.Dispose();
    }
}
