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
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CrabCommander.Common;
using CrabCommander.DecoderWorker;
using CrabCommander.UI.Commands;
using CrabCommander.UI.ViewModels;
using ReactiveUI;

namespace CrabCommander.UI.Preview;

public sealed record ArchiveEntryRow(string Path, string SizeText, string CompressedText, string ModifiedText, bool IsDirectory);

public sealed class ContactSheetItem : ReactiveObject, IDisposable
{
    public ContactSheetItem(long timestampMs, WriteableBitmap? thumbnail, ICommand selectCommand, double tileWidth = 195, double tileHeight = 109)
    {
        _timestampMs = timestampMs;
        _timestampLabel = thumbnail is not null ? PreviewViewModel.FormatDurationMs(timestampMs) : "--:--";
        _thumbnail = thumbnail;
        _isLoaded = thumbnail is not null;
        _tileWidth = tileWidth;
        _tileHeight = tileHeight;
        SelectCommand = selectCommand;
    }

    private long _timestampMs;
    public long TimestampMs
    {
        get => _timestampMs;
        private set => this.RaiseAndSetIfChanged(ref _timestampMs, value);
    }

    private string _timestampLabel;
    public string TimestampLabel
    {
        get => _timestampLabel;
        private set => this.RaiseAndSetIfChanged(ref _timestampLabel, value);
    }

    private WriteableBitmap? _thumbnail;
    public WriteableBitmap? Thumbnail
    {
        get => _thumbnail;
        private set
        {
            if (ReferenceEquals(_thumbnail, value))
            {
                return;
            }

            var old = _thumbnail;
            _thumbnail = value;
            this.RaisePropertyChanged();
            old?.Dispose();
        }
    }

    private bool _isLoaded;
    public bool IsLoaded
    {
        get => _isLoaded;
        private set => this.RaiseAndSetIfChanged(ref _isLoaded, value);
    }

    private double _tileWidth;
    public double TileWidth
    {
        get => _tileWidth;
        set => this.RaiseAndSetIfChanged(ref _tileWidth, value);
    }

    private double _tileHeight;
    public double TileHeight
    {
        get => _tileHeight;
        set => this.RaiseAndSetIfChanged(ref _tileHeight, value);
    }

    public ICommand SelectCommand { get; }

    public void UpdateFrame(long timestampMs, WriteableBitmap? thumbnail)
    {
        TimestampMs = timestampMs;
        TimestampLabel = PreviewViewModel.FormatDurationMs(timestampMs);
        Thumbnail = thumbnail;
        IsLoaded = true;
    }

    public void Dispose()
    {
        Thumbnail = null;
        (SelectCommand as IDisposable)?.Dispose();
    }
}

/// <summary>
/// Shared ViewModel powering both the floating F3 <c>PreviewWindow</c> and opposite-pane Ctrl+Q Quick View.
/// </summary>
public sealed class PreviewViewModel : ViewModelBase, IDisposable
{
    public const int DefaultVideoContactSheetCount = 16;
    public const double DefaultVideoAspectRatio = 16.0 / 9.0;
    public const double VideoGridOuterPadding = 4.0;
    public const double VideoGridGap = 3.0;

    private readonly List<int> _searchMatchOffsets = [];
    private readonly List<int> _pdfMatchRunIndices = [];
    private readonly Action<int>? _navigatePdfPageAction;
    private readonly Action<long>? _scrubVideoAction;
    private readonly Action _enableUnsandboxedAction;
    private readonly Action? _retryAction;
    private WriteableBitmap? _previewBitmap;
    private double _imageViewportWidth;
    private double _imageViewportHeight;
    private double _videoViewportWidth;
    private double _videoViewportHeight;
    private int _videoSourceWidth;
    private int _videoSourceHeight;
    private bool _hasKnownVideoAspect;
    private CancellationTokenSource? _copyFeedbackCts;
    private bool _suppressVideoSeek;

    public PreviewViewModel(
        Action closeAction,
        Action openExternallyAction,
        Action loadMoreTextAction,
        Action toggleHexModeAction,
        Action enableUnsandboxedAction,
        Action<int>? navigatePdfPageAction = null,
        Action<long>? scrubVideoAction = null,
        Action? retryAction = null,
        Action? showErrorDialogAction = null)
    {
        _navigatePdfPageAction = navigatePdfPageAction;
        _scrubVideoAction = scrubVideoAction;
        _enableUnsandboxedAction = enableUnsandboxedAction;
        _retryAction = retryAction;

        CloseCommand = ReactiveCommand.Create(closeAction);
        OpenExternallyCommand = ReactiveCommand.Create(openExternallyAction, this.WhenAnyValue(x => x.CanOpenExternally));
        LoadMoreTextCommand = ReactiveCommand.Create(loadMoreTextAction, this.WhenAnyValue(x => x.CanLoadMoreText));
        ToggleHexModeCommand = ReactiveCommand.Create(toggleHexModeAction, this.WhenAnyValue(x => x.HasActiveFile));
        EnableUnsandboxedPreviewCommand = ReactiveCommand.Create(enableUnsandboxedAction);
        RetryCommand = ReactiveCommand.Create(() => retryAction?.Invoke(), this.WhenAnyValue(x => x.HasError));
        ShowErrorDialogCommand = ReactiveCommand.Create(() => showErrorDialogAction?.Invoke(), this.WhenAnyValue(x => x.HasError));

        ZoomInCommand = ReactiveCommand.Create(() => SetZoom(Math.Clamp(GetCurrentEffectiveZoom() * 1.25, 0.1, 8.0)), this.WhenAnyValue(x => x.IsZoomableMode));
        ZoomOutCommand = ReactiveCommand.Create(() => SetZoom(Math.Clamp(GetCurrentEffectiveZoom() / 1.25, 0.1, 8.0)), this.WhenAnyValue(x => x.IsZoomableMode));
        FitToWindowCommand = ReactiveCommand.Create(() =>
        {
            IsFitToWindow = true;
            ZoomFactor = 1.0;
        }, this.WhenAnyValue(x => x.IsZoomableMode));
        ActualSizeCommand = ReactiveCommand.Create(() =>
        {
            IsFitToWindow = false;
            ZoomFactor = 1.0;
        }, this.WhenAnyValue(x => x.IsZoomableMode));

        PrevPdfPageCommand = ReactiveCommand.Create(
            () => _navigatePdfPageAction?.Invoke(PdfPageIndex - 1),
            this.WhenAnyValue(x => x.IsPdfMode, x => x.PdfPageIndex, (pdf, idx) => pdf && idx > 0));
        NextPdfPageCommand = ReactiveCommand.Create(
            () => _navigatePdfPageAction?.Invoke(PdfPageIndex + 1),
            this.WhenAnyValue(x => x.IsPdfMode, x => x.PdfPageIndex, x => x.PdfPageCount, (pdf, idx, count) => pdf && idx + 1 < count));

        ToggleFindCommand = ReactiveCommand.Create(() =>
        {
            IsFindBarOpen = !IsFindBarOpen;
            if (!IsFindBarOpen)
            {
                SearchQuery = string.Empty;
            }
        });
        CloseFindCommand = ReactiveCommand.Create(() =>
        {
            IsFindBarOpen = false;
            SearchQuery = string.Empty;
        });
        FindNextCommand = ReactiveCommand.Create(() => StepSearch(1), this.WhenAnyValue(x => x.SearchMatchCount, c => c > 0));
        FindPreviousCommand = ReactiveCommand.Create(() => StepSearch(-1), this.WhenAnyValue(x => x.SearchMatchCount, c => c > 0));
        WindowF3Command = ReactiveCommand.Create(() =>
        {
            if (IsFindBarOpen)
            {
                if (SearchMatchCount > 0)
                {
                    StepSearch(1);
                }
            }
            else
            {
                closeAction();
            }
        });
        WindowEscapeCommand = ReactiveCommand.Create(() =>
        {
            if (IsFindBarOpen)
            {
                IsFindBarOpen = false;
                SearchQuery = string.Empty;
            }
            else if (IsVideoFrameExpanded)
            {
                CloseVideoFrame();
            }
            else
            {
                closeAction();
            }
        });
        CloseVideoFrameCommand = ReactiveCommand.Create(
            CloseVideoFrame,
            this.WhenAnyValue(x => x.IsVideoFrameExpanded));
    }

    public ObservableCollection<ArchiveEntryRow> ArchiveEntries { get; } = [];
    public ObservableCollection<ContactSheetItem> ContactSheetFrames { get; } = [];

    public string FileName
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(PathTooltipText));
        }
    } = "No file selected";

    public string FullPath
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(PathTooltipText));
        }
    } = string.Empty;

    public string FileSizeText
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HeaderMetadataLine));
        }
    } = string.Empty;

    public string MetadataSummary
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HeaderMetadataLine));
        }
    } = string.Empty;

    public string HeaderMetadataLine
    {
        get
        {
            if (string.IsNullOrWhiteSpace(FileSizeText))
            {
                return MetadataSummary;
            }

            if (string.IsNullOrWhiteSpace(MetadataSummary))
            {
                return FileSizeText;
            }

            return $"{FileSizeText} · {MetadataSummary}";
        }
    }

    public bool IsPathCopied
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(PathTooltipText));
        }
    }

    public string PathTooltipText
    {
        get
        {
            if (IsPathCopied)
            {
                return "Copied full path!";
            }

            if (!string.IsNullOrEmpty(FullPath))
            {
                return $"{FileName}{Environment.NewLine}{FullPath}{Environment.NewLine}Click icon to copy full path";
            }

            return FileName;
        }
    }

    public void NotifyPathCopied()
    {
        _copyFeedbackCts?.Cancel();
        _copyFeedbackCts?.Dispose();
        var cts = new CancellationTokenSource();
        _copyFeedbackCts = cts;
        IsPathCopied = true;

        _ = ResetCopyFeedbackAsync(cts.Token);
    }

    private async Task ResetCopyFeedbackAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(1500, ct);
            if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
            {
                IsPathCopied = false;
            }
            else
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!ct.IsCancellationRequested)
                    {
                        IsPathCopied = false;
                    }
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public bool HasActiveFile
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool CanOpenExternally
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(CanOpenVideoExternally));
            this.RaisePropertyChanged(nameof(CanOpenNonVideoExternally));
        }
    }

    public bool CanOpenVideoExternally => CanOpenExternally && IsVideoMode;
    public bool CanOpenNonVideoExternally => CanOpenExternally && !IsVideoMode;

    public bool IsLoading
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public string ErrorMessage
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HasError));
            this.RaisePropertyChanged(nameof(CopyableErrorText));
        }
    } = string.Empty;

    public string ErrorDetail
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HasErrorDetail));
            this.RaisePropertyChanged(nameof(CopyableErrorText));
        }
    } = string.Empty;

    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);
    public bool HasErrorDetail => !string.IsNullOrEmpty(ErrorDetail);
    public string CopyableErrorText => HasErrorDetail ? $"{ErrorMessage}{Environment.NewLine}{Environment.NewLine}{ErrorDetail}" : ErrorMessage;

    public bool CanEnableUnsandboxedOptIn
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public ErrorDialogViewModel? ErrorPanel
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool IsUnsandboxedWarningVisible
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(SandboxBadgeText));
            this.RaisePropertyChanged(nameof(SandboxTooltipText));
        }
    }

    public bool IsSandboxed
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(SandboxBadgeText));
            this.RaisePropertyChanged(nameof(SandboxTooltipText));
        }
    } = true;

    public string SandboxStatusText
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(SandboxTooltipText));
        }
    } = string.Empty;

    public string IsolationReason
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HasIsolationReason));
            this.RaisePropertyChanged(nameof(SandboxTooltipText));
        }
    } = string.Empty;

    public bool HasIsolationReason => !string.IsNullOrEmpty(IsolationReason);

    public string SandboxBadgeText => IsSandboxed
        ? "Sandboxed"
        : (IsUnsandboxedWarningVisible ? "Unsandboxed" : "No Sandbox");

    public string SandboxTooltipText
    {
        get
        {
            if (string.IsNullOrEmpty(SandboxStatusText))
            {
                return IsolationReason;
            }

            return HasIsolationReason
                ? $"{SandboxStatusText}{Environment.NewLine}{IsolationReason}"
                : SandboxStatusText;
        }
    }

    public PreviewContentKind ContentKind
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(IsPdfIcon));
            this.RaisePropertyChanged(nameof(IsVideoIcon));
            this.RaisePropertyChanged(nameof(IsImageIcon));
            this.RaisePropertyChanged(nameof(IsArchiveIcon));
            this.RaisePropertyChanged(nameof(IsCodeOrTextIcon));
            this.RaisePropertyChanged(nameof(IsGenericFileIcon));
        }
    }

    public bool IsPdfIcon => ContentKind == PreviewContentKind.Pdf;
    public bool IsVideoIcon => ContentKind == PreviewContentKind.Video;
    public bool IsImageIcon => ContentKind == PreviewContentKind.Image;
    public bool IsArchiveIcon => ContentKind == PreviewContentKind.Archive;
    public bool IsCodeOrTextIcon => ContentKind is PreviewContentKind.Text or PreviewContentKind.Hex;
    public bool IsGenericFileIcon =>
        !IsPdfIcon && !IsVideoIcon && !IsImageIcon && !IsArchiveIcon && !IsCodeOrTextIcon;

    public bool IsTextMode
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool IsHexMode
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool IsImageMode
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(IsZoomableMode));
        }
    }

    public bool IsPdfMode
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(IsZoomableMode));
            this.RaisePropertyChanged(nameof(IsFindSupported));
        }
    }

    public bool IsVideoMode
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(CanOpenVideoExternally));
            this.RaisePropertyChanged(nameof(CanOpenNonVideoExternally));
            this.RaisePropertyChanged(nameof(IsVideoGridVisible));
            this.RaisePropertyChanged(nameof(IsVideoExpandedVisible));
            this.RaisePropertyChanged(nameof(IsZoomableMode));
        }
    }

    public bool IsVideoFrameExpanded
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(IsVideoGridVisible));
            this.RaisePropertyChanged(nameof(IsVideoExpandedVisible));
            this.RaisePropertyChanged(nameof(IsZoomableMode));
        }
    }

    public bool IsVideoGridVisible => IsVideoMode && !IsVideoFrameExpanded;
    public bool IsVideoExpandedVisible => IsVideoMode && IsVideoFrameExpanded;

    public bool IsZoomableMode => IsImageMode || IsPdfMode || IsVideoExpandedVisible;

    public bool IsFindSupported => IsTextMode || IsPdfMode;

    public int PdfPageIndex
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(PdfPageLabel));
            this.RaisePropertyChanged(nameof(PdfPageShortLabel));
        }
    }

    public int PdfPageCount
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(PdfPageLabel));
            this.RaisePropertyChanged(nameof(PdfPageShortLabel));
        }
    }

    public string PdfPageLabel => PdfPageCount > 0 ? $"Page {PdfPageIndex + 1} / {PdfPageCount}" : string.Empty;
    public string PdfPageShortLabel => PdfPageCount > 0 ? $"{PdfPageIndex + 1} / {PdfPageCount}" : string.Empty;

    public IReadOnlyList<PdfCharRun> PdfTextRuns
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = Array.Empty<PdfCharRun>();

    public string SelectedPdfText
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = string.Empty;

    public IReadOnlyList<int> MatchingPdfRunIndices => _pdfMatchRunIndices;

    public int ActivePdfMatchRunIndex
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = -1;

    public double VideoDurationMs
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(VideoTimeLabel));
            this.RaisePropertyChanged(nameof(HasVideoDuration));
        }
    }

    public bool HasVideoDuration => VideoDurationMs > 0;

    public double VideoPositionMs
    {
        get;
        set
        {
            if (Math.Abs(field - value) < 0.5)
            {
                return;
            }
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(VideoTimeLabel));
            if (!_suppressVideoSeek)
            {
                _scrubVideoAction?.Invoke((long)Math.Round(value));
            }
        }
    }

    public string VideoTimeLabel =>
        $"{FormatDurationMs((long)Math.Round(VideoPositionMs))} / {FormatDurationMs((long)Math.Round(VideoDurationMs))}";

    public bool IsArchiveMode
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool IsFallbackMode
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public string FallbackMessage
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = string.Empty;

    public string DisplayText
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = string.Empty;

    public long NextTextOffset
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool CanLoadMoreText
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool ArchiveTruncated
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public WriteableBitmap? PreviewBitmap
    {
        get => _previewBitmap;
        private set
        {
            if (ReferenceEquals(_previewBitmap, value))
            {
                return;
            }

            var old = _previewBitmap;
            _previewBitmap = value;
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(HasPreviewBitmap));
            old?.Dispose();
        }
    }

    public bool HasPreviewBitmap => _previewBitmap is not null;

    public ContactSheetItem? SelectedContactSheetItem
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public string ExpandedVideoTimestampLabel
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = string.Empty;

    public double VideoAspectRatio
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = DefaultVideoAspectRatio;

    public int VideoGridColumns
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = 4;

    public double VideoTileWidth
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = 195;

    public double VideoTileHeight
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = 109;

    public int SourceImageWidth
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public int SourceImageHeight
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool IsFitToWindow
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(ImageStretchMode));
            this.RaisePropertyChanged(nameof(ImageStretchDirection));
            this.RaisePropertyChanged(nameof(ImageScrollBarVisibility));
            this.RaisePropertyChanged(nameof(ZoomLabel));
            this.RaisePropertyChanged(nameof(IsActualSizeActive));
            this.RaisePropertyChanged(nameof(ImageRenderWidth));
            this.RaisePropertyChanged(nameof(ImageRenderHeight));
        }
    } = true;

    public double ZoomFactor
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(ZoomLabel));
            this.RaisePropertyChanged(nameof(IsActualSizeActive));
            this.RaisePropertyChanged(nameof(ImageRenderWidth));
            this.RaisePropertyChanged(nameof(ImageRenderHeight));
        }
    } = 1.0;

    public bool IsActualSizeActive => !IsFitToWindow && Math.Abs(ZoomFactor - 1.0) < 0.005;

    public Avalonia.Media.Stretch ImageStretchMode => Avalonia.Media.Stretch.Uniform;

    public Avalonia.Media.StretchDirection ImageStretchDirection =>
        IsFitToWindow ? Avalonia.Media.StretchDirection.DownOnly : Avalonia.Media.StretchDirection.Both;

    public Avalonia.Controls.Primitives.ScrollBarVisibility ImageScrollBarVisibility =>
        IsFitToWindow
            ? Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
            : Avalonia.Controls.Primitives.ScrollBarVisibility.Auto;

    public void UpdateImageViewportSize(double width, double height)
    {
        _imageViewportWidth = width > 0 ? width : 0;
        _imageViewportHeight = height > 0 ? height : 0;
    }

    private double GetCurrentEffectiveZoom()
    {
        if (!IsFitToWindow)
        {
            return ZoomFactor;
        }

        if (_imageViewportWidth > 16 && _imageViewportHeight > 16 && SourceImageWidth > 0 && SourceImageHeight > 0)
        {
            var fitScale = Math.Min(
                1.0,
                Math.Min((_imageViewportWidth - 16) / SourceImageWidth, (_imageViewportHeight - 16) / SourceImageHeight));
            return Math.Clamp(fitScale, 0.1, 8.0);
        }

        return ZoomFactor;
    }

    public double ImageRenderWidth =>
        !IsFitToWindow && SourceImageWidth > 0 ? Math.Max(16, Math.Round(SourceImageWidth * ZoomFactor)) : double.NaN;

    public double ImageRenderHeight =>
        !IsFitToWindow && SourceImageHeight > 0 ? Math.Max(16, Math.Round(SourceImageHeight * ZoomFactor)) : double.NaN;

    public string ZoomLabel => IsFitToWindow ? "Fit" : $"{Math.Round(ZoomFactor * 100):0}%";

    // Find in text / hex
    public bool IsFindBarOpen
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public string SearchQuery
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            RecomputeSearchMatches();
        }
    } = string.Empty;

    public int SearchMatchCount
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(SearchStatusText));
        }
    }

    public int SearchCurrentIndex
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(SearchStatusText));
        }
    }

    public string SearchStatusText => string.IsNullOrEmpty(SearchQuery)
        ? string.Empty
        : SearchMatchCount == 0
            ? "0 matches"
            : $"{SearchCurrentIndex + 1} / {SearchMatchCount}";

    public int SelectionStart
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public int SelectionEnd
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public KeyGesture CloseWindowGesture => CommandGestures.CloseWindowGesture;
    public KeyGesture FindGesture => CommandGestures.FindGesture;
    public string FindPlaceholder => $"Find ({CommandGestures.Find})...";

    public ICommand CloseCommand { get; }
    public ICommand OpenExternallyCommand { get; }
    public ICommand LoadMoreTextCommand { get; }
    public ICommand ToggleHexModeCommand { get; }
    public ICommand EnableUnsandboxedPreviewCommand { get; }
    public ICommand RetryCommand { get; }
    public ICommand ShowErrorDialogCommand { get; }
    public ICommand ZoomInCommand { get; }
    public ICommand ZoomOutCommand { get; }
    public ICommand FitToWindowCommand { get; }
    public ICommand ActualSizeCommand { get; }
    public ICommand PrevPdfPageCommand { get; }
    public ICommand NextPdfPageCommand { get; }
    public ICommand ToggleFindCommand { get; }
    public ICommand CloseFindCommand { get; }
    public ICommand FindNextCommand { get; }
    public ICommand FindPreviousCommand { get; }
    public ICommand WindowF3Command { get; }
    public ICommand WindowEscapeCommand { get; }
    public ICommand CloseVideoFrameCommand { get; }

    public void BeginLoading(string fileName, string fullPath, long sizeBytes, bool canOpenExternally, string isolationReason)
    {
        ClearModes();
        FileName = fileName;
        FullPath = fullPath;
        FileSizeText = FormatByteSize(sizeBytes);
        MetadataSummary = "Inspecting...";
        HasActiveFile = true;
        CanOpenExternally = canOpenExternally;
        IsFitToWindow = true;
        ZoomFactor = 1.0;
        IsolationReason = isolationReason;
        ErrorMessage = string.Empty;
        ErrorDetail = string.Empty;
        ErrorPanel = null;
        CanEnableUnsandboxedOptIn = false;
        IsLoading = true;
    }

    public void ShowFallback(string fileName, string fullPath, string title, string message, long sizeBytes = 0, bool canEnableUnsandboxed = false)
    {
        ClearModes();
        FileName = fileName;
        FullPath = fullPath;
        FileSizeText = sizeBytes > 0 ? FormatByteSize(sizeBytes) : string.Empty;
        MetadataSummary = title;
        HasActiveFile = false;
        CanOpenExternally = false;
        CanEnableUnsandboxedOptIn = canEnableUnsandboxed;
        ErrorMessage = canEnableUnsandboxed ? message : string.Empty;
        ErrorDetail = string.Empty;
        ErrorPanel = null;
        FallbackMessage = message;
        IsFallbackMode = !canEnableUnsandboxed;
        IsLoading = false;
    }

    public void ShowError(string message, string? detail = null, bool canEnableUnsandboxed = false, ErrorClass errorClass = ErrorClass.Unknown)
    {
        ClearModes();
        ErrorMessage = message;
        ErrorDetail = detail ?? string.Empty;
        CanEnableUnsandboxedOptIn = canEnableUnsandboxed;
        ErrorPanel = new ErrorDialogViewModel(
            title: canEnableUnsandboxed ? "Preview sandbox unavailable" : "Preview error",
            summary: message,
            detail: detail,
            errorClass: errorClass,
            showOk: false,
            canRetryOverride: true,
            onRetry: _retryAction,
            canAllowUnsandboxed: canEnableUnsandboxed,
            onAllowUnsandboxed: _enableUnsandboxedAction);
        MetadataSummary = canEnableUnsandboxed ? "Sandbox unavailable" : "Preview error";
        IsLoading = false;
    }

    public void SetTextPage(ReadTextPageReply reply, bool append, bool forceHex)
    {
        if (!append)
        {
            ClearModes();
        }

        IsLoading = false;
        ErrorMessage = string.Empty;
        CanEnableUnsandboxedOptIn = false;

        var hexMode = forceHex || reply.IsBinaryFallback;
        ContentKind = hexMode ? PreviewContentKind.Hex : PreviewContentKind.Text;
        IsTextMode = !hexMode;
        IsHexMode = hexMode;

        string chunkText;
        if (hexMode)
        {
            chunkText = FormatHexDump(reply.RawBytes.Span, reply.ByteOffset);
        }
        else
        {
            var sb = new StringBuilder();
            for (var i = 0; i < reply.Lines.Count; i++)
            {
                if (i > 0 || (append && DisplayText.Length > 0))
                {
                    sb.AppendLine();
                }
                sb.Append(reply.Lines[i].Text);
            }
            chunkText = sb.ToString();
        }

        DisplayText = append && DisplayText.Length > 0 ? DisplayText + chunkText : chunkText;
        NextTextOffset = reply.NextOffset;
        CanLoadMoreText = reply.HasMore;
        RecomputeSearchMatches();
    }

    public int? HighlightedLineNumber
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public int JumpSelectionVersion
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>
    /// Selects the target match line (or matched line text / find query closest to
    /// <paramref name="approxTargetByteOffsetInChunk"/>) inside <see cref="DisplayText"/>
    /// and notifies views to scroll the caret/selection into view.
    /// </summary>
    public bool ApplyNavigationTarget(
        int? lineNumber,
        string? findQuery,
        bool chunkStartedAtZero = true,
        string? matchLineText = null,
        int? approxTargetByteOffsetInChunk = null)
    {
        var text = DisplayText;
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var lineStart = -1;
        var lineEnd = -1;

        if (chunkStartedAtZero && lineNumber is > 0)
        {
            var currentLine = 1;
            var pos = 0;
            while (pos <= text.Length)
            {
                if (currentLine == lineNumber.Value)
                {
                    lineStart = pos;
                    var nl = text.IndexOf('\n', pos);
                    lineEnd = nl >= 0 ? nl : text.Length;
                    if (lineEnd > lineStart && text[lineEnd - 1] == '\r')
                    {
                        lineEnd--;
                    }
                    break;
                }

                var nextNl = text.IndexOf('\n', pos);
                if (nextNl < 0)
                {
                    break;
                }

                pos = nextNl + 1;
                currentLine++;
            }
        }

        if (lineStart >= 0 && lineEnd >= lineStart)
        {
            if (!string.IsNullOrEmpty(findQuery))
            {
                var subIdx = text.IndexOf(findQuery, lineStart, lineEnd - lineStart, StringComparison.OrdinalIgnoreCase);
                if (subIdx >= 0)
                {
                    SelectionStart = subIdx;
                    SelectionEnd = subIdx + findQuery.Length;
                    HighlightedLineNumber = lineNumber;
                    JumpSelectionVersion++;
                    return true;
                }
            }

            SelectionStart = lineStart;
            SelectionEnd = lineEnd;
            HighlightedLineNumber = lineNumber;
            JumpSelectionVersion++;
            return true;
        }

        if (!string.IsNullOrEmpty(matchLineText))
        {
            var needle = matchLineText.TrimEnd('\r', '\n');
            if (needle.Length > 0)
            {
                var bestIdx = FindClosestOccurrence(text, needle, approxTargetByteOffsetInChunk, StringComparison.Ordinal);
                if (bestIdx < 0)
                {
                    bestIdx = FindClosestOccurrence(text, needle, approxTargetByteOffsetInChunk, StringComparison.OrdinalIgnoreCase);
                }

                if (bestIdx >= 0)
                {
                    var matchEnd = bestIdx + needle.Length;
                    if (!string.IsNullOrEmpty(findQuery))
                    {
                        var subIdx = text.IndexOf(findQuery, bestIdx, needle.Length, StringComparison.OrdinalIgnoreCase);
                        if (subIdx >= 0)
                        {
                            SelectionStart = subIdx;
                            SelectionEnd = subIdx + findQuery.Length;
                            HighlightedLineNumber = lineNumber;
                            JumpSelectionVersion++;
                            return true;
                        }
                    }

                    SelectionStart = bestIdx;
                    SelectionEnd = matchEnd;
                    HighlightedLineNumber = lineNumber;
                    JumpSelectionVersion++;
                    return true;
                }
            }
        }

        if (!string.IsNullOrEmpty(findQuery))
        {
            var matchIdx = FindClosestOccurrence(text, findQuery, approxTargetByteOffsetInChunk, StringComparison.OrdinalIgnoreCase);
            if (matchIdx >= 0)
            {
                SelectionStart = matchIdx;
                SelectionEnd = matchIdx + findQuery.Length;
                HighlightedLineNumber = lineNumber;
                JumpSelectionVersion++;
                return true;
            }
        }

        return false;
    }

    private static int FindClosestOccurrence(string text, string needle, int? approxByteOffset, StringComparison comparison)
    {
        var idx = text.IndexOf(needle, 0, comparison);
        if (idx < 0 || !approxByteOffset.HasValue)
        {
            return idx;
        }

        var target = approxByteOffset.Value;
        var bestIdx = idx;
        var bestDist = Math.Abs(System.Text.Encoding.UTF8.GetByteCount(text.AsSpan(0, idx)) - target);

        var nextStart = idx + 1;
        while (nextStart < text.Length)
        {
            var next = text.IndexOf(needle, nextStart, comparison);
            if (next < 0)
            {
                break;
            }

            var dist = Math.Abs(System.Text.Encoding.UTF8.GetByteCount(text.AsSpan(0, next)) - target);
            if (dist < bestDist)
            {
                bestDist = dist;
                bestIdx = next;
            }

            nextStart = next + 1;
        }

        return bestIdx;
    }

    public void SetImage(RenderImageReply reply)
    {
        ClearModes();
        IsLoading = false;
        ErrorMessage = string.Empty;
        CanEnableUnsandboxedOptIn = false;

        ContentKind = PreviewContentKind.Image;
        IsImageMode = true;
        IsFitToWindow = true;
        ZoomFactor = 1.0;
        SourceImageWidth = reply.SourceWidth > 0 ? reply.SourceWidth : reply.Width;
        SourceImageHeight = reply.SourceHeight > 0 ? reply.SourceHeight : reply.Height;
        MetadataSummary = string.IsNullOrWhiteSpace(reply.MetadataSummary)
            ? $"{SourceImageWidth} x {SourceImageHeight}"
            : reply.MetadataSummary;

        PreviewBitmap = CreateBitmapFromBgra(reply.Width, reply.Height, reply.Bgra8888.Span);
        this.RaisePropertyChanged(nameof(ImageRenderWidth));
        this.RaisePropertyChanged(nameof(ImageRenderHeight));
    }

    public void SetArchive(ListArchiveReply reply)
    {
        ClearModes();
        IsLoading = false;
        ErrorMessage = string.Empty;
        CanEnableUnsandboxedOptIn = false;

        ContentKind = PreviewContentKind.Archive;
        IsArchiveMode = true;
        ArchiveTruncated = reply.Truncated;
        ArchiveEntries.Clear();
        foreach (var entry in reply.Entries)
        {
            var modified = entry.ModifiedUtcTicks > 0
                ? new DateTime(entry.ModifiedUtcTicks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                : string.Empty;
            var sizeText = entry.IsDirectory ? "<DIR>" : FormatByteSize(entry.SizeBytes);
            var compressedText = entry.IsDirectory ? string.Empty : FormatByteSize(entry.CompressedBytes);
            ArchiveEntries.Add(new ArchiveEntryRow(entry.Path, sizeText, compressedText, modified, entry.IsDirectory));
        }

        MetadataSummary = $"{reply.FormatName} ({ArchiveEntries.Count}{(reply.Truncated ? "+" : "")} entries)";
    }

    public void SetPdfPage(RenderPdfPageReply reply)
    {
        if (!IsPdfMode)
        {
            ClearModes();
            ContentKind = PreviewContentKind.Pdf;
            IsPdfMode = true;
        }
        else
        {
            SelectedPdfText = string.Empty;
            _pdfMatchRunIndices.Clear();
            ActivePdfMatchRunIndex = -1;
        }

        IsLoading = false;
        ErrorMessage = string.Empty;
        CanEnableUnsandboxedOptIn = false;

        PdfPageIndex = reply.PageIndex;
        PdfPageCount = reply.PageCount;
        SourceImageWidth = reply.Width;
        SourceImageHeight = reply.Height;
        PdfTextRuns = reply.TextRuns.ToArray();
        PreviewBitmap = CreateBitmapFromBgra(reply.Width, reply.Height, reply.Bgra8888.Span);
        MetadataSummary = $"PDF · Page {reply.PageIndex + 1} / {reply.PageCount}";
        this.RaisePropertyChanged(nameof(ImageRenderWidth));
        this.RaisePropertyChanged(nameof(ImageRenderHeight));
        RecomputeSearchMatches();
    }

    public void BeginVideo(long durationMs, string summary) =>
        BeginVideo(durationMs, 0, 0, summary);

    public void BeginVideo(long durationMs, int videoWidth, int videoHeight, string summary)
    {
        ClearModes();
        IsLoading = false;
        ErrorMessage = string.Empty;
        CanEnableUnsandboxedOptIn = false;

        ContentKind = PreviewContentKind.Video;
        IsVideoMode = true;
        IsVideoFrameExpanded = false;
        SelectedContactSheetItem = null;
        ExpandedVideoTimestampLabel = string.Empty;
        VideoDurationMs = Math.Max(0, durationMs);
        SetVideoPositionSilently(0);
        MetadataSummary = summary;

        _videoSourceWidth = videoWidth;
        _videoSourceHeight = videoHeight;
        _hasKnownVideoAspect = videoWidth > 0 && videoHeight > 0;
        VideoAspectRatio = _hasKnownVideoAspect
            ? Math.Clamp((double)videoWidth / videoHeight, 0.4, 2.6)
            : DefaultVideoAspectRatio;

        RefreshVideoTileLayout();

        for (var i = 0; i < DefaultVideoContactSheetCount; i++)
        {
            ContactSheetFrames.Add(CreateContactSheetItem(0, null));
        }
    }

    private ContactSheetItem CreateContactSheetItem(long timestampMs, WriteableBitmap? thumbnail)
    {
        ContactSheetItem? created = null;
        var selectCommand = ReactiveCommand.Create(() =>
        {
            if (created is not null)
            {
                OpenVideoFrame(created);
            }
        });
        created = new ContactSheetItem(timestampMs, thumbnail, selectCommand, VideoTileWidth, VideoTileHeight);
        return created;
    }

    public void UpdateVideoViewportSize(double width, double height)
    {
        _videoViewportWidth = width > 0 ? width : 0;
        _videoViewportHeight = height > 0 ? height : 0;
        RefreshVideoTileLayout();
    }

    public static (int Columns, double TileWidth, double TileHeight) ComputeVideoTileLayout(
        double viewportWidth,
        double viewportHeight,
        double aspectRatio)
    {
        var ar = aspectRatio > 0 && !double.IsNaN(aspectRatio) && !double.IsInfinity(aspectRatio)
            ? Math.Clamp(aspectRatio, 0.4, 2.6)
            : DefaultVideoAspectRatio;
        var effW = viewportWidth > 0 ? viewportWidth : 800.0;
        var effH = viewportHeight > 0 ? viewportHeight : 520.0;

        var innerW = Math.Max(120.0, effW - 2.0 * VideoGridOuterPadding);
        var innerH = Math.Max(120.0, effH - 2.0 * VideoGridOuterPadding);
        var columns = innerW < 460.0 ? 2 : 4;
        var rows = DefaultVideoContactSheetCount / columns;

        static (double TileW, double TileH) SizeForWidth(double widthAvail, int cols, double ratio)
        {
            var w = Math.Max(60.0, Math.Floor((widthAvail - VideoGridGap * (cols - 1)) / cols));
            var h = Math.Max(40.0, Math.Floor(w / ratio));
            return (w, h);
        }

        var (tileW, tileH) = SizeForWidth(innerW, columns, ar);
        var totalHeight = rows * tileH + (rows - 1) * VideoGridGap;

        if (totalHeight > innerH)
        {
            if (columns == 4)
            {
                var fitTileH = Math.Max(40.0, Math.Floor((innerH - 3.0 * VideoGridGap) / 4.0));
                var fitTileW = Math.Max(60.0, Math.Floor(fitTileH * ar));
                if (fitTileW >= 0.60 * tileW)
                {
                    return (columns, fitTileW, fitTileH);
                }
            }

            // Recompute width reserving space for the vertical scrollbar so the right column never clips.
            (tileW, tileH) = SizeForWidth(Math.Max(120.0, innerW - 16.0), columns, ar);
        }

        return (columns, tileW, tileH);
    }

    private void RefreshVideoTileLayout()
    {
        var (columns, tileW, tileH) = ComputeVideoTileLayout(_videoViewportWidth, _videoViewportHeight, VideoAspectRatio);
        VideoGridColumns = columns;
        VideoTileWidth = tileW;
        VideoTileHeight = tileH;

        foreach (var item in ContactSheetFrames)
        {
            item.TileWidth = tileW;
            item.TileHeight = tileH;
        }
    }

    public void OpenVideoFrame(ContactSheetItem item)
    {
        if (!IsVideoMode || !item.IsLoaded)
        {
            return;
        }

        SelectedContactSheetItem = item;
        ExpandedVideoTimestampLabel = item.TimestampLabel;
        PreviewBitmap = null;
        SourceImageWidth = _videoSourceWidth > 0 ? _videoSourceWidth : (item.Thumbnail?.PixelSize.Width ?? 0);
        SourceImageHeight = _videoSourceHeight > 0 ? _videoSourceHeight : (item.Thumbnail?.PixelSize.Height ?? 0);
        IsFitToWindow = true;
        ZoomFactor = 1.0;
        IsVideoFrameExpanded = true;
        SetVideoPositionSilently(item.TimestampMs);
        _scrubVideoAction?.Invoke(item.TimestampMs);
        this.RaisePropertyChanged(nameof(ImageRenderWidth));
        this.RaisePropertyChanged(nameof(ImageRenderHeight));
    }

    public void CloseVideoFrame()
    {
        if (!IsVideoFrameExpanded)
        {
            return;
        }

        IsVideoFrameExpanded = false;
        SelectedContactSheetItem = null;
        ExpandedVideoTimestampLabel = string.Empty;
        PreviewBitmap = null;
        IsFitToWindow = true;
        ZoomFactor = 1.0;
    }

    public void SetVideoFrame(ExtractVideoFrameReply reply)
    {
        if (!IsVideoMode)
        {
            ClearModes();
            IsLoading = false;
            ContentKind = PreviewContentKind.Video;
            IsVideoMode = true;
        }

        SourceImageWidth = reply.Width;
        SourceImageHeight = reply.Height;
        PreviewBitmap = CreateBitmapFromBgra(reply.Width, reply.Height, reply.Bgra8888.Span);
        SetVideoPositionSilently(reply.ActualTimestampMs);
        this.RaisePropertyChanged(nameof(ImageRenderWidth));
        this.RaisePropertyChanged(nameof(ImageRenderHeight));
    }

    public void SetContactSheet(ExtractVideoContactSheetReply reply)
    {
        if (!_hasKnownVideoAspect && reply.Frames.Count > 0 && reply.Frames[0].Width > 0 && reply.Frames[0].Height > 0)
        {
            VideoAspectRatio = Math.Clamp((double)reply.Frames[0].Width / reply.Frames[0].Height, 0.4, 2.6);
            RefreshVideoTileLayout();
        }

        for (var i = 0; i < reply.Frames.Count; i++)
        {
            var frame = reply.Frames[i];
            var bmp = CreateBitmapFromBgra(frame.Width, frame.Height, frame.Bgra8888.Span);
            if (i < ContactSheetFrames.Count)
            {
                ContactSheetFrames[i].UpdateFrame(frame.TimestampMs, bmp);
            }
            else
            {
                ContactSheetFrames.Add(CreateContactSheetItem(frame.TimestampMs, bmp));
            }
        }

        if (reply.Frames.Count > 0 && reply.Frames.Count < ContactSheetFrames.Count)
        {
            for (var i = ContactSheetFrames.Count - 1; i >= reply.Frames.Count; i--)
            {
                ContactSheetFrames[i].Dispose();
                ContactSheetFrames.RemoveAt(i);
            }
        }
    }

    public void SetVideoPositionSilently(long timestampMs)
    {
        _suppressVideoSeek = true;
        try
        {
            VideoPositionMs = Math.Clamp(timestampMs, 0, Math.Max(0, VideoDurationMs));
        }
        finally
        {
            _suppressVideoSeek = false;
        }
    }

    public void SetZoom(double factor)
    {
        IsFitToWindow = false;
        ZoomFactor = factor;
    }

    private void DisposeContactSheet()
    {
        foreach (var item in ContactSheetFrames)
        {
            item.Dispose();
        }
        ContactSheetFrames.Clear();
    }

    private void ClearModes()
    {
        IsTextMode = false;
        IsHexMode = false;
        IsImageMode = false;
        IsPdfMode = false;
        IsVideoMode = false;
        IsVideoFrameExpanded = false;
        SelectedContactSheetItem = null;
        ExpandedVideoTimestampLabel = string.Empty;
        _videoSourceWidth = 0;
        _videoSourceHeight = 0;
        _hasKnownVideoAspect = false;
        IsArchiveMode = false;
        IsFallbackMode = false;
        FallbackMessage = string.Empty;
        DisplayText = string.Empty;
        NextTextOffset = 0;
        CanLoadMoreText = false;
        PdfPageIndex = 0;
        PdfPageCount = 0;
        PdfTextRuns = Array.Empty<PdfCharRun>();
        SelectedPdfText = string.Empty;
        _pdfMatchRunIndices.Clear();
        ActivePdfMatchRunIndex = -1;
        VideoDurationMs = 0;
        SetVideoPositionSilently(0);
        DisposeContactSheet();
        ArchiveEntries.Clear();
        ArchiveTruncated = false;
        PreviewBitmap = null;
        SourceImageWidth = 0;
        SourceImageHeight = 0;
        ErrorDetail = string.Empty;
        ErrorPanel = null;
        _searchMatchOffsets.Clear();
        SearchMatchCount = 0;
        SearchCurrentIndex = 0;
        SelectionStart = 0;
        SelectionEnd = 0;
        HighlightedLineNumber = null;
        this.RaisePropertyChanged(nameof(IsFindSupported));
    }

    private void RecomputeSearchMatches()
    {
        _searchMatchOffsets.Clear();
        _pdfMatchRunIndices.Clear();

        if (string.IsNullOrEmpty(SearchQuery))
        {
            SearchMatchCount = 0;
            SearchCurrentIndex = 0;
            ActivePdfMatchRunIndex = -1;
            this.RaisePropertyChanged(nameof(MatchingPdfRunIndices));
            return;
        }

        if (IsPdfMode)
        {
            for (var i = 0; i < PdfTextRuns.Count; i++)
            {
                if (PdfTextRuns[i].Text.Contains(SearchQuery, StringComparison.OrdinalIgnoreCase))
                {
                    _pdfMatchRunIndices.Add(i);
                }
            }
            SearchMatchCount = _pdfMatchRunIndices.Count;
            SearchCurrentIndex = 0;
            ActivePdfMatchRunIndex = _pdfMatchRunIndices.Count > 0 ? _pdfMatchRunIndices[0] : -1;
            this.RaisePropertyChanged(nameof(MatchingPdfRunIndices));
            return;
        }

        if (string.IsNullOrEmpty(DisplayText))
        {
            SearchMatchCount = 0;
            SearchCurrentIndex = 0;
            return;
        }

        var index = 0;
        while ((index = DisplayText.IndexOf(SearchQuery, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            _searchMatchOffsets.Add(index);
            index += Math.Max(1, SearchQuery.Length);
        }

        SearchMatchCount = _searchMatchOffsets.Count;
        SearchCurrentIndex = 0;
        ApplyCurrentMatchSelection();
    }

    private void StepSearch(int delta)
    {
        if (IsPdfMode)
        {
            if (_pdfMatchRunIndices.Count == 0)
            {
                ActivePdfMatchRunIndex = -1;
                return;
            }
            SearchCurrentIndex = (SearchCurrentIndex + delta + _pdfMatchRunIndices.Count) % _pdfMatchRunIndices.Count;
            ActivePdfMatchRunIndex = _pdfMatchRunIndices[SearchCurrentIndex];
            this.RaisePropertyChanged(nameof(MatchingPdfRunIndices));
            return;
        }

        if (_searchMatchOffsets.Count == 0)
        {
            return;
        }

        SearchCurrentIndex = (SearchCurrentIndex + delta + _searchMatchOffsets.Count) % _searchMatchOffsets.Count;
        ApplyCurrentMatchSelection();
    }

    private void ApplyCurrentMatchSelection()
    {
        if (SearchCurrentIndex < 0 || SearchCurrentIndex >= _searchMatchOffsets.Count)
        {
            return;
        }

        var start = _searchMatchOffsets[SearchCurrentIndex];
        SelectionStart = start;
        SelectionEnd = start + SearchQuery.Length;
    }

    public static WriteableBitmap? CreateBitmapFromBgra(int width, int height, ReadOnlySpan<byte> bgra)
    {
        if (width <= 0 || height <= 0 || bgra.Length < width * height * 4)
        {
            return null;
        }

        if (Application.Current is null)
        {
            return null;
        }

        try
        {
            var bitmap = new WriteableBitmap(
                new PixelSize(width, height),
                new Vector(96, 96),
                PixelFormat.Bgra8888,
                AlphaFormat.Unpremul);
            using var locked = bitmap.Lock();
            var stride = width * 4;
            var scratch = new byte[stride];
            for (var y = 0; y < height; y++)
            {
                bgra.Slice(y * stride, stride).CopyTo(scratch);
                var dst = IntPtr.Add(locked.Address, y * locked.RowBytes);
                System.Runtime.InteropServices.Marshal.Copy(scratch, 0, dst, stride);
            }
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    public static string FormatHexDump(ReadOnlySpan<byte> bytes, long baseOffset)
    {
        if (bytes.IsEmpty)
        {
            return "(empty file)";
        }

        var sb = new StringBuilder(bytes.Length * 4);
        for (var i = 0; i < bytes.Length; i += 16)
        {
            sb.Append((baseOffset + i).ToString("X8", CultureInfo.InvariantCulture));
            sb.Append("  ");
            var rowLen = Math.Min(16, bytes.Length - i);
            for (var j = 0; j < 16; j++)
            {
                if (j == 8)
                {
                    sb.Append(' ');
                }
                if (j < rowLen)
                {
                    sb.Append(bytes[i + j].ToString("X2", CultureInfo.InvariantCulture));
                    sb.Append(' ');
                }
                else
                {
                    sb.Append("   ");
                }
            }
            sb.Append(" |");
            for (var j = 0; j < rowLen; j++)
            {
                var b = bytes[i + j];
                sb.Append(b is >= 32 and < 127 ? (char)b : '.');
            }
            sb.AppendLine("|");
        }
        return sb.ToString();
    }

    public static string FormatDurationMs(long ms)
    {
        if (ms <= 0) return "00:00";
        var ts = TimeSpan.FromMilliseconds(ms);
        return ts.TotalHours >= 1 ? ts.ToString(@"hh\:mm\:ss") : ts.ToString(@"mm\:ss");
    }

    public static string FormatByteSize(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }
        if (bytes < 1024 * 1024)
        {
            return $"{bytes / 1024.0:0.0} KB";
        }
        if (bytes < 1024L * 1024 * 1024)
        {
            return $"{bytes / (1024.0 * 1024):0.0} MB";
        }
        return $"{bytes / (1024.0 * 1024 * 1024):0.00} GB";
    }

    public void Dispose()
    {
        _copyFeedbackCts?.Cancel();
        _copyFeedbackCts?.Dispose();
        DisposeContactSheet();
        PreviewBitmap = null;
    }
}
