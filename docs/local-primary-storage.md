# Local-disk-first primary workspaces

Tracking: #217, #265. This pre-release storage layout does not migrate earlier
volume placements.

## Storage selection

New primary workspaces default to storage layout 3: all checkout, build, home,
T3 and workspace data is on the VPS system disk. The public workspace paths
remain `/workspace/repos`, `/workspace/home` and `/workspace/t3`.
Creation omitting `externalStorage`, or setting it to `false`, does not allocate,
inventory, attach, format or mount provider volumes and does not require
checkpoint or external-storage pricing configuration. Its external storage size
and monthly estimate are zero.

`externalStorage: true` explicitly provisions a retained volume, with
`volumeSizeGb` between 10 and 10,000. It does not place `/workspace` on that
volume. The volume mounts separately at `/var/lib/municode/retained` and stores
repository checkpoints only. `/workspace`, repositories, home, T3 state,
transcripts, artifacts and build outputs remain on the VPS system disk.

The worker verifies the provider-assigned device identity and filesystem UUID
before using the retained mount. If it is absent or invalid, the system-disk
workspace remains usable, checkpointing pauses and reports `Unavailable`, and
the guest never writes into the unmounted mountpoint on the VPS disk. The final
checkpoint is required before Stop can authorize VPS replacement or deletion;
if saving fails, the worker keeps the VPS and its local files.
That availability applies when the VPS has a verified local checkout. A fresh
or replacement VPS without one stays blocked from Ready/T3 until the retained
volume returns and bootstrap restores the checkpoint.

On replacement, bootstrap restores only repositories from the checkpoint
manifest. Home, T3 state, transcripts, artifacts and other local files follow
the VPS disk lifecycle; they are not whole-VM backups. Optional encrypted
off-host layout-2 backup/export likewise contains only the committed repository
checkpoint. The persisted/database default remains 1 for existing records; no
existing workspace is converted as part of this cutover. Idempotent create
requests replay their existing workspace rather than changing storage mode.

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
and resources reserved until reconciliation. For explicitly external-storage
workspaces, Stop checkpoints repositories, releases compute and retains the
checkpoint volume; Start may provision a new VPS generation and restore the
repositories only. The external volume remains billed while retained.

## Acceptance

- Default creation reaches Ready/T3 with no provider volume calls or checkpoint
  prerequisite; external storage remains an explicit dashboard/API/CLI choice.
- Synthetic create/retry, reboot, Stop/Start and permanent Delete scenarios cover
  local-only and checkpoint-backed modes and preserve their distinct data and
  cost guarantees.
- Tests cover the optional mount identity, no write-through while unavailable,
  repository-only replacement restore, and Stop safety when final checkpointing
  fails.
- A separately authorized deployment must verify a fresh 8 GB Hetzner CX33
  through Ready/T3 on dev with the control plane on Vultr. No deployment or live
  cloud resources are part of this implementation session.
