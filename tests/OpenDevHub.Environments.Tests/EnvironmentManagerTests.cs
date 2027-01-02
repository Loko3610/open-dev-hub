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
        Assert.Contains("-DisableBasicAuth", kasm.InstallScript, StringComparison.Ordinal);
        Assert.Contains("x11-xserver-utils", kasm.InstallScript, StringComparison.Ordinal);
        Assert.Contains("prompt: false", kasm.InstallScript, StringComparison.Ordinal);
        Assert.Contains("systemctl restart kasmvnc.service", kasm.InstallScript, StringComparison.Ordinal);
    }

    [Fact]
    public void KasmVncService_ParsesProbeStatesCorrectly()
    {
        var running = KasmVncService.ParseProbeOutput("""
            INSTALLED=1
            VERSION=KasmVNC 1.5.2
            CONFIGURED=1
            SERVICE_STATE=active
            PORT_OPEN=1
            RESOLUTION=1920x1080
            """);
        Assert.True(running.IsInstalled);
        Assert.True(running.IsServiceConfigured);
        Assert.True(running.IsRunning);
        Assert.True(running.IsPortListening);
        Assert.Equal("Running", running.StateLabel);
        Assert.Equal("1920x1080", running.CurrentResolution);
        Assert.Contains("1920x1080", running.Detail);

        var unconfigured = KasmVncService.ParseProbeOutput("""
            INSTALLED=1
            VERSION=KasmVNC 1.5.2
            CONFIGURED=0
            SERVICE_STATE=missing
            PORT_OPEN=0
            RESOLUTION=
            """);
        Assert.True(unconfigured.IsInstalled);
        Assert.False(unconfigured.IsServiceConfigured);
        Assert.False(unconfigured.IsRunning);
        Assert.Equal("Not Configured", unconfigured.StateLabel);

        var stopped = KasmVncService.ParseProbeOutput("""
            INSTALLED=1
            VERSION=KasmVNC 1.5.2
            CONFIGURED=1
            SERVICE_STATE=inactive
            PORT_OPEN=0
            RESOLUTION=1600x900
            """);
        Assert.Equal("Stopped", stopped.StateLabel);
        Assert.Equal("1600x900", stopped.CurrentResolution);

        var notInstalled = KasmVncService.ParseProbeOutput("INSTALLED=0\nCONFIGURED=0\nSERVICE_STATE=missing\nPORT_OPEN=0\n");
        Assert.False(notInstalled.IsInstalled);
        Assert.Equal("Not Installed", notInstalled.StateLabel);
    }

    [Theory]
    [InlineData("1920x1080", true, 1920, 1080)]
    [InlineData("1280x720", true, 1280, 720)]
    [InlineData("3840x2160", true, 3840, 2160)]
    [InlineData("320x240", false, 0, 0)]
    [InlineData("1920x1080; rm -rf /", false, 0, 0)]
    [InlineData("auto", false, 0, 0)]
    public void KasmVncService_ValidatesResolutionStrings(string input, bool expectedValid, int expectedW, int expectedH)
    {
        var ok = KasmVncService.TryParseResolution(input, out var w, out var h);
        Assert.Equal(expectedValid, ok);
        if (expectedValid)
        {
            Assert.Equal(expectedW, w);
            Assert.Equal(expectedH, h);
        }
    }

    [Fact]
    public async Task KasmVncService_SetResolutionAsync_WritesConfigAndAppliesXrandr_AndRejectsInvalidInput()
    {
        string? capturedScript = null;
        var runner = new FakeProcessRunner(script =>
        {
            capturedScript = script;
            return new ProcessCaptureResult(0, "", "");
        });
        var svc = new KasmVncService(runner);

        var autoRes = await svc.SetResolutionAsync("auto");
        Assert.True(autoRes.Success);
        Assert.Null(capturedScript);

        var fixedRes = await svc.SetResolutionAsync("2560x1440");
        Assert.True(fixedRes.Success);
        Assert.NotNull(capturedScript);
        Assert.Contains("width: 2560", capturedScript, StringComparison.Ordinal);
        Assert.Contains("height: 1440", capturedScript, StringComparison.Ordinal);
        Assert.Contains("xrandr", capturedScript, StringComparison.Ordinal);

        await Assert.ThrowsAsync<ArgumentException>(() => svc.SetResolutionAsync("1920x1080 && whoami"));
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
