using Municode.Common.Providers;
using Municode.Common.Providers.Hetzner;

namespace Municode.Common.Services;

/// <summary>
/// Workspace architectures. Qualified, signed and snapshot paths are linux/amd64 only; linux/arm64 is accepted
/// solely for stock Ubuntu images on Hetzner accounts of a local VPS simulator installation (decision D1),
/// which provisions them from the unqualified simulator-only recipe.
/// </summary>
public static class WorkspaceArchitecture
{
    public const string Amd64 = "linux/amd64";
    public const string SimulatorArm64 = "linux/arm64";

    /// <summary>True only for installer-generated simulator configuration with a valid simulator endpoint.</summary>
    public static bool SimulatorEnabled(HetznerOptions? hetzner) =>
        hetzner is { SimulatorOnly: true } && hetzner.ValidateEndpoint() is null;

    public static bool IsSimulatorArm64(this DevelopmentWorkspaceImage image, HetznerOptions? hetzner) =>
        image.Architecture == SimulatorArm64 && image.IsStockUbuntu() && SimulatorEnabled(hetzner);

    /// <summary>The image architecture is supported: amd64 always, arm64 only as a simulator stock image.</summary>
    public static bool Supported(DevelopmentWorkspaceImage image, HetznerOptions? hetzner) =>
        image.Architecture == Amd64 || image.IsSimulatorArm64(hetzner);

    /// <summary>A plan matches an image when it builds for the same architecture; arm64 only on Hetzner.</summary>
    public static bool PlanMatches(DevelopmentWorkspaceImage image, string buildPlatform, CloudProvider provider,
        HetznerOptions? hetzner) =>
        buildPlatform == image.Architecture
        && (image.Architecture == Amd64 || provider == CloudProvider.Hetzner && image.IsSimulatorArm64(hetzner));

    /// <summary>Hetzner's architecture name for a workspace architecture.</summary>
    public static string ProviderArchitecture(string architecture) => architecture == SimulatorArm64 ? "arm" : "x86";
}
