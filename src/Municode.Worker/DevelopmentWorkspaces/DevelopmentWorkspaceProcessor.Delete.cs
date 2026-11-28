using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Municode.Common.Models;
using Municode.Common.Providers;
using Municode.Common.Services;

namespace Municode.Worker.DevelopmentWorkspaces;

public sealed partial class DevelopmentWorkspaceProcessor
{
    private async Task DeleteStepAsync(IDevelopmentWorkspaceProvider cloud, DevelopmentWorkspace workspace,
        DevelopmentWorkspaceVm vm, DevelopmentWorkspaceOperation op, CancellationToken ct)
    {
        if (LocalOnly(workspace, vm))
        {
            await DeleteLocalStepAsync(cloud, workspace, vm, op, ct);
            return;
        }
        var labels = VolumeLabels(workspace);
        if (op.ProviderResourceId is not { } id)
        {
            if (vm.Generation != 0 || (await cloud.FindWorkspaceVolumesAsync(labels, ct)).Count != 0)
                throw DeleteBlocked("workspace_delete_volume_unrecorded", "The workspace may have storage but has no recorded volume ID. Contact an operator to reconcile the retained volume.");
        }
        else
        {
            var volume = await cloud.GetWorkspaceVolumeAsync(id, ct);
            if (volume is not null)
            {
                if (volume.Id != id || volume.Region != workspace.Region
                    || labels.Any(pair => !volume.Labels.TryGetValue(pair.Key, out var value) || value != pair.Value))
                    throw DeleteBlocked("workspace_delete_volume_mismatch", "The provider volume does not match the recorded workspace ownership or region. Contact an operator; do not relabel an unrelated volume.");
                if (volume.ServerId is not null)
                    throw DeleteBlocked("workspace_delete_volume_attached", "The provider says the retained volume is still attached. Reconcile and safely detach it before retrying.");
                if (op.Step == "pending")
                {
                    if ((await cloud.FindWorkspaceVolumesAsync(labels, ct)).Any(x => x.Id != id))
                        throw DeleteBlocked("workspace_delete_volume_unexpected", "Provider inventory contains more than one candidate volume. Contact an operator to reconcile it.");
                    await lifecycle.UpdateClaimedOperationAsync(op.Id, op.LeaseToken!, (fresh, _, _) =>
                    {
                        fresh.Step = "delete-verified-volume";
                        Release(fresh);
                    }, ct);
                    return;
                }
                await lifecycle.RenewOperationLeaseAsync(op.Id, op.LeaseToken!, ct);
                await cloud.DeleteWorkspaceVolumeAsync(id, labels, ct);
                if (await cloud.GetWorkspaceVolumeAsync(id, ct) is not null)
                    throw new InvalidOperationException("Volume deletion has not yet been confirmed.");
            }
            else if (op.Step != "delete-verified-volume")
                throw DeleteBlocked("workspace_delete_volume_unverified", "The recorded volume is missing before ownership could be verified. Restore access to the original provider account and retry.");

            if ((await cloud.FindWorkspaceVolumesAsync(labels, ct)).Count != 0)
                throw DeleteBlocked("workspace_delete_volume_unexpected", "Provider inventory still contains workspace-labelled storage. Contact an operator to reconcile it.");
        }

        await lifecycle.RenewOperationLeaseAsync(op.Id, op.LeaseToken!, ct);
        await DeleteWorkspaceCredentialsAsync(workspace, ct);
        await lifecycle.CompleteDeletionAsync(op.Id, op.LeaseToken!, ct);
        await DeleteResourceHistoryAsync(workspace.Id, null, ct);
    }

    private async Task DeleteLocalStepAsync(IDevelopmentWorkspaceProvider cloud, DevelopmentWorkspace workspace,
        DevelopmentWorkspaceVm vm, DevelopmentWorkspaceOperation op, CancellationToken ct)
    {
        if (op.ProviderResourceId is not null || workspace.ProviderVolumeId is not null ||
            workspace.VolumeAttachedVmId is not null || vm.DesiredState != "stopped" || vm.GatewayReady ||
            vm.StartAfterStop || op.Generation != vm.Generation)
            throw DeleteBlocked("workspace_delete_identity_mismatch", "Local disk deletion no longer targets a stopped primary.");
        var evidence = JsonSerializer.Deserialize<Evidence>(op.ProviderEvidenceJson ?? "{}", Json)!;
        if (evidence.RequestedBy is null || evidence.RequestedAt is null)
            throw DeleteBlocked("workspace_delete_confirmation_missing", "Permanent local disk deletion has no recorded confirmation.");
        if (vm.Generation == 0)
        {
            if (vm.ComputeReserved || vm.ProviderServerId is not null || vm.ProviderIpId is not null || vm.ProviderFirewallId is not null)
                throw DeleteBlocked("workspace_delete_identity_mismatch", "A never-started local workspace unexpectedly owns compute.");
        }
        else
        {
            if (vm.ProviderServerId is null || !vm.ComputeReserved || vm.AllocationOperationId is null ||
                vm.QuiescedGeneration != vm.Generation || vm.QuiescedOperationId is null || vm.QuiescenceReceipt is null)
                throw DeleteBlocked("workspace_delete_quiescence_missing", "Local disk deletion requires the original retained VPS and frozen stop receipt.");
            var stop = await db.DevelopmentWorkspaceOperations.AsNoTracking()
                .SingleAsync(x => x.Id == vm.QuiescedOperationId, ct);
            if (stop.Kind != "stop" || stop.Status != "completed" || stop.Step != "stopped" ||
                stop.VmId != vm.Id || stop.WorkspaceId != workspace.Id || stop.Generation != vm.Generation)
                throw DeleteBlocked("workspace_delete_quiescence_missing", "The local disk stop receipt has no completed matching stop operation.");
            using var receipt = JsonDocument.Parse(vm.QuiescenceReceipt);
            ValidateReceipt(receipt.RootElement, vm, stop, workspace, false);
            var labels = ComputeLabels(workspace, vm);
            if (op.Step == "pending")
            {
                var server = await cloud.GetWorkspaceServerAsync(vm.ProviderServerId, ct)
                    ?? throw DeleteBlocked("workspace_delete_compute_unverified", "The retained VPS is missing before deletion ownership could be verified.");
                WorkspaceOwnership.Require(server.Labels, labels);
                if (server.Region != vm.Region || server.Sku != vm.Sku || server.ImageId != vm.ProviderImage ||
                    server.PrimaryIpId != vm.ProviderIpId || server.Ipv4 != vm.IpAddress)
                    throw DeleteBlocked("workspace_delete_identity_mismatch", "The retained VPS placement or IP changed.");
                if ((await cloud.FindWorkspaceServersAsync(labels, ct)).Any(x => x.Id != server.Id) ||
                    (await cloud.FindWorkspaceFirewallsAsync(labels, ct)).Any(x => x.Id != vm.ProviderFirewallId))
                    throw DeleteBlocked("workspace_delete_identity_mismatch", "Provider inventory contains unexpected local compute resources.");
                var frozen = Result(await runtime.CallAsync(Target(vm), stop.Id, "status", null, ct));
                if (frozen.GetProperty("phase").GetString() != "Frozen" ||
                    frozen.GetProperty("vmId").GetString() != vm.Id ||
                    frozen.GetProperty("generation").GetInt64() != vm.Generation ||
                    frozen.GetProperty("kind").GetString() != vm.Kind)
                    throw DeleteBlocked("workspace_delete_quiescence_missing", "The retained local guest is not frozen under the recorded stop.");
                Result(await runtime.CallAsync(Target(vm), stop.Id, "receipt-validate",
                    new { receiptId = receipt.RootElement.GetProperty("receiptId").GetString() }, ct));
                evidence.DeleteCommitted = true;
                evidence.LocalDeleteServerId = vm.ProviderServerId;
                evidence.LocalDeleteIpId = vm.ProviderIpId;
                evidence.LocalDeleteFirewallId = vm.ProviderFirewallId;
                evidence.LocalDeleteAllocationId = vm.AllocationOperationId;
                await SaveAsync(op, evidence, "delete-local-server", null, ct);
                return;
            }
            if (!evidence.DeleteCommitted || evidence.LocalDeleteServerId != vm.ProviderServerId ||
                evidence.LocalDeleteIpId != vm.ProviderIpId || evidence.LocalDeleteFirewallId != vm.ProviderFirewallId ||
                evidence.LocalDeleteAllocationId != vm.AllocationOperationId)
                throw DeleteBlocked("workspace_delete_intent_missing", "Local VPS deletion has no matching durable ownership intent.");
            if (op.Step == "delete-local-server")
            {
                var server = await cloud.GetWorkspaceServerAsync(vm.ProviderServerId, ct);
                if (server is not null)
                {
                    WorkspaceOwnership.Require(server.Labels, labels);
                    var failedAction = false;
                    if (evidence.Actions.Count > 0)
                    {
                        var pending = evidence.Actions[0];
                        var action = await cloud.GetWorkspaceActionAsync(pending.Resource, pending.Id, ct);
                        if (action.Status is not ("success" or "error"))
                        { await SaveAsync(op, evidence, op.Step, null, ct); return; }
                        failedAction = action.Status == "error";
                        evidence.Actions.RemoveAt(0);
                        // Retire the terminal action before retrying a side effect whose reply may be lost.
                        await SaveAsync(op, evidence, op.Step, null, ct, release: false);
                        if (evidence.Actions.Count > 0)
                        { await SaveAsync(op, evidence, op.Step, null, ct); return; }
                    }
                    if (server.Status != "deleting" || failedAction)
                    {
                        await lifecycle.RenewOperationLeaseAsync(op.Id, op.LeaseToken!, ct);
                        var action = await cloud.DeleteWorkspaceServerAsync(server.Id, labels, ct);
                        if (action is not null) evidence.Actions.Add(action);
                    }
                    await SaveAsync(op, evidence, op.Step, null, ct);
                    return;
                }
                if ((await cloud.FindWorkspaceServersAsync(labels, ct)).Count != 0)
                    throw DeleteBlocked("workspace_delete_identity_mismatch", "Provider inventory still contains local workspace compute.");
                evidence.Actions.Clear();
                await SaveAsync(op, evidence, "delete-local-network", null, ct);
                return;
            }
            if (op.Step != "delete-local-network")
                throw DeleteBlocked("workspace_delete_intent_missing", "Unknown local disk deletion stage.");
            if (await cloud.GetWorkspaceServerAsync(vm.ProviderServerId, ct) is not null ||
                (await cloud.FindWorkspaceServersAsync(labels, ct)).Count != 0)
                throw DeleteBlocked("workspace_delete_compute_present", "Local VPS absence is not confirmed.");
            await lifecycle.RenewOperationLeaseAsync(op.Id, op.LeaseToken!, ct);
            if (vm.ProviderIpId is not null) await cloud.DeleteWorkspacePrimaryIpAsync(vm.ProviderIpId, labels, ct);
            if (vm.ProviderFirewallId is not null) await cloud.DeleteWorkspaceFirewallAsync(vm.ProviderFirewallId, labels, ct);
            if ((await cloud.FindWorkspaceFirewallsAsync(labels, ct)).Count != 0)
                throw new InvalidOperationException("Local workspace firewall deletion has not been confirmed.");
        }
        await lifecycle.RenewOperationLeaseAsync(op.Id, op.LeaseToken!, ct);
        await DeleteWorkspaceCredentialsAsync(workspace, ct);
        await lifecycle.CompleteDeletionAsync(op.Id, op.LeaseToken!, ct);
        await DeleteResourceHistoryAsync(workspace.Id, null, ct);
    }

    // After the lifecycle commit; any rows left by a failure here still expire through retention pruning.
    private async Task DeleteResourceHistoryAsync(string workspaceId, string? vmId, CancellationToken ct)
    {
        try { await lifecycle.DeleteResourceHistoryAsync(workspaceId, vmId, ct); }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            logger?.LogWarning("Dev environment resource history cleanup failed ({ErrorType}); retention expiry will remove it.", error.GetType().Name);
        }
    }

    private async Task DeleteWorkspaceCredentialsAsync(DevelopmentWorkspace workspace, CancellationToken ct)
    {
        var references = await db.DevelopmentWorkspaceGatewayRoutes.AsNoTracking()
            .Where(x => x.WorkspaceId == workspace.Id && x.OrganizationId == workspace.OrganizationId && x.T3CredentialReference != null)
            .Select(x => x.T3CredentialReference!).ToListAsync(ct);
        var vms = await db.DevelopmentWorkspaceVms.AsNoTracking().Where(x => x.WorkspaceId == workspace.Id).ToListAsync(ct);
        references.AddRange(vms.Select(x => x.SshBootstrapSecretRef).OfType<string>());
        references.AddRange(vms.Select(x => x.RuntimeCredentialRef).OfType<string>());
        var stored = references.Select(x => JsonSerializer.Deserialize<StoredSecretReference>(x, Json)
            ?? throw new InvalidOperationException("Cannot reconcile a workspace secret reference.")).ToList();
        if (secrets is OpenBaoSecretStore openBao)
        {
            // Older start generations may have cleared their references; the paths are generation-scoped.
            var generations = await db.DevelopmentWorkspaceOperations.AsNoTracking()
                .Where(x => x.WorkspaceId == workspace.Id && x.Kind == "start").Select(x => new { x.VmId, x.Generation }).Distinct().ToListAsync(ct);
            foreach (var generation in generations)
                foreach (var name in new[] { "bootstrap", "t3" })
                    stored.Add(openBao.GetIntegrationReference(workspace.OrganizationId, "workspace-vm-" + generation.VmId,
                        WorkspaceBootstrap.Generation(generation.Generation) + "-" + name));
        }
        foreach (var reference in stored.DistinctBy(x => (x.Provider, x.Path)))
            await secrets.DeleteAsync(reference, ct);
        foreach (var machine in vms)
            await tunnels.RemoveAsync(machine.Id, machine.Generation, ct);
    }

    private void RecordDeleteFailure(DevelopmentWorkspaceOperation op, DevelopmentWorkspaceVm vm, Exception error)
    {
        var blocked = error as DevelopmentWorkspaceException;
        op.ErrorCode = vm.ErrorCode = blocked?.Code ?? "workspace_delete_reconciliation_required";
        op.ErrorMessage = vm.ErrorMessage = blocked?.Message ??
            "Deletion could not be confirmed. Check provider and secret-store access, then retry permanent deletion. The workspace remains locked.";
        Release(op);
        if (blocked is null && op.Attempts < 5)
        {
            op.LeaseExpiresAt = Now.AddSeconds(5);
            vm.Phase = "deleting";
        }
        else
        {
            op.Status = "failed";
            vm.Phase = "delete_failed";
        }
    }

    private static DevelopmentWorkspaceException DeleteBlocked(string code, string message) => new(code, message, conflict: true);
}
