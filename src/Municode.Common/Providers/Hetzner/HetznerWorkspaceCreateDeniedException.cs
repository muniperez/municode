using System.Net;
using System.Text.Json;
using Municode.Common.Providers.Common;

namespace Municode.Common.Providers.Hetzner;

public sealed class HetznerWorkspaceCreateDeniedException : ProviderApiException
{
    public const string Generic = "denied";
    public const string ResourceLimit = "resource_limit_exceeded";
    public string Reason { get; }

    private HetznerWorkspaceCreateDeniedException(string reason)
        : base(Describe(reason)!, HttpStatusCode.Forbidden, CloudProvider.Hetzner) => Reason = reason;

    public static string? Describe(string? reason) => reason switch
    {
        ResourceLimit => "Hetzner denied server creation (resource_limit_exceeded). Check the account or project resource limits in the Hetzner Console.",
        Generic => "Hetzner denied server creation (HTTP 403). Check the Hetzner Console or contact Hetzner support for the reason.",
        _ => null
    };

    internal static async Task<HetznerWorkspaceCreateDeniedException> FromResponseAsync(
        HttpContent content, CancellationToken ct)
    {
        const int maxBytes = 8192;
        var reason = Generic;
        try
        {
            if (content.Headers.ContentLength is > maxBytes) return new(reason);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await using var stream = await content.ReadAsStreamAsync(timeout.Token);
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
                if (TryUniqueProperty(document.RootElement, "error", out var error)
                    && TryUniqueProperty(error, "code", out var code)
                    && code.ValueKind == JsonValueKind.String
                    && code.GetString() == ResourceLimit)
                    reason = ResourceLimit;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { }
        return new(reason);
    }

    private static bool TryUniqueProperty(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Object) return false;
        var found = false;
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name != name) continue;
            if (found) return false;
            found = true;
            value = property.Value;
        }
        return found;
    }
}
