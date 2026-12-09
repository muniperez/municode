namespace Municode.Common.Contracts;

public sealed record BootstrapStatusResponse(string State, DateTimeOffset? ExpiresAt);

public sealed record CompleteSetupRequest(
    string SetupToken,
    string Email,
    string Password,
    string? DisplayName,
    string OrganizationName,
    string? OrganizationSlug);

public sealed record BootstrapResult(
    string InstallationId,
    string OperationId,
    string State,
    string? UserId = null,
    string? OrganizationId = null,
    DateTimeOffset? CompletedAt = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? RecoveryCode = null);
