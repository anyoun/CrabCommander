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
using System.Text;

namespace CrabCommander.ReleaseBuilder;

public sealed record CommandResult(int ExitCode, string StandardOutput, string StandardError);

public sealed class CommandFailedException(
	string commandLine,
	string workingDirectory,
	int exitCode,
	string standardError)
	: Exception(BuildMessage(commandLine, workingDirectory, exitCode, standardError))
{
	public string CommandLine { get; } = commandLine;
	public string WorkingDirectory { get; } = workingDirectory;
	public int ExitCode { get; } = exitCode;
	public string StandardError { get; } = standardError;

	private static string BuildMessage(
		string commandLine,
		string workingDirectory,
		int exitCode,
		string standardError)
	{
		var tail = string.IsNullOrWhiteSpace(standardError)
			? "(no stderr)"
			: standardError.Trim();
		return $"Command failed with exit code {exitCode} in '{workingDirectory}': {commandLine}{Environment.NewLine}{tail}";
	}
}

/// <summary>
/// Fluent helper for running external commands with <see cref="ProcessStartInfo.ArgumentList"/>,
/// concurrent stdout/stderr draining, cancellation tree-kill, and structured failure reporting.
/// </summary>
public sealed class ProcessCommand
{
	private readonly string _fileName;
	private readonly List<string> _arguments = [];
	private readonly Dictionary<string, string?> _environment = new(StringComparer.Ordinal);
	private string _workingDirectory = Environment.CurrentDirectory;
	private bool _streamOutput;
	private string? _logPrefix;

	private ProcessCommand(string fileName)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
		_fileName = fileName;
	}

	public static ProcessCommand Create(string fileName) => new(fileName);

	public ProcessCommand WithArgs(params string[] args)
	{
		foreach (var arg in args)
		{
			_arguments.Add(arg);
		}
		return this;
	}

	public ProcessCommand WithArgs(IEnumerable<string> args)
	{
		foreach (var arg in args)
		{
			_arguments.Add(arg);
		}
		return this;
	}

	public ProcessCommand WithWorkingDirectory(string workingDirectory)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
		_workingDirectory = workingDirectory;
		return this;
	}

	public ProcessCommand WithEnv(string key, string? value)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(key);
		_environment[key] = value;
		return this;
	}

	public ProcessCommand WithLiveOutput(string? logPrefix = null)
	{
		_streamOutput = true;
		_logPrefix = logPrefix;
		return this;
	}

	public string FormatCommandLine()
	{
		var sb = new StringBuilder(_fileName);
		foreach (var arg in _arguments)
		{
			sb.Append(' ');
			sb.Append(arg.Any(char.IsWhiteSpace) || arg.Length == 0 ? $"\"{arg}\"" : arg);
		}
		return sb.ToString();
	}

	public async Task<CommandResult> RunAsync(bool throwOnNonZeroExit = true, CancellationToken cancellationToken = default)
	{
		var psi = new ProcessStartInfo(_fileName)
		{
			WorkingDirectory = _workingDirectory,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
			CreateNoWindow = true,
		};

		foreach (var arg in _arguments)
		{
			psi.ArgumentList.Add(arg);
		}

		foreach (var (key, value) in _environment)
		{
			if (value is null)
			{
				psi.Environment.Remove(key);
			}
			else
			{
				psi.Environment[key] = value;
			}
		}

		using var process = Process.Start(psi)
			?? throw new InvalidOperationException($"Failed to start process '{_fileName}'.");

		using var cancelRegistration = cancellationToken.Register(() =>
		{
			try
			{
				if (!process.HasExited)
				{
					process.Kill(entireProcessTree: true);
				}
			}
			catch
			{
			}
		});

		var stdoutTask = DrainReaderAsync(process.StandardOutput, isError: false, cancellationToken);
		var stderrTask = DrainReaderAsync(process.StandardError, isError: true, cancellationToken);

		await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
		var stdout = await stdoutTask.ConfigureAwait(false);
		var stderr = await stderrTask.ConfigureAwait(false);

		var result = new CommandResult(process.ExitCode, stdout, stderr);
		if (throwOnNonZeroExit && result.ExitCode != 0)
		{
			throw new CommandFailedException(FormatCommandLine(), _workingDirectory, result.ExitCode, stderr);
		}

		return result;
	}

	private async Task<string> DrainReaderAsync(StreamReader reader, bool isError, CancellationToken cancellationToken)
	{
		var buffer = new StringBuilder();
		while (true)
		{
			var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
			if (line is null)
			{
				break;
			}

			buffer.AppendLine(line);
			if (_streamOutput)
			{
				var prefix = string.IsNullOrEmpty(_logPrefix) ? string.Empty : $"[{_logPrefix}] ";
				var target = isError ? Console.Error : Console.Out;
				await target.WriteLineAsync($"{prefix}{line}").ConfigureAwait(false);
			}
		}
		return buffer.ToString();
	}
}

public static class ProcessRunner
{
	public static Task<CommandResult> RunAsync(
		string fileName,
		IEnumerable<string> args,
		string? workingDirectory = null,
		bool streamOutput = false,
		string? logPrefix = null,
		CancellationToken cancellationToken = default)
	{
		var cmd = ProcessCommand.Create(fileName).WithArgs(args);
		if (!string.IsNullOrWhiteSpace(workingDirectory))
		{
			cmd.WithWorkingDirectory(workingDirectory);
		}
		if (streamOutput)
		{
			cmd.WithLiveOutput(logPrefix);
		}
		return cmd.RunAsync(throwOnNonZeroExit: true, cancellationToken);
	}

	public static Task<CommandResult> CaptureAsync(
		string fileName,
		IEnumerable<string> args,
		string? workingDirectory = null,
		bool throwOnNonZeroExit = true,
		CancellationToken cancellationToken = default)
	{
		var cmd = ProcessCommand.Create(fileName).WithArgs(args);
		if (!string.IsNullOrWhiteSpace(workingDirectory))
		{
			cmd.WithWorkingDirectory(workingDirectory);
		}
		return cmd.RunAsync(throwOnNonZeroExit, cancellationToken);
	}
}
