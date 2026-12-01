using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Municode.Common.Models;
using Municode.Common.Services;

namespace Municode.Worker.Tests.DevelopmentWorkspaces;

public sealed partial class DevelopmentWorkspaceProcessorTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    public async Task LocalPrimaryProvisionsWithoutVolumeApisAndRetainsSameBilledVpsAcrossStopStart(
        bool stock, bool loseCreateReply, bool loseEnrollmentReply)
    {
        var (workspace, first) = await FreshLocalPrimary(stock, loseCreateReply, loseEnrollmentReply);
        var config = runtime.BootstrapConfiguration!.Value;
        Assert.Equal(3, config.GetProperty("storageLayout").GetInt32());
        Assert.Equal(JsonValueKind.Null, config.GetProperty("volume").ValueKind);
        Assert.Equal("/workspace", config.GetProperty("workspace").GetString());
        Assert.False(config.TryGetProperty("checkpointIntervalSeconds", out _));
        Assert.Equal(stock ? 1 : 0, runtime.ProvisionStarts.Count);
        var runtimeCredential = first.RuntimeCredentialRef;
        var bootstrapCredential = first.SshBootstrapSecretRef;
        db.DevelopmentWorkspaceGatewaySessions.Add(new()
        {
            Id = "old-local-session", WorkspaceId = workspace.Id, OrganizationId = "org",
            VmId = first.Id, Generation = first.Generation, LaunchDigest = "old-launch", SessionDigest = "old-session",
            LaunchExpiresAt = clock.GetUtcNow().AddMinutes(1), SessionExpiresAt = clock.GetUtcNow().AddMinutes(30)
        });
        await db.SaveChangesAsync();

        await lifecycle.StopVmAsync(workspace.Id, "org", first.Id, first.Generation, default);
        var stopped = await ProcessUntilAsync(first.Id, "stopped");
        Assert.Equal("stopped", stopped.DesiredState);
        Assert.True(stopped.ComputeReserved);
        Assert.Equal((first.ProviderServerId, first.ProviderIpId, first.ProviderFirewallId, first.Generation),
            (stopped.ProviderServerId, stopped.ProviderIpId, stopped.ProviderFirewallId, stopped.Generation));
        Assert.Equal((bootstrapCredential, runtimeCredential), (stopped.SshBootstrapSecretRef, stopped.RuntimeCredentialRef));
        Assert.False(stopped.GatewayReady);
        Assert.Equal(.1m, lifecycle.ToVmResponse(stopped).ComputeHourlyRate);
        Assert.True(lifecycle.ToVmResponse(stopped).EstimatedMonthlyCompute > 0);
        using (var receipt = JsonDocument.Parse(stopped.QuiescenceReceipt!))
        {
            Assert.Equal(3, receipt.RootElement.GetProperty("storageLayout").GetInt32());
            Assert.False(receipt.RootElement.GetProperty("unmounted").GetBoolean());
            Assert.False(receipt.RootElement.TryGetProperty("checkpoint", out _));
        }
        Assert.All(await db.DevelopmentWorkspaceGatewayRoutes.AsNoTracking().ToListAsync(), x => Assert.NotNull(x.RevokedAt));
        Assert.Empty(cloud.DeletedServers);
        Assert.Empty(cloud.DeletedIps);
        Assert.Empty(cloud.DeletedFirewalls);
        Assert.Empty(secrets.Deleted);
        var stop = await CurrentOperation(stopped.QuiescedOperationId!);
        Assert.Equal(("completed", "stopped"), (stop.Status, stop.Step));
        Assert.False(await lifecycle.CanDeleteComputeAsync(stopped, stop, default));
        await Processor().MonitorVmAsync(stopped, default);
        Assert.Equal("stopped", (await CurrentVm(first.Id)).Phase);
        Assert.DoesNotContain("resume", runtime.Actions);
        Assert.All(await db.DevelopmentWorkspaceGatewayRoutes.AsNoTracking().ToListAsync(), x => Assert.NotNull(x.RevokedAt));

        await lifecycle.StartVmAsync(workspace.Id, "org", first.Id, stopped.Generation, default);
        var starting = await CurrentVm(first.Id);
        Assert.Equal("resume-local", (await CurrentOperation(starting.OperationId!)).Kind);
        Assert.Equal(stopped.QuiescenceReceipt, starting.QuiescenceReceipt);
        var resumed = await ProcessUntilAsync(first.Id, "ready");
        Assert.Equal((first.Generation, first.ProviderServerId, first.AllocationOperationId, first.SshHostKeyFingerprint),
            (resumed.Generation, resumed.ProviderServerId, resumed.AllocationOperationId, resumed.SshHostKeyFingerprint));
        Assert.True(resumed.GatewayReady);
        Assert.Null(resumed.QuiescenceReceipt);
        Assert.Null((await db.DevelopmentWorkspaceGatewayRoutes.AsNoTracking().SingleAsync(x => x.Service == "t3")).RevokedAt);
        Assert.NotNull((await db.DevelopmentWorkspaceGatewaySessions.AsNoTracking().SingleAsync()).RevokedAt);
        var resume = Assert.Single(runtime.Calls, x => x.Action == "resume");
        Assert.Equal(starting.OperationId, resume.OperationId);
        Assert.True(resume.Arguments.GetProperty("deletionNotCommitted").GetBoolean());
        Assert.Equal(new string('a', 64), resume.Arguments.GetProperty("frozenReceiptId").GetString());
        Assert.Equal(1, cloud.Creates);
        Assert.Equal(0, cloud.VolumeApiCalls);
        Assert.Empty(runtime.VolumeCalls);
        Assert.Equal(("local", 0m), ((await CurrentWorkspace(workspace.Id)).VolumeStatus, workspace.StorageMonthlyRate));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalResumeFailureKeepsReceiptAndRetriesSameVpsWithoutReplacement(bool lostReply)
    {
        var (workspace, ready) = await FreshLocalPrimary();
        await lifecycle.StopVmAsync(workspace.Id, "org", ready.Id, ready.Generation, default);
        var stopped = await ProcessUntilAsync(ready.Id, "stopped");
        if (lostReply) runtime.LoseResumeResponse = true;
        else runtime.Rejections["resume"] = JsonSerializer.SerializeToElement(new { ok = false, reason = "synthetic refusal" });
        await lifecycle.StartVmAsync(workspace.Id, "org", ready.Id, ready.Generation, default);
        await Hop();
        var blocked = await CurrentVm(ready.Id);
        Assert.False(blocked.GatewayReady);
        Assert.Equal(stopped.QuiescenceReceipt, blocked.QuiescenceReceipt);
        Assert.Equal((stopped.ShutdownDeadline, stopped.ShutdownReason), (blocked.ShutdownDeadline, blocked.ShutdownReason));
        Assert.Equal("pending", (await CurrentOperation(blocked.OperationId!)).Step);
        runtime.Rejections.Remove("resume");
        var resumed = await ProcessUntilAsync(ready.Id, "ready");
        Assert.Equal(ready.Generation, resumed.Generation);
        Assert.Equal(ready.ProviderServerId, resumed.ProviderServerId);
        Assert.Null(resumed.QuiescenceReceipt);
        Assert.Null(resumed.ShutdownDeadline);
        Assert.Null(resumed.ShutdownReason);
        Assert.Equal(1, cloud.Creates);
        Assert.Equal(0, cloud.VolumeApiCalls);
    }

    [Fact]
    public async Task MissingRetainedLocalVpsBlocksResumeWithoutAllocatingReplacement()
    {
        var (workspace, ready) = await FreshLocalPrimary();
        await lifecycle.StopVmAsync(workspace.Id, "org", ready.Id, ready.Generation, default);
        var stopped = await ProcessUntilAsync(ready.Id, "stopped");
        cloud.Servers.Clear();
        await lifecycle.StartVmAsync(workspace.Id, "org", ready.Id, ready.Generation, default);
        await Hop();
        var blocked = await CurrentVm(ready.Id);
        Assert.Equal("blocked", blocked.Phase);
        Assert.Equal(stopped.QuiescenceReceipt, blocked.QuiescenceReceipt);
        Assert.True(blocked.ComputeReserved);
        Assert.False(blocked.GatewayReady);
        Assert.Equal(ready.Generation, blocked.Generation);
        Assert.Equal(1, cloud.Creates);
        Assert.DoesNotContain("resume", runtime.Actions);
        Assert.Equal(0, cloud.VolumeApiCalls);
    }

    [Fact]
    public async Task LocalResumeRequiresMatchingReleaseReceiptBeforeClearingQuiescence()
    {
        var (workspace, ready) = await FreshLocalPrimary();
        await lifecycle.StopVmAsync(workspace.Id, "org", ready.Id, ready.Generation, default);
        var stopped = await ProcessUntilAsync(ready.Id, "stopped");
        await lifecycle.StartVmAsync(workspace.Id, "org", ready.Id, ready.Generation, default);
        var starting = await CurrentVm(ready.Id);
        runtime.Rejections["resume"] = JsonSerializer.SerializeToElement(new { ok = true, result = new
        {
            schemaVersion = 1, type = "RuntimeResumed", storageLayout = 3, vmId = ready.Id,
            generation = ready.Generation + 1, kind = "primary", operationId = starting.OperationId,
            frozenReceiptId = new string('a', 64), frozenOperationId = stopped.QuiescedOperationId
        } });
        await Hop();
        var blocked = await CurrentVm(ready.Id);
        Assert.Equal("blocked", blocked.Phase);
        Assert.Equal(stopped.QuiescenceReceipt, blocked.QuiescenceReceipt);
        Assert.False(blocked.GatewayReady);
        Assert.All(await db.DevelopmentWorkspaceGatewayRoutes.AsNoTracking().ToListAsync(), x => Assert.NotNull(x.RevokedAt));
        Assert.Equal(1, cloud.Creates);
        Assert.Equal(0, cloud.VolumeApiCalls);
    }

    [Fact]
    public async Task LocalPrimaryCanRecoverRuntimeReadinessAfterRebootWithoutVolumePrerequisites()
    {
        var (_, ready) = await FreshLocalPrimary();
        runtime.Phase = "Ready";
        clock.Advance(TimeSpan.FromMinutes(3));
        await Processor().MonitorVmAsync(ready, default);
        var recovered = await CurrentVm(ready.Id);
        Assert.True(recovered.GatewayReady);
        Assert.Equal((ready.Generation, ready.ProviderServerId, ready.AllocationOperationId),
            (recovered.Generation, recovered.ProviderServerId, recovered.AllocationOperationId));
        Assert.Equal(clock.GetUtcNow(), recovered.LastHeartbeatAt);
        Assert.Equal(1, cloud.Creates);
        Assert.Equal(0, cloud.VolumeApiCalls);
    }

    [Fact]
    public async Task LocalStopRejectsAStaleQuiescenceReceiptWithoutDestroyingData()
    {
        var (workspace, ready) = await FreshLocalPrimary();
        runtime.ReceiptGenerationDelta = 1;
        await lifecycle.StopVmAsync(workspace.Id, "org", ready.Id, ready.Generation, default);
        await Hop();
        clock.Advance(TimeSpan.FromSeconds(76));
        await Hop();
        await Hop();
        var blocked = await CurrentVm(ready.Id);
        Assert.Equal("blocked", blocked.Phase);
        Assert.Null(blocked.QuiescenceReceipt);
        Assert.True(blocked.ComputeReserved);
        Assert.False(blocked.GatewayReady);
        Assert.Empty(cloud.DeletedServers);
        Assert.Equal(0, cloud.VolumeApiCalls);
    }

    [Theory]
    [InlineData("server")]
    [InlineData("ip")]
    public async Task ConfirmedLocalDeletionRetriesDurableIntentAfterLostProviderReply(string failure)
    {
        var (workspace, ready) = await FreshLocalPrimary();
        await lifecycle.StopVmAsync(workspace.Id, "org", ready.Id, ready.Generation, default);
        await ProcessUntilAsync(ready.Id, "stopped");
        await lifecycle.DeleteAsync(workspace.Id, "org", true, "actor", default);
        var deleting = await CurrentVm(ready.Id);
        await Hop();
        Assert.Equal("delete-local-server", (await CurrentOperation(deleting.OperationId!)).Step);
        Assert.Empty(cloud.DeletedServers);
        Assert.Empty(secrets.Deleted);
        cloud.LoseDeleteServerResponse = failure == "server";
        cloud.LoseDeleteIpResponse = failure == "ip";
        if (failure == "ip")
        {
            await Hop();
            await Hop();
        }
        await Hop();
        Assert.Empty(secrets.Deleted);
        var retry = await CurrentOperation(deleting.OperationId!);
        Assert.Equal("pending", retry.Status);
        Assert.True(JsonDocument.Parse(retry.ProviderEvidenceJson!).RootElement.GetProperty("deleteCommitted").GetBoolean());
        clock.Advance(TimeSpan.FromSeconds(6));
        var deleted = await ProcessUntilAsync(ready.Id, "deleted");
        Assert.Equal(ready.ProviderServerId, Assert.Single(cloud.DeletedServers));
        Assert.Equal(ready.ProviderFirewallId, Assert.Single(cloud.DeletedFirewalls));
        Assert.Contains(ready.ProviderIpId!, cloud.DeletedIps);
        Assert.False(deleted.ComputeReserved);
        Assert.Null(deleted.ProviderServerId);
        Assert.Null(deleted.ProviderIpId);
        Assert.Null(deleted.ProviderFirewallId);
        Assert.Null(deleted.RuntimeCredentialRef);
        Assert.NotEmpty(secrets.Deleted);
        Assert.Empty(cloud.Servers);
        Assert.Equal(0, cloud.VolumeApiCalls);
    }

    [Fact]
    public async Task LocalDeletePollsItsAcceptedDropletDeletionBeforeRecheckingOwnership()
    {
        var (workspace, ready) = await FreshLocalPrimary();
        await lifecycle.StopVmAsync(workspace.Id, "org", ready.Id, ready.Generation, default);
        await ProcessUntilAsync(ready.Id, "stopped");
        await lifecycle.DeleteAsync(workspace.Id, "org", true, "actor", default);
        var operationId = (await CurrentVm(ready.Id)).OperationId!;
        await Hop();
        cloud.StripTagsOnDelete = true;
        await Hop();
        Assert.Equal(1, cloud.DeleteServerAttempts);
        Assert.Empty(cloud.Servers[ready.ProviderServerId!].Labels);

        await Hop();
        await Hop();
        cloud.Servers.Remove(ready.ProviderServerId!);
        await Hop();
        clock.Advance(TimeSpan.FromSeconds(10));
        await Hop();
        var waiting = await CurrentOperation(operationId);
        Assert.Equal(("pending", "delete-local-server"), (waiting.Status, waiting.Step));
        Assert.Empty(secrets.Deleted);
        Assert.True((await CurrentVm(ready.Id)).ComputeReserved);

        clock.Advance(TimeSpan.FromSeconds(10));
        var deleted = await ProcessUntilAsync(ready.Id, "deleted");
        Assert.False(deleted.ComputeReserved);
        Assert.Equal(1, cloud.DeleteServerAttempts);
        Assert.Equal(ready.ProviderFirewallId, Assert.Single(cloud.DeletedFirewalls));
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("present")]
    [InlineData("lost-retry-reply")]
    [InlineData("ownership-changed")]
    public async Task FailedLocalDeleteActionReconcilesComputeBeforeRetrying(string scenario)
    {
        var (workspace, ready) = await FreshLocalPrimary();
        await lifecycle.StopVmAsync(workspace.Id, "org", ready.Id, ready.Generation, default);
        await ProcessUntilAsync(ready.Id, "stopped");
        await lifecycle.DeleteAsync(workspace.Id, "org", true, "actor", default);
        var deleting = await CurrentVm(ready.Id);
        await Hop();
        cloud.KeepServerOnNextDelete = scenario != "absent";
        cloud.FailDeleteAction = true;
        await Hop();
        using (var intent = JsonDocument.Parse((await CurrentOperation(deleting.OperationId!)).ProviderEvidenceJson!))
        {
            Assert.True(intent.RootElement.GetProperty("deleteCommitted").GetBoolean());
            Assert.Single(intent.RootElement.GetProperty("actions").EnumerateArray());
        }
        Assert.Empty(secrets.Deleted);
        if (scenario == "ownership-changed")
            cloud.Servers[ready.ProviderServerId!] = cloud.Servers[ready.ProviderServerId!] with
                { Labels = new Dictionary<string, string> { ["managed-by"] = "someone-else" } };
        cloud.LoseDeleteServerResponse = scenario == "lost-retry-reply";
        await Hop();
        var reconciled = await CurrentOperation(deleting.OperationId!);
        using (var intent = JsonDocument.Parse(reconciled.ProviderEvidenceJson!))
        {
            Assert.True(intent.RootElement.GetProperty("deleteCommitted").GetBoolean());
            if (scenario is "absent" or "lost-retry-reply")
                Assert.Empty(intent.RootElement.GetProperty("actions").EnumerateArray());
        }
        if (scenario == "ownership-changed")
        {
            Assert.Equal(1, cloud.DeleteServerAttempts);
            Assert.Empty(cloud.DeletedServers);
            Assert.Empty(secrets.Deleted);
            Assert.True((await CurrentVm(ready.Id)).ComputeReserved);
        }
        else
        {
            if (scenario == "lost-retry-reply")
            {
                Assert.Equal("pending", reconciled.Status);
                Assert.Empty(secrets.Deleted);
                clock.Advance(TimeSpan.FromSeconds(6));
            }
            await ProcessUntilAsync(ready.Id, "deleted");
            Assert.Equal(scenario == "absent" ? 1 : 2, cloud.DeleteServerAttempts);
            Assert.Equal(scenario == "absent" ? 0 : 1, cloud.DeleteActionReads);
            Assert.Equal(ready.ProviderServerId, Assert.Single(cloud.DeletedServers));
            Assert.Empty(cloud.Servers);
        }
        Assert.Equal(0, cloud.VolumeApiCalls);
    }

    [Fact]
    public async Task LocalIdleStopResumeClearsShutdownFenceForActivityTasksAndNextIdleStop()
    {
        policy.IdleGraceMinutes = 1;
        var (workspace, ready) = await FreshLocalPrimary();
        clock.Advance(TimeSpan.FromMinutes(2));
        await Processor().MonitorVmAsync(await CurrentVm(ready.Id), default);
        var scheduled = await CurrentVm(ready.Id);
        Assert.Equal("idle", scheduled.ShutdownReason);
        Assert.NotNull(scheduled.ShutdownDeadline);
        var firstStopId = scheduled.OperationId;
        clock.Advance(TimeSpan.FromSeconds(workerOptions.IdleShutdownDelaySeconds + 1));
        var stopped = await ProcessUntilAsync(ready.Id, "stopped");
        Assert.Equal("idle", stopped.ShutdownReason);

        await lifecycle.StartVmAsync(workspace.Id, "org", ready.Id, ready.Generation, default);
        var resumed = await ProcessUntilAsync(ready.Id, "ready");
        Assert.Null(resumed.ShutdownDeadline);
        Assert.Null(resumed.ShutdownReason);
        await lifecycle.ActivityAsync(workspace.Id, "org", ready.Id, ready.Generation, default);
        var task = await lifecycle.RenewTaskLeaseAsync(workspace.Id, "org", ready.Id, ready.Generation, "resumed-task", default);
        Assert.Equal("active", task.Status);
        await lifecycle.CompleteTaskAsync(workspace.Id, "org", ready.Id, ready.Generation, "resumed-task", false, default);
        clock.Advance(TimeSpan.FromMinutes(2));
        await Processor().MonitorVmAsync(await CurrentVm(ready.Id), default);
        var nextIdle = await CurrentVm(ready.Id);
        Assert.Equal("idle", nextIdle.ShutdownReason);
        Assert.True(nextIdle.ShutdownDeadline > clock.GetUtcNow());
        Assert.NotEqual(firstStopId, nextIdle.OperationId);
        Assert.Equal(("stop", "pending"), ((await CurrentOperation(nextIdle.OperationId!)).Kind,
            (await CurrentOperation(nextIdle.OperationId!)).Status));
        Assert.Equal((ready.Generation, ready.ProviderServerId), (nextIdle.Generation, nextIdle.ProviderServerId));
        Assert.Equal(1, cloud.Creates);
        Assert.Equal(0, cloud.VolumeApiCalls);
    }

    [Theory]
    [InlineData("runtime")]
    [InlineData("ownership")]
    [InlineData("receipt")]
    public async Task LocalDeletionRequiresOriginalOwnershipAndFrozenStopReceipt(string mismatch)
    {
        var (workspace, ready) = await FreshLocalPrimary();
        await lifecycle.StopVmAsync(workspace.Id, "org", ready.Id, ready.Generation, default);
        await ProcessUntilAsync(ready.Id, "stopped");
        await lifecycle.DeleteAsync(workspace.Id, "org", true, "actor", default);
        if (mismatch == "runtime") runtime.Phase = "Ready";
        if (mismatch == "ownership")
            cloud.Servers[ready.ProviderServerId!] = cloud.Servers[ready.ProviderServerId!] with
                { Labels = new Dictionary<string, string> { ["managed-by"] = "someone-else" } };
        if (mismatch == "receipt") runtime.FailReceipt = true;
        await Hop();
        Assert.Empty(cloud.DeletedServers);
        Assert.Empty(cloud.DeletedIps);
        Assert.Empty(cloud.DeletedFirewalls);
        Assert.Empty(secrets.Deleted);
        Assert.Equal(0, cloud.VolumeApiCalls);
        Assert.True((await CurrentVm(ready.Id)).ComputeReserved);
    }

    [Theory]
    [InlineData("detach")]
    [InlineData("delete")]
    [InlineData("cleanup")]
    public async Task LocalStopCannotReachVolumeOrComputeDestructionEvenWithCorruptStep(string step)
    {
        var (workspace, ready) = await FreshLocalPrimary();
        await lifecycle.StopVmAsync(workspace.Id, "org", ready.Id, ready.Generation, default);
        var vm = await CurrentVm(ready.Id);
        var stop = await db.DevelopmentWorkspaceOperations.SingleAsync(x => x.Id == vm.OperationId);
        stop.Step = step;
        await db.SaveChangesAsync();
        await Hop();
        Assert.Empty(cloud.DeletedServers);
        Assert.Empty(cloud.DeletedIps);
        Assert.Equal(0, cloud.VolumeApiCalls);
        Assert.True((await CurrentVm(ready.Id)).ComputeReserved);
    }

    [Fact]
    public async Task NeverStartedLocalDeletionDoesNotInventoryOrDeleteVolumes()
    {
        cloud.RejectVolumeApis = true;
        var workspace = await lifecycle.CreateAsync(new("org", "Never local", "image", "standard", "plan", 20, "never-local"), "actor", default);
        await lifecycle.DeleteAsync(workspace.Id, "org", true, "actor", default);
        await ProcessUntilAsync(workspace.PrimaryVmId, "deleted");
        Assert.Equal(0, cloud.VolumeApiCalls);
        Assert.Empty(cloud.DeletedServers);
    }

    private async Task<(DevelopmentWorkspace Workspace, DevelopmentWorkspaceVm Vm)> FreshLocalPrimary(
        bool stock = false, bool loseCreateReply = false, bool loseEnrollmentReply = false)
    {
        cloud.AllowProvisioning = true; cloud.RejectVolumeApis = true;
        cloud.LoseCreateResponse = loseCreateReply;
        if (stock)
        {
            UseStockUbuntuImage();
            cloud.ImageType = "system";
            runtime.ProvisionStatuses.Enqueue(new("NotStarted"));
            runtime.ProvisionStatuses.Enqueue(new("Running"));
            runtime.ProvisionStatuses.Enqueue(new("Provisioned"));
        }
        UseEnrollment(loseEnrollmentReply);
        var workspace = await lifecycle.CreateAsync(new("org", "Local primary", "image", "standard", "plan", 20, "local"), "actor", default);
        await lifecycle.StartAsync(workspace.Id, "org", default);
        return (workspace, await ProcessUntilAsync(workspace.PrimaryVmId, "ready"));
    }
}
