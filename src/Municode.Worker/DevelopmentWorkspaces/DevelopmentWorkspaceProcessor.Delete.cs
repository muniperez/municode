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
        var evidence = JsonSerializer.Deserialize<Evidence>(op.ProviderEvidenceJson ?? "{}", Json)!;
        if (evidence.Force)
        {
            await ForceDeleteStepAsync(cloud, workspace, vm, op, evidence, ct);
            return;
        }
        if (LocalOnly(workspace, vm))
        {
            await DeleteLocalStepAsync(cloud, workspace, vm, op, ct);
            return;
        }
        var labels = VolumeLabels(workspace);
        if (op.ProviderResourceId is not { } id)
        {
            // Every start stopped before its volume step could request storage; inventory must confirm none exists.
            if (!await lifecycle.NeverRequestedProviderResourceAsync(vm, volume: true, ct)
                || (await cloud.FindWorkspaceVolumesAsync(labels, ct)).Count != 0)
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
        else if (vm.ProviderServerId is null && !vm.ComputeReserved && vm.ProviderIpId is null && vm.ProviderFirewallId is null
            && evidence.ComputeFence is null && await lifecycle.NeverRequestedProviderResourceAsync(vm, volume: false, ct))
        {
            // Every start stopped before requesting a VPS. Each generation's exact-label inventory must be empty.
            var starts = await db.DevelopmentWorkspaceOperations.AsNoTracking().Where(x => x.VmId == vm.Id && x.Kind == "start")
                .Select(x => new { x.Id, x.Generation }).ToListAsync(ct);
            foreach (var start in starts)
            {
                var labels = new Dictionary<string, string>(VolumeLabels(workspace))
                {
                    ["kind"] = vm.Kind, ["vm"] = vm.Id, ["generation"] = WorkspaceBootstrap.Generation(start.Generation),
                    ["operation"] = start.Id
                };
                if ((await cloud.FindWorkspaceServersAsync(labels, ct)).Count != 0 ||
                    (await cloud.FindWorkspaceFirewallsAsync(labels, ct)).Count != 0)
                    throw DeleteBlocked("workspace_delete_compute_present",
                        "Provider inventory contains compute for a local workspace that never recorded a VPS. Nothing was deleted; contact an operator to reconcile it.");
            }
        }
        else
        {
            // A first boot that never enrolled has no frozen receipt to validate; the VPS is deleted unseen.
            var fenced = evidence.ComputeFence == DevelopmentWorkspaceService.UnenrolledBootstrapFence;
            if (fenced && !await lifecycle.IsNeverEnrolledLocalPrimaryAsync(vm, ct))
                throw DeleteBlocked("workspace_unenrolled_data_unconfirmed", "This local VPS may hold workspace data. Nothing was deleted; reconcile it or use force deletion.");
            if (vm.ProviderServerId is null || !vm.ComputeReserved || vm.AllocationOperationId is null || !fenced &&
                (vm.QuiescedGeneration != vm.Generation || vm.QuiescedOperationId is null || vm.QuiescenceReceipt is null))
                throw DeleteBlocked("workspace_delete_quiescence_missing", "Local disk deletion requires the original retained VPS and frozen stop receipt.");
            DevelopmentWorkspaceOperation? stop = null;
            JsonDocument? receipt = null;
            if (!fenced)
            {
                stop = await db.DevelopmentWorkspaceOperations.AsNoTracking()
                    .SingleAsync(x => x.Id == vm.QuiescedOperationId, ct);
                if (stop.Kind != "stop" || stop.Status != "completed" || stop.Step != "stopped" ||
                    stop.VmId != vm.Id || stop.WorkspaceId != workspace.Id || stop.Generation != vm.Generation)
                    throw DeleteBlocked("workspace_delete_quiescence_missing", "The local disk stop receipt has no completed matching stop operation.");
                receipt = JsonDocument.Parse(vm.QuiescenceReceipt!);
                ValidateReceipt(receipt.RootElement, vm, stop, workspace, false);
            }
            using var receiptScope = receipt;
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
                if (stop is not null && receipt is not null)
                {
                    var frozen = Result(await runtime.CallAsync(Target(vm), stop.Id, "status", null, ct));
                    if (frozen.GetProperty("phase").GetString() != "Frozen" ||
                        frozen.GetProperty("vmId").GetString() != vm.Id ||
                        frozen.GetProperty("generation").GetInt64() != vm.Generation ||
                        frozen.GetProperty("kind").GetString() != vm.Kind)
                        throw DeleteBlocked("workspace_delete_quiescence_missing", "The retained local guest is not frozen under the recorded stop.");
                    Result(await runtime.CallAsync(Target(vm), stop.Id, "receipt-validate",
                        new { receiptId = receipt.RootElement.GetProperty("receiptId").GetString() }, ct));
                }
                else
                    logger?.LogInformation("Workspace operation {OperationId} fences unenrolled local VM {VmId} by provider deletion: {Fence}",
                        op.Id, vm.Id, evidence.ComputeFence);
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
                if (evidence.Actions.Count > 0 && IsAbsenceInferredDelete(evidence.Actions[0].Resource))
                {
                    // Poll our own accepted deletion before re-reading ownership: DigitalOcean strips its tags at once.
                    var deletion = evidence.Actions[0];
                    if (deletion.Id != vm.ProviderServerId)
                        throw DeleteBlocked("workspace_delete_action_mismatch", "The recorded provider action does not match the recorded VPS.");
                    var status = (await PollProviderActionAsync(cloud, evidence, deletion, [(labels, true)], ct)).Status;
                    if (status is not ("success" or "error"))
                    { await SaveAsync(op, evidence, op.Step, null, ct); return; }
                    evidence.Actions.RemoveAt(0);
                    await SaveAsync(op, evidence, op.Step, null, ct, release: false);
                }
                var server = await cloud.GetWorkspaceServerAsync(vm.ProviderServerId, ct);
                if (server is not null)
                {
                    if (await AwaitOwnershipReadbackAsync(op, evidence, server, op.Step, ct)) return;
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
            if (vm.ProviderFirewallId is not null &&
                !await DeleteWorkspaceFirewallAsync(cloud, op, evidence, vm.ProviderFirewallId, labels, op.Step, ct))
                return;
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

    private async Task ForceDeleteStepAsync(IDevelopmentWorkspaceProvider cloud, DevelopmentWorkspace workspace,
        DevelopmentWorkspaceVm vm, DevelopmentWorkspaceOperation op, Evidence evidence, CancellationToken ct)
    {
        if (await db.DevelopmentWorkspaceFilesystemJobs.AnyAsync(
                x => x.WorkspaceId == workspace.Id && (x.State == "queued" || x.State == "running"), ct))
        {
            await SaveAsync(op, evidence, "force-wait-filesystem-jobs", null, ct,
                blocker: new DrainBlocker("workspace_force_delete_filesystem_jobs_pending",
                    "Waiting for existing folder jobs to stop before provider cleanup. Restore runtime access if cancellation cannot be confirmed, then retry workspaces delete --force."));
            return;
        }

        if (!evidence.ForceTargetsCaptured)
        {
            var machines = await db.DevelopmentWorkspaceVms.AsNoTracking()
                .Where(x => x.WorkspaceId == workspace.Id && x.OrganizationId == workspace.OrganizationId)
                .OrderBy(x => x.Id).ToListAsync(ct);
            evidence.ForceTargets = machines.Select(machine => new ForceDeleteTarget
            {
                VmId = machine.Id, Generation = machine.Generation, Kind = machine.Kind,
                ServerId = machine.ProviderServerId, IpId = machine.ProviderIpId,
                FirewallId = machine.ProviderFirewallId, AllocationOperationId = machine.AllocationOperationId,
                Region = machine.Region, Sku = machine.Sku, ProviderImage = machine.ProviderImage,
                IpAddress = machine.IpAddress
            }).ToList();
            var oldOperations = await db.DevelopmentWorkspaceOperations.AsNoTracking()
                .Where(x => x.WorkspaceId == workspace.Id && x.Id != op.Id
                    && (x.Status == "failed" || x.Status == "superseded") && x.ProviderEvidenceJson != null)
                .Select(x => x.ProviderEvidenceJson!).ToListAsync(ct);
            foreach (var json in oldOperations)
            {
                var previous = JsonSerializer.Deserialize<Evidence>(json, Json);
                if (previous is not null) evidence.ForcePreviousActions.AddRange(previous.Actions);
            }
            evidence.ForceTargetsCaptured = true;
            await SaveAsync(op, evidence, "force-discover", null, ct);
            return;
        }

        if (evidence.ForcePreviousActions.Count > 0)
        {
            var pending = evidence.ForcePreviousActions[0];
            if (pending.Resource == "instance-create")
            {
                var server = await cloud.GetWorkspaceServerAsync(pending.Id, ct);
                if (server is null)
                {
                    foreach (var target in evidence.ForceTargets.Where(x => x.AllocationOperationId is not null))
                    {
                        var labels = ForceComputeLabels(workspace, target);
                        if ((await cloud.FindWorkspaceServersAsync(labels, ct)).Any(x => x.Id == pending.Id))
                            throw DeleteBlocked("workspace_force_delete_action_visibility_mismatch",
                                "Provider instance lookup and exact-ownership inventory disagree. Preserve workspace reservations and retry after provider visibility is consistent.");
                    }
                    evidence.ForcePreviousActions.RemoveAt(0);
                    await SaveAsync(op, evidence, "force-discover", null, ct);
                    return;
                }

                var matchingTargets = evidence.ForceTargets.Where(target =>
                    (target.ServerId is null || target.ServerId == server.Id) &&
                    target.AllocationOperationId is not null &&
                    WorkspaceOwnership.Matches(server.Labels, ForceComputeLabels(workspace, target))).ToArray();
                if (matchingTargets.Length != 1)
                    throw DeleteBlocked("workspace_force_delete_action_ownership_unverified",
                        "A prior VM-create action points to a resource that is not uniquely owned by this workspace. Preserve it and contact an operator to reconcile ownership.");
                var matchingTarget = matchingTargets[0];
                ValidateForceServer(server, matchingTarget);
                if (server.Status is "off" or "stopped" or "deleting")
                {
                    evidence.ForcePreviousActions.RemoveAt(0);
                    await SaveAsync(op, evidence, "force-discover", null, ct);
                    return;
                }
            }
            else if (pending.Resource == "block-create")
            {
                var labels = VolumeLabels(workspace);
                var volume = await cloud.GetWorkspaceVolumeAsync(pending.Id, ct);
                var inventory = await cloud.FindWorkspaceVolumesAsync(labels, ct);
                if (volume is null)
                {
                    if (inventory.Any(x => x.Id == pending.Id))
                        throw DeleteBlocked("workspace_force_delete_volume_visibility_mismatch",
                            "Provider volume lookup and exact-ownership inventory disagree. Preserve workspace reservations and retry after provider visibility is consistent.");
                    evidence.ForcePreviousActions.RemoveAt(0);
                    await SaveAsync(op, evidence, "force-discover", null, ct);
                    return;
                }
                if (volume.Id != pending.Id || !WorkspaceOwnership.Matches(volume.Labels, labels) ||
                    volume.Region != workspace.Region ||
                    workspace.VolumeSizeGb > 0 && volume.SizeGb != workspace.VolumeSizeGb ||
                    inventory.Count != 1 || inventory[0].Id != pending.Id ||
                    workspace.ProviderVolumeId is not null && workspace.ProviderVolumeId != pending.Id)
                    throw DeleteBlocked("workspace_force_delete_volume_ownership_mismatch",
                        "A prior volume-create action points to storage that is not the unique recorded workspace volume. Preserve it and contact an operator to reconcile ownership.");
            }

            var status = (await PollProviderActionAsync(cloud, evidence, pending, evidence.ForceTargets
                .Where(target => target.AllocationOperationId is not null)
                .Select(target => ((IReadOnlyDictionary<string, string>)ForceComputeLabels(workspace, target), target.ServerId == pending.Id))
                .ToArray(), ct)).Status;
            if (status is not ("success" or "error"))
            {
                await SaveAsync(op, evidence, "force-discover", null, ct);
                return;
            }
            evidence.ForcePreviousActions.RemoveAt(0);
            await SaveAsync(op, evidence, "force-discover", null, ct);
            return;
        }

        if (evidence.ForceVmIndex < evidence.ForceTargets.Count)
        {
            var target = evidence.ForceTargets[evidence.ForceVmIndex];
            if (target.AllocationOperationId is null)
            {
                if (target.Generation > 0 || target.ServerId is not null || target.IpId is not null || target.FirewallId is not null)
                    throw DeleteBlocked("workspace_force_delete_ownership_unverified",
                        "A VM has provider history but no allocation ownership ID. No resources were removed; contact an operator to reconcile ownership.");
                evidence.ForceVmIndex++;
                evidence.ForceVmPhase = 0;
                await SaveAsync(op, evidence, "force-vm", null, ct);
                return;
            }

            var labels = ForceComputeLabels(workspace, target);
            if (evidence.ForceVmPhase == 0)
            {
                if (evidence.ForceAction is not null)
                {
                    if (evidence.ForceAction.Resource != "servers" && evidence.ForceAction.Resource != "instance-delete"
                        && evidence.ForceAction.Resource != "droplet-delete")
                        throw DeleteBlocked("workspace_force_delete_action_mismatch",
                            "The recorded provider action does not match VPS deletion. Preserve state and contact an operator.");
                    if (target.ServerId is null || (evidence.ForceAction.Resource is "instance-delete" or "droplet-delete"
                        && evidence.ForceAction.Id != target.ServerId))
                        throw DeleteBlocked("workspace_force_delete_action_mismatch",
                            "The recorded provider action does not match the recorded VPS. Preserve state and contact an operator.");
                    var status = (await PollProviderActionAsync(cloud, evidence, evidence.ForceAction, [(labels, true)], ct)).Status;
                    if (status is not ("success" or "error"))
                    {
                        await SaveAsync(op, evidence, "force-vm", null, ct);
                        return;
                    }
                    evidence.ForceAction = null;
                    if (status == "error")
                    {
                        await SaveAsync(op, evidence, "force-vm", null, ct);
                        return;
                    }
                }

                var inventory = await cloud.FindWorkspaceServersAsync(labels, ct);
                if (inventory.Count > 1)
                    throw DeleteBlocked("workspace_force_delete_server_ambiguous",
                        "Provider inventory contains multiple exact-owned VM candidates. No candidate was deleted; contact an operator to reconcile ownership.");
                var recorded = target.ServerId is null ? null : await cloud.GetWorkspaceServerAsync(target.ServerId, ct);
                if (recorded is not null && recorded.Id == target.ServerId &&
                    await AwaitOwnershipReadbackAsync(op, evidence, recorded, "force-vm", ct))
                    return;
                if (recorded is not null)
                {
                    if (recorded.Id != target.ServerId || !WorkspaceOwnership.Matches(recorded.Labels, labels))
                        throw DeleteBlocked("workspace_force_delete_ownership_mismatch",
                            "The recorded VPS ownership could not be verified. No further provider resources were deleted; contact an operator to reconcile ownership.");
                    ValidateForceServer(recorded, target);
                    if (inventory.Count != 1 || inventory[0].Id != recorded.Id)
                        throw DeleteBlocked("workspace_force_delete_inventory_mismatch",
                            "The recorded VPS and exact-label provider inventory disagree. Preserve state and retry after reconciling provider visibility.");
                }
                var server = recorded ?? inventory.SingleOrDefault();
                if (server is not null)
                {
                    if (!WorkspaceOwnership.Matches(server.Labels, labels))
                        throw DeleteBlocked("workspace_force_delete_ownership_mismatch",
                            "A discovered VPS does not have the complete recorded workspace ownership labels.");
                    ValidateForceServer(server, target);
                    if (target.ServerId is not null && server.Id != target.ServerId)
                        throw DeleteBlocked("workspace_force_delete_identity_mismatch",
                            "Provider inventory found a different VPS than the recorded ID. No resources were deleted.");
                    target.ServerId ??= server.Id;
                    target.IpId ??= server.PrimaryIpId;
                    if (target.IpId is not null && !target.IpOwnershipSecured)
                    {
                        await lifecycle.RenewOperationLeaseAsync(op.Id, op.LeaseToken!, ct);
                        await cloud.SecureWorkspacePrimaryIpAsync(server, labels, ct);
                        target.IpOwnershipSecured = true;
                        await SaveAsync(op, evidence, "force-vm", null, ct);
                        return;
                    }
                    if (server.Status != "deleting")
                    {
                        await lifecycle.RenewOperationLeaseAsync(op.Id, op.LeaseToken!, ct);
                        evidence.ForceAction = await cloud.DeleteWorkspaceServerAsync(server.Id, labels, ct);
                        await SaveAsync(op, evidence, "force-vm", null, ct);
                        return;
                    }
                    await SaveAsync(op, evidence, "force-vm", null, ct);
                    return;
                }
                evidence.ForceVmPhase = 1;
                await SaveAsync(op, evidence, "force-vm", null, ct);
                return;
            }

            if (evidence.ForceVmPhase == 1)
            {
                if (target.ServerId is not null &&
                    (await cloud.GetWorkspaceServerAsync(target.ServerId, ct) is not null ||
                     (await cloud.FindWorkspaceServersAsync(labels, ct)).Count != 0))
                    throw DeleteBlocked("workspace_force_delete_server_present",
                        "The workspace VPS is not yet confirmed absent. Its network and storage will remain reserved until it is removed.");
                if (target.IpId is not null)
                {
                    await lifecycle.RenewOperationLeaseAsync(op.Id, op.LeaseToken!, ct);
                    await cloud.DeleteWorkspacePrimaryIpAsync(target.IpId, labels, ct);
                }
                evidence.ForceVmPhase = 2;
                await SaveAsync(op, evidence, "force-vm", null, ct);
                return;
            }

            if (evidence.ForceVmPhase == 2)
            {
                var firewalls = await cloud.FindWorkspaceFirewallsAsync(labels, ct);
                if (firewalls.Count > 1 || target.FirewallId is not null &&
                    firewalls.Any(firewall => firewall.Id != target.FirewallId))
                    throw DeleteBlocked("workspace_force_delete_firewall_ambiguous",
                        "Provider firewall inventory does not match the recorded workspace identity. No firewall was deleted.");
                var firewall = firewalls.SingleOrDefault();
                if (firewall is not null)
                {
                    var mismatch = DeleteBlocked("workspace_force_delete_firewall_mismatch",
                        "The candidate firewall is not verified as unattached and workspace-owned; it was preserved.");
                    if (!WorkspaceOwnership.Matches(firewall.Labels, labels)) throw mismatch;
                    if (firewall.AttachedServers != 0)
                    {
                        if (await AwaitFirewallDetachAsync(cloud, op, evidence, firewall.Id, firewall.AttachedServerIds, "force-vm", ct))
                            return;
                        throw mismatch;
                    }
                    await lifecycle.RenewOperationLeaseAsync(op.Id, op.LeaseToken!, ct);
                    if (!await DeleteWorkspaceFirewallAsync(cloud, op, evidence, firewall.Id, labels, "force-vm", ct)) return;
                    if ((await cloud.FindWorkspaceFirewallsAsync(labels, ct)).Count != 0)
                        throw DeleteBlocked("workspace_force_delete_firewall_unconfirmed",
                            "Firewall deletion was requested but provider absence is not confirmed. Retry force deletion.");
                }
                else if (target.FirewallId is not null)
                {
                    if (!await DeleteWorkspaceFirewallAsync(cloud, op, evidence, target.FirewallId, labels, "force-vm", ct)) return;
                    if ((await cloud.FindWorkspaceFirewallsAsync(labels, ct)).Count != 0)
                        throw DeleteBlocked("workspace_force_delete_firewall_unconfirmed",
                            "The recorded firewall is not yet confirmed absent. Retry force deletion.");
                }
                evidence.ForceVmIndex++;
                evidence.ForceVmPhase = 0;
                await SaveAsync(op, evidence, "force-vm", null, ct);
                return;
            }

            throw DeleteBlocked("workspace_force_delete_stage_unknown",
                "The durable VM cleanup stage is unknown. Provider state was preserved; contact an operator.");
        }

        if (!evidence.ForceVolumeDone)
        {
            if (workspace.StorageLayout == 3 && op.ProviderResourceId is null && workspace.ProviderVolumeId is null)
            {
                evidence.ForceVolumeDone = true;
                await SaveAsync(op, evidence, "force-complete", null, ct);
                return;
            }
            var labels = VolumeLabels(workspace);
            var inventory = await cloud.FindWorkspaceVolumesAsync(labels, ct);
            if (inventory.Count > 1)
                throw DeleteBlocked("workspace_force_delete_volume_ambiguous",
                    "Provider inventory contains multiple workspace-owned retained volumes. No volume was deleted; contact an operator.");
            var recordedId = evidence.ForceVolumeId ?? op.ProviderResourceId;
            var volume = recordedId is null ? inventory.SingleOrDefault()
                : await cloud.GetWorkspaceVolumeAsync(recordedId, ct);
            if (volume is not null)
            {
                if (volume.Id != recordedId && recordedId is not null ||
                    !WorkspaceOwnership.Matches(volume.Labels, labels) || volume.Region != workspace.Region ||
                    workspace.VolumeSizeGb > 0 && volume.SizeGb != workspace.VolumeSizeGb ||
                    inventory.Any(candidate => candidate.Id != volume.Id))
                    throw DeleteBlocked("workspace_force_delete_volume_mismatch",
                        "The retained volume does not match the recorded workspace ID, ownership, region or size. It was preserved.");
                if (volume.ServerId is not null)
                    throw DeleteBlocked("workspace_force_delete_volume_attached",
                        "The retained volume is still attached to a provider server. Preserve it and retry after provider detachment is confirmed.");
                if (op.Step != "force-volume")
                {
                    evidence.ForceVolumeId = volume.Id;
                    await SaveAsync(op, evidence, "force-volume", null, ct);
                    return;
                }
                await lifecycle.RenewOperationLeaseAsync(op.Id, op.LeaseToken!, ct);
                await cloud.DeleteWorkspaceVolumeAsync(volume.Id, labels, ct);
                if (await cloud.GetWorkspaceVolumeAsync(volume.Id, ct) is not null ||
                    (await cloud.FindWorkspaceVolumesAsync(labels, ct)).Count != 0)
                    throw DeleteBlocked("workspace_force_delete_volume_unconfirmed",
                        "Volume deletion was requested but provider absence is not confirmed. Retry force deletion.");
            }
            else if (inventory.Count != 0)
                throw DeleteBlocked("workspace_force_delete_volume_mismatch",
                    "Workspace volume inventory contains an unverified candidate. It was preserved.");
            evidence.ForceVolumeDone = true;
            await SaveAsync(op, evidence, "force-complete", null, ct);
            return;
        }

        await lifecycle.RenewOperationLeaseAsync(op.Id, op.LeaseToken!, ct);
        await DeleteWorkspaceCredentialsAsync(workspace, ct);
        await lifecycle.CompleteDeletionAsync(op.Id, op.LeaseToken!, ct);
        await DeleteResourceHistoryAsync(workspace.Id, null, ct);
    }

    private static Dictionary<string, string> ForceComputeLabels(DevelopmentWorkspace workspace, ForceDeleteTarget target) =>
        new(VolumeLabels(workspace))
        {
            ["kind"] = target.Kind, ["vm"] = target.VmId,
            ["generation"] = WorkspaceBootstrap.Generation(target.Generation),
            ["operation"] = target.AllocationOperationId!
        };

    private static void ValidateForceServer(WorkspaceCloudServer server, ForceDeleteTarget target)
    {
        if (server.Region != target.Region || server.Sku != target.Sku ||
            server.ImageId != target.ProviderImage ||
            target.IpId is not null && server.PrimaryIpId != target.IpId ||
            target.IpAddress is not null && server.Ipv4 != target.IpAddress)
            throw DeleteBlocked("workspace_force_delete_identity_mismatch",
                "The VPS placement or network identity differs from the recorded workspace. No resources were deleted.");
    }

    private void RecordDeleteFailure(DevelopmentWorkspaceOperation op, DevelopmentWorkspaceVm vm, Exception error, bool force)
    {
        var blocked = error as DevelopmentWorkspaceException;
        op.ErrorCode = vm.ErrorCode = blocked?.Code ??
            (force ? "workspace_force_delete_reconciliation_required" : "workspace_delete_reconciliation_required");
        op.ErrorMessage = vm.ErrorMessage = blocked?.Message ?? (force
                ? "Force deletion could not be confirmed. Provider resources and workspace reservations remain locked; check the provider account and retry workspaces delete --force."
                : "Deletion could not be confirmed. Check provider and secret-store access, then retry permanent deletion. The workspace remains locked.");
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
