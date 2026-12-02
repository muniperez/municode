using System.Text.RegularExpressions;

namespace Municode.Common.Providers.Hetzner;

public partial class HetznerOptions
{
    public const string SectionName = "Hetzner";
    public const string DefaultBaseUrl = "https://api.hetzner.cloud/v1/";

    // Synthetic credential accepted by the local VPS simulator; never a real Hetzner token.
    public const string SimulatorCredential = "vps-sim-test-only";

    public string ApiToken { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = DefaultBaseUrl;

    // Set only by installer-generated simulator configuration: requests carry nothing but the synthetic credential.
    public bool SimulatorOnly { get; set; }

    // Same rule as the seed `--test-hetzner-api` option: plain HTTP to a canonical RFC 1918 IPv4 address.
    [GeneratedRegex(@"^http://(10\.\d{1,3}\.\d{1,3}\.\d{1,3}|172\.(1[6-9]|2\d|3[01])\.\d{1,3}\.\d{1,3}|192\.168\.\d{1,3}\.\d{1,3}):([1-9]\d{0,4})/v1/$",
        RegexOptions.CultureInvariant)]
    private static partial Regex SimulatorEndpointPattern();

    public static bool IsSimulatorEndpoint(string? url)
    {
        if (url is null) return false;
        var match = SimulatorEndpointPattern().Match(url);
        if (!match.Success) return false;
        foreach (var octet in match.Groups[1].Value.Split('.'))
            if ((octet.Length > 1 && octet[0] == '0') || int.Parse(octet, System.Globalization.CultureInfo.InvariantCulture) > 255)
                return false;
        return int.Parse(match.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture) <= 65535;
    }

    internal static string Normalize(string? url) => string.IsNullOrWhiteSpace(url) ? string.Empty : url.TrimEnd('/') + "/";

    // Returns null when the endpoint is allowed (decision D2), otherwise a message without the configured value.
    public string? ValidateEndpoint()
    {
        var url = Normalize(BaseUrl);
        if (!SimulatorOnly)
            return string.Equals(url, DefaultBaseUrl, StringComparison.Ordinal) ? null
                : $"Providers:Hetzner:BaseUrl must be {DefaultBaseUrl} unless Providers:Hetzner:SimulatorOnly is true.";
        return IsSimulatorEndpoint(url) ? null
            : "Providers:Hetzner:SimulatorOnly requires Providers:Hetzner:BaseUrl to be http://<RFC 1918 IPv4>:<port>/v1/.";
    }
}
