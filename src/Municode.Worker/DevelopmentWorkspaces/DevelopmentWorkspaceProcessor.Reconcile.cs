using System.Text.Json;
using Municode.Common.Models;
using Municode.Common.Providers;
using Municode.Common.Services;

namespace Municode.Worker.DevelopmentWorkspaces;

public sealed partial class DevelopmentWorkspaceProcessor
{
    private static bool NoAllocationAttempt(DevelopmentWorkspaceVm vm, DevelopmentWorkspaceOperation op, Evidence evidence) =>
        !evidence.AllocationAttempted && vm.ProviderServerId is null && vm.ProviderIpId is null
        && vm.ProviderActionId is null && evidence.Actions.Count == 0
        && op.Step is ("pending" or "git-recovery-pending" or "bootstrap-secret" or "volume"
            or "volume-ready" or "firewall" or "allocate");

    private static bool CanReconcileWithoutProvider(DevelopmentWorkspace workspace, DevelopmentWorkspaceVm vm,
        DevelopmentWorkspaceOperation op, Evidence evidence) =>
        NoAllocationAttempt(vm, op, evidence) && evidence.Actions.Count == 0
        && (vm.Kind != DevelopmentWorkspaceVmKinds.Primary || workspace.StorageLayout == 3
            || workspace.VolumeAttachedVmId is null
                && workspace.VolumeStatus is not ("creating" or "attaching" or "mounted")
                && !(evidence.VolumeAttempted && workspace.ProviderVolumeId is null));

    private async Task ReconcileStartAsync(IDevelopmentWorkspaceProvider? cloud, DevelopmentWorkspace workspace,
        DevelopmentWorkspaceVm vm, DevelopmentWorkspaceOperation op, Evidence evidence, CancellationToken ct)
    {
        if (op.Kind != "start" || op.Generation != vm.Generation || vm.OperationId != op.Id
            || vm.Phase != "blocked" || vm.DesiredState != "running" || !vm.ComputeReserved
            || vm.ErrorCode != "workspace_reconciliation_required")
            throw new InvalidOperationException("The failed start no longer owns the current workspace reservation.");

        foreach (var pending in evidence.Actions)
        {
            var current = await (cloud ?? throw new InvalidOperationException("Provider verification is required."))
                .GetWorkspaceActionAsync(pending.Resource, pending.Id, ct);
            if (current.Resource != pending.Resource || current.Id != pending.Id ||
                current.Status is not ("success" or "error"))
                throw new InvalidOperationException("A provider action is still pending or its identity is unconfirmed.");
        }

        var noAllocationAttempt = NoAllocationAttempt(vm, op, evidence);
        if (!noAllocationAttempt)
        {
            var provider = cloud ?? throw new InvalidOperationException("Provider verification is required.");
            var labels = ComputeLabels(workspace, vm);
            if (vm.ProviderServerId is not null)
            {
                var recorded = await provider.GetWorkspaceServerAsync(vm.ProviderServerId, ct);
                if (recorded is not null)
                {
                    WorkspaceOwnership.Require(recorded.Labels, labels);
                    throw new InvalidOperationException("The recorded workspace VM still exists.");
                }
            }

            var discovered = await provider.FindWorkspaceServersAsync(labels, ct);
            if (discovered.Count > 1)
                throw new InvalidOperationException("Provider inventory contains ambiguous workspace VMs.");
            if (discovered.Count == 1)
            {
                WorkspaceOwnership.Require(discovered[0].Labels, labels);
                throw new InvalidOperationException("An exact workspace VM is still present.");
            }
        }
        if (vm.Kind == DevelopmentWorkspaceVmKinds.Primary && workspace.StorageLayout != 3)
        {
            if (cloud is null)
            {
                if (workspace.VolumeAttachedVmId is not null
                    || workspace.VolumeStatus is "creating" or "attaching" or "mounted")
                    throw new InvalidOperationException("The retained workspace volume may still be attached.");
            }
            else if (workspace.ProviderVolumeId is null)
            {
                var unrecorded = await cloud.FindWorkspaceVolumesAsync(VolumeLabels(workspace), ct);
                if (unrecorded.Count != 0)
                    throw new InvalidOperationException("An unrecorded retained volume still requires reconciliation.");
            }
            else
            {
                var volume = await cloud.GetWorkspaceVolumeAsync(workspace.ProviderVolumeId, ct)
                    ?? throw new InvalidOperationException("The retained workspace volume is missing.");
                WorkspaceOwnership.Require(volume.Labels, VolumeLabels(workspace));
                if (volume.Region != workspace.Region || volume.ServerId is not null)
                    throw new InvalidOperationException("The retained workspace volume is attached or its placement is unconfirmed.");
            }
        }

        evidence.Actions.Clear();
        evidence.ReconcileRequested = false;
        await lifecycle.UpdateClaimedOperationAsync(op.Id, op.LeaseToken!, (fresh, machine, owner) =>
        {
            fresh.Step = "reconciled-absent";
            fresh.ProviderEvidenceJson = JsonSerializer.Serialize(evidence, Json);
            fresh.Status = "failed";
            fresh.ErrorCode = "workspace_start_reconciled_absent";
            fresh.ErrorMessage = "The failed start was reconciled after confirming its workspace VM is absent. Compute quota is released.";
            fresh.LeaseToken = null; fresh.LeaseOwner = null; fresh.LeaseExpiresAt = null;
            machine.DesiredState = "stopped"; machine.Phase = "stopped"; machine.ComputeReserved = false;
            machine.GatewayReady = false; machine.ProviderServerId = null; machine.ProviderIpId = null;
            machine.ProviderFirewallId = null; machine.ProviderActionId = null; machine.IpAddress = null;
            machine.RuntimeCredentialRef = null; machine.RuntimeTokenExpiresAt = null;
            machine.ErrorCode = fresh.ErrorCode; machine.ErrorMessage = fresh.ErrorMessage;
            if (cloud is not null && machine.Kind == DevelopmentWorkspaceVmKinds.Primary && owner.StorageLayout != 3)
            {
                owner.VolumeAttachedVmId = null;
                owner.VolumeStatus = owner.ProviderVolumeId is null ? "pending" : "retained";
            }
        }, ct);
    }
}
