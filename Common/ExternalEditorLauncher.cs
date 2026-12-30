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
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CrabCommander.Common;

/// <summary>
/// Opens a local file in a user-configured external editor (F4 Edit).
/// </summary>
public interface IExternalEditorLauncher
{
	Task EditAsync(
		string filePath,
		string? configuredCommand,
		bool runInTerminal = false,
		CancellationToken cancellationToken = default);
}

/// <summary>
/// Resolves and spawns an external editor cleanly via <see cref="ProcessStartInfo.ArgumentList"/>
/// without shell interpolation, falling back to <see cref="ShellFileOpener"/> when no editor is
/// configured and neither <c>$VISUAL</c> nor <c>$EDITOR</c> is set.
/// </summary>
public sealed class ExternalEditorLauncher : IExternalEditorLauncher
{
	private static readonly HashSet<string> KnownTerminalEditors = new(StringComparer.OrdinalIgnoreCase)
	{
		"vi",
		"vim",
		"nvim",
		"view",
		"vimdiff",
		"ex",
		"ed",
		"nano",
		"rnano",
		"pico",
		"hx",
		"helix",
		"micro",
		"joe",
		"jmacs",
		"jpico",
		"jstar",
		"kak",
		"kakoune",
		"mg",
		"ne",
		"mcedit",
		"jed",
		"vis",
		"ee",
		"elvis",
		"nvi",
		"zile",
	};

	public static IReadOnlyList<string> UnixTerminalCandidates { get; } =
	[
		"x-terminal-emulator",
		"gnome-terminal",
		"kgx",
		"konsole",
		"xfce4-terminal",
		"alacritty",
		"kitty",
		"wezterm",
		"foot",
		"ghostty",
		"urxvt",
		"xterm",
	];

	private readonly Func<string, string?> _getEnvironmentVariable;
	private readonly Func<string, string?> _findExecutable;
	private readonly bool _isWindows;
	private readonly bool _isMacOs;

	public static ExternalEditorLauncher Default { get; } = new();

	public ExternalEditorLauncher()
		: this(null, null, null, null)
	{
	}

	internal ExternalEditorLauncher(
		Func<string, string?>? getEnvironmentVariable = null,
		Func<string, string?>? findExecutable = null,
		bool? isWindows = null,
		bool? isMacOs = null)
	{
		_isWindows = isWindows ?? OperatingSystem.IsWindows();
		_isMacOs = isMacOs ?? OperatingSystem.IsMacOS();
		_getEnvironmentVariable = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
		_findExecutable = findExecutable ?? (cmd => FindExecutableInPath(cmd, _getEnvironmentVariable, _isWindows));
	}

	public static IReadOnlyList<string> ParseCommandLine(string? commandLine)
	{
		if (string.IsNullOrWhiteSpace(commandLine))
		{
			return Array.Empty<string>();
		}

		var tokens = new List<string>();
		var current = new StringBuilder();
		var hasToken = false;
		var inSingleQuotes = false;
		var inDoubleQuotes = false;

		for (var i = 0; i < commandLine.Length; i++)
		{
			var c = commandLine[i];

			if (inSingleQuotes)
			{
				if (c == '\'')
				{
					inSingleQuotes = false;
				}
				else
				{
					current.Append(c);
				}

				continue;
			}

			if (inDoubleQuotes)
			{
				if (c == '\\' && i + 1 < commandLine.Length && (commandLine[i + 1] == '"' || commandLine[i + 1] == '\\'))
				{
					current.Append(commandLine[++i]);
				}
				else if (c == '"')
				{
					inDoubleQuotes = false;
				}
				else
				{
					current.Append(c);
				}

				continue;
			}

			if (char.IsWhiteSpace(c))
			{
				if (hasToken)
				{
					tokens.Add(current.ToString());
					current.Clear();
					hasToken = false;
				}

				continue;
			}

			hasToken = true;
			if (c == '\'')
			{
				inSingleQuotes = true;
			}
			else if (c == '"')
			{
				inDoubleQuotes = true;
			}
			else
			{
				current.Append(c);
			}
		}

		if (hasToken)
		{
			tokens.Add(current.ToString());
		}

		return tokens;
	}

	public static string FormatExecutableForCommandLine(string executablePath)
	{
		if (string.IsNullOrEmpty(executablePath))
		{
			return string.Empty;
		}

		var needsQuoting = false;
		foreach (var c in executablePath)
		{
			if (char.IsWhiteSpace(c) || c == '\'' || c == '"')
			{
				needsQuoting = true;
				break;
			}
		}

		if (!needsQuoting)
		{
			return executablePath;
		}

		var sb = new StringBuilder(executablePath.Length + 4);
		sb.Append('"');
		foreach (var c in executablePath)
		{
			if (c == '\\' || c == '"')
			{
				sb.Append('\\');
			}

			sb.Append(c);
		}
		sb.Append('"');
		return sb.ToString();
	}

	public static string? ResolveCommand(
		string? configuredCommand,
		Func<string, string?> getEnvironmentVariable,
		bool isWindows)
	{
		if (!string.IsNullOrWhiteSpace(configuredCommand))
		{
			return configuredCommand.Trim();
		}

		if (!isWindows)
		{
			var visual = getEnvironmentVariable("VISUAL");
			if (!string.IsNullOrWhiteSpace(visual))
			{
				return visual.Trim();
			}

			var editor = getEnvironmentVariable("EDITOR");
			if (!string.IsNullOrWhiteSpace(editor))
			{
				return editor.Trim();
			}
		}

		return null;
	}

	public static bool IsTerminalEditor(string executable, IReadOnlyList<string> arguments)
	{
		if (string.IsNullOrWhiteSpace(executable))
		{
			return false;
		}

		var name = GetExecutableBaseName(executable);
		if (KnownTerminalEditors.Contains(name))
		{
			return true;
		}

		if (string.Equals(name, "emacs", StringComparison.OrdinalIgnoreCase))
		{
			return arguments.Any(a => a is "-nw" or "--no-window-system" or "-t");
		}

		if (string.Equals(name, "emacsclient", StringComparison.OrdinalIgnoreCase))
		{
			return arguments.Any(a => a is "-t" or "-nw" or "--tty");
		}

		return false;
	}

	public static ProcessStartInfo BuildEditStartInfo(
		string filePath,
		string commandLine,
		bool isWindows,
		bool isMacOs)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
		ArgumentException.ThrowIfNullOrWhiteSpace(commandLine);

		var tokens = ParseCommandLine(commandLine);
		if (tokens.Count == 0 || string.IsNullOrWhiteSpace(tokens[0]))
		{
			throw new InvalidOperationException("External editor command is empty.");
		}

		var workingDirectory = ShellFileOpener.GetParentDirectory(filePath, isWindows);
		var executable = tokens[0];

		if (isMacOs && IsMacAppBundle(executable))
		{
			return BuildMacAppStartInfo(filePath, executable, tokens, workingDirectory);
		}

		var startInfo = new ProcessStartInfo
		{
			FileName = executable,
			UseShellExecute = false,
			WorkingDirectory = workingDirectory,
		};

		var substitutedPlaceholder = false;
		for (var i = 1; i < tokens.Count; i++)
		{
			var token = tokens[i];
			if (token.Contains("{file}", StringComparison.Ordinal))
			{
				startInfo.ArgumentList.Add(token.Replace("{file}", filePath, StringComparison.Ordinal));
				substitutedPlaceholder = true;
			}
			else
			{
				startInfo.ArgumentList.Add(token);
			}
		}

		if (!substitutedPlaceholder)
		{
			startInfo.ArgumentList.Add(filePath);
		}

		return startInfo;
	}

	public static ProcessStartInfo? TryBuildUnixTerminalStartInfo(
		ProcessStartInfo editorStartInfo,
		Func<string, string?> getEnvironmentVariable,
		Func<string, string?> findExecutable)
	{
		ArgumentNullException.ThrowIfNull(editorStartInfo);
		ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
		ArgumentNullException.ThrowIfNull(findExecutable);

		var fromEnv = TryBuildTerminalStartInfoFromCommand(
			editorStartInfo,
			getEnvironmentVariable("TERMINAL"),
			findExecutable);
		if (fromEnv is not null)
		{
			return fromEnv;
		}

		foreach (var candidate in UnixTerminalCandidates)
		{
			var resolved = findExecutable(candidate);
			if (string.IsNullOrWhiteSpace(resolved))
			{
				continue;
			}

			return BuildTerminalWrapperStartInfo(resolved, Array.Empty<string>(), editorStartInfo);
		}

		return null;
	}

	public static string QuotePosixSingle(string value) =>
		"'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

	public static string BuildMacTerminalCommandScript(ProcessStartInfo editorStartInfo, string scriptPath)
	{
		ArgumentNullException.ThrowIfNull(editorStartInfo);
		ArgumentException.ThrowIfNullOrWhiteSpace(scriptPath);

		var sb = new StringBuilder();
		sb.AppendLine("#!/bin/sh");
		sb.Append("rm -f -- ").AppendLine(QuotePosixSingle(scriptPath));
		if (!string.IsNullOrWhiteSpace(editorStartInfo.WorkingDirectory))
		{
			sb.Append("cd -- ").Append(QuotePosixSingle(editorStartInfo.WorkingDirectory)).AppendLine(" || exit 1");
		}

		sb.Append("exec ").Append(QuotePosixSingle(editorStartInfo.FileName));
		foreach (var arg in editorStartInfo.ArgumentList)
		{
			sb.Append(' ').Append(QuotePosixSingle(arg));
		}
		sb.AppendLine();
		return sb.ToString();
	}

	public static string? FindExecutableInPath(
		string command,
		Func<string, string?> getEnvironmentVariable,
		bool isWindows)
	{
		if (string.IsNullOrWhiteSpace(command))
		{
			return null;
		}

		var pathSeparators = isWindows ? new[] { '/', '\\', ':' } : new[] { '/' };
		if (command.IndexOfAny(pathSeparators) >= 0)
		{
			return IsExecutableFile(command, isWindows) ? command : null;
		}

		var pathEnv = getEnvironmentVariable("PATH");
		if (string.IsNullOrWhiteSpace(pathEnv))
		{
			return null;
		}

		var extensions = isWindows && !Path.HasExtension(command)
			? GetWindowsPathExtensions(getEnvironmentVariable)
			: [string.Empty];

		var separator = isWindows ? ';' : ':';
		foreach (var rawDir in pathEnv.Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
		{
			foreach (var ext in extensions)
			{
				var candidate = Path.Combine(rawDir, command + ext);
				if (IsExecutableFile(candidate, isWindows))
				{
					return candidate;
				}
			}

			if (isWindows && !Path.HasExtension(command))
			{
				var bareCandidate = Path.Combine(rawDir, command);
				if (IsExecutableFile(bareCandidate, isWindows))
				{
					return bareCandidate;
				}
			}
		}

		return null;
	}

	public async Task EditAsync(
		string filePath,
		string? configuredCommand,
		bool runInTerminal = false,
		CancellationToken cancellationToken = default)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
		if (!File.Exists(filePath))
		{
			throw new FileNotFoundException($"The file '{filePath}' does not exist.", filePath);
		}

		var resolved = ResolveCommand(configuredCommand, _getEnvironmentVariable, _isWindows);
		if (resolved is null)
		{
			await ShellFileOpener.Default.OpenAsync(filePath, cancellationToken).ConfigureAwait(false);
			return;
		}

		var editorStartInfo = BuildEditStartInfo(filePath, resolved, _isWindows, _isMacOs);
		var needsTerminal = runInTerminal || IsTerminalEditor(editorStartInfo.FileName, editorStartInfo.ArgumentList);
		var displayName = Path.GetFileName(filePath);

		if (!needsTerminal)
		{
			await ShellFileOpener.RunAndWatchExitAsync(
				editorStartInfo,
				displayName,
				ShellFileOpener.DefaultEarlyExitWindow,
				cancellationToken,
				interactiveConsole: false).ConfigureAwait(false);
			return;
		}

		if (_isWindows)
		{
			await ShellFileOpener.RunAndWatchExitAsync(
				editorStartInfo,
				displayName,
				ShellFileOpener.DefaultEarlyExitWindow,
				cancellationToken,
				interactiveConsole: true).ConfigureAwait(false);
			return;
		}

		if (_findExecutable(editorStartInfo.FileName) is null)
		{
			throw new FileNotFoundException(
				$"Could not find external editor '{editorStartInfo.FileName}'.",
				editorStartInfo.FileName);
		}

		if (_isMacOs)
		{
			var terminalFromEnv = TryBuildTerminalStartInfoFromCommand(
				editorStartInfo,
				_getEnvironmentVariable("TERMINAL"),
				_findExecutable);
			if (terminalFromEnv is not null)
			{
				await ShellFileOpener.RunAndWatchExitAsync(
					terminalFromEnv,
					displayName,
					ShellFileOpener.DefaultEarlyExitWindow,
					cancellationToken,
					interactiveConsole: false).ConfigureAwait(false);
				return;
			}

			var scriptPath = Path.Combine(
				Path.GetTempPath(),
				$"crabcommander-edit-{Guid.NewGuid():N}.command");
			var scriptContent = BuildMacTerminalCommandScript(editorStartInfo, scriptPath);
			await File.WriteAllTextAsync(scriptPath, scriptContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken)
				.ConfigureAwait(false);
			try
			{
				if (!OperatingSystem.IsWindows())
				{
					File.SetUnixFileMode(
						scriptPath,
						UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
				}

				var macTerminalStartInfo = new ProcessStartInfo
				{
					FileName = "open",
					UseShellExecute = false,
					WorkingDirectory = editorStartInfo.WorkingDirectory,
				};
				macTerminalStartInfo.ArgumentList.Add("-a");
				macTerminalStartInfo.ArgumentList.Add("Terminal");
				macTerminalStartInfo.ArgumentList.Add("--");
				macTerminalStartInfo.ArgumentList.Add(scriptPath);

				await ShellFileOpener.RunAndWatchExitAsync(
					macTerminalStartInfo,
					displayName,
					ShellFileOpener.DefaultEarlyExitWindow,
					cancellationToken,
					interactiveConsole: false).ConfigureAwait(false);
				return;
			}
			catch
			{
				try { File.Delete(scriptPath); } catch { }
				throw;
			}
		}

		var unixTerminalStartInfo = TryBuildUnixTerminalStartInfo(
			editorStartInfo,
			_getEnvironmentVariable,
			_findExecutable);
		if (unixTerminalStartInfo is null)
		{
			throw new InvalidOperationException(
				$"'{editorStartInfo.FileName}' is a terminal editor, but no terminal emulator was found. Set $TERMINAL or configure a GUI editor in Settings (F9).");
		}

		await ShellFileOpener.RunAndWatchExitAsync(
			unixTerminalStartInfo,
			displayName,
			ShellFileOpener.DefaultEarlyExitWindow,
			cancellationToken,
			interactiveConsole: false).ConfigureAwait(false);
	}

	private static ProcessStartInfo BuildMacAppStartInfo(
		string filePath,
		string executable,
		IReadOnlyList<string> tokens,
		string workingDirectory)
	{
		var waitForApp = false;
		var substitutedInsideArg = false;
		var extraArgs = new List<string>();

		for (var i = 1; i < tokens.Count; i++)
		{
			var token = tokens[i];
			if (string.Equals(token, "{file}", StringComparison.Ordinal))
			{
				continue;
			}

			if (token.Contains("{file}", StringComparison.Ordinal))
			{
				extraArgs.Add(token.Replace("{file}", filePath, StringComparison.Ordinal));
				substitutedInsideArg = true;
			}
			else if (string.Equals(token, "-w", StringComparison.Ordinal) ||
			         string.Equals(token, "--wait", StringComparison.Ordinal))
			{
				waitForApp = true;
			}
			else
			{
				extraArgs.Add(token);
			}
		}

		var appStartInfo = new ProcessStartInfo
		{
			FileName = "open",
			UseShellExecute = false,
			WorkingDirectory = workingDirectory,
		};
		if (waitForApp)
		{
			appStartInfo.ArgumentList.Add("-W");
		}
		appStartInfo.ArgumentList.Add("-a");
		appStartInfo.ArgumentList.Add(executable);

		if (extraArgs.Count == 0)
		{
			appStartInfo.ArgumentList.Add("--");
			appStartInfo.ArgumentList.Add(filePath);
		}
		else if (substitutedInsideArg)
		{
			appStartInfo.ArgumentList.Add("--args");
			foreach (var arg in extraArgs)
			{
				appStartInfo.ArgumentList.Add(arg);
			}
		}
		else
		{
			appStartInfo.ArgumentList.Add(filePath.StartsWith('-') ? "./" + filePath : filePath);
			appStartInfo.ArgumentList.Add("--args");
			foreach (var arg in extraArgs)
			{
				appStartInfo.ArgumentList.Add(arg);
			}
		}

		return appStartInfo;
	}

	private static bool IsMacAppBundle(string executable)
	{
		var trimmed = executable.TrimEnd('/', '\\');
		if (trimmed.Length == 0)
		{
			return false;
		}

		var lastSep = trimmed.LastIndexOfAny(['/', '\\']);
		var name = lastSep >= 0 ? trimmed[(lastSep + 1)..] : trimmed;
		return name.Length > 4 && name.EndsWith(".app", StringComparison.OrdinalIgnoreCase);
	}

	private static string GetExecutableBaseName(string executable)
	{
		var trimmed = executable.TrimEnd('/', '\\');
		var lastSep = trimmed.LastIndexOfAny(['/', '\\']);
		var name = lastSep >= 0 ? trimmed[(lastSep + 1)..] : trimmed;

		foreach (var suffix in new[] { ".exe", ".cmd", ".bat" })
		{
			if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && name.Length > suffix.Length)
			{
				name = name[..^suffix.Length];
				break;
			}
		}

		return name;
	}

	private static ProcessStartInfo? TryBuildTerminalStartInfoFromCommand(
		ProcessStartInfo editorStartInfo,
		string? terminalCommand,
		Func<string, string?> findExecutable)
	{
		if (string.IsNullOrWhiteSpace(terminalCommand))
		{
			return null;
		}

		var tokens = ParseCommandLine(terminalCommand);
		if (tokens.Count == 0 || string.IsNullOrWhiteSpace(tokens[0]))
		{
			return null;
		}

		var resolved = findExecutable(tokens[0]);
		if (string.IsNullOrWhiteSpace(resolved))
		{
			return null;
		}

		return BuildTerminalWrapperStartInfo(resolved, tokens.Skip(1).ToArray(), editorStartInfo);
	}

	private static ProcessStartInfo BuildTerminalWrapperStartInfo(
		string terminalExecutable,
		IReadOnlyList<string> terminalArgs,
		ProcessStartInfo editorStartInfo)
	{
		var startInfo = new ProcessStartInfo
		{
			FileName = terminalExecutable,
			UseShellExecute = false,
			WorkingDirectory = editorStartInfo.WorkingDirectory,
		};

		foreach (var arg in terminalArgs)
		{
			startInfo.ArgumentList.Add(arg);
		}

		var baseName = GetExecutableBaseName(terminalExecutable);
		var lastArg = terminalArgs.Count > 0 ? terminalArgs[^1] : null;

		if (string.Equals(baseName, "gnome-terminal", StringComparison.OrdinalIgnoreCase) ||
		    string.Equals(baseName, "kgx", StringComparison.OrdinalIgnoreCase) ||
		    string.Equals(baseName, "kitty", StringComparison.OrdinalIgnoreCase) ||
		    string.Equals(baseName, "foot", StringComparison.OrdinalIgnoreCase))
		{
			if (!string.Equals(lastArg, "--", StringComparison.Ordinal))
			{
				startInfo.ArgumentList.Add("--");
			}
		}
		else if (string.Equals(baseName, "xfce4-terminal", StringComparison.OrdinalIgnoreCase) ||
		         string.Equals(baseName, "mate-terminal", StringComparison.OrdinalIgnoreCase))
		{
			if (!string.Equals(lastArg, "-x", StringComparison.Ordinal) &&
			    !string.Equals(lastArg, "-e", StringComparison.Ordinal))
			{
				startInfo.ArgumentList.Add("-x");
			}
		}
		else if (string.Equals(baseName, "wezterm", StringComparison.OrdinalIgnoreCase))
		{
			var hasStart = terminalArgs.Any(a => string.Equals(a, "start", StringComparison.Ordinal));
			if (!hasStart)
			{
				startInfo.ArgumentList.Add("start");
			}

			if (!string.Equals(lastArg, "--", StringComparison.Ordinal))
			{
				startInfo.ArgumentList.Add("--");
			}
		}
		else
		{
			if (!string.Equals(lastArg, "-e", StringComparison.Ordinal) &&
			    !string.Equals(lastArg, "-x", StringComparison.Ordinal) &&
			    !string.Equals(lastArg, "--", StringComparison.Ordinal))
			{
				startInfo.ArgumentList.Add("-e");
			}
		}

		startInfo.ArgumentList.Add(editorStartInfo.FileName);
		foreach (var arg in editorStartInfo.ArgumentList)
		{
			startInfo.ArgumentList.Add(arg);
		}

		return startInfo;
	}

	private static string[] GetWindowsPathExtensions(Func<string, string?> getEnvironmentVariable)
	{
		var pathext = getEnvironmentVariable("PATHEXT");
		if (string.IsNullOrWhiteSpace(pathext))
		{
			return [".COM", ".EXE", ".BAT", ".CMD"];
		}

		return pathext.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
	}

	private static bool IsExecutableFile(string path, bool isWindows)
	{
		if (!File.Exists(path))
		{
			return false;
		}

		if (isWindows || OperatingSystem.IsWindows())
		{
			return true;
		}

		try
		{
			var mode = File.GetUnixFileMode(path);
			return (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
		}
		catch (PlatformNotSupportedException)
		{
			return true;
		}
		catch
		{
			return false;
		}
	}
}
