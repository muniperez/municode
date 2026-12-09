using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Municode.Common.Contracts;
using Municode.Common.Models;
using Municode.Common.Providers;
using Municode.Common.Providers.Hetzner;

namespace Municode.Common.Services;

public sealed partial class DevelopmentWorkspaceService
{
    public async Task<WorkspaceSelections> GetSelectionsAsync(
        string organizationId, string? workspaceId, CancellationToken ct)
    {
        ValidateText(organizationId, 128);
        DevelopmentWorkspace? workspace = null;
        if (workspaceId is not null)
        {
            ValidateText(workspaceId, 128);
            workspace = await db.DevelopmentWorkspaces.AsNoTracking()
                .SingleOrDefaultAsync(x => x.OrganizationId == organizationId && x.Id == workspaceId, ct)
                ?? throw Invalid("workspace_not_found", "Workspace was not found.");
        }

        try { ValidatePolicy(); ValidateManagementAddresses(); }
        catch (DevelopmentWorkspaceException error)
            when (error.Code is "workspace_policy_invalid" or "workspace_management_addresses_missing")
        {
            return new(false, error.Message, []);
        }

        // Project only public catalog metadata; discovery never resolves provider credentials.
        var plans = await db.ProviderPlans.AsNoTracking()
            .Where(x => x.OrganizationId == organizationId && x.ProviderAccount.OrganizationId == organizationId)
            .Select(x => new SelectionPlan(x.Id, x.Name, x.OrganizationId, x.ProviderAccountId,
                x.Region, x.Sku, x.BuildPlatform, x.Enabled, x.ProviderAccount.Name,
                x.ProviderAccount.OrganizationId, x.ProviderAccount.Enabled, x.ProviderAccount.ProviderType))
            .ToListAsync(ct);
        var selections = new List<WorkspaceSelectionOption>();
        foreach (var (imageId, image) in Policy.Images.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            if (!ValidText(imageId, 128) || !EligibleImage(image, forNewWorkspace: workspace is null)) continue;
            foreach (var (profileId, profile) in Policy.Profiles.OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                if (!ValidText(profileId, 32)) continue;
                foreach (var plan in plans.OrderBy(x => x.Id, StringComparer.Ordinal))
                {
                    if (!ValidText(plan.Id, 128) || !EligibleProfile(profile, plan.Id)
                        || !EligiblePlan(organizationId, image, profile, plan)
                        || workspace is not null && !MatchesPlacement(workspace, plan.ProviderAccountId, plan.Region))
                        continue;
                    selections.Add(new(imageId, string.IsNullOrWhiteSpace(image.DisplayName) ? imageId : image.DisplayName.Trim(),
                        profileId, plan.Id, plan.Name, plan.ProviderAccountName, plan.Region, plan.Sku,
                        profile.CpuCount, profile.MemoryGiB, profile.ComputeHourlyRate,
                        workspace is null && profile.DefaultPlanIdsForNewWorkspaces.Contains(plan.Id, StringComparer.Ordinal),
                        ImageAgents(image), profile.DiskGiB > 0 ? profile.DiskGiB : null));
                }
            }
        }
        var selectablePlanIds = selections.Select(x => x.PlanId).ToHashSet(StringComparer.Ordinal);
        var unavailablePlans = plans
            .Where(plan => plan.Enabled && plan.AccountEnabled && plan.OrganizationId == organizationId
                && plan.AccountOrganizationId == organizationId && !selectablePlanIds.Contains(plan.Id))
            .OrderBy(plan => plan.Name, StringComparer.Ordinal)
            .Select(plan => new WorkspaceUnavailablePlan(plan.Id, plan.Name, plan.ProviderAccountName,
                plan.Region, plan.Sku, PlanUnavailableReason(plan, workspace, workspace is null)))
            .ToArray();
        var missing = selections.Count == 0
            ? await MissingConfigurationAsync(organizationId, plans, forNewWorkspace: workspace is null, ct)
            : null;
        return new(true, null, selections, Policy.Currency, Policy.VolumeMonthlyRatePerGb, missing, unavailablePlans);
    }

    private string PlanUnavailableReason(
        SelectionPlan plan, DevelopmentWorkspace? workspace, bool forNewWorkspace)
    {
        if (plan.ProviderType is not (CloudProvider.Hetzner or CloudProvider.DigitalOcean or CloudProvider.Vultr)
            || plan.BuildPlatform != WorkspaceArchitecture.Amd64 && !SimulatorArm64Plan(plan))
            return "Only enabled Hetzner, DigitalOcean, or Vultr linux/amd64 plans are supported.";
        if (workspace is not null && !MatchesPlacement(workspace, plan.ProviderAccountId, plan.Region))
            return "This workspace is pinned to a different provider account or region.";

        var images = Policy.Images
            .Where(x => ValidText(x.Key, 128) && EligibleImageMetadata(x.Value, forNewWorkspace))
            .Select(x => x.Value)
            .Where(image => image.ProviderAccountId == plan.ProviderAccountId && image.Architecture == plan.BuildPlatform)
            .ToList();
        if (images.Count == 0)
            return forNewWorkspace
                ? "No runtime-qualified image approved for new workspaces is configured for this provider account."
                : "No enabled runtime-qualified image is configured for this provider account.";

        var regionalImages = images.Where(image => image.AllowedRegions.Contains(plan.Region, StringComparer.Ordinal)).ToList();
        if (regionalImages.Count == 0)
            return "No runtime-qualified image allows this plan's region.";

        var profiles = Policy.Profiles
            .Where(x => ValidText(x.Key, 32) && x.Value.AllowedPlanIds.Contains(plan.Id, StringComparer.Ordinal))
            .Select(x => x.Value)
            .ToList();
        if (profiles.Count == 0)
            return "No workspace profile allows this plan ID; add the plan to a profile's AllowedPlanIds.";
        if (!profiles.Any(profile => profile.MemoryGiB is 8 or 16))
            return "A workspace profile for this plan must use an 8 or 16 GiB size.";
        if (!profiles.Any(profile => profile.CpuCount > 0))
            return "A workspace profile for this plan must specify at least one vCPU.";
        if (!profiles.Any(profile => profile.ComputeHourlyRate > 0))
            return "A workspace profile for this plan must specify a positive compute hourly rate.";
        if (!profiles.Any(profile => profile.AllowedSkus.Contains(plan.Sku, StringComparer.Ordinal)))
            return "No workspace profile allows this plan's server type; add its SKU to AllowedSkus.";
        if (!profiles.Any(profile => profile.AllowedRegions.Contains(plan.Region, StringComparer.Ordinal)))
            return "No workspace profile allows this plan's region; add it to AllowedRegions.";
        if (!profiles.Any(profile => EligibleProfile(profile, plan.Id)
                && profile.AllowedSkus.Contains(plan.Sku, StringComparer.Ordinal)
                && profile.AllowedRegions.Contains(plan.Region, StringComparer.Ordinal)))
            return $"No compatible image and profile are configured for this plan under {DevelopmentWorkspaceOptions.SectionName}.";
        if (regionalImages.Any(image => image.IsStockUbuntu()
                && !ValidStockUbuntuProviderImageId(image.ProviderImageId, plan.ProviderType)))
            return "The stock Ubuntu image needs a canonical positive numeric provider image ID for this provider.";
        if (regionalImages.Any(image => string.IsNullOrWhiteSpace(image.ProviderImageId)))
            return "The qualified image needs a provider image ID in DevelopmentWorkspaces:Images.";

        return $"No compatible image and profile are configured for this plan under {DevelopmentWorkspaceOptions.SectionName}.";
    }

    // Explains the first missing prerequisite for an empty catalog. Only public catalog metadata is consulted.
    private async Task<string> MissingConfigurationAsync(string organizationId, IReadOnlyList<SelectionPlan> plans,
        bool forNewWorkspace, CancellationToken ct)
    {
        const string section = DevelopmentWorkspaceOptions.SectionName + ":";
        var accounts = await db.ProviderAccounts.AsNoTracking()
            .Where(x => x.OrganizationId == organizationId && x.Enabled)
            .Select(x => x.Id).ToListAsync(ct);
        if (accounts.Count == 0)
            return "Add an enabled cloud provider account for this organization under Providers.";
        var enabledPlans = plans.Where(x => x.Enabled && x.AccountEnabled && x.OrganizationId == organizationId
            && x.AccountOrganizationId == organizationId).ToList();
        if (enabledPlans.Count == 0)
            return "Create an enabled provider plan (region and server type) under Providers.";
        var images = Policy.Images.Where(x => ValidText(x.Key, 128) && EligibleImage(x.Value, forNewWorkspace)).ToList();
        if (images.Count == 0)
            return forNewWorkspace
                ? $"Ask an operator to register a runtime-qualified T3 Connect image under {section}Images in the deployment policy."
                : $"Ask an operator to register a runtime-qualified image under {section}Images in the deployment policy.";
        var ownImages = images.Where(x => accounts.Contains(x.Value.ProviderAccountId, StringComparer.Ordinal)).ToList();
        if (ownImages.Count == 0)
            return $"No qualified image belongs to this organization's provider accounts; ask an operator to set an image's ProviderAccountId under {section}Images.";
        if (!ownImages.Any(image => enabledPlans.Any(plan => plan.ProviderAccountId == image.Value.ProviderAccountId
                && WorkspaceArchitecture.PlanMatches(image.Value, plan.BuildPlatform, plan.ProviderType, Hetzner)
                && image.Value.AllowedRegions.Contains(plan.Region, StringComparer.Ordinal))))
            return "No enabled linux/amd64 plan uses the same provider account and an allowed region as a qualified image; update the plan or the image's AllowedRegions.";
        if (Policy.Profiles.Count == 0)
            return $"Ask an operator to define a workspace size under {section}Profiles in the deployment policy.";
        if (!forNewWorkspace)
            return $"No workspace size allows an enabled plan in this workspace's provider account and region; ask an operator to update {section}Profiles.";
        return $"No workspace size allows an enabled plan; ask an operator to add the plan's ID, server type and region to a profile's AllowedPlanIds, AllowedSkus and AllowedRegions under {section}Profiles.";
    }

    private bool EligibleImage(DevelopmentWorkspaceImage image, bool forNewWorkspace) =>
        EligibleImageMetadata(image, forNewWorkspace) && !string.IsNullOrWhiteSpace(image.ProviderImageId);

    private bool EligibleImageMetadata(DevelopmentWorkspaceImage image, bool forNewWorkspace) =>
        image.Enabled && image.HasKnownSource() && image.RuntimeQualified && image.QualifiedAt is not null && image.QualifiedAt <= Now
        && (!image.AllowVultrCustomIso159Snapshot || image.Source == WorkspaceRecipe.SnapshotSource)
        && Sha(image.ManifestSha256, 64)
        && WorkspaceArchitecture.Supported(image, Hetzner) && image.HasSupportedT3Protocol()
        && (!forNewWorkspace || image.T3ConnectForNewWorkspaces);

    private static DevelopmentWorkspaceAgentResponse[]? ImageAgents(DevelopmentWorkspaceImage? image)
    {
        var agents = (image?.Agents ?? []).Where(x => ValidText(x.Id, 64) && ValidText(x.Name, 128) && ValidText(x.Version, 128))
            .Select(x => new DevelopmentWorkspaceAgentResponse(x.Id.Trim(), x.Name.Trim(), x.Version.Trim())).ToArray();
        return agents.Length == 0 ? null : agents;
    }

    private static bool EligibleProfile(DevelopmentWorkspaceProfile profile, string planId) =>
        profile.MemoryGiB is 8 or 16 && profile.CpuCount > 0 && profile.ComputeHourlyRate > 0
        && profile.AllowedPlanIds.Contains(planId, StringComparer.Ordinal);

    private HetznerOptions? Hetzner => hetzner?.Value;

    // An arm64 plan is only meaningful for a simulator installation's Hetzner accounts (decision D1).
    private bool SimulatorArm64Plan(SelectionPlan plan) =>
        plan.BuildPlatform == WorkspaceArchitecture.SimulatorArm64 && plan.ProviderType == CloudProvider.Hetzner
        && WorkspaceArchitecture.SimulatorEnabled(Hetzner);

    private bool EligiblePlan(string organizationId, DevelopmentWorkspaceImage image,
        DevelopmentWorkspaceProfile profile, SelectionPlan plan) =>
        plan.OrganizationId == organizationId && plan.Enabled && plan.AccountEnabled
        && plan.ProviderType is CloudProvider.Hetzner or CloudProvider.DigitalOcean or CloudProvider.Vultr && plan.AccountOrganizationId == organizationId
        && WorkspaceArchitecture.PlanMatches(image, plan.BuildPlatform, plan.ProviderType, Hetzner)
        && image.ProviderAccountId == plan.ProviderAccountId
        && (!image.AllowVultrCustomIso159Snapshot || plan.ProviderType == CloudProvider.Vultr)
        && (!image.IsStockUbuntu() || ValidStockUbuntuProviderImageId(image.ProviderImageId, plan.ProviderType))
        && image.AllowedRegions.Contains(plan.Region, StringComparer.Ordinal)
        && profile.AllowedSkus.Contains(plan.Sku, StringComparer.Ordinal)
        && profile.AllowedRegions.Contains(plan.Region, StringComparer.Ordinal);

    private static bool ValidStockUbuntuProviderImageId(string? imageId, CloudProvider provider)
    {
        if (imageId is null || !long.TryParse(imageId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            return false;
        if (!string.Equals(id.ToString(CultureInfo.InvariantCulture), imageId, StringComparison.Ordinal))
            return false;
        return provider != CloudProvider.Vultr
            || imageId.Length <= 9 && int.TryParse(imageId, NumberStyles.None, CultureInfo.InvariantCulture, out _);
    }

    private static bool MatchesPlacement(DevelopmentWorkspace workspace, string providerAccountId, string region) =>
        workspace.ProviderAccountId == providerAccountId && workspace.Region == region;

    private sealed record SelectionPlan(
        string Id, string Name, string OrganizationId, string ProviderAccountId, string Region, string Sku,
        string BuildPlatform, bool Enabled, string ProviderAccountName, string AccountOrganizationId,
        bool AccountEnabled, CloudProvider ProviderType);
}
