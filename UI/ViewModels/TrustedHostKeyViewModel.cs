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
using System.Reactive;
using CrabCommander.Common.Security;
using HanumanInstitute.MvvmDialogs;
using ReactiveUI;

namespace CrabCommander.UI.ViewModels;

/// <summary>
/// First-use SSH host-key prompt (<c>StrictHostKeyChecking=ask</c>). Shows the target host,
/// resolved IP, key type, SHA-256 fingerprint, and full public key behind an expander.
/// </summary>
public sealed class TrustedHostKeyViewModel : ViewModelBase, IModalDialogViewModel, ICloseable
{
	public TrustedHostKeyViewModel(SshHostKeyUnknownException unknown)
		: this(
			unknown.Host,
			unknown.Port,
			unknown.ResolvedIp,
			unknown.KeyType,
			unknown.FingerprintSha256,
			unknown.PublicKeyBase64)
	{
	}

	public TrustedHostKeyViewModel(
		string host,
		int port,
		string resolvedIp,
		string keyType,
		string fingerprintSha256,
		string fullKeyBase64)
	{
		Host = host;
		Port = port;
		ResolvedIp = resolvedIp;
		KeyType = keyType;
		FingerprintSha256 = fingerprintSha256;
		FullKeyBase64 = fullKeyBase64;

		TrustCommand = ReactiveCommand.Create(() => Close(true));
		RejectCommand = ReactiveCommand.Create(() => Close(false));
	}

	public string Host { get; }

	public int Port { get; }

	public string EndpointDisplay => $"{Host}:{Port}";

	public string ResolvedIp { get; }

	public string KeyType { get; }

	public string FingerprintSha256 { get; }

	public string FullKeyBase64 { get; }

	public bool? DialogResult { get; set; }

	public event EventHandler? RequestClose;

	public ReactiveCommand<Unit, Unit> TrustCommand { get; }

	public ReactiveCommand<Unit, Unit> RejectCommand { get; }

	private void Close(bool trusted)
	{
		DialogResult = trusted;
		RequestClose?.Invoke(this, EventArgs.Empty);
	}
}
