# Municode

Standalone coding-workspace control plane and delivery. The API owns identity,
organizations, provider accounts, plans, workspace lifecycle and Git access; the
worker provisions retained or ephemeral VMs; and the gateway serves authenticated
T3 and preview traffic over private SSH forwards. The dashboard and CLI are
independent client projects consumed by the release package.

This repository has its own SQLite/PostgreSQL data, Ory Kratos identity, OpenBao
credentials, worker SSH keys and Caddy proxy. Hetzner, DigitalOcean and Vultr use
workspace-specific adapters. No application-hosting installation or account is
required.

## Seed a control plane

Beta testers seeding from a local build of `main` can follow the
[beta quickstart](docs/setup/beta-quickstart.md).

From a released standalone CLI on an operator workstation:

```sh
chmod 600 /protected/hetzner.token
municode seed plan \
  --provider hetzner --region <location> --size <server-type> \
  --dashboard-hostname console.example.com \
  --api-hostname api.example.com \
  --gateway-domain workspaces.example.com \
  --release municode-vX.Y.Z \
  --credential-file /protected/hetzner.token
municode seed apply <operation> \
  --credential-file /protected/hetzner.token --approve <plan-digest>
```

Seed is a signed-release, one-control-plane-VPS workflow for Hetzner, DigitalOcean
or Vultr. It prints authoritative recurring costs and creates nothing before the
exact plan digest is approved. The durable journal safely resumes an uncertain
provider response, automatically pins the first ed25519 host key for the
operation-owned VPS, and waits for exact DNS records. Later SSH connections
strictly check that pin. `municode seed resume <operation>` continues preparation,
bundle verification, HTTPS/health checks and first-owner setup.

The bootstrap provider token is read only from a protected local file. It is
never copied into the control-plane journal, release, server or provider-account
store. Seed creates no coding VM; provider registration, image release acceptance and
the first workspace are separate post-login actions. See the
[operator guide](docs/operator.md) for the complete safety contract and
[live validation checklist](docs/setup/live-seed-validation.md) for the manual
test that must run on disposable provider capacity outside CI.

For the common upgrade, register any existing control plane you can reach over
SSH (including hosts not created with seed), then plan and approve the release:

```sh
municode instance add production --ssh ops@control.example.com
municode deploy plan --instance production --release latest
municode deploy apply <operation> --approve <digest>
```

Registration pins the first SSH host key it sees, so use a trusted network.
Non-root users need passwordless `sudo -n`. Use
`municode deploy status <operation>` to inspect progress and
`municode deploy resume <operation>` after interruption. See the
[operator guide](docs/operator.md#operate-and-upgrade) and
[deploy command reference](docs/user.md#cli) for local builds, backups and
rollback safeguards, and the
[live validation checklist](docs/setup/live-seed-validation.md#live-deploy-validation).

## Build and test

Use the .NET 10 SDK and Python 3.11+ from the repository root. All generated
output is ignored under `.local/artifacts/`.

```sh
dotnet clean Municode.slnx -c Release
dotnet build Municode.slnx -c Release
dotnet test Municode.slnx -c Release --no-build --results-directory .local/artifacts/test-results
templates/development-workspaces/test.sh
python3 -B templates/development-workspaces/image/test-t3-candidate.py
node --test scripts/workspace-image-release-acceptance.test.mjs # Node.js 22 LTS
python3 -B -m unittest discover -s scripts/delivery -p 'test_*.py' -v
python3.13 -B -m unittest discover -s tools/vps-sim/tests -p 'test_*.py'
```

Tests use synthetic identities, repositories, secrets, HTTP transports and client
payloads. Delivery CI also gates pull requests, `main`, and `release/1.0` on the
PostgreSQL integration tests and builds all three component images from the
checked-out source SHA without publishing them. Run the same PostgreSQL gate
locally with Docker using `scripts/delivery/run-postgres-tests.sh "$(git rev-parse HEAD)"`.
Run it from a clean checkout; it creates and removes a disposable PostgreSQL
database and writes test results under ignored `.local/artifacts/`.

The fake Hetzner simulator test above starts no VMs. See the
[local end-to-end guide](docs/local-e2e.md) for all simulator test selectors,
the opt-in Mac Lima workflow and its provider-qualification limits.

## Package

Publishing API, worker and gateway is documented independently of client feature
code. Release CI builds the real merged dashboard static output and four
self-contained CLI targets through [package targets](packaging/targets.json).
The package handoff smoke test builds and verifies all five actual payloads.

```sh
dotnet publish src/Municode.Api -c Release -o .local/artifacts/publish/api
dotnet publish src/Municode.Worker -c Release -o .local/artifacts/publish/worker
dotnet publish src/Municode.Gateway -c Release -o .local/artifacts/publish/gateway
# Supply the merged dashboard build and self-contained CLI RID outputs.
python3 -B scripts/delivery/package.py \
  --version 0.0.0-local --source "$(git rev-parse HEAD)" --rid linux-any \
  --api .local/artifacts/publish/api \
  --worker .local/artifacts/publish/worker \
  --gateway .local/artifacts/publish/gateway \
  --dashboard .local/artifacts/dashboard-dist \
  --cli .local/artifacts/cli \
  --output .local/artifacts/release
```

The archive contains the Compose/Caddy bundle, API/worker/gateway payloads,
dashboard, CLI, installer, operator/user guides and a component inventory. Exact
release checksums are written under `.local/artifacts/release`.
Packaging runs `dotnet Municode.Api.dll migrations list --json` from the API
payload to record both providers' migration IDs without connecting to a database.
The manifest also records the deploy protocol and `.env` ownership contract.

The merged CLI and dashboard projects are built and included by delivery CI.
Their package paths and release commands are fixed in `packaging/targets.json`;
release tags fail closed when either artifact cannot be built.

For an unsigned local deploy bundle, run `scripts/delivery/build-release.sh --ref HEAD`.
See the [delivery guide](scripts/delivery/README.md) for prerequisites, output,
and bundled image handling.

## Start with a fresh database

```sh
dotnet run --project src/Municode.Api -c Release --no-build -- migrate
dotnet run --project src/Municode.Api -c Release --no-build -- --urls http://127.0.0.1:5080
```

For read-only inspection of an existing database, run
`dotnet run --project src/Municode.Api -c Release --no-build -- migrations status --json`.
The result has `historyTableExists`, `applied`, `pending`, and `unknownApplied`.

The default database is `.local/artifacts/data/municode.db`. Check `/health`
on the local listener. Workspace admission and gateway launch are disabled by
default. This configuration verifies migration and API startup without external
services.

See the [control-plane setup](docs/setup/control-plane.md) for fresh operator
bootstrap, provider policy and API contracts. Use the
[operator guide](docs/operator.md) for a packaged installation and the
[user guide](docs/user.md) for the installed product. The static landing page
and architecture diagrams live under [`site/`](site/index.html) and deploy via
[GitHub Pages](.github/workflows/pages.yml). See
[licensing](docs/licensing.md) for extracted source and contract notices.
