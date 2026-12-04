// SPDX-License-Identifier: MPL-2.0

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Municode.Cli.Commands;
using Municode.Cli.Seed;

namespace Municode.Cli.Tests;

public sealed class SeedHostTests
{
    [Theory]
    [InlineData("set -eu\n[ -z \"${MUNICODE_SEED_INHERITED+x}\" ]\nprintf '%s\\n' \"$HOME\"\n[ -z \"${MUNICODE_SEED_INHERITED+x}\" ]\nexit 37", 37, "/root\n")]
    [InlineData("cd / && [ -z \"${MUNICODE_SEED_INHERITED+x}\" ] && printf '%s\\n' \"$HOME\"; [ -z \"${MUNICODE_SEED_INHERITED+x}\" ]", 0, "/root\n")]
    [InlineData("set -e\nfalse\nprintf 'must not run'", 1, "")]
    public async Task PinnedSshRunsEntireScriptInSanitizedShell(
        string command, int exitCode, string output)
    {
        if (OperatingSystem.IsWindows()) return;
        var process = new LocalSshProcess();
        var state = State();
        state.HostFingerprint = "SHA256:" + new string('A', 43);

        var result = await new SeedHost(process).SshAsync(
            state, "unused", command, CancellationToken.None);

        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(output, result.Output);
        Assert.Contains("StrictHostKeyChecking=yes", process.Arguments);
        Assert.Contains("IdentitiesOnly=yes", process.Arguments);
        Assert.Contains("ForwardAgent=no", process.Arguments);
        Assert.Contains("UserKnownHostsFile=" + Path.Combine("unused", "known_hosts"), process.Arguments);
        Assert.Equal("root@203.0.113.10", process.Arguments[^2]);
    }

    [Fact]
    public async Task PinnedSshPreservesMultilineScriptAndQuotedPaths()
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new HostFixture();
        var path = Path.Combine(fixture.Root, "quoted ' path $HOME `false`");
        SeedFiles.CreateDirectory(path);
        var state = State();
        state.HostFingerprint = "SHA256:" + new string('A', 43);
        var command = "set -eu\ncd " + SeedGuard.SafeShellQuote(path)
            + "\nvalue='literal $HOME and \"quotes\"'\nprintf '%s\\n%s\\n' \"$PWD\" \"$value\"";

        var result = await new SeedHost(new LocalSshProcess()).SshAsync(
            state, fixture.Root, command, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(path + "\nliteral $HOME and \"quotes\"\n", result.Output);
    }

    [Fact]
    public async Task RealSshKeygenPublicModeIsAcceptedWithoutRelaxingPrivateFiles()
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new HostFixture();
        var key = Path.Combine(fixture.Root, "id_ed25519");
        var host = new SeedHost(new RealKeygenProcess());
        await host.GenerateSshKeyAsync(fixture.Root, CancellationToken.None);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(key));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite
            | UnixFileMode.GroupRead | UnixFileMode.OtherRead, File.GetUnixFileMode(key + ".pub"));

        await host.GenerateSshKeyAsync(fixture.Root, CancellationToken.None);
        Assert.Throws<CliCommandException>(() => SeedFiles.Check(key + ".pub"));

        File.SetUnixFileMode(key, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        await Assert.ThrowsAsync<CliCommandException>(() =>
            host.GenerateSshKeyAsync(fixture.Root, CancellationToken.None));
    }

    [Theory]
    [InlineData("writable")]
    [InlineData("link")]
    [InlineData("directory")]
    [InlineData("mismatch")]
    public async Task GeneratedPublicKeyStillRequiresSafePathAndMatchingKey(string invalid)
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new HostFixture();
        var host = new SeedHost();
        await host.GenerateSshKeyAsync(fixture.Root, CancellationToken.None);
        var publicKey = Path.Combine(fixture.Root, "id_ed25519.pub");
        switch (invalid)
        {
            case "writable":
                File.SetUnixFileMode(publicKey, UnixFileMode.UserRead | UnixFileMode.UserWrite
                    | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead);
                break;
            case "link":
                File.Move(publicKey, publicKey + ".original");
                File.CreateSymbolicLink(publicKey, publicKey + ".original");
                break;
            case "directory":
                File.Delete(publicKey);
                SeedFiles.CreateDirectory(publicKey);
                break;
            case "mismatch":
                File.WriteAllText(publicKey, "ssh-ed25519 " + HostKey() + "\n");
                break;
        }

        await Assert.ThrowsAsync<CliCommandException>(() =>
            host.GenerateSshKeyAsync(fixture.Root, CancellationToken.None));
    }

    [Fact]
    public async Task FirstObservedHostKeyIsPinnedAndLaterChangesAreRejected()
    {
        var key = HostKey();
        var line = "203.0.113.10 ssh-ed25519 " + key;
        var fingerprint = SeedHost.Fingerprint(line, "203.0.113.10");
        using var fixture = new HostFixture();
        var process = new ProcessFixture(line + "\n");
        var host = new SeedHost(process);
        var state = State();
        await host.TrustAsync(state, fixture.Root, CancellationToken.None);
        Assert.Equal(fingerprint, state.HostFingerprint);
        Assert.Equal(line + "\n", File.ReadAllText(Path.Combine(fixture.Root, "known_hosts")));

        state.HostFingerprint = null;
        await host.TrustAsync(state, fixture.Root, CancellationToken.None);
        Assert.Equal(fingerprint, state.HostFingerprint);
        Assert.Equal(1, process.CallCount);

        File.WriteAllText(Path.Combine(fixture.Root, "known_hosts"),
            "203.0.113.10 ssh-ed25519 " + HostKey(1) + "\n");
        await Assert.ThrowsAsync<CliCommandException>(() =>
            new SeedHost(process).TrustAsync(state, fixture.Root, CancellationToken.None));
    }

    [Fact]
    public async Task MissingSavedHostKeyIsNotReplacedByAnotherNetworkScan()
    {
        using var fixture = new HostFixture();
        var state = State();
        state.HostFingerprint = SeedHost.Fingerprint("203.0.113.10 ssh-ed25519 " + HostKey(), "203.0.113.10");
        var process = new ProcessFixture("203.0.113.10 ssh-ed25519 " + HostKey(1) + "\n");

        await Assert.ThrowsAsync<CliCommandException>(() =>
            new SeedHost(process).TrustAsync(state, fixture.Root, CancellationToken.None));

        Assert.Equal(0, process.CallCount);
        Assert.False(File.Exists(Path.Combine(fixture.Root, "known_hosts")));
    }

    [Fact]
    public async Task NewHostKeyScanRetriesUntilSshBecomesAvailable()
    {
        using var fixture = new HostFixture();
        var line = "203.0.113.10 ssh-ed25519 " + HostKey();
        var process = new RetrySshProcess(line);
        var state = State();

        await new SeedHost(process, TimeSpan.Zero).TrustAsync(state, fixture.Root, CancellationToken.None);

        Assert.Equal(2, process.Calls.Count);
        Assert.All(process.Calls, call => Assert.Equal("ssh-keyscan", call.FileName));
        Assert.All(process.Calls, call => Assert.Null(call.Input));
        Assert.Equal(SeedHost.Fingerprint(line, state.Server!.Address!), state.HostFingerprint);
    }

    [Fact]
    public async Task UnavailableSshLeavesNoPinAndCanBeResumed()
    {
        using var fixture = new HostFixture();
        var state = State();
        var process = new UnavailableSshProcess();

        var error = await Assert.ThrowsAsync<CliCommandException>(() =>
            new SeedHost(process, TimeSpan.Zero).TrustAsync(state, fixture.Root, CancellationToken.None));

        Assert.Contains("resume later", error.Message);
        Assert.True(process.CallCount > 1);
        Assert.Null(state.HostFingerprint);
        Assert.False(File.Exists(Path.Combine(fixture.Root, "known_hosts")));
    }

    [Fact]
    public async Task AmbiguousSshHostKeysAreNotPinned()
    {
        using var fixture = new HostFixture();
        var state = State();
        var process = new ProcessFixture("203.0.113.10 ssh-ed25519 " + HostKey() + "\n"
            + "203.0.113.10 ssh-ed25519 " + HostKey(1) + "\n");

        await Assert.ThrowsAsync<CliCommandException>(() =>
            new SeedHost(process, TimeSpan.Zero).TrustAsync(state, fixture.Root, CancellationToken.None));

        Assert.Equal(1, process.CallCount);
        Assert.Null(state.HostFingerprint);
        Assert.False(File.Exists(Path.Combine(fixture.Root, "known_hosts")));
    }

    [Fact]
    public async Task PreparationWaitsForPinnedSshAuthenticationBeforeRunningHostCommands()
    {
        using var fixture = new HostFixture();
        var state = State();
        state.HostFingerprint = "SHA256:" + new string('A', 43);
        var process = new RetrySshProcess(null);

        await new SeedHost(process, TimeSpan.Zero).PrepareAsync(state, fixture.Root, CancellationToken.None);

        Assert.Equal(3, process.Calls.Count);
        Assert.All(process.Calls, call => Assert.Null(call.Input));
        Assert.All(process.Calls, call => Assert.Contains("StrictHostKeyChecking=yes", call.Arguments));
        Assert.EndsWith("'true'", process.Calls[0].Arguments[^1]);
        Assert.EndsWith("'true'", process.Calls[1].Arguments[^1]);
        Assert.Contains("apt-get", process.Calls[2].Arguments[^1]);
    }

    [Fact]
    public async Task PreparationFailureReportsSafeSubcommandAndReason()
    {
        using var fixture = new HostFixture();
        var state = State();
        state.HostFingerprint = "SHA256:" + new string('A', 43);
        var process = new PreparationFailureProcess(
            "unrelated output\nMUNICODE_SEED_PREP_FAILURE step=apt-get-update exit=100 "
            + "detail=E: Could not resolve https://mirror.invalid/?password=synthetic-secret "
            + "password=synthetic-secret\n");

        var error = await Assert.ThrowsAsync<CliCommandException>(() =>
            new SeedHost(process, TimeSpan.Zero).PrepareAsync(state, fixture.Root, CancellationToken.None));

        Assert.Contains("step 'apt-get-update' exited 100", error.Message);
        Assert.Contains("Could not resolve", error.Message);
        Assert.Contains("<url>", error.Message);
        Assert.DoesNotContain("unrelated output", error.Message);
        Assert.DoesNotContain("mirror.invalid", error.Message);
        Assert.DoesNotContain("synthetic-secret", error.Message);
        Assert.Contains("run_step apt-get-update", process.Script);
        Assert.Contains("run_step apt-get-install", process.Script);

        var untrusted = new PreparationFailureProcess(
            "MUNICODE_SEED_PREP_FAILURE step=unknown exit=1 detail=untrusted-secret\n");
        var untrustedError = await Assert.ThrowsAsync<CliCommandException>(() =>
            new SeedHost(untrusted, TimeSpan.Zero).PrepareAsync(state, fixture.Root, CancellationToken.None));
        Assert.DoesNotContain("unknown", untrustedError.Message);
        Assert.DoesNotContain("untrusted-secret", untrustedError.Message);
    }

    [Fact]
    public void FingerprintRejectsWrongAddressOrAlgorithm()
    {
        var line = "203.0.113.10 ssh-ed25519 " + HostKey();
        Assert.Throws<CliCommandException>(() => SeedHost.Fingerprint(line, "203.0.113.11"));
        Assert.Throws<CliCommandException>(() =>
            SeedHost.Fingerprint(line.Replace("ssh-ed25519", "ssh-rsa"), "203.0.113.10"));
    }

    [Fact]
    public async Task InterruptedTokenDownloadUsesAtomicCompleteFileOnly()
    {
        using var fixture = new HostFixture();
        var release = Path.Combine(fixture.Root, "release");
        SeedFiles.CreateDirectory(release);
        foreach (var name in new[]
                 {
                     "release-manifest.json",
                     "municode-1.2.3-linux-any.tar.gz",
                     "checksums.txt",
                     "checksums.txt.sigstore.json"
                 })
            SeedFiles.WriteNew(Path.Combine(release, name), "fixture"u8);
        var state = State();
        state.HostFingerprint = "SHA256:" + new string('A', 43);
        state.InstallationId = "workspaces-" + state.Id;
        var process = new DownloadProcess(
            "a"u8.ToArray().Concat(Enumerable.Repeat((byte)'a', 63)).ToArray());
        var host = new SeedHost(process);
        await host.InstallAsync(state, fixture.Root, release, CancellationToken.None);
        Assert.Equal(new string('a', 64),
            File.ReadAllText(Path.Combine(fixture.Root, "setup-token")).Trim());
        Assert.False(File.Exists(Path.Combine(fixture.Root, "setup-token.pending")));
        var extraction = Assert.Single(process.Commands, command =>
            command.Contains("sha256sum --check --strict", StringComparison.Ordinal));
        Assert.Contains("extracted.pending", extraction);
        Assert.Contains("/.verified", extraction);
        var digestArgument = SeedGuard.SafeShellQuote(state.Plan.Release.BundleSha256);
        Assert.Contains(SeedGuard.SafeShellQuote("--bundle-sha256 " + digestArgument)[1..^1], extraction);
        Assert.DoesNotContain("if [ -d ", extraction);
        Assert.Contains(SeedGuard.SafeShellQuote("management_args="
            + SeedGuard.SafeShellQuote("--management-address 203.0.113.10/32"))[1..^1], extraction);
        Assert.Contains("grep -qF -e '\\''--management-address'\\''", extraction);

        using var malformed = new HostFixture();
        var badHost = new SeedHost(new DownloadProcess("partial"u8.ToArray()));
        await Assert.ThrowsAsync<CliCommandException>(() =>
            badHost.InstallAsync(state, malformed.Root, release, CancellationToken.None));
        Assert.False(File.Exists(Path.Combine(malformed.Root, "setup-token")));
    }

    [Fact]
    public async Task ExplicitTokenRotationReplacesOnlyTheVerifiedLocalToken()
    {
        using var fixture = new HostFixture();
        var state = State();
        state.HostFingerprint = "SHA256:" + new string('A', 43);
        state.InstallationId = "municode-" + state.Id;
        var tokenPath = Path.Combine(fixture.Root, "setup-token");
        SeedFiles.WriteNew(tokenPath, Encoding.ASCII.GetBytes(new string('a', 64) + "\n"));
        var replacement = new string('b', 64);
        var process = new DownloadProcess(Encoding.ASCII.GetBytes(replacement));

        await new SeedHost(process).RotateSetupTokenAsync(state, fixture.Root, CancellationToken.None);

        Assert.Equal(replacement + "\n", File.ReadAllText(tokenPath));
        Assert.False(File.Exists(tokenPath + ".pending"));
        Assert.Contains("api-bootstrap rotate-token", process.Commands[0]);
        Assert.Contains("rm -f", process.Commands[^1]);
        Assert.All(process.Commands, command => Assert.DoesNotContain(replacement, command));
    }

    [Fact]
    public async Task DownloadedTokenMustHashToExactRemoteBytes()
    {
        using var fixture = new HostFixture();
        var release = ReleaseFiles(fixture.Root);
        var state = State();
        state.HostFingerprint = "SHA256:" + new string('A', 43);
        state.InstallationId = "workspaces-" + state.Id;
        var expected = new string('a', 64);
        var transfer = new string('b', 64);
        var host = new SeedHost(new DownloadProcess(Encoding.UTF8.GetBytes(expected),
            Encoding.UTF8.GetBytes(transfer)));
        await Assert.ThrowsAsync<CliCommandException>(() =>
            host.InstallAsync(state, fixture.Root, release, CancellationToken.None));
        Assert.False(File.Exists(Path.Combine(fixture.Root, "setup-token")));
        Assert.True(File.Exists(Path.Combine(fixture.Root, "setup-token.pending")));
    }

    [Fact]
    public async Task DownloadRejectsTrimmedButNoncanonicalTokenBytes()
    {
        using var fixture = new HostFixture();
        var release = ReleaseFiles(fixture.Root);
        var state = State();
        state.HostFingerprint = "SHA256:" + new string('A', 43);
        state.InstallationId = "workspaces-" + state.Id;
        var expected = Encoding.UTF8.GetBytes(new string('a', 64));
        var noncanonical = "\n".ToCharArray().Concat(new string('a', 64)).Select(character => (byte)character)
            .ToArray();
        var host = new SeedHost(new DownloadProcess(expected, noncanonical, true));
        await Assert.ThrowsAsync<CliCommandException>(() =>
            host.InstallAsync(state, fixture.Root, release, CancellationToken.None));
        Assert.False(File.Exists(Path.Combine(fixture.Root, "setup-token")));
    }

    [Fact]
    public async Task WorkspaceProviderStagingSendsTheCredentialOnlyOnPinnedStdin()
    {
        var process = new StdinProcess();
        var state = State();
        state.HostFingerprint = "SHA256:" + new string('A', 43);
        Assert.True(await new SeedHost(process).StageWorkspaceProviderAsync(
            state, "unused", "synthetic-provider-token", CancellationToken.None));
        Assert.DoesNotContain("synthetic-provider-token", string.Join(" ", process.Arguments), StringComparison.Ordinal);
        Assert.Contains("api-bootstrap stage-provider --stdin", process.Arguments[^1]);
        Assert.Contains("StrictHostKeyChecking=yes", process.Arguments);
        using var input = System.Text.Json.JsonDocument.Parse(process.Input);
        Assert.Equal("hetzner", input.RootElement.GetProperty("providerType").GetString());
        Assert.Equal("synthetic-provider-token", input.RootElement.GetProperty("credential").GetString());

        process.ExitCode = 1;
        Assert.False(await new SeedHost(process).StageWorkspaceProviderAsync(
            state, "unused", "synthetic-provider-token", CancellationToken.None));
    }

    [Fact]
    public async Task DefaultWorkspacePolicyIsUploadedOnStdinAndPassedOnlyToBundlesThatAcceptIt()
    {
        using var fixture = new HostFixture();
        var release = ReleaseFiles(fixture.Root);
        var workspace = new SeedWorkspaceDefaults("cx32", 4, 8, "161547269", 0.0128m, 8m, 0.044m, "EUR", "fixture");
        var state = State(workspace);
        state.HostFingerprint = "SHA256:" + new string('A', 43);
        state.InstallationId = "workspaces-" + state.Id;
        state.RegisterWorkspaceProvider = true;
        var process = new DownloadProcess(Encoding.UTF8.GetBytes(new string('a', 64)));
        await new SeedHost(process).InstallAsync(state, fixture.Root, release, CancellationToken.None);

        var upload = Assert.Single(process.Commands, command => command.Contains("workspace-defaults.json", StringComparison.Ordinal)
            && command.Contains("umask 077 && cat >", StringComparison.Ordinal));
        using var policy = JsonDocument.Parse(process.Inputs[upload]);
        var image = policy.RootElement.GetProperty("Images").GetProperty("ubuntu-24-04");
        Assert.Equal("ubuntu", image.GetProperty("Source").GetString());
        Assert.Equal("161547269", image.GetProperty("ProviderImageId").GetString());
        Assert.Equal("provider_seed", image.GetProperty("ProviderAccountId").GetString());
        Assert.Equal(["plan_seed"], policy.RootElement.GetProperty("Profiles").GetProperty("standard")
            .GetProperty("DefaultPlanIdsForNewWorkspaces").EnumerateArray().Select(value => value.GetString()));
        var extraction = Assert.Single(process.Commands, command =>
            command.Contains("sha256sum --check --strict", StringComparison.Ordinal));
        Assert.Contains("grep -qF -e '\\''--workspace-defaults'\\''", extraction);
        Assert.Contains("$management_args $defaults_args", extraction);

        var staged = new StdinProcess();
        Assert.True(await new SeedHost(staged).StageWorkspaceProviderAsync(
            state, "unused", "synthetic-provider-token", CancellationToken.None));
        using var input = JsonDocument.Parse(staged.Input);
        var defaults = input.RootElement.GetProperty("workspaceDefaults");
        Assert.Equal("provider_seed", defaults.GetProperty("providerAccountId").GetString());
        Assert.Equal("plan_seed", defaults.GetProperty("planId").GetString());
        Assert.Equal("nbg1", defaults.GetProperty("region").GetString());
        Assert.Equal("cx32", defaults.GetProperty("sku").GetString());

        state.RegisterWorkspaceProvider = false;
        using var optedOut = new HostFixture();
        var plain = new DownloadProcess(Encoding.UTF8.GetBytes(new string('a', 64)));
        await new SeedHost(plain).InstallAsync(state, optedOut.Root, ReleaseFiles(optedOut.Root), CancellationToken.None);
        Assert.DoesNotContain(plain.Commands, command => command.Contains("workspace-defaults", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LocalBuildUploadsItsOwnInventoryAndSelectsLocalTrustOnTheHost()
    {
        using var fixture = new HostFixture();
        var signed = new DownloadProcess(Encoding.UTF8.GetBytes(new string('a', 64)));
        var state = State();
        state.HostFingerprint = "SHA256:" + new string('A', 43);
        state.InstallationId = "workspaces-" + state.Id;
        await new SeedHost(signed).InstallAsync(state, fixture.Root, ReleaseFiles(fixture.Root), CancellationToken.None);
        Assert.Contains("checksums.txt.sigstore.json", signed.Uploads);
        Assert.DoesNotContain(signed.Commands, command => command.Contains("--trust", StringComparison.Ordinal));

        using var local = new HostFixture();
        // Build output keeps ordinary file modes; the plan's verified identity is what is enforced.
        var build = Path.Combine(local.Root, "local-build");
        Directory.CreateDirectory(build);
        string[] names = ["release-manifest.json", "municode-0.0.0-local-linux-any.tar.gz", "checksums.txt"];
        foreach (var name in names) File.WriteAllText(Path.Combine(build, name), "fixture");
        state.Plan = state.Plan with
        {
            Selection = state.Plan.Selection with { ReleaseTag = "municode-v0.0.0-local" },
            Release = state.Plan.Release with
            {
                Tag = "municode-v0.0.0-local", BundleName = names[1], Trust = "local-build"
            }
        };
        var process = new DownloadProcess(Encoding.UTF8.GetBytes(new string('a', 64)));
        await new SeedHost(process).InstallAsync(state, local.Root, build, CancellationToken.None);
        Assert.Equal(names, process.Uploads);
        var extraction = Assert.Single(process.Commands, command =>
            command.Contains("sha256sum --check --strict", StringComparison.Ordinal));
        Assert.Contains("municode-v0.0.0-local", extraction);
        Assert.Contains(" --trust local-build ", extraction);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("2001:db8::1")]
    public void ManagementAddressRequiresOneUsableIpv4(string address)
    {
        var state = State();
        state.Server = state.Server! with { Address = address };
        Assert.Throws<CliCommandException>(() => SeedHost.ManagementAddress(state));
    }

    private static string ReleaseFiles(string root)
    {
        var release = Path.Combine(root, "release");
        SeedFiles.CreateDirectory(release);
        foreach (var name in new[]
                 {
                     "release-manifest.json",
                     "municode-1.2.3-linux-any.tar.gz",
                     "checksums.txt",
                     "checksums.txt.sigstore.json"
                 })
            SeedFiles.WriteNew(Path.Combine(release, name), "fixture"u8);
        return release;
    }

    [Theory]
    [InlineData(46, "Bundled Docker image identity verification failed")]
    [InlineData(1, "A pinned SSH host operation failed")]
    public async Task InstallFailureShowsOnlySafeActionableDiagnostic(int exitCode, string expected)
    {
        using var fixture = new HostFixture();
        var state = State();
        state.HostFingerprint = "SHA256:" + new string('A', 43);
        state.InstallationId = "municode-" + state.Id;
        var process = new InstallFailureProcess(exitCode);

        var error = await Assert.ThrowsAsync<CliCommandException>(() =>
            new SeedHost(process).InstallAsync(state, fixture.Root, ReleaseFiles(fixture.Root), CancellationToken.None));

        Assert.Contains(expected, error.Message);
        Assert.DoesNotContain("synthetic-secret", error.Message);
        if (exitCode == 46)
        {
            Assert.Contains("rebuild the local bundle", error.Message);
            Assert.Contains("seed resume", error.Message);
        }
    }

    private sealed class InstallFailureProcess(int exitCode) : ISeedProcess
    {
        public Task<SeedProcessResult> RunAsync(
            string fileName, IReadOnlyList<string> arguments, byte[]? input, CancellationToken cancellationToken) =>
            Task.FromResult(new SeedProcessResult(
                fileName == "ssh" && arguments[^1].Contains("seed-start.sh", StringComparison.Ordinal) ? exitCode : 0,
                "synthetic-secret\nuntrusted remote diagnostic"));
    }

    private static string HostKey(int variant = 0)
    {
        var key = new byte[51];
        key[3] = 11;
        Encoding.ASCII.GetBytes("ssh-ed25519").CopyTo(key, 4);
        key[18] = 32;
        for (var index = 19; index < key.Length; index++) key[index] = (byte)(index + variant);
        return Convert.ToBase64String(key);
    }

    private static SeedState State(SeedWorkspaceDefaults? workspace = null) => new()
    {
        Id = new string('a', 32),
        Plan = new(
            new("hetzner", "nbg1", "cx22", "console.example.com", "api.example.com",
                "workspaces.example.net", "municode-v1.2.3"),
            new("account", "scope", "image", "linux/amd64", 2, 4096, 40,
                [new("vps", 10m, 0.01m, "EUR", "hourly", "none", "fixture")],
                DateTimeOffset.UtcNow, "fixture", Workspace: workspace),
            new("municode-v1.2.3", "municode", "https://github.com/muniperez/municode",
                new string('a', 40), "municode-1.2.3-linux-any.tar.gz",
                new string('b', 64), new string('c', 64), "github-sigstore")),
        Server = new("server", new string('a', 32), "nbg1", "cx22", "image", "203.0.113.10")
    };

    private sealed class ProcessFixture(string output) : ISeedProcess
    {
        public int CallCount { get; private set; }

        public Task<SeedProcessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            byte[]? input,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new SeedProcessResult(0, output));
        }
    }

    private sealed class RetrySshProcess(string? hostLine) : ISeedProcess
    {
        public List<(string FileName, IReadOnlyList<string> Arguments, byte[]? Input)> Calls { get; } = [];

        public Task<SeedProcessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            byte[]? input,
            CancellationToken cancellationToken)
        {
            Calls.Add((fileName, arguments, input));
            return Task.FromResult(Calls.Count == 1
                ? new SeedProcessResult(255, "")
                : new SeedProcessResult(0, hostLine is null ? "" : hostLine + "\n"));
        }
    }

    private sealed class PreparationFailureProcess(string diagnostic) : ISeedProcess
    {
        public int CallCount { get; private set; }
        public string Script { get; private set; } = "";

        public Task<SeedProcessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            byte[]? input,
            CancellationToken cancellationToken)
        {
            CallCount++;
            Assert.Equal("ssh", fileName);
            Assert.Null(input);
            if (CallCount == 1) return Task.FromResult(new SeedProcessResult(0, ""));
            Script = arguments[^1];
            return Task.FromResult(new SeedProcessResult(100, diagnostic));
        }
    }

    private sealed class UnavailableSshProcess : ISeedProcess
    {
        public int CallCount { get; private set; }

        public Task<SeedProcessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            byte[]? input,
            CancellationToken cancellationToken)
        {
            CallCount++;
            Assert.Equal("ssh-keyscan", fileName);
            Assert.Null(input);
            return Task.FromResult(new SeedProcessResult(255, ""));
        }
    }

    private sealed class RealKeygenProcess : ISeedProcess
    {
        public Task<SeedProcessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            byte[]? input,
            CancellationToken cancellationToken)
        {
            Assert.Equal("ssh-keygen", fileName);
            return SeedProcess.Default.RunAsync("/bin/sh",
                ["-c", "umask 022\nssh-keygen " + string.Join(" ", arguments.Select(SeedGuard.SafeShellQuote))],
                input, cancellationToken);
        }
    }

    private sealed class LocalSshProcess : ISeedProcess
    {
        public IReadOnlyList<string> Arguments { get; private set; } = [];

        public Task<SeedProcessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            byte[]? input,
            CancellationToken cancellationToken)
        {
            Assert.Equal("ssh", fileName);
            Arguments = arguments;
            return SeedProcess.Default.RunAsync("/bin/sh",
                ["-c", "export MUNICODE_SEED_INHERITED=inherited\n" + arguments[^1]],
                input, cancellationToken);
        }
    }

    private sealed class StdinProcess : ISeedProcess
    {
        public IReadOnlyList<string> Arguments { get; private set; } = [];
        public byte[] Input { get; private set; } = [];
        public int ExitCode { get; set; }

        public Task<SeedProcessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            byte[]? input,
            CancellationToken cancellationToken)
        {
            Assert.Equal("ssh", fileName);
            Arguments = arguments;
            Input = input!.ToArray();
            return Task.FromResult(new SeedProcessResult(ExitCode, ""));
        }
    }

    private sealed class DownloadProcess(
        byte[] token,
        byte[]? transfer = null,
        bool transferIsRaw = false) : ISeedProcess
    {
        public List<string> Commands { get; } = [];
        public List<string> Uploads { get; } = [];
        public Dictionary<string, byte[]> Inputs { get; } = [];

        public Task<SeedProcessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            byte[]? input,
            CancellationToken cancellationToken)
        {
            if (fileName == "ssh")
            {
                Commands.Add(arguments[^1]);
                if (input is not null) Inputs[arguments[^1]] = input.ToArray();
            }
            if (fileName == "ssh" && arguments[^1].Contains("sha256sum ", StringComparison.Ordinal))
            {
                var remoteBytes = token.Concat("\n"u8.ToArray()).ToArray();
                return Task.FromResult(new SeedProcessResult(0,
                    Convert.ToHexStringLower(SHA256.HashData(remoteBytes)) + "\n"));
            }
            if (fileName == "scp")
            {
                var destination = arguments[^1];
                if (destination.StartsWith("root@", StringComparison.Ordinal))
                    Uploads.Add(Path.GetFileName(arguments[^2]));
                else
                {
                    SeedFiles.WriteNew(destination,
                        transferIsRaw ? transfer!
                            : (transfer ?? token).Concat("\n"u8.ToArray()).ToArray());
                }
            }
            return Task.FromResult(new SeedProcessResult(0, ""));
        }
    }

    private sealed class HostFixture : IDisposable
    {
        public HostFixture()
        {
            Root = SeedTestDirectory.Create("host");
        }

        public string Root { get; }
        public void Dispose() => Directory.Delete(Root, true);
    }
}
