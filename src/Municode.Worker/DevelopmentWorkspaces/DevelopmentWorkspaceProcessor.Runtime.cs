using System.Globalization;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Municode.Common.Models;
using Municode.Common.Services;

namespace Municode.Worker.DevelopmentWorkspaces;

public sealed partial class DevelopmentWorkspaceProcessor
{
    internal static double? ActivityTimestamp(JsonElement status) =>
        status.TryGetProperty("activityAt", out var useful) && useful.ValueKind != JsonValueKind.Null &&
        useful.TryGetDouble(out var seconds) ? seconds : null;

    // Records the guest's layout 2 checkpoint freshness without moving the last-success time backward.
    // Returns whether anything changed.
    private bool ApplyCheckpointStatus(DevelopmentWorkspace owner, JsonElement checkpoint)
    {
        var state = checkpoint.TryGetProperty("state", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
        if (state is not ("Fresh" or "Stale" or "Failed" or "Missing" or "Unavailable")) return false;
        var previous = (owner.LastCheckpointAt, owner.CheckpointStatus);
        if (checkpoint.TryGetProperty("completedAt", out var completed) && completed.ValueKind == JsonValueKind.Number &&
            completed.TryGetDouble(out var seconds) && seconds > 0 && seconds < 253402300799)
        {
            var at = DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000));
            // Tolerate small guest clock skew; never record a time in the future.
            if (at <= Now.AddMinutes(5))
            {
                if (at > Now) at = Now;
                if (owner.LastCheckpointAt is null || at >= owner.LastCheckpointAt) owner.LastCheckpointAt = at;
            }
        }
        owner.CheckpointStatus = state;
        return previous != (owner.LastCheckpointAt, owner.CheckpointStatus);
    }

    private async Task RefreshRuntimeAsync(DevelopmentWorkspace workspace, DevelopmentWorkspaceVm vm, string operationId, CancellationToken ct, bool allowRevive = false, bool publishRoute = true)
    {
        if (!policy.Value.Images.TryGetValue(vm.ImageId, out var image) || !image.RuntimeQualified ||
            image.ProviderAccountId != vm.ProviderAccountId || image.ProviderImageId != vm.ProviderImage ||
            !string.Equals(image.ManifestSha256, vm.ImageManifestSha256, StringComparison.OrdinalIgnoreCase) ||
            !image.HasSupportedT3Protocol())
            throw new InvalidOperationException("The reserved workspace image has no matching qualified T3 registration.");
        var status = Result(await runtime.CallAsync(Target(vm), operationId, "status", null, ct));
        if (status.GetProperty("vmId").GetString() != vm.Id || status.GetProperty("generation").GetInt64() != vm.Generation ||
            status.GetProperty("kind").GetString() != vm.Kind)
            throw new InvalidOperationException("Runtime identity differs from its reserved generation.");
        var phase = status.GetProperty("phase").GetString();
        if (phase == "StorageUnavailable" && vm.Kind == DevelopmentWorkspaceVmKinds.Primary &&
            vm.Phase == "ready" && vm.DesiredState == "running")
        {
            await RecordUnavailableStorageAsync(vm, operationId, ct);
            return;
        }
        if (phase != "Ready")
            throw new InvalidOperationException("Runtime readiness differs from its reserved generation.");
        var port = await tunnels.EnsureAsync(Target(vm), ct);
        string credential;
        var credentialRef = vm.RuntimeCredentialRef;
        DateTimeOffset expires;
        if (credentialRef is null || vm.RuntimeTokenExpiresAt < Now.AddMinutes(2) || vm.RuntimeTokenExpiresAt is null)
        {
            credential = await runtime.IssueT3SessionAsync(Target(vm), operationId, Math.Clamp(options.Value.SessionLifetimeSeconds, 300, 3600), ct);
            if (credential.Length is < 32 or > 8192 || credential.Any(char.IsWhiteSpace))
                throw new InvalidOperationException("Headless T3 session issuance did not return a bounded opaque bearer.");
            var stored = await StoreAsync(vm, "t3", credential, ct);
            credentialRef = JsonSerializer.Serialize(stored, Json);
        }
        else credential = await SecretAsync(credentialRef, ct);
        using var http = T3Client(port, credential);
        var descriptor = await GetJsonAsync(http, "/.well-known/t3/environment", ct);
        if (descriptor.GetProperty("serverVersion").GetString() != image.T3Version ||
            descriptor.GetProperty("orchestrationProtocolVersion").GetInt32() != image.T3EnvironmentProtocol ||
            !descriptor.TryGetProperty("environmentId", out var environment) || string.IsNullOrEmpty(environment.GetString()))
            throw new InvalidOperationException("The actual T3 descriptor differs from the qualified image protocol.");
        var session = await GetJsonAsync(http, "/api/auth/session", ct);
        if (!session.GetProperty("authenticated").GetBoolean() ||
            !DateTimeOffset.TryParse(session.GetProperty("expiresAt").GetString(), CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out expires) || expires <= Now.AddSeconds(60))
            throw new InvalidOperationException("The actual T3 bearer session is not ready.");
        await VerifyWebSocketAsync(http, port, ct);
        var previews = publishRoute ? await ProbePreviewsAsync(vm, ct) : new Dictionary<string, int>();
        string? connectCredentialRef = null;
        if (previews.ContainsKey("connect"))
        {
            connectCredentialRef = await db.DevelopmentWorkspaceGatewayRoutes.AsNoTracking()
                .Where(x => x.VmId == vm.Id && x.Generation == vm.Generation && x.Service == "connect")
                .Select(x => x.T3CredentialReference).SingleOrDefaultAsync(ct);
            if (connectCredentialRef is null)
            {
                try
                {
                    var connectCredential = await runtime.ReadConnectCredentialAsync(Target(vm), ct);
                    if (connectCredential.Length is < 32 or > 256 || connectCredential.Any(char.IsWhiteSpace))
                        throw new InvalidOperationException("Connect management credential is not a bounded opaque bearer.");
                    connectCredentialRef = JsonSerializer.Serialize(await StoreAsync(vm, "connect", connectCredential, ct), Json);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // The optional receiver can disappear between admission and export; never hide usable T3.
                    previews.Remove("connect");
                }
            }
        }
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var fresh = await db.DevelopmentWorkspaceVms.SingleAsync(x => x.Id == vm.Id, ct);
        if (fresh.Generation != vm.Generation || fresh.OperationId != vm.OperationId ||
            (fresh.OperationId ?? fresh.AllocationOperationId) != operationId ||
            (publishRoute && fresh.DesiredState != "running" && fresh.Phase is not ("draining" or "awaiting_git_save")))
            throw new InvalidOperationException("Runtime route publication lost its generation authority.");
        fresh.RuntimeCredentialRef = credentialRef; fresh.RuntimeTokenExpiresAt = expires;
        fresh.LastHeartbeatAt = Now; fresh.Revision++; fresh.UpdatedAt = Now;
        if (publishRoute && fresh.Phase == "ready" && fresh.DesiredState == "running" &&
            fresh.ErrorCode == DevelopmentWorkspaceService.RetainedStorageUnavailable)
        {
            fresh.ErrorCode = null; fresh.ErrorMessage = null; fresh.GatewayReady = true;
        }
        // Best-effort telemetry: an old image or an invalid sample only clears the metrics.
        fresh.RuntimeCapabilities = DevelopmentWorkspaceService.NormalizeCapabilities(status);
        fresh.ResourceSampleJson = DevelopmentWorkspaceService.NormalizeResourceSample(status, fresh.Id, fresh.Generation, Now);
        fresh.ResourceSampleGeneration = fresh.Generation; fresh.ResourceSampleReceivedAt = Now;
        if (fresh.Kind == "primary" && status.TryGetProperty("checkpoint", out var checkpoint) &&
            checkpoint.ValueKind == JsonValueKind.Object)
        {
            var owner = await db.DevelopmentWorkspaces.SingleAsync(x => x.Id == fresh.WorkspaceId, ct);
            if (owner.StorageLayout == 2 && ApplyCheckpointStatus(owner, checkpoint)) { owner.Revision++; owner.UpdatedAt = Now; }
        }
        if (fresh.Kind == "primary" && status.TryGetProperty("backup", out var backup))
        {
            var owner = await db.DevelopmentWorkspaces.SingleAsync(x => x.Id == fresh.WorkspaceId, ct);
            var previous = (owner.LastBackupAt, owner.BackupStatus);
            var state = backup.GetProperty("state").GetString();
            if (state is "Fresh" or "Stale" && backup.TryGetProperty("verifiedAt", out var verified) &&
                verified.TryGetDouble(out var timestamp) && timestamp > 0)
            {
                var at = DateTimeOffset.FromUnixTimeMilliseconds(checked((long)(timestamp * 1000)));
                if (at <= Now && (owner.LastBackupAt is null || at >= owner.LastBackupAt))
                {
                    owner.LastBackupAt = at; owner.BackupStatus = state;
                }
            }
            else if (state is "Failed" or "AwaitingOffHostAcknowledgement" || owner.LastBackupAt is null)
                owner.BackupStatus = state;
            if (owner.LastBackupAt is { } last && last < Now.AddDays(-1) && owner.BackupStatus == "Fresh")
                owner.BackupStatus = "Stale";
            if (previous != (owner.LastBackupAt, owner.BackupStatus)) { owner.Revision++; owner.UpdatedAt = Now; }
        }
        if (ActivityTimestamp(status) is { } seconds && seconds > 0)
        {
            var activity = DateTimeOffset.FromUnixTimeMilliseconds(checked((long)(seconds * 1000)));
            if (activity <= Now && (fresh.LastActivityAt is null || activity > fresh.LastActivityAt)) fresh.LastActivityAt = activity;
        }
        var history = DevelopmentWorkspaceService.ResourceHistorySample(fresh.ResourceSampleJson, fresh.WorkspaceId, fresh.Id, fresh.Generation);
        if (!publishRoute)
        {
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            await RecordResourceHistoryAsync(history, ct);
            return;
        }
        var route = await db.DevelopmentWorkspaceGatewayRoutes.SingleOrDefaultAsync(
            x => x.VmId == vm.Id && x.Generation == vm.Generation && x.Service == "t3", ct);
        if (route is null)
        {
            route = new() { Id = ids.NewId("workspaceroute"), OrganizationId = workspace.OrganizationId,
                WorkspaceId = workspace.Id, VmId = vm.Id, Generation = vm.Generation, Service = "t3", RegisteredAt = Now };
            db.DevelopmentWorkspaceGatewayRoutes.Add(route);
        }
        if (route.RevokedAt is not null)
        {
            var stop = await db.DevelopmentWorkspaceOperations.SingleAsync(x => x.Id == operationId, ct);
            var resumeLocal = LocalOnly(workspace, fresh) && stop.Kind == "resume-local" &&
                stop.Step == "session" && fresh.DesiredState == "running";
            if (!allowRevive || fresh.QuiescedGeneration is not null || stop.Generation != fresh.Generation ||
                (!resumeLocal && (stop.Kind != "stop" || stop.Step is not ("wait-for-save" or "wait-for-tasks"))))
                throw new InvalidOperationException("A fenced workspace route cannot be revived by monitoring.");
            route.RevokedAt = null;
        }
        route.LoopbackPort = port; route.T3CredentialReference = credentialRef;
        route.ExpiresAt = Now.AddSeconds(90) < expires ? Now.AddSeconds(90) : expires;
        var previewRoutes = await db.DevelopmentWorkspaceGatewayRoutes
            .Where(x => x.VmId == vm.Id && x.Generation == vm.Generation && x.Service != "t3").ToListAsync(ct);
        foreach (var registered in previewRoutes.Where(x => !previews.ContainsKey(x.Service)))
            registered.RevokedAt = Now;
        foreach (var (service, previewPort) in previews)
        {
            var preview = previewRoutes.SingleOrDefault(x => x.Service == service);
            if (preview is null)
            {
                preview = new() { Id = ids.NewId("workspaceroute"), OrganizationId = workspace.OrganizationId,
                    WorkspaceId = workspace.Id, VmId = vm.Id, Generation = vm.Generation,
                    Service = service, RegisteredAt = Now };
                db.DevelopmentWorkspaceGatewayRoutes.Add(preview);
            }
            preview.LoopbackPort = previewPort;
            preview.T3CredentialReference = service == "connect" ? connectCredentialRef : null;
            preview.ExpiresAt = route.ExpiresAt; preview.RevokedAt = null;
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        await RecordResourceHistoryAsync(history, ct);
    }

    private async Task RecordUnavailableStorageAsync(DevelopmentWorkspaceVm vm, string operationId, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var fresh = await db.DevelopmentWorkspaceVms.SingleAsync(x => x.Id == vm.Id, ct);
        if (fresh.Generation != vm.Generation || fresh.OperationId != vm.OperationId ||
            (fresh.OperationId ?? fresh.AllocationOperationId) != operationId ||
            fresh.Phase != "ready" || fresh.DesiredState != "running")
            return;
        // Keep the generation monitorable. Do not refresh the readiness heartbeat or revoke
        // routes permanently; a verified mount and T3 session can reopen the same generation.
        fresh.GatewayReady = false;
        fresh.ErrorCode = DevelopmentWorkspaceService.RetainedStorageUnavailable;
        fresh.ErrorMessage = "The retained workspace volume is not mounted or its identity could not be verified.";
        fresh.Revision++; fresh.UpdatedAt = Now;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    // Runs only after the heartbeat commit: history is best-effort and must never affect status or route publication.
    private async Task RecordResourceHistoryAsync(DevelopmentWorkspaceVmResourceSample? sample, CancellationToken ct)
    {
        if (sample is null) return;
        try { await lifecycle.RecordResourceSampleAsync(sample, ct); }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            logger?.LogWarning("Dev environment resource history write failed ({ErrorType}); latest status is unaffected.", error.GetType().Name);
        }
    }

    private async Task<Dictionary<string, int>> ProbePreviewsAsync(DevelopmentWorkspaceVm vm, CancellationToken ct)
    {
        var healthy = new Dictionary<string, int>();
        foreach (var (service, registration) in options.Value.PreviewServices)
        {
            if (service == "connect")
            {
                if (registration.Port != 774 || registration.SupervisedUnit is not null)
                    throw new InvalidOperationException("Connect is reserved for the managed primary enrollment service.");
                if (vm.Kind != DevelopmentWorkspaceVmKinds.Primary || vm.DesiredState != "running") continue;
                // HTTP readiness cannot attest who owns this privileged credential receiver.
                if (!await runtime.CheckConnectAdmissionAsync(Target(vm), ct)) continue;
            }
            if (service == "t3" || !System.Text.RegularExpressions.Regex.IsMatch(service, "^[a-z][a-z0-9-]{0,15}$") ||
                service != "connect" && (registration.Port is < 1024 or > 65535 or 3773))
                throw new InvalidOperationException("Preview routes require explicit named, unprivileged services separate from T3.");
            try
            {
                var port = await tunnels.EnsureAsync(Target(vm), ct, registration.Port, service);
                using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(2) };
                using var probe = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(3) };
                using var response = await probe.GetAsync(RelayUri("http", port),
                    HttpCompletionOption.ResponseHeadersRead, ct);
                if ((int)response.StatusCode is >= 200 and < 400) healthy.Add(service, port);
            }
            catch (Exception error) when (error is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                // An unavailable preview must not keep an old route alive or hide a usable T3 workspace.
            }
        }
        return healthy;
    }

    private HttpClient T3Client(int port, string credential)
    {
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(5) };
        var client = new HttpClient(handler) { BaseAddress = RelayUri("http", port), Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 4 * 1024 * 1024 };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        client.DefaultRequestHeaders.Add("x-t3-orchestration-protocol", "2");
        return client;
    }

    private Uri RelayUri(string scheme, int port) => new UriBuilder(scheme, options.Value.RelayBindAddress, port).Uri;

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string path, CancellationToken ct)
    {
        using var response = await client.GetAsync(path, ct);
        response.EnsureSuccessStatusCode();
        using var value = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return value.RootElement.Clone();
    }

    private async Task VerifyWebSocketAsync(HttpClient client, int port, CancellationToken ct)
    {
        using var response = await client.PostAsync("/api/auth/websocket-ticket", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"), ct);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var ticket = document.RootElement.GetProperty("ticket").GetString();
        if (string.IsNullOrEmpty(ticket) || ticket.Length > 8192) throw new InvalidOperationException("T3 did not issue a bounded WebSocket ticket.");
        using var socket = new ClientWebSocket();
        socket.Options.Proxy = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        await socket.ConnectAsync(new Uri(RelayUri("ws", port), $"/ws?wsTicket={Uri.EscapeDataString(ticket)}&orchestrationProtocol=2"), timeout.Token);
        if (socket.State != WebSocketState.Open) throw new InvalidOperationException("T3 WebSocket readiness was not established.");
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", timeout.Token);
    }

    private sealed record DrainBlocker(string Code, string Message);

    private static DrainBlocker? T3Hold(JsonElement snapshot) => T3WorkspaceEvidence.Blocker(snapshot) switch
    {
        null => null,
        T3IdleBlocker.ActiveRun => new("workspace_drain_t3_activity",
            "A T3 thread has an active or queued run. Let it finish or cancel it in T3 so draining can continue."),
        T3IdleBlocker.PendingRequest => new("workspace_drain_t3_activity",
            "A T3 thread is waiting on a pending request. Answer or cancel it in T3 so draining can continue."),
        T3IdleBlocker.PendingBackgroundTasks => new("workspace_drain_t3_activity",
            "A T3 thread still lists pending background work. Let it finish, or use Force Stop on that thread in T3 if the work is no longer running."),
        _ => new("workspace_drain_t3_activity",
            "T3 orchestration state could not be verified as idle. Check T3 for outstanding work before stopping."),
    };

    private async Task<DrainBlocker?> GetRuntimeIdleBlockerAsync(DevelopmentWorkspaceVm vm, string operationId,
        CancellationToken ct, bool releaseIdleT3Terminals = false)
    {
        var status = Result(await runtime.CallAsync(Target(vm), operationId, "status", new { includeWorkInventory = true }, ct));
        if (status.GetProperty("phase").GetString() != "Ready")
            return new("workspace_drain_guest_not_ready", "The guest is not ready to verify that work has stopped.");
        if (status.GetProperty("tasks").EnumerateObject().Any(task => task.Value.GetProperty("state").GetString() != "Completed"))
            return new("workspace_drain_guest_tasks", "The guest still has unresolved tasks. Wait for them to finish or stop them cleanly.");
        if (!status.TryGetProperty("workInventory", out var inventory) || inventory.ValueKind != JsonValueKind.Object ||
            !inventory.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.String ||
            state.GetString() != "IdleCandidate")
        {
            var reason = WorkspaceRuntimeRejection.ReadReasonCode(inventory);
            if (releaseIdleT3Terminals && reason == "live_t3_terminal")
            {
                // Stop only: the guest hangs up shells proven idle at their prompt, then inventory is rechecked.
                await runtime.CallAsync(Target(vm), operationId, "release-t3-terminals", null, ct);
                return await GetRuntimeIdleBlockerAsync(vm, operationId, ct);
            }
            return reason switch
            {
                "live_t3_terminal" => new("workspace_drain_t3_terminal",
                    "A T3 terminal shell is still running a command or job, even if its tab was closed. Finish the job and run exit at the shell prompt."),
                "unregistered_coding_process" => new("workspace_drain_unregistered_process",
                    "The guest detected an unregistered coding process. Stop it cleanly in the workspace so draining can continue."),
                "t3_account_approval_pending" => new("workspace_drain_t3_approval",
                    "T3 account approval is pending. Finish or cancel the approval so draining can continue."),
                _ => new("workspace_drain_guest_inventory", "The guest could not confirm that all coding processes are idle. Check for running or detached work.")
            };
        }
        var port = await tunnels.EnsureAsync(Target(vm), ct);
        using var client = T3Client(port, await SecretAsync(vm.RuntimeCredentialRef!, ct));
        return T3Hold(await GetJsonAsync(client, "/api/orchestration/shell", ct));
    }

    public async Task MonitorReadyAsync(CancellationToken ct)
    {
        var ready = await db.DevelopmentWorkspaceVms.AsNoTracking()
            .Where(x => x.Phase == "ready" && x.DesiredState == "running")
            .ToListAsync(ct);
        foreach (var vm in ready.OrderBy(x => x.LastHeartbeatAt))
        {
            ct.ThrowIfCancellationRequested();
            await MonitorVmAsync(vm, ct);
        }
    }

    internal async Task MonitorVmAsync(DevelopmentWorkspaceVm vm, CancellationToken ct)
    {
        try
        {
            var workspace = await db.DevelopmentWorkspaces.AsNoTracking().SingleAsync(x => x.Id == vm.WorkspaceId, ct);
            var operationId = vm.OperationId ?? vm.AllocationOperationId
                ?? throw new InvalidOperationException("Ready VM has no runtime operation identity.");
            await RefreshRuntimeAsync(workspace, vm, operationId, ct);
            try { await RefreshRepositoryCredentialAsync(vm, ct); }
            catch (DevelopmentWorkspaceException)
            {
                // Keep recovery access while expired/revoked Git authority blocks ordinary Git deletion.
            }
            db.ChangeTracker.Clear();
            vm = await db.DevelopmentWorkspaceVms.AsNoTracking().SingleAsync(x => x.Id == vm.Id, ct);
            if (vm.Phase != "ready" || vm.DesiredState != "running" ||
                vm.ErrorCode == DevelopmentWorkspaceService.RetainedStorageUnavailable) return;
            if (await GetRuntimeIdleBlockerAsync(vm, vm.OperationId ?? vm.AllocationOperationId ?? operationId, ct) is not null)
            {
                await lifecycle.ActivityAsync(vm.WorkspaceId, vm.OrganizationId, vm.Id, vm.Generation, ct);
                return;
            }
            if (vm.ShutdownDeadline is null && await lifecycle.IsIdleAsync(vm, ct))
                await lifecycle.ScheduleIdleStopAsync(vm.WorkspaceId, vm.OrganizationId, vm.Id, vm.Generation,
                    Now.AddSeconds(Math.Clamp(options.Value.IdleShutdownDelaySeconds, 30, 600)), ct);
        }
        catch (DevelopmentWorkspaceException) { }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Missing evidence never advances activity or authorizes destruction. Receipt/heartbeat TTLs fail closed.
        }
    }
}
