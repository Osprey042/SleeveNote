using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace AppleMusicCompanion.Services;

public sealed record UpdateCheckResult(
    bool Success,
    bool HasUpdate,
    string CurrentVersion,
    string? LatestVersion,
    string? LatestTag,
    string? ReleaseUrl,
    string? Error = null);

public sealed class UpdateCheckService : IDisposable
{
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/Osprey042/SleeveNote/releases/latest";
    public const string ReleasesPageUrl = "https://github.com/Osprey042/SleeveNote/releases";

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public UpdateCheckService(HttpClient? httpClient = null)
    {
        if (httpClient != null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            _http = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(8)
            };
            _ownsHttp = true;
        }
    }

    public static bool TryParseVersion(string? raw, out Version? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V'))
        {
            s = s[1..].Trim();
        }
        if (string.IsNullOrEmpty(s)) return false;

        // Ignore pre-release (-beta.1) and build metadata (+abc123) suffixes
        var suffixIdx = s.IndexOfAny(['-', '+']);
        if (suffixIdx >= 0)
        {
            s = s[..suffixIdx].Trim();
        }
        if (string.IsNullOrEmpty(s)) return false;

        var parts = s.Split('.');
        if (parts.Length < 2 || parts.Length > 4) return false;

        var nums = new int[4];
        for (int i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Length == 0 || part.Length > 9) return false;
            foreach (var ch in part)
            {
                if (!char.IsAsciiDigit(ch)) return false;
            }
            if (!int.TryParse(part, out var val) || val < 0) return false;
            nums[i] = val;
        }

        version = new Version(nums[0], nums[1], nums[2], nums[3]);
        return true;
    }

    public static bool IsNewerVersion(string? latestTag, string? currentVersion)
    {
        if (!TryParseVersion(latestTag, out var latest) || latest == null) return false;
        if (!TryParseVersion(currentVersion, out var current) || current == null) return false;
        return latest > current;
    }

    public async Task<UpdateCheckResult> CheckLatestAsync(string? currentVersion = null, CancellationToken ct = default)
    {
        var curVer = string.IsNullOrWhiteSpace(currentVersion) ? AppLogger.AppVersion : currentVersion.Trim();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
            req.Headers.UserAgent.ParseAdd(AppLogger.HttpUserAgent);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                var err = $"HTTP {(int)resp.StatusCode}";
                AppLogger.Warn("UpdateCheck", $"GitHub release check returned {err}");
                return new UpdateCheckResult(false, false, curVer, null, null, ReleasesPageUrl, err);
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token);
            var root = doc.RootElement;

            var tagName = root.TryGetProperty("tag_name", out var tagEl) && tagEl.ValueKind == JsonValueKind.String
                ? tagEl.GetString()?.Trim()
                : null;
            var htmlUrl = root.TryGetProperty("html_url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String
                ? urlEl.GetString()?.Trim()
                : null;

            if (string.IsNullOrWhiteSpace(tagName) || !TryParseVersion(tagName, out _))
            {
                AppLogger.Warn("UpdateCheck", $"Invalid tag_name in GitHub release response: '{tagName}'");
                return new UpdateCheckResult(false, false, curVer, null, tagName, ReleasesPageUrl, "invalid_tag");
            }

            var cleanLatest = tagName.TrimStart('v', 'V');
            var releaseUrl = !string.IsNullOrWhiteSpace(htmlUrl) && htmlUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? htmlUrl
                : ReleasesPageUrl;
            var hasUpdate = IsNewerVersion(tagName, curVer);

            AppLogger.Info("UpdateCheck", $"Checked latest release: current={curVer}, latest={tagName}, hasUpdate={hasUpdate}");
            return new UpdateCheckResult(true, hasUpdate, curVer, cleanLatest, tagName, releaseUrl);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new UpdateCheckResult(false, false, curVer, null, null, ReleasesPageUrl, "cancelled");
        }
        catch (Exception ex)
        {
            AppLogger.Warn("UpdateCheck", $"Failed to check for updates: {ex.Message}");
            return new UpdateCheckResult(false, false, curVer, null, null, ReleasesPageUrl, ex.Message);
        }
    }

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }
}
