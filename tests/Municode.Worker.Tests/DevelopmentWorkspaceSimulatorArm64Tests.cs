using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Municode.Common.Providers;
using Municode.Common.Providers.Hetzner;
using Municode.Common.Services;

namespace Municode.Worker.Tests.DevelopmentWorkspaces;

// Decision D1: linux/arm64 stock Ubuntu workspaces exist only for a local VPS simulator's Hetzner accounts.
public sealed partial class DevelopmentWorkspaceProcessorTests
{
    private static HetznerOptions SimulatorHetzner() => new()
    {
        SimulatorOnly = true, BaseUrl = "http://192.168.64.1:8080/v1/", ApiToken = HetznerOptions.SimulatorCredential
    };

    private async Task UseSimulatorArm64(HetznerOptions? hetzner = null)
    {
        UseStockUbuntuImage();
        policy.Images["image"].Architecture = WorkspaceArchitecture.SimulatorArm64;
        (await db.ProviderPlans.SingleAsync(x => x.Id == "plan")).BuildPlatform = WorkspaceArchitecture.SimulatorArm64;
        await db.SaveChangesAsync();
        hetznerOptions = hetzner ?? SimulatorHetzner();
        lifecycle = SimulatorLifecycle(hetznerOptions);
        cloud.ImageOverride = new("123", "available", "system", "arm", "ubuntu", new Dictionary<string, string>());
    }

    private DevelopmentWorkspaceService SimulatorLifecycle(HetznerOptions hetzner) =>
        new(db, new IdGenerator(), clock, Options.Create(policy),
            Options.Create(new DevelopmentWorkspaceManagementOptions { ManagementAddresses = workerOptions.ManagementAddresses }),
            Options.Create(hetzner));

    [Fact]
    public async Task SimulatorArm64StockImageIsAcceptedAndRecordedAsArm64()
    {
        await UseSimulatorArm64();
        var (_, vm, operation) = await Seed("pending");
        Assert.Equal(WorkspaceArchitecture.SimulatorArm64, (await CurrentVm(vm.Id)).Architecture);
        await Hop("bootstrap-secret");
        Assert.Null((await CurrentOperation(operation.Id)).ErrorCode);
    }

    [Fact]
    public async Task SimulatorArm64VmIsProvisionedFromTheSimulatorOnlyRecipe()
    {
        await UseSimulatorArm64();
        await Seed("allocate", ephemeral: true);
        await Hop("server-ready");
        await Hop("provision");
        runtime.ProvisionStatuses.Enqueue(new("NotStarted"));
        runtime.ProvisionStatuses.Enqueue(new("Provisioned"));
        await Hop("provision");
        await Hop("bootstrap");
        var (directory, recipe) = Assert.Single(runtime.ProvisionStarts);
        Assert.Equal(WorkspaceRecipe.SimulatorArm64Sha256, recipe);
        Assert.NotEqual(WorkspaceRecipe.Sha256, recipe);
        Assert.Equal(recipe, Convert.ToHexStringLower(SHA256.HashData(
            await File.ReadAllBytesAsync(Path.Combine(directory, "image", "manifest.lock.arm64-sim.json")))));
    }

    // Today's refusal: the image check throws at the pending step, before any provider resource exists.
    private async Task AssertImageRefusedAsToday(string operationId)
    {
        var current = await CurrentOperation(operationId);
        Assert.Equal(("pending", "workspace_reconciliation_required"), (current.Step, current.ErrorCode));
        Assert.Contains(diagnostics.Entries, x => x.Message.Contains("failed at step pending; exception type InvalidOperationException"));
        Assert.Empty(cloud.Servers);
    }

    [Theory]
    [InlineData("not-simulator")]
    [InlineData("invalid-simulator-endpoint")]
    [InlineData("not-hetzner")]
    [InlineData("amd64-vm")]
    [InlineData("snapshot")]
    public async Task Arm64OutsideASimulatorStockImageIsRefusedAsToday(string change)
    {
        await UseSimulatorArm64();
        var (_, vm, operation) = await Seed("pending");
        switch (change)
        {
            case "not-simulator": hetznerOptions = new(); break;
            case "invalid-simulator-endpoint": hetznerOptions = new() { SimulatorOnly = true }; break;
            case "not-hetzner":
                (await db.ProviderAccounts.SingleAsync(x => x.Id == "account")).ProviderType = CloudProvider.DigitalOcean;
                break;
            case "amd64-vm":
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE development_workspace_vms SET architecture = {WorkspaceArchitecture.Amd64} WHERE id = {vm.Id}");
                break;
            case "snapshot":
                policy.Images["image"].Source = WorkspaceRecipe.SnapshotSource;
                cloud.ImageOverride = cloud.ImageOverride! with { Type = "snapshot" };
                break;
        }
        await db.SaveChangesAsync();
        await Hop();
        await AssertImageRefusedAsToday(operation.Id);
    }

    [Fact]
    public async Task Amd64StockImageWithAnArmProviderImageIsRefusedAsToday()
    {
        UseStockUbuntuImage();
        hetznerOptions = SimulatorHetzner();
        lifecycle = SimulatorLifecycle(hetznerOptions);
        var (_, _, operation) = await Seed("pending");
        cloud.ImageOverride = new("123", "available", "system", "arm", "ubuntu", new Dictionary<string, string>());
        await Hop();
        await AssertImageRefusedAsToday(operation.Id);
    }

    [Fact]
    public void RecipeAppliesTheSimulatorLockOnlyToArm64StockImages()
    {
        var options = new DevelopmentWorkspaceOptions
        {
            Images = new()
            {
                ["arm"] = new() { Source = WorkspaceRecipe.UbuntuSource, Architecture = WorkspaceArchitecture.SimulatorArm64 },
                ["amd"] = new() { Source = WorkspaceRecipe.UbuntuSource },
                ["snapshot"] = new() { Source = WorkspaceRecipe.SnapshotSource, Architecture = WorkspaceArchitecture.SimulatorArm64,
                    ManifestSha256 = new('a', 64) }
            }
        };
        WorkspaceRecipe.Apply(options);
        Assert.Equal(WorkspaceRecipe.SimulatorArm64Sha256, options.Images["arm"].ManifestSha256);
        Assert.Equal(WorkspaceRecipe.Sha256, options.Images["amd"].ManifestSha256);
        Assert.Equal(new string('a', 64), options.Images["snapshot"].ManifestSha256);
        Assert.DoesNotContain(options.Images["arm"].Agents, x => x.Id is "antigravity" or "muse");
        Assert.Contains(options.Images["amd"].Agents, x => x.Id == "antigravity");
    }

    [Theory]
    [InlineData("not-simulator")]
    [InlineData("not-hetzner")]
    public async Task Arm64SelectionRequiresASimulatorStockImageAndAnArm64HetznerPlan(string change)
    {
        await UseSimulatorArm64();
        switch (change)
        {
            case "not-simulator": lifecycle = SimulatorLifecycle(new HetznerOptions()); break;
            case "snapshot": policy.Images["image"].Source = WorkspaceRecipe.SnapshotSource; break;
            case "amd64-plan":
                (await db.ProviderPlans.SingleAsync(x => x.Id == "plan")).BuildPlatform = WorkspaceArchitecture.Amd64;
                break;
            case "not-hetzner":
                (await db.ProviderAccounts.SingleAsync(x => x.Id == "account")).ProviderType = CloudProvider.DigitalOcean;
                break;
        }
        await db.SaveChangesAsync();
        var error = await Assert.ThrowsAsync<DevelopmentWorkspaceException>(() => Seed("pending"));
        Assert.Contains(error.Code, new[] { "workspace_image_invalid", "workspace_plan_invalid" });
    }
}
