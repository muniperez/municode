# Municode 1.0 release

## Goal

Ship the standalone Municode control plane and its supported clients as a
reproducible, documented 1.0 release, backed by automated checks and live
acceptance on disposable infrastructure.

The release work is coordinated on the `release/1.0` integration branch. Mobile
app pull requests, including #222, are explicitly outside 1.0 and are not merge
or validation gates for this release.

## Release scope

- API, worker, workspace gateway, dashboard, and four packaged CLI targets.
- Hetzner, Vultr, and DigitalOcean as supported control-plane and workspace
  providers, with provider-specific image and workspace lifecycle qualification.
- Mobile apps are not in this release scope.
- Storage contract from #265: live workspace files remain on the VPS disk;
  optionally mount a provider volume separately at
  `/var/lib/municode/retained` for repository checkpoints. A missing optional
  volume must not block local workspace use or allow checkpoints to write into
  the unmounted directory on the VPS. Document that data outside the checkpoint
  contract is not restored when a VPS is replaced.
- Automatically pin the first SSH host key when seeding or registering a
  control-plane instance, without requiring the operator to copy a fingerprint
  (#264, #317). Subsequent connections must reject a changed key.
- Docker/Buildx inside coding workspaces (#274) and Python delivery-tool
  replacement (#214) are deferred.

“Layout 3” is the implementation's storage-mode identifier for local-only VPS
storage; it is not a user-facing layout or a release version.

## Implementation work

Use the existing issues for #207, #236, #237, #260, #265, and #267. Implement
and review #236 before #260, which must reuse the same verified-absence and
quota-reconciliation behavior. Add a focused issue for CI release gates,
including an opt-in disposable PostgreSQL run. Keep delivery, image, dashboard,
CLI, and iOS changes within their existing component ownership and tests.

## Acceptance criteria

1. All non-mobile PRs open at plan approval are merged to `release/1.0` only
   after review, required checks, and component-specific validation. Mobile-app
   PRs, including #222, are excluded.
2. The current-main delivery checks pass on the exact integration commit:
   solution build/tests; guest runtime and image tests; delivery/package tests;
   dashboard tests, typecheck, build, and browser acceptance; and package
   installation smoke. PostgreSQL-specific tests run against a fresh disposable
   database rather than being skipped.
3. Failed or ambiguous workspace provisioning and deletion can be reconciled
   without manual database edits. Verified provider absence releases reservations;
   uncertain ownership or provider outcomes remain fail-closed and retryable.
   The supported provider plans work with stock Ubuntu and the pinned toolchain.
4. An expired session returns the dashboard to sign-in while preserving the safe
   return path. A valid session with insufficient permissions remains a
   permission error. Concurrent failures do not cause duplicate session checks.
5. Storage tests prove the VPS-backed workspace paths, separate optional-volume
   mount identity, no checkpoint write-through when that mount is missing, and
   correct reboot, stop/start, checkpoint, and deletion behavior. User/operator
   documentation clearly explains ongoing VPS billing while stopped and the
   limits of the checkpoint and recovery contract.
6. Live acceptance uses disposable resources and records exact source revision,
   image identity, provider, outcomes, and cleanup. It includes:
   - Full create, T3, save/read, normal stop, restart/readback, and deletion
     lifecycle on the qualified image for each supported provider (#32, #130,
     #137).
   - T3 crash/restart and Connect recovery; terminal-close followed by normal
     Stop (#30, #136).
   - VPS-disk/checkpoint and replacement-restore scenarios (#105, #265).
   - Two consecutive deploys with retained PostgreSQL, upgrade, failure
     rollback, manual rollback, and recovery (#177, #202, #270).
   - Fresh Hetzner seed from a clean local-build bundle using Docker 29's
     containerd image store, followed by a deploy plan that accepts the staged
     images (#271).
   - Integrated browser onboarding, auth/permission, workspace, and GitHub
     flows on the accepted revision (#261).
7. Release candidate evidence is tied to one immutable clean integration
   revision. Final live seed uses its matching unsigned local-build bundle and
   CLI. The stable 1.0 publication still uses the signed release workflow and
   verifies its package checksums and provenance.
8. Every disposable resource created for validation is reconciled and removed
   unless the operator explicitly elects to retain it. No provider credentials,
   private keys, bearer URLs, or backup contents are recorded in issues.
9. Fresh seed and existing-instance registration do not require a fingerprint
   handoff. The first observed SSH key is pinned, resumed operations preserve
   that pin, and changed keys are rejected before host commands or secrets.

## Execution order

- **Integrate:** review any in-scope non-mobile PRs, then create the draft 1.0
  integration PR and link the plan, milestone, and existing work.
- **Implement:** parallelize independent fixes for #207, #237, #267, #265, and
  release CI; deliver #236 before dependent #260.
- **Verify locally:** run focused tests per PR, then complete the full exact-SHA
  delivery and PostgreSQL checks on the integrated revision.
- **Qualify live:** validate each provider/image and deploy behavior; resolve
  findings through linked bug issues and focused PRs. Mobile app PRs remain
  outside the release.
- **Release candidate:** build the clean local bundle; independently seed the
  fresh Hetzner server, perform the remaining acceptance flows, and record
  cleanup before publishing a signed stable 1.0.
