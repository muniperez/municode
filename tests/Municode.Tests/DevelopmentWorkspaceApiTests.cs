using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Municode.Api.Auth;
using Municode.Api.Services;
using Municode.Common.Contracts;
using Municode.Common.Data;
using Municode.Common.Models;
using Municode.Common.Providers;
using Municode.Common.Providers.Hetzner;
using Municode.Common.Services;

namespace Municode.Tests;

public sealed partial class DevelopmentWorkspaceApiTests : IAsyncLifetime
{
    private readonly SqliteConnection connection = new($"Data Source=workspace-api-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False");
    private WorkspaceApiFactory factory = default!;
    private string token = default!;
    private string otherToken = default!;
    private const string Root = "/api/development-workspaces";
    private static CreateDevelopmentWorkspaceRequest Request() => new("org", "API fixture", "image", "standard", "plan", 20, "create", ExternalStorage: true);

    public async Task InitializeAsync()
    {
        await connection.OpenAsync();
        factory = new WorkspaceApiFactory(connection);
        factory.CreateClient().Dispose();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkspaceDbContext>();
        await db.Database.MigrateAsync();
        db.Organizations.AddRange(new Organization { Id = "org", Name = "Org", Slug = "org" },
            new Organization { Id = "other", Name = "Other", Slug = "other" });
        db.ProviderAccounts.Add(new ProviderAccount { Id = "account", OrganizationId = "org", Name = "Synthetic",
            ProviderType = CloudProvider.Hetzner, CredentialPath = "sensitive/provider", CredentialGeneration = "synthetic" });
        db.ProviderPlans.Add(new ProviderPlan { Id = "plan", OrganizationId = "org", ProviderAccountId = "account",
            Name = "Standard", NormalizedName = "standard", Region = "nbg1", Sku = "cx-test" });
        var tokens = scope.ServiceProvider.GetRequiredService<IApiKeyTokenService>();
        token = AddKey(db, tokens, "org", ApiKeyScopes.All);
        otherToken = AddKey(db, tokens, "other", ApiKeyScopes.All);
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task CreateDefaultsToLocalStorageWithoutPricingAndOptInKeepsRetainedStorage()
    {
        using var owner = Client(token);
        factory.Policy.VolumeMonthlyRatePerGb = 0;
        var request = Request() with { ExternalStorage = false, VolumeSizeGb = 0 };
        using var created = await owner.PostAsJsonAsync(Root, request);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var local = (await created.Content.ReadFromJsonAsync<DevelopmentWorkspaceResponse>())!;
        Assert.Equal(3, local.StorageLayout);
        Assert.Equal("local", local.VolumeStatus);
        Assert.Equal(0, local.EstimatedMonthlyStorage);
        Assert.Equal(0, local.VolumeSizeGb);
        Assert.Null(local.ProviderVolumeId);
        using var replay = await owner.PostAsJsonAsync(Root, request);
        Assert.Equal(local.Id, (await replay.Content.ReadFromJsonAsync<DevelopmentWorkspaceResponse>())!.Id);
        using var optInWithoutPricing = await owner.PostAsJsonAsync(Root,
            Request() with { Name = "Retained", IdempotencyKey = "retained" });
        Assert.Equal(HttpStatusCode.BadRequest, optInWithoutPricing.StatusCode);
        factory.Policy.VolumeMonthlyRatePerGb = .1m;
        using var optedIn = await owner.PostAsJsonAsync(Root, Request() with { Name = "Retained", IdempotencyKey = "retained" });
        Assert.Equal(HttpStatusCode.Created, optedIn.StatusCode);
        var retained = (await optedIn.Content.ReadFromJsonAsync<DevelopmentWorkspaceResponse>())!;
        Assert.Equal(2, retained.StorageLayout);
        Assert.Equal(2, retained.EstimatedMonthlyStorage);
        Assert.Equal(20, retained.VolumeSizeGb);
        await AssertNoCompute();
    }

    [Fact]
    public async Task HealthVersionReturnsConfiguredReleaseIdentityAnonymously()
    {
        var configuration = factory.Services.GetRequiredService<IConfiguration>();
        configuration["MUNICODE_RELEASE_TAG"] = "municode-v1.2.3";
        configuration["MUNICODE_RELEASE_SOURCE_REVISION"] = "abc123";
        configuration["MUNICODE_RELEASE_TRUST"] = "signed";

        using var response = await factory.CreateClient().GetAsync("/health/version");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("municode-v1.2.3", json.RootElement.GetProperty("tag").GetString());
        Assert.Equal("abc123", json.RootElement.GetProperty("sourceRevision").GetString());
        Assert.Equal("signed", json.RootElement.GetProperty("trust").GetString());
    }

    [Fact]
    public async Task HealthVersionUsesUnknownForUnsetReleaseIdentity()
    {
        var configuration = factory.Services.GetRequiredService<IConfiguration>();
        configuration["MUNICODE_RELEASE_TAG"] = null;
        configuration["MUNICODE_RELEASE_SOURCE_REVISION"] = null;
        configuration["MUNICODE_RELEASE_TRUST"] = null;

        using var response = await factory.CreateClient().GetAsync("/health/version");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("unknown", json.RootElement.GetProperty("tag").GetString());
        Assert.Equal("unknown", json.RootElement.GetProperty("sourceRevision").GetString());
        Assert.Equal("unknown", json.RootElement.GetProperty("trust").GetString());
    }

    [Fact]
    public async Task MaintenanceReadContractRequiresWorkspaceReadAndExposesOnlyEnabledState()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkspaceDbContext>();
        var tokens = scope.ServiceProvider.GetRequiredService<IApiKeyTokenService>();
        var readToken = AddKey(db, tokens, "org", [ApiKeyScopes.WorkspacesRead]);
        var noReadToken = AddKey(db, tokens, "org", [ApiKeyScopes.PlansRead]);
        await db.SaveChangesAsync();

        using var readClient = Client(readToken);
        using var disabled = await readClient.GetAsync($"{Root}/maintenance?organizationId=org");
        Assert.Equal(HttpStatusCode.OK, disabled.StatusCode);
        using var disabledJson = JsonDocument.Parse(await disabled.Content.ReadAsStringAsync());
        Assert.False(disabledJson.RootElement.GetProperty("enabled").GetBoolean());
        Assert.Equal(1, disabledJson.RootElement.EnumerateObject().Count());

        Assert.Equal(new WorkspaceMaintenanceStatus(true, 0), await RunMaintenance("enter"));
        using var enabled = await readClient.GetAsync($"{Root}/maintenance?organizationId=org");
        Assert.Equal(HttpStatusCode.OK, enabled.StatusCode);
        using var enabledJson = JsonDocument.Parse(await enabled.Content.ReadAsStringAsync());
        Assert.True(enabledJson.RootElement.GetProperty("enabled").GetBoolean());
        Assert.False(enabledJson.RootElement.TryGetProperty("nonterminalOperations", out _));

        using var noReadClient = Client(noReadToken);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await noReadClient.GetAsync($"{Root}/maintenance?organizationId=org")).StatusCode);
        using var otherOrgClient = Client(otherToken);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await otherOrgClient.GetAsync($"{Root}/maintenance?organizationId=org")).StatusCode);
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anonymous.GetAsync($"{Root}/maintenance?organizationId=org")).StatusCode);

        Assert.Equal(new WorkspaceMaintenanceStatus(false, 0), await RunMaintenance("exit"));
    }

    [Fact]
    public async Task MaintenanceRejectsNewOperationsAndLeavesReadsAndOtherWritesAvailable()
    {
        using var owner = Client(token);
        var running = await Create(owner);
        using var created = await owner.PostAsJsonAsync(Root, Request() with { Name = "Stopped", IdempotencyKey = "stopped" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var stopped = (await created.Content.ReadFromJsonAsync<DevelopmentWorkspaceResponse>())!;
        string Action(string workspaceId, string action) => $"{Root}/{workspaceId}/{action}?organizationId=org";
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsync(Action(running.Id, "start"), null)).StatusCode);

        Assert.Equal(new WorkspaceMaintenanceStatus(true, 1), await RunMaintenance("enter"));
        Assert.Equal(new WorkspaceMaintenanceStatus(true, 1), await RunMaintenance("enter"));

        var newWorkspace = Request() with { Name = "New workspace", IdempotencyKey = "new", StartPrimaryVm = true };
        foreach (var response in new[]
        {
            await owner.PostAsJsonAsync(Root, newWorkspace),
            await owner.PostAsync(Action(stopped.Id, "start"), null),
            await owner.PostAsync(Action(running.Id, "stop"), null),
            await owner.DeleteAsync($"{Root}/{stopped.Id}?organizationId=org&confirmPermanentDeletion=true")
        })
        {
            using (response)
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                Assert.Equal(TimeSpan.FromSeconds(60), response.Headers.RetryAfter?.Delta);
                Assert.Equal("workspace_maintenance", (await response.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
            }
        }

        Assert.Equal(HttpStatusCode.OK, (await owner.PutAsJsonAsync(Action(stopped.Id, "idle-timeout"),
            new UpdateDevelopmentWorkspaceIdleTimeoutRequest(90))).StatusCode);
        var listed = await owner.GetFromJsonAsync<DevelopmentWorkspaceResponse[]>($"{Root}?organizationId=org");
        Assert.Equal(2, listed!.Length); // The rejected create rolled back the workspace as well.
        Assert.Equal(HttpStatusCode.Created, (await owner.PostAsJsonAsync(Root,
            newWorkspace with { Name = "Without start", IdempotencyKey = "without-start", StartPrimaryVm = false })).StatusCode);
        Assert.Equal(new WorkspaceMaintenanceStatus(true, 1), await RunMaintenance("status"));
        Assert.Equal(new WorkspaceMaintenanceStatus(false, 1), await RunMaintenance("exit"));
        Assert.Equal(HttpStatusCode.Created, (await owner.PostAsJsonAsync(Root, newWorkspace)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsync(Action(stopped.Id, "start"), null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsync(Action(running.Id, "stop"), null)).StatusCode);
    }

    [Fact]
    public async Task MaintenanceStatusCountsPendingAndRunningButNotTerminalOperations()
    {
        using var owner = Client(token);
        var workspace = await Create(owner);
        var vm = Assert.Single(workspace.Vms!);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkspaceDbContext>();
        foreach (var status in new[] { "completed", "failed", "cancelled", "superseded", "pending", "running" })
            db.DevelopmentWorkspaceOperations.Add(new DevelopmentWorkspaceOperation
            {
                Id = status, Status = status, Kind = "start", WorkspaceId = workspace.Id, VmId = vm.Id,
                PlanId = "plan", ProviderAccountId = "account", Region = "nbg1", Sku = "cx-test",
                ImageId = "image", ProviderImage = "fixture", ImageManifestSha256 = new('a', 64),
                LeaseExpiresAt = status == "running" ? DateTimeOffset.UtcNow.AddMinutes(1) : null
            });
        await db.SaveChangesAsync();

        Assert.Equal(new WorkspaceMaintenanceStatus(false, 2), await RunMaintenance("status"));
    }

    private async Task<WorkspaceMaintenanceStatus> RunMaintenance(string action)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Assert.Equal(0, await MaintenanceCommand.RunAsync([action, "--json"], factory.Services, stdout, stderr));
        Assert.Empty(stderr.ToString());
        using var json = JsonDocument.Parse(stdout.ToString());
        return new(json.RootElement.GetProperty("enabled").GetBoolean(), json.RootElement.GetProperty("nonterminalOperations").GetInt32());
    }

    [Fact]
    public async Task SpoofedActorAndOrganizationHeadersNeverAuthorizePublicRequests()
    {
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Organization-Id", "org");
        client.DefaultRequestHeaders.Add("X-Actor-Id", "admin");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"{Root}?organizationId=org")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"{Root}/selections?organizationId=org")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(Root, Request())).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PutAsJsonAsync($"{Root}/fixture/idle-timeout?organizationId=org",
            new UpdateDevelopmentWorkspaceIdleTimeoutRequest(90))).StatusCode);
        await AssertNoCompute();
    }

    [Fact]
    public async Task OtherOrganizationCannotReadOrMutateAnyWorkspaceVmOrTask()
    {
        using var owner = Client(token);
        var workspace = await Create(owner);
        var vm = workspace.Vms!.Single();
        using var other = Client(otherToken);
        var prefix = $"{Root}/{workspace.Id}";
        foreach (var url in new[] { $"{Root}?organizationId=org", $"{prefix}?organizationId=org", $"{prefix}/vms?organizationId=org",
            $"{Root}/selections?organizationId=org", $"{Root}/selections?organizationId=org&workspaceId={workspace.Id}" })
            Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync(url)).StatusCode);
        foreach (var action in new[] { "start", "stop", "stop-all", "cancel-idle-stop" })
            Assert.Equal(HttpStatusCode.Forbidden, (await other.PostAsync($"{prefix}/{action}?organizationId=org", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.PostAsJsonAsync(Root, Request())).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"{prefix}?organizationId=other")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.PutAsJsonAsync($"{prefix}/idle-timeout?organizationId=org",
            new UpdateDevelopmentWorkspaceIdleTimeoutRequest(90))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PutAsJsonAsync($"{prefix}/idle-timeout?organizationId=other",
            new UpdateDevelopmentWorkspaceIdleTimeoutRequest(90))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await other.DeleteAsync($"{prefix}?organizationId=org&confirmPermanentDeletion=true")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await other.DeleteAsync($"{prefix}?organizationId=other&confirmPermanentDeletion=true")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.PostAsJsonAsync($"{prefix}/vms/{vm.Id}/discard?organizationId=org",
            new DevelopmentWorkspaceDiscardRequest(0, true, true))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.PutAsJsonAsync($"{prefix}/vms/{vm.Id}/tasks/task/lease?organizationId=org",
            new DevelopmentWorkspaceGenerationRequest(0))).StatusCode);
        await using var auditScope = factory.Services.CreateAsyncScope();
        Assert.Empty(await auditScope.ServiceProvider.GetRequiredService<WorkspaceDbContext>().AuditEvents.ToListAsync());
        await AssertNoCompute();
    }

    [Fact]
    public async Task DetailAndListReportAllowlistedStartupStageAndOperationStatusOfCurrentOperationEvenWhenBlocked()
    {
        using var owner = Client(token);
        var workspace = await Create(owner);
        var detail = $"{Root}/{workspace.Id}?organizationId=org";
        Assert.Null(Assert.Single((await owner.GetFromJsonAsync<DevelopmentWorkspaceResponse>(detail))!.Vms!).StartupStage);
        using var started = await owner.PostAsync($"{Root}/{workspace.Id}/start?organizationId=org", null);
        Assert.True(started.IsSuccessStatusCode, await started.Content.ReadAsStringAsync());
        var pending = Assert.Single((await owner.GetFromJsonAsync<DevelopmentWorkspaceResponse>(detail))!.Vms!);
        Assert.Equal("preparing_vm", pending.StartupStage);
        Assert.Equal("pending", pending.StartupOperationStatus);

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkspaceDbContext>();
        var operation = await db.DevelopmentWorkspaceOperations.SingleAsync();
        var machine = await db.DevelopmentWorkspaceVms.SingleAsync();
        operation.Step = "session";
        operation.ProviderEvidenceJson = """{"private":"synthetic-private-evidence"}""";
        machine.Phase = "blocked";
        machine.ErrorCode = "workspace_reconciliation_required";
        await db.SaveChangesAsync();

        var raw = await owner.GetStringAsync(detail);
        Assert.DoesNotContain("synthetic-private-evidence", raw);
        Assert.DoesNotContain(operation.Id, raw);
        var blocked = Assert.Single((await owner.GetFromJsonAsync<DevelopmentWorkspaceResponse>(detail))!.Vms!);
        Assert.Equal("blocked", blocked.Phase);
        Assert.Equal("checking_readiness", blocked.StartupStage);
        Assert.Equal("pending", blocked.StartupOperationStatus);
        var list = $"{Root}?organizationId=org";
        var rawList = await owner.GetStringAsync(list);
        Assert.DoesNotContain("synthetic-private-evidence", rawList);
        Assert.DoesNotContain(operation.Id, rawList);
        var listed = Assert.Single(Assert.Single((await owner.GetFromJsonAsync<DevelopmentWorkspaceResponse[]>(list))!).Vms!);
        Assert.Equal("pending", listed.StartupOperationStatus);
        Assert.Equal("checking_readiness", listed.StartupStage);

        operation.Status = "failed";
        await db.SaveChangesAsync();
        var failed = Assert.Single((await owner.GetFromJsonAsync<DevelopmentWorkspaceResponse>(detail))!.Vms!);
        Assert.Equal("failed", failed.StartupOperationStatus);
        Assert.Equal("checking_readiness", failed.StartupStage);
        Assert.Equal("failed", Assert.Single(Assert.Single(
            (await owner.GetFromJsonAsync<DevelopmentWorkspaceResponse[]>(list))!).Vms!).StartupOperationStatus);

        machine.Generation++;
        await db.SaveChangesAsync();
        var superseded = Assert.Single((await owner.GetFromJsonAsync<DevelopmentWorkspaceResponse>(detail))!.Vms!);
        Assert.Null(superseded.StartupStage);
        Assert.Null(superseded.StartupOperationStatus);
    }

    [Fact]
    public async Task FolderSizesAndDeletionRequireWriteAccessExactConfirmationAndHideFilesystemIdentity()
    {
        using var owner = Client(token);
        var workspace = await Create(owner);
        var vmId = workspace.Vms!.Single().Id;
        string readToken;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WorkspaceDbContext>();
            readToken = AddKey(db, scope.ServiceProvider.GetRequiredService<IApiKeyTokenService>(), "org", [ApiKeyScopes.WorkspacesRead]);
            var machine = await db.DevelopmentWorkspaceVms.SingleAsync();
            machine.Phase = "ready"; machine.DesiredState = "running";
            machine.RuntimeCapabilities = "directory-delete-v1,disk-usage-v1,resources-v1";
            machine.ResourceSampleGeneration = machine.Generation; machine.ResourceSampleReceivedAt = DateTimeOffset.UtcNow;
            machine.ResourceSampleJson = DevelopmentWorkspaceService.NormalizeResourceSample(JsonSerializer.SerializeToElement(new
            {
                resources = new
                {
                    schemaVersion = 1, vmId, generation = machine.Generation, observedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    cpu = new { logicalCount = 2, utilizationPercent = (double?)null, windowSeconds = (double?)null },
                    memory = new { totalBytes = 4096L, availableBytes = 1024L }, filesystems = Array.Empty<object>(),
                    unavailable = new Dictionary<string, string> { ["cpu.utilizationPercent"] = "warming_up" }
                }
            }), vmId, machine.Generation, DateTimeOffset.UtcNow);
            await db.SaveChangesAsync();
        }
        var prefix = $"{Root}/{workspace.Id}/vms/{vmId}";
        var generation = workspace.Vms!.Single().Generation;
        using var reader = Client(readToken);
        var resources = Assert.Single((await reader.GetFromJsonAsync<DevelopmentWorkspaceResponse>(
            $"{Root}/{workspace.Id}?organizationId=org"))!.Vms!).Resources!;
        Assert.Equal("current", resources.State);
        Assert.Null(resources.Cpu!.UtilizationPercent);
        Assert.Equal("warming_up", resources.Unavailable["cpu.utilizationPercent"]);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PostAsJsonAsync($"{prefix}/disk-usage/scans?organizationId=org",
            new DevelopmentWorkspaceDiskUsageScanRequest(generation, "scan-key-0001"))).StatusCode);
        using var other = Client(otherToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.PostAsJsonAsync($"{prefix}/disk-usage/scans?organizationId=org",
            new DevelopmentWorkspaceDiskUsageScanRequest(generation, "scan-key-0001"))).StatusCode);

        var started = await owner.PostAsJsonAsync($"{prefix}/disk-usage/scans?organizationId=org",
            new DevelopmentWorkspaceDiskUsageScanRequest(generation, "scan-key-0001"));
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        var job = (await started.Content.ReadFromJsonAsync<DevelopmentWorkspaceFilesystemJobResponse>())!;
        Assert.Equal(("queued", "/workspace"), (job.State, job.Path));
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.GetAsync($"{prefix}/filesystem-jobs/{job.Id}?organizationId=org")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"{prefix}/filesystem-jobs/missing?organizationId=org")).StatusCode);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<DevelopmentWorkspaceService>();
            Assert.Equal(job.Id, (await service.ClaimFilesystemJobAsync(1, default))!.Id);
            await service.RecordFilesystemJobAsync(job.Id, JsonSerializer.SerializeToElement(new
            {
                state = "completed", result = new
                {
                    schemaVersion = 1, mode = "scan", policyVersion = 1, path = Array.Empty<string>(),
                    target = new { dev = 64769, ino = 731_001, uid = 2000 }, complete = true, totalBytes = 5000, filesHereBytes = 0,
                    omittedEntries = 0, omittedBytes = 0, errors = new { },
                    entries = new[] { new { name = "artifacts", bytes = (long?)5000, state = "complete", errors = Array.Empty<string>(),
                        selectable = true, deletable = false, uid = 2000, dev = 64769, ino = 731_002, storage = (string?)null },
                        // A scratch bind mount is never selectable, even if a runtime claimed otherwise.
                        new { name = "build", bytes = (long?)null, state = "excluded", errors = new[] { "separate_mount" },
                        selectable = true, deletable = true, uid = 2000, dev = 64770, ino = 731_003, storage = (string?)"scratch" } }
                }
            }), null, default);
        }
        var scanned = await owner.GetAsync($"{prefix}/filesystem-jobs/{job.Id}?organizationId=org");
        var raw = await scanned.Content.ReadAsStringAsync();
        Assert.True(scanned.Headers.CacheControl?.NoStore);
        Assert.DoesNotContain("\"dev\":", raw);
        Assert.DoesNotContain("\"ino\":", raw);
        Assert.DoesNotContain("\"uid\":", raw);
        var entries = JsonSerializer.Deserialize<DevelopmentWorkspaceFilesystemJobResponse>(raw,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!.DiskUsage!.Entries;
        var entry = entries[0];
        Assert.Equal(("/workspace/artifacts", false, null), (entry.Path, entry.CanDelete, entry.Storage));
        var scratch = entries[1];
        Assert.Equal(("/workspace/build", false, false, null, "scratch", "scratch"),
            (scratch.Path, scratch.CanOpen, scratch.CanDelete, scratch.TargetToken, scratch.ProtectedReason, scratch.Storage));

        var deletion = new DevelopmentWorkspaceDirectoryDeletionRequest(generation, entry.TargetToken!, "/workspace/artifacts", true, "delete-key-01");
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PostAsJsonAsync($"{prefix}/directory-deletions?organizationId=org", deletion)).StatusCode);
        var refused = await owner.PostAsJsonAsync($"{prefix}/directory-deletions?organizationId=org", deletion);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("workspace_folder_protected", await refused.Content.ReadAsStringAsync());
        var stale = await owner.PostAsJsonAsync($"{prefix}/disk-usage/scans?organizationId=org",
            new DevelopmentWorkspaceDiskUsageScanRequest(generation + 1, "scan-key-0002", entry.TargetToken));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
    }

    [Fact]
    public async Task DiscoveryNeedsOnlyReadPermissionAndReturnsPublicMetadataWithoutAllocating()
    {
        string readToken, noReadToken;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WorkspaceDbContext>();
            readToken = AddKey(db, scope.ServiceProvider.GetRequiredService<IApiKeyTokenService>(), "org", [ApiKeyScopes.WorkspacesRead]);
            noReadToken = AddKey(db, scope.ServiceProvider.GetRequiredService<IApiKeyTokenService>(), "org", [ApiKeyScopes.PlansRead]);
            await db.SaveChangesAsync();
        }
        factory.Policy.Images["image"].DisplayName = "Development tools";
        using var noRead = Client(noReadToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await noRead.GetAsync($"{Root}/selections?organizationId=org")).StatusCode);
        using var client = Client(readToken);
        for (var i = 0; i < 2; i++)
        {
            var response = await client.GetAsync($"{Root}/selections?organizationId=org");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var choices = (await response.Content.ReadFromJsonAsync<WorkspaceSelections>())!;
            Assert.True(choices.Available);
            Assert.Null(choices.UnavailableReason);
            Assert.Equal(new WorkspaceSelectionOption("image", "Development tools", "standard", "plan",
                "Standard", "Synthetic", "nbg1", "cx-test", 4, 8, .1m, false), Assert.Single(choices.Options));
            var raw = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("sensitive", raw);
            Assert.DoesNotContain("credential", raw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("manifest", raw, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(Root, Request())).StatusCode);
        await AssertNoCompute();
        await using var verify = factory.Services.CreateAsyncScope();
        var context = verify.ServiceProvider.GetRequiredService<WorkspaceDbContext>();
        Assert.Empty(await context.DevelopmentWorkspaces.ToListAsync());
        Assert.Null((await context.ProviderPlans.SingleAsync()).ProvisioningLockedAt);
    }

    [Fact]
    public async Task CreationRequiresExplicitConnectApprovalAndNeverFallsBackToLegacyImage()
    {
        using var client = Client(token);
        const string discovery = $"{Root}/selections?organizationId=org";
        factory.Policy.Images["legacy-image"] = new()
        {
            DisplayName = "Muni T3 with Connect", Enabled = true, RuntimeQualified = true,
            QualifiedAt = DateTimeOffset.UtcNow.AddMinutes(-1), ProviderAccountId = "account",
            AllowedRegions = ["nbg1"], ProviderImageId = "legacy-snapshot", ManifestSha256 = new('b', 64)
        };
        var choices = (await client.GetFromJsonAsync<WorkspaceSelections>(discovery))!;
        Assert.Equal("image", Assert.Single(choices.Options).ImageId);

        var staleRequest = Request() with { ImageId = "legacy-image" };
        using var rejected = await client.PostAsJsonAsync(Root, staleRequest);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        var error = (await rejected.Content.ReadFromJsonAsync<ErrorResponse>())!.Error;
        Assert.Equal("workspace_image_invalid", error.Code);
        Assert.Contains("T3 Connect", error.Message);

        var workspace = await Create(client);
        var scoped = (await client.GetFromJsonAsync<WorkspaceSelections>($"{discovery}&workspaceId={workspace.Id}"))!;
        Assert.Contains(scoped.Options, option => option.ImageId == "legacy-image");

        factory.Policy.Images["image"].AllowedRegions = ["other-region"];
        var empty = (await client.GetFromJsonAsync<WorkspaceSelections>(discovery))!;
        Assert.True(empty.Available);
        Assert.Empty(empty.Options);
        using var noCompatiblePlan = await client.PostAsJsonAsync(Root, Request() with { IdempotencyKey = "second" });
        Assert.Equal(HttpStatusCode.BadRequest, noCompatiblePlan.StatusCode);
        Assert.Equal("workspace_plan_invalid",
            (await noCompatiblePlan.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);

        await AssertNoCompute();
        await using var verify = factory.Services.CreateAsyncScope();
        var db = verify.ServiceProvider.GetRequiredService<WorkspaceDbContext>();
        Assert.Equal(workspace.Id, (await db.DevelopmentWorkspaces.SingleAsync()).Id);
    }

    [Fact]
    public async Task DiscoveryHidesForeignWorkspaceAndDistinguishesEmptyAndInvalidConfiguration()
    {
        using var owner = Client(token);
        var workspace = await Create(owner);
        var scoped = await owner.GetFromJsonAsync<WorkspaceSelections>($"{Root}/selections?organizationId=org&workspaceId={workspace.Id}");
        Assert.Single(scoped!.Options);
        Assert.Equal(HttpStatusCode.NotFound,
            (await owner.GetAsync($"{Root}/selections?organizationId=org&workspaceId=missing")).StatusCode);
        using var other = Client(otherToken);
        Assert.Equal(HttpStatusCode.NotFound,
            (await other.GetAsync($"{Root}/selections?organizationId=other&workspaceId={workspace.Id}")).StatusCode);
        var empty = (await other.GetFromJsonAsync<WorkspaceSelections>($"{Root}/selections?organizationId=other"))!;
        Assert.True(empty.Available);
        Assert.Null(empty.UnavailableReason);
        Assert.Empty(empty.Options);
        factory.Policy.PricingUpdatedAt = DateTimeOffset.UtcNow.AddDays(-100);
        var invalid = (await owner.GetFromJsonAsync<WorkspaceSelections>($"{Root}/selections?organizationId=org"))!;
        Assert.False(invalid.Available);
        Assert.Contains("pricing", invalid.UnavailableReason);
        await AssertNoCompute();
    }

    [Fact]
    public async Task DiscoveryReadFailureIsSanitizedUnavailableNotAnEmptyCatalog()
    {
        await using (var scope = factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<WorkspaceDbContext>().Database.ExecuteSqlRawAsync("DROP TABLE provider_plans");
        using var client = Client(token);
        var response = await client.GetAsync($"{Root}/selections?organizationId=org");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var error = (await response.Content.ReadFromJsonAsync<ErrorResponse>())!;
        Assert.Equal("workspace_selections_unavailable", error.Error.Code);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("provider_plans", raw);
        Assert.DoesNotContain("SQLite", raw);
        await AssertNoCompute();
    }

    [Fact]
    public async Task CreateAndResizeRejectSelectionWhosePolicyChangedSinceDiscovery()
    {
        using var client = Client(token);
        var workspace = await Create(client);
        var choices = (await client.GetFromJsonAsync<WorkspaceSelections>($"{Root}/selections?organizationId=org"))!;
        var choice = Assert.Single(choices.Options);
        factory.Policy.Images[choice.ImageId].RuntimeQualified = false;
        var create = await client.PostAsJsonAsync(Root, Request() with { Name = "Second", IdempotencyKey = "second" });
        Assert.Equal(HttpStatusCode.BadRequest, create.StatusCode);
        Assert.Equal("workspace_image_invalid", (await create.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
        var resize = await client.PostAsJsonAsync($"{Root}/{workspace.Id}/resize?organizationId=org",
            new DevelopmentWorkspaceResizeRequest(0, choice.ImageId, choice.Profile, choice.PlanId));
        Assert.Equal(HttpStatusCode.BadRequest, resize.StatusCode);
        Assert.Equal("workspace_image_invalid", (await resize.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
        var empty = (await client.GetFromJsonAsync<WorkspaceSelections>($"{Root}/selections?organizationId=org"))!;
        Assert.True(empty.Available);
        Assert.Empty(empty.Options);
        await AssertNoCompute();
    }

    [Fact]
    public async Task PermanentDeleteRequiresConfirmationAndReleasesNameOnlyAfterWorkerCompletion()
    {
        using var client = Client(token);
        var workspace = await Create(client);
        var prefix = $"{Root}/{workspace.Id}";
        var url = $"{prefix}?organizationId=org";
        var confirmed = $"{url}&confirmPermanentDeletion=true";
        using var stopped = await client.PostAsync($"{prefix}/stop?organizationId=org", null);
        Assert.Equal(HttpStatusCode.OK, stopped.StatusCode);
        Assert.Equal("stopped", (await stopped.Content.ReadFromJsonAsync<DevelopmentWorkspaceResponse>())!.Phase);

        foreach (var unconfirmed in new[] { url, $"{url}&confirmPermanentDeletion=false" })
        {
            using var refused = await client.DeleteAsync(unconfirmed);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Equal("workspace_delete_confirmation_required",
                (await refused.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
        }
        await AssertNoCompute();

        // Model a retained disk from a previous run without starting a real VM.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WorkspaceDbContext>();
            var retained = await db.DevelopmentWorkspaces.SingleAsync();
            retained.ProviderVolumeId = "201";
            retained.VolumeStatus = "retained";
            await db.SaveChangesAsync();
        }
        using var queued = await client.DeleteAsync(confirmed);
        Assert.Equal(HttpStatusCode.Accepted, queued.StatusCode);
        Assert.Equal("deleting", (await queued.Content.ReadFromJsonAsync<DevelopmentWorkspaceResponse>())!.Phase);
        var replacementRequest = Request() with { IdempotencyKey = "replacement" };
        using var tooSoon = await client.PostAsJsonAsync(Root, replacementRequest);
        Assert.Equal(HttpStatusCode.Conflict, tooSoon.StatusCode);
        Assert.Equal("workspace_reservation_conflict", (await tooSoon.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
        foreach (var mutation in new[] {
            client.PostAsync($"{prefix}/start?organizationId=org", null),
            client.PutAsJsonAsync($"{prefix}/idle-timeout?organizationId=org", new UpdateDevelopmentWorkspaceIdleTimeoutRequest(90)) })
        {
            using var locked = await mutation;
            Assert.Equal(HttpStatusCode.Conflict, locked.StatusCode);
            Assert.Equal("workspace_permanent_deletion", (await locked.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<DevelopmentWorkspaceService>();
            var claim = (await service.ClaimOperationAsync("synthetic-worker", default))!;
            Assert.Equal("201", claim.ProviderResourceId);
            await service.UpdateClaimedOperationAsync(claim.Id, claim.LeaseToken!,
                (operation, _, _) => operation.Step = "delete-verified-volume", default);
            await service.CompleteDeletionAsync(claim.Id, claim.LeaseToken!, default);
        }

        using var deleted = await client.DeleteAsync(confirmed);
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        Assert.Equal("deleted", (await deleted.Content.ReadFromJsonAsync<DevelopmentWorkspaceResponse>())!.Phase);
        Assert.Empty((await client.GetFromJsonAsync<DevelopmentWorkspaceResponse[]>($"{Root}?organizationId=org"))!);
        using var replacement = await client.PostAsJsonAsync(Root, replacementRequest);
        Assert.Equal(HttpStatusCode.Created, replacement.StatusCode);
        Assert.NotEqual(workspace.Id, (await replacement.Content.ReadFromJsonAsync<DevelopmentWorkspaceResponse>())!.Id);
    }

    [Fact]
    public async Task ForceDeleteRequiresOrganizationMemberDestructiveAuthorization()
    {
        using var client = Client(token);
        var workspace = await Create(client);
        using var denied = await client.DeleteAsync($"{Root}/{workspace.Id}?organizationId=org&force=true");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        var unchanged = await client.GetFromJsonAsync<DevelopmentWorkspaceResponse>(
            $"{Root}/{workspace.Id}?organizationId=org");
        Assert.Equal("stopped", unchanged!.Phase);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.DeleteAsync($"{Root}/{workspace.Id}?organizationId=other&force=true")).StatusCode);
    }

    [Fact]
    public async Task CreateStartsPrimaryOnlyWhenExplicitlyRequestedAndRetryDoesNotQueueAnotherStart()
    {
        using var client = Client(token);
        var stopped = await Create(client);
        Assert.Equal("stopped", stopped.Vms!.Single().DesiredState);
        var body = Request() with { Name = "Started", IdempotencyKey = "create-started", StartPrimaryVm = true };
        var responses = new List<DevelopmentWorkspaceResponse>();
        for (var i = 0; i < 2; i++)
        {
            using var result = await client.PostAsJsonAsync(Root, body);
            Assert.Equal(HttpStatusCode.Created, result.StatusCode);
            responses.Add((await result.Content.ReadFromJsonAsync<DevelopmentWorkspaceResponse>())!);
        }
        Assert.Equal(responses[0].Id, responses[1].Id);
        Assert.All(responses, x => Assert.Equal(("running", 1L), (x.Vms!.Single().DesiredState, x.Vms!.Single().Generation)));
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkspaceDbContext>();
        var operation = Assert.Single(await db.DevelopmentWorkspaceOperations.ToListAsync());
        Assert.Equal(("start", responses[0].Id), (operation.Kind, operation.WorkspaceId));
    }

    [Fact]
    public async Task RepeatedGetAndVmListingNeverAllocateAndResponsesRedactRuntimeCredentials()
    {
        using var client = Client(token);
        var workspace = await Create(client);
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"{Root}?organizationId=org")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"{Root}/{workspace.Id}?organizationId=org")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"{Root}/{workspace.Id}/vms?organizationId=org")).StatusCode);
        }
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WorkspaceDbContext>();
            var vm = await db.DevelopmentWorkspaceVms.SingleAsync();
            vm.EnrollmentTokenDigest = "sensitive-enrollment"; vm.RuntimeTokenHash = "sensitive-runtime";
            vm.RepositoryCredentialRef = "sensitive-repository"; vm.TaskSecretReferencesJson = "sensitive-task";
            await db.SaveChangesAsync();
        }
        var raw = await client.GetStringAsync($"{Root}/{workspace.Id}?organizationId=org");
        Assert.DoesNotContain("sensitive-", raw);
        Assert.DoesNotContain("token", raw, StringComparison.OrdinalIgnoreCase);
        await AssertNoCompute();
    }

    [Fact]
    public async Task ResourceHistoryIsReaderScopedCamelCaseAndReadsOnlyStoredSamples()
    {
        using var owner = Client(token);
        using var other = Client(otherToken);
        var workspace = await Create(owner);
        var sibling = await owner.PostAsJsonAsync(Root, Request() with { Name = "Sibling", IdempotencyKey = "sibling" });
        var siblingVm = (await sibling.Content.ReadFromJsonAsync<DevelopmentWorkspaceResponse>())!.Vms!.Single();
        var vm = workspace.Vms!.Single();
        var url = $"{Root}/{workspace.Id}/vms/{vm.Id}/resource-history";

        var empty = await owner.GetAsync($"{url}?organizationId=org");
        Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
        using (var json = JsonDocument.Parse(await empty.Content.ReadAsStringAsync()))
        {
            Assert.Equal(vm.Id, json.RootElement.GetProperty("vmId").GetString());
            Assert.Equal(JsonValueKind.Number, json.RootElement.GetProperty("generation").ValueKind);
            Assert.Equal(JsonValueKind.String, json.RootElement.GetProperty("windowStart").ValueKind);
            Assert.Equal(JsonValueKind.String, json.RootElement.GetProperty("windowEnd").ValueKind);
            Assert.Empty(json.RootElement.GetProperty("samples").EnumerateArray());
        }

        var observedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WorkspaceDbContext>();
            var generation = (await db.DevelopmentWorkspaceVms.SingleAsync(x => x.Id == vm.Id)).Generation;
            db.DevelopmentWorkspaceVmResourceSamples.Add(new()
            {
                WorkspaceId = workspace.Id, VmId = vm.Id, Generation = generation,
                Minute = new DateTimeOffset(observedAt.UtcTicks - observedAt.UtcTicks % TimeSpan.TicksPerMinute, TimeSpan.Zero),
                ObservedAt = observedAt, MemoryTotalBytes = 8, MemoryAvailableBytes = 3,
                ExpiresAt = observedAt.AddHours(2)
            });
            await db.SaveChangesAsync();
        }
        using (var json = JsonDocument.Parse(await owner.GetStringAsync($"{url}?organizationId=org")))
        {
            var sample = Assert.Single(json.RootElement.GetProperty("samples").EnumerateArray());
            Assert.Equal(JsonValueKind.Null, sample.GetProperty("cpuUtilizationPercent").ValueKind);
            Assert.Equal(5, sample.GetProperty("memoryUsedBytes").GetInt64());
            Assert.Equal(8, sample.GetProperty("memoryTotalBytes").GetInt64());
            Assert.Equal(JsonValueKind.Null, sample.GetProperty("workspaceDiskUsedBytes").ValueKind);
            Assert.Equal(JsonValueKind.Null, sample.GetProperty("workspaceDiskTotalBytes").ValueKind);
            Assert.Equal(observedAt, sample.GetProperty("observedAt").GetDateTimeOffset());
            Assert.True(sample.TryGetProperty("minute", out _));
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync($"{url}?organizationId=org")).StatusCode);
        var crossOrg = await other.GetAsync($"{url}?organizationId=other");
        Assert.Equal(HttpStatusCode.NotFound, crossOrg.StatusCode);
        Assert.DoesNotContain("samples", await crossOrg.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound,
            (await owner.GetAsync($"{Root}/{workspace.Id}/vms/{siblingVm.Id}/resource-history?organizationId=org")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await owner.GetAsync($"{Root}/{workspace.Id}/vms/missing/resource-history?organizationId=org")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await owner.GetAsync($"{Root}/missing/vms/{vm.Id}/resource-history?organizationId=org")).StatusCode);
        await AssertNoCompute();
    }

    [Fact]
    public async Task StaleGenerationFailsClosed()
    {
        using var client = Client(token);
        var workspace = await Create(client);
        var vm = workspace.Vms!.Single();
        var stale = await client.PostAsJsonAsync($"{Root}/{workspace.Id}/vms/{vm.Id}/start?organizationId=org",
            new DevelopmentWorkspaceGenerationRequest(999));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("workspace_generation_stale", (await stale.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
        await AssertNoCompute();
    }

    [Fact]
    public async Task FailedStartReconciliationRequiresWriteAccessAndQueuesDurableRequest()
    {
        using var owner = Client(token);
        var workspace = await Create(owner);
        var vm = Assert.Single(workspace.Vms!);
        using var started = await owner.PostAsync($"{Root}/{workspace.Id}/start?organizationId=org", null);
        Assert.True(started.IsSuccessStatusCode);
        long generation;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WorkspaceDbContext>();
            var machine = await db.DevelopmentWorkspaceVms.SingleAsync(x => x.Id == vm.Id);
            generation = machine.Generation;
            machine.Phase = "blocked"; machine.ErrorCode = "workspace_reconciliation_required";
            var operation = await db.DevelopmentWorkspaceOperations.SingleAsync(x => x.Id == machine.OperationId);
            operation.ErrorCode = "workspace_reconciliation_required";
            operation.ProviderEvidenceJson = """{"allocationAttempted":false}""";
            await db.SaveChangesAsync();
        }

        var path = $"{Root}/{workspace.Id}/vms/{vm.Id}/reconcile-start?organizationId=org";
        using var other = Client(otherToken);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await other.PostAsJsonAsync(path, new DevelopmentWorkspaceGenerationRequest(generation))).StatusCode);
        using var queued = await owner.PostAsJsonAsync(path, new DevelopmentWorkspaceGenerationRequest(generation));
        Assert.Equal(HttpStatusCode.OK, queued.StatusCode);

        await using var verify = factory.Services.CreateAsyncScope();
        var context = verify.ServiceProvider.GetRequiredService<WorkspaceDbContext>();
        var saved = await context.DevelopmentWorkspaceOperations.SingleAsync();
        Assert.Equal("pending", saved.Status);
        Assert.True(JsonDocument.Parse(saved.ProviderEvidenceJson!).RootElement.GetProperty("reconcileRequested").GetBoolean());
    }

    [Fact]
    public async Task RuntimeEnrollmentConsumesOnlyTheGenerationBoundOneTimeCredential()
    {
        var (request, enrollmentToken) = await Enrollment();
        using var runtime = Client(enrollmentToken);
        var accepted = await runtime.PostAsJsonAsync($"{Root}/runtime/enroll", request);
        Assert.True(accepted.IsSuccessStatusCode, await accepted.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await runtime.PostAsJsonAsync($"{Root}/runtime/enroll", request)).StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        var machine = await scope.ServiceProvider.GetRequiredService<WorkspaceDbContext>().DevelopmentWorkspaceVms.SingleAsync();
        Assert.NotNull(machine.EnrolledAt);
        Assert.Null(machine.EnrollmentTokenDigest);
        Assert.Null(machine.EnrollmentTokenExpiresAt);
        Assert.False(machine.GatewayReady);
    }

    [Theory]
    [InlineData("generation")]
    [InlineData("kind")]
    [InlineData("manifest")]
    [InlineData("receipt")]
    public async Task ForgedRuntimeEvidenceCannotConsumeTheLegitimateEnrollment(string forged)
    {
        var (request, enrollmentToken) = await Enrollment();
        var invalid = forged switch
        {
            "generation" => request with { Generation = request.Generation + 1 },
            "kind" => request with { Kind = "ephemeral" },
            "manifest" => request with { ImageManifestSha256 = new('c', 64) },
            _ => request with { BootstrapReceipt = JsonSerializer.SerializeToElement(new { type = "UserSuppliedProof" }) }
        };
        using var runtime = Client(enrollmentToken);
        Assert.Equal(HttpStatusCode.Conflict, (await runtime.PostAsJsonAsync($"{Root}/runtime/enroll", invalid)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await runtime.PostAsJsonAsync($"{Root}/runtime/enroll", request)).StatusCode);
    }

    private async Task<(Municode.Api.Controllers.DevelopmentWorkspaceEnrollmentRequest Request, string Token)> Enrollment()
    {
        using var owner = Client(token);
        var workspace = await Create(owner);
        var started = await owner.PostAsync($"{Root}/{workspace.Id}/start?organizationId=org", null);
        Assert.True(started.IsSuccessStatusCode, await started.Content.ReadAsStringAsync());
        await using var scope = factory.Services.CreateAsyncScope();
        var lifecycle = scope.ServiceProvider.GetRequiredService<DevelopmentWorkspaceService>();
        var operation = await lifecycle.ClaimOperationAsync("enrollment-fixture", default);
        Assert.NotNull(operation);
        var db = scope.ServiceProvider.GetRequiredService<WorkspaceDbContext>();
        var machine = await db.DevelopmentWorkspaceVms.SingleAsync();
        var credential = new string('b', 64);
        machine.ProviderServerId = "301"; machine.SshHostKeyGeneration = machine.Generation;
        machine.EnrollmentTokenDigest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(credential)));
        machine.EnrollmentTokenExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5);
        await db.SaveChangesAsync();
        var receipt = JsonSerializer.SerializeToElement(new
        {
            schemaVersion = 1, type = "BootstrapReady", vmId = machine.Id,
            generation = machine.Generation, kind = machine.Kind, operationId = operation.Id
        });
        return (new(1, machine.Id, machine.Generation, machine.Kind, operation.Id, new('a', 64), receipt), credential);
    }

    private async Task AssertNoCompute()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkspaceDbContext>();
        Assert.Empty(await db.DevelopmentWorkspaceOperations.ToListAsync());
        Assert.Empty(await db.DevelopmentWorkspaceVms.Where(x => x.ComputeReserved).ToListAsync());
    }

    private static async Task<DevelopmentWorkspaceResponse> Create(HttpClient client)
    {
        var result = await client.PostAsJsonAsync(Root, Request());
        Assert.True(result.IsSuccessStatusCode, await result.Content.ReadAsStringAsync());
        return (await result.Content.ReadFromJsonAsync<DevelopmentWorkspaceResponse>())!;
    }
    private HttpClient Client(string value)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", value);
        return client;
    }
    private static string AddKey(WorkspaceDbContext db, IApiKeyTokenService tokens, string org, IEnumerable<string> scopes)
    {
        var value = tokens.Generate();
        db.ApiKeys.Add(new ApiKey { Id = Guid.NewGuid().ToString("N"), OrganizationId = org, Name = "Fixture",
            KeyPrefix = value.Prefix, KeyHash = tokens.Hash(value.Token), ScopesJson = JsonSerializer.Serialize(scopes),
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
        return value.Token;
    }
    public async Task DisposeAsync() { await factory.DisposeAsync(); await connection.DisposeAsync(); }

    private sealed class WorkspaceApiFactory(SqliteConnection connection) : WebApplicationFactory<Program>
    {
        public ProviderSecrets Secrets { get; } = new();
        public BudgetEmailOptions Email { get; } = new();
        public DevelopmentWorkspaceManagementOptions Management { get; } = new() { ManagementAddresses = ["198.51.100.1/32"] };
        public DevelopmentWorkspaceOptions Policy { get; } = new()
        {
            VolumeMonthlyRatePerGb = .1m, PricingUpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            Profiles = new()
            {
                ["standard"] = new() { CpuCount = 4, MemoryGiB = 8, ComputeHourlyRate = .1m,
                    AllowedPlanIds = ["plan"], AllowedRegions = ["nbg1"], AllowedSkus = ["cx-test"] }
            },
            Images = new()
            {
                ["image"] = new() { Enabled = true, RuntimeQualified = true, QualifiedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                    ProviderAccountId = "account", AllowedRegions = ["nbg1"], ProviderImageId = "123", ManifestSha256 = new('a', 64),
                    T3ConnectForNewWorkspaces = true }
            }
        };
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Provider"] = "Sqlite", ["Database:RunMigrationsOnStartup"] = "false",
                ["ConnectionStrings:Municode"] = connection.ConnectionString
            }));
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IOptions<DevelopmentWorkspaceOptions>>(Options.Create(Policy));
                services.AddSingleton<IOptions<DevelopmentWorkspaceManagementOptions>>(Options.Create(Management));
                services.AddSingleton<ISecretStore>(Secrets);
                services.AddSingleton<IOptions<BudgetEmailOptions>>(Options.Create(Email));
                services.AddHttpClient(ProviderAccountClientFactory.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => new CatalogProviderTransport());
            });
        }
    }

    private sealed class CatalogProviderTransport : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/v1/servers", request.RequestUri!.AbsolutePath);
            if (request.Headers.Authorization?.Parameter == "rejected-provider-token")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            Assert.Equal("synthetic-provider-token", request.Headers.Authorization?.Parameter);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { servers = Array.Empty<object>() })
            });
        }
    }

    private sealed class ProviderSecrets : ISecretStore
    {
        public Dictionary<string, string> Values { get; } = [];

        public Task<StoredSecretReference> PutAsync(SecretStoreWriteRequest request, CancellationToken ct)
        {
            var path = request.IntegrationId is not null
                ? OpenBaoSecretStore.IntegrationPathFor("dev", request.OrganizationId, request.IntegrationId, request.CredentialGeneration!)
                : OpenBaoSecretStore.ProviderPathFor("dev", request.OrganizationId, request.ProviderAccountId!, request.CredentialGeneration!);
            Values.Add(path, request.Value);
            return Task.FromResult(new StoredSecretReference("openbao", path, "1"));
        }

        public Task<string> GetAsync(StoredSecretReference reference, CancellationToken ct) =>
            Task.FromResult(Values[reference.Path]);

        public Task DeleteAsync(StoredSecretReference reference, CancellationToken ct)
        {
            Values.Remove(reference.Path);
            return Task.CompletedTask;
        }
    }
}
