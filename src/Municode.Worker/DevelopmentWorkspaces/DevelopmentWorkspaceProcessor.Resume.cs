using System.Text.Json;
using Municode.Common.Models;
using Municode.Common.Providers;

namespace Municode.Worker.DevelopmentWorkspaces;

public sealed partial class DevelopmentWorkspaceProcessor
{
    private async Task ResumeLocalStepAsync(IDevelopmentWorkspaceProvider cloud, DevelopmentWorkspace workspace,
        DevelopmentWorkspaceVm vm, DevelopmentWorkspaceOperation op, Evidence evidence, CancellationToken ct)
    {
        if (!LocalOnly(workspace, vm) || vm.ProviderServerId is null || !vm.ComputeReserved ||
            vm.AllocationOperationId is null || op.Generation != vm.Generation)
            throw new InvalidOperationException("A local primary can only resume its original retained VPS generation.");
        var server = await cloud.GetWorkspaceServerAsync(vm.ProviderServerId, ct)
            ?? throw new InvalidOperationException("The retained VPS disappeared; never replace the only local data copy.");
        WorkspaceOwnership.Require(server.Labels, ComputeLabels(workspace, vm));
        if (server.Region != vm.Region || server.Sku != vm.Sku || server.ImageId != vm.ProviderImage ||
            server.PrimaryIpId != vm.ProviderIpId || server.Ipv4 != vm.IpAddress ||
            server.Status != "running" || !server.FirewallsApplied || server.FirewallIds?.Contains(vm.ProviderFirewallId!) != true)
            throw new InvalidOperationException("The retained VPS placement or network ownership changed.");
        switch (op.Step)
        {
            case "pending":
                if (vm.QuiescedGeneration != vm.Generation || vm.QuiescedOperationId is null || vm.QuiescenceReceipt is null)
                    throw new InvalidOperationException("Local resume requires the previous stop's frozen receipt.");
                using (var receipt = JsonDocument.Parse(vm.QuiescenceReceipt))
                {
                    ValidateReceipt(receipt.RootElement, vm, new() { Id = vm.QuiescedOperationId }, workspace, false);
                    var resumed = Result(await CallStopRuntimeAsync(vm, op, evidence, "resume", new
                    {
                        deletionNotCommitted = true,
                        frozenReceiptId = receipt.RootElement.GetProperty("receiptId").GetString(),
                        frozenOperationId = vm.QuiescedOperationId
                    }, ct));
                    if (resumed.GetProperty("schemaVersion").GetInt32() != 1 ||
                        resumed.GetProperty("type").GetString() != "RuntimeResumed" ||
                        resumed.GetProperty("storageLayout").GetInt32() != 3 ||
                        resumed.GetProperty("vmId").GetString() != vm.Id ||
                        resumed.GetProperty("generation").GetInt64() != vm.Generation ||
                        resumed.GetProperty("kind").GetString() != vm.Kind ||
                        resumed.GetProperty("operationId").GetString() != op.Id ||
                        resumed.GetProperty("frozenReceiptId").GetString() != receipt.RootElement.GetProperty("receiptId").GetString() ||
                        resumed.GetProperty("frozenOperationId").GetString() != vm.QuiescedOperationId)
                        throw new InvalidOperationException("Local resume returned no matching frozen-generation release receipt.");
                }
                await SaveAsync(op, evidence, "session", (_, fresh, _) =>
                {
                    fresh.QuiescedAt = null; fresh.QuiescedGeneration = null;
                    fresh.QuiescedOperationId = null; fresh.QuiescenceReceipt = null;
                    fresh.ShutdownDeadline = null; fresh.ShutdownReason = null;
                    fresh.Phase = "bootstrapping"; fresh.GatewayReady = false;
                }, ct);
                break;
            case "session":
                await RefreshRuntimeAsync(workspace, vm, op.Id, ct, allowRevive: true);
                await SaveAsync(op, evidence, "ready", (fresh, machine, _) =>
                {
                    machine.Phase = "ready"; machine.GatewayReady = true;
                    machine.LastReadyAt = machine.LastHeartbeatAt = machine.LastActivityAt = Now;
                    fresh.Status = "completed";
                    fresh.LeaseOwner = null; fresh.LeaseToken = null; fresh.LeaseExpiresAt = null;
                }, ct);
                break;
            default: throw new InvalidOperationException("Unknown local resume stage.");
        }
    }
}
