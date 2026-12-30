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

using CrabCommander.Common.Security;
using CrabCommander.Common.Server;

namespace Server.Grpc;

public class GrpcServerHost
{
    public static int Main(string[] args)
    {
        if (!TryParseArgs(args, out var tcpPort, out var udsPath, out var allowUnsandboxedThumbnails, out var idleTimeoutSeconds, out var certTimeoutSeconds, out var checkCapabilities, out var showHelp, out var error))
        {
            Console.Error.WriteLine(error);
            PrintUsage(Console.Error);
            return 1;
        }

        if (showHelp)
        {
            PrintUsage(Console.Out);
            return 0;
        }

        var capabilities = RuntimeCapabilities.ProbeLocal();
        if (checkCapabilities)
        {
            Console.Out.WriteLine(capabilities.FormatMachineReadable());
            return 0;
        }

        Console.WriteLine($"Host capabilities: {capabilities.FormatSummary()}");

        try
        {
            capabilities.EnsureServerRequirementsMet();

            var app = new ServerBuilder
            {
                TcpPort = tcpPort,
                UdsPath = udsPath,
                AllowUnsandboxedThumbnails = allowUnsandboxedThumbnails,
                IdleTimeout = idleTimeoutSeconds is > 0 ? TimeSpan.FromSeconds(idleTimeoutSeconds.Value) : null,
            };
            if (certTimeoutSeconds is > 0)
            {
                app.CertificateReadTimeout = TimeSpan.FromSeconds(certTimeoutSeconds.Value);
            }
            app.Build().Run();
            return 0;
        }
        catch (PlatformNotSupportedException ex)
        {
            Console.Error.WriteLine($"Unsupported host runtime: {ex.Message}");
            return RuntimeCapabilities.UnsupportedEnvironmentExitCode;
        }
    }

    internal static bool TryParseArgs(
        string[] args,
        out int? tcpPort,
        out string? udsPath,
        out bool showHelp,
        out string? error) =>
        TryParseArgs(args, out tcpPort, out udsPath, out _, out _, out _, out _, out showHelp, out error);

    internal static bool TryParseArgs(
        string[] args,
        out int? tcpPort,
        out string? udsPath,
        out bool allowUnsandboxedThumbnails,
        out bool showHelp,
        out string? error) =>
        TryParseArgs(args, out tcpPort, out udsPath, out allowUnsandboxedThumbnails, out _, out _, out _, out showHelp, out error);

    internal static bool TryParseArgs(
        string[] args,
        out int? tcpPort,
        out string? udsPath,
        out bool allowUnsandboxedThumbnails,
        out int? idleTimeoutSeconds,
        out int? certTimeoutSeconds,
        out bool showHelp,
        out string? error) =>
        TryParseArgs(args, out tcpPort, out udsPath, out allowUnsandboxedThumbnails, out idleTimeoutSeconds, out certTimeoutSeconds, out _, out showHelp, out error);

    internal static bool TryParseArgs(
        string[] args,
        out int? tcpPort,
        out string? udsPath,
        out bool allowUnsandboxedThumbnails,
        out int? idleTimeoutSeconds,
        out int? certTimeoutSeconds,
        out bool checkCapabilities,
        out bool showHelp,
        out string? error)
    {
        tcpPort = null;
        udsPath = null;
        allowUnsandboxedThumbnails = false;
        idleTimeoutSeconds = null;
        certTimeoutSeconds = null;
        checkCapabilities = false;
        showHelp = false;
        error = null;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "-h" or "--help" or "-?")
            {
                showHelp = true;
                return true;
            }

            if (arg == "--check-capabilities")
            {
                checkCapabilities = true;
                continue;
            }

            if (arg == "--allow-unsandboxed-thumbnails")
            {
                allowUnsandboxedThumbnails = true;
                continue;
            }

            if (TryReadOptionValue(args, ref i, "--tcp_port", "-t", out var portText, out var matchedPort, out error))
            {
                if (!matchedPort)
                {
                    // Fall through to UDS check below.
                }
                else if (!int.TryParse(portText, out var parsedPort))
                {
                    error = $"Invalid value '{portText}' for {arg}.";
                    return false;
                }
                else
                {
                    tcpPort = parsedPort;
                    continue;
                }
            }
            else
            {
                return false;
            }

            if (TryReadOptionValue(args, ref i, "--uds_path", "-u", out var pathText, out var matchedUds, out error))
            {
                if (matchedUds)
                {
                    udsPath = pathText;
                    continue;
                }
            }
            else
            {
                return false;
            }

            if (TryReadOptionValue(args, ref i, "--idle_timeout_sec", string.Empty, out var idleText, out var matchedIdle, out error))
            {
                if (!matchedIdle)
                {
                }
                else if (!int.TryParse(idleText, out var parsedIdle) || parsedIdle < 0)
                {
                    error = $"Invalid value '{idleText}' for {arg}.";
                    return false;
                }
                else
                {
                    idleTimeoutSeconds = parsedIdle;
                    continue;
                }
            }
            else
            {
                return false;
            }

            if (TryReadOptionValue(args, ref i, "--cert_timeout_sec", string.Empty, out var certText, out var matchedCert, out error))
            {
                if (!matchedCert)
                {
                }
                else if (!int.TryParse(certText, out var parsedCert) || parsedCert <= 0)
                {
                    error = $"Invalid value '{certText}' for {arg}.";
                    return false;
                }
                else
                {
                    certTimeoutSeconds = parsedCert;
                    continue;
                }
            }
            else
            {
                return false;
            }

            error = $"Unrecognized argument '{arg}'.";
            return false;
        }

        return true;
    }

    private static bool TryReadOptionValue(
        string[] args,
        ref int index,
        string longName,
        string shortName,
        out string value,
        out bool matched,
        out string? error)
    {
        var arg = args[index];
        error = null;
        value = string.Empty;

        if (arg == longName || (!string.IsNullOrEmpty(shortName) && arg == shortName))
        {
            matched = true;
            if (index + 1 >= args.Length)
            {
                error = $"Missing value for {arg}.";
                return false;
            }

            value = args[++index];
            return true;
        }

        if (arg.StartsWith(longName + "=", StringComparison.Ordinal))
        {
            matched = true;
            value = arg[(longName.Length + 1)..];
            return true;
        }

        if (!string.IsNullOrEmpty(shortName) && arg.StartsWith(shortName + "=", StringComparison.Ordinal))
        {
            matched = true;
            value = arg[(shortName.Length + 1)..];
            return true;
        }

        matched = false;
        return true;
    }

    private static void PrintUsage(TextWriter output)
    {
        output.WriteLine("CrabCommander gRPC Server");
        output.WriteLine("Usage: Server.Grpc [--tcp_port|-t <port>] [--uds_path|-u <path>] [--idle_timeout_sec <sec>] [--cert_timeout_sec <sec>] [--allow-unsandboxed-thumbnails] [--check-capabilities] [--help|-h]");
    }
}