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

namespace CrabCommander.Common.Preview;

public sealed record SandboxProbeResult(bool IsSupported, string BackendName, string Detail);

public sealed record WorkerLaunchSpec(
    string WorkerExecutablePath,
    string WorkerDirectory,
    string? HostMuxerPath,
    long MemoryLimitBytes = 1024L * 1024 * 1024,
    bool BelowNormalPriority = false)
{
    public bool UsesDotnetMuxer => !string.IsNullOrWhiteSpace(HostMuxerPath);
}

public interface ISandboxedProcess : IDisposable
{
    int ProcessId { get; }
    Stream StandardInput { get; }
    Stream StandardOutput { get; }
    StreamReader StandardError { get; }
    bool HasExited { get; }
    int? ExitCode { get; }
    event EventHandler? Exited;
    void Kill(bool entireProcessTree = true);
    Task WaitForExitAsync(CancellationToken cancellationToken = default);
}

public interface ISandboxLauncher
{
    string BackendName { get; }
    bool IsSandboxed { get; }
    SandboxProbeResult Probe(WorkerLaunchSpec spec);
    ISandboxedProcess Spawn(WorkerLaunchSpec spec);
}

public sealed class ProcessSandboxedProcess : ISandboxedProcess
{
    private readonly Process _process;

    public ProcessSandboxedProcess(Process process)
    {
        _process = process;
        _process.EnableRaisingEvents = true;
        _process.Exited += (s, e) => Exited?.Invoke(this, EventArgs.Empty);
    }

    public int ProcessId => _process.Id;
    public Stream StandardInput => _process.StandardInput.BaseStream;
    public Stream StandardOutput => _process.StandardOutput.BaseStream;
    public StreamReader StandardError => _process.StandardError;
    public bool HasExited => _process.HasExited;
    public int? ExitCode
    {
        get
        {
            try { return _process.HasExited ? _process.ExitCode : null; }
            catch { return null; }
        }
    }
    public event EventHandler? Exited;

    public void Kill(bool entireProcessTree = true)
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree);
            }
        }
        catch
        {
        }
    }

    public Task WaitForExitAsync(CancellationToken cancellationToken = default) =>
        _process.WaitForExitAsync(cancellationToken);

    public void Dispose()
    {
        Kill(entireProcessTree: true);
        _process.Dispose();
    }
}
