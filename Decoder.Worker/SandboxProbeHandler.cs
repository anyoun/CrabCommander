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

using System.Diagnostics;
using System.Net.Sockets;
using CrabCommander.DecoderWorker;

namespace CrabCommander.DecoderWorkerHost;

public static class SandboxProbeHandler
{
    public static async Task<SandboxProbeReply> ExecuteAsync(SandboxProbeRequest req, CancellationToken cancellationToken)
    {
        try
        {
            switch (req.Action)
            {
                case SandboxProbeAction.ReadPath:
                    _ = await File.ReadAllBytesAsync(req.Target, cancellationToken).ConfigureAwait(false);
                    return new SandboxProbeReply
                    {
                        RequestId = req.RequestId,
                        Blocked = false,
                        Detail = $"Read succeeded unexpectedly for '{req.Target}'.",
                    };

                case SandboxProbeAction.WritePath:
                    await File.WriteAllTextAsync(req.Target, "probe", cancellationToken).ConfigureAwait(false);
                    return new SandboxProbeReply
                    {
                        RequestId = req.RequestId,
                        Blocked = false,
                        Detail = $"Write succeeded unexpectedly for '{req.Target}'.",
                    };

                case SandboxProbeAction.ConnectTcp:
                {
                    using var tcp = new TcpClient();
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    cts.CancelAfter(TimeSpan.FromSeconds(1));
                    await tcp.ConnectAsync(req.Target, req.Port, cts.Token).ConfigureAwait(false);
                    return new SandboxProbeReply
                    {
                        RequestId = req.RequestId,
                        Blocked = false,
                        Detail = $"TCP connect succeeded unexpectedly to {req.Target}:{req.Port}.",
                    };
                }

                case SandboxProbeAction.SpawnChild:
                {
                    using var proc = Process.Start(new ProcessStartInfo(req.Target)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    });
                    return new SandboxProbeReply
                    {
                        RequestId = req.RequestId,
                        Blocked = proc is null,
                        Detail = proc is null ? "Process.Start returned null." : $"Child spawn succeeded unexpectedly (pid {proc.Id}).",
                    };
                }

                default:
                    return new SandboxProbeReply
                    {
                        RequestId = req.RequestId,
                        Blocked = true,
                        Detail = "Unknown probe action.",
                    };
            }
        }
        catch (Exception ex)
        {
            return new SandboxProbeReply
            {
                RequestId = req.RequestId,
                Blocked = true,
                Detail = $"{ex.GetType().Name}: {ex.Message}",
            };
        }
    }
}
