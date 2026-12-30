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
using System.Collections.ObjectModel;
using System.Globalization;
using System.Reactive;
using CrabCommander.Common.Security;
using CrabCommander.Common.Settings;
using HanumanInstitute.MvvmDialogs;
using ReactiveUI;

namespace CrabCommander.UI.ViewModels;

/// <summary>
/// Lists SSH host keys pinned in CrabCommander's settings database and lets the user forget
/// rotated or rebuilt server keys.
/// </summary>
public sealed class TrustedHostsViewModel : ViewModelBase, IModalDialogViewModel, ICloseable
{
	private readonly TrustedHostKeyStore _store;
	private readonly string? _highlightHost;
	private readonly int? _highlightPort;

	public TrustedHostsViewModel(
		TrustedHostKeyStore store,
		string? highlightHost = null,
		int? highlightPort = null)
	{
		_store = store ?? throw new ArgumentNullException(nameof(store));
		_highlightHost = string.IsNullOrWhiteSpace(highlightHost)
			? null
			: TrustedHostKeyStore.NormalizeHost(highlightHost);
		_highlightPort = highlightPort;

		Entries = new ObservableCollection<TrustedHostKeyRowViewModel>();
		ForgetAllCommand = ReactiveCommand.Create(ForgetAll);
		CloseCommand = ReactiveCommand.Create(Close);

		Reload();
	}

	public ObservableCollection<TrustedHostKeyRowViewModel> Entries { get; }

	public bool HasEntries => Entries.Count > 0;

	public bool IsEmpty => Entries.Count == 0;

	public bool AnyForgotten
	{
		get;
		private set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public string StatusMessage
	{
		get;
		private set => this.RaiseAndSetIfChanged(ref field, value);
	} = string.Empty;

	public bool? DialogResult { get; set; }

	public event EventHandler? RequestClose;

	public ReactiveCommand<Unit, Unit> ForgetAllCommand { get; }

	public ReactiveCommand<Unit, Unit> CloseCommand { get; }

	public void Reload()
	{
		Entries.Clear();
		try
		{
			foreach (var entry in _store.GetAll())
			{
				var highlighted = _highlightHost is not null
					&& string.Equals(entry.Host, _highlightHost, StringComparison.Ordinal)
					&& (!_highlightPort.HasValue || entry.Port == _highlightPort.Value);
				Entries.Add(new TrustedHostKeyRowViewModel(entry, highlighted, ForgetEntry));
			}
			StatusMessage = string.Empty;
		}
		catch (Exception ex)
		{
			StatusMessage = ex.Message;
		}

		RaiseCounts();
	}

	private void ForgetEntry(TrustedHostKeyRowViewModel row)
	{
		if (_store.Forget(row.Host, row.Port, row.KeyType) > 0)
		{
			AnyForgotten = true;
		}
		Entries.Remove(row);
		RaiseCounts();
	}

	private void ForgetAll()
	{
		if (_store.ForgetAll() > 0)
		{
			AnyForgotten = true;
		}
		Entries.Clear();
		RaiseCounts();
	}

	private void RaiseCounts()
	{
		this.RaisePropertyChanged(nameof(HasEntries));
		this.RaisePropertyChanged(nameof(IsEmpty));
	}

	private void Close()
	{
		DialogResult = true;
		RequestClose?.Invoke(this, EventArgs.Empty);
	}
}

public sealed class TrustedHostKeyRowViewModel : ViewModelBase
{
	public TrustedHostKeyRowViewModel(
		TrustedSshHostKeyEntry entry,
		bool isHighlighted,
		Action<TrustedHostKeyRowViewModel> forget)
	{
		Host = entry.Host;
		Port = entry.Port;
		KeyType = entry.KeyType;
		FingerprintSha256 = entry.FingerprintSha256;
		FirstSeenUtcText = entry.FirstSeenUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
		LastVerifiedUtcText = entry.LastVerifiedUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
		IsHighlighted = isHighlighted;
		ForgetCommand = ReactiveCommand.Create(() => forget(this));
	}

	public string Host { get; }

	public int Port { get; }

	public string EndpointDisplay => $"{Host}:{Port}";

	public string KeyType { get; }

	public string FingerprintSha256 { get; }

	public string FirstSeenUtcText { get; }

	public string LastVerifiedUtcText { get; }

	public bool IsHighlighted { get; }

	public ReactiveCommand<Unit, Unit> ForgetCommand { get; }
}
