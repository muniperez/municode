// SPDX-License-Identifier: MPL-2.0

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Municode.Cli.Api;
using Municode.Cli.Auth;
using Municode.Cli.Commands;
using Municode.Cli.Seed;

namespace Municode.Cli.Tests;

[Collection("SeedSimulatorEnvironment")]
public sealed class SeedSimulatorBindingTests : IDisposable
{
    private const string Hetzner = "http://192.168.64.1:18080/v1/";
    private const string Acme = "https://acme.vps-sim.example.com:14000/dir";
    // Digests produced by the CLI before the simulator seam existed; they must never change.
    private const string GoldenApproval = "37ad7f6c972da6f6140a2ee334035a51b67f263d2ef2d2ddb050ba09d8e84d6f";
    private const string GoldenNamedApproval = "ae57c984dcac3c903573d4ebee98b1b069977f22e1e704fc3a8b4574bec29c8d";
    private const string GoldenPlanJsonSha256 = "2ba6e84d56b1180fec19f1154190347253ff7557a94ed97734aa7c7aad7f8718";

    private readonly string _root = SeedTestDirectory.Create("seed-simulator");
    private readonly string? _previous = Environment.GetEnvironmentVariable(SeedProvider.SimulatorEndpointVariable);

#if MUNICODE_VPS_SIMULATOR
    private static bool SimulatorBuild => true;
#else
    private static bool SimulatorBuild => false;
#endif

    public void Dispose()
    {
        SeedProviderSimulatorTests.SetEndpoint(_previous);
        Directory.Delete(_root, true);
    }

    [Fact]
    public void PlansWithoutSimulatorKeepByteIdenticalApprovalAndJournal()
    {
        Assert.Equal(GoldenApproval, GoldenPlan(null).Approval);
        Assert.Equal(GoldenNamedApproval, GoldenPlan("named").Approval);
        var json = JsonSerializer.SerializeToUtf8Bytes(GoldenPlan(null), SeedJournal.Json);
        Assert.Equal(GoldenPlanJsonSha256, Convert.ToHexStringLower(SHA256.HashData(json)));
        Assert.DoesNotContain("simulator", Encoding.UTF8.GetString(json), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SimulatorBindingIsSerializedAndChangesTheApprovalForAnyValue()
    {
        var bound = new SeedSimulatorBinding
        {
            TestHetznerApi = Hetzner, TestAcmeDirectory = Acme, TestAcmeCaSha256 = new string('d', 64)
        };
        var json = JsonSerializer.Serialize(GoldenPlan(null) with { Simulator = bound }, SeedJournal.Json);
        Assert.Contains("\"testHetznerApi\": \"" + Hetzner + "\"", json);
        Assert.Contains("\"testAcmeDirectory\": \"" + Acme + "\"", json);
        Assert.Contains("\"testAcmeCaSha256\": \"" + new string('d', 64) + "\"", json);
        var restored = JsonSerializer.Deserialize<SeedPlan>(json, SeedJournal.Json)!;
        Assert.Equal(bound, restored.Simulator);

        string[] approvals =
        [
            GoldenPlan(null).Approval,
            GoldenPlan(null, bound).Approval,
            GoldenPlan("named", bound).Approval,
            GoldenPlan(null, bound with { TestHetznerApi = "http://192.168.64.1:18081/v1/" }).Approval,
            GoldenPlan(null, bound with { TestHetznerApi = null }).Approval,
            GoldenPlan(null, bound with { TestAcmeDirectory = Acme + "2" }).Approval,
            GoldenPlan(null, bound with { TestAcmeCaSha256 = new string('e', 64) }).Approval,
            GoldenPlan(null, new SeedSimulatorBinding()).Approval
        ];
        Assert.Equal(approvals.Length, approvals.Distinct().Count());
    }

    [Theory]
    [InlineData("--test-hetzner-api", Hetzner)]
    [InlineData("--test-acme-directory", Acme)]
    [InlineData("--test-acme-directory-ca", "missing.pem")]
    public async Task DefaultBuildRefusesEveryOptionBeforeReadingInputs(string option, string value)
    {
        if (SimulatorBuild) return;
        using var fixture = new Fixture(_root);
        var missing = Path.Combine(_root, "missing");
        int Code(params string[] args) => fixture.Application.RunAsync(args, CancellationToken.None).GetAwaiter().GetResult();

        Assert.Equal(CliExitCodes.ValidationError, Code(
            "seed", "plan", "--provider", "hetzner", "--region", "nbg1", "--size", "cx22",
            "--dashboard-hostname", "console.example.com", "--api-hostname", "api.example.com",
            "--gateway-domain", "workspaces.example.net", "--bundle-dir", missing, "--trust", "local-build",
            "--credential-file", missing, option, value));
        Assert.Equal(CliExitCodes.ValidationError, Code(
            "seed", "apply", new string('a', 32), "--credential-file", missing, "--approve", new string('b', 64), option, value));
        Assert.Equal(CliExitCodes.ValidationError, Code("seed", "resume", new string('a', 32), option, value));
        Assert.All(fixture.Console.Errors, error => Assert.Equal(SeedSimulator.DisabledMessage, error));
        Assert.Equal(3, fixture.Console.Errors.Count);
        Assert.Empty(fixture.Release.Directories);
        Assert.False(Directory.Exists(Path.Combine(fixture.Home, "seed")));
    }

    [Fact]
    public async Task HelpListsSimulatorOptionsOnlyInSimulatorBuilds()
    {
        using var fixture = new Fixture(_root);
        Assert.Equal(CliExitCodes.Success, await fixture.Application.RunAsync(["help", "seed"], CancellationToken.None));
        Assert.Equal(SimulatorBuild, fixture.Console.Output.Contains("--test-hetzner-api", StringComparison.Ordinal));
        Assert.Equal(SimulatorBuild, fixture.Console.Output.Contains("--test-acme-directory-ca", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SimulatorPlanRequiresLocalBuildHetznerAndTheSimulatorProvider()
    {
        if (!SimulatorBuild) return;
        var ca = Input("ca.pem", Certificate());
        using var fixture = new Fixture(_root);
        string[] simulator = ["--test-hetzner-api", Hetzner, "--test-acme-directory", Acme, "--test-acme-directory-ca", ca];

        Assert.Equal(CliExitCodes.ValidationError, await fixture.Plan([.. simulator], signed: true));
        Assert.Equal(CliExitCodes.ValidationError, await fixture.Plan([.. simulator], provider: "digitalocean"));
        Assert.Equal(2, fixture.Console.Errors.Count(error => error == SeedSimulator.ScopeMessage));
        Assert.Empty(fixture.Release.Directories);

        fixture.Provider.Simulator = false;
        Assert.Equal(CliExitCodes.ValidationError, await fixture.Plan([.. simulator]));
        Assert.Equal(SeedSimulator.ProviderMessage, fixture.Console.Errors[^1]);
        Assert.Equal(0, fixture.Provider.QuoteCalls);
    }

    [Fact]
    public async Task SimulatorPlanRefusesNonSyntheticCredentialWithTheRealProvider()
    {
        if (!SimulatorBuild) return;
        SeedProviderSimulatorTests.SetEndpoint("http://127.0.0.1:24680/v1/");
        var handler = new SeedProviderSimulatorTests.CaptureHandler();
        using var fixture = new Fixture(_root, (provider, credential) => new SeedProvider(provider, credential, handler));
        File.Delete(fixture.CredentialPath);
        SeedFiles.WriteNew(fixture.CredentialPath, "synthetic-credential-not-for-the-simulator\n"u8);

        Assert.Equal(CliExitCodes.ValidationError, await fixture.Plan(["--test-hetzner-api", Hetzner]));
        Assert.Equal(SeedProvider.SimulatorCredentialMessage, fixture.Console.Errors[^1]);
        SeedProviderSimulatorTests.SetEndpoint(null);
        Assert.Equal(CliExitCodes.ValidationError, await fixture.Plan(["--test-hetzner-api", Hetzner]));
        Assert.Equal(SeedSimulator.ProviderMessage, fixture.Console.Errors[^1]);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task SimulatorPlanBindsValuesAndApplyRequiresTheApprovedValuesAndCa()
    {
        if (!SimulatorBuild) return;
        var certificate = Certificate();
        var ca = Input("ca.pem", certificate);
        var sha = Convert.ToHexStringLower(SHA256.HashData(certificate));
        using var fixture = new Fixture(_root);
        string[] simulator = ["--test-hetzner-api", Hetzner, "--test-acme-directory", Acme, "--test-acme-directory-ca", ca];

        Assert.Equal(CliExitCodes.Success, await fixture.Plan([.. simulator]));
        var operation = Regex.Match(fixture.Console.Output, "Seed operation: ([0-9a-f]{32})").Groups[1].Value;
        var approval = fixture.Approval();
        Assert.Contains("VPS SIMULATOR", fixture.Console.Output);
        Assert.Contains(sha, fixture.Console.Output);
        var journal = Path.Combine(fixture.Home, "seed", operation);
        var state = JsonSerializer.Deserialize<SeedState>(File.ReadAllText(Path.Combine(journal, "operation.json")), SeedJournal.Json)!;
        Assert.Equal(new SeedSimulatorBinding { TestHetznerApi = Hetzner, TestAcmeDirectory = Acme, TestAcmeCaSha256 = sha },
            state.Plan.Simulator);
        Assert.Equal(approval, state.Plan.Approval);
        Assert.NotEqual(approval, (state.Plan with { Simulator = null }).Approval);
        Assert.Equal(certificate, File.ReadAllBytes(Path.Combine(journal, SeedSimulator.CaFile)));

        Task<int> Apply(params string[] extra) => fixture.Application.RunAsync(
            ["seed", "apply", operation, "--credential-file", fixture.CredentialPath, "--approve", approval, .. extra],
            CancellationToken.None);

        Assert.Equal(CliExitCodes.ValidationError, await Apply("--test-hetzner-api", "http://192.168.64.1:18081/v1/"));
        Assert.Equal(SeedSimulator.ChangedMessage, fixture.Console.Errors[^1]);
        var otherCa = Input("other.pem", Certificate());
        Assert.Equal(CliExitCodes.ValidationError,
            await Apply("--test-acme-directory", Acme, "--test-acme-directory-ca", otherCa));
        Assert.Equal(SeedSimulator.ChangedMessage, fixture.Console.Errors[^1]);

        fixture.Provider.Simulator = false;
        Assert.Equal(CliExitCodes.ValidationError, await Apply());
        Assert.Equal(SeedSimulator.ProviderMessage, fixture.Console.Errors[^1]);
        fixture.Provider.Simulator = true;

        var stored = Path.Combine(journal, SeedSimulator.CaFile);
        File.WriteAllBytes(stored, Certificate());
        Assert.Equal(CliExitCodes.ValidationError, await Apply());
        Assert.Equal(SeedSimulator.ChangedMessage, fixture.Console.Errors[^1]);
        Assert.Equal(0, fixture.Provider.CreateCalls);
        File.WriteAllBytes(stored, certificate);

        Assert.Equal(CliExitCodes.ValidationError, await Apply([.. simulator]));
        Assert.Equal("synthetic install stop", fixture.Console.Errors[^1]);
        Assert.Equal(1, fixture.Provider.CreateCalls);
        Assert.Equal(state.Plan.Simulator, fixture.Host.InstalledSimulator);
    }

    [Fact]
    public void BindingValidatesEndpointsAndOneProtectedCaCertificate()
    {
        var ca = Input("good.pem", Certificate());
        if (!SimulatorBuild)
        {
            Assert.Equal(SeedSimulator.DisabledMessage,
                Assert.Throws<CliCommandException>(() => SeedSimulator.Prepare(new(Hetzner, null, null))).Message);
            return;
        }

        Assert.Null(SeedSimulator.Prepare(new(null, null, null)));
        Assert.Equal(new SeedSimulatorBinding { TestHetznerApi = Hetzner }, SeedSimulator.Prepare(new(Hetzner, null, null))!.Binding);
        foreach (var endpoint in new[]
                 {
                     "http://10.0.0.1:1/v1/", "http://172.16.0.1:65535/v1/", "http://172.31.255.255:80/v1/"
                 })
            Assert.NotNull(SeedSimulator.Prepare(new(endpoint, null, null)));
        foreach (var endpoint in new[]
                 {
                     "http://127.0.0.1:18080/v1/", "http://169.254.169.254:80/v1/", "http://203.0.113.1:18080/v1/",
                     "http://172.32.0.1:18080/v1/", "https://192.168.64.1:18080/v1/", "http://localhost:18080/v1/",
                     "http://192.168.64.1/v1/", "http://192.168.64.1:18080/v1", "http://192.168.064.1:18080/v1/",
                     "http://192.168.64.256:18080/v1/", "http://192.168.64.1:99999/v1/", "http://192.168.64.1:018080/v1/",
                     "http://192.168.64.1:18080/v1/servers", "http://user@192.168.64.1:18080/v1/"
                 })
            Assert.Equal(SeedSimulator.HetznerMessage,
                Assert.Throws<CliCommandException>(() => SeedSimulator.Prepare(new(endpoint, null, null))).Message);

        var input = SeedSimulator.Prepare(new(null, Acme, ca))!;
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(ca))), input.Binding.TestAcmeCaSha256);

        var leaf = Input("leaf.pem", Certificate(authority: false));
        var two = Input("two.pem", [.. File.ReadAllBytes(ca), .. File.ReadAllBytes(ca)]);
        var writable = Input("writable.pem", Certificate());
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(writable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupWrite);
        var link = Path.Combine(_root, "link.pem");
        File.CreateSymbolicLink(link, ca);
        foreach (var (directory, path) in new (string?, string?)[]
                 {
                     (Acme, null), (null, ca), ("http://acme.vps-sim.example.com/dir", ca),
                     ("https://acme.vps-sim.example.com", ca), ("https://acme.vps-sim.example.com/dir?x=1", ca),
                     ("https://acme.vps-sim.example.com/dir#x", ca), ("https://user@acme.vps-sim.example.com/dir", ca),
                     ("https://acme.vps-sim.example.com:99999/dir", ca), (Acme, leaf), (Acme, two), (Acme, writable),
                     (Acme, link), (Acme, Path.Combine(_root, "missing.pem")), (Acme, _root)
                 })
            Assert.Equal(SeedSimulator.AcmeMessage,
                Assert.Throws<CliCommandException>(() => SeedSimulator.Prepare(new(null, directory, path))).Message);
    }

    [Fact]
    public async Task InstallUploadsAndVerifiesTheApprovedCaAndPassesHostFlags()
    {
        var certificate = Certificate();
        var sha = Convert.ToHexStringLower(SHA256.HashData(certificate));
        var binding = new SeedSimulatorBinding { TestHetznerApi = Hetzner, TestAcmeDirectory = Acme, TestAcmeCaSha256 = sha };
        var host = Path.Combine(_root, "host");
        SeedFiles.CreateDirectory(host);
        SeedFiles.WriteNew(Path.Combine(host, SeedSimulator.CaFile), certificate);
        var release = Path.Combine(_root, "build");
        Directory.CreateDirectory(release);
        foreach (var name in new[] { "release-manifest.json", "municode-0.0.0-local-linux-any.tar.gz", "checksums.txt" })
            File.WriteAllText(Path.Combine(release, name), "fixture");
        var state = InstallState(binding);
        var process = new RecordingProcess();

        if (!SimulatorBuild)
        {
            var disabled = await Assert.ThrowsAsync<CliCommandException>(() =>
                new SeedHost(process).InstallAsync(state, host, release, CancellationToken.None));
            Assert.Equal(SeedSimulator.DisabledMessage, disabled.Message);
            Assert.Empty(process.Calls);
            return;
        }

        await new SeedHost(process).InstallAsync(state, host, release, CancellationToken.None);
        var remoteCa = SeedHost.RemoteDirectory(state) + "/release/" + SeedSimulator.CaFile;
        Assert.Contains(process.Calls, call => call.FileName == "scp"
            && call.Arguments[^2] == Path.Combine(host, SeedSimulator.CaFile)
            && call.Arguments[^1].EndsWith(":" + remoteCa, StringComparison.Ordinal));
        var install = Assert.Single(process.Calls, call => call.FileName == "ssh"
            && call.Arguments[^1].Contains("--setup-token-output", StringComparison.Ordinal)).Arguments[^1];
        Assert.Contains("--test-hetzner-api '\\''" + Hetzner + "'\\''", install);
        Assert.Contains("--test-acme-directory '\\''" + Acme + "'\\''", install);
        Assert.Contains("--test-acme-directory-ca '\\''" + remoteCa + "'\\''", install);
        Assert.Contains("--test-acme-directory-ca-sha256 '\\''" + sha + "'\\''", install);
        Assert.Contains(" --trust local-build ", install);
        var check = install.IndexOf(sha + "'\\'' '\\''" + remoteCa + "'\\'' | sha256sum --check --strict --status",
            StringComparison.Ordinal);
        Assert.True(check > 0 && check < install.IndexOf("\"$bundle_root/seed-start.sh\" ", StringComparison.Ordinal));

        var changed = new RecordingProcess();
        File.Delete(Path.Combine(host, "setup-token"));
        var error = await Assert.ThrowsAsync<CliCommandException>(() => new SeedHost(changed).InstallAsync(
            InstallState(binding with { TestAcmeCaSha256 = new string('d', 64) }), host, release, CancellationToken.None));
        Assert.Equal(SeedSimulator.ChangedMessage, error.Message);
        Assert.Empty(changed.Calls);

        var plain = new RecordingProcess();
        await new SeedHost(plain).InstallAsync(InstallState(null), host, release, CancellationToken.None);
        Assert.DoesNotContain(plain.Calls, call => string.Join(" ", call.Arguments).Contains("test-", StringComparison.Ordinal));
    }

    private static SeedState InstallState(SeedSimulatorBinding? binding) => new()
    {
        Id = new string('a', 32),
        Plan = GoldenPlan(null, binding),
        Server = new("server", new string('a', 32), "nbg1", "cx22", "ubuntu-24.04", "192.168.64.10"),
        HostFingerprint = "SHA256:" + new string('A', 43),
        InstallationId = "municode-" + new string('a', 32)
    };

    private static SeedPlan GoldenPlan(string? instanceName, SeedSimulatorBinding? simulator = null) => new(
        new("hetzner", "nbg1", "cx22", "console.example.com", "api.example.com", "workspaces.example.net",
            "municode-v0.0.0-local"),
        new("Hetzner project bound to credential scope", new string('1', 64), "ubuntu-24.04", "x86", 2, 4096, 40,
            [new("one control-plane VPS", 12m, 0.02m, "EUR", "hourly", "tax excluded", "fixture://pricing")],
            DateTimeOffset.Parse("2026-12-01T00:00:00Z"), "synthetic"),
        new("municode-v0.0.0-local", "municode", "https://github.com/muniperez/municode", new string('e', 40),
            "municode-0.0.0-local-linux-any.tar.gz", new string('d', 64), new string('f', 64), "local-build"),
        instanceName, simulator);

    private static byte[] Certificate(bool authority = true)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=vps-sim ACME directory", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(authority, false, 0, true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return Encoding.ASCII.GetBytes(certificate.ExportCertificatePem() + "\n");
    }

    private string Input(string name, byte[] bytes)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, bytes);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        return path;
    }

    private sealed class Fixture : IDisposable
    {
        public Fixture(string root, Func<string, string, ISeedProvider>? providers = null)
        {
            Home = Path.Combine(root, "home-" + Guid.NewGuid().ToString("N"));
            SeedFiles.CreateDirectory(Home);
            CredentialPath = Path.Combine(Home, "provider.token");
            SeedFiles.WriteNew(CredentialPath, Encoding.UTF8.GetBytes(SeedProvider.SimulatorCredential + "\n"));
            var environment = CliEnvironment.ForTests("https://api.example.com", Home);
            var tokens = new TokenStore(environment);
            Application = new CliApplication(Console, environment, tokens,
                new MunicodeApiClient(environment, tokens, new HttpClient(new RecordingHandler())), new SeedRuntime
                {
                    Providers = (provider, credential, _) => providers?.Invoke(provider, credential) ?? Provider,
                    Release = () => Release,
                    Host = () => Host
                });
        }

        public string Home { get; }
        public string CredentialPath { get; }
        public TestConsole Console { get; } = new();
        public FakeProvider Provider { get; } = new();
        public FakeRelease Release { get; } = new();
        public FakeHost Host { get; } = new();
        public CliApplication Application { get; }

        public Task<int> Plan(string[] extra, bool signed = false, string provider = "hetzner")
        {
            string[] release = signed
                ? ["--release", "municode-v1.2.3"]
                : ["--bundle-dir", Path.Combine(Home, "bundle"), "--trust", "local-build"];
            return Application.RunAsync(
            [
                "seed", "plan", "--provider", provider, "--region", "nbg1", "--size", "cx22",
                "--dashboard-hostname", "console.example.com", "--api-hostname", "api.example.com",
                "--gateway-domain", "workspaces.example.net", .. release, "--credential-file", CredentialPath,
                "--workspace-provider", "no", .. extra
            ], CancellationToken.None);
        }

        public string Approval() => Regex.Match(Console.Messages.Last(message =>
            message.StartsWith("Approval digest:", StringComparison.Ordinal)), "[0-9a-f]{64}").Value;

        public void Dispose() { }
    }

    private sealed class FakeProvider : ISeedProvider
    {
        private SeedServer? _server;
        public bool Simulator { get; set; } = true;
        public int QuoteCalls { get; private set; }
        public int CreateCalls { get; private set; }
        public bool IsSimulator => Simulator;
        public string CredentialScope(string operationId) => SeedGuard.Hash("fake-sim-scope:" + operationId);
        public Task<string> GetAccountIdentityAsync(CancellationToken cancellationToken) => Task.FromResult("synthetic-account");
        public Task<SeedQuote> QuoteAsync(SeedSelection selection, string operationId, bool workspaceDefaults,
            CancellationToken cancellationToken)
        {
            QuoteCalls++;
            return Task.FromResult(new SeedQuote("synthetic-account", CredentialScope(operationId), "ubuntu-24.04", "x86",
                2, 4096, 40, [new("one control-plane VPS", 12m, 0.02m, "EUR", "hourly", "tax excluded", "fixture://pricing")],
                DateTimeOffset.UnixEpoch, "synthetic"));
        }
        public Task<SeedServer?> FindServerAsync(string operationId, CancellationToken cancellationToken) =>
            Task.FromResult(_server?.OperationId == operationId ? _server : null);
        public Task<SeedServer> CreateServerAsync(SeedState state, string publicKey, CancellationToken cancellationToken)
        {
            CreateCalls++;
            _server = new("server-1", state.Id, "nbg1", "cx22", "ubuntu-24.04", "192.168.64.10");
            return Task.FromResult(_server);
        }
        public void Dispose() { }
    }

    private sealed class FakeRelease : ISeedRelease
    {
        public List<string> Directories { get; } = [];
        public Task<SeedVerifiedRelease> VerifyAsync(string tag, string directory, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Signed releases are not used by simulator tests.");
        public Task<SeedVerifiedRelease> VerifyLocalAsync(string directory, CancellationToken cancellationToken)
        {
            Directories.Add(directory);
            return Task.FromResult(new SeedVerifiedRelease(new(
                "municode-v0.0.0-local", "municode", "https://github.com/muniperez/municode", new string('e', 40),
                "municode-0.0.0-local-linux-any.tar.gz", new string('d', 64), new string('f', 64), "local-build"), directory));
        }
    }

    private sealed class FakeHost : ISeedHost
    {
        public SeedSimulatorBinding? InstalledSimulator { get; private set; }
        public Task CheckPrerequisitesAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task GenerateSshKeyAsync(string directory, CancellationToken cancellationToken)
        {
            if (!File.Exists(Path.Combine(directory, "id_ed25519.pub")))
                SeedFiles.WriteNew(Path.Combine(directory, "id_ed25519.pub"), "ssh-ed25519 AAAAsynthetic key\n"u8);
            return Task.CompletedTask;
        }
        public Task TrustAsync(SeedState state, string directory, CancellationToken cancellationToken)
        {
            state.HostFingerprint ??= "SHA256:" + new string('A', 43);
            return Task.CompletedTask;
        }
        public Task PrepareAsync(SeedState state, string directory, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<bool> DnsReadyAsync(SeedState state, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task InstallAsync(SeedState state, string directory, string releaseDirectory, CancellationToken cancellationToken)
        {
            InstalledSimulator = state.Plan.Simulator;
            throw new CliCommandException(CliExitCodes.ValidationError, "synthetic install stop");
        }
        public Task<bool> StageWorkspaceProviderAsync(SeedState state, string directory, string credential,
            CancellationToken cancellationToken) => Task.FromResult(false);
        public Task CleanStagingAsync(SeedState state, string directory, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task RotateSetupTokenAsync(SeedState state, string directory, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task VerifyHttpsAndHealthAsync(SeedState state, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class RecordingProcess : ISeedProcess
    {
        private static readonly byte[] Token = Encoding.ASCII.GetBytes(new string('a', 64) + "\n");
        public List<(string FileName, IReadOnlyList<string> Arguments)> Calls { get; } = [];

        public Task<SeedProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, byte[]? input,
            CancellationToken cancellationToken)
        {
            Calls.Add((fileName, arguments));
            if (fileName == "ssh" && arguments[^1].Contains("sha256sum '", StringComparison.Ordinal))
                return Task.FromResult(new SeedProcessResult(0, Convert.ToHexStringLower(SHA256.HashData(Token)) + "\n"));
            if (fileName == "scp" && !arguments[^1].StartsWith("root@", StringComparison.Ordinal))
                SeedFiles.WriteNew(arguments[^1], Token);
            return Task.FromResult(new SeedProcessResult(0, ""));
        }
    }
}
