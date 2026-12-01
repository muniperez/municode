using Municode.Common.Models;
using Municode.Common.Providers;

namespace Municode.Worker.DevelopmentWorkspaces;

public sealed partial class DevelopmentWorkspaceProcessor
{
    private sealed class AbsenceObservation
    {
        public string Resource { get; set; } = "";
        public string Id { get; set; } = "";
        public int Count { get; set; }
        public DateTimeOffset LastObservedAt { get; set; }
    }

    private sealed class OwnershipReadback
    {
        public string ServerId { get; set; } = "";
        public DateTimeOffset Since { get; set; }
    }

    private const string OwnershipReadbackPending = "workspace_delete_ownership_readback_pending";

    // DigitalOcean and Vultr have no tracked delete action; completion is inferred from the resource disappearing.
    private static bool IsAbsenceInferredDelete(string resource) => resource is "droplet-delete" or "instance-delete";

    /// <summary>
    /// Polls a provider action. An absence-inferred server deletion completes only after the configured number of
    /// spaced observations in which the server is gone by ID and the exact-label inventory has no match, so a single
    /// transient 404 cannot release reservations. Each label set flags whether any exact-owned match blocks completion
    /// or only a match with the deleted server ID.
    /// </summary>
    private async Task<string> PollProviderActionAsync(IDevelopmentWorkspaceProvider cloud, Evidence evidence,
        WorkspaceCloudAction pending, IReadOnlyList<(IReadOnlyDictionary<string, string> Labels, bool AnyMatch)> inventory,
        CancellationToken ct)
    {
        var current = await cloud.GetWorkspaceActionAsync(pending.Resource, pending.Id, ct);
        if (!IsAbsenceInferredDelete(pending.Resource)) return current.Status;
        if (current.Status != "success")
        {
            evidence.DeleteAbsence = null;
            return current.Status;
        }
        if (inventory.Count == 0)
            throw new InvalidOperationException("Absence-inferred server deletion requires an exact-ownership inventory.");
        foreach (var (labels, anyMatch) in inventory)
        {
            if ((await cloud.FindWorkspaceServersAsync(labels, ct)).Any(server => anyMatch || server.Id == pending.Id))
            {
                evidence.DeleteAbsence = null;
                return "running";
            }
        }

        var settings = options.Value;
        var observed = evidence.DeleteAbsence;
        if (observed is null || observed.Resource != pending.Resource || observed.Id != pending.Id)
            observed = evidence.DeleteAbsence = new() { Resource = pending.Resource, Id = pending.Id };
        else if (Now - observed.LastObservedAt < TimeSpan.FromSeconds(settings.DeleteAbsenceIntervalSeconds))
            return "running";
        observed.Count++;
        observed.LastObservedAt = Now;
        if (observed.Count < settings.DeleteAbsenceObservations) return "running";
        evidence.DeleteAbsence = null;
        return "success";
    }

    /// <summary>
    /// DigitalOcean removes every tag from a droplet as soon as it accepts the deletion, while the droplet stays
    /// readable by ID for several seconds. A recorded server that is visible without any ownership label is therefore
    /// never deleted or treated as foreign: wait (bounded) for it to disappear or its labels to read back, then block
    /// with an operator check. Returns true when the caller must stop and retry later.
    /// </summary>
    private async Task<bool> AwaitOwnershipReadbackAsync(DevelopmentWorkspaceOperation op, Evidence evidence,
        WorkspaceCloudServer server, string step, CancellationToken ct)
    {
        if (server.Labels.Count != 0)
        {
            evidence.OwnershipReadback = null;
            return false;
        }
        var readback = evidence.OwnershipReadback;
        if (readback is null || readback.ServerId != server.Id)
            readback = evidence.OwnershipReadback = new() { ServerId = server.Id, Since = Now };
        var timeout = TimeSpan.FromSeconds(options.Value.OwnershipReadbackTimeoutSeconds);
        if (Now - readback.Since >= timeout)
        {
            evidence.OwnershipReadback = null;
            throw DeleteBlocked("workspace_delete_ownership_readback_timeout",
                $"Recorded provider server {server.Id} is still visible without Municode ownership tags after {(int)timeout.TotalMinutes} minutes. " +
                $"Nothing was deleted. In the provider console, check whether server {server.Id} is being destroyed or was retagged; " +
                "once it is gone or its ownership tags are restored, retry the deletion.");
        }
        await SaveAsync(op, evidence, step, null, ct, blocker: new DrainBlocker(OwnershipReadbackPending,
            $"Recorded provider server {server.Id} is visible without ownership tags, as happens while a provider deletion is in progress. " +
            "Waiting for it to disappear; nothing was deleted."));
        return true;
    }
}
