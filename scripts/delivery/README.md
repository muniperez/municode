# Local release builds

From a clean checkout, with Git, Python 3.11+, .NET 10, Node.js 22/npm, and
Docker with Buildx:

```sh
scripts/delivery/build-release.sh --ref HEAD
```

The script builds the exact commit in a temporary detached worktree. The
selected revision must include the local-build Compose contract. The script
reuses the release package layout and the three component Dockerfiles from CI.
It builds `linux/amd64` images by default; use `--platform linux/arm64` for an
ARM64 deployment host. The SDK stages run on the build host's native platform and
only the runtime stages, which have no `RUN` steps, target the selected platform,
so an ARM64 workstation builds `linux/amd64` images without emulation.

The last line is the path to `.local/artifacts/release/local-<rev12>-<bundle12>/`,
where the suffix is the first 12 hex characters of the bundle archive's
SHA-256. Pass that directory to `municode deploy plan --instance <name>
--bundle-dir <dir> --trust local-build`, or to `municode seed plan ...
--bundle-dir <dir> --trust local-build` for a fresh control plane. Use the CLI
from the same bundle (`cli/<rid>/municode`), because seed requires the CLI and
bundle source revisions to match. It contains the usual
`release-manifest.json`, `municode-0.0.0-local-linux-any.tar.gz` and
`checksums.txt`, but no Sigstore bundle. Check the output with
`sha256sum --check --strict checksums.txt` from inside the release directory.
`--allow-dirty` is for packaging diagnostics: it still builds only committed
files and records `sourceDirty: true`, which is not accepted for deployment.

The archive contains `images/api.tar`, `images/worker.tar` and
`images/gateway.tar`. For each, the manifest's `imageArchives` records its path,
archive SHA-256, Docker image ID and local Compose reference. On the host, the
deploy agent verifies the archive, loads it using `docker image load --input`,
verifies the resulting ID, and tags it with the recorded reference. Compose
uses the local images without pulling them; other dependencies retain their
normal pinned registry references.

## Release CI gates

Pull requests, `main`, and `release/1.0` run the API and worker PostgreSQL test
categories against a fresh disposable PostgreSQL 16 instance. The CI runner
fails if either test report is missing or contains skipped tests. The image
workflow builds API, worker, and gateway candidates from the exact checked-out
SHA and verifies their revision labels, without publishing candidate images.
Only the existing `municode-v*` tag workflow publishes immutable images.

Run the PostgreSQL gate locally with Docker:

```sh
scripts/delivery/run-postgres-tests.sh "$(git rev-parse HEAD)"
```

Run from a clean checkout. Test reports are kept in ignored
`.local/artifacts/postgres-tests/`; the
disposable database data and container are removed when the command exits.
