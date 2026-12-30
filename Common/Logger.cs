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

using System.Reactive.Subjects;
using System.Runtime.CompilerServices;

namespace CrabCommander.Common
{
	public static class LoggerFactory
	{
		private readonly static object WriteLock = new();
		private readonly static StreamWriter? LogWriter;

		/// <summary>
		/// Environment variable overriding the default OS user log directory.
		/// </summary>
		public const string LogDirEnvVar = "CRABCOMMANDER_LOG_DIR";

		/// <summary>
		/// The file every log line lands in. Named in failure messages: when a server dies during
		/// startup, what it printed is in here, and the user has no other way to find that out.
		/// </summary>
		public static string LogFilePath { get; }

		/// <summary>
		/// True when <see cref="LogFilePath"/> was opened for writing; false if the logger fell back
		/// to console/stderr-only output because the log path could not be created or opened.
		/// </summary>
		public static bool IsFileLoggingActive { get; }

		static LoggerFactory()
		{
			var logDir = ResolveDefaultLogDirectory();
			var processStem = Path.GetFileNameWithoutExtension(Environment.ProcessPath);
			var fileName = (!string.IsNullOrWhiteSpace(processStem) &&
				!string.Equals(processStem, "dotnet", StringComparison.OrdinalIgnoreCase)
				? processStem
				: AppDomain.CurrentDomain.FriendlyName) + ".log";
			LogFilePath = Path.Combine(logDir, fileName);

			try
			{
				System.IO.Directory.CreateDirectory(logDir);
				var logFile = new FileStream(LogFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
				LogWriter = new StreamWriter(logFile);
				IsFileLoggingActive = true;
			}
			catch (Exception ex)
			{
				LogWriter = null;
				IsFileLoggingActive = false;
				try
				{
					Console.Error.WriteLine($"Warning: Could not open log file '{LogFilePath}' ({ex.Message}); logging to console only.");
				}
				catch
				{
				}
			}
		}

		/// <summary>
		/// Resolves the OS-idiomatic user-writable log directory, assuming the application directory
		/// is read-only.
		/// </summary>
		public static string ResolveDefaultLogDirectory() =>
			ResolveLogDirectory(
				Environment.GetEnvironmentVariable(LogDirEnvVar),
				OperatingSystem.IsMacOS(),
				OperatingSystem.IsWindows(),
				Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
				Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
				Environment.GetEnvironmentVariable("XDG_STATE_HOME"),
				Path.GetTempPath());

		internal static string ResolveLogDirectory(
			string? envOverride,
			bool isMacOs,
			bool isWindows,
			string? userProfile,
			string? localAppData,
			string? xdgStateHome,
			string tempPath)
		{
			if (!string.IsNullOrWhiteSpace(envOverride))
			{
				return envOverride.Trim();
			}

			if (isMacOs)
			{
				var macBase = !string.IsNullOrWhiteSpace(userProfile) ? userProfile : tempPath;
				return Path.Combine(macBase, "Library", "Logs", "CrabCommander");
			}

			if (isWindows)
			{
				var winBase = !string.IsNullOrWhiteSpace(localAppData)
					? localAppData
					: !string.IsNullOrWhiteSpace(userProfile)
						? Path.Combine(userProfile, "AppData", "Local")
						: tempPath;
				return Path.Combine(winBase, "CrabCommander", "logs");
			}

			if (!string.IsNullOrWhiteSpace(xdgStateHome))
			{
				var trimmedXdg = xdgStateHome.Trim();
				if (trimmedXdg.StartsWith('/') || Path.IsPathFullyQualified(trimmedXdg))
				{
					return Path.Combine(trimmedXdg, "CrabCommander", "logs");
				}
			}

			if (!string.IsNullOrWhiteSpace(userProfile))
			{
				return Path.Combine(userProfile, ".local", "state", "CrabCommander", "logs");
			}

			return Path.Combine(tempPath, "CrabCommander", "logs");
		}

		public static ILogger CreateLogger([CallerFilePath] string name = "")
		{
			if (name.Contains(Path.DirectorySeparatorChar))
			{
				name = Path.GetFileName(name);
			}
			var logger = new LoggerInstance(name);
			logger.Events.Subscribe(e =>
			{
				var formatted = $"{DateTime.Now:yyyy-MM-dd hh:mm:ss.fff} {e.Level} [{e.Logger}] {e.Message}";
				lock (WriteLock)
				{
					LogWriter?.WriteLine(formatted);
					Console.WriteLine(formatted);
					LogWriter?.Flush();
				}
			});
			return logger;
		}
        
        private class LogEvent
        {
	        public required string Level { get; init; }
	        public required string Logger { get; init; }
	        public required string Message { get; init; }
        }

		private class LoggerInstance(string name) : ILogger
		{
			private readonly Subject<LogEvent> _eventSource = new();
			public void Debug(string message) => Log("Debug", message);
			public void Info(string message)=> Log("Info", message);
			public void Warn(string message)=> Log("Warn", message);
			public void Error(string message)=> Log("Error", message);

			public IObservable<LogEvent> Events => _eventSource;
			
			private void Log(string level, string message)
			{
				_eventSource.OnNext(new LogEvent
				{
					Logger = name,
					Level = level,
					Message = message,
				});
			}
		}
	}

	public interface ILogger
	{
		public void Debug(string message);
		public void Info(string message);
		public void Warn(string message);
		public void Error(string message);
	}
}
