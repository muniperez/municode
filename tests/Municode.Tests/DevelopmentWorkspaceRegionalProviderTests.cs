using System.Net;
using System.Text;
using System.Text.Json;
using Municode.Common.Providers;
using Municode.Common.Providers.Common;
using Municode.Common.Providers.DigitalOcean;
using Municode.Common.Providers.Hetzner;
using Municode.Common.Providers.Vultr;

namespace Municode.Tests;

public sealed class DevelopmentWorkspaceRegionalProviderTests
{
    private static Dictionary<string, string> Labels(string kind = "primary") => new()
    {
        ["managed-by"] = "municode", ["organization"] = "org_test",
        ["workspace"] = "workspace_test", ["kind"] = kind
    };

    private static Dictionary<string, string> ComputeLabels() => new(Labels())
    {
        ["vm"] = "devvm_test", ["generation"] = "g1", ["operation"] = "op_test"
    };

    private static DigitalOceanClient Do(HttpMessageHandler handler, string token = "provider-secret") =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://api.digitalocean.com/v2/") },
            new DigitalOceanOptions { ApiToken = token });

    private static VultrClient Vultr(TestHttpMessageHandler handler) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://api.vultr.com/v2/") },
            new VultrOptions { ApiKey = "provider-secret" });

    [Fact]
    public async Task HetznerActionFailureOnlyExposesAllowlistedCodes()
    {
        var handler = new TestHttpMessageHandler();
        handler.QueueJsonResponse("""{"action":{"id":701,"status":"error","error":{"code":"action_failed","failure_type":"lima_process_failed","failure_stage":"limactl_create","failure_exit_code":1,"failure_category":"host_permission_denied","message":"provider-secret enrollment-secret user-data"}}}""");
        handler.QueueJsonResponse("""{"action":{"id":702,"status":"error","error":{"code":"provider-secret","failure_type":"enrollment-secret","failure_stage":"private-command","failure_exit_code":9999,"failure_category":"private-diagnostic","message":"user-data"}}}""");
        var client = new HetznerClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://api.hetzner.cloud/v1/") },
            new HetznerOptions { ApiToken = "provider-secret" });

        var known = await client.GetWorkspaceActionAsync("servers", "701", default);
        var unknown = await client.GetWorkspaceActionAsync("servers", "702", default);

        Assert.Equal(("error", "action_failed", "lima_process_failed", "limactl_create", 1, "host_permission_denied"),
            (known.Status, known.ErrorCode, known.FailureType, known.FailureStage, known.FailureExitCode,
                known.FailureCategory));
        Assert.Equal(("error", "other", "other", "other", (int?)null, "other"),
            (unknown.Status, unknown.ErrorCode, unknown.FailureType, unknown.FailureStage, unknown.FailureExitCode,
                unknown.FailureCategory));
        var diagnostics = known.ToString() + unknown.ToString();
        Assert.DoesNotContain("provider-secret", diagnostics);
        Assert.DoesNotContain("enrollment-secret", diagnostics);
        Assert.DoesNotContain("user-data", diagnostics);
    }

    private static string Tags(IReadOnlyDictionary<string, string> labels, params string[] extra) =>
        JsonSerializer.Serialize(labels.Select(p => $"muw:{p.Key}:{p.Value}").Concat(extra));

    private static string Droplet(IReadOnlyDictionary<string, string> labels, string status = "active", params string[] extraTags) => $$$"""
        {"id":301,"name":"mc-devvm-test-g1","status":"{{{status}}}","size_slug":"s-4vcpu-8gb","region":{"slug":"fra1"},
         "image":{"id":501},"networks":{"v4":[{"type":"private","ip_address":"10.0.0.2"},{"type":"public","ip_address":"198.51.100.10"}]},
         "tags":{{{Tags(labels, extraTags)}}} }
        """;

    private static string DoFirewallTag => "muw-fw-" + WorkspaceOwnership.Digest(ComputeLabels())[..32];
    private static string DoFirewallName => "muw-" + WorkspaceOwnership.Digest(ComputeLabels());
    private const string FirewallId = "0d1f1c86-3e1b-4b66-9a33-7e1f6b2c0a11";
    private const string VolumeId = "506f78a4-e098-11e5-ad9f-000f53306ae1";

    [Theory]
    [InlineData("""{"id":"unprocessable_entity","message":"You specified an invalid image for Droplet creation.","detail":"provider-secret enrollment-secret"}""", DigitalOceanWorkspaceApiException.InvalidImage)]
    [InlineData("""{"id":"unprocessable_entity","message":"provider-secret enrollment-secret"}""", DigitalOceanWorkspaceApiException.Unprocessable)]
    [InlineData("""{"id":"provider-secret","message":"enrollment-secret"}""", DigitalOceanWorkspaceApiException.Unknown)]
    [InlineData("""{"id":"unprocessable_entity","id":"provider-secret","message":"You specified an invalid image for Droplet creation."}""", DigitalOceanWorkspaceApiException.Unknown)]
    [InlineData("""{"id":"unprocessable_entity","message":"You specified an invalid image for Droplet creation.","message":"provider-secret"}""", DigitalOceanWorkspaceApiException.Unknown)]
    [InlineData("""{"id":"unprocessable_entity","message":""", DigitalOceanWorkspaceApiException.Unknown)]
    public async Task DigitalOceanCreateRejectionOnlyExposesAllowlistedDiagnostics(string body, string reason)
    {
        var handler = new TestHttpMessageHandler();
        handler.QueueJsonResponse($$$"""{"firewall":{"id":"{{{FirewallId}}}","name":"{{{DoFirewallName}}}","tags":["{{{DoFirewallTag}}}"],"droplet_ids":[]}}""");
        handler.QueueJsonResponse(body, HttpStatusCode.UnprocessableEntity);
        using var retry = new ResilientHttpRetryHandler(handler, baseDelay: TimeSpan.Zero);
        var error = await Assert.ThrowsAsync<DigitalOceanWorkspaceApiException>(() => Do(retry).CreateWorkspaceServerAsync(
            new("mc-devvm-test-g1", "s-4vcpu-8gb", "fra1", "501", "enrollment-secret", FirewallId, ComputeLabels()), default));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, error.StatusCode);
        Assert.Equal(CloudProvider.DigitalOcean, error.Provider);
        Assert.Equal(reason, error.Reason);
        Assert.Equal(DigitalOceanWorkspaceApiException.Describe(422, reason), error.Message);
        Assert.True(string.IsNullOrEmpty(error.ResponseBody));
        Assert.DoesNotContain("provider-secret", error.ToString());
        Assert.DoesNotContain("enrollment-secret", error.ToString());
        Assert.Equal(2, handler.RecordedRequests.Count);
        Assert.Single(handler.RecordedRequests, request => request.Method == HttpMethod.Post);
    }

    [Theory]
    [InlineData("unprocessable_entity", DigitalOceanWorkspaceApiException.Unknown)]
    [InlineData("invalid image", DigitalOceanWorkspaceApiException.Unprocessable)]
    public async Task DigitalOceanRedactsTheConfiguredTokenBeforeRecognizingProviderCodes(string token, string reason)
    {
        var handler = new TestHttpMessageHandler();
        handler.QueueJsonResponse("""{"id":"unprocessable_entity","message":"You specified an invalid image for Droplet creation."}""",
            HttpStatusCode.UnprocessableEntity);
        var error = await Assert.ThrowsAsync<DigitalOceanWorkspaceApiException>(() =>
            Do(handler, token).GetWorkspaceImageAsync("501", default));
        Assert.Equal(reason, error.Reason);
        Assert.DoesNotContain(token, error.ToString());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DigitalOceanRejectionFallsBackForOversizedOrUnreadableBodies(bool streamBody, bool failRead)
    {
        var body = Encoding.UTF8.GetBytes("{\"id\":\"unprocessable_entity\",\"message\":\"" + new string('x', 1_000_000) + "\"}");
        var stream = new ErrorBodyStream(body, failRead);
        HttpContent content = streamBody ? new StreamContent(stream) : new ByteArrayContent(body);
        var handler = new TestHttpMessageHandler();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) { Content = content });
        var error = await Assert.ThrowsAsync<DigitalOceanWorkspaceApiException>(() => Do(handler).GetWorkspaceImageAsync("501", default));
        Assert.Equal(DigitalOceanWorkspaceApiException.Unknown, error.Reason);
        Assert.True(error.Message.Length < 512);
        Assert.True(string.IsNullOrEmpty(error.ResponseBody));
        Assert.DoesNotContain(new string('x', 100), error.ToString());
        Assert.True(stream.BytesRead <= 8193);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, """{"id":"forbidden","message":"You do not have access for the attempted action."}""", DigitalOceanWorkspaceApiException.ForbiddenAccess)]
    [InlineData(HttpStatusCode.ServiceUnavailable, """{"id":"unprocessable_entity","message":"provider-secret"}""", DigitalOceanWorkspaceApiException.Unknown)]
    [InlineData(HttpStatusCode.Redirect, "non-json", DigitalOceanWorkspaceApiException.Unknown)]
    public async Task DigitalOceanWorkspaceErrorsRetainHttpStatusWithoutRawBody(HttpStatusCode status, string body, string reason)
    {
        var handler = new TestHttpMessageHandler();
        handler.QueueJsonResponse(body, status);
        var error = await Assert.ThrowsAsync<DigitalOceanWorkspaceApiException>(() => Do(handler).GetWorkspaceImageAsync("501", default));
        Assert.Equal(status, error.StatusCode);
        Assert.Equal(reason, error.Reason);
        Assert.Contains(((int)status).ToString(), error.Message);
        Assert.DoesNotContain("provider-secret", error.ToString());
    }

    [Fact]
    public async Task DigitalOceanErrorBodyReadHonorsCallerCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        var handler = new TestHttpMessageHandler();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
            { Content = new StreamContent(new CancellingErrorStream(cancellation)) });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Do(handler).GetWorkspaceImageAsync("501", cancellation.Token));
    }

    private sealed class CancellingErrorStream(CancellationTokenSource cancellation) : MemoryStream
    {
        public override bool CanSeek => false;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellation.Cancel();
            return ValueTask.FromCanceled<int>(cancellation.Token);
        }
    }

    private sealed class ErrorBodyStream(byte[] body, bool failRead) : MemoryStream(body)
    {
        public long BytesRead { get; private set; }
        public override bool CanSeek => false;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (failRead) throw new IOException("provider-secret");
            var read = await base.ReadAsync(buffer, cancellationToken);
            BytesRead += read;
            return read;
        }
    }

    [Fact]
    public async Task DigitalOceanAndVultrReportMonthToDateChargesFromReadOnlyBillingEndpoints()
    {
        var doHandler = new TestHttpMessageHandler();
        doHandler.QueueJsonResponse("""{"month_to_date_balance":"23.44","account_balance":"12.23","month_to_date_usage":"11.21","generated_at":"2026-11-09T15:01:12Z"}""");
        var vultrHandler = new TestHttpMessageHandler();
        vultrHandler.QueueJsonResponse("""{"account":{"name":"synthetic","email":"user@example.test","balance":-50.5,"pending_charges":57.03}}""");

        var digitalOcean = await Do(doHandler).GetMonthToDateChargesAsync(default);
        var vultr = await Vultr(vultrHandler).GetMonthToDateChargesAsync(default);

        Assert.Equal(new ProviderMonthToDateCharges(11.21m, "USD", new DateTimeOffset(2026, 11, 9, 15, 1, 12, TimeSpan.Zero),
            DigitalOceanClient.ChargesSource), digitalOcean);
        Assert.Equal(new ProviderMonthToDateCharges(57.03m, "USD", null, VultrClient.ChargesSource), vultr);
        var doRequest = Assert.Single(doHandler.RecordedRequests);
        Assert.Equal((HttpMethod.Get, "https://api.digitalocean.com/v2/customers/my/balance"), (doRequest.Method, doRequest.Uri));
        var vultrRequest = Assert.Single(vultrHandler.RecordedRequests);
        Assert.Equal((HttpMethod.Get, "https://api.vultr.com/v2/account"), (vultrRequest.Method, vultrRequest.Uri));

        var denied = new TestHttpMessageHandler();
        denied.QueueJsonResponse("""{"id":"forbidden","message":"You are not authorized to perform this operation"}""", HttpStatusCode.Forbidden);
        var error = await Assert.ThrowsAsync<DigitalOceanWorkspaceApiException>(() => Do(denied).GetMonthToDateChargesAsync(default));
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        var malformed = new TestHttpMessageHandler();
        malformed.QueueJsonResponse("""{"account":{"pending_charges":-1}}""");
        await Assert.ThrowsAsync<ProviderApiException>(() => Vultr(malformed).GetMonthToDateChargesAsync(default));
    }

    [Fact]
    public async Task DigitalOceanDropletIsCreatedWithOwnershipTagsAndItsFirewallTag()
    {
        var handler = new TestHttpMessageHandler();
        handler.QueueJsonResponse($$$"""{"firewall":{"id":"{{{FirewallId}}}","name":"{{{DoFirewallName}}}","tags":["{{{DoFirewallTag}}}"],"droplet_ids":[]}}""");
        handler.QueueJsonResponse($$$"""{"droplet":{{{Droplet(ComputeLabels(), "new", DoFirewallTag)}}},"links":{"actions":[{"id":701,"rel":"create"}]}}""",
            HttpStatusCode.Accepted);

        var allocation = await Do(handler).CreateWorkspaceServerAsync(
            new("mc-devvm-test-g1", "s-4vcpu-8gb", "fra1", "501", "#cloud-config\n", FirewallId, ComputeLabels()), default);

        Assert.Equal(new WorkspaceCloudAction("actions", "701", "running"), allocation.Action);
        Assert.Equal("initializing", allocation.Server.Status);
        Assert.Equal("198.51.100.10", allocation.Server.Ipv4);
        Assert.Null(allocation.Server.PrimaryIpId);
        Assert.True(WorkspaceOwnership.Matches(allocation.Server.Labels, ComputeLabels()));
        var create = handler.RecordedRequests[1];
        Assert.Equal("Bearer provider-secret", create.AuthorizationHeader);
        using var body = JsonDocument.Parse(create.Body!);
        Assert.Equal(501, body.RootElement.GetProperty("image").GetInt64());
        Assert.False(body.RootElement.GetProperty("ipv6").GetBoolean());
        Assert.False(body.RootElement.TryGetProperty("ssh_keys", out _));
        Assert.False(body.RootElement.TryGetProperty("volumes", out _));
        var tags = body.RootElement.GetProperty("tags").EnumerateArray().Select(x => x.GetString()).ToArray();
        Assert.Contains("muw:workspace:workspace_test", tags);
        Assert.Contains(DoFirewallTag, tags);
    }

    [Fact]
    public async Task DigitalOceanRefusesAFirewallThatDoesNotMatchTheOwnershipDigest()
    {
        var handler = new TestHttpMessageHandler();
        handler.QueueJsonResponse($$$"""{"firewall":{"id":"{{{FirewallId}}}","name":"muw-foreign","tags":["{{{DoFirewallTag}}}"],"droplet_ids":[]}}""");

        await Assert.ThrowsAsync<InvalidOperationException>(() => Do(handler).CreateWorkspaceServerAsync(
            new("mc-devvm-test-g1", "s-4vcpu-8gb", "fra1", "501", "#cloud-config\n", FirewallId, ComputeLabels()), default));
        Assert.Single(handler.RecordedRequests);
    }

    [Theory]
    [InlineData("succeeded", true)]
    [InlineData("waiting", false)]
    public async Task DigitalOceanReportsFirewallsAppliedThroughTheDedicatedTag(string firewallStatus, bool applied)
    {
        var handler = new TestHttpMessageHandler();
        handler.QueueJsonResponse($$$"""{"droplet":{{{Droplet(ComputeLabels(), "active", DoFirewallTag)}}} }""");
        handler.QueueJsonResponse($$$"""
            {"firewalls":[{"id":"{{{FirewallId}}}","name":"{{{DoFirewallName}}}","status":"{{{firewallStatus}}}","tags":["{{{DoFirewallTag}}}"],"droplet_ids":[]},
                          {"id":"0d1f1c86-3e1b-4b66-9a33-7e1f6b2c0a12","name":"other","status":"succeeded","tags":["other"],"droplet_ids":[]}],
             "links":{}}
            """);

        var server = await Do(handler).GetWorkspaceServerAsync("301", default);

        Assert.Equal("running", server!.Status);
        Assert.Equal([FirewallId], server.FirewallIds);
        Assert.Equal(applied, server.FirewallsApplied);
    }

    [Fact]
    public async Task DigitalOceanFirewallRestrictsSshAndEgressAndIsRecognizedByDigest()
    {
        var handler = new TestHttpMessageHandler();
        handler.QueueJsonResponse("{\"tag\":{\"name\":\"x\"}}", HttpStatusCode.Created);
        handler.QueueJsonResponse($$$"""{"firewall":{"id":"{{{FirewallId}}}","name":"{{{DoFirewallName}}}","tags":["{{{DoFirewallTag}}}"],"droplet_ids":[]}}""",
            HttpStatusCode.Accepted);

        var firewall = await Do(handler).CreateWorkspaceFirewallAsync("ignored", ["198.51.100.1/32"], ComputeLabels(), default);

        Assert.Equal(FirewallId, firewall.Id);
        Assert.Equal(DoFirewallTag, JsonDocument.Parse(handler.RecordedRequests[0].Body!).RootElement.GetProperty("name").GetString());
        using var body = JsonDocument.Parse(handler.RecordedRequests[1].Body!);
        var inbound = Assert.Single(body.RootElement.GetProperty("inbound_rules").EnumerateArray());
        Assert.Equal("22", inbound.GetProperty("ports").GetString());
        Assert.Equal("198.51.100.1/32", inbound.GetProperty("sources").GetProperty("addresses")[0].GetString());
        var outbound = body.RootElement.GetProperty("outbound_rules").EnumerateArray().ToArray();
        Assert.Equal(["80", "443", "7844", "7844", "53", "53", "123"],
            outbound.Select(x => x.GetProperty("ports").GetString()));
        var relay = outbound.Where(rule => rule.GetProperty("ports").GetString() == "7844").ToArray();
        Assert.Equal(["tcp", "udp"], relay.Select(rule => rule.GetProperty("protocol").GetString()));
        Assert.All(relay, rule => Assert.Equal(["0.0.0.0/0", "::/0"],
            rule.GetProperty("destinations").GetProperty("addresses").EnumerateArray().Select(ip => ip.GetString())));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Do(new TestHttpMessageHandler()).CreateWorkspaceFirewallAsync("ignored", ["0.0.0.0/0"], ComputeLabels(), default));
    }

    [Fact]
    public async Task DigitalOceanVolumeIsFormattedInTheGuestAndUsesItsByIdDevice()
    {
        var created = new Dictionary<string, string>(Labels()) { ["created-for"] = "op_test" };
        var handler = new TestHttpMessageHandler();
        handler.QueueJsonResponse($$$"""
            {"volume":{"id":"{{{VolumeId}}}","name":"mc-workspace-test","size_gigabytes":20,"region":{"slug":"fra1"},
             "droplet_ids":[],"filesystem_type":"","tags":{{{Tags(created)}}} }}
            """, HttpStatusCode.Created);

        var client = Do(handler);
        var allocation = await client.CreateWorkspaceVolumeAsync("mc-workspace-test", 20, "fra1", created, default);

        Assert.Null(allocation.Action);
        // DigitalOcean reads filesystem_type back empty, so the worker's guarded guest format path owns ext4.
        Assert.Null(allocation.Volume.Filesystem);
        Assert.Equal("scsi-0DO_Volume_mc-workspace-test", ((IDevelopmentWorkspaceProvider)client).GetWorkspaceVolumeDeviceId(allocation.Volume));
        Assert.True(((IDevelopmentWorkspaceProvider)client).WorkspaceVolumesFormatInGuest);
        Assert.False(JsonDocument.Parse(handler.RecordedRequests[0].Body!).RootElement.TryGetProperty("filesystem_type", out _));
        await Assert.ThrowsAsync<ArgumentException>(() => client.CreateWorkspaceVolumeAsync("Bad_Name", 20, "fra1", created, default));
    }

    [Fact]
    public async Task DigitalOceanAttachUsesAVolumeActionAndRefusesAnotherWriter()
    {
        var handler = new TestHttpMessageHandler();
        var volume = $$$"""{"volume":{"id":"{{{VolumeId}}}","name":"mc-workspace-test","size_gigabytes":20,"region":{"slug":"fra1"},"droplet_ids":[],"filesystem_type":"ext4","tags":{{{Tags(Labels())}}} }}""";
        handler.QueueJsonResponse(volume);
        handler.QueueJsonResponse($$$"""{"droplet":{{{Droplet(ComputeLabels())}}} }""");
        handler.QueueJsonResponse("""{"action":{"id":702,"status":"in-progress"}}""", HttpStatusCode.Accepted);
        handler.QueueJsonResponse("""{"action":{"id":702,"status":"completed"}}""");

        var client = Do(handler);
        var action = await client.AttachWorkspaceVolumeAsync(VolumeId, "301", Labels(), default);

        Assert.Equal(new WorkspaceCloudAction("actions", "702", "running"), action);
        using var body = JsonDocument.Parse(handler.RecordedRequests[2].Body!);
        Assert.Equal("attach", body.RootElement.GetProperty("type").GetString());
        Assert.Equal(301, body.RootElement.GetProperty("droplet_id").GetInt64());
        Assert.Equal("success", (await client.GetWorkspaceActionAsync("actions", "702", default)).Status);

        var busy = new TestHttpMessageHandler();
        busy.QueueJsonResponse(volume.Replace("\"droplet_ids\":[]", "\"droplet_ids\":[999]"));
        busy.QueueJsonResponse($$$"""{"droplet":{{{Droplet(ComputeLabels())}}} }""");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Do(busy).AttachWorkspaceVolumeAsync(VolumeId, "301", Labels(), default));
    }

    [Fact]
    public async Task DigitalOceanVolumeDeletionRequiresOwnedDetachedVolumeAndToleratesDisappearance()
    {
        var volume = $$$"""{"volume":{"id":"{{{VolumeId}}}","name":"mc-workspace-test","size_gigabytes":20,"region":{"slug":"fra1"},"droplet_ids":[],"filesystem_type":"ext4","tags":{{{Tags(Labels())}}} }}""";
        var handler = new TestHttpMessageHandler();
        handler.QueueJsonResponse(volume);
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.NoContent));
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.NotFound));
        var client = Do(handler);

        await client.DeleteWorkspaceVolumeAsync(VolumeId, Labels(), default);
        await client.DeleteWorkspaceVolumeAsync(VolumeId, Labels(), default);

        Assert.Equal(new[] { HttpMethod.Get, HttpMethod.Delete, HttpMethod.Get }, handler.RecordedRequests.Select(r => r.Method));
        Assert.All(handler.RecordedRequests, r => Assert.Equal("/v2/volumes/" + VolumeId, new Uri(r.Uri).AbsolutePath));

        var attached = new TestHttpMessageHandler();
        attached.QueueJsonResponse(volume.Replace("\"droplet_ids\":[]", "\"droplet_ids\":[999]"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Do(attached).DeleteWorkspaceVolumeAsync(VolumeId, Labels(), default));
        Assert.Single(attached.RecordedRequests);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Do(new TestHttpMessageHandler()).DeleteWorkspaceVolumeAsync(VolumeId, Labels("ephemeral"), default));
    }

    [Fact]
    public async Task DigitalOceanDeleteCompletesOnlyWhenTheDropletIsGone()
    {
        var handler = new TestHttpMessageHandler();
        handler.QueueJsonResponse($$$"""{"droplet":{{{Droplet(ComputeLabels())}}} }""");
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.NoContent));
        handler.QueueJsonResponse($$$"""{"droplet":{{{Droplet(ComputeLabels(), "archive")}}} }""");

        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.NotFound));
        handler.QueueJsonResponse("""{"actions":[{"id":902,"type":"destroy","status":"in-progress"},{"id":901,"type":"create","status":"completed"}]}""");
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.NotFound));
        handler.QueueJsonResponse("""{"actions":[{"id":902,"type":"destroy","status":"errored"}]}""");
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.NotFound));
        handler.QueueJsonResponse("""{"actions":[{"id":902,"type":"destroy","status":"completed"}]}""");

        var client = Do(handler);
        var action = await client.DeleteWorkspaceServerAsync("301", ComputeLabels(), default);
        Assert.Equal("running", (await client.GetWorkspaceActionAsync(action!.Resource, action.Id, default)).Status);
        // A 404 alone is not completion while DigitalOcean still reports the destroy action as running or failed.
        Assert.Equal("running", (await client.GetWorkspaceActionAsync(action.Resource, action.Id, default)).Status);
        Assert.Equal("error", (await client.GetWorkspaceActionAsync(action.Resource, action.Id, default)).Status);
        Assert.Equal("success", (await client.GetWorkspaceActionAsync(action.Resource, action.Id, default)).Status);
        // Without an action history the worker confirms absence itself; the handler returns 404 once its queue is empty.
        Assert.Equal("success", (await client.GetWorkspaceActionAsync(action.Resource, action.Id, default)).Status);
        Assert.Equal(HttpMethod.Delete, handler.RecordedRequests[1].Method);
        Assert.Equal("/v2/droplets/301/actions", new Uri(handler.RecordedRequests[4].Uri).AbsolutePath);
    }

    [Fact]
    public async Task DigitalOceanImageNormalizesCustomUbuntuImages()
    {
        var handler = new TestHttpMessageHandler();
        handler.QueueJsonResponse("""{"image":{"id":501,"type":"custom","distribution":"Ubuntu","status":"available","tags":[]}}""");
        var image = await Do(handler).GetWorkspaceImageAsync("501", default);
        Assert.Equal(new[] { "available", "snapshot", "x86", "ubuntu" }, new[] { image!.Status, image.Type, image.Architecture, image.OsFlavor });
    }

    [Fact]
    public async Task DigitalOceanRejectsLabelsThatCannotBeTags()
    {
        var labels = new Dictionary<string, string>(Labels()) { ["workspace"] = "workspace.test" };
        await Assert.ThrowsAsync<ArgumentException>(() => Do(new TestHttpMessageHandler()).FindWorkspaceServersAsync(labels, default));
    }

    private static string Instance(IReadOnlyDictionary<string, string> labels, string status = "active", string power = "running",
        string firewall = "fw-owned") => $$$"""
        {"id":"inst-owned","label":"mc-devvm-test-g1","status":"{{{status}}}","power_status":"{{{power}}}","region":"fra","plan":"vc2-4c-8gb",
         "main_ip":"198.51.100.20","firewall_group_id":"{{{firewall}}}",
         "tags":{{{InstanceTags(labels)}}} }
        """;

    private static string InstanceTags(IReadOnlyDictionary<string, string> labels) =>
        JsonSerializer.Serialize(labels.Select(p => $"muw:{p.Key}={p.Value}").Append("muw:image=snap-owned"));

    private static string FirewallGroup(int instances = 0, int rules = 1, string? description = null) => $$$"""
        {"firewall_group":{"id":"fw-owned","description":"{{{description ?? "muw-" + WorkspaceOwnership.Digest(ComputeLabels())}}}","instance_count":{{{instances}}},"rule_count":{{{rules}}} }}
        """;

    [Fact]
    public async Task VultrInstanceIsCreatedFromTheSnapshotWithItsFirewallGroupAndImageTag()
    {
        var handler = new TestHttpMessageHandler();
        handler.QueueJsonResponse(FirewallGroup());
        handler.QueueJsonResponse($$$"""{"instance":{{{Instance(ComputeLabels(), "pending", "stopped")}}} }""", HttpStatusCode.Accepted);
        handler.QueueJsonResponse($$$"""{"instance":{{{Instance(ComputeLabels())}}} }""");

        var client = Vultr(handler);
        var allocation = await client.CreateWorkspaceServerAsync(
            new("mc-devvm-test-g1", "vc2-4c-8gb", "fra", "snap-owned", "#cloud-config\n", "fw-owned", ComputeLabels()), default);

        Assert.Equal("snap-owned", allocation.Server.ImageId);
        Assert.Equal(["fw-owned"], allocation.Server.FirewallIds);
        Assert.True(WorkspaceOwnership.Matches(allocation.Server.Labels, ComputeLabels()));
        Assert.False(allocation.Server.Labels.ContainsKey("image"));
        Assert.Equal("success", (await client.GetWorkspaceActionAsync(allocation.Action.Resource, allocation.Action.Id, default)).Status);
        using var body = JsonDocument.Parse(handler.RecordedRequests[1].Body!);
        Assert.Equal("snap-owned", body.RootElement.GetProperty("snapshot_id").GetString());
        Assert.Equal("fw-owned", body.RootElement.GetProperty("firewall_group_id").GetString());
        Assert.Equal("#cloud-config\n", Encoding.UTF8.GetString(Convert.FromBase64String(body.RootElement.GetProperty("user_data").GetString()!)));
        Assert.False(body.RootElement.TryGetProperty("sshkey_id", out _));
        Assert.Contains("muw:image=snap-owned", body.RootElement.GetProperty("tags").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public async Task VultrStockUbuntuImageIsAnOperatingSystemIdNotASnapshot()
    {
        var handler = new TestHttpMessageHandler();
        handler.QueueJsonResponse("""{"os":[{"id":1743,"family":"ubuntu","arch":"x64"},{"id":2284,"family":"ubuntu","arch":"x64"}],"meta":{"links":{"next":""}}}""");
        handler.QueueJsonResponse($$$"""
            {"firewall_group":{"id":"fw-owned","description":"muw-{{{WorkspaceOwnership.Digest(ComputeLabels())}}}"}}
            """);
        handler.QueueJsonResponse("""{"firewall_rules":[{"protocol":"tcp","port":"22"}],"meta":{"links":{"next":""}}}""");
        handler.QueueJsonResponse($$$"""{"instance":{{{Instance(ComputeLabels(), "pending", "stopped")}}} }""", HttpStatusCode.Accepted);
        var client = Vultr(handler);

        var image = await client.GetWorkspaceImageAsync("2284", default);
        await client.CreateWorkspaceServerAsync(
            new("mc-devvm-test-g1", "vc2-4c-8gb", "fra", "2284", "#cloud-config\n", "fw-owned", ComputeLabels()), default);

        Assert.Equal(("2284", "available", "system", "x86", "ubuntu"), (image!.Id, image.Status, image.Type, image.Architecture, image.OsFlavor));
        Assert.Equal("/v2/os", new Uri(handler.RecordedRequests[0].Uri).AbsolutePath);
        Assert.Equal("/v2/firewalls/fw-owned/rules", new Uri(handler.RecordedRequests[2].Uri).AbsolutePath);
        using var body = JsonDocument.Parse(handler.RecordedRequests[3].Body!);
        Assert.Equal(2284, body.RootElement.GetProperty("os_id").GetInt32());
        Assert.False(body.RootElement.TryGetProperty("snapshot_id", out _));
        Assert.Contains("muw:image=2284", body.RootElement.GetProperty("tags").EnumerateArray().Select(x => x.GetString()));
    }

    [Theory]
    [InlineData(1, "muw-foreign")]
    [InlineData(0, null)]
    public async Task VultrRefusesAForeignOrEmptyFirewallGroup(int rules, string? description)
    {
        var handler = new TestHttpMessageHandler();
        handler.QueueJsonResponse(FirewallGroup(rules: rules, description: description));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Vultr(handler).CreateWorkspaceServerAsync(
            new("mc-devvm-test-g1", "vc2-4c-8gb", "fra", "snap-owned", "#cloud-config\n", "fw-owned", ComputeLabels()), default));
        Assert.Single(handler.RecordedRequests);
    }

    [Fact]
    public void VultrBlockLabelsRoundTripOwnershipAndRejectUnknownKeys()
    {
        var labels = new Dictionary<string, string>(Labels()) { ["created-for"] = "op_test" };
        var encoded = VultrClient.EncodeBlockLabel(labels);
        Assert.Equal("muw;c=op_test;k=primary;o=org_test;w=workspace_test", encoded);
        Assert.Equal(labels.OrderBy(x => x.Key), VultrClient.DecodeBlockLabel(encoded).OrderBy(x => x.Key));
        Assert.Empty(VultrClient.DecodeBlockLabel("muw;w=a;w=b"));
        Assert.Empty(VultrClient.DecodeBlockLabel("unmanaged"));
        Assert.Throws<ArgumentException>(() => VultrClient.EncodeBlockLabel(new Dictionary<string, string>(labels) { ["team"] = "x" }));
    }

    [Fact]
    public async Task VultrBlockDeletionRequiresOwnedDetachedBlock()
    {
        string Block(string attached, IReadOnlyDictionary<string, string> labels) => $$$"""
            {"block":{"id":"blk-owned","label":"{{{VultrClient.EncodeBlockLabel(labels)}}}","size_gb":20,"region":"fra","status":"active",
             "attached_to_instance":"{{{attached}}}","mount_id":"ewr-2f5d7a314fe44f0a8b"}}
            """;
        var handler = new TestHttpMessageHandler();
        handler.QueueJsonResponse(Block("", Labels()));
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.NoContent));

        await Vultr(handler).DeleteWorkspaceVolumeAsync("blk-owned", Labels(), default);

        Assert.Equal(HttpMethod.Delete, handler.RecordedRequests[1].Method);
        Assert.Equal("/v2/blocks/blk-owned", new Uri(handler.RecordedRequests[1].Uri).AbsolutePath);

        var foreignLabels = new Dictionary<string, string>(Labels()) { ["workspace"] = "workspace_other" };
        foreach (var block in new[] { Block("inst-1", Labels()), Block("", foreignLabels) })
        {
            var refused = new TestHttpMessageHandler();
            refused.QueueJsonResponse(block);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Vultr(refused).DeleteWorkspaceVolumeAsync("blk-owned", Labels(), default));
            Assert.Single(refused.RecordedRequests);
        }
    }

    [Fact]
    public async Task VultrRawBlockIsFormattedInGuestAndAttachCompletesWhenAttached()
    {
        var labels = new Dictionary<string, string>(Labels()) { ["created-for"] = "op_test" };
        string Block(string attached = "", string status = "active") => $$$"""
            {"block":{"id":"blk-owned","label":"{{{VultrClient.EncodeBlockLabel(labels)}}}","size_gb":20,"region":"fra","status":"{{{status}}}",
             "attached_to_instance":"{{{attached}}}","mount_id":"ewr-2f5d7a314fe44f0a8b"}}
            """;
        var handler = new TestHttpMessageHandler();
        handler.QueueJsonResponse(Block(status: "pending"), HttpStatusCode.Accepted);
        handler.QueueJsonResponse(Block());
        handler.QueueJsonResponse($$$"""{"instance":{{{Instance(ComputeLabels())}}} }""");
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.NoContent));
        handler.QueueJsonResponse(Block("inst-owned"));

        IDevelopmentWorkspaceProvider client = Vultr(handler);
        var allocation = await client.CreateWorkspaceVolumeAsync("mc-workspace-test", 20, "fra", labels, default);
        Assert.Equal("block-create", allocation.Action!.Resource);
        Assert.Null(allocation.Volume.Filesystem);
        Assert.True(client.WorkspaceVolumesFormatInGuest);
        Assert.Equal("virtio-ewr-2f5d7a314fe44f0a", client.GetWorkspaceVolumeDeviceId(allocation.Volume));
        Assert.Equal("high_perf", JsonDocument.Parse(handler.RecordedRequests[0].Body!).RootElement.GetProperty("block_type").GetString());

        var attach = await client.AttachWorkspaceVolumeAsync("blk-owned", "inst-owned", Labels(), default);
        Assert.Equal(new WorkspaceCloudAction("block-attach", "blk-owned/inst-owned", "running"), attach);
        Assert.EndsWith("blocks/blk-owned/attach", handler.RecordedRequests[3].Uri);
        Assert.Equal("success", (await client.GetWorkspaceActionAsync(attach!.Resource, attach.Id, default)).Status);
    }

    [Fact]
    public async Task VultrSnapshotNormalizesUbuntuX64()
    {
        var handler = new TestHttpMessageHandler();
        handler.QueueJsonResponse("""{"snapshot":{"id":"snap-owned","status":"complete","os_id":2284}}""");
        handler.QueueJsonResponse("""{"os":[{"id":1743,"family":"ubuntu","arch":"x64"},{"id":2284,"family":"ubuntu","arch":"x64"}],"meta":{"links":{"next":""}}}""");
        var image = await Vultr(handler).GetWorkspaceImageAsync("snap-owned", default);
        Assert.Equal(new[] { "available", "snapshot", "x86", "ubuntu" }, new[] { image!.Status, image.Type, image.Architecture, image.OsFlavor });
        Assert.Equal(2284, image.ProviderOsId);
    }

    [Theory]
    [InlineData(159, "iso", "x64", "complete", "available", "x86")]
    [InlineData(160, "iso", "arm64", "pending", "pending", "arm64")]
    public async Task VultrSnapshotPreservesCustomCatalogMetadata(int osId, string family, string arch, string status, string expectedStatus, string expectedArch)
    {
        var handler = new TestHttpMessageHandler();
        handler.QueueJsonResponse(JsonSerializer.Serialize(new { snapshot = new { id = "snap-owned", status, os_id = osId } }));
        handler.QueueJsonResponse(JsonSerializer.Serialize(new { os = new[] { new { id = osId, family, arch } }, meta = new { links = new { next = "" } } }));
        var image = await Vultr(handler).GetWorkspaceImageAsync("snap-owned", default);
        Assert.Equal(("snap-owned", expectedStatus, "snapshot", expectedArch, family, osId),
            (image!.Id, image.Status, image.Type, image.Architecture, image.OsFlavor, image.ProviderOsId));
        Assert.Equal(arch, image.ProviderArchitecture);
        Assert.Equal(status, image.ProviderStatus);
    }

    [Fact]
    public async Task VultrUnknownCatalogEntryDoesNotInventMetadata()
    {
        var handler = new TestHttpMessageHandler();
        handler.QueueJsonResponse("""{"snapshot":{"id":"snap-owned","status":"complete","os_id":159}}""");
        handler.QueueJsonResponse("""{"os":[],"meta":{"links":{"next":""}}}""");
        var image = await Vultr(handler).GetWorkspaceImageAsync("snap-owned", default);
        Assert.Equal(159, image!.ProviderOsId);
        Assert.Null(image.OsFlavor);
        Assert.Equal("", image.Architecture);
    }

    [Fact]
    public async Task VultrFirewallGroupAllowsOnlyManagementSshAndCannotBeDeletedWhileInUse()
    {
        var handler = new TestHttpMessageHandler();
        handler.QueueJsonResponse(FirewallGroup(rules: 0), HttpStatusCode.Created);
        handler.QueueJsonResponse("""{"firewall_rule":{"id":1}}""", HttpStatusCode.Created);
        handler.QueueJsonResponse("""{"firewall_rule":{"id":2}}""", HttpStatusCode.Created);
        var client = Vultr(handler);

        await client.CreateWorkspaceFirewallAsync("ignored", ["198.51.100.1/32", "2001:db8::1/128"], ComputeLabels(), default);

        using var v4 = JsonDocument.Parse(handler.RecordedRequests[1].Body!);
        Assert.Equal(("v4", "198.51.100.1", 32, "22"), (v4.RootElement.GetProperty("ip_type").GetString(), v4.RootElement.GetProperty("subnet").GetString(),
            v4.RootElement.GetProperty("subnet_size").GetInt32(), v4.RootElement.GetProperty("port").GetString()));
        Assert.Equal("v6", JsonDocument.Parse(handler.RecordedRequests[2].Body!).RootElement.GetProperty("ip_type").GetString());

        var inUse = new TestHttpMessageHandler();
        inUse.QueueJsonResponse(FirewallGroup(instances: 1));
        var attached = await Assert.ThrowsAsync<WorkspaceFirewallAttachedException>(() => Vultr(inUse).DeleteWorkspaceFirewallAsync("fw-owned", ComputeLabels(), default));
        Assert.Null(attached.ServerIds);
        Assert.Single(inUse.RecordedRequests);
    }

    [Fact]
    public async Task VultrFirewallRetryAddsOnlyMissingManagementRules()
    {
        var handler = new TestHttpMessageHandler();
        handler.QueueJsonResponse(FirewallGroup(rules: 1));
        handler.QueueJsonResponse("""{"firewall_rules":[{"id":1,"ip_type":"v4","protocol":"tcp","subnet":"198.51.100.1","subnet_size":32,"port":"22"}],"meta":{"links":{"next":""}}}""");
        handler.QueueJsonResponse("""{"firewall_rule":{"id":2}}""", HttpStatusCode.Created);

        await Vultr(handler).EnsureWorkspaceFirewallRulesAsync("fw-owned", ["198.51.100.1/32", "2001:db8::1/128"], ComputeLabels(), default);

        Assert.Equal(3, handler.RecordedRequests.Count);
        using var added = JsonDocument.Parse(handler.RecordedRequests[2].Body!);
        Assert.Equal(("v6", "2001:db8::1", 128), (added.RootElement.GetProperty("ip_type").GetString(),
            added.RootElement.GetProperty("subnet").GetString(), added.RootElement.GetProperty("subnet_size").GetInt32()));
    }

    [Fact]
    public async Task VultrFirewallRetryRefusesForeignRules()
    {
        var handler = new TestHttpMessageHandler();
        handler.QueueJsonResponse(FirewallGroup(rules: 1));
        handler.QueueJsonResponse("""{"firewall_rules":[{"id":1,"ip_type":"v4","protocol":"tcp","subnet":"0.0.0.0","subnet_size":0,"port":"22"}],"meta":{"links":{"next":""}}}""");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Vultr(handler).EnsureWorkspaceFirewallRulesAsync("fw-owned", ["198.51.100.1/32"], ComputeLabels(), default));
        Assert.Equal(2, handler.RecordedRequests.Count);
    }
}
