# Local-disk-first primary workspaces

Tracking: #217. Existing checkout/checkpoint layouts from #105 and live validation
under #130 remain supported.

## Storage selection

New primary workspaces default to storage layout 3: all checkout, build, home,
T3 and workspace data is on the VPS system disk. The public workspace paths
remain `/workspace/repos`, `/workspace/home` and `/workspace/t3`.
Creation omitting `externalStorage`, or setting it to `false`, does not allocate,
inventory, attach, format or mount provider volumes and does not require
checkpoint or external-storage pricing configuration. Its external storage size
and monthly estimate are zero.

`externalStorage: true` explicitly selects retained-volume storage, with
`volumeSizeGb` between 10 and 10,000. Layout 1 and the opt-in layout 2 local
checkout/checkpoint behavior are unchanged. The persisted/database default stays
1; no existing workspace is converted. Idempotent legacy create requests replay
their existing workspace instead of changing its storage mode.

## Lifecycle and cost

Local Stop fences gateway admission and drains active work through the existing
safety checks, flushes workspace state and pauses the guest services. It retains
the VPS, its system disk, placement and generation, and continues reserving and
billing compute. Start resumes that same VPS and generation; it does not
provision a replacement. A queued Start during Stop resumes after Stop completes.
Reboot preserves local data and must not automatically reopen a paused workspace.

Missing or uncertain compute is an explicit reconciliation failure, not permission
to allocate a replacement. Local primary resize/image replacement is unsupported;
export files before choosing another workspace. Provider-side destruction or
replacement loses local data. There is no retained-volume checkpoint or backup
promise for layout 3.

Permanent Delete requires a separate explicit confirmation after all VMs have
stopped. For a local primary it is the destructive operation that removes the
retained VPS and the only local copy, verifies provider absence and releases
compute reservations. Failed or ambiguous deletion keeps the workspace locked
and resources reserved until reconciliation. Volume-backed Stop continues
releasing compute while retaining storage; Start restores a new generation.

## Acceptance

- Default creation reaches Ready/T3 with no provider volume calls or checkpoint
  prerequisite; external storage remains an explicit dashboard/API/CLI choice.
- Synthetic create/retry, reboot, Stop/Start and permanent Delete scenarios cover
  both storage modes and preserve their distinct data and cost guarantees.
- Existing layouts 1 and 2, checkpoint restore and filesystem safety remain
  covered by their existing tests.
- A separately authorized deployment must verify a fresh 8 GB Hetzner CX33
  through Ready/T3 on dev with the control plane on Vultr. No deployment or live
  cloud resources are part of this implementation session.
