// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Text;

namespace Everything3.Net.Protocol;

/// <summary>
/// Describes a single property column declared in an Everything SDK 3 search response header.
/// </summary>
public readonly record struct IpcPropertyDescriptor(
    Everything3PropertyId PropertyId,
    IpcPropertyRequestFlags Flags,
    Everything3PropertyValueType ValueType);

/// <summary>
/// Little-endian binary codec for the Everything 1.5 named-pipe IPC protocol (SDK 3),
/// verified against <c>voidtools/everything_sdk3</c> commit <c>4b4393519f79249e781cf40d1306d20519330c58</c>.
/// </summary>
public static class IpcWireCodec
{
    private const ulong ByteVlqMax = 0xFF;
    private const ulong WordVlqMax = 0xFFFF;
    private const ulong DwordVlqMax = 0xFFFFFFFF;
    private const int MaxInitialItemCapacity = 4096;

    public static IpcSearchFlags BuildSearchFlags(Everything3SearchState state, bool include64BitFlag = true)
    {
        ArgumentNullException.ThrowIfNull(state);
        var flags = IpcSearchFlags.None;
        if (state.MatchCase) flags |= IpcSearchFlags.MatchCase;
        if (state.MatchWholeWord) flags |= IpcSearchFlags.MatchWholeWord;
        if (state.MatchPath) flags |= IpcSearchFlags.MatchPath;
        if (state.Regex) flags |= IpcSearchFlags.Regex;
        if (state.MatchDiacritics) flags |= IpcSearchFlags.MatchDiacritics;
        if (state.MatchPrefix) flags |= IpcSearchFlags.MatchPrefix;
        if (state.MatchSuffix) flags |= IpcSearchFlags.MatchSuffix;
        if (state.IgnorePunctuation) flags |= IpcSearchFlags.IgnorePunctuation;
        if (state.IgnoreWhitespace) flags |= IpcSearchFlags.IgnoreWhitespace;

        flags |= state.FoldersFirst switch
        {
            Everything3FoldersFirst.Always => IpcSearchFlags.FoldersFirstAlways,
            Everything3FoldersFirst.Never => IpcSearchFlags.FoldersFirstNever,
            Everything3FoldersFirst.Descending => IpcSearchFlags.FoldersFirstDescending,
            _ => IpcSearchFlags.FoldersFirstAscending,
        };

        if (state.RequestTotalSize) flags |= IpcSearchFlags.TotalSize;
        if (state.HideResultOmissions) flags |= IpcSearchFlags.HideResultOmissions;
        if (state.SortMix) flags |= IpcSearchFlags.SortMix;
        if (include64BitFlag) flags |= IpcSearchFlags.Is64Bit;
        if (state.Force) flags |= IpcSearchFlags.Force;
        return flags;
    }

    public static void ApplySearchFlags(Everything3SearchState state, IpcSearchFlags flags)
    {
        ArgumentNullException.ThrowIfNull(state);
        state.MatchCase = (flags & IpcSearchFlags.MatchCase) != 0;
        state.MatchWholeWord = (flags & IpcSearchFlags.MatchWholeWord) != 0;
        state.MatchPath = (flags & IpcSearchFlags.MatchPath) != 0;
        state.Regex = (flags & IpcSearchFlags.Regex) != 0;
        state.MatchDiacritics = (flags & IpcSearchFlags.MatchDiacritics) != 0;
        state.MatchPrefix = (flags & IpcSearchFlags.MatchPrefix) != 0;
        state.MatchSuffix = (flags & IpcSearchFlags.MatchSuffix) != 0;
        state.IgnorePunctuation = (flags & IpcSearchFlags.IgnorePunctuation) != 0;
        state.IgnoreWhitespace = (flags & IpcSearchFlags.IgnoreWhitespace) != 0;

        state.FoldersFirst = (flags & IpcSearchFlags.FoldersFirstMask) switch
        {
            IpcSearchFlags.FoldersFirstAlways => Everything3FoldersFirst.Always,
            IpcSearchFlags.FoldersFirstNever => Everything3FoldersFirst.Never,
            IpcSearchFlags.FoldersFirstDescending => Everything3FoldersFirst.Descending,
            _ => Everything3FoldersFirst.Ascending,
        };

        state.RequestTotalSize = (flags & IpcSearchFlags.TotalSize) != 0;
        state.HideResultOmissions = (flags & IpcSearchFlags.HideResultOmissions) != 0;
        state.SortMix = (flags & IpcSearchFlags.SortMix) != 0;
        state.Force = (flags & IpcSearchFlags.Force) != 0;
    }

    /// <summary>
    /// Computes the effective Everything 1.5 search text sent on the wire, prepending
    /// <c>folder:</c> / <c>file:</c> when <see cref="Everything3SearchState.FoldersOnly"/>
    /// or <see cref="Everything3SearchState.FilesOnly"/> is set.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// Thrown when <see cref="Everything3SearchState.Regex"/> is combined with
    /// <see cref="Everything3SearchState.FoldersOnly"/> or <see cref="Everything3SearchState.FilesOnly"/>.
    /// Set <c>Regex = false</c> and use inline <c>regex:</c> syntax in <c>SearchText</c> instead.
    /// </exception>
    public static string BuildEffectiveSearchText(Everything3SearchState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.Regex && (state.FoldersOnly || state.FilesOnly))
        {
            throw new ArgumentException(
                "Everything3SearchState.Regex cannot be combined with FoldersOnly or FilesOnly because " +
                "Everything's global REGEX search flag treats prepended 'folder:' / 'file:' modifiers as literal regex text. " +
                "Set Regex = false and use inline 'regex:' syntax in SearchText alongside FoldersOnly/FilesOnly (or 'folder:'/'file:') instead.",
                nameof(state));
        }

        var text = state.SearchText ?? string.Empty;
        if (state.FoldersOnly && !StartsWithSearchFunction(text, "folder:"))
        {
            text = string.IsNullOrEmpty(text) ? "folder:" : $"folder: {text}";
        }

        if (state.FilesOnly && !StartsWithSearchFunction(text, "file:"))
        {
            text = string.IsNullOrEmpty(text) ? "file:" : $"file: {text}";
        }

        return text;
    }

    /// <summary>
    /// Encodes a non-negative integer using Everything SDK 3's canonical bijective VLQ format
    /// (<c>_everything3_copy_len_vlq</c> in <c>src/Everything3.c</c>).
    /// </summary>
    public static void WriteVlq(Stream stream, ulong value)
    {
        ArgumentNullException.ThrowIfNull(stream);
        Span<byte> buf = stackalloc byte[15];
        var written = WriteVlq(buf, value);
        stream.Write(buf[..written]);
    }

    public static int WriteVlq(Span<byte> destination, ulong value)
    {
        if (value < ByteVlqMax)
        {
            destination[0] = (byte)value;
            return 1;
        }

        value -= ByteVlqMax;
        destination[0] = 0xFF;

        if (value < WordVlqMax)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(1, 2), (ushort)value);
            return 3;
        }

        value -= WordVlqMax;
        destination[1] = 0xFF;
        destination[2] = 0xFF;

        if (value < DwordVlqMax)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(3, 4), (uint)value);
            return 7;
        }

        value -= DwordVlqMax;
        destination[3] = 0xFF;
        destination[4] = 0xFF;
        destination[5] = 0xFF;
        destination[6] = 0xFF;
        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(7, 8), value);
        return 15;
    }

    public static ulong ReadVlq(ReadOnlySpan<byte> payload, out int bytesRead)
    {
        var reader = new SpanReader(payload);
        var value = reader.ReadVlq();
        bytesRead = reader.Offset;
        return value;
    }

    public static async ValueTask WriteFrameAsync(
        Stream stream,
        uint code,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (payload.Length > IpcProtocolConstants.MaxFramePayloadBytes)
        {
            throw new Everything3Exception(
                Everything3ErrorCode.BadRequest,
                $"IPC frame payload size {payload.Length} exceeds maximum {IpcProtocolConstants.MaxFramePayloadBytes}.");
        }

        var header = new byte[IpcProtocolConstants.FrameHeaderSizeBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), code);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), (uint)payload.Length);

        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        if (!payload.IsEmpty)
        {
            await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        }

        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async ValueTask<(IpcFrameHeader Header, byte[] Payload)> ReadFrameAsync(
        Stream stream,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var headerBytes = new byte[IpcProtocolConstants.FrameHeaderSizeBytes];
        await ReadExactlyOrThrowDisconnectedAsync(stream, headerBytes, cancellationToken).ConfigureAwait(false);

        var code = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.AsSpan(0, 4));
        var payloadSize = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.AsSpan(4, 4));

        if (payloadSize > IpcProtocolConstants.MaxFramePayloadBytes)
        {
            throw new Everything3Exception(
                Everything3ErrorCode.Server,
                $"Received oversized IPC frame payload: {payloadSize} bytes (max {IpcProtocolConstants.MaxFramePayloadBytes}).");
        }

        if (payloadSize == 0)
        {
            return (new IpcFrameHeader(code, 0), Array.Empty<byte>());
        }

        var payload = new byte[payloadSize];
        await ReadExactlyOrThrowDisconnectedAsync(stream, payload, cancellationToken).ConfigureAwait(false);
        return (new IpcFrameHeader(code, payloadSize), payload);
    }

    /// <summary>
    /// Reads a complete IPC response, reassembling consecutive <see cref="IpcResponseCode.OkMoreData"/>
    /// frames until a terminating <see cref="IpcResponseCode.Ok"/> frame arrives.
    /// </summary>
    public static async ValueTask<byte[]> ReadResponsePayloadAsync(
        Stream stream,
        CancellationToken cancellationToken = default)
    {
        MemoryStream? buffer = null;
        var moreDataFrames = 0;
        try
        {
            while (true)
            {
                var (header, payload) = await ReadFrameAsync(stream, cancellationToken).ConfigureAwait(false);
                var responseCode = (IpcResponseCode)header.Code;

                switch (responseCode)
                {
                    case IpcResponseCode.Ok:
                        if (buffer is null)
                        {
                            return payload;
                        }

                        if (payload.Length > 0)
                        {
                            EnsureTotalSizeAllowed(buffer.Length, payload.Length);
                            buffer.Write(payload, 0, payload.Length);
                        }

                        return buffer.ToArray();

                    case IpcResponseCode.OkMoreData:
                        moreDataFrames++;
                        if (moreDataFrames > IpcProtocolConstants.MaxMoreDataFrames)
                        {
                            throw new Everything3Exception(
                                Everything3ErrorCode.Server,
                                $"Multi-frame IPC response exceeded maximum {IpcProtocolConstants.MaxMoreDataFrames} OkMoreData frames.");
                        }

                        buffer ??= new MemoryStream(Math.Max(256, payload.Length * 2));
                        EnsureTotalSizeAllowed(buffer.Length, payload.Length);
                        if (payload.Length > 0)
                        {
                            buffer.Write(payload, 0, payload.Length);
                        }

                        break;

                    default:
                        throw MapResponseError(responseCode, payload);
                }
            }
        }
        finally
        {
            buffer?.Dispose();
        }
    }

    /// <summary>
    /// Encodes an Everything SDK 3 <c>_EVERYTHING3_COMMAND_SEARCH</c> request payload
    /// with 64-bit <c>SIZE_T</c> fields (<see cref="IpcSearchFlags.Is64Bit"/>).
    /// </summary>
    public static byte[] EncodeSearchRequest(Everything3SearchState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        using var ms = new MemoryStream(128);

        var flags = BuildSearchFlags(state, include64BitFlag: true);
        WriteUInt32(ms, (uint)flags);

        var searchBytes = Encoding.UTF8.GetBytes(BuildEffectiveSearchText(state));
        WriteVlq(ms, (ulong)searchBytes.Length);
        ms.Write(searchBytes);

        WriteUInt64(ms, state.ViewportOffset);
        WriteUInt64(ms, state.ViewportCount);

        WriteVlq(ms, (ulong)state.Sorts.Count);
        foreach (var sort in state.Sorts)
        {
            WriteUInt32(ms, (uint)sort.PropertyId);
            WriteUInt32(
                ms,
                (uint)(sort.Direction == Everything3SortDirection.Descending
                    ? IpcSortFlags.Descending
                    : IpcSortFlags.Ascending));
        }

        WriteVlq(ms, (ulong)state.RequestedProperties.Count);
        foreach (var prop in state.RequestedProperties)
        {
            WriteUInt32(ms, (uint)prop);
            WriteUInt32(ms, (uint)IpcPropertyRequestFlags.None);
        }

        return ms.ToArray();
    }

    public static Everything3SearchState DecodeSearchRequest(ReadOnlySpan<byte> payload)
    {
        var reader = new SpanReader(payload);

        var state = new Everything3SearchState();
        var flags = (IpcSearchFlags)reader.ReadUInt32();
        var is64Bit = (flags & IpcSearchFlags.Is64Bit) != 0;
        ApplySearchFlags(state, flags);

        state.SearchText = reader.ReadVlqUtf8String();
        state.ViewportOffset = ClampToUInt32(reader.ReadSizeT(is64Bit));
        state.ViewportCount = ClampToUInt32(reader.ReadSizeT(is64Bit));

        var sortCount = reader.ReadVlq();
        if (sortCount > 64)
        {
            throw new Everything3Exception(Everything3ErrorCode.BadRequest, $"Invalid sort count: {sortCount}.");
        }

        for (ulong i = 0; i < sortCount; i++)
        {
            var propId = (Everything3PropertyId)reader.ReadUInt32();
            var sortFlags = (IpcSortFlags)reader.ReadUInt32();
            state.AddSort(propId, (sortFlags & IpcSortFlags.Descending) == 0);
        }

        var propCount = reader.ReadVlq();
        if (propCount > 256)
        {
            throw new Everything3Exception(Everything3ErrorCode.BadRequest, $"Invalid property request count: {propCount}.");
        }

        for (ulong i = 0; i < propCount; i++)
        {
            var propId = (Everything3PropertyId)reader.ReadUInt32();
            _ = reader.ReadUInt32(); // property request flags
            state.AddPropertyRequest(propId);
        }

        return state;
    }

    /// <summary>
    /// Encodes a search response matching Everything SDK 3's header-level schema format.
    /// Useful for unit tests and in-memory mock servers.
    /// </summary>
    public static byte[] EncodeSearchResponse(
        Everything3ResultList resultList,
        IReadOnlyList<IpcPropertyDescriptor>? propertySchema = null,
        IReadOnlyList<Everything3SortSpec>? sorts = null,
        bool is64Bit = true,
        IpcSearchFlags extraValidFlags = IpcSearchFlags.None)
    {
        ArgumentNullException.ThrowIfNull(resultList);
        using var ms = new MemoryStream(256);

        var validFlags = extraValidFlags;
        if (is64Bit)
        {
            validFlags |= IpcSearchFlags.Is64Bit;
        }
        else
        {
            validFlags &= ~IpcSearchFlags.Is64Bit;
        }

        if (resultList.TotalResultSize.HasValue)
        {
            validFlags |= IpcSearchFlags.TotalSize;
        }

        WriteUInt32(ms, (uint)validFlags);
        WriteSizeT(ms, resultList.TotalFolderCount, is64Bit);
        WriteSizeT(ms, resultList.TotalFileCount, is64Bit);

        if ((validFlags & IpcSearchFlags.TotalSize) != 0)
        {
            WriteUInt64(ms, resultList.TotalResultSize ?? ulong.MaxValue);
        }

        WriteSizeT(ms, resultList.ViewportOffset, is64Bit);
        WriteSizeT(ms, (ulong)resultList.Items.Count, is64Bit);

        var sortList = sorts ?? [];
        WriteVlq(ms, (ulong)sortList.Count);
        foreach (var sort in sortList)
        {
            WriteUInt32(ms, (uint)sort.PropertyId);
            WriteUInt32(
                ms,
                (uint)(sort.Direction == Everything3SortDirection.Descending
                    ? IpcSortFlags.Descending
                    : IpcSortFlags.Ascending));
        }

        var schema = propertySchema ?? InferPropertySchema(resultList.Items);
        WriteVlq(ms, (ulong)schema.Count);
        foreach (var col in schema)
        {
            WriteUInt32(ms, (uint)col.PropertyId);
            WriteUInt32(ms, (uint)col.Flags);
            ms.WriteByte((byte)col.ValueType);
        }

        foreach (var item in resultList.Items)
        {
            ms.WriteByte((byte)(item.IsFolder ? IpcResultItemFlags.Folder : IpcResultItemFlags.None));
            foreach (var col in schema)
            {
                item.Properties.TryGetValue(col.PropertyId, out var rawValue);
                WriteSchemaPropertyValue(ms, col, rawValue, is64Bit);
            }
        }

        return ms.ToArray();
    }

    /// <summary>
    /// Decodes an Everything SDK 3 <c>_EVERYTHING3_COMMAND_SEARCH</c> response payload,
    /// supporting both 64-bit and 32-bit <c>SIZE_T</c> headers and treating <see cref="ulong.MaxValue"/>
    /// as unknown for <c>Size</c> and FILETIME date properties.
    /// </summary>
    public static Everything3ResultList DecodeSearchResponse(ReadOnlySpan<byte> payload)
    {
        var reader = new SpanReader(payload);

        var validFlags = (IpcSearchFlags)reader.ReadUInt32();
        var is64Bit = (validFlags & IpcSearchFlags.Is64Bit) != 0;

        var totalFolders = reader.ReadSizeT(is64Bit);
        var totalFiles = reader.ReadSizeT(is64Bit);

        ulong? totalResultSize = null;
        if ((validFlags & IpcSearchFlags.TotalSize) != 0)
        {
            var rawTotalSize = reader.ReadUInt64();
            totalResultSize = rawTotalSize == ulong.MaxValue ? null : rawTotalSize;
        }

        var viewportOffset = reader.ReadSizeT(is64Bit);
        var viewportCount = reader.ReadSizeT(is64Bit);

        var sortCount = reader.ReadVlq();
        if (sortCount > 64)
        {
            throw new Everything3Exception(Everything3ErrorCode.BadResponse, $"Invalid sort count in search response: {sortCount}.");
        }

        for (ulong i = 0; i < sortCount; i++)
        {
            _ = reader.ReadUInt32(); // property_id
            _ = reader.ReadUInt32(); // sort_flags
        }

        var propertyRequestCount = reader.ReadVlq();
        if (propertyRequestCount > 256)
        {
            throw new Everything3Exception(
                Everything3ErrorCode.BadResponse,
                $"Property request count {propertyRequestCount} exceeds safety cap.");
        }

        var schema = new IpcPropertyDescriptor[(int)propertyRequestCount];
        for (var p = 0; p < schema.Length; p++)
        {
            var propId = (Everything3PropertyId)reader.ReadUInt32();
            var reqFlags = (IpcPropertyRequestFlags)reader.ReadUInt32();
            var valueType = (Everything3PropertyValueType)reader.ReadByte();
            schema[p] = new IpcPropertyDescriptor(propId, reqFlags, valueType);
        }

        if (viewportCount > 100_000)
        {
            throw new Everything3Exception(
                Everything3ErrorCode.Server,
                $"Result item count {viewportCount} exceeds safety cap.");
        }

        var initialCapacity = (int)Math.Min(viewportCount, (ulong)Math.Min(Math.Max(0, reader.RemainingBytes), MaxInitialItemCapacity));
        var items = new List<Everything3ResultItem>(initialCapacity);

        for (ulong i = 0; i < viewportCount; i++)
        {
            var itemFlags = (IpcResultItemFlags)reader.ReadByte();
            var isFolder = (itemFlags & IpcResultItemFlags.Folder) != 0;
            var props = new Dictionary<Everything3PropertyId, object?>(schema.Length);

            foreach (var col in schema)
            {
                var value = ReadSchemaPropertyValue(ref reader, col, is64Bit);
                props[col.PropertyId] = value;
            }

            items.Add(new Everything3ResultItem(isFolder, props));
        }

        return new Everything3ResultList(
            totalFolders,
            totalFiles,
            ClampToUInt32(viewportOffset),
            ClampToUInt32(viewportCount),
            items,
            totalResultSize);
    }

    public static uint DecodeUInt32(ReadOnlySpan<byte> payload)
    {
        if (payload.Length != 4)
        {
            throw new Everything3Exception(Everything3ErrorCode.BadResponse, "Expected 4-byte unsigned integer payload.");
        }

        return BinaryPrimitives.ReadUInt32LittleEndian(payload);
    }

    public static byte[] EncodeUInt32(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        return bytes;
    }

    /// <summary>
    /// Decodes a 4-byte <c>DWORD</c> boolean response (e.g., <c>Everything3_IsDBLoaded</c>).
    /// </summary>
    public static bool DecodeBool(ReadOnlySpan<byte> payload)
    {
        if (payload.Length != 4)
        {
            throw new Everything3Exception(Everything3ErrorCode.BadResponse, "Expected 4-byte DWORD boolean response payload.");
        }

        return BinaryPrimitives.ReadUInt32LittleEndian(payload) != 0;
    }

    /// <summary>
    /// Encodes a boolean as a 4-byte little-endian <c>DWORD</c> matching Everything SDK 3.
    /// </summary>
    public static byte[] EncodeBool(bool value) => EncodeUInt32(value ? 1u : 0u);

    /// <summary>
    /// Encodes a <c>_EVERYTHING3_COMMAND_FIND_PROPERTY_FROM_NAME</c> payload (raw UTF-8, not NUL-terminated).
    /// </summary>
    public static byte[] EncodeFindPropertyRequest(string canonicalName)
    {
        ArgumentNullException.ThrowIfNull(canonicalName);
        return Encoding.UTF8.GetBytes(canonicalName);
    }

    public static DateTime? FileTimeToUtcDateTime(ulong fileTime)
    {
        if (fileTime == 0 || fileTime == ulong.MaxValue || fileTime > long.MaxValue)
        {
            return null;
        }

        return FileTimeToUtcDateTime((long)fileTime);
    }

    public static DateTime? FileTimeToUtcDateTime(long fileTime)
    {
        if (fileTime <= 0)
        {
            return null;
        }

        try
        {
            return DateTime.FromFileTimeUtc(fileTime);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    public static Everything3PropertyValueType GetDefaultValueType(Everything3PropertyId propertyId) =>
        propertyId switch
        {
            Everything3PropertyId.Name => Everything3PropertyValueType.PStringStringReference,
            Everything3PropertyId.Path => Everything3PropertyValueType.PStringFolderReference,
            Everything3PropertyId.Size => Everything3PropertyValueType.UInt64,
            Everything3PropertyId.Extension => Everything3PropertyValueType.PStringStringReference,
            Everything3PropertyId.Type => Everything3PropertyValueType.PStringStringReference,
            Everything3PropertyId.DateModified => Everything3PropertyValueType.UInt64,
            Everything3PropertyId.DateCreated => Everything3PropertyValueType.UInt64,
            Everything3PropertyId.DateAccessed => Everything3PropertyValueType.UInt64,
            Everything3PropertyId.Attributes => Everything3PropertyValueType.Dword,
            Everything3PropertyId.FullPathAndName => Everything3PropertyValueType.PStringFileOrFolderReference,
            _ => Everything3PropertyValueType.PString,
        };

    private static IReadOnlyList<IpcPropertyDescriptor> InferPropertySchema(IReadOnlyList<Everything3ResultItem> items)
    {
        var seen = new HashSet<Everything3PropertyId>();
        var list = new List<IpcPropertyDescriptor>();
        foreach (var item in items)
        {
            foreach (var propId in item.Properties.Keys)
            {
                if (seen.Add(propId))
                {
                    list.Add(new IpcPropertyDescriptor(propId, IpcPropertyRequestFlags.None, GetDefaultValueType(propId)));
                }
            }
        }

        return list;
    }

    private static void WriteSchemaPropertyValue(
        Stream stream,
        IpcPropertyDescriptor col,
        object? rawValue,
        bool is64Bit)
    {
        if ((col.Flags & (IpcPropertyRequestFlags.Format | IpcPropertyRequestFlags.Highlight)) != 0)
        {
            WriteVlqUtf8String(stream, rawValue?.ToString() ?? string.Empty);
            return;
        }

        switch (col.ValueType)
        {
            case Everything3PropertyValueType.Null:
                break;

            case Everything3PropertyValueType.Byte:
            case Everything3PropertyValueType.ByteGetText:
                stream.WriteByte(rawValue is byte b ? b : (byte)0);
                break;

            case Everything3PropertyValueType.Word:
            case Everything3PropertyValueType.WordGetText:
                WriteUInt16(stream, rawValue is ushort us ? us : (ushort)0);
                break;

            case Everything3PropertyValueType.Dword:
            case Everything3PropertyValueType.DwordFixedQ1K:
            case Everything3PropertyValueType.DwordGetText:
                WriteUInt32(stream, rawValue switch
                {
                    null when col.PropertyId == Everything3PropertyId.Attributes => uint.MaxValue,
                    uint u => u,
                    int i when i >= 0 => (uint)i,
                    ulong ul when ul <= uint.MaxValue => (uint)ul,
                    _ => 0u,
                });
                break;

            case Everything3PropertyValueType.UInt64:
                WriteUInt64(stream, rawValue switch
                {
                    null => ulong.MaxValue,
                    ulong ul => ul,
                    long l when l >= 0 => (ulong)l,
                    int i when i >= 0 => (ulong)i,
                    uint ui => ui,
                    DateTime dt => DateTimeToFileTimeUInt64(dt),
                    _ => ulong.MaxValue,
                });
                break;

            case Everything3PropertyValueType.UInt128:
                if (rawValue is byte[] b16 && b16.Length == 16)
                {
                    stream.Write(b16);
                }
                else
                {
                    Span<byte> zeros = stackalloc byte[16];
                    zeros.Clear();
                    stream.Write(zeros);
                }
                break;

            case Everything3PropertyValueType.Dimensions:
                if (rawValue is ValueTuple<uint, uint> dims)
                {
                    WriteUInt32(stream, dims.Item1);
                    WriteUInt32(stream, dims.Item2);
                }
                else
                {
                    WriteUInt64(stream, 0);
                }
                break;

            case Everything3PropertyValueType.PString:
            case Everything3PropertyValueType.PStringMultiString:
            case Everything3PropertyValueType.PStringStringReference:
            case Everything3PropertyValueType.PStringFolderReference:
            case Everything3PropertyValueType.PStringFileOrFolderReference:
                WriteVlqUtf8String(stream, rawValue as string ?? string.Empty);
                break;

            case Everything3PropertyValueType.SizeT:
                WriteSizeT(stream, rawValue switch
                {
                    ulong ul => ul,
                    long l when l >= 0 => (ulong)l,
                    uint ui => ui,
                    int i when i >= 0 => (ulong)i,
                    _ => 0ul,
                }, is64Bit);
                break;

            case Everything3PropertyValueType.Int32FixedQ1K:
            case Everything3PropertyValueType.Int32FixedQ1M:
                WriteInt32(stream, rawValue is int i32 ? i32 : 0);
                break;

            case Everything3PropertyValueType.Blob8:
                if (rawValue is byte[] blob8)
                {
                    var len = Math.Min(blob8.Length, byte.MaxValue);
                    stream.WriteByte((byte)len);
                    stream.Write(blob8, 0, len);
                }
                else
                {
                    stream.WriteByte(0);
                }
                break;

            case Everything3PropertyValueType.Blob16:
                if (rawValue is byte[] blob16)
                {
                    var len = Math.Min(blob16.Length, ushort.MaxValue);
                    WriteUInt16(stream, (ushort)len);
                    stream.Write(blob16, 0, len);
                }
                else
                {
                    WriteUInt16(stream, 0);
                }
                break;

            default:
                throw new Everything3Exception(
                    Everything3ErrorCode.InvalidPropertyValueType,
                    $"Unsupported Everything property value type: {(byte)col.ValueType}.");
        }
    }

    private static object? ReadSchemaPropertyValue(
        ref SpanReader reader,
        IpcPropertyDescriptor col,
        bool is64Bit)
    {
        if ((col.Flags & (IpcPropertyRequestFlags.Format | IpcPropertyRequestFlags.Highlight)) != 0)
        {
            return reader.ReadVlqUtf8String();
        }

        switch (col.ValueType)
        {
            case Everything3PropertyValueType.Null:
                return null;

            case Everything3PropertyValueType.Byte:
            case Everything3PropertyValueType.ByteGetText:
                return reader.ReadByte();

            case Everything3PropertyValueType.Word:
            case Everything3PropertyValueType.WordGetText:
                return reader.ReadUInt16();

            case Everything3PropertyValueType.Dword:
            case Everything3PropertyValueType.DwordFixedQ1K:
            case Everything3PropertyValueType.DwordGetText:
                {
                    var value = reader.ReadUInt32();
                    if (col.PropertyId == Everything3PropertyId.Attributes && value == uint.MaxValue)
                    {
                        return null;
                    }

                    return value;
                }

            case Everything3PropertyValueType.UInt64:
                {
                    var value = reader.ReadUInt64();
                    if (col.PropertyId is Everything3PropertyId.DateModified
                        or Everything3PropertyId.DateCreated
                        or Everything3PropertyId.DateAccessed)
                    {
                        return FileTimeToUtcDateTime(value);
                    }

                    if (col.PropertyId == Everything3PropertyId.Size && value == ulong.MaxValue)
                    {
                        return null;
                    }

                    return value;
                }

            case Everything3PropertyValueType.UInt128:
                return reader.ReadBytes(16);

            case Everything3PropertyValueType.Dimensions:
                {
                    var width = reader.ReadUInt32();
                    var height = reader.ReadUInt32();
                    return (width, height);
                }

            case Everything3PropertyValueType.PString:
            case Everything3PropertyValueType.PStringMultiString:
            case Everything3PropertyValueType.PStringStringReference:
            case Everything3PropertyValueType.PStringFolderReference:
            case Everything3PropertyValueType.PStringFileOrFolderReference:
                return reader.ReadVlqUtf8String();

            case Everything3PropertyValueType.SizeT:
                return reader.ReadSizeT(is64Bit);

            case Everything3PropertyValueType.Int32FixedQ1K:
            case Everything3PropertyValueType.Int32FixedQ1M:
                return reader.ReadInt32();

            case Everything3PropertyValueType.Blob8:
                {
                    var len = reader.ReadByte();
                    return len == 0 ? Array.Empty<byte>() : reader.ReadBytes(len);
                }

            case Everything3PropertyValueType.Blob16:
                {
                    var len = reader.ReadUInt16();
                    return len == 0 ? Array.Empty<byte>() : reader.ReadBytes(len);
                }

            case Everything3PropertyValueType.PropVariant:
                throw new Everything3Exception(
                    Everything3ErrorCode.InvalidPropertyValueType,
                    $"PROPVARIANT property decoding is not supported for property {col.PropertyId}.");

            default:
                throw new Everything3Exception(
                    Everything3ErrorCode.InvalidPropertyValueType,
                    $"Unknown Everything property value type: {(byte)col.ValueType}.");
        }
    }

    private static ulong DateTimeToFileTimeUInt64(DateTime dt)
    {
        var utc = dt.Kind == DateTimeKind.Utc ? dt : dt.ToUniversalTime();
        var minFileTimeUtc = new DateTime(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        if (utc < minFileTimeUtc)
        {
            return ulong.MaxValue;
        }

        return (ulong)utc.ToFileTimeUtc();
    }

    private static bool StartsWithSearchFunction(string text, string functionPrefix)
    {
        var trimmed = text.AsSpan().TrimStart();
        return trimmed.StartsWith(functionPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private static uint ClampToUInt32(ulong value) =>
        value > uint.MaxValue ? uint.MaxValue : (uint)value;

    private static void WriteUInt16(Stream stream, ushort value)
    {
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(buf, value);
        stream.Write(buf);
    }

    private static void WriteUInt32(Stream stream, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
        stream.Write(buf);
    }

    private static void WriteInt32(Stream stream, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        stream.Write(buf);
    }

    private static void WriteUInt64(Stream stream, ulong value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(buf, value);
        stream.Write(buf);
    }

    private static void WriteSizeT(Stream stream, ulong value, bool is64Bit)
    {
        if (is64Bit)
        {
            WriteUInt64(stream, value);
        }
        else
        {
            WriteUInt32(stream, ClampToUInt32(value));
        }
    }

    private static void WriteVlqUtf8String(Stream stream, string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            stream.WriteByte(0);
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(value);
        WriteVlq(stream, (ulong)bytes.Length);
        stream.Write(bytes);
    }

    private ref struct SpanReader(ReadOnlySpan<byte> buffer)
    {
        private readonly ReadOnlySpan<byte> _buffer = buffer;
        private int _offset;

        public readonly int Offset => _offset;

        public readonly int RemainingBytes => _buffer.Length - _offset;

        public byte ReadByte()
        {
            EnsureAvailable(1);
            return _buffer[_offset++];
        }

        public ushort ReadUInt16()
        {
            EnsureAvailable(2);
            var value = BinaryPrimitives.ReadUInt16LittleEndian(_buffer.Slice(_offset, 2));
            _offset += 2;
            return value;
        }

        public uint ReadUInt32()
        {
            EnsureAvailable(4);
            var value = BinaryPrimitives.ReadUInt32LittleEndian(_buffer.Slice(_offset, 4));
            _offset += 4;
            return value;
        }

        public int ReadInt32()
        {
            EnsureAvailable(4);
            var value = BinaryPrimitives.ReadInt32LittleEndian(_buffer.Slice(_offset, 4));
            _offset += 4;
            return value;
        }

        public ulong ReadUInt64()
        {
            EnsureAvailable(8);
            var value = BinaryPrimitives.ReadUInt64LittleEndian(_buffer.Slice(_offset, 8));
            _offset += 8;
            return value;
        }

        public ulong ReadSizeT(bool is64Bit) => is64Bit ? ReadUInt64() : ReadUInt32();

        public byte[] ReadBytes(int count)
        {
            EnsureAvailable(count);
            var slice = _buffer.Slice(_offset, count).ToArray();
            _offset += count;
            return slice;
        }

        public ulong ReadVlq()
        {
            ulong start = 0;

            var b = ReadByte();
            if (b < ByteVlqMax)
            {
                return b;
            }

            start += ByteVlqMax;
            var w = ReadUInt16();
            if (w < WordVlqMax)
            {
                return start + w;
            }

            start += WordVlqMax;
            var d = ReadUInt32();
            if (d < DwordVlqMax)
            {
                return start + d;
            }

            start += DwordVlqMax;
            var q = ReadUInt64();
            if (q > ulong.MaxValue - start)
            {
                throw new Everything3Exception(Everything3ErrorCode.BadResponse, "VLQ value overflows 64-bit integer.");
            }

            return start + q;
        }

        public string ReadVlqUtf8String()
        {
            var byteCount = ReadVlq();
            if (byteCount > IpcProtocolConstants.MaxFramePayloadBytes)
            {
                throw new Everything3Exception(
                    Everything3ErrorCode.BadResponse,
                    $"String length {byteCount} exceeds maximum frame size.");
            }

            if (byteCount == 0)
            {
                return string.Empty;
            }

            var length = (int)byteCount;
            if (length > RemainingBytes)
            {
                throw new Everything3Exception(
                    Everything3ErrorCode.Disconnected,
                    "Unexpected end of IPC stream while reading string.");
            }

            var result = Encoding.UTF8.GetString(_buffer.Slice(_offset, length));
            _offset += length;
            return result;
        }

        private readonly void EnsureAvailable(int count)
        {
            if (count < 0 || count > RemainingBytes)
            {
                throw new Everything3Exception(Everything3ErrorCode.Disconnected, "Unexpected end of IPC payload.");
            }
        }
    }

    private static async ValueTask ReadExactlyOrThrowDisconnectedAsync(
        Stream stream,
        byte[] buffer,
        CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new Everything3Exception(
                    Everything3ErrorCode.Disconnected,
                    "Everything IPC connection closed unexpectedly.");
            }

            offset += read;
        }
    }

    private static void EnsureTotalSizeAllowed(long current, int incoming)
    {
        if (current + incoming > IpcProtocolConstants.MaxFramePayloadBytes)
        {
            throw new Everything3Exception(
                Everything3ErrorCode.Server,
                $"Multi-frame IPC response exceeded maximum {IpcProtocolConstants.MaxFramePayloadBytes} bytes.");
        }
    }

    private static Everything3Exception MapResponseError(IpcResponseCode code, byte[] payload)
    {
        var message = payload.Length > 0 ? Encoding.UTF8.GetString(payload) : string.Empty;
        var errorCode = code switch
        {
            IpcResponseCode.BadRequest => Everything3ErrorCode.BadRequest,
            IpcResponseCode.Cancelled => Everything3ErrorCode.Cancelled,
            IpcResponseCode.NotFound => Everything3ErrorCode.PropertyNotFound,
            IpcResponseCode.OutOfMemory => Everything3ErrorCode.Server,
            IpcResponseCode.InvalidCommand => Everything3ErrorCode.InvalidCommand,
            _ => Everything3ErrorCode.BadResponse,
        };

        return new Everything3Exception(
            errorCode,
            string.IsNullOrEmpty(message) ? $"Everything IPC returned error response '{code}' ({(uint)code})." : message)
        {
            IsStreamAlignedServerError = true,
        };
    }
}
