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

using System.Threading.Channels;
using CrabCommander;
using CrabCommander.Common.Preview;
using CrabCommander.Common.Server;
using Grpc.Core;
using Microsoft.AspNetCore.Connections.Features;
using DomainSearch = CrabCommander.Common.Search;

namespace CrabCommander.Common.gRpc;

public class FileGrpcServer : FileProviderService.FileProviderServiceBase
{
    internal const string TlsProtocolHeader = ChannelHelper.TlsProtocolHeader;
    internal const string TlsCipherSuiteHeader = ChannelHelper.TlsCipherSuiteHeader;

    private readonly IFileProvider _fileProvider;
    private readonly IServerThumbnailGenerator? _thumbnailGenerator;
    private readonly ServerActivityTracker? _activityTracker;

    public FileGrpcServer(
        IFileProvider fileProvider,
        IServerThumbnailGenerator? thumbnailGenerator = null,
        ServerActivityTracker? activityTracker = null)
    {
        _fileProvider = fileProvider;
        _thumbnailGenerator = thumbnailGenerator;
        _activityTracker = activityTracker;
    }

    public override async Task<HeartbeatRespose> Heartbeat(HeartbeatRequest request, ServerCallContext context)
    {
        using var _ = _activityTracker?.BeginRpc();
        await TryWriteTlsHeadersAsync(context).ConfigureAwait(false);
        return new HeartbeatRespose();
    }

    private static async Task TryWriteTlsHeadersAsync(ServerCallContext context)
    {
        try
        {
            var httpContext = context.GetHttpContext();
            var tlsFeature = httpContext?.Features.Get<ITlsHandshakeFeature>();
            if (tlsFeature is null)
                return;

            var headers = new Metadata
            {
                { TlsProtocolHeader, tlsFeature.Protocol.ToString() },
            };
            if (tlsFeature.NegotiatedCipherSuite is { } cipherSuite)
            {
                headers.Add(TlsCipherSuiteHeader, cipherSuite.ToString());
            }

            await context.WriteResponseHeadersAsync(headers).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // Unit tests invoking FileGrpcServer directly with a stub ServerCallContext have no HttpContext.
        }
    }

    internal const int ListingStreamChunkSize = 1_500;

    public override async Task<GetFilesResponse> GetFiles(GetFilesRequest request, ServerCallContext context)
    {
        using var _ = _activityTracker?.BeginRpc();
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var listing = await _fileProvider.GetDirectoryListing(request.FullPath, context.CancellationToken);
            context.CancellationToken.ThrowIfCancellationRequested();
            await ApplyListingCompressionAsync(context);
            var response = new GetFilesResponse
            {
                FullPath = listing.FullPath,
            };
            if (!string.IsNullOrEmpty(listing.ParentPath))
            {
                response.ParentPath = listing.ParentPath;
            }
            response.Files.Capacity = listing.Entries.Count;
            foreach (var entry in listing.Entries)
            {
                response.Files.Add(ToWireEntry(entry, listing.FullPath));
            }
            return response;
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            throw new RpcException(new Status(StatusCode.Cancelled, "Listing cancelled."));
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException or UnauthorizedAccessException or IOException or ArgumentException)
        {
            throw ToRpcException(ex);
        }
    }

    public override async Task GetFilesStream(
        GetFilesRequest request,
        IServerStreamWriter<GetFilesChunk> responseStream,
        ServerCallContext context)
    {
        using var _ = _activityTracker?.BeginRpc();
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var listing = await _fileProvider.GetDirectoryListing(request.FullPath, context.CancellationToken);
            context.CancellationToken.ThrowIfCancellationRequested();
            await ApplyListingCompressionAsync(context);

            var entries = listing.Entries;
            var total = entries.Count;
            if (total == 0)
            {
                var emptyChunk = new GetFilesChunk
                {
                    FullPath = listing.FullPath,
                };
                if (!string.IsNullOrEmpty(listing.ParentPath))
                {
                    emptyChunk.ParentPath = listing.ParentPath;
                }

                await responseStream.WriteAsync(emptyChunk, context.CancellationToken);
                return;
            }

            for (var offset = 0; offset < total; offset += ListingStreamChunkSize)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var count = Math.Min(ListingStreamChunkSize, total - offset);
                var chunk = new GetFilesChunk();
                if (offset == 0)
                {
                    chunk.FullPath = listing.FullPath;
                    if (!string.IsNullOrEmpty(listing.ParentPath))
                    {
                        chunk.ParentPath = listing.ParentPath;
                    }
                }

                chunk.Files.Capacity = count;
                for (var i = 0; i < count; i++)
                {
                    chunk.Files.Add(ToWireEntry(entries[offset + i], listing.FullPath));
                }

                await responseStream.WriteAsync(chunk, context.CancellationToken);
            }
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            throw new RpcException(new Status(StatusCode.Cancelled, "Listing cancelled."));
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException or UnauthorizedAccessException or IOException or ArgumentException)
        {
            throw ToRpcException(ex);
        }
    }

    private static Task ApplyListingCompressionAsync(ServerCallContext context)
    {
        return context.WriteResponseHeadersAsync(new Metadata
        {
            { "grpc-internal-encoding-request", ZstdCompressionProvider.Name },
        });
    }

    private static FileOrDirectory ToWireEntry(FileOrDirectory entry, string listingFullPath)
    {
        var canElideFullPath = !string.IsNullOrEmpty(listingFullPath)
            && !string.IsNullOrEmpty(entry.Name)
            && string.Equals(
                entry.FullPath,
                FileSystemPath.Combine(listingFullPath, entry.Name),
                StringComparison.Ordinal);

        if (!canElideFullPath)
        {
            return entry;
        }

        var wire = new FileOrDirectory
        {
            Name = entry.Name,
        };
        if (entry.LastWriteTime is not null)
        {
            wire.LastWriteTime = entry.LastWriteTime;
        }

        switch (entry.FSTypeCase)
        {
            case FileOrDirectory.FSTypeOneofCase.File:
                wire.File = entry.File;
                break;
            case FileOrDirectory.FSTypeOneofCase.Directory:
                wire.Directory = entry.Directory;
                break;
        }

        return wire;
    }

    public override async Task<GetDefaultPathResponse> GetDefaultPath(GetDefaultPathRequest request, ServerCallContext context)
    {
        using var _ = _activityTracker?.BeginRpc();
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var response = new GetDefaultPathResponse();
            response.DefaultPath = await _fileProvider.GetDefaultPath(context.CancellationToken);
            return response;
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            throw new RpcException(new Status(StatusCode.Cancelled, "GetDefaultPath cancelled."));
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException or UnauthorizedAccessException or IOException or ArgumentException)
        {
            throw ToRpcException(ex);
        }
    }

    public override async Task<GetHomePathResponse> GetHomePath(GetHomePathRequest request, ServerCallContext context)
    {
        using var _ = _activityTracker?.BeginRpc();
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var response = new GetHomePathResponse();
            response.HomePath = await _fileProvider.GetHomePath(context.CancellationToken);
            return response;
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            throw new RpcException(new Status(StatusCode.Cancelled, "GetHomePath cancelled."));
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException or UnauthorizedAccessException or IOException or ArgumentException)
        {
            throw ToRpcException(ex);
        }
    }

    public override async Task<GetDrivesResponse> GetDrives(GetDrivesRequest request, ServerCallContext context)
    {
        using var _ = _activityTracker?.BeginRpc();
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var drives = await _fileProvider.GetDrives(context.CancellationToken);
            context.CancellationToken.ThrowIfCancellationRequested();
            var response = new GetDrivesResponse();
            foreach (var drive in drives)
            {
                var entry = new DriveEntry
                {
                    Name = drive.Name ?? string.Empty,
                    RootPath = drive.RootPath ?? string.Empty,
                    Label = drive.Label ?? string.Empty,
                    DriveType = drive.DriveType ?? string.Empty,
                    IsReady = drive.IsReady,
                    FileSystem = drive.FileSystem ?? string.Empty,
                };
                if (drive.TotalBytes.HasValue)
                {
                    entry.TotalBytes = drive.TotalBytes.Value;
                }
                if (drive.FreeBytes.HasValue)
                {
                    entry.FreeBytes = drive.FreeBytes.Value;
                }
                response.Drives.Add(entry);
            }
            return response;
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            throw new RpcException(new Status(StatusCode.Cancelled, "GetDrives cancelled."));
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException or UnauthorizedAccessException or IOException or ArgumentException)
        {
            throw ToRpcException(ex);
        }
    }

    public override async Task<GetVolumeSpaceResponse> GetVolumeSpace(GetVolumeSpaceRequest request, ServerCallContext context)
    {
        using var _ = _activityTracker?.BeginRpc();
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var path = request.HasPath ? request.Path : string.Empty;
            var space = await _fileProvider.GetVolumeSpace(path, context.CancellationToken);
            context.CancellationToken.ThrowIfCancellationRequested();
            if (space is null)
            {
                return new GetVolumeSpaceResponse { Available = false };
            }

            return new GetVolumeSpaceResponse
            {
                Available = true,
                RootPath = space.RootPath ?? string.Empty,
                TotalBytes = space.TotalBytes,
                FreeBytes = space.FreeBytes,
            };
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            throw new RpcException(new Status(StatusCode.Cancelled, "GetVolumeSpace cancelled."));
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException or UnauthorizedAccessException or IOException or ArgumentException)
        {
            throw ToRpcException(ex);
        }
    }

    public override async Task<ReadFileRangeResponse> ReadFileRange(ReadFileRangeRequest request, ServerCallContext context)
    {
        using var _ = _activityTracker?.BeginRpc();
        try
        {
            var chunk = await _fileProvider.ReadFileRange(
                request.FullPath,
                request.Offset,
                request.Length,
                context.CancellationToken);
            return new ReadFileRangeResponse
            {
                Data = Google.Protobuf.ByteString.CopyFrom(chunk.Data),
                TotalSize = chunk.TotalSize,
                Eof = chunk.Eof,
                MtimeUtcTicks = chunk.MtimeUtcTicks,
            };
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException or UnauthorizedAccessException or IOException or ArgumentException or ArgumentOutOfRangeException)
        {
            throw ToRpcException(ex);
        }
    }

    public override async Task<FileThumbnailResponse> GenerateThumbnail(FileThumbnailRequest request, ServerCallContext context)
    {
        using var _ = _activityTracker?.BeginRpc();
        if (_thumbnailGenerator is not { IsAvailable: true })
        {
            var reason = _thumbnailGenerator?.UnavailableReason;
            var backend = _thumbnailGenerator?.BackendName;
            var detail = !string.IsNullOrWhiteSpace(reason)
                ? (string.IsNullOrWhiteSpace(backend) ? reason : $"{backend}: {reason}")
                : "Server-side thumbnail generation is unavailable on this host.";
            throw new RpcException(new Status(StatusCode.FailedPrecondition, detail));
        }

        try
        {
            var result = await _thumbnailGenerator.GenerateThumbnailAsync(
                request.FullPath,
                request.BucketSize,
                context.CancellationToken).ConfigureAwait(false);

            if (result.Status == ServerThumbnailStatus.Unavailable)
            {
                throw new RpcException(new Status(
                    StatusCode.FailedPrecondition,
                    result.ErrorMessage ?? "Server-side thumbnail generation is unavailable."));
            }

            var response = new FileThumbnailResponse
            {
                Supported = result.Status == ServerThumbnailStatus.Ok,
                Width = result.Width,
                Height = result.Height,
                WebpBytes = result.WebpBytes.Length > 0 ? Google.Protobuf.ByteString.CopyFrom(result.WebpBytes) : Google.Protobuf.ByteString.Empty,
                FileSize = result.FileSize,
                MtimeUtcTicks = result.MtimeUtcTicks,
            };
            if (!string.IsNullOrEmpty(result.ErrorMessage))
            {
                response.ErrorMessage = result.ErrorMessage;
            }
            return response;
        }
        catch (RpcException)
        {
            throw;
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException or UnauthorizedAccessException or IOException or ArgumentException or ArgumentOutOfRangeException)
        {
            throw ToRpcException(ex);
        }
    }

    public override async Task<CreateDirectoryResponse> CreateDirectory(CreateDirectoryRequest request, ServerCallContext context)
    {
        using var _ = _activityTracker?.BeginRpc();
        try
        {
            var fullPath = await _fileProvider.CreateDirectory(
                request.ParentPath,
                request.Name,
                context.CancellationToken);
            return new CreateDirectoryResponse { FullPath = fullPath };
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException or UnauthorizedAccessException or IOException or ArgumentException)
        {
            throw ToRpcException(ex);
        }
    }

    public override async Task<RenameResponse> Rename(RenameRequest request, ServerCallContext context)
    {
        using var _ = _activityTracker?.BeginRpc();
        try
        {
            var fullPath = await _fileProvider.Rename(
                request.SourceFullPath,
                request.NewName,
                context.CancellationToken);
            return new RenameResponse { FullPath = fullPath };
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException or UnauthorizedAccessException or IOException or ArgumentException or InvalidOperationException)
        {
            throw ToRpcException(ex);
        }
    }

    public override async Task CalculateSize(
        CalculateSizeRequest request,
        IServerStreamWriter<CalculateSizeProgress> responseStream,
        ServerCallContext context)
    {
        using var _ = _activityTracker?.BeginRpc();
        var channel = Channel.CreateUnbounded<CalculateSizeProgress>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true,
        });

        var drain = DrainAsync(responseStream, channel.Reader);

        try
        {
            var final = await _fileProvider.CalculateSize(
                request.FullPaths.ToList(),
                new SizeChannelProgress(channel.Writer, _activityTracker),
                context.CancellationToken);

            await channel.Writer.WriteAsync(new CalculateSizeProgress
            {
                FilesCount = final.FilesCount,
                DirectoriesCount = final.DirectoriesCount,
                TotalBytes = final.TotalBytes,
                Completed = final.Completed,
                InaccessibleCount = final.InaccessibleCount,
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException or UnauthorizedAccessException or IOException or ArgumentException or InvalidOperationException)
        {
            channel.Writer.TryComplete();
            await drain;
            throw ToRpcException(ex);
        }
        finally
        {
            channel.Writer.TryComplete();
        }

        await drain;
    }

    public override async Task DeleteFiles(
        DeleteFilesRequest request,
        IServerStreamWriter<DeleteFilesProgress> responseStream,
        ServerCallContext context)
    {
        using var _ = _activityTracker?.BeginRpc();
        var channel = Channel.CreateUnbounded<DeleteFilesProgress>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true,
        });

        var drain = DrainAsync(responseStream, channel.Reader);

        try
        {
            var result = await _fileProvider.DeleteFiles(
                new DeleteRequest
                {
                    FullPaths = request.FullPaths.ToList(),
                    UseTrash = request.UseTrash,
                },
                new DeleteChannelProgress(channel.Writer, _activityTracker),
                context.CancellationToken);

            await channel.Writer.WriteAsync(new DeleteFilesProgress
            {
                Completed = true,
                Cancelled = result.Cancelled,
                FilesDeleted = result.FilesDeleted,
                DirectoriesDeleted = result.DirectoriesDeleted,
                BytesDeleted = result.BytesDeleted,
                ItemsTotal = result.ItemsTotal,
                UsedTrash = result.UsedTrash,
                DeletedRootPaths = { result.DeletedRootPaths },
                Failures =
                {
                    result.Failures.Select(f => new DeleteFailedItem
                    {
                        Path = f.Path,
                        Message = f.Message,
                    }),
                },
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException or UnauthorizedAccessException or IOException or ArgumentException or InvalidOperationException)
        {
            channel.Writer.TryComplete();
            await drain;
            throw ToRpcException(ex);
        }
        finally
        {
            channel.Writer.TryComplete();
        }

        await drain;
    }

    /// <summary>
    /// Runs one batch and streams a message per finished item, so the caller can show progress.
    /// <see cref="ServerCallContext.CancellationToken"/>.
    /// </summary>
    public override async Task TransferFiles(
        TransferFilesRequest request,
        IServerStreamWriter<TransferFilesProgress> responseStream,
        ServerCallContext context)
    {
        using var _ = _activityTracker?.BeginRpc();
        var channel = Channel.CreateUnbounded<TransferFilesProgress>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true,
        });

        // The writes are serialised by this one reader, so the provider can report progress
        // from whichever thread it runs on without waiting for the transport.
        var drain = DrainAsync(responseStream, channel.Reader);

        try
        {
            var result = await _fileProvider.TransferFiles(
                ToTransferRequest(request),
                new ChannelProgress(channel.Writer, _activityTracker),
                context.CancellationToken);

            await channel.Writer.WriteAsync(new TransferFilesProgress
            {
                FilesDone = result.FilesTransferred,
                FilesTotal = result.FilesTotal,
                BytesDone = result.BytesTransferred,
                Completed = true,
                Cancelled = result.Cancelled,
                Skipped = result.Skipped,
                DirectoriesTransferred = result.DirectoriesTransferred,

                // The outcome of the batch, not only its totals: which items were left where they
                // were, and which one stopped it. Without these the caller sees "some of the
                // files" and no way to say which.
                SkippedPaths = { result.SkippedPaths },
                Failures =
                {
                    result.Failures.Select(f => new TransferFailedItem
                    {
                        Source = f.Source,
                        Destination = f.Destination,
                        Message = f.Message,
                    }),
                },
            });
        }
        catch (OperationCanceledException)
        {
            // The caller hung up; there is nobody left to tell.
        }
        catch (Exception ex) when (ex is FileNotFoundException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            channel.Writer.TryComplete();
            await drain;
            throw ToRpcException(ex);
        }
        finally
        {
            channel.Writer.TryComplete();
        }

        await drain;
    }

    public override async Task<SearchCapabilitiesReply> GetSearchCapabilities(
        GetSearchCapabilitiesRequest request,
        ServerCallContext context)
    {
        using var _ = _activityTracker?.BeginRpc();
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var options = new DomainSearch.SearchProbeOptions(
                ForceRefresh: request.ForceRefresh,
                CustomPlocatePath: request.CustomPlocatePath ?? string.Empty,
                CustomEverythingInstance: request.CustomEverythingInstance ?? string.Empty);
            var capabilities = await _fileProvider.GetSearchCapabilities(options, context.CancellationToken).ConfigureAwait(false);
            return ToProtoCapabilities(capabilities);
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            throw new RpcException(new Status(StatusCode.Cancelled, "GetSearchCapabilities cancelled."));
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException or UnauthorizedAccessException or IOException or ArgumentException)
        {
            throw ToRpcException(ex);
        }
    }

    public override async Task SearchFiles(
        SearchFilesRequest request,
        IServerStreamWriter<SearchFilesChunk> responseStream,
        ServerCallContext context)
    {
        using var _ = _activityTracker?.BeginRpc();
        var channel = Channel.CreateBounded<SearchFilesChunk>(new BoundedChannelOptions(32)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });

        using var drainAbortCts = new CancellationTokenSource();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, drainAbortCts.Token);
        var drain = DrainSearchAsync(responseStream, channel.Reader, drainAbortCts, context.CancellationToken);
        var compressionApplied = false;

        try
        {
            var query = FromProtoSearchFilesRequest(request);
            await foreach (var batch in _fileProvider.SearchFiles(query, linkedCts.Token).WithCancellation(linkedCts.Token).ConfigureAwait(false))
            {
                _activityTracker?.RecordActivity();
                if (!compressionApplied)
                {
                    compressionApplied = true;
                    await ApplyListingCompressionAsync(context).ConfigureAwait(false);
                }

                await channel.Writer.WriteAsync(ToProtoSearchFilesChunk(batch), linkedCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested || drainAbortCts.IsCancellationRequested)
        {
            channel.Writer.TryComplete();
            await drain.ConfigureAwait(false);
            if (context.CancellationToken.IsCancellationRequested)
            {
                throw new RpcException(new Status(StatusCode.Cancelled, "SearchFiles cancelled."));
            }

            return;
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException or UnauthorizedAccessException or IOException or ArgumentException or InvalidOperationException)
        {
            channel.Writer.TryComplete();
            await drain.ConfigureAwait(false);
            throw ToRpcException(ex);
        }
        finally
        {
            channel.Writer.TryComplete();
        }

        await drain.ConfigureAwait(false);
    }

    public override async Task SearchContent(
        SearchContentRequest request,
        IServerStreamWriter<SearchContentChunk> responseStream,
        ServerCallContext context)
    {
        using var _ = _activityTracker?.BeginRpc();
        var channel = Channel.CreateBounded<SearchContentChunk>(new BoundedChannelOptions(32)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });

        using var drainAbortCts = new CancellationTokenSource();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, drainAbortCts.Token);
        var drain = DrainSearchAsync(responseStream, channel.Reader, drainAbortCts, context.CancellationToken);
        var compressionApplied = false;

        try
        {
            var query = FromProtoSearchContentRequest(request);
            await foreach (var batch in _fileProvider.SearchContent(query, linkedCts.Token).WithCancellation(linkedCts.Token).ConfigureAwait(false))
            {
                _activityTracker?.RecordActivity();
                if (!compressionApplied)
                {
                    compressionApplied = true;
                    await ApplyListingCompressionAsync(context).ConfigureAwait(false);
                }

                await channel.Writer.WriteAsync(ToProtoSearchContentChunk(batch), linkedCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested || drainAbortCts.IsCancellationRequested)
        {
            channel.Writer.TryComplete();
            await drain.ConfigureAwait(false);
            if (context.CancellationToken.IsCancellationRequested)
            {
                throw new RpcException(new Status(StatusCode.Cancelled, "SearchContent cancelled."));
            }

            return;
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException or UnauthorizedAccessException or IOException or ArgumentException or InvalidOperationException)
        {
            channel.Writer.TryComplete();
            await drain.ConfigureAwait(false);
            throw ToRpcException(ex);
        }
        finally
        {
            channel.Writer.TryComplete();
        }

        await drain.ConfigureAwait(false);
    }

    private static async Task DrainSearchAsync<T>(
        IServerStreamWriter<T> responseStream,
        ChannelReader<T> reader,
        CancellationTokenSource drainAbortCts,
        CancellationToken ct)
    {
        try
        {
            await foreach (var message in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                await responseStream.WriteAsync(message, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or RpcException)
        {
            try
            {
                drainAbortCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private static SearchCapabilitiesReply ToProtoCapabilities(DomainSearch.SearchCapabilities caps)
        => new()
        {
            HostOs = caps.HostOs ?? string.Empty,
            IndexedSearch = ToProtoToolStatus(caps.IndexedSearch),
            FullTextSearch = ToProtoToolStatus(caps.FullTextSearch),
        };

    private static SearchToolStatus ToProtoToolStatus(DomainSearch.SearchToolStatus status)
        => new()
        {
            ToolName = status.ToolName ?? string.Empty,
            ResolvedPath = status.ResolvedPath ?? string.Empty,
            Version = status.Version ?? string.Empty,
            IsAvailable = status.IsAvailable,
            StatusCode = status.StatusCode ?? string.Empty,
            DiagnosticMessage = status.DiagnosticMessage ?? string.Empty,
        };

    private static DomainSearch.SearchFilesQuery FromProtoSearchFilesRequest(SearchFilesRequest request)
    {
        var nameTermGroups = new List<IReadOnlyList<string>>(request.NameTermGroups.Count);
        foreach (var group in request.NameTermGroups)
        {
            nameTermGroups.Add(group.Patterns.ToArray());
        }

        return new DomainSearch.SearchFilesQuery
        {
            RootPaths = request.RootPaths.ToArray(),
            ActiveDirectoryHint = request.ActiveDirectoryHint ?? string.Empty,
            Query = request.Query ?? string.Empty,
            MatchMode = request.MatchMode switch
            {
                PatternMatchModeProto.PatternSubstring => DomainSearch.PatternMatchMode.Substring,
                PatternMatchModeProto.PatternRegex => DomainSearch.PatternMatchMode.Regex,
                PatternMatchModeProto.PatternFuzzy => DomainSearch.PatternMatchMode.Fuzzy,
                _ => DomainSearch.PatternMatchMode.Glob,
            },
            CaseSensitivity = FromProtoCaseSensitivity(request.CaseSensitivity),
            BackendMode = request.BackendMode switch
            {
                SearchBackendModeProto.SearchBackendExternalOnly => DomainSearch.SearchBackendMode.ExternalOnly,
                SearchBackendModeProto.SearchBackendInternalOnly => DomainSearch.SearchBackendMode.InternalOnly,
                _ => DomainSearch.SearchBackendMode.Auto,
            },
            Recursive = request.Recursive,
            MaxDepth = request.MaxDepth,
            FoldersOnly = request.FoldersOnly,
            IncludeHidden = request.IncludeHidden,
            RespectIgnoreFiles = request.RespectIgnoreFiles,
            FollowSymlinks = request.FollowSymlinks,
            IncludeGlobs = request.IncludeGlobs.ToArray(),
            NameTermGroups = nameTermGroups,
            IncludePathPrefixes = request.IncludePathPrefixes.ToArray(),
            ExcludeGlobs = request.ExcludeGlobs.ToArray(),
            ExcludeNameGlobs = request.ExcludeNameGlobs.ToArray(),
            MinSizeBytes = request.HasMinSizeBytes ? request.MinSizeBytes : null,
            MaxSizeBytes = request.HasMaxSizeBytes ? request.MaxSizeBytes : null,
            MinModifiedUtcTicks = request.HasMinModifiedUtcTicks ? request.MinModifiedUtcTicks : null,
            MaxModifiedUtcTicks = request.HasMaxModifiedUtcTicks ? request.MaxModifiedUtcTicks : null,
            TypeFilter = request.TypeFilter ?? string.Empty,
            ExcludeTypeFilter = request.ExcludeTypeFilter ?? string.Empty,
            MaxResults = request.MaxResults,
            TimeoutMs = request.TimeoutMs,
            CustomToolPath = request.CustomToolPath ?? string.Empty,
            CustomEverythingInstance = request.CustomEverythingInstance ?? string.Empty,
        };
    }

    private static DomainSearch.SearchContentQuery FromProtoSearchContentRequest(SearchContentRequest request)
    {
        var nameTermGroups = new List<IReadOnlyList<string>>(request.NameTermGroups.Count);
        foreach (var group in request.NameTermGroups)
        {
            nameTermGroups.Add(group.Patterns.ToArray());
        }

        return new DomainSearch.SearchContentQuery
        {
            RootPaths = request.RootPaths.ToArray(),
            Query = request.Query ?? string.Empty,
            IsRegex = request.IsRegex,
            CaseSensitivity = FromProtoCaseSensitivity(request.CaseSensitivity),
            WholeWord = request.WholeWord,
            Recursive = request.Recursive,
            MaxDepth = request.MaxDepth,
            IncludeGlobs = request.IncludeGlobs.ToArray(),
            NameTermGroups = nameTermGroups,
            IncludePathPrefixes = request.IncludePathPrefixes.ToArray(),
            ExcludeGlobs = request.ExcludeGlobs.ToArray(),
            ExcludeNameGlobs = request.ExcludeNameGlobs.ToArray(),
            IncludeHidden = request.IncludeHidden,
            RespectIgnoreFiles = request.RespectIgnoreFiles,
            FollowSymlinks = request.FollowSymlinks,
            IncludeBinary = request.IncludeBinary,
            ContextLines = request.ContextLines,
            MinSizeBytes = request.HasMinSizeBytes ? request.MinSizeBytes : null,
            MaxSizeBytes = request.HasMaxSizeBytes ? request.MaxSizeBytes : null,
            MaxFileSizeBytes = request.MaxFileSizeBytes,
            MinModifiedUtcTicks = request.HasMinModifiedUtcTicks ? request.MinModifiedUtcTicks : null,
            MaxModifiedUtcTicks = request.HasMaxModifiedUtcTicks ? request.MaxModifiedUtcTicks : null,
            TypeFilter = request.TypeFilter ?? string.Empty,
            ExcludeTypeFilter = request.ExcludeTypeFilter ?? string.Empty,
            MaxMatchesPerFile = request.MaxMatchesPerFile,
            MaxTotalMatches = request.MaxTotalMatches,
            MaxFiles = request.MaxFiles,
            TimeoutMs = request.TimeoutMs,
        };
    }

    private static DomainSearch.CaseSensitivityMode FromProtoCaseSensitivity(CaseSensitivityProto mode) => mode switch
    {
        CaseSensitivityProto.CaseInsensitive => DomainSearch.CaseSensitivityMode.Insensitive,
        CaseSensitivityProto.CaseSensitive => DomainSearch.CaseSensitivityMode.Sensitive,
        _ => DomainSearch.CaseSensitivityMode.Smart,
    };

    private static SearchFilesChunk ToProtoSearchFilesChunk(DomainSearch.SearchFilesBatch batch)
    {
        var chunk = new SearchFilesChunk
        {
            Progress = ToProtoProgressStats(batch.Progress),
            IsFinal = batch.IsFinal,
        };

        chunk.Hits.Capacity = batch.Hits.Count;
        foreach (var hit in batch.Hits)
        {
            var protoHit = new SearchFileHit
            {
                Entry = hit.Entry,
                RankScore = hit.RankScore,
            };
            protoHit.MatchedIndices.AddRange(hit.MatchedIndices);
            chunk.Hits.Add(protoHit);
        }

        return chunk;
    }

    private static SearchContentChunk ToProtoSearchContentChunk(DomainSearch.SearchContentBatch batch)
    {
        var chunk = new SearchContentChunk
        {
            Progress = ToProtoProgressStats(batch.Progress),
            IsFinal = batch.IsFinal,
        };

        chunk.Files.Capacity = batch.Files.Count;
        foreach (var fileResult in batch.Files)
        {
            var protoFile = new SearchContentFileResult
            {
                File = fileResult.File,
                TotalMatchesInFile = fileResult.TotalMatchesInFile,
                PerFileCapReached = fileResult.PerFileCapReached,
            };
            if (fileResult.BinaryOffset.HasValue)
            {
                protoFile.BinaryOffset = fileResult.BinaryOffset.Value;
            }

            protoFile.Lines.Capacity = fileResult.Lines.Count;
            foreach (var line in fileResult.Lines)
            {
                var protoLine = new ContentLineMatch
                {
                    LineNumber = line.LineNumber,
                    AbsoluteByteOffset = line.AbsoluteByteOffset,
                    LineText = line.LineText ?? string.Empty,
                    LineTruncated = line.LineTruncated,
                    IsContext = line.IsContext,
                };
                protoLine.Submatches.Capacity = line.Submatches.Count;
                foreach (var sub in line.Submatches)
                {
                    protoLine.Submatches.Add(new SubmatchSpan
                    {
                        CharStart = sub.CharStart,
                        CharLength = sub.CharLength,
                    });
                }

                protoFile.Lines.Add(protoLine);
            }

            chunk.Files.Add(protoFile);
        }

        return chunk;
    }

    private static SearchProgressStats ToProtoProgressStats(DomainSearch.SearchProgressStats stats)
    {
        var proto = new SearchProgressStats
        {
            EntriesScanned = stats.EntriesScanned,
            MatchesFound = stats.MatchesFound,
            InaccessibleCount = stats.InaccessibleCount,
            SkippedBinaryCount = stats.SkippedBinaryCount,
            SkippedLargeFileCount = stats.SkippedLargeFileCount,
            OversizedLinesSkipped = stats.OversizedLinesSkipped,
            ElapsedMs = stats.ElapsedMs,
            EngineUsed = stats.EngineUsed ?? string.Empty,
            FallbackReason = stats.FallbackReason ?? string.Empty,
            Truncated = stats.Truncated,
            TruncationReason = stats.TruncationReason ?? string.Empty,
        };
        if (stats.Warnings.Count > 0)
        {
            proto.Warnings.AddRange(stats.Warnings);
        }

        return proto;
    }

    private static async Task DrainAsync<T>(
        IServerStreamWriter<T> responseStream,
        ChannelReader<T> reader)
    {
        try
        {
            await foreach (var message in reader.ReadAllAsync())
            {
                await responseStream.WriteAsync(message);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or RpcException)
        {
            // The caller hung up or the transport went away mid-transfer: the unread
            // messages are dropped rather than reported to a caller that is not listening.
        }
    }

    private static TransferRequest ToTransferRequest(TransferFilesRequest request)
        => new()
        {
            SourcePaths = request.SourceFullPaths.ToList(),
            TargetDirectory = request.TargetDirectory ?? string.Empty,
            Kind = request.Move ? TransferKind.Move : TransferKind.Copy,
            Collision = request.Collision switch
            {
                TransferCollision.Overwrite => TransferCollisionPolicy.Overwrite,
                TransferCollision.Rename => TransferCollisionPolicy.Rename,
                _ => TransferCollisionPolicy.Skip,
            },
            FollowSymlinks = request.HasFollowSymlinks && request.FollowSymlinks,
            RelativeRootDirectory = request.HasRelativeRootDirectory && !string.IsNullOrWhiteSpace(request.RelativeRootDirectory)
                ? request.RelativeRootDirectory
                : null,
        };

    private static RpcException ToRpcException(Exception ex)
    {
        var status = ex switch
        {
            PathAlreadyExistsException => StatusCode.AlreadyExists,
            DirectoryNotFoundException => StatusCode.NotFound,
            FileNotFoundException => StatusCode.NotFound,
            UnauthorizedAccessException => StatusCode.PermissionDenied,
            PathTooLongException => StatusCode.InvalidArgument,
            ArgumentException => StatusCode.InvalidArgument,
            IOException io when ErrorCatalog.Classify(io) == ErrorClass.DiskSpace => StatusCode.ResourceExhausted,
            IOException => StatusCode.Aborted,
            _ => StatusCode.FailedPrecondition,
        };

        return new RpcException(new Status(status, ex.Message));
    }

    private sealed class ChannelProgress(ChannelWriter<TransferFilesProgress> writer, ServerActivityTracker? activityTracker) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value)
        {
            activityTracker?.RecordActivity();
            writer.TryWrite(new TransferFilesProgress
            {
                CurrentPath = value.CurrentPath,
                FilesDone = value.FilesDone,
                FilesTotal = value.FilesTotal,
                BytesDone = value.BytesDone,
                BytesTotal = value.BytesTotal,
                Completed = value.Completed,
            });
        }
    }

    private sealed class SizeChannelProgress(ChannelWriter<CalculateSizeProgress> writer, ServerActivityTracker? activityTracker) : IProgress<TreeSizeSummary>
    {
        public void Report(TreeSizeSummary value)
        {
            activityTracker?.RecordActivity();
            writer.TryWrite(new CalculateSizeProgress
            {
                FilesCount = value.FilesCount,
                DirectoriesCount = value.DirectoriesCount,
                TotalBytes = value.TotalBytes,
                Completed = value.Completed,
                InaccessibleCount = value.InaccessibleCount,
            });
        }
    }

    private sealed class DeleteChannelProgress(ChannelWriter<DeleteFilesProgress> writer, ServerActivityTracker? activityTracker) : IProgress<DeleteProgress>
    {
        public void Report(DeleteProgress value)
        {
            activityTracker?.RecordActivity();
            writer.TryWrite(new DeleteFilesProgress
            {
                CurrentPath = value.CurrentPath,
                ItemsDone = value.ItemsDone,
                ItemsTotal = value.ItemsTotal,
                Completed = value.Completed,
            });
        }
    }
}
