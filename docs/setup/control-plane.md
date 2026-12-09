# Configure the Municode API

On a packaged control plane installed by seed or `install.sh`,
`/opt/municode/current` points into `/opt/municode/releases/`. Operator
environment and workspace policy live in
`/etc/municode/config/{operator.env,municode.json}`, secrets in
`/etc/municode/secrets/`, and active release metadata in
`/var/lib/municode/active-release.json`. Use `/usr/local/sbin/municode-compose`
for host operations. See the [operator guide](../operator.md) for packaged
installation steps.

Start with [the example](municode.example.json). Set
`DevelopmentWorkspaces__ConfigurationFile` to its absolute path to load a local
copy. Environment variables take precedence. Use an HTTPS endpoint for browser
sign-in and exactly matching origins in `Console:BaseUrl`,
`Kratos:DashboardOrigin`, and `Cors:AllowedOrigins` for a single-origin setup.

## Database and first operator

- For PostgreSQL, set `Database__Provider=Postgres` and
  `ConnectionStrings__Municode` to a dedicated empty database.
  `Database__PasswordFile` can supply the password from a protected file.
  Run the same `migrate` command before starting the API. Each engine has its
  own initial migration and model snapshot. This setup is for fresh installations.
- Configure a separate Kratos instance with its own storage, cookie names, and
  secrets. Use the supplied [identity schema](identity.schema.json) as the default
  `user` schema and enable password sign-in. To offer passkeys, also enable
  Kratos's `passkey` method with `rp.id` set to the dashboard host name and
  `rp.origins` set to exactly `Kratos:DashboardOrigin`, and set
  `Kratos:PasskeyEnabled=true` on the API. Configure the public base URL as
  the private endpoint reachable by the API, keep the admin URL private, and
  allow the Municode console as a browser return origin. The Kratos
  `session.lifespan` must cover the longest configured Municode idle window
  if remembered sessions are enabled. Municode issues
  `__Host-municode-session` and validates the attached Kratos session.
- Set `Bootstrap__InstallationId` to a stable installation identifier. Prepare
  a one-time setup token after migration. Substitute the installation and
  operation identifiers for your instance.

```sh
umask 077
mkdir -p .local/artifacts/setup
printf '%s\n' '{"installationId":"workspace-example","operationId":"first-operator"}' |
  dotnet run --project src/Municode.Api -c Release --no-build -- \
    bootstrap prepare --stdin --output-file "$PWD/.local/artifacts/setup/setup-token"
```

Complete first-operator setup over HTTPS using `POST /api/account/setup` with the
configured origin, or use `bootstrap complete --input-file <protected-file>`.
The protected JSON for the command contains the same `installationId` and
`operationId`, plus `setupToken`, `email`, `password`, an optional
`displayName`, `organizationName`, and `organizationSlug`. The command creates the first owner
and binds the owner's Kratos identity to Municode. Remove the protected input
and setup token after completion. Browser setup also returns a one-time
account recovery code for the owner; host completion does not. See
[account recovery codes](../specs/account-recovery-code.md).

## Providers, images, and Git

Configure `OpenBao:Address`, a dedicated KV v2 `MountPath` (default
`municode`), a deployment-specific `EnvironmentPrefix`, and `TokenFile`.
Grant the service access to its provider and integration credential paths
under `env/<environment>/orgs/`. Use distinct credentials for each installation.

An organization owner or admin can register a provider through `/api/providers`
and a plan through `/api/plans`. In `DevelopmentWorkspaces`, register a
runtime-qualified provider image with its account, allowed regions, image ID,
manifest SHA-256, and T3 protocol metadata. Match the image to an allowed plan,
SKU, region, and profile. Supply dated storage and compute estimates before
enabling admissions. Read `GET /api/development-workspaces/selections?organizationId=…`
to verify what the organization can select. Rotation of provider credentials
requires completed workspace operations and retired compute. Replacement
credentials must still verify any retained volumes.

### Enable an additional provider's stock Ubuntu workspace plan

Provider accounts and plans are organization-scoped catalog records; workspace
admission additionally requires an explicit deployment-policy image and size
profile. Add one image entry per provider account and update a profile to allow
the new plan ID, SKU, and region. For stock Ubuntu, use `Source: "ubuntu"` so
the API and worker take the T3 version, protocol, manifest digest, and coding
agent list from this release's pinned workspace recipe. Set
`ProviderImageId` to the provider's actual positive numeric Ubuntu 24.04 system
image/OS ID, not its display name or slug. Obtain that ID from the provider's
image catalog; for Hetzner, use the `id` from its available Ubuntu 24.04 x86
system-image entry. Image IDs are scoped to a provider account's configuration
and are not interchangeable between providers.

For example, after creating the `plan_helsinki` Hetzner plan and obtaining its
numeric image ID, merge these entries into the installed
`DevelopmentWorkspaces` policy:

```json
{
  "DevelopmentWorkspaces": {
    "Profiles": {
      "standard": {
        "MemoryGiB": 8,
        "CpuCount": 4,
        "DiskGiB": 160,
        "ComputeHourlyRate": 0.05,
        "AllowedPlanIds": ["plan_seed", "plan_helsinki"],
        "AllowedSkus": ["vc2-4c-8gb", "cpx32"],
        "AllowedRegions": ["ewr", "fsn1"]
      }
    },
    "Images": {
      "ubuntu-hetzner": {
        "DisplayName": "Ubuntu 24.04",
        "Source": "ubuntu",
        "ProviderAccountId": "provider_hetzner",
        "ProviderImageId": "161547269",
        "AllowedRegions": ["fsn1"],
        "Enabled": true,
        "RuntimeQualified": true,
        "QualifiedAt": "2026-11-29T00:00:00Z",
        "T3ConnectForNewWorkspaces": true
      }
    }
  }
}
```

Replace the example IDs, image ID, region, SKU, disk size, and rate with the
values for the registered account and its current catalog. `DiskGiB` is the
plan's local disk, shown with CPU and memory when users create a workspace.
Omit it to hide the disk size. Keep any existing profile
entries when merging. Use the same `DevelopmentWorkspaces` policy file the API
and worker load, then restart both services. The selections endpoint returns
the options admitted by that policy and explains enabled plans that are still
unavailable, including missing image/profile mappings and invalid stock image
identities. The dashboard exposes those reasons alongside selectable plans.
New workspaces use the VPS's local disk by default; `VolumeMonthlyRatePerGb` is
needed only when an organization opts into external storage.

Set `GitHub:ApiUrl` to the canonical public HTTPS API origin for GitHub App callbacks.
For ephemeral Git workflows, add an explicit tenant/repository/base-ref push
policy in `DevelopmentWorkspaces:Repositories`. A GitHub App connection created
under `/api/github-apps` must belong to the same organization. The issuer checks
the installation and selected repository before minting a short-lived,
repository-scoped token. An operator can also select a short-lived exact
OpenBao credential reference under that organization's
`integrations/workspace-repository-*/credentials/` path.

## Budget price catalog

Budgets estimate spend from `DevelopmentWorkspaces:PriceCatalog`, a map of
operator-maintained list prices keyed by a stable entry ID. Municode never
fetches prices from provider APIs, and the catalog is never read when creating,
starting, stopping or resizing workspaces. Copy prices from the provider's
published price list, then record where they came from and when they take
effect. Each entry has:

| Field | Meaning |
| --- | --- |
| `Provider` | `hetzner`, `digital-ocean` or `vultr`. |
| `ProviderAccountId` | Optional. An entry for a specific provider account wins over a provider-wide entry. |
| `Resource` | `compute` (default, priced per VM) or `storage` (priced per GB of workspace volume). |
| `Region` | Optional. A region entry wins over an entry without a region. |
| `Sku` | Provider size, required for `compute`. |
| `BillingModel` | `hourly` (default: every started hour at `HourlyRate`), `hourly_monthly_cap` (every started hour at `HourlyRate`, capped at `MonthlyRate` per month), `per_second` (`HourlyRate` prorated per second) or `monthly` (`MonthlyRate` per month, prorated by hour). |
| `HourlyRate`, `MonthlyRate` | Positive price per VM or per GB, as the billing model requires. |
| `MinimumCharge`, `MinimumBillableSeconds` | Optional minimum charge and minimum billed duration per resource for each month in which it is billed. |
| `Currency` | Three-letter ISO 4217 code in upper case. |
| `Source` | Where the price came from, for example a dated price page. |
| `EffectiveFrom` | When the price takes effect. Future entries are ignored until then, so you can stage a price change. |

```json
"PriceCatalog": {
  "synthetic-cx-nbg1": {
    "Provider": "hetzner", "Resource": "compute", "Region": "synthetic-region", "Sku": "synthetic-sku",
    "BillingModel": "hourly_monthly_cap", "HourlyRate": 0.01, "MonthlyRate": 5.99,
    "Currency": "EUR", "Source": "Provider price list, retrieved 2026-11-01", "EffectiveFrom": "2026-11-01T00:00:00Z"
  },
  "synthetic-volumes": {
    "Provider": "hetzner", "Resource": "storage", "BillingModel": "monthly", "MonthlyRate": 0.044,
    "Currency": "EUR", "Source": "Provider price list, retrieved 2026-11-01", "EffectiveFrom": "2026-11-01T00:00:00Z"
  }
}
```

When several entries match, the most specific one in effect is used: account,
then region, then the latest `EffectiveFrom`. A resource without a matching
entry falls back to the rate recorded when its VM was selected (the profile's
`ComputeHourlyRate`) or when its workspace was created (`VolumeMonthlyRatePerGb`),
and the budget states that a fallback rate was used. A resource with neither is
reported as a missing price and is not counted, never treated as zero. Entries
older than `PriceCatalogMaxAgeDays` (default 90) are flagged as stale. Invalid
entries are ignored and listed as a budget warning. Amounts in different
currencies are never converted or summed, so price each provider in the
currency your budgets use. Monthly caps, monthly rates and minimum charges apply
per calendar month. Weekly and quarterly budgets therefore apply them separately
in each calendar month the period covers.

## Integration contracts

Workspace client routes remain under `/api/development-workspaces`. Browser
mutations use `X-Municode-CSRF`. Scoped API keys use `workspaces:read` and
`workspaces:write`. Provider, plan, and GitHub administration have their own
scopes. CLI device login exchanges an approved session once and persists only
the generated API key's hash.

For a blocked start whose provider state needs reconciliation, an authorized
workspace writer may request `POST
/api/development-workspaces/{workspaceId}/vms/{vmId}/reconcile-start?organizationId=…`
with `{"generation": 1}` (use the VM's current generation). The request is
durable and handled by the worker; it is not a declaration that resources are
absent. The worker releases the compute reservation only when no allocation was
attempted or provider inventory confirms the exact generation-owned VM is
absent, all recorded provider actions are terminal, and any retained volume is
not recorded as attached (when provider verification is required, the worker
also confirms retained-volume ownership and detachment). If firewall creation
was attempted, the worker confirms its exact ownership and removes it only when
unattached, then verifies firewall absence. A live VM, pending action, stale
operation, ambiguous inventory, or ownership mismatch leaves the reservation
blocked for manual investigation.

For a Hetzner server-create HTTP 403, the blocked operation reports a fixed,
sanitized reason when the provider supplies a recognized code; otherwise it
reports a generic denial. A `resource_limit_exceeded` code calls for checking
account or project resource limits, while a generic 403 does not identify its cause. The worker
pauses the start without releasing its reservation or retrying the create.
Investigate in the Hetzner Console or with support, then use the explicit
reconciliation flow above; it still verifies resource absence before releasing
quota. Provider messages and response details are never displayed.

Runtime projects in this repository can reference `Municode.Common` for
`WorkspaceDbContext`, workspace services, DTOs, gateway options and
`IDevelopmentWorkspaceProvider`. Use `WorkspaceOwnership.Manager` in the
`managed-by` label. API enrollment and gateway authorization use their
existing generation-bound HTTP contracts. Gateway service endpoints accept the
`X-Municode-Gateway-Credential` header. The API queues lifecycle operations.

See [runtime setup](runtime.md) for worker, gateway and prepared-image configuration.
The worker claims and executes them. SSH keys and gateway service credentials
belong to the Municode runtime installation.
