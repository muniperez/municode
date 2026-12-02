// SPDX-License-Identifier: MPL-2.0

using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Municode.Cli.Commands;
using Municode.Cli.Seed;
using Municode.Tests.VpsSim;

namespace Municode.Cli.Tests;

// Runs the production seed SeedProvider against the Python Hetzner emulator. Seed keeps its production origin
// (https://api.hetzner.cloud/v1/); a forwarding handler checks every request targets that origin with the seed
// credential and replays it on the loopback emulator, so no request can reach the network.
[Collection("SeedSimulatorEnvironment")]
[Trait("Category", HetznerEmulator.Category)]
public sealed class SeedProviderEmulatorTests : IDisposable
{
    private const string Credential = "synthetic-seed-credential";
    private const string PublicKey = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIGVtdWxhdG9yLWNvbnRyYWN0LXRlc3Qta2V5LTAwMDA seed@vps-sim";
    private static readonly CancellationToken Ct = CancellationToken.None;
    private readonly string? _previous = Environment.GetEnvironmentVariable(SeedProvider.SimulatorEndpointVariable);

    public SeedProviderEmulatorTests() => Environment.SetEnvironmentVariable(SeedProvider.SimulatorEndpointVariable, null);

    public void Dispose() => Environment.SetEnvironmentVariable(SeedProvider.SimulatorEndpointVariable, _previous);

    [VpsSimTheory]
    [InlineData("cx23", "nbg1", "x86", false)]
    [InlineData("cax11", "fsn1", "arm", true)]
    public async Task QuoteAndWorkspaceDefaultsMatchTheEmulatorCatalogAndPricing(
        string size, string region, string architecture, bool datacenterFallback)
    {
        await using var emulator = await HetznerEmulator.StartAsync();
        var forwarder = new Forwarder(emulator);
        using var provider = new SeedProvider("hetzner", Credential, forwarder);

        Assert.Equal("Hetzner project bound to credential scope", await provider.GetAccountIdentityAsync(Ct));
        forwarder.Paths.Clear();
        var quote = await provider.QuoteAsync(Selection(size, region), new string('a', 32), workspaceDefaults: true, Ct);
        var quotePaths = forwarder.Paths.TakeWhile(path => !path.StartsWith("/v1/pricing", StringComparison.Ordinal)).ToArray();
        Assert.Equal(datacenterFallback, quotePaths.Any(path => path.StartsWith("/v1/datacenters?", StringComparison.Ordinal)));

        var type = Find(await emulator.GetAsync("server_types?per_page=100"), "server_types", "name", size);
        var image = Find(await emulator.GetAsync("images?type=system&architecture=" + architecture), "images", "os_version", "24.04");
        var pricing = (await emulator.GetAsync("pricing")).GetProperty("pricing");
        var price = Price(pricing.GetProperty("server_types"), type.GetProperty("id").GetInt32(), region);
        var ipv4 = Price(pricing.GetProperty("primary_ips"), null, region);
        Assert.Equal(image.GetProperty("id").ToString(), quote.Image);
        Assert.Equal(architecture == "arm" ? "linux/arm64" : "linux/amd64", quote.Architecture);
        Assert.Equal((type.GetProperty("cores").GetInt32(), (int)(Money(type, "memory") * 1024), type.GetProperty("disk").GetInt32()),
            (quote.CpuCount, quote.MemoryMiB, quote.DiskGiB));
        Assert.Equal(
        [
            (Net(price, "price_monthly"), Net(price, "price_hourly")),
            (Net(ipv4, "price_monthly"), Net(ipv4, "price_hourly"))
        ], quote.Costs.Select(cost => (cost.Monthly, cost.Hourly ?? 0)));
        Assert.All(quote.Costs, cost => Assert.Equal(pricing.GetProperty("currency").GetString(), cost.Currency));

        // The default coding VM is the cheapest x86 8 GiB type in the region, on x86 Ubuntu even for an arm seed.
        var workspace = Assert.IsType<SeedWorkspaceDefaults>(quote.Workspace);
        var x86Types = (await emulator.GetAsync("server_types?per_page=100")).GetProperty("server_types").EnumerateArray()
            .Where(item => item.GetProperty("architecture").GetString() == "x86" && Money(item, "memory") == 8)
            .Select(item => (Type: item, Price: Price(pricing.GetProperty("server_types"), item.GetProperty("id").GetInt32(), region)))
            .OrderBy(item => Net(item.Price, "price_monthly"))
            .First();
        var x86Image = Find(await emulator.GetAsync("images?type=system&architecture=x86"), "images", "os_version", "24.04");
        Assert.Equal(
            (x86Types.Type.GetProperty("name").GetString(), x86Types.Type.GetProperty("cores").GetInt32(), 8,
                x86Image.GetProperty("id").ToString()),
            (workspace.Sku, workspace.CpuCount, workspace.MemoryGiB, workspace.Image));
        Assert.Equal((Net(x86Types.Price, "price_hourly"), Net(x86Types.Price, "price_monthly")),
            (workspace.Hourly, workspace.Monthly));
        Assert.Equal(Money(pricing.GetProperty("volume").GetProperty("price_per_gb_month"), "net"),
            workspace.VolumeMonthlyRatePerGb);
        Assert.Equal(pricing.GetProperty("currency").GetString(), workspace.Currency);
        Assert.Empty(forwarder.Refused);
    }

    [VpsSimFact]
    public async Task CreateFindAndCleanupReconcileByOperationLabelAcrossPages()
    {
        await using var emulator = await HetznerEmulator.StartAsync();
        var forwarder = new Forwarder(emulator);
        using var provider = new SeedProvider("hetzner", Credential, forwarder);
        var quote = await provider.QuoteAsync(Selection("cx23", "nbg1"), new string('a', 32), workspaceDefaults: false, Ct);
        var state = new SeedState { Id = new string('a', 32), Plan = new(Selection("cx23", "nbg1"), quote, ReleaseFixture()) };

        // Seed lists 100 per page; unrelated servers push the owned server onto the second page.
        await CreateRawServerAsync(emulator, "other-op", new Dictionary<string, string> { ["municode-seed"] = new string('b', 32) });
        for (var index = 0; index < 100; index++)
            await CreateRawServerAsync(emulator, $"foreign-{index}", new Dictionary<string, string> { ["team"] = "other" });
        Assert.Null(await provider.FindServerAsync(state.Id, Ct));

        var created = await provider.CreateServerAsync(state, PublicKey, Ct);
        Assert.Equal((state.Id, "nbg1", "cx23", quote.Image), (created.OperationId, created.Region, created.Size, created.Image));
        var raw = (await emulator.GetAsync("servers/" + created.Id)).GetProperty("server");
        Assert.Equal(created.Address, raw.GetProperty("public_net").GetProperty("ipv4").GetProperty("ip").GetString());
        Assert.Equal("municode-seed-" + state.Id, raw.GetProperty("name").GetString());
        Assert.Equal(state.Id, Assert.Single(raw.GetProperty("labels").EnumerateObject()).Value.GetString());
        Assert.Equal(JsonValueKind.Null, raw.GetProperty("public_net").GetProperty("ipv6").ValueKind);
        Assert.Contains(forwarder.Paths, path => path == "/v1/servers?per_page=100&page=2");

        await emulator.WaitForRunningAsync(created.Id);
        var found = await provider.FindServerAsync(state.Id, Ct);
        Assert.Equal(created, found);

        var duplicate = await CreateRawServerAsync(emulator, "duplicate", new Dictionary<string, string> { ["municode-seed"] = state.Id });
        var ambiguous = await Assert.ThrowsAsync<CliCommandException>(() => provider.FindServerAsync(state.Id, Ct));
        Assert.Contains("More than one operation-owned", ambiguous.Message);

        // Seed never deletes; cleanup is the operator's provider-side delete, which inventory then observes.
        await emulator.DeleteAsync("servers/" + duplicate);
        await emulator.DeleteAsync("servers/" + created.Id);
        Assert.Null(await provider.FindServerAsync(state.Id, Ct));
        Assert.Equal(System.Net.HttpStatusCode.NotFound,
            await emulator.StatusAsync("primary_ips/" + raw.GetProperty("public_net").GetProperty("ipv4").GetProperty("id")));
        Assert.Empty(forwarder.Refused);
    }

    [VpsSimFact]
    public async Task InjectedFaultsFailClosedAndCreateReconcilesWithoutDuplicates()
    {
        await using var emulator = await HetznerEmulator.StartAsync();
        var forwarder = new Forwarder(emulator);
        using var provider = new SeedProvider("hetzner", Credential, forwarder);
        var quote = await provider.QuoteAsync(Selection("cx23", "nbg1"), new string('a', 32), workspaceDefaults: false, Ct);
        var state = new SeedState { Id = new string('a', 32), Plan = new(Selection("cx23", "nbg1"), quote, ReleaseFixture()) };

        await emulator.AddFaultsAsync(new { method = "GET", path = "/v1/servers", kind = "http", status = 429 });
        var limited = await Assert.ThrowsAsync<CliCommandException>(() => provider.FindServerAsync(state.Id, Ct));
        Assert.Contains("HTTP 429", limited.Message);
        Assert.DoesNotContain(Credential, limited.Message);

        // A lost create response still applied; seed refuses to retry and inventory finds exactly one server.
        await emulator.AddFaultsAsync(new { method = "POST", path = "/v1/servers", kind = "outcome_unknown" });
        var unknown = await Assert.ThrowsAsync<CliCommandException>(() => provider.CreateServerAsync(state, PublicKey, Ct));
        Assert.Contains("HTTP 504", unknown.Message);
        var found = await provider.FindServerAsync(state.Id, Ct);
        Assert.NotNull(found);
        Assert.Equal(1, (await emulator.GetAsync("servers")).GetProperty("meta").GetProperty("pagination")
            .GetProperty("total_entries").GetInt32());
        Assert.Equal(["GET /v1/servers http", "POST /v1/servers outcome_unknown"], await emulator.FiredFaultsAsync());
        Assert.Empty(forwarder.Refused);
    }

    private static SeedSelection Selection(string size, string region) => new(
        "hetzner", region, size, "console.example.com", "api.example.com", "workspaces.example.net", "municode-v1.2.3");

    private static SeedReleaseIdentity ReleaseFixture() => new(
        "municode-v1.2.3", "municode", "https://github.com/muniperez/municode",
        new string('a', 40), "municode-1.2.3-linux-any.tar.gz",
        new string('b', 64), new string('c', 64), "github-sigstore");

    private static async Task<string> CreateRawServerAsync(HetznerEmulator emulator, string name, Dictionary<string, string> labels) =>
        (await emulator.PostAsync("servers", new { name, location = "fsn1", server_type = "cx23", image = 1001, labels }))
        .GetProperty("server").GetProperty("id").ToString();

    private static JsonElement Find(JsonElement page, string field, string property, string value) =>
        Assert.Single(page.GetProperty(field).EnumerateArray(), item => item.GetProperty(property).ToString() == value);

    private static JsonElement Price(JsonElement entries, int? id, string region) =>
        Assert.Single(entries.EnumerateArray()
                .Where(entry => id is null || entry.GetProperty("id").GetInt32() == id)
                .Single(entry => id is not null || entry.GetProperty("type").GetString() == "ipv4")
                .GetProperty("prices").EnumerateArray(),
            entry => entry.GetProperty("location").GetString() == region);

    private static decimal Money(JsonElement value, string property) =>
        decimal.Parse(value.GetProperty(property).ToString(), CultureInfo.InvariantCulture);

    private static decimal Net(JsonElement price, string property) => Money(price.GetProperty(property), "net");

    private sealed class Forwarder(HetznerEmulator emulator) : HttpMessageHandler
    {
        private static readonly Uri Production = new("https://api.hetzner.cloud/v1/");
        private readonly HttpClient _emulator = HetznerEmulator.NewClient(emulator.BaseUri);

        public List<string> Paths { get; } = [];
        public List<string> Refused { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.GetLeftPart(UriPartial.Authority) != Production.GetLeftPart(UriPartial.Authority)
                || !uri.AbsolutePath.StartsWith(Production.AbsolutePath, StringComparison.Ordinal)
                || request.Headers.Authorization?.ToString() != "Bearer " + Credential)
            {
                Refused.Add(uri.ToString());
                throw new HttpRequestException("Seed contract tests may only reach the loopback emulator.");
            }
            Paths.Add(uri.PathAndQuery);
            using var forward = new HttpRequestMessage(request.Method,
                new Uri(emulator.BaseUri, uri.PathAndQuery[Production.AbsolutePath.Length..]));
            forward.Headers.Authorization = new AuthenticationHeaderValue("Bearer", HetznerEmulator.Token);
            if (request.Content is not null)
            {
                forward.Content = new ByteArrayContent(await request.Content.ReadAsByteArrayAsync(ct));
                foreach (var header in request.Content.Headers)
                    forward.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            using var response = await _emulator.SendAsync(forward, ct);
            var copy = new HttpResponseMessage(response.StatusCode)
            {
                Content = new ByteArrayContent(await response.Content.ReadAsByteArrayAsync(ct)),
                RequestMessage = request
            };
            foreach (var header in response.Content.Headers)
                copy.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            return copy;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _emulator.Dispose();
            base.Dispose(disposing);
        }
    }
}
