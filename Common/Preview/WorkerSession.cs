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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CrabCommander.Common;
using CrabCommander.DecoderWorker;
using Google.Protobuf;

namespace CrabCommander.Common.Preview;

/// <summary>
/// Manages one <c>Decoder.Worker</c> child process over framed stdin/stdout protobuf messages,
/// multiplexing requests, serving <see cref="ReadRangeRequest"/> callbacks from host byte sources,
/// and tracking process health/recycling budgets.
/// </summary>
public sealed class WorkerSession : IAsyncDisposable
{
    private readonly static ILogger Logger = LoggerFactory.CreateLogger();
    private readonly static ILogger WorkerLog = LoggerFactory.CreateLogger("Decoder.Worker");
    private readonly static ILogger WorkerStderrLog = LoggerFactory.CreateLogger("Decoder.Worker.stderr");
    public const int MaxFilesPerInteractiveWorker = 50;
    public const long MaxBytesPerInteractiveWorker = 256L * 1024 * 1024;
    public readonly static TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(15);

    private readonly ISandboxedProcess _process;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<WorkerMessage>> _pending = new();
    private readonly ConcurrentDictionary<ulong, IFileByteSource> _byteSources = new();
    private readonly ConcurrentQueue<string> _recentStderr = new();
    private readonly ConcurrentQueue<string> _recentLogs = new();
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly TaskCompletionSource<ReadyEvent> _readyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _readerTask;
    private readonly Task _stderrTask;

    private long _nextRequestId;
    private long _nextFileId;
    private int _filesProcessed;
    private long _estimatedBytesDecoded;
    private int _disposed;

    public WorkerSession(ISandboxLauncher launcher, WorkerLaunchSpec spec)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(spec);

        BackendName = launcher.BackendName;
        IsSandboxed = launcher.IsSandboxed;
        _process = launcher.Spawn(spec);
        Logger.Info($"Launching Decoder.Worker session (PID={_process.ProcessId}, Backend={BackendName}, App={spec.WorkerExecutablePath}).");
        _process.Exited += OnProcessExited;
        _readerTask = Task.Run(ReadLoopAsync);
        _stderrTask = Task.Run(DrainStderrAsync);
    }

    public IReadOnlyList<string> RecentLogs => _recentLogs.ToArray();

    public string BackendName { get; }
    public bool IsSandboxed { get; }
    public int FilesProcessed => Volatile.Read(ref _filesProcessed);
    public long EstimatedBytesDecoded => Volatile.Read(ref _estimatedBytesDecoded);
    public bool HasExited => _process.HasExited || Volatile.Read(ref _disposed) != 0;

    public bool ShouldRecycle =>
        FilesProcessed >= MaxFilesPerInteractiveWorker ||
        EstimatedBytesDecoded >= MaxBytesPerInteractiveWorker ||
        HasExited;

    public Task<ReadyEvent> WaitForReadyAsync(CancellationToken cancellationToken = default) =>
        _readyTcs.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);

    public async Task<HelloReply> HelloAsync(CancellationToken cancellationToken = default)
    {
        await WaitForReadyAsync(cancellationToken).ConfigureAwait(false);
        return await SendRequestAsync(
            id => new HostMessage { Hello = new HelloRequest { RequestId = id } },
            msg => msg.KindCase == WorkerMessage.KindOneofCase.HelloReply ? msg.HelloReply : null,
            DefaultRequestTimeout,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<ulong> OpenFileAsync(
        IFileByteSource byteSource,
        string fileName,
        string mimeHint = "",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(byteSource);
        await WaitForReadyAsync(cancellationToken).ConfigureAwait(false);

        var fileId = (ulong)Interlocked.Increment(ref _nextFileId);
        _byteSources[fileId] = byteSource;

        try
        {
            await SendRequestAsync(
                id => new HostMessage
                {
                    OpenFile = new OpenFileRequest
                    {
                        RequestId = id,
                        FileId = fileId,
                        FileName = fileName ?? string.Empty,
                        MimeHint = mimeHint ?? string.Empty,
                        FileSizeBytes = byteSource.TotalSize,
                    },
                },
                msg => msg.KindCase == WorkerMessage.KindOneofCase.OpenFileReply ? msg.OpenFileReply : null,
                DefaultRequestTimeout,
                cancellationToken).ConfigureAwait(false);

            Interlocked.Increment(ref _filesProcessed);
            return fileId;
        }
        catch
        {
            _byteSources.TryRemove(fileId, out _);
            throw;
        }
    }

    public async Task CloseFileAsync(ulong fileId, bool disposeSource = false)
    {
        if (_byteSources.TryRemove(fileId, out var source) && disposeSource)
        {
            source.Dispose();
        }

        if (HasExited)
        {
            return;
        }

        try
        {
            await WriteFrameAsync(
                new HostMessage { CloseFile = new CloseFileRequest { FileId = fileId } },
                _shutdownCts.Token).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public Task<InspectReply> InspectAsync(ulong fileId, CancellationToken cancellationToken = default) =>
        SendRequestAsync(
            id => new HostMessage { Inspect = new InspectRequest { RequestId = id, FileId = fileId } },
            msg => msg.KindCase == WorkerMessage.KindOneofCase.InspectReply ? msg.InspectReply : null,
            DefaultRequestTimeout,
            cancellationToken);

    public async Task<ReadTextPageReply> ReadTextPageAsync(
        ulong fileId,
        long byteOffset,
        int maxBytes = 256 * 1024,
        int maxLines = 2000,
        bool highlightSyntax = true,
        CancellationToken cancellationToken = default)
    {
        var reply = await SendRequestAsync(
            id => new HostMessage
            {
                ReadTextPage = new ReadTextPageRequest
                {
                    RequestId = id,
                    FileId = fileId,
                    ByteOffset = byteOffset,
                    MaxBytes = maxBytes,
                    MaxLines = maxLines,
                    HighlightSyntax = highlightSyntax,
                },
            },
            msg => msg.KindCase == WorkerMessage.KindOneofCase.ReadTextPageReply ? msg.ReadTextPageReply : null,
            DefaultRequestTimeout,
            cancellationToken).ConfigureAwait(false);

        long bytes = reply.RawBytes.Length;
        foreach (var line in reply.Lines)
        {
            bytes += line.Text.Length * 2L;
        }
        Interlocked.Add(ref _estimatedBytesDecoded, Math.Max(bytes, 1024));
        return reply;
    }

    public async Task<RenderImageReply> RenderImageAsync(
        ulong fileId,
        int targetWidth,
        int targetHeight,
        int srcX = 0,
        int srcY = 0,
        int srcW = 0,
        int srcH = 0,
        CancellationToken cancellationToken = default)
    {
        var reply = await SendRequestAsync(
            id => new HostMessage
            {
                RenderImage = new RenderImageRequest
                {
                    RequestId = id,
                    FileId = fileId,
                    TargetWidth = targetWidth,
                    TargetHeight = targetHeight,
                    SrcX = srcX,
                    SrcY = srcY,
                    SrcW = srcW,
                    SrcH = srcH,
                },
            },
            msg => msg.KindCase == WorkerMessage.KindOneofCase.RenderImageReply ? msg.RenderImageReply : null,
            DefaultRequestTimeout,
            cancellationToken).ConfigureAwait(false);

        Interlocked.Add(ref _estimatedBytesDecoded, Math.Max(reply.Bgra8888.Length, 4096));
        return reply;
    }

    public async Task<RenderPdfPageReply> RenderPdfPageAsync(
        ulong fileId,
        int pageIndex,
        int targetWidth,
        int targetHeight,
        bool includeTextBoxes = true,
        CancellationToken cancellationToken = default)
    {
        var reply = await SendRequestAsync(
            id => new HostMessage
            {
                RenderPdfPage = new RenderPdfPageRequest
                {
                    RequestId = id,
                    FileId = fileId,
                    PageIndex = pageIndex,
                    TargetWidth = targetWidth,
                    TargetHeight = targetHeight,
                    IncludeTextBoxes = includeTextBoxes,
                },
            },
            msg => msg.KindCase == WorkerMessage.KindOneofCase.RenderPdfPageReply ? msg.RenderPdfPageReply : null,
            DefaultRequestTimeout,
            cancellationToken).ConfigureAwait(false);

        Interlocked.Add(ref _estimatedBytesDecoded, Math.Max(reply.Bgra8888.Length, 4096));
        return reply;
    }

    public async Task<ExtractVideoFrameReply> ExtractVideoFrameAsync(
        ulong fileId,
        long timestampMs,
        int maxWidth,
        int maxHeight,
        bool exact = false,
        CancellationToken cancellationToken = default)
    {
        var reply = await SendRequestAsync(
            id => new HostMessage
            {
                ExtractVideoFrame = new ExtractVideoFrameRequest
                {
                    RequestId = id,
                    FileId = fileId,
                    TimestampMs = timestampMs,
                    MaxWidth = maxWidth,
                    MaxHeight = maxHeight,
                    Exact = exact,
                },
            },
            msg => msg.KindCase == WorkerMessage.KindOneofCase.ExtractVideoFrameReply ? msg.ExtractVideoFrameReply : null,
            DefaultRequestTimeout,
            cancellationToken).ConfigureAwait(false);

        Interlocked.Add(ref _estimatedBytesDecoded, Math.Max(reply.Bgra8888.Length, 4096));
        return reply;
    }

    public async Task<ExtractVideoContactSheetReply> ExtractVideoContactSheetAsync(
        ulong fileId,
        int frameCount = 5,
        int thumbWidth = 220,
        int thumbHeight = 124,
        CancellationToken cancellationToken = default)
    {
        var reply = await SendRequestAsync(
            id => new HostMessage
            {
                ExtractVideoSheet = new ExtractVideoContactSheetRequest
                {
                    RequestId = id,
                    FileId = fileId,
                    FrameCount = frameCount,
                    ThumbWidth = thumbWidth,
                    ThumbHeight = thumbHeight,
                },
            },
            msg => msg.KindCase == WorkerMessage.KindOneofCase.ExtractVideoSheetReply ? msg.ExtractVideoSheetReply : null,
            TimeSpan.FromSeconds(25),
            cancellationToken).ConfigureAwait(false);

        long totalBytes = 0;
        foreach (var frame in reply.Frames)
        {
            totalBytes += frame.Bgra8888.Length;
        }
        Interlocked.Add(ref _estimatedBytesDecoded, Math.Max(totalBytes, 4096));
        return reply;
    }

    public Task<ListArchiveReply> ListArchiveAsync(
        ulong fileId,
        int maxEntries = 2000,
        CancellationToken cancellationToken = default) =>
        SendRequestAsync(
            id => new HostMessage
            {
                ListArchive = new ListArchiveRequest { RequestId = id, FileId = fileId, MaxEntries = maxEntries },
            },
            msg => msg.KindCase == WorkerMessage.KindOneofCase.ListArchiveReply ? msg.ListArchiveReply : null,
            DefaultRequestTimeout,
            cancellationToken);

    public Task<GenerateThumbnailReply> GenerateThumbnailAsync(
        ulong fileId,
        string fileName,
        long fileSizeBytes,
        int boxSize,
        bool encodeWebp = true,
        CancellationToken cancellationToken = default) =>
        SendRequestAsync(
            id => new HostMessage
            {
                GenerateThumbnail = new GenerateThumbnailRequest
                {
                    RequestId = id,
                    FileId = fileId,
                    FileName = fileName ?? string.Empty,
                    FileSizeBytes = fileSizeBytes,
                    BoxSize = boxSize,
                    EncodeWebp = encodeWebp,
                },
            },
            msg => msg.KindCase == WorkerMessage.KindOneofCase.GenerateThumbnailReply ? msg.GenerateThumbnailReply : null,
            DefaultRequestTimeout,
            cancellationToken);

    public Task<SandboxProbeReply> SandboxProbeAsync(
        SandboxProbeAction action,
        string target,
        int port = 0,
        CancellationToken cancellationToken = default) =>
        SendRequestAsync(
            id => new HostMessage
            {
                SandboxProbe = new SandboxProbeRequest
                {
                    RequestId = id,
                    Action = action,
                    Target = target ?? string.Empty,
                    Port = port,
                },
            },
            msg => msg.KindCase == WorkerMessage.KindOneofCase.SandboxProbeReply ? msg.SandboxProbeReply : null,
            DefaultRequestTimeout,
            cancellationToken);

    public async Task<T> SendRequestAsync<T>(
        Func<ulong, HostMessage> buildRequest,
        Func<WorkerMessage, T?> extractReply,
        TimeSpan timeout,
        CancellationToken cancellationToken = default) where T : class
    {
        if (HasExited)
        {
            throw new InvalidOperationException(BuildExitDiagnostic("Decoder worker is no longer running."));
        }

        var requestId = (ulong)Interlocked.Increment(ref _nextRequestId);
        var tcs = new TaskCompletionSource<WorkerMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[requestId] = tcs;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
        if (timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            linkedCts.CancelAfter(timeout);
        }

        using var reg = linkedCts.Token.Register(() =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                tcs.TrySetCanceled(cancellationToken);
            }
            else
            {
                tcs.TrySetException(new TimeoutException($"Decoder worker request {requestId} timed out after {timeout.TotalSeconds:0.#}s."));
            }
        });

        try
        {
            var envelope = buildRequest(requestId);
            await WriteFrameAsync(envelope, linkedCts.Token).ConfigureAwait(false);
            var msg = await tcs.Task.ConfigureAwait(false);

            if (msg.KindCase == WorkerMessage.KindOneofCase.Error)
            {
                throw new WorkerDecodeException(msg.Error.Code, msg.Error.Message);
            }

            var typed = extractReply(msg);
            return typed ?? throw new InvalidDataException($"Unexpected worker reply kind: {msg.KindCase}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ = TrySendCancelAsync(requestId);
            throw;
        }
        finally
        {
            _pending.TryRemove(requestId, out _);
        }
    }

    private async Task TrySendCancelAsync(ulong requestId)
    {
        if (HasExited)
        {
            return;
        }

        try
        {
            await WriteFrameAsync(
                new HostMessage { Cancel = new CancelRequest { TargetRequestId = requestId } },
                CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task WriteFrameAsync(HostMessage message, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WireFraming.WriteMessageAsync(_process.StandardInput, message, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_shutdownCts.IsCancellationRequested)
            {
                var msg = await WireFraming.ReadMessageAsync(
                    _process.StandardOutput,
                    WorkerMessage.Parser,
                    _shutdownCts.Token).ConfigureAwait(false);

                if (msg is null)
                {
                    break;
                }

                if (msg.KindCase == WorkerMessage.KindOneofCase.Ready)
                {
                    Logger.Info($"Decoder.Worker (PID={_process.ProcessId}) ready (protocol v{msg.Ready.ProtocolVersion}).");
                    _readyTcs.TrySetResult(msg.Ready);
                    continue;
                }

                if (msg.KindCase == WorkerMessage.KindOneofCase.LogEvent)
                {
                    HandleWorkerLog(msg.LogEvent);
                    continue;
                }

                if (msg.KindCase == WorkerMessage.KindOneofCase.ReadRangeRequest)
                {
                    _ = HandleReadRangeAsync(msg.ReadRangeRequest);
                    continue;
                }

                var reqId = ExtractRequestId(msg);
                if (reqId != 0 && _pending.TryRemove(reqId, out var tcs))
                {
                    tcs.TrySetResult(msg);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            FailPending(ex);
        }
        finally
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                try { await _stderrTask.WaitAsync(TimeSpan.FromMilliseconds(300)).ConfigureAwait(false); } catch { }
                try { await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false); } catch { }
                var diagnostic = BuildExitDiagnostic("Decoder worker exited unexpectedly.");
                Logger.Error(diagnostic);
                FailPending(new InvalidOperationException(diagnostic));
            }
            else
            {
                FailPending(new ObjectDisposedException(nameof(WorkerSession)));
            }
        }
    }

    private void HandleWorkerLog(LogEvent log)
    {
        var level = string.IsNullOrWhiteSpace(log.Level) ? "Info" : log.Level;
        var entry = $"[{level}] {log.Message}";
        _recentLogs.Enqueue(entry);
        while (_recentLogs.Count > 24 && _recentLogs.TryDequeue(out _))
        {
        }

        switch (level.ToUpperInvariant())
        {
            case "ERROR":
                WorkerLog.Error(log.Message);
                break;
            case "WARN":
            case "WARNING":
                WorkerLog.Warn(log.Message);
                break;
            case "DEBUG":
                WorkerLog.Debug(log.Message);
                break;
            default:
                WorkerLog.Info(log.Message);
                break;
        }
    }

    private async Task HandleReadRangeAsync(ReadRangeRequest req)
    {
        var reply = new ReadRangeReply { CallbackId = req.CallbackId };
        try
        {
            if (!_byteSources.TryGetValue(req.FileId, out var source))
            {
                reply.ErrorMessage = $"Unknown file_id {req.FileId}";
            }
            else if (req.Offset >= source.TotalSize || req.Length <= 0)
            {
                reply.Eof = req.Offset >= source.TotalSize;
            }
            else
            {
                var clampedLen = Math.Min(req.Length, 4 * 1024 * 1024);
                var data = await source.ReadRangeAsync(req.Offset, clampedLen, _shutdownCts.Token).ConfigureAwait(false);
                if (data.Length > 0)
                {
                    reply.Data = ByteString.CopyFrom(data);
                }
                reply.Eof = data.Length == 0 || req.Offset + data.Length >= source.TotalSize;
            }
        }
        catch (Exception ex)
        {
            reply.ErrorMessage = ex.Message;
        }

        if (HasExited)
        {
            return;
        }

        try
        {
            await WriteFrameAsync(
                new HostMessage { ReadRangeReply = reply },
                _shutdownCts.Token).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task DrainStderrAsync()
    {
        try
        {
            while (!_shutdownCts.IsCancellationRequested)
            {
                var line = await _process.StandardError.ReadLineAsync(_shutdownCts.Token).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                _recentStderr.Enqueue(line);
                WorkerStderrLog.Warn(line);
                while (_recentStderr.Count > 24 && _recentStderr.TryDequeue(out _))
                {
                }
            }
        }
        catch
        {
        }
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        if (Volatile.Read(ref _disposed) == 0 && _pending.IsEmpty && _readyTcs.Task.IsCompleted)
        {
            Logger.Warn(BuildExitDiagnostic("Decoder worker process terminated while idle."));
        }
    }

    private void FailPending(Exception ex)
    {
        _readyTcs.TrySetException(ex);
        foreach (var kvp in _pending)
        {
            if (_pending.TryRemove(kvp.Key, out var tcs))
            {
                tcs.TrySetException(ex);
            }
        }
    }

    public static string FormatExitCode(int exitCode)
    {
        var unsigned = unchecked((uint)exitCode);
        var hint = unsigned switch
        {
            0xC0000142 => "STATUS_DLL_INIT_FAILED (AppContainer may lack Read & Execute ACL on runtime/worker DLLs or system dependency)",
            0xC0000022 => "STATUS_ACCESS_DENIED",
            0xC0000005 => "STATUS_ACCESS_VIOLATION",
            0xC0000135 => "STATUS_DLL_NOT_FOUND",
            0xC0000017 => "STATUS_NO_MEMORY (Job Object memory limit reached)",
            0x80008083 => "CoreHostLibMissingFailure (hostfxr/hostpolicy not found in AppContainer)",
            0x80008096 => "FrameworkDependentFailure (self-contained runtime missing or inaccessible)",
            132 => "SIGILL (illegal instruction inside worker or native codec)",
            133 => "SIGTRAP (trace/breakpoint trap inside worker)",
            134 => "SIGABRT (worker aborted during native/CLR initialization or sandbox policy denial)",
            137 => "SIGKILL (worker killed by OS or watchdog)",
            138 => "SIGBUS (bus error / invalid memory mapping)",
            139 => "SIGSEGV (segmentation fault)",
            143 => "SIGTERM (worker terminated)",
            _ => string.Empty,
        };
        return string.IsNullOrEmpty(hint)
            ? $"{exitCode} (0x{unsigned:X8})"
            : $"{exitCode} (0x{unsigned:X8}: {hint})";
    }

    private string BuildExitDiagnostic(string summary)
    {
        var sb = new StringBuilder(summary);
        sb.Append($" (PID={_process.ProcessId}");
        if (_process.ExitCode is { } exitCode)
        {
            sb.Append($", ExitCode={FormatExitCode(exitCode)}");
        }
        sb.Append(')');

        var stderrLines = _recentStderr.ToArray();
        if (stderrLines.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Worker stderr:");
            foreach (var line in stderrLines)
            {
                sb.AppendLine("  " + line);
            }
        }

        var logLines = _recentLogs.ToArray();
        if (logLines.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Recent worker logs:");
            foreach (var line in logLines)
            {
                sb.AppendLine("  " + line);
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static ulong ExtractRequestId(WorkerMessage msg) => msg.KindCase switch
    {
        WorkerMessage.KindOneofCase.Error => msg.Error.RequestId,
        WorkerMessage.KindOneofCase.HelloReply => msg.HelloReply.RequestId,
        WorkerMessage.KindOneofCase.OpenFileReply => msg.OpenFileReply.RequestId,
        WorkerMessage.KindOneofCase.InspectReply => msg.InspectReply.RequestId,
        WorkerMessage.KindOneofCase.ReadTextPageReply => msg.ReadTextPageReply.RequestId,
        WorkerMessage.KindOneofCase.RenderImageReply => msg.RenderImageReply.RequestId,
        WorkerMessage.KindOneofCase.RenderPdfPageReply => msg.RenderPdfPageReply.RequestId,
        WorkerMessage.KindOneofCase.ExtractVideoFrameReply => msg.ExtractVideoFrameReply.RequestId,
        WorkerMessage.KindOneofCase.ExtractVideoSheetReply => msg.ExtractVideoSheetReply.RequestId,
        WorkerMessage.KindOneofCase.ListArchiveReply => msg.ListArchiveReply.RequestId,
        WorkerMessage.KindOneofCase.GenerateThumbnailReply => msg.GenerateThumbnailReply.RequestId,
        WorkerMessage.KindOneofCase.SandboxProbeReply => msg.SandboxProbeReply.RequestId,
        _ => 0,
    };

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _process.Exited -= OnProcessExited;
        _shutdownCts.Cancel();
        _process.Kill(entireProcessTree: true);
        _process.Dispose();

        foreach (var kvp in _byteSources)
        {
            if (_byteSources.TryRemove(kvp.Key, out var source))
            {
                try { source.Dispose(); } catch { }
            }
        }

        try { await Task.WhenAll(_readerTask, _stderrTask).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
        _writeLock.Dispose();
        _shutdownCts.Dispose();
    }
}

public sealed class WorkerDecodeException : Exception
{
    public WorkerDecodeException(string code, string message) : base(message)
    {
        Code = code;
    }

    public string Code { get; }
}
