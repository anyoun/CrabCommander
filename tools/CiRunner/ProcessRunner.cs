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

namespace CrabCommander.CiRunner;

public sealed record CommandResult(int ExitCode, string StandardOutput, string StandardError);

public interface ICommandRunner
{
	Task<CommandResult> RunAsync(
		string fileName,
		IReadOnlyList<string> args,
		string workingDirectory,
		IReadOnlyDictionary<string, string?>? environment = null,
		bool streamOutput = false,
		string? logPrefix = null,
		CancellationToken cancellationToken = default);
}

public sealed class ProcessCommandRunner : ICommandRunner
{
	public static ProcessCommandRunner Default { get; } = new();

	public Task<CommandResult> RunAsync(
		string fileName,
		IReadOnlyList<string> args,
		string workingDirectory,
		IReadOnlyDictionary<string, string?>? environment = null,
		bool streamOutput = false,
		string? logPrefix = null,
		CancellationToken cancellationToken = default)
	{
		return ProcessRunner.RunAsync(
			fileName,
			args,
			workingDirectory,
			environment,
			streamOutput,
			logPrefix,
			throwOnNonZeroExit: false,
			cancellationToken);
	}
}

public static class ProcessRunner
{
	public static async Task<CommandResult> RunAsync(
		string fileName,
		IEnumerable<string> args,
		string? workingDirectory = null,
		IReadOnlyDictionary<string, string?>? environment = null,
		bool streamOutput = false,
		string? logPrefix = null,
		bool throwOnNonZeroExit = false,
		CancellationToken cancellationToken = default)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

		var psi = new ProcessStartInfo(fileName)
		{
			WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
				? Environment.CurrentDirectory
				: workingDirectory,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
			CreateNoWindow = true,
		};

		var argList = args as IList<string> ?? args.ToList();
		foreach (var arg in argList)
		{
			psi.ArgumentList.Add(arg);
		}

		if (environment is not null)
		{
			foreach (var (key, value) in environment)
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
		}

		using var process = Process.Start(psi)
			?? throw new InvalidOperationException($"Failed to start process '{fileName}'.");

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
				// Process may have exited between check and Kill.
			}
		});

		var stdoutTask = DrainReaderAsync(process.StandardOutput, isError: false, streamOutput, logPrefix, cancellationToken);
		var stderrTask = DrainReaderAsync(process.StandardError, isError: true, streamOutput, logPrefix, cancellationToken);

		var outputs = await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
		await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

		var result = new CommandResult(process.ExitCode, outputs[0], outputs[1]);
		if (throwOnNonZeroExit && result.ExitCode != 0)
		{
			throw new InvalidOperationException(
				$"Command failed with exit code {result.ExitCode}: {FormatCommandLine(fileName, argList)}{Environment.NewLine}{result.StandardError.Trim()}");
		}

		return result;
	}

	public static string FormatCommandLine(string fileName, IEnumerable<string> args)
	{
		var sb = new StringBuilder(fileName);
		foreach (var arg in args)
		{
			sb.Append(' ');
			sb.Append(arg.Length == 0 || arg.Any(char.IsWhiteSpace) || arg.Contains('"')
				? $"\"{arg.Replace("\"", "\\\"")}\""
				: arg);
		}
		return sb.ToString();
	}

	private static async Task<string> DrainReaderAsync(
		StreamReader reader,
		bool isError,
		bool streamOutput,
		string? logPrefix,
		CancellationToken cancellationToken)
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
			if (streamOutput)
			{
				var prefix = string.IsNullOrEmpty(logPrefix) ? string.Empty : $"[{logPrefix}] ";
				var target = isError ? Console.Error : Console.Out;
				await target.WriteLineAsync($"{prefix}{line}").ConfigureAwait(false);
			}
		}
		return buffer.ToString();
	}
}
