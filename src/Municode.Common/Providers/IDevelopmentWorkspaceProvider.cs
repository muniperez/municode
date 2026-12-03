namespace Municode.Common.Providers;

public sealed record WorkspaceCloudAction(
    string Resource, string Id, string Status, string? ErrorCode = null, string? FailureType = null,
    string? FailureStage = null, int? FailureExitCode = null, string? FailureCategory = null);

public static class WorkspaceProviderDiagnostics
{
    private static readonly HashSet<string> ActionErrorCodes = new(StringComparer.Ordinal)
    {
        "action_failed", "driver_error", "invalid_input", "locked", "not_found",
        "resource_in_use", "server_error", "unsupported_operation", "volume_busy"
    };

    private static readonly HashSet<string> FailureTypes = new(StringComparer.Ordinal)
    {
        "driver_error", "lima_address_unavailable", "lima_cleanup_required", "lima_driver_error",
        "lima_inspect_failed", "lima_ownership", "lima_process_failed", "lima_process_start_failed",
        "lima_process_timeout", "lima_snapshot_unavailable", "lima_unsupported", "os_error", "unexpected"
    };

    private static readonly HashSet<string> FailureStages = new(StringComparer.Ordinal)
    {
        "limactl_create", "limactl_start", "limactl_stop", "limactl_delete", "limactl_list",
        "limactl_info", "limactl_shell", "limactl_copy", "lima_other"
    };

    private static readonly HashSet<string> FailureCategories = new(StringComparer.Ordinal)
    {
        "disk_full", "memory_pressure", "insufficient_memory", "insufficient_cpu",
        "host_permission_denied", "port_conflict", "network_failure", "virtualization_unavailable",
        "vz_error", "image_download_failed", "image_verification_failed", "image_unavailable",
        "dependency_missing", "socket_path_too_long", "instance_name_collision",
        "unsupported_architecture", "unsupported_vm_type", "invalid_configuration", "startup_timeout"
    };

    public static string? SafeActionErrorCode(string? code) =>
        code is null ? null : ActionErrorCodes.Contains(code) ? code : "other";

    public static string? SafeFailureType(string? type) =>
        type is null ? null : FailureTypes.Contains(type) ? type : "other";

    public static string? SafeFailureStage(string? stage) =>
        stage is null ? null : FailureStages.Contains(stage) ? stage : "other";

    public static int? SafeFailureExitCode(int? exitCode) =>
        exitCode is >= -255 and <= 255 ? exitCode : null;

    public static string? SafeFailureCategory(string? category) =>
        category is null ? null : FailureCategories.Contains(category) ? category : "other";
}

public sealed record WorkspaceCloudServer(
    string Id, string Name, string Status, string Region, string Sku, string ImageId,
    string? Ipv4, string? PrimaryIpId, IReadOnlyDictionary<string, string> Labels,
    IReadOnlyList<string>? FirewallIds = null, bool FirewallsApplied = false);

public sealed record WorkspaceCloudVolume(
    string Id, string Name, int SizeGb, string Region, string? ServerId,
    string? Filesystem, string Device, IReadOnlyDictionary<string, string> Labels);

public sealed record WorkspaceCloudImage(
    string Id, string Status, string Type, string Architecture, string? OsFlavor,
    IReadOnlyDictionary<string, string> Labels, int? ProviderOsId = null, string? ProviderArchitecture = null,
    string? ProviderStatus = null);

// AttachedServerIds is null when the provider cannot name every attachment (for example a label selector).
public sealed record WorkspaceCloudFirewall(
    string Id, string Name, int AttachedServers, IReadOnlyDictionary<string, string> Labels,
    IReadOnlyList<string>? AttachedServerIds = null);

/// <summary>A workspace firewall still lists attached servers; ServerIds is null when they cannot all be named.</summary>
public sealed class WorkspaceFirewallAttachedException(IReadOnlyList<string>? serverIds)
    : InvalidOperationException("Workspace firewall still protects a server.")
{
    public IReadOnlyList<string>? ServerIds { get; } = serverIds;
}

public sealed record WorkspaceCloudAllocation(WorkspaceCloudServer Server, WorkspaceCloudAction Action);
public sealed record WorkspaceCloudVolumeAllocation(
    WorkspaceCloudVolume Volume, WorkspaceCloudAction? Action, IReadOnlyList<WorkspaceCloudAction> NextActions);

public sealed record WorkspaceCloudCreate(
    string Name, string Sku, string Region, string ImageId, string UserData,
    string FirewallId, IReadOnlyDictionary<string, string> Labels);

public interface IDevelopmentWorkspaceProvider
{
    Task<IReadOnlyList<WorkspaceCloudServer>> FindWorkspaceServersAsync(IReadOnlyDictionary<string, string> labels, CancellationToken ct);
    Task<WorkspaceCloudServer?> GetWorkspaceServerAsync(string id, CancellationToken ct);
    Task<WorkspaceCloudAllocation> CreateWorkspaceServerAsync(WorkspaceCloudCreate request, CancellationToken ct);
    Task<WorkspaceCloudAction?> DeleteWorkspaceServerAsync(string id, IReadOnlyDictionary<string, string> labels, CancellationToken ct);
    Task SecureWorkspacePrimaryIpAsync(WorkspaceCloudServer server, IReadOnlyDictionary<string, string> labels, CancellationToken ct);
    Task DeleteWorkspacePrimaryIpAsync(string id, IReadOnlyDictionary<string, string> labels, CancellationToken ct);
    Task<WorkspaceCloudImage?> GetWorkspaceImageAsync(string id, CancellationToken ct);
    Task<WorkspaceCloudAction> GetWorkspaceActionAsync(string resource, string id, CancellationToken ct);
    Task<IReadOnlyList<WorkspaceCloudVolume>> FindWorkspaceVolumesAsync(IReadOnlyDictionary<string, string> labels, CancellationToken ct);
    Task<WorkspaceCloudVolume?> GetWorkspaceVolumeAsync(string id, CancellationToken ct);
    Task DeleteWorkspaceVolumeAsync(string id, IReadOnlyDictionary<string, string> labels, CancellationToken ct);
    Task<WorkspaceCloudVolumeAllocation> CreateWorkspaceVolumeAsync(string name, int sizeGb, string region, IReadOnlyDictionary<string, string> labels, CancellationToken ct);
    Task<WorkspaceCloudAction?> AttachWorkspaceVolumeAsync(string id, string serverId, IReadOnlyDictionary<string, string> labels, CancellationToken ct);
    Task<WorkspaceCloudAction?> DetachWorkspaceVolumeAsync(string id, string serverId, IReadOnlyDictionary<string, string> labels, CancellationToken ct);
    Task<IReadOnlyList<WorkspaceCloudFirewall>> FindWorkspaceFirewallsAsync(IReadOnlyDictionary<string, string> labels, CancellationToken ct);
    Task<WorkspaceCloudFirewall> CreateWorkspaceFirewallAsync(string name, IReadOnlyList<string> managementAddresses, IReadOnlyDictionary<string, string> labels, CancellationToken ct);
    Task DeleteWorkspaceFirewallAsync(string id, IReadOnlyDictionary<string, string> labels, CancellationToken ct);

    /// <summary>
    /// Converges an owned firewall to exactly the management SSH rules. Providers that create rules
    /// atomically with the firewall need nothing; others repair a partly created firewall on retry.
    /// </summary>
    Task EnsureWorkspaceFirewallRulesAsync(string id, IReadOnlyList<string> managementAddresses,
        IReadOnlyDictionary<string, string> labels, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Name of the attached volume under <c>/dev/disk/by-id</c> inside the guest.</summary>
    string GetWorkspaceVolumeDeviceId(WorkspaceCloudVolume volume) => "scsi-0HC_Volume_" + volume.Id;

    /// <summary>True when new volumes arrive without a filesystem and the guest must create ext4 once.</summary>
    bool WorkspaceVolumesFormatInGuest => false;
}

public static class WorkspaceOwnership
{
    public const string Manager = "municode";

    /// <summary>Permanent volume deletion needs the complete retained-volume identity, never a partial match.</summary>
    public static void RequireRetainedVolumeLabels(IReadOnlyDictionary<string, string> labels)
    {
        if (!labels.TryGetValue("managed-by", out var manager) || manager != Manager
            || !labels.TryGetValue("kind", out var kind) || kind != "primary"
            || !labels.ContainsKey("workspace") || !labels.ContainsKey("organization"))
            throw new InvalidOperationException("Complete retained workspace ownership labels are required.");
    }

    private static readonly System.Text.RegularExpressions.Regex Label =
        new("^[a-zA-Z0-9][a-zA-Z0-9_.-]{0,62}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static void Require(IReadOnlyDictionary<string, string> actual, IReadOnlyDictionary<string, string> expected)
    {
        Validate(expected);
        if (!expected.All(pair => actual.TryGetValue(pair.Key, out var value) && value == pair.Value))
            throw new InvalidOperationException("Workspace provider ownership does not match the recorded resource identity.");
    }

    public static void RequireManagementAddresses(IReadOnlyList<string> managementAddresses)
    {
        if (managementAddresses.Count is < 1 or > 8 || managementAddresses.Any(address =>
            !System.Net.IPAddress.TryParse(address.Split('/')[0], out var ip) ||
            address != ip + (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? "/32" : "/128") ||
            System.Net.IPAddress.IsLoopback(ip) || ip.Equals(System.Net.IPAddress.Any) || ip.Equals(System.Net.IPAddress.IPv6Any)))
            throw new ArgumentException("Workspace management rules require explicit control-plane host CIDRs.");
    }

    /// <summary>Stable digest of an ownership label set, for providers without key/value labels.</summary>
    public static string Digest(IReadOnlyDictionary<string, string> labels)
    {
        Validate(labels);
        var canonical = string.Concat(labels.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value + "\n"));
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(canonical)))[..40];
    }

    public static bool Matches(IReadOnlyDictionary<string, string> actual, IReadOnlyDictionary<string, string> expected) =>
        expected.All(pair => actual.TryGetValue(pair.Key, out var value) && value == pair.Value);

    public static void Validate(IReadOnlyDictionary<string, string> labels)
    {
        if (labels.Count < 4 || !labels.TryGetValue("managed-by", out var product) || product != Manager ||
            !labels.ContainsKey("organization") || !labels.ContainsKey("workspace") ||
            labels.Any(pair => !Label.IsMatch(pair.Key) || !Label.IsMatch(pair.Value)))
            throw new ArgumentException("Explicit workspace ownership labels are required.");
    }
}
