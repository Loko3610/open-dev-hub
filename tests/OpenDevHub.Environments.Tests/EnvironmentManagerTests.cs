using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using OpenDevHub.Environments;
using Xunit;

namespace OpenDevHub.Environments.Tests;

public sealed class EnvironmentManagerTests
{
    [Fact]
    public void BuiltInModules_HaveUniqueIdsAndScripts()
    {
        var ids = BuiltInModules.All.Select(m => m.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(BuiltInModules.All, m =>
        {
            Assert.False(string.IsNullOrWhiteSpace(m.DetectCommand));
            Assert.False(string.IsNullOrWhiteSpace(m.InstallScript));
        });
    }

    [Fact]
    public async Task GetStatusAsync_ReturnsInstalledWhenCommandSucceedsWithOutput()
    {
        var runner = new FakeProcessRunner(_ => new ProcessCaptureResult(0, "Docker version 28.0.1", ""));
        var manager = new EnvironmentManager(runner);

        var status = await manager.GetStatusAsync("docker");

        Assert.True(status.IsInstalled);
        Assert.Equal("Docker version 28.0.1", status.InstalledVersion);
    }

    [Fact]
    public async Task GetStatusAsync_ReturnsNotInstalledOnNonZeroExit()
    {
        var runner = new FakeProcessRunner(_ => new ProcessCaptureResult(127, "", "not found"));
        var manager = new EnvironmentManager(runner);

        var status = await manager.GetStatusAsync("ollama");

        Assert.False(status.IsInstalled);
        Assert.Null(status.InstalledVersion);
    }

    [Fact]
    public async Task InstallAsync_PassesValidVersionViaEnvironmentVariable()
    {
        var runner = new FakeProcessRunner();
        var manager = new EnvironmentManager(runner);

        var events = new List<ModuleRunEvent>();
        await foreach (var evt in manager.InstallAsync("dotnet", "10.0"))
            events.Add(evt);

        Assert.NotNull(runner.LastEnvironment);
        Assert.Equal("10.0", runner.LastEnvironment!["MODULE_VERSION"]);
        Assert.Single(events);
    }

    [Theory]
    [InlineData("10.0; rm -rf /")]
    [InlineData("$(whoami)")]
    [InlineData("10.0 && echo pwn")]
    public void InstallAsync_RejectsUnsafeVersionStrings(string unsafeVersion)
    {
        var manager = new EnvironmentManager(new FakeProcessRunner());

        Assert.Throws<ArgumentException>(() => manager.InstallAsync("dotnet", unsafeVersion));
    }

    [Fact]
    public void InstallAsync_RejectsVersionForNonVersionedModule()
    {
        var manager = new EnvironmentManager(new FakeProcessRunner());

        Assert.Throws<InvalidOperationException>(() => manager.InstallAsync("docker", "28.0"));
    }

    [Fact]
    public async Task SelfUpdateService_ParsesLinuxX64AssetAndDetectsNewerVersion()
    {
        const string json = """
            {
              "tag_name": "v0.2.0",
              "html_url": "https://github.com/Loko3610/open-dev-hub/releases/tag/v0.2.0",
              "assets": [
                { "name": "open-dev-hub-v0.2.0-linux-x64.tar.gz", "browser_download_url": "https://example.test/app.tar.gz" },
                { "name": "SHA256SUMS.txt", "browser_download_url": "https://example.test/SHA256SUMS.txt" }
              ]
            }
            """;

        using var http = new HttpClient(new StubHttpHandler(json));
        var updater = new SelfUpdateService(http);

        var info = await updater.CheckForUpdateAsync("v0.1.0");

        Assert.True(info.UpdateAvailable);
        Assert.Equal("v0.2.0", info.LatestVersion);
        Assert.Equal("https://example.test/app.tar.gz", info.AssetDownloadUrl);
        Assert.Equal("https://example.test/SHA256SUMS.txt", info.ChecksumDownloadUrl);
        Assert.False(SelfUpdateService.IsNewerVersion("v0.2.0", "0.2.0"));
    }

    [Fact]
    public async Task GetStatusAsync_DetectsCliUpdateWhenLatestVersionIsNewer()
    {
        var runner = new FakeProcessRunner(script =>
            script.Contains("npm view", StringComparison.Ordinal)
                ? new ProcessCaptureResult(0, "1.4.0", "")
                : new ProcessCaptureResult(0, "claude 1.2.3", ""));
        var manager = new EnvironmentManager(runner);

        var status = await manager.GetStatusAsync("cli-claude", checkForUpdate: true);

        Assert.True(status.IsInstalled);
        Assert.Equal("claude 1.2.3", status.InstalledVersion);
        Assert.Equal("1.4.0", status.LatestVersion);
        Assert.True(status.UpdateAvailable);
        Assert.False(EnvironmentManager.IsUpdateAvailable("claude 1.4.0", "1.4.0"));
    }

    [Fact]
    public void EnvironmentManager_FallsBackToBuiltInModulesWhenInjectedWithEmptyEnumerable()
    {
        var manager = new EnvironmentManager(new FakeProcessRunner(), []);
        Assert.NotEmpty(manager.GetModules());
        Assert.Contains(manager.GetModules(), m => m.Id == "cli-agy");
    }

    [Fact]
    public void KasmVncModule_UsesNonInteractiveDetection()
    {
        var kasm = BuiltInModules.All.Single(m => m.Id == "kasmvnc");
        Assert.DoesNotContain("vncserver -version", kasm.DetectCommand, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Xvnc -version", kasm.DetectCommand, StringComparison.Ordinal);
        Assert.Contains("kasmvnc.service", kasm.InstallScript, StringComparison.Ordinal);
    }

    private sealed class FakeProcessRunner(Func<string, ProcessCaptureResult>? onCapture = null) : IProcessRunner
    {
        public IReadOnlyDictionary<string, string>? LastEnvironment { get; private set; }

        public Task<ProcessCaptureResult> RunBashCaptureAsync(
            string script,
            IReadOnlyDictionary<string, string>? environment = null,
            CancellationToken cancellationToken = default)
        {
            LastEnvironment = environment;
            return Task.FromResult(onCapture?.Invoke(script) ?? new ProcessCaptureResult(0, "", ""));
        }

        public async IAsyncEnumerable<ModuleRunEvent> StreamBashAsync(
            string script,
            IReadOnlyDictionary<string, string>? environment = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            LastEnvironment = environment;
            await Task.Yield();
            yield return new ModuleRunEvent(DateTimeOffset.UtcNow, "ok", IsError: false, ExitCode: 0);
        }
    }

    private sealed class StubHttpHandler(string payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            });
    }
}
