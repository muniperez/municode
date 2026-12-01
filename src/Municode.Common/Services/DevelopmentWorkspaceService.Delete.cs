using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Municode.Common.Models;

namespace Municode.Common.Services;

public sealed partial class DevelopmentWorkspaceService
{
    public Task<DevelopmentWorkspace> DeleteAsync(string workspaceId, string organizationId, bool confirmed, string actorId, CancellationToken ct) =>
        AtomicAsync(async () =>
        {
            var workspace = await FindAsync(workspaceId, organizationId, ct, allowDeletion: true);
            if (!confirmed)
                throw Invalid("workspace_delete_confirmation_required", "Confirm permanent deletion of the workspace and its retained files.");
            ValidateText(actorId, 256);
            var primary = Vm(workspace, workspace.PrimaryVmId, null);
            if (workspace.VolumeStatus == "deleted") return workspace;
            if (workspace.VolumeStatus == "deleting")
            {
                var existing = await db.DevelopmentWorkspaceOperations.SingleAsync(x => x.Id == primary.OperationId, ct);
                try
                {
                    if (JsonNode.Parse(existing.ProviderEvidenceJson ?? "{}") is JsonObject evidence
                        && evidence["force"]?.GetValue<bool>() == true)
                        throw Conflict("workspace_force_delete_requires_force",
                            "This workspace already has a force deletion in progress. Retry it only with --force.");
                }
                catch (JsonException)
                {
                    throw Conflict("workspace_delete_reconciliation_required",
                        "Deletion evidence is malformed. Preserve provider state and contact an operator.");
                }
                if (existing.Kind == "delete-workspace" && existing.Status == "failed")
                {
                    await WorkspaceMaintenanceMode.RequireAdmissionAsync(db, ct);
                    existing.Status = "pending"; existing.UpdatedAt = Now; existing.Revision++;
                    primary.Phase = "deleting"; Touch(primary); Touch(workspace);
                }
                return workspace;
            }

            await WorkspaceMaintenanceMode.RequireAdmissionAsync(db, ct);
            // A blocked stop of a local-only primary whose first boot never enrolled: its disk holds no
            // workspace data, so deleting the exact-owned VPS is the fence.
            var fence = workspace.StorageLayout == 3 && primary.Phase == "blocked" && primary.DesiredState == "stopped"
                && primary.ComputeReserved && primary.ProviderServerId is not null && primary.OperationId is not null
                && await db.DevelopmentWorkspaceOperations.AnyAsync(x => x.Id == primary.OperationId && x.VmId == primary.Id
                    && x.Kind == "stop" && x.Status == "blocked" && x.Generation == primary.Generation, ct)
                && await IsNeverEnrolledLocalPrimaryAsync(primary, ct);
            if (workspace.Vms.Any(vm => (vm.Phase != "stopped" && !(fence && vm.Id == primary.Id)) || vm.DesiredState != "stopped"
                    || vm.StartAfterStop || vm.GatewayReady
                    || (!(workspace.StorageLayout == 3 && vm.Kind == DevelopmentWorkspaceVmKinds.Primary)
                        && (vm.ComputeReserved || vm.ProviderServerId is not null || vm.ProviderIpId is not null
                            || vm.ProviderFirewallId is not null || vm.RuntimeCredentialRef is not null)))
                || workspace.VolumeAttachedVmId is not null
                || await db.DevelopmentWorkspaceOperations.AnyAsync(x => x.WorkspaceId == workspaceId
                    && (x.Status == "running" || x.Status == "pending"), ct))
                throw Conflict("workspace_delete_requires_stop", "Stop all workspace VMs and wait for cleanup to finish before permanently deleting the workspace.");
            // A local primary whose starts all stopped before requesting a server has no VPS or local data.
            var neverAllocated = workspace.StorageLayout == 3 && primary.Generation > 0 && !fence
                && primary.ProviderServerId is null && !primary.ComputeReserved && primary.ProviderIpId is null
                && primary.ProviderFirewallId is null && primary.QuiescenceReceipt is null
                && await NeverRequestedProviderResourceAsync(primary, volume: false, ct);
            if (workspace.StorageLayout == 3 && primary.Generation > 0 && !fence && !neverAllocated
                && (primary.ProviderServerId is null || !primary.ComputeReserved
                    || primary.QuiescedGeneration != primary.Generation || primary.QuiescedOperationId is null
                    || string.IsNullOrWhiteSpace(primary.QuiescenceReceipt)))
                throw Conflict("workspace_local_compute_required",
                    "Reconcile the stopped local VPS and its data receipt before permanent deletion.");
            if (primary.ProviderAccountId != workspace.ProviderAccountId)
                throw Conflict("workspace_delete_account_mismatch", "The primary VM and workspace provider accounts differ. Contact an operator to reconcile them.");

            var operation = AddOperation(workspace, primary, "delete-workspace");
            operation.ProviderResourceId = workspace.ProviderVolumeId;
            operation.ProviderEvidenceJson = fence
                ? JsonSerializer.Serialize(new { requestedBy = actorId, requestedAt = Now, computeFence = UnenrolledBootstrapFence })
                : JsonSerializer.Serialize(new { requestedBy = actorId, requestedAt = Now });
            workspace.VolumeStatus = "deleting";
            if (fence) { primary.ErrorCode = null; primary.ErrorMessage = null; }
            primary.Phase = "deleting"; Touch(primary); Touch(workspace);
            return workspace;
        }, ct);

    public Task<DevelopmentWorkspace> ForceDeleteAsync(string workspaceId, string organizationId, string actorId, CancellationToken ct) =>
        AtomicAsync(async () =>
        {
            var workspace = await FindAsync(workspaceId, organizationId, ct, allowDeletion: true);
            ValidateText(actorId, 256);
            if (workspace.VolumeStatus == "deleted") return workspace;
            await WorkspaceMaintenanceMode.RequireAdmissionAsync(db, ct);

            var primary = Vm(workspace, workspace.PrimaryVmId, null);
            if (workspace.Vms.Any(vm => vm.ProviderAccountId != workspace.ProviderAccountId)
                || primary.ProviderAccountId != workspace.ProviderAccountId)
                throw Conflict("workspace_delete_account_mismatch",
                    "Recorded VM and workspace provider accounts differ. No provider resources were deleted; contact an operator to reconcile ownership.");

            var operations = await db.DevelopmentWorkspaceOperations
                .Where(x => x.WorkspaceId == workspace.Id && (x.Status == "running" || x.Status == "pending"))
                .ToListAsync(ct);
            if (operations.Any(x => x.LeaseToken is not null && x.LeaseExpiresAt > Now))
                throw Conflict("workspace_force_delete_operation_leased",
                    "A workspace operation still holds a live lease. Wait for it to finish or expire, then retry workspaces delete --force.");
            if (operations.Any(x => x.Status == "running" && x.Kind != "delete-workspace"))
                throw Conflict("workspace_force_delete_operation_uncertain",
                    "A non-deletion worker may still be performing provider changes after its lease expired. Reconcile that operation before retrying --force.");

            DevelopmentWorkspaceOperation operation;
            if (workspace.VolumeStatus == "deleting")
            {
                operation = await db.DevelopmentWorkspaceOperations.SingleOrDefaultAsync(
                    x => x.Id == primary.OperationId && x.Kind == "delete-workspace", ct)
                    ?? throw Conflict("workspace_force_delete_reconciliation_required",
                        "The pending deletion has no matching operation. Contact an operator to reconcile it.");
                if (operation.Status == "completed") return workspace;
                JsonObject evidence;
                try
                {
                    evidence = JsonNode.Parse(operation.ProviderEvidenceJson ?? "{}") as JsonObject
                        ?? throw Conflict("workspace_force_delete_reconciliation_required",
                            "Deletion evidence is malformed. Preserve provider state and contact an operator.");
                }
                catch (JsonException)
                {
                    throw Conflict("workspace_force_delete_reconciliation_required",
                        "Deletion evidence is malformed. Preserve provider state and contact an operator.");
                }
                evidence["force"] = true;
                evidence["forceRequestedBy"] ??= actorId;
                evidence["forceRequestedAt"] ??= Now;
                operation.ProviderEvidenceJson = evidence.ToJsonString(new JsonSerializerOptions(JsonSerializerDefaults.Web));
                operation.Status = "pending";
                operation.LeaseToken = null; operation.LeaseOwner = null; operation.LeaseExpiresAt = null;
                operation.ErrorCode = null; operation.ErrorMessage = null;
                operation.UpdatedAt = Now; operation.Revision++;
            }
            else
            {
                operation = AddOperation(workspace, primary, "delete-workspace");
                operation.ProviderResourceId = workspace.ProviderVolumeId;
                operation.ProviderEvidenceJson = JsonSerializer.Serialize(new
                {
                    force = true,
                    requestedBy = actorId,
                    requestedAt = Now,
                    forceRequestedBy = actorId,
                    forceRequestedAt = Now
                }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                workspace.VolumeStatus = "deleting";
            }

            foreach (var active in operations)
            {
                if (active.Id == operation.Id) continue;
                active.Status = "superseded";
                active.LeaseToken = null; active.LeaseOwner = null; active.LeaseExpiresAt = null;
                active.UpdatedAt = Now; active.Revision++;
            }
            var filesystemJobs = await db.DevelopmentWorkspaceFilesystemJobs
                .Where(x => x.WorkspaceId == workspace.Id && (x.State == "queued" || x.State == "running"))
                .ToListAsync(ct);
            foreach (var job in filesystemJobs)
            {
                if (job.State == "queued")
                {
                    job.State = "cancelled"; job.CompletedAt = Now; job.ErrorCode = "cancelled";
                    if (job.Kind == DevelopmentWorkspaceFilesystemJobKinds.DirectoryDeletion)
                        AuditDeletion(job, "cancelled");
                }
                else job.CancelRequested = true;
                job.UpdatedAt = Now; job.Revision++;
            }
            foreach (var vm in workspace.Vms)
            {
                vm.DesiredState = "stopped";
                vm.StartAfterStop = false;
                vm.GatewayReady = false;
                vm.Phase = "deleting";
                vm.ErrorCode = null; vm.ErrorMessage = null;
                if (vm.Id != primary.Id) vm.OperationId = null;
                Touch(vm);
            }
            primary.OperationId = operation.Id;

            var routes = await db.DevelopmentWorkspaceGatewayRoutes
                .Where(x => x.WorkspaceId == workspace.Id && x.OrganizationId == workspace.OrganizationId && x.RevokedAt == null)
                .ToListAsync(ct);
            foreach (var route in routes) route.RevokedAt = Now;
            var sessions = await db.DevelopmentWorkspaceGatewaySessions
                .Where(x => x.WorkspaceId == workspace.Id && x.OrganizationId == workspace.OrganizationId && x.RevokedAt == null)
                .ToListAsync(ct);
            foreach (var session in sessions) { session.RevokedAt = Now; session.Revision++; }
            Touch(primary); Touch(workspace);
            return workspace;
        }, ct);

    public Task<DevelopmentWorkspaceOperation> CompleteDeletionAsync(string operationId, string leaseToken, CancellationToken ct) =>
        AtomicAsync(async () =>
        {
            var (operation, primary) = await RequireClaimAsync(operationId, leaseToken, ct);
            var workspace = await FindAsync(primary.WorkspaceId, primary.OrganizationId, ct, allowDeletion: true);
            if (operation.Kind != "delete-workspace" || workspace.VolumeStatus != "deleting" || workspace.PrimaryVmId != primary.Id
                || (operation.ProviderResourceId is not null && operation.Step != "delete-verified-volume"
                    && !operation.Step.StartsWith("force-", StringComparison.Ordinal)))
                throw Conflict("workspace_operation_stale", "Operation no longer targets this workspace deletion.");

            db.DevelopmentWorkspaceGatewayRoutes.RemoveRange(await db.DevelopmentWorkspaceGatewayRoutes
                .Where(x => x.WorkspaceId == workspace.Id && x.OrganizationId == workspace.OrganizationId).ToListAsync(ct));
            db.DevelopmentWorkspaceGatewaySessions.RemoveRange(await db.DevelopmentWorkspaceGatewaySessions
                .Where(x => x.WorkspaceId == workspace.Id && x.OrganizationId == workspace.OrganizationId).ToListAsync(ct));
            foreach (var vm in workspace.Vms)
            {
                db.DevelopmentWorkspaceTaskLeases.RemoveRange(vm.TaskLeases);
                vm.Phase = "deleted"; vm.GatewayReady = false; vm.SshBootstrapSecretRef = null; vm.RepositoryCredentialRef = null;
                vm.EnrollmentTokenDigest = null; vm.EnrollmentTokenExpiresAt = null;
                vm.RuntimeTokenHash = null; vm.RuntimeTokenExpiresAt = null;
                vm.ErrorCode = null; vm.ErrorMessage = null;
                vm.ComputeReserved = false; vm.ProviderServerId = null; vm.ProviderIpId = null;
                vm.ProviderFirewallId = null; vm.ProviderActionId = null; vm.IpAddress = null;
                vm.RuntimeCredentialRef = null;
                vm.TaskSecretReferencesJson = null;
                if (operation.Step.StartsWith("force-", StringComparison.Ordinal))
                {
                    vm.Repository = null; vm.BaseRef = null; vm.BaseCommit = null; vm.WorkBranch = null;
                    vm.RepositoryCredentialRef = null; vm.GitSaveReceipt = null; vm.FinalHead = null;
                    vm.VerifiedRemoteRef = null; vm.VerifiedRemoteCommit = null; vm.QuiescenceReceipt = null;
                    vm.SshHostKey = null; vm.SshHostKeyFingerprint = null; vm.ResourceSampleJson = null;
                    vm.SshHostKeyGeneration = null; vm.ResourceSampleGeneration = null; vm.ResourceSampleReceivedAt = null;
                    vm.RuntimeCapabilities = null; vm.RuntimeTokenHash = null;
                    vm.NextImageId = null; vm.NextProfile = null; vm.NextPlanId = null;
                    vm.GitStatus = "not_applicable"; vm.GitSavedGeneration = null; vm.GitSavedOperationId = null;
                    vm.GitSavedAt = null; vm.FinalHead = null; vm.VerifiedRemoteRef = null; vm.VerifiedRemoteCommit = null;
                    vm.QuiescedAt = null; vm.QuiescedGeneration = null; vm.QuiescedOperationId = null;
                }
                Touch(vm);
            }
            workspace.VolumeStatus = "deleted"; workspace.ProviderVolumeId = null; workspace.VolumeFilesystemUuid = null;
            workspace.StorageMonthlyRate = 0;
            if (operation.Step.StartsWith("force-", StringComparison.Ordinal))
            {
                workspace.LastCheckpointAt = null;
                workspace.CheckpointStatus = null;
            }
            operation.Status = "completed"; operation.Step = "provider-absence-confirmed";
            operation.ErrorCode = null; operation.ErrorMessage = null;
            if (operation.ProviderEvidenceJson is { } evidenceJson && operation.Step == "provider-absence-confirmed")
            {
                try
                {
                    if (JsonNode.Parse(evidenceJson) is JsonObject evidence && evidence["force"]?.GetValue<bool>() == true)
                    {
                        operation.ProviderEvidenceJson = new JsonObject
                        {
                            ["force"] = true,
                            ["requestedBy"] = evidence["forceRequestedBy"]?.DeepClone() ?? evidence["requestedBy"]?.DeepClone(),
                            ["requestedAt"] = evidence["forceRequestedAt"]?.DeepClone() ?? evidence["requestedAt"]?.DeepClone(),
                            ["outcome"] = "provider-absence-confirmed"
                        }.ToJsonString(new JsonSerializerOptions(JsonSerializerDefaults.Web));
                        operation.ProviderResourceId = null; operation.ProviderActionId = null;
                    }
                }
                catch (JsonException)
                {
                    throw Conflict("workspace_force_delete_audit_invalid",
                        "Provider cleanup completed, but its minimal audit outcome cannot be recorded. Preserve the deletion record and contact an operator.");
                }
            }
            operation.LeaseToken = null; operation.LeaseOwner = null; operation.LeaseExpiresAt = null;
            operation.UpdatedAt = Now; operation.Revision++;
            Touch(workspace);
            return operation;
        }, ct);
}
