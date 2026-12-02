using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Municode.Api.Extensions;
using Municode.Common.Models;
using Municode.Common.Providers;
using Municode.Common.Providers.DigitalOcean;
using Municode.Common.Providers.Hetzner;
using Municode.Common.Providers.Vultr;
using Municode.Common.Services;

namespace Municode.Tests;

public sealed class ProviderEndpointGuardTests
{
    private const string Simulator = "http://192.168.5.2:18480/v1/";

    private static IConfiguration Config(params (string Key, string Value)[] values) => new ConfigurationBuilder()
        .AddInMemoryCollection(values.ToDictionary(x => x.Key, x => (string?)x.Value)).Build();

    private static async Task<Exception?> StartAsync(IConfiguration configuration)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddConfiguration(configuration);
        builder.Services.AddProviderEndpointOptions(builder.Configuration);
        using var host = builder.Build();
        try { await host.StartAsync(); await host.StopAsync(); return null; }
        catch (OptionsValidationException ex) { return ex; }
    }

    [Fact]
    public async Task DefaultConfigurationStartsWithDefaultOrigins()
    {
        Assert.Null(await StartAsync(Config()));
        Assert.Null(await StartAsync(Config(("Providers:Hetzner:BaseUrl", "https://api.hetzner.cloud/v1"),
            ("Providers:DigitalOcean:BaseUrl", "https://api.digitalocean.com/v2/"), ("Providers:Vultr:BaseUrl", "https://api.vultr.com/v2"))));
    }

    [Theory]
    [InlineData("http://192.168.5.2:18480/v1/")]
    [InlineData("https://attacker.example/v1/")]
    [InlineData("http://api.hetzner.cloud/v1/")]
    [InlineData("https://api.hetzner.cloud/v2/")]
    public async Task NonDefaultHetznerEndpointWithoutSimulatorOnlyFailsStartup(string url)
    {
        var error = await StartAsync(Config(("Providers:Hetzner:BaseUrl", url)));
        Assert.IsType<OptionsValidationException>(error);
        Assert.DoesNotContain("attacker", error!.Message);
    }

    [Theory]
    [InlineData("http://10.0.0.1:8080/v1/")]
    [InlineData("http://172.16.0.1:1/v1/")]
    [InlineData("http://172.31.255.254:65535/v1/")]
    [InlineData("http://192.168.5.2:18480/v1")]
    public async Task SimulatorOnlyAcceptsRfc1918HttpEndpoint(string url) =>
        Assert.Null(await StartAsync(Config(("Providers:Hetzner:BaseUrl", url), ("Providers:Hetzner:SimulatorOnly", "true"))));

    [Theory]
    [InlineData("https://api.hetzner.cloud/v1/")]
    [InlineData("https://192.168.5.2:18480/v1/")]
    [InlineData("http://127.0.0.1:18480/v1/")]
    [InlineData("http://169.254.1.1:18480/v1/")]
    [InlineData("http://8.8.8.8:18480/v1/")]
    [InlineData("http://172.32.0.1:18480/v1/")]
    [InlineData("http://emulator.local:18480/v1/")]
    [InlineData("http://192.168.005.2:18480/v1/")]
    [InlineData("http://192.168.5.256:18480/v1/")]
    [InlineData("http://192.168.5.2:65536/v1/")]
    [InlineData("http://192.168.5.2/v1/")]
    [InlineData("http://192.168.5.2:18480/v2/")]
    [InlineData("http://user@192.168.5.2:18480/v1/")]
    [InlineData("http://192.168.5.2:18480/v1/?x=1")]
    public async Task SimulatorOnlyRefusesOtherEndpoints(string url) =>
        Assert.IsType<OptionsValidationException>(await StartAsync(
            Config(("Providers:Hetzner:BaseUrl", url), ("Providers:Hetzner:SimulatorOnly", "true"))));

    [Theory]
    [InlineData("Providers:DigitalOcean:BaseUrl", "http://192.168.5.2:18480/v2/")]
    [InlineData("Providers:DigitalOcean:BaseUrl", "https://api.digitalocean.com/v1/")]
    [InlineData("Providers:Vultr:BaseUrl", "http://192.168.5.2:18480/v2/")]
    [InlineData("Providers:Vultr:BaseUrl", "https://api.vultr.example/v2/")]
    public async Task NonDefaultDigitalOceanOrVultrEndpointFailsStartup(string key, string url)
    {
        Assert.IsType<OptionsValidationException>(await StartAsync(Config((key, url))));
        // No simulator mode exists for these providers.
        Assert.IsType<OptionsValidationException>(await StartAsync(Config((key, url), ("Providers:Hetzner:SimulatorOnly", "true"),
            ("Providers:Hetzner:BaseUrl", Simulator))));
    }

    [Fact]
    public void ApiRegistrationValidatesProviderEndpoints()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMunicodeApi(Config(("Providers:Vultr:BaseUrl", "http://192.168.5.2:18480/v2/"),
            ("Providers:Hetzner:BaseUrl", Simulator), ("Providers:Hetzner:SimulatorOnly", "true")));
        using var provider = services.BuildServiceProvider();
        var hetzner = provider.GetRequiredService<IOptions<HetznerOptions>>().Value;
        Assert.True(hetzner.SimulatorOnly);
        Assert.Equal(Simulator, hetzner.BaseUrl);
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<VultrOptions>>().Value);
        Assert.Equal(DigitalOceanOptions.DefaultBaseUrl, provider.GetRequiredService<IOptions<DigitalOceanOptions>>().Value.BaseUrl);
    }
}

public sealed class HetznerSimulatorOnlyTests
{
    private const string Endpoint = "http://192.168.5.2:18480/v1/";

    private static readonly Dictionary<string, string> Labels = new()
    {
        ["managed-by"] = "municode", ["organization"] = "org_sim", ["workspace"] = "workspace_sim", ["kind"] = "primary"
    };

    private static HetznerClient Client(string credential, HttpMessageHandler handler, bool simulatorOnly = true) =>
        new(new HttpClient(handler), new HetznerOptions { ApiToken = credential, BaseUrl = Endpoint, SimulatorOnly = simulatorOnly });

    [Theory]
    [InlineData("real-looking-provider-token")]
    [InlineData("")]
    [InlineData("VPS-SIM-TEST-ONLY")]
    public async Task SimulatorOnlyClientRefusesNonSyntheticCredentialBeforeSending(string credential)
    {
        var handler = new TestHttpMessageHandler();
        var client = Client(credential, handler);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.FindWorkspaceServersAsync(Labels, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetWorkspaceVolumeAsync("1", default));
        Assert.Empty(handler.RecordedRequests);
        if (credential.Length > 0) Assert.DoesNotContain(credential, error.Message);
    }

    [Fact]
    public async Task SimulatorOnlyClientSendsSyntheticCredentialToSimulator()
    {
        var handler = new TestHttpMessageHandler();
        handler.QueueJsonResponse("""{"servers":[]}""");
        Assert.Empty(await Client(HetznerOptions.SimulatorCredential, handler).FindWorkspaceServersAsync(Labels, default));
        var request = Assert.Single(handler.RecordedRequests);
        Assert.StartsWith(Endpoint + "servers", request.Uri);
        Assert.Equal("Bearer " + HetznerOptions.SimulatorCredential, request.AuthorizationHeader);
    }

    [Fact]
    public async Task UnmarkedClientKeepsExistingCredentialBehavior()
    {
        var handler = new TestHttpMessageHandler();
        handler.QueueJsonResponse("""{"servers":[]}""");
        Assert.Empty(await Client("ordinary-token", handler, simulatorOnly: false).FindWorkspaceServersAsync(Labels, default));
        Assert.Single(handler.RecordedRequests);
    }

    private sealed class Http(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler);
    }

    private static ProviderAccountClientFactory Factory(HttpMessageHandler handler, HetznerOptions hetzner) =>
        new(null!, null!, new Http(handler), Options.Create(hetzner), Options.Create(new DigitalOceanOptions()), Options.Create(new VultrOptions()));

    [Fact]
    public async Task AccountFactoryPassesSimulatorOnlyAndRefusesRealCredential()
    {
        var handler = new TestHttpMessageHandler();
        handler.QueueJsonResponse("""{"servers":[]}""");
        var factory = Factory(handler, new HetznerOptions { BaseUrl = Endpoint, SimulatorOnly = true });
        var account = new ProviderAccount { Id = "provider_sim", ProviderType = CloudProvider.Hetzner };

        var refused = Assert.Throws<ProviderCatalogException>(() => factory.CreateCandidate(account, "real-looking-provider-token"));
        Assert.Equal("provider_credential_invalid", refused.Code);
        Assert.DoesNotContain("real-looking-provider-token", refused.Message);

        var client = factory.CreateCandidate(account, HetznerOptions.SimulatorCredential);
        Assert.Empty(await client.FindWorkspaceServersAsync(Labels, default));
        Assert.StartsWith(Endpoint + "servers", Assert.Single(handler.RecordedRequests).Uri);
    }

    [Fact]
    public void AccountFactoryKeepsOtherProvidersAndDefaultHetznerUnchanged()
    {
        var factory = Factory(new TestHttpMessageHandler(), new HetznerOptions());
        Assert.IsType<HetznerClient>(factory.CreateCandidate(
            new ProviderAccount { Id = "provider_h", ProviderType = CloudProvider.Hetzner }, "ordinary-token"));
        Assert.IsType<VultrClient>(factory.CreateCandidate(
            new ProviderAccount { Id = "provider_v", ProviderType = CloudProvider.Vultr }, "ordinary-token"));
    }
}
