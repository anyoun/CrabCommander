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
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using CrabCommander.DecoderWorker;
using FFmpeg.AutoGen.Abstractions;
using FFmpeg.AutoGen.Bindings.DynamicallyLoaded;
using Google.Protobuf;
using SkiaSharp;

namespace CrabCommander.DecoderWorkerHost;

/// <summary>
/// Cross-platform FFmpeg 9.x (<c>libavformat</c>/<c>libavcodec</c>/<c>libswscale</c>) decoder backed by
/// <c>FFmpeg.AutoGen.Bindings.DynamicallyLoaded</c>, pulling packets exclusively through an in-process
/// <see cref="ReadRangeStream"/> <c>AVIOContext</c>.
/// </summary>
public static unsafe class VideoDecoder
{
    private const int IoBufferSize = 32768;
    private const int Eio = -5;
    private const int Einval = -22;

    // EAGAIN is 35 on macOS/FreeBSD and 11 on Linux/Windows.
    private static readonly int AverrorEagain = (OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD()) ? -35 : -11;
    private static readonly long AvNoPtsValue = unchecked((long)ffmpeg.AV_NOPTS_VALUE);
    private static readonly Lock CodecOpenLock = new();
    private static readonly Lazy<bool> Initialized = new(TryInitializeFfmpeg);

    public static bool IsAvailable => Initialized.Value;

    public static string? ResolveLibraryDirectory(
        string baseDir,
        string? envOverride,
        bool allowSystemFallback,
        Func<string, bool>? directoryValidator = null,
        string? nativeDllSearchDirectories = null)
    {
        var validate = directoryValidator ?? DirectoryHasRequiredLibraries;

        if (!string.IsNullOrWhiteSpace(envOverride) && validate(envOverride))
        {
            return envOverride;
        }

        if (!string.IsNullOrWhiteSpace(baseDir))
        {
            var bundledSubdir = Path.Combine(baseDir, "ffmpeg");
            if (validate(bundledSubdir))
            {
                return bundledSubdir;
            }

            if (validate(baseDir))
            {
                return baseDir;
            }

            foreach (var rid in GetCandidateRids())
            {
                var ridDir = Path.Combine(baseDir, "runtimes", rid, "native");
                if (validate(ridDir))
                {
                    return ridDir;
                }
            }
        }

        var nativeSearchDirs = nativeDllSearchDirectories ?? AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") as string;
        if (!string.IsNullOrEmpty(nativeSearchDirs))
        {
            foreach (var rawDir in nativeSearchDirs.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (validate(rawDir))
                {
                    return rawDir;
                }
            }
        }

        if (!allowSystemFallback)
        {
            return null;
        }

        foreach (var candidate in GetSystemFallbackDirectories())
        {
            if (validate(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    public static InspectReply? TryInspect(Stream stream, string fileName, ulong requestId)
    {
        if (!IsAvailable)
        {
            return null;
        }

        using var session = OpenSession(stream);
        if (session is null)
        {
            return null;
        }

        var ext = Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant();
        var mime = ext switch
        {
            "mp4" or "m4v" => "video/mp4",
            "mkv" => "video/x-matroska",
            "webm" => "video/webm",
            "mov" => "video/quicktime",
            "avi" => "video/x-msvideo",
            _ => "video/mp4",
        };

        var durText = session.DurationMs > 0
            ? TimeSpan.FromMilliseconds(session.DurationMs).ToString(@"mm\:ss")
            : "--:--";

        return new InspectReply
        {
            RequestId = requestId,
            Kind = PreviewContentKind.Video,
            Width = session.Width,
            Height = session.Height,
            DurationMs = session.DurationMs,
            EncodingOrCodec = session.CodecName,
            DetectedMime = mime,
            MetadataSummary = $"{session.Width}x{session.Height} · {durText} · {session.CodecName}",
        };
    }

    public static ExtractVideoFrameReply ExtractFrame(Stream stream, ExtractVideoFrameRequest req, CancellationToken ct)
    {
        if (!IsAvailable)
        {
            throw new InvalidOperationException("FFmpeg 9.x shared libraries were not found.");
        }

        using var session = OpenSession(stream)
            ?? throw new InvalidDataException("Unable to open video stream.");

        var (bgra, outW, outH, actualMs) = session.DecodeFrameAt(
            req.TimestampMs,
            req.MaxWidth > 0 ? req.MaxWidth : 1280,
            req.MaxHeight > 0 ? req.MaxHeight : 720,
            req.Exact,
            ct) ?? throw new InvalidDataException("No decodable video frames were found.");

        return new ExtractVideoFrameReply
        {
            RequestId = req.RequestId,
            ActualTimestampMs = actualMs,
            Width = outW,
            Height = outH,
            Bgra8888 = ByteString.CopyFrom(bgra),
        };
    }

    public static ExtractVideoContactSheetReply ExtractContactSheet(Stream stream, ExtractVideoContactSheetRequest req, CancellationToken ct)
    {
        if (!IsAvailable)
        {
            throw new InvalidOperationException("FFmpeg 9.x shared libraries were not found.");
        }

        using var session = OpenSession(stream)
            ?? throw new InvalidDataException("Unable to open video stream.");

        var count = Math.Clamp(req.FrameCount > 0 ? req.FrameCount : 5, 1, 16);
        var thumbW = req.ThumbWidth > 0 ? req.ThumbWidth : 240;
        var thumbH = req.ThumbHeight > 0 ? req.ThumbHeight : 135;

        var reply = new ExtractVideoContactSheetReply { RequestId = req.RequestId };
        var durMs = Math.Max(session.DurationMs, 0);

        for (var i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var fraction = count == 1 ? 0.1 : (i + 0.5) / count;
            var targetMs = durMs > 0 ? (long)(durMs * fraction) : 0;
            var decoded = session.DecodeFrameAt(targetMs, thumbW, thumbH, exact: false, ct);
            if (decoded is { } f)
            {
                reply.Frames.Add(new ContactSheetFrame
                {
                    TimestampMs = f.ActualMs,
                    Width = f.Width,
                    Height = f.Height,
                    Bgra8888 = ByteString.CopyFrom(f.Bgra),
                });
            }
        }

        return reply;
    }

    public static GenerateThumbnailReply GenerateThumbnail(Stream stream, GenerateThumbnailRequest req, CancellationToken ct)
    {
        if (!IsAvailable)
        {
            return Unsupported(req.RequestId);
        }

        using var session = OpenSession(stream);
        if (session is null)
        {
            return Unsupported(req.RequestId);
        }

        var box = req.BoxSize > 0 ? req.BoxSize : 192;
        (byte[] Bgra, int Width, int Height, long ActualMs)? decoded = null;
        if (session.DurationMs > 500)
        {
            var candidates = new[]
            {
                Math.Min(3000, (long)(session.DurationMs * 0.15)),
                Math.Min(10000, (long)(session.DurationMs * 0.35)),
                Math.Min(20000, (long)(session.DurationMs * 0.55)),
            };
            var bestLuma = -1.0;
            for (var i = 0; i < candidates.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var candidate = session.DecodeFrameAt(candidates[i], box, box, exact: i > 0, ct);
                if (candidate is not { } candFrame)
                {
                    continue;
                }

                var luma = ComputeMeanLuma(candFrame.Bgra);
                if (luma > bestLuma)
                {
                    decoded = candFrame;
                    bestLuma = luma;
                }

                if (luma >= 18.0)
                {
                    break;
                }
            }
        }
        else
        {
            decoded = session.DecodeFrameAt(0, box, box, exact: false, ct);
        }

        if (decoded is not { } frame)
        {
            return Unsupported(req.RequestId);
        }

        byte[] outBytes = frame.Bgra;
        var isWebp = false;
        if (req.EncodeWebp)
        {
            using var bitmap = new SKBitmap(new SKImageInfo(frame.Width, frame.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
            Marshal.Copy(frame.Bgra, 0, bitmap.GetPixels(), frame.Bgra.Length);
            using var image = SKImage.FromBitmap(bitmap);
            using var encoded = image.Encode(SKEncodedImageFormat.Webp, 80);
            if (encoded is not null)
            {
                outBytes = encoded.ToArray();
                isWebp = true;
            }
        }

        return new GenerateThumbnailReply
        {
            RequestId = req.RequestId,
            Supported = true,
            Width = frame.Width,
            Height = frame.Height,
            IsWebp = isWebp,
            ImageBytes = ByteString.CopyFrom(outBytes),
            DetectedKind = PreviewContentKind.Video,
        };
    }

    private static double ComputeMeanLuma(ReadOnlySpan<byte> bgra)
    {
        if (bgra.Length < 4)
        {
            return 0.0;
        }

        long sum = 0;
        var count = bgra.Length / 4;
        for (var i = 0; i < bgra.Length; i += 4)
        {
            sum += (bgra[i] + bgra[i + 1] + bgra[i + 2]) / 3;
        }
        return (double)sum / count;
    }

    private static GenerateThumbnailReply Unsupported(ulong requestId) =>
        new()
        {
            RequestId = requestId,
            Supported = false,
            DetectedKind = PreviewContentKind.Video,
        };

    private static bool TryInitializeFfmpeg()
    {
        try
        {
            var allowSystemFallback = !string.Equals(
                Environment.GetEnvironmentVariable("CRABCOMMANDER_FFMPEG_BUNDLED_ONLY"),
                "1",
                StringComparison.Ordinal);

            var dir = ResolveLibraryDirectory(
                AppContext.BaseDirectory,
                Environment.GetEnvironmentVariable("CRABCOMMANDER_FFMPEG_DIR"),
                allowSystemFallback);

            if (string.IsNullOrWhiteSpace(dir))
            {
                return false;
            }

            DynamicallyLoadedBindings.LibrariesPath = dir;
            DynamicallyLoadedBindings.FunctionResolver = new FlexibleFfmpegFunctionResolver(dir);
            DynamicallyLoadedBindings.Initialize();

            _ = ffmpeg.avutil_version();
            _ = ffmpeg.avcodec_version();
            _ = ffmpeg.avformat_version();
            _ = ffmpeg.swscale_version();
            ffmpeg.av_log_set_level(ffmpeg.AV_LOG_ERROR);
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed initializing FFmpeg bindings: {ex.Message}");
            return false;
        }
    }

    private static bool DirectoryHasRequiredLibraries(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !System.IO.Directory.Exists(dir))
        {
            return false;
        }

        return FindLibraryPathInDirectory(dir, "avutil", 61) is not null
            && FindLibraryPathInDirectory(dir, "avcodec", 63) is not null
            && FindLibraryPathInDirectory(dir, "avformat", 63) is not null
            && FindLibraryPathInDirectory(dir, "swscale", 10) is not null;
    }

    /// <summary>
    /// Locates an FFmpeg shared library by base name and ABI version inside <paramref name="dir"/>,
    /// matching both standard sonames (e.g. <c>libavcodec.so.63</c>) and versioned/hashed names
    /// produced by <c>delocate</c>, <c>auditwheel</c>, or <c>delvewheel</c>.
    /// </summary>
    public static string? FindLibraryPathInDirectory(
        string dir,
        string baseName,
        int abiVersion,
        OSPlatform? platformOverride = null)
    {
        if (string.IsNullOrWhiteSpace(dir) || !System.IO.Directory.Exists(dir))
        {
            return null;
        }

        var isWindows = platformOverride is { } pw ? pw == OSPlatform.Windows : OperatingSystem.IsWindows();
        if (isWindows)
        {
            var exact = Path.Combine(dir, $"{baseName}-{abiVersion}.dll");
            if (File.Exists(exact))
            {
                return exact;
            }

            var dashPrefix = $"{baseName}-{abiVersion}-";
            var dotPrefix = $"{baseName}-{abiVersion}.";
            var matches = new List<string>();
            foreach (var candidate in System.IO.Directory.EnumerateFiles(dir, "*.dll"))
            {
                var fileName = Path.GetFileName(candidate);
                if (fileName.StartsWith(dashPrefix, StringComparison.OrdinalIgnoreCase)
                    || fileName.StartsWith(dotPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(candidate);
                }
            }

            matches.Sort(StringComparer.Ordinal);
            return matches.Count > 0 ? matches[0] : null;
        }

        var isMac = platformOverride is { } pm ? pm == OSPlatform.OSX : OperatingSystem.IsMacOS();
        if (isMac)
        {
            var exact = Path.Combine(dir, $"lib{baseName}.{abiVersion}.dylib");
            if (File.Exists(exact))
            {
                return exact;
            }

            var prefix = $"lib{baseName}.{abiVersion}.";
            var matches = new List<string>();
            foreach (var candidate in System.IO.Directory.EnumerateFiles(dir, "*.dylib"))
            {
                var fileName = Path.GetFileName(candidate);
                if (fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(candidate);
                }
            }

            matches.Sort(StringComparer.Ordinal);
            return matches.Count > 0 ? matches[0] : null;
        }

        {
            var exact = Path.Combine(dir, $"lib{baseName}.so.{abiVersion}");
            if (File.Exists(exact))
            {
                return exact;
            }

            var unhashedPrefix = $"lib{baseName}.so.{abiVersion}.";
            var hashedPrefix = $"lib{baseName}-";
            var exactAbiSuffix = $".so.{abiVersion}";
            var versionedAbiToken = $".so.{abiVersion}.";
            var matches = new List<string>();
            foreach (var candidate in System.IO.Directory.EnumerateFiles(dir, "*.so*"))
            {
                var fileName = Path.GetFileName(candidate);
                var isMatch = fileName.StartsWith(unhashedPrefix, StringComparison.OrdinalIgnoreCase)
                    || (fileName.StartsWith(hashedPrefix, StringComparison.OrdinalIgnoreCase)
                        && (fileName.EndsWith(exactAbiSuffix, StringComparison.OrdinalIgnoreCase)
                            || fileName.Contains(versionedAbiToken, StringComparison.OrdinalIgnoreCase)));
                if (isMatch)
                {
                    matches.Add(candidate);
                }
            }

            matches.Sort(StringComparer.Ordinal);
            return matches.Count > 0 ? matches[0] : null;
        }
    }

    private sealed class FlexibleFfmpegFunctionResolver(string librariesPath) : IFunctionResolver
    {
        private readonly ConcurrentDictionary<string, IntPtr> _loadedLibraries = new(StringComparer.OrdinalIgnoreCase);
        private readonly Lock _loadLock = new();

        public T GetFunctionDelegate<T>(string libraryName, string functionName, bool throwOnError = true)
        {
            var handle = GetOrLoadLibrary(libraryName, throwOnError);
            if (handle == IntPtr.Zero)
            {
                return default!;
            }

            if (!NativeLibrary.TryGetExport(handle, functionName, out var symbol))
            {
                if (throwOnError)
                {
                    throw new EntryPointNotFoundException(
                        $"Unable to find entry point '{functionName}' in native library '{libraryName}'.");
                }

                return default!;
            }

            return (T)(object)Marshal.GetDelegateForFunctionPointer(symbol, typeof(T));
        }

        private IntPtr GetOrLoadLibrary(string libraryName, bool throwOnError)
        {
            if (_loadedLibraries.TryGetValue(libraryName, out var cached))
            {
                return cached;
            }

            lock (_loadLock)
            {
                if (_loadedLibraries.TryGetValue(libraryName, out cached))
                {
                    return cached;
                }

                var abiVersion = DynamicallyLoadedBindings.LibraryVersionMap.TryGetValue(libraryName, out var mappedAbi)
                    ? mappedAbi
                    : libraryName.ToLowerInvariant() switch
                    {
                        "avutil" => 61,
                        "avcodec" => 63,
                        "avformat" => 63,
                        "swresample" => 7,
                        "swscale" => 10,
                        _ => 0,
                    };

                var path = abiVersion > 0
                    ? FindLibraryPathInDirectory(librariesPath, libraryName, abiVersion)
                    : null;

                if (path is null)
                {
                    if (throwOnError)
                    {
                        throw new DllNotFoundException(
                            $"Unable to locate FFmpeg library '{libraryName}' (ABI {abiVersion}) in '{librariesPath}'.");
                    }

                    return IntPtr.Zero;
                }

                try
                {
                    var loaded = NativeLibrary.Load(path);
                    _loadedLibraries[libraryName] = loaded;
                    return loaded;
                }
                catch (Exception ex) when (!throwOnError)
                {
                    Console.Error.WriteLine($"Optional FFmpeg library '{path}' failed to load: {ex.Message}");
                    return IntPtr.Zero;
                }
            }
        }
    }

    private static IEnumerable<string> GetCandidateRids()
    {
        var currentRid = RuntimeInformation.RuntimeIdentifier;
        if (!string.IsNullOrWhiteSpace(currentRid))
        {
            yield return currentRid;
        }

        var arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            Architecture.Arm => "arm",
            _ => "x64",
        };

        if (OperatingSystem.IsWindows())
        {
            yield return $"win-{arch}";
            yield return "win-x64";
            yield return "win-arm64";
            yield return "win-x86";
        }
        else if (OperatingSystem.IsMacOS())
        {
            yield return $"osx-{arch}";
            yield return "osx-arm64";
            yield return "osx-x64";
        }
        else
        {
            yield return $"linux-{arch}";
            yield return "linux-x64";
            yield return "linux-arm64";
        }
    }

    private static IEnumerable<string> GetSystemFallbackDirectories()
    {
        if (OperatingSystem.IsMacOS())
        {
            yield return "/opt/homebrew/lib";
            yield return "/usr/local/lib";
            yield return "/opt/homebrew/opt/ffmpeg/lib";
            yield return "/usr/local/opt/ffmpeg/lib";
            yield break;
        }

        if (OperatingSystem.IsWindows())
        {
            var pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrWhiteSpace(pathEnv))
            {
                foreach (var entry in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    yield return entry;
                }
            }
            yield break;
        }

        yield return "/usr/lib/x86_64-linux-gnu";
        yield return "/usr/lib/aarch64-linux-gnu";
        yield return "/usr/lib64";
        yield return "/usr/lib";
        yield return "/usr/local/lib";
    }

    private static FfmpegSession? OpenSession(Stream stream)
    {
        var ioBuf = (byte*)ffmpeg.av_malloc(IoBufferSize);
        if (ioBuf == null)
        {
            return null;
        }

        var state = new StreamIoState(stream);
        var stateHandle = GCHandle.Alloc(state);
        AVIOContext* avio = null;
        AVFormatContext* fmt = null;
        AVCodecContext* codecCtx = null;
        AVPacket* packet = null;
        AVFrame* frame = null;

        try
        {
            avio = ffmpeg.avio_alloc_context(
                ioBuf,
                IoBufferSize,
                0,
                (void*)GCHandle.ToIntPtr(stateHandle),
                state.ReadFunc,
                null,
                state.SeekFunc);
            if (avio == null)
            {
                ffmpeg.av_free(ioBuf);
                stateHandle.Free();
                return null;
            }

            // Ownership of ioBuf transferred into avio; CleanupNative frees avio->buffer.
            ioBuf = null;

            fmt = ffmpeg.avformat_alloc_context();
            if (fmt == null)
            {
                CleanupNative(ref fmt, ref avio, ref codecCtx, ref packet, ref frame, stateHandle);
                return null;
            }

            fmt->pb = avio;
            fmt->flags |= ffmpeg.AVFMT_FLAG_CUSTOM_IO;

            if (ffmpeg.avformat_open_input(&fmt, null, null, null) < 0)
            {
                // avformat_open_input frees fmt on failure and sets it to null, but leaves custom avio untouched.
                CleanupNative(ref fmt, ref avio, ref codecCtx, ref packet, ref frame, stateHandle);
                return null;
            }

            if (ffmpeg.avformat_find_stream_info(fmt, null) < 0)
            {
                CleanupNative(ref fmt, ref avio, ref codecCtx, ref packet, ref frame, stateHandle);
                return null;
            }

            AVCodec* decoder = null;
            var videoIndex = ffmpeg.av_find_best_stream(fmt, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, &decoder, 0);
            if (videoIndex < 0 || decoder == null)
            {
                CleanupNative(ref fmt, ref avio, ref codecCtx, ref packet, ref frame, stateHandle);
                return null;
            }

            // Discard non-video tracks (audio/subtitles/attachments) so decoding and seeking
            // do not demux unnecessary streams.
            for (var i = 0; i < fmt->nb_streams; i++)
            {
                if (i != videoIndex)
                {
                    fmt->streams[i]->discard = AVDiscard.AVDISCARD_ALL;
                }
            }

            var videoStream = fmt->streams[videoIndex];
            var codecPar = videoStream->codecpar;
            var tbNum = videoStream->time_base.num;
            var tbDen = videoStream->time_base.den;
            var codedWidth = codecPar->width;
            var codedHeight = codecPar->height;
            var rotationCw = ReadDisplayRotationClockwise(codecPar);
            var (displayWidth, displayHeight) = rotationCw is 90 or 270
                ? (codedHeight, codedWidth)
                : (codedWidth, codedHeight);

            long durationMs = 0;
            if (videoStream->duration != AvNoPtsValue && videoStream->duration > 0 && tbNum > 0 && tbDen > 0)
            {
                durationMs = (long)Math.Round(videoStream->duration * (tbNum / (double)tbDen) * 1000.0);
            }
            else if (fmt->duration != AvNoPtsValue && fmt->duration > 0)
            {
                durationMs = fmt->duration / (ffmpeg.AV_TIME_BASE / 1000);
            }

            var rawCodecName = ffmpeg.avcodec_get_name(codecPar->codec_id);
            var codecName = !string.IsNullOrWhiteSpace(rawCodecName)
                ? rawCodecName.ToUpperInvariant()
                : "VIDEO";

            lock (CodecOpenLock)
            {
                codecCtx = ffmpeg.avcodec_alloc_context3(decoder);
                if (codecCtx == null ||
                    ffmpeg.avcodec_parameters_to_context(codecCtx, codecPar) < 0 ||
                    ffmpeg.avcodec_open2(codecCtx, decoder, null) < 0)
                {
                    CleanupNative(ref fmt, ref avio, ref codecCtx, ref packet, ref frame, stateHandle);
                    return null;
                }
            }

            packet = ffmpeg.av_packet_alloc();
            frame = ffmpeg.av_frame_alloc();
            if (packet == null || frame == null)
            {
                CleanupNative(ref fmt, ref avio, ref codecCtx, ref packet, ref frame, stateHandle);
                return null;
            }

            return new FfmpegSession(
                fmt, avio, codecCtx, packet, frame, stateHandle,
                videoIndex, tbNum, tbDen, durationMs, displayWidth, displayHeight, rotationCw, codecName);
        }
        catch
        {
            if (ioBuf != null)
            {
                ffmpeg.av_free(ioBuf);
            }
            CleanupNative(ref fmt, ref avio, ref codecCtx, ref packet, ref frame, stateHandle);
            return null;
        }
    }

    private static int ReadDisplayRotationClockwise(AVCodecParameters* codecPar)
    {
        if (codecPar->coded_side_data == null || codecPar->nb_coded_side_data <= 0)
        {
            return 0;
        }

        var sd = ffmpeg.av_packet_side_data_get(
            codecPar->coded_side_data,
            codecPar->nb_coded_side_data,
            AVPacketSideDataType.AV_PKT_DATA_DISPLAYMATRIX);
        if (sd == null || sd->data == null || (nuint)sd->size < 9 * sizeof(int))
        {
            return 0;
        }

        int9 matrix = default;
        Buffer.MemoryCopy(sd->data, &matrix, sizeof(int9), 9 * sizeof(int));
        var ccw = ffmpeg.av_display_rotation_get(in matrix);
        if (double.IsNaN(ccw) || double.IsInfinity(ccw))
        {
            return 0;
        }

        // Convert counterclockwise display rotation to nearest clockwise multiple of 90 degrees.
        var cwSteps = ((int)Math.Round(-ccw / 90.0) % 4 + 4) % 4;
        return cwSteps * 90;
    }

    private static void CleanupNative(
        ref AVFormatContext* fmt,
        ref AVIOContext* avio,
        ref AVCodecContext* codecCtx,
        ref AVPacket* packet,
        ref AVFrame* frame,
        GCHandle stateHandle)
    {
        if (frame != null)
        {
            fixed (AVFrame** pFrame = &frame)
            {
                ffmpeg.av_frame_free(pFrame);
            }
        }

        if (packet != null)
        {
            fixed (AVPacket** pPacket = &packet)
            {
                ffmpeg.av_packet_free(pPacket);
            }
        }

        if (codecCtx != null)
        {
            lock (CodecOpenLock)
            {
                fixed (AVCodecContext** pCodecCtx = &codecCtx)
                {
                    ffmpeg.avcodec_free_context(pCodecCtx);
                }
            }
        }

        if (fmt != null)
        {
            fixed (AVFormatContext** pFmt = &fmt)
            {
                ffmpeg.avformat_close_input(pFmt);
            }
        }

        if (avio != null)
        {
            if (avio->buffer != null)
            {
                ffmpeg.av_freep(&avio->buffer);
            }

            fixed (AVIOContext** pAvio = &avio)
            {
                ffmpeg.avio_context_free(pAvio);
            }
        }

        if (stateHandle.IsAllocated)
        {
            stateHandle.Free();
        }
    }

    private sealed class StreamIoState
    {
        private readonly Stream _stream;
        private readonly byte[] _readBuffer = new byte[65536];
        // Keep delegates rooted so GC does not collect native function pointers.
        private readonly avio_alloc_context_read_packet _readDelegate;
        private readonly avio_alloc_context_seek _seekDelegate;

        public StreamIoState(Stream stream)
        {
            _stream = stream;
            _readDelegate = OnRead;
            _seekDelegate = OnSeek;
            ReadFunc = _readDelegate;
            SeekFunc = _seekDelegate;
        }

        public avio_alloc_context_read_packet_func ReadFunc { get; }
        public avio_alloc_context_seek_func SeekFunc { get; }

        private int OnRead(void* opaque, byte* buf, int bufSize)
        {
            if (bufSize <= 0)
            {
                return 0;
            }

            try
            {
                var toRead = Math.Min(bufSize, _readBuffer.Length);
                var read = _stream.Read(_readBuffer, 0, toRead);
                if (read <= 0)
                {
                    return ffmpeg.AVERROR_EOF;
                }

                _readBuffer.AsSpan(0, read).CopyTo(new Span<byte>(buf, read));
                return read;
            }
            catch
            {
                return Eio;
            }
        }

        private long OnSeek(void* opaque, long offset, int whence)
        {
            try
            {
                if (whence == ffmpeg.AVSEEK_SIZE)
                {
                    return _stream.Length;
                }

                var origin = (whence & ~ffmpeg.AVSEEK_FORCE) switch
                {
                    0 => SeekOrigin.Begin,
                    1 => SeekOrigin.Current,
                    2 => SeekOrigin.End,
                    _ => (SeekOrigin)(-1),
                };
                if ((int)origin < 0)
                {
                    return Einval;
                }

                return _stream.Seek(offset, origin);
            }
            catch
            {
                return Einval;
            }
        }
    }

    private sealed class FfmpegSession : IDisposable
    {
        private AVFormatContext* _fmt;
        private AVIOContext* _avio;
        private AVCodecContext* _codecCtx;
        private AVPacket* _packet;
        private AVFrame* _frame;
        private GCHandle _stateHandle;
        private readonly int _videoIndex;
        private readonly int _tbNum;
        private readonly int _tbDen;
        private readonly int _rotationCw;

        public FfmpegSession(
            AVFormatContext* fmt,
            AVIOContext* avio,
            AVCodecContext* codecCtx,
            AVPacket* packet,
            AVFrame* frame,
            GCHandle stateHandle,
            int videoIndex,
            int tbNum,
            int tbDen,
            long durationMs,
            int width,
            int height,
            int rotationCw,
            string codecName)
        {
            _fmt = fmt;
            _avio = avio;
            _codecCtx = codecCtx;
            _packet = packet;
            _frame = frame;
            _stateHandle = stateHandle;
            _videoIndex = videoIndex;
            _tbNum = tbNum > 0 ? tbNum : 1;
            _tbDen = tbDen > 0 ? tbDen : 1000;
            DurationMs = durationMs;
            Width = width;
            Height = height;
            _rotationCw = rotationCw;
            CodecName = codecName;
        }

        public long DurationMs { get; }
        public int Width { get; }
        public int Height { get; }
        public string CodecName { get; }

        public (byte[] Bgra, int Width, int Height, long ActualMs)? DecodeFrameAt(
            long timestampMs,
            int maxW,
            int maxH,
            bool exact,
            CancellationToken ct)
        {
            var clampedMs = DurationMs > 0 ? Math.Clamp(timestampMs, 0, DurationMs) : Math.Max(0, timestampMs);
            var targetPts = (long)Math.Round((clampedMs / 1000.0) * _tbDen / _tbNum);

            ffmpeg.av_seek_frame(_fmt, _videoIndex, targetPts, ffmpeg.AVSEEK_FLAG_BACKWARD);
            ffmpeg.avcodec_flush_buffers(_codecCtx);

            SwsContext* sws = null;
            var swsSrcW = 0;
            var swsSrcH = 0;
            var swsSrcFmt = AVPixelFormat.AV_PIX_FMT_NONE;
            var swsDstW = 0;
            var swsDstH = 0;

            byte[]? lastDecoded = null;
            int outW = 0, outH = 0;
            long lastActualMs = 0;
            var framesDecoded = 0;

            (byte[] Bgra, int Width, int Height, long ActualMs) CaptureFrame(AVPacket* packet)
            {
                var fw = _frame->width;
                var fh = _frame->height;
                var ffmt = (AVPixelFormat)_frame->format;
                var pts = ResolveFramePts(_frame, packet);
                var actualMs = pts != AvNoPtsValue && _tbDen > 0
                    ? (long)Math.Round(pts * (_tbNum / (double)_tbDen) * 1000.0)
                    : clampedMs;

                var (preMaxW, preMaxH) = _rotationCw is 90 or 270 ? (maxH, maxW) : (maxW, maxH);
                var (fitW, fitH) = FitDimensions(fw, fh, preMaxW, preMaxH);
                var converted = ConvertFrameToBgra(
                    _frame, fw, fh, ffmt, fitW, fitH,
                    ref sws, ref swsSrcW, ref swsSrcH, ref swsSrcFmt, ref swsDstW, ref swsDstH);
                var (rotBytes, rotW, rotH) = RotateBgraIfNeeded(converted, fitW, fitH, _rotationCw);
                ffmpeg.av_frame_unref(_frame);
                return (rotBytes, rotW, rotH, actualMs);
            }

            try
            {
                while (ffmpeg.av_read_frame(_fmt, _packet) >= 0)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        if (_packet->stream_index != _videoIndex)
                        {
                            continue;
                        }

                        var sendRc = ffmpeg.avcodec_send_packet(_codecCtx, _packet);
                        if (sendRc < 0 && sendRc != AverrorEagain)
                        {
                            continue;
                        }

                        while (true)
                        {
                            var rc = ffmpeg.avcodec_receive_frame(_codecCtx, _frame);
                            if (rc < 0)
                            {
                                break;
                            }

                            (lastDecoded, outW, outH, lastActualMs) = CaptureFrame(_packet);
                            framesDecoded++;

                            if (!exact || lastActualMs >= clampedMs || framesDecoded >= 120)
                            {
                                return (lastDecoded, outW, outH, lastActualMs);
                            }
                        }
                    }
                    finally
                    {
                        ffmpeg.av_packet_unref(_packet);
                    }
                }

                // Flush delayed decoder frames.
                ffmpeg.avcodec_send_packet(_codecCtx, null);
                while (ffmpeg.avcodec_receive_frame(_codecCtx, _frame) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                    (lastDecoded, outW, outH, lastActualMs) = CaptureFrame(null);
                    framesDecoded++;
                    if (!exact || lastActualMs >= clampedMs || framesDecoded >= 120)
                    {
                        break;
                    }
                }

                return lastDecoded is not null ? (lastDecoded, outW, outH, lastActualMs) : null;
            }
            finally
            {
                if (sws != null)
                {
                    ffmpeg.sws_freeContext(sws);
                }
            }
        }

        private static long ResolveFramePts(AVFrame* frame, AVPacket* packet)
        {
            if (frame->best_effort_timestamp != AvNoPtsValue)
            {
                return frame->best_effort_timestamp;
            }

            if (frame->pts != AvNoPtsValue)
            {
                return frame->pts;
            }

            return packet != null ? packet->pts : AvNoPtsValue;
        }

        private static byte[] ConvertFrameToBgra(
            AVFrame* frame,
            int srcW,
            int srcH,
            AVPixelFormat srcFmt,
            int dstW,
            int dstH,
            ref SwsContext* sws,
            ref int swsSrcW,
            ref int swsSrcH,
            ref AVPixelFormat swsSrcFmt,
            ref int swsDstW,
            ref int swsDstH)
        {
            if (sws == null ||
                swsSrcW != srcW || swsSrcH != srcH || swsSrcFmt != srcFmt ||
                swsDstW != dstW || swsDstH != dstH)
            {
                if (sws != null)
                {
                    ffmpeg.sws_freeContext(sws);
                    sws = null;
                }

                sws = ffmpeg.sws_getContext(
                    srcW, srcH, srcFmt,
                    dstW, dstH, AVPixelFormat.AV_PIX_FMT_BGRA,
                    (int)SwsFlags.SWS_BILINEAR, null, null, null);
                if (sws == null)
                {
                    throw new InvalidOperationException("Failed to create swscale context.");
                }

                swsSrcW = srcW;
                swsSrcH = srcH;
                swsSrcFmt = srcFmt;
                swsDstW = dstW;
                swsDstH = dstH;
            }

            var stride = dstW * 4;
            var managed = new byte[stride * dstH];
            var srcData = frame->data.ToArray();
            var srcLinesize = frame->linesize.ToArray();

            fixed (byte* dstPtr = managed)
            {
                var dstData = new byte*[] { dstPtr, null, null, null };
                var dstLinesize = new[] { stride, 0, 0, 0 };
                ffmpeg.sws_scale(sws, srcData, srcLinesize, 0, srcH, dstData, dstLinesize);
            }

            return managed;
        }

        private static (byte[] Bgra, int Width, int Height) RotateBgraIfNeeded(byte[] src, int w, int h, int rotationCw)
        {
            if (rotationCw == 0 || w <= 0 || h <= 0)
            {
                return (src, w, h);
            }

            var (dstW, dstH) = rotationCw is 90 or 270 ? (h, w) : (w, h);
            var dst = new byte[dstW * dstH * 4];
            var srcSpan = src.AsSpan();
            var dstSpan = dst.AsSpan();

            for (var y = 0; y < h; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    var (dx, dy) = rotationCw switch
                    {
                        90 => (h - 1 - y, x),
                        180 => (w - 1 - x, h - 1 - y),
                        270 => (y, w - 1 - x),
                        _ => (x, y),
                    };

                    var srcIdx = (y * w + x) * 4;
                    var dstIdx = (dy * dstW + dx) * 4;
                    srcSpan.Slice(srcIdx, 4).CopyTo(dstSpan.Slice(dstIdx, 4));
                }
            }

            return (dst, dstW, dstH);
        }

        private static (int Width, int Height) FitDimensions(int srcW, int srcH, int maxW, int maxH)
        {
            if (srcW <= 0 || srcH <= 0)
            {
                return (Math.Max(2, maxW), Math.Max(2, maxH));
            }
            var scale = Math.Min(1.0, Math.Min((double)maxW / srcW, (double)maxH / srcH));
            return (Math.Max(2, (int)Math.Round(srcW * scale)), Math.Max(2, (int)Math.Round(srcH * scale)));
        }

        public void Dispose() =>
            CleanupNative(ref _fmt, ref _avio, ref _codecCtx, ref _packet, ref _frame, _stateHandle);
    }
}
