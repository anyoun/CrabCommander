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

using System.Net;
using System.Security.Cryptography;
using System.Text;
using CrabCommander.Common.Settings;
using CrabCommander.Common.Updates;
using Xunit;

namespace CrabCommander.Tests;

public class ReleaseUpdateServiceTests
{
	private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
			Task.FromResult(handler(request));
	}

	private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
	{
		public void Report(T value) => onReport(value);
	}

	private sealed class AsyncStubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
			handler(request, cancellationToken);
	}

	[Fact]
	public void SemVersion_ParsesAndComparesCorrectly()
	{
		Assert.True(SemVersion.TryParse("v0.2.0", out var v020));
		Assert.True(SemVersion.TryParse("0.1.9+abc123", out var v019));
		Assert.True(SemVersion.TryParse("0.2.0-rc.1", out var v020Rc1));
		Assert.True(SemVersion.TryParse("0.2.0-rc.2", out var v020Rc2));

		Assert.True(v020.CompareTo(v019) > 0);
		Assert.True(v020.CompareTo(v020Rc2) > 0);
		Assert.True(v020Rc2.CompareTo(v020Rc1) > 0);
	}

	[Fact]
	public void ParseSha256Sums_FindsMatchingEntryAndRejectsMalformed()
	{
		var digest = new string('a', 64);
		var sums = $"""
			{new string('b', 64)}  CrabCommander-0.2.0-osx-arm64.zip
			{digest} *CrabCommander-0.2.0-win-x64.zip
			""";

		Assert.Equal(digest, ReleaseUpdateService.ParseSha256Sums(sums, "CrabCommander-0.2.0-win-x64.zip"));
		Assert.Null(ReleaseUpdateService.ParseSha256Sums(sums, "CrabCommander-0.2.0-osx-x64.zip"));
		Assert.Null(ReleaseUpdateService.ParseSha256Sums("short  CrabCommander-0.2.0-win-x64.zip", "CrabCommander-0.2.0-win-x64.zip"));
	}

	[Fact]
	public async Task CheckForUpdatesAsync_HandlesGiteaAndGitHubSchemaAnd304AndThrottle()
	{
		const string newerJson = """
			{
			  "tag_name": "v0.2.0",
			  "name": "CrabCommander v0.2.0",
			  "html_url": "https://releases.example.com/neo/CrabCommander/releases/tag/v0.2.0",
			  "draft": false,
			  "prerelease": false,
			  "assets": [
			    { "name": "CrabCommander-0.2.0-win-x64.zip", "browser_download_url": "https://dl.example/win-x64.zip", "size": 1234 },
			    { "name": "SHA256SUMS", "browser_download_url": "https://dl.example/SHA256SUMS", "size": 90 }
			  ]
			}
			""";

		const string currentJson = """
			{
			  "tag_name": "v0.1.0",
			  "name": "CrabCommander v0.1.0",
			  "html_url": "https://releases.example.com/neo/CrabCommander/releases/tag/v0.1.0",
			  "draft": false,
			  "prerelease": false,
			  "assets": [
			    { "name": "CrabCommander-0.1.0-win-x64.zip", "browser_download_url": "https://dl.example/win-x64.zip", "size": 1234 },
			    { "name": "SHA256SUMS", "browser_download_url": "https://dl.example/SHA256SUMS", "size": 90 }
			  ]
			}
			""";

		var responseBody = newerJson;
		var handler = new StubHandler(req =>
		{
			if (req.Headers.IfNoneMatch.Any(t => t.Tag == "\"etag-1\""))
			{
				return new HttpResponseMessage(HttpStatusCode.NotModified);
			}
			var msg = new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = new StringContent(responseBody, Encoding.UTF8, "application/json"),
			};
			msg.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"etag-1\"");
			return msg;
		});

		var now = new DateTimeOffset(2026, 12, 12, 18, 0, 0, TimeSpan.Zero);
		using var svc = new ReleaseUpdateService(handler, () => now);
		var settings = new UserSettings
		{
			AutoCheckUpdates = true,
			UpdateFeedUrl = "https://releases.example.com/api/v1/repos/neo/CrabCommander/releases/latest",
		};

		// UpdateAvailable must NOT return UpdatedETag so subsequent 304 checks don't mask updates.
		var available = await svc.CheckForUpdatesAsync(
			settings,
			force: false,
			currentVersionOverride: new SemVersion(0, 1, 0),
			ridOverride: "win-x64");
		Assert.Equal(UpdateCheckStatus.UpdateAvailable, available.Status);
		Assert.NotNull(available.Update);
		Assert.Equal("CrabCommander-0.2.0-win-x64.zip", available.Update!.AssetName);
		Assert.Null(available.UpdatedETag);

		// 24h throttle skips non-forced check
		settings.LastUpdateCheckUtc = now.AddHours(-1).ToString("O");
		var throttled = await svc.CheckForUpdatesAsync(settings, force: false, new SemVersion(0, 1, 0), "win-x64");
		Assert.Equal(UpdateCheckStatus.Skipped, throttled.Status);

		// When on latest version, ETag is returned and 304 Not Modified returns UpToDate
		responseBody = currentJson;
		settings.LastUpdateCheckUtc = string.Empty;
		var upToDate = await svc.CheckForUpdatesAsync(settings, force: false, new SemVersion(0, 1, 0), "win-x64");
		Assert.Equal(UpdateCheckStatus.UpToDate, upToDate.Status);
		Assert.Equal("\"etag-1\"", upToDate.UpdatedETag);

		settings.LastUpdateETag = upToDate.UpdatedETag!;
		var notModified = await svc.CheckForUpdatesAsync(settings, force: false, new SemVersion(0, 1, 0), "win-x64");
		Assert.Equal(UpdateCheckStatus.UpToDate, notModified.Status);
	}

	[Fact]
	public async Task CheckForUpdatesAsync_FiltersDraftsAndRejectsUnsafeAssetsAndDisallowedUris()
	{
		const string draftJson = """
			{
			  "tag_name": "v0.2.0",
			  "draft": true,
			  "assets": [
			    { "name": "CrabCommander-0.2.0-win-x64.zip", "browser_download_url": "https://dl.example/win-x64.zip", "size": 1234 }
			  ]
			}
			""";

		const string maliciousJson = """
			{
			  "tag_name": "v0.2.0",
			  "html_url": "file:///etc/passwd",
			  "draft": false,
			  "assets": [
			    { "name": "CrabCommander-/../../evil-win-x64.zip", "browser_download_url": "https://dl.example/evil.zip", "size": 10 },
			    { "name": "CrabCommander-0.2.0-win-x64.zip", "browser_download_url": "http://insecure.example/win-x64.zip", "size": 10 }
			  ]
			}
			""";

		const string unsafeNotesJson = """
			{
			  "tag_name": "v0.2.0",
			  "html_url": "javascript:alert(1)",
			  "draft": false,
			  "assets": [
			    { "name": "CrabCommander-0.2.0-win-x64.zip", "browser_download_url": "https://dl.example/win-x64.zip", "size": 10 },
			    { "name": "SHA256SUMS", "browser_download_url": "http://insecure.example/SHA256SUMS", "size": 10 }
			  ]
			}
			""";

		var payload = draftJson;
		var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
		{
			Content = new StringContent(payload, Encoding.UTF8, "application/json"),
		});

		using var svc = new ReleaseUpdateService(handler);
		var settings = new UserSettings
		{
			AutoCheckUpdates = true,
			UpdateFeedUrl = "https://releases.example.com/api/v1/repos/neo/CrabCommander/releases/latest",
		};

		var draftResult = await svc.CheckForUpdatesAsync(settings, force: true, new SemVersion(0, 1, 0), "win-x64");
		Assert.Equal(UpdateCheckStatus.UpToDate, draftResult.Status);

		payload = maliciousJson;
		var maliciousResult = await svc.CheckForUpdatesAsync(settings, force: true, new SemVersion(0, 1, 0), "win-x64");
		Assert.Equal(UpdateCheckStatus.UpToDate, maliciousResult.Status);

		payload = unsafeNotesJson;
		var sanitizedResult = await svc.CheckForUpdatesAsync(settings, force: true, new SemVersion(0, 1, 0), "win-x64");
		Assert.Equal(UpdateCheckStatus.UpdateAvailable, sanitizedResult.Status);
		Assert.Equal(string.Empty, sanitizedResult.Update!.ReleaseNotesUrl);
		Assert.Null(sanitizedResult.Update.Sha256SumsUrl);

		// Empty feed URL skips update check cleanly
		settings.UpdateFeedUrl = string.Empty;
		var emptyFeed = await svc.CheckForUpdatesAsync(settings, force: true, new SemVersion(0, 1, 0), "win-x64");
		Assert.Equal(UpdateCheckStatus.Skipped, emptyFeed.Status);

		// Feed URL validation: non-loopback HTTP and file:// rejected; loopback HTTP allowed
		settings.UpdateFeedUrl = "file:///tmp/release.json";
		var fileFeed = await svc.CheckForUpdatesAsync(settings, force: true, new SemVersion(0, 1, 0), "win-x64");
		Assert.Equal(UpdateCheckStatus.Error, fileFeed.Status);

		settings.UpdateFeedUrl = "http://example.com/releases/latest";
		var httpFeed = await svc.CheckForUpdatesAsync(settings, force: true, new SemVersion(0, 1, 0), "win-x64");
		Assert.Equal(UpdateCheckStatus.Error, httpFeed.Status);

		Assert.True(ReleaseUpdateService.IsAllowedUpdateUri("http://127.0.0.1:8080/api/v1/repos/a/b/releases/latest"));
		Assert.True(ReleaseUpdateService.IsAllowedUpdateUri("https://releases.example.com/neo/CrabCommander"));
		Assert.False(ReleaseUpdateService.IsAllowedUpdateUri("file:///etc/passwd"));
		Assert.False(ReleaseUpdateService.IsAllowedUpdateUri("http://example.com/feed"));
	}

	[Fact]
	public async Task CheckForUpdatesAsync_AndDownload_RejectOversizedMetadata()
	{
		var oversizedJson = "{\"tag_name\":\"v0.2.0\",\"body\":\"" + new string('x', ReleaseUpdateService.MaxMetadataResponseBytes + 64) + "\"}";
		var handler = new StubHandler(req =>
		{
			if (req.RequestUri!.ToString().EndsWith("SHA256SUMS", StringComparison.Ordinal))
			{
				return new HttpResponseMessage(HttpStatusCode.OK)
				{
					Content = new StringContent(new string('a', ReleaseUpdateService.MaxMetadataResponseBytes + 64)),
				};
			}

			return new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = new StringContent(oversizedJson, Encoding.UTF8, "application/json"),
			};
		});

		using var svc = new ReleaseUpdateService(handler);
		var checkResult = await svc.CheckForUpdatesAsync(
			new UserSettings
			{
				AutoCheckUpdates = true,
				UpdateFeedUrl = "https://releases.example.com/api/v1/repos/neo/CrabCommander/releases/latest",
			},
			force: true,
			new SemVersion(0, 1, 0),
			"win-x64");
		Assert.Equal(UpdateCheckStatus.Error, checkResult.Status);

		var tempDir = Path.Combine(Path.GetTempPath(), $"cc-upd-big-{Guid.NewGuid():N}");
		var update = new UpdateAvailableInfo(
			new SemVersion(0, 2, 0),
			"v0.2.0",
			"v0.2.0",
			"https://dl.example/notes",
			"CrabCommander-0.2.0-win-x64.zip",
			"https://dl.example/CrabCommander-0.2.0-win-x64.zip",
			10,
			"https://dl.example/SHA256SUMS");
		await Assert.ThrowsAsync<InvalidDataException>(() => svc.DownloadAndVerifyUpdateAsync(update, tempDir));
	}

	[Fact]
	public async Task DownloadAndVerifyUpdateAsync_RejectsPathTraversalAndThrottlesProgress()
	{
		// 512 small chunks (~512 KB) to verify progress is throttled to integer percentage changes
		var payload = new byte[512 * 1024];
		Random.Shared.NextBytes(payload);
		var validDigest = Convert.ToHexStringLower(SHA256.HashData(payload));

		var handler = new AsyncStubHandler((req, _) =>
		{
			if (req.RequestUri!.ToString().EndsWith("SHA256SUMS", StringComparison.Ordinal))
			{
				return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
				{
					Content = new StringContent($"{validDigest}  CrabCommander-0.2.0-win-x64.zip\n"),
				});
			}

			var stream = new ChunkedReadStream(payload, chunkSize: 1024);
			var content = new StreamContent(stream);
			content.Headers.ContentLength = payload.Length;
			return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
		});

		using var svc = new ReleaseUpdateService(handler);
		var tempDir = Path.Combine(Path.GetTempPath(), $"cc-upd-prog-{Guid.NewGuid():N}");
		try
		{
			var traversalUpdate = new UpdateAvailableInfo(
				new SemVersion(0, 2, 0),
				"v0.2.0",
				"v0.2.0",
				"https://dl.example/notes",
				"CrabCommander-/../../evil-win-x64.zip",
				"https://dl.example/evil.zip",
				10,
				"https://dl.example/SHA256SUMS");
			await Assert.ThrowsAsync<InvalidDataException>(() => svc.DownloadAndVerifyUpdateAsync(traversalUpdate, tempDir));

			var reports = new List<double>();
			var update = new UpdateAvailableInfo(
				new SemVersion(0, 2, 0),
				"v0.2.0",
				"v0.2.0",
				"https://dl.example/notes",
				"CrabCommander-0.2.0-win-x64.zip",
				"https://dl.example/CrabCommander-0.2.0-win-x64.zip",
				payload.Length,
				"https://dl.example/SHA256SUMS");
			var downloaded = await svc.DownloadAndVerifyUpdateAsync(update, tempDir, new SyncProgress<double>(reports.Add));
			Assert.True(File.Exists(downloaded));
			Assert.InRange(reports.Count, 1, 101);
			Assert.Equal(1.0, reports[^1]);
		}
		finally
		{
			if (System.IO.Directory.Exists(tempDir)) System.IO.Directory.Delete(tempDir, recursive: true);
		}
	}

	private sealed class ChunkedReadStream(byte[] data, int chunkSize) : Stream
	{
		private int _offset;
		public override bool CanRead => true;
		public override bool CanSeek => false;
		public override bool CanWrite => false;
		public override long Length => data.Length;
		public override long Position { get => _offset; set => throw new NotSupportedException(); }
		public override void Flush() { }
		public override int Read(byte[] buffer, int offset, int count)
		{
			var toCopy = Math.Min(Math.Min(count, chunkSize), data.Length - _offset);
			if (toCopy <= 0) return 0;
			Buffer.BlockCopy(data, _offset, buffer, offset, toCopy);
			_offset += toCopy;
			return toCopy;
		}
		public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var toCopy = Math.Min(Math.Min(buffer.Length, chunkSize), data.Length - _offset);
			if (toCopy <= 0) return ValueTask.FromResult(0);
			data.AsSpan(_offset, toCopy).CopyTo(buffer.Span);
			_offset += toCopy;
			return ValueTask.FromResult(toCopy);
		}
		public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
		public override void SetLength(long value) => throw new NotSupportedException();
		public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
	}

	[Fact]
	public async Task DownloadAndVerifyUpdateAsync_VerifiesSha256AndDeletesBadPartFile()
	{
		var payload = Encoding.UTF8.GetBytes("portable-zip-bytes");
		var validDigest = Convert.ToHexStringLower(SHA256.HashData(payload));
		var reportedDigest = validDigest;

		var handler = new StubHandler(req =>
		{
			if (req.RequestUri!.ToString().EndsWith("SHA256SUMS", StringComparison.Ordinal))
			{
				return new HttpResponseMessage(HttpStatusCode.OK)
				{
					Content = new StringContent($"{reportedDigest}  CrabCommander-0.2.0-win-x64.zip\n"),
				};
			}
			return new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = new ByteArrayContent(payload),
			};
		});

		using var svc = new ReleaseUpdateService(handler);
		var tempDir = Path.Combine(Path.GetTempPath(), $"cc-upd-{Guid.NewGuid():N}");
		var update = new UpdateAvailableInfo(
			new SemVersion(0, 2, 0),
			"v0.2.0",
			"v0.2.0",
			"https://dl.example/notes",
			"CrabCommander-0.2.0-win-x64.zip",
			"https://dl.example/CrabCommander-0.2.0-win-x64.zip",
			payload.Length,
			"https://dl.example/SHA256SUMS");

		try
		{
			var downloaded = await svc.DownloadAndVerifyUpdateAsync(update, tempDir);
			Assert.True(File.Exists(downloaded));
			Assert.Equal(payload, await File.ReadAllBytesAsync(downloaded));

			// Mismatched hash must throw and leave no .part file
			reportedDigest = new string('0', 64);
			File.Delete(downloaded);
			await Assert.ThrowsAsync<InvalidDataException>(() => svc.DownloadAndVerifyUpdateAsync(update, tempDir));
			Assert.False(File.Exists(downloaded));
			Assert.False(File.Exists(downloaded + ".part"));
		}
		finally
		{
			if (System.IO.Directory.Exists(tempDir)) System.IO.Directory.Delete(tempDir, recursive: true);
		}
	}
}
