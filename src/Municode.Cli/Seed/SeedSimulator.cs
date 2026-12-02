// SPDX-License-Identifier: MPL-2.0

using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Municode.Cli.Commands;
using Municode.Cli.Deploy;

namespace Municode.Cli.Seed;

/// <summary>
/// Local VPS simulator inputs bound into the approval digest. Only populated by EnableVpsSimulator builds and
/// omitted when unset so existing plans and approvals stay byte-identical. See docs/specs/local-vps-simulator.md.
/// </summary>
internal sealed record SeedSimulatorBinding
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TestHetznerApi { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TestAcmeDirectory { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TestAcmeCaSha256 { get; init; }
}

internal sealed record SeedSimulatorRequest(string? TestHetznerApi, string? TestAcmeDirectory, string? TestAcmeDirectoryCa)
{
    public bool Any => TestHetznerApi is not null || TestAcmeDirectory is not null || TestAcmeDirectoryCa is not null;
}

internal sealed record SeedSimulatorInput(SeedSimulatorBinding Binding, byte[]? Ca);

internal static class SeedSimulator
{
    internal const string CaFile = "test-acme-directory-ca.pem";
    internal const string HetznerApiOption = "--test-hetzner-api";
    internal const string AcmeDirectoryOption = "--test-acme-directory";
    internal const string AcmeCaOption = "--test-acme-directory-ca";
    internal static readonly string[] Options = [HetznerApiOption, AcmeDirectoryOption, AcmeCaOption];

    internal const string DisabledMessage =
        "VPS simulator seed options are disabled in this CLI build. Use a simulator-only build with -p:EnableVpsSimulator=true.";
    internal const string ScopeMessage =
        "VPS simulator seed options require --provider hetzner and --bundle-dir <dir> --trust local-build.";
    internal const string ProviderMessage =
        "VPS simulator seed options require MUNICODE_VPS_SIM_HETZNER_API and the synthetic credential vps-sim-test-only.";
    internal const string HetznerMessage =
        "--test-hetzner-api must be http://PRIVATE-IPV4:PORT/v1/ on a canonical RFC 1918 address with an explicit port.";
    internal const string AcmeMessage =
        "Supply --test-acme-directory (canonical HTTPS URL) and --test-acme-directory-ca (one PEM CA certificate "
        + "in a regular, non-group/world-writable file) together.";
    internal const string ChangedMessage =
        "VPS simulator options, test ACME CA or endpoint differ from the approved plan. Create a new plan and approval.";

    private const long MaxCaBytes = 64 * 1024;

    private static readonly Regex HetznerApi = new(
        @"\Ahttp://(?<host>[0-9.]+):(?<port>[1-9][0-9]{0,4})/v1/\z", RegexOptions.CultureInvariant);

    private static readonly Regex AcmeDirectory = new(
        @"\Ahttps://[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)+(:(?<port>[1-9][0-9]{0,4}))?(/[A-Za-z0-9._~-]+)+\z",
        RegexOptions.CultureInvariant);

#if MUNICODE_VPS_SIMULATOR
    internal static bool Enabled => true;
#else
    internal static bool Enabled => false;
#endif

    internal static SeedSimulatorRequest Request(IReadOnlyDictionary<string, string> options) => new(
        options.GetValueOrDefault(HetznerApiOption),
        options.GetValueOrDefault(AcmeDirectoryOption),
        options.GetValueOrDefault(AcmeCaOption));

    // Default builds refuse with one fixed message before any input is read.
    internal static void RequireAvailable(SeedSimulatorRequest request)
    {
        if (request.Any) SeedGuard.Require(Enabled, DisabledMessage);
    }

    internal static void RequireAvailable(SeedSimulatorBinding? binding)
    {
        if (binding is not null) SeedGuard.Require(Enabled, DisabledMessage);
    }

    internal static void RequireScope(SeedSimulatorRequest request, string? provider, string? trust)
    {
        if (!request.Any) return;
        RequireAvailable(request);
        SeedGuard.Require(provider == "hetzner" && trust == DeployReleaseSource.LocalBuild, ScopeMessage);
    }

    /// <summary>Validates the values and reads the CA; nothing is written until the plan is journaled.</summary>
    internal static SeedSimulatorInput? Prepare(SeedSimulatorRequest request)
    {
        if (!request.Any) return null;
        RequireAvailable(request);
        if (request.TestHetznerApi is { } api) SeedGuard.Require(TestHetznerApi(api), HetznerMessage);
        SeedGuard.Require((request.TestAcmeDirectory is null) == (request.TestAcmeDirectoryCa is null), AcmeMessage);
        byte[]? ca = null;
        if (request.TestAcmeDirectory is { } directory)
        {
            SeedGuard.Require(TestAcmeDirectory(directory), AcmeMessage);
            ca = ReadCa(request.TestAcmeDirectoryCa!);
        }
        return new(new()
        {
            TestHetznerApi = request.TestHetznerApi,
            TestAcmeDirectory = request.TestAcmeDirectory,
            TestAcmeCaSha256 = ca is null ? null : Convert.ToHexStringLower(SHA256.HashData(ca))
        }, ca);
    }

    // The reviewed protected copy, not the operator's path, is what apply uploads.
    internal static void SaveCa(string journalDirectory, SeedSimulatorInput input)
    {
        if (input.Ca is { } ca) SeedFiles.WriteNew(Path.Combine(journalDirectory, CaFile), ca);
    }

    /// <summary>Options supplied to apply or resume must repeat the approved values exactly.</summary>
    internal static void RequireMatchesPlan(SeedSimulatorRequest request, SeedSimulatorBinding? binding)
    {
        RequireAvailable(binding);
        if (!request.Any) return;
        RequireAvailable(request);
        SeedGuard.Require(binding is not null, ChangedMessage);
        var supplied = Prepare(request)!.Binding;
        SeedGuard.Require(supplied == binding, ChangedMessage);
    }

    /// <summary>Re-verifies a bound plan on apply, resume and install. A null binding is a no-op.</summary>
    internal static void Verify(SeedState state, bool simulatorProvider, string journalDirectory)
    {
        if (state.Plan.Simulator is not { } binding) return;
        SeedGuard.Require(Enabled, DisabledMessage);
        SeedGuard.Require(state.Plan.Selection.Provider == "hetzner"
            && state.Plan.Release.Trust == DeployReleaseSource.LocalBuild, ScopeMessage);
        SeedGuard.Require(simulatorProvider, ProviderMessage);
        SeedGuard.Require(binding.TestHetznerApi is null || TestHetznerApi(binding.TestHetznerApi), ChangedMessage);
        SeedGuard.Require((binding.TestAcmeDirectory is null) == (binding.TestAcmeCaSha256 is null), ChangedMessage);
        if (binding.TestAcmeDirectory is null) return;
        SeedGuard.Require(TestAcmeDirectory(binding.TestAcmeDirectory)
            && Regex.IsMatch(binding.TestAcmeCaSha256!, "^[0-9a-f]{64}$"), ChangedMessage);
        var local = Path.Combine(journalDirectory, CaFile);
        SeedFiles.Check(local);
        SeedGuard.Require(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(local))) == binding.TestAcmeCaSha256,
            ChangedMessage);
    }

    /// <summary>Host flags from the spec's flag interface; empty when the plan has no binding.</summary>
    internal static string InstallArguments(SeedSimulatorBinding? binding, string remoteCa)
    {
        if (binding is null) return "";
        var arguments = new StringBuilder();
        if (binding.TestHetznerApi is { } api)
            arguments.Append(" --test-hetzner-api ").Append(SeedGuard.SafeShellQuote(api));
        if (binding.TestAcmeDirectory is { } directory)
            arguments.Append(" --test-acme-directory ").Append(SeedGuard.SafeShellQuote(directory))
                .Append(" --test-acme-directory-ca ").Append(SeedGuard.SafeShellQuote(remoteCa))
                .Append(" --test-acme-directory-ca-sha256 ").Append(SeedGuard.SafeShellQuote(binding.TestAcmeCaSha256!));
        return arguments.ToString();
    }

    internal static string Describe(SeedSimulatorBinding binding) => string.Join(", ", new[]
    {
        binding.TestHetznerApi is { } api ? "Hetzner emulator " + api : null,
        binding.TestAcmeDirectory is { } acme ? $"test ACME {acme} (CA SHA256 {binding.TestAcmeCaSha256})" : null
    }.Where(value => value is not null));

    internal static bool PrivateIpv4(string value)
    {
        if (!IPAddress.TryParse(value, out var address) || address.AddressFamily != AddressFamily.InterNetwork
            || address.ToString() != value) return false;
        var b = address.GetAddressBytes();
        return b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168;
    }

    internal static bool TestHetznerApi(string value)
    {
        var match = HetznerApi.Match(value);
        return match.Success && PrivateIpv4(match.Groups["host"].Value)
            && int.Parse(match.Groups["port"].Value, CultureInfo.InvariantCulture) <= 65535;
    }

    internal static bool TestAcmeDirectory(string value)
    {
        var match = AcmeDirectory.Match(value);
        return match.Success && (!match.Groups["port"].Success
            || int.Parse(match.Groups["port"].Value, CultureInfo.InvariantCulture) <= 65535);
    }

    private static byte[] ReadCa(string path)
    {
        var full = Path.GetFullPath(path);
        var info = new FileInfo(full);
        SeedGuard.Require(info.Exists && info.LinkTarget is null
            && !info.Attributes.HasFlag(FileAttributes.ReparsePoint)
            && !info.Attributes.HasFlag(FileAttributes.Directory)
            && info.Length is > 0 and <= MaxCaBytes, AcmeMessage);
        if (!OperatingSystem.IsWindows())
            SeedGuard.Require((info.UnixFileMode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) == 0,
                AcmeMessage);
        byte[] bytes;
        using (var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            SeedGuard.Require(stream.Length is > 0 and <= MaxCaBytes, AcmeMessage);
            bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
        }
        SeedGuard.Require(CaCertificate(bytes), AcmeMessage);
        return bytes;
    }

    private static bool CaCertificate(byte[] bytes)
    {
        if (bytes.Any(value => value > 0x7f)) return false;
        var text = Encoding.ASCII.GetString(bytes);
        if (Regex.Count(text, "-----BEGIN ") != 1 || Regex.Count(text, "-----BEGIN CERTIFICATE-----") != 1) return false;
        try
        {
            using var certificate = X509Certificate2.CreateFromPem(text);
            return certificate.Extensions.OfType<X509BasicConstraintsExtension>().SingleOrDefault()
                ?.CertificateAuthority == true;
        }
        catch (CryptographicException) { return false; }
    }
}
