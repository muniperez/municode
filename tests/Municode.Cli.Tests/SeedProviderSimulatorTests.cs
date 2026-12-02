// SPDX-License-Identifier: MPL-2.0

using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using Municode.Cli.Commands;
using Municode.Cli.Seed;

namespace Municode.Cli.Tests;

// The endpoint override is process-wide; these tests run alone after the parallel collections.
[CollectionDefinition("SeedSimulatorEnvironment", DisableParallelization = true)]
public sealed class SeedSimulatorEnvironmentCollection;

[Collection("SeedSimulatorEnvironment")]
public sealed class SeedProviderSimulatorTests : IDisposable
{
    private const string Token = SeedProvider.SimulatorCredential;
    private const string OtherCredential = "synthetic-credential-not-for-the-simulator";
    private const string Operation = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Endpoint = "http://127.0.0.1:24680/v1/";
    private readonly string? _previous = Environment.GetEnvironmentVariable(SeedProvider.SimulatorEndpointVariable);

#if MUNICODE_VPS_SIMULATOR
    private static bool SimulatorBuild => true;
#else
    private static bool SimulatorBuild => false;
#endif

    public void Dispose() => SetEndpoint(_previous);

    internal static void SetEndpoint(string? endpoint) =>
        Environment.SetEnvironmentVariable(SeedProvider.SimulatorEndpointVariable, endpoint);

    [Theory]
    [InlineData("hetzner", "api.hetzner.cloud", "/v1/servers")]
    [InlineData("digitalocean", "api.digitalocean.com", "/v2/account")]
    [InlineData("vultr", "api.vultr.com", "/v2/account")]
    public async Task WithoutOverrideProvidersKeepTheirHttpsOriginsAndScope(string providerName, string host, string path)
    {
        SetEndpoint(null);
        var handler = new CaptureHandler();
        using var provider = new SeedProvider(providerName, OtherCredential, handler);

        await provider.GetAccountIdentityAsync(CancellationToken.None);

        Assert.False(provider.IsSimulator);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(Uri.UriSchemeHttps, request.Uri.Scheme);
        Assert.Equal(host, request.Uri.Host);
        Assert.Equal(443, request.Uri.Port);
        Assert.Equal(path, request.Uri.AbsolutePath);
        Assert.Equal(OtherCredential, request.Credential);
        Assert.Equal(SeedGuard.CredentialScope(OtherCredential, Operation), provider.CredentialScope(Operation));
    }

    [Theory]
    [InlineData("http://127.0.0.1:80/v1/", 80)]
    [InlineData("http://127.0.0.1:65535/v1/", 65535)]
    public async Task LoopbackOverrideRequiresAnOptedInBuild(string endpoint, int port)
    {
        SetEndpoint(endpoint);
        var handler = new CaptureHandler();
        if (!SimulatorBuild)
        {
            var error = Assert.Throws<CliCommandException>(() => new SeedProvider("hetzner", Token, handler));
            Assert.Equal(SeedProvider.SimulatorDisabledMessage, error.Message);
            Assert.Empty(handler.Requests);
            return;
        }

        using var provider = new SeedProvider("hetzner", Token, handler);
        await provider.GetAccountIdentityAsync(CancellationToken.None);
        Assert.True(provider.IsSimulator);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(Uri.UriSchemeHttp, request.Uri.Scheme);
        Assert.Equal(port, request.Uri.Port);
        Assert.Equal("/v1/servers", request.Uri.AbsolutePath);
        Assert.Equal(Token, request.Credential);
    }

    [Theory]
    [InlineData("http://localhost:24680/v1/")]
    [InlineData("http://127.1:24680/v1/")]
    [InlineData("http://127.0.0.2:24680/v1/")]
    [InlineData("http://0177.0.0.1:24680/v1/")]
    [InlineData("http://2130706433:24680/v1/")]
    [InlineData("http://[::1]:24680/v1/")]
    [InlineData("http://192.168.64.1:24680/v1/")]
    [InlineData("https://127.0.0.1:24680/v1/")]
    [InlineData("HTTP://127.0.0.1:24680/v1/")]
    [InlineData("http://127.0.0.1/v1/")]
    [InlineData("http://127.0.0.1:0/v1/")]
    [InlineData("http://127.0.0.1:080/v1/")]
    [InlineData("http://127.0.0.1:65536/v1/")]
    [InlineData("http://127.0.0.1:24680/")]
    [InlineData("http://127.0.0.1:24680/v1")]
    [InlineData("http://127.0.0.1:24680/v1/extra")]
    [InlineData("http://127.0.0.1:24680/V1/")]
    [InlineData("http://127.0.0.1:24680/v1/?query=value")]
    [InlineData("http://127.0.0.1:24680/v1/#fragment")]
    [InlineData("http://user:password@127.0.0.1:24680/v1/")]
    [InlineData(" http://127.0.0.1:24680/v1/")]
    [InlineData("http://127.0.0.1:24680/v1/\n")]
    public void InvalidSimulatorEndpointsFailBeforeARequest(string endpoint)
    {
        SetEndpoint(endpoint);
        var handler = new CaptureHandler();
        var error = Assert.Throws<CliCommandException>(() => new SeedProvider("hetzner", Token, handler));
        Assert.Equal(SimulatorBuild ? SeedProvider.SimulatorEndpointMessage : SeedProvider.SimulatorDisabledMessage,
            error.Message);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(OtherCredential)]
    [InlineData("VPS-SIM-TEST-ONLY")]
    [InlineData("vps-sim-test-only2")]
    public void OtherCredentialsFailBeforeARequest(string credential)
    {
        SetEndpoint(Endpoint);
        var handler = new CaptureHandler();
        var error = Assert.Throws<CliCommandException>(() => new SeedProvider("hetzner", credential, handler));
        Assert.Equal(SimulatorBuild ? SeedProvider.SimulatorCredentialMessage : SeedProvider.SimulatorDisabledMessage,
            error.Message);
        Assert.DoesNotContain(credential, error.Message, StringComparison.Ordinal);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("digitalocean")]
    [InlineData("vultr")]
    public void OverrideNeverAppliesToOtherProviders(string providerName)
    {
        SetEndpoint(Endpoint);
        var handler = new CaptureHandler();
        var error = Assert.Throws<CliCommandException>(() => new SeedProvider(providerName, Token, handler));
        Assert.Equal(SimulatorBuild ? SeedProvider.SimulatorProviderMessage : SeedProvider.SimulatorDisabledMessage,
            error.Message);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task SyntheticCredentialWithoutOverrideNeverReachesHetznerInSimulatorBuild()
    {
        SetEndpoint(null);
        var handler = new CaptureHandler();
        if (SimulatorBuild)
        {
            var error = Assert.Throws<CliCommandException>(() => new SeedProvider("hetzner", Token, handler));
            Assert.Equal(SeedProvider.SimulatorMissingEndpointMessage, error.Message);
            Assert.Empty(handler.Requests);
            return;
        }

        using var provider = new SeedProvider("hetzner", Token, handler);
        await provider.GetAccountIdentityAsync(CancellationToken.None);
        Assert.Equal("api.hetzner.cloud", Assert.Single(handler.Requests).Uri.Host);
        Assert.False(provider.IsSimulator);
    }

    [Fact]
    public void SimulatorCredentialScopeBindsTheExactOrigin()
    {
        SetEndpoint(Endpoint);
        if (!SimulatorBuild)
        {
            Assert.Throws<CliCommandException>(() => new SeedProvider("hetzner", Token, new CaptureHandler()));
            return;
        }

        using var first = new SeedProvider("hetzner", Token, new CaptureHandler());
        Assert.NotEqual(SeedGuard.CredentialScope(Token, Operation), first.CredentialScope(Operation));
        Assert.Matches("^[0-9a-f]{64}$", first.CredentialScope(Operation));
        SetEndpoint("http://127.0.0.1:24681/v1/");
        using var otherPort = new SeedProvider("hetzner", Token, new CaptureHandler());
        Assert.NotEqual(first.CredentialScope(Operation), otherPort.CredentialScope(Operation));
        Assert.NotEqual(first.CredentialScope(Operation), first.CredentialScope(new string('b', 32)));
    }

    [Fact]
    public async Task NormalProviderAcceptsSameOriginAbsolutePagination()
    {
        SetEndpoint(null);
        var handler = new CaptureHandler();
        using var provider = new SeedProvider("digitalocean", OtherCredential, handler);

        await provider.SendAsync(HttpMethod.Get, "https://api.digitalocean.com:443/v2/droplets?page=2", null,
            CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("/v2/droplets", request.Uri.AbsolutePath);
        Assert.Equal("?page=2", request.Uri.Query);
    }

    [Theory]
    [InlineData("https://api.digitalocean.com:444/v2/droplets")]
    [InlineData("http://api.digitalocean.com/v2/droplets")]
    [InlineData("https://unrelated.invalid/v2/droplets")]
    [InlineData("https://api.digitalocean.com.evil.invalid/v2/droplets")]
    [InlineData("https://user@api.digitalocean.com/v2/droplets")]
    [InlineData("https://@api.digitalocean.com/v2/droplets")]
    [InlineData("https://api.digitalocean.com/v2/droplets#fragment")]
    [InlineData("/v20/droplets")]
    [InlineData("../droplets")]
    [InlineData("/v2/..%2fprivate")]
    [InlineData("/v2/%5c..%5cprivate")]
    [InlineData("/v2/%252e%252e%252fprivate")]
    public async Task NormalProviderOriginEscapesFailBeforeARequest(string path)
    {
        SetEndpoint(null);
        var handler = new CaptureHandler();
        using var provider = new SeedProvider("digitalocean", OtherCredential, handler);

        var error = await Assert.ThrowsAsync<CliCommandException>(() =>
            provider.SendAsync(HttpMethod.Get, path, null, CancellationToken.None));
        Assert.Contains("authenticated API origin", error.Message);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("http://127.0.0.1:24681/v1/servers")]
    [InlineData("//127.0.0.1:24681/v1/servers")]
    [InlineData("http://127.0.0.2:24680/v1/servers")]
    [InlineData("http://[::1]:24680/v1/servers")]
    [InlineData("https://127.0.0.1:24680/v1/servers")]
    [InlineData("http://user@127.0.0.1:24680/v1/servers")]
    [InlineData("http://@127.0.0.1:24680/v1/servers")]
    [InlineData("http://127.0.0.1:24680/v1/servers#fragment")]
    [InlineData("/v2/servers")]
    [InlineData("/v1evil/servers")]
    [InlineData("../private")]
    [InlineData("/v1/..%2fprivate")]
    [InlineData("/v1/%5c..%5cprivate")]
    [InlineData("/v1/%252e%252e%252fprivate")]
    public async Task SimulatorOriginEscapesFailBeforeARequest(string path)
    {
        SetEndpoint(Endpoint);
        var handler = new CaptureHandler();
        if (!SimulatorBuild)
        {
            Assert.Throws<CliCommandException>(() => new SeedProvider("hetzner", Token, handler));
            return;
        }

        using var provider = new SeedProvider("hetzner", Token, handler);
        var error = await Assert.ThrowsAsync<CliCommandException>(() =>
            provider.SendAsync(HttpMethod.Get, path, null, CancellationToken.None));
        Assert.Contains("authenticated API origin", error.Message);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task RealLoopbackRequestBypassesProxiesAndDoesNotFollowRedirects()
    {
        using var endpoint = new LocalEndpoint();
        using var proxy = new LocalEndpoint();
        using var redirectTarget = new LocalEndpoint();
        SetEndpoint(endpoint.BaseAddress);
        if (!SimulatorBuild)
        {
            Assert.Throws<CliCommandException>(() => new SeedProvider("hetzner", Token));
            Assert.False(endpoint.HasPendingRequest);
            return;
        }

        var oldProxy = HttpClient.DefaultProxy;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            HttpClient.DefaultProxy = new WebProxy(new Uri(proxy.BaseAddress).GetLeftPart(UriPartial.Authority));
            var response = endpoint.RespondAsync(HttpStatusCode.OK, null, timeout.Token);
            using (var provider = new SeedProvider("hetzner", Token))
                await provider.GetAccountIdentityAsync(timeout.Token);
            var request = await response;
            Assert.Equal("GET /v1/servers?per_page=1 HTTP/1.1", request[0]);
            Assert.Contains(request, line => line.Equals("Authorization: Bearer " + Token, StringComparison.OrdinalIgnoreCase));
            Assert.False(proxy.HasPendingRequest);

            var redirect = endpoint.RespondAsync(HttpStatusCode.Redirect, redirectTarget.BaseAddress + "servers", timeout.Token);
            using var redirected = new SeedProvider("hetzner", Token);
            var error = await Assert.ThrowsAsync<CliCommandException>(() => redirected.GetAccountIdentityAsync(timeout.Token));
            Assert.Contains("HTTP 302", error.Message);
            await redirect;
            Assert.False(redirectTarget.HasPendingRequest);
            Assert.False(proxy.HasPendingRequest);
        }
        finally
        {
            HttpClient.DefaultProxy = oldProxy;
        }
    }

    internal sealed class CaptureHandler : HttpMessageHandler
    {
        public readonly List<(Uri Uri, string? Credential)> Requests = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.RequestUri!, request.Headers.Authorization?.Parameter));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    servers = Array.Empty<object>(),
                    account = new { uuid = "user", email = "synthetic@example.invalid" }
                })
            });
        }
    }

    private sealed class LocalEndpoint : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        public LocalEndpoint() => _listener.Start();
        public string BaseAddress => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/v1/";
        public bool HasPendingRequest => _listener.Pending();
        public void Dispose() => _listener.Stop();

        public async Task<string[]> RespondAsync(HttpStatusCode status, string? location, CancellationToken ct)
        {
            using var connection = await _listener.AcceptTcpClientAsync(ct);
            using var stream = connection.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            var lines = new List<string>();
            while (await reader.ReadLineAsync(ct) is { Length: > 0 } line) lines.Add(line);
            var body = status == HttpStatusCode.OK ? """{"servers":[]}""" : "";
            var response = $"HTTP/1.1 {(int)status} {status}\r\nContent-Type: application/json\r\n"
                + $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n"
                + (location is null ? "" : $"Location: {location}\r\n") + "\r\n" + body;
            await stream.WriteAsync(Encoding.UTF8.GetBytes(response), ct);
            return lines.ToArray();
        }
    }
}
