# Use Municode

Sign in at the console origin supplied by your operator. The first owner completes
one-time installation setup; subsequent users receive access from an organization
owner or admin. Keep the console and API on their HTTPS origins and do not copy
session cookies or API keys into files, command history or support reports.

## Passkeys

When your operator enables passkeys, open **Settings → Account** and choose
**Add passkey** to save one with this device's screen lock, a phone or a
security key. Then choose **Sign in with passkey** on the sign-in page. Your
password keeps working, and a canceled passkey prompt leaves the password form
available. The same account settings list your passkeys and remove them; the
last remaining sign-in method cannot be removed. Adding or removing a passkey,
like changing your password, may first ask you to confirm it's you and then
signs out your other browser sessions. Passkey sign-in also approves
`municode login` requests from the CLI.

## Recovery code

Setup shows the first owner a one-time recovery code; save it somewhere safe.
If you forget your password, choose **Forgot password?** on the sign-in page,
enter your email, the recovery code and a new password. Municode signs out your
other browser sessions and shows a replacement code, because each code works
once. To create or replace a code while signed in, open **Settings → Account →
Recovery code**; you may first need to confirm it's you. API keys keep working
after a reset, so revoke any you no longer trust.

## Dashboard

The packaged dashboard is a static client of the standalone API. It lists
organization workspaces, offers provider/image/plan selections that the operator
has admitted, and follows the launch URL returned by the API. T3 and each preview
use a distinct generation-bound origin; an expired launch should be repeated
from the dashboard rather than by reusing a URL.

The dashboard child project owns its UI and browser behavior. Delivery only
serves its built `dist` output and applies no application-hosting redirects or
account assumptions.

The first operator setup asks for the workspace name and derives the internal
organization slug. Later users who create an organization in the dashboard
follow a short first-run wizard: create the organization, then optionally connect
a GitHub App. Skipping leaves GitHub setup available later in **Settings →
GitHub**.

The getting-started guide offers first-workspace setup when the selected
organization has no workspaces. If it already has a workspace, the guide opens
the Workspaces list instead.

When an operator enables workspace maintenance during a deploy, the dashboard
shows an accessible maintenance banner on workspace pages. Workspace changes
are paused while the banner is active, but workspace reads and existing T3 or
preview connections continue. The banner clears when maintenance is disabled.
If the maintenance check fails, **Retry maintenance status** checks again without
treating a connection error as confirmation that maintenance is active.

## CLI

The release archive stores executables below `cli/<runtime>/municode`
(`municode.exe` on Windows). Install the matching directory contents into a
protected location on your `PATH`. The CLI child project owns command behavior
and exact help; run `municode --help` from its released
binary for the accepted commands.

Operators use `municode seed` before ordinary authenticated workspace commands.
Seed never authenticates a workspace user. By default it reuses its provider
credential as `Default provider` with a default workspace plan on stock Ubuntu,
so the first owner can create a coding VM right after setup. With
`--workspace-provider no`, register a provider, image and plan in the dashboard
before creating the first coding VM. Seed uses a signed `--release <tag>` by
default; `--bundle-dir <dir> --trust local-build` seeds an unsigned local build
instead (see [the operator guide](operator.md#seed-a-fresh-control-plane)).

For control-plane registration, use `municode instance add`, `list`, `show`,
or `remove`. See [the operator command reference](operator.md#register-a-control-plane).

For the common upgrade, register an existing host (including one not created
with seed), review a plan, then approve exactly that plan:

```sh
municode instance add production --ssh ops@control.example.com
municode deploy plan --instance production --release latest
municode deploy apply <operation> --approve <digest>
```

Before the first authenticated probe, registration automatically pins the first
host key observed over SSH without independently authenticating it (trust on
first use). An attacker intercepting that first connection could impersonate the
host, so register on a trusted network. If a failed or interrupted attempt
publishes no registration, a retry is a new first-use attempt. For a registered
instance, later connections strictly check the saved key against its recorded
fingerprint and the remote host; probes also check the installation ID. Missing,
invalid or mismatched saved keys and changed remote keys are rejected, not
replaced; investigate unexpected changes. Deploy requires root or passwordless
`sudo -n`. Plan stages the release and checks whether it can be deployed; it
does not switch services, run migrations or change operator configuration.

| Command | Effect |
| --- | --- |
| `municode deploy plan --instance <name> --release <tag>` | Verifies the exact signed Municode release, stages it, and prints the preflight and approval digest. |
| `municode deploy plan --instance <name> --release latest [--prerelease]` | Resolves the most recently published eligible release to an exact signed tag. Drafts are excluded; opt in to prereleases with `--prerelease`. |
| `municode deploy plan --instance <name> --bundle-dir <dir> --trust local-build` | Verifies and stages a clean, unsigned local-build bundle. Trust is recorded as `local-build`. |
| `municode deploy apply <operation> --approve <digest> [--unseal-key-file <path>] [--drain-timeout <seconds>] [--offhost-backup <dir>]` | Rechecks approval on the host, follows the deploy unit, and verifies the public API and dashboard after commit. |
| `municode deploy status <operation>` | Reads the local journal and shows the registered host's active release, public `/health/version` when available, and the selected host operation's phase. |
| `municode deploy status --instance <name>` | Shows the same active and public release information plus the newest host operation by state-file modification time, without requiring a local journal. |
| `municode deploy resume <operation> [--unseal-key-file <path>]` | Follows the running unit or continues the interrupted apply or rollback. |
| `municode deploy rollback <operation> [--restore-database --accept-data-loss-since <timestamp>] [--accept-provider-reconciliation] [--unseal-key-file <path>]` | Restarts the previous release; a post-open restore requires explicit loss acknowledgements. |

Deploy requires an exact protocol match rather than matching CLI and release
source revisions. If the protocol differs, use the CLI from the target
release's `cli/<rid>/` directory. A blocked preflight exits nonzero and does
not produce an approval digest. The digest covers the pinned host and
installation, release identities, environment diff, migrations, image set and
effective configuration; it is not permission to deploy a different plan.

The host runs apply and rollback in a systemd unit that survives SSH loss.
Resume follows that unit if it is still running. After an interrupted apply,
the host rolls back if drain began but traffic could not have opened; create a
new plan to retry. Once traffic may have opened, resume retries forward.
Apply waits up to 900 seconds by default for in-flight workspace operations to
drain; `--drain-timeout` overrides that limit. Existing workspace VMs keep running
while control-plane services are switched.

If OpenBao has no host unseal key, supply `--unseal-key-file` using an owner-only
file. The CLI streams a single key over pinned SSH stdin, never through an
argument or the journal. Resupply the file if resuming requires restarting a
unit that needs the key. `--offhost-backup` copies the matched snapshot, which
includes secrets, to `<dir>/<operation>` with owner-only permissions and
verifies each file against the backup manifest before publishing the directory.

Rolling forward is recommended after traffic may have opened. A destructive
rollback restores the matched snapshot, losing changes since it was taken.
Pass `--restore-database --accept-data-loss-since <timestamp>` with the exact
`openAt` from status. If the worker may have resumed, also pass
`--accept-provider-reconciliation` and reconcile the provider resources listed
in the host backup's `post-open-operations.json`. A failed public check does
not trigger automatic rollback.

All deploy commands accept `--json`. Plan outputs a versioned object with
`schemaVersion`, `operation` (including `plan`, `phase`, `publishedAt`, and
`approvalDigest`), `activeRelease`, `preflight`, and `blockers`. Blocked
preflights can omit checks that could not run, and `approvalDigest` is `null`.
Status outputs `schemaVersion`, `instanceName`, `activeRelease`, `publicVersion`,
`publicVersionStatus`, `operation`, and `hostOperation`; absent records are
`null`. `hostOperation` contains `operationId`, `phase`, `source: "host-agent"`,
`pendingStep`, `unit` (`activeState` and `subState`), `trafficMayHaveOpened`,
`openAt`, `workerResumed`, and `backupCreated`.

Apply, resume and rollback report `schemaVersion`, `operation`, `hostOperation`,
`blockers`, `liveApprovalDigest`, `publicChecks` (entries with `endpoint` and
`passed`), and `offhostBackup` (the verified local path or `null`).
`operation` includes `execution` and `pendingStep` in addition to the plan
fields. `hostOperation` or its `unit` can be `null` when not returned by the
agent. `liveApprovalDigest` is non-null only if the host recomputed a different
digest; review a new plan rather than approving that value blindly.
Public checks run for committed applies, including after resume, and cover
`/health`, `/health/ready`, `/health/version`, `/api/account/capabilities`, and
the dashboard's `/runtime-config.json`. Blockers exit nonzero. Validation or
transport errors before a result is available are reported on stderr.

Use the API URL and a short-lived or scoped key issued by your installation.
Use `workspaces:read` for inspection and `workspaces:write` only for mutations.
Force deletion requires an organization owner/admin user session; API keys cannot
authorize this destructive operation.
Do not enter provider credentials on the command line where process inspection
can expose them.

## Workspace lifecycle

After selecting an admitted provider, image and plan, new workspaces default to
**local-only storage** (`storageLayout: 3`). Repositories, home, T3 state, artifacts
and build outputs live on the VPS disk, included in its compute price; there is
no external volume or separate storage charge. The dashboard starts the primary
VM on creation; CLI creation leaves it stopped until an explicit Start.

**Stop pauses the guest, not billing:** it retains the same VPS and local disk,
with compute still reserved and billed even in the stopped phase. Start resumes
the same server and generation. Reboot preserves local data. The disk is the
only copy: provider deletion or replacement loses it. Automatic replacement and
next-start resize are not supported for local-only primary VMs (a resize change
returns `workspace_local_resize_unsupported`). Only separately confirmed
workspace **Delete** destroys the VPS and disk and ends its compute billing.
Normal CLI deletion requires `--confirm-permanent-deletion`; the dashboard
requires typing the workspace name. Stop is not a substitute for Delete.

Normal deletion requires every VM to be cleanly stopped. If a stale workspace
cannot complete a clean stop, an organization owner or admin can use the
explicitly destructive force path:

```sh
municode workspaces delete <workspace-id> --force
```

`--force` is the confirmation. It bypasses the clean-stop precondition, destroys
the workspace VPS (including its local disk and all local-only data) and any
workspace-owned retained volume, and releases reserved compute/storage only
after provider cleanup is verified. It revokes gateway routes and sessions
before cleanup, and waits for existing folder jobs to stop before provider
cleanup. A live worker lease must finish first. If provider identity,
ownership or a deletion outcome is uncertain, Municode preserves the remaining
state and quota; resolve the blocker and retry with `--force`. Normal confirmed
delete behavior is unchanged. Force deletion waits for a recorded provider
deletion action before reconciling the VPS again; a surviving VPS must still
pass exact ownership checks, and provider absence must still be confirmed.
DigitalOcean and Vultr report deletion completion here by VPS absence, not by
an independently tracked provider action.

If the first start of a VM fails before enrollment after its VPS exists (during
allocation, server readiness, stock image provisioning, SSH readiness, volume
attach or mount, or bootstrap) on a workspace with external storage, a
normal stop skips the unreachable runtime and fences the guest by deleting its
exactly owned VPS. The retained volume is kept, compute quota is released, and
the stop records `unenrolled_bootstrap_failure_fenced_by_server_delete`. The
workspace can then restart or be deleted normally. If the VPS or volume lacks
exact ownership proof, the stop reports `workspace_unenrolled_ownership_unconfirmed`
and deletes nothing. If no volume is recorded, it reports
`workspace_unenrolled_volume_unrecorded`. A start records the volume before it
creates the VPS, so this indicates a reconciliation gap. If the start failed
during allocation and more than one owned VPS is found, the stop reports
`workspace_unenrolled_allocation_unconfirmed` and deletes nothing.

If you stop a workspace before its start sent the request to create the VPS, for
example right after creating it, the stop deletes any firewall that start
created, releases the VM reservation, and finishes as `stopped`. When the create
request may already have been sent, the stop first confirms over a short settle
period that no owned VPS appeared. While it waits, it reports
`workspace_allocation_settling`. If a VPS does appear, the stop deletes it as
described above. If the stop can't match provider state to the interrupted
start, it reports `workspace_allocation_unconfirmed`. For an ephemeral VM, it
reports `workspace_unallocated_saved_source_unconfirmed`. In both cases it
deletes nothing and keeps the reservation.

A normal `municode workspaces delete` also works on a workspace like that. This
applies only if every start stopped before it sent a create request for the
workspace's storage volume, or for its VPS with local-disk storage, and the
provider lists no matching resource. If a start may have sent that request
without recording the resource, the delete still stops before changing
anything. With external storage it reports `workspace_delete_volume_unrecorded`;
with local-disk storage it reports `workspace_local_compute_required`.

A local-disk workspace (the default) keeps its data on the VPS disk, so stop
never deletes that VPS. If the workspace's first VPS never enrolled, the
workspace never had a gateway route, session, task, folder job, resumed run, or
saved stop. In that case the stop reports `workspace_unenrolled_delete_required`.
Run a normal `municode workspaces delete`. It deletes the exactly owned VPS
without contacting the guest, removes its IP and firewall, releases quota, and
records `unenrolled_bootstrap_failure_fenced_by_server_delete`.

For any other unenrolled local-disk VM, or an ephemeral VM, the stop reports
`workspace_unenrolled_data_unconfirmed`. The VPS and any data remain reserved
and billed because missing enrollment does not prove that the disk is empty.
An operator must reconcile the data and provider resources. Force deletion is
destructive and requires explicit confirmation.

To opt into a separately billed retained volume, choose **Customize → Use
external storage** in the create dialog, or pass `--external-storage --volume-gb
20` to `municode workspaces create`. Without opt-in, `--volume-gb` is ignored and
the local workspace's stored volume size is zero. Local cost estimates need no
storage GB or volume price; they include billed stopped compute. Existing
external-storage workspaces keep `/workspace` on the VPS system disk; the
separate retained volume stores repository checkpoints only. If its device is
unavailable, local work stays usable while checkpointing reports **Unavailable**.
Stop must save a final checkpoint before the VPS can be replaced. Start may use a
new VPS and restores repositories only; T3 state, home, artifacts and other local
files are not included. External storage remains billed while stopped. Optional
encrypted checkpoint export also covers repositories only, not the whole VPS.
Deletion is permanent and separately confirmed.
External storage opt-in is unavailable in the dashboard when volume pricing is
missing or reported as zero; local-only creation remains available.

If you close a T3 terminal while its shell is idle at the prompt, Stop ends that shell
for you. If stop still reports a live T3 terminal shell, the shell is running a command or
job, or Stop could not prove it idle: finish the job and run `exit` at the shell prompt.
Stop keeps waiting and retries automatically once the shell exits.

Ephemeral Git-backed workspaces are safe only for the selected repository,
base ref and recovered commit. Ignored or local-only files must not be assumed
to survive. The dashboard or CLI must surface a failed or unknown operation
instead of treating it as complete.

## Budgets

**Settings → Budgets** compares an estimated cost with optional organization
budgets. Every organization member can view budgets; only owners
and admins create, edit or delete them (API key scopes `budgets:read` and
`budgets:write`). Budgets only inform. Crossing a threshold never blocks
creating or starting a workspace and never stops resources.

Each budget has an amount per period: a calendar month, an ISO week (Monday to
Sunday) or a calendar quarter, all in UTC. Its scope narrows what is counted.
Provider accounts are applied first. Within them, you can select whole
workspaces (all their VMs and storage) or individual VMs (only their compute).
Empty selections include everything, and selections that no longer exist are
reported as warnings. The API and webhook payload name the limit `amount` with a
`period` of `month`, `week` or `quarter`, and the selections `providerAccountIds`,
`workspaceIds` and `vmIds`.

The estimate is not an invoice and does not include provider-reported charges.
It assumes every VM that currently reserves compute runs for the whole period
and every retained volume is kept for the whole period. A full calendar month
counts as 720 hours, so a quarter is three monthly amounts. A week counts its
actual hours, split at a month boundary, and monthly caps and minimum charges
apply separately in each calendar month. The card also shows the monthly run
rate. Prices come from the
operator's price catalog for each provider, region and size, including hourly
billing, monthly caps, per-second billing and minimum charges. Without a
catalog entry, the rate recorded when the VM was selected or the workspace was
created is used, and the provider's assumptions say a fallback rate was used.
The total is grouped by provider account, and each provider lists the prices
and billing rules it assumed. Workspaces priced in another currency are
excluded and listed separately, never converted or summed. A missing price
marks the estimate incomplete and is not counted as zero. Prices older than the
operator's limit are marked stale. Viewing budgets never records anything.

The worker checks budgets in the background (every five minutes by default) and
notifies once per threshold per budget period (the UTC month, ISO week or
quarter). If several thresholds are
crossed at once, one notification names the highest and lists all of them in
`crossedThresholds`. Changing the amount, period, thresholds or scope starts a new
alert baseline; changing only the name or notification settings does not. Each budget
chooses its channels:

- **In-app** (on by default): a `budget.threshold_crossed` audit event and a
  dismissible dashboard notice.
- **Signed webhook**: a JSON `POST` to a public HTTPS URL. The full URL is
  write-only; the dashboard shows only its origin. A signing secret is shown
  once when the webhook is created or the secret is rotated. Each request has
  `X-Municode-Event: budget.threshold_crossed`, `X-Municode-Delivery` (a stable
  ID for de-duplication), `X-Municode-Timestamp` (Unix seconds) and
  `X-Municode-Signature: sha256=<hex>`, where the hex is
  `HMAC-SHA256(secret, "<timestamp>.<raw body>")`. Compare in constant time and
  reject stale timestamps. Any 2xx response counts as delivered; other results
  are retried with exponential backoff and then marked failed. Redirects are not
  followed, and targets that resolve to private or loopback addresses are
  refused.

- **Email**: one plain-text email per recipient. Recipients are the
  organization's owners and admins (the default) or all members. Email goes to
  each member's account address; you cannot add other addresses. Membership and
  role are checked again just before sending, so removed members get nothing.
  The email names the budget period and its dates and lists the threshold, the
  estimated projection for the period, the top contributors,
  warnings and assumptions. It states that the figures are estimates and that
  budgets never block or stop resources. It never contains webhook URLs, signing
  secrets or credentials. Email needs an operator to configure outbound email.
  Until then the budget card shows "not configured" and no email is queued or
  sent.

**Recent notifications** on each budget card shows each delivery's status,
attempts and last error. Turning a channel off cancels its pending deliveries.

**Provider-reported charges** appear on each budget card separately from the
estimate. For each provider account in the budget's scope, the card shows the
month-to-date amount the provider reports for the current UTC month (also for
weekly and quarterly budgets), in the provider's currency, with the time it was reported ("as of"). Totals are listed
per currency; different currencies are never converted or summed, and the
amounts are never added to the estimate or used for threshold alerts. Each
amount covers the whole provider account, including resources Municode does not
manage. The worker refreshes them about once an hour. An amount older than
three hours is marked **Stale**. If a refresh fails, the card shows **Refresh
failed** with the last reported amount, if any. Missing data shows as **Not
available**, never as zero.

- **DigitalOcean**: `month_to_date_usage` from the read-only customer balance
  endpoint. A custom-scoped API token needs the `billing:read` scope.
- **Vultr**: the account's pending charges (accrued since the last invoice). The
  API key's user needs billing access.
- **Hetzner Cloud** has no billing API, so its accounts always show "Provider-reported
  charges not available".

Only the aggregated amount is stored; invoice line items are never retrieved or
kept.

## Removing a checkout

For a checkout with scratch-mounted build outputs, use the dashboard's confirmed
**Delete folder** operation on the checkout under `/workspace/repos`. Finish work
and close processes using it first, fetch disk usage, verify and type the exact
folder path, and acknowledge permanent deletion. Wait for **Folder deleted**
before cloning to the same path again. A failed, cancelled, partial or unknown
result requires another scan to inspect what remains, not an assumption of success.

Ordinary `rm -rf` can exit nonzero with `EBUSY` while scratch outputs are mounted;
later watcher cleanup cannot change that exit status. Confirmed checkout deletion
requires a qualified image containing this support and refuses unsafe mount,
identity or active-use conditions rather than deleting across them.
