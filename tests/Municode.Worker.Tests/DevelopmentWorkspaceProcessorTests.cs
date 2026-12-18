using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Renci.SshNet.Common;
using Municode.Common.Contracts;
using Municode.Common.Data;
using Municode.Common.Models;
using Municode.Common.Providers;
using Municode.Common.Providers.DigitalOcean;
using Municode.Common.Providers.Hetzner;
using Municode.Common.Services;
using Municode.Worker.DevelopmentWorkspaces;

namespace Municode.Worker.Tests.DevelopmentWorkspaces;

public sealed partial class DevelopmentWorkspaceProcessorTests : IAsyncLifetime
{
    private readonly DbContextOptions<WorkspaceDbContext>? postgresOptions;

    public DevelopmentWorkspaceProcessorTests() { }

    internal DevelopmentWorkspaceProcessorTests(DbContextOptions<WorkspaceDbContext> postgresOptions) =>
        this.postgresOptions = postgresOptions;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly SqliteConnection connection = new("Data Source=:memory:");
    private readonly FrozenClock clock = new();
    private readonly FakeCloud cloud = new();
    private readonly FakeSecrets secrets = new();
    private readonly FakeRuntime runtime = new();
    private readonly FakeTunnels tunnels = new();
    private readonly GitHubHandler github = new();
    private readonly DiagnosticLogger diagnostics = new();
    private readonly List<string> shellAuthorizations = [];
    private long t3SnapshotSequence = 7;
    private object[] t3Threads = [];
    private readonly DevelopmentWorkspaceWorkerOptions workerOptions = new()
    {
        ApiBaseUrl = "https://control.example.test", ManagementAddresses = ["198.51.100.1/32"],
        RelayBindAddress = "127.0.0.1", GatewayDrainSeconds = 75
    };
    private WorkspaceDbContext db = default!;
    private DevelopmentWorkspaceService lifecycle = default!;
    private ServiceProvider services = default!;
    private WebApplication t3 = default!;
    private DevelopmentWorkspaceOptions policy = default!;

    public async Task InitializeAsync()
    {
        await connection.OpenAsync();
        db = Context();
        await db.Database.MigrateAsync();
        db.Organizations.Add(new Organization { Id = "org", Name = "Org", Slug = "org" });
        db.ProviderAccounts.Add(new ProviderAccount { Id = "account", OrganizationId = "org", Name = "Synthetic",
            ProviderType = CloudProvider.Hetzner, CredentialPath = "synthetic", CredentialGeneration = "fixture" });
        db.ProviderPlans.Add(new ProviderPlan { Id = "plan", OrganizationId = "org", ProviderAccountId = "account",
            Name = "Standard", NormalizedName = "standard", Region = "nbg1", Sku = "standard-test" });
        await db.SaveChangesAsync();
        policy = new()
        {
            MaxActiveVms = 5, MaxVmsPerWorkspace = 3, MaxVmsPerOrganization = 5,
            VolumeMonthlyRatePerGb = .1m, PricingUpdatedAt = clock.GetUtcNow().AddMinutes(-1),
            Profiles = new()
            {
                ["standard"] = new() { CpuCount = 4, MemoryGiB = 8, ComputeHourlyRate = .1m,
                    AllowedPlanIds = ["plan"], AllowedRegions = ["nbg1"], AllowedSkus = ["standard-test"] }
            },
            Images = new()
            {
                ["image"] = new() { Enabled = true, RuntimeQualified = true, QualifiedAt = clock.GetUtcNow().AddMinutes(-1),
                    ProviderAccountId = "account", AllowedRegions = ["nbg1"], ProviderImageId = "image-qualified",
                    ManifestSha256 = new('a', 64), T3ConnectForNewWorkspaces = true }
            },
            Repositories = [new() { OrganizationId = "org", Repository = "https://github.com/fixture-owner/project.git",
                AllowedBaseRefs = ["refs/heads/main"], AllowPush = true }]
        };
        lifecycle = new(db, new IdGenerator(), clock, Options.Create(policy),
            Options.Create(new DevelopmentWorkspaceManagementOptions { ManagementAddresses = workerOptions.ManagementAddresses }));
        services = new ServiceCollection()
            .AddSingleton(db).AddSingleton(lifecycle)
            .AddSingleton<ProviderAccountClientFactory>(new FakeFactory(cloud))
            .AddSingleton<ISecretStore>(secrets).AddSingleton<IWorkspaceRuntimeTransport>(runtime)
            .AddSingleton<IWorkspaceTunnelManager>(tunnels).AddSingleton<IIdGenerator, IdGenerator>()
            .AddSingleton<TimeProvider>(clock)
            .AddSingleton<ILogger<DevelopmentWorkspaceProcessor>>(diagnostics)
            .AddSingleton<IOptions<DevelopmentWorkspaceWorkerOptions>>(Options.Create(workerOptions))
            .AddSingleton<IOptions<DevelopmentWorkspaceOptions>>(Options.Create(policy))
            .AddSingleton<IOptions<DevelopmentWorkspaceGatewayOptions>>(Options.Create(new DevelopmentWorkspaceGatewayOptions()))
            .AddSingleton<IOptions<WorkspaceSshOptions>>(Options.Create(new WorkspaceSshOptions
                { PublicKey = "ssh-ed25519 AAAAsynthetic-management-key" }))
            .AddSingleton(new WorkspaceGitAccessService(db, secrets, new(new HttpClient(github), clock), clock, Options.Create(policy)))
            .BuildServiceProvider();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        t3 = builder.Build();
        t3.UseWebSockets();
        t3.MapGet("/.well-known/t3/environment", () => Results.Json(new
            { serverVersion = t3Version, orchestrationProtocolVersion = 2, environmentId = "fixture-environment" }));
        t3.MapGet("/api/auth/session", () => Results.Json(new
            { authenticated = true, expiresAt = clock.GetUtcNow().AddMinutes(30).ToString("O") }));
        t3.MapPost("/api/auth/websocket-ticket", () => Results.Json(new { ticket = "fixture-ticket" }));
        t3.MapGet("/api/orchestration/shell", (HttpContext context) =>
        {
            shellAuthorizations.Add(context.Request.Headers.Authorization.ToString());
            return Results.Json(new { schemaVersion = 1, snapshotSequence = t3SnapshotSequence,
                threads = t3Threads, archivedThreads = Array.Empty<object>() });
        });
        t3.MapGet("/", () => Results.Ok());
        t3.Map("/ws", async context =>
        {
            if (!context.WebSockets.IsWebSocketRequest || context.Request.Query["wsTicket"] != "fixture-ticket")
            { context.Response.StatusCode = 401; return; }
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            tunnels.WebSocketConnections++;
            var message = await socket.ReceiveAsync(new ArraySegment<byte>(new byte[128]), context.RequestAborted);
            if (message.MessageType == WebSocketMessageType.Close)
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", context.RequestAborted);
        });
        await t3.StartAsync();
        var address = t3.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        tunnels.Port = new Uri(address).Port;
    }

    private void UseStockUbuntuImage()
    {
        policy.Images["image"].Source = WorkspaceRecipe.UbuntuSource;
        policy.Images["image"].ProviderImageId = "123";
    }

    private string t3Version = "0.1.9";

    private WorkspaceDbContext Context() => postgresOptions is not null ? new WorkspaceDbContext(postgresOptions) :
        new WorkspaceSqliteDbContext(new DbContextOptionsBuilder<WorkspaceSqliteDbContext>().UseSqlite(connection,
            sqlite => sqlite.MigrationsHistoryTable(MunicodeDatabase.MigrationsHistoryTable)).Options);
    private HetznerOptions? hetznerOptions;
    private DevelopmentWorkspaceProcessor Processor() => hetznerOptions is null
        ? ActivatorUtilities.CreateInstance<DevelopmentWorkspaceProcessor>(services)
        : ActivatorUtilities.CreateInstance<DevelopmentWorkspaceProcessor>(services, lifecycle, Options.Create(hetznerOptions));

    [Fact]
    public async Task BootstrapRefusalPersistsAndLogsOnlySanitizedEvidence()
    {
        var (_, vm, operation) = await Seed("bootstrap");
        vm.ProviderServerId = "server-owned"; vm.IpAddress = "198.51.100.10";
        vm.EnrollmentTokenExpiresAt = clock.GetUtcNow().AddMinutes(30);
        await db.SaveChangesAsync();
        using var response = JsonDocument.Parse("""
            {"ok":false,"reason":"secret-token","diagnostic":{"stage":"supervisor-action","failureType":"blocked",
             "supervisor":{"stage":"request","failureType":"tool_exit","tool":"systemctl",
             "toolAction":"start","exitCode":3,"reasonCode":"checkout_mount_missing","private":"secret-token"}}}
            """);
        runtime.BootstrapResponse = response.RootElement.Clone();

        await Hop("bootstrap");

        var saved = await CurrentOperation(operation.Id);
        var machine = await CurrentVm(vm.Id);
        Assert.Equal("pending", saved.Status);
        Assert.Equal("blocked", machine.Phase);
        Assert.Null(machine.EnrolledAt);
        Assert.Contains("supervisor-action", saved.ProviderEvidenceJson);
        Assert.Contains("tool_exit", saved.ProviderEvidenceJson);
        Assert.Contains("checkout_mount_missing", saved.ProviderEvidenceJson);
        Assert.Contains("supervisor stage request", machine.ErrorMessage);
        Assert.Contains("checkout_mount_missing", machine.ErrorMessage);
        Assert.Contains(diagnostics.Entries, x => x.Message.Contains("supervisor-action") &&
            x.Message.Contains("tool_exit") && x.Message.Contains("checkout_mount_missing"));
        Assert.DoesNotContain("secret-token", saved.ProviderEvidenceJson);
        Assert.DoesNotContain("secret-token", machine.ErrorMessage);
        Assert.DoesNotContain(diagnostics.Entries, x => x.Message.Contains("secret-token"));
        Assert.Equal(0, cloud.Deletes);
        Assert.Equal(0, cloud.Detaches);
    }

    [Fact]
    public async Task AmbiguousBootstrapEnrollmentIsRecoveredWithoutReplayingEnrollment()
    {
        var (_, vm, _) = await Seed("bootstrap");
        vm.ProviderServerId = "server-owned"; vm.IpAddress = "198.51.100.10";
        vm.EnrollmentTokenExpiresAt = clock.GetUtcNow().AddMinutes(30);
        await db.SaveChangesAsync();
        using var response = JsonDocument.Parse("""
            {"ok":false,"diagnostic":{"stage":"enrollment","failureType":"enrollment_ambiguous"}}
            """);
        runtime.BootstrapResponse = response.RootElement.Clone();
        await Hop("bootstrap");
        Assert.Equal(1, runtime.BootstrapCalls);

        var enrolled = await db.DevelopmentWorkspaceVms.SingleAsync(x => x.Id == vm.Id);
        enrolled.EnrolledAt = clock.GetUtcNow();
        await db.SaveChangesAsync();
        await Hop("session");

        Assert.Equal(1, runtime.BootstrapCalls);
        Assert.Contains("status", runtime.Actions);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ConnectPublicationRequiresTrustedAdmissionEvenWithSpoofedHttp200AndCachedReference(bool admitted, bool cached)
    {
        var (workspace, vm, _) = await Seed("session");
        vm.ProviderServerId = "server-owned"; vm.IpAddress = "198.51.100.10";
        runtime.ConnectAdmitted = admitted;
        if (cached)
            db.DevelopmentWorkspaceGatewayRoutes.Add(new()
            {
                Id = "cached-connect", OrganizationId = "org", WorkspaceId = workspace.Id,
                VmId = vm.Id, Generation = vm.Generation, Service = "connect", LoopbackPort = tunnels.Port,
                RegisteredAt = clock.GetUtcNow(), ExpiresAt = clock.GetUtcNow().AddMinutes(30),
                T3CredentialReference = secrets.Add("connect", new string('c', 64))
            });
        await db.SaveChangesAsync();
        using var http = new HttpClient();
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"http://127.0.0.1:{tunnels.Port}/")).StatusCode);

        Assert.True(await Processor().ProcessNextAsync(default));

        var route = await db.DevelopmentWorkspaceGatewayRoutes.AsNoTracking().SingleOrDefaultAsync(x => x.Service == "connect");
        Assert.Equal(1, runtime.ConnectAdmissionChecks);
        Assert.Equal(admitted && !cached ? 1 : 0, runtime.ConnectCredentialReads);
        Assert.Equal(admitted, tunnels.Requests.Contains((774, "connect")));
        if (admitted) Assert.NotNull(route);
        else Assert.True(route is null || route.RevokedAt is not null);
        Assert.Null((await db.DevelopmentWorkspaceGatewayRoutes.AsNoTracking().SingleAsync(x => x.Service == "t3")).RevokedAt);
        Assert.True((await CurrentVm(vm.Id)).GatewayReady);
        Assert.Equal("ready", (await CurrentVm(vm.Id)).Phase);
    }

    [Theory]
    [InlineData("0.1.9", "0.1.9", 2, false, true)]
    [InlineData("0.1.11", "0.1.11", 2, false, true)]
    [InlineData("0.1.11", "0.1.9", 2, false, false)]
    [InlineData("0.1.11", "0.1.11", 3, false, false)]
    [InlineData("0.1.11", "0.1.11", 2, true, false)]
    public async Task T3ReadinessRequiresTheReservedImageVersionAndProtocol(string registeredVersion,
        string reportedVersion, int protocol, bool changedManifest, bool ready)
    {
        var (_, vm, _) = await Seed("session");
        vm.ProviderServerId = "server-owned"; vm.IpAddress = "198.51.100.10";
        await db.SaveChangesAsync();
        var image = policy.Images[vm.ImageId];
        image.T3Version = registeredVersion;
        image.T3EnvironmentProtocol = protocol;
        if (changedManifest) image.ManifestSha256 = new('b', 64);
        t3Version = reportedVersion;

        Assert.True(await Processor().ProcessNextAsync(default));

        Assert.Equal(ready, (await CurrentVm(vm.Id)).GatewayReady);
        Assert.Equal(ready, await db.DevelopmentWorkspaceGatewayRoutes.AnyAsync(
            route => route.VmId == vm.Id && route.Service == "t3" && route.RevokedAt == null));
    }

    [Fact]
    public async Task ConnectCredentialExportRejectionAfterAdmissionDoesNotHideOrdinaryT3()
    {
        var (_, vm, _) = await Seed("session");
        vm.ProviderServerId = "server-owned"; vm.IpAddress = "198.51.100.10";
        runtime.FailConnectExport = true;
        await db.SaveChangesAsync();

        Assert.True(await Processor().ProcessNextAsync(default));

        Assert.Equal(1, runtime.ConnectAdmissionChecks);
        Assert.Equal(1, runtime.ConnectCredentialReads);
        Assert.False(await db.DevelopmentWorkspaceGatewayRoutes.AnyAsync(x => x.Service == "connect"));
        Assert.Null((await db.DevelopmentWorkspaceGatewayRoutes.AsNoTracking().SingleAsync(x => x.Service == "t3")).RevokedAt);
        Assert.True((await CurrentVm(vm.Id)).GatewayReady);
        Assert.Equal("ready", (await CurrentVm(vm.Id)).Phase);
    }

    [Fact]
    public async Task CachedConnectRouteIsRevokedWhenTrustedAdmissionFailsDespiteHttp200()
    {
        var (workspace, vm, operation) = await Seed("session");
        vm.ProviderServerId = "server-owned"; vm.IpAddress = "198.51.100.10";
        await db.SaveChangesAsync();
        Assert.True(await Processor().ProcessNextAsync(default));
        Assert.Equal(1, runtime.ConnectCredentialReads);
        var reference = (await db.DevelopmentWorkspaceGatewayRoutes.AsNoTracking()
            .SingleAsync(x => x.Service == "connect")).T3CredentialReference;
        runtime.ConnectAdmitted = false;
        tunnels.Requests.Clear();

        var refresh = typeof(DevelopmentWorkspaceProcessor).GetMethod("RefreshRuntimeAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)refresh.Invoke(Processor(), [workspace, vm, operation.Id, CancellationToken.None, false, true])!;

        var route = await db.DevelopmentWorkspaceGatewayRoutes.AsNoTracking().SingleAsync(x => x.Service == "connect");
        Assert.NotNull(route.RevokedAt);
        Assert.Equal(reference, route.T3CredentialReference);
        Assert.Equal(2, runtime.ConnectAdmissionChecks);
        Assert.Equal(1, runtime.ConnectCredentialReads);
        Assert.DoesNotContain((774, "connect"), tunnels.Requests);
        Assert.True((await CurrentVm(vm.Id)).GatewayReady);
        Assert.Null((await db.DevelopmentWorkspaceGatewayRoutes.AsNoTracking().SingleAsync(x => x.Service == "t3")).RevokedAt);
    }

    [Theory]
    [InlineData("valid", null)]
    [InlineData("missing", "workspace_reconciliation_required")]
    [InlineData("generation", "workspace_reconciliation_required")]
    [InlineData("operation", "workspace_reconciliation_required")]
    [InlineData("volume", "workspace_reconciliation_required")]
    public async Task LocalCheckoutPrimaryReleasesComputeOnlyWithThisGenerationsFinalCheckpoint(string checkpoint, string? errorCode)
    {
        var (workspace, vm, operation) = await SeedStop("quiesce");
        workspace.StorageLayout = 2;
        await db.SaveChangesAsync();
        runtime.Checkpoint = (target, operationId) => checkpoint == "missing" ? null : FinalCheckpoint(workspace, target,
            checkpoint == "operation" ? "another-operation" : operationId,
            checkpoint == "generation" ? target.Generation - 1 : target.Generation,
            checkpoint == "volume" ? "another-volume" : workspace.ProviderVolumeId!);

        await Hop();

        var current = await CurrentVm(vm.Id);
        Assert.Equal(errorCode, current.ErrorCode);
        Assert.Empty(cloud.DeletedServers);
        Assert.Equal(0, cloud.Detaches);
        if (errorCode is not null)
        {
            Assert.Equal("blocked", current.Phase);
            Assert.True(current.ComputeReserved);
            Assert.Null(current.QuiescenceReceipt);
            return;
        }
        // Compute deletion re-checks the durable receipt, not just the reply that recorded it.
        foreach (var expected in new[] { "detached", "delete-intent", "commit-delete", "delete" })
            await Hop(expected);
        var stored = await db.DevelopmentWorkspaceVms.SingleAsync(x => x.Id == vm.Id);
        stored.QuiescenceReceipt = stored.QuiescenceReceipt!.Replace("\"storageLayout\":2", "\"storageLayout\":1");
        await db.SaveChangesAsync();
        await Hop();
        Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
        Assert.Empty(cloud.DeletedServers);
        Assert.Equal("delete", (await CurrentOperation(operation.Id)).Step);
    }

    [Fact]
    public async Task SlowFinalCheckpointKeepsTheVmAndRetriesTheSameStop()
    {
        var (workspace, vm, operation) = await SeedStop("quiesce");
        workspace.StorageLayout = 2;
        await db.SaveChangesAsync();
        runtime.QuiesceTimeouts = 1;
        runtime.Checkpoint = (target, operationId) =>
            FinalCheckpoint(workspace, target, operationId, target.Generation, workspace.ProviderVolumeId!);

        await Hop("quiesce");
        var waiting = await CurrentVm(vm.Id);
        Assert.Equal("workspace_checkpoint_in_progress", waiting.ErrorCode);
        Assert.Equal("draining", waiting.Phase);
        Assert.True(waiting.ComputeReserved);
        Assert.Equal("pending", (await CurrentOperation(operation.Id)).Status);
        Assert.DoesNotContain("resume", runtime.Actions);

        await Hop("detach");
        Assert.Null((await CurrentVm(vm.Id)).ErrorCode);
        Assert.Contains("\"checkpoint\"", (await CurrentVm(vm.Id)).QuiescenceReceipt);
    }

    private static object FinalCheckpoint(DevelopmentWorkspace workspace, WorkspaceRuntimeTarget target,
        string operationId, long generation, string providerVolumeId) => new
    {
        checkpointId = "c-" + new string('1', 20) + "-" + new string('a', 16), manifestSha256 = new string('b', 64), operationId,
        binding = new { workspaceId = workspace.Id, providerVolumeId, filesystemUuid = workspace.VolumeFilesystemUuid,
            vmId = target.VmId, generation, writerGeneration = generation }
    };

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task BootstrapConfigStopsOnlyToolingAndExplicitlyRegisteredUserWork(bool ephemeral, bool preview)
    {
        var (_, vm, _) = await Seed("bootstrap", ephemeral);
        vm.ProviderServerId = "server-owned"; vm.IpAddress = "198.51.100.10";
        vm.EnrollmentTokenExpiresAt = clock.GetUtcNow().AddMinutes(30);
        if (preview)
            workerOptions.PreviewServices["web"] = new()
                { Port = 8080, SupervisedUnit = "municode-preview-static.service" };
        await db.SaveChangesAsync();

        if (ephemeral)
        {
            await Hop("ssh-ready");
            await Hop("bootstrap");
        }
        await Hop("bootstrap");

        Assert.NotNull(runtime.BootstrapConfiguration);
        var config = runtime.BootstrapConfiguration.Value;
        var stops = config.GetProperty("stopUnits").EnumerateArray().Select(x => x.GetString()).ToArray();
        Assert.Equal(preview
            ? new[] { "municode-t3.service", "municode-preview-static.service" }
            : ["municode-t3.service"], stops);
        Assert.Equal(!ephemeral, config.TryGetProperty("volume", out _));
        if (ephemeral) Assert.False(config.TryGetProperty("storageLayout", out _));
        else Assert.Equal(2, config.GetProperty("storageLayout").GetInt32());
        Assert.Equal(0, cloud.Deletes);
        Assert.Equal(0, cloud.Detaches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavedHeadRecoverySurvivesCheckpointAndRequiresFreshRemoteProofBeforeBootstrap(bool remoteChanged)
    {
        var (vm, operation) = await SeedRecovery("git-recovery-pending");
        vm.BaseCommit = "b89a48cd27b1b7a423c5c9749316017ad3192eeb";
        var recovery = new DevelopmentWorkspaceGitRecoverySource(vm.Repository!, vm.BaseCommit,
            $"refs/heads/workspaces/{vm.Id}/g1", 1, "prior-stop", new('a', 64));
        operation.ProviderEvidenceJson = JsonSerializer.Serialize(new { gitRecovery = recovery }, Json);
        await db.SaveChangesAsync();

        await Hop("bootstrap-secret");

        var checkpoint = await CurrentOperation(operation.Id);
        var retained = JsonSerializer.Deserialize<DevelopmentWorkspaceGitRecoverySource>(
            JsonDocument.Parse(checkpoint.ProviderEvidenceJson!).RootElement.GetProperty("gitRecovery"), Json);
        Assert.Equal(recovery, retained);
        var tracked = await db.DevelopmentWorkspaceOperations.SingleAsync(x => x.Id == operation.Id);
        tracked.Step = "bootstrap";
        vm = await db.DevelopmentWorkspaceVms.SingleAsync(x => x.Id == vm.Id);
        vm.ProviderServerId = "server-owned"; vm.IpAddress = "198.51.100.10";
        vm.EnrollmentTokenExpiresAt = clock.GetUtcNow().AddMinutes(30);
        runtime.RecoverySourceChanged = remoteChanged;
        await db.SaveChangesAsync();

        await Hop("ssh-ready");
        await Hop("bootstrap");
        await Hop("bootstrap");

        Assert.Equal(recovery, Assert.Single(runtime.VerifiedRecoverySources));
        if (remoteChanged)
        {
            Assert.Null(runtime.BootstrapConfiguration);
            Assert.Equal("workspace_git_recovery_source_changed", (await CurrentOperation(operation.Id)).ErrorCode);
        }
        else
            Assert.Equal(recovery.Commit, runtime.BootstrapConfiguration!.Value
                .GetProperty("repositories")[0].GetProperty("baseSha").GetString());
        Assert.Equal("blocked", (await CurrentVm(vm.Id)).Phase);
        Assert.Equal(0, cloud.Deletes);
    }

    [Theory]
    [InlineData("repository")]
    [InlineData("commit")]
    [InlineData("ref")]
    [InlineData("generation")]
    [InlineData("branch")]
    public async Task RetargetedRecoveryEvidenceCannotReachBootstrap(string mismatch)
    {
        var (vm, operation) = await SeedRecovery("bootstrap");
        vm.BaseCommit = new('c', 40);
        if (mismatch == "branch") vm.WorkBranch = "main";
        var recovery = new DevelopmentWorkspaceGitRecoverySource(vm.Repository!, vm.BaseCommit,
            $"refs/heads/workspaces/{vm.Id}/g1", 1, "prior-stop", new('a', 64));
        recovery = mismatch switch
        {
            "repository" => recovery with { Repository = "https://github.com/fixture-owner/another.git" },
            "commit" => recovery with { Commit = new('d', 40) },
            "ref" => recovery with { RemoteRef = "refs/heads/main" },
            "generation" => recovery with { Generation = 0 },
            _ => recovery
        };
        operation.ProviderEvidenceJson = JsonSerializer.Serialize(new { gitRecovery = recovery }, Json);
        await db.SaveChangesAsync();

        await Hop("bootstrap");

        Assert.Empty(runtime.VerifiedRecoverySources);
        Assert.Null(runtime.BootstrapConfiguration);
        Assert.Equal("blocked", (await CurrentVm(vm.Id)).Phase);
        Assert.Equal(0, cloud.Deletes);
    }

    [Fact]
    public async Task StartWaitsWithoutProvisioningUntilManagementAddressesAreConfigured()
    {
        var (_, vm, operation) = await Seed("pending");
        workerOptions.ManagementAddresses = [];

        await Hop("pending");

        var waiting = await CurrentVm(vm.Id);
        Assert.Equal("workspace_management_addresses_missing", waiting.ErrorCode);
        Assert.Contains("DevelopmentWorkspaceWorker:ManagementAddresses", waiting.ErrorMessage);
        Assert.Equal("pending", (await CurrentOperation(operation.Id)).Status);
        Assert.Equal(0, cloud.Creates);
        Assert.Equal(0, cloud.VolumeCreates);
        workerOptions.ManagementAddresses = ["198.51.100.1/32"];
        await Hop("bootstrap-secret");
        Assert.Null((await CurrentVm(vm.Id)).ErrorCode);
    }

    [Fact]
    public async Task RecoveryStartCannotAdvanceWhenItsPinnedSourceEvidenceIsMissing()
    {
        var (vm, operation) = await SeedRecovery("git-recovery-pending");
        await db.SaveChangesAsync();

        await Hop("git-recovery-pending");

        Assert.Equal("blocked", (await CurrentVm(vm.Id)).Phase);
        Assert.Null(runtime.BootstrapConfiguration);
        Assert.Empty(runtime.VerifiedRecoverySources);
        Assert.Equal(0, cloud.Deletes);
        Assert.Equal("pending", (await CurrentOperation(operation.Id)).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReconciliationLogsSafeCauseWithoutExceptionOrProviderBody(bool providerFailure)
    {
        var (_, vm, operation) = await Seed("allocate");
        cloud.BeforeCreate = () => throw (providerFailure
            ? new HttpRequestException("secret-bootstrap-provider-body", null, HttpStatusCode.ServiceUnavailable)
            : new KeyNotFoundException("secret-bootstrap-provider-body"));

        await Hop();

        var entry = Assert.Single(diagnostics.Entries);
        Assert.Null(entry.Exception);
        Assert.DoesNotContain(operation.Id, entry.Message);
        Assert.Contains("allocate", entry.Message);
        Assert.Contains(providerFailure ? nameof(HttpRequestException) : nameof(KeyNotFoundException), entry.Message);
        if (providerFailure) Assert.Contains("503", entry.Message);
        Assert.DoesNotContain("secret-bootstrap-provider-body", entry.Message);
        Assert.Equal("blocked", (await CurrentVm(vm.Id)).Phase);
        Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
        await Hop();
        Assert.Equal(1, cloud.Creates);
    }

    [Fact]
    public async Task ServerReadyActionFailureLogsOnlyAllowlistedProviderDiagnostics()
    {
        var (_, vm, operation) = await Seed("allocate", ephemeral: true);
        await Hop("server-ready");
        cloud.ActionStatuses["created"] = "error";
        cloud.ActionErrorCodes["created"] = "secret-provider-code";
        cloud.ActionFailureTypes["created"] = "secret-lima-type";
        cloud.ActionFailureStages["created"] = "limactl_create";
        cloud.ActionFailureExitCodes["created"] = 1;
        cloud.ActionFailureCategories["created"] = "host_permission_denied";

        await Hop();

        var entry = Assert.Single(diagnostics.Entries);
        Assert.Null(entry.Exception);
        Assert.Contains("failure site provider_action_failed", entry.Message);
        Assert.Contains("provider action status error", entry.Message);
        Assert.Contains("provider action error code other", entry.Message);
        Assert.Contains("provider failure type other", entry.Message);
        Assert.Contains("provider failure stage limactl_create", entry.Message);
        Assert.Contains("provider failure exit code 1", entry.Message);
        Assert.Contains("provider failure category host_permission_denied", entry.Message);
        Assert.DoesNotContain(operation.Id, entry.Message);
        Assert.DoesNotContain(vm.Id, entry.Message);
        Assert.DoesNotContain("server-owned", entry.Message);
        Assert.DoesNotContain("secret-provider-code", entry.Message);
        Assert.DoesNotContain("secret-lima-type", entry.Message);
        Assert.DoesNotContain("synthetic-enrollment-token", entry.Message);
        Assert.Equal("blocked", (await CurrentVm(vm.Id)).Phase);
        Assert.Equal("workspace_reconciliation_required", (await CurrentOperation(operation.Id)).ErrorCode);
        Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
    }

    [Theory]
    [InlineData("absent", "server_absent")]
    [InlineData("ownership", "server_ownership_mismatch")]
    [InlineData("placement", "server_placement_mismatch")]
    public async Task ServerReadyInvariantDiagnosticsDistinguishSafeFailureSites(string change, string expectedSite)
    {
        var (_, vm, operation) = await Seed("allocate", ephemeral: true);
        await Hop("server-ready");
        var serverId = (await CurrentVm(vm.Id)).ProviderServerId!;
        switch (change)
        {
            case "absent":
                cloud.Servers.Remove(serverId);
                break;
            case "ownership":
                cloud.Servers[serverId] = cloud.Servers[serverId] with
                { Labels = new Dictionary<string, string>() };
                break;
            case "placement":
                cloud.Servers[serverId] = cloud.Servers[serverId] with
                { Sku = "different-placement" };
                break;
        }

        await Hop();

        var entry = Assert.Single(diagnostics.Entries);
        Assert.Contains("failure site " + expectedSite, entry.Message);
        Assert.DoesNotContain(operation.Id, entry.Message);
        Assert.DoesNotContain(vm.Id, entry.Message);
        Assert.DoesNotContain("server-owned", entry.Message);
        Assert.DoesNotContain("synthetic-enrollment-token", entry.Message);
        Assert.Equal("workspace_reconciliation_required", (await CurrentOperation(operation.Id)).ErrorCode);
    }

    [Fact]
    public async Task DigitalOceanCreateRejectionPreservesSafeDetailWithoutChangingReconciliation()
    {
        var (workspace, vm, operation) = await Seed("allocate");
        workspace.VolumeAttachedVmId = null; workspace.VolumeStatus = "retained";
        cloud.Volume = cloud.Volume! with { ServerId = null };
        cloud.AllowProvisioning = true;
        cloud.Firewalls["firewall-owned"] = new("firewall-owned", "synthetic", 0, cloud.NextLabels);
        await db.SaveChangesAsync();
        using var handler = new DigitalOceanDeniedCreateHandler(cloud.NextLabels);
        using var http = new HttpClient(handler);
        var provider = new DigitalOceanClient(http, new DigitalOceanOptions
            { ApiToken = "provider-secret", BaseUrl = "https://api.digitalocean.com/v2/" });
        cloud.BeforeCreate = async () => await provider.CreateWorkspaceServerAsync(
            new("ws-synthetic", "standard-test", "nbg1", "501", "enrollment-secret",
                "0d1f1c86-3e1b-4b66-9a33-7e1f6b2c0a11", cloud.NextLabels), default);

        await Hop();
        var denied = await CurrentOperation(operation.Id);
        var reason = DigitalOceanWorkspaceApiException.Describe(422, DigitalOceanWorkspaceApiException.InvalidImage)!;
        Assert.Equal("pending", denied.Status);
        Assert.Equal("workspace_reconciliation_required", denied.ErrorCode);
        Assert.Contains(reason, denied.ErrorMessage);
        Assert.Contains(reason, (await CurrentVm(vm.Id)).ErrorMessage);
        Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
        Assert.Equal(1, cloud.Creates);
        Assert.Equal(1, handler.Creates);
        Assert.Null((await CurrentVm(vm.Id)).ProviderServerId);
        using (var evidence = JsonDocument.Parse(denied.ProviderEvidenceJson!))
        {
            Assert.True(evidence.RootElement.GetProperty("allocationAttempted").GetBoolean());
            Assert.Empty(evidence.RootElement.GetProperty("actions").EnumerateArray());
        }

        await Hop();
        Assert.Equal("pending", (await CurrentOperation(operation.Id)).Status);
        Assert.Contains(reason, (await CurrentOperation(operation.Id)).ErrorMessage);
        Assert.Equal(1, cloud.Creates);
        Assert.Equal(1, handler.Creates);
        cloud.Servers["server-owned"] = cloud.Server(cloud.NextLabels);
        await lifecycle.RequestStartReconciliationAsync(workspace.Id, "org", vm.Id, vm.Generation, default);
        await Hop();
        Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
        Assert.Equal("failed", (await CurrentOperation(operation.Id)).Status);
        Assert.Contains(reason, (await CurrentOperation(operation.Id)).ErrorMessage);
        Assert.Equal(0, cloud.Deletes);
        Assert.Empty(cloud.DeletedFirewalls);

        cloud.Servers.Clear();
        await lifecycle.RequestStartReconciliationAsync(workspace.Id, "org", vm.Id, vm.Generation, default);
        await Hop();
        Assert.Equal("reconciled-absent", (await CurrentOperation(operation.Id)).Step);
        Assert.False((await CurrentVm(vm.Id)).ComputeReserved);
        Assert.Single(cloud.DeletedFirewalls);
        Assert.Equal(1, handler.Creates);
        var outputs = diagnostics.Entries.Select(x => x.Message)
            .Concat([denied.ErrorMessage!, denied.ProviderEvidenceJson!]);
        Assert.All(outputs, output =>
        {
            Assert.DoesNotContain("provider-secret", output);
            Assert.DoesNotContain("enrollment-secret", output);
            Assert.DoesNotContain("arbitrary-user-data", output);
        });
        Assert.All(diagnostics.Entries, entry => Assert.Null(entry.Exception));
    }

    private sealed class DigitalOceanDeniedCreateHandler(IReadOnlyDictionary<string, string> labels) : HttpMessageHandler
    {
        public int Creates { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
            {
                var digest = WorkspaceOwnership.Digest(labels);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { firewall = new
                    {
                        id = "0d1f1c86-3e1b-4b66-9a33-7e1f6b2c0a11",
                        name = "muw-" + digest, tags = new[] { "muw-fw-" + digest[..32] }, droplet_ids = Array.Empty<int>()
                    } })
                });
            }
            Creates++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
            {
                Content = new StringContent("""{"id":"unprocessable_entity","message":"You specified an invalid image for Droplet creation.","detail":"provider-secret enrollment-secret arbitrary-user-data"}""")
            });
        }
    }

    [Fact]
    public async Task HetznerDeniedCreatePreservesReasonAndRequiresExplicitVerifiedReconciliation()
    {
        var (workspace, vm, operation) = await Seed("allocate");
        workspace.VolumeAttachedVmId = null; workspace.VolumeStatus = "retained";
        cloud.Volume = cloud.Volume! with { ServerId = null };
        cloud.AllowProvisioning = true;
        cloud.Firewalls["firewall-owned"] = new("firewall-owned", "synthetic", 0, cloud.NextLabels);
        await db.SaveChangesAsync();
        using var http = new HttpClient(new DeniedCreateHandler());
        var provider = new HetznerClient(http, new HetznerOptions
            { ApiToken = "provider-secret", BaseUrl = "https://api.hetzner.cloud/v1/" });
        cloud.BeforeCreate = async () => await provider.CreateWorkspaceServerAsync(
            new("ws-synthetic", "standard-test", "nbg1", "501", "enrollment-secret", "601", cloud.NextLabels), default);

        await Hop();
        var denied = await CurrentOperation(operation.Id);
        var reason = HetznerWorkspaceCreateDeniedException.Describe(HetznerWorkspaceCreateDeniedException.ResourceLimit)!;
        Assert.Equal("failed", denied.Status);
        Assert.Contains(reason, denied.ErrorMessage);
        Assert.Contains(reason, (await CurrentVm(vm.Id)).ErrorMessage);
        Assert.DoesNotContain("enrollment-secret", denied.ErrorMessage);
        Assert.DoesNotContain("provider-secret", denied.ProviderEvidenceJson);
        Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
        Assert.Equal(1, cloud.Creates);
        Assert.False(await Processor().ProcessNextAsync(default));

        // Simulate a previously queued retry reaching the uncertain-allocation guard.
        db.ChangeTracker.Clear();
        var queued = await db.DevelopmentWorkspaceOperations.SingleAsync(x => x.Id == operation.Id);
        queued.Status = "pending";
        await db.SaveChangesAsync();
        await Hop();
        Assert.Equal(1, cloud.Creates);
        Assert.Equal("failed", (await CurrentOperation(operation.Id)).Status);
        Assert.Contains(reason, (await CurrentOperation(operation.Id)).ErrorMessage);

        cloud.Servers["server-owned"] = cloud.Server(cloud.NextLabels);
        await lifecycle.RequestStartReconciliationAsync(workspace.Id, "org", vm.Id, vm.Generation, default);
        await lifecycle.RequestStartReconciliationAsync(workspace.Id, "org", vm.Id, vm.Generation, default);
        await Hop();
        Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
        Assert.Contains(reason, (await CurrentOperation(operation.Id)).ErrorMessage);
        Assert.Equal(0, cloud.Deletes);
        Assert.Empty(cloud.DeletedFirewalls);

        cloud.Servers.Clear();
        await lifecycle.RequestStartReconciliationAsync(workspace.Id, "org", vm.Id, vm.Generation, default);
        await Hop();
        await lifecycle.RequestStartReconciliationAsync(workspace.Id, "org", vm.Id, vm.Generation, default);
        Assert.Equal("reconciled-absent", (await CurrentOperation(operation.Id)).Step);
        Assert.False((await CurrentVm(vm.Id)).ComputeReserved);
        Assert.Equal(1, cloud.Creates);
        Assert.Single(cloud.DeletedFirewalls);
        Assert.DoesNotContain(diagnostics.Entries, x => x.Message.Contains("provider-secret") || x.Message.Contains("enrollment-secret"));
    }

    private sealed class DeniedCreateHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("""{"error":{"code":"resource_limit_exceeded","message":"enrollment-secret","details":{"token":"provider-secret"}}}""")
            });
    }

    [Fact]
    public async Task LostAllocationResponsePersistsIntentAndReconcilesExactLabelsWithoutSecondCreate()
    {
        var (workspace, vm, operation) = await Seed("allocate");
        cloud.LoseCreateResponse = true;
        cloud.BeforeCreate = async () =>
        {
            await using var verify = Context();
            var durable = await verify.DevelopmentWorkspaceOperations.AsNoTracking().SingleAsync(x => x.Id == operation.Id);
            Assert.True(JsonDocument.Parse(durable.ProviderEvidenceJson!).RootElement.GetProperty("allocationAttempted").GetBoolean());
            Assert.Equal("allocate", durable.Step);
            Assert.NotNull(durable.LeaseToken);
        };
        await Hop();
        Assert.Equal(1, cloud.Creates);
        Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
        Assert.Null((await CurrentVm(vm.Id)).ProviderServerId);
        Assert.Equal("pending", (await CurrentOperation(operation.Id)).Status);
        await Hop("server-ready");
        var recovered = await CurrentVm(vm.Id);
        Assert.Equal("server-owned", recovered.ProviderServerId);
        Assert.Equal(1, cloud.Creates);
        Assert.Equal(2, cloud.DiscoveryLabels.Count);
        foreach (var labels in cloud.DiscoveryLabels)
        {
            Assert.Equal(workspace.OrganizationId, labels["organization"]);
            Assert.Equal(workspace.Id, labels["workspace"]);
            Assert.Equal(vm.Id, labels["vm"]);
            Assert.Equal("1", labels["generation"]);
            Assert.Equal(operation.Id, labels["operation"]);
            Assert.Equal("primary", labels["kind"]);
        }
        Assert.Equal(cloud.DiscoveryLabels[0].OrderBy(x => x.Key), cloud.DiscoveryLabels[1].OrderBy(x => x.Key));
    }

    [Fact]
    public async Task AmbiguousAllocationNeverAdoptsAnotherWorkspaceOrIssuesSecondCreate()
    {
        var (_, vm, operation) = await Seed("allocate");
        cloud.LoseCreateResponse = true;
        await Hop();
        var created = cloud.Servers["server-owned"];
        cloud.Servers["server-owned"] = created with { Labels = new Dictionary<string, string>(created.Labels) { ["workspace"] = "foreign" } };
        await Hop();
        Assert.Equal(1, cloud.Creates);
        Assert.Null((await CurrentVm(vm.Id)).ProviderServerId);
        Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
        Assert.Equal("allocate", (await CurrentOperation(operation.Id)).Step);
        Assert.Equal("blocked", (await CurrentVm(vm.Id)).Phase);
        Assert.Equal(0, cloud.Deletes);
    }

    [Fact]
    public async Task FailedStartWithoutAllocationCanBeReconciledRepeatedlyAndReleasesQuota()
    {
        var (workspace, vm, operation) = await Seed("firewall");
        vm.Phase = "blocked"; vm.ErrorCode = "workspace_reconciliation_required";
        vm.ProviderFirewallId = null;
        operation.ErrorCode = "workspace_reconciliation_required";
        operation.ProviderEvidenceJson = """{"allocationAttempted":false}""";
        workspace.VolumeAttachedVmId = null; workspace.VolumeStatus = "retained";
        cloud.Volume = cloud.Volume! with { ServerId = null };
        await db.SaveChangesAsync();

        await lifecycle.RequestStartReconciliationAsync(workspace.Id, "org", vm.Id, vm.Generation, default);
        await lifecycle.RequestStartReconciliationAsync(workspace.Id, "org", vm.Id, vm.Generation, default);
        await Hop();

        var reconciled = await CurrentVm(vm.Id);
        var terminal = await CurrentOperation(operation.Id);
        Assert.False(reconciled.ComputeReserved);
        Assert.Equal("stopped", reconciled.Phase);
        Assert.Equal("reconciled-absent", terminal.Step);
        Assert.Equal("failed", terminal.Status);
        Assert.Empty(cloud.DiscoveryLabels);
        Assert.Equal(0, cloud.VolumeApiCalls);

        await lifecycle.RequestStartReconciliationAsync(workspace.Id, "org", vm.Id, vm.Generation, default);
        Assert.Equal("reconciled-absent", (await CurrentOperation(operation.Id)).Step);
        Assert.False((await CurrentVm(vm.Id)).ComputeReserved);

        var retried = await lifecycle.StartVmAsync(workspace.Id, "org", vm.Id, vm.Generation, default);
        Assert.Equal(vm.Generation + 1, retried.Vms.Single(x => x.Id == vm.Id).Generation);
        Assert.True(retried.Vms.Single(x => x.Id == vm.Id).ComputeReserved);
    }

    [Fact]
    public async Task ReconciliationCleansFirewallWhoseCreateResponseWasLostBeforeItsIdWasRecorded()
    {
        var (workspace, vm, operation) = await Seed("firewall");
        vm.ProviderFirewallId = null;
        workspace.VolumeAttachedVmId = null; workspace.VolumeStatus = "retained";
        cloud.Volume = cloud.Volume! with { ServerId = null };
        cloud.AllowProvisioning = true;
        cloud.BeforeFirewallCreate = () => throw new IOException("Synthetic response lost AFTER firewall creation.");
        await db.SaveChangesAsync();

        await Hop();

        Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
        Assert.Null((await CurrentVm(vm.Id)).ProviderFirewallId);
        Assert.True((await CurrentOperation(operation.Id)).ProviderEvidenceJson is { } evidence
            && JsonDocument.Parse(evidence).RootElement.GetProperty("firewallAttempted").GetBoolean());
        Assert.Single(cloud.Firewalls);

        await lifecycle.RequestStartReconciliationAsync(workspace.Id, "org", vm.Id, vm.Generation, default);
        await Hop();

        Assert.Empty(cloud.Firewalls);
        Assert.Equal("firewall-owned", Assert.Single(cloud.DeletedFirewalls));
        Assert.False((await CurrentVm(vm.Id)).ComputeReserved);
        Assert.Equal("reconciled-absent", (await CurrentOperation(operation.Id)).Step);
    }

    [Fact]
    public async Task FailedStartAfterAllocationAttemptReconcilesOnlyAfterExactProviderAbsence()
    {
        var (workspace, vm, operation) = await Seed("allocate");
        vm.Phase = "blocked"; vm.ErrorCode = "workspace_reconciliation_required";
        vm.ProviderFirewallId = null;
        operation.ErrorCode = "workspace_reconciliation_required";
        operation.ProviderEvidenceJson = """{"allocationAttempted":true}""";
        workspace.VolumeAttachedVmId = null; workspace.VolumeStatus = "retained";
        cloud.Volume = cloud.Volume! with { ServerId = null };
        await db.SaveChangesAsync();

        await lifecycle.RequestStartReconciliationAsync(workspace.Id, "org", vm.Id, vm.Generation, default);
        await Hop();

        Assert.Single(cloud.DiscoveryLabels);
        Assert.False((await CurrentVm(vm.Id)).ComputeReserved);
        Assert.Equal("reconciled-absent", (await CurrentOperation(operation.Id)).Step);
    }

    [Fact]
    public async Task FailedStartReconciliationFailsClosedForMismatchedOrAmbiguousProviderOwnership()
    {
        var (workspace, vm, operation) = await Seed("server-ready");
        vm.ProviderServerId = "server-owned"; vm.Phase = "blocked";
        vm.ErrorCode = "workspace_reconciliation_required";
        operation.ErrorCode = "workspace_reconciliation_required";
        operation.ProviderEvidenceJson = """{"allocationAttempted":true}""";
        cloud.Servers["server-owned"] = cloud.Server(cloud.NextLabels) with
        { Labels = new Dictionary<string, string>(cloud.NextLabels) { ["workspace"] = "foreign" } };
        workspace.VolumeAttachedVmId = null; workspace.VolumeStatus = "retained";
        cloud.Volume = cloud.Volume! with { ServerId = null };
        await db.SaveChangesAsync();

        await lifecycle.RequestStartReconciliationAsync(workspace.Id, "org", vm.Id, vm.Generation, default);
        await Hop();

        Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
        Assert.Equal("blocked", (await CurrentVm(vm.Id)).Phase);
        Assert.Equal("failed", (await CurrentOperation(operation.Id)).Status);

        var (ambiguousWorkspace, ambiguousVm, ambiguousOperation) = await Seed("allocate");
        ambiguousVm.Phase = "blocked"; ambiguousVm.ErrorCode = "workspace_reconciliation_required";
        ambiguousOperation.ErrorCode = "workspace_reconciliation_required";
        ambiguousOperation.ProviderEvidenceJson = """{"allocationAttempted":true}""";
        ambiguousWorkspace.VolumeAttachedVmId = null; ambiguousWorkspace.VolumeStatus = "retained";
        cloud.Volume = cloud.Volume! with { ServerId = null };
        var first = cloud.Server(cloud.NextLabels) with { Id = "server-first" };
        var second = cloud.Server(cloud.NextLabels) with { Id = "server-second" };
        cloud.Servers[first.Id] = first; cloud.Servers[second.Id] = second;
        await db.SaveChangesAsync();

        await lifecycle.RequestStartReconciliationAsync(ambiguousWorkspace.Id, "org", ambiguousVm.Id,
            ambiguousVm.Generation, default);
        await Hop();

        Assert.True((await CurrentVm(ambiguousVm.Id)).ComputeReserved);
        Assert.Equal("failed", (await CurrentOperation(ambiguousOperation.Id)).Status);
        Assert.Equal(2, cloud.Servers.Values.Count(server =>
            WorkspaceOwnership.Matches(server.Labels, ComputeLabels(ambiguousWorkspace, ambiguousVm))));
    }

    [Fact]
    public async Task FailedStartReconciliationDoesNotReleaseQuotaWhileProviderActionIsPending()
    {
        var (workspace, vm, operation) = await Seed("allocate");
        vm.Phase = "blocked"; vm.ErrorCode = "workspace_reconciliation_required";
        operation.ErrorCode = "workspace_reconciliation_required";
        operation.ProviderEvidenceJson = """{"allocationAttempted":true,"actions":[{"resource":"servers","id":"creating","status":"running"}]}""";
        cloud.ActionStatuses["creating"] = "running";
        workspace.VolumeAttachedVmId = null; workspace.VolumeStatus = "retained";
        cloud.Volume = cloud.Volume! with { ServerId = null };
        await db.SaveChangesAsync();

        await lifecycle.RequestStartReconciliationAsync(workspace.Id, "org", vm.Id, vm.Generation, default);
        await Hop();

        Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
        Assert.Equal("failed", (await CurrentOperation(operation.Id)).Status);
        Assert.Empty(cloud.DiscoveryLabels);
    }

    [Fact]
    public async Task FailedStartReconciliationRejectsStaleGenerationAndLiveLease()
    {
        var (workspace, vm, operation) = await Seed("allocate");
        vm.Phase = "blocked"; vm.ErrorCode = "workspace_reconciliation_required";
        operation.ErrorCode = "workspace_reconciliation_required";
        operation.Status = "running"; operation.LeaseOwner = "worker";
        operation.LeaseToken = "live-lease"; operation.LeaseExpiresAt = clock.GetUtcNow().AddMinutes(1);
        await db.SaveChangesAsync();

        var stale = await Assert.ThrowsAsync<DevelopmentWorkspaceException>(() =>
            lifecycle.RequestStartReconciliationAsync(workspace.Id, "org", vm.Id, vm.Generation + 1, default));
        Assert.Equal("workspace_operation_stale", stale.Code);
        var leased = await Assert.ThrowsAsync<DevelopmentWorkspaceException>(() =>
            lifecycle.RequestStartReconciliationAsync(workspace.Id, "org", vm.Id, vm.Generation, default));
        Assert.Equal("workspace_operation_stale", leased.Code);
        Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
    }

    [Theory]
    [InlineData(true, "IdleCandidate")]
    [InlineData(false, "Busy")]
    [InlineData(false, null)]
    public async Task ActualRuntimeTasksOrUnknownWorkInventoryKeepRecoveryRouteAndCompute(bool taskRunning, string? inventory)
    {
        var (_, vm, _) = await SeedStop("pending");
        runtime.TaskRunning = taskRunning; runtime.Inventory = inventory;
        await Hop("wait-for-tasks");
        var current = await CurrentVm(vm.Id);
        Assert.True(current.GatewayReady);
        Assert.True(current.ComputeReserved);
        Assert.Equal("draining", current.Phase);
        Assert.Null((await db.DevelopmentWorkspaceGatewayRoutes.AsNoTracking().SingleAsync()).RevokedAt);
        Assert.Null((await db.DevelopmentWorkspaceGatewaySessions.AsNoTracking().SingleAsync()).RevokedAt);
        Assert.True(tunnels.WebSocketConnections > 0);
        Assert.Equal(0, cloud.Deletes);
        Assert.Equal(0, cloud.Detaches);
        Assert.DoesNotContain("quiesce", runtime.Actions);
    }

    [Fact]
    public async Task DirtyEphemeralGitStateKeepsGenerationRecoverableWithoutAnyVolumeOperation()
    {
        var (_, vm, _) = await SeedStop("pending", ephemeral: true);
        runtime.GitClean = false;
        await Hop("wait-for-save");
        var current = await CurrentVm(vm.Id);
        Assert.Equal("awaiting_git_save", current.Phase);
        Assert.Equal("workspace_git_save_required", current.ErrorCode);
        Assert.True(current.GatewayReady);
        Assert.True(current.ComputeReserved);
        Assert.Null(current.QuiescedGeneration);
        Assert.Null((await db.DevelopmentWorkspaceGatewayRoutes.AsNoTracking().SingleAsync()).RevokedAt);
        Assert.Null((await db.DevelopmentWorkspaceGatewaySessions.AsNoTracking().SingleAsync()).RevokedAt);
        Assert.Contains("git-check", runtime.Actions);
        Assert.DoesNotContain("git-save", runtime.Actions);
        Assert.Equal(0, cloud.Deletes);
        Assert.Equal(0, cloud.Detaches);
        Assert.Equal(0, cloud.VolumeCreates);
        Assert.Equal(0, cloud.Attaches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MonitorAppliesLiveWorkspaceTimeoutAndResumesAfterCountdownCancellation(bool ephemeral)
    {
        var (workspace, vm, start) = await Seed("ready", ephemeral);
        vm.Phase = "ready"; vm.ProviderServerId = "server-owned"; vm.IpAddress = "198.51.100.10";
        vm.LastActivityAt = clock.GetUtcNow().AddMinutes(-60);
        start.Status = "completed";
        await db.SaveChangesAsync();

        await Processor().MonitorVmAsync(await CurrentVm(vm.Id), default);
        Assert.Null((await CurrentVm(vm.Id)).ShutdownDeadline);
        await lifecycle.UpdateIdleTimeoutAsync(workspace.Id, "org", 60, default);
        await Processor().MonitorVmAsync(await CurrentVm(vm.Id), default);
        var deadline = clock.GetUtcNow().AddSeconds(workerOptions.IdleShutdownDelaySeconds);
        Assert.Equal(deadline, (await CurrentVm(vm.Id)).ShutdownDeadline);

        await lifecycle.UpdateIdleTimeoutAsync(workspace.Id, "org", 90, default);
        Assert.Null((await CurrentVm(vm.Id)).ShutdownDeadline);
        clock.Advance(TimeSpan.FromMinutes(30));
        await Processor().MonitorVmAsync(await CurrentVm(vm.Id), default);
        var current = await CurrentVm(vm.Id);
        Assert.Equal(clock.GetUtcNow(), current.LastHeartbeatAt);
        Assert.Equal(clock.GetUtcNow().AddSeconds(workerOptions.IdleShutdownDelaySeconds), current.ShutdownDeadline);
        Assert.NotNull(current.AllocationOperationId);
        Assert.Equal("running", current.DesiredState);
        Assert.Equal(0, cloud.Deletes);
        Assert.Equal(0, cloud.Detaches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MonitorNeverSchedulesIdleStopWhileKeepRunning(bool ephemeral)
    {
        var (workspace, vm, start) = await Seed("ready", ephemeral);
        vm.Phase = "ready"; vm.ProviderServerId = "server-owned"; vm.IpAddress = "198.51.100.10";
        vm.LastActivityAt = clock.GetUtcNow().AddDays(-6);
        start.Status = "completed";
        await db.SaveChangesAsync();
        await lifecycle.UpdateIdleTimeoutAsync(workspace.Id, "org", 1, keepRunning: true, default);

        await Processor().MonitorVmAsync(await CurrentVm(vm.Id), default);
        var current = await CurrentVm(vm.Id);
        Assert.Equal(clock.GetUtcNow(), current.LastHeartbeatAt);
        Assert.Null(current.ShutdownDeadline);
        Assert.Equal("running", current.DesiredState);

        await lifecycle.UpdateIdleTimeoutAsync(workspace.Id, "org", 1, default);
        await Processor().MonitorVmAsync(await CurrentVm(vm.Id), default);
        Assert.NotNull((await CurrentVm(vm.Id)).ShutdownDeadline);
    }

    [Fact]
    public async Task MonitorBlocksAndRecoversSamePrimaryGenerationWhenRetainedStorageIsUnavailable()
    {
        var (workspace, vm, _) = await Seed("session");
        vm.ProviderServerId = "server-owned"; vm.IpAddress = "198.51.100.10";
        await db.SaveChangesAsync();
        Assert.True(await Processor().ProcessNextAsync(default));
        var ready = await CurrentVm(vm.Id);
        Assert.True(ready.GatewayReady);

        clock.Advance(TimeSpan.FromSeconds(30));
        runtime.Phase = "StorageUnavailable";
        runtime.Actions.Clear();
        await Processor().MonitorVmAsync(await CurrentVm(vm.Id), default);

        var unavailable = await CurrentVm(vm.Id);
        Assert.Equal("ready", unavailable.Phase); // Still eligible for monitoring.
        Assert.False(unavailable.GatewayReady);
        Assert.Equal(ready.LastHeartbeatAt, unavailable.LastHeartbeatAt);
        Assert.Null(unavailable.ShutdownDeadline);
        Assert.Equal(new[] { "status" }, runtime.Actions);
        var blocked = lifecycle.ToResponse((await lifecycle.GetAsync(workspace.Id, "org", default))!);
        Assert.Equal("blocked", blocked.Phase);
        Assert.Equal("unavailable", blocked.VolumeStatus);
        Assert.Equal("workspace_storage_unavailable", blocked.ErrorCode);
        Assert.Equal("blocked", Assert.Single(blocked.Vms!).Phase);

        runtime.Phase = "Ready";
        await Processor().MonitorVmAsync(await CurrentVm(vm.Id), default);

        var recovered = await CurrentVm(vm.Id);
        Assert.Equal(ready.Generation, recovered.Generation);
        Assert.True(recovered.GatewayReady);
        Assert.Equal(clock.GetUtcNow(), recovered.LastHeartbeatAt);
        var response = lifecycle.ToResponse((await lifecycle.GetAsync(workspace.Id, "org", default))!);
        Assert.Equal("ready", response.Phase);
        Assert.Equal("mounted", response.VolumeStatus);
        Assert.Null(response.ErrorCode);
        Assert.Null((await db.DevelopmentWorkspaceGatewayRoutes.AsNoTracking().SingleAsync(x => x.Service == "t3")).RevokedAt);
        Assert.Equal(0, cloud.Detaches);
        Assert.Equal(0, cloud.Deletes);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task StopRetryRefreshesPrivateRuntimeWithoutRevivingExistingGatewayFence(bool ephemeral, bool busy)
    {
        var (_, vm, operation) = await SeedStop("wait-for-tasks", ephemeral);
        if (ephemeral) await EnableGitHubCredentials(vm);
        var tracked = await db.DevelopmentWorkspaceVms.SingleAsync(x => x.Id == vm.Id);
        tracked.Phase = "blocked"; tracked.GatewayReady = false;
        tracked.RuntimeTokenExpiresAt = clock.GetUtcNow().AddSeconds(-1);
        if (ephemeral)
        {
            tracked.DiscardGeneration = vm.Generation; tracked.DiscardOperationId = operation.Id;
            tracked.DiscardRequestedAt = clock.GetUtcNow(); tracked.DiscardRequestedBy = "actor";
        }
        operation = await db.DevelopmentWorkspaceOperations.SingleAsync(x => x.Id == operation.Id);
        operation.ProviderEvidenceJson = "{}";
        var revokedAt = clock.GetUtcNow().AddMinutes(-2);
        var route = await db.DevelopmentWorkspaceGatewayRoutes.SingleAsync();
        route.RevokedAt = revokedAt;
        var fencedCredentialReference = route.T3CredentialReference;
        var fencedRouteExpiry = route.ExpiresAt;
        var session = await db.DevelopmentWorkspaceGatewaySessions.SingleAsync();
        session.RevokedAt = revokedAt;
        workerOptions.PreviewServices["web"] = new() { Port = 8080 };
        db.DevelopmentWorkspaceGatewayRoutes.Add(new()
        {
            Id = "preview-route", OrganizationId = "org", WorkspaceId = vm.WorkspaceId,
            VmId = vm.Id, Generation = vm.Generation, Service = "web", LoopbackPort = 8080,
            RegisteredAt = revokedAt, ExpiresAt = clock.GetUtcNow().AddMinutes(30), RevokedAt = revokedAt
        });
        await db.SaveChangesAsync();
        runtime.IssuedSessionToken = new string('p', 48);
        runtime.TaskRunning = busy;
        runtime.WorkBranch = vm.WorkBranch ?? "";

        async Task AssertGatewayRemainsFenced()
        {
            Assert.False((await CurrentVm(vm.Id)).GatewayReady);
            var routes = await db.DevelopmentWorkspaceGatewayRoutes.AsNoTracking().ToListAsync();
            Assert.Equal(2, routes.Count);
            Assert.All(routes, current => Assert.Equal(revokedAt, current.RevokedAt));
            var fencedRoute = routes.Single(current => current.Service == "t3");
            Assert.Equal(fencedCredentialReference, fencedRoute.T3CredentialReference);
            Assert.Equal(fencedRouteExpiry, fencedRoute.ExpiresAt);
            Assert.Equal(revokedAt, (await db.DevelopmentWorkspaceGatewaySessions.AsNoTracking().SingleAsync()).RevokedAt);
            Assert.DoesNotContain((8080, "web"), tunnels.Requests);
        }

        await Hop(busy ? "wait-for-tasks" : "gateway-drain");
        var refreshed = await CurrentVm(vm.Id);
        Assert.Equal("draining", refreshed.Phase);
        Assert.True(refreshed.RuntimeTokenExpiresAt > clock.GetUtcNow().AddMinutes(10));
        Assert.Equal(1, runtime.SessionsIssued);
        Assert.True(tunnels.WebSocketConnections > 0);
        await AssertGatewayRemainsFenced();
        if (busy)
        {
            Assert.Empty(shellAuthorizations);
            Assert.DoesNotContain("discard", runtime.Actions);
            Assert.Equal(0, cloud.Deletes);
            return;
        }

        Assert.Equal("Bearer " + runtime.IssuedSessionToken, Assert.Single(shellAuthorizations));
        clock.Advance(TimeSpan.FromSeconds(76));
        await Hop("quiesce");
        t3SnapshotSequence = 23;
        await Hop(ephemeral ? "delete-intent" : "detach");
        var quiesced = await CurrentVm(vm.Id);
        Assert.Equal(vm.Generation, quiesced.QuiescedGeneration);
        Assert.Equal(operation.Id, quiesced.QuiescedOperationId);
        Assert.Contains(ephemeral ? "discard" : "quiesce", runtime.Actions);
        Assert.Equal(t3SnapshotSequence, runtime.LastStopArguments!.Value.GetProperty("t3SnapshotSequence").GetInt64());
        Assert.Equal(3, shellAuthorizations.Count);
        Assert.All(shellAuthorizations, authorization => Assert.Equal("Bearer " + runtime.IssuedSessionToken, authorization));
        await AssertGatewayRemainsFenced();
        Assert.Equal(0, cloud.Deletes);
    }

    [Fact]
    public async Task StopHangsUpIdleClosedT3TerminalShellAndContinuesDraining()
    {
        var (_, vm, operation) = await SeedStop("pending");
        runtime.Inventory = "BusyOrUnknown";
        runtime.InventoryReason = "Live T3 terminal shell remains in the guest";
        runtime.ReleaseClearsTerminal = true;

        await Hop("gateway-drain");
        Assert.Null((await CurrentVm(vm.Id)).ErrorCode);
        Assert.Null((await CurrentOperation(operation.Id)).ErrorCode);
        Assert.Contains("release-t3-terminals", runtime.Actions);
        Assert.DoesNotContain("quiesce", runtime.Actions);
    }

    [Fact]
    public async Task MonitorNeverHangsUpT3TerminalShells()
    {
        var (_, vm, start) = await Seed("ready", false);
        vm.Phase = "ready"; vm.ProviderServerId = "server-owned"; vm.IpAddress = "198.51.100.10";
        vm.LastActivityAt = clock.GetUtcNow().AddMinutes(-60);
        start.Status = "completed";
        await db.SaveChangesAsync();
        runtime.Inventory = "BusyOrUnknown";
        runtime.InventoryReason = "Live T3 terminal shell remains in the guest";
        runtime.ReleaseClearsTerminal = true;

        await Processor().MonitorVmAsync(await CurrentVm(vm.Id), default);
        await Processor().MonitorVmAsync(await CurrentVm(vm.Id), default);
        Assert.DoesNotContain("release-t3-terminals", runtime.Actions);
        Assert.Equal("BusyOrUnknown", runtime.Inventory);
    }

    [Fact]
    public async Task StopReportsSuccessiveDrainBlockersAndRetriesWhenTheyClear()
    {
        var (workspace, vm, operation) = await SeedStop("pending");
        Assert.False(await lifecycle.HasUnresolvedTasksAsync(vm, default));
        runtime.Inventory = "BusyOrUnknown";
        runtime.InventoryReason = "Unregistered live coding process; terminal input observation is not qualified";

        async Task AssertHold(string code, string message)
        {
            await Hop("wait-for-tasks");
            var current = await CurrentVm(vm.Id);
            Assert.Equal("draining", current.Phase);
            Assert.Equal(code, current.ErrorCode);
            Assert.Contains(message, current.ErrorMessage);
            var stop = await CurrentOperation(operation.Id);
            Assert.Equal(("pending", code, current.ErrorMessage), (stop.Status, stop.ErrorCode, stop.ErrorMessage));
            Assert.True(current.GatewayReady);
            Assert.Null(current.QuiescenceReceipt);
            Assert.Equal(0, cloud.Detaches);
            Assert.Equal(0, cloud.Deletes);
        }

        await AssertHold("workspace_drain_unregistered_process", "unregistered coding process");
        var denied = await Assert.ThrowsAsync<DevelopmentWorkspaceException>(() =>
            lifecycle.DeleteAsync(workspace.Id, "org", true, "actor", default));
        Assert.Equal("workspace_delete_requires_stop", denied.Code);
        Assert.Empty(shellAuthorizations);

        runtime.InventoryReason = "Live T3 terminal shell remains in the guest";
        await AssertHold("workspace_drain_t3_terminal", "run exit at the shell prompt");
        Assert.DoesNotContain("contact your operator", (await CurrentVm(vm.Id)).ErrorMessage);
        Assert.Contains("release-t3-terminals", runtime.Actions);
        Assert.Empty(shellAuthorizations);

        runtime.InventoryReason = "/private/guest-detail";
        await AssertHold("workspace_drain_guest_inventory", "could not confirm");
        Assert.DoesNotContain("/private/guest-detail", (await CurrentVm(vm.Id)).ErrorMessage);

        runtime.Inventory = "IdleCandidate";
        t3Threads = [new { status = "running", activeRunId = "fixture-run", pendingRuntimeRequest = (object?)null }];
        await AssertHold("workspace_drain_t3_activity", "active or queued run");
        t3Threads = [new { status = "idle", activeRunId = (string?)null, pendingRuntimeRequest = new { id = "fixture-request" } }];
        await AssertHold("workspace_drain_t3_activity", "pending request");

        t3Threads = Enumerable.Range(1, 2).Select(i => (object)new
            { status = "queued", latestRunId = $"queued-{i}", activeRunId = (string?)null, pendingRuntimeRequest = (object?)null }).ToArray();
        await AssertHold("workspace_drain_t3_activity", "active or queued run");
        t3Threads = [new
        {
            status = "completed", activeRunId = (string?)null, pendingRuntimeRequest = (object?)null,
            pendingBackgroundTasks = Enumerable.Range(1, 6).Select(i => new { taskId = $"background-{i}" })
        }];
        await AssertHold("workspace_drain_t3_activity", "pending background work");
        Assert.DoesNotContain("background-1", (await CurrentVm(vm.Id)).ErrorMessage);
        Assert.DoesNotContain("quiesce", runtime.Actions);

        t3Threads = [];
        await Hop("gateway-drain");
        Assert.Null((await CurrentVm(vm.Id)).ErrorCode);
        Assert.Null((await CurrentOperation(operation.Id)).ErrorMessage);

        // A request can also arrive before the final idle check after gateway fencing.
        t3Threads = [new { status = "idle", activeRunId = (string?)null, pendingRuntimeRequest = new { id = "late-request" } }];
        clock.Advance(TimeSpan.FromSeconds(76));
        await Hop("quiesce");
        await AssertHold("workspace_drain_t3_activity", "pending request");
        Assert.DoesNotContain("quiesce", runtime.Actions);
        t3Threads = [];
        await Hop("gateway-drain");
        clock.Advance(TimeSpan.FromSeconds(76));
        foreach (var step in new[] { "quiesce", "detach", "detached", "delete-intent", "commit-delete",
                     "delete", "delete-confirm", "delete", "cleanup", "stopped" })
            await Hop(step);
        Assert.Equal("stopped", (await CurrentVm(vm.Id)).Phase);
        Assert.Empty(cloud.Servers);
        Assert.Equal("ip-owned", Assert.Single(cloud.DeletedIps));
        Assert.Equal("firewall-owned", Assert.Single(cloud.DeletedFirewalls));
        Assert.Equal("volume-retained", cloud.Volume?.Id);

        await lifecycle.DeleteAsync(workspace.Id, "org", true, "actor", default);
        var deletionId = (await CurrentVm(vm.Id)).OperationId!;
        await Hop();
        Assert.Equal("delete-verified-volume", (await CurrentOperation(deletionId)).Step);
        await Hop();
        Assert.Equal("deleted", (await CurrentVm(vm.Id)).Phase);
        Assert.Equal("deleted", (await CurrentWorkspace(workspace.Id)).VolumeStatus);
        Assert.Equal("provider-absence-confirmed", (await CurrentOperation(deletionId)).Step);
        Assert.Equal("volume-retained", Assert.Single(cloud.DeletedVolumes));
        Assert.Null(cloud.Volume);
    }

    [Fact]
    public async Task StopReportsCommittedT3RejectionEvenWhileRetryingAnIdleShell()
    {
        var (_, vm, operation) = await SeedStop("pending");
        runtime.Rejections["quiesce"] = JsonSerializer.SerializeToElement(new
        {
            ok = false, state = "Blocked",
            reason = "T3 has active/pending work or an unknown status in orchestration_v2_projection_nodes",
            diagnostic = new { stage = "t3-snapshot", failureType = "blocked" }
        }, Json);
        runtime.BeforeAction = action =>
        {
            if (action == "quiesce" && runtime.Rejections.ContainsKey(action))
                runtime.Phase = "Frozen";
        };

        await Hop("gateway-drain");
        clock.Advance(TimeSpan.FromSeconds(76));
        await Hop("quiesce");
        await Hop("wait-for-tasks");
        Assert.Contains("resume", runtime.Actions);
        Assert.True((await CurrentVm(vm.Id)).GatewayReady);
        Assert.True(shellAuthorizations.Count > 1);

        async Task AssertCommittedHold()
        {
            var current = await CurrentVm(vm.Id);
            var stop = await CurrentOperation(operation.Id);
            Assert.Equal("draining", current.Phase);
            Assert.Equal("workspace_drain_t3_committed_state", current.ErrorCode);
            Assert.Contains("t3_work_not_idle_nodes", current.ErrorMessage);
            Assert.Contains("t3-snapshot", current.ErrorMessage);
            Assert.Equal((current.ErrorCode, current.ErrorMessage), (stop.ErrorCode, stop.ErrorMessage));
            Assert.Null(current.QuiescenceReceipt);
            Assert.Equal(0, cloud.Detaches);
            Assert.Equal(0, cloud.Deletes);
        }

        await AssertCommittedHold();
        await Hop("gateway-drain");
        await AssertCommittedHold();
        await Hop("gateway-drain");
        await AssertCommittedHold();
        clock.Advance(TimeSpan.FromSeconds(76));
        await Hop("quiesce");
        await AssertCommittedHold();
        runtime.Rejections.Remove("quiesce");
        await Hop("detach");
        Assert.Null((await CurrentVm(vm.Id)).ErrorCode);
        Assert.Null((await CurrentOperation(operation.Id)).ErrorCode);
    }

    [Fact]
    public async Task PublishingRefreshCannotRepublishRevokedGatewayRouteWithoutExplicitRevival()
    {
        var (workspace, vm, operation) = await SeedStop("wait-for-tasks");
        var tracked = await db.DevelopmentWorkspaceVms.SingleAsync(x => x.Id == vm.Id);
        tracked.Phase = "ready"; tracked.DesiredState = "running"; tracked.GatewayReady = false;
        var heartbeat = tracked.LastHeartbeatAt;
        var revokedAt = clock.GetUtcNow().AddMinutes(-2);
        (await db.DevelopmentWorkspaceGatewayRoutes.SingleAsync()).RevokedAt = revokedAt;
        (await db.DevelopmentWorkspaceGatewaySessions.SingleAsync()).RevokedAt = revokedAt;
        await db.SaveChangesAsync();
        clock.Advance(TimeSpan.FromSeconds(1));

        var refresh = typeof(DevelopmentWorkspaceProcessor).GetMethod("RefreshRuntimeAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            (Task)refresh.Invoke(Processor(), [workspace, vm, operation.Id, CancellationToken.None, false, true])!);

        Assert.Equal("A fenced workspace route cannot be revived by monitoring.", error.Message);
        var current = await CurrentVm(vm.Id);
        Assert.False(current.GatewayReady);
        Assert.Equal(heartbeat, current.LastHeartbeatAt);
        Assert.Equal(revokedAt, (await db.DevelopmentWorkspaceGatewayRoutes.AsNoTracking().SingleAsync()).RevokedAt);
        Assert.Equal(revokedAt, (await db.DevelopmentWorkspaceGatewaySessions.AsNoTracking().SingleAsync()).RevokedAt);
        Assert.True(tunnels.WebSocketConnections > 0);
        Assert.Empty(shellAuthorizations);
        Assert.Equal(0, cloud.Deletes);
    }

    [Theory]
    [InlineData("none", "T3 thread state changed after the HTTP idle snapshot")]
    [InlineData("none", "T3 application state changed after the HTTP idle snapshot")]
    [InlineData("resume", "T3 application state changed after the HTTP idle snapshot")]
    [InlineData("status", "T3 application state changed after the HTTP idle snapshot")]
    public async Task RuntimeRejectionIsDurableBeforeFreezeRecoveryEvenWhenRecoveryFails(
        string failureAction, string reason)
    {
        var recoveryFails = failureAction != "none";
        var (_, vm, operation) = await SeedStop("quiesce", ephemeral: true);
        runtime.Phase = "Frozen";
        runtime.Rejections["git-save"] = JsonSerializer.SerializeToElement(new
        {
            ok = false, state = "Blocked", reason,
            diagnostic = new { stage = "t3-snapshot", failureType = "blocked", credential = "private bearer" },
            password = "private bearer", path = "/private/credential"
        }, Json);
        var persistedBeforeRecovery = false;
        runtime.BeforeAction = action =>
        {
            if (action is not ("status" or "resume") || !runtime.Actions.Contains("git-save")) return;
            using var verify = Context();
            var durable = verify.DevelopmentWorkspaceOperations.AsNoTracking().Single(x => x.Id == operation.Id);
            persistedBeforeRecovery = durable.ProviderEvidenceJson!.Contains("t3_snapshot_changed");
            if (action == failureAction)
                runtime.Rejections[action] = JsonSerializer.SerializeToElement(new
                    { ok = false, state = "private bearer", reason = "/private/credential" }, Json);
        };
        await Hop(recoveryFails ? "quiesce" : "wait-for-tasks");
        Assert.True(persistedBeforeRecovery);
        var saved = await CurrentOperation(operation.Id);
        using var proof = JsonDocument.Parse(saved.ProviderEvidenceJson!);
        var rejection = proof.RootElement.GetProperty("lastRuntimeRejection");
        Assert.Equal("git-save", rejection.GetProperty("action").GetString());
        Assert.Equal("t3_snapshot_changed", rejection.GetProperty("reasonCode").GetString());
        Assert.Equal("t3-snapshot", rejection.GetProperty("stage").GetString());
        if (recoveryFails)
        {
            Assert.Equal(failureAction, proof.RootElement.GetProperty("lastRuntimeRecoveryRejection").GetProperty("action").GetString());
            Assert.Contains("t3_snapshot_changed", saved.ErrorMessage);
            Assert.DoesNotContain("private", saved.ErrorMessage);
        }
        else
        {
            Assert.Equal("workspace_drain_quiescence_refused", saved.ErrorCode);
            Assert.Contains("t3_snapshot_changed", saved.ErrorMessage);
            Assert.DoesNotContain("private", saved.ErrorMessage);
        }
        Assert.DoesNotContain("private", saved.ProviderEvidenceJson);
        Assert.DoesNotContain("private", string.Join("\n", diagnostics.Entries.Select(x => x.Message)));
        Assert.Contains(diagnostics.Entries, x => x.Message.Contains("t3_snapshot_changed"));
        Assert.Equal(recoveryFails ? "blocked" : "draining", (await CurrentVm(vm.Id)).Phase);
        Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
        Assert.Null((await CurrentVm(vm.Id)).QuiescenceReceipt);
        Assert.Null((await CurrentVm(vm.Id)).GitSaveReceipt);
        Assert.False(proof.RootElement.GetProperty("deleteCommitted").GetBoolean());
        Assert.Equal(0, cloud.Deletes);
        Assert.Equal(0, cloud.Detaches);
    }

    [Fact]
    public async Task MaintenanceDrainsAnAcceptedStopAcrossLeaseReleasesAndDefersItsQueuedRestart()
    {
        var (workspace, vm, operation) = await SeedStop("quiesce");
        runtime.Phase = "Frozen";
        var queued = await lifecycle.StartVmAsync(workspace.Id, "org", vm.Id, vm.Generation, default);
        Assert.True(queued.Vms.Single().StartAfterStop);
        await WorkspaceMaintenanceMode.SetAsync(db, true);

        foreach (var step in new[] { "detach", "detached", "delete-intent", "commit-delete", "delete", "delete-confirm", "delete", "cleanup" })
        {
            await Hop(step);
            var pending = await CurrentOperation(operation.Id);
            Assert.Equal("pending", pending.Status);
            Assert.Null(pending.LeaseExpiresAt);
            Assert.Equal(new WorkspaceMaintenanceStatus(true, 1), await WorkspaceMaintenanceMode.GetStatusAsync(db));
        }

        await Hop("stopped");
        Assert.Equal("completed", (await CurrentOperation(operation.Id)).Status);
        Assert.Equal(new WorkspaceMaintenanceStatus(true, 0), await WorkspaceMaintenanceMode.GetStatusAsync(db));
        Assert.False(await Processor().ProcessNextAsync(default));
        Assert.True((await CurrentVm(vm.Id)).StartAfterStop);

        await WorkspaceMaintenanceMode.SetAsync(db, false);
        Assert.True(await Processor().ProcessNextAsync(default));
        Assert.Equal(new WorkspaceMaintenanceStatus(false, 1), await WorkspaceMaintenanceMode.GetStatusAsync(db));
    }

    private const string UnenrolledFence = "unenrolled_bootstrap_failure_fenced_by_server_delete";

    private async Task<DevelopmentWorkspaceOperation> StopUntilSettled(string vmId)
    {
        for (var hop = 0; hop < 20; hop++)
        {
            var current = await CurrentOperation((await CurrentVm(vmId)).OperationId!);
            if (current.Status is "completed" or "blocked") return current;
            await Hop();
        }
        return await CurrentOperation((await CurrentVm(vmId)).OperationId!);
    }

    [Fact]
    public async Task FailedBootstrapStopFencesUnenrolledPrimaryByDeletingOwnedServerWithoutRuntimeCalls()
    {
        var (workspace, vm, start) = await Seed("bootstrap");
        vm.ProviderServerId = "server-owned"; vm.ProviderIpId = "ip-owned"; vm.IpAddress = "198.51.100.10";
        vm.EnrollmentTokenExpiresAt = clock.GetUtcNow().AddMinutes(30);
        cloud.Servers["server-owned"] = cloud.Server(cloud.NextLabels);
        cloud.KeepVolumeAttachmentOnServerDelete = true;
        runtime.Enroll = (_, _) => throw new InvalidOperationException("synthetic-secret");
        await db.SaveChangesAsync();

        await Hop("bootstrap");
        Assert.Equal("workspace_reconciliation_required", (await CurrentOperation(start.Id)).ErrorCode);
        runtime.Actions.Clear();
        await lifecycle.StopVmAsync(workspace.Id, "org", vm.Id, vm.Generation, default);
        var stopId = (await CurrentVm(vm.Id)).OperationId!;
        foreach (var expected in new[] { "commit-delete", "delete", "delete-confirm", "delete", "cleanup", "cleanup" })
        {
            await Hop();
            Assert.Equal(expected, (await CurrentOperation(stopId)).Step);
            Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
        }
        Assert.Equal("server-owned", Assert.Single(cloud.DeletedServers));
        // The deleted server's attachment is released by the provider, never by a live detach.
        cloud.Volume = cloud.Volume! with { ServerId = null };
        await Hop();

        var stopped = await CurrentVm(vm.Id);
        var operation = await CurrentOperation(stopped.OperationId!);
        Assert.Equal(("completed", null), (operation.Status, operation.ErrorCode));
        Assert.Contains(UnenrolledFence, operation.ProviderEvidenceJson);
        Assert.DoesNotContain("synthetic-secret", operation.ProviderEvidenceJson);
        Assert.Equal("stopped", stopped.Phase);
        Assert.False(stopped.ComputeReserved);
        Assert.Null(stopped.ProviderServerId);
        Assert.Null(stopped.QuiescenceReceipt);
        Assert.Null(stopped.EnrolledAt);
        Assert.Empty(runtime.Actions);
        Assert.Empty(cloud.DetachedVolumes);
        Assert.Empty(cloud.DeletedVolumes);
        Assert.Equal("ip-owned", Assert.Single(cloud.DeletedIps));
        Assert.Equal("firewall-owned", Assert.Single(cloud.DeletedFirewalls));
        Assert.Null(cloud.Volume!.ServerId);
        var retained = await CurrentWorkspace(workspace.Id);
        Assert.Equal(("retained", null), (retained.VolumeStatus, retained.VolumeAttachedVmId));
        Assert.Equal("volume-retained", retained.ProviderVolumeId);
        Assert.False(await db.DevelopmentWorkspaceGatewayRoutes.AnyAsync(x => x.VmId == vm.Id && x.RevokedAt == null));

        await lifecycle.DeleteAsync(workspace.Id, "org", true, "actor", default);
        Assert.Equal("deleting", (await CurrentWorkspace(workspace.Id)).VolumeStatus);
    }

    [Theory]
    [InlineData(1, 1, "server", "workspace_unenrolled_ownership_unconfirmed")]
    [InlineData(2, 1, "volume", "workspace_unenrolled_ownership_unconfirmed")]
    [InlineData(1, 1, null, null)]
    [InlineData(2, 1, null, null)]
    [InlineData(2, 2, null, null)]
    [InlineData(1, 1, "unrecorded", "workspace_unenrolled_volume_unrecorded")]
    [InlineData(3, 1, null, "workspace_unenrolled_delete_required")]
    [InlineData(3, 2, null, "workspace_unenrolled_data_unconfirmed")]
    public async Task UnenrolledBootstrapStopFencesOnlyExactlyOwnedNonLocalPrimaries(int layout, int generation, string? mismatch, string? blocker)
    {
        var (workspace, vm, start) = await Seed("bootstrap");
        workspace.StorageLayout = layout;
        if (layout == 3)
        {
            workspace.ProviderVolumeId = null; workspace.VolumeFilesystemUuid = null;
            workspace.VolumeAttachedVmId = null; workspace.VolumeStatus = "local";
            cloud.Volume = null; cloud.RejectVolumeApis = true;
        }
        if (generation > 1)
        {
            start.Status = "completed";
            start = new DevelopmentWorkspaceOperation
            {
                Id = "restored-start", WorkspaceId = workspace.Id, VmId = vm.Id, Generation = generation,
                Kind = "start", Step = "bootstrap", PlanId = start.PlanId, ProviderAccountId = start.ProviderAccountId,
                Region = start.Region, Sku = start.Sku, ImageId = start.ImageId, ProviderImage = start.ProviderImage,
                ImageManifestSha256 = start.ImageManifestSha256, ComputeHourlyRate = start.ComputeHourlyRate,
                CreatedAt = clock.GetUtcNow(), UpdatedAt = clock.GetUtcNow()
            };
            db.DevelopmentWorkspaceOperations.Add(start);
            vm.Generation = generation; vm.SshHostKeyGeneration = generation;
            vm.OperationId = vm.AllocationOperationId = start.Id;
            // An earlier generation enrolled and served this workspace.
            vm.LastReadyAt = clock.GetUtcNow().AddDays(-1);
            cloud.NextLabels["operation"] = start.Id;
        }
        cloud.NextLabels["generation"] = generation.ToString();
        vm.ProviderServerId = "server-owned"; vm.ProviderIpId = "ip-owned"; vm.IpAddress = "198.51.100.10";
        cloud.Servers["server-owned"] = cloud.Server(cloud.NextLabels);
        if (mismatch == "server")
            cloud.Servers["server-owned"] = cloud.Servers["server-owned"] with { Labels = new Dictionary<string, string>(cloud.NextLabels) { ["workspace"] = "other" } };
        if (mismatch == "volume")
            cloud.Volume = cloud.Volume! with { Labels = new Dictionary<string, string>(cloud.Volume.Labels) { ["workspace"] = "other" } };
        if (mismatch == "unrecorded") workspace.ProviderVolumeId = null;
        start.Status = "failed";
        vm.Phase = "blocked";
        await db.SaveChangesAsync();
        await lifecycle.StopVmAsync(workspace.Id, "org", vm.Id, vm.Generation, default);
        var stop = await StopUntilSettled(vm.Id);

        var stopped = await CurrentVm(vm.Id);
        Assert.Empty(runtime.Actions);
        Assert.Empty(cloud.DetachedVolumes);
        Assert.Empty(cloud.DeletedVolumes);
        if (blocker is not null)
        {
            Assert.Equal(("blocked", blocker), (stop.Status, stop.ErrorCode));
            Assert.DoesNotContain("other", stop.ErrorMessage);
            Assert.True(stopped.ComputeReserved);
            Assert.Empty(cloud.DeletedServers);
            Assert.Empty(cloud.DeletedIps);
            Assert.Empty(cloud.DeletedFirewalls);
            return;
        }
        Assert.Equal("completed", stop.Status);
        Assert.Contains(UnenrolledFence, stop.ProviderEvidenceJson);
        Assert.False(stopped.ComputeReserved);
        Assert.Equal("server-owned", Assert.Single(cloud.DeletedServers));
        Assert.Equal("volume-retained", cloud.Volume!.Id);
        Assert.Null(cloud.Volume.ServerId);
        Assert.Equal("retained", (await CurrentWorkspace(workspace.Id)).VolumeStatus);
    }

    [Theory]
    [InlineData("provision", "failed")]
    [InlineData("provision", "superseded")]
    [InlineData("server-ready", "superseded")]
    [InlineData("mount", "failed")]
    public async Task UnenrolledStopFencesEveryPreEnrollmentStartStepAfterTheServerExists(string step, string status)
    {
        var (workspace, vm, start) = await Seed(step);
        vm.ProviderServerId = "server-owned"; vm.ProviderIpId = "ip-owned"; vm.IpAddress = "198.51.100.10";
        cloud.Servers["server-owned"] = cloud.Server(cloud.NextLabels);
        if (step != "mount")
        {
            // The retained volume is attached only by the attach step.
            workspace.VolumeAttachedVmId = null; workspace.VolumeStatus = "retained";
            cloud.Volume = cloud.Volume! with { ServerId = null };
        }
        // A failed start is released to pending and superseded by the stop request.
        start.Status = status == "failed" ? "failed" : "pending";
        vm.Phase = "blocked"; vm.ErrorCode = "workspace_reconciliation_required";
        await db.SaveChangesAsync();
        await lifecycle.StopVmAsync(workspace.Id, "org", vm.Id, vm.Generation, default);
        Assert.Equal(status, (await CurrentOperation(start.Id)).Status);
        var stopId = (await CurrentVm(vm.Id)).OperationId!;
        await Hop();
        Assert.Equal("commit-delete", (await CurrentOperation(stopId)).Step);
        for (var hop = 0; hop < 10 && (await CurrentOperation(stopId)).Status != "completed"; hop++)
        {
            if (cloud.DeletedServers.Count > 0) cloud.Volume = cloud.Volume! with { ServerId = null };
            await Hop();
        }

        var stop = await CurrentOperation(stopId);
        var stopped = await CurrentVm(vm.Id);
        Assert.Equal(("completed", null), (stop.Status, stop.ErrorCode));
        Assert.Contains(UnenrolledFence, stop.ProviderEvidenceJson);
        Assert.Equal("stopped", stopped.Phase);
        Assert.False(stopped.ComputeReserved);
        Assert.Empty(runtime.Actions);
        Assert.Equal("server-owned", Assert.Single(cloud.DeletedServers));
        Assert.Empty(cloud.DetachedVolumes);
        Assert.Empty(cloud.DeletedVolumes);
        var retained = await CurrentWorkspace(workspace.Id);
        Assert.Equal(("volume-retained", "retained", null), (retained.ProviderVolumeId, retained.VolumeStatus, retained.VolumeAttachedVmId));
    }

    [Fact]
    public async Task UnenrolledStopDoesNotFenceAStartThatReachedThePostEnrollmentSessionStep()
    {
        var (workspace, vm, start) = await Seed("session");
        vm.ProviderServerId = "server-owned"; vm.ProviderIpId = "ip-owned"; vm.IpAddress = "198.51.100.10";
        cloud.Servers["server-owned"] = cloud.Server(cloud.NextLabels);
        start.Status = "failed"; vm.Phase = "blocked";
        await db.SaveChangesAsync();
        await lifecycle.StopVmAsync(workspace.Id, "org", vm.Id, vm.Generation, default);
        var stopId = (await CurrentVm(vm.Id)).OperationId!;
        await Processor().ProcessNextAsync(default);

        var stop = await CurrentOperation(stopId);
        Assert.NotEqual("commit-delete", stop.Step);
        Assert.DoesNotContain(UnenrolledFence, stop.ProviderEvidenceJson ?? "");
        Assert.NotEmpty(runtime.Actions);
        Assert.Empty(cloud.DeletedServers);
    }

    [Theory]
    [InlineData("allocate", 1, null)]
    [InlineData("allocate", 2, "workspace_unenrolled_allocation_unconfirmed")]
    public async Task UnenrolledAllocationStopRecordsTheDiscoveredServerBeforeFencing(string step, int servers, string? blocker)
    {
        var (workspace, vm, start) = await Seed(step);
        start.ProviderEvidenceJson = JsonSerializer.Serialize(new { allocationAttempted = true }, Json);
        workspace.VolumeAttachedVmId = null; workspace.VolumeStatus = "retained";
        cloud.Volume = cloud.Volume! with { ServerId = null };
        for (var index = 0; index < servers; index++)
            cloud.Servers[index == 0 ? "server-owned" : "server-extra"] = cloud.Server(cloud.NextLabels) with { Id = index == 0 ? "server-owned" : "server-extra" };
        start.Status = "failed"; vm.Phase = "blocked";
        await db.SaveChangesAsync();
        await lifecycle.StopVmAsync(workspace.Id, "org", vm.Id, vm.Generation, default);
        var stopId = (await CurrentVm(vm.Id)).OperationId!;
        for (var hop = 0; hop < 12 && (await CurrentOperation(stopId)).Status is "pending" or "running"; hop++)
        {
            if (cloud.DeletedServers.Count > 0) cloud.Volume = cloud.Volume! with { ServerId = null };
            await Processor().ProcessNextAsync(default);
        }

        var stop = await CurrentOperation(stopId);
        Assert.Empty(runtime.Actions);
        if (blocker is not null)
        {
            Assert.Equal(("blocked", blocker), (stop.Status, stop.ErrorCode));
            Assert.Empty(cloud.DeletedServers);
            Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
            return;
        }
        Assert.Equal("completed", stop.Status);
        Assert.Contains(UnenrolledFence, stop.ProviderEvidenceJson);
        Assert.Equal("server-owned", Assert.Single(cloud.DeletedServers));
        Assert.False((await CurrentVm(vm.Id)).ComputeReserved);
    }

    [Fact]
    public async Task StopBeforeTheWorkerRunsTheFirstStartReleasesTheReservation()
    {
        var workspace = await lifecycle.CreateAsync(new("org", "Worker fixture", "image", "standard", "plan", 20, "create", ExternalStorage: true), "actor", default);
        workspace = await lifecycle.StartAsync(workspace.Id, "org", default);
        var vm = workspace.Vms.Single(x => x.Kind == "primary");
        var startId = vm.OperationId!;
        Assert.Equal(("pending", 0), ((await CurrentOperation(startId)).Step, (await CurrentOperation(startId)).Attempts));
        await lifecycle.StopVmAsync(workspace.Id, "org", vm.Id, vm.Generation, default);
        Assert.Equal(("superseded", "pending"), ((await CurrentOperation(startId)).Status, (await CurrentOperation(startId)).Step));

        var stop = await StopUntilSettled(vm.Id);

        Assert.Equal(("completed", "stopped", null), (stop.Status, stop.Step, stop.ErrorCode));
        var stopped = await CurrentVm(vm.Id);
        Assert.Equal(("stopped", false, null), (stopped.Phase, stopped.ComputeReserved, stopped.ErrorCode));
        Assert.Equal(0, cloud.Creates);
        Assert.Empty(cloud.DeletedServers);
        Assert.Empty(cloud.DeletedFirewalls);
        Assert.Empty(runtime.Actions);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NormalDeleteCompletesAfterAStopReleasedTheFirstStartBeforeAllocation(bool externalStorage)
    {
        var workspace = await lifecycle.CreateAsync(new("org", "Worker fixture", "image", "standard", "plan", 20, "create", ExternalStorage: externalStorage), "actor", default);
        workspace = await lifecycle.StartAsync(workspace.Id, "org", default);
        var vm = workspace.Vms.Single(x => x.Kind == "primary");
        cloud.Volume = null; cloud.AllowProvisioning = true; cloud.RejectVolumeApis = !externalStorage;
        await lifecycle.StopVmAsync(workspace.Id, "org", vm.Id, vm.Generation, default);
        Assert.Equal("completed", (await StopUntilSettled(vm.Id)).Status);
        Assert.Equal(1, (await CurrentVm(vm.Id)).Generation);

        await lifecycle.DeleteAsync(workspace.Id, "org", true, "actor", default);
        var deleteId = (await CurrentVm(vm.Id)).OperationId!;
        for (var hop = 0; hop < 5 && (await CurrentOperation(deleteId)).Status is "pending" or "running"; hop++)
            await Hop();

        Assert.Equal(("deleted", "deleted"), ((await CurrentWorkspace(workspace.Id)).VolumeStatus, (await CurrentVm(vm.Id)).Phase));
        Assert.Equal(0, cloud.Creates);
        Assert.Equal(0, cloud.VolumeCreates);
        Assert.Empty(cloud.DeletedServers);
        Assert.Empty(cloud.DeletedVolumes);
    }

    [Theory]
    [InlineData(true, "volume", "{\"volumeAttempted\":true}")]
    [InlineData(false, "allocate", "{\"allocationAttempted\":true}")]
    public async Task NormalDeleteStaysBlockedWhenAnInterruptedStartMayHaveRequestedStorage(bool externalStorage, string step, string startEvidence)
    {
        var workspace = await lifecycle.CreateAsync(new("org", "Worker fixture", "image", "standard", "plan", 20, "create", ExternalStorage: externalStorage), "actor", default);
        workspace = await lifecycle.StartAsync(workspace.Id, "org", default);
        var vm = workspace.Vms.Single(x => x.Kind == "primary");
        cloud.Volume = null; cloud.AllowProvisioning = true; cloud.RejectVolumeApis = !externalStorage;
        var start = await db.DevelopmentWorkspaceOperations.SingleAsync(x => x.Id == vm.OperationId);
        start.Step = step; start.ProviderEvidenceJson = startEvidence;
        await db.SaveChangesAsync();
        await lifecycle.StopVmAsync(workspace.Id, "org", vm.Id, vm.Generation, default);
        var stopId = (await CurrentVm(vm.Id)).OperationId!;
        for (var hop = 0; hop < 6 && (await CurrentOperation(stopId)).Status is "pending" or "running"; hop++)
        {
            await Hop();
            clock.Advance(TimeSpan.FromSeconds(workerOptions.DeleteAbsenceIntervalSeconds));
        }
        Assert.Equal("completed", (await CurrentOperation(stopId)).Status);

        if (!externalStorage)
        {
            var refused = await Assert.ThrowsAsync<DevelopmentWorkspaceException>(() => lifecycle.DeleteAsync(workspace.Id, "org", true, "actor", default));
            Assert.Equal("workspace_local_compute_required", refused.Code);
            return;
        }
        await lifecycle.DeleteAsync(workspace.Id, "org", true, "actor", default);
        var deleteId = (await CurrentVm(vm.Id)).OperationId!;
        await Hop();

        var deletion = await CurrentOperation(deleteId);
        Assert.Equal(("failed", "workspace_delete_volume_unrecorded"), (deletion.Status, deletion.ErrorCode));
        Assert.NotEqual("deleted", (await CurrentWorkspace(workspace.Id)).VolumeStatus);
    }

    [Theory]
    [InlineData("bootstrap-secret", false, false)]
    [InlineData("volume", false, false)]
    [InlineData("volume-ready", false, false)]
    [InlineData("firewall", false, false)]
    [InlineData("firewall", true, false)]
    [InlineData("allocate", false, false)]
    [InlineData("allocate", false, true)]
    public async Task StopReleasesAStartInterruptedBeforeItRequestedAServer(string step, bool firewallCreated, bool allocationAttempted)
    {
        var (workspace, vm, start) = await Seed(step);
        workspace.VolumeAttachedVmId = null; workspace.VolumeStatus = "retained";
        cloud.Volume = cloud.Volume! with { ServerId = null };
        cloud.AllowProvisioning = true;
        if (step != "allocate") vm.ProviderFirewallId = null;
        if (firewallCreated)
            cloud.Firewalls["firewall-owned"] = new("firewall-owned", "synthetic", 0, cloud.NextLabels);
        start.ProviderEvidenceJson = JsonSerializer.Serialize(new { firewallAttempted = firewallCreated, allocationAttempted }, Json);
        start.Status = "failed"; vm.Phase = "blocked"; vm.ErrorCode = "workspace_reconciliation_required";
        await db.SaveChangesAsync();
        await lifecycle.StopVmAsync(workspace.Id, "org", vm.Id, vm.Generation, default);
        var stopId = (await CurrentVm(vm.Id)).OperationId!;

        // A create request that may have been sent must stay absent across spaced inventories before release.
        var settles = firewallCreated || allocationAttempted;
        for (var hop = 0; hop < 6 && (await CurrentOperation(stopId)).Status is "pending" or "running"; hop++)
        {
            await Hop();
            var current = await CurrentOperation(stopId);
            if (settles && hop < 2) Assert.Equal(("pending", "workspace_allocation_settling"), (current.Status, current.ErrorCode));
            clock.Advance(TimeSpan.FromSeconds(workerOptions.DeleteAbsenceIntervalSeconds));
        }

        var stop = await CurrentOperation(stopId);
        Assert.Equal(("completed", "stopped", null), (stop.Status, stop.Step, stop.ErrorCode));
        var stopped = await CurrentVm(vm.Id);
        Assert.Equal(("stopped", false, null, null), (stopped.Phase, stopped.ComputeReserved, stopped.ProviderFirewallId, stopped.ProviderServerId));
        Assert.Empty(cloud.DeletedServers);
        Assert.Empty(cloud.DeletedVolumes);
        Assert.Equal(step == "allocate" || firewallCreated ? ["firewall-owned"] : [], cloud.DeletedFirewalls);
        Assert.Empty(runtime.Actions);
        Assert.Equal("volume-retained", (await CurrentWorkspace(workspace.Id)).ProviderVolumeId);
    }

    [Fact]
    public async Task StopFencesAServerThatAppearsWhileAnAttemptedAllocationSettles()
    {
        var (workspace, vm, start) = await Seed("allocate");
        workspace.VolumeAttachedVmId = null; workspace.VolumeStatus = "retained";
        cloud.Volume = cloud.Volume! with { ServerId = null };
        start.ProviderEvidenceJson = JsonSerializer.Serialize(new { allocationAttempted = true }, Json);
        start.Status = "failed"; vm.Phase = "blocked";
        await db.SaveChangesAsync();
        await lifecycle.StopVmAsync(workspace.Id, "org", vm.Id, vm.Generation, default);
        var stopId = (await CurrentVm(vm.Id)).OperationId!;
        await Hop();
        Assert.Equal("workspace_allocation_settling", (await CurrentOperation(stopId)).ErrorCode);
        cloud.Servers["server-owned"] = cloud.Server(cloud.NextLabels);

        var stop = await StopUntilSettled(vm.Id);

        Assert.Equal("completed", stop.Status);
        Assert.Contains(UnenrolledFence, stop.ProviderEvidenceJson);
        Assert.Equal("server-owned", Assert.Single(cloud.DeletedServers));
        Assert.False((await CurrentVm(vm.Id)).ComputeReserved);
    }

    [Theory]
    [InlineData("pending", false)]
    [InlineData("firewall", true)]
    public async Task StopBlocksInsteadOfLoopingWhenAnInterruptedStartCannotBeReleased(string step, bool ephemeral)
    {
        var (workspace, vm, start) = await Seed(step, ephemeral);
        if (!ephemeral)
        {
            workspace.VolumeAttachedVmId = null; workspace.VolumeStatus = "retained";
            cloud.Volume = cloud.Volume! with { ServerId = null };
            // No create request could have been sent, so a matching server is unexplained.
            cloud.Servers["server-owned"] = cloud.Server(cloud.NextLabels);
        }
        vm.ProviderFirewallId = null;
        start.Status = "failed"; vm.Phase = "blocked";
        await db.SaveChangesAsync();
        await lifecycle.StopVmAsync(workspace.Id, "org", vm.Id, vm.Generation, default);

        var stop = await StopUntilSettled(vm.Id);

        Assert.Equal(("blocked", ephemeral ? "workspace_unallocated_saved_source_unconfirmed" : "workspace_allocation_unconfirmed"),
            (stop.Status, stop.ErrorCode));
        Assert.Equal(1, stop.Attempts);
        Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
        Assert.Empty(cloud.DeletedServers);
    }

    [Theory]
    [InlineData("first-boot", "bootstrap")]
    [InlineData("first-boot", "provision")]
    [InlineData("resumed-before", "bootstrap")]
    [InlineData("route-after-delete", "bootstrap")]
    public async Task NormalDeleteFencesOnlyANeverEnrolledLocalFirstBoot(string history, string step)
    {
        var (workspace, vm, start) = await Seed(step);
        workspace.StorageLayout = 3;
        workspace.ProviderVolumeId = null; workspace.VolumeFilesystemUuid = null;
        workspace.VolumeAttachedVmId = null; workspace.VolumeStatus = "local";
        cloud.Volume = null; cloud.RejectVolumeApis = true;
        vm.ProviderServerId = "server-owned"; vm.ProviderIpId = "ip-owned"; vm.IpAddress = "198.51.100.10";
        cloud.Servers["server-owned"] = cloud.Server(cloud.NextLabels);
        cloud.AllowProvisioning = true;
        cloud.Firewalls["firewall-owned"] = new("firewall-owned", "synthetic", 0, cloud.NextLabels);
        if (history == "resumed-before")
            db.DevelopmentWorkspaceOperations.Add(new DevelopmentWorkspaceOperation
            {
                Id = "earlier-resume", WorkspaceId = workspace.Id, VmId = vm.Id, Generation = vm.Generation,
                Kind = "resume-local", Step = "session", Status = "completed", PlanId = start.PlanId,
                ProviderAccountId = start.ProviderAccountId, Region = start.Region, Sku = start.Sku, ImageId = start.ImageId,
                ProviderImage = start.ProviderImage, ImageManifestSha256 = start.ImageManifestSha256,
                ComputeHourlyRate = start.ComputeHourlyRate, CreatedAt = clock.GetUtcNow(), UpdatedAt = clock.GetUtcNow()
            });
        start.Status = "failed"; vm.Phase = "blocked";
        await db.SaveChangesAsync();
        await lifecycle.StopVmAsync(workspace.Id, "org", vm.Id, vm.Generation, default);

        var stop = await StopUntilSettled(vm.Id);
        Assert.Equal("blocked", stop.Status);
        Assert.Equal(history == "resumed-before" ? "workspace_unenrolled_data_unconfirmed" : "workspace_unenrolled_delete_required", stop.ErrorCode);
        Assert.Empty(cloud.DeletedServers);
        if (history == "resumed-before")
        {
            var refused = await Assert.ThrowsAsync<DevelopmentWorkspaceException>(() => lifecycle.DeleteAsync(workspace.Id, "org", true, "actor", default));
            Assert.Equal("workspace_delete_requires_stop", refused.Code);
            Assert.Empty(runtime.Actions);
            return;
        }

        await lifecycle.DeleteAsync(workspace.Id, "org", true, "actor", default);
        var deleteId = (await CurrentVm(vm.Id)).OperationId!;
        if (history == "route-after-delete")
        {
            db.DevelopmentWorkspaceGatewayRoutes.Add(new()
            {
                Id = "late-route", OrganizationId = "org", WorkspaceId = workspace.Id, VmId = vm.Id, Generation = vm.Generation,
                Service = "web", LoopbackPort = 8080, RegisteredAt = clock.GetUtcNow(), ExpiresAt = clock.GetUtcNow().AddMinutes(30)
            });
            await db.SaveChangesAsync();
        }
        for (var hop = 0; hop < 10 && (await CurrentOperation(deleteId)).Status is "pending" or "running"; hop++)
            await Processor().ProcessNextAsync(default);

        var deleted = await CurrentOperation(deleteId);
        Assert.Empty(runtime.Actions);
        if (history == "route-after-delete")
        {
            Assert.Equal("workspace_unenrolled_data_unconfirmed", deleted.ErrorCode);
            Assert.Empty(cloud.DeletedServers);
            Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
            return;
        }
        Assert.Equal(("completed", "provider-absence-confirmed"), (deleted.Status, deleted.Step));
        Assert.Contains(UnenrolledFence, deleted.ProviderEvidenceJson);
        Assert.Equal("server-owned", Assert.Single(cloud.DeletedServers));
        Assert.Contains("ip-owned", cloud.DeletedIps);
        Assert.Contains("firewall-owned", cloud.DeletedFirewalls);
        Assert.False((await CurrentVm(vm.Id)).ComputeReserved);
        Assert.Equal("deleted", (await CurrentWorkspace(workspace.Id)).VolumeStatus);
    }

    [Theory]
    [InlineData("released")]
    [InlineData("live-server")]
    [InlineData("timeout")]
    public async Task NormalLocalDeleteWaitsForFirewallToReleaseDeletedServer(string scenario)
    {
        var (workspace, vm, start) = await Seed("bootstrap");
        workspace.StorageLayout = 3;
        workspace.ProviderVolumeId = null; workspace.VolumeFilesystemUuid = null;
        workspace.VolumeAttachedVmId = null; workspace.VolumeStatus = "local";
        cloud.Volume = null; cloud.RejectVolumeApis = true;
        vm.ProviderServerId = "server-owned"; vm.ProviderIpId = "ip-owned"; vm.IpAddress = "198.51.100.10";
        cloud.Servers["server-owned"] = cloud.Server(cloud.NextLabels);
        cloud.AllowProvisioning = true;
        // Hetzner keeps a deleted server in the firewall's applied_to for minutes after the server is gone.
        IReadOnlyList<string> attached = scenario == "live-server" ? ["server-owned", "server-foreign"] : ["server-owned"];
        if (scenario == "live-server")
            cloud.Servers["server-foreign"] = cloud.Server(new Dictionary<string, string> { ["managed-by"] = "someone-else" }) with { Id = "server-foreign" };
        cloud.Firewalls["firewall-owned"] = new("firewall-owned", "synthetic", attached.Count, cloud.NextLabels, attached);
        cloud.FirewallReleaseLag = scenario == "released" ? 3 : 1000;
        start.Status = "failed"; vm.Phase = "blocked";
        await db.SaveChangesAsync();
        await lifecycle.StopVmAsync(workspace.Id, "org", vm.Id, vm.Generation, default);
        Assert.Equal("workspace_unenrolled_delete_required", (await StopUntilSettled(vm.Id)).ErrorCode);
        await lifecycle.DeleteAsync(workspace.Id, "org", true, "actor", default);
        var deleteId = (await CurrentVm(vm.Id)).OperationId!;
        for (var hop = 0; hop < 10 && (await CurrentOperation(deleteId)).Step != "delete-local-network"; hop++)
            await Processor().ProcessNextAsync(default);
        Assert.Equal("server-owned", Assert.Single(cloud.DeletedServers));

        DevelopmentWorkspaceOperation operation = default!;
        for (var poll = 0; poll < 3; poll++)
        {
            Assert.True(await Processor().ProcessNextAsync(default));
            operation = await CurrentOperation(deleteId);
            if (scenario == "live-server") break;
            Assert.Equal(("pending", "delete-local-network", "workspace_firewall_detach_pending"),
                (operation.Status, operation.Step, operation.ErrorCode));
            Assert.Contains("firewall-owned", operation.ErrorMessage);
            Assert.Empty(cloud.DeletedFirewalls);
            Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
            clock.Advance(TimeSpan.FromSeconds(scenario == "timeout" ? 400 : 60));
        }

        if (scenario == "released")
        {
            Assert.True(await Processor().ProcessNextAsync(default));
            operation = await CurrentOperation(deleteId);
            Assert.Equal(("completed", "provider-absence-confirmed", null), (operation.Status, operation.Step, operation.ErrorCode));
            Assert.Equal("firewall-owned", Assert.Single(cloud.DeletedFirewalls));
            Assert.False((await CurrentVm(vm.Id)).ComputeReserved);
            Assert.Equal("deleted", (await CurrentWorkspace(workspace.Id)).VolumeStatus);
            return;
        }
        for (var retry = 0; retry < 10 && operation.Status != "failed"; retry++)
        {
            clock.Advance(TimeSpan.FromSeconds(10));
            await Processor().ProcessNextAsync(default);
            operation = await CurrentOperation(deleteId);
        }
        Assert.Equal(("failed", "workspace_delete_reconciliation_required"), (operation.Status, operation.ErrorCode));
        Assert.Contains("firewall-owned", cloud.Firewalls.Keys);
        Assert.Empty(cloud.DeletedFirewalls);
        Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
    }

    [Fact]
    public async Task StopCleanupWaitsForFirewallToReleaseDeletedServer()
    {
        var (workspace, vm, operation) = await SeedStop("cleanup");
        cloud.Servers.Remove("server-owned");
        cloud.Volume = cloud.Volume! with { ServerId = null };
        cloud.Firewalls["firewall-owned"] = new("firewall-owned", "owned", 1, ComputeLabels(workspace, vm), ["server-owned"]);
        cloud.FirewallReleaseLag = 2;

        for (var poll = 0; poll < 2; poll++)
        {
            await Hop("cleanup");
            var pending = await CurrentOperation(operation.Id);
            Assert.Equal(("pending", "workspace_firewall_detach_pending"), (pending.Status, pending.ErrorCode));
            Assert.Empty(cloud.DeletedFirewalls);
            Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
        }
        await Hop("stopped");
        Assert.Equal(("completed", null), ((await CurrentOperation(operation.Id)).Status, (await CurrentOperation(operation.Id)).ErrorCode));
        Assert.Equal("firewall-owned", Assert.Single(cloud.DeletedFirewalls));
        Assert.False((await CurrentVm(vm.Id)).ComputeReserved);
    }

    [Fact]
    public async Task ForceDeleteWaitsForFirewallToReleaseDeletedServer()
    {
        var (workspace, vm, _) = await SeedForceDeleteAsync(externalStorage: false);
        cloud.AllowProvisioning = true;
        cloud.RejectVolumeApis = true;
        var labels = ComputeLabels(workspace, vm);
        cloud.Servers["server-owned"] = cloud.Server(labels);
        cloud.Firewalls["firewall-owned"] = new("firewall-owned", "owned", 1, labels, ["server-owned"]);
        cloud.FirewallReleaseLag = 4;
        await lifecycle.ForceDeleteAsync(workspace.Id, "org", "operator", default);
        var operationId = (await CurrentVm(vm.Id)).OperationId!;
        var waited = false;
        for (var attempt = 0; attempt < 40 && (await CurrentOperation(operationId)).Status != "completed"; attempt++)
        {
            Assert.True(await Processor().ProcessNextAsync(default));
            var operation = await CurrentOperation(operationId);
            Assert.NotEqual("failed", operation.Status);
            waited |= operation.ErrorCode == "workspace_firewall_detach_pending";
        }
        Assert.True(waited);
        Assert.Equal("completed", (await CurrentOperation(operationId)).Status);
        Assert.Equal("firewall-owned", Assert.Single(cloud.DeletedFirewalls));
        Assert.False((await CurrentVm(vm.Id)).ComputeReserved);
    }

    [Fact]
    public async Task UnenrolledEphemeralStopStaysBlockedWithoutRuntimeCalls()
    {
        var (workspace, vm, start) = await Seed("bootstrap", ephemeral: true);
        vm.ProviderServerId = "server-owned"; vm.ProviderIpId = "ip-owned"; vm.IpAddress = "198.51.100.10";
        cloud.Servers["server-owned"] = cloud.Server(cloud.NextLabels);
        start.Status = "failed"; vm.Phase = "blocked";
        await db.SaveChangesAsync();
        await lifecycle.StopVmAsync(workspace.Id, "org", vm.Id, vm.Generation, default);
        var stop = await StopUntilSettled(vm.Id);

        Assert.Equal(("blocked", "workspace_unenrolled_data_unconfirmed"), (stop.Status, stop.ErrorCode));
        Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
        Assert.Empty(runtime.Actions);
        Assert.Empty(cloud.DeletedServers);
    }

    [Fact]
    public async Task ReadyUnenrolledGuestIsFencedByServerDeletionWithoutCheckpointOrDetach()
    {
        var (workspace, vm, start) = await Seed("bootstrap");
        workspace.StorageLayout = 2;
        vm.ProviderServerId = "server-owned"; vm.ProviderIpId = "ip-owned"; vm.IpAddress = "198.51.100.10";
        vm.Phase = "blocked"; start.Status = "failed";
        cloud.Servers["server-owned"] = cloud.Server(cloud.NextLabels);
        runtime.Phase = "Ready";
        runtime.Checkpoint = (target, operationId) =>
            FinalCheckpoint(workspace, target, operationId, target.Generation, workspace.ProviderVolumeId!);
        await db.SaveChangesAsync();

        await lifecycle.StopVmAsync(workspace.Id, "org", vm.Id, vm.Generation, default);
        var stop = await StopUntilSettled(vm.Id);

        var machine = await CurrentVm(vm.Id);
        Assert.Equal(("completed", null), (stop.Status, stop.ErrorCode));
        Assert.False(machine.ComputeReserved);
        Assert.Null(machine.QuiescenceReceipt);
        Assert.Empty(runtime.Actions);
        Assert.Equal("server-owned", Assert.Single(cloud.DeletedServers));
        Assert.Empty(cloud.DetachedVolumes);
        Assert.Null(cloud.Volume!.ServerId);
        var retained = await CurrentWorkspace(workspace.Id);
        Assert.Equal((2, "retained"), (retained.StorageLayout, retained.VolumeStatus));
    }

    [Fact]
    public async Task PrimaryStopDeletesOnlyOwnedComputeAndRestartReusesRetainedVolume()
    {
        var (workspace, vm, operation) = await SeedStop("quiesce");
        runtime.Phase = "Frozen";
        operation = await CurrentOperation(operation.Id);
        var unrelated = cloud.Servers["server-owned"] with { Id = "ordinary-app", Labels = new Dictionary<string, string>() };
        cloud.Servers.Add(unrelated.Id, unrelated);
        foreach (var expected in new[] { "detach", "detached", "delete-intent", "commit-delete", "delete", "delete-confirm", "delete", "cleanup" })
        {
            await Hop(expected);
            Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
        }
        var quiesced = await CurrentVm(vm.Id);
        Assert.Equal(1, quiesced.QuiescedGeneration);
        Assert.Equal(operation.Id, quiesced.QuiescedOperationId);
        Assert.Contains("filesystem-retained", quiesced.QuiescenceReceipt);
        await Hop("stopped");
        var stopped = await CurrentVm(vm.Id);
        Assert.Equal("stopped", stopped.Phase);
        Assert.False(stopped.ComputeReserved);
        Assert.Null(stopped.ProviderServerId);
        Assert.Null(stopped.ProviderIpId);
        Assert.Null(stopped.ProviderFirewallId);
        Assert.Equal("completed", (await CurrentOperation(operation.Id)).Status);
        Assert.DoesNotContain(UnenrolledFence, (await CurrentOperation(operation.Id)).ProviderEvidenceJson);
        var retained = await db.DevelopmentWorkspaces.AsNoTracking().SingleAsync(x => x.Id == workspace.Id);
        Assert.Equal("volume-retained", retained.ProviderVolumeId);
        Assert.Equal("filesystem-retained", retained.VolumeFilesystemUuid);
        Assert.Equal("retained", retained.VolumeStatus);
        Assert.Null(retained.VolumeAttachedVmId);
        Assert.Equal("server-owned", Assert.Single(cloud.DeletedServers));
        Assert.Equal("volume-retained", Assert.Single(cloud.DetachedVolumes));
        Assert.Equal("ip-owned", Assert.Single(cloud.DeletedIps));
        Assert.Equal("firewall-owned", Assert.Single(cloud.DeletedFirewalls));
        Assert.True(cloud.Servers.ContainsKey("ordinary-app"));
        Assert.NotNull(cloud.Volume);
        Assert.Null(cloud.Volume!.ServerId);
        Assert.Contains((vm.Id, 1L), tunnels.Removed);

        await lifecycle.StartAsync(workspace.Id, "org", default);
        Assert.Equal(2, (await CurrentVm(vm.Id)).Generation);
        await Hop();
        await Hop();
        await Hop();
        await Hop();
        var restarted = await CurrentVm(vm.Id);
        Assert.Equal("firewall", (await CurrentOperation(restarted.OperationId!)).Step);
        var reused = await CurrentWorkspace(workspace.Id);
        Assert.Equal(retained.ProviderVolumeId, reused.ProviderVolumeId);
        Assert.Equal(retained.VolumeFilesystemUuid, reused.VolumeFilesystemUuid);
        Assert.Equal(0, cloud.VolumeCreates);
        Assert.Empty(cloud.DeletedVolumes);
    }

    [Theory]
    [InlineData(true, "workspace_delete_volume_mismatch")]
    [InlineData(false, "workspace_delete_volume_attached")]
    public async Task PermanentDeleteDoesNotReleaseStorageWhenProviderVolumeIsUnsafe(bool wrongOwner, string errorCode)
    {
        var workspace = await SeedRetainedVolume();
        var original = cloud.Volume!;
        cloud.Volume = wrongOwner
            ? original with { Labels = new Dictionary<string, string>(original.Labels) { ["workspace"] = "unrelated" } }
            : original with { ServerId = "unexpected-writer" };

        await lifecycle.DeleteAsync(workspace.Id, "org", true, "actor", default);
        await Hop();
        var vm = await CurrentVm(workspace.PrimaryVmId);
        Assert.Equal("delete_failed", vm.Phase);
        Assert.Equal(errorCode, vm.ErrorCode);

        var failed = await CurrentWorkspace(workspace.Id);
        Assert.Equal(workspace.ProviderVolumeId, failed.ProviderVolumeId);
        Assert.Equal(workspace.VolumeFilesystemUuid, failed.VolumeFilesystemUuid);
        Assert.Equal(workspace.StorageMonthlyRate, failed.StorageMonthlyRate);
        Assert.NotNull(cloud.Volume);
        Assert.Empty(cloud.DetachedVolumes);
        Assert.Empty(cloud.DeletedVolumes);
        Assert.Empty(cloud.DeletedServers);
    }

    [Fact]
    public async Task ForceDeleteDestroysStaleLocalVpsDiskAndKeepsQuotaUntilAbsenceIsVerified()
    {
        var (workspace, vm, start) = await SeedForceDeleteAsync(externalStorage: false);
        cloud.AllowProvisioning = true;
        cloud.RejectVolumeApis = true;
        cloud.Servers["server-owned"] = cloud.Server(ComputeLabels(workspace, vm));
        cloud.Firewalls["firewall-owned"] = new("firewall-owned", "owned", 0, ComputeLabels(workspace, vm));
        db.DevelopmentWorkspaceGatewayRoutes.Add(new()
        {
            Id = "force-route", OrganizationId = "org", WorkspaceId = workspace.Id, VmId = vm.Id,
            Generation = vm.Generation, Service = "t3", LoopbackPort = 8080,
            RegisteredAt = clock.GetUtcNow(), ExpiresAt = clock.GetUtcNow().AddMinutes(5)
        });
        db.DevelopmentWorkspaceGatewaySessions.Add(new()
        {
            Id = "force-session", OrganizationId = "org", WorkspaceId = workspace.Id, VmId = vm.Id,
            Generation = vm.Generation, Service = "t3", LaunchDigest = "force-launch", SessionDigest = "force-session",
            LaunchExpiresAt = clock.GetUtcNow().AddMinutes(1), SessionExpiresAt = clock.GetUtcNow().AddMinutes(5)
        });
        db.DevelopmentWorkspaceTaskLeases.Add(new()
        {
            Id = "force-task-lease", WorkspaceId = workspace.Id, VmId = vm.Id, TaskId = "running-task",
            Generation = vm.Generation, Status = "active", ExpiresAt = clock.GetUtcNow().AddMinutes(5),
            CreatedAt = clock.GetUtcNow(), UpdatedAt = clock.GetUtcNow()
        });
        await db.SaveChangesAsync();

        var deleting = await lifecycle.ForceDeleteAsync(workspace.Id, "org", "operator", default);
        Assert.Equal("deleting", deleting.VolumeStatus);
        Assert.Equal("failed", (await CurrentOperation(start.Id)).Status);
        var deletion = await CurrentOperation((await CurrentVm(vm.Id)).OperationId!);
        Assert.Equal("pending", deletion.Status);
        Assert.True((await CurrentVm(vm.Id)).ComputeReserved);

        await ProcessForceDeletionAsync(deletion.Id);

        var deleted = await CurrentWorkspace(workspace.Id);
        Assert.Equal("deleted", deleted.VolumeStatus);
        Assert.False((await CurrentVm(vm.Id)).ComputeReserved);
        Assert.Contains("server-owned", cloud.DeletedServers);
        Assert.Contains("ip-owned", cloud.DeletedIps);
        Assert.Contains("firewall-owned", cloud.DeletedFirewalls);
        Assert.Equal(0, cloud.VolumeApiCalls);
        Assert.Empty(await db.DevelopmentWorkspaceGatewayRoutes.ToListAsync());
        Assert.Empty(await db.DevelopmentWorkspaceGatewaySessions.ToListAsync());
        Assert.Empty(await db.DevelopmentWorkspaceTaskLeases.ToListAsync());
        Assert.Empty(await lifecycle.ListAsync("org", default));
        var detailed = await lifecycle.GetAsync(workspace.Id, "org", default);
        Assert.Equal(0m, lifecycle.ToResponse(detailed!).EstimatedMonthlyCompute);
        Assert.Equal(0m, lifecycle.ToResponse(detailed!).EstimatedMonthlyStorage);
        var audit = JsonDocument.Parse((await CurrentOperation(deletion.Id)).ProviderEvidenceJson!);
        Assert.Equal("operator", audit.RootElement.GetProperty("requestedBy").GetString());
        Assert.Equal("provider-absence-confirmed", audit.RootElement.GetProperty("outcome").GetString());
        Assert.DoesNotContain("server-owned", audit.RootElement.GetRawText());
    }

    [Fact]
    public async Task ForceDeleteCancelsQueuedFilesystemJobsAndWaitsForRunningJobsBeforeProviderCleanup()
    {
        var (workspace, vm, _) = await SeedForceDeleteAsync(externalStorage: false, key: "force-filesystem");
        cloud.AllowProvisioning = true;
        cloud.Servers["server-owned"] = cloud.Server(ComputeLabels(workspace, vm));
        cloud.Firewalls["firewall-owned"] = new("firewall-owned", "owned", 0, ComputeLabels(workspace, vm));
        vm.SshHostKeyGeneration = vm.Generation;
        vm.SshHostKeyFingerprint = "SHA256:filesystem-fixture";
        var queued = new DevelopmentWorkspaceFilesystemJob
        {
            Id = "queued-fs-force", OrganizationId = workspace.OrganizationId, WorkspaceId = workspace.Id, VmId = vm.Id,
            Generation = vm.Generation, Kind = DevelopmentWorkspaceFilesystemJobKinds.DiskUsage,
            IdempotencyKey = "queued-force-key", RequestDigest = "queued-force-digest", ActorId = "actor",
            CreatedAt = clock.GetUtcNow(), UpdatedAt = clock.GetUtcNow(), ExpiresAt = clock.GetUtcNow().AddHours(1)
        };
        var running = new DevelopmentWorkspaceFilesystemJob
        {
            Id = "running-fs-force", OrganizationId = workspace.OrganizationId, WorkspaceId = workspace.Id, VmId = vm.Id,
            Generation = vm.Generation, Kind = DevelopmentWorkspaceFilesystemJobKinds.DiskUsage, State = "running",
            IdempotencyKey = "running-force-key", RequestDigest = "running-force-digest", ActorId = "actor",
            StartedAt = clock.GetUtcNow(), CreatedAt = clock.GetUtcNow(), UpdatedAt = clock.GetUtcNow(),
            ExpiresAt = clock.GetUtcNow().AddHours(1)
        };
        db.DevelopmentWorkspaceFilesystemJobs.AddRange(queued, running);
        await db.SaveChangesAsync();

        await lifecycle.ForceDeleteAsync(workspace.Id, "org", "operator", default);
        Assert.Equal("cancelled", (await db.DevelopmentWorkspaceFilesystemJobs.SingleAsync(x => x.Id == queued.Id)).State);
        Assert.True((await db.DevelopmentWorkspaceFilesystemJobs.SingleAsync(x => x.Id == running.Id)).CancelRequested);
        var deletion = await CurrentOperation((await CurrentVm(vm.Id)).OperationId!);

        Assert.True(await Processor().ProcessNextAsync(default));
        Assert.Equal("force-wait-filesystem-jobs", (await CurrentOperation(deletion.Id)).Step);
        Assert.Empty(cloud.DeletedServers);

        Assert.Equal(running.Id, (await lifecycle.RunningFilesystemJobsAsync(default)).Single().Id);
        await Processor().FilesystemNextAsync(default);
        Assert.Equal("deleting", (await CurrentVm(vm.Id)).Phase);
        Assert.Equal("running", (await db.DevelopmentWorkspaceFilesystemJobs.SingleAsync(x => x.Id == running.Id)).State);
        Assert.Equal("fs-job-cancel", runtime.Actions[^1]);
        Assert.Empty(cloud.DeletedServers);

        runtime.FilesystemResult = ScanResult([], 11, 22);
        await Processor().FilesystemNextAsync(default);
        Assert.Equal("succeeded", (await db.DevelopmentWorkspaceFilesystemJobs.SingleAsync(x => x.Id == running.Id)).State);
        await ProcessForceDeletionAsync(deletion.Id);
        Assert.Equal("deleted", (await CurrentWorkspace(workspace.Id)).VolumeStatus);
        Assert.Contains("server-owned", cloud.DeletedServers);
    }

    [Fact]
    public async Task ForceDeleteCompletesFailedStartThatNeverAllocatedProviderResources()
    {
        var (workspace, vm, _) = await SeedForceDeleteAsync(externalStorage: false);
        vm.ProviderServerId = null; vm.ProviderIpId = null; vm.IpAddress = null; vm.ProviderFirewallId = null;
        await db.SaveChangesAsync();
        cloud.AllowProvisioning = true;

        await lifecycle.ForceDeleteAsync(workspace.Id, "org", "operator", default);
        var deletion = await CurrentOperation((await CurrentVm(vm.Id)).OperationId!);
        await ProcessForceDeletionAsync(deletion.Id);

        Assert.Empty(cloud.DeletedServers);
        Assert.Empty(cloud.DeletedIps);
        Assert.Empty(cloud.DeletedFirewalls);
        Assert.False((await CurrentVm(vm.Id)).ComputeReserved);
        Assert.Equal("deleted", (await CurrentWorkspace(workspace.Id)).VolumeStatus);
    }

    [Fact]
    public async Task ForceDeleteDiscoversPartiallyAllocatedFirewallAndRemovesRecordedRetainedVolumeWhenVmIsGone()
    {
        var (workspace, vm, _) = await SeedForceDeleteAsync(externalStorage: true);
        Assert.Equal(2, workspace.StorageLayout);
        cloud.AllowProvisioning = true;
        workspace.ProviderVolumeId = "volume-retained";
        workspace.VolumeFilesystemUuid = "filesystem-retained";
        workspace.VolumeStatus = "retained";
        workspace.CheckpointStatus = "Fresh";
        workspace.LastCheckpointAt = clock.GetUtcNow().AddMinutes(-1);
        cloud.Volume = new("volume-retained", "retained", 20, "nbg1", null, "ext4", "fixture-device", VolumeLabels(workspace));
        vm.ProviderServerId = "provider-vm-missing";
        vm.ProviderIpId = "ip-owned";
        vm.ProviderFirewallId = null;
        await db.SaveChangesAsync();
        cloud.Firewalls["firewall-owned"] = new("firewall-owned", "owned", 0, ComputeLabels(workspace, vm));

        await lifecycle.ForceDeleteAsync(workspace.Id, "org", "operator", default);
        var deletion = await CurrentOperation((await CurrentVm(vm.Id)).OperationId!);
        await ProcessForceDeletionAsync(deletion.Id);

        Assert.Contains("ip-owned", cloud.DeletedIps);
        Assert.Contains("firewall-owned", cloud.DeletedFirewalls);
        Assert.Contains("volume-retained", cloud.DeletedVolumes);
        Assert.Null(cloud.Volume);
        Assert.False((await CurrentVm(vm.Id)).ComputeReserved);
        var deletedWorkspace = await CurrentWorkspace(workspace.Id);
        Assert.Equal("deleted", deletedWorkspace.VolumeStatus);
        Assert.Null(deletedWorkspace.ProviderVolumeId);
        Assert.Null(deletedWorkspace.VolumeFilesystemUuid);
        Assert.Null(deletedWorkspace.LastCheckpointAt);
        Assert.Null(deletedWorkspace.CheckpointStatus);
    }

    [Fact]
    public async Task ForceDeleteSkipsStaleVultrCreateActionWhenRecordedInstanceIsAbsent()
    {
        var (workspace, vm, start) = await SeedForceDeleteAsync(externalStorage: false, key: "force-absent-create-action");
        cloud.AllowProvisioning = true;
        vm.ProviderServerId = "server-absent";
        start.ProviderEvidenceJson = JsonSerializer.Serialize(new
        {
            actions = new[] { new WorkspaceCloudAction("instance-create", "server-absent", "running") }
        }, Json);
        cloud.Firewalls["firewall-owned"] = new("firewall-owned", "owned", 0, ComputeLabels(workspace, vm));
        await db.SaveChangesAsync();

        await lifecycle.ForceDeleteAsync(workspace.Id, "org", "operator", default);
        var deletion = await CurrentOperation((await CurrentVm(vm.Id)).OperationId!);
        await ProcessForceDeletionAsync(deletion.Id);

        Assert.Equal(0, cloud.InstanceCreateActionReads);
        Assert.Empty(cloud.Servers);
        Assert.Contains("ip-owned", cloud.DeletedIps);
        Assert.Equal("deleted", (await CurrentWorkspace(workspace.Id)).VolumeStatus);
    }

    [Fact]
    public async Task ForceDeleteSkipsStaleVultrCreateActionForOwnedStoppedInstance()
    {
        var (workspace, vm, start) = await SeedForceDeleteAsync(externalStorage: false, key: "force-stopped-create-action");
        cloud.AllowProvisioning = true;
        var labels = ComputeLabels(workspace, vm);
        cloud.Servers["server-owned"] = cloud.Server(labels) with { Status = "off" };
        cloud.Firewalls["firewall-owned"] = new("firewall-owned", "owned", 0, labels);
        start.ProviderEvidenceJson = JsonSerializer.Serialize(new
        {
            actions = new[] { new WorkspaceCloudAction("instance-create", "server-owned", "running") }
        }, Json);
        await db.SaveChangesAsync();

        await lifecycle.ForceDeleteAsync(workspace.Id, "org", "operator", default);
        var deletion = await CurrentOperation((await CurrentVm(vm.Id)).OperationId!);
        await ProcessForceDeletionAsync(deletion.Id);

        Assert.Equal(0, cloud.InstanceCreateActionReads);
        Assert.Contains("server-owned", cloud.DeletedServers);
        Assert.Contains("ip-owned", cloud.DeletedIps);
        Assert.Equal("deleted", (await CurrentWorkspace(workspace.Id)).VolumeStatus);
    }

    [Fact]
    public async Task ForceDeleteSkipsStaleVultrBlockCreateActionWhenRecordedVolumeIsAbsent()
    {
        var (workspace, vm, start) = await SeedForceDeleteAsync(externalStorage: true, key: "force-absent-block-action");
        cloud.AllowProvisioning = true;
        workspace.ProviderVolumeId = null;
        workspace.VolumeFilesystemUuid = null;
        workspace.VolumeStatus = "pending";
        workspace.StorageMonthlyRate = 0;
        workspace.CheckpointStatus = "Missing";
        workspace.LastCheckpointAt = null;
        start.ProviderEvidenceJson = JsonSerializer.Serialize(new
        {
            actions = new[] { new WorkspaceCloudAction("block-create", "volume-absent", "running") }
        }, Json);
        cloud.Firewalls["firewall-owned"] = new("firewall-owned", "owned", 0, ComputeLabels(workspace, vm));
        await db.SaveChangesAsync();

        await lifecycle.ForceDeleteAsync(workspace.Id, "org", "operator", default);
        var deletion = await CurrentOperation((await CurrentVm(vm.Id)).OperationId!);
        await ProcessForceDeletionAsync(deletion.Id);

        Assert.Equal(0, cloud.BlockCreateActionReads);
        Assert.Empty(cloud.DeletedVolumes);
        Assert.Contains("ip-owned", cloud.DeletedIps);
        Assert.Contains("firewall-owned", cloud.DeletedFirewalls);
        var deletedWorkspace = await CurrentWorkspace(workspace.Id);
        Assert.Equal("deleted", deletedWorkspace.VolumeStatus);
        Assert.Null(deletedWorkspace.ProviderVolumeId);
        Assert.Null(deletedWorkspace.CheckpointStatus);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForceDeleteWaitsForOutstandingActionBeforeReconcilingServer(bool changedTags)
    {
        var (workspace, vm, _) = await SeedForceDeleteAsync(externalStorage: false);
        cloud.AllowProvisioning = true;
        var labels = ComputeLabels(workspace, vm);
        cloud.Servers["server-owned"] = cloud.Server(labels);
        cloud.Firewalls["firewall-owned"] = new("firewall-owned", "owned", 0, labels);
        cloud.KeepServerOnNextDelete = true;
        cloud.ActionStatuses["deleted"] = "running";

        await lifecycle.ForceDeleteAsync(workspace.Id, "org", "operator", default);
        var operationId = (await CurrentVm(vm.Id)).OperationId!;
        for (var attempt = 0; attempt < 20 && cloud.DeleteServerAttempts == 0; attempt++)
            Assert.True(await Processor().ProcessNextAsync(default));
        Assert.Equal(1, cloud.DeleteServerAttempts);
        if (changedTags)
            cloud.Servers["server-owned"] = cloud.Server(new Dictionary<string, string>(labels) { ["workspace"] = "foreign" });
        else
            cloud.Servers.Remove("server-owned");

        for (var attempt = 0; attempt < 3; attempt++)
        {
            Assert.True(await Processor().ProcessNextAsync(default));
            var operation = await CurrentOperation(operationId);
            Assert.Equal("pending", operation.Status);
            using var evidence = JsonDocument.Parse(operation.ProviderEvidenceJson!);
            Assert.Equal("deleted", evidence.RootElement.GetProperty("forceAction").GetProperty("id").GetString());
            Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
            Assert.Equal("deleting", (await CurrentWorkspace(workspace.Id)).VolumeStatus);
            Assert.Empty(cloud.DeletedIps);
            Assert.Empty(cloud.DeletedFirewalls);
        }
        Assert.Equal(3, cloud.DeleteActionReads);
        Assert.Equal(1, cloud.DeleteServerAttempts);

        cloud.Servers.Remove("server-owned");
        cloud.ActionStatuses["deleted"] = "success";
        await ProcessForceDeletionAsync(operationId);
        Assert.False((await CurrentVm(vm.Id)).ComputeReserved);
        Assert.Equal("deleted", (await CurrentWorkspace(workspace.Id)).VolumeStatus);
        Assert.Equal(1, cloud.DeleteServerAttempts);
    }

    [Fact]
    public async Task ForceDeleteRetainsOwnershipChecksAfterActionCompletesAndCanRetryWhenAbsent()
    {
        var (workspace, vm, _) = await SeedForceDeleteAsync(externalStorage: false);
        cloud.AllowProvisioning = true;
        var labels = ComputeLabels(workspace, vm);
        cloud.Servers["server-owned"] = cloud.Server(labels);
        cloud.Firewalls["firewall-owned"] = new("firewall-owned", "owned", 0, labels);
        cloud.KeepServerOnNextDelete = true;
        cloud.ActionStatuses["deleted"] = "running";
        await lifecycle.ForceDeleteAsync(workspace.Id, "org", "operator", default);
        var operationId = (await CurrentVm(vm.Id)).OperationId!;
        for (var attempt = 0; attempt < 20 && cloud.DeleteServerAttempts == 0; attempt++)
            Assert.True(await Processor().ProcessNextAsync(default));
        Assert.Equal(1, cloud.DeleteServerAttempts);

        cloud.Servers["server-owned"] = cloud.Server(new Dictionary<string, string>(labels) { ["workspace"] = "foreign" });
        cloud.ActionStatuses["deleted"] = "success";
        Assert.True(await Processor().ProcessNextAsync(default));
        var failed = await CurrentOperation(operationId);
        Assert.Equal("failed", failed.Status);
        Assert.Equal("workspace_force_delete_ownership_mismatch", failed.ErrorCode);
        Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
        Assert.Empty(cloud.DeletedIps);
        Assert.Empty(cloud.DeletedFirewalls);
        Assert.Equal(1, cloud.DeleteServerAttempts);
        using (var evidence = JsonDocument.Parse(failed.ProviderEvidenceJson!))
            Assert.Equal("deleted", evidence.RootElement.GetProperty("forceAction").GetProperty("id").GetString());

        cloud.Servers.Remove("server-owned");
        await lifecycle.ForceDeleteAsync(workspace.Id, "org", "operator", default);
        Assert.Equal(operationId, (await CurrentVm(vm.Id)).OperationId);
        await ProcessForceDeletionAsync(operationId);
        Assert.False((await CurrentVm(vm.Id)).ComputeReserved);
        Assert.Equal("deleted", (await CurrentWorkspace(workspace.Id)).VolumeStatus);
        Assert.Equal(1, cloud.DeleteServerAttempts);
    }

    [Fact]
    public async Task ForceDeleteCleansTagStrippedDropletOnlyAfterSpacedAbsenceObservations()
    {
        var (workspace, vm, _) = await SeedForceDeleteAsync(externalStorage: false);
        cloud.AllowProvisioning = true;
        var labels = ComputeLabels(workspace, vm);
        cloud.Servers["server-owned"] = cloud.Server(labels);
        cloud.Firewalls["firewall-owned"] = new("firewall-owned", "owned", 0, labels);
        cloud.StripTagsOnDelete = true;
        await lifecycle.ForceDeleteAsync(workspace.Id, "org", "operator", default);
        var operationId = (await CurrentVm(vm.Id)).OperationId!;
        for (var attempt = 0; attempt < 20 && cloud.DeleteServerAttempts == 0; attempt++)
            Assert.True(await Processor().ProcessNextAsync(default));
        var stripped = cloud.Servers["server-owned"];
        Assert.Empty(stripped.Labels);

        async Task TickAndAssertPendingAsync(TimeSpan advance)
        {
            clock.Advance(advance);
            Assert.True(await Processor().ProcessNextAsync(default));
            var operation = await CurrentOperation(operationId);
            Assert.True(operation.Status == "pending", operation.ErrorCode);
            using var evidence = JsonDocument.Parse(operation.ProviderEvidenceJson!);
            Assert.Equal("server-owned", evidence.RootElement.GetProperty("forceAction").GetProperty("id").GetString());
            Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
            Assert.Empty(cloud.DeletedIps);
            Assert.Empty(cloud.DeletedFirewalls);
        }

        // The droplet stays readable without tags while its destroy runs; that is not an ownership mismatch.
        for (var attempt = 0; attempt < 3; attempt++) await TickAndAssertPendingAsync(TimeSpan.FromSeconds(10));

        // A transient 404 followed by reappearance restarts the absence count.
        cloud.Servers.Remove("server-owned");
        await TickAndAssertPendingAsync(TimeSpan.Zero);
        await TickAndAssertPendingAsync(TimeSpan.FromSeconds(10));
        cloud.Servers["server-owned"] = stripped;
        await TickAndAssertPendingAsync(TimeSpan.FromSeconds(10));
        cloud.Servers.Remove("server-owned");
        await TickAndAssertPendingAsync(TimeSpan.FromSeconds(10));
        await TickAndAssertPendingAsync(TimeSpan.FromSeconds(5));
        await TickAndAssertPendingAsync(TimeSpan.FromSeconds(5));

        clock.Advance(TimeSpan.FromSeconds(10));
        await ProcessForceDeletionAsync(operationId);
        Assert.False((await CurrentVm(vm.Id)).ComputeReserved);
        Assert.Equal("deleted", (await CurrentWorkspace(workspace.Id)).VolumeStatus);
        Assert.Equal(1, cloud.DeleteServerAttempts);
        Assert.Contains("firewall-owned", cloud.DeletedFirewalls);
    }

    [Theory]
    [InlineData("tags-return")]
    [InlineData("timeout")]
    [InlineData("foreign")]
    public async Task ForceDeleteNeverDeletesARecordedServerWithoutVerifiedOwnershipTags(string scenario)
    {
        var (workspace, vm, _) = await SeedForceDeleteAsync(externalStorage: false);
        cloud.AllowProvisioning = true;
        var labels = ComputeLabels(workspace, vm);
        cloud.Servers["server-owned"] = cloud.Server(scenario == "foreign"
            ? new Dictionary<string, string> { ["managed-by"] = "municode" }
            : new Dictionary<string, string>());
        cloud.Firewalls["firewall-owned"] = new("firewall-owned", "owned", 0, labels);
        await lifecycle.ForceDeleteAsync(workspace.Id, "org", "operator", default);
        var operationId = (await CurrentVm(vm.Id)).OperationId!;
        DevelopmentWorkspaceOperation operation = default!;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            Assert.True(await Processor().ProcessNextAsync(default));
            operation = await CurrentOperation(operationId);
            if (operation.ErrorCode is not null) break;
        }

        if (scenario == "foreign")
        {
            Assert.Equal(("failed", "workspace_force_delete_ownership_mismatch"), (operation.Status, operation.ErrorCode));
        }
        else
        {
            Assert.Equal(("pending", "workspace_delete_ownership_readback_pending"), (operation.Status, operation.ErrorCode));
            Assert.Contains("server-owned", operation.ErrorMessage);
            clock.Advance(TimeSpan.FromMinutes(5));
            Assert.True(await Processor().ProcessNextAsync(default));
            Assert.Equal("workspace_delete_ownership_readback_pending", (await CurrentOperation(operationId)).ErrorCode);
            if (scenario == "tags-return")
            {
                cloud.Servers["server-owned"] = cloud.Server(labels);
                await ProcessForceDeletionAsync(operationId);
                Assert.Equal(1, cloud.DeleteServerAttempts);
                Assert.False((await CurrentVm(vm.Id)).ComputeReserved);
                return;
            }
            clock.Advance(TimeSpan.FromMinutes(5));
            Assert.True(await Processor().ProcessNextAsync(default));
            operation = await CurrentOperation(operationId);
            Assert.Equal(("failed", "workspace_delete_ownership_readback_timeout"), (operation.Status, operation.ErrorCode));
            Assert.Contains("server-owned", operation.ErrorMessage);
        }
        Assert.Equal(0, cloud.DeleteServerAttempts);
        Assert.Contains("server-owned", cloud.Servers.Keys);
        Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
        Assert.Empty(cloud.DeletedIps);
        Assert.Empty(cloud.DeletedFirewalls);
    }

    [Theory]
    [InlineData("droplet-delete", "other-server")]
    [InlineData("instance-delete", "other-server")]
    [InlineData("unexpected", "deleted")]
    public async Task ForceDeleteRejectsUnrelatedRecordedAction(string resource, string actionId)
    {
        var (workspace, vm, _) = await SeedForceDeleteAsync(externalStorage: false);
        cloud.AllowProvisioning = true;
        var labels = ComputeLabels(workspace, vm);
        cloud.Servers["server-owned"] = cloud.Server(labels);
        cloud.Firewalls["firewall-owned"] = new("firewall-owned", "owned", 0, labels);
        cloud.KeepServerOnNextDelete = true;
        cloud.DeleteActionOverride = new(resource, actionId, "running");
        await lifecycle.ForceDeleteAsync(workspace.Id, "org", "operator", default);
        var operationId = (await CurrentVm(vm.Id)).OperationId!;
        for (var attempt = 0; attempt < 20 && cloud.DeleteServerAttempts == 0; attempt++)
            Assert.True(await Processor().ProcessNextAsync(default));
        Assert.Equal(1, cloud.DeleteServerAttempts);
        cloud.Servers.Remove("server-owned");

        Assert.True(await Processor().ProcessNextAsync(default));
        var failed = await CurrentOperation(operationId);
        Assert.Equal("failed", failed.Status);
        Assert.Equal("workspace_force_delete_action_mismatch", failed.ErrorCode);
        Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
        Assert.Empty(cloud.DeletedIps);
        Assert.Empty(cloud.DeletedFirewalls);
    }

    [Fact]
    public async Task ForceDeleteRechecksAbsenceAfterDeletionActionSucceeds()
    {
        var (workspace, vm, _) = await SeedForceDeleteAsync(externalStorage: false);
        cloud.AllowProvisioning = true;
        var labels = ComputeLabels(workspace, vm);
        cloud.Servers["server-owned"] = cloud.Server(labels);
        cloud.Firewalls["firewall-owned"] = new("firewall-owned", "owned", 0, labels);
        cloud.KeepServerOnNextDelete = true;
        await lifecycle.ForceDeleteAsync(workspace.Id, "org", "operator", default);
        var operationId = (await CurrentVm(vm.Id)).OperationId!;
        for (var attempt = 0; attempt < 20 && cloud.DeleteServerAttempts == 0; attempt++)
            Assert.True(await Processor().ProcessNextAsync(default));
        Assert.Equal(1, cloud.DeleteServerAttempts);
        cloud.Servers.Remove("server-owned");
        Assert.True(await Processor().ProcessNextAsync(default));
        cloud.Servers["server-owned"] = cloud.Server(labels);
        Assert.True(await Processor().ProcessNextAsync(default));

        Assert.Equal("workspace_force_delete_server_present", (await CurrentOperation(operationId)).ErrorCode);
        Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
        Assert.Empty(cloud.DeletedIps);
        Assert.Empty(cloud.DeletedFirewalls);
        Assert.Equal(1, cloud.DeleteServerAttempts);
    }

    [Fact]
    public async Task ForceDeletePreservesResourcesOnOwnershipMismatchAndRetriesAmbiguousServerDelete()
    {
        var (workspace, vm, _) = await SeedForceDeleteAsync(externalStorage: false);
        cloud.AllowProvisioning = true;
        var labels = ComputeLabels(workspace, vm);
        cloud.Servers["server-mismatch"] = cloud.Server(new Dictionary<string, string>(labels)
            { ["workspace"] = "different-workspace" }) with { Id = "server-mismatch" };
        cloud.Firewalls["firewall-owned"] = new("firewall-owned", "owned", 0, labels);
        vm.ProviderServerId = "server-mismatch";
        await db.SaveChangesAsync();

        await lifecycle.ForceDeleteAsync(workspace.Id, "org", "operator", default);
        var deletion = await CurrentOperation((await CurrentVm(vm.Id)).OperationId!);
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var current = await CurrentOperation(deletion.Id);
            if (current.Status is "failed" or "completed") break;
            if (current.LeaseExpiresAt is { } retryAt && retryAt > clock.GetUtcNow())
            {
                clock.Advance(retryAt - clock.GetUtcNow());
                continue;
            }
            Assert.True(await Processor().ProcessNextAsync(default),
                $"Delete stopped at {current.Step}/{current.Status}/{current.ErrorCode}: {current.ErrorMessage}");
        }
        Assert.Equal("failed", (await CurrentOperation(deletion.Id)).Status);
        Assert.Equal("workspace_force_delete_ownership_mismatch", (await CurrentVm(vm.Id)).ErrorCode);
        Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
        Assert.Empty(cloud.DeletedServers);
        Assert.Empty(cloud.DeletedFirewalls);
        Assert.Contains("server-mismatch", cloud.Servers.Keys);

        // A separate owned workspace verifies response-loss retry after the provider has deleted its VPS.
        (workspace, vm, _) = await SeedForceDeleteAsync(externalStorage: false, key: "force-ambiguous");
        cloud.Servers["server-owned"] = cloud.Server(ComputeLabels(workspace, vm));
        cloud.Firewalls["firewall-owned"] = new("firewall-owned", "owned", 0, ComputeLabels(workspace, vm));
        cloud.LoseDeleteServerResponse = true;
        await lifecycle.ForceDeleteAsync(workspace.Id, "org", "operator", default);
        deletion = await CurrentOperation((await CurrentVm(vm.Id)).OperationId!);
        for (var attempt = 0; attempt < 20 && cloud.DeleteServerAttempts == 0; attempt++)
            Assert.True(await Processor().ProcessNextAsync(default));
        Assert.Equal("pending", (await CurrentOperation(deletion.Id)).Status);
            Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
        Assert.Contains("server-owned", cloud.DeletedServers);
        clock.Advance(TimeSpan.FromSeconds(5));
        await ProcessForceDeletionAsync(deletion.Id);
        Assert.Equal("deleted", (await CurrentWorkspace(workspace.Id)).VolumeStatus);
        Assert.False((await CurrentVm(vm.Id)).ComputeReserved);
    }

    [Fact]
    public Task PermanentDeleteReconcilesLostResponseWithoutTouchingSiblingResources() =>
        VerifyPermanentDeletionAsync(loseResponse: true);

    [Fact]
    public Task PermanentDeleteCompletesWithoutTouchingSiblingResources() =>
        VerifyPermanentDeletionAsync(loseResponse: false);

    [Theory]
    [InlineData("region", "workspace_delete_volume_mismatch")]
    [InlineData("account", "workspace_delete_identity_mismatch")]
    [InlineData("missing", "workspace_delete_volume_unverified")]
    [InlineData("inventory", "workspace_delete_volume_unexpected")]
    public Task PermanentDeleteRejectsUnverifiedStorage(string mismatch, string errorCode) =>
        VerifyUnsafeDeletionAsync(mismatch, errorCode);

    [Fact]
    public Task PermanentDeleteCompletionRequiresCurrentVerifiedOperationAndLease() =>
        VerifyDeletionFencingAsync();

    internal async Task VerifyPermanentDeletionAsync(bool loseResponse)
    {
        var workspace = await SeedRetainedVolume();
        var sibling = await lifecycle.CreateAsync(
            new("org", "Sibling fixture", "image", "standard", "plan", 20, "sibling", ExternalStorage: true), "actor", default);
        var siblingVolume = cloud.Volume! with { Id = "volume-sibling", Labels = VolumeLabels(sibling) };
        sibling.ProviderVolumeId = siblingVolume.Id;
        sibling.VolumeStatus = "retained";
        sibling.LastBackupAt = clock.GetUtcNow();
        sibling.BackupStatus = "completed";
        await db.SaveChangesAsync();
        var siblingLastBackupAt = (await CurrentWorkspace(sibling.Id)).LastBackupAt;
        cloud.SiblingVolumes.Add(siblingVolume.Id, siblingVolume);
        var siblingServer = cloud.Server(VolumeLabels(sibling)) with { Id = "server-sibling" };
        cloud.Servers.Add(siblingServer.Id, siblingServer);
        var imageId = sibling.Vms.Single().ProviderImage;
        cloud.LoseDeleteVolumeResponse = loseResponse;
        AddHistory(await CurrentVm(workspace.PrimaryVmId), 1, clock.GetUtcNow().AddMinutes(-1));
        AddHistory(sibling.Vms.Single(), 1, clock.GetUtcNow().AddMinutes(-1));
        await db.SaveChangesAsync();

        await lifecycle.DeleteAsync(workspace.Id, "org", true, "actor", default);
        await Hop("delete-verified-volume");
        Assert.Empty(cloud.DeletedVolumes);
        await Hop();
        Assert.Equal("volume-retained", Assert.Single(cloud.DeletedVolumes));
        Assert.Null(cloud.Volume);
        if (loseResponse)
        {
            Assert.Equal("deleting", (await CurrentVm(workspace.PrimaryVmId)).Phase);
            var unconfirmed = await CurrentWorkspace(workspace.Id);
            Assert.Equal("volume-retained", unconfirmed.ProviderVolumeId);
            Assert.Equal(workspace.StorageMonthlyRate, unconfirmed.StorageMonthlyRate);
            Assert.False(await Processor().ProcessNextAsync(default));
            clock.Advance(TimeSpan.FromSeconds(5));
            await Hop();
        }

        var deleted = await CurrentWorkspace(workspace.Id);
        Assert.Equal("deleted", (await CurrentVm(workspace.PrimaryVmId)).Phase);
        Assert.Null(deleted.ProviderVolumeId);
        Assert.Null(deleted.VolumeFilesystemUuid);
        Assert.Equal(0m, deleted.StorageMonthlyRate);
        Assert.Single(cloud.DeletedVolumes);
        Assert.Equal(siblingVolume, Assert.Single(cloud.SiblingVolumes).Value);
        Assert.Equal(siblingServer, Assert.Single(cloud.Servers).Value);
        var survivingWorkspace = await CurrentWorkspace(sibling.Id);
        Assert.Equal(siblingVolume.Id, survivingWorkspace.ProviderVolumeId);
        Assert.Equal(siblingLastBackupAt, survivingWorkspace.LastBackupAt);
        Assert.Equal(sibling.BackupStatus, survivingWorkspace.BackupStatus);
        Assert.Equal("available", (await cloud.GetWorkspaceImageAsync(imageId, default))?.Status);
        Assert.Empty(cloud.DetachedVolumes);
        Assert.Empty(cloud.DeletedServers);
        Assert.Empty(cloud.DeletedIps);
        Assert.Empty(cloud.DeletedFirewalls);
        Assert.Equal(sibling.Id, Assert.Single(await db.DevelopmentWorkspaceVmResourceSamples.AsNoTracking().ToListAsync()).WorkspaceId);
        var completed = await CurrentOperation((await CurrentVm(workspace.PrimaryVmId)).OperationId!);
        Assert.Equal("completed", completed.Status);
        Assert.Equal("provider-absence-confirmed", completed.Step);
        Assert.Equal("volume-retained", completed.ProviderResourceId);
        Assert.Null(completed.ErrorCode);
        Assert.Null(completed.LeaseToken);
        var recreated = await lifecycle.CreateAsync(
            new("org", workspace.Name, "image", "standard", "plan", 20, workspace.IdempotencyKey, ExternalStorage: true), "actor", default);
        Assert.NotEqual(workspace.Id, recreated.Id);
        Assert.Equal("deleted", Assert.IsType<DevelopmentWorkspace>(
            await lifecycle.GetAsync(workspace.Id, "org", default)).VolumeStatus);
    }

    [Fact]
    public async Task PermanentDeleteOfNeverStartedWorkspaceDoesNotSendProviderDelete()
    {
        var workspace = await lifecycle.CreateAsync(
            new("org", "Never started", "image", "standard", "plan", 20, "never-started", ExternalStorage: true), "actor", default);
        await lifecycle.DeleteAsync(workspace.Id, "org", true, "actor", default);

        await Hop();

        Assert.Equal("deleted", (await CurrentVm(workspace.PrimaryVmId)).Phase);
        Assert.Equal(0m, (await CurrentWorkspace(workspace.Id)).StorageMonthlyRate);
        Assert.Empty(cloud.DeletedVolumes);
    }

    [Fact]
    public async Task PermanentDeleteReleasesNameAndCreateIdempotencyKey()
    {
        // The CLI's default create key for organization "org" and name "Reused" (pinned in CliWorkspaceTests).
        CreateDevelopmentWorkspaceRequest request = new("org", "Reused", "image", "standard", "plan", 20, "cli-c8da2dba717feac74db7f3315846c5d05c0ed396", ExternalStorage: true);
        var deleted = await lifecycle.CreateAsync(request, "actor", default);
        await lifecycle.DeleteAsync(deleted.Id, "org", true, "actor", default);
        await Hop();
        Assert.Equal("deleted", (await CurrentWorkspace(deleted.Id)).VolumeStatus);

        var recreated = await lifecycle.CreateAsync(request, "actor", default);
        Assert.NotEqual(deleted.Id, recreated.Id);
        Assert.Equal("Reused", recreated.Name);
        Assert.Equal(recreated.Id, (await lifecycle.CreateAsync(request, "actor", default)).Id);
        var conflict = await Assert.ThrowsAsync<DevelopmentWorkspaceException>(() =>
            lifecycle.CreateAsync(request with { VolumeSizeGb = 30 }, "actor", default));
        Assert.Equal("workspace_idempotency_conflict", conflict.Code);
    }

    private async Task<DevelopmentWorkspace> SeedRetainedVolume()
    {
        var workspace = await lifecycle.CreateAsync(
            new("org", "Delete fixture", "image", "standard", "plan", 20, "delete", ExternalStorage: true), "actor", default);
        workspace.ProviderVolumeId = "volume-retained";
        workspace.VolumeFilesystemUuid = "filesystem-retained";
        workspace.VolumeStatus = "retained";
        workspace.Vms.Single().Generation = 1;
        cloud.Volume = new("volume-retained", "retained", 20, "nbg1", null, "ext4", "/dev/disk/by-id/owned",
            VolumeLabels(workspace));
        await db.SaveChangesAsync();
        return workspace;
    }

    private async Task<(DevelopmentWorkspace Workspace, DevelopmentWorkspaceVm Vm, DevelopmentWorkspaceOperation Start)>
        SeedForceDeleteAsync(bool externalStorage, string key = "force-fixture")
    {
        var workspace = await lifecycle.CreateAsync(
            new("org", "Force fixture " + key, "image", "standard", "plan", externalStorage ? 20 : 0, key,
                StartPrimaryVm: true, ExternalStorage: externalStorage), "actor", default);
        var vm = await db.DevelopmentWorkspaceVms.SingleAsync(x => x.WorkspaceId == workspace.Id);
        var start = await db.DevelopmentWorkspaceOperations.SingleAsync(x => x.Id == vm.OperationId);
        start.Status = "failed";
        vm.Phase = "blocked";
        vm.DesiredState = "running";
        vm.ComputeReserved = true;
        vm.ErrorCode = "workspace_reconciliation_required";
        vm.ProviderServerId = "server-owned";
        vm.ProviderIpId = "ip-owned";
        vm.IpAddress = "198.51.100.10";
        vm.ProviderFirewallId = "firewall-owned";
        if (externalStorage)
        {
            workspace.ProviderVolumeId = "volume-retained";
            workspace.VolumeFilesystemUuid = "filesystem-retained";
            workspace.VolumeStatus = "retained";
        }
        await db.SaveChangesAsync();
        return (workspace, vm, start);
    }

    private async Task ProcessForceDeletionAsync(string operationId)
    {
        for (var attempt = 0; attempt < 40; attempt++)
        {
            var operation = await CurrentOperation(operationId);
            if (operation.Status == "completed") return;
            Assert.NotEqual("failed", operation.Status);
            if (operation.LeaseExpiresAt is { } expiration && expiration > clock.GetUtcNow())
            {
                clock.Advance(expiration - clock.GetUtcNow());
                continue;
            }
            Assert.True(await Processor().ProcessNextAsync(default),
                $"Force delete {operationId} stopped at {operation.Step}/{operation.Status}.");
        }
        Assert.Fail($"Force delete {operationId} did not complete.");
    }

    [Theory]
    [InlineData("filesystem")]
    [InlineData("generation")]
    public async Task InvalidPrimaryQuiescenceReceiptCannotDetachOrDeleteCompute(string mismatch)
    {
        var (_, vm, operation) = await SeedStop("quiesce");
        runtime.Phase = "Frozen";
        if (mismatch == "filesystem") runtime.ReceiptFilesystemUuid = "another-volume";
        else runtime.ReceiptGenerationDelta = 1;
        await Hop("quiesce");
        var current = await CurrentVm(vm.Id);
        Assert.Equal("blocked", current.Phase);
        Assert.True(current.ComputeReserved);
        Assert.Null(current.QuiescedGeneration);
        Assert.Equal("server-owned", current.ProviderServerId);
        Assert.Equal("pending", (await CurrentOperation(operation.Id)).Status);
        Assert.Equal(0, cloud.Detaches);
        Assert.Equal(0, cloud.Deletes);
        Assert.Equal("server-owned", cloud.Volume!.ServerId);
    }

    [Theory]
    [InlineData("lease")]
    [InlineData("generation")]
    public async Task StaleAllocationCompletionCannotMutateVmAfterLeaseOrGenerationChanges(string stale)
    {
        var (_, vm, operation) = await Seed("allocate");
        cloud.BeforeCreate = async () =>
        {
            if (stale == "lease") clock.Advance(TimeSpan.FromSeconds(121));
            else
            {
                await using var changed = Context();
                var replacement = await changed.DevelopmentWorkspaceVms.SingleAsync(x => x.Id == vm.Id);
                replacement.Generation++; replacement.Revision++;
                await changed.SaveChangesAsync();
            }
        };
        await Hop();
        var current = await CurrentVm(vm.Id);
        Assert.Equal(stale == "generation" ? 2 : 1, current.Generation);
        Assert.Null(current.ProviderServerId);
        Assert.True(current.ComputeReserved);
        Assert.Equal("allocate", (await CurrentOperation(operation.Id)).Step);
        Assert.Single(cloud.Servers);
        Assert.Equal(0, cloud.Deletes);
    }

    [Fact]
    public async Task RecoveryRefreshPublishesOnlyExplicitHealthyPreviewWithoutT3Credential()
    {
        var (_, vm, _) = await SeedStop("pending");
        runtime.TaskRunning = true;
        workerOptions.PreviewServices["web"] = new() { Port = 8080 };
        await Hop("wait-for-tasks");
        var preview = await db.DevelopmentWorkspaceGatewayRoutes.AsNoTracking().SingleAsync(x => x.Service == "web");
        Assert.Equal(vm.Id, preview.VmId);
        Assert.Equal(vm.Generation, preview.Generation);
        Assert.Null(preview.T3CredentialReference);
        Assert.Null(preview.RevokedAt);
        Assert.Contains((8080, "web"), tunnels.Requests);
        Assert.Equal(0, cloud.Deletes);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("revoke-failure")]
    [InlineData("stage-failure")]
    [InlineData("read-failure")]
    public async Task RotationRetiresOldBeforeReplacementAndNewOnFailure(string scenario)
    {
        var (_, vm, operation) = await SeedStop("pending", ephemeral: true);
        await EnableGitHubCredentials(vm);
        github.FailToken = scenario == "revoke-failure" ? "old-token" : null;
        runtime.FailStage = scenario == "stage-failure";
        runtime.FailRead = scenario == "read-failure";
        await Hop(scenario switch { "success" => "gateway-drain", "read-failure" or "stage-failure" => "pending", _ => "wait-for-save" });
        if (scenario == "read-failure")
            Assert.Equal(0, github.Issued);
        else
        {
            Assert.Contains("revoke:old-token", runtime.Actions);
            if (scenario == "success")
            {
                Assert.True(runtime.Actions.IndexOf("revoke:old-token") < runtime.Actions.IndexOf("stage:new-token-1"));
                Assert.DoesNotContain("revoke:new-token-1", runtime.Actions);
            }
            else
            {
                Assert.Contains("revoke:new-token-1", runtime.Actions);
                if (scenario == "revoke-failure") Assert.DoesNotContain("stage:new-token-1", runtime.Actions);
            }
        }
        Assert.Equal(0, cloud.Deletes);
        Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
        var durable = (await CurrentOperation(operation.Id)).ProviderEvidenceJson ?? "";
        Assert.DoesNotContain("old-token", durable);
        Assert.DoesNotContain("new-token", durable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinalRetirementFollowsLastReceiptAndPrecedesDurableDeletionAcrossRetry(bool discard)
    {
        var (_, vm, operation) = await SeedStop("quiesce", ephemeral: true);
        await EnableGitHubCredentials(vm);
        runtime.Phase = "Frozen";
        runtime.WorkBranch = vm.WorkBranch!;
        if (discard)
        {
            var tracked = await db.DevelopmentWorkspaceVms.SingleAsync(x => x.Id == vm.Id);
            tracked.DiscardGeneration = vm.Generation; tracked.DiscardOperationId = operation.Id;
            tracked.DiscardRequestedAt = clock.GetUtcNow(); tracked.DiscardRequestedBy = "actor";
            await db.SaveChangesAsync();
        }
        await Hop("delete-intent");
        runtime.Actions.Clear();
        github.BeforeRevoke = async token =>
        {
            if (!token.StartsWith("new-token", StringComparison.Ordinal) && token != "old-token") return;
            var evidence = (await CurrentOperation(operation.Id)).ProviderEvidenceJson!;
            Assert.False(JsonDocument.Parse(evidence).RootElement.GetProperty("deleteCommitted").GetBoolean());
            Assert.Equal(0, cloud.Deletes);
        };
        await Hop("commit-delete");
        var lastValidation = runtime.Actions.LastIndexOf("receipt-validate");
        var lastRevocation = runtime.Actions.FindLastIndex(x => x.StartsWith("revoke:", StringComparison.Ordinal));
        Assert.True(lastValidation >= 0 && lastRevocation > lastValidation);
        var proof = JsonDocument.Parse((await CurrentOperation(operation.Id)).ProviderEvidenceJson!).RootElement;
        Assert.True(proof.GetProperty("repositoryCredentialRevoked").GetBoolean());
        Assert.False(proof.GetProperty("deleteCommitted").GetBoolean());
        runtime.FailRead = true;
        runtime.FailReceipt = true;
        var calls = runtime.Actions.Count;
        await Hop("delete");
        Assert.Equal(calls, runtime.Actions.Count);
        Assert.Equal(0, cloud.Deletes);
        await Hop("delete-confirm");
        Assert.Equal(1, cloud.Deletes);
    }

    [Theory]
    [InlineData("revoke")]
    [InlineData("receipt")]
    [InlineData("missing")]
    [InlineData("openbao")]
    public async Task UnconfirmedFinalRetirementNeverCommitsComputeDeletion(string failure)
    {
        var (_, vm, operation) = await SeedStop("quiesce", ephemeral: true);
        await EnableGitHubCredentials(vm);
        runtime.Phase = "Frozen"; runtime.WorkBranch = vm.WorkBranch!;
        await Hop("delete-intent");
        runtime.Actions.Clear();
        runtime.FailReceipt = failure == "receipt";
        if (failure == "missing") runtime.Credential = null;
        if (failure == "revoke")
            github.BeforeRevoke = token =>
            {
                if (runtime.Actions.Contains("receipt-validate")) github.FailToken = token;
                return Task.CompletedTask;
            };
        if (failure == "openbao")
        {
            var tracked = await db.DevelopmentWorkspaceVms.SingleAsync(x => x.Id == vm.Id);
            tracked.RepositoryCredentialRef = JsonSerializer.Serialize(new StoredSecretReference("openbao", "external", "1"));
            // Explicit discard bypasses Git-save, never credential retirement.
            tracked.GitSavedOperationId = null;
            await db.SaveChangesAsync();
        }
        if (failure == "missing")
        {
            var tracked = await db.DevelopmentWorkspaceVms.SingleAsync(x => x.Id == vm.Id);
            tracked.GitSavedOperationId = null;
            await db.SaveChangesAsync();
        }
        await Hop("delete-intent");
        var proof = JsonDocument.Parse((await CurrentOperation(operation.Id)).ProviderEvidenceJson!).RootElement;
        Assert.False(proof.GetProperty("deleteCommitted").GetBoolean());
        Assert.False(proof.GetProperty("repositoryCredentialRevoked").GetBoolean());
        Assert.True((await CurrentVm(vm.Id)).ComputeReserved);
        Assert.Equal(0, cloud.Deletes);
        if (failure == "receipt") Assert.DoesNotContain(runtime.Actions, x =>
            x.StartsWith("revoke:", StringComparison.Ordinal) && runtime.Actions.IndexOf(x) > runtime.Actions.IndexOf("receipt-validate"));
    }

    [Fact]
    public async Task LostRetirementCheckpointRetriesWithFreshGitValidationAndAlreadyRevokedToken()
    {
        var (_, vm, operation) = await SeedStop("quiesce", ephemeral: true);
        await EnableGitHubCredentials(vm);
        runtime.Phase = "Frozen"; runtime.WorkBranch = vm.WorkBranch!;
        await Hop("delete-intent");
        github.BeforeRevoke = token =>
        {
            if (runtime.Actions.Contains("receipt-validate"))
            {
                clock.Advance(TimeSpan.FromSeconds(121));
                github.BeforeRevoke = null;
            }
            return Task.CompletedTask;
        };
        await Hop("delete-intent");
        Assert.False(JsonDocument.Parse((await CurrentOperation(operation.Id)).ProviderEvidenceJson!)
            .RootElement.GetProperty("repositoryCredentialRevoked").GetBoolean());
        Assert.Equal(0, cloud.Deletes);
        runtime.Actions.Clear();
        await Hop("commit-delete");
        Assert.Contains("already-revoked:new-token-2", runtime.Actions);
        Assert.Contains("receipt-validate", runtime.Actions);
        Assert.True(runtime.Actions.IndexOf("receipt-validate") < runtime.Actions.IndexOf("revoke:new-token-3"));
        Assert.Equal(0, cloud.Deletes);
    }

    private async Task EnableGitHubCredentials(DevelopmentWorkspaceVm vm)
    {
        policy.Repositories[0].GitHubConnectionId = "connection";
        using var rsa = RSA.Create(2048);
        secrets.Add("app", JsonSerializer.Serialize(new GitHubAppCredentials(42, "fixture", 7, "fixture-owner",
            "Organization", rsa.ExportRSAPrivateKeyPem(), "webhook", "client", "secret")));
        db.GitHubAppConnections.Add(new()
        {
            Id = "connection", OrganizationId = "org", Status = "connected", AppId = 42, OwnerId = 7,
            OwnerLogin = "fixture-owner", OwnerType = "Organization", InstallationId = 900,
            LastVerifiedAt = clock.GetUtcNow(), SecretProvider = "openbao", SecretPath = "app", SecretVersion = "1"
        });
        var tracked = await db.DevelopmentWorkspaceVms.SingleAsync(x => x.Id == vm.Id);
        tracked.RepositoryCredentialRef = JsonSerializer.Serialize(new StoredSecretReference("github-app", "connection", vm.Repository));
        runtime.Credential = JsonSerializer.SerializeToElement(new
            { origin = vm.Repository, username = "x-access-token", password = "old-token", expiresAt = clock.GetUtcNow().AddMinutes(30).ToUnixTimeSeconds() });
        github.ExpiresAt = clock.GetUtcNow().AddMinutes(50);
        github.Actions = runtime.Actions;
        await db.SaveChangesAsync();
    }

    private async Task<(DevelopmentWorkspaceVm Vm, DevelopmentWorkspaceOperation Operation)> SeedRecovery(string step)
    {
        var (workspace, vm, previous) = await Seed(step, ephemeral: true);
        previous.Status = "completed";
        var operation = new DevelopmentWorkspaceOperation
        {
            Id = "recovery-start", WorkspaceId = workspace.Id, VmId = vm.Id, Generation = 2,
            Kind = "start", Step = step, PlanId = previous.PlanId, ProviderAccountId = previous.ProviderAccountId,
            Region = previous.Region, Sku = previous.Sku, ImageId = previous.ImageId,
            ProviderImage = previous.ProviderImage, ImageManifestSha256 = previous.ImageManifestSha256,
            ComputeHourlyRate = previous.ComputeHourlyRate, CreatedAt = clock.GetUtcNow(), UpdatedAt = clock.GetUtcNow()
        };
        db.DevelopmentWorkspaceOperations.Add(operation);
        vm.Generation = 2; vm.SshHostKeyGeneration = 2; vm.WorkBranch = $"workspaces/{vm.Id}/g2";
        vm.OperationId = vm.AllocationOperationId = operation.Id;
        return (vm, operation);
    }

    private async Task<(DevelopmentWorkspace Workspace, DevelopmentWorkspaceVm Vm, DevelopmentWorkspaceOperation Operation)> Seed(string step, bool ephemeral = false)
    {
        var workspace = await lifecycle.CreateAsync(new("org", "Worker fixture", "image", "standard", "plan", 20, "create", ExternalStorage: true), "actor", default);
        workspace = ephemeral
            ? await lifecycle.LaunchEphemeralAsync(workspace.Id, "org", new("image", "standard", "plan",
                "https://github.com/fixture-owner/project.git", "refs/heads/main", new('b', 40), true, true, "ephemeral"), "actor", default)
            : await lifecycle.StartAsync(workspace.Id, "org", default);
        var vm = workspace.Vms.Single(x => x.Kind == (ephemeral ? "ephemeral" : "primary"));
        var operation = await db.DevelopmentWorkspaceOperations.SingleAsync(x => x.Id == vm.OperationId);
        operation.Step = step;
        var bootstrap = new WorkspaceBootstrapSecret("synthetic-private-key", "ssh-rsa synthetic-host-key",
            "SHA256:" + new string('a', 43), "synthetic-enrollment-token");
        vm.SshBootstrapSecretRef = secrets.Add("bootstrap", JsonSerializer.Serialize(bootstrap, Json));
        vm.RuntimeCredentialRef = secrets.Add("t3", new string('t', 48));
        vm.RuntimeTokenExpiresAt = clock.GetUtcNow().AddMinutes(30);
        vm.SshHostKeyGeneration = 1; vm.SshHostKeyFingerprint = bootstrap.HostFingerprint;
        vm.ProviderFirewallId = "firewall-owned";
        vm.LastHeartbeatAt = clock.GetUtcNow(); vm.LastActivityAt = clock.GetUtcNow();
        if (!ephemeral)
        {
            workspace.ProviderVolumeId = "volume-retained"; workspace.VolumeFilesystemUuid = "filesystem-retained";
            workspace.VolumeStatus = "mounted"; workspace.VolumeAttachedVmId = vm.Id;
            cloud.Volume = new("volume-retained", "retained", 20, "nbg1", "server-owned", "ext4", "/dev/disk/by-id/owned",
                VolumeLabels(workspace));
        }
        await db.SaveChangesAsync();
        cloud.NextLabels = ComputeLabels(workspace, vm);
        return (workspace, vm, operation);
    }

    [Theory]
    [InlineData(true, true, "format:virtio-volume-retained")]
    [InlineData(true, false, "probe:virtio-volume-retained")]
    [InlineData(false, false, "probe:scsi-0HC_Volume_volume-retained")]
    public async Task MountFormatsOnlyARawVolumeThisOperationCreated(bool formatInGuest, bool newVolume, string expected)
    {
        var (workspace, vm, operation) = await Seed("mount");
        vm.ProviderServerId = "server-owned"; vm.IpAddress = "198.51.100.10";
        if (newVolume) workspace.VolumeFilesystemUuid = null;
        operation.ProviderEvidenceJson = JsonSerializer.Serialize(new { newVolume }, Json);
        await db.SaveChangesAsync();
        cloud.FormatInGuest = formatInGuest;
        if (formatInGuest) cloud.Volume = cloud.Volume! with { Filesystem = null };
        runtime.VolumeFilesystemUuid = "filesystem-retained";

        Assert.True(await Processor().ProcessNextAsync(default));

        Assert.Equal([expected], runtime.VolumeCalls);
        var saved = await db.DevelopmentWorkspaceOperations.AsNoTracking().SingleAsync(x => x.Id == operation.Id);
        Assert.Equal("bootstrap", saved.Step);
        Assert.Equal(expected.Split(':')[1], JsonDocument.Parse(saved.ProviderEvidenceJson!).RootElement.GetProperty("volumeDeviceId").GetString());
        Assert.Equal("filesystem-retained", (await db.DevelopmentWorkspaces.AsNoTracking().SingleAsync(x => x.Id == workspace.Id)).VolumeFilesystemUuid);
    }

    [Fact]
    public async Task MountRefusesAProviderVolumeWithoutFilesystemWhenTheProviderFormatsVolumes()
    {
        var (_, vm, operation) = await Seed("mount");
        vm.ProviderServerId = "server-owned"; vm.IpAddress = "198.51.100.10";
        await db.SaveChangesAsync();
        cloud.Volume = cloud.Volume! with { Filesystem = null };
        runtime.VolumeFilesystemUuid = "filesystem-retained";

        Assert.True(await Processor().ProcessNextAsync(default));

        Assert.Empty(runtime.VolumeCalls);
        var blocked = await CurrentVm(vm.Id);
        Assert.Equal("workspace_reconciliation_required", blocked.ErrorCode);
        Assert.Contains("Retained volume refused: the provider reports no ext4 filesystem", blocked.ErrorMessage);
        var saved = await db.DevelopmentWorkspaceOperations.AsNoTracking().SingleAsync(x => x.Id == operation.Id);
        Assert.Equal(("mount", "failed"), (saved.Step, saved.Status));
    }

    [Theory]
    [InlineData(false, "Existing ext4 required", "probe:virtio-volume-retained", "failed")]
    [InlineData(true, "Refusing to format a volume that already has a signature", "format:virtio-volume-retained", "failed")]
    [InlineData(true, "A volume format is still in progress; retry later", "format:virtio-volume-retained", "pending")]
    public async Task MountEndsTheStartOnlyForADeterministicGuestVolumeRefusal(bool newVolume, string reason, string call, string status)
    {
        var (workspace, vm, operation) = await Seed("mount");
        vm.ProviderServerId = "server-owned"; vm.IpAddress = "198.51.100.10";
        if (newVolume) workspace.VolumeFilesystemUuid = null;
        operation.ProviderEvidenceJson = JsonSerializer.Serialize(new { newVolume }, Json);
        await db.SaveChangesAsync();
        cloud.FormatInGuest = true;
        cloud.Volume = cloud.Volume! with { Filesystem = null };
        runtime.VolumeFilesystemUuid = "filesystem-retained";
        runtime.VolumeRefusal = reason;

        Assert.True(await Processor().ProcessNextAsync(default));

        Assert.Equal([call], runtime.VolumeCalls);
        var saved = await db.DevelopmentWorkspaceOperations.AsNoTracking().SingleAsync(x => x.Id == operation.Id);
        Assert.Equal(("mount", status), (saved.Step, saved.Status));
        var message = (await CurrentVm(vm.Id)).ErrorMessage!;
        Assert.Equal(status == "failed", message.Contains("Retained volume refused:"));
        Assert.DoesNotContain(reason, message);
    }

    [Fact]
    public async Task HeartbeatStoresOnlyValidatedResourceSamplesForTheCurrentGeneration()
    {
        var (_, vm, _) = await Seed("session");
        vm.ProviderServerId = "server-owned"; vm.IpAddress = "198.51.100.10";
        await db.SaveChangesAsync();
        runtime.Capabilities = ["resources-v1", "disk-usage-v1", "directory-delete-v1", "unknown-capability"];
        runtime.Resources = ResourceSample(vm.Id, 1, utilization: 12.5);

        Assert.True(await Processor().ProcessNextAsync(default));

        var stored = await CurrentVm(vm.Id);
        Assert.Equal("directory-delete-v1,disk-usage-v1,resources-v1", stored.RuntimeCapabilities);
        var resources = lifecycle.ToVmResponse(stored).Resources!;
        Assert.Equal("current", resources.State);
        Assert.Equal(12.5, resources.Cpu!.UtilizationPercent);
        Assert.Equal(["/", "/workspace"], resources.Filesystems.Single().Paths);
        Assert.True(resources.DiskUsageSupported && resources.DirectoryDeletionSupported);

        var status = JsonSerializer.SerializeToElement(new { resources = ResourceSample("vm_other", 1, utilization: 12.5) }, Json);
        Assert.Null(DevelopmentWorkspaceService.NormalizeResourceSample(status, vm.Id, 1, clock.GetUtcNow()));
        status = JsonSerializer.SerializeToElement(new { resources = ResourceSample(vm.Id, 1, utilization: 140) }, Json);
        Assert.Null(DevelopmentWorkspaceService.NormalizeResourceSample(status, vm.Id, 1, clock.GetUtcNow()));

        clock.Advance(TimeSpan.FromMinutes(3));
        Assert.Equal("stale", lifecycle.ToVmResponse(await CurrentVm(vm.Id)).Resources!.State);
    }

    [Fact]
    public async Task HeartbeatRecordsLocalCheckoutCheckpointFreshnessForTheApi()
    {
        var (workspace, vm, _) = await Seed("session");
        vm.ProviderServerId = "server-owned"; vm.IpAddress = "198.51.100.10";
        workspace.StorageLayout = 2;
        await db.SaveChangesAsync();
        double Seconds(TimeSpan ago) => (clock.GetUtcNow() - ago).ToUnixTimeMilliseconds() / 1000.0;
        var saved = Seconds(TimeSpan.FromMinutes(2));
        runtime.CheckpointStatus = new { state = "Fresh", completedAt = saved, intervalSeconds = 300 };
        Assert.True(await Processor().ProcessNextAsync(default));
        var response = lifecycle.ToResponse((await lifecycle.GetAsync(workspace.Id, "org", default))!);
        Assert.Equal((2, "Fresh"), (response.StorageLayout, response.CheckpointStatus));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds((long)(saved * 1000)), response.LastCheckpointAt);

        // A failed save keeps the last good checkpoint time; an older report never moves it back.
        runtime.CheckpointStatus = new { state = "Failed", completedAt = Seconds(TimeSpan.FromHours(1)),
            reason = "Checkpoint destination is full" };
        await Processor().MonitorVmAsync(await CurrentVm(vm.Id), default);
        var stored = await CurrentWorkspace(workspace.Id);
        Assert.Equal(("Failed", response.LastCheckpointAt), (stored.CheckpointStatus, stored.LastCheckpointAt));

        // An unavailable volume is visible without moving the last successful checkpoint time.
        runtime.CheckpointStatus = new { state = "Unavailable" };
        await Processor().MonitorVmAsync(await CurrentVm(vm.Id), default);
        stored = await CurrentWorkspace(workspace.Id);
        Assert.Equal(("Unavailable", response.LastCheckpointAt), (stored.CheckpointStatus, stored.LastCheckpointAt));

        // A guest clock slightly ahead is clamped to the worker's time.
        runtime.CheckpointStatus = new { state = "Fresh", completedAt = Seconds(TimeSpan.FromMinutes(-2)) };
        await Processor().MonitorVmAsync(await CurrentVm(vm.Id), default);
        stored = await CurrentWorkspace(workspace.Id);
        Assert.Equal(("Fresh", clock.GetUtcNow()), (stored.CheckpointStatus, stored.LastCheckpointAt));
    }

    [Fact]
    public async Task HeartbeatIgnoresCheckpointReportsForCheckoutsOnTheRetainedVolume()
    {
        var (workspace, vm, _) = await Seed("session");
        workspace.StorageLayout = 1;
        vm.ProviderServerId = "server-owned"; vm.IpAddress = "198.51.100.10";
        await db.SaveChangesAsync();
        runtime.CheckpointStatus = new { state = "Fresh", completedAt = clock.GetUtcNow().ToUnixTimeMilliseconds() / 1000.0 };
        Assert.True(await Processor().ProcessNextAsync(default));
        var response = lifecycle.ToResponse((await lifecycle.GetAsync(workspace.Id, "org", default))!);
        Assert.Equal((1, null, null), (response.StorageLayout, response.CheckpointStatus, response.LastCheckpointAt));
    }

    [Fact]
    public void ResourceSamplesKeepStorageTierRolesAndScratchBindMountCounts()
    {
        var observedAt = clock.GetUtcNow().ToUnixTimeMilliseconds() / 1000.0;
        object Sample(int scratchMounts) => new
        {
            resources = new
            {
                schemaVersion = 1, vmId = "vm-a", generation = 1, observedAt,
                filesystems = new object[]
                {
                    new { paths = new[] { "/" }, roles = new[] { "system", "scratch", "bogus" }, totalBytes = 40L << 30,
                        freeBytes = 30L << 30, availableBytes = 28L << 30, nestedMountsExcluded = 0, scratchBindMounts = 0 },
                    new { paths = new[] { "/workspace" }, roles = new[] { "workspace" }, totalBytes = 100L << 30,
                        freeBytes = 60L << 30, availableBytes = 55L << 30, nestedMountsExcluded = 1, scratchBindMounts = scratchMounts },
                },
                unavailable = new Dictionary<string, string> { ["filesystems.scratch"] = "separate_device" }
            }
        };
        var stored = DevelopmentWorkspaceService.NormalizeResourceSample(
            JsonSerializer.SerializeToElement(Sample(3), Json), "vm-a", 1, clock.GetUtcNow())!;
        using var document = JsonDocument.Parse(stored);
        var filesystems = document.RootElement.GetProperty("filesystems");
        Assert.Equal(["system", "scratch"], filesystems[0].GetProperty("roles").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(3, filesystems[1].GetProperty("scratchBindMounts").GetInt32());
        Assert.Equal("separate_device", document.RootElement.GetProperty("unavailable").GetProperty("filesystems.scratch").GetString());
        Assert.Null(DevelopmentWorkspaceService.NormalizeResourceSample(
            JsonSerializer.SerializeToElement(Sample(-1), Json), "vm-a", 1, clock.GetUtcNow()));
    }

    [Fact]
    public async Task OldImagesReportResourcesAsUnsupportedAndRejectFolderJobs()
    {
        var (workspace, vm) = await SeedFilesystemReady(capabilities: "");
        Assert.Equal("unsupported", lifecycle.ToVmResponse(await CurrentVm(vm.Id)).Resources!.State);
        var error = await Assert.ThrowsAsync<DevelopmentWorkspaceException>(() => lifecycle.StartDiskUsageScanAsync(
            workspace.Id, "org", vm.Id, new(1, "scan-key-0001"), "actor", default));
        Assert.Equal("workspace_disk_usage_unsupported", error.Code);
    }

    [Fact]
    public async Task ConfirmedFolderDeletionUsesMeasuredIdentityAndNeverRelaunchesAfterALostReply()
    {
        var (workspace, vm) = await SeedFilesystemReady();
        var root = await lifecycle.StartDiskUsageScanAsync(workspace.Id, "org", vm.Id, new(1, "scan-key-0001"), "actor", default);
        Assert.Equal(root.Id, (await lifecycle.StartDiskUsageScanAsync(workspace.Id, "org", vm.Id, new(1, "scan-key-0001"), "actor", default)).Id);
        await Assert.ThrowsAsync<DevelopmentWorkspaceException>(() => lifecycle.StartDiskUsageScanAsync(
            workspace.Id, "org", vm.Id, new(1, "scan-key-0002"), "actor", default));
        runtime.FilesystemResult = ScanResult([], 11, 22, ("repos", 900L, true, false), ("lost+found", 0L, false, false));
        await Processor().FilesystemNextAsync(default);
        var start = runtime.FilesystemRequests.Single();
        Assert.Equal("scan", start.GetProperty("mode").GetString());
        Assert.Equal(JsonValueKind.Null, start.GetProperty("expect").ValueKind);
        var scanned = lifecycle.ToFilesystemJobResponse(await lifecycle.GetFilesystemJobAsync(workspace.Id, "org", vm.Id, root.Id, default));
        Assert.Equal("succeeded", scanned.State);
        Assert.Null(scanned.DiskUsage!.Entries.Single(x => x.Name == "lost+found").TargetToken);
        var repos = scanned.DiskUsage.Entries.Single(x => x.Name == "repos");
        Assert.Equal("/workspace/repos", repos.Path);
        Assert.False(repos.CanDelete);
        Assert.Equal("protected_path", repos.ProtectedReason);
        await Assert.ThrowsAsync<DevelopmentWorkspaceException>(() => lifecycle.StartDirectoryDeletionAsync(workspace.Id, "org", vm.Id,
            new(1, repos.TargetToken!, "/workspace/repos", true, "delete-key-01"), "actor", default));

        runtime.FilesystemResult = null;
        var nested = await lifecycle.StartDiskUsageScanAsync(workspace.Id, "org", vm.Id, new(1, "scan-key-0003", repos.TargetToken), "actor", default);
        await Processor().FilesystemNextAsync(default);
        Assert.Equal(33, runtime.FilesystemRequests[^1].GetProperty("expect").GetProperty("ino").GetInt64());
        runtime.FilesystemResult = ScanResult(["repos"], 11, 33, ("project", 700L, true, true));
        await Processor().FilesystemNextAsync(default);
        Assert.Equal("fs-job-status", runtime.Actions[^1]);
        var project = lifecycle.ToFilesystemJobResponse(await lifecycle.GetFilesystemJobAsync(workspace.Id, "org", vm.Id, nested.Id, default))
            .DiskUsage!.Entries.Single();
        Assert.True(project.CanDelete);

        foreach (var (confirmation, acknowledged, code) in new[]
                 {
                     ("/workspace/repos/Project", true, "workspace_deletion_confirmation_mismatch"),
                     ("/workspace/repos/project", false, "workspace_deletion_not_acknowledged")
                 })
        {
            var refused = await Assert.ThrowsAsync<DevelopmentWorkspaceException>(() => lifecycle.StartDirectoryDeletionAsync(
                workspace.Id, "org", vm.Id, new(1, project.TargetToken!, confirmation, acknowledged, "delete-key-" + code.Length), "actor", default));
            Assert.Equal(code, refused.Code);
        }
        var forged = await Assert.ThrowsAsync<DevelopmentWorkspaceException>(() => lifecycle.StartDirectoryDeletionAsync(workspace.Id, "org",
            vm.Id, new(1, nested.Id + ".forged", "/workspace/repos/project", true, "delete-key-02"), "actor", default));
        Assert.Equal("workspace_folder_selection_expired", forged.Code);

        var deletion = await lifecycle.StartDirectoryDeletionAsync(workspace.Id, "org", vm.Id,
            new(1, project.TargetToken!, "/workspace/repos/project", true, "delete-key-03"), "actor", default);
        Assert.Equal(deletion.Id, (await lifecycle.StartDirectoryDeletionAsync(workspace.Id, "org", vm.Id,
            new(1, project.TargetToken!, "/workspace/repos/project", true, "delete-key-03"), "actor", default)).Id);
        runtime.FilesystemResult = null;
        runtime.FailFilesystemStart = true;
        await Processor().FilesystemNextAsync(default);
        runtime.FailFilesystemStart = false;
        runtime.FilesystemResult = new
        {
            schemaVersion = 1, mode = "delete", policyVersion = 1, path = new[] { "repos", "project" }, outcome = "succeeded",
            removedEntries = 12, removedBytes = 700, limitReached = (string?)null, errors = new { }
        };
        await Processor().FilesystemNextAsync(default);

        var deleteRequest = runtime.FilesystemRequests[^2];
        Assert.Equal("delete", deleteRequest.GetProperty("mode").GetString());
        Assert.Equal(["repos", "project"], deleteRequest.GetProperty("path").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(44, deleteRequest.GetProperty("expect").GetProperty("ino").GetInt64());
        Assert.Equal(1, runtime.FilesystemRequests.Count(x => x.GetProperty("jobId").GetString() == deletion.Id
            && x.TryGetProperty("mode", out _)));
        var done = lifecycle.ToFilesystemJobResponse(await lifecycle.GetFilesystemJobAsync(workspace.Id, "org", vm.Id, deletion.Id, default));
        Assert.Equal("succeeded", done.State);
        Assert.Equal(700, done.Deletion!.RemovedBytes);
        var invalidated = await Assert.ThrowsAsync<DevelopmentWorkspaceException>(() => lifecycle.StartDiskUsageScanAsync(
            workspace.Id, "org", vm.Id, new(1, "scan-key-0005", project.TargetToken), "actor", default));
        Assert.Equal("workspace_folder_selection_expired", invalidated.Code);
        var audit = await db.AuditEvents.AsNoTracking().Where(x => x.Action.StartsWith("development_workspace.folder_deletion"))
            .Select(x => x.Action).ToListAsync();
        Assert.Equal(["development_workspace.folder_deletion_completed", "development_workspace.folder_deletion_requested"], audit.Order());

        clock.Advance(TimeSpan.FromMinutes(6));
        var expired = await Assert.ThrowsAsync<DevelopmentWorkspaceException>(() => lifecycle.StartDiskUsageScanAsync(
            workspace.Id, "org", vm.Id, new(1, "scan-key-0004", repos.TargetToken), "actor", default));
        Assert.Equal("workspace_folder_selection_expired", expired.Code);
        clock.Advance(TimeSpan.FromDays(1));
        await Processor().FilesystemNextAsync(default);
        Assert.Equal([deletion.Id], await db.DevelopmentWorkspaceFilesystemJobs.AsNoTracking().Select(x => x.Id).ToListAsync());
    }

    [Theory]
    [InlineData("checkout_in_use", "Close processes using this checkout before deleting it.", false)]
    [InlineData("scratch_delete_unsupported", "This image cannot safely prepare this checkout for deletion. No checkout files were deleted.", false)]
    [InlineData("mount_busy", "A checkout mount is busy. Finish work and fetch folder sizes again before retrying.", false)]
    [InlineData("mount_busy", "A checkout mount is busy. Finish work and fetch folder sizes again before retrying.", true)]
    [InlineData("cancelled", "Cancelled.", false)]
    public async Task CheckoutPreparationRefusalsRemainActionableAndNeverReportDeletionSuccess(string code, string message, bool detailed)
    {
        var (workspace, vm) = await SeedFilesystemReady();
        var root = await lifecycle.StartDiskUsageScanAsync(workspace.Id, "org", vm.Id, new(1, "scan-root-0001"), "actor", default);
        runtime.FilesystemResult = ScanResult([], 11, 22, ("repos", 900L, true, false));
        await Processor().FilesystemNextAsync(default);
        var repos = lifecycle.ToFilesystemJobResponse(await lifecycle.GetFilesystemJobAsync(workspace.Id, "org", vm.Id, root.Id, default))
            .DiskUsage!.Entries.Single();
        var nested = await lifecycle.StartDiskUsageScanAsync(workspace.Id, "org", vm.Id,
            new(1, "scan-repos-0001", repos.TargetToken), "actor", default);
        runtime.FilesystemResult = ScanResult(["repos"], 11, 33, ("project", 700L, true, true));
        await Processor().FilesystemNextAsync(default);
        var project = lifecycle.ToFilesystemJobResponse(await lifecycle.GetFilesystemJobAsync(workspace.Id, "org", vm.Id, nested.Id, default))
            .DiskUsage!.Entries.Single();
        var deletion = await lifecycle.StartDirectoryDeletionAsync(workspace.Id, "org", vm.Id,
            new(1, project.TargetToken!, project.Path, true, "delete-checkout-0001"), "actor", default);
        runtime.FilesystemResult = detailed
            ? new { schemaVersion = 1, mode = "delete", path = new[] { "repos", "project" }, outcome = "failed",
                removedEntries = 0, removedBytes = 0, errors = new Dictionary<string, int> { [code] = 1 } }
            : new { schemaVersion = 1, refused = code };
        await Processor().FilesystemNextAsync(default);
        var result = lifecycle.ToFilesystemJobResponse(await lifecycle.GetFilesystemJobAsync(workspace.Id, "org", vm.Id, deletion.Id, default));
        Assert.Equal(code == "cancelled" ? "cancelled" : "failed", result.State);
        Assert.Equal(code, result.ErrorCode);
        Assert.Equal(message, result.ErrorMessage);
        if (detailed) Assert.Equal(1, result.Deletion!.Errors[code]);
        else Assert.Null(result.Deletion);
    }

    [Fact]
    public async Task UnconfirmedCheckoutReleaseKeepsMeasuredRemovalWithoutReportingSuccess()
    {
        var (workspace, vm) = await SeedFilesystemReady();
        var root = await lifecycle.StartDiskUsageScanAsync(workspace.Id, "org", vm.Id, new(1, "scan-root-0001"), "actor", default);
        runtime.FilesystemResult = ScanResult([], 11, 22, ("repos", 900L, true, false));
        await Processor().FilesystemNextAsync(default);
        var repos = lifecycle.ToFilesystemJobResponse(await lifecycle.GetFilesystemJobAsync(workspace.Id, "org", vm.Id, root.Id, default))
            .DiskUsage!.Entries.Single();
        var nested = await lifecycle.StartDiskUsageScanAsync(workspace.Id, "org", vm.Id,
            new(1, "scan-repos-0001", repos.TargetToken), "actor", default);
        runtime.FilesystemResult = ScanResult(["repos"], 11, 33, ("project", 700L, true, true));
        await Processor().FilesystemNextAsync(default);
        var project = lifecycle.ToFilesystemJobResponse(await lifecycle.GetFilesystemJobAsync(workspace.Id, "org", vm.Id, nested.Id, default))
            .DiskUsage!.Entries.Single();
        var deletion = await lifecycle.StartDirectoryDeletionAsync(workspace.Id, "org", vm.Id,
            new(1, project.TargetToken!, project.Path, true, "delete-release-0001"), "actor", default);
        runtime.FilesystemResult = new
        {
            schemaVersion = 1, mode = "delete", path = new[] { "repos", "project" }, outcome = "partially_deleted",
            removedEntries = 12, removedBytes = 700, remountSuppressed = true,
            errors = new Dictionary<string, int> { ["inhibition_unknown"] = 1 }
        };
        await Processor().FilesystemNextAsync(default);
        var result = lifecycle.ToFilesystemJobResponse(await lifecycle.GetFilesystemJobAsync(workspace.Id, "org", vm.Id, deletion.Id, default));
        Assert.Equal("partially_deleted", result.State);
        Assert.Equal("inhibition_unknown", result.ErrorCode);
        Assert.Equal("The folder's files were removed, but releasing its build output mounts could not be confirmed. "
            + "Restart the dev environment before cloning into this path again.", result.ErrorMessage);
        Assert.Equal((12L, 700L, 1), (result.Deletion!.RemovedEntries, result.Deletion.RemovedBytes, result.Deletion.Errors["inhibition_unknown"]));
        var audit = JsonDocument.Parse((await db.AuditEvents.AsNoTracking()
            .SingleAsync(x => x.Action == "development_workspace.folder_deletion_completed")).Details!).RootElement;
        Assert.Equal(("partially_deleted", "inhibition_unknown", 700L),
            (audit.GetProperty("outcome").GetString(), audit.GetProperty("errorCode").GetString(), audit.GetProperty("removedBytes").GetInt64()));
    }

    [Fact]
    public async Task StoppingTheDevEnvironmentEndsRunningFolderJobsWithoutGuessingDeletionOutcomes()
    {
        var (workspace, vm) = await SeedFilesystemReady();
        var scan = await lifecycle.StartDiskUsageScanAsync(workspace.Id, "org", vm.Id, new(1, "scan-key-0001"), "actor", default);
        await Processor().FilesystemNextAsync(default);
        var cancelled = await lifecycle.CancelFilesystemJobAsync(workspace.Id, "org", vm.Id, scan.Id, default);
        Assert.True(cancelled.CancelRequested);
        await Processor().FilesystemNextAsync(default);
        Assert.Equal("fs-job-cancel", runtime.Actions[^1]);

        var stored = await db.DevelopmentWorkspaceVms.SingleAsync(x => x.Id == vm.Id);
        stored.Phase = "draining"; stored.DesiredState = "stopped";
        await db.SaveChangesAsync();
        await Processor().FilesystemNextAsync(default);
        var job = lifecycle.ToFilesystemJobResponse(await lifecycle.GetFilesystemJobAsync(workspace.Id, "org", vm.Id, scan.Id, default));
        Assert.Equal("failed", job.State);
        Assert.Equal("dev_environment_stopped", job.ErrorCode);
    }

    private async Task<(DevelopmentWorkspace Workspace, DevelopmentWorkspaceVm Vm)> SeedFilesystemReady(
        string capabilities = "directory-delete-v1,disk-usage-v1,resources-v1")
    {
        var (workspace, vm, start) = await Seed("ready");
        vm.Phase = "ready"; vm.ProviderServerId = "server-owned"; vm.IpAddress = "198.51.100.10"; vm.GatewayReady = true;
        start.Status = "completed";
        vm.RuntimeCapabilities = capabilities; vm.ResourceSampleGeneration = 1; vm.ResourceSampleReceivedAt = clock.GetUtcNow();
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (workspace, vm);
    }

    private object ResourceSample(string vmId, long generation, double utilization) => new
    {
        schemaVersion = 1, vmId, generation, observedAt = clock.GetUtcNow().ToUnixTimeMilliseconds() / 1000.0,
        cpu = new { logicalCount = 4, utilizationPercent = utilization, windowSeconds = 30.0 },
        memory = new { totalBytes = 8L << 30, availableBytes = 6L << 30 },
        filesystems = new[] { new { paths = new[] { "/", "/workspace" }, totalBytes = 40L << 30, freeBytes = 30L << 30,
            availableBytes = 28L << 30, inodesTotal = 1000L, inodesAvailable = 900L, nestedMountsExcluded = 0 } },
        unavailable = new { }
    };

    private static object ScanResult(string[] path, long dev, long ino, params (string Name, long Bytes, bool Selectable, bool Deletable)[] entries) => new
    {
        schemaVersion = 1, mode = "scan", policyVersion = 1, path, target = new { dev, ino, uid = 2000 }, complete = true,
        limitReached = (string?)null, totalBytes = entries.Sum(x => x.Bytes), filesHereBytes = 0, omittedEntries = 0, omittedBytes = 0,
        scannedEntries = entries.Length, hardLinksApproximate = false, errors = new { }, elapsedSeconds = 0.1,
        entries = entries.Select(x => new
        {
            name = x.Name, bytes = x.Bytes, state = "complete", errors = Array.Empty<string>(), selectable = x.Selectable,
            deletable = x.Deletable, uid = 2000, dev, ino = ino + 11
        }).ToArray()
    };

    private async Task<(DevelopmentWorkspace Workspace, DevelopmentWorkspaceVm Vm, DevelopmentWorkspaceOperation Operation)> SeedStop(string step, bool ephemeral = false)
    {
        var (workspace, vm, start) = await Seed("ready", ephemeral);
        vm.Phase = "ready"; vm.ProviderServerId = "server-owned"; vm.ProviderIpId = "ip-owned";
        vm.IpAddress = "198.51.100.10"; vm.GatewayReady = true; vm.EnrolledAt = clock.GetUtcNow();
        start.Status = "completed";
        cloud.Servers["server-owned"] = cloud.Server(cloud.NextLabels);
        await db.SaveChangesAsync();
        workspace = await lifecycle.StopVmAsync(workspace.Id, "org", vm.Id, 1, default);
        vm = workspace.Vms.Single(x => x.Id == vm.Id);
        var stop = await db.DevelopmentWorkspaceOperations.SingleAsync(x => x.Id == vm.OperationId);
        stop.Step = step;
        stop.ProviderEvidenceJson = JsonSerializer.Serialize(new
            { gatewayRevokedAt = clock.GetUtcNow().AddSeconds(-76), t3SnapshotSequence = 7 }, Json);
        db.DevelopmentWorkspaceGatewayRoutes.Add(new() { Id = "t3-route", OrganizationId = "org", WorkspaceId = workspace.Id,
            VmId = vm.Id, Generation = 1, LoopbackPort = tunnels.Port, RegisteredAt = clock.GetUtcNow(),
            ExpiresAt = clock.GetUtcNow().AddMinutes(30), T3CredentialReference = vm.RuntimeCredentialRef });
        db.DevelopmentWorkspaceGatewaySessions.Add(new() { Id = "t3-session", OrganizationId = "org", WorkspaceId = workspace.Id,
            VmId = vm.Id, Generation = 1, LaunchDigest = "synthetic-launch-digest", SessionDigest = "synthetic-session-digest",
            LaunchExpiresAt = clock.GetUtcNow().AddMinutes(1), SessionExpiresAt = clock.GetUtcNow().AddMinutes(30) });
        if (!ephemeral)
            runtime.Checkpoint = (target, operationId) =>
                FinalCheckpoint(workspace, target, operationId, target.Generation, workspace.ProviderVolumeId!);
        await db.SaveChangesAsync();
        return (workspace, vm, stop);
    }

    private async Task Hop(string? expectedStep = null)
    {
        Assert.True(await Processor().ProcessNextAsync(default));
        if (expectedStep is not null)
        {
            var operation = await db.DevelopmentWorkspaceOperations.AsNoTracking().SingleAsync(x => x.Kind == "stop" || x.Status != "completed");
            Assert.True(operation.Step == expectedStep, $"Expected {expectedStep}; got {operation.Step}/{operation.Status}/{operation.ErrorCode}.");
        }
    }

    private Task<DevelopmentWorkspaceVm> CurrentVm(string id) =>
        db.DevelopmentWorkspaceVms.AsNoTracking().SingleAsync(x => x.Id == id);
    private Task<DevelopmentWorkspace> CurrentWorkspace(string id) =>
        db.DevelopmentWorkspaces.AsNoTracking().SingleAsync(x => x.Id == id);
    private Task<DevelopmentWorkspaceOperation> CurrentOperation(string id) =>
        db.DevelopmentWorkspaceOperations.AsNoTracking().SingleAsync(x => x.Id == id);
    private static Dictionary<string, string> VolumeLabels(DevelopmentWorkspace workspace) => new()
        { ["managed-by"] = "municode", ["organization"] = workspace.OrganizationId, ["workspace"] = workspace.Id, ["kind"] = "primary" };
    private static Dictionary<string, string> ComputeLabels(DevelopmentWorkspace workspace, DevelopmentWorkspaceVm vm) =>
        new(VolumeLabels(workspace)) { ["kind"] = vm.Kind, ["vm"] = vm.Id, ["generation"] = "1", ["operation"] = vm.AllocationOperationId! };

    public async Task DisposeAsync()
    {
        if (t3 is not null) await t3.DisposeAsync();
        if (services is not null) await services.DisposeAsync();
        if (db is not null) await db.DisposeAsync();
        await connection.DisposeAsync();
    }

    private sealed class FrozenClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan by) => now += by;
    }

    private sealed class FakeTunnels : IWorkspaceTunnelManager
    {
        public int Port { get; set; }
        public int WebSocketConnections { get; set; }
        public List<(int, string)> Requests { get; } = [];
        public List<(string, long)> Removed { get; } = [];
        public Task<int> EnsureAsync(WorkspaceRuntimeTarget target, CancellationToken ct, int remotePort = 3773, string service = "t3")
        { Requests.Add((remotePort, service)); return Task.FromResult(Port); }
        public Task RemoveAsync(string vmId, long generation, CancellationToken ct)
        { Removed.Add((vmId, generation)); return Task.CompletedTask; }
    }

    private sealed class FakeRuntime : IWorkspaceRuntimeTransport
    {
        public Queue<WorkspaceProvisionStatus> ProvisionStatuses { get; } = [];
        public List<(string Directory, string Recipe)> ProvisionStarts { get; } = [];
        public Task<WorkspaceProvisionStatus> GetProvisionStatusAsync(WorkspaceRuntimeTarget target, string recipeSha256, CancellationToken ct) =>
            Task.FromResult(ProvisionStatuses.Dequeue());
        public Task StartProvisioningAsync(WorkspaceRuntimeTarget target, string payloadDirectory, string recipeSha256, CancellationToken ct)
        { ProvisionStarts.Add((payloadDirectory, recipeSha256)); return Task.CompletedTask; }
        public Queue<Exception?> SshConnectResults { get; } = [];
        public List<WorkspaceRuntimeTarget> SshReadinessTargets { get; } = [];
        public Task<bool> CheckSshReadinessAsync(WorkspaceRuntimeTarget target, CancellationToken ct)
        {
            SshReadinessTargets.Add(target);
            var error = SshConnectResults.Count > 0 ? SshConnectResults.Dequeue() : null;
            if (error is null) return Task.FromResult(true);
            if (WorkspaceRuntimeTransport.IsTemporarySshConnectFailure(error)) return Task.FromResult(false);
            throw error;
        }
        public bool ConnectAdmitted { get; set; } = true;
        public bool FailConnectExport { get; set; }
        public int ConnectAdmissionChecks { get; private set; }
        public int ConnectCredentialReads { get; private set; }
        public bool TaskRunning { get; set; }
        public string? Inventory { get; set; } = "IdleCandidate";
        public string? InventoryReason { get; set; }
        public bool ReleaseClearsTerminal { get; set; }
        public bool GitClean { get; set; } = true;
        public string Phase { get; set; } = "Ready";
        public string ReceiptFilesystemUuid { get; set; } = "filesystem-retained";
        public int ReceiptGenerationDelta { get; set; }
        public string WorkBranch { get; set; } = "";
        public string RemoteHead { get; set; } = new('c', 40);
        public string IssuedSessionToken { get; set; } = new string('t', 48);
        public int SessionsIssued { get; private set; }
        public JsonElement? LastStopArguments { get; private set; }
        public JsonElement? Credential { get; set; }
        public bool FailStage { get; set; }
        public bool FailRead { get; set; }
        public bool FailReceipt { get; set; }
        public JsonElement? BootstrapConfiguration { get; private set; }
        public JsonElement? BootstrapResponse { get; set; }
        public int BootstrapCalls { get; private set; }
        public Func<WorkspaceRuntimeTarget, JsonElement, Task>? Enroll { get; set; }
        public bool RecoverySourceChanged { get; set; }
        public List<DevelopmentWorkspaceGitRecoverySource> VerifiedRecoverySources { get; } = [];
        public Dictionary<string, JsonElement> Rejections { get; } = [];
        public Action<string>? BeforeAction { get; set; }
        public List<string> Actions { get; } = [];
        public object? Resources { get; set; }
        public string[]? Capabilities { get; set; }
        public List<JsonElement> FilesystemRequests { get; } = [];
        public object? FilesystemResult { get; set; }
        public bool FailFilesystemStart { get; set; }
        public int QuiesceTimeouts { get; set; }
        public bool LocalOnly { get; set; }
        public bool LoseResumeResponse { get; set; }
        public List<(string OperationId, string Action, JsonElement Arguments)> Calls { get; } = [];
        public Func<WorkspaceRuntimeTarget, string, object?>? Checkpoint { get; set; }
        public object? CheckpointStatus { get; set; }
        public Task<JsonElement> CallAsync(WorkspaceRuntimeTarget target, string operationId, string action, object? arguments, CancellationToken ct)
        {
            ArgumentException.ThrowIfNullOrEmpty(operationId);
            Calls.Add((operationId, action, JsonSerializer.SerializeToElement(arguments, Json)));
            Actions.Add(action);
            BeforeAction?.Invoke(action);
            if (action is "quiesce" or "git-save" or "discard")
                LastStopArguments = JsonSerializer.SerializeToElement(arguments, Json);
            if (Rejections.TryGetValue(action, out var rejection)) return Task.FromResult(rejection);
            if (action is "resume" or "cancel-drain") Phase = "Ready";
            if (action == "resume" && LoseResumeResponse)
            {
                LoseResumeResponse = false;
                throw new IOException("Synthetic response lost AFTER resume.");
            }
            if (action == "release-t3-terminals" && ReleaseClearsTerminal) (Inventory, InventoryReason) = ("IdleCandidate", null);
            if (action == "receipt-validate" && FailReceipt) throw new InvalidOperationException("Receipt was not confirmed.");
            if (action == "status")
            {
                var result = new Dictionary<string, object?>
                {
                    ["vmId"] = target.VmId, ["generation"] = target.Generation, ["kind"] = target.Kind, ["phase"] = Phase,
                    ["tasks"] = TaskRunning ? new Dictionary<string, object> { ["runtime-task"] = new { state = "Running" } } : new()
                };
                if (Inventory is not null) result["workInventory"] = new { state = Inventory, reason = InventoryReason };
                if (Resources is not null) result["resources"] = Resources;
                if (Capabilities is not null) result["capabilities"] = Capabilities;
                if (CheckpointStatus is not null) result["checkpoint"] = CheckpointStatus;
                return Task.FromResult(JsonSerializer.SerializeToElement(new { ok = true, result }, Json));
            }
            if (action.StartsWith("fs-job-", StringComparison.Ordinal))
            {
                FilesystemRequests.Add(JsonSerializer.SerializeToElement(arguments, Json));
                if (action == "fs-job-start" && FailFilesystemStart) throw new IOException("Synthetic lost reply.");
                object job = FilesystemResult is null ? new { state = "running" } : new { state = "completed", result = FilesystemResult };
                return Task.FromResult(JsonSerializer.SerializeToElement(new { ok = true, result = job }, Json));
            }
            if (action == "git-check" && !GitClean)
                return Task.FromResult(JsonSerializer.SerializeToElement(new { ok = false, state = "AwaitingGitSave" }, Json));
            if (action == "resume" && LocalOnly && JsonSerializer.SerializeToElement(arguments, Json)
                    .TryGetProperty("frozenReceiptId", out var frozenReceiptId))
            {
                var request = JsonSerializer.SerializeToElement(arguments, Json);
                return Task.FromResult(JsonSerializer.SerializeToElement(new { ok = true, result = new
                {
                    schemaVersion = 1, type = "RuntimeResumed", storageLayout = 3,
                    vmId = target.VmId, generation = target.Generation, kind = target.Kind, operationId,
                    frozenReceiptId = frozenReceiptId.GetString(),
                    frozenOperationId = request.GetProperty("frozenOperationId").GetString()
                } }, Json));
            }
            if (action == "quiesce")
            {
                if (QuiesceTimeouts > 0)
                {
                    QuiesceTimeouts--;
                    throw new SshOperationTimeoutException("Synthetic command timeout.");
                }
                var quiesced = new Dictionary<string, object?>
                {
                    ["schemaVersion"] = 1, ["vmId"] = target.VmId, ["generation"] = target.Generation + ReceiptGenerationDelta,
                    ["kind"] = target.Kind, ["operationId"] = operationId, ["receiptId"] = new string('a', 64),
                    ["type"] = "PrimaryQuiesced", ["unmounted"] = true, ["filesystemUuid"] = ReceiptFilesystemUuid
                };
                if (LocalOnly)
                {
                    Phase = "Frozen";
                    quiesced["storageLayout"] = 3; quiesced["unmounted"] = false;
                    quiesced.Remove("filesystemUuid");
                }
                if (Checkpoint?.Invoke(target, operationId) is { } checkpoint)
                {
                    quiesced["storageLayout"] = 2;
                    quiesced["checkpoint"] = checkpoint;
                }
                return Task.FromResult(JsonSerializer.SerializeToElement(new { ok = true, result = quiesced }, Json));
            }
            if (action is "git-save" or "discard")
            {
                var branch = WorkBranch == "" ? $"workspaces/{target.VmId}/g{target.Generation}" : WorkBranch;
                return Task.FromResult(JsonSerializer.SerializeToElement(new { ok = true, result = new
                {
                    schemaVersion = 1, vmId = target.VmId, generation = target.Generation, kind = target.Kind,
                    operationId, receiptId = new string('a', 64), type = action == "git-save" ? "GitSaved" : "DiscardAuthorized",
                    repositories = new[] { new { path = "/workspace/repos/project",
                        origin = "https://github.com/fixture-owner/project.git", baseSha = new string('b', 40),
                        branch, headSha = new string('c', 40), remoteSha = RemoteHead,
                        remoteRef = "refs/heads/" + branch } }
                } }, Json));
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(new { ok = true, result = new { receiptId = new string('a', 64) } }, Json));
        }
        public string? VolumeFilesystemUuid { get; set; }
        public string? VolumeRefusal { get; set; }
        public List<string> VolumeCalls { get; } = [];
        public Task<JsonElement> VolumeProbeAsync(WorkspaceRuntimeTarget target, string volumeId, CancellationToken ct) =>
            Volume("probe", volumeId);
        public Task<JsonElement> VolumeFormatAsync(WorkspaceRuntimeTarget target, string volumeId, CancellationToken ct) =>
            Volume("format", volumeId);
        private Task<JsonElement> Volume(string action, string volumeId)
        {
            if (VolumeFilesystemUuid is null) throw new InvalidOperationException("Volume access was not expected in this stage.");
            VolumeCalls.Add(action + ":" + volumeId);
            if (VolumeRefusal is not null)
                return Task.FromResult(JsonSerializer.SerializeToElement(new { ok = false, state = "Blocked", reason = VolumeRefusal }, Json));
            return Task.FromResult(JsonSerializer.SerializeToElement(new { ok = true, result = new { filesystemUuid = VolumeFilesystemUuid } }, Json));
        }
        public async Task<JsonElement> BootstrapAsync(WorkspaceRuntimeTarget target, object config, object enrollment, CancellationToken ct)
        {
            BootstrapCalls++;
            BootstrapConfiguration = JsonSerializer.SerializeToElement(config, Json);
            LocalOnly = BootstrapConfiguration.Value.TryGetProperty("storageLayout", out var layout) && layout.GetInt32() == 3;
            if (BootstrapResponse is { } response) return response;
            if (Enroll is null) throw new InvalidOperationException("Bootstrap was not expected in this stage.");
            await Enroll(target, JsonSerializer.SerializeToElement(enrollment, Json));
            return JsonSerializer.SerializeToElement(new { ok = true, result = new { type = "EnrollmentAccepted" } }, Json);
        }
        public Task VerifyGitRecoverySourceAsync(WorkspaceRuntimeTarget target, DevelopmentWorkspaceGitRecoverySource source, CancellationToken ct)
        {
            VerifiedRecoverySources.Add(source);
            if (RecoverySourceChanged) throw new DevelopmentWorkspaceException(
                "workspace_git_recovery_source_changed", "Synthetic changed saved source.");
            return Task.CompletedTask;
        }
        public Task<bool> CheckConnectAdmissionAsync(WorkspaceRuntimeTarget target, CancellationToken ct)
        {
            ConnectAdmissionChecks++;
            return Task.FromResult(ConnectAdmitted);
        }
        public Task<string> ReadConnectCredentialAsync(WorkspaceRuntimeTarget target, CancellationToken ct)
        {
            ConnectCredentialReads++;
            if (FailConnectExport) throw new InvalidOperationException("Management listener no longer admitted.");
            return Task.FromResult(new string('c', 64));
        }

        public Task<string> IssueT3SessionAsync(WorkspaceRuntimeTarget target, string operationId, int ttlSeconds, CancellationToken ct)
        {
            SessionsIssued++;
            return Task.FromResult(IssuedSessionToken);
        }
        public Task StageRepositoryCredentialAsync(WorkspaceRuntimeTarget target, JsonElement credential, CancellationToken ct)
        {
            Actions.Add("stage:" + credential.GetProperty("password").GetString());
            if (FailStage) throw new InvalidOperationException("Staging failed.");
            Credential = credential.Clone();
            return Task.CompletedTask;
        }
        public Task<JsonElement?> ReadRepositoryCredentialAsync(WorkspaceRuntimeTarget target, CancellationToken ct)
        {
            Actions.Add("read-credential");
            if (FailRead) throw new InvalidOperationException("Readback failed.");
            return Task.FromResult(Credential);
        }
    }

    private sealed class GitHubHandler : HttpMessageHandler
    {
        public DateTimeOffset ExpiresAt { get; set; }
        public List<string> Actions { get; set; } = [];
        public string? FailToken { get; set; }
        public int Issued { get; private set; }
        public Func<string, Task>? BeforeRevoke { get; set; }
        private readonly HashSet<string> revoked = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("api.github.com", request.RequestUri!.Host);
            var path = request.RequestUri.AbsolutePath;
            if (request.Method == HttpMethod.Delete && path == "/installation/token")
            {
                var token = request.Headers.Authorization!.Parameter!;
                if (BeforeRevoke is not null) await BeforeRevoke(token);
                Actions.Add("revoke:" + token);
                if (token == FailToken) return new(HttpStatusCode.ServiceUnavailable);
                if (!revoked.Add(token))
                {
                    Actions.Add("already-revoked:" + token);
                    return new(HttpStatusCode.Unauthorized);
                }
                return new(HttpStatusCode.NoContent);
            }
            if (request.Method == HttpMethod.Get && path == "/app/installations/900")
                return Response(new { id = 900, app_id = 42, account = new { id = 7, login = "fixture-owner", type = "Organization" },
                    suspended_at = (string?)null, permissions = new { contents = "write" } });
            if (request.Method == HttpMethod.Get && path == "/repos/fixture-owner/project")
                return Response(new { id = 123, full_name = "fixture-owner/project",
                    clone_url = "https://github.com/fixture-owner/project.git", owner = new { id = 7 } });
            if (request.Method == HttpMethod.Post && path == "/app/installations/900/access_tokens")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                if (body.RootElement.TryGetProperty("repositories", out _))
                    return Response(new { token = "metadata-token" });
                return Response(new { token = "new-token-" + ++Issued, expires_at = ExpiresAt,
                    permissions = new { contents = "write", metadata = "read" }, repositories = new[] { new { id = 123 } } });
            }
            throw new InvalidOperationException("Unexpected mocked GitHub request.");
        }
        private static HttpResponseMessage Response(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }

    private sealed class FakeSecrets : ISecretStore
    {
        private readonly Dictionary<string, string> values = [];
        public List<string> Deleted { get; } = [];
        public string Add(string name, string value)
        {
            values[name] = value;
            return JsonSerializer.Serialize(new StoredSecretReference("openbao", name, "1"), Json);
        }
        public Task<string> GetAsync(StoredSecretReference reference, CancellationToken ct) => Task.FromResult(values[reference.Path]);
        public Task<StoredSecretReference> PutAsync(SecretStoreWriteRequest request, CancellationToken ct)
        {
            var path = OpenBaoSecretStore.IntegrationPathFor("tests", request.OrganizationId, request.IntegrationId!, request.CredentialGeneration!);
            values[path] = request.Value;
            return Task.FromResult(new StoredSecretReference("openbao", path, "1"));
        }
        public Task DeleteAsync(StoredSecretReference reference, CancellationToken ct)
        { Deleted.Add(reference.Path); values.Remove(reference.Path); return Task.CompletedTask; }
    }

    private sealed class FakeFactory(FakeCloud cloud) : ProviderAccountClientFactory(null!, null!, null!, null!, null!, null!)
    {
        public override Task<IDevelopmentWorkspaceProvider> CreateAsync(string organizationId, string providerAccountId, CancellationToken ct, bool allowDisabled = true)
        {
            Assert.Equal("org", organizationId); Assert.Equal("account", providerAccountId);
            return Task.FromResult<IDevelopmentWorkspaceProvider>(cloud);
        }
    }

    private sealed class DiagnosticLogger : ILogger<DevelopmentWorkspaceProcessor>
    {
        public List<(string Message, Exception? Exception)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((formatter(state, exception), exception));
    }

    private sealed class FakeCloud : IDevelopmentWorkspaceProvider
    {
        public Dictionary<string, WorkspaceCloudServer> Servers { get; } = [];
        public Dictionary<string, WorkspaceCloudFirewall> Firewalls { get; } = [];
        public WorkspaceCloudVolume? Volume { get; set; }
        public Dictionary<string, WorkspaceCloudVolume> SiblingVolumes { get; } = [];
        public Dictionary<string, string> NextLabels { get; set; } = [];
        public List<Dictionary<string, string>> DiscoveryLabels { get; } = [];
        public List<string> DeletedServers { get; } = [];
        public List<string> DetachedVolumes { get; } = [];
        public List<string> DeletedVolumes { get; } = [];
        public List<string> DeletedIps { get; } = [];
        public List<string> DeletedFirewalls { get; } = [];
        public int Creates { get; private set; }
        public int Deletes => DeletedServers.Count;
        public int Detaches => DetachedVolumes.Count;
        public int VolumeCreates { get; private set; }
        public int Attaches { get; private set; }
        public bool LoseCreateResponse { get; set; }
        public bool LoseDeleteVolumeResponse { get; set; }
        public bool LoseDeleteServerResponse { get; set; }
        public bool KeepServerOnNextDelete { get; set; }
        // Mirrors DigitalOcean: an accepted deletion strips every tag while the droplet stays readable by ID.
        public bool StripTagsOnDelete { get; set; }
        public bool KeepVolumeAttachmentOnServerDelete { get; set; }
        public WorkspaceCloudAction? DeleteActionOverride { get; set; }
        public bool FailDeleteAction { get; set; }
        public Dictionary<string, string> ActionStatuses { get; } = [];
        public Dictionary<string, string> ActionErrorCodes { get; } = [];
        public Dictionary<string, string> ActionFailureTypes { get; } = [];
        public Dictionary<string, string> ActionFailureStages { get; } = [];
        public Dictionary<string, int> ActionFailureExitCodes { get; } = [];
        public Dictionary<string, string> ActionFailureCategories { get; } = [];
        public int DeleteServerAttempts { get; private set; }
        public int DeleteActionReads { get; private set; }
        public int InstanceCreateActionReads { get; private set; }
        public int BlockCreateActionReads { get; private set; }
        public bool LoseDeleteIpResponse { get; set; }
        public bool RejectVolumeApis { get; set; }
        public int VolumeApiCalls { get; private set; }
        private void VolumeApi()
        {
            VolumeApiCalls++;
            if (RejectVolumeApis) throw new InvalidOperationException("Local-only workspaces cannot call any provider volume API.");
        }
        public Func<Task>? BeforeCreate { get; set; }
        public Func<Task>? BeforeFirewallCreate { get; set; }
        public bool FormatInGuest { get; set; }
        public bool AllowProvisioning { get; set; }
        bool IDevelopmentWorkspaceProvider.WorkspaceVolumesFormatInGuest => FormatInGuest;
        string IDevelopmentWorkspaceProvider.GetWorkspaceVolumeDeviceId(WorkspaceCloudVolume volume) =>
            FormatInGuest ? "virtio-" + volume.Id : "scsi-0HC_Volume_" + volume.Id;
        public WorkspaceCloudServer Server(IReadOnlyDictionary<string, string> labels, string imageId = "image-qualified") =>
            new("server-owned", "owned", "running", "nbg1", "standard-test", imageId,
                "198.51.100.10", "ip-owned", new Dictionary<string, string>(labels), ["firewall-owned"], true);
        public Task<IReadOnlyList<WorkspaceCloudServer>> FindWorkspaceServersAsync(IReadOnlyDictionary<string, string> labels, CancellationToken ct)
        {
            DiscoveryLabels.Add(new(labels));
            return Task.FromResult<IReadOnlyList<WorkspaceCloudServer>>(Servers.Values.Where(x =>
                labels.All(label => x.Labels.TryGetValue(label.Key, out var value) && value == label.Value)).ToArray());
        }
        public Task<WorkspaceCloudServer?> GetWorkspaceServerAsync(string id, CancellationToken ct) => Task.FromResult(Servers.GetValueOrDefault(id));
        public async Task<WorkspaceCloudAllocation> CreateWorkspaceServerAsync(WorkspaceCloudCreate request, CancellationToken ct)
        {
            Creates++;
            if (BeforeCreate is not null) await BeforeCreate();
            var server = Server(request.Labels, request.ImageId); Servers[server.Id] = server;
            if (LoseCreateResponse) { LoseCreateResponse = false; throw new HttpRequestException("Synthetic response lost AFTER allocation."); }
            return new(server, new("servers", "created", "running"));
        }
        public Task<WorkspaceCloudAction?> DeleteWorkspaceServerAsync(string id, IReadOnlyDictionary<string, string> labels, CancellationToken ct)
        {
            Assert.Equal("server-owned", id);
            Assert.All(labels, pair => Assert.Equal(pair.Value, Servers[id].Labels[pair.Key]));
            DeleteServerAttempts++;
            if (StripTagsOnDelete)
            {
                DeletedServers.Add(id);
                Servers[id] = Servers[id] with { Labels = new Dictionary<string, string>() };
                return Task.FromResult<WorkspaceCloudAction?>(new("droplet-delete", id, "running"));
            }
            if (KeepServerOnNextDelete)
            {
                KeepServerOnNextDelete = false;
                return Task.FromResult<WorkspaceCloudAction?>(DeleteActionOverride ?? new("servers", "deleted", "running"));
            }
            DeletedServers.Add(id); Servers.Remove(id);
            // Providers release a deleted server's volume attachment themselves.
            if (Volume?.ServerId == id && !KeepVolumeAttachmentOnServerDelete) Volume = Volume with { ServerId = null };
            if (LoseDeleteServerResponse)
            {
                LoseDeleteServerResponse = false;
                throw new IOException("Synthetic response lost AFTER compute deletion.");
            }
            return Task.FromResult<WorkspaceCloudAction?>(new("servers", "deleted", "running"));
        }
        public Task SecureWorkspacePrimaryIpAsync(WorkspaceCloudServer server, IReadOnlyDictionary<string, string> labels, CancellationToken ct) => Task.CompletedTask;
        public Task DeleteWorkspacePrimaryIpAsync(string id, IReadOnlyDictionary<string, string> labels, CancellationToken ct)
        {
            DeletedIps.Add(id);
            if (LoseDeleteIpResponse)
            {
                LoseDeleteIpResponse = false;
                throw new IOException("Synthetic response lost AFTER IP deletion.");
            }
            return Task.CompletedTask;
        }
        public string ImageType { get; set; } = "snapshot";
        public WorkspaceCloudImage? ImageOverride { get; set; }
        public Task<WorkspaceCloudImage?> GetWorkspaceImageAsync(string id, CancellationToken ct) =>
            Task.FromResult<WorkspaceCloudImage?>(ImageOverride ?? new(id, "available", ImageType, "x86", "ubuntu", new Dictionary<string, string>()));
        public Task<WorkspaceCloudAction> GetWorkspaceActionAsync(string resource, string id, CancellationToken ct)
        {
            if (resource == "instance-create")
            {
                InstanceCreateActionReads++;
                if (!Servers.TryGetValue(id, out var created))
                    throw new InvalidOperationException("Allocated workspace VM disappeared.");
                return Task.FromResult(new WorkspaceCloudAction(resource, id,
                    created.Status == "running" ? "success" : "running"));
            }
            if (resource == "block-create")
            {
                BlockCreateActionReads++;
                if (Volume?.Id != id && !SiblingVolumes.ContainsKey(id))
                    throw new InvalidOperationException("Retained volume disappeared.");
                return Task.FromResult(new WorkspaceCloudAction(resource, id,
                    ActionStatuses.GetValueOrDefault(id) ?? "success"));
            }
            if (resource is "droplet-delete" or "instance-delete")
                return Task.FromResult(new WorkspaceCloudAction(resource, id, Servers.ContainsKey(id) ? "running" : "success"));
            if (id == "deleted") DeleteActionReads++;
            return Task.FromResult(new WorkspaceCloudAction(resource, id,
                ActionStatuses.GetValueOrDefault(id) ?? (id == "deleted" && FailDeleteAction ? "error" : "success"),
                ActionErrorCodes.GetValueOrDefault(id), ActionFailureTypes.GetValueOrDefault(id),
                ActionFailureStages.GetValueOrDefault(id), ActionFailureExitCodes.GetValueOrDefault(id),
                ActionFailureCategories.GetValueOrDefault(id)));
        }
        public Task<IReadOnlyList<WorkspaceCloudVolume>> FindWorkspaceVolumesAsync(IReadOnlyDictionary<string, string> labels, CancellationToken ct)
        {
            VolumeApi();
            return Task.FromResult<IReadOnlyList<WorkspaceCloudVolume>>(
                (Volume is { } volume ? SiblingVolumes.Values.Append(volume) : SiblingVolumes.Values)
                .Where(x => labels.All(label => x.Labels.TryGetValue(label.Key, out var value) && value == label.Value)).ToArray());
        }
        public Task<WorkspaceCloudVolume?> GetWorkspaceVolumeAsync(string id, CancellationToken ct)
        {
            VolumeApi();
            return Task.FromResult(Volume?.Id == id ? Volume : SiblingVolumes.GetValueOrDefault(id));
        }
        public async Task DeleteWorkspaceVolumeAsync(string id, IReadOnlyDictionary<string, string> labels, CancellationToken ct)
        {
            VolumeApi();
            var volume = await GetWorkspaceVolumeAsync(id, ct);
            if (volume is null) return;
            WorkspaceOwnership.Require(volume.Labels, labels);
            if (volume.ServerId is not null) throw new InvalidOperationException("Volume still has a writer.");
            DeletedVolumes.Add(id);
            if (Volume?.Id == id) Volume = null;
            else SiblingVolumes.Remove(id);
            if (LoseDeleteVolumeResponse)
            {
                LoseDeleteVolumeResponse = false;
                throw new HttpRequestException("Synthetic response lost AFTER volume deletion.");
            }
        }
        public Task<WorkspaceCloudVolumeAllocation> CreateWorkspaceVolumeAsync(string name, int sizeGb, string region, IReadOnlyDictionary<string, string> labels, CancellationToken ct)
        {
            VolumeApi();
            VolumeCreates++;
            if (!AllowProvisioning || Volume is not null)
                throw new InvalidOperationException("Retained volume must not be replaced.");
            Volume = new("volume-retained", name, sizeGb, region, null, "ext4", "fixture-device", labels);
            return Task.FromResult(new WorkspaceCloudVolumeAllocation(Volume, null, []));
        }
        public Task<WorkspaceCloudAction?> AttachWorkspaceVolumeAsync(string id, string serverId, IReadOnlyDictionary<string, string> labels, CancellationToken ct)
        {
            VolumeApi();
            Attaches++;
            if (!AllowProvisioning || Volume is null || Volume.Id != id || Volume.ServerId is not null)
                throw new InvalidOperationException("Only the reserved retained volume may be attached.");
            WorkspaceOwnership.Require(Volume.Labels, labels);
            Volume = Volume with { ServerId = serverId };
            return Task.FromResult<WorkspaceCloudAction?>(new("volumes", "attached", "running"));
        }
        public Task<WorkspaceCloudAction?> DetachWorkspaceVolumeAsync(string id, string serverId, IReadOnlyDictionary<string, string> labels, CancellationToken ct)
        {
            VolumeApi();
            Assert.Equal(Volume!.Id, id); Assert.Equal(Volume.ServerId, serverId);
            Assert.All(labels, pair => Assert.Equal(pair.Value, Volume.Labels[pair.Key]));
            DetachedVolumes.Add(id); Volume = Volume with { ServerId = null };
            return Task.FromResult<WorkspaceCloudAction?>(new("volumes", "detached", "running"));
        }
        public Task<IReadOnlyList<WorkspaceCloudFirewall>> FindWorkspaceFirewallsAsync(IReadOnlyDictionary<string, string> labels, CancellationToken ct) =>
            AllowProvisioning
                ? Task.FromResult<IReadOnlyList<WorkspaceCloudFirewall>>(Firewalls.Values.ToArray().Where(x =>
                    labels.All(label => x.Labels.TryGetValue(label.Key, out var value) && value == label.Value)).Select(ReadFirewall).ToArray())
                : throw new InvalidOperationException("Firewall lookup was not expected in this stage.");
        public async Task<WorkspaceCloudFirewall> CreateWorkspaceFirewallAsync(string name, IReadOnlyList<string> managementAddresses,
            IReadOnlyDictionary<string, string> labels, CancellationToken ct)
        {
            if (!AllowProvisioning) throw new InvalidOperationException("Firewall creation was not expected in this stage.");
            var firewall = new WorkspaceCloudFirewall("firewall-owned", name, 0, labels);
            Firewalls[firewall.Id] = firewall;
            if (BeforeFirewallCreate is not null) await BeforeFirewallCreate();
            return firewall;
        }
        // Mirrors Hetzner: a firewall keeps listing a deleted server in applied_to for this many further reads.
        public int? FirewallReleaseLag { get; set; }
        private WorkspaceCloudFirewall ReadFirewall(WorkspaceCloudFirewall firewall)
        {
            if (FirewallReleaseLag is null || firewall.AttachedServerIds is not { Count: > 0 } ids || ids.Any(Servers.ContainsKey))
                return firewall;
            if (FirewallReleaseLag-- > 0) return firewall;
            return Firewalls[firewall.Id] = firewall with { AttachedServers = 0, AttachedServerIds = [] };
        }
        public Task DeleteWorkspaceFirewallAsync(string id, IReadOnlyDictionary<string, string> labels, CancellationToken ct)
        {
            if (Firewalls.TryGetValue(id, out var firewall))
            {
                WorkspaceOwnership.Require(firewall.Labels, labels);
                firewall = ReadFirewall(firewall);
                if (firewall.AttachedServers != 0) throw new WorkspaceFirewallAttachedException(firewall.AttachedServerIds);
                Firewalls.Remove(id);
            }
            DeletedFirewalls.Add(id);
            return Task.CompletedTask;
        }
    }
}
