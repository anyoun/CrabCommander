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
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CrabCommander.Common.Search;

public sealed record ExternalProcessResult(
    int ExitCode,
    string StdOut,
    string StdErr,
    bool TimedOut = false,
    bool StartFailed = false,
    string StartErrorMessage = "");

public sealed record NullDelimitedStreamOutcome(
    int ExitCode,
    string StdErr,
    bool LimitReached,
    bool TimedOut);

public sealed record NullDelimitedStreamItem(
    string? Value,
    NullDelimitedStreamOutcome? FinalOutcome);

/// <summary>
/// Safe external CLI runner abstraction that never uses a shell (<c>UseShellExecute = false</c>,
/// <c>ArgumentList</c> exclusively), bounds stderr, and kills child process trees on cancellation.
/// </summary>
public interface IExternalProcessRunner
{
    Task<ExternalProcessResult> RunCaptureAsync(
        string executable,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);

    IAsyncEnumerable<NullDelimitedStreamItem> StreamNullDelimitedAsync(
        string executable,
        IReadOnlyList<string> arguments,
        int maxItems,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);
}

public sealed class ExternalProcessRunner : IExternalProcessRunner
{
    public const int MaxStdErrBytes = 8 * 1024;
    public const int MaxStdOutCaptureBytes = 256 * 1024;

    public static ExternalProcessRunner Shared { get; } = new();

    public async Task<ExternalProcessResult> RunCaptureAsync(
        string executable,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(arguments);

        using var process = CreateProcess(executable, arguments);
        try
        {
            if (!process.Start())
            {
                return new ExternalProcessResult(-1, string.Empty, string.Empty, StartFailed: true, StartErrorMessage: $"Failed to start '{executable}'.");
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FileNotFoundException or UnauthorizedAccessException or IOException)
        {
            return new ExternalProcessResult(-1, string.Empty, string.Empty, StartFailed: true, StartErrorMessage: ex.Message);
        }

        using var timeoutCts = timeout > TimeSpan.Zero ? new CancellationTokenSource(timeout) : null;
        using var linkedCts = timeoutCts is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        Task<string>? stdoutTask = null;
        Task<string>? stderrTask = null;
        try
        {
            stdoutTask = ReadBoundedUtf8Async(process.StandardOutput.BaseStream, MaxStdOutCaptureBytes, linkedCts.Token);
            stderrTask = ReadBoundedUtf8Async(process.StandardError.BaseStream, MaxStdErrBytes, linkedCts.Token);

            await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            return new ExternalProcessResult(process.ExitCode, stdout, stderr);
        }
        catch (OperationCanceledException) when (timeoutCts is not null && timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            KillProcessTree(process);
            await DrainPipeTaskAsync(stdoutTask).ConfigureAwait(false);
            await DrainPipeTaskAsync(stderrTask).ConfigureAwait(false);
            return new ExternalProcessResult(-1, string.Empty, string.Empty, TimedOut: true);
        }
        catch (OperationCanceledException)
        {
            KillProcessTree(process);
            await DrainPipeTaskAsync(stdoutTask).ConfigureAwait(false);
            await DrainPipeTaskAsync(stderrTask).ConfigureAwait(false);
            throw;
        }
        finally
        {
            if (!process.HasExited)
            {
                KillProcessTree(process);
            }

            await DrainPipeTaskAsync(stdoutTask).ConfigureAwait(false);
            await DrainPipeTaskAsync(stderrTask).ConfigureAwait(false);
        }
    }

    public async IAsyncEnumerable<NullDelimitedStreamItem> StreamNullDelimitedAsync(
        string executable,
        IReadOnlyList<string> arguments,
        int maxItems,
        TimeSpan timeout,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(arguments);
        var effectiveMax = Math.Max(1, maxItems);

        using var process = CreateProcess(executable, arguments);
        string? startError = null;
        try
        {
            if (!process.Start())
            {
                startError = $"Failed to start '{executable}'.";
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FileNotFoundException or UnauthorizedAccessException or IOException)
        {
            startError = ex.Message;
        }

        if (startError is not null)
        {
            yield return new NullDelimitedStreamItem(
                null,
                new NullDelimitedStreamOutcome(-1, startError, LimitReached: false, TimedOut: false));
            yield break;
        }

        using var timeoutCts = timeout > TimeSpan.Zero ? new CancellationTokenSource(timeout) : null;
        using var linkedCts = timeoutCts is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var stderrTask = ReadBoundedUtf8Async(process.StandardError.BaseStream, MaxStdErrBytes, linkedCts.Token);
        var emitted = 0;
        var limitReached = false;
        var timedOut = false;
        var eofReached = false;
        const int MaxTokenBytes = 64 * 1024;

        try
        {
            var stdout = process.StandardOutput.BaseStream;
            var readBuffer = new byte[16 * 1024];
            using var tokenBuffer = new MemoryStream(256);
            var skipUntilNull = false;

            while (true)
            {
                int bytesRead;
                try
                {
                    bytesRead = await stdout.ReadAsync(readBuffer, linkedCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (timeoutCts is not null && timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    timedOut = true;
                    break;
                }

                if (bytesRead == 0)
                {
                    eofReached = true;
                    if (!skipUntilNull && tokenBuffer.Length > 0 && emitted < effectiveMax)
                    {
                        var tail = Encoding.UTF8.GetString(tokenBuffer.GetBuffer(), 0, (int)tokenBuffer.Length);
                        tokenBuffer.SetLength(0);
                        emitted++;
                        yield return new NullDelimitedStreamItem(tail, null);
                    }

                    break;
                }

                var start = 0;
                for (var i = 0; i < bytesRead; i++)
                {
                    if (readBuffer[i] != 0)
                    {
                        continue;
                    }

                    if (skipUntilNull)
                    {
                        skipUntilNull = false;
                        tokenBuffer.SetLength(0);
                        start = i + 1;
                        continue;
                    }

                    var chunkLen = i - start;
                    string item;
                    if (tokenBuffer.Length == 0)
                    {
                        item = Encoding.UTF8.GetString(readBuffer, start, chunkLen);
                    }
                    else
                    {
                        if (chunkLen > 0)
                        {
                            if (tokenBuffer.Length + chunkLen > MaxTokenBytes)
                            {
                                tokenBuffer.SetLength(0);
                                start = i + 1;
                                continue;
                            }

                            tokenBuffer.Write(readBuffer, start, chunkLen);
                        }

                        item = Encoding.UTF8.GetString(tokenBuffer.GetBuffer(), 0, (int)tokenBuffer.Length);
                        tokenBuffer.SetLength(0);
                    }

                    start = i + 1;
                    if (item.Length == 0)
                    {
                        continue;
                    }

                    emitted++;
                    yield return new NullDelimitedStreamItem(item, null);
                    if (emitted >= effectiveMax)
                    {
                        limitReached = true;
                        break;
                    }
                }

                if (limitReached)
                {
                    break;
                }

                if (!skipUntilNull && start < bytesRead)
                {
                    var remaining = bytesRead - start;
                    if (tokenBuffer.Length + remaining <= MaxTokenBytes)
                    {
                        tokenBuffer.Write(readBuffer, start, remaining);
                    }
                    else
                    {
                        tokenBuffer.SetLength(0);
                        skipUntilNull = true;
                    }
                }
            }
        }
        finally
        {
            if (limitReached || timedOut || cancellationToken.IsCancellationRequested || !eofReached)
            {
                KillProcessTree(process);
                await DrainPipeTaskAsync(stderrTask).ConfigureAwait(false);
            }
        }

        string stderr = string.Empty;
        var exitCode = -1;
        if (!limitReached && !timedOut)
        {
            try
            {
                await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
                exitCode = process.ExitCode;
            }
            catch (OperationCanceledException) when (timeoutCts is not null && timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                timedOut = true;
                KillProcessTree(process);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                KillProcessTree(process);
                await DrainPipeTaskAsync(stderrTask).ConfigureAwait(false);
                throw;
            }
        }

        try
        {
            stderr = await stderrTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (limitReached || timedOut)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }

        yield return new NullDelimitedStreamItem(
            null,
            new NullDelimitedStreamOutcome(exitCode, stderr, limitReached, timedOut));
    }

    private static Process CreateProcess(string executable, IReadOnlyList<string> arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            CreateNoWindow = true,
        };
        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        return new Process { StartInfo = psi };
    }

    private static async Task<string> ReadBoundedUtf8Async(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream(Math.Min(4096, maxBytes));
        var buffer = new byte[4096];
        var remaining = maxBytes;

        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (remaining > 0)
            {
                var toCopy = Math.Min(remaining, read);
                ms.Write(buffer, 0, toCopy);
                remaining -= toCopy;
            }
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static async Task DrainPipeTaskAsync(Task<string>? task)
    {
        if (task is null)
        {
            return;
        }

        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static void KillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }
}
