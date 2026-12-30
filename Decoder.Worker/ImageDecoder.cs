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

using CrabCommander.DecoderWorker;
using Google.Protobuf;
using SkiaSharp;

namespace CrabCommander.DecoderWorkerHost;

public static class ImageDecoder
{
    private const long MaxImageFileBytes = 128L * 1024 * 1024;

    public static async Task<InspectReply?> TryInspectAsync(
        ReadRangeStream stream,
        ulong requestId,
        CancellationToken cancellationToken)
    {
        if (stream.Length <= 0 || stream.Length > MaxImageFileBytes)
        {
            return null;
        }

        var data = await ReadAllBoundedAsync(stream, cancellationToken).ConfigureAwait(false);
        using var codec = SKCodec.Create(new SKMemoryStream(data));
        if (codec is null)
        {
            return null;
        }

        var info = codec.Info;
        return new InspectReply
        {
            RequestId = requestId,
            Kind = PreviewContentKind.Image,
            Width = info.Width,
            Height = info.Height,
            EncodingOrCodec = codec.EncodedFormat.ToString().ToUpperInvariant(),
            DetectedMime = $"image/{codec.EncodedFormat.ToString().ToLowerInvariant()}",
            MetadataSummary = $"{info.Width}×{info.Height} · {codec.EncodedFormat.ToString().ToUpperInvariant()} · {info.ColorType}",
        };
    }

    public static async Task<RenderImageReply> RenderAsync(
        ReadRangeStream stream,
        RenderImageRequest request,
        CancellationToken cancellationToken)
    {
        if (stream.Length > MaxImageFileBytes)
        {
            throw new InvalidOperationException("Image exceeds maximum safe decode size (128 MB).");
        }

        var data = await ReadAllBoundedAsync(stream, cancellationToken).ConfigureAwait(false);
        using var codec = SKCodec.Create(new SKMemoryStream(data))
            ?? throw new InvalidDataException("Unsupported or corrupted image format.");

        var srcWidth = codec.Info.Width;
        var srcHeight = codec.Info.Height;
        if (srcWidth <= 0 || srcHeight <= 0 || srcWidth > 32_768 || srcHeight > 32_768)
        {
            throw new InvalidDataException($"Invalid image dimensions ({srcWidth}x{srcHeight}).");
        }

        using var sourceBitmap = DecodeBestScale(codec, srcWidth, srcHeight, request);
        var scaleFromOrigX = (double)sourceBitmap.Width / srcWidth;
        var scaleFromOrigY = (double)sourceBitmap.Height / srcHeight;

        SKRect srcRect;
        if (request.SrcW > 0 && request.SrcH > 0)
        {
            var sx = Math.Clamp(request.SrcX, 0, Math.Max(0, srcWidth - 1));
            var sy = Math.Clamp(request.SrcY, 0, Math.Max(0, srcHeight - 1));
            var sw = Math.Clamp(request.SrcW, 1, srcWidth - sx);
            var sh = Math.Clamp(request.SrcH, 1, srcHeight - sy);
            srcRect = new SKRect(
                (float)(sx * scaleFromOrigX),
                (float)(sy * scaleFromOrigY),
                (float)((sx + sw) * scaleFromOrigX),
                (float)((sy + sh) * scaleFromOrigY));
        }
        else
        {
            srcRect = new SKRect(0, 0, sourceBitmap.Width, sourceBitmap.Height);
        }

        var maxW = request.TargetWidth > 0 ? Math.Clamp(request.TargetWidth, 16, 4096) : srcWidth;
        var maxH = request.TargetHeight > 0 ? Math.Clamp(request.TargetHeight, 16, 4096) : srcHeight;
        var cropW = Math.Max(1f, srcRect.Width / (float)scaleFromOrigX);
        var cropH = Math.Max(1f, srcRect.Height / (float)scaleFromOrigY);
        var scale = Math.Min(1.0, Math.Min(maxW / cropW, maxH / cropH));
        var outW = Math.Max(1, (int)Math.Round(cropW * scale));
        var outH = Math.Max(1, (int)Math.Round(cropH * scale));

        using var target = new SKBitmap(new SKImageInfo(outW, outH, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(target))
        {
            canvas.Clear(SKColors.Transparent);
            using var paint = new SKPaint { IsAntialias = true };
            using var image = SKImage.FromBitmap(sourceBitmap);
            canvas.DrawImage(image, srcRect, new SKRect(0, 0, outW, outH), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
        }

        return new RenderImageReply
        {
            RequestId = request.RequestId,
            Width = outW,
            Height = outH,
            SourceWidth = srcWidth,
            SourceHeight = srcHeight,
            Bgra8888 = ByteString.CopyFrom(target.GetPixelSpan()),
            MetadataSummary = $"{srcWidth}×{srcHeight} · {codec.EncodedFormat.ToString().ToUpperInvariant()}",
        };
    }

    public static async Task<GenerateThumbnailReply> GenerateThumbnailAsync(
        ReadRangeStream stream,
        GenerateThumbnailRequest request,
        CancellationToken cancellationToken)
    {
        var box = Math.Clamp(request.BoxSize <= 0 ? 128 : request.BoxSize, 16, 1024);

        // Fast-path for small JPEG buckets: extract embedded EXIF APP1 thumbnail from first 64 KB
        // before fetching/decoding the entire image.
        var ext = Path.GetExtension(request.FileName);
        if (box <= 128 && (ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)))
        {
            var headerLen = (int)Math.Min(65_536, Math.Max(0, stream.Length));
            if (headerLen > 32)
            {
                stream.Position = 0;
                var header = new byte[headerLen];
                var read = await stream.ReadAsync(header, 0, headerLen, cancellationToken).ConfigureAwait(false);
                if (read > 32 && TryExtractExifThumbnailJpeg(header.AsSpan(0, read)) is { } exifJpeg)
                {
                    using var exifCodec = SKCodec.Create(new SKMemoryStream(exifJpeg));
                    if (exifCodec is not null && exifCodec.Info.Width >= 32 && exifCodec.Info.Height >= 32)
                    {
                        return EncodeThumbnailFromCodec(exifCodec, box, request);
                    }
                }
            }
            stream.Position = 0;
        }

        var data = await ReadAllBoundedAsync(stream, cancellationToken).ConfigureAwait(false);
        using var codec = SKCodec.Create(new SKMemoryStream(data));
        if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0)
        {
            return new GenerateThumbnailReply
            {
                RequestId = request.RequestId,
                Supported = false,
                DetectedKind = PreviewContentKind.Unknown,
            };
        }

        return EncodeThumbnailFromCodec(codec, box, request);
    }

    /// <summary>
    /// Scans a JPEG header for an APP1 Exif segment containing an embedded thumbnail JPEG (SOI..EOI).
    /// </summary>
    public static byte[]? TryExtractExifThumbnailJpeg(ReadOnlySpan<byte> jpegHeader)
    {
        if (jpegHeader.Length < 16 || jpegHeader[0] != 0xFF || jpegHeader[1] != 0xD8)
        {
            return null;
        }

        var pos = 2;
        while (pos + 4 <= jpegHeader.Length)
        {
            if (jpegHeader[pos] != 0xFF)
            {
                break;
            }
            while (pos < jpegHeader.Length && jpegHeader[pos] == 0xFF)
            {
                pos++;
            }
            if (pos >= jpegHeader.Length) break;
            var marker = jpegHeader[pos++];
            if (marker is 0xD9 or 0xDA) // EOI or SOS (scan data started)
            {
                break;
            }
            if (pos + 2 > jpegHeader.Length) break;
            var segLen = (jpegHeader[pos] << 8) | jpegHeader[pos + 1];
            if (segLen < 2 || pos + segLen > jpegHeader.Length) break;

            if (marker == 0xE1 && segLen > 12)
            {
                var segment = jpegHeader.Slice(pos + 2, segLen - 2);
                if (segment.Length > 10 &&
                    segment[0] == (byte)'E' && segment[1] == (byte)'x' && segment[2] == (byte)'i' &&
                    segment[3] == (byte)'f' && segment[4] == 0 && segment[5] == 0)
                {
                    var exifPayload = segment[6..];
                    for (var i = 0; i + 4 < exifPayload.Length; i++)
                    {
                        if (exifPayload[i] == 0xFF && exifPayload[i + 1] == 0xD8 && exifPayload[i + 2] == 0xFF)
                        {
                            for (var j = i + 4; j + 1 < exifPayload.Length; j++)
                            {
                                if (exifPayload[j] == 0xFF && exifPayload[j + 1] == 0xD9)
                                {
                                    return exifPayload.Slice(i, j - i + 2).ToArray();
                                }
                            }
                        }
                    }
                }
            }

            pos += segLen;
        }

        return null;
    }

    private static GenerateThumbnailReply EncodeThumbnailFromCodec(SKCodec codec, int box, GenerateThumbnailRequest request)
    {

        var scale = Math.Min(1.0, Math.Min((double)box / codec.Info.Width, (double)box / codec.Info.Height));
        var outW = Math.Max(1, (int)Math.Round(codec.Info.Width * scale));
        var outH = Math.Max(1, (int)Math.Round(codec.Info.Height * scale));

        var desired = codec.GetScaledDimensions((float)scale);
        var decodeInfo = new SKImageInfo(Math.Max(1, desired.Width), Math.Max(1, desired.Height), SKColorType.Bgra8888, SKAlphaType.Premul);
        using var decoded = new SKBitmap(decodeInfo);
        var result = codec.GetPixels(decodeInfo, decoded.GetPixels());
        if (result is not SKCodecResult.Success and not SKCodecResult.IncompleteInput)
        {
            throw new InvalidDataException($"Image decode failed: {result}");
        }

        using var resized = new SKBitmap(new SKImageInfo(outW, outH, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(resized))
        {
            canvas.Clear(SKColors.Transparent);
            using var img = SKImage.FromBitmap(decoded);
            canvas.DrawImage(img, new SKRect(0, 0, outW, outH), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        }

        ByteString encodedBytes;
        var isWebp = false;
        if (request.EncodeWebp)
        {
            using var img = SKImage.FromBitmap(resized);
            using var webp = img.Encode(SKEncodedImageFormat.Webp, 82);
            if (webp is not null)
            {
                encodedBytes = ByteString.CopyFrom(webp.AsSpan());
                isWebp = true;
            }
            else
            {
                encodedBytes = ByteString.CopyFrom(resized.GetPixelSpan());
            }
        }
        else
        {
            encodedBytes = ByteString.CopyFrom(resized.GetPixelSpan());
        }

        return new GenerateThumbnailReply
        {
            RequestId = request.RequestId,
            Supported = true,
            Width = outW,
            Height = outH,
            IsWebp = isWebp,
            ImageBytes = encodedBytes,
            DetectedKind = PreviewContentKind.Image,
        };
    }

    private static SKBitmap DecodeBestScale(SKCodec codec, int srcWidth, int srcHeight, RenderImageRequest request)
    {
        var scale = 1.0f;
        if (request.SrcW <= 0 && request.TargetWidth > 0 && request.TargetHeight > 0)
        {
            scale = (float)Math.Min(1.0, Math.Min((double)request.TargetWidth / srcWidth, (double)request.TargetHeight / srcHeight));
        }

        var scaled = codec.GetScaledDimensions(scale);
        var info = new SKImageInfo(Math.Max(1, scaled.Width), Math.Max(1, scaled.Height), SKColorType.Bgra8888, SKAlphaType.Premul);
        var bitmap = new SKBitmap(info);
        var status = codec.GetPixels(info, bitmap.GetPixels());
        if (status is not SKCodecResult.Success and not SKCodecResult.IncompleteInput)
        {
            bitmap.Dispose();
            throw new InvalidDataException($"Image decode failed: {status}");
        }

        return bitmap;
    }

    private static async Task<byte[]> ReadAllBoundedAsync(ReadRangeStream stream, CancellationToken cancellationToken)
    {
        stream.Seek(0, SeekOrigin.Begin);
        var expected = (int)Math.Min(stream.Length, MaxImageFileBytes);
        using var ms = new MemoryStream(Math.Max(1024, expected));
        var buf = new byte[65_536];
        while (true)
        {
            var n = await stream.ReadAsync(buf, cancellationToken).ConfigureAwait(false);
            if (n == 0)
            {
                break;
            }

            if (ms.Length + n > MaxImageFileBytes)
            {
                throw new InvalidOperationException("Image exceeds maximum safe size (128 MB).");
            }
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }
}
