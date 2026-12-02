// SPDX-License-Identifier: MPL-2.0

using System.Globalization;
using System.Text.RegularExpressions;
using Municode.Cli.Commands;

namespace Municode.Cli.Seed;

// Local VPS simulator endpoint override; see docs/specs/local-vps-simulator.md.
internal sealed partial class SeedProvider
{
    internal const string SimulatorEndpointVariable = "MUNICODE_VPS_SIM_HETZNER_API";
    internal const string SimulatorCredential = "vps-sim-test-only";
    internal const string SimulatorDisabledMessage =
        "MUNICODE_VPS_SIM_HETZNER_API is disabled in this CLI build. Unset it or use a simulator-only build with -p:EnableVpsSimulator=true.";
    internal const string SimulatorProviderMessage =
        "MUNICODE_VPS_SIM_HETZNER_API is only for Hetzner. Unset it before using another provider.";
    internal const string SimulatorCredentialMessage =
        "The VPS simulator requires the exact synthetic credential vps-sim-test-only; never use real provider credentials.";
    internal const string SimulatorEndpointMessage =
        "MUNICODE_VPS_SIM_HETZNER_API must be exactly http://127.0.0.1:PORT/v1/ with an explicit port.";
    internal const string SimulatorMissingEndpointMessage =
        "Set MUNICODE_VPS_SIM_HETZNER_API to the local simulator before using the synthetic credential.";

    public bool IsSimulator { get; }

    private static Uri DefaultOrigin(string provider) => new(provider switch
    {
        "hetzner" => "https://api.hetzner.cloud/v1/",
        "digitalocean" => "https://api.digitalocean.com/v2/",
        _ => "https://api.vultr.com/v2/"
    });

    private static Uri ResolveOrigin(string provider, string credential, out bool simulator)
    {
        simulator = false;
        var endpoint = Environment.GetEnvironmentVariable(SimulatorEndpointVariable);
        if (endpoint is null)
        {
#if MUNICODE_VPS_SIMULATOR
            SeedGuard.Require(provider != "hetzner" || credential != SimulatorCredential, SimulatorMissingEndpointMessage);
#endif
            return DefaultOrigin(provider);
        }
#if MUNICODE_VPS_SIMULATOR
        SeedGuard.Require(provider == "hetzner", SimulatorProviderMessage);
        SeedGuard.Require(string.Equals(credential, SimulatorCredential, StringComparison.Ordinal),
            SimulatorCredentialMessage);
        SeedGuard.Require(TryParseSimulatorEndpoint(endpoint, out var origin), SimulatorEndpointMessage);
        simulator = true;
        return origin;
#else
        throw new CliCommandException(CliExitCodes.ValidationError, SimulatorDisabledMessage);
#endif
    }

    internal static bool TryParseSimulatorEndpoint(string endpoint, out Uri origin)
    {
        origin = null!;
        var match = Regex.Match(endpoint, @"\Ahttp://127\.0\.0\.1:(?<port>[1-9][0-9]{0,4})/v1/\z",
            RegexOptions.CultureInvariant);
        if (!match.Success
            || int.Parse(match.Groups["port"].Value, CultureInfo.InvariantCulture) > 65535
            || !Uri.TryCreate(endpoint, UriKind.Absolute, out var parsed)
            || parsed.Port != int.Parse(match.Groups["port"].Value, CultureInfo.InvariantCulture)) return false;
        origin = parsed;
        return true;
    }

    // Binds the approval to the exact simulator origin as well as the synthetic credential.
    private string SimulatorScope(string operationId) =>
        SeedGuard.Hash("municode-vps-sim-scope:" + operationId + ":" + _origin.AbsoluteUri + ":" + _credential);
}
