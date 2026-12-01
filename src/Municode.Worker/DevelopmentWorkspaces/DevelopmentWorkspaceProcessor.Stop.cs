using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Renci.SshNet.Common;
using Municode.Common.Models;
using Municode.Common.Providers;
using Municode.Common.Services;

namespace Municode.Worker.DevelopmentWorkspaces;

public sealed partial class DevelopmentWorkspaceProcessor
{
    private async Task StopStepAsync(IDevelopmentWorkspaceProvider cloud, DevelopmentWorkspace workspace,
        DevelopmentWorkspaceVm vm, DevelopmentWorkspaceOperation op, Evidence evidence, CancellationToken ct)
    {
        try
        {
            await StopStepCoreAsync(cloud, workspace, vm, op, evidence, ct);
        }
        catch (SshOperationTimeoutException) when (op.Step == "quiesce" && vm.Kind == "primary" &&
            workspace.StorageLayout == 2 && !ct.IsCancellationRequested)
        {
            // The final checkout checkpoint can outlast one management command. The runtime keeps
            // working after the caller leaves and replays its outcome, so retry the same step.
            await SaveAsync(op, evidence, op.Step, null, ct, blocker: new DrainBlocker(
                "workspace_checkpoint_in_progress", "Saving the final checkout checkpoint; the VM keeps running until it completes."));
        }
    }

    private async Task StopStepCoreAsync(IDevelopmentWorkspaceProvider cloud, DevelopmentWorkspace workspace,
        DevelopmentWorkspaceVm vm, DevelopmentWorkspaceOperation op, Evidence evidence, CancellationToken ct)
    {
        if (LocalOnly(workspace, vm) && op.Step is "detach" or "detached" or "delete-intent" or
            "commit-delete" or "delete" or "delete-confirm" or "cleanup")
            throw new InvalidOperationException("A local-only stop cannot destroy its retained VPS disk.");
        switch (op.Step)
        {
            case "pending":
            case "wait-for-tasks":
            case "wait-for-save":
                var interrupted = vm.EnrolledAt is null && vm.AllocationOperationId is not null
                    ? await db.DevelopmentWorkspaceOperations.AsNoTracking().SingleOrDefaultAsync(x =>
                        x.Id == vm.AllocationOperationId && x.VmId == vm.Id && x.Generation == vm.Generation &&
                        x.Kind == "start" && (x.Status == "superseded" || x.Status == "failed"), ct)
                    : null;
                var unenrolled = interrupted is not null &&
                    DevelopmentWorkspaceService.PreEnrollmentStartSteps.Contains(interrupted.Step);
                // An allocation that failed before recording its server first records the discovered server below.
                if (unenrolled && vm.ProviderServerId is not null &&
                    (LocalOnly(workspace, vm) || vm.Kind != DevelopmentWorkspaceVmKinds.Primary))
                {
                    // Even a Ready guest does not prove a timed-out bootstrap cannot later restart services.
                    // A local-only stop must keep the VPS disk that holds the workspace data, and an ephemeral
                    // stop without a Git-save receipt would break its saved-source recovery chain.
                    if (LocalOnly(workspace, vm) && await lifecycle.IsNeverEnrolledLocalPrimaryAsync(vm, ct))
                        await BlockStopAsync(op, evidence, "workspace_unenrolled_delete_required",
                            "Startup did not enroll this workspace's first VPS, so its local disk holds no workspace data. Stop keeps that disk; delete the workspace to remove the VPS and release its quota.", ct);
                    else
                        await BlockStopAsync(op, evidence, "workspace_unenrolled_data_unconfirmed",
                            "Startup did not enroll this VM. Its data and provider resources remain reserved; reconcile them before destructive cleanup.", ct);
                    break;
                }
                if (vm.Phase == "blocked")
                    await SaveAsync(op, evidence, op.Step, (_, fresh, _) =>
                        fresh.Phase = op.Step == "wait-for-save" ? "awaiting_git_save" : "draining", ct, release: false);
                if (vm.ProviderServerId is null)
                {
                    var found = await cloud.FindWorkspaceServersAsync(ComputeLabels(workspace, vm), ct);
                    var startEvidence = interrupted is null ? null
                        : JsonSerializer.Deserialize<Evidence>(interrupted.ProviderEvidenceJson ?? "{}", Json)!;
                    var serverRequested = startEvidence is not null && MayHaveRequestedServer(interrupted!, startEvidence);
                    if (found.Count > 0) evidence.DeleteAbsence = null;
                    if (found.Count == 0 && startEvidence is not null && vm.Kind == DevelopmentWorkspaceVmKinds.Primary &&
                        (!serverRequested || interrupted!.Step == "allocate"))
                    {
                        // A create request that may still be in flight must stay absent for the bounded settle.
                        var settle = serverRequested || startEvidence.FirewallAttempted && vm.ProviderFirewallId is null;
                        if (!settle || await AllocationAbsenceSettledAsync(op, evidence, interrupted!.Id, ct))
                            await ReleaseUnallocatedComputeAsync(cloud, workspace, vm, op, evidence, startEvidence, ct);
                        break;
                    }
                    if (found.Count == 0 && startEvidence is not null && !serverRequested)
                    {
                        await BlockStopAsync(op, evidence, "workspace_unallocated_saved_source_unconfirmed",
                            "Startup stopped before this VM was created, so this generation has no Git-save receipt. Nothing was deleted; the reservation remains for operator reconciliation.", ct);
                        break;
                    }
                    if (found.Count != 1 || interrupted is not null && !(unenrolled && serverRequested))
                    {
                        if (unenrolled)
                            await BlockStopAsync(op, evidence, "workspace_unenrolled_allocation_unconfirmed",
                                "The first start of this VM failed before enrollment and its provider server could not be identified. Nothing was deleted; resources remain reserved for operator reconciliation.", ct);
                        else
                            await BlockStopAsync(op, evidence, "workspace_allocation_unconfirmed",
                                "This VM's provider server could not be matched to its recorded allocation. Nothing was deleted; resources remain reserved for operator reconciliation.", ct);
                        break;
                    }
                    var discovered = found[0];
                    await SaveAsync(op, evidence, op.Step, (_, fresh, _) =>
                    { fresh.ProviderServerId = discovered.Id; fresh.ProviderIpId = discovered.PrimaryIpId; fresh.IpAddress = discovered.Ipv4; }, ct);
                    break;
                }
                if (unenrolled)
                {
                    await FenceUnenrolledComputeAsync(cloud, workspace, vm, op, evidence, ct);
                    break;
                }
                var publishRoute = !await db.DevelopmentWorkspaceGatewayRoutes.AnyAsync(x =>
                    x.VmId == vm.Id && x.Generation == vm.Generation && x.Service == "t3" &&
                    x.RevokedAt != null, ct);
                await RefreshRuntimeAsync(workspace, vm, op.Id, ct, publishRoute: publishRoute);
                vm = await db.DevelopmentWorkspaceVms.AsNoTracking().SingleAsync(x => x.Id == vm.Id, ct);
                if (await GetDrainBlockerAsync(vm, op.Id, ct) is { } blocker)
                {
                    await SaveDrainHoldAsync(op, evidence, blocker, publishRoute, ct);
                    break;
                }
                var discard = vm.DiscardGeneration == vm.Generation && vm.DiscardOperationId == op.Id &&
                    vm.DiscardRequestedAt is not null && vm.DiscardRequestedBy is not null;
                if (vm.Kind == "ephemeral" && !discard)
                {
                    try { await RefreshRepositoryCredentialAsync(vm, ct, force: true); }
                    catch (DevelopmentWorkspaceException error) when (error.Code == "workspace_git_access_denied")
                    {
                        await AwaitGitAsync(op, evidence, ct); break;
                    }
                    var candidate = await CallStopRuntimeAsync(vm, op, evidence, "git-check", null, ct);
                    if (!candidate.TryGetProperty("ok", out var check) || check.ValueKind != JsonValueKind.True)
                    {
                        await AwaitGitAsync(op, evidence, ct); break;
                    }
                }
                evidence.GatewayRevokedAt = Now;
                await SaveAsync(op, evidence, "gateway-drain", (_, fresh, _) =>
                {
                    fresh.GatewayReady = false; fresh.Phase = "draining"; fresh.LastHeartbeatAt = Now;
                    foreach (var route in db.DevelopmentWorkspaceGatewayRoutes.Where(x => x.VmId == fresh.Id && x.Generation == fresh.Generation))
                        route.RevokedAt ??= Now;
                    foreach (var session in db.DevelopmentWorkspaceGatewaySessions.Where(x => x.VmId == fresh.Id && x.Generation == fresh.Generation))
                        session.RevokedAt ??= Now;
                }, ct, blocker: CommittedT3Hold(evidence)); break;
            case "gateway-drain":
                if (evidence.GatewayRevokedAt is null) throw new InvalidOperationException("Gateway admission fence has no durable receipt.");
                var next = Now - evidence.GatewayRevokedAt.Value < options.Value.GatewayDrain(gateway.Value)
                    ? op.Step : "quiesce";
                await SaveAsync(op, evidence, next, null, ct, blocker: CommittedT3Hold(evidence)); break;
            case "quiesce":
                var status = Result(await CallStopRuntimeAsync(vm, op, evidence, "status", null, ct));
                if (status.GetProperty("phase").GetString() == "Ready")
                {
                    await RefreshRuntimeAsync(workspace, vm, op.Id, ct, publishRoute: false);
                    vm = await db.DevelopmentWorkspaceVms.AsNoTracking().SingleAsync(x => x.Id == vm.Id, ct);
                    if (await GetDrainBlockerAsync(vm, op.Id, ct) is { } finalBlocker)
                    {
                        await ReopenAfterFailedFreezeAsync(workspace, vm, op, evidence, false, ct, finalBlocker);
                        break;
                    }
                    var port = await tunnels.EnsureAsync(Target(vm), ct);
                    using var client = T3Client(port, await SecretAsync(vm.RuntimeCredentialRef!, ct));
                    var snapshot = await GetJsonAsync(client, "/api/orchestration/shell", ct);
                    if (T3Hold(snapshot) is { } t3Blocker)
                    {
                        await ReopenAfterFailedFreezeAsync(workspace, vm, op, evidence, false, ct, t3Blocker);
                        break;
                    }
                    evidence.T3SnapshotSequence = snapshot.GetProperty("snapshotSequence").GetInt64();
                    await SaveAsync(op, evidence, op.Step, null, ct, release: false, blocker: CommittedT3Hold(evidence));
                }
                var authorizedDiscard = vm.DiscardGeneration == vm.Generation && vm.DiscardOperationId == op.Id &&
                    vm.DiscardRequestedBy is not null && vm.DiscardRequestedAt is not null;
                var action = vm.Kind == "primary" ? "quiesce" : authorizedDiscard ? "discard" : "git-save";
                if (action == "git-save")
                {
                    try { await RefreshRepositoryCredentialAsync(vm, ct, force: true); }
                    catch (DevelopmentWorkspaceException error) when (error.Code == "workspace_git_access_denied")
                    {
                        await ReopenAfterFailedFreezeAsync(workspace, vm, op, evidence, true, ct); break;
                    }
                }
                var reply = await CallStopRuntimeAsync(vm, op, evidence, action, new
                {
                    gatewayAdmissionsFenced = true, unobservableToolsAbsent = true,
                    t3SnapshotSequence = evidence.T3SnapshotSequence,
                    authorizedDiscard, acknowledgeLostIgnoredAndRootData = authorizedDiscard
                }, ct);
                if (!reply.TryGetProperty("ok", out var success) || success.ValueKind != JsonValueKind.True)
                {
                    var awaitingGit = reply.TryGetProperty("state", out var state) && state.GetString() == "AwaitingGitSave";
                    var refusal = CommittedT3Hold(evidence) ?? (evidence.LastRuntimeRejection is { } rejection
                        ? new DrainBlocker("workspace_drain_quiescence_refused", rejection.Summary)
                        : null);
                    await ReopenAfterFailedFreezeAsync(workspace, vm, op, evidence, awaitingGit, ct, refusal);
                    break;
                }
                var receipt = Result(reply);
                ValidateReceipt(receipt, vm, op, workspace, authorizedDiscard);
                evidence.ReceiptId = receipt.GetProperty("receiptId").GetString();
                await SaveAsync(op, evidence, LocalOnly(workspace, vm) ? "stopped" : vm.Kind == "primary" ? "detach" : "delete-intent", (operation, fresh, owner) =>
                {
                    fresh.QuiescedAt = Now; fresh.QuiescedGeneration = fresh.Generation;
                    fresh.QuiescedOperationId = op.Id; fresh.QuiescenceReceipt = receipt.GetRawText();
                    fresh.LastHeartbeatAt = Now; fresh.GatewayReady = false;
                    if (LocalOnly(owner, fresh))
                    {
                        fresh.Phase = "stopped"; fresh.DesiredState = "stopped"; fresh.ComputeReserved = true;
                        operation.Status = "completed";
                        operation.LeaseToken = null; operation.LeaseOwner = null; operation.LeaseExpiresAt = null;
                    }
                    // ValidateReceipt proved this generation's final checkpoint holds the stopped tree.
                    if (fresh.Kind == "primary" && owner.StorageLayout == 2)
                    {
                        owner.LastCheckpointAt = Now; owner.CheckpointStatus = "Fresh";
                    }
                    if (fresh.Kind == "ephemeral" && receipt.GetProperty("type").GetString() == "GitSaved")
                    {
                        var repository = receipt.GetProperty("repositories").EnumerateArray().Single(x =>
                            x.GetProperty("path").GetString() == "/workspace/repos/project");
                        fresh.GitSaveReceipt = receipt.GetRawText(); fresh.GitSavedGeneration = fresh.Generation;
                        fresh.GitSavedOperationId = op.Id; fresh.GitSavedAt = Now; fresh.GitStatus = "saved";
                        fresh.FinalHead = repository.GetProperty("headSha").GetString();
                        fresh.VerifiedRemoteCommit = fresh.FinalHead;
                        fresh.VerifiedRemoteRef = repository.GetProperty("remoteRef").GetString();
                    }
                }, ct); break;
            case "detach":
                Result(await CallStopRuntimeAsync(vm, op, evidence, "receipt-validate", new { receiptId = evidence.ReceiptId }, ct));
                var detached = await cloud.DetachWorkspaceVolumeAsync(workspace.ProviderVolumeId!, vm.ProviderServerId!, VolumeLabels(workspace), ct);
                if (detached is not null) evidence.Actions.Add(detached);
                await SaveAsync(op, evidence, "detached", (_, fresh, _) =>
                { fresh.LastHeartbeatAt = Now; fresh.Phase = "detaching"; }, ct); break;
            case "detached":
                if (!await WaitActionsAsync(cloud, evidence, ct)) { await SaveAsync(op, evidence, op.Step, null, ct); break; }
                var retained = await cloud.GetWorkspaceVolumeAsync(workspace.ProviderVolumeId!, ct)
                    ?? throw new InvalidOperationException("The retained volume disappeared.");
                WorkspaceOwnership.Require(retained.Labels, VolumeLabels(workspace));
                if (retained.ServerId is not null) throw new InvalidOperationException("The primary writer has not been detached.");
                await SaveAsync(op, evidence, "delete-intent", (_, _, fresh) =>
                { fresh.VolumeAttachedVmId = null; fresh.VolumeStatus = "retained"; }, ct); break;
            case "delete-intent":
                if (vm.Kind == "ephemeral" && vm.GitSavedOperationId == op.Id)
                    await RefreshRepositoryCredentialAsync(vm, ct, force: true);
                Result(await CallStopRuntimeAsync(vm, op, evidence, "receipt-validate", new { receiptId = evidence.ReceiptId }, ct));
                await RevokeRepositoryCredentialAsync(vm, ct);
                evidence.RepositoryCredentialRevoked = true;
                await SaveAsync(op, evidence, "commit-delete", null, ct);
                break;
            case "commit-delete":
                if (!evidence.RepositoryCredentialRevoked)
                    throw new InvalidOperationException("Repository credential retirement has no durable confirmation.");
                await SaveAsync(op, evidence, op.Step, (_, fresh, _) => fresh.LastHeartbeatAt = Now, ct, release: false);
                db.ChangeTracker.Clear();
                var guardedVm = await db.DevelopmentWorkspaceVms.AsNoTracking().SingleAsync(x => x.Id == vm.Id, ct);
                var guardedOp = await db.DevelopmentWorkspaceOperations.AsNoTracking().SingleAsync(x => x.Id == op.Id, ct);
                if (!(evidence.ComputeFence == UnenrolledBootstrapFence
                        ? await lifecycle.CanFenceUnenrolledComputeAsync(guardedVm, guardedOp, ct)
                        : await lifecycle.CanDeleteComputeAsync(guardedVm, guardedOp, ct)))
                    throw new InvalidOperationException("The generation-bound deletion gate refused compute destruction.");
                evidence.DeleteCommitted = true;
                await SaveAsync(op, evidence, "delete", (_, fresh, _) => fresh.Phase = "deleting", ct);
                break;
            case "delete":
                var fenced = evidence.ComputeFence == UnenrolledBootstrapFence && vm.EnrolledAt is null &&
                    vm.Kind == DevelopmentWorkspaceVmKinds.Primary && !LocalOnly(workspace, vm);
                if (!evidence.DeleteCommitted || !evidence.RepositoryCredentialRevoked || (!fenced &&
                    (vm.QuiescedOperationId != op.Id || vm.QuiescedGeneration != vm.Generation ||
                    string.IsNullOrEmpty(vm.QuiescenceReceipt))))
                    throw new InvalidOperationException("There is no durable deletion intent and quiescence proof for this generation.");
                if (!fenced && vm.Kind == "primary" && workspace.StorageLayout == 2)
                {
                    using var quiesced = JsonDocument.Parse(vm.QuiescenceReceipt!);
                    if (!HasFinalCheckpoint(quiesced.RootElement, vm, op, workspace))
                        throw new InvalidOperationException("The primary has no final checkout checkpoint on its retained volume.");
                }
                var server = await cloud.GetWorkspaceServerAsync(vm.ProviderServerId!, ct);
                if (server is not null)
                {
                    if (await AwaitOwnershipReadbackAsync(op, evidence, server, op.Step, ct)) break;
                    WorkspaceOwnership.Require(server.Labels, ComputeLabels(workspace, vm));
                    if (server.Status != "deleting")
                    {
                        var deletion = await cloud.DeleteWorkspaceServerAsync(server.Id, ComputeLabels(workspace, vm), ct);
                        if (deletion is not null) evidence.Actions.Add(deletion);
                    }
                    await SaveAsync(op, evidence, "delete-confirm", null, ct); break;
                }
                await SaveAsync(op, evidence, "cleanup", null, ct); break;
            case "delete-confirm":
                if (!await WaitActionsAsync(cloud, evidence, ct, ComputeLabels(workspace, vm))) { await SaveAsync(op, evidence, op.Step, null, ct); break; }
                await SaveAsync(op, evidence, "delete", null, ct); break;
            case "cleanup":
                if (await cloud.GetWorkspaceServerAsync(vm.ProviderServerId!, ct) is not null)
                    throw new InvalidOperationException("Compute absence is not confirmed.");
                if (vm.Kind == "primary")
                {
                    var preserved = await cloud.GetWorkspaceVolumeAsync(workspace.ProviderVolumeId!, ct)
                        ?? throw new InvalidOperationException("Retained volume absence must never be treated as a successful stop.");
                    WorkspaceOwnership.Require(preserved.Labels, VolumeLabels(workspace));
                    if (evidence.ComputeFence == UnenrolledBootstrapFence && preserved.ServerId is not null &&
                        preserved.ServerId == vm.ProviderServerId)
                    {
                        // The provider releases the attachment of a deleted server asynchronously.
                        await SaveAsync(op, evidence, op.Step, null, ct);
                        break;
                    }
                    if (preserved.ServerId is not null) throw new InvalidOperationException("The retained volume still has an attached writer.");
                }
                if (vm.ProviderIpId is not null) await cloud.DeleteWorkspacePrimaryIpAsync(vm.ProviderIpId, ComputeLabels(workspace, vm), ct);
                if (vm.ProviderFirewallId is not null && !await DeleteWorkspaceFirewallAsync(
                        cloud, op, evidence, vm.ProviderFirewallId, ComputeLabels(workspace, vm), op.Step, ct))
                    break;
                await tunnels.RemoveAsync(vm.Id, vm.Generation, ct);
                RepositoryRenewals.TryRemove((vm.Id, vm.Generation), out _);
                RepositoryCredentialLocks.TryRemove((vm.Id, vm.Generation), out _);
                await SaveAsync(op, evidence, "stopped", (fresh, machine, parent) =>
                {
                    machine.Phase = "stopped"; machine.ComputeReserved = false; machine.GatewayReady = false;
                    machine.ProviderServerId = null; machine.ProviderIpId = null; machine.ProviderFirewallId = null;
                    machine.ProviderActionId = null; machine.IpAddress = null;
                    machine.RuntimeCredentialRef = null; machine.RuntimeTokenExpiresAt = null;
                    if (machine.Kind == "primary") { parent.VolumeAttachedVmId = null; parent.VolumeStatus = "retained"; }
                    fresh.Status = "completed"; fresh.LeaseToken = null; fresh.LeaseOwner = null; fresh.LeaseExpiresAt = null;
                }, ct);
                if (vm.Kind == DevelopmentWorkspaceVmKinds.Ephemeral && vm.DiscardGeneration == vm.Generation && vm.DiscardOperationId == op.Id)
                    await DeleteResourceHistoryAsync(vm.WorkspaceId, vm.Id, ct);
                break;
            default: throw new InvalidOperationException("Unknown workspace stop stage.");
        }
    }

    private const string UnenrolledBootstrapFence = DevelopmentWorkspaceService.UnenrolledBootstrapFence;

    // Never-enrolled, non-local primary generation: the guest may still be running a stale bootstrap, so no runtime
    // call can prove quiescence. Deleting the exact-owned server is the fence; its retained volume is never
    // live-detached and is released by the provider when the server is gone.
    private async Task FenceUnenrolledComputeAsync(IDevelopmentWorkspaceProvider cloud, DevelopmentWorkspace workspace,
        DevelopmentWorkspaceVm vm, DevelopmentWorkspaceOperation op, Evidence evidence, CancellationToken ct)
    {
        static bool Owns(IReadOnlyDictionary<string, string> actual, IReadOnlyDictionary<string, string> expected) =>
            expected.All(pair => actual.TryGetValue(pair.Key, out var value) && value == pair.Value);
        // The start's volume step records the volume before any server exists, so this is a reconciliation gap.
        if (workspace.ProviderVolumeId is null)
        {
            await BlockStopAsync(op, evidence, "workspace_unenrolled_volume_unrecorded",
                "Startup did not enroll this VM and the workspace has no recorded retained volume. Nothing was deleted; resources remain reserved for operator reconciliation.", ct);
            return;
        }
        var server = await cloud.GetWorkspaceServerAsync(vm.ProviderServerId!, ct);
        var owned = server is null || (server.Id == vm.ProviderServerId && Owns(server.Labels, ComputeLabels(workspace, vm)));
        if (owned)
        {
            var volume = workspace.ProviderVolumeId is { } volumeId ? await cloud.GetWorkspaceVolumeAsync(volumeId, ct) : null;
            owned = volume is not null && Owns(volume.Labels, VolumeLabels(workspace)) &&
                (volume.ServerId is null || volume.ServerId == vm.ProviderServerId);
        }
        if (!owned)
        {
            await BlockStopAsync(op, evidence, "workspace_unenrolled_ownership_unconfirmed",
                "Startup did not enroll this VM and its provider resources do not match the recorded ownership. Nothing was deleted; resources remain reserved for operator reconciliation.", ct);
            return;
        }
        if (await lifecycle.HasUnresolvedTasksAsync(vm, ct))
        {
            await SaveDrainHoldAsync(op, evidence, new("workspace_drain_task_leases",
                "The control plane still has unresolved workspace tasks. Wait for them to finish or stop them cleanly."), false, ct);
            return;
        }
        await RevokeRepositoryCredentialAsync(vm, ct);
        evidence.RepositoryCredentialRevoked = true;
        evidence.ComputeFence = UnenrolledBootstrapFence;
        evidence.GatewayRevokedAt = Now;
        logger?.LogInformation("Workspace operation {OperationId} fences unenrolled VM {VmId} by provider deletion: {Fence}",
            op.Id, vm.Id, UnenrolledBootstrapFence);
        await SaveAsync(op, evidence, "commit-delete", (_, fresh, _) =>
        {
            fresh.GatewayReady = false; fresh.Phase = "draining"; fresh.LastHeartbeatAt = Now;
            foreach (var route in db.DevelopmentWorkspaceGatewayRoutes.Where(x => x.VmId == fresh.Id && x.Generation == fresh.Generation))
                route.RevokedAt ??= Now;
            foreach (var session in db.DevelopmentWorkspaceGatewaySessions.Where(x => x.VmId == fresh.Id && x.Generation == fresh.Generation))
                session.RevokedAt ??= Now;
        }, ct);
    }

    // The allocate step durably records AllocationAttempted before it sends the create-server request, and a superseded
    // or failed start can no longer save, so only a later step or that receipt means a server may have been requested.
    private static bool MayHaveRequestedServer(DevelopmentWorkspaceOperation start, Evidence startEvidence) =>
        !DevelopmentWorkspaceService.PreAllocationStartSteps.Contains(start.Step) &&
        (start.Step != "allocate" || startEvidence.AllocationAttempted);

    private const string AllocationAbsence = "allocation-absence";

    // Requires the configured number of spaced exact-label inventories without a server before an interrupted
    // allocation that may have sent its create request is treated as never allocated.
    private async Task<bool> AllocationAbsenceSettledAsync(DevelopmentWorkspaceOperation op, Evidence evidence,
        string allocationId, CancellationToken ct)
    {
        var settings = options.Value;
        var observed = evidence.DeleteAbsence;
        if (observed is null || observed.Resource != AllocationAbsence || observed.Id != allocationId)
            observed = evidence.DeleteAbsence = new() { Resource = AllocationAbsence, Id = allocationId };
        if (observed.Count == 0 || Now - observed.LastObservedAt >= TimeSpan.FromSeconds(settings.DeleteAbsenceIntervalSeconds))
        {
            observed.Count++;
            observed.LastObservedAt = Now;
        }
        if (observed.Count >= settings.DeleteAbsenceObservations)
        {
            evidence.DeleteAbsence = null;
            return true;
        }
        await SaveAsync(op, evidence, op.Step, null, ct, blocker: new DrainBlocker("workspace_allocation_settling",
            "Confirming that the interrupted start created no provider server. Nothing was deleted."));
        return false;
    }

    // The interrupted start never created a server. Only a firewall it created needs guarded cleanup; a retained
    // volume belongs to the workspace and stays on the normal retained-volume path.
    private async Task ReleaseUnallocatedComputeAsync(IDevelopmentWorkspaceProvider cloud, DevelopmentWorkspace workspace,
        DevelopmentWorkspaceVm vm, DevelopmentWorkspaceOperation op, Evidence evidence, Evidence startEvidence, CancellationToken ct)
    {
        var labels = ComputeLabels(workspace, vm);
        var firewallId = vm.ProviderFirewallId;
        if (firewallId is null && startEvidence.FirewallAttempted)
        {
            var firewalls = await cloud.FindWorkspaceFirewallsAsync(labels, ct);
            if (firewalls.Count > 1)
            {
                await BlockStopAsync(op, evidence, "workspace_unallocated_firewall_unconfirmed",
                    "The interrupted start left more than one candidate provider firewall. Nothing was deleted; the reservation remains for operator reconciliation.", ct);
                return;
            }
            firewallId = firewalls.SingleOrDefault()?.Id;
        }
        if (vm.ProviderIpId is not null || vm.GatewayReady || await lifecycle.HasUnresolvedTasksAsync(vm, ct))
        {
            await BlockStopAsync(op, evidence, "workspace_allocation_unconfirmed",
                "This VM's provider server could not be matched to its recorded allocation. Nothing was deleted; resources remain reserved for operator reconciliation.", ct);
            return;
        }
        if (firewallId is not null && !await DeleteWorkspaceFirewallAsync(cloud, op, evidence, firewallId, labels, op.Step, ct))
            return;
        logger?.LogInformation("Workspace operation {OperationId} releases VM {VmId}: its interrupted start {StartId} created no server",
            op.Id, vm.Id, vm.AllocationOperationId);
        await SaveAsync(op, evidence, "stopped", (fresh, machine, _) =>
        {
            machine.Phase = "stopped"; machine.ComputeReserved = false; machine.GatewayReady = false;
            machine.ProviderServerId = null; machine.ProviderIpId = null; machine.ProviderFirewallId = null;
            machine.ProviderActionId = null; machine.IpAddress = null;
            machine.RuntimeCredentialRef = null; machine.RuntimeTokenExpiresAt = null;
            foreach (var route in db.DevelopmentWorkspaceGatewayRoutes.Where(x => x.VmId == machine.Id && x.Generation == machine.Generation))
                route.RevokedAt ??= Now;
            foreach (var session in db.DevelopmentWorkspaceGatewaySessions.Where(x => x.VmId == machine.Id && x.Generation == machine.Generation))
                session.RevokedAt ??= Now;
            fresh.Status = "completed"; fresh.LeaseToken = null; fresh.LeaseOwner = null; fresh.LeaseExpiresAt = null;
        }, ct);
    }

    private Task BlockStopAsync(DevelopmentWorkspaceOperation op, Evidence evidence, string code, string message, CancellationToken ct) =>
        SaveAsync(op, evidence, op.Step, (operation, fresh, _) =>
        {
            operation.Status = "blocked";
            operation.LeaseToken = null; operation.LeaseOwner = null; operation.LeaseExpiresAt = null;
            fresh.Phase = "blocked"; fresh.GatewayReady = false;
        }, ct, release: false, blocker: new DrainBlocker(code, message));

    private async Task<DrainBlocker?> GetDrainBlockerAsync(DevelopmentWorkspaceVm vm, string operationId, CancellationToken ct) =>
        await lifecycle.HasUnresolvedTasksAsync(vm, ct)
            ? new("workspace_drain_task_leases", "The control plane still has unresolved workspace tasks. Wait for them to finish or stop them cleanly.")
            : await GetRuntimeIdleBlockerAsync(vm, operationId, ct, releaseIdleT3Terminals: true);

    private Task SaveDrainHoldAsync(DevelopmentWorkspaceOperation op, Evidence evidence, DrainBlocker? blocker,
        bool gatewayReady, CancellationToken ct) =>
        SaveAsync(op, evidence, "wait-for-tasks", (_, vm, _) =>
        { vm.Phase = "draining"; vm.GatewayReady = gatewayReady; vm.LastHeartbeatAt = Now; }, ct, blocker: blocker);

    private static DrainBlocker? CommittedT3Hold(Evidence evidence) =>
        evidence.LastRuntimeRejection is { } rejection &&
        rejection.ReasonCode.StartsWith("t3_work_not_idle_", StringComparison.Ordinal)
            ? new("workspace_drain_t3_committed_state",
                "The guest could not verify committed T3 state as idle, even though the T3 shell passed its idle check. " +
                "If the hold persists, contact your operator. " + rejection.Summary)
            : null;

    private Task AwaitGitAsync(DevelopmentWorkspaceOperation op, Evidence evidence, CancellationToken ct) =>
        SaveAsync(op, evidence, "wait-for-save", (_, fresh, _) =>
        {
            fresh.Phase = "awaiting_git_save"; fresh.GatewayReady = true; fresh.LastHeartbeatAt = Now;
            fresh.GitStatus = "awaiting_save"; fresh.ErrorCode = "workspace_git_save_required";
            fresh.ErrorMessage = "Finish work, commit and explicitly push the authorized work branch, then retry; dirty, untracked, unpushed or unavailable remote state blocks deletion. Explicit discard does not bypass task safety.";
        }, ct);

    private async Task ReopenAfterFailedFreezeAsync(DevelopmentWorkspace workspace, DevelopmentWorkspaceVm vm,
        DevelopmentWorkspaceOperation op, Evidence evidence, bool awaitingGit, CancellationToken ct, DrainBlocker? blocker = null)
    {
        var state = Result(await CallStopRuntimeAsync(vm, op, evidence, "status", null, ct, recovery: true)).GetProperty("phase").GetString();
        if (state == "Frozen")
            Result(await CallStopRuntimeAsync(vm, op, evidence, "resume", new { deletionNotCommitted = true }, ct, recovery: true));
        else if (state == "Fenced")
            Result(await CallStopRuntimeAsync(vm, op, evidence, "cancel-drain", null, ct, recovery: true));
        else if (state != "Ready") throw new InvalidOperationException("The frozen workspace state cannot safely reopen admission.");
        if (evidence.DeleteCommitted) throw new InvalidOperationException("A committed deletion cannot reopen the old VM.");
        evidence.ReceiptId = null; evidence.T3SnapshotSequence = null; evidence.GatewayRevokedAt = null;
        await SaveAsync(op, evidence, awaitingGit ? "wait-for-save" : "wait-for-tasks", (_, fresh, _) =>
        {
            fresh.QuiescedAt = null; fresh.QuiescedGeneration = null; fresh.QuiescedOperationId = null; fresh.QuiescenceReceipt = null;
            fresh.GitSaveReceipt = null; fresh.GitSavedAt = null; fresh.GitSavedGeneration = null; fresh.GitSavedOperationId = null;
            fresh.FinalHead = null; fresh.VerifiedRemoteCommit = null; fresh.VerifiedRemoteRef = null;
            fresh.Phase = awaitingGit ? "awaiting_git_save" : "draining"; fresh.GatewayReady = false;
        }, ct, release: false, blocker: blocker);
        await RefreshRuntimeAsync(workspace, vm, op.Id, ct, allowRevive: true);
        if (awaitingGit) await AwaitGitAsync(op, evidence, ct);
        else await SaveDrainHoldAsync(op, evidence, blocker, true, ct);
    }

    private async Task<JsonElement> CallStopRuntimeAsync(DevelopmentWorkspaceVm vm, DevelopmentWorkspaceOperation op,
        Evidence evidence, string action, object? arguments, CancellationToken ct, bool recovery = false)
    {
        var response = await runtime.CallAsync(Target(vm), op.Id, action, arguments, ct);
        if (response.ValueKind == JsonValueKind.Object && response.TryGetProperty("ok", out var ok) &&
            ok.ValueKind == JsonValueKind.True) return response;
        var rejection = WorkspaceRuntimeRejection.Capture(action, response, Now);
        if (recovery) evidence.LastRuntimeRecoveryRejection = rejection;
        else evidence.LastRuntimeRejection = rejection;
        logger?.LogWarning("Workspace operation {OperationId} runtime rejection: {RuntimeRejection}",
            op.Id, JsonSerializer.Serialize(rejection, Json));
        // Checkpoint before a recovery call can fail or clear the runtime's frozen state.
        await SaveAsync(op, evidence, op.Step, null, ct, release: false, blocker: CommittedT3Hold(evidence));
        return response;
    }

    private static void ValidateReceipt(JsonElement receipt, DevelopmentWorkspaceVm vm, DevelopmentWorkspaceOperation op,
        DevelopmentWorkspace workspace, bool discard)
    {
        if (receipt.GetProperty("schemaVersion").GetInt32() != 1 || receipt.GetProperty("vmId").GetString() != vm.Id ||
            receipt.GetProperty("generation").GetInt64() != vm.Generation || receipt.GetProperty("kind").GetString() != vm.Kind ||
            receipt.GetProperty("operationId").GetString() != op.Id || !IsHex(receipt.GetProperty("receiptId").GetString(), 64))
            throw new InvalidOperationException("Runtime receipt has stale identity or generation.");
        var type = receipt.GetProperty("type").GetString();
        if (LocalOnly(workspace, vm))
        {
            if (type != "PrimaryQuiesced" || receipt.GetProperty("storageLayout").GetInt32() != 3 ||
                receipt.GetProperty("unmounted").GetBoolean() ||
                new[] { "filesystemUuid", "volume", "checkpoint" }.Any(name =>
                    receipt.TryGetProperty(name, out var field) && field.ValueKind != JsonValueKind.Null))
                throw new InvalidOperationException("The local primary has no exact-generation disk-preserving quiescence proof.");
        }
        else if (vm.Kind == "primary" && (type != "PrimaryQuiesced" || !receipt.GetProperty("unmounted").GetBoolean() ||
            receipt.GetProperty("filesystemUuid").GetString() != workspace.VolumeFilesystemUuid))
            throw new InvalidOperationException("The primary has no exact-volume unmount proof.");
        if (vm.Kind == "primary" && workspace.StorageLayout == 2 && !HasFinalCheckpoint(receipt, vm, op, workspace))
            throw new InvalidOperationException("The primary has no final checkout checkpoint on its retained volume.");
        if (vm.Kind == "ephemeral" && type != (discard ? "DiscardAuthorized" : "GitSaved"))
            throw new InvalidOperationException("The ephemeral has neither verified Git proof nor authorized discard.");
        if (type == "GitSaved")
        {
            var repository = receipt.GetProperty("repositories").EnumerateArray().Single();
            var head = repository.GetProperty("headSha").GetString();
            if (repository.GetProperty("path").GetString() != "/workspace/repos/project" ||
                repository.GetProperty("origin").GetString() != vm.Repository ||
                repository.GetProperty("baseSha").GetString() != vm.BaseCommit ||
                repository.GetProperty("branch").GetString() != vm.WorkBranch ||
                repository.GetProperty("remoteRef").GetString() != "refs/heads/" + vm.WorkBranch ||
                !IsHex(head, 40) || repository.GetProperty("remoteSha").GetString() != head)
                throw new InvalidOperationException("Git save proof does not match the exact reserved repository and commit.");
        }
    }

    // VM-disk checkouts vanish with the VM, so a layout 2 stop needs this generation's fenced checkpoint.
    private static bool HasFinalCheckpoint(JsonElement receipt, DevelopmentWorkspaceVm vm,
        DevelopmentWorkspaceOperation op, DevelopmentWorkspace workspace)
    {
        if (!receipt.TryGetProperty("storageLayout", out var layout) || layout.ValueKind != JsonValueKind.Number ||
            !layout.TryGetInt32(out var value) || value != 2 ||
            !receipt.TryGetProperty("checkpoint", out var checkpoint) || checkpoint.ValueKind != JsonValueKind.Object ||
            !checkpoint.TryGetProperty("binding", out var binding) || binding.ValueKind != JsonValueKind.Object)
            return false;
        static string? Text(JsonElement json, string name) =>
            json.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;
        static long? Number(JsonElement json, string name) =>
            json.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.Number &&
            item.TryGetInt64(out var number) ? number : null;
        return System.Text.RegularExpressions.Regex.IsMatch(Text(checkpoint, "checkpointId") ?? "", "^c-[0-9]{20}-[0-9a-f]{16}$") &&
            IsHex(Text(checkpoint, "manifestSha256"), 64) && Text(checkpoint, "operationId") == op.Id &&
            Text(binding, "workspaceId") == workspace.Id && Text(binding, "providerVolumeId") == workspace.ProviderVolumeId &&
            Text(binding, "filesystemUuid") == workspace.VolumeFilesystemUuid && Text(binding, "vmId") == vm.Id &&
            Number(binding, "generation") == vm.Generation && Number(binding, "writerGeneration") == vm.Generation;
    }

    private static bool IsHex(string? value, int length) =>
        value?.Length == length && value.All(char.IsAsciiHexDigitLower);
}
