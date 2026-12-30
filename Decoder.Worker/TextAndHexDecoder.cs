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

using System.Text;
using CrabCommander.DecoderWorker;

namespace CrabCommander.DecoderWorkerHost;

public static class TextAndHexDecoder
{
    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "using", "namespace", "public", "private", "internal", "protected", "static", "readonly",
        "sealed", "class", "record", "struct", "interface", "enum", "void", "return", "async",
        "await", "var", "const", "if", "else", "for", "foreach", "while", "switch", "case",
        "break", "continue", "try", "catch", "finally", "throw", "new", "true", "false", "null",
        "function", "export", "import", "from", "let", "def", "fn", "pub", "impl", "match",
    };

    public static async Task<(bool IsText, Encoding Encoding, string MimeType)> SniffAsync(
        ReadRangeStream stream,
        string fileName,
        CancellationToken cancellationToken)
    {
        stream.Seek(0, SeekOrigin.Begin);
        var sample = new byte[Math.Min(8192, Math.Max(1, (int)Math.Min(stream.Length, 8192)))];
        var read = await ReadUpToAsync(stream, sample, cancellationToken).ConfigureAwait(false);
        var span = sample.AsSpan(0, read);

        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
        {
            return (true, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), DetectTextMime(fileName));
        }

        if (span.Length >= 2 && span[0] == 0xFF && span[1] == 0xFE)
        {
            return (true, Encoding.Unicode, DetectTextMime(fileName));
        }

        if (span.Length >= 2 && span[0] == 0xFE && span[1] == 0xFF)
        {
            return (true, Encoding.BigEndianUnicode, DetectTextMime(fileName));
        }

        var controlBytes = 0;
        foreach (var b in span)
        {
            if (b == 0)
            {
                return (false, Encoding.UTF8, "application/octet-stream");
            }

            if (b < 0x20 && b is not (0x09 or 0x0A or 0x0D))
            {
                controlBytes++;
            }
        }

        if (span.Length > 0 && controlBytes * 20 > span.Length)
        {
            return (false, Encoding.UTF8, "application/octet-stream");
        }

        try
        {
            var utf8Strict = new UTF8Encoding(false, throwOnInvalidBytes: true);
            utf8Strict.GetString(span);
            return (true, Encoding.UTF8, DetectTextMime(fileName));
        }
        catch (DecoderFallbackException)
        {
            // Retry trimming a potentially split trailing UTF-8 sequence.
            for (var trim = 1; trim <= Math.Min(3, span.Length); trim++)
            {
                try
                {
                    new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(span[..^trim]);
                    return (true, Encoding.UTF8, DetectTextMime(fileName));
                }
                catch (DecoderFallbackException)
                {
                }
            }

            return (false, Encoding.UTF8, "application/octet-stream");
        }
    }

    public static async Task<ReadTextPageReply> ReadPageAsync(
        ReadRangeStream stream,
        string fileName,
        ReadTextPageRequest request,
        CancellationToken cancellationToken)
    {
        var maxBytes = Math.Clamp(request.MaxBytes <= 0 ? 131_072 : request.MaxBytes, 1024, 524_288);
        var maxLines = Math.Clamp(request.MaxLines <= 0 ? 500 : request.MaxLines, 20, 4000);
        var offset = Math.Max(0, request.ByteOffset);

        var (isText, encoding, _) = await SniffAsync(stream, fileName, cancellationToken).ConfigureAwait(false);
        if (!isText)
        {
            stream.Seek(offset, SeekOrigin.Begin);
            var hexLimit = Math.Clamp(maxBytes, 1024, 65_536);
            var raw = new byte[hexLimit];
            var rawRead = await ReadUpToAsync(stream, raw, cancellationToken).ConfigureAwait(false);
            if (rawRead < raw.Length)
            {
                Array.Resize(ref raw, rawRead);
            }

            var nextHexOffset = offset + rawRead;
            return new ReadTextPageReply
            {
                RequestId = request.RequestId,
                EncodingName = "Binary (Hex)",
                IsBinaryFallback = true,
                ByteOffset = offset,
                NextOffset = nextHexOffset,
                HasMore = stream.Length > nextHexOffset,
                RawBytes = Google.Protobuf.ByteString.CopyFrom(raw),
            };
        }

        stream.Seek(offset, SeekOrigin.Begin);
        var buffer = new byte[maxBytes + 4];
        var read = await ReadUpToAsync(stream, buffer, cancellationToken).ConfigureAwait(false);
        var slice = buffer.AsSpan(0, read);

        // Trim incomplete trailing UTF-8 bytes when paging mid-file.
        if (ReferenceEquals(encoding, Encoding.UTF8) || encoding is UTF8Encoding)
        {
            while (slice.Length > 0 && (slice[^1] & 0xC0) == 0x80)
            {
                slice = slice[..^1];
            }
            if (slice.Length > 0 && (slice[^1] & 0x80) != 0 && !IsCompleteUtf8Tail(slice))
            {
                slice = slice[..^1];
            }
        }

        var reply = new ReadTextPageReply
        {
            RequestId = request.RequestId,
            EncodingName = encoding.WebName.ToUpperInvariant(),
            IsBinaryFallback = false,
            ByteOffset = offset,
        };

        var pos = 0;
        var lineNum = 1;
        var consumedBytes = 0;
        while (pos < slice.Length && reply.Lines.Count < maxLines)
        {
            var nl = slice[pos..].IndexOf((byte)'\n');
            ReadOnlySpan<byte> rawLine;
            int step;
            if (nl >= 0)
            {
                rawLine = slice.Slice(pos, nl);
                step = nl + 1;
            }
            else
            {
                // Keep final line if we hit EOF, or stop on previous line if more bytes follow.
                if (offset + slice.Length < stream.Length && reply.Lines.Count > 0)
                {
                    break;
                }

                rawLine = slice[pos..];
                step = rawLine.Length;
            }

            if (rawLine.Length > 0 && rawLine[^1] == (byte)'\r')
            {
                rawLine = rawLine[..^1];
            }

            var lineText = encoding.GetString(rawLine);
            if (lineNum == 1 && offset == 0 && lineText.Length > 0 && lineText[0] == '\uFEFF')
            {
                lineText = lineText[1..];
            }

            var item = new TextLine
            {
                LineNumber = lineNum++,
                Text = lineText,
                ByteStart = offset + pos,
                ByteLength = step,
            };

            if (request.HighlightSyntax)
            {
                TokenizeLine(lineText, item.Spans);
            }

            reply.Lines.Add(item);
            pos += step;
            consumedBytes = pos;
        }

        reply.NextOffset = offset + consumedBytes;
        reply.HasMore = stream.Length > 0
            ? reply.NextOffset < stream.Length
            : read >= maxBytes;
        return reply;
    }

    private static bool IsCompleteUtf8Tail(ReadOnlySpan<byte> span)
    {
        try
        {
            new UTF8Encoding(false, throwOnInvalidBytes: true).GetCharCount(span[Math.Max(0, span.Length - 4)..]);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static void TokenizeLine(string line, Google.Protobuf.Collections.RepeatedField<TextTokenSpan> spans)
    {
        var i = 0;
        while (i < line.Length)
        {
            var ch = line[i];
            if ((ch == '/' && i + 1 < line.Length && line[i + 1] == '/') || ch == '#')
            {
                spans.Add(new TextTokenSpan { StartCol = i, Length = line.Length - i, TokenKind = TokenKind.Comment });
                break;
            }

            if (ch is '"' or '\'')
            {
                var quote = ch;
                var start = i++;
                while (i < line.Length)
                {
                    if (line[i] == '\\' && i + 1 < line.Length)
                    {
                        i += 2;
                        continue;
                    }
                    if (line[i++] == quote)
                    {
                        break;
                    }
                }
                spans.Add(new TextTokenSpan { StartCol = start, Length = i - start, TokenKind = TokenKind.String });
                continue;
            }

            if (char.IsDigit(ch))
            {
                var start = i++;
                while (i < line.Length && (char.IsLetterOrDigit(line[i]) || line[i] is '.' or '_'))
                {
                    i++;
                }
                spans.Add(new TextTokenSpan { StartCol = start, Length = i - start, TokenKind = TokenKind.Number });
                continue;
            }

            if (char.IsLetter(ch) || ch == '_')
            {
                var start = i++;
                while (i < line.Length && (char.IsLetterOrDigit(line[i]) || line[i] == '_'))
                {
                    i++;
                }
                var word = line.Substring(start, i - start);
                if (Keywords.Contains(word))
                {
                    spans.Add(new TextTokenSpan { StartCol = start, Length = word.Length, TokenKind = TokenKind.Keyword });
                }
                continue;
            }

            i++;
        }
    }

    private static async Task<int> ReadUpToAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cancellationToken)
                .ConfigureAwait(false);
            if (n == 0)
            {
                break;
            }
            total += n;
        }
        return total;
    }

    private static string DetectTextMime(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".cs" => "text/x-csharp",
        ".md" => "text/markdown",
        ".json" => "application/json",
        ".xml" or ".axaml" or ".csproj" or ".props" => "application/xml",
        ".yaml" or ".yml" => "application/yaml",
        ".log" => "text/x-log",
        ".proto" => "text/x-protobuf",
        _ => "text/plain",
    };
}
