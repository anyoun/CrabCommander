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
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace CrabCommander.Common;

/// <summary>
/// Opens a local file using the operating system's default application association.
/// </summary>
public interface IShellFileOpener
{
	void Open(string fullPath);

	Task OpenAsync(string fullPath, CancellationToken cancellationToken = default)
	{
		Open(fullPath);
		return Task.CompletedTask;
	}
}

/// <summary>
/// Launches local files via the platform's OS shell:
/// <list type="bullet">
/// <item><description>Windows: <see cref="ProcessStartInfo.UseShellExecute"/> with the file path</description></item>
/// <item><description>macOS: <c>open</c> with the path passed via <see cref="ProcessStartInfo.ArgumentList"/></description></item>
/// <item><description>Linux / other Unix: <c>xdg-open</c> with the path passed via <see cref="ProcessStartInfo.ArgumentList"/></description></item>
/// </list>
/// </summary>
public sealed class ShellFileOpener : IShellFileOpener
{
	public static readonly TimeSpan DefaultEarlyExitWindow = TimeSpan.FromMilliseconds(1500);

	public static ShellFileOpener Default { get; } = new();

	public static bool IsLaunchableBundle(string fullPath, bool isDirectory, bool isMacOs)
	{
		if (!isMacOs || !isDirectory || string.IsNullOrWhiteSpace(fullPath))
		{
			return false;
		}

		var trimmed = fullPath.TrimEnd('/', '\\');
		if (trimmed.Length == 0)
		{
			return false;
		}

		var lastSep = trimmed.LastIndexOfAny(['/', '\\']);
		var name = lastSep >= 0 ? trimmed[(lastSep + 1)..] : trimmed;
		return name.Length > 4 && name.EndsWith(".app", StringComparison.OrdinalIgnoreCase);
	}

	public static ProcessStartInfo BuildOpenStartInfo(string fullPath, bool isWindows, bool isMacOs)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);

		var workingDirectory = GetParentDirectory(fullPath, isWindows);

		if (isWindows)
		{
			return new ProcessStartInfo
			{
				FileName = fullPath,
				UseShellExecute = true,
				WorkingDirectory = workingDirectory,
			};
		}

		var startInfo = new ProcessStartInfo
		{
			FileName = isMacOs ? "open" : "xdg-open",
			UseShellExecute = false,
			WorkingDirectory = workingDirectory,
		};
		startInfo.ArgumentList.Add(fullPath);
		return startInfo;
	}

	internal static string GetParentDirectory(string fullPath, bool isWindows)
	{
		if (isWindows)
		{
			var lastSeparator = fullPath.LastIndexOfAny(['\\', '/']);
			if (lastSeparator < 0)
			{
				return string.Empty;
			}

			if (lastSeparator == 2 && fullPath[1] == ':')
			{
				return fullPath[..3];
			}

			return lastSeparator == 0 ? fullPath[..1] : fullPath[..lastSeparator];
		}

		var slash = fullPath.LastIndexOf('/');
		if (slash < 0)
		{
			return string.Empty;
		}

		return slash == 0 ? "/" : fullPath[..slash];
	}

	public void Open(string fullPath)
	{
		ValidateTargetExists(fullPath);

		var startInfo = BuildOpenStartInfo(fullPath, OperatingSystem.IsWindows(), OperatingSystem.IsMacOS());
		if (startInfo.UseShellExecute)
		{
			// Windows ShellExecuteEx can return null on success when delegating to an existing handler.
			Process.Start(startInfo)?.Dispose();
			return;
		}

		using var process = Process.Start(startInfo)
			?? throw new InvalidOperationException($"Could not start the shell opener for '{fullPath}'.");
	}

	public Task OpenAsync(string fullPath, CancellationToken cancellationToken = default)
	{
		ValidateTargetExists(fullPath);

		var startInfo = BuildOpenStartInfo(fullPath, OperatingSystem.IsWindows(), OperatingSystem.IsMacOS());
		return RunAndWatchExitAsync(startInfo, Path.GetFileName(fullPath), DefaultEarlyExitWindow, cancellationToken);
	}

	internal static async Task RunAndWatchExitAsync(
		ProcessStartInfo startInfo,
		string displayName,
		TimeSpan earlyExitWindow,
		CancellationToken cancellationToken = default,
		bool interactiveConsole = false)
	{
		if (startInfo.UseShellExecute)
		{
			// Windows ShellExecuteEx can return null on success when delegating to an existing handler.
			Process.Start(startInfo)?.Dispose();
			return;
		}

		if (interactiveConsole)
		{
			startInfo.CreateNoWindow = false;
			startInfo.RedirectStandardOutput = false;
			startInfo.RedirectStandardError = false;
			startInfo.RedirectStandardInput = false;

			var interactiveProcess = Process.Start(startInfo)
				?? throw new InvalidOperationException($"Could not start '{startInfo.FileName}' for '{displayName}'.");

			var interactiveExitTask = interactiveProcess.WaitForExitAsync(cancellationToken);
			var interactiveCompleted = await Task.WhenAny(
				interactiveExitTask,
				Task.Delay(earlyExitWindow, cancellationToken)).ConfigureAwait(false);
			if (interactiveCompleted == interactiveExitTask)
			{
				try
				{
					await interactiveExitTask.ConfigureAwait(false);
					if (interactiveProcess.ExitCode != 0)
					{
						throw new InvalidOperationException(
							$"'{startInfo.FileName}' exited with code {interactiveProcess.ExitCode}.");
					}
				}
				finally
				{
					interactiveProcess.Dispose();
				}

				return;
			}

			_ = interactiveProcess.WaitForExitAsync(CancellationToken.None).ContinueWith(
				_ => interactiveProcess.Dispose(),
				CancellationToken.None,
				TaskContinuationOptions.ExecuteSynchronously,
				TaskScheduler.Default);

			cancellationToken.ThrowIfCancellationRequested();
			return;
		}

		startInfo.RedirectStandardError = true;
		startInfo.RedirectStandardOutput = true;
		startInfo.CreateNoWindow = true;

		var process = Process.Start(startInfo)
			?? throw new InvalidOperationException($"Could not start '{startInfo.FileName}' for '{displayName}'.");

		var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
		var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
		var exitTask = process.WaitForExitAsync(cancellationToken);

		var completed = await Task.WhenAny(exitTask, Task.Delay(earlyExitWindow, cancellationToken)).ConfigureAwait(false);
		if (completed == exitTask)
		{
			try
			{
				await exitTask.ConfigureAwait(false);
				if (process.ExitCode != 0)
				{
					var stderr = await ReadStreamWithinAsync(stderrTask, TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
					var detail = string.IsNullOrWhiteSpace(stderr)
						? $"'{startInfo.FileName}' exited with code {process.ExitCode}."
						: $"'{startInfo.FileName}' exited with code {process.ExitCode}: {stderr.Trim()}";
					throw new InvalidOperationException(detail);
				}
			}
			finally
			{
				ObserveAndIgnore(stderrTask);
				ObserveAndIgnore(stdoutTask);
				process.Dispose();
			}

			return;
		}

		// The launcher or spawned GUI app is still running; detach cleanly without blocking the UI
		// and dispose the Process handle once it eventually exits.
		_ = process.WaitForExitAsync(CancellationToken.None).ContinueWith(
			async _ =>
			{
				try
				{
					await Task.WhenAll(stderrTask, stdoutTask).ConfigureAwait(false);
				}
				catch
				{
				}
				finally
				{
					process.Dispose();
				}
			},
			CancellationToken.None,
			TaskContinuationOptions.ExecuteSynchronously,
			TaskScheduler.Default);

		cancellationToken.ThrowIfCancellationRequested();
	}

	private static void ObserveAndIgnore(Task task)
	{
		if (task.IsCompletedSuccessfully)
		{
			return;
		}

		_ = task.ContinueWith(
			static t => _ = t.Exception,
			CancellationToken.None,
			TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
			TaskScheduler.Default);
	}

	private static async Task<string> ReadStreamWithinAsync(Task<string> readTask, TimeSpan timeout)
	{
		var completed = await Task.WhenAny(readTask, Task.Delay(timeout)).ConfigureAwait(false);
		return completed == readTask ? await readTask.ConfigureAwait(false) : string.Empty;
	}

	private static void ValidateTargetExists(string fullPath)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);

		if (File.Exists(fullPath))
		{
			return;
		}

		if (IsLaunchableBundle(fullPath, System.IO.Directory.Exists(fullPath), OperatingSystem.IsMacOS()))
		{
			return;
		}

		throw new FileNotFoundException($"The file '{fullPath}' does not exist.", fullPath);
	}
}
