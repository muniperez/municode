# Local VPS simulator follow-ups

Extend the [Municode simulator](local-vps-simulator.md) without changing the
product's provider, release, or workspace support. Use Selfrun's
[#576](https://github.com/muniperez/selfrun/pull/576) and
[#575](https://github.com/muniperez/selfrun/pull/575) as references, adapting
them to Municode's own CLI, local release bundles, and scenarios.

## Mac base-image cache

Keep the pinned Ubuntu ARM64 image in the owner's Git-ignored simulator
artifacts directory. Serialize cache operations, publish only
SHA-256-verified downloads, and verify run-private copies before use. Do not
share guest disks, credentials, or other run state. Teardown must preserve
the cache; provide explicit status and prune commands.

Acceptance: cover cache hits, corrupt entries, and isolation in automated
tests. Run the existing Mac `workspace-lifecycle` scenario with cold and warm
cache state. Record image preparation timings, pass counts, and teardown.

## Hosted Linux KVM

Select a pinned Ubuntu amd64 image and the matching Municode CLI and local
bundle on an x86-64 Linux host with hardware KVM. Keep Apple's Lima/VZ path
and Linux's run-private image download separate. Fail explicitly without
usable KVM; do not fall back to software emulation.

Add a path-filtered, non-required pull request check with manual dispatch on
GitHub-hosted Ubuntu x86-64. Run at least Municode's `seed-deploy` scenario.
Use only synthetic resources, verify hardware acceleration and teardown,
and upload only sanitized evidence. Keep signed and real-provider paths
unchanged.

Acceptance: prove the selected host, image and architecture in automated
tests and record a passing hosted scenario with hardware KVM and clean
teardown. Document setup and known limits. Windows/WSL2/Ryzen, Linux ARM,
real-provider qualification, and Selfrun-specific scenarios are out of scope.
