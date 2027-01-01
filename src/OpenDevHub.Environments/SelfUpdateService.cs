using System.Net.Http.Headers;
using System.Text.Json;

namespace OpenDevHub.Environments;

public sealed class SelfUpdateService
{
    private readonly HttpClient _http;

    public SelfUpdateService(HttpClient http)
    {
        _http = http;
    }

    public async Task<ReleaseUpdateInfo> CheckForUpdateAsync(
        string currentVersion,
        string gitHubRepo = "Loko3610/open-dev-hub",
        CancellationToken cancellationToken = default)
    {
        using var req = new HttpRequestMessage(
            HttpMethod.Get,
            $"https://api.github.com/repos/{gitHubRepo}/releases/latest");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        req.Headers.UserAgent.ParseAdd("OpenDevHub-Updater/1.0");

        using var resp = await _http.SendAsync(req, cancellationToken);
        resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = doc.RootElement;

        var tag = root.GetProperty("tag_name").GetString() ?? currentVersion;
        var htmlUrl = root.TryGetProperty("html_url", out var urlEl) ? urlEl.GetString() : null;

        string? assetUrl = null;
        string? checksumUrl = null;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString() ?? "";
                var dl = asset.GetProperty("browser_download_url").GetString();
                if (name.EndsWith("linux-x64.tar.gz", StringComparison.OrdinalIgnoreCase))
                    assetUrl = dl;
                else if (name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                    checksumUrl = dl;
            }
        }

        return new ReleaseUpdateInfo(
            CurrentVersion: currentVersion,
            LatestVersion: tag,
            UpdateAvailable: IsNewerVersion(currentVersion, tag),
            AssetDownloadUrl: assetUrl,
            ChecksumDownloadUrl: checksumUrl,
            ReleaseNotesUrl: htmlUrl);
    }

    public static bool IsNewerVersion(string currentVersion, string candidateVersion)
    {
        if (!TryParseSemVer(currentVersion, out var current) ||
            !TryParseSemVer(candidateVersion, out var candidate))
        {
            return !string.Equals(currentVersion.TrimStart('v', 'V'), candidateVersion.TrimStart('v', 'V'), StringComparison.OrdinalIgnoreCase);
        }

        return candidate > current;
    }

    private static bool TryParseSemVer(string raw, out Version parsed)
    {
        var clean = raw.Trim().TrimStart('v', 'V').Split('-', '+')[0];
        return Version.TryParse(clean, out parsed!);
    }
}
