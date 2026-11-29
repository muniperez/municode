# Workspace storage layout

## Layout

- `/workspace` lives on the VPS disk for every workspace. It holds the coding user's home (`/workspace/home`), repository storage, and T3 state.
- `/var/lib/municode/retained` is the mount point for an optional external block volume. Municode writes repository checkpoints there when the volume is configured and mounted.
- The workspace remains usable without an external volume. T3 uses the coding user's home as the default project directory on new installs.

## Lifecycle

- Provisioning prepares the local workspace directories and handles the configured volume separately. Identify the volume through the provider-assigned device identity and verify the mount before reading or writing retained data.
- If a configured volume is unavailable, surface a secondary storage error. Keep local workspace access available and suspend checkpoint writes until the mount recovers. Guard against writes to the underlying mount directory on the VPS disk.
- Keep existing stop, start, and delete ownership semantics. On VPS replacement, restore only data explicitly covered by the checkpoint contract. Local files and T3 state otherwise follow the VPS disk lifecycle.

## Acceptance criteria

- Start fresh workspaces with and without a volume. Verify that the coding user's home, repository storage, and T3 state resolve to the VPS disk in both cases.
- With a volume, verify its mount at `/var/lib/municode/retained`, run a checkpoint, and confirm that the checkpoint lands on the external device.
- Simulate an unavailable volume and verify that T3 and local repositories stay usable, checkpointing reports the failure, and no checkpoint is written to the underlying VPS directory.
- Verify the mount and checkpoint behavior after reboot and exercise deletion with and without a volume.
- This is a pre-release layout replacement. Migration and backward compatibility are out of scope.

Builds on #105 and #217.
