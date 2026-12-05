using System.Net;
using MineLauncher.Core.Auth;
using MineLauncher.Core.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace MineLauncher.Core.Tests;

/// <summary>
/// Exercises the Ely.by loopback listener for real, without touching the internet: a fake "browser" hits
/// 127.0.0.1 with a crafted callback and the test asserts the CSRF/branch handling. The listener is the one
/// attackable surface of the OAuth flow, so it deserves executable coverage, not a comment.
/// </summary>
public sealed class ElyAuthProviderTests
{
    private static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string? StateFrom(string authorizeUrl)
    {
        var index = authorizeUrl.IndexOf('?');
        if (index < 0)
            return null;

        foreach (var pair in authorizeUrl[(index + 1)..].Split('&'))
        {
            var parts = pair.Split('=', 2);
            if (parts.Length == 2 && parts[0] == "state")
                return Uri.UnescapeDataString(parts[1]);
        }

        return null;
    }

    private static void Fire(int port, string query)
        => _ = Task.Run(async () =>
        {
            try
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                await client.GetAsync($"http://127.0.0.1:{port}/oauth/ely/?{query}");
            }
            catch
            {
                // The listener may close first; the provider result is what the test asserts.
            }
        });

    private static ElyAuthProvider Build(int port, Action<string> onAuthorize, TimeSpan? timeout = null, bool usePkce = false)
    {
        var config = new LauncherConfig(
            new LauncherConfig.ElySection("test-client", "test-secret", port, usePkce),
            new LauncherConfig.ModrinthSection("test-agent"));

        // A non-existent file makes the provider fall back to the supplied config: no user launcher.json.
        var configProvider = new LauncherConfigProvider(
            Path.Combine(Path.GetTempPath(), "ml-missing-" + Guid.NewGuid().ToString("N")),
            config);

        return new ElyAuthProvider(
            configProvider,
            new StubHttpClientFactory(),
            openBrowser: url => { onAuthorize(url); return true; },
            callbackTimeout: timeout,
            logger: NullLogger<ElyAuthProvider>.Instance);
    }

    [Fact]
    public async Task Callback_WithWrongState_Fails()
    {
        var port = FreePort();
        var provider = Build(port, _ => Fire(port, "state=wrong&code=abc"));

        var result = await provider.LoginAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("state", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Callback_WithCorrectStateButNoCode_Fails()
    {
        var port = FreePort();
        var provider = Build(port, authorizeUrl =>
        {
            var state = StateFrom(authorizeUrl);
            Assert.False(string.IsNullOrEmpty(state));
            Fire(port, "state=" + Uri.EscapeDataString(state!));
        });

        var result = await provider.LoginAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("код", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Callback_WithOAuthError_SurfacesReason()
    {
        var port = FreePort();
        var provider = Build(port, authorizeUrl =>
        {
            var state = StateFrom(authorizeUrl);
            Assert.False(string.IsNullOrEmpty(state));
            Fire(port, "state=" + Uri.EscapeDataString(state!) + "&error=access_denied");
        });

        var result = await provider.LoginAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("access_denied", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task NoCallback_TimesOut()
    {
        var port = FreePort();
        var provider = Build(port, _ => { }, timeout: TimeSpan.FromMilliseconds(200));

        var result = await provider.LoginAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("Таймаут", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PkceDisabled_OmitsChallenge()
    {
        var port = FreePort();
        string? authorizeUrl = null;
        var provider = Build(port, url =>
        {
            authorizeUrl = url;
            Fire(port, "state=wrong");
        });

        await provider.LoginAsync(CancellationToken.None);

        Assert.NotNull(authorizeUrl);
        Assert.DoesNotContain("code_challenge", authorizeUrl, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PkceEnabled_AddsS256Challenge()
    {
        var port = FreePort();
        string? authorizeUrl = null;
        var provider = Build(port, url =>
        {
            authorizeUrl = url;
            Fire(port, "state=wrong");
        }, usePkce: true);

        await provider.LoginAsync(CancellationToken.None);

        Assert.NotNull(authorizeUrl);
        Assert.Contains("code_challenge=", authorizeUrl, StringComparison.Ordinal);
        Assert.Contains("code_challenge_method=S256", authorizeUrl, StringComparison.Ordinal);
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new RejectingHandler());
    }

    /// <summary>Any real HTTP call would mean the test escaped its expected branch; fail loudly instead.</summary>
    private sealed class RejectingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("{\"error\":\"network_disabled_in_tests\"}")
            });
    }
}