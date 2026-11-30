using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Municode.Common.Providers;
using Municode.Common.Services;
using Municode.Worker.DevelopmentWorkspaces;

namespace Municode.Worker.Tests.DevelopmentWorkspaces;

public sealed partial class DevelopmentWorkspaceProcessorTests
{
    [Theory]
    [InlineData(false, "attach")]
    [InlineData(true, "bootstrap")]
    public async Task StockUbuntuVmIsProvisionedOnceFromThePinnedRecipeBeforeStorageOrBootstrap(bool ephemeral, string nextStep)
    {
        UseStockUbuntuImage();
        var (_, vm, _) = await Seed("allocate", ephemeral);
        await Hop("server-ready");
        await Hop("provision");
        runtime.ProvisionStatuses.Enqueue(new("Unreachable"));
        runtime.ProvisionStatuses.Enqueue(new("NotStarted"));
        runtime.ProvisionStatuses.Enqueue(new("Running"));
        runtime.ProvisionStatuses.Enqueue(new("Provisioned"));
        await Hop("provision");
        Assert.Empty(runtime.ProvisionStarts);
        await Hop("provision");
        await Hop("provision");
        await Hop(nextStep);
        var (directory, recipe) = Assert.Single(runtime.ProvisionStarts);
        Assert.Equal(WorkspaceRecipe.Sha256, recipe);
        Assert.Equal(recipe, Convert.ToHexStringLower(SHA256.HashData(
            await File.ReadAllBytesAsync(Path.Combine(directory, "image", "manifest.lock.json")))));
        Assert.True(File.Exists(Path.Combine(directory, "image", "build.py")));
        Assert.True(File.Exists(Path.Combine(directory, "bootstrap.py")));
        Assert.Null(runtime.BootstrapConfiguration);
        Assert.Equal(ephemeral, (await CurrentVm(vm.Id)).Kind == "ephemeral");
    }

    [Theory]
    [InlineData("Failed")]
    [InlineData("Restarted")]
    [InlineData("Deadline")]
    public async Task StockProvisioningFailureFailsTheStartWithoutBootstrapOrRestart(string failure)
    {
        UseStockUbuntuImage();
        var (_, vm, operation) = await Seed("allocate", ephemeral: true);
        await Hop("server-ready");
        await Hop("provision");
        if (failure == "Restarted")
        {
            runtime.ProvisionStatuses.Enqueue(new("NotStarted"));
            await Hop("provision");
        }
        if (failure == "Deadline") clock.Advance(TimeSpan.FromMinutes(DevelopmentWorkspaceProcessor.ProvisionMinutes));
        runtime.ProvisionStatuses.Enqueue(failure == "Failed" ? new("Failed", "synthetic install failure") : new("NotStarted"));
        await Hop("provision");
        var current = await CurrentOperation(operation.Id);
        Assert.Equal("blocked", (await CurrentVm(vm.Id)).Phase);
        Assert.Equal("workspace_reconciliation_required", current.ErrorCode);
        Assert.True(runtime.ProvisionStarts.Count == (failure == "Restarted" ? 1 : 0));
        Assert.Null(runtime.BootstrapConfiguration);
        Assert.Contains(failure switch { "Failed" => "synthetic install failure", "Restarted" => "without a result",
            _ => "45 minutes" }, current.ErrorMessage);
    }

    [Theory]
    [InlineData("system", true)]
    [InlineData("snapshot", false)]
    public async Task StockImageMustBeTheProvidersStockUbuntuImage(string type, bool accepted)
    {
        UseStockUbuntuImage();
        cloud.ImageType = type;
        var (_, _, operation) = await Seed("pending");
        await Hop();
        var current = await CurrentOperation(operation.Id);
        Assert.Equal(accepted, current.Step == "bootstrap-secret" && current.ErrorMessage is null);
    }

    [Theory]
    [InlineData("accepted", true)]
    [InlineData("flag", false)]
    [InlineData("provider", false)]
    [InlineData("account", false)]
    [InlineData("account-disabled", false)]
    [InlineData("organization", false)]
    [InlineData("image-key", false)]
    [InlineData("provider-image", false)]
    [InlineData("returned-image", false)]
    [InlineData("manifest", false)]
    [InlineData("operation-manifest", false)]
    [InlineData("pending", false)]
    [InlineData("provider-status", false)]
    [InlineData("system", false)]
    [InlineData("os-id", false)]
    [InlineData("unknown-family", false)]
    [InlineData("architecture", false)]
    [InlineData("catalog-architecture", false)]
    [InlineData("disabled", false)]
    [InlineData("unqualified", false)]
    [InlineData("qualification-missing", false)]
    [InlineData("future-qualification", false)]
    [InlineData("wrong-source", false)]
    [InlineData("region", false)]
    public async Task VultrCustomSnapshotRequiresExplicitExactQualifiedReservation(string change, bool accepted)
    {
        var account = await db.ProviderAccounts.SingleAsync(x => x.Id == "account");
        account.ProviderType = CloudProvider.Vultr;
        await db.SaveChangesAsync();
        policy.Images["image"].AllowVultrCustomIso159Snapshot = true;
        var (_, _, op) = await Seed("pending");
        var registration = policy.Images["image"];
        var metadata = new WorkspaceCloudImage("image-qualified", "available", "snapshot", "x86", "iso",
            new Dictionary<string, string>(), 159, "x64", "complete");
        switch (change)
        {
            case "flag": registration.AllowVultrCustomIso159Snapshot = false; break;
            case "provider": (await db.ProviderAccounts.SingleAsync(x => x.Id == "account")).ProviderType = CloudProvider.Hetzner; break;
            case "account": registration.ProviderAccountId = "other"; break;
            case "account-disabled": (await db.ProviderAccounts.SingleAsync(x => x.Id == "account")).Enabled = false; break;
            case "provider-image": registration.ProviderImageId = "other"; break;
            case "returned-image": metadata = metadata with { Id = "other" }; break;
            case "manifest": registration.ManifestSha256 = new('b', 64); break;
            case "pending": metadata = metadata with { Status = "pending" }; break;
            case "provider-status": metadata = metadata with { ProviderStatus = "available" }; break;
            case "system": metadata = metadata with { Type = "system" }; break;
            case "os-id": metadata = metadata with { ProviderOsId = 160 }; break;
            case "unknown-family": metadata = metadata with { OsFlavor = null }; break;
            case "architecture": metadata = metadata with { Architecture = "arm64" }; break;
            case "catalog-architecture": metadata = metadata with { ProviderArchitecture = "x86" }; break;
            case "disabled": registration.Enabled = false; break;
            case "unqualified": registration.RuntimeQualified = false; break;
            case "qualification-missing": registration.QualifiedAt = null; break;
            case "future-qualification": registration.QualifiedAt = clock.GetUtcNow().AddDays(1); break;
            case "wrong-source": registration.Source = WorkspaceRecipe.UbuntuSource; break;
            case "region": registration.AllowedRegions = ["other"]; break;
        }
        cloud.ImageOverride = metadata;
        await db.SaveChangesAsync();
        if (change == "organization")
        {
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF");
            await db.Database.ExecuteSqlRawAsync("UPDATE provider_accounts SET organization_id = 'other' WHERE id = 'account'");
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = ON");
        }
        if (change == "image-key")
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE development_workspace_operations SET image_id = {"other"} WHERE id = {op.Id}");
        if (change == "operation-manifest")
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE development_workspace_operations SET image_manifest_sha256 = {new string('b', 64)} WHERE id = {op.Id}");
        await Hop();
        var current = await CurrentOperation(op.Id);
        Assert.Equal(accepted, current.Step == "bootstrap-secret" && current.ErrorCode is null);
        Assert.Empty(cloud.Servers);
    }

    [Theory]
    [InlineData("accepted")]
    [InlineData("flag")]
    [InlineData("metadata")]
    [InlineData("disabled")]
    public async Task VultrCustomSnapshotIsRecheckedBeforeAllocation(string change)
    {
        (await db.ProviderAccounts.SingleAsync(x => x.Id == "account")).ProviderType = CloudProvider.Vultr;
        await db.SaveChangesAsync();
        policy.Images["image"].AllowVultrCustomIso159Snapshot = true;
        var (_, _, op) = await Seed("pending");
        cloud.ImageOverride = new("image-qualified", "available", "snapshot", "x86", "iso",
            new Dictionary<string, string>(), 159, "x64", "complete");
        await Hop("bootstrap-secret");
        var tracked = await db.DevelopmentWorkspaceOperations.SingleAsync(x => x.Id == op.Id);
        tracked.Step = "allocate";
        await db.SaveChangesAsync();
        if (change == "flag") policy.Images["image"].AllowVultrCustomIso159Snapshot = false;
        if (change == "disabled") policy.Images["image"].Enabled = false;
        if (change == "metadata") cloud.ImageOverride = cloud.ImageOverride with { Status = "pending" };
        await Hop();
        var current = await CurrentOperation(op.Id);
        if (change == "accepted")
        {
            Assert.Equal("server-ready", current.Step);
            Assert.Null(current.ErrorCode);
            Assert.Single(cloud.Servers);
        }
        else
        {
            Assert.Equal("workspace_reconciliation_required", current.ErrorCode);
            Assert.Empty(cloud.Servers);
        }
    }
}
