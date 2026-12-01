using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Municode.Common.Models;

namespace Municode.Common.Services;

public sealed partial class DevelopmentWorkspaceService
{
    public Task<DevelopmentWorkspace> RequestStartReconciliationAsync(string workspaceId, string organizationId,
        string vmId, long generation, CancellationToken ct) =>
        AtomicAsync(async () =>
        {
            var workspace = await FindAsync(workspaceId, organizationId, ct);
            var vm = workspace.Vms.SingleOrDefault(x => x.Id == vmId)
                ?? throw Invalid("workspace_vm_not_found", "VM was not found.");
            var operation = vm.OperationId is null ? null : await db.DevelopmentWorkspaceOperations
                .SingleOrDefaultAsync(x => x.Id == vm.OperationId, ct);
            if (operation is null)
                throw Conflict("workspace_operation_stale", "No current start operation can be reconciled.");
            if (operation.Kind == "start" && operation.Step == "reconciled-absent"
                && operation.Status == "failed" && operation.ErrorCode == "workspace_start_reconciled_absent"
                && operation.Generation == generation && vm.Generation == generation)
                return workspace;
            if (operation.Kind != "start" || operation.WorkspaceId != workspace.Id || operation.VmId != vm.Id
                || operation.Generation != generation || vm.Generation != generation || vm.OperationId != operation.Id)
                throw Conflict("workspace_operation_stale", "Operation no longer targets this workspace generation.");
            if (operation.Status == "pending" && operation.ProviderEvidenceJson is { } currentEvidence)
            {
                var current = ReconciliationEvidence(currentEvidence);
                if (HasReconciliationRequest(current)
                    && operation.LeaseToken is null
                    && (operation.LeaseExpiresAt is null || operation.LeaseExpiresAt <= Now))
                    return workspace;
            }
            if (operation.Status is not ("pending" or "failed") || operation.LeaseToken is not null
                || operation.LeaseOwner is not null || operation.LeaseExpiresAt > Now)
                throw Conflict("workspace_operation_stale", "Wait for the current workspace operation or worker lease before reconciliation.");
            if (vm.Phase != "blocked" || vm.DesiredState != "running" || !vm.ComputeReserved
                || vm.ErrorCode != "workspace_reconciliation_required")
                throw Conflict("workspace_operation_stale", "Only a blocked failed start with a retained compute reservation can be reconciled.");

            var evidence = ReconciliationEvidence(operation.ProviderEvidenceJson ?? "{}");
            evidence["reconcileRequested"] = true;
            operation.ProviderEvidenceJson = evidence.ToJsonString(new JsonSerializerOptions(JsonSerializerDefaults.Web));
            operation.Status = "pending";
            operation.LeaseOwner = null; operation.LeaseToken = null; operation.LeaseExpiresAt = null;
            operation.Revision++; operation.UpdatedAt = Now;
            Touch(vm); Touch(workspace);
            return workspace;
        }, ct);

    private static JsonObject ReconciliationEvidence(string json)
    {
        try
        {
            return JsonNode.Parse(json) as JsonObject
                ?? throw Conflict("workspace_operation_stale", "Operation evidence cannot be reconciled safely.");
        }
        catch (JsonException)
        {
            throw Conflict("workspace_operation_stale", "Operation evidence cannot be reconciled safely.");
        }
    }

    private static bool HasReconciliationRequest(JsonObject evidence) =>
        evidence["reconcileRequested"] is JsonValue flag
        && flag.TryGetValue<bool>(out var requested) && requested;

    public Task<DevelopmentWorkspaceOperation?> ClaimOperationAsync(string workerId, CancellationToken ct) =>
        AtomicAsync(async () =>
        {
            ValidateText(workerId, 128);
            var candidates = await db.DevelopmentWorkspaceOperations
                .Where(x => x.Status == "pending" || x.Status == "running")
                .ToListAsync(ct);
            foreach (var operation in candidates.OrderBy(x => x.UpdatedAt).ThenBy(x => x.Attempts)
                         .ThenBy(x => x.CreatedAt).ThenBy(x => x.Id))
            {
                if (operation.LeaseExpiresAt > Now) continue;
                var vm = await db.DevelopmentWorkspaceVms.SingleAsync(x => x.Id == operation.VmId, ct);
                if (vm.Generation != operation.Generation || vm.OperationId != operation.Id)
                {
                    operation.Status = "superseded"; operation.Revision++; operation.UpdatedAt = Now;
                    continue;
                }
                var now = Now;
                if (operation.Kind == "stop" && vm.ShutdownReason == "idle" && operation.Attempts == 0)
                {
                    if (vm.ShutdownDeadline is null || !CanCancelIdleStop(vm)
                        || !HasFreshHeartbeat(vm, now) || vm.LastActivityAt is null)
                        continue;
                    var workspace = await db.DevelopmentWorkspaces.SingleAsync(
                        x => x.Id == vm.WorkspaceId && x.OrganizationId == vm.OrganizationId, ct);
                    if (!HasIdleElapsed(vm, EffectiveIdleTimeout(workspace), now))
                    {
                        CancelUnclaimedIdleStop(vm, operation);
                        Touch(workspace);
                        continue;
                    }
                    if (vm.ShutdownDeadline > now) continue;
                    if (await HasUnresolvedTasksAsync(vm, ct))
                    {
                        await CancelIdleCoreAsync(workspace, vm, ct);
                        Touch(workspace);
                        continue;
                    }
                    vm.DesiredState = "stopped"; vm.Phase = "draining";
                    Touch(vm); Touch(workspace);
                }
                else if (operation.Kind == "stop" && vm.ShutdownDeadline > now) continue;
                operation.Status = "running"; operation.LeaseOwner = workerId;
                operation.LeaseToken = ids.NewId("workspacelease");
                operation.LeaseExpiresAt = Now.AddSeconds(Policy.OperationLeaseSeconds);
                operation.Attempts++; operation.Revision++; operation.UpdatedAt = Now;
                return operation;
            }
            return null;
        }, ct);

    public Task<DevelopmentWorkspaceOperation> RenewOperationLeaseAsync(string operationId, string leaseToken, CancellationToken ct) =>
        AtomicAsync(async () =>
        {
            var (operation, _) = await RequireClaimAsync(operationId, leaseToken, ct);
            operation.LeaseExpiresAt = Now.AddSeconds(Policy.OperationLeaseSeconds);
            operation.Revision++; operation.UpdatedAt = Now;
            return operation;
        }, ct);

    // Worker-only: invoke after checking the actual runtime/provider, never bind this to user input.
    // The delegate must perform database changes only; external calls happen before this fenced commit.
    public Task<DevelopmentWorkspaceOperation> UpdateClaimedOperationAsync(string operationId, string leaseToken,
        Action<DevelopmentWorkspaceOperation, DevelopmentWorkspaceVm, DevelopmentWorkspace> update, CancellationToken ct) =>
        AtomicAsync(async () =>
        {
            var (operation, vm) = await RequireClaimAsync(operationId, leaseToken, ct);
            var workspace = await FindAsync(vm.WorkspaceId, vm.OrganizationId, ct, allowDeletion: operation.Kind == "delete-workspace");
            update(operation, vm, workspace);
            if (vm.Generation != operation.Generation || vm.OperationId != operation.Id)
                throw Conflict("workspace_generation_stale", "Operation no longer targets this generation.");
            if (vm.Kind == DevelopmentWorkspaceVmKinds.Ephemeral && vm.Phase is "attaching" or "mounting" or "detaching")
                throw Conflict("workspace_vm_isolation", "Ephemeral VMs cannot enter retained-storage phases.");
            operation.Revision++; operation.UpdatedAt = Now; Touch(vm); Touch(workspace);
            return operation;
        }, ct);

    private async Task<(DevelopmentWorkspaceOperation Operation, DevelopmentWorkspaceVm Vm)> RequireClaimAsync(
        string operationId, string leaseToken, CancellationToken ct)
    {
        ValidateText(leaseToken, 256);
        var operation = await db.DevelopmentWorkspaceOperations.SingleOrDefaultAsync(x => x.Id == operationId, ct)
            ?? throw Invalid("workspace_operation_not_found", "Operation was not found.");
        var vm = await db.DevelopmentWorkspaceVms.SingleAsync(x => x.Id == operation.VmId, ct);
        if (operation.Status != "running" || operation.LeaseToken != leaseToken || operation.LeaseExpiresAt <= Now
            || operation.LeaseExpiresAt is null || operation.Generation != vm.Generation || vm.OperationId != operation.Id)
            throw Conflict("workspace_operation_stale", "Worker lease or generation is no longer current.");
        return (operation, vm);
    }

    public async Task<bool> CanDeleteComputeAsync(DevelopmentWorkspaceVm vm, DevelopmentWorkspaceOperation operation, CancellationToken ct)
    {
        if (operation.VmId != vm.Id || operation.Generation != vm.Generation || vm.OperationId != operation.Id
            || operation.Status != "running" || operation.LeaseExpiresAt is null || operation.LeaseExpiresAt <= Now
            || operation.Kind != "stop" || vm.DesiredState != "stopped" || vm.LastHeartbeatAt is null
            || vm.LastHeartbeatAt < Now.AddSeconds(-Policy.HeartbeatTimeoutSeconds)
            || vm.QuiescedGeneration != vm.Generation || vm.QuiescedOperationId != operation.Id
            || vm.QuiescedAt is null || string.IsNullOrWhiteSpace(vm.QuiescenceReceipt)
            || await HasUnresolvedTasksAsync(vm, ct))
            return false;
        if (vm.Kind == DevelopmentWorkspaceVmKinds.Primary)
            return !await db.DevelopmentWorkspaces.AnyAsync(x => x.Id == vm.WorkspaceId && x.StorageLayout == 3, ct);
        var discard = vm.DiscardGeneration == vm.Generation && vm.DiscardOperationId == operation.Id
            && vm.DiscardRequestedAt is not null && !string.IsNullOrWhiteSpace(vm.DiscardRequestedBy);
        var gitSaved = vm.GitSavedGeneration == vm.Generation && vm.GitSavedOperationId == operation.Id
            && vm.GitSavedAt >= vm.QuiescedAt && !string.IsNullOrWhiteSpace(vm.GitSaveReceipt)
            && Sha(vm.FinalHead, 40) && vm.FinalHead == vm.VerifiedRemoteCommit
            && vm.VerifiedRemoteRef == $"refs/heads/{vm.WorkBranch}" && vm.GitStatus == "saved";
        return discard || gitSaved;
    }

    public const string UnenrolledBootstrapFence = "unenrolled_bootstrap_failure_fenced_by_server_delete";

    // Start steps at which a failed or superseded allocation may own a server but cannot have enrolled: enrollment
    // needs a recorded server and is only requested by the bootstrap step. Earlier steps never create a server, and
    // the session step runs only after enrollment.
    public static readonly string[] PreEnrollmentStartSteps =
        ["allocate", "server-ready", "provision", "ssh-ready", "attach", "mount", "bootstrap"];

    // Start steps that run before the allocate step, so a start that stopped at one of them never requested a server.
    // A superseded start cannot advance: every claimed save is fenced by the VM's current operation.
    public static readonly string[] PreAllocationStartSteps =
        ["pending", "git-recovery-pending", "bootstrap-secret", "volume", "volume-ready", "firewall"];

    // Start steps that run before the volume step, so a start that stopped at one of them never requested a volume.
    private static readonly string[] PreVolumeStartSteps = ["pending", "git-recovery-pending", "bootstrap-secret"];

    // Durable proof that no start of this VM ever sent a create request for a provider volume (or a server). Every
    // started generation must have a single start that failed or was superseded before that step sent its request;
    // the step records volumeAttempted or allocationAttempted before sending, and a superseded start cannot save again.
    public async Task<bool> NeverRequestedProviderResourceAsync(DevelopmentWorkspaceVm vm, bool volume, CancellationToken ct)
    {
        if (vm.Generation == 0) return true;
        var operations = await db.DevelopmentWorkspaceOperations.AsNoTracking().Where(x => x.VmId == vm.Id)
            .Select(x => new { x.Kind, x.Step, x.Status, x.Generation, x.ProviderEvidenceJson }).ToListAsync(ct);
        if (operations.Any(x => x.Kind == "resume-local")) return false;
        var starts = operations.Where(x => x.Kind == "start").ToList();
        if (starts.Count != vm.Generation || starts.Select(x => x.Generation).Distinct().Count() != starts.Count
            || starts.Any(x => x.Generation < 1 || x.Generation > vm.Generation))
            return false;
        foreach (var start in starts)
        {
            if (start.Status is not ("failed" or "superseded")) return false;
            JsonObject? evidence;
            try { evidence = JsonNode.Parse(start.ProviderEvidenceJson ?? "{}") as JsonObject; }
            catch (JsonException) { return false; }
            if (evidence is null || Flag(evidence, "reconcileRequested")) return false;
            var safe = volume
                ? PreVolumeStartSteps.Contains(start.Step) || start.Step == "volume" && !Flag(evidence, "volumeAttempted")
                : PreAllocationStartSteps.Contains(start.Step) || start.Step == "allocate" && !Flag(evidence, "allocationAttempted");
            if (!safe) return false;
        }
        return true;

        static bool Flag(JsonObject evidence, string name) =>
            evidence[name] is not JsonValue value || !value.TryGetValue<bool>(out var flag) ? evidence[name] is not null : flag;
    }

    // A local-only primary keeps all workspace data on its VPS disk. The disk can hold no user data only when
    // the VM's single (first) start failed before enrollment and nothing ever admitted, ran or wrote work on it.
    public async Task<bool> IsNeverEnrolledLocalPrimaryAsync(DevelopmentWorkspaceVm vm, CancellationToken ct)
    {
        if (vm.Kind != DevelopmentWorkspaceVmKinds.Primary || vm.Generation != 1 || vm.EnrolledAt is not null
            || vm.AllocationOperationId is null || vm.ProviderServerId is null || vm.GatewayReady || vm.RuntimeTokenHash is not null
            || vm.QuiescedGeneration is not null || vm.QuiescenceReceipt is not null || vm.GitSavedGeneration is not null)
            return false;
        if (!await db.DevelopmentWorkspaces.AnyAsync(x => x.Id == vm.WorkspaceId && x.PrimaryVmId == vm.Id
                && x.StorageLayout == 3 && x.ProviderVolumeId == null && x.LastCheckpointAt == null && x.LastBackupAt == null, ct))
            return false;
        var operations = await db.DevelopmentWorkspaceOperations.AsNoTracking().Where(x => x.VmId == vm.Id)
            .Select(x => new { x.Id, x.Kind, x.Step, x.Status, x.Generation }).ToListAsync(ct);
        if (operations.Any(x => x.Kind == "resume-local"
                || x.Kind == "start" && x.Id != vm.AllocationOperationId
                || x.Kind == "stop" && x.Status == "completed"))
            return false;
        if (!operations.Any(x => x.Id == vm.AllocationOperationId && x.Kind == "start" && x.Generation == 1
                && PreEnrollmentStartSteps.Contains(x.Step) && x.Status is "failed" or "superseded"))
            return false;
        return !await db.DevelopmentWorkspaceGatewayRoutes.AnyAsync(x => x.VmId == vm.Id, ct)
            && !await db.DevelopmentWorkspaceGatewaySessions.AnyAsync(x => x.VmId == vm.Id, ct)
            && !await db.DevelopmentWorkspaceTaskLeases.AnyAsync(x => x.VmId == vm.Id, ct)
            && !await db.DevelopmentWorkspaceFilesystemJobs.AnyAsync(x => x.VmId == vm.Id, ct);
    }

    // Provider deletion fences a never-enrolled generation: it never had a gateway route, session or task.
    public async Task<bool> CanFenceUnenrolledComputeAsync(DevelopmentWorkspaceVm vm, DevelopmentWorkspaceOperation operation, CancellationToken ct)
    {
        if (operation.VmId != vm.Id || operation.Generation != vm.Generation || vm.OperationId != operation.Id
            || operation.Status != "running" || operation.LeaseExpiresAt is null || operation.LeaseExpiresAt <= Now
            || operation.Kind != "stop" || vm.DesiredState != "stopped" || vm.EnrolledAt is not null
            || vm.Kind != DevelopmentWorkspaceVmKinds.Primary
            || vm.AllocationOperationId is null || vm.GatewayReady || await HasUnresolvedTasksAsync(vm, ct))
            return false;
        if (await db.DevelopmentWorkspaces.AnyAsync(x => x.Id == vm.WorkspaceId && x.StorageLayout == 3, ct))
            return false;
        if (await db.DevelopmentWorkspaceGatewayRoutes.AnyAsync(x => x.VmId == vm.Id && x.Generation == vm.Generation && x.RevokedAt == null, ct)
            || await db.DevelopmentWorkspaceGatewaySessions.AnyAsync(x => x.VmId == vm.Id && x.Generation == vm.Generation && x.RevokedAt == null, ct))
            return false;
        return await db.DevelopmentWorkspaceOperations.AnyAsync(x => x.Id == vm.AllocationOperationId && x.VmId == vm.Id
            && x.Generation == vm.Generation && x.Kind == "start" && PreEnrollmentStartSteps.Contains(x.Step)
            && (x.Status == "superseded" || x.Status == "failed"), ct);
    }
}
