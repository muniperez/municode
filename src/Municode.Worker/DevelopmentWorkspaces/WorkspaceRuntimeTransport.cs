using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Municode.Common.Models;
using Municode.Common.Services;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Municode.Worker.DevelopmentWorkspaces;

public sealed record WorkspaceRuntimeTarget(string VmId, long Generation, string Kind, string Address, string HostFingerprint);

/// <summary>Provisioning progress on a stock Ubuntu VM: Unreachable, NotStarted, Running, Provisioned or Failed.</summary>
public sealed record WorkspaceProvisionStatus(string State, string? Error = null);

public interface IWorkspaceRuntimeTransport
{
    Task<bool> CheckSshReadinessAsync(WorkspaceRuntimeTarget target, CancellationToken ct) =>
        throw new NotSupportedException("Pinned SSH readiness is required before ephemeral bootstrap.");
    Task<JsonElement> CallAsync(WorkspaceRuntimeTarget target, string operationId, string action, object? arguments, CancellationToken ct);
    Task<JsonElement> VolumeProbeAsync(WorkspaceRuntimeTarget target, string deviceId, CancellationToken ct);
    Task<JsonElement> VolumeFormatAsync(WorkspaceRuntimeTarget target, string deviceId, CancellationToken ct);
    Task<JsonElement> BootstrapAsync(WorkspaceRuntimeTarget target, object config, object enrollment, CancellationToken ct);
    Task<string> IssueT3SessionAsync(WorkspaceRuntimeTarget target, string operationId, int ttlSeconds, CancellationToken ct);
    Task<string> ReadConnectCredentialAsync(WorkspaceRuntimeTarget target, CancellationToken ct);
    Task<bool> CheckConnectAdmissionAsync(WorkspaceRuntimeTarget target, CancellationToken ct);
    Task StageRepositoryCredentialAsync(WorkspaceRuntimeTarget target, JsonElement credential, CancellationToken ct);
    Task<JsonElement?> ReadRepositoryCredentialAsync(WorkspaceRuntimeTarget target, CancellationToken ct) =>
        throw new NotSupportedException("Repository credential readback is required for safe retirement.");
    Task VerifyGitRecoverySourceAsync(WorkspaceRuntimeTarget target, DevelopmentWorkspaceGitRecoverySource source, CancellationToken ct) =>
        throw new NotSupportedException("Saved Git source verification is required before recovery bootstrap.");
    Task<WorkspaceProvisionStatus> GetProvisionStatusAsync(WorkspaceRuntimeTarget target, string recipeSha256, CancellationToken ct) =>
        throw new NotSupportedException("Stock Ubuntu workspace provisioning is unavailable.");
    Task StartProvisioningAsync(WorkspaceRuntimeTarget target, string payloadDirectory, string recipeSha256, CancellationToken ct) =>
        throw new NotSupportedException("Stock Ubuntu workspace provisioning is unavailable.");
}

public sealed class WorkspaceRuntimeTransport(IOptions<WorkspaceSshOptions> options) : IWorkspaceRuntimeTransport
{
    // SSH.NET accepts octal digits as a decimal argument, not POSIX bit values.
    internal const short PrivateDirectoryMode = 700;
    internal const short PrivateFileMode = 600;
    internal const short RepositoryCredentialDirectoryMode = 711;
    internal const short RepositoryCredentialFileMode = 400;

    internal ConnectionInfo Connection(WorkspaceRuntimeTarget target)
    {
        if (!IPAddress.TryParse(target.Address, out var address) || IPAddress.IsLoopback(address) ||
            target.HostFingerprint.Length != 50 || !target.HostFingerprint.StartsWith("SHA256:", StringComparison.Ordinal))
            throw new InvalidOperationException("Verified provider address and generation SSH host identity are required.");
        var key = options.Value.ReadPrivateKey();
        return new PrivateKeyConnectionInfo(target.Address, 22, "root", key) { Timeout = TimeSpan.FromSeconds(10) };
    }

    internal SshClient Client(WorkspaceRuntimeTarget target)
    {
        var client = new SshClient(Connection(target));
        Pin(client, target);
        return client;
    }

    private static void Pin(BaseClient client, WorkspaceRuntimeTarget target) =>
        client.HostKeyReceived += (_, key) => key.CanTrust = CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes("SHA256:" + key.FingerPrintSHA256), Encoding.ASCII.GetBytes(target.HostFingerprint));

    public async Task<bool> CheckSshReadinessAsync(WorkspaceRuntimeTarget target, CancellationToken ct)
    {
        using var client = Client(target);
        try
        {
            await client.ConnectAsync(ct);
            return true;
        }
        catch (Exception error) when (!ct.IsCancellationRequested && IsTemporarySshConnectFailure(error))
        {
            return false;
        }
    }

    internal static bool IsTemporarySshConnectFailure(Exception error) =>
        error is SshOperationTimeoutException ||
        error is SocketException { SocketErrorCode: SocketError.ConnectionRefused or SocketError.TimedOut };

    public async Task<JsonElement> CallAsync(WorkspaceRuntimeTarget target, string operationId, string action, object? arguments, CancellationToken ct) =>
        Parse(await ExecuteAsync(target, CallCommand(target, operationId, action, arguments), ct));

    internal static string CallCommand(WorkspaceRuntimeTarget target, string operationId, string action, object? arguments)
    {
        var payload = JsonSerializer.SerializeToElement(arguments ?? new { });
        var request = payload.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
        request["vmId"] = JsonSerializer.SerializeToElement(target.VmId);
        request["generation"] = JsonSerializer.SerializeToElement(target.Generation);
        request["operationId"] = JsonSerializer.SerializeToElement(operationId);
        request["action"] = JsonSerializer.SerializeToElement(action);
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request) + "\n"));
        return $"printf '%s' '{encoded}' | base64 -d | python3 -B /opt/municode-workspace/runtime.py call";
    }

    public async Task<JsonElement> VolumeProbeAsync(WorkspaceRuntimeTarget target, string deviceId, CancellationToken ct) =>
        Parse(await ExecuteAsync(target, VolumeCommand("volume-probe", deviceId), ct));

    public async Task<JsonElement> VolumeFormatAsync(WorkspaceRuntimeTarget target, string deviceId, CancellationToken ct) =>
        Parse(await ExecuteAsync(target, VolumeCommand("volume-format", deviceId), ct));

    internal static string VolumeCommand(string action, string deviceId)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(deviceId, "^[A-Za-z0-9][A-Za-z0-9_.:-]{0,127}$"))
            throw new InvalidOperationException("Invalid volume device identity.");
        return $"python3 -B /opt/municode-workspace/bootstrap.py {action} --device /dev/disk/by-id/{deviceId} --provider-device-id {deviceId}";
    }

    public async Task<JsonElement> BootstrapAsync(WorkspaceRuntimeTarget target, object config, object enrollment, CancellationToken ct)
    {
        using (var sftp = new SftpClient(Connection(target)) { OperationTimeout = TimeSpan.FromSeconds(15) })
        {
            Pin(sftp, target);
            await sftp.ConnectAsync(ct);
            foreach (var directory in new[] { "/etc/municode-workspace", "/run/municode-workspace" })
            {
                if (!sftp.Exists(directory)) sftp.CreateDirectory(directory);
                sftp.ChangePermissions(directory, PrivateDirectoryMode);
            }
            Upload(sftp, "/etc/municode-workspace/runtime.json", config);
            Upload(sftp, "/run/municode-workspace/enrollment.json", enrollment);
        }
        return Parse(await ExecuteAsync(target, "python3 -B /opt/municode-workspace/bootstrap.py bootstrap", ct));
    }

    internal const string ProvisionSource = "/opt/municode-image-source";
    internal const string ProvisionUnit = "municode-provision.service";

    public async Task<WorkspaceProvisionStatus> GetProvisionStatusAsync(WorkspaceRuntimeTarget target, string recipeSha256, CancellationToken ct)
    {
        string output;
        try { output = await ExecuteAsync(target, ProvisionStatusCommand(), ct); }
        // A fresh VM may still be applying its first-boot host identity; the caller enforces the deadline.
        catch (Exception error) when (!ct.IsCancellationRequested && error is SshException or SocketException or SshOperationTimeoutException
            or WorkspaceAccountPendingException)
        {
            return new("Unreachable");
        }
        return ReadProvisionStatus(Parse(output), recipeSha256);
    }

    internal static string ProvisionStatusCommand()
    {
        const string script = """
            import json, pathlib, subprocess
            path = pathlib.Path("/var/lib/municode-provision/result.json")
            result = json.loads(path.read_text()) if path.is_file() else None
            unit = subprocess.run(["systemctl", "show", "-p", "ActiveState", "--value", "municode-provision.service"],
                                  capture_output=True, text=True, timeout=30).stdout.strip()
            print(json.dumps({"result": result, "unit": unit}))
            """;
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(script));
        return $"printf '%s' '{encoded}' | base64 -d | python3 -I -B -";
    }

    internal static WorkspaceProvisionStatus ReadProvisionStatus(JsonElement status, string recipeSha256)
    {
        if (status.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object)
        {
            var state = result.TryGetProperty("state", out var s) ? s.GetString() : null;
            if (state == "Provisioned")
                return result.TryGetProperty("recipeSha256", out var sha) && sha.GetString() == recipeSha256
                    ? new("Provisioned") : new("Failed", "The VM was provisioned from a different recipe.");
            if (state == "Failed")
                return new("Failed", result.TryGetProperty("error", out var e) ? Bounded(e.GetString()) : null);
        }
        return (status.TryGetProperty("unit", out var unit) ? unit.GetString() : null) switch
        {
            "active" or "activating" or "deactivating" or "reloading" => new("Running"),
            "failed" => new("Failed", "Provisioning stopped without a result."),
            _ => new("NotStarted")
        };
    }

    private static string? Bounded(string? value) =>
        value is null ? null : new string(value.Where(c => !char.IsControl(c)).Take(400).ToArray());

    public async Task StartProvisioningAsync(WorkspaceRuntimeTarget target, string payloadDirectory, string recipeSha256, CancellationToken ct)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(recipeSha256, "^[0-9a-f]{64}$"))
            throw new InvalidOperationException("Invalid workspace recipe digest.");
        var root = new DirectoryInfo(payloadDirectory);
        if (!File.Exists(Path.Combine(root.FullName, "image", "build.py")))
            throw new InvalidOperationException("The workspace provisioning recipe is missing from this worker build.");
        using (var sftp = new SftpClient(Connection(target)) { OperationTimeout = TimeSpan.FromSeconds(30) })
        {
            Pin(sftp, target);
            await sftp.ConnectAsync(ct);
            UploadDirectory(sftp, root, ProvisionSource, ct);
        }
        Parse(await ExecuteAsync(target, StartProvisionCommand(recipeSha256), ct));
    }

    internal static string StartProvisionCommand(string recipeSha256) =>
        $"systemd-run --quiet --unit={ProvisionUnit} --property=WorkingDirectory={ProvisionSource} " +
        $"/usr/bin/python3 -I -B {ProvisionSource}/image/build.py provision " +
        $"--acknowledgement PROVISION-FRESH-STOCK-WORKSPACE-VM --recipe-sha256 {recipeSha256} && echo '{{\"started\":true}}'";

    private static void UploadDirectory(SftpClient client, DirectoryInfo source, string destination, CancellationToken ct)
    {
        if (!client.Exists(destination)) client.CreateDirectory(destination);
        client.ChangePermissions(destination, 755);
        foreach (var file in source.EnumerateFiles())
        {
            ct.ThrowIfCancellationRequested();
            using (var input = file.OpenRead()) client.UploadFile(input, destination + "/" + file.Name, true);
            client.ChangePermissions(destination + "/" + file.Name, 644);
        }
        foreach (var directory in source.EnumerateDirectories().Where(x => x.Name != "__pycache__"))
            UploadDirectory(client, directory, destination + "/" + directory.Name, ct);
    }

    public async Task VerifyGitRecoverySourceAsync(WorkspaceRuntimeTarget target, DevelopmentWorkspaceGitRecoverySource source, CancellationToken ct)
    {
        var result = Parse(await ExecuteAsync(target, GitRecoveryCommand(target, source), ct));
        if (!result.TryGetProperty("verified", out var verified) || verified.ValueKind != JsonValueKind.True)
        {
            var changed = result.TryGetProperty("reasonCode", out var reason) && reason.GetString() == "saved_source_ref_changed";
            throw new DevelopmentWorkspaceException(changed
                ? "workspace_git_recovery_source_changed" : "workspace_git_recovery_source_unavailable",
                "The saved Git source could not be verified; recovery does not fall back to the original base.");
        }
    }

    internal static string GitRecoveryCommand(WorkspaceRuntimeTarget target, DevelopmentWorkspaceGitRecoverySource source)
    {
        if (target.Kind != "ephemeral" || source.Generation < 1 || source.Generation != target.Generation - 1
            || source.RemoteRef != $"refs/heads/workspaces/{target.VmId}/g{source.Generation}"
            || source.Commit.Length != 40 || !source.Commit.All(Uri.IsHexDigit)
            || !Uri.TryCreate(source.Repository, UriKind.Absolute, out var uri) || uri.Scheme != "https"
            || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new InvalidOperationException("Saved Git source is not bound to the prior generation and exact repository.");
        var payload = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(source, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        const string program = """
            import importlib.util,json,sys
            source=json.load(sys.stdin)
            spec=importlib.util.spec_from_file_location("saved_source","/opt/municode-workspace/runtime.py")
            runtime=importlib.util.module_from_spec(spec)
            spec.loader.exec_module(runtime)
            try:
                origin=runtime.canonical_remote(source["repository"])
                actual=runtime.Git().command("/","ls-remote","--refs","--",origin,source["remoteRef"])
                verified=actual==source["commit"]+"\t"+source["remoteRef"]
                result={"verified":verified,"reasonCode":None if verified else "saved_source_ref_changed"}
            except runtime.Blocked:
                result={"verified":False,"reasonCode":"saved_source_unavailable"}
            print(json.dumps(result))
            """;
        return $"printf '%s' '{payload}' | base64 -d | python3 -B -c '{program}'";
    }

    public async Task StageRepositoryCredentialAsync(WorkspaceRuntimeTarget target, JsonElement credential, CancellationToken ct)
    {
        using var sftp = new SftpClient(Connection(target)) { OperationTimeout = TimeSpan.FromSeconds(15) };
        Pin(sftp, target);
        await sftp.ConnectAsync(ct);
        const string directory = "/run/municode-git";
        if (!sftp.Exists(directory)) sftp.CreateDirectory(directory);
        sftp.ChangePermissions(directory, RepositoryCredentialDirectoryMode);
        const string path = directory + "/credential.json";
        Upload(sftp, path, credential);
        var attributes = sftp.GetAttributes(path);
        attributes.UserId = 2000; attributes.GroupId = 2000;
        sftp.SetAttributes(path, attributes);
        sftp.ChangePermissions(path, RepositoryCredentialFileMode);
    }

    public async Task<JsonElement?> ReadRepositoryCredentialAsync(WorkspaceRuntimeTarget target, CancellationToken ct)
    {
        using var sftp = new SftpClient(Connection(target)) { OperationTimeout = TimeSpan.FromSeconds(15) };
        Pin(sftp, target);
        await sftp.ConnectAsync(ct);
        const string path = "/run/municode-git/credential.json";
        if (!sftp.Exists(path)) return null;
        using var stream = sftp.OpenRead(path);
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        int count;
        while ((count = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + count > 16384)
                throw new InvalidOperationException("Repository credential exceeds the bounded readback size.");
            buffer.Write(chunk, 0, count);
        }
        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }

    public Task<string> IssueT3SessionAsync(WorkspaceRuntimeTarget target, string operationId, int ttlSeconds, CancellationToken ct) =>
        ExecuteAsync(target, IssueT3SessionCommand(target, operationId, ttlSeconds), ct);

    internal static string IssueT3SessionCommand(WorkspaceRuntimeTarget target, string operationId, int ttlSeconds)
    {
        if (operationId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')) ||
            target.VmId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')) || ttlSeconds is < 60 or > 3600)
            throw new InvalidOperationException("Invalid generation session request.");
        return $"python3 -B /opt/municode-workspace/issue-t3-session.py --vm-id {target.VmId} --generation {WorkspaceBootstrap.Generation(target.Generation)} --operation-id {operationId} --subject municode-gateway --ttl {ttlSeconds} --scope terminal:operate --scope orchestration:operate --scope terminal:read --scope orchestration:read --scope source-control:write --scope filesystem:read";
    }

    public Task<string> ReadConnectCredentialAsync(WorkspaceRuntimeTarget target, CancellationToken ct)
        => ExecuteAsync(target, ConnectCredentialCommand(target), ct);

    public async Task<bool> CheckConnectAdmissionAsync(WorkspaceRuntimeTarget target, CancellationToken ct)
    {
        try
        {
            return IsConnectAdmission(target, await ExecuteAsync(target, ConnectAdmissionCommand(target), ct));
        }
        catch (Exception error) when (error is InvalidOperationException or SshException or IOException or SocketException)
        {
            return false;
        }
    }

    internal static bool IsConnectAdmission(WorkspaceRuntimeTarget target, string response)
    {
        try
        {
            var proof = Parse(response);
            return proof.TryGetProperty("type", out var type) && type.GetString() == "ConnectManagementAdmission" &&
                proof.TryGetProperty("admitted", out var admitted) && admitted.ValueKind == JsonValueKind.True &&
                proof.TryGetProperty("vmId", out var vm) && vm.GetString() == target.VmId &&
                proof.TryGetProperty("generation", out var generation) && generation.TryGetInt64(out var value) &&
                value == target.Generation;
        }
        catch (Exception error) when (error is InvalidOperationException or JsonException)
        {
            return false;
        }
    }

    internal static string ConnectCredentialCommand(WorkspaceRuntimeTarget target) => ConnectManagementCommand(target, "credential");
    internal static string ConnectAdmissionCommand(WorkspaceRuntimeTarget target) => ConnectManagementCommand(target, "admission");

    private static string ConnectManagementCommand(WorkspaceRuntimeTarget target, string action)
    {
        if (target.Kind != "primary" || target.Generation <= 0 || string.IsNullOrEmpty(target.VmId) ||
            target.VmId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
            throw new InvalidOperationException("Invalid generation credential request.");
        return $"python3 -B /opt/municode-workspace/t3_connect.py {action} --vm-id {target.VmId} --generation {WorkspaceBootstrap.Generation(target.Generation)}";
    }

    private async Task<string> ExecuteAsync(WorkspaceRuntimeTarget target, string commandText, CancellationToken ct)
    {
        using var client = Client(target);
        await client.ConnectAsync(ct);
        using var command = client.CreateCommand(commandText);
        command.CommandTimeout = TimeSpan.FromSeconds(75);
        await command.ExecuteAsync(ct);
        if (string.IsNullOrWhiteSpace(command.Result) && command.ExitStatus != 0 && IsPasswordChangePending(command.Error))
            throw new WorkspaceAccountPendingException();
        if (command.Result.Length > 1024 * 1024 || string.IsNullOrWhiteSpace(command.Result))
            throw new InvalidOperationException("Workspace management returned no bounded response.");
        if (command.ExitStatus != 0 && !command.Result.TrimStart().StartsWith('{'))
            throw new InvalidOperationException("Workspace management command failed; credentials and command output were withheld.");
        return command.Result.Trim();
    }

    // PAM rejects key sessions while first boot still has a provider-expired root password (cleared by cloud-init runcmd).
    internal static bool IsPasswordChangePending(string? error) =>
        error is not null && error.Contains("Password change required but no TTY available", StringComparison.Ordinal);

    private static void Upload(SftpClient client, string path, object payload)
    {
        var staged = path + ".staged";
        using var stream = client.Open(staged, FileMode.Create, FileAccess.Write);
        client.ChangePermissions(staged, PrivateFileMode);
        stream.Write(JsonSerializer.SerializeToUtf8Bytes(payload));
        stream.Flush(); stream.Close();
        if (client.Exists(path)) client.DeleteFile(path);
        client.RenameFile(staged, path);
    }

    private static JsonElement Parse(string value)
    {
        using var json = JsonDocument.Parse(value);
        return json.RootElement.Clone();
    }
}

internal sealed class WorkspaceAccountPendingException()
    : InvalidOperationException("Workspace root account is still completing first-boot setup.");
