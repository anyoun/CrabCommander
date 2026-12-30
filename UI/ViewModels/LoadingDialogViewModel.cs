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
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Reactive;
using System.Threading;
using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;
using CrabCommander.Common.Security;
using CrabCommander.UI.Themes;
using HanumanInstitute.MvvmDialogs;
using ReactiveUI;

namespace CrabCommander.UI.ViewModels;

public enum LoadingStepState
{
	Pending,
	InProgress,
	Completed,
	Skipped,
	Failed,
}

/// <summary>One named stage displayed inside <see cref="LoadingDialogViewModel"/>.</summary>
public sealed class LoadingStepViewModel : ViewModelBase
{
	private readonly IBrush _completedBrush;
	private readonly IBrush _failedBrush;
	private readonly IBrush _secondaryForeground;
	private string _detail;
	private LoadingStepState _state;

	public LoadingStepViewModel(
		string id,
		string label,
		string? detail = null,
		LoadingStepState initialState = LoadingStepState.Pending,
		IBrush? primaryForeground = null,
		IBrush? secondaryForeground = null,
		IBrush? accentBrush = null,
		IBrush? completedBrush = null,
		IBrush? failedBrush = null)
	{
		Id = id;
		Label = label;
		_detail = detail ?? string.Empty;
		_state = initialState;
		PrimaryForeground = primaryForeground ?? Brushes.Black;
		_secondaryForeground = secondaryForeground ?? Brushes.Gray;
		AccentBrush = accentBrush ?? Brushes.DodgerBlue;
		_completedBrush = completedBrush ?? Brushes.Green;
		_failedBrush = failedBrush ?? Brushes.Red;
	}

	public string Id { get; }

	public string Label { get; }

	public IBrush PrimaryForeground { get; }

	public IBrush SecondaryForeground => _secondaryForeground;

	public IBrush AccentBrush { get; }

	public string Detail
	{
		get => _detail;
		internal set
		{
			var next = value ?? string.Empty;
			if (_detail == next)
			{
				return;
			}

			this.RaiseAndSetIfChanged(ref _detail, next);
			this.RaisePropertyChanged(nameof(HasDetail));
		}
	}

	public bool HasDetail => !string.IsNullOrWhiteSpace(_detail);

	public LoadingStepState State
	{
		get => _state;
		internal set
		{
			if (_state == value)
			{
				return;
			}

			this.RaiseAndSetIfChanged(ref _state, value);
			this.RaisePropertyChanged(nameof(IsPending));
			this.RaisePropertyChanged(nameof(IsInProgress));
			this.RaisePropertyChanged(nameof(IsCompleted));
			this.RaisePropertyChanged(nameof(IsSkipped));
			this.RaisePropertyChanged(nameof(IsFailed));
			this.RaisePropertyChanged(nameof(StatusGlyph));
			this.RaisePropertyChanged(nameof(StatusBrush));
		}
	}

	public bool IsPending => _state == LoadingStepState.Pending;
	public bool IsInProgress => _state == LoadingStepState.InProgress;
	public bool IsCompleted => _state == LoadingStepState.Completed;
	public bool IsSkipped => _state == LoadingStepState.Skipped;
	public bool IsFailed => _state == LoadingStepState.Failed;

	public string StatusGlyph => _state switch
	{
		LoadingStepState.Completed => "✓",
		LoadingStepState.Skipped => "–",
		LoadingStepState.Failed => "✕",
		LoadingStepState.InProgress => string.Empty,
		_ => "○",
	};

	public IBrush StatusBrush => _state switch
	{
		LoadingStepState.Completed => _completedBrush,
		LoadingStepState.Failed => _failedBrush,
		_ => _secondaryForeground,
	};
}

/// <summary>
/// Modal progress dialog displaying a 16:9 animation stage above step-by-step connection stages
/// and a Cancel button wired to a shared <see cref="CancellationToken"/>, styled after the active
/// <see cref="FileViewTheme"/>.
/// </summary>
public sealed class LoadingDialogViewModel : ViewModelBase, IModalDialogViewModel, ICloseable, IDisposable
{
	private readonly CancellationTokenSource _cts = new();
	private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
	private readonly DispatcherTimer? _elapsedTimer;
	private string _headline;
	private string _statusNote = string.Empty;
	private string _securitySummary = string.Empty;
	private ConnectionCryptoSeverity _securitySeverity = ConnectionCryptoSeverity.None;
	private string _elapsedText = "0.0s";
	private bool _isRunning = true;
	private bool _isFinished;
	private bool _isCancelled;
	private bool _canCancel = true;
	private bool _disposed;

	public LoadingDialogViewModel(
		string title,
		string headline,
		IEnumerable<(string Id, string Label, string? Detail)> steps,
		FileViewTheme? theme = null)
	{
		Title = title;
		_headline = headline;
		Theme = theme ?? FileViewTheme.Default;

		var activeBg = ParseColor(Theme.ActiveBackground, Colors.White);
		var inactiveBg = ParseColor(Theme.InactiveBackground, Color.Parse("#D3D3D3"));
		var activeFg = ParseColor(Theme.ActiveForeground, Colors.Black);
		var inactiveFg = ParseColor(Theme.InactiveForeground, Color.Parse("#525252"));
		var cursorBg = ParseColor(Theme.CursorBackground, Color.Parse("#B8E4FA"));
		var cursorOutline = ParseColor(Theme.CursorOutline, Color.Parse("#005A8D"));

		IsDarkTheme = RelativeLuminance(activeBg) < 0.5;

		WindowBackground = new SolidColorBrush(activeBg);
		CardBackground = new SolidColorBrush(inactiveBg);
		CardBorder = new SolidColorBrush(WithAlpha(inactiveFg, 0x44));

		var stageColor = ShiftColor(inactiveBg, IsDarkTheme ? -0.18 : -0.08);
		StageBackground = new SolidColorBrush(stageColor);
		StageBorder = new SolidColorBrush(WithAlpha(cursorOutline, 0x66));
		HaloBackground = new SolidColorBrush(WithAlpha(cursorBg, 0x66));
		HaloBorder = new SolidColorBrush(WithAlpha(cursorOutline, 0x77));

		PrimaryForeground = new SolidColorBrush(activeFg);
		SecondaryForeground = new SolidColorBrush(inactiveFg);
		AccentBrush = new SolidColorBrush(cursorOutline);
		ProgressTrackBrush = new SolidColorBrush(WithAlpha(inactiveFg, 0x33));
		CompletedBrush = new SolidColorBrush(Color.Parse(IsDarkTheme ? "#66BB6A" : "#2E7D32"));
		WarningBrush = new SolidColorBrush(Color.Parse(IsDarkTheme ? "#D4A056" : "#A66A19"));
		FailedBrush = new SolidColorBrush(Color.Parse(IsDarkTheme ? "#FF6B6B" : "#C62828"));
		CancelBackground = new SolidColorBrush(inactiveBg);
		CancelBorder = new SolidColorBrush(WithAlpha(inactiveFg, 0x70));

		Steps = new ObservableCollection<LoadingStepViewModel>(
			steps.Select(s => new LoadingStepViewModel(
				s.Id,
				s.Label,
				s.Detail,
				LoadingStepState.Pending,
				PrimaryForeground,
				SecondaryForeground,
				AccentBrush,
				CompletedBrush,
				FailedBrush)));

		CancelCommand = ReactiveCommand.Create(RequestCancel);

		if (Application.Current is not null)
		{
			_elapsedTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, _) =>
			{
				if (!_isFinished)
				{
					ElapsedText = $"{_stopwatch.Elapsed.TotalSeconds:0.0}s";
				}
			});
			_elapsedTimer.Start();
		}
	}

	public string Title { get; }

	public FileViewTheme Theme { get; }

	public bool IsDarkTheme { get; }

	public IBrush WindowBackground { get; }
	public IBrush CardBackground { get; }
	public IBrush CardBorder { get; }
	public IBrush StageBackground { get; }
	public IBrush StageBorder { get; }
	public IBrush HaloBackground { get; }
	public IBrush HaloBorder { get; }
	public IBrush PrimaryForeground { get; }
	public IBrush SecondaryForeground { get; }
	public IBrush AccentBrush { get; }
	public IBrush ProgressTrackBrush { get; }
	public IBrush CompletedBrush { get; }
	public IBrush WarningBrush { get; }
	public IBrush FailedBrush { get; }
	public IBrush CancelBackground { get; }
	public IBrush CancelBorder { get; }

	public string Headline
	{
		get => _headline;
		set => this.RaiseAndSetIfChanged(ref _headline, value);
	}

	public string StatusNote
	{
		get => _statusNote;
		set
		{
			if (_statusNote == value)
			{
				return;
			}

			this.RaiseAndSetIfChanged(ref _statusNote, value);
			this.RaisePropertyChanged(nameof(HasStatusNote));
		}
	}

	public bool HasStatusNote => !string.IsNullOrWhiteSpace(_statusNote);

	public string SecuritySummary
	{
		get => _securitySummary;
		private set
		{
			if (_securitySummary == value)
			{
				return;
			}

			this.RaiseAndSetIfChanged(ref _securitySummary, value);
			this.RaisePropertyChanged(nameof(HasSecuritySummary));
		}
	}

	public bool HasSecuritySummary => !string.IsNullOrWhiteSpace(_securitySummary);

	public ConnectionCryptoSeverity SecuritySeverity
	{
		get => _securitySeverity;
		private set
		{
			if (_securitySeverity == value)
			{
				return;
			}

			this.RaiseAndSetIfChanged(ref _securitySeverity, value);
			this.RaisePropertyChanged(nameof(SecurityIconGlyph));
			this.RaisePropertyChanged(nameof(SecurityForeground));
		}
	}

	public string SecurityIconGlyph => _securitySeverity switch
	{
		ConnectionCryptoSeverity.NonPqcWarning or ConnectionCryptoSeverity.P256Danger => "\uf071",
		_ => "\uf132",
	};

	public IBrush SecurityForeground => _securitySeverity switch
	{
		ConnectionCryptoSeverity.NonPqcWarning => WarningBrush,
		ConnectionCryptoSeverity.P256Danger => FailedBrush,
		_ => SecondaryForeground,
	};

	public void SetSecuritySummary(string? text, ConnectionCryptoSeverity severity = ConnectionCryptoSeverity.None)
	{
		RunOnUi(() =>
		{
			if (_isFinished)
			{
				return;
			}

			SecuritySummary = text ?? string.Empty;
			SecuritySeverity = severity;
		});
	}

	public string ElapsedText
	{
		get => _elapsedText;
		private set => this.RaiseAndSetIfChanged(ref _elapsedText, value);
	}

	public bool IsRunning
	{
		get => _isRunning;
		private set => this.RaiseAndSetIfChanged(ref _isRunning, value);
	}

	public bool IsFinished
	{
		get => _isFinished;
		private set => this.RaiseAndSetIfChanged(ref _isFinished, value);
	}

	public bool IsCancelled
	{
		get => _isCancelled;
		private set => this.RaiseAndSetIfChanged(ref _isCancelled, value);
	}

	public bool CanCancel
	{
		get => _canCancel;
		private set => this.RaiseAndSetIfChanged(ref _canCancel, value);
	}

	public ObservableCollection<LoadingStepViewModel> Steps { get; }

	public CancellationToken CancellationToken => _cts.Token;

	public bool? DialogResult { get; set; }

	public event EventHandler? RequestClose;

	public ReactiveCommand<Unit, Unit> CancelCommand { get; }

	public void StartStep(string id, string? detail = null, string? headline = null)
	{
		RunOnUi(() =>
		{
			if (_isFinished)
			{
				return;
			}

			if (!string.IsNullOrWhiteSpace(headline))
			{
				Headline = headline;
			}

			var step = FindStep(id);
			if (step is null)
			{
				return;
			}

			step.State = LoadingStepState.InProgress;
			if (detail is not null)
			{
				step.Detail = detail;
			}
		});
	}

	public void UpdateStepDetail(string id, string? detail)
	{
		RunOnUi(() =>
		{
			if (_isFinished)
			{
				return;
			}

			var step = FindStep(id);
			if (step is not null && detail is not null)
			{
				step.Detail = detail;
			}
		});
	}

	public void CompleteStep(string id, string? detail = null)
	{
		RunOnUi(() =>
		{
			var step = FindStep(id);
			if (step is null)
			{
				return;
			}

			step.State = LoadingStepState.Completed;
			if (detail is not null)
			{
				step.Detail = detail;
			}
		});
	}

	public void SkipStep(string id, string? detail = null)
	{
		RunOnUi(() =>
		{
			var step = FindStep(id);
			if (step is null)
			{
				return;
			}

			step.State = LoadingStepState.Skipped;
			if (detail is not null)
			{
				step.Detail = detail;
			}
		});
	}

	public void FailStep(string id, string? detail = null)
	{
		RunOnUi(() =>
		{
			var step = FindStep(id);
			if (step is null)
			{
				return;
			}

			step.State = LoadingStepState.Failed;
			if (detail is not null)
			{
				step.Detail = detail;
			}
		});
	}

	public void RequestCancel()
	{
		if (!_disposed && !_cts.IsCancellationRequested)
		{
			_cts.Cancel();
		}

		RunOnUi(() =>
		{
			if (_isFinished)
			{
				return;
			}

			IsCancelled = true;
			CanCancel = false;
			StatusNote = "Cancelling...";
		});
	}

	public void Finish(bool succeeded)
	{
		RunOnUi(() =>
		{
			if (_isFinished)
			{
				return;
			}

			_stopwatch.Stop();
			_elapsedTimer?.Stop();
			ElapsedText = $"{_stopwatch.Elapsed.TotalSeconds:0.0}s";
			IsRunning = false;
			IsFinished = true;
			CanCancel = false;
			DialogResult = succeeded;
			RequestClose?.Invoke(this, EventArgs.Empty);
		});
	}

	private LoadingStepViewModel? FindStep(string id) =>
		Steps.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.Ordinal));

	private void RunOnUi(Action action)
	{
		if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
		{
			action();
		}
		else
		{
			Dispatcher.UIThread.Post(action);
		}
	}

	private static Color ParseColor(string? value, Color fallback) =>
		Color.TryParse(value, out var parsed) ? parsed : fallback;

	private static Color WithAlpha(Color color, byte alpha) =>
		Color.FromArgb(alpha, color.R, color.G, color.B);

	private static Color ShiftColor(Color color, double deltaFraction)
	{
		var scale = Math.Clamp(1.0 + deltaFraction, 0.0, 2.0);
		return Color.FromArgb(
			color.A,
			(byte)Math.Clamp((int)Math.Round(color.R * scale), 0, 255),
			(byte)Math.Clamp((int)Math.Round(color.G * scale), 0, 255),
			(byte)Math.Clamp((int)Math.Round(color.B * scale), 0, 255));
	}

	private static double RelativeLuminance(Color color) =>
		(0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B) / 255.0;

	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}

		_disposed = true;
		_stopwatch.Stop();
		_elapsedTimer?.Stop();
		_cts.Dispose();
	}
}
