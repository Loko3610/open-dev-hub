using System.Text;

namespace OpenDevHub.Security;

/// <summary>
/// Builds scoped environment variables for git child processes so OAuth tokens are never
/// written to .git/config or exposed on process command lines (ps aux).
/// </summary>
public static class GitCredentialInjector
{
    public static Dictionary<string, string> CreateGitEnvironment(
        string accessToken,
        string username = "oauth2",
        string? hostScope = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(accessToken);

        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{accessToken}"));
        var configKey = string.IsNullOrWhiteSpace(hostScope)
            ? "http.extraHeader"
            : $"http.{hostScope.TrimEnd('/')}/.extraHeader";

        return new Dictionary<string, string>
        {
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["GIT_CONFIG_COUNT"] = "1",
            ["GIT_CONFIG_KEY_0"] = configKey,
            ["GIT_CONFIG_VALUE_0"] = $"Authorization: Basic {basic}"
        };
    }
}
