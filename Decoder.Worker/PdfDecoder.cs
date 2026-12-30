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
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using CrabCommander.DecoderWorker;
using Google.Protobuf;
using SkiaSharp;

namespace CrabCommander.DecoderWorkerHost;

/// <summary>
/// In-process PDF inspector, rasterizer, thumbnailer, and normalized text-run extractor
/// backed directly by native PDFium inside the sandboxed worker with zero child processes.
/// </summary>
public static class PdfDecoder
{
    private const int MaxPdfBytes = 64 * 1024 * 1024;
    private static readonly Lock PdfiumLock = new();

    public static InspectReply Inspect(Stream stream, long fileSize, ulong requestId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var raw = ReadBoundedBytes(stream, ct);

        lock (PdfiumLock)
        {
            ct.ThrowIfCancellationRequested();
            using var doc = OpenDocument(raw);
            var (w, h) = GetPageSizePoints(doc.Document, 0);
            return new InspectReply
            {
                RequestId = requestId,
                Kind = PreviewContentKind.Pdf,
                PageCount = doc.PageCount,
                Width = (int)Math.Round(w),
                Height = (int)Math.Round(h),
                DetectedMime = "application/pdf",
                EncodingOrCodec = "PDF",
                MetadataSummary = $"PDF · {doc.PageCount} page{(doc.PageCount == 1 ? "" : "s")} · {FormatBytes(fileSize)}",
            };
        }
    }

    public static RenderPdfPageReply RenderPage(Stream stream, RenderPdfPageRequest req, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var raw = ReadBoundedBytes(stream, ct);

        lock (PdfiumLock)
        {
            ct.ThrowIfCancellationRequested();
            using var doc = OpenDocument(raw);
            var pageIndex = Math.Clamp(req.PageIndex, 0, Math.Max(0, doc.PageCount - 1));
            var (ptsW, ptsH) = GetPageSizePoints(doc.Document, pageIndex);

            var maxW = req.TargetWidth > 0 ? req.TargetWidth : 1000;
            var maxH = req.TargetHeight > 0 ? req.TargetHeight : 1400;
            var scale = Math.Clamp(Math.Min(maxW / ptsW, maxH / ptsH), 0.25, 3.0);

            var outW = Math.Max(16, (int)Math.Round(ptsW * scale));
            var outH = Math.Max(16, (int)Math.Round(ptsH * scale));

            var (bgra, runs) = RenderPageInternal(doc.Document, pageIndex, ptsW, ptsH, outW, outH, req.IncludeTextBoxes, ct);

            var reply = new RenderPdfPageReply
            {
                RequestId = req.RequestId,
                PageIndex = pageIndex,
                PageCount = doc.PageCount,
                Width = outW,
                Height = outH,
                Bgra8888 = ByteString.CopyFrom(bgra),
            };
            reply.TextRuns.AddRange(runs);
            return reply;
        }
    }

    public static GenerateThumbnailReply GenerateThumbnail(Stream stream, GenerateThumbnailRequest req, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var raw = ReadBoundedBytes(stream, ct);
            byte[] bgra;
            int outW;
            int outH;

            lock (PdfiumLock)
            {
                ct.ThrowIfCancellationRequested();
                using var doc = OpenDocument(raw);
                if (doc.PageCount <= 0)
                {
                    return Unsupported(req.RequestId);
                }

                var (ptsW, ptsH) = GetPageSizePoints(doc.Document, 0);
                var box = req.BoxSize > 0 ? req.BoxSize : 192;
                var scale = Math.Clamp(Math.Min(box / ptsW, box / ptsH), 0.05, 4.0);
                outW = Math.Clamp((int)Math.Round(ptsW * scale), 1, box);
                outH = Math.Clamp((int)Math.Round(ptsH * scale), 1, box);

                (bgra, _) = RenderPageInternal(doc.Document, 0, ptsW, ptsH, outW, outH, includeTextBoxes: false, ct);
            }

            byte[] imageBytes = bgra;
            var isWebp = false;

            if (req.EncodeWebp)
            {
                using var bitmap = new SKBitmap(new SKImageInfo(outW, outH, SKColorType.Bgra8888, SKAlphaType.Unpremul));
                Marshal.Copy(bgra, 0, bitmap.GetPixels(), bgra.Length);
                using var img = SKImage.FromBitmap(bitmap);
                using var encoded = img.Encode(SKEncodedImageFormat.Webp, 80);
                if (encoded is not null)
                {
                    imageBytes = encoded.ToArray();
                    isWebp = true;
                }
            }

            return new GenerateThumbnailReply
            {
                RequestId = req.RequestId,
                Supported = true,
                Width = outW,
                Height = outH,
                IsWebp = isWebp,
                ImageBytes = ByteString.CopyFrom(imageBytes),
                DetectedKind = PreviewContentKind.Pdf,
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return Unsupported(req.RequestId);
        }
    }

    private static byte[] ReadBoundedBytes(Stream stream, CancellationToken ct)
    {
        if (stream.Length > MaxPdfBytes)
        {
            throw new InvalidDataException($"PDF size ({stream.Length} bytes) exceeds sandbox decode limit.");
        }

        if (stream.CanSeek)
        {
            stream.Position = 0;
        }

        using var ms = new MemoryStream(stream.Length > 0 ? (int)Math.Min(stream.Length, MaxPdfBytes) : 0);
        var chunk = new byte[65_536];
        long total = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var read = stream.Read(chunk, 0, chunk.Length);
            if (read <= 0)
            {
                break;
            }

            total += read;
            if (total > MaxPdfBytes)
            {
                throw new InvalidDataException($"PDF stream exceeds sandbox decode limit ({MaxPdfBytes} bytes).");
            }

            ms.Write(chunk, 0, read);
        }

        var raw = ms.ToArray();
        if (raw.Length == 0)
        {
            throw new InvalidDataException("PDF file is empty.");
        }

        return raw;
    }

    private static PdfiumDocumentHandle OpenDocument(byte[] raw)
    {
        NativePdfium.EnsureInitialized();

        var pinned = GCHandle.Alloc(raw, GCHandleType.Pinned);
        try
        {
            var doc = NativePdfium.FPDF_LoadMemDocument(pinned.AddrOfPinnedObject(), raw.Length, IntPtr.Zero);
            if (doc == IntPtr.Zero)
            {
                var err = NativePdfium.FPDF_GetLastError();
                throw new InvalidDataException(DescribePdfiumError(err));
            }

            var pageCount = NativePdfium.FPDF_GetPageCount(doc);
            if (pageCount <= 0)
            {
                NativePdfium.FPDF_CloseDocument(doc);
                throw new InvalidDataException("PDF contains no pages.");
            }

            var handle = new PdfiumDocumentHandle(doc, pinned, pageCount);
            pinned = default;
            return handle;
        }
        finally
        {
            if (pinned.IsAllocated)
            {
                pinned.Free();
            }
        }
    }

    private static (double Width, double Height) GetPageSizePoints(IntPtr doc, int pageIndex)
    {
        var page = NativePdfium.FPDF_LoadPage(doc, pageIndex);
        if (page == IntPtr.Zero)
        {
            return (612.0, 792.0);
        }

        try
        {
            var width = NativePdfium.FPDF_GetPageWidth(page);
            var height = NativePdfium.FPDF_GetPageHeight(page);
            return (width > 1.0 ? width : 612.0, height > 1.0 ? height : 792.0);
        }
        finally
        {
            NativePdfium.FPDF_ClosePage(page);
        }
    }

    private static (byte[] Bgra, List<PdfCharRun> TextRuns) RenderPageInternal(
        IntPtr doc,
        int pageIndex,
        double ptsW,
        double ptsH,
        int outW,
        int outH,
        bool includeTextBoxes,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var page = NativePdfium.FPDF_LoadPage(doc, pageIndex);
        if (page == IntPtr.Zero)
        {
            throw new InvalidDataException($"Failed to load PDF page {pageIndex + 1}.");
        }

        try
        {
            var bgra = new byte[checked(outW * outH * 4)];
            var pinned = GCHandle.Alloc(bgra, GCHandleType.Pinned);
            var bitmap = IntPtr.Zero;
            try
            {
                bitmap = NativePdfium.FPDFBitmap_CreateEx(
                    outW,
                    outH,
                    NativePdfium.FPDFBitmap_BGRA,
                    pinned.AddrOfPinnedObject(),
                    outW * 4);
                if (bitmap == IntPtr.Zero)
                {
                    throw new InvalidOperationException("PDFium failed to allocate render bitmap.");
                }

                NativePdfium.FPDFBitmap_FillRect(bitmap, 0, 0, outW, outH, 0xFFFFFFFFu);
                NativePdfium.FPDF_RenderPageBitmap(
                    bitmap,
                    page,
                    0,
                    0,
                    outW,
                    outH,
                    rotate: 0,
                    flags: NativePdfium.FPDF_ANNOT | NativePdfium.FPDF_LCD_TEXT);
            }
            finally
            {
                if (bitmap != IntPtr.Zero)
                {
                    NativePdfium.FPDFBitmap_Destroy(bitmap);
                }
                if (pinned.IsAllocated)
                {
                    pinned.Free();
                }
            }

            var runs = includeTextBoxes ? ExtractTextRuns(page, ptsW, ptsH, ct) : [];
            return (bgra, runs);
        }
        finally
        {
            NativePdfium.FPDF_ClosePage(page);
        }
    }

    private static List<PdfCharRun> ExtractTextRuns(IntPtr page, double ptsW, double ptsH, CancellationToken ct)
    {
        var runs = new List<PdfCharRun>();
        var textPage = NativePdfium.FPDFText_LoadPage(page);
        if (textPage == IntPtr.Zero)
        {
            return runs;
        }

        try
        {
            var count = NativePdfium.FPDFText_CountChars(textPage);
            if (count <= 0)
            {
                return runs;
            }

            const int CoordSpace = 10000;
            var currentText = new StringBuilder();
            var hasRun = false;
            var runX0 = 0f;
            var runY0 = 0f;
            var runX1 = 0f;
            var runY1 = 0f;
            var runULeft = 0.0;
            var runURight = 0.0;
            var runUBottom = 0.0;
            var runUTop = 0.0;
            var pendingSpace = false;

            void FlushRun()
            {
                if (!hasRun || currentText.Length == 0)
                {
                    hasRun = false;
                    pendingSpace = false;
                    currentText.Clear();
                    return;
                }

                var text = currentText.ToString().Trim();
                if (!string.IsNullOrEmpty(text))
                {
                    var nx = Math.Clamp(runX0, 0f, 0.999f);
                    var ny = Math.Clamp(runY0, 0f, 0.999f);
                    var right = Math.Clamp(runX1, nx + 0.001f, 1f);
                    var bottom = Math.Clamp(runY1, ny + 0.001f, 1f);
                    runs.Add(new PdfCharRun
                    {
                        Text = text,
                        X = nx,
                        Y = ny,
                        W = right - nx,
                        H = bottom - ny,
                    });
                }

                hasRun = false;
                pendingSpace = false;
                currentText.Clear();
            }

            for (var i = 0; i < count; i++)
            {
                if ((i & 255) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                var unicode = NativePdfium.FPDFText_GetUnicode(textPage, i);
                if (unicode == 0 || unicode is 0xFFFE or 0xFFFF)
                {
                    continue;
                }

                if (unicode is '\r' or '\n')
                {
                    FlushRun();
                    continue;
                }

                if (unicode <= 0xFFFF && char.IsWhiteSpace((char)unicode))
                {
                    if (hasRun)
                    {
                        pendingSpace = true;
                    }
                    continue;
                }

                if (unicode < 0x20 || (unicode <= 0xFFFF && char.IsControl((char)unicode)))
                {
                    continue;
                }

                if (NativePdfium.FPDFText_GetCharBox(textPage, i, out var left, out var right, out var bottom, out var top) == 0)
                {
                    continue;
                }

                float x0;
                float y0;
                float x1;
                float y1;
                if (NativePdfium.FPDF_PageToDevice(page, 0, 0, CoordSpace, CoordSpace, 0, left, top, out var dx1, out var dy1) != 0 &&
                    NativePdfium.FPDF_PageToDevice(page, 0, 0, CoordSpace, CoordSpace, 0, right, bottom, out var dx2, out var dy2) != 0)
                {
                    x0 = Math.Min(dx1, dx2) / (float)CoordSpace;
                    x1 = Math.Max(dx1, dx2) / (float)CoordSpace;
                    y0 = Math.Min(dy1, dy2) / (float)CoordSpace;
                    y1 = Math.Max(dy1, dy2) / (float)CoordSpace;
                }
                else
                {
                    x0 = (float)(Math.Min(left, right) / ptsW);
                    x1 = (float)(Math.Max(left, right) / ptsW);
                    y0 = (float)(1.0 - Math.Max(top, bottom) / ptsH);
                    y1 = (float)(1.0 - Math.Min(top, bottom) / ptsH);
                }

                var glyph = char.ConvertFromUtf32((int)unicode);
                var uLeft = Math.Min(left, right);
                var uRight = Math.Max(left, right);
                var uBottom = Math.Min(bottom, top);
                var uTop = Math.Max(bottom, top);
                var uH = Math.Max(2.0, uTop - uBottom);
                var uMidY = (uBottom + uTop) * 0.5;

                if (hasRun)
                {
                    var runUH = Math.Max(2.0, runUTop - runUBottom);
                    var refUH = Math.Max(runUH, uH);
                    var runUMidY = (runUBottom + runUTop) * 0.5;
                    var uGapX = uLeft - runURight;
                    var sameLine = Math.Abs(uMidY - runUMidY) <= refUH * 0.75
                        && uLeft >= runULeft - refUH * 0.5
                        && uGapX <= refUH * 2.5;

                    if (!sameLine)
                    {
                        FlushRun();
                    }
                    else
                    {
                        if (pendingSpace || uGapX > refUH * 0.75)
                        {
                            currentText.Append(' ');
                        }
                        pendingSpace = false;
                        currentText.Append(glyph);
                        runX0 = Math.Min(runX0, x0);
                        runY0 = Math.Min(runY0, y0);
                        runX1 = Math.Max(runX1, x1);
                        runY1 = Math.Max(runY1, y1);
                        runULeft = Math.Min(runULeft, uLeft);
                        runURight = Math.Max(runURight, uRight);
                        runUBottom = Math.Min(runUBottom, uBottom);
                        runUTop = Math.Max(runUTop, uTop);
                        continue;
                    }
                }

                hasRun = true;
                pendingSpace = false;
                runX0 = x0;
                runY0 = y0;
                runX1 = Math.Max(x0 + 0.001f, x1);
                runY1 = Math.Max(y0 + 0.001f, y1);
                runULeft = uLeft;
                runURight = uRight;
                runUBottom = uBottom;
                runUTop = uTop;
                currentText.Append(glyph);
            }

            FlushRun();
            return runs;
        }
        finally
        {
            NativePdfium.FPDFText_ClosePage(textPage);
        }
    }

    private static string DescribePdfiumError(uint err) => err switch
    {
        1 => "PDFium failed to open document (unknown error).",
        2 => "PDF file could not be read.",
        3 => "File is not a valid PDF or is corrupted.",
        4 => "PDF is password-protected or encrypted.",
        5 => "PDF uses an unsupported security handler.",
        6 => "PDF page or xref structure is damaged.",
        _ => $"PDFium failed to load document (error code {err}).",
    };

    private static GenerateThumbnailReply Unsupported(ulong requestId) =>
        new()
        {
            RequestId = requestId,
            Supported = false,
            DetectedKind = PreviewContentKind.Pdf,
        };

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
        return $"{bytes / (1024.0 * 1024):0.#} MB";
    }

    private sealed class PdfiumDocumentHandle : IDisposable
    {
        private IntPtr _document;
        private GCHandle _pinned;

        public PdfiumDocumentHandle(IntPtr document, GCHandle pinned, int pageCount)
        {
            _document = document;
            _pinned = pinned;
            PageCount = pageCount;
        }

        public IntPtr Document => _document;
        public int PageCount { get; }

        public void Dispose()
        {
            if (_document != IntPtr.Zero)
            {
                NativePdfium.FPDF_CloseDocument(_document);
                _document = IntPtr.Zero;
            }

            if (_pinned.IsAllocated)
            {
                _pinned.Free();
            }
        }
    }

    private static class NativePdfium
    {
        private const string LibraryName = "pdfium";
        public const int FPDFBitmap_BGRA = 4;
        public const int FPDF_ANNOT = 0x01;
        public const int FPDF_LCD_TEXT = 0x02;

        private static bool _initialized;

        static NativePdfium()
        {
            NativeLibrary.SetDllImportResolver(typeof(NativePdfium).Assembly, ResolveLibrary);
        }

        public static void EnsureInitialized()
        {
            if (_initialized)
            {
                return;
            }

            if (ResolveLibrary(LibraryName, typeof(NativePdfium).Assembly, null) == IntPtr.Zero)
            {
                var fileName = GetPlatformFileName();
                throw new DllNotFoundException(
                    $"Native PDFium library '{fileName}' could not be loaded from '{AppContext.BaseDirectory}' or its runtimes directory.");
            }

            FPDF_InitLibrary();
            _initialized = true;
        }

        private static IntPtr ResolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
        {
            if (!string.Equals(libraryName, LibraryName, StringComparison.Ordinal))
            {
                return IntPtr.Zero;
            }

            if (NativeLibrary.TryLoad(LibraryName, assembly, searchPath, out var defaultHandle))
            {
                return defaultHandle;
            }

            var fileName = GetPlatformFileName();
            var baseDir = AppContext.BaseDirectory;

            var directPath = Path.Combine(baseDir, fileName);
            if (File.Exists(directPath) && NativeLibrary.TryLoad(directPath, out var directHandle))
            {
                return directHandle;
            }

            foreach (var rid in GetCandidateRids())
            {
                var candidate = Path.Combine(baseDir, "runtimes", rid, "native", fileName);
                if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out var ridHandle))
                {
                    return ridHandle;
                }
            }

            return IntPtr.Zero;
        }

        private static string GetPlatformFileName()
        {
            if (OperatingSystem.IsWindows()) return "pdfium.dll";
            if (OperatingSystem.IsMacOS()) return "libpdfium.dylib";
            return "libpdfium.so";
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
                yield return $"linux-musl-{arch}";
                yield return "linux-x64";
                yield return "linux-arm64";
                yield return "linux-musl-x64";
                yield return "linux-musl-arm64";
            }
        }

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void FPDF_InitLibrary();

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr FPDF_LoadMemDocument(IntPtr dataBuf, int size, IntPtr password);

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void FPDF_CloseDocument(IntPtr document);

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern uint FPDF_GetLastError();

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int FPDF_GetPageCount(IntPtr document);

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr FPDF_LoadPage(IntPtr document, int pageIndex);

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void FPDF_ClosePage(IntPtr page);

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern double FPDF_GetPageWidth(IntPtr page);

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern double FPDF_GetPageHeight(IntPtr page);

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int FPDF_PageToDevice(
            IntPtr page,
            int startX,
            int startY,
            int sizeX,
            int sizeY,
            int rotate,
            double pageX,
            double pageY,
            out int deviceX,
            out int deviceY);

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr FPDFBitmap_CreateEx(int width, int height, int format, IntPtr firstScan, int stride);

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void FPDFBitmap_FillRect(IntPtr bitmap, int left, int top, int width, int height, uint color);

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void FPDF_RenderPageBitmap(IntPtr bitmap, IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags);

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void FPDFBitmap_Destroy(IntPtr bitmap);

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr FPDFText_LoadPage(IntPtr page);

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void FPDFText_ClosePage(IntPtr textPage);

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int FPDFText_CountChars(IntPtr textPage);

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern uint FPDFText_GetUnicode(IntPtr textPage, int index);

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int FPDFText_GetCharBox(
            IntPtr textPage,
            int index,
            out double left,
            out double right,
            out double bottom,
            out double top);
    }
}
