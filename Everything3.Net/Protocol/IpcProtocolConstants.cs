// SPDX-License-Identifier: MIT

namespace Everything3.Net.Protocol;

/// <summary>
/// Centralized Everything SDK 3 named-pipe binary protocol constants, verified against
/// <c>voidtools/everything_sdk3</c> commit <c>4b4393519f79249e781cf40d1306d20519330c58</c>.
/// </summary>
public static class IpcProtocolConstants
{
    public const int FrameHeaderSizeBytes = 8;
    public const int MaxFramePayloadBytes = 64 * 1024 * 1024;
    public const int MaxMoreDataFrames = 4096;
    public const int ExpectedIpcPipeVersion = 1;
    public const uint InvalidPropertyId = uint.MaxValue;
}

/// <summary>
/// Command codes sent by the client inside an <see cref="IpcFrameHeader"/>.
/// Matches <c>_EVERYTHING3_COMMAND_*</c> in <c>src/Everything3.c</c>.
/// </summary>
public enum IpcCommandCode : uint
{
    GetIpcPipeVersion = 0,
    GetMajorVersion = 1,
    GetMinorVersion = 2,
    GetRevision = 3,
    GetBuildNumber = 4,
    GetTargetMachine = 5,
    FindPropertyFromName = 6,
    Search = 7,
    IsDbLoaded = 8,
    GetResults = 22,
    Sort = 23,
}

/// <summary>
/// Response status codes returned by the Everything server inside an <see cref="IpcFrameHeader"/>.
/// Matches <c>_EVERYTHING3_RESPONSE_*</c> in <c>src/Everything3.c</c>.
/// </summary>
public enum IpcResponseCode : uint
{
    OkMoreData = 100,
    Ok = 200,
    BadRequest = 400,
    Cancelled = 401,
    NotFound = 404,
    OutOfMemory = 500,
    InvalidCommand = 501,
}

/// <summary>
/// Bitmask flags serialized into a search request frame and returned as <c>valid_flags</c>.
/// Matches <c>_EVERYTHING3_SEARCH_FLAG_*</c> in <c>src/Everything3.c</c>.
/// </summary>
[Flags]
public enum IpcSearchFlags : uint
{
    None = 0,
    MatchCase = 0x00000001,
    MatchWholeWord = 0x00000002,
    MatchPath = 0x00000004,
    Regex = 0x00000008,
    MatchDiacritics = 0x00000010,
    MatchPrefix = 0x00000020,
    MatchSuffix = 0x00000040,
    IgnorePunctuation = 0x00000080,
    IgnoreWhitespace = 0x00000100,
    FoldersFirstAscending = 0x00000000,
    FoldersFirstAlways = 0x00000200,
    FoldersFirstNever = 0x00000400,
    FoldersFirstDescending = 0x00000600,
    FoldersFirstMask = 0x00000600,
    TotalSize = 0x00000800,
    HideResultOmissions = 0x00001000,
    SortMix = 0x00002000,
    Is64Bit = 0x00004000,
    Force = 0x00008000,
}

/// <summary>
/// Sort entry flags serialized as a 32-bit <c>DWORD</c> after <c>property_id</c>.
/// Matches <c>_EVERYTHING3_SEARCH_SORT_FLAG_*</c> in <c>src/Everything3.c</c>.
/// </summary>
[Flags]
public enum IpcSortFlags : uint
{
    Ascending = 0,
    Descending = 0x00000001,
}

/// <summary>
/// Property request flags serialized as a 32-bit <c>DWORD</c> after <c>property_id</c>.
/// Matches <c>_EVERYTHING3_SEARCH_PROPERTY_REQUEST_FLAG_*</c> in <c>src/Everything3.c</c>.
/// </summary>
[Flags]
public enum IpcPropertyRequestFlags : uint
{
    None = 0,
    Format = 0x00000001,
    Highlight = 0x00000002,
}

/// <summary>
/// Per-item flags byte preceding each item in a search response.
/// Matches <c>_EVERYTHING3_RESULT_LIST_ITEM_FLAG_*</c> in <c>src/Everything3.c</c>.
/// </summary>
[Flags]
public enum IpcResultItemFlags : byte
{
    None = 0,
    Folder = 0x01,
    Root = 0x02,
}

/// <summary>
/// Fixed 8-byte little-endian frame header preceding every IPC request and response message.
/// </summary>
public readonly record struct IpcFrameHeader(uint Code, uint PayloadSize);
