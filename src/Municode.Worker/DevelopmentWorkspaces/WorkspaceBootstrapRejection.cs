using System.Text.Json;

namespace Municode.Worker.DevelopmentWorkspaces;

internal sealed record WorkspaceBootstrapDiagnostic(
    string Stage, string FailureType, string? Tool, string? ToolAction, int? ExitCode, int? Errno,
    string? ReasonCode);

internal sealed record WorkspaceBootstrapRejection(
    WorkspaceBootstrapDiagnostic Diagnostic, WorkspaceBootstrapDiagnostic? Supervisor, DateTimeOffset CapturedAt)
{
    public string Summary => $"Bootstrap refused: stage {Diagnostic.Stage}; failure {Diagnostic.FailureType}" +
        Format(Diagnostic) + (Supervisor is null ? "" :
            $"; supervisor stage {Supervisor.Stage}; failure {Supervisor.FailureType}" +
            $"; reason {Supervisor.ReasonCode ?? "unrecognized_runtime_rejection"}" + Format(Supervisor)) + ".";

    private static string Format(WorkspaceBootstrapDiagnostic detail) =>
        (detail.Tool is null ? "" : $"; tool {detail.Tool}") +
        (detail.ToolAction is null ? "" : $" {detail.ToolAction}") +
        (detail.ExitCode is null ? "" : $"; exit {detail.ExitCode}") +
        (detail.Errno is null ? "" : $"; errno {detail.Errno}");

    private static readonly string[] BootstrapStages = ["configuration", "image", "supervisor-start",
        "supervisor-action", "git-config", "t3-start", "t3-readiness", "t3-enable", "enrollment"];
    private static readonly string[] SupervisorStages = ["request", "git-preflight", "freeze-guard",
        "idle-before-freeze", "kernel-freeze", "idle-after-freeze", "t3-snapshot", "stop-services",
        "idle-after-stop", "t3-final-snapshot", "remount-readonly", "verify-fence", "git-inspect",
        "git-reinspect", "resume", "cancel-drain", "scratch-suspend", "scratch-unmount"];
    private static readonly string[] FailureTypes = ["blocked", "tool_exit", "tool_timeout",
        "permission_denied", "file_missing", "filesystem_error", "sqlite_error", "missing_field",
        "invalid_type", "invalid_value", "missing_attribute", "adapter_error"];
    private static readonly string[] Tools = ["systemctl", "mount", "findmnt", "umount", "git", "runuser", "age"];
    private static readonly string[] Actions = ["show", "stop", "start", "freeze", "thaw"];
    private static readonly string[] SupervisorReasons = ["checkout_mount_missing", "checkout_mount_unsafe",
        "filesystem_readonly_failed", "git_no_registered_checkouts", "git_checkout_outside_workspace",
        "git_checkout_symlink", "git_origin_changed", "git_branch_changed", "runtime_identity_stale",
        "systemctl_failed", "mount_failed", "findmnt_failed", "umount_failed", "git_failed",
        "runuser_failed", "runtime_adapter_failed", "unrecognized_runtime_rejection"];

    internal static bool IsSuccess(JsonElement response) => Property(response, "ok").ValueKind == JsonValueKind.True;

    internal static WorkspaceBootstrapRejection Capture(JsonElement response, DateTimeOffset now)
    {
        var detail = Property(response, "diagnostic");
        var diagnostic = Read(detail, BootstrapStages, true);
        var nested = Property(detail, "supervisor");
        return new(diagnostic, nested.ValueKind == JsonValueKind.Object
            ? Read(nested, SupervisorStages, false) : null, now);
    }

    private static WorkspaceBootstrapDiagnostic Read(JsonElement value, string[] stages, bool bootstrap)
    {
        var stage = Allowed(value, "stage", stages) ?? "unknown";
        var failure = Allowed(value, "failureType", FailureTypes) ??
            (bootstrap && stage == "enrollment" && Text(value, "failureType") == "enrollment_ambiguous"
                ? "enrollment_ambiguous" : "unknown");
        return new(stage, failure, Allowed(value, "tool", Tools), Allowed(value, "toolAction", Actions),
            Number(value, "exitCode", -255, 255), Number(value, "errno", 1, 4095),
            bootstrap ? null : Allowed(value, "reasonCode", SupervisorReasons) ?? "unrecognized_runtime_rejection");
    }

    private static JsonElement Property(JsonElement value, string name)
    {
        if (value.ValueKind != JsonValueKind.Object) return default;
        var result = default(JsonElement);
        var count = 0;
        foreach (var property in value.EnumerateObject())
            if (property.NameEquals(name)) { result = property.Value; count++; }
        return count == 1 ? result : default;
    }

    private static string? Text(JsonElement value, string name)
    {
        var item = Property(value, name);
        return item.ValueKind == JsonValueKind.String && item.GetString() is { Length: <= 256 } text ? text : null;
    }

    private static string? Allowed(JsonElement value, string name, string[] values) =>
        Text(value, name) is { } text && values.Contains(text, StringComparer.Ordinal) ? text : null;

    private static int? Number(JsonElement value, string name, int min, int max)
    {
        var item = Property(value, name);
        return item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var number) &&
            number >= min && number <= max ? number : null;
    }
}
