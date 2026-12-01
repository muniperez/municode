using System.Net;
using System.Text.Json;
using Municode.Common.Providers.Common;

namespace Municode.Common.Providers.DigitalOcean;

public sealed class DigitalOceanWorkspaceApiException : ProviderApiException
{
    public const string Unknown = "unknown";
    public const string Unprocessable = "unprocessable_entity";
    public const string InvalidImage = "unprocessable_entity_invalid_image";
    public const string Forbidden = "forbidden";
    public const string ForbiddenAccess = "forbidden_access";

    public string Reason { get; }

    private DigitalOceanWorkspaceApiException(HttpStatusCode status, string reason)
        : base(Describe((int)status, reason)!, status, CloudProvider.DigitalOcean) => Reason = reason;

    public static string? Describe(int status, string? reason)
    {
        if (status is < 100 or > 999) return null;
        var detail = (status, reason) switch
        {
            (422, InvalidImage) => "Provider code unprocessable_entity: You specified an invalid image for Droplet creation. Check image, size and region compatibility in the DigitalOcean Console.",
            (422, Unprocessable) => "Provider code unprocessable_entity; the provider message was not recognized.",
            (403, ForbiddenAccess) => "Provider code forbidden: You do not have access for the attempted action.",
            (403, Forbidden) => "Provider code forbidden; the provider message was not recognized.",
            (_, Unknown) => "Provider code and message were not recognized.",
            _ => null
        };
        return detail is null ? null :
            $"DigitalOcean workspace request failed with HTTP {status}. {detail} Check the DigitalOcean Console or contact support; reconcile resources before retrying.";
    }

    internal static async Task<DigitalOceanWorkspaceApiException> FromResponseAsync(
        HttpResponseMessage response, string? token, CancellationToken ct)
    {
        const int maxBytes = 8192;
        var reason = Unknown;
        try
        {
            if (response.Content.Headers.ContentLength is > maxBytes) return new(response.StatusCode, reason);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var bytes = new byte[maxBytes + 1];
            var length = 0;
            while (length < bytes.Length)
            {
                var read = await stream.ReadAsync(bytes.AsMemory(length), timeout.Token);
                if (read == 0) break;
                length += read;
            }
            if (length <= maxBytes)
            {
                using var document = JsonDocument.Parse(bytes.AsMemory(0, length));
                if (TryUniqueString(document.RootElement, "id", out var id)
                    && TryUniqueString(document.RootElement, "message", out var message))
                {
                    id = TokenRedactor.Redact(id, token);
                    message = TokenRedactor.Redact(message, token);
                    reason = (response.StatusCode, id, message) switch
                    {
                        (HttpStatusCode.UnprocessableEntity, Unprocessable, "You specified an invalid image for Droplet creation.") => InvalidImage,
                        (HttpStatusCode.UnprocessableEntity, Unprocessable, _) => Unprocessable,
                        (HttpStatusCode.Forbidden, Forbidden, "You do not have access for the attempted action.") => ForbiddenAccess,
                        (HttpStatusCode.Forbidden, Forbidden, _) => Forbidden,
                        _ => Unknown
                    };
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { }
        return new(response.StatusCode, reason);
    }

    private static bool TryUniqueString(JsonElement element, string name, out string? value)
    {
        value = null;
        if (element.ValueKind != JsonValueKind.Object) return false;
        var found = false;
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name != name) continue;
            if (found || property.Value.ValueKind != JsonValueKind.String) return false;
            found = true;
            value = property.Value.GetString();
        }
        return found && value is not null;
    }
}
