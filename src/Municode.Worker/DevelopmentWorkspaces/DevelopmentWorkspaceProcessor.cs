using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Municode.Common.Data;
using Municode.Common.Models;
using Municode.Common.Providers;
using Municode.Common.Providers.DigitalOcean;
using Municode.Common.Providers.Hetzner;
using Municode.Common.Services;

namespace Municode.Worker.DevelopmentWorkspaces;

public sealed partial class DevelopmentWorkspaceProcessor(
    WorkspaceDbContext db, DevelopmentWorkspaceService lifecycle, ProviderAccountClientFactory providers,
    ISecretStore secrets, IWorkspaceRuntimeTransport runtime, IWorkspaceTunnelManager tunnels,
    IOptions<DevelopmentWorkspaceWorkerOptions> options,
    IOptions<WorkspaceSshOptions> ssh, IIdGenerator ids, TimeProvider clock,
    WorkspaceGitAccessService gitAccess, IOptions<DevelopmentWorkspaceOptions> policy,
    IOptions<DevelopmentWorkspaceGatewayOptions> gateway,
    ILogger<DevelopmentWorkspaceProcessor>? logger = null, IOptions<HetznerOptions>? hetzner = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private DateTimeOffset Now => clock.GetUtcNow();
    private sealed class Evidence
    {
        public bool VolumeAttempted { get; set; }
        public bool NewVolume { get; set; }
        // Decided once before bootstrap, so every retry sends the same runtime configuration.
        public bool MigrateStorageLayout { get; set; }
        public string? VolumeDeviceId { get; set; }
        public bool FirewallAttempted { get; set; }
        public bool AllocationAttempted { get; set; }
        public string? HetznerCreateDenial { get; set; }
        public int? DigitalOceanFailureStatus { get; set; }
        public string? DigitalOceanFailureReason { get; set; }
        public string? DigitalOceanFailureStep { get; set; }
        public bool ReconcileRequested { get; set; }
        public DateTimeOffset? SshReadinessDeadline { get; set; }
        public DateTimeOffset? SshReadyAt { get; set; }
        public DateTimeOffset? ProvisionDeadline { get; set; }
        public bool ProvisionStarted { get; set; }
        public bool VultrCustomIso159Snapshot { get; set; }
        public List<WorkspaceCloudAction> Actions { get; set; } = [];
        public DateTimeOffset? GatewayRevokedAt { get; set; }
        public string? ReceiptId { get; set; }
        public string? EnvironmentId { get; set; }
        public bool DeleteCommitted { get; set; }
        // Bounded category only; set when provider deletion replaces runtime quiescence as the stop fence.
        public string? ComputeFence { get; set; }
        public string? RequestedBy { get; set; }
        public DateTimeOffset? RequestedAt { get; set; }
        public string? LocalDeleteServerId { get; set; }
        public string? LocalDeleteIpId { get; set; }
        public string? LocalDeleteFirewallId { get; set; }
        public string? LocalDeleteAllocationId { get; set; }
        public bool Force { get; set; }
        public bool ForceTargetsCaptured { get; set; }
        public List<ForceDeleteTarget> ForceTargets { get; set; } = [];
        public List<WorkspaceCloudAction> ForcePreviousActions { get; set; } = [];
        public int ForceVmIndex { get; set; }
        public int ForceVmPhase { get; set; }
        public WorkspaceCloudAction? ForceAction { get; set; }
        public AbsenceObservation? DeleteAbsence { get; set; }
        public OwnershipReadback? OwnershipReadback { get; set; }
        public FirewallDetach? FirewallDetach { get; set; }
        public string? ForceVolumeId { get; set; }
        public bool ForceVolumeDone { get; set; }
        public bool RepositoryCredentialRevoked { get; set; }
        public long? T3SnapshotSequence { get; set; }
        public WorkspaceRuntimeRejection? LastRuntimeRejection { get; set; }
        public WorkspaceRuntimeRejection? LastRuntimeRecoveryRejection { get; set; }
        public WorkspaceBootstrapRejection? LastBootstrapRejection { get; set; }
        public DevelopmentWorkspaceGitRecoverySource? GitRecovery { get; set; }
    }
    private sealed class ForceDeleteTarget
    {
        public string VmId { get; set; } = "";
        public long Generation { get; set; }
        public string Kind { get; set; } = "";
        public string? ServerId { get; set; }
        public string? IpId { get; set; }
        public string? FirewallId { get; set; }
        public string? AllocationOperationId { get; set; }
        public string Region { get; set; } = "";
        public string Sku { get; set; } = "";
        public string ProviderImage { get; set; } = "";
        public string? IpAddress { get; set; }
        public bool IpOwnershipSecured { get; set; }
    }

    public async Task<bool> ProcessNextAsync(CancellationToken ct)
    {
        var operation = await lifecycle.ClaimOperationAsync("workspace-" + Environment.ProcessId, ct);
        if (operation is null)
        {
            var queued = await db.DevelopmentWorkspaceVms.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Phase == "stopped" && x.StartAfterStop, ct);
            if (queued is null) return false;
            try { await lifecycle.StartVmAsync(queued.WorkspaceId, queued.OrganizationId, queued.Id, queued.Generation, ct); }
            catch (DevelopmentWorkspaceException error) when (error.Code == WorkspaceMaintenanceMode.ErrorCode)
            {
                // This deferred start has no operation yet. Keep it queued until maintenance exits.
                return false;
            }
            return true;
        }
        var token = operation.LeaseToken!;
        Evidence? operationEvidence = null;
        try
        {
            var vm = await db.DevelopmentWorkspaceVms.AsNoTracking().SingleAsync(x => x.Id == operation.VmId, ct);
            var workspace = await db.DevelopmentWorkspaces.AsNoTracking().SingleAsync(x => x.Id == operation.WorkspaceId, ct);
            if (operation.Kind == "delete-workspace" && (operation.ProviderAccountId != workspace.ProviderAccountId
                || vm.ProviderAccountId != operation.ProviderAccountId || vm.OrganizationId != workspace.OrganizationId
                || operation.ProviderResourceId != workspace.ProviderVolumeId || workspace.VolumeStatus != "deleting"))
                throw DeleteBlocked("workspace_delete_identity_mismatch", "The recorded workspace provider account or volume changed. Contact an operator; no volume was deleted.");
            var evidence = operationEvidence = JsonSerializer.Deserialize<Evidence>(operation.ProviderEvidenceJson ?? "{}", Json)!;
            var reconciliationWithoutProvider = operation.Kind == "start" && evidence.ReconcileRequested
                && CanReconcileWithoutProvider(workspace, vm, operation, evidence);
            var cloud = reconciliationWithoutProvider ? null : await providers.CreateAsync(
                vm.OrganizationId, operation.ProviderAccountId, ct,
                allowDisabled: operation.Kind != "start" || vm.ProviderServerId is not null || evidence.ReconcileRequested);
            if (operation.Kind == "start" && evidence.ReconcileRequested)
                await ReconcileStartAsync(cloud, workspace, vm, operation, evidence, ct);
            else if (operation.Kind == "start") await StartStepAsync(cloud!, workspace, vm, operation, evidence, ct);
            else if (operation.Kind == "resume-local") await ResumeLocalStepAsync(cloud!, workspace, vm, operation, evidence, ct);
            else if (operation.Kind == "stop") await StopStepAsync(cloud!, workspace, vm, operation, evidence, ct);
            else if (operation.Kind == "delete-workspace") await DeleteStepAsync(cloud!, workspace, vm, operation, ct);
            else throw new InvalidOperationException("Unsupported workspace operation.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (DevelopmentWorkspaceException error) when (error.Code is "workspace_operation_stale" or "workspace_generation_stale" or "workspace_revision_conflict") { }
        catch (Exception error)
        {
            var failure = WorkspaceOperationFailureDiagnostic.From(error);
            logger?.LogError(
                "Workspace operation ({OperationKind}) failed at step {Step}; exception type {ExceptionType}; HTTP status {HttpStatusCode}; failure site {FailureSite}; provider action status {ProviderActionStatus}; provider action error code {ProviderActionErrorCode}; provider failure type {ProviderFailureType}; provider failure stage {ProviderFailureStage}; provider failure exit code {ProviderFailureExitCode}; provider failure category {ProviderFailureCategory}. Reconciliation is required.",
                operation.Kind, operation.Step, failure.ExceptionType,
                error is HttpRequestException { StatusCode: { } status } ? (int?)status : null,
                failure.FailureSite, failure.ProviderActionStatus, failure.ProviderActionErrorCode,
                failure.ProviderFailureType, failure.ProviderFailureStage, failure.ProviderFailureExitCode,
                failure.ProviderFailureCategory);
            try
            {
                await lifecycle.UpdateClaimedOperationAsync(operation.Id, token, (op, vm, _) =>
                {
                    if (op.Kind == "delete-workspace")
                    {
                        RecordDeleteFailure(op, vm, error, operationEvidence?.Force == true);
                        return;
                    }
                    var recoveryError = error is DevelopmentWorkspaceException { Code:
                        "workspace_git_recovery_source_changed" or "workspace_git_recovery_source_unavailable" } recovery
                        ? recovery.Code : null;
                    if (op.Kind == "start" && op.Step == "allocate"
                        && error is HetznerWorkspaceCreateDeniedException denial && operationEvidence is not null)
                    {
                        operationEvidence.HetznerCreateDenial = denial.Reason;
                        op.ProviderEvidenceJson = JsonSerializer.Serialize(operationEvidence, Json);
                    }
                    if (op.Kind == "start" && error is DigitalOceanWorkspaceApiException digitalOcean
                        && operationEvidence is not null)
                    {
                        operationEvidence.DigitalOceanFailureStatus = (int)digitalOcean.StatusCode!.Value;
                        operationEvidence.DigitalOceanFailureReason = digitalOcean.Reason;
                        operationEvidence.DigitalOceanFailureStep = op.Step;
                        op.ProviderEvidenceJson = JsonSerializer.Serialize(operationEvidence, Json);
                    }
                    var createDenial = op.Kind == "start"
                        ? HetznerWorkspaceCreateDeniedException.Describe(operationEvidence?.HetznerCreateDenial) : null;
                    var digitalOceanDetail = op.Kind == "start" && operationEvidence?.DigitalOceanFailureStep == op.Step
                        && operationEvidence.DigitalOceanFailureStatus is { } failureStatus
                        ? DigitalOceanWorkspaceApiException.Describe(failureStatus, operationEvidence.DigitalOceanFailureReason) : null;
                    vm.Phase = "blocked"; vm.GatewayReady = false;
                    vm.ErrorCode = recoveryError ?? "workspace_reconciliation_required";
                    vm.ErrorMessage = recoveryError is null
                        ? "Provider/runtime state is unconfirmed. Resources remain reserved and billed; inspect the operation before retrying."
                        : "The saved Git remote source changed or could not be verified. Recovery remains reserved and billed; no original-base fallback was performed.";
                    if (createDenial is not null) vm.ErrorMessage += " " + createDenial;
                    if (digitalOceanDetail is not null) vm.ErrorMessage += " " + digitalOceanDetail;
                    if (operationEvidence?.LastRuntimeRejection is { } rejection)
                        vm.ErrorMessage += " Last recorded rejection: " + rejection.Summary;
                    if (op.Step == "bootstrap" && operationEvidence?.LastBootstrapRejection is { } bootstrapRejection)
                        vm.ErrorMessage += " Last recorded rejection: " + bootstrapRejection.Summary;
                    if (error is WorkspaceProvisionException provisioning)
                        vm.ErrorMessage += " Stock VM provisioning: " + provisioning.Message;
                    if (error is WorkspaceVolumeRefusedException volumeRefusal)
                        vm.ErrorMessage += " Retained volume refused: " + volumeRefusal.Message + " No data was formatted; delete or reconcile the workspace.";
                    op.ErrorCode = vm.ErrorCode; op.ErrorMessage = vm.ErrorMessage;
                    Release(op);
                    if (op.Kind == "start" && (op.Step == "ssh-ready" || operationEvidence?.ReconcileRequested == true
                        || error is WorkspaceVolumeRefusedException
                        || op.Step == "allocate" && createDenial is not null))
                        op.Status = "failed";
                }, ct);
            }
            catch (DevelopmentWorkspaceException) { }
        }
        return true;
    }

    private Task SaveAsync(DevelopmentWorkspaceOperation op, Evidence evidence, string step,
        Action<DevelopmentWorkspaceOperation, DevelopmentWorkspaceVm, DevelopmentWorkspace>? update, CancellationToken ct,
        bool release = true, DrainBlocker? blocker = null) =>
        lifecycle.UpdateClaimedOperationAsync(op.Id, op.LeaseToken!, (fresh, vm, workspace) =>
        {
            fresh.Step = step; fresh.ProviderEvidenceJson = JsonSerializer.Serialize(evidence, Json);
            vm.ErrorCode = fresh.ErrorCode = blocker?.Code;
            vm.ErrorMessage = fresh.ErrorMessage = blocker?.Message;
            update?.Invoke(fresh, vm, workspace);
            if (release && fresh.Status != "completed") Release(fresh);
        }, ct);

    private static void Release(DevelopmentWorkspaceOperation operation)
    {
        operation.Status = "pending"; operation.LeaseOwner = null; operation.LeaseToken = null; operation.LeaseExpiresAt = null;
    }

    private static Dictionary<string, string> VolumeLabels(DevelopmentWorkspace workspace) => new()
    {
        ["managed-by"] = WorkspaceOwnership.Manager, ["organization"] = workspace.OrganizationId,
        ["workspace"] = workspace.Id, ["kind"] = "primary"
    };

    private static bool LocalOnly(DevelopmentWorkspace workspace, DevelopmentWorkspaceVm vm) =>
        workspace.StorageLayout == 3 && vm.Kind == DevelopmentWorkspaceVmKinds.Primary;

    private static Dictionary<string, string> ComputeLabels(DevelopmentWorkspace workspace, DevelopmentWorkspaceVm vm) =>
        new(VolumeLabels(workspace))
        {
            ["kind"] = vm.Kind, ["vm"] = vm.Id, ["generation"] = WorkspaceBootstrap.Generation(vm.Generation),
            ["operation"] = vm.AllocationOperationId ?? throw new InvalidOperationException("Allocation identity is missing.")
        };

    private static WorkspaceRuntimeTarget Target(DevelopmentWorkspaceVm vm) =>
        vm.SshHostKeyGeneration == vm.Generation && vm.IpAddress is not null && vm.SshHostKeyFingerprint is not null
            ? new(vm.Id, vm.Generation, vm.Kind, vm.IpAddress, vm.SshHostKeyFingerprint)
            : throw new InvalidOperationException("Generation-bound workspace SSH identity is unavailable.");

    private static JsonElement Result(JsonElement response)
    {
        if (!response.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
            throw new InvalidOperationException("Workspace supervisor refused the action.");
        return response.GetProperty("result").Clone();
    }

    // Deterministic guest refusals end the start; anything else (for example a format still running) stays retryable.
    private static readonly IReadOnlyDictionary<string, string> VolumeRefusals = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Existing ext4 required"] = "the attached volume has no ext4 filesystem and was not formatted.",
        ["Refusing to format a volume that already has a signature"] = "the new volume already has a non-ext4 signature and was not formatted.",
        ["Refusing to format a mounted device"] = "the volume is already mounted in the guest and was not formatted.",
        ["Expected provider device identity required"] = "the guest device does not match the provider volume identity.",
    };

    private static JsonElement VolumeResult(JsonElement response)
    {
        if (response.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False &&
            response.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String &&
            VolumeRefusals.TryGetValue(reason.GetString()!, out var summary))
            throw new WorkspaceVolumeRefusedException(summary);
        return Result(response);
    }

    // Messages are fixed worker text; guest output is never copied into them.
    private sealed class WorkspaceVolumeRefusedException(string message) : Exception(message);

    private async Task<bool> WaitActionsAsync(IDevelopmentWorkspaceProvider cloud, Evidence evidence, CancellationToken ct,
        IReadOnlyDictionary<string, string>? serverLabels = null)
    {
        if (evidence.Actions.Count == 0) return true;
        var pending = evidence.Actions[0];
        var action = await PollProviderActionAsync(cloud, evidence, pending,
            serverLabels is null ? [] : [(serverLabels, true)], ct);
        if (action.Status == "error")
            throw new WorkspaceOperationFailureException("provider_action_failed", action);
        if (action.Status == "success") evidence.Actions.RemoveAt(0);
        return evidence.Actions.Count == 0;
    }

    private async Task StartStepAsync(IDevelopmentWorkspaceProvider cloud, DevelopmentWorkspace workspace,
        DevelopmentWorkspaceVm vm, DevelopmentWorkspaceOperation op, Evidence evidence, CancellationToken ct)
    {
        if (evidence.GitRecovery is { } source &&
            (vm.Kind != "ephemeral" || source.Repository != vm.Repository || source.Commit != vm.BaseCommit
             || source.Generation != vm.Generation - 1
             || vm.WorkBranch != $"workspaces/{vm.Id}/g{vm.Generation}"
             || source.RemoteRef != $"refs/heads/workspaces/{vm.Id}/g{source.Generation}"))
            throw new InvalidOperationException("Pinned saved Git source differs from the generation being started.");
        if (op.Step == "git-recovery-pending" && evidence.GitRecovery is null)
            throw new InvalidOperationException("Saved Git recovery evidence is missing.");
        if (evidence.VultrCustomIso159Snapshot)
            await RequireVultrCustomRegistrationAsync(workspace, vm, op, ct);
        switch (op.Step)
        {
            case "pending":
            case "git-recovery-pending":
                if (!options.Value.HasManagementAddresses())
                {
                    // Nothing has been provisioned yet; keep the start queued until the operator configures the host.
                    await SaveAsync(op, evidence, op.Step, null, ct, blocker: new DrainBlocker(
                        "workspace_management_addresses_missing",
                        "Set DevelopmentWorkspaceWorker:ManagementAddresses to the control-plane host's public /32 or /128 address, then restart the worker. No provider resource was created."));
                    break;
                }
                var image = await cloud.GetWorkspaceImageAsync(op.ProviderImage, ct);
                var stockImage = StockImage(vm, op);
                var architecture = await SimulatorArm64Async(vm, op, ct)
                    ? WorkspaceArchitecture.SimulatorArm64 : WorkspaceArchitecture.Amd64;
                var custom = IsVultrCustomIso159(image, op.ProviderImage);
                if (custom)
                {
                    await RequireVultrCustomRegistrationAsync(workspace, vm, op, ct);
                    evidence.VultrCustomIso159Snapshot = true;
                }
                else if (vm.Architecture != architecture || image is null || image.Status != "available"
                    || image.Architecture != WorkspaceArchitecture.ProviderArchitecture(architecture) || image.OsFlavor != "ubuntu"
                    || (stockImage ? image.Type is not ("system" or "base") : image.Type != "snapshot"))
                    throw new InvalidOperationException(stockImage
                        ? "The provider's stock Ubuntu amd64 image is unavailable."
                        : "The exact qualified Ubuntu amd64 workspace snapshot is unavailable.");
                await SaveAsync(op, evidence, "bootstrap-secret", null, ct); break;
            case "bootstrap-secret":
                var bootstrap = WorkspaceBootstrap.Generate();
                var reference = await StoreAsync(vm, "bootstrap", JsonSerializer.Serialize(bootstrap, Json), ct);
                await SaveAsync(op, evidence, "volume", (_, fresh, _) =>
                {
                    fresh.SshBootstrapSecretRef = JsonSerializer.Serialize(reference, Json);
                    fresh.SshHostKey = bootstrap.HostPublicKey; fresh.SshHostKeyFingerprint = bootstrap.HostFingerprint;
                    fresh.SshHostKeyGeneration = fresh.Generation;
                    fresh.EnrollmentTokenDigest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(bootstrap.EnrollmentToken)));
                    // Stock VMs install the pinned toolchain before enrolling.
                    fresh.EnrollmentTokenExpiresAt = Now.AddMinutes(StockImage(vm, op) ? 30 + ProvisionMinutes : 30);
                }, ct); break;
            case "volume":
                if (vm.Kind == DevelopmentWorkspaceVmKinds.Ephemeral || LocalOnly(workspace, vm))
                { await SaveAsync(op, evidence, "firewall", null, ct); break; }
                WorkspaceCloudVolume? volume = workspace.ProviderVolumeId is not null ? await cloud.GetWorkspaceVolumeAsync(workspace.ProviderVolumeId, ct) : null;
                if (workspace.ProviderVolumeId is not null && volume is null) throw new InvalidOperationException("Retained volume is missing; never replace it automatically.");
                if (volume is null)
                {
                    var found = await cloud.FindWorkspaceVolumesAsync(VolumeLabels(workspace), ct);
                    if (found.Count > 1) throw new InvalidOperationException("Workspace volume ownership is ambiguous.");
                    volume = found.SingleOrDefault();
                }
                if (volume is null)
                {
                    if (evidence.VolumeAttempted) throw new InvalidOperationException("Volume allocation outcome is unknown.");
                    evidence.VolumeAttempted = true;
                    await SaveAsync(op, evidence, "volume", null, ct, release: false);
                    var labels = VolumeLabels(workspace); labels["created-for"] = op.Id;
                    var allocation = await cloud.CreateWorkspaceVolumeAsync("ws-" + workspace.Id.Replace('_', '-'), workspace.VolumeSizeGb, workspace.Region, labels, ct);
                    volume = allocation.Volume;
                    if (allocation.Action is not null) evidence.Actions.Add(allocation.Action);
                    evidence.Actions.AddRange(allocation.NextActions);
                }
                WorkspaceOwnership.Require(volume.Labels, VolumeLabels(workspace));
                if (volume.Region != workspace.Region || volume.SizeGb != workspace.VolumeSizeGb || volume.ServerId is not null)
                    throw new InvalidOperationException("Retained volume placement or writer is unconfirmed.");
                evidence.NewVolume = workspace.VolumeFilesystemUuid is null &&
                    volume.Labels.TryGetValue("created-for", out var creator) && creator == op.Id;
                if (workspace.VolumeFilesystemUuid is null && !evidence.NewVolume)
                    throw new InvalidOperationException("Existing volume filesystem ownership must be reconciled, not initialized.");
                var volumeId = volume.Id;
                var localCheckouts = evidence.NewVolume && options.Value.LocalCheckouts;
                await SaveAsync(op, evidence, "volume-ready", (_, _, fresh) =>
                {
                    fresh.ProviderVolumeId = volumeId; fresh.VolumeStatus = "creating";
                    if (localCheckouts) fresh.StorageLayout = 2;
                }, ct); break;
            case "volume-ready":
                if (LocalOnly(workspace, vm)) { await SaveAsync(op, evidence, "firewall", null, ct); break; }
                if (!await WaitActionsAsync(cloud, evidence, ct)) { await SaveAsync(op, evidence, op.Step, null, ct); break; }
                await SaveAsync(op, evidence, "firewall", (_, _, fresh) => fresh.VolumeStatus = "retained", ct); break;
            case "firewall":
                var firewallMatches = await cloud.FindWorkspaceFirewallsAsync(ComputeLabels(workspace, vm), ct);
                if (firewallMatches.Count > 1) throw new InvalidOperationException("Workspace firewall ownership is ambiguous.");
                var firewall = firewallMatches.SingleOrDefault();
                if (firewall is null)
                {
                    if (evidence.FirewallAttempted) throw new InvalidOperationException("Firewall allocation outcome is unknown.");
                    evidence.FirewallAttempted = true;
                    await SaveAsync(op, evidence, op.Step, null, ct, release: false);
                    firewall = await cloud.CreateWorkspaceFirewallAsync("ws-" + vm.Id.Replace('_', '-') + "-g" + vm.Generation,
                        options.Value.ManagementAddresses, ComputeLabels(workspace, vm), ct);
                }
                await cloud.EnsureWorkspaceFirewallRulesAsync(firewall.Id, options.Value.ManagementAddresses, ComputeLabels(workspace, vm), ct);
                var firewallId = firewall.Id;
                await SaveAsync(op, evidence, "allocate", (_, fresh, _) => fresh.ProviderFirewallId = firewallId, ct); break;
            case "allocate":
                if (evidence.VultrCustomIso159Snapshot &&
                    !IsVultrCustomIso159(await cloud.GetWorkspaceImageAsync(op.ProviderImage, ct), op.ProviderImage))
                    throw new InvalidOperationException("The trusted Vultr custom snapshot metadata changed.");
                var matches = await cloud.FindWorkspaceServersAsync(ComputeLabels(workspace, vm), ct);
                if (matches.Count > 1) throw new InvalidOperationException("Workspace compute allocation is ambiguous.");
                var server = matches.SingleOrDefault();
                if (server is null)
                {
                    if (evidence.AllocationAttempted) throw new InvalidOperationException("Compute allocation outcome is unknown; no new VM was created.");
                    var savedBootstrap = JsonSerializer.Deserialize<WorkspaceBootstrapSecret>(await SecretAsync(vm.SshBootstrapSecretRef!, ct), Json)!;
                    var userData = WorkspaceBootstrap.CloudConfig(savedBootstrap, ssh.Value.PublicKey, workspace.Name);
                    evidence.AllocationAttempted = true;
                    await SaveAsync(op, evidence, op.Step, null, ct, release: false);
                    var allocated = await cloud.CreateWorkspaceServerAsync(new("ws-" + vm.Id.Replace('_', '-') + "-g" + vm.Generation,
                        op.Sku, op.Region, op.ProviderImage, userData, vm.ProviderFirewallId!, ComputeLabels(workspace, vm)), ct);
                    server = allocated.Server; evidence.Actions.Add(allocated.Action);
                }
                var captured = server;
                await SaveAsync(op, evidence, "server-ready", (_, fresh, _) =>
                { fresh.ProviderServerId = captured.Id; fresh.ProviderIpId = captured.PrimaryIpId; fresh.IpAddress = captured.Ipv4; fresh.Phase = "provisioning"; }, ct); break;
            case "server-ready":
                if (!await WaitActionsAsync(cloud, evidence, ct)) { await SaveAsync(op, evidence, op.Step, null, ct); break; }
                var running = await cloud.GetWorkspaceServerAsync(vm.ProviderServerId!, ct)
                    ?? throw new WorkspaceOperationFailureException("server_absent");
                try { WorkspaceOwnership.Require(running.Labels, ComputeLabels(workspace, vm)); }
                catch (InvalidOperationException error)
                { throw new WorkspaceOperationFailureException("server_ownership_mismatch", inner: error); }
                if (running.Sku != op.Sku || running.Region != op.Region || running.ImageId != op.ProviderImage)
                    throw new WorkspaceOperationFailureException("server_placement_mismatch");
                if (running.Status != "running" || !running.FirewallsApplied || !running.FirewallIds!.Contains(vm.ProviderFirewallId!))
                { await SaveAsync(op, evidence, op.Step, null, ct); break; }
                try { await cloud.SecureWorkspacePrimaryIpAsync(running, ComputeLabels(workspace, vm), ct); }
                catch (InvalidOperationException error)
                { throw new WorkspaceOperationFailureException("primary_ip_invariant", inner: error); }
                if (StockImage(vm, op))
                {
                    evidence.ProvisionDeadline ??= Now.AddMinutes(ProvisionMinutes);
                    await SaveAsync(op, evidence, "provision", (_, fresh, _) =>
                    { fresh.ProviderIpId = running.PrimaryIpId; fresh.IpAddress = running.Ipv4; }, ct); break;
                }
                if (vm.Kind == DevelopmentWorkspaceVmKinds.Ephemeral)
                    evidence.SshReadinessDeadline ??= Now.AddMinutes(2);
                await SaveAsync(op, evidence, LocalOnly(workspace, vm) ? "bootstrap" : vm.Kind == "primary" ? "attach" : "ssh-ready", (_, fresh, _) =>
                { fresh.ProviderIpId = running.PrimaryIpId; fresh.IpAddress = running.Ipv4; }, ct); break;
            case "provision":
                await ProvisionStepAsync(workspace, vm, op, evidence, ct); break;
            case "ssh-ready":
                if (vm.Kind != DevelopmentWorkspaceVmKinds.Ephemeral || evidence.SshReadinessDeadline is null)
                    throw new InvalidOperationException("Ephemeral SSH readiness deadline is missing.");
                if (Now >= evidence.SshReadinessDeadline)
                    throw new InvalidOperationException("Ephemeral management SSH did not become ready within the startup deadline.");
                if (!await runtime.CheckSshReadinessAsync(Target(vm), ct))
                {
                    logger?.LogInformation("Workspace operation {OperationId} is waiting for pinned management SSH during ephemeral startup.", op.Id);
                    await SaveAsync(op, evidence, op.Step, null, ct);
                    break;
                }
                if (Now >= evidence.SshReadinessDeadline)
                    throw new InvalidOperationException("Ephemeral management SSH exceeded the startup deadline.");
                evidence.SshReadyAt = Now;
                await SaveAsync(op, evidence, "bootstrap", null, ct); break;
            case "attach":
                if (LocalOnly(workspace, vm)) { await SaveAsync(op, evidence, "bootstrap", null, ct); break; }
                if (workspace.VolumeAttachedVmId is not null && workspace.VolumeAttachedVmId != vm.Id)
                    throw new InvalidOperationException("A previous primary writer is not fenced.");
                var attach = await cloud.AttachWorkspaceVolumeAsync(workspace.ProviderVolumeId!, vm.ProviderServerId!, VolumeLabels(workspace), ct);
                if (attach is not null) evidence.Actions.Add(attach);
                await SaveAsync(op, evidence, "mount", (_, fresh, parent) =>
                { fresh.Phase = "attaching"; parent.VolumeAttachedVmId = fresh.Id; parent.VolumeStatus = "attaching"; }, ct); break;
            case "mount":
                if (LocalOnly(workspace, vm)) { await SaveAsync(op, evidence, "bootstrap", null, ct); break; }
                if (!await WaitActionsAsync(cloud, evidence, ct)) { await SaveAsync(op, evidence, op.Step, null, ct); break; }
                var attached = await cloud.GetWorkspaceVolumeAsync(workspace.ProviderVolumeId!, ct) ?? throw new InvalidOperationException("Retained volume disappeared.");
                WorkspaceOwnership.Require(attached.Labels, VolumeLabels(workspace));
                // Raw block storage carries no provider-side filesystem record; the guest probe verifies ext4 and its UUID.
                var guestFilesystem = cloud.WorkspaceVolumesFormatInGuest && attached.Filesystem is null;
                if (attached.ServerId != vm.ProviderServerId)
                    throw new InvalidOperationException("Retained volume attachment is unconfirmed.");
                if (attached.Filesystem != "ext4" && !guestFilesystem)
                    throw new WorkspaceVolumeRefusedException("the provider reports no ext4 filesystem and this provider does not format in the guest.");
                var deviceId = cloud.GetWorkspaceVolumeDeviceId(attached);
                // Only a volume this operation created may be formatted, and the guest refuses any existing signature.
                var guestFormat = guestFilesystem && evidence.NewVolume && workspace.VolumeFilesystemUuid is null;
                var probe = VolumeResult(guestFormat
                    ? await runtime.VolumeFormatAsync(Target(vm), deviceId, ct)
                    : await runtime.VolumeProbeAsync(Target(vm), deviceId, ct));
                var uuid = probe.GetProperty("filesystemUuid").GetString()!;
                if (string.IsNullOrWhiteSpace(uuid) || workspace.VolumeFilesystemUuid is not null && workspace.VolumeFilesystemUuid != uuid)
                    throw new WorkspaceVolumeRefusedException("the filesystem UUID differs from its recorded identity.");
                evidence.VolumeDeviceId = deviceId;
                evidence.MigrateStorageLayout = workspace.StorageLayout == 1 && !evidence.NewVolume &&
                    options.Value.LocalCheckouts && options.Value.MigrateExistingCheckouts;
                await SaveAsync(op, evidence, "bootstrap", (_, fresh, parent) =>
                { parent.VolumeFilesystemUuid = uuid; fresh.Phase = "bootstrapping"; }, ct); break;
            case "bootstrap":
                // Operations checkpointed before the SSH gate must pass it before any bootstrap side effect.
                if (vm.Kind == DevelopmentWorkspaceVmKinds.Ephemeral && evidence.SshReadyAt is null)
                {
                    evidence.SshReadinessDeadline ??= Now.AddMinutes(2);
                    await SaveAsync(op, evidence, "ssh-ready", null, ct);
                    break;
                }
                if (evidence.GitRecovery is { } recovery)
                {
                    await RefreshRepositoryCredentialAsync(vm, ct, force: true);
                    await runtime.VerifyGitRecoverySourceAsync(Target(vm), recovery, ct);
                }
                if (vm.EnrolledAt is not null)
                {
                    var recovered = Result(await runtime.CallAsync(Target(vm), op.Id, "status", null, ct));
                    if (recovered.GetProperty("phase").GetString() != "Ready" ||
                        recovered.GetProperty("vmId").GetString() != vm.Id ||
                        recovered.GetProperty("generation").GetInt64() != vm.Generation ||
                        recovered.GetProperty("kind").GetString() != vm.Kind)
                        throw new InvalidOperationException("Accepted enrollment has no ready runtime.");
                    await SaveAsync(op, evidence, "session", (_, machine, owner) => FinishBootstrap(machine, owner, evidence), ct);
                    break;
                }
                var identity = JsonSerializer.Deserialize<WorkspaceBootstrapSecret>(await SecretAsync(vm.SshBootstrapSecretRef!, ct), Json)!;
                if (evidence.GitRecovery is null) await RefreshRepositoryCredentialAsync(vm, ct, force: true);
                var endpoint = new Uri(new Uri(options.Value.ApiBaseUrl.TrimEnd('/') + "/"), "api/development-workspaces/runtime/enroll");
                if (endpoint.Scheme != "https") throw new InvalidOperationException("VM enrollment requires public authenticated HTTPS.");
                var bootstrapResponse = await runtime.BootstrapAsync(Target(vm), RuntimeConfig(workspace, vm, evidence), new
                {
                    url = endpoint.AbsoluteUri, token = identity.EnrollmentToken, vmId = vm.Id, generation = vm.Generation,
                    operationId = op.Id, expiresAt = vm.EnrollmentTokenExpiresAt!.Value.ToUnixTimeSeconds()
                }, ct);
                if (!WorkspaceBootstrapRejection.IsSuccess(bootstrapResponse))
                {
                    var rejection = WorkspaceBootstrapRejection.Capture(bootstrapResponse, Now);
                    evidence.LastBootstrapRejection = rejection;
                    logger?.LogWarning("Workspace operation {OperationId} bootstrap rejection: {BootstrapRejection}",
                        op.Id, JsonSerializer.Serialize(rejection, Json));
                    await SaveAsync(op, evidence, op.Step, null, ct, release: false);
                    throw new InvalidOperationException("Workspace bootstrap refused the action.");
                }
                Result(bootstrapResponse);
                await SaveAsync(op, evidence, "session", (_, machine, owner) => FinishBootstrap(machine, owner, evidence), ct); break;
            case "session":
                await RefreshRuntimeAsync(workspace, vm, op.Id, ct);
                await SaveAsync(op, evidence, "ready", (fresh, machine, _) =>
                {
                    machine.Phase = "ready"; machine.GatewayReady = true; machine.LastReadyAt = Now; machine.LastHeartbeatAt = Now;
                    machine.LastActivityAt = Now; fresh.Status = "completed";
                    fresh.LeaseOwner = null; fresh.LeaseToken = null; fresh.LeaseExpiresAt = null;
                }, ct); break;
            default: throw new InvalidOperationException("Unknown workspace start stage.");
        }
    }

    internal const int ProvisionMinutes = 45;

    private static bool IsVultrCustomIso159(WorkspaceCloudImage? image, string id) =>
        image is { Status: "available", Type: "snapshot", Architecture: "x86", OsFlavor: "iso",
            ProviderOsId: 159, ProviderArchitecture: "x64", ProviderStatus: "complete" }
        && image.Id == id;

    private async Task RequireVultrCustomRegistrationAsync(DevelopmentWorkspace workspace, DevelopmentWorkspaceVm vm,
        DevelopmentWorkspaceOperation op, CancellationToken ct)
    {
        if (workspace.Id != vm.WorkspaceId || workspace.Id != op.WorkspaceId || vm.Id != op.VmId ||
            workspace.OrganizationId != vm.OrganizationId || workspace.ProviderAccountId != vm.ProviderAccountId ||
            vm.ProviderAccountId != op.ProviderAccountId || vm.ImageId != op.ImageId ||
            vm.ProviderImage != op.ProviderImage ||
            !string.Equals(vm.ImageManifestSha256, op.ImageManifestSha256, StringComparison.OrdinalIgnoreCase) ||
            vm.Architecture != "linux/amd64" ||
            !policy.Value.Images.TryGetValue(op.ImageId, out var image) ||
            !image.AllowVultrCustomIso159Snapshot || image.Source != WorkspaceRecipe.SnapshotSource ||
            !image.Enabled || !image.RuntimeQualified || image.QualifiedAt is null || image.QualifiedAt > Now ||
            image.Architecture != "linux/amd64" || !image.HasSupportedT3Protocol() ||
            image.ProviderAccountId != op.ProviderAccountId || image.ProviderImageId != op.ProviderImage ||
            !string.Equals(image.ManifestSha256, op.ImageManifestSha256, StringComparison.OrdinalIgnoreCase) ||
            op.ImageManifestSha256.Length != 64 || !op.ImageManifestSha256.All(Uri.IsHexDigit) ||
            !image.AllowedRegions.Contains(op.Region, StringComparer.Ordinal) ||
            workspace.Region != op.Region || vm.Region != op.Region ||
            !await db.ProviderAccounts.AsNoTracking().AnyAsync(x => x.Id == op.ProviderAccountId &&
                x.OrganizationId == vm.OrganizationId && x.ProviderType == CloudProvider.Vultr && x.Enabled, ct))
            throw new InvalidOperationException("The trusted Vultr custom snapshot has no matching qualified registration and reservation.");
    }

    // Policy images keep their source; a stock image is only trusted for the exact provider image it names.
    private bool StockImage(DevelopmentWorkspaceVm vm, DevelopmentWorkspaceOperation op) =>
        policy.Value.Images.TryGetValue(vm.ImageId, out var image) && image.IsStockUbuntu()
        && image.ProviderImageId == op.ProviderImage;

    // Only a simulator installation's Hetzner account may run a stock Ubuntu arm64 VM; everything else is amd64.
    private async Task<bool> SimulatorArm64Async(DevelopmentWorkspaceVm vm, DevelopmentWorkspaceOperation op, CancellationToken ct) =>
        vm.Architecture == WorkspaceArchitecture.SimulatorArm64 && StockImage(vm, op)
        && policy.Value.Images.TryGetValue(vm.ImageId, out var image) && image.IsSimulatorArm64(hetzner?.Value)
        && image.ProviderAccountId == op.ProviderAccountId && vm.ProviderAccountId == op.ProviderAccountId
        && await db.ProviderAccounts.AsNoTracking().AnyAsync(x => x.Id == op.ProviderAccountId &&
            x.OrganizationId == vm.OrganizationId && x.ProviderType == CloudProvider.Hetzner && x.Enabled, ct);

    private async Task ProvisionStepAsync(DevelopmentWorkspace workspace, DevelopmentWorkspaceVm vm, DevelopmentWorkspaceOperation op, Evidence evidence, CancellationToken ct)
    {
        if (!StockImage(vm, op) || evidence.ProvisionDeadline is null)
            throw new InvalidOperationException("Stock workspace provisioning has no reserved recipe or deadline.");
        if (Now >= evidence.ProvisionDeadline)
            throw new WorkspaceProvisionException($"did not finish within {ProvisionMinutes} minutes.");
        var architecture = await SimulatorArm64Async(vm, op, ct)
            ? WorkspaceArchitecture.SimulatorArm64 : WorkspaceArchitecture.Amd64;
        if (vm.Architecture != architecture)
            throw new InvalidOperationException("Stock workspace provisioning has no reserved recipe or deadline.");
        var recipe = WorkspaceRecipe.Sha256For(architecture);
        var status = await runtime.GetProvisionStatusAsync(Target(vm), recipe, ct);
        switch (status.State)
        {
            case "Provisioned":
                logger?.LogInformation("Workspace operation {OperationId} provisioned its stock VM from the pinned recipe.", op.Id);
                if (vm.Kind == DevelopmentWorkspaceVmKinds.Ephemeral) evidence.SshReadyAt = Now;
                await SaveAsync(op, evidence, vm.Kind == "primary" && !LocalOnly(workspace, vm) ? "attach" : "bootstrap", null, ct);
                return;
            case "Failed":
                throw new WorkspaceProvisionException("failed: " + (status.Error ?? "no detail was reported") + ".");
            case "NotStarted" when evidence.ProvisionStarted:
                throw new WorkspaceProvisionException("stopped without a result; replace this VM.");
            case "NotStarted":
                evidence.ProvisionStarted = true;
                await SaveAsync(op, evidence, op.Step, null, ct, release: false);
                await runtime.StartProvisioningAsync(Target(vm), RecipeDirectory(architecture), recipe, ct);
                logger?.LogInformation("Workspace operation {OperationId} started stock VM provisioning.", op.Id);
                break;
        }
        await SaveAsync(op, evidence, op.Step, null, ct);
    }

    // Messages carry only the guest's bounded, output-free recipe failure reason.
    private sealed class WorkspaceProvisionException(string message) : Exception(message);

    private sealed class WorkspaceOperationFailureException(
        string failureSite, WorkspaceCloudAction? action = null, Exception? inner = null)
        : InvalidOperationException("Workspace reconciliation invariant failed.", inner)
    {
        public string FailureSite { get; } = failureSite;
        public WorkspaceCloudAction? Action { get; } = action;
    }

    private sealed record WorkspaceOperationFailureDiagnostic(
        string ExceptionType, string FailureSite, string? ProviderActionStatus,
        string? ProviderActionErrorCode, string? ProviderFailureType, string? ProviderFailureStage,
        int? ProviderFailureExitCode, string? ProviderFailureCategory)
    {
        public static WorkspaceOperationFailureDiagnostic From(Exception error)
        {
            var action = (error as WorkspaceOperationFailureException)?.Action;
            var actionStatus = action?.Status is "error" or "running" or "success" ? action.Status : null;
            return new(
                error switch
                {
                    WorkspaceOperationFailureException => nameof(WorkspaceOperationFailureException),
                    HttpRequestException => nameof(HttpRequestException),
                    KeyNotFoundException => nameof(KeyNotFoundException),
                    InvalidOperationException => nameof(InvalidOperationException),
                    ArgumentException => nameof(ArgumentException),
                    System.Text.Json.JsonException => nameof(System.Text.Json.JsonException),
                    TimeoutException => nameof(TimeoutException),
                    _ => "Exception"
                },
                error is WorkspaceOperationFailureException failure ? SafeFailureSite(failure.FailureSite) : "unclassified",
                actionStatus,
                WorkspaceProviderDiagnostics.SafeActionErrorCode(action?.ErrorCode),
                WorkspaceProviderDiagnostics.SafeFailureType(action?.FailureType),
                WorkspaceProviderDiagnostics.SafeFailureStage(action?.FailureStage),
                WorkspaceProviderDiagnostics.SafeFailureExitCode(action?.FailureExitCode),
                WorkspaceProviderDiagnostics.SafeFailureCategory(action?.FailureCategory));
        }

        private static string SafeFailureSite(string site) => site is
            "provider_action_failed" or "server_absent" or "server_ownership_mismatch"
            or "server_placement_mismatch" or "primary_ip_invariant" ? site : "unclassified";
    }

    private static string RecipeDirectory(string architecture)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "development-workspaces");
        var shipped = Path.Combine(directory, "image", architecture == WorkspaceArchitecture.SimulatorArm64
            ? "manifest.lock.arm64-sim.json" : "manifest.lock.json");
        if (!File.Exists(shipped) || Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(shipped))) != WorkspaceRecipe.Sha256For(architecture))
            throw new InvalidOperationException("The worker's provisioning recipe differs from its pinned workspace recipe.");
        return directory;
    }

    private void FinishBootstrap(DevelopmentWorkspaceVm vm, DevelopmentWorkspace workspace, Evidence evidence)
    {
        if (vm.EnrolledAt is null) throw new InvalidOperationException("The one-time enrollment was not durably accepted.");
        if (LocalOnly(workspace, vm)) return;
        if (vm.Kind == "primary")
        {
            workspace.VolumeStatus = "mounted";
            // A Ready runtime with the migration request has cut the volume over (or found it already cut over).
            if (evidence.MigrateStorageLayout) workspace.StorageLayout = 2;
        }
        else { vm.BaseVerifiedGeneration = vm.Generation; vm.BaseVerifiedAt = Now; }
    }

    private object RuntimeConfig(DevelopmentWorkspace workspace, DevelopmentWorkspaceVm vm, Evidence evidence)
    {
        var config = new Dictionary<string, object>
        {
            ["vmId"] = vm.Id, ["generation"] = vm.Generation, ["kind"] = vm.Kind,
            ["uid"] = 2000, ["gid"] = 2000, ["workspace"] = "/workspace"
        };
        config["observedTerminalInputs"] = options.Value.ObservedTerminalInputs;
        var units = options.Value.PreviewServices.Values.Select(x => x.SupervisedUnit).Where(x => x is not null).ToArray();
        if (units.Any(unit => !System.Text.RegularExpressions.Regex.IsMatch(unit!, "^municode-preview-[a-z0-9-]{1,24}\\.service$")))
            throw new InvalidOperationException("Preview supervision requires an explicitly registered Workspaces preview unit.");
        config["infrastructureUnits"] = new[] { "municode-t3.service" }.Concat(units!).ToArray();
        config["stopUnits"] = new[] { "municode-t3.service" }.Concat(units!).ToArray();
        if (LocalOnly(workspace, vm))
        {
            config["storageLayout"] = 3;
            config["volume"] = null!;
        }
        else if (vm.Kind == "primary")
        {
            var deviceId = evidence.VolumeDeviceId ?? "scsi-0HC_Volume_" + workspace.ProviderVolumeId;
            config["volume"] = new
            {
                device = "/dev/disk/by-id/" + deviceId,
                providerDeviceId = deviceId,
                providerVolumeId = workspace.ProviderVolumeId, filesystemUuid = workspace.VolumeFilesystemUuid,
                initializeOwner = evidence.NewVolume,
                owner = new { organizationId = workspace.OrganizationId, workspaceId = workspace.Id,
                    providerAccountId = workspace.ProviderAccountId, location = workspace.Region, providerVolumeId = workspace.ProviderVolumeId }
            };
            if (workspace.StorageLayout == 2 || evidence.MigrateStorageLayout)
            {
                config["storageLayout"] = 2;
                if (evidence.MigrateStorageLayout) config["migrateStorageLayout"] = true;
                // Only sent when changed, so the default stays compatible with earlier layout 2 images.
                if (options.Value.CheckpointIntervalSeconds != DevelopmentWorkspaceWorkerOptions.DefaultCheckpointIntervalSeconds)
                    config["checkpointIntervalSeconds"] = options.Value.CheckpointIntervalSeconds;
            }
            if (options.Value.BackupRecipient is not null)
                config["backup"] = new { transport = "management-ssh-stream", recipient = options.Value.BackupRecipient,
                    keyRecoveryId = options.Value.BackupRecoveryId, destinationIdentity = options.Value.BackupDestinationIdentity,
                    retentionDays = options.Value.BackupRetentionDays };
        }
        else
        {
            config["ignoredDataAcknowledged"] = vm.IgnoredDataAcknowledgedAt is not null;
            config["repositories"] = new[] { new { path = "/workspace/repos/project", origin = vm.Repository,
                baseSha = vm.BaseCommit, branch = vm.WorkBranch, remoteRef = "refs/heads/" + vm.WorkBranch,
                defaultBranches = new[] { "main", "master" }, pushAuthorized = vm.PushAuthorized } };
        }
        return config;
    }

    private Task<string> SecretAsync(string reference, CancellationToken ct) =>
        secrets.GetAsync(JsonSerializer.Deserialize<StoredSecretReference>(reference, Json)
            ?? throw new InvalidOperationException("Workspace secret reference is invalid."), ct);

    private Task<StoredSecretReference> StoreAsync(DevelopmentWorkspaceVm vm, string name, string value, CancellationToken ct) =>
        secrets.PutAsync(new(vm.OrganizationId, value)
        { IntegrationId = "workspace-vm-" + vm.Id, CredentialGeneration = WorkspaceBootstrap.Generation(vm.Generation) + "-" + name }, ct);
}
