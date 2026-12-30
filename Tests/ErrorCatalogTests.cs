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

using System.Net.Sockets;
using System.Security.Authentication;
using CrabCommander.Common;
using CrabCommander.Common.Security;
using CrabCommander.Common.Server;
using Grpc.Core;

namespace CrabCommander.Tests;

/// <summary>
/// Naming a failure is what makes a Retry button safe to offer, so what each exception is called
/// matters: a dropped tunnel is worth trying again, a refused path never is.
/// </summary>
public class ErrorCatalogTests
{
	[Fact]
	public void ASocketFailureIsATransportFailure() =>
		Assert.Equal(ErrorClass.Transport, ErrorCatalog.Classify(new SocketException(111)));

	[Fact]
	public void AnSshSessionFailureIsATransportFailure() =>
		Assert.Equal(
			ErrorClass.Transport,
			ErrorCatalog.Classify(new Renci.SshNet.Common.SshException("the session ended")));

	[Fact]
	public void AnSshAuthenticationFailureIsAuthentication() =>
		Assert.Equal(
			ErrorClass.Authentication,
			ErrorCatalog.Classify(new Renci.SshNet.Common.SshAuthenticationException("no key agreed")));

	[Fact]
	public void ATlsAuthenticationFailureIsProtocol() =>
		Assert.Equal(
			ErrorClass.Protocol,
			ErrorCatalog.Classify(new AuthenticationException("certificate pin rejected")));

	[Fact]
	public void AStartupExceptionUnwrapsInnerCauseOrDefaultsToServerNotListening()
	{
		Assert.Equal(
			ErrorClass.Transport,
			ErrorCatalog.Classify(new StartupException("connect timed out", new SocketException(111))));
		Assert.Equal(
			ErrorClass.ServerNotListening,
			ErrorCatalog.Classify(new StartupException("no answer")));
	}

	[Fact]
	public void AConnectWaitThatRanOutIsAServerThatNeverAnswered() =>
		Assert.Equal(ErrorClass.ServerNotListening, ErrorCatalog.Classify(new TimeoutException()));

	[Fact]
	public void ABadFrameIsAProtocolFailure() =>
		Assert.Equal(ErrorClass.Protocol, ErrorCatalog.Classify(new InvalidDataException("bad frame")));

	[Fact]
	public void ARefusedPathIsAFilesystemFailure() =>
		Assert.Equal(ErrorClass.Filesystem, ErrorCatalog.Classify(new UnauthorizedAccessException()));

	[Fact]
	public void ARpcNotFoundIsAFilesystemFailure() =>
		Assert.Equal(
			ErrorClass.Filesystem,
			ErrorCatalog.Classify(new RpcException(new Status(StatusCode.NotFound, "gone"))));

	[Fact]
	public void ARpcAlreadyExistsIsAFilesystemFailure() =>
		Assert.Equal(
			ErrorClass.Filesystem,
			ErrorCatalog.Classify(new RpcException(new Status(StatusCode.AlreadyExists, "exists"))));

	[Fact]
	public void ARpcInvalidArgumentIsAFilesystemFailure() =>
		Assert.Equal(
			ErrorClass.Filesystem,
			ErrorCatalog.Classify(new RpcException(new Status(StatusCode.InvalidArgument, "bad name"))));

	[Fact]
	public void APathAlreadyExistsExceptionIsAFilesystemFailure() =>
		Assert.Equal(
			ErrorClass.Filesystem,
			ErrorCatalog.Classify(new PathAlreadyExistsException("already exists")));

	[Fact]
	public void ARpcUnavailableIsATransportFailure() =>
		Assert.Equal(
			ErrorClass.Transport,
			ErrorCatalog.Classify(new RpcException(new Status(StatusCode.Unavailable, "reset"))));

	[Fact]
	public void ARpcResourceExhaustedIsDiskSpace() =>
		Assert.Equal(
			ErrorClass.DiskSpace,
			ErrorCatalog.Classify(new RpcException(new Status(StatusCode.ResourceExhausted, "full"))));

	[Fact]
	public void ARpcUnauthenticatedIsAnExpiredCertificate() =>
		Assert.Equal(
			ErrorClass.CertificateExpired,
			ErrorCatalog.Classify(new RpcException(new Status(StatusCode.Unauthenticated, "rejected"))));

	[Fact]
	public void AnOutOfSpaceIoFailureIsDiskSpace() =>
		Assert.Equal(
			ErrorClass.DiskSpace,
			ErrorCatalog.Classify(new IOException("No space left on device")));

	[Fact]
	public void AFailureInsideAnAggregateIsTheOneClassified() =>
		Assert.Equal(
			ErrorClass.Filesystem,
			ErrorCatalog.Classify(new AggregateException(new IOException("no such directory"))));

	[Fact]
	public void AnAggregateOfSeveralFailuresHasNoSingleName() =>
		Assert.Equal(
			ErrorClass.Unknown,
			ErrorCatalog.Classify(new AggregateException(new IOException("a"), new IOException("b"))));

	[Fact]
	public void OnlyAFailureExpectedToPassIsWorthRetrying()
	{
		Assert.True(ErrorCatalog.IsRetryable(ErrorClass.Transport));
		Assert.True(ErrorCatalog.IsRetryable(ErrorClass.ServerNotListening));
		Assert.False(ErrorCatalog.IsRetryable(ErrorClass.Filesystem));
		Assert.False(ErrorCatalog.IsRetryable(ErrorClass.DiskSpace));
		Assert.False(ErrorCatalog.IsRetryable(ErrorClass.CertificateExpired));
		Assert.False(ErrorCatalog.IsRetryable(ErrorClass.HostKeyMismatch));
		Assert.False(ErrorCatalog.IsRetryable(ErrorClass.Authentication));
		Assert.False(ErrorCatalog.IsRetryable(ErrorClass.UnsupportedEnvironment));
		Assert.False(ErrorCatalog.IsRetryable(ErrorClass.Unknown));
	}

	[Fact]
	public void APlatformNotSupportedFailureIsUnsupportedEnvironmentAndAbortsReconnect()
	{
		var ex = new PlatformNotSupportedException("Remote host requires OpenSSL 1.1.1+.");

		Assert.Equal(ErrorClass.UnsupportedEnvironment, ErrorCatalog.Classify(ex));
		Assert.Equal(ErrorClass.UnsupportedEnvironment, ErrorCatalog.Classify(new StartupException("launch failed", ex)));
		Assert.False(ErrorCatalog.IsRetryable(ErrorClass.UnsupportedEnvironment));
		Assert.Equal("this host is missing a required capability", ErrorCatalog.Name(ErrorClass.UnsupportedEnvironment));
		Assert.True(ReconnectPolicy.ShouldAbortReconnect(ex));
	}

	[Fact]
	public void AnSshHostKeyMismatchIsNotRetryable()
	{
		var ex = new SshHostKeyMismatchException(
			"prod.example.com", 22, "203.0.113.10",
			"ssh-ed25519", "SHA256:bad", "ssh-ed25519 SHA256:good",
			HostKeyMismatchSource.AppSettings, null, isRevoked: false);

		Assert.Equal(ErrorClass.HostKeyMismatch, ErrorCatalog.Classify(ex));
		Assert.False(ErrorCatalog.IsRetryable(ErrorClass.HostKeyMismatch));
		Assert.Equal("the SSH host key did not match", ErrorCatalog.Name(ErrorClass.HostKeyMismatch));
	}

	[Fact]
	public void EveryNamedClassReadsAsAReasonAfterTheMessage() =>
		Assert.Equal("the connection dropped", ErrorCatalog.Name(ErrorClass.Transport));

	[Fact]
	public void AnUnnamedClassHasNoNameToShow() => Assert.Null(ErrorCatalog.Name(ErrorClass.Unknown));

	[Fact]
	public void ARawStatusIsTheOneFailureThatArrivesUnnamed()
	{
		Assert.True(ErrorCatalog.IsUnmappedStatus(new RpcException(new Status(StatusCode.Unknown, "?"))));
		Assert.False(ErrorCatalog.IsUnmappedStatus(new IOException("named already")));
	}
}
