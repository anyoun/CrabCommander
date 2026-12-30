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

using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Threading.Channels;
using CrabCommander.Common.Security;
using CrabCommander.Common.Server;
using Grpc.Core;
using Grpc.Net.Client;
using DomainSearch = CrabCommander.Common.Search;

namespace CrabCommander.Common.gRpc;

public sealed class FileGrpcClient : IDisposable, IFileProvider
{
    private readonly static ILogger Logger = LoggerFactory.CreateLogger();

    public static FileGrpcClient CreateLocalClient(
        EphemeralCertificateSet certificates,
        IServerOutput? serverOutput = null)
    {
        return new FileGrpcClient(
            ChannelHelper.CreateLocalChannel(certificates),
            $"the local server on '{ChannelHelper.UDS_PATH}'",
            serverOutput);
    }

    public static FileGrpcClient CreateRemoteClient(
        Uri address,
        EphemeralCertificateSet certificates,
        IServerOutput? serverOutput = null)
    {
        return new FileGrpcClient(
            ChannelHelper.CreateRemoteChannel(address, certificates),
            address.ToString(),
            serverOutput);
    }

    private readonly FileProviderService.FileProviderServiceClient _client;
    private readonly GrpcChannel _channel;

    /// <summary>
    /// What the server printed on its way up, when the caller has it. Reading it here is the whole
    /// reason for keeping it: a failed connect that only points at a log file tells the user where
    /// to look, not what happened.
    /// </summary>
    private readonly IServerOutput? _serverOutput;

    /// <summary>
    /// How long <see cref="Connect()"/> waits for a server before giving up; generous, because
    /// starting a server takes seconds and failing early would report a working server as broken.
    /// </summary>
    public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Which server this client talks to, in words the user can act on. The message a failed
    /// connect throws names it: "the server did not answer" is useless without knowing which one.
    /// </summary>
    public string Target { get; }
    public FileGrpcClient(GrpcChannel channel, string target = "the server", IServerOutput? serverOutput = null)
    {
        _channel = channel;
        Target = target;
        _serverOutput = serverOutput;
        _client = new FileProviderService.FileProviderServiceClient(_channel);
    }

    public Task Connect() => Connect(DefaultConnectTimeout, CancellationToken.None);

    public Task Connect(CancellationToken cancellationToken) => Connect(DefaultConnectTimeout, cancellationToken);

    public Task Connect(TimeSpan timeout) => Connect(timeout, CancellationToken.None);

    /// <summary>Negotiated TLS protocol reported by the server on heartbeat (e.g., <c>Tls13</c>).</summary>
    public string? NegotiatedTlsProtocol { get; private set; }

    /// <summary>Negotiated TLS cipher suite reported by the server on heartbeat (e.g., <c>TLS_AES_256_GCM_SHA384</c>).</summary>
    public string? NegotiatedTlsCipherSuite { get; private set; }

    /// <summary>Raised when a heartbeat reports updated negotiated TLS protocol or cipher details.</summary>
    public event EventHandler? NegotiatedTlsUpdated;

    /// <summary>
    /// Sends a single liveness heartbeat with a bounded per-RPC deadline.
    /// </summary>
    public async Task SendHeartbeatAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var deadline = DateTime.UtcNow + timeout;
        using var call = _client.HeartbeatAsync(
            new HeartbeatRequest(),
            deadline: deadline,
            cancellationToken: cancellationToken);
        await call.ResponseAsync.ConfigureAwait(false);
        await CaptureTlsHeadersAsync(call).ConfigureAwait(false);
    }

    private async Task CaptureTlsHeadersAsync(AsyncUnaryCall<HeartbeatRespose> call)
    {
        try
        {
            var headers = await call.ResponseHeadersAsync.ConfigureAwait(false);
            var protocol = headers.GetValue(ChannelHelper.TlsProtocolHeader);
            var cipher = headers.GetValue(ChannelHelper.TlsCipherSuiteHeader);
            var changed = false;

            if (!string.IsNullOrWhiteSpace(protocol) && !string.Equals(NegotiatedTlsProtocol, protocol, StringComparison.Ordinal))
            {
                NegotiatedTlsProtocol = protocol;
                changed = true;
            }
            if (!string.IsNullOrWhiteSpace(cipher) && !string.Equals(NegotiatedTlsCipherSuite, cipher, StringComparison.Ordinal))
            {
                NegotiatedTlsCipherSuite = cipher;
                changed = true;
            }

            if (changed)
            {
                NegotiatedTlsUpdated?.Invoke(this, EventArgs.Empty);
            }
        }
        catch
        {
        }
    }

    private static readonly int[] RetryDelaysMs = [10, 15, 25, 50, 100];

    /// <summary>
    /// Waits for the server to answer, and reports the failure when it never does. The budget is a
    /// parameter so a test can wait in milliseconds instead of the seconds a real launch gets.
    /// </summary>
    public async Task Connect(TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Calling "Connect" on the GrpcChannel is not required for the client to work and
        // throws an exception if done. So we manually wait for it to be ready like this.
        Logger.Info($"Connecting and waiting for {Target} to be ready...");

        Exception? lastError = null;
        var deadline = DateTime.UtcNow + timeout;

        using var serverStoppedCts = new CancellationTokenSource();
        var serverStopped = _serverOutput as IServerStopped;
        void OnServerStopped(object? sender, EventArgs args)
        {
            try
            {
                serverStoppedCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        if (serverStopped is not null)
        {
            serverStopped.Stopped += OnServerStopped;
        }

        try
        {
            if (_serverOutput is IServerReadiness readiness)
            {
                if (readiness.HasStopped)
                {
                    lastError = serverStopped?.ExitFailure
                        ?? new InvalidOperationException("The server process exited before becoming ready.");
                    throw BuildStartupFailure(timeout, lastError, serverStoppedEarly: true);
                }

                var waitRemaining = deadline - DateTime.UtcNow;
                if (waitRemaining > TimeSpan.Zero && !serverStoppedCts.IsCancellationRequested)
                {
                    using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, serverStoppedCts.Token);
                    waitCts.CancelAfter(waitRemaining);
                    try
                    {
                        await readiness.WaitForReadyAsync(waitCts.Token);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();

                if (readiness.HasStopped || serverStoppedCts.IsCancellationRequested)
                {
                    lastError = serverStopped?.ExitFailure
                        ?? new InvalidOperationException("The server process exited before becoming ready.");
                    throw BuildStartupFailure(timeout, lastError, serverStoppedEarly: true);
                }
            }

            var attempt = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    using var call = _client.HeartbeatAsync(new HeartbeatRequest(), cancellationToken: cancellationToken);
                    await call.ResponseAsync.ConfigureAwait(false);
                    await CaptureTlsHeadersAsync(call).ConfigureAwait(false);
                    Logger.Info($"{Target} is ready.");
                    return;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled && cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException(cancellationToken);
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    Logger.Debug($"Not ready yet: {ex.Message}");

                    if (IsFatalConnectError(ex))
                    {
                        throw BuildStartupFailure(timeout, lastError, fatalError: true);
                    }
                }

                if ((_serverOutput is IServerReadiness { HasStopped: true }) || serverStoppedCts.IsCancellationRequested)
                {
                    lastError = serverStopped?.ExitFailure ?? lastError;
                    throw BuildStartupFailure(timeout, lastError, serverStoppedEarly: true);
                }

                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                    break;

                var delayMs = RetryDelaysMs[Math.Min(attempt++, RetryDelaysMs.Length - 1)];
                var delay = TimeSpan.FromMilliseconds(delayMs);
                if (delay > remaining)
                    delay = remaining;

                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, serverStoppedCts.Token);
                try
                {
                    await Task.Delay(delay, delayCts.Token);
                }
                catch (OperationCanceledException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    lastError = serverStopped?.ExitFailure ?? lastError;
                    throw BuildStartupFailure(timeout, lastError, serverStoppedEarly: true);
                }
            }

            throw BuildStartupFailure(timeout, lastError);
        }
        finally
        {
            if (serverStopped is not null)
            {
                serverStopped.Stopped -= OnServerStopped;
            }
        }
    }

    internal static bool IsFatalConnectError(Exception? error)
    {
        if (error is null)
            return false;

        var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<Exception>();
        pending.Push(error);

        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (!visited.Add(current))
                continue;

            if (current is AuthenticationException)
                return true;

            if (current is RpcException rpc)
            {
                if (rpc.StatusCode is StatusCode.Unauthenticated or StatusCode.PermissionDenied)
                    return true;

                if (rpc.Status.DebugException is not null)
                    pending.Push(rpc.Status.DebugException);
            }

            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    pending.Push(inner);
                }
            }

            if (current.InnerException is not null)
            {
                pending.Push(current.InnerException);
            }
        }

        return false;
    }

    private StartupException BuildStartupFailure(
        TimeSpan timeout,
        Exception? lastError,
        bool serverStoppedEarly = false,
        bool fatalError = false)
    {
        // Running out of time here is fatal, not something to shrug off: without a server there is
        // nothing to list, and carrying on is what used to leave an empty window on screen.
        var headline = serverStoppedEarly
            ? $"{Target} stopped before it could answer."
            : fatalError
                ? $"{Target} rejected the connection."
                : $"{Target} did not answer within {timeout.TotalSeconds:0.#} seconds, so the server never started.";

        var message =
            headline
            + $"{Environment.NewLine}{Environment.NewLine}The last error was:{Environment.NewLine}{Summarize(lastError)}"
            + QuotedServerOutput()
            + $"{Environment.NewLine}{Environment.NewLine}Its full output is in the log:"
            + $"{Environment.NewLine}{LoggerFactory.LogFilePath}";
        return new StartupException(message, lastError);
    }

    /// <summary>
    /// What the server printed before it died, quoted into the failure. Empty when nobody handed us
    /// its output, so the message stays exactly as it was in that case.
    /// </summary>
    private string QuotedServerOutput()
    {
        var output = _serverOutput?.GetRecentOutput();
        if (string.IsNullOrWhiteSpace(output))
            return string.Empty;

        return $"{Environment.NewLine}{Environment.NewLine}What the server itself printed:{Environment.NewLine}{output.TrimEnd()}";
    }

    /// <summary>
    /// One line of a gRPC failure for a message a user reads: the whole message carries the debug
    /// exception as well, which buries the part that says what went wrong.
    /// </summary>
    private const int MaxErrorSummary = 400;

    private static string Summarize(Exception? error)
    {
        var text = error?.Message.ReplaceLineEndings(" ").Trim() ?? "(no error was reported)";
        return text.Length > MaxErrorSummary ? text[..MaxErrorSummary] + "..." : text;
    }

    /// <summary>
    /// Lists a directory. A status that means the other end refused or could not find the path is
    /// mapped the same way a failed transfer is, so it reads as a sentence instead of as a raw
    /// status. Anything else - a dropped link, a deadline - is left as the status it is, because
    /// that is what the retry policy has to see.
    /// </summary>
    public async Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath)
        => (await GetDirectoryListing(fullPath)).Entries;

    public Task<DirectoryListing> GetDirectoryListing(string fullPath)
        => GetDirectoryListing(fullPath, CancellationToken.None);

    public async Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await GetDirectoryListingStreamAsync(fullPath, cancellationToken).ConfigureAwait(false);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (RpcException ex) when (IsPathRefusal(ex.StatusCode))
        {
            throw MapFailure(ex, $"Cannot read '{fullPath}'");
        }
    }

    private async Task<DirectoryListing> GetDirectoryListingStreamAsync(
        string fullPath,
        CancellationToken cancellationToken)
    {
        using var call = _client.GetFilesStream(
            new GetFilesRequest { FullPath = fullPath },
            cancellationToken: cancellationToken);

        var resolvedPath = fullPath;
        string? parentPath = null;
        var sawFirstChunk = false;
        var entries = new List<FileOrDirectory>();

        while (await call.ResponseStream.MoveNext(cancellationToken).ConfigureAwait(false))
        {
            var chunk = call.ResponseStream.Current;
            if (!sawFirstChunk)
            {
                sawFirstChunk = true;
                resolvedPath = chunk.HasFullPath && !string.IsNullOrEmpty(chunk.FullPath)
                    ? chunk.FullPath
                    : fullPath;
                // When the server populates FullPath, treat its ParentPath (or absence of it at root)
                // as authoritative.
                parentPath = chunk.HasFullPath
                    ? (chunk.HasParentPath && !string.IsNullOrEmpty(chunk.ParentPath) ? chunk.ParentPath : null)
                    : (chunk.HasParentPath && !string.IsNullOrEmpty(chunk.ParentPath)
                        ? chunk.ParentPath
                        : FileSystemPath.GetParentDirectory(resolvedPath));
            }

            if (chunk.Files.Count > 0)
            {
                if (entries.Capacity < entries.Count + chunk.Files.Count)
                {
                    entries.EnsureCapacity(entries.Count + chunk.Files.Count);
                }

                foreach (var entry in chunk.Files)
                {
                    if (string.IsNullOrEmpty(entry.FullPath) && !string.IsNullOrEmpty(entry.Name))
                    {
                        entry.FullPath = FileSystemPath.Combine(resolvedPath, entry.Name);
                    }

                    entries.Add(entry);
                }
            }
        }

        if (!sawFirstChunk)
        {
            parentPath = FileSystemPath.GetParentDirectory(resolvedPath);
        }

        return new DirectoryListing(resolvedPath, parentPath, entries);
    }

    /// <summary>
    /// Runs the batch on the server and reports each progress message to the caller as it
    /// arrives. Cancelling the token cancels the call, which the server sees as the caller
    /// hanging up, and comes back here as a normal cancelled result rather than an error.
    /// </summary>
    public async Task<TransferResult> TransferFiles(
        TransferRequest request,
        IProgress<TransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var message = new TransferFilesRequest
        {
            TargetDirectory = request.TargetDirectory,
            Move = request.Kind == TransferKind.Move,
            Collision = request.Collision switch
            {
                TransferCollisionPolicy.Overwrite => TransferCollision.Overwrite,
                TransferCollisionPolicy.Rename => TransferCollision.Rename,
                _ => TransferCollision.Skip,
            },
            FollowSymlinks = request.FollowSymlinks,
        };
        if (!string.IsNullOrWhiteSpace(request.RelativeRootDirectory))
        {
            message.RelativeRootDirectory = request.RelativeRootDirectory;
        }
        message.SourceFullPaths.AddRange(request.SourcePaths);

        var last = new TransferProgress();

        // The summary fields only the final message carries. They are kept here rather than on
        // TransferProgress because progress is what the caller shows while it runs; these are the
        // outcome, and the outcome is what the caller reports when it stops.
        var skipped = 0;
        var directoriesTransferred = 0;
        var cancelled = false;
        IReadOnlyList<string> skippedPaths = Array.Empty<string>();
        IReadOnlyList<TransferFailure> failures = Array.Empty<TransferFailure>();

        try
        {
            using var call = _client.TransferFiles(message, cancellationToken: cancellationToken);
            await foreach (var update in call.ResponseStream.ReadAllAsync(cancellationToken))
            {
                last = new TransferProgress
                {
                    CurrentPath = update.CurrentPath ?? string.Empty,
                    FilesDone = update.FilesDone,
                    FilesTotal = update.FilesTotal,
                    BytesDone = update.BytesDone,
                    BytesTotal = update.BytesTotal,
                    Completed = update.Completed,
                };

                // The server sends the summary on the last message, so the last one seen is the
                // outcome; an intermediate message leaves these empty and changes nothing.
                skipped = update.Skipped;
                directoriesTransferred = update.DirectoriesTransferred;
                cancelled = update.Cancelled;
                skippedPaths = update.SkippedPaths;
                failures = update.Failures
                    .Select(f => new TransferFailure(f.Source ?? string.Empty, f.Destination ?? string.Empty, f.Message ?? string.Empty))
                    .ToList();

                progress?.Report(last);
            }
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is (OperationCanceledException or RpcException))
        {
            // The caller cancelled: a normal end, not a failure.
            return new TransferResult
            {
                Cancelled = true,
                FilesTransferred = last.FilesDone,
                DirectoriesTransferred = directoriesTransferred,
                FilesTotal = last.FilesTotal,
                BytesTransferred = last.BytesDone,
                Skipped = skipped,
                SkippedPaths = skippedPaths,
                Failures = failures,
            };
        }
        catch (RpcException ex)
        {
            throw MapFailure(ex, request);
        }

        return new TransferResult
        {
            Cancelled = cancelled,
            FilesTransferred = last.FilesDone,
            DirectoriesTransferred = directoriesTransferred,
            FilesTotal = last.FilesTotal,
            BytesTransferred = last.BytesDone,
            Skipped = skipped,
            SkippedPaths = skippedPaths,
            Failures = failures,
        };
    }

    private static Exception MapFailure(RpcException ex, TransferRequest request)
    {
        var verb = request.Kind == TransferKind.Move ? "move" : "copy";
        return MapFailure(ex, $"Cannot {verb} to '{request.TargetDirectory}'");
    }

    /// <summary>
    /// Turns a raw status into the kind of exception a caller can react to: a missing path is a
    /// FileNotFoundException, a refused one is an IOException. Anything unmapped stays an IOException
    /// so the message is still shown rather than swallowed.
    /// </summary>
    private static Exception MapFailure(RpcException ex, string what)
    {
        var message = $"{what}: {ex.Status.Detail}";
        return ex.StatusCode switch
        {
            StatusCode.NotFound => new FileNotFoundException(message, ex),
            StatusCode.AlreadyExists => new PathAlreadyExistsException(message, ex),
            StatusCode.PermissionDenied => new UnauthorizedAccessException(message, ex),
            StatusCode.InvalidArgument => new ArgumentException(message, ex),
            StatusCode.FailedPrecondition => new InvalidOperationException(message, ex),
            _ => new IOException(message, ex),
        };
    }

    /// <summary>
    /// Whether a status says the other end refused or could not find the path - the case the mapping
    /// exists for. A status that says the link dropped is deliberately not one of them.
    /// </summary>
    private static bool IsPathRefusal(StatusCode status) =>
        status is StatusCode.NotFound
            or StatusCode.AlreadyExists
            or StatusCode.InvalidArgument
            or StatusCode.FailedPrecondition
            or StatusCode.PermissionDenied;

    public Task<string> GetDefaultPath() => GetDefaultPath(CancellationToken.None);

    public async Task<string> GetDefaultPath(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var defaultPathAsync = _client.GetDefaultPathAsync(
                new GetDefaultPathRequest(),
                deadline: DateTime.UtcNow.AddSeconds(10),
                cancellationToken: cancellationToken);
            Logger.Debug("Sending GetDefaultPath request...");
            var response = await defaultPathAsync.ResponseAsync;
            Logger.Debug("Got GetDefaultPath response.");
            return response.DefaultPath;
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (RpcException ex) when (IsPathRefusal(ex.StatusCode))
        {
            throw MapFailure(ex, "Cannot read the server's default directory");
        }
    }
    
    public string GetDefaultPathSync()
    {
        Logger.Debug("Sending sync GetDefaultPath request...");
        var response = _client.GetDefaultPath(new GetDefaultPathRequest(), deadline: DateTime.UtcNow.AddSeconds(10));
        Logger.Debug("Got sync GetDefaultPath response.");
        return response.DefaultPath;
    }

    public async Task<string> GetHomePath(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var homePathAsync = _client.GetHomePathAsync(
                new GetHomePathRequest(),
                deadline: DateTime.UtcNow.AddSeconds(10),
                cancellationToken: cancellationToken);
            Logger.Debug("Sending GetHomePath request...");
            var response = await homePathAsync.ResponseAsync;
            Logger.Debug("Got GetHomePath response.");
            return response.HomePath;
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Unimplemented)
        {
            return await GetDefaultPath(cancellationToken);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (RpcException ex) when (IsPathRefusal(ex.StatusCode))
        {
            throw MapFailure(ex, "Cannot read the server's home directory");
        }
    }

    public Task<IReadOnlyList<DriveVolume>> GetDrives() => GetDrives(CancellationToken.None);

    public async Task<IReadOnlyList<DriveVolume>> GetDrives(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var response = await _client.GetDrivesAsync(
                new GetDrivesRequest(),
                deadline: DateTime.UtcNow.AddSeconds(10),
                cancellationToken: cancellationToken);
            return response.Drives
                .Select(d => new DriveVolume(
                    d.Name,
                    d.RootPath,
                    d.Label,
                    d.DriveType,
                    d.HasTotalBytes ? d.TotalBytes : null,
                    d.HasFreeBytes ? d.FreeBytes : null,
                    d.IsReady,
                    d.FileSystem ?? string.Empty))
                .ToList();
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Unimplemented)
        {
            return [];
        }
    }

    public async Task<VolumeSpaceInfo?> GetVolumeSpace(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(path) || FileSystemPath.IsComputerRoot(path))
        {
            return null;
        }

        try
        {
            var response = await _client.GetVolumeSpaceAsync(
                new GetVolumeSpaceRequest { Path = path },
                deadline: DateTime.UtcNow.AddSeconds(10),
                cancellationToken: cancellationToken);
            if (!response.HasAvailable ||
                !response.Available ||
                !response.HasTotalBytes ||
                !response.HasFreeBytes ||
                response.TotalBytes <= 0 ||
                response.FreeBytes < 0)
            {
                return null;
            }

            var rootPath = response.HasRootPath ? response.RootPath : string.Empty;
            return new VolumeSpaceInfo(rootPath, response.TotalBytes, Math.Min(response.FreeBytes, response.TotalBytes));
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (RpcException ex) when (ex.StatusCode is StatusCode.Unimplemented or StatusCode.NotFound or StatusCode.PermissionDenied or StatusCode.InvalidArgument)
        {
            return null;
        }
    }

    public async Task<FileRangeResult> ReadFileRange(
        string fullPath,
        long offset,
        int length,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await _client.ReadFileRangeAsync(
                new ReadFileRangeRequest
                {
                    FullPath = fullPath,
                    Offset = offset,
                    Length = length,
                },
                deadline: DateTime.UtcNow.AddSeconds(15),
                cancellationToken: cancellationToken);
            return new FileRangeResult(
                response.Data.ToByteArray(),
                response.TotalSize,
                response.Eof,
                response.HasMtimeUtcTicks ? response.MtimeUtcTicks : 0);
        }
        catch (RpcException ex) when (IsPathRefusal(ex.StatusCode))
        {
            throw MapFailure(ex, $"Cannot read '{fullPath}'");
        }
    }

    public async Task<ServerThumbnailResult> GenerateThumbnail(
        string fullPath,
        int bucketSize,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await _client.GenerateThumbnailAsync(
                new FileThumbnailRequest
                {
                    FullPath = fullPath,
                    BucketSize = bucketSize,
                },
                deadline: DateTime.UtcNow.AddSeconds(20),
                cancellationToken: cancellationToken);

            var error = response.HasErrorMessage && !string.IsNullOrEmpty(response.ErrorMessage)
                ? response.ErrorMessage
                : null;

            if (!response.Supported || response.WebpBytes.IsEmpty)
            {
                return new ServerThumbnailResult(
                    ServerThumbnailStatus.Unsupported,
                    0,
                    0,
                    [],
                    response.FileSize,
                    response.MtimeUtcTicks,
                    error);
            }

            return new ServerThumbnailResult(
                ServerThumbnailStatus.Ok,
                response.Width,
                response.Height,
                response.WebpBytes.ToByteArray(),
                response.FileSize,
                response.MtimeUtcTicks,
                error);
        }
        catch (RpcException ex) when (ex.StatusCode is StatusCode.Unimplemented or StatusCode.FailedPrecondition)
        {
            return new ServerThumbnailResult(
                ServerThumbnailStatus.Unavailable,
                0,
                0,
                [],
                0,
                0,
                ex.Status.Detail);
        }
        catch (RpcException ex) when (IsPathRefusal(ex.StatusCode) || ex.StatusCode == StatusCode.InvalidArgument)
        {
            return new ServerThumbnailResult(
                ServerThumbnailStatus.Failed,
                0,
                0,
                [],
                0,
                0,
                ex.Status.Detail);
        }
    }

    public async Task<string> CreateDirectory(
        string parentPath,
        string name,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await _client.CreateDirectoryAsync(
                new CreateDirectoryRequest
                {
                    ParentPath = parentPath,
                    Name = name,
                },
                deadline: DateTime.UtcNow.AddSeconds(15),
                cancellationToken: cancellationToken);
            return response.FullPath;
        }
        catch (RpcException ex) when (IsPathRefusal(ex.StatusCode) || ex.StatusCode is StatusCode.Aborted or StatusCode.ResourceExhausted)
        {
            throw MapFailure(ex, $"Cannot create folder '{name}' in '{parentPath}'");
        }
    }

    public async Task<string> Rename(
        string sourceFullPath,
        string newName,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await _client.RenameAsync(
                new RenameRequest
                {
                    SourceFullPath = sourceFullPath,
                    NewName = newName,
                },
                deadline: DateTime.UtcNow.AddSeconds(15),
                cancellationToken: cancellationToken);
            return response.FullPath;
        }
        catch (RpcException ex) when (IsPathRefusal(ex.StatusCode) || ex.StatusCode is StatusCode.Aborted or StatusCode.ResourceExhausted)
        {
            throw MapFailure(ex, $"Cannot rename '{sourceFullPath}'");
        }
    }

    public async Task<TreeSizeSummary> CalculateSize(
        IReadOnlyList<string> fullPaths,
        IProgress<TreeSizeSummary>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var message = new CalculateSizeRequest();
        message.FullPaths.AddRange(fullPaths);

        var last = new TreeSizeSummary(0, 0, 0, Completed: false);
        try
        {
            using var call = _client.CalculateSize(message, cancellationToken: cancellationToken);
            await foreach (var update in call.ResponseStream.ReadAllAsync(cancellationToken))
            {
                last = new TreeSizeSummary(
                    update.FilesCount,
                    update.DirectoriesCount,
                    update.TotalBytes,
                    update.Completed,
                    update.InaccessibleCount);
                progress?.Report(last);
            }
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is (OperationCanceledException or RpcException))
        {
            return last with { Completed = false };
        }
        catch (RpcException ex) when (IsPathRefusal(ex.StatusCode) || ex.StatusCode is StatusCode.Aborted)
        {
            throw MapFailure(ex, "Cannot calculate size");
        }

        return last;
    }

    public async Task<DeleteResult> DeleteFiles(
        DeleteRequest request,
        IProgress<DeleteProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var message = new DeleteFilesRequest
        {
            UseTrash = request.UseTrash,
        };
        message.FullPaths.AddRange(request.FullPaths);

        var last = new DeleteProgress();
        var filesDeleted = 0;
        var directoriesDeleted = 0;
        var bytesDeleted = 0L;
        var itemsTotal = 0;
        var cancelled = false;
        var usedTrash = request.UseTrash;
        IReadOnlyList<DeleteFailure> failures = Array.Empty<DeleteFailure>();
        IReadOnlyList<string> deletedRoots = Array.Empty<string>();

        try
        {
            using var call = _client.DeleteFiles(message, cancellationToken: cancellationToken);
            await foreach (var update in call.ResponseStream.ReadAllAsync(cancellationToken))
            {
                last = new DeleteProgress
                {
                    CurrentPath = update.HasCurrentPath ? update.CurrentPath : string.Empty,
                    ItemsDone = update.HasItemsDone ? update.ItemsDone : last.ItemsDone,
                    ItemsTotal = update.HasItemsTotal ? update.ItemsTotal : last.ItemsTotal,
                    Completed = update.HasCompleted && update.Completed,
                };

                if (update.HasCompleted && update.Completed)
                {
                    filesDeleted = update.HasFilesDeleted ? update.FilesDeleted : 0;
                    directoriesDeleted = update.HasDirectoriesDeleted ? update.DirectoriesDeleted : 0;
                    bytesDeleted = update.HasBytesDeleted ? update.BytesDeleted : 0L;
                    itemsTotal = update.HasItemsTotal ? update.ItemsTotal : last.ItemsTotal;
                    cancelled = update.HasCancelled && update.Cancelled;
                    usedTrash = update.HasUsedTrash ? update.UsedTrash : request.UseTrash;
                    failures = update.Failures
                        .Select(f => new DeleteFailure(f.HasPath ? f.Path : string.Empty, f.HasMessage ? f.Message : string.Empty))
                        .ToList();
                    deletedRoots = update.DeletedRootPaths.ToList();
                }

                progress?.Report(last);
            }
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is (OperationCanceledException or RpcException))
        {
            return new DeleteResult
            {
                Cancelled = true,
                FilesDeleted = filesDeleted,
                DirectoriesDeleted = directoriesDeleted,
                BytesDeleted = bytesDeleted,
                ItemsTotal = last.ItemsTotal,
                UsedTrash = request.UseTrash,
                Failures = failures,
                DeletedRootPaths = deletedRoots,
            };
        }
        catch (RpcException ex) when (IsPathRefusal(ex.StatusCode) || ex.StatusCode is StatusCode.Aborted or StatusCode.ResourceExhausted)
        {
            throw MapFailure(ex, "Cannot delete selected items");
        }

        return new DeleteResult
        {
            Cancelled = cancelled,
            FilesDeleted = filesDeleted,
            DirectoriesDeleted = directoriesDeleted,
            BytesDeleted = bytesDeleted,
            ItemsTotal = itemsTotal > 0 ? itemsTotal : last.ItemsTotal,
            UsedTrash = usedTrash,
            Failures = failures,
            DeletedRootPaths = deletedRoots,
        };
    }

    public Task<DomainSearch.SearchCapabilities> GetSearchCapabilities(CancellationToken cancellationToken = default)
        => GetSearchCapabilities(new DomainSearch.SearchProbeOptions(), cancellationToken);

    public async Task<DomainSearch.SearchCapabilities> GetSearchCapabilities(
        DomainSearch.SearchProbeOptions options,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new DomainSearch.SearchProbeOptions();
        try
        {
            var response = await _client.GetSearchCapabilitiesAsync(
                new GetSearchCapabilitiesRequest
                {
                    ForceRefresh = options.ForceRefresh,
                    CustomPlocatePath = options.CustomPlocatePath ?? string.Empty,
                    CustomEverythingInstance = options.CustomEverythingInstance ?? string.Empty,
                },
                deadline: DateTime.UtcNow.AddSeconds(10),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return FromProtoCapabilities(response);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Unimplemented)
        {
            return DomainSearch.SearchCapabilities.InternalOnlyDefault;
        }
        catch (RpcException ex) when (IsPathRefusal(ex.StatusCode) || ex.StatusCode == StatusCode.Aborted)
        {
            throw MapFailure(ex, "Cannot query search capabilities");
        }
    }

    public async IAsyncEnumerable<DomainSearch.SearchFilesBatch> SearchFiles(
        DomainSearch.SearchFilesQuery query,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();

        var request = ToProtoSearchFilesRequest(query);
        AsyncServerStreamingCall<SearchFilesChunk> call;
        try
        {
            call = _client.SearchFiles(request, cancellationToken: cancellationToken);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (RpcException ex) when (IsPathRefusal(ex.StatusCode) || ex.StatusCode == StatusCode.Aborted)
        {
            throw MapFailure(ex, "Cannot search files");
        }

        using (call)
        {
            var stream = call.ResponseStream;
            while (true)
            {
                SearchFilesChunk? chunk = null;
                bool hasNext;
                try
                {
                    hasNext = await stream.MoveNext(cancellationToken).ConfigureAwait(false);
                    if (hasNext)
                    {
                        chunk = stream.Current;
                    }
                }
                catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled && cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (RpcException ex) when (IsPathRefusal(ex.StatusCode) || ex.StatusCode == StatusCode.Aborted)
                {
                    throw MapFailure(ex, "Cannot search files");
                }

                if (!hasNext)
                {
                    yield break;
                }

                if (chunk is not null)
                {
                    yield return FromProtoSearchFilesChunk(chunk);
                }
            }
        }
    }

    public async IAsyncEnumerable<DomainSearch.SearchContentBatch> SearchContent(
        DomainSearch.SearchContentQuery query,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();

        var request = ToProtoSearchContentRequest(query);
        AsyncServerStreamingCall<SearchContentChunk> call;
        try
        {
            call = _client.SearchContent(request, cancellationToken: cancellationToken);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (RpcException ex) when (IsPathRefusal(ex.StatusCode) || ex.StatusCode == StatusCode.Aborted)
        {
            throw MapFailure(ex, "Cannot search file contents");
        }

        using (call)
        {
            var stream = call.ResponseStream;
            while (true)
            {
                SearchContentChunk? chunk = null;
                bool hasNext;
                try
                {
                    hasNext = await stream.MoveNext(cancellationToken).ConfigureAwait(false);
                    if (hasNext)
                    {
                        chunk = stream.Current;
                    }
                }
                catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled && cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (RpcException ex) when (IsPathRefusal(ex.StatusCode) || ex.StatusCode == StatusCode.Aborted)
                {
                    throw MapFailure(ex, "Cannot search file contents");
                }

                if (!hasNext)
                {
                    yield break;
                }

                if (chunk is not null)
                {
                    yield return FromProtoSearchContentChunk(chunk);
                }
            }
        }
    }

    private static DomainSearch.SearchCapabilities FromProtoCapabilities(SearchCapabilitiesReply reply)
        => new(
            HostOs: reply.HostOs ?? string.Empty,
            IndexedSearch: FromProtoToolStatus(reply.IndexedSearch),
            FullTextSearch: FromProtoToolStatus(reply.FullTextSearch));

    private static DomainSearch.SearchToolStatus FromProtoToolStatus(SearchToolStatus? status)
        => status is null
            ? new DomainSearch.SearchToolStatus(string.Empty, string.Empty, string.Empty, false, string.Empty, string.Empty)
            : new DomainSearch.SearchToolStatus(
                ToolName: status.ToolName ?? string.Empty,
                ResolvedPath: status.ResolvedPath ?? string.Empty,
                Version: status.Version ?? string.Empty,
                IsAvailable: status.IsAvailable,
                StatusCode: status.StatusCode ?? string.Empty,
                DiagnosticMessage: status.DiagnosticMessage ?? string.Empty);

    private static SearchFilesRequest ToProtoSearchFilesRequest(DomainSearch.SearchFilesQuery query)
    {
        var request = new SearchFilesRequest
        {
            ActiveDirectoryHint = query.ActiveDirectoryHint ?? string.Empty,
            Query = query.Query ?? string.Empty,
            MatchMode = query.MatchMode switch
            {
                DomainSearch.PatternMatchMode.Substring => PatternMatchModeProto.PatternSubstring,
                DomainSearch.PatternMatchMode.Regex => PatternMatchModeProto.PatternRegex,
                DomainSearch.PatternMatchMode.Fuzzy => PatternMatchModeProto.PatternFuzzy,
                _ => PatternMatchModeProto.PatternGlob,
            },
            CaseSensitivity = ToProtoCaseSensitivity(query.CaseSensitivity),
            BackendMode = query.BackendMode switch
            {
                DomainSearch.SearchBackendMode.ExternalOnly => SearchBackendModeProto.SearchBackendExternalOnly,
                DomainSearch.SearchBackendMode.InternalOnly => SearchBackendModeProto.SearchBackendInternalOnly,
                _ => SearchBackendModeProto.SearchBackendAuto,
            },
            Recursive = query.Recursive,
            MaxDepth = query.MaxDepth,
            FoldersOnly = query.FoldersOnly,
            IncludeHidden = query.IncludeHidden,
            RespectIgnoreFiles = query.RespectIgnoreFiles,
            FollowSymlinks = query.FollowSymlinks,
            TypeFilter = query.TypeFilter ?? string.Empty,
            ExcludeTypeFilter = query.ExcludeTypeFilter ?? string.Empty,
            MaxResults = query.MaxResults,
            TimeoutMs = query.TimeoutMs,
            CustomToolPath = query.CustomToolPath ?? string.Empty,
            CustomEverythingInstance = query.CustomEverythingInstance ?? string.Empty,
        };

        request.RootPaths.AddRange(query.RootPaths);
        request.IncludeGlobs.AddRange(query.IncludeGlobs);
        request.IncludePathPrefixes.AddRange(query.IncludePathPrefixes);
        request.ExcludeGlobs.AddRange(query.ExcludeGlobs);
        request.ExcludeNameGlobs.AddRange(query.ExcludeNameGlobs);
        foreach (var group in query.NameTermGroups)
        {
            var protoGroup = new NameTermGroupProto();
            protoGroup.Patterns.AddRange(group);
            request.NameTermGroups.Add(protoGroup);
        }

        if (query.MinSizeBytes.HasValue)
        {
            request.MinSizeBytes = query.MinSizeBytes.Value;
        }
        if (query.MaxSizeBytes.HasValue)
        {
            request.MaxSizeBytes = query.MaxSizeBytes.Value;
        }
        if (query.MinModifiedUtcTicks.HasValue)
        {
            request.MinModifiedUtcTicks = query.MinModifiedUtcTicks.Value;
        }
        if (query.MaxModifiedUtcTicks.HasValue)
        {
            request.MaxModifiedUtcTicks = query.MaxModifiedUtcTicks.Value;
        }

        return request;
    }

    private static SearchContentRequest ToProtoSearchContentRequest(DomainSearch.SearchContentQuery query)
    {
        var request = new SearchContentRequest
        {
            Query = query.Query ?? string.Empty,
            IsRegex = query.IsRegex,
            CaseSensitivity = ToProtoCaseSensitivity(query.CaseSensitivity),
            WholeWord = query.WholeWord,
            Recursive = query.Recursive,
            MaxDepth = query.MaxDepth,
            IncludeHidden = query.IncludeHidden,
            RespectIgnoreFiles = query.RespectIgnoreFiles,
            FollowSymlinks = query.FollowSymlinks,
            IncludeBinary = query.IncludeBinary,
            ContextLines = query.ContextLines,
            MaxFileSizeBytes = query.MaxFileSizeBytes,
            TypeFilter = query.TypeFilter ?? string.Empty,
            ExcludeTypeFilter = query.ExcludeTypeFilter ?? string.Empty,
            MaxMatchesPerFile = query.MaxMatchesPerFile,
            MaxTotalMatches = query.MaxTotalMatches,
            MaxFiles = query.MaxFiles,
            TimeoutMs = query.TimeoutMs,
        };

        request.RootPaths.AddRange(query.RootPaths);
        request.IncludeGlobs.AddRange(query.IncludeGlobs);
        request.IncludePathPrefixes.AddRange(query.IncludePathPrefixes);
        request.ExcludeGlobs.AddRange(query.ExcludeGlobs);
        request.ExcludeNameGlobs.AddRange(query.ExcludeNameGlobs);
        foreach (var group in query.NameTermGroups)
        {
            var protoGroup = new NameTermGroupProto();
            protoGroup.Patterns.AddRange(group);
            request.NameTermGroups.Add(protoGroup);
        }

        if (query.MinSizeBytes.HasValue)
        {
            request.MinSizeBytes = query.MinSizeBytes.Value;
        }
        if (query.MaxSizeBytes.HasValue)
        {
            request.MaxSizeBytes = query.MaxSizeBytes.Value;
        }
        if (query.MinModifiedUtcTicks.HasValue)
        {
            request.MinModifiedUtcTicks = query.MinModifiedUtcTicks.Value;
        }
        if (query.MaxModifiedUtcTicks.HasValue)
        {
            request.MaxModifiedUtcTicks = query.MaxModifiedUtcTicks.Value;
        }

        return request;
    }

    private static CaseSensitivityProto ToProtoCaseSensitivity(DomainSearch.CaseSensitivityMode mode) => mode switch
    {
        DomainSearch.CaseSensitivityMode.Insensitive => CaseSensitivityProto.CaseInsensitive,
        DomainSearch.CaseSensitivityMode.Sensitive => CaseSensitivityProto.CaseSensitive,
        _ => CaseSensitivityProto.CaseSmart,
    };

    private static DomainSearch.SearchFilesBatch FromProtoSearchFilesChunk(SearchFilesChunk chunk)
    {
        var hits = new List<DomainSearch.SearchFileHit>(chunk.Hits.Count);
        foreach (var hit in chunk.Hits)
        {
            hits.Add(new DomainSearch.SearchFileHit(
                Entry: hit.Entry ?? new FileOrDirectory(),
                RankScore: hit.RankScore,
                MatchedIndices: hit.MatchedIndices.ToArray()));
        }

        return new DomainSearch.SearchFilesBatch(
            Hits: hits,
            Progress: FromProtoProgressStats(chunk.Progress),
            IsFinal: chunk.IsFinal);
    }

    private static DomainSearch.SearchContentBatch FromProtoSearchContentChunk(SearchContentChunk chunk)
    {
        var files = new List<DomainSearch.SearchContentFileResult>(chunk.Files.Count);
        foreach (var protoFile in chunk.Files)
        {
            var lines = new List<DomainSearch.ContentLineMatch>(protoFile.Lines.Count);
            foreach (var protoLine in protoFile.Lines)
            {
                var subs = new List<DomainSearch.SubmatchSpan>(protoLine.Submatches.Count);
                foreach (var protoSub in protoLine.Submatches)
                {
                    subs.Add(new DomainSearch.SubmatchSpan(protoSub.CharStart, protoSub.CharLength));
                }

                lines.Add(new DomainSearch.ContentLineMatch(
                    LineNumber: protoLine.LineNumber,
                    AbsoluteByteOffset: protoLine.AbsoluteByteOffset,
                    LineText: protoLine.LineText ?? string.Empty,
                    LineTruncated: protoLine.LineTruncated,
                    IsContext: protoLine.IsContext,
                    Submatches: subs));
            }

            files.Add(new DomainSearch.SearchContentFileResult(
                File: protoFile.File ?? new FileOrDirectory(),
                Lines: lines,
                TotalMatchesInFile: protoFile.TotalMatchesInFile,
                PerFileCapReached: protoFile.PerFileCapReached,
                BinaryOffset: protoFile.HasBinaryOffset ? protoFile.BinaryOffset : null));
        }

        return new DomainSearch.SearchContentBatch(
            Files: files,
            Progress: FromProtoProgressStats(chunk.Progress),
            IsFinal: chunk.IsFinal);
    }

    private static DomainSearch.SearchProgressStats FromProtoProgressStats(SearchProgressStats? proto)
    {
        if (proto is null)
        {
            return new DomainSearch.SearchProgressStats();
        }

        return new DomainSearch.SearchProgressStats(
            EntriesScanned: proto.EntriesScanned,
            MatchesFound: proto.MatchesFound,
            InaccessibleCount: proto.InaccessibleCount,
            SkippedBinaryCount: proto.SkippedBinaryCount,
            SkippedLargeFileCount: proto.SkippedLargeFileCount,
            OversizedLinesSkipped: proto.OversizedLinesSkipped,
            ElapsedMs: proto.ElapsedMs,
            EngineUsed: proto.EngineUsed ?? "internal",
            FallbackReason: proto.FallbackReason ?? string.Empty,
            Truncated: proto.Truncated,
            TruncationReason: proto.TruncationReason ?? string.Empty,
            Warnings: proto.Warnings.ToArray());
    }

    public void Dispose()
    {
        _channel.Dispose();
    }
}
