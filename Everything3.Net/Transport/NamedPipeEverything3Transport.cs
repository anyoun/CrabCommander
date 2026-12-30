// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;

namespace Everything3.Net.Transport;

/// <summary>
/// Managed Windows Named Pipe transport for Everything 1.5 IPC.
/// </summary>
public sealed class NamedPipeEverything3Transport : IEverything3Transport
{
    public const string DefaultPipeBaseName = "Everything IPC";
    private const int ErrorPipeBusyHResult = unchecked((int)0x800700E7);

    private readonly string? _instanceName;
    private readonly int? _sessionId;
    private NamedPipeClientStream? _pipe;
    private string _endpointDescription;

    public NamedPipeEverything3Transport(string? instanceName = null, int? sessionId = null)
    {
        _instanceName = ValidateInstanceName(instanceName);
        _sessionId = sessionId;
        _endpointDescription = $@"\\.\PIPE\{ResolvePipeName(_instanceName, _sessionId)}";
    }

    public Stream Stream => _pipe ?? throw new Everything3Exception(
        Everything3ErrorCode.Disconnected,
        "Named pipe transport is not connected.");

    public bool IsConnected => _pipe is { IsConnected: true };

    public string EndpointDescription => _endpointDescription;

    /// <summary>
    /// Validates and trims an optional Everything instance name, rejecting path separators,
    /// traversal sequences, NUL bytes, and control characters.
    /// </summary>
    public static string? ValidateInstanceName(string? instanceName)
    {
        if (string.IsNullOrWhiteSpace(instanceName))
        {
            return null;
        }

        var trimmed = instanceName.Trim();
        if (trimmed.Contains('\\', StringComparison.Ordinal)
            || trimmed.Contains('/', StringComparison.Ordinal)
            || trimmed.Contains("..", StringComparison.Ordinal)
            || trimmed.Contains('\0', StringComparison.Ordinal)
            || trimmed.Any(char.IsControl))
        {
            throw new ArgumentException(
                $"Invalid Everything instance name '{instanceName}'. Instance names must not contain path separators, '..', or control characters.",
                nameof(instanceName));
        }

        return trimmed;
    }

    /// <summary>
    /// Resolves the canonical Everything 1.5 named-pipe name (without the <c>\\.\PIPE\</c> prefix),
    /// URL-escaping <c>%</c> and <c>:</c> to match <c>_everything3_cat_escaped_instance_name_no_null_terminate</c>.
    /// </summary>
    public static string ResolvePipeName(string? instanceName, int? sessionId = null)
    {
        var trimmed = ValidateInstanceName(instanceName);
        var escaped = trimmed is null ? null : EscapeInstanceName(trimmed);
        if (sessionId.HasValue && sessionId.Value >= 0)
        {
            return escaped is null
                ? $"{DefaultPipeBaseName} Session {sessionId.Value}"
                : $"{DefaultPipeBaseName} Session {sessionId.Value} ({escaped})";
        }

        return escaped is null
            ? DefaultPipeBaseName
            : $"{DefaultPipeBaseName} ({escaped})";
    }

    private static string EscapeInstanceName(string instanceName)
    {
        if (!instanceName.Contains('%', StringComparison.Ordinal) && !instanceName.Contains(':', StringComparison.Ordinal))
        {
            return instanceName;
        }

        var sb = new System.Text.StringBuilder(instanceName.Length + 4);
        foreach (var ch in instanceName)
        {
            switch (ch)
            {
                case '%':
                    sb.Append("%25");
                    break;
                case ':':
                    sb.Append("%3A");
                    break;
                default:
                    sb.Append(ch);
                    break;
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Returns the ordered candidate pipe names to try for an instance name, checking the
    /// session-qualified pipe first when a session ID is known and then the base pipe name.
    /// </summary>
    public static IReadOnlyList<string> GetCandidatePipeNames(string? instanceName, int? sessionId = null)
    {
        var validated = ValidateInstanceName(instanceName);
        var candidates = new List<string>(2);
        var effectiveSessionId = sessionId ?? TryGetCurrentSessionId();
        if (effectiveSessionId.HasValue && effectiveSessionId.Value >= 0)
        {
            candidates.Add(ResolvePipeName(validated, effectiveSessionId.Value));
        }

        var unversioned = ResolvePipeName(validated, sessionId: null);
        if (!candidates.Contains(unversioned, StringComparer.OrdinalIgnoreCase))
        {
            candidates.Add(unversioned);
        }

        return candidates;
    }

    public async ValueTask ConnectAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new Everything3Exception(
                Everything3ErrorCode.IpcPipeNotFound,
                "Everything 1.5 named-pipe IPC is only available on Windows.");
        }

        var candidates = GetCandidatePipeNames(_instanceName, _sessionId);
        _pipe = await ConnectCandidatesAsync(
            candidates,
            _instanceName,
            timeout,
            static async (pipeName, attemptBudgetMs, attemptToken) =>
            {
                var pipe = new NamedPipeClientStream(
                    serverName: ".",
                    pipeName: pipeName,
                    direction: PipeDirection.InOut,
                    options: PipeOptions.Asynchronous,
                    impersonationLevel: TokenImpersonationLevel.Identification);
                var transferred = false;
                try
                {
                    await pipe.ConnectAsync(attemptBudgetMs, attemptToken).ConfigureAwait(false);
                    transferred = true;
                    return pipe;
                }
                finally
                {
                    if (!transferred)
                    {
                        await pipe.DisposeAsync().ConfigureAwait(false);
                    }
                }
            },
            pipeName => _endpointDescription = $@"\\.\PIPE\{pipeName}",
            cancellationToken).ConfigureAwait(false);
    }

    internal static async ValueTask<TStream> ConnectCandidatesAsync<TStream>(
        IReadOnlyList<string> candidates,
        string? instanceName,
        TimeSpan timeout,
        Func<string, int, CancellationToken, ValueTask<TStream>> connectAttempt,
        Action<string>? onCandidateAttempt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(connectAttempt);

        var effectiveTimeout = timeout <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(500) : timeout;
        var deadline = Stopwatch.GetTimestamp() + (long)(effectiveTimeout.TotalSeconds * Stopwatch.Frequency);
        Exception? lastError = null;
        UnauthorizedAccessException? accessDenied = null;

        for (var i = 0; i < candidates.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Stopwatch.GetTimestamp() >= deadline)
            {
                break;
            }

            var pipeName = candidates[i];
            onCandidateAttempt?.Invoke(pipeName);

            while (true)
            {
                var remainingTicks = deadline - Stopwatch.GetTimestamp();
                if (remainingTicks <= 0)
                {
                    break;
                }

                var remainingMs = (int)Math.Clamp(remainingTicks * 1000.0 / Stopwatch.Frequency, 1, int.MaxValue);
                var remainingCandidates = candidates.Count - i;
                var attemptBudgetMs = remainingCandidates > 1
                    ? Math.Max(1, remainingMs / remainingCandidates)
                    : remainingMs;

                try
                {
                    using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    attemptCts.CancelAfter(attemptBudgetMs);

                    return await connectAttempt(pipeName, attemptBudgetMs, attemptCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    lastError = new TimeoutException($"Timed out connecting to pipe '{pipeName}'.", ex);
                    break;
                }
                catch (IOException ex) when (ex.HResult == ErrorPipeBusyHResult && Stopwatch.GetTimestamp() < deadline)
                {
                    lastError = ex;
                    await Task.Delay(15, cancellationToken).ConfigureAwait(false);
                }
                catch (UnauthorizedAccessException ex)
                {
                    accessDenied ??= ex;
                    lastError = ex;
                    break;
                }
                catch (Exception ex) when (ex is TimeoutException or FileNotFoundException or IOException)
                {
                    lastError = ex;
                    break;
                }
            }
        }

        if (accessDenied is not null)
        {
            throw new Everything3Exception(
                Everything3ErrorCode.IpcPipeNotFound,
                $"Access denied connecting to Everything 1.5 named pipe for instance '{instanceName ?? "(default)"}' (tried {string.Join(", ", candidates)}). Check administrator/elevation parity between Everything and CrabCommander.",
                accessDenied);
        }

        throw new Everything3Exception(
            Everything3ErrorCode.IpcPipeNotFound,
            $"Everything 1.5 named pipe not found for instance '{instanceName ?? "(default)"}' (tried {string.Join(", ", candidates)}).",
            lastError);
    }

    public async ValueTask DisposeAsync()
    {
        var pipe = Interlocked.Exchange(ref _pipe, null);
        if (pipe is not null)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static int? TryGetCurrentSessionId()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            using var proc = Process.GetCurrentProcess();
            return proc.SessionId;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// Default factory producing <see cref="NamedPipeEverything3Transport"/> instances.
/// </summary>
public sealed class NamedPipeEverything3TransportFactory : IEverything3TransportFactory
{
    public static NamedPipeEverything3TransportFactory Shared { get; } = new();

    public IEverything3Transport Create(string? instanceName = null) =>
        new NamedPipeEverything3Transport(instanceName);
}
