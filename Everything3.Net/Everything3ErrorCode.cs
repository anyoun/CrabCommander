// SPDX-License-Identifier: MIT

namespace Everything3.Net;

/// <summary>
/// Error codes matching the Everything SDK 3 specification.
/// </summary>
public enum Everything3ErrorCode : uint
{
    Ok = 0,
    OutOfMemory = 0xE0000001,
    IpcPipeNotFound = 0xE0000002,
    Disconnected = 0xE0000003,
    InvalidParameter = 0xE0000004,
    BadRequest = 0xE0000005,
    Cancelled = 0xE0000006,
    PropertyNotFound = 0xE0000007,
    Server = 0xE0000008,
    InvalidCommand = 0xE0000009,
    BadResponse = 0xE000000A,
    InsufficientBuffer = 0xE000000B,
    Shutdown = 0xE000000C,
    InvalidPropertyValueType = 0xE000000D,
}

/// <summary>
/// Exception thrown when an Everything 1.5 IPC operation fails.
/// </summary>
public sealed class Everything3Exception : Exception
{
    public Everything3Exception(Everything3ErrorCode errorCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
    }

    public Everything3ErrorCode ErrorCode { get; }

    /// <summary>
    /// True when the exception came from a complete, stream-aligned error frame sent by the server
    /// (so the transport framing remains synchronized and reusable).
    /// </summary>
    internal bool IsStreamAlignedServerError { get; init; }
}
