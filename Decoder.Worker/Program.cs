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

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using CrabCommander.Common.Preview;
using CrabCommander.DecoderWorker;

namespace CrabCommander.DecoderWorkerHost;

public static class Program
{
    private sealed record OpenFileEntry(ulong FileId, string FileName, string MimeHint, long SizeBytes);

    private static readonly Stream StdIn = Console.OpenStandardInput();
    private static readonly Stream StdOut = Console.OpenStandardOutput();
    private static readonly SemaphoreSlim WriteGate = new(1, 1);

    private static readonly ConcurrentDictionary<ulong, OpenFileEntry> OpenFiles = [];
    private static readonly ConcurrentDictionary<ulong, CancellationTokenSource> InFlightRequests = [];
    private static readonly ConcurrentDictionary<ulong, TaskCompletionSource<ReadRangeReply>> PendingRangeCallbacks = [];
    private static long _nextCallbackId;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".ico",
    };

    private static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".tar", ".tgz", ".nupkg", ".jar", ".whl",
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".webm", ".mov", ".avi", ".m4v",
    };

    public static async Task<int> Main()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            try
            {
                Console.Error.WriteLine($"Decoder.Worker unhandled exception: {args.ExceptionObject}");
                Console.Error.Flush();
            }
            catch
            {
            }
        };

        try
        {
            await SendAsync(new WorkerMessage
            {
                Ready = new ReadyEvent
                {
                    ProtocolVersion = 1,
                    Capabilities = { "text", "hex", "image", "archive", "pdf", "video", "sandbox-probe" },
                },
            }, CancellationToken.None).ConfigureAwait(false);

            await SendLogAsync(
                "Info",
                $"Decoder.Worker started (PID={Environment.ProcessId}, OS={RuntimeInformation.OSDescription}, Framework={RuntimeInformation.FrameworkDescription}).")
                .ConfigureAwait(false);

            while (true)
            {
                HostMessage? message;
                try
                {
                    message = await WireFraming.ReadMessageAsync(StdIn, HostMessage.Parser, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (EndOfStreamException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"Decoder.Worker frame read failed: {ex}");
                    await Console.Error.FlushAsync().ConfigureAwait(false);
                    break;
                }

                if (message is null)
                {
                    break;
                }

                switch (message.KindCase)
                {
                    case HostMessage.KindOneofCase.ReadRangeReply:
                        if (PendingRangeCallbacks.TryRemove(message.ReadRangeReply.CallbackId, out var tcs))
                        {
                            tcs.TrySetResult(message.ReadRangeReply);
                        }
                        break;

                    case HostMessage.KindOneofCase.Cancel:
                        if (InFlightRequests.TryGetValue(message.Cancel.TargetRequestId, out var cancelCts))
                        {
                            cancelCts.Cancel();
                        }
                        break;

                    case HostMessage.KindOneofCase.CloseFile:
                        OpenFiles.TryRemove(message.CloseFile.FileId, out _);
                        break;

                    default:
                        _ = Task.Run(() => HandleRequestAsync(message));
                        break;
                }
            }

            return 0;
        }
        catch (Exception ex)
        {
            try
            {
                Console.Error.WriteLine($"Decoder.Worker fatal error: {ex}");
                await Console.Error.FlushAsync().ConfigureAwait(false);
            }
            catch
            {
            }
            return 1;
        }
    }

    private static async Task SendLogAsync(string level, string message)
    {
        try
        {
            await SendAsync(new WorkerMessage
            {
                LogEvent = new LogEvent
                {
                    Level = level,
                    Message = message,
                },
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static async Task HandleRequestAsync(HostMessage message)
    {
        var requestId = ExtractRequestId(message);
        using var cts = new CancellationTokenSource();
        if (requestId != 0)
        {
            InFlightRequests[requestId] = cts;
        }

        try
        {
            var reply = await DispatchAsync(message, cts.Token).ConfigureAwait(false);
            if (reply is not null && !cts.IsCancellationRequested)
            {
                await SendAsync(reply, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled cleanly by host.
        }
        catch (Exception ex)
        {
            await SendLogAsync("Error", $"Request {requestId} ({message.KindCase}) failed: {ex}").ConfigureAwait(false);
            await SendAsync(new WorkerMessage
            {
                Error = new ErrorEvent
                {
                    RequestId = requestId,
                    Code = ex.GetType().Name,
                    Message = ex.Message,
                },
            }, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            if (requestId != 0)
            {
                InFlightRequests.TryRemove(requestId, out _);
            }
        }
    }

    private static async Task<WorkerMessage?> DispatchAsync(HostMessage message, CancellationToken ct)
    {
        switch (message.KindCase)
        {
            case HostMessage.KindOneofCase.Hello:
                return new WorkerMessage
                {
                    HelloReply = new HelloReply
                    {
                        RequestId = message.Hello.RequestId,
                        WorkerVersion = "2.0",
                        Capabilities = { "text", "hex", "image", "archive", "pdf", "video", "sandbox-probe" },
                    },
                };

            case HostMessage.KindOneofCase.OpenFile:
            {
                var req = message.OpenFile;
                OpenFiles[req.FileId] = new OpenFileEntry(req.FileId, req.FileName, req.MimeHint, req.FileSizeBytes);
                return new WorkerMessage
                {
                    OpenFileReply = new OpenFileReply
                    {
                        RequestId = req.RequestId,
                        FileId = req.FileId,
                    },
                };
            }

            case HostMessage.KindOneofCase.Inspect:
            {
                var req = message.Inspect;
                var entry = RequireOpenFile(req.FileId);
                using var stream = CreateStream(entry.FileId, entry.SizeBytes);
                var inspectReply = await InspectInternalAsync(req.RequestId, entry, stream, ct).ConfigureAwait(false);
                return new WorkerMessage { InspectReply = inspectReply };
            }

            case HostMessage.KindOneofCase.ReadTextPage:
            {
                var req = message.ReadTextPage;
                var entry = RequireOpenFile(req.FileId);
                using var stream = CreateStream(entry.FileId, entry.SizeBytes);
                var reply = await TextAndHexDecoder.ReadPageAsync(stream, entry.FileName, req, ct).ConfigureAwait(false);
                return new WorkerMessage { ReadTextPageReply = reply };
            }

            case HostMessage.KindOneofCase.RenderImage:
            {
                var req = message.RenderImage;
                var entry = RequireOpenFile(req.FileId);
                using var stream = CreateStream(entry.FileId, entry.SizeBytes);
                var reply = await ImageDecoder.RenderAsync(stream, req, ct).ConfigureAwait(false);
                return new WorkerMessage { RenderImageReply = reply };
            }

            case HostMessage.KindOneofCase.RenderPdfPage:
            {
                var req = message.RenderPdfPage;
                var entry = RequireOpenFile(req.FileId);
                using var stream = CreateStream(entry.FileId, entry.SizeBytes);
                var reply = PdfDecoder.RenderPage(stream, req, ct);
                return new WorkerMessage { RenderPdfPageReply = reply };
            }

            case HostMessage.KindOneofCase.ExtractVideoFrame:
            {
                var req = message.ExtractVideoFrame;
                var entry = RequireOpenFile(req.FileId);
                using var stream = CreateStream(entry.FileId, entry.SizeBytes);
                var reply = VideoDecoder.ExtractFrame(stream, req, ct);
                return new WorkerMessage { ExtractVideoFrameReply = reply };
            }

            case HostMessage.KindOneofCase.ExtractVideoSheet:
            {
                var req = message.ExtractVideoSheet;
                var entry = RequireOpenFile(req.FileId);
                using var stream = CreateStream(entry.FileId, entry.SizeBytes);
                var reply = VideoDecoder.ExtractContactSheet(stream, req, ct);
                return new WorkerMessage { ExtractVideoSheetReply = reply };
            }

            case HostMessage.KindOneofCase.ListArchive:
            {
                var req = message.ListArchive;
                var entry = RequireOpenFile(req.FileId);
                using var stream = CreateStream(entry.FileId, entry.SizeBytes);
                var reply = ArchiveDecoder.List(stream, entry.FileName, req.MaxEntries);
                reply.RequestId = req.RequestId;
                return new WorkerMessage { ListArchiveReply = reply };
            }

            case HostMessage.KindOneofCase.GenerateThumbnail:
            {
                var req = message.GenerateThumbnail;
                using var stream = CreateStream(req.FileId, req.FileSizeBytes);
                if (IsImageCandidate(req.FileName))
                {
                    var thumb = await ImageDecoder.GenerateThumbnailAsync(stream, req, ct).ConfigureAwait(false);
                    return new WorkerMessage { GenerateThumbnailReply = thumb };
                }

                if (Path.GetExtension(req.FileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
                {
                    var thumb = PdfDecoder.GenerateThumbnail(stream, req, ct);
                    return new WorkerMessage { GenerateThumbnailReply = thumb };
                }

                if (VideoExtensions.Contains(Path.GetExtension(req.FileName)))
                {
                    var thumb = VideoDecoder.GenerateThumbnail(stream, req, ct);
                    return new WorkerMessage { GenerateThumbnailReply = thumb };
                }

                return new WorkerMessage
                {
                    GenerateThumbnailReply = new GenerateThumbnailReply
                    {
                        RequestId = req.RequestId,
                        Supported = false,
                        DetectedKind = PreviewContentKind.Unknown,
                    },
                };
            }

            case HostMessage.KindOneofCase.SandboxProbe:
            {
                var reply = await SandboxProbeHandler.ExecuteAsync(message.SandboxProbe, ct).ConfigureAwait(false);
                return new WorkerMessage { SandboxProbeReply = reply };
            }

            default:
                throw new NotSupportedException($"Unsupported message kind: {message.KindCase}");
        }
    }

    private static async Task<InspectReply> InspectInternalAsync(
        ulong requestId,
        OpenFileEntry entry,
        ReadRangeStream stream,
        CancellationToken ct)
    {
        var ext = Path.GetExtension(entry.FileName).ToLowerInvariant();
        if (ImageExtensions.Contains(ext))
        {
            var img = await ImageDecoder.TryInspectAsync(stream, requestId, ct).ConfigureAwait(false);
            if (img is not null)
            {
                return img;
            }
        }

        if (ArchiveExtensions.Contains(ext) || entry.FileName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
        {
            return new InspectReply
            {
                RequestId = requestId,
                Kind = PreviewContentKind.Archive,
                EncodingOrCodec = ext.TrimStart('.').ToUpperInvariant(),
                DetectedMime = "application/zip",
                MetadataSummary = $"{ext.TrimStart('.').ToUpperInvariant()} archive · {FormatSize(entry.SizeBytes)}",
            };
        }

        if (ext == ".pdf")
        {
            return PdfDecoder.Inspect(stream, entry.SizeBytes, requestId, ct);
        }

        if (VideoExtensions.Contains(ext))
        {
            var vid = VideoDecoder.TryInspect(stream, entry.FileName, requestId);
            if (vid is not null)
            {
                return vid;
            }
            return new InspectReply
            {
                RequestId = requestId,
                Kind = PreviewContentKind.Video,
                DetectedMime = "video/" + ext.TrimStart('.'),
                MetadataSummary = $"{ext.TrimStart('.').ToUpperInvariant()} video · {FormatSize(entry.SizeBytes)}",
            };
        }

        var (isText, encoding, mime) = await TextAndHexDecoder.SniffAsync(stream, entry.FileName, ct).ConfigureAwait(false);
        return new InspectReply
        {
            RequestId = requestId,
            Kind = isText ? PreviewContentKind.Text : PreviewContentKind.Hex,
            EncodingOrCodec = isText ? encoding.WebName.ToUpperInvariant() : "BINARY",
            DetectedMime = mime,
            MetadataSummary = isText
                ? $"{encoding.WebName.ToUpperInvariant()} · {FormatSize(entry.SizeBytes)}"
                : $"Binary ({FormatSize(entry.SizeBytes)})",
        };
    }

    private static bool IsImageCandidate(string fileName) =>
        ImageExtensions.Contains(Path.GetExtension(fileName));

    private static OpenFileEntry RequireOpenFile(ulong fileId) =>
        OpenFiles.TryGetValue(fileId, out var entry)
            ? entry
            : throw new InvalidOperationException($"File id {fileId} is not open.");

    private static ReadRangeStream CreateStream(ulong fileId, long sizeBytes) =>
        new(fileId, sizeBytes, RequestRangeFromHostAsync);

    private static async Task<ReadRangeReply> RequestRangeFromHostAsync(
        ulong fileId,
        long offset,
        int length,
        CancellationToken ct)
    {
        var callbackId = (ulong)Interlocked.Increment(ref _nextCallbackId);
        var tcs = new TaskCompletionSource<ReadRangeReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        PendingRangeCallbacks[callbackId] = tcs;

        using var reg = ct.Register(() =>
        {
            if (PendingRangeCallbacks.TryRemove(callbackId, out var pending))
            {
                pending.TrySetCanceled(ct);
            }
        });

        await SendAsync(new WorkerMessage
        {
            ReadRangeRequest = new ReadRangeRequest
            {
                CallbackId = callbackId,
                FileId = fileId,
                Offset = offset,
                Length = length,
            },
        }, ct).ConfigureAwait(false);

        return await tcs.Task.ConfigureAwait(false);
    }

    private static async Task SendAsync(WorkerMessage message, CancellationToken ct)
    {
        await WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await WireFraming.WriteMessageAsync(StdOut, message, ct).ConfigureAwait(false);
        }
        finally
        {
            WriteGate.Release();
        }
    }

    private static ulong ExtractRequestId(HostMessage m) => m.KindCase switch
    {
        HostMessage.KindOneofCase.Hello => m.Hello.RequestId,
        HostMessage.KindOneofCase.OpenFile => m.OpenFile.RequestId,
        HostMessage.KindOneofCase.Inspect => m.Inspect.RequestId,
        HostMessage.KindOneofCase.ReadTextPage => m.ReadTextPage.RequestId,
        HostMessage.KindOneofCase.RenderImage => m.RenderImage.RequestId,
        HostMessage.KindOneofCase.RenderPdfPage => m.RenderPdfPage.RequestId,
        HostMessage.KindOneofCase.ExtractVideoFrame => m.ExtractVideoFrame.RequestId,
        HostMessage.KindOneofCase.ExtractVideoSheet => m.ExtractVideoSheet.RequestId,
        HostMessage.KindOneofCase.ListArchive => m.ListArchive.RequestId,
        HostMessage.KindOneofCase.GenerateThumbnail => m.GenerateThumbnail.RequestId,
        HostMessage.KindOneofCase.SandboxProbe => m.SandboxProbe.RequestId,
        _ => 0,
    };

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):0.#} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):0.##} GB";
    }
}
