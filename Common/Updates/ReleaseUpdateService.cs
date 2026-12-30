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

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CrabCommander.Common.Settings;

namespace CrabCommander.Common.Updates;

/// <summary>
/// Semantic version parser and comparator (handles optional <c>v</c> prefix, prerelease identifiers,
/// and build metadata).
/// </summary>
public readonly record struct SemVersion(
	int Major,
	int Minor,
	int Patch,
	string PreRelease = "") : IComparable<SemVersion>
{
	public static bool TryParse(string? raw, out SemVersion version)
	{
		version = default;
		if (string.IsNullOrWhiteSpace(raw))
		{
			return false;
		}

		var trimmed = raw.Trim();
		if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
		{
			trimmed = trimmed[1..];
		}

		var plusIdx = trimmed.IndexOf('+');
		if (plusIdx >= 0)
		{
			trimmed = trimmed[..plusIdx];
		}

		var dashIdx = trimmed.IndexOf('-');
		var corePart = dashIdx >= 0 ? trimmed[..dashIdx] : trimmed;
		var preRelease = dashIdx >= 0 ? trimmed[(dashIdx + 1)..] : string.Empty;

		var parts = corePart.Split('.');
		if (parts.Length is < 2 or > 3)
		{
			return false;
		}

		if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major) ||
			!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor))
		{
			return false;
		}

		var patch = 0;
		if (parts.Length == 3 && !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out patch))
		{
			return false;
		}

		version = new SemVersion(major, minor, patch, preRelease);
		return true;
	}

	public int CompareTo(SemVersion other)
	{
		var cmp = Major.CompareTo(other.Major);
		if (cmp != 0) return cmp;
		cmp = Minor.CompareTo(other.Minor);
		if (cmp != 0) return cmp;
		cmp = Patch.CompareTo(other.Patch);
		if (cmp != 0) return cmp;

		var selfPre = PreRelease ?? string.Empty;
		var otherPre = other.PreRelease ?? string.Empty;
		if (selfPre.Length == 0 && otherPre.Length == 0) return 0;
		if (selfPre.Length == 0) return 1;  // stable > prerelease
		if (otherPre.Length == 0) return -1;

		var aParts = selfPre.Split('.');
		var bParts = otherPre.Split('.');
		var len = Math.Min(aParts.Length, bParts.Length);
		for (var i = 0; i < len; i++)
		{
			var aIsNum = int.TryParse(aParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var aNum);
			var bIsNum = int.TryParse(bParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var bNum);
			if (aIsNum && bIsNum)
			{
				cmp = aNum.CompareTo(bNum);
				if (cmp != 0) return cmp;
			}
			else if (aIsNum != bIsNum)
			{
				return aIsNum ? -1 : 1; // numeric < alphanumeric per SemVer 2.0
			}
			else
			{
				cmp = string.CompareOrdinal(aParts[i], bParts[i]);
				if (cmp != 0) return cmp;
			}
		}

		return aParts.Length.CompareTo(bParts.Length);
	}

	public override string ToString() =>
		string.IsNullOrEmpty(PreRelease)
			? $"{Major}.{Minor}.{Patch}"
			: $"{Major}.{Minor}.{Patch}-{PreRelease}";
}

public sealed class ReleaseAssetDto
{
	[JsonPropertyName("name")]
	public string Name { get; set; } = string.Empty;

	[JsonPropertyName("browser_download_url")]
	public string BrowserDownloadUrl { get; set; } = string.Empty;

	[JsonPropertyName("size")]
	public long Size { get; set; }
}

public sealed class ReleaseApiResponse
{
	[JsonPropertyName("tag_name")]
	public string TagName { get; set; } = string.Empty;

	[JsonPropertyName("name")]
	public string Name { get; set; } = string.Empty;

	[JsonPropertyName("html_url")]
	public string HtmlUrl { get; set; } = string.Empty;

	[JsonPropertyName("body")]
	public string Body { get; set; } = string.Empty;

	[JsonPropertyName("draft")]
	public bool Draft { get; set; }

	[JsonPropertyName("prerelease")]
	public bool Prerelease { get; set; }

	[JsonPropertyName("assets")]
	public List<ReleaseAssetDto> Assets { get; set; } = [];
}

[JsonSerializable(typeof(ReleaseApiResponse))]
internal sealed partial class ReleaseApiJsonContext : JsonSerializerContext;

public enum UpdateCheckStatus
{
	UpToDate,
	UpdateAvailable,
	Skipped,
	OfflineOrUnreachable,
	RateLimited,
	Error,
}

public sealed record UpdateAvailableInfo(
	SemVersion LatestVersion,
	string TagName,
	string ReleaseTitle,
	string ReleaseNotesUrl,
	string AssetName,
	string AssetDownloadUrl,
	long AssetSizeBytes,
	string? Sha256SumsUrl);

public sealed record UpdateCheckResult(
	UpdateCheckStatus Status,
	UpdateAvailableInfo? Update = null,
	string? UpdatedETag = null,
	string? Message = null);

/// <summary>
/// Queries GitHub (or Gitea-compatible) Releases API (<c>/releases/latest</c>) using their shared JSON schema
/// and verifies downloaded archives against <c>SHA256SUMS</c>.
/// </summary>
public sealed class ReleaseUpdateService : IDisposable
{
	public const string DefaultReleaseApiUrl = "";
	public const string UpdateUrlEnvVar = "CRABCOMMANDER_UPDATE_URL";
	public const string Sha256SumsAssetName = "SHA256SUMS";
	public static readonly TimeSpan DefaultCheckInterval = TimeSpan.FromHours(24);
	public static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(5);
	public static readonly TimeSpan DefaultDownloadStallTimeout = TimeSpan.FromSeconds(60);
	public const int MaxMetadataResponseBytes = 1 * 1024 * 1024;

	private readonly HttpClient _httpClient;
	private readonly bool _ownsHttpClient;
	private readonly Func<DateTimeOffset> _utcNow;

	internal TimeSpan DownloadStallTimeout { get; init; } = DefaultDownloadStallTimeout;
	internal SemVersion? CurrentVersionOverride { get; init; }
	internal string? RidOverride { get; init; }

	public ReleaseUpdateService(HttpMessageHandler? handler = null, Func<DateTimeOffset>? utcNow = null)
	{
		if (handler is not null)
		{
			_httpClient = new HttpClient(handler, disposeHandler: false);
			_ownsHttpClient = true;
		}
		else
		{
			_httpClient = new HttpClient();
			_ownsHttpClient = true;
		}
		_httpClient.Timeout = Timeout.InfiniteTimeSpan;
		_utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
	}

	public static string ResolveFeedUrl(UserSettings? settings = null, Assembly? entryAssembly = null)
	{
		var envUrl = Environment.GetEnvironmentVariable(UpdateUrlEnvVar);
		if (!string.IsNullOrWhiteSpace(envUrl))
		{
			return envUrl.Trim();
		}

		if (!string.IsNullOrWhiteSpace(settings?.UpdateFeedUrl))
		{
			return settings.UpdateFeedUrl.Trim();
		}

		var asm = entryAssembly ?? Assembly.GetEntryAssembly() ?? typeof(ReleaseUpdateService).Assembly;
		foreach (var meta in asm.GetCustomAttributes<AssemblyMetadataAttribute>())
		{
			if (string.Equals(meta.Key, "CrabCommanderReleaseApiUrl", StringComparison.Ordinal) &&
				!string.IsNullOrWhiteSpace(meta.Value))
			{
				return meta.Value.Trim();
			}
		}

		return DefaultReleaseApiUrl;
	}

	public static SemVersion GetCurrentVersion(Assembly? entryAssembly = null)
	{
		var asm = entryAssembly ?? Assembly.GetEntryAssembly() ?? typeof(ReleaseUpdateService).Assembly;
		var infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
		if (SemVersion.TryParse(infoVer, out var parsedInfo))
		{
			return parsedInfo;
		}

		var asmVer = asm.GetName().Version;
		return asmVer is not null
			? new SemVersion(asmVer.Major, asmVer.Minor, Math.Max(0, asmVer.Build))
			: new SemVersion(0, 1, 0);
	}

	public static string ResolveCurrentRid()
	{
		var arch = RuntimeInformation.OSArchitecture switch
		{
			Architecture.Arm64 => "arm64",
			_ => "x64",
		};
		if (OperatingSystem.IsMacOS()) return $"osx-{arch}";
		if (OperatingSystem.IsWindows()) return $"win-{arch}";
		return $"linux-{arch}";
	}

	public async Task<UpdateCheckResult> CheckForUpdatesAsync(
		UserSettings? settings,
		bool force = false,
		SemVersion? currentVersionOverride = null,
		string? ridOverride = null,
		CancellationToken cancellationToken = default)
	{
		var now = _utcNow();
		if (!force && settings is not null)
		{
			if (!settings.AutoCheckUpdates)
			{
				return new UpdateCheckResult(UpdateCheckStatus.Skipped, Message: "Automatic update checks are disabled.");
			}

			if (!string.IsNullOrWhiteSpace(settings.LastUpdateCheckUtc) &&
				DateTimeOffset.TryParse(settings.LastUpdateCheckUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var lastCheck) &&
				now - lastCheck < DefaultCheckInterval)
			{
				return new UpdateCheckResult(UpdateCheckStatus.Skipped, Message: "Checked recently.");
			}
		}

		var feedUrl = ResolveFeedUrl(settings);
		if (string.IsNullOrWhiteSpace(feedUrl))
		{
			return new UpdateCheckResult(UpdateCheckStatus.Skipped, Message: "No update feed URL is configured.");
		}

		if (!IsAllowedUpdateUri(feedUrl))
		{
			return new UpdateCheckResult(UpdateCheckStatus.Error, Message: "Update feed URL must use HTTPS (or loopback HTTP).");
		}

		var currentVersion = currentVersionOverride ?? CurrentVersionOverride ?? GetCurrentVersion();
		var rid = ridOverride ?? RidOverride ?? ResolveCurrentRid();

		try
		{
			using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			timeoutCts.CancelAfter(DefaultRequestTimeout);

			using var request = new HttpRequestMessage(HttpMethod.Get, feedUrl);
			request.Headers.UserAgent.Add(new ProductInfoHeaderValue("CrabCommander", currentVersion.ToString()));
			request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
			if (!force && !string.IsNullOrWhiteSpace(settings?.LastUpdateETag))
			{
				if (EntityTagHeaderValue.TryParse(settings.LastUpdateETag, out var etag))
				{
					request.Headers.IfNoneMatch.Add(etag);
				}
			}

			using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
			var newETag = response.Headers.ETag?.ToString();

			if (response.StatusCode == HttpStatusCode.NotModified)
			{
				return new UpdateCheckResult(UpdateCheckStatus.UpToDate, UpdatedETag: newETag ?? settings?.LastUpdateETag, Message: "No new release.");
			}

			if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
			{
				return new UpdateCheckResult(UpdateCheckStatus.RateLimited, Message: $"Release server returned HTTP {(int)response.StatusCode}.");
			}

			if (!response.IsSuccessStatusCode)
			{
				return new UpdateCheckResult(UpdateCheckStatus.Error, Message: $"Release server returned HTTP {(int)response.StatusCode}.");
			}

			var jsonBytes = await ReadBoundedBytesAsync(response.Content, MaxMetadataResponseBytes, timeoutCts.Token).ConfigureAwait(false);
			var release = JsonSerializer.Deserialize(jsonBytes, ReleaseApiJsonContext.Default.ReleaseApiResponse);
			if (release is null || release.Draft || !SemVersion.TryParse(release.TagName, out var latestVersion))
			{
				return new UpdateCheckResult(UpdateCheckStatus.UpToDate, UpdatedETag: newETag, Message: "No valid release found.");
			}

			if (latestVersion.CompareTo(currentVersion) <= 0)
			{
				return new UpdateCheckResult(UpdateCheckStatus.UpToDate, UpdatedETag: newETag, Message: $"You are on the latest version ({currentVersion}).");
			}

			var asset = FindMatchingAsset(release.Assets, rid);
			if (asset is null)
			{
				return new UpdateCheckResult(UpdateCheckStatus.UpToDate, UpdatedETag: newETag, Message: $"Release {release.TagName} has no archive for {rid}.");
			}

			var shaAsset = release.Assets.FirstOrDefault(a =>
				string.Equals(a.Name, Sha256SumsAssetName, StringComparison.OrdinalIgnoreCase) &&
				IsAllowedUpdateUri(a.BrowserDownloadUrl));

			var releaseNotesUrl = IsAllowedUpdateUri(release.HtmlUrl) ? release.HtmlUrl.Trim() : string.Empty;

			var info = new UpdateAvailableInfo(
				LatestVersion: latestVersion,
				TagName: release.TagName,
				ReleaseTitle: string.IsNullOrWhiteSpace(release.Name) ? release.TagName : release.Name,
				ReleaseNotesUrl: releaseNotesUrl,
				AssetName: asset.Name,
				AssetDownloadUrl: asset.BrowserDownloadUrl.Trim(),
				AssetSizeBytes: asset.Size,
				Sha256SumsUrl: shaAsset?.BrowserDownloadUrl.Trim());

			// Never return an ETag when an update is available: caching it would cause the next
			// conditional request (304 Not Modified) to falsely report UpToDate.
			return new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, Update: info, UpdatedETag: null);
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			return new UpdateCheckResult(UpdateCheckStatus.OfflineOrUnreachable, Message: "Update check timed out (offline or server unreachable).");
		}
		catch (HttpRequestException ex)
		{
			return new UpdateCheckResult(UpdateCheckStatus.OfflineOrUnreachable, Message: $"Update server unreachable: {ex.Message}");
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			return new UpdateCheckResult(UpdateCheckStatus.Error, Message: ex.Message);
		}
	}

	public static bool IsAllowedUpdateUri(string? rawUrl)
	{
		if (string.IsNullOrWhiteSpace(rawUrl))
		{
			return false;
		}

		if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
		{
			return false;
		}

		if (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
		{
			return !string.IsNullOrEmpty(uri.Host);
		}

		if (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
		{
			return uri.IsLoopback;
		}

		return false;
	}

	public static bool IsSafeAssetFileName(string? fileName)
	{
		if (string.IsNullOrWhiteSpace(fileName))
		{
			return false;
		}

		if (!string.Equals(fileName, fileName.Trim(), StringComparison.Ordinal))
		{
			return false;
		}

		if (fileName is "." or "..")
		{
			return false;
		}

		if (fileName.IndexOfAny(['/', '\\', ':', '\0']) >= 0 ||
			fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
		{
			return false;
		}

		return string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal);
	}

	private static async Task<byte[]> ReadBoundedBytesAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken)
	{
		if (content.Headers.ContentLength is { } declaredLength && declaredLength > maxBytes)
		{
			throw new InvalidDataException($"Response size ({declaredLength} bytes) exceeds maximum allowed metadata size ({maxBytes} bytes).");
		}

		await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
		using var ms = new MemoryStream();
		var buffer = new byte[16384];
		int read;
		while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
		{
			if (ms.Length + read > maxBytes)
			{
				throw new InvalidDataException($"Response exceeds maximum allowed metadata size ({maxBytes} bytes).");
			}
			ms.Write(buffer, 0, read);
		}

		return ms.ToArray();
	}

	private static ReleaseAssetDto? FindMatchingAsset(IReadOnlyList<ReleaseAssetDto> assets, string rid)
	{
		var suffix = $"-{rid}.zip";
		return assets.FirstOrDefault(a =>
			IsSafeAssetFileName(a.Name) &&
			a.Name.StartsWith("CrabCommander-", StringComparison.OrdinalIgnoreCase) &&
			a.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) &&
			IsAllowedUpdateUri(a.BrowserDownloadUrl));
	}

	public static string? ParseSha256Sums(string content, string targetFileName)
	{
		if (string.IsNullOrWhiteSpace(content) || string.IsNullOrWhiteSpace(targetFileName))
		{
			return null;
		}

		foreach (var rawLine in content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
		{
			var line = rawLine.Trim();
			if (line.Length < 66)
			{
				continue;
			}

			var spaceIdx = line.IndexOfAny([' ', '\t']);
			if (spaceIdx != 64)
			{
				continue;
			}

			var hashPart = line[..64];
			if (!hashPart.All(Uri.IsHexDigit))
			{
				continue;
			}

			var filePart = line[(spaceIdx + 1)..].TrimStart();
			if (filePart.StartsWith('*'))
			{
				filePart = filePart[1..];
			}

			var fileNameOnly = Path.GetFileName(filePart);
			if (string.Equals(filePart, targetFileName, StringComparison.Ordinal) ||
				string.Equals(fileNameOnly, targetFileName, StringComparison.Ordinal))
			{
				return hashPart.ToLowerInvariant();
			}
		}

		return null;
	}

	public async Task<string> DownloadAndVerifyUpdateAsync(
		UpdateAvailableInfo update,
		string destinationDirectory,
		IProgress<double>? progress = null,
		CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(update);
		ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);

		if (!IsSafeAssetFileName(update.AssetName))
		{
			throw new InvalidDataException($"Update asset name '{update.AssetName}' is not a safe filename.");
		}

		if (!IsAllowedUpdateUri(update.AssetDownloadUrl))
		{
			throw new InvalidDataException("Update download URL must use HTTPS (or loopback HTTP).");
		}

		if (!IsAllowedUpdateUri(update.Sha256SumsUrl))
		{
			throw new InvalidDataException($"Release {update.TagName} does not include a valid HTTPS {Sha256SumsAssetName} asset URL to verify the download.");
		}

		var fullDestDir = Path.GetFullPath(destinationDirectory);
		var fullDestPrefix = fullDestDir.EndsWith(Path.DirectorySeparatorChar)
			? fullDestDir
			: fullDestDir + Path.DirectorySeparatorChar;
		var finalPath = Path.GetFullPath(Path.Combine(fullDestDir, update.AssetName));
		var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
		if (!finalPath.StartsWith(fullDestPrefix, pathComparison))
		{
			throw new InvalidDataException($"Update asset path '{finalPath}' escapes destination directory '{fullDestDir}'.");
		}

		string sumsText;
		using (var sumsCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
		{
			sumsCts.CancelAfter(DefaultRequestTimeout);
			using var sumsResponse = await _httpClient.GetAsync(update.Sha256SumsUrl, HttpCompletionOption.ResponseHeadersRead, sumsCts.Token).ConfigureAwait(false);
			sumsResponse.EnsureSuccessStatusCode();
			var sumsBytes = await ReadBoundedBytesAsync(sumsResponse.Content, MaxMetadataResponseBytes, sumsCts.Token).ConfigureAwait(false);
			sumsText = Encoding.UTF8.GetString(sumsBytes);
		}

		var expectedHex = ParseSha256Sums(sumsText, update.AssetName)
			?? throw new InvalidDataException($"{Sha256SumsAssetName} does not contain a SHA-256 entry for '{update.AssetName}'.");
		var expectedBytes = Convert.FromHexString(expectedHex);

		System.IO.Directory.CreateDirectory(fullDestDir);
		var partPath = finalPath + ".part";
		var lastReportedPercent = -1;

		try
		{
			using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			stallCts.CancelAfter(DownloadStallTimeout);

			using var response = await _httpClient.GetAsync(update.AssetDownloadUrl, HttpCompletionOption.ResponseHeadersRead, stallCts.Token).ConfigureAwait(false);
			response.EnsureSuccessStatusCode();

			var totalBytes = response.Content.Headers.ContentLength ?? update.AssetSizeBytes;
			await using (var remoteStream = await response.Content.ReadAsStreamAsync(stallCts.Token).ConfigureAwait(false))
			await using (var fileStream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
			{
				var buffer = new byte[81920];
				long downloaded = 0;
				while (true)
				{
					stallCts.CancelAfter(DownloadStallTimeout);
					var read = await remoteStream.ReadAsync(buffer, stallCts.Token).ConfigureAwait(false);
					if (read <= 0)
					{
						break;
					}

					await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
					downloaded += read;
					if (totalBytes > 0 && progress is not null)
					{
						var fraction = Math.Clamp((double)downloaded / totalBytes, 0.0, 1.0);
						var percent = (int)Math.Clamp(Math.Floor(fraction * 100.0), 0, 99);
						if (percent != lastReportedPercent)
						{
							lastReportedPercent = percent;
							progress.Report(fraction);
						}
					}
				}
			}

			byte[] actualBytes;
			await using (var verifyStream = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
			{
				actualBytes = await SHA256.HashDataAsync(verifyStream, cancellationToken).ConfigureAwait(false);
			}

			if (!CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes))
			{
				throw new InvalidDataException(
					$"SHA-256 verification failed for '{update.AssetName}': expected {expectedHex}, got {Convert.ToHexStringLower(actualBytes)}.");
			}

			File.Move(partPath, finalPath, overwrite: true);
			if (lastReportedPercent != 100)
			{
				progress?.Report(1.0);
			}
			return finalPath;
		}
		catch
		{
			try
			{
				if (File.Exists(partPath)) File.Delete(partPath);
			}
			catch
			{
			}
			throw;
		}
	}

	public static string ResolveDefaultDownloadsDirectory()
	{
		var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		if (!string.IsNullOrWhiteSpace(userProfile))
		{
			var downloads = Path.Combine(userProfile, "Downloads");
			if (System.IO.Directory.Exists(downloads))
			{
				return downloads;
			}
		}

		return Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
			"CrabCommander",
			"updates");
	}

	public void Dispose()
	{
		if (_ownsHttpClient)
		{
			_httpClient.Dispose();
		}
	}
}
