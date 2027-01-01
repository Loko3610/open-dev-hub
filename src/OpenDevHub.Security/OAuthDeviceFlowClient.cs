using System.Net.Http.Headers;
using System.Text.Json;

namespace OpenDevHub.Security;

/// <summary>
/// RFC 8628 OAuth 2.0 Device Authorization Grant client for GitHub and GitLab (including self-hosted GitLab).
/// </summary>
public sealed class OAuthDeviceFlowClient
{
    private readonly HttpClient _http;

    public OAuthDeviceFlowClient(HttpClient http)
    {
        _http = http;
    }

    public async Task<DeviceFlowStartResult> StartAsync(
        DeviceFlowProvider provider,
        string clientId,
        string scopes = "repo read:user",
        string? instanceBaseUrl = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);

        var (deviceUrl, _) = ResolveEndpoints(provider, instanceBaseUrl);
        using var req = new HttpRequestMessage(HttpMethod.Post, deviceUrl)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId.Trim(),
                ["scope"] = scopes
            })
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var resp = await _http.SendAsync(req, cancellationToken);
        resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = doc.RootElement;

        return new DeviceFlowStartResult(
            DeviceCode: root.GetProperty("device_code").GetString() ?? throw new InvalidOperationException("Missing device_code."),
            UserCode: root.GetProperty("user_code").GetString() ?? throw new InvalidOperationException("Missing user_code."),
            VerificationUri: root.GetProperty("verification_uri").GetString() ?? throw new InvalidOperationException("Missing verification_uri."),
            VerificationUriComplete: root.TryGetProperty("verification_uri_complete", out var vuc) ? vuc.GetString() : null,
            ExpiresInSeconds: root.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 900,
            IntervalSeconds: root.TryGetProperty("interval", out var iv) ? iv.GetInt32() : 5);
    }

    public async Task<DeviceFlowPollResult> PollOnceAsync(
        DeviceFlowProvider provider,
        string clientId,
        string deviceCode,
        string? instanceBaseUrl = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceCode);

        var (_, tokenUrl) = ResolveEndpoints(provider, instanceBaseUrl);
        using var req = new HttpRequestMessage(HttpMethod.Post, tokenUrl)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId.Trim(),
                ["device_code"] = deviceCode,
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code"
            })
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var resp = await _http.SendAsync(req, cancellationToken);
        await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = doc.RootElement;

        if (root.TryGetProperty("access_token", out var tokenEl) && !string.IsNullOrEmpty(tokenEl.GetString()))
        {
            return new DeviceFlowPollResult(
                Status: DeviceFlowPollStatus.Authorized,
                AccessToken: tokenEl.GetString(),
                RefreshToken: root.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : null,
                Scope: root.TryGetProperty("scope", out var sc) ? sc.GetString() : null);
        }

        var error = root.TryGetProperty("error", out var errEl) ? errEl.GetString() : "unknown_error";
        var description = root.TryGetProperty("error_description", out var descEl) ? descEl.GetString() : error;

        return error switch
        {
            "authorization_pending" => new DeviceFlowPollResult(DeviceFlowPollStatus.Pending, ErrorDescription: description),
            "slow_down" => new DeviceFlowPollResult(DeviceFlowPollStatus.SlowDown, ErrorDescription: description),
            "expired_token" => new DeviceFlowPollResult(DeviceFlowPollStatus.Expired, ErrorDescription: description),
            "access_denied" => new DeviceFlowPollResult(DeviceFlowPollStatus.Denied, ErrorDescription: description),
            _ => new DeviceFlowPollResult(DeviceFlowPollStatus.Error, ErrorDescription: description)
        };
    }

    public static (string DeviceEndpoint, string TokenEndpoint) ResolveEndpoints(
        DeviceFlowProvider provider,
        string? instanceBaseUrl = null)
    {
        var baseUrl = string.IsNullOrWhiteSpace(instanceBaseUrl)
            ? provider == DeviceFlowProvider.GitHub ? "https://github.com" : "https://gitlab.com"
            : instanceBaseUrl.TrimEnd('/');

        return provider switch
        {
            DeviceFlowProvider.GitHub => ($"{baseUrl}/login/device/code", $"{baseUrl}/login/oauth/access_token"),
            DeviceFlowProvider.GitLab => ($"{baseUrl}/oauth/authorize_device", $"{baseUrl}/oauth/token"),
            _ => throw new ArgumentOutOfRangeException(nameof(provider))
        };
    }
}
