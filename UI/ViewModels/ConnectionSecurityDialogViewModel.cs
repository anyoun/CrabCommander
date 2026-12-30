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
using System.Reactive;
using Avalonia.Media;
using CrabCommander.Common.Security;
using HanumanInstitute.MvvmDialogs;
using ReactiveUI;

namespace CrabCommander.UI.ViewModels;

public sealed record CryptoMethodRow(string Label, string Value);

/// <summary>
/// Modal dialog showing exact negotiated cryptographic methods for the active connection
/// (both SSH tunnel and ephemeral mTLS steps when remote), opened from the status-bar security
/// icon, the non-PQC banner Details button, or the command palette.
/// </summary>
public sealed class ConnectionSecurityDialogViewModel : ViewModelBase, IModalDialogViewModel, ICloseable
{
	public ConnectionSecurityDialogViewModel(ConnectionCryptoSnapshot snapshot)
	{
		Snapshot = snapshot ?? ConnectionCryptoSnapshot.Unknown;
		CloseCommand = ReactiveCommand.Create(() =>
		{
			DialogResult = true;
			RequestClose?.Invoke(this, EventArgs.Empty);
		});

		TlsRows = BuildTlsRows(Snapshot);
		SshRows = BuildSshRows(Snapshot);
	}

	public ConnectionCryptoSnapshot Snapshot { get; }

	public bool? DialogResult { get; set; }

	public event EventHandler? RequestClose;

	public ReactiveCommand<Unit, Unit> CloseCommand { get; }

	public string Title => "Connection Security Details";

	public ConnectionCryptoSeverity Severity => Snapshot.Severity;

	public bool IsPostQuantum => Severity == ConnectionCryptoSeverity.PostQuantum;

	public bool IsNonPqcWarning => Severity == ConnectionCryptoSeverity.NonPqcWarning;

	public bool IsP256Danger => Severity == ConnectionCryptoSeverity.P256Danger;

	public bool HasWarnings => Snapshot.NonPqcReasons.Count > 0;

	public IReadOnlyList<string> Warnings => Snapshot.NonPqcReasons;

	public bool IsRemote => Snapshot.IsRemote && Snapshot.Ssh is not null;

	public bool HasTls => Snapshot.Tls is not null;

	public string IconGlyph => Severity switch
	{
		ConnectionCryptoSeverity.PostQuantum => "\uf132",
		ConnectionCryptoSeverity.NonPqcWarning or ConnectionCryptoSeverity.P256Danger => "\uf071",
		_ => "\uf05a",
	};

	public string Headline => Severity switch
	{
		ConnectionCryptoSeverity.PostQuantum => "Connection to server is encrypted (post-quantum)",
		ConnectionCryptoSeverity.NonPqcWarning => "Connection to server is encrypted (non-PQC fallback)",
		ConnectionCryptoSeverity.P256Danger => "Connection uses NIST P-256 (weakened curve)",
		_ => "No active transport encryption",
	};

	public string Subtitle => Snapshot.IsRemote
		? "Remote sessions use two encrypted layers: an SSH deployment/port-forward tunnel followed by ephemeral mutual-TLS (gRPC)."
		: Snapshot.Tls is not null
			? "Local sessions authenticate and encrypt over an ephemeral mutual-TLS (gRPC) connection."
			: "This session uses an in-process local filesystem or offline provider without a network transport.";

	public string MtlsSectionTitle => IsRemote
		? "Step 2 — Ephemeral mTLS (gRPC channel)"
		: "Ephemeral mTLS (gRPC channel)";

	public string FullReportText => Snapshot.FormatDetailedReport();

	public IReadOnlyList<CryptoMethodRow> SshRows { get; }

	public IReadOnlyList<CryptoMethodRow> TlsRows { get; }

	private static IReadOnlyList<CryptoMethodRow> BuildSshRows(ConnectionCryptoSnapshot snapshot)
	{
		if (!snapshot.IsRemote || snapshot.Ssh is null)
			return Array.Empty<CryptoMethodRow>();

		var ssh = snapshot.Ssh;
		return
		[
			new CryptoMethodRow("Key exchange", ssh.KeyExchangeAlgorithm ?? "unknown"),
			new CryptoMethodRow("Host key", $"{ssh.HostKeyAlgorithm ?? "unknown"} (classical signature; PQ SSH host keys not yet standardized)"),
			new CryptoMethodRow("Encryption (c->s / s->c)", $"{ssh.ClientEncryption ?? "unknown"} / {ssh.ServerEncryption ?? "unknown"}"),
			new CryptoMethodRow("HMAC (c->s / s->c)", $"{ssh.ClientHmac ?? "unknown"} / {ssh.ServerHmac ?? "unknown"}"),
		];
	}

	private static IReadOnlyList<CryptoMethodRow> BuildTlsRows(ConnectionCryptoSnapshot snapshot)
	{
		if (snapshot.Tls is null)
			return Array.Empty<CryptoMethodRow>();

		var tls = snapshot.Tls;
		return
		[
			new CryptoMethodRow("Transport", tls.TransportKind),
			new CryptoMethodRow("TLS protocol", tls.Protocol),
			new CryptoMethodRow("Negotiated cipher suite", tls.CipherSuite ?? "pending first heartbeat"),
			new CryptoMethodRow("TLS key exchange", tls.KeyExchangeSummary),
			new CryptoMethodRow("mTLS certificates", tls.FormatCertificateAlgorithm()),
			new CryptoMethodRow("Peer pinning", tls.CertificatePinAlgorithm),
		];
	}
}
