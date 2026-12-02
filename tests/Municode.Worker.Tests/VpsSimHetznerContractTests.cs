// SPDX-License-Identifier: MPL-2.0

using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Municode.Common.Models;
using Municode.Common.Providers;
using Municode.Common.Providers.Common;
using Municode.Common.Providers.DigitalOcean;
using Municode.Common.Providers.Hetzner;
using Municode.Common.Providers.Vultr;
using Municode.Tests.VpsSim;

namespace Municode.Worker.Tests;

// Runs the production worker HetznerClient, built by the account factory with the worker's handler stack,
// against the Python emulator on loopback. Emulator-only semantics are covered by tools/vps-sim/tests.
[Trait("Category", HetznerEmulator.Category)]
public sealed class VpsSimHetznerContractTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly string[] Management = ["203.0.113.10/32"];
    private static readonly Dictionary<string, string> Owner = Labels("ws-sim");
    private static readonly Dictionary<string, string> Other = Labels("ws-other");

    [VpsSimFact]
    public async Task WorkspaceLifecycleCreatesSecuresAttachesAndRemovesEveryResource()
    {
        await using var emulator = await HetznerEmulator.StartAsync();
        using var http = new ProviderHttp(emulator);
        var client = http.Client();

        var image = await client.GetWorkspaceImageAsync("1001", Ct);
        Assert.NotNull(image);
        Assert.Equal(("available", "system", "x86", "ubuntu"), (image.Status, image.Type, image.Architecture, image.OsFlavor));
        Assert.Null(await client.GetWorkspaceImageAsync("999999", Ct));

        var firewall = await client.CreateWorkspaceFirewallAsync("ws-sim-fw", Management, Owner, Ct);
        var rules = (await emulator.GetAsync("firewalls/" + firewall.Id)).GetProperty("firewall").GetProperty("rules")
            .EnumerateArray().ToArray();
        var inbound = Assert.Single(rules, rule => rule.GetProperty("direction").GetString() == "in");
        Assert.Equal(("tcp", "22"), (inbound.GetProperty("protocol").GetString(), inbound.GetProperty("port").GetString()));
        Assert.Equal(Management, Strings(inbound.GetProperty("source_ips")));
        Assert.All(rules.Where(rule => rule.GetProperty("direction").GetString() == "out"), rule =>
            Assert.Equal(["0.0.0.0/0", "::/0"], Strings(rule.GetProperty("destination_ips"))));
        Assert.Equal(firewall.Id, Assert.Single(await client.FindWorkspaceFirewallsAsync(Owner, Ct)).Id);

        var created = await client.CreateWorkspaceServerAsync(
            new WorkspaceCloudCreate("ws-sim-1", "cx33", "fsn1", image.Id, "#cloud-config\n", firewall.Id, Owner), Ct);
        Assert.Equal("initializing", created.Server.Status);
        Assert.Equal(("servers", "running"), (created.Action.Resource, created.Action.Status));
        Assert.Equal([firewall.Id], created.Server.FirewallIds);
        Assert.False(created.Server.FirewallsApplied);
        Assert.Equal("success", (await WaitForActionAsync(client, created.Action)).Status);

        var server = await client.GetWorkspaceServerAsync(created.Server.Id, Ct);
        Assert.NotNull(server);
        Assert.Equal(("running", "fsn1", "cx33", image.Id), (server.Status, server.Region, server.Sku, server.ImageId));
        Assert.Equal((created.Server.Ipv4, created.Server.PrimaryIpId), (server.Ipv4, server.PrimaryIpId));
        Assert.NotNull(server.Ipv4);
        Assert.True(server.FirewallsApplied);
        Assert.Equal(Owner.OrderBy(p => p.Key), server.Labels.OrderBy(p => p.Key));
        Assert.Equal(server.Id, Assert.Single(await client.FindWorkspaceServersAsync(Owner, Ct)).Id);
        Assert.Empty(await client.FindWorkspaceServersAsync(Other, Ct));

        var attached = await Assert.ThrowsAsync<WorkspaceFirewallAttachedException>(
            () => client.DeleteWorkspaceFirewallAsync(firewall.Id, Owner, Ct));
        Assert.Equal([server.Id], attached.ServerIds);

        await client.SecureWorkspacePrimaryIpAsync(server, Owner, Ct);
        var address = (await emulator.GetAsync("primary_ips/" + server.PrimaryIpId)).GetProperty("primary_ip");
        Assert.True(address.GetProperty("auto_delete").GetBoolean());
        Assert.Equal("ws-sim", address.GetProperty("labels").GetProperty("workspace").GetString());
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.DeleteWorkspacePrimaryIpAsync(server.PrimaryIpId!, Owner, Ct));

        var allocation = await client.CreateWorkspaceVolumeAsync("ws-sim-data", 10, "fsn1", Owner, Ct);
        var volume = allocation.Volume;
        Assert.Equal(("ext4", (string?)null, 10), (volume.Filesystem, volume.ServerId, volume.SizeGb));
        Assert.Equal("/dev/disk/by-id/" + client.GetWorkspaceVolumeDeviceId(volume), volume.Device);
        Assert.Equal("success", allocation.Action?.Status);
        Assert.Equal(volume.Id, Assert.Single(await client.FindWorkspaceVolumesAsync(Owner, Ct)).Id);

        var attach = await client.AttachWorkspaceVolumeAsync(volume.Id, server.Id, Owner, Ct);
        Assert.Equal("success", (await WaitForActionAsync(client, attach!)).Status);
        Assert.Equal(server.Id, (await client.GetWorkspaceVolumeAsync(volume.Id, Ct))!.ServerId);
        Assert.Null(await client.AttachWorkspaceVolumeAsync(volume.Id, server.Id, Owner, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.DeleteWorkspaceVolumeAsync(volume.Id, Owner, Ct));

        var detach = await client.DetachWorkspaceVolumeAsync(volume.Id, server.Id, Owner, Ct);
        Assert.Equal("success", (await WaitForActionAsync(client, detach!)).Status);
        Assert.Null((await client.GetWorkspaceVolumeAsync(volume.Id, Ct))!.ServerId);
        Assert.Null(await client.DetachWorkspaceVolumeAsync(volume.Id, server.Id, Owner, Ct));
        await client.DeleteWorkspaceVolumeAsync(volume.Id, Owner, Ct);
        Assert.Null(await client.GetWorkspaceVolumeAsync(volume.Id, Ct));
        Assert.Empty(await client.FindWorkspaceVolumesAsync(Owner, Ct));

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.DeleteWorkspaceServerAsync(server.Id, Other, Ct));
        Assert.NotNull(await client.GetWorkspaceServerAsync(server.Id, Ct));
        var deleted = await client.DeleteWorkspaceServerAsync(server.Id, Owner, Ct);
        Assert.Equal("success", deleted?.Status);
        Assert.Null(await client.GetWorkspaceServerAsync(server.Id, Ct));
        Assert.Null(await client.DeleteWorkspaceServerAsync(server.Id, Owner, Ct));
        // The secured address follows the server (auto_delete); deleting it again is a no-op.
        Assert.Equal(HttpStatusCode.NotFound, await emulator.StatusAsync("primary_ips/" + server.PrimaryIpId));
        await client.DeleteWorkspacePrimaryIpAsync(server.PrimaryIpId!, Owner, Ct);

        await client.DeleteWorkspaceFirewallAsync(firewall.Id, Owner, Ct);
        Assert.Empty(await client.FindWorkspaceFirewallsAsync(Owner, Ct));
        await client.DeleteWorkspaceFirewallAsync(firewall.Id, Owner, Ct);
    }

    [VpsSimFact]
    public async Task InventoryFollowsPaginationAndExactLabelSelectors()
    {
        await using var emulator = await HetznerEmulator.StartAsync();
        using var http = new ProviderHttp(emulator);
        var client = http.Client();
        var owned = new List<string>();
        // The worker lists 50 per page, so 51 owned firewalls need a second page.
        for (var index = 0; index < 51; index++)
        {
            owned.Add((await client.CreateWorkspaceFirewallAsync($"owned-{index}", Management, Owner, Ct)).Id);
            if (index % 10 == 0)
                await client.CreateWorkspaceFirewallAsync($"other-{index}", Management, Other, Ct);
        }

        var found = await client.FindWorkspaceFirewallsAsync(Owner, Ct);
        Assert.Equal(owned, found.Select(firewall => firewall.Id));
        Assert.Equal(6, (await client.FindWorkspaceFirewallsAsync(Other, Ct)).Count);
        Assert.Empty(await client.FindWorkspaceFirewallsAsync(new Dictionary<string, string>(Owner) { ["kind"] = "replica" }, Ct));
    }

    [VpsSimFact]
    public async Task RetainedPrimaryIpIsDeletedOnlyWhenUnassignedAndOwned()
    {
        await using var emulator = await HetznerEmulator.StartAsync();
        using var http = new ProviderHttp(emulator);
        var client = http.Client();
        var server = await CreateRunningServerAsync(client, "ws-sim-ip");
        await client.SecureWorkspacePrimaryIpAsync(server, Owner, Ct);
        using (var retain = await emulator.Api.PutAsync("primary_ips/" + server.PrimaryIpId,
                   JsonContent(new { auto_delete = false })))
            retain.EnsureSuccessStatusCode();
        await client.DeleteWorkspaceServerAsync(server.Id, Owner, Ct);

        var address = (await emulator.GetAsync("primary_ips/" + server.PrimaryIpId)).GetProperty("primary_ip");
        Assert.Equal(JsonValueKind.Null, address.GetProperty("assignee_id").ValueKind);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.DeleteWorkspacePrimaryIpAsync(server.PrimaryIpId!, Other, Ct));
        Assert.Equal(HttpStatusCode.OK, await emulator.StatusAsync("primary_ips/" + server.PrimaryIpId));
        await client.DeleteWorkspacePrimaryIpAsync(server.PrimaryIpId!, Owner, Ct);
        Assert.Equal(HttpStatusCode.NotFound, await emulator.StatusAsync("primary_ips/" + server.PrimaryIpId));
    }

    [VpsSimFact]
    public async Task InjectedFaultsSurfaceAndReconcileThroughTheProductionClient()
    {
        await using var emulator = await HetznerEmulator.StartAsync();
        using var http = new ProviderHttp(emulator);
        var client = http.Client();
        var firewall = await client.CreateWorkspaceFirewallAsync("ws-sim-fw", Management, Owner, Ct);

        // A create whose outcome is unknown applies once; inventory by ownership labels reconciles it.
        await emulator.AddFaultsAsync(new { method = "POST", path = "/v1/servers", kind = "outcome_unknown" });
        var unknown = await Assert.ThrowsAsync<ProviderApiException>(() => client.CreateWorkspaceServerAsync(
            new WorkspaceCloudCreate("ws-sim-1", "cx33", "fsn1", "1001", "#cloud-config\n", firewall.Id, Owner), Ct));
        Assert.Equal(HttpStatusCode.GatewayTimeout, unknown.StatusCode);
        var server = Assert.Single(await client.FindWorkspaceServersAsync(Owner, Ct));
        Assert.Equal(1, (await emulator.GetAsync("servers")).GetProperty("meta").GetProperty("pagination")
            .GetProperty("total_entries").GetInt32());
        await emulator.WaitForRunningAsync(server.Id);

        // GETs retry transient 429s like the worker's handler; exhausted retries surface the status.
        await emulator.AddFaultsAsync(new { method = "GET", path = "/v1/servers/*", kind = "http", status = 429, times = 2 });
        Assert.Equal("running", (await client.GetWorkspaceServerAsync(server.Id, Ct))!.Status);
        await emulator.AddFaultsAsync(new { method = "GET", path = "/v1/servers/*", kind = "http", status = 429, times = 3 });
        var limited = await Assert.ThrowsAsync<ProviderApiException>(() => client.GetWorkspaceServerAsync(server.Id, Ct));
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);

        var volume = (await client.CreateWorkspaceVolumeAsync("ws-sim-data", 10, "fsn1", Owner, Ct)).Volume;
        await emulator.AddFaultsAsync(
            new { method = "POST", path = "/v1/volumes/*/actions/attach", kind = "action_running", polls = 2 },
            new { method = "POST", path = "/v1/volumes/*/actions/detach", kind = "action_error", code = "volume_busy" });
        var attach = await client.AttachWorkspaceVolumeAsync(volume.Id, server.Id, Owner, Ct);
        Assert.Equal("running", attach!.Status);
        Assert.Equal("running", (await client.GetWorkspaceActionAsync("volumes", attach.Id, Ct)).Status);
        Assert.Equal("success", (await client.GetWorkspaceActionAsync("volumes", attach.Id, Ct)).Status);
        Assert.Equal(server.Id, (await client.GetWorkspaceVolumeAsync(volume.Id, Ct))!.ServerId);
        // Actions poll only through their own resource.
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetWorkspaceActionAsync("firewalls", attach.Id, Ct));

        var failed = await client.DetachWorkspaceVolumeAsync(volume.Id, server.Id, Owner, Ct);
        Assert.Equal("error", failed!.Status);
        Assert.Equal("error", (await client.GetWorkspaceActionAsync("volumes", failed.Id, Ct)).Status);
        Assert.Equal(server.Id, (await client.GetWorkspaceVolumeAsync(volume.Id, Ct))!.ServerId);
        Assert.Equal("success", (await WaitForActionAsync(client,
            (await client.DetachWorkspaceVolumeAsync(volume.Id, server.Id, Owner, Ct))!)).Status);
        await client.DeleteWorkspaceVolumeAsync(volume.Id, Owner, Ct);

        // A delete whose response is lost still applied; the retry reconciles through 404.
        await emulator.AddFaultsAsync(new { method = "DELETE", path = "/v1/servers/*", kind = "outcome_unknown" });
        var lost = await Assert.ThrowsAsync<ProviderApiException>(() => client.DeleteWorkspaceServerAsync(server.Id, Owner, Ct));
        Assert.Equal(HttpStatusCode.GatewayTimeout, lost.StatusCode);
        Assert.Null(await client.DeleteWorkspaceServerAsync(server.Id, Owner, Ct));
        await client.DeleteWorkspaceFirewallAsync(firewall.Id, Owner, Ct);

        var fired = await emulator.FiredFaultsAsync();
        Assert.Equal(
        [
            "POST /v1/servers outcome_unknown",
            .. Enumerable.Repeat($"GET /v1/servers/{server.Id} http", 5),
            $"POST /v1/volumes/{volume.Id}/actions/attach action_running",
            $"POST /v1/volumes/{volume.Id}/actions/detach action_error",
            $"DELETE /v1/servers/{server.Id} outcome_unknown"
        ], fired);
    }

    private static Dictionary<string, string> Labels(string workspace) => new()
    {
        ["managed-by"] = WorkspaceOwnership.Manager,
        ["organization"] = "org-sim",
        ["workspace"] = workspace,
        ["kind"] = "primary"
    };

    private static string[] Strings(JsonElement array) => array.EnumerateArray().Select(item => item.GetString()!).ToArray();

    private static StringContent JsonContent(object body) =>
        new(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json");

    private static async Task<WorkspaceCloudServer> CreateRunningServerAsync(IDevelopmentWorkspaceProvider client, string name)
    {
        var firewall = await client.CreateWorkspaceFirewallAsync(name + "-fw", Management, Owner, Ct);
        var created = await client.CreateWorkspaceServerAsync(
            new WorkspaceCloudCreate(name, "cx33", "fsn1", "1001", "#cloud-config\n", firewall.Id, Owner), Ct);
        Assert.Equal("success", (await WaitForActionAsync(client, created.Action)).Status);
        return (await client.GetWorkspaceServerAsync(created.Server.Id, Ct))!;
    }

    private static async Task<WorkspaceCloudAction> WaitForActionAsync(IDevelopmentWorkspaceProvider client, WorkspaceCloudAction action)
    {
        for (var attempt = 0; attempt < 200 && action.Status == "running"; attempt++)
        {
            await Task.Delay(25);
            action = await client.GetWorkspaceActionAsync(action.Resource, action.Id, Ct);
        }
        return action;
    }

    // The worker's named provider client: no redirects or cookies, GET-only transient retries (shortened delay).
    // A guard under the retry handler records any request that would leave the emulator's loopback origin.
    private sealed class ProviderHttp(HetznerEmulator emulator) : IHttpClientFactory, IDisposable
    {
        private readonly List<HttpClient> _clients = [];
        private readonly LoopbackGuard _guard = new(emulator.BaseUri);

        public HttpClient CreateClient(string name)
        {
            Assert.Equal(ProviderAccountClientFactory.HttpClientName, name);
            var client = new HttpClient(new ResilientHttpRetryHandler(_guard, maxRetries: 2,
                baseDelay: TimeSpan.FromMilliseconds(10)), disposeHandler: false)
            { Timeout = TimeSpan.FromSeconds(30) };
            _clients.Add(client);
            return client;
        }

        public IDevelopmentWorkspaceProvider Client()
        {
            var options = new HetznerOptions { BaseUrl = emulator.BaseUri.ToString(), SimulatorOnly = true };
            var factory = new ProviderAccountClientFactory(null!, null!, this, Options.Create(options),
                Options.Create(new DigitalOceanOptions()), Options.Create(new VultrOptions()));
            var client = factory.CreateCandidate(
                new ProviderAccount { Id = "provider_sim", ProviderType = CloudProvider.Hetzner }, HetznerEmulator.Token);
            return Assert.IsType<HetznerClient>(client);
        }

        public void Dispose()
        {
            foreach (var client in _clients) client.Dispose();
            _guard.Dispose();
            Assert.True(_guard.Sent > 0);
            Assert.Empty(_guard.Refused);
        }
    }

    private sealed class LoopbackGuard(Uri origin) : DelegatingHandler(
        new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false })
    {
        public List<string> Refused { get; } = [];
        public int Sent { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.Scheme != origin.Scheme || uri.Authority != origin.Authority
                || !uri.AbsolutePath.StartsWith(origin.AbsolutePath, StringComparison.Ordinal))
            {
                lock (Refused) Refused.Add(uri.ToString());
                throw new HttpRequestException("Contract tests may only reach the loopback emulator.");
            }
            Sent++;
            return base.SendAsync(request, ct);
        }
    }
}
