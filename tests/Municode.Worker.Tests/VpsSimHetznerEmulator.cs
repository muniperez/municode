// SPDX-License-Identifier: MPL-2.0

using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Municode.Tests.VpsSim;

// Shared fixture for the .NET contract tests against tools/vps-sim/hetzner.py (fake driver, loopback only).
// Also compiled into Municode.Cli.Tests; select both suites with
// --filter 'FullyQualifiedName~VpsSimHetzner|FullyQualifiedName~SeedProviderEmulator' or Category=VpsSimContract.
internal sealed class HetznerEmulator : IAsyncDisposable
{
    public const string Category = "VpsSimContract";
    public const string Token = "vps-sim-test-only";

    private static readonly Lazy<string?> Python = new(FindPython);
    private readonly Process _process;

    private HetznerEmulator(Process process, Uri baseUri)
    {
        _process = process;
        BaseUri = baseUri;
        Api = NewClient(baseUri);
        Api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
    }

    public static string? SkipReason => Python.Value is null
        ? "python3 is not on PATH; the Hetzner emulator contract tests need it." : null;

    public Uri BaseUri { get; }

    // Direct, authenticated emulator access for setup and for checking what the production client sent.
    public HttpClient Api { get; }

    public static HttpClient NewClient(Uri baseUri) =>
        new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false })
        { BaseAddress = baseUri, Timeout = TimeSpan.FromSeconds(15) };

    public static async Task<HetznerEmulator> StartAsync()
    {
        var python = Python.Value ?? throw new InvalidOperationException(SkipReason);
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Municode.slnx")))
            root = root.Parent;
        if (root is null) throw new InvalidOperationException("Could not locate the repository root.");

        var start = new ProcessStartInfo(python)
        {
            WorkingDirectory = root.FullName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.Environment.Clear();
        start.Environment["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin";
        start.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        foreach (var argument in new[]
                 {
                     "-B", Path.Combine(root.FullName, "tools", "vps-sim", "hetzner.py"),
                     "--host", "127.0.0.1", "--port", "0"
                 })
            start.ArgumentList.Add(argument);
        var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the emulator.");
        _ = process.StandardError.ReadToEndAsync();
        try
        {
            var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
            if (!Uri.TryCreate(line, UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttp
                || !IPAddress.IsLoopback(IPAddress.Parse(address.Host)) || address.AbsolutePath != "/v1/")
                throw new InvalidOperationException("The emulator did not report a loopback /v1/ endpoint.");
            return new HetznerEmulator(process, address);
        }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            process.Dispose();
            throw;
        }
    }

    public async Task<JsonElement> GetAsync(string path) =>
        await Api.GetFromJsonAsync<JsonElement>(path);

    public async Task<HttpStatusCode> StatusAsync(string path)
    {
        using var response = await Api.GetAsync(path);
        return response.StatusCode;
    }

    public async Task<JsonElement> PostAsync(string path, object body)
    {
        using var response = await Api.PostAsJsonAsync(path, body);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    public async Task DeleteAsync(string path)
    {
        using var response = await Api.DeleteAsync(path);
        Assert.True(response.IsSuccessStatusCode, $"Emulator DELETE {path} returned HTTP {(int)response.StatusCode}.");
    }

    public async Task AddFaultsAsync(params object[] faults)
    {
        using var response = await Api.PostAsJsonAsync("/__vps-sim/faults", new { faults });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    public async Task<string[]> FiredFaultsAsync() =>
        (await GetAsync("/__vps-sim/faults")).GetProperty("fired").EnumerateArray()
            .Select(item => item.GetProperty("method").GetString() + " " + item.GetProperty("path").GetString()
                + " " + item.GetProperty("kind").GetString())
            .ToArray();

    // POST servers answers `initializing` before the driver settles, like Hetzner's asynchronous create.
    public async Task WaitForRunningAsync(string serverId)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var server = (await GetAsync("servers/" + serverId)).GetProperty("server");
            if (server.GetProperty("status").GetString() == "running") return;
            await Task.Delay(25);
        }
        Assert.Fail("Emulator server did not reach running.");
    }

    public async ValueTask DisposeAsync()
    {
        Api.Dispose();
        if (!_process.HasExited) _process.Kill(entireProcessTree: true);
        await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        _process.Dispose();
    }

    private static string? FindPython()
    {
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (directory.Length == 0) continue;
            var candidate = Path.Combine(directory, OperatingSystem.IsWindows() ? "python3.exe" : "python3");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}

// Skips with a reason, rather than failing, when the emulator cannot run on this machine.
public sealed class VpsSimFactAttribute : FactAttribute
{
    public VpsSimFactAttribute() => Skip = HetznerEmulator.SkipReason;
}

public sealed class VpsSimTheoryAttribute : TheoryAttribute
{
    public VpsSimTheoryAttribute() => Skip = HetznerEmulator.SkipReason;
}
