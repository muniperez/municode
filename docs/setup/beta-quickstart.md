# Beta tester quickstart: self-host from a local build

This guide seeds your own Municode control plane from a local build of `main`.
No signed release or Cosign is needed. Expect rough edges and report them as
GitHub issues.

## What you need

- A workstation with Git, Python 3.11+, the .NET 10 SDK, Node.js 22 with npm,
  OpenSSH, and Docker with Buildx running.
- A read/write API token for Hetzner, DigitalOcean or Vultr, saved in an
  owner-only file. Seed uses it for the control-plane VPS and, by default, for
  coding VMs.
- A domain whose DNS you control. You add three A records during seeding.
- About 10 GB of free disk for the build.

Creating the VPS and workspaces costs money on your provider account. Seed shows
the recurring price before it creates anything.

## 1. Build the bundle

The build runs `python3` and needs Python 3.11 or later. macOS ships Python
3.9 as `python3`, and the build then fails near the end with
`module 'hashlib' has no attribute 'file_digest'`. Check the version first.
If it is older, install a newer Python, for example with Homebrew, and put it
first on your `PATH`.

```sh
python3 --version
```

```sh
git clone https://github.com/muniperez/municode.git
cd municode
git checkout main
scripts/delivery/build-release.sh --ref HEAD
```

The first build takes several minutes. Its last output line is the absolute
path of the bundle directory, ending in
`.local/artifacts/release/local-<rev>-<hash>`. Save that full path in a
variable, so later commands work from any directory:

```sh
BUNDLE=/path/to/municode/.local/artifacts/release/local-<rev>-<hash>
(cd "$BUNDLE" && sha256sum --check --strict checksums.txt)
```

Use the CLI from that bundle, not another build. Seed requires the CLI and the
bundle to come from the same commit. The CLI is inside the bundle archive. Pick
your platform: `osx-arm64`, `linux-x64`, `linux-arm64` or `win-x64`.

```sh
mkdir -p .local/artifacts/cli
tar -xzf "$BUNDLE"/municode-0.0.0-local-linux-any.tar.gz -C .local/artifacts/cli
MUNICODE="$PWD/.local/artifacts/cli/municode-0.0.0-local/cli/osx-arm64/municode"
"$MUNICODE" --help
```

On older macOS without `sha256sum`, use `shasum -a 256 --check checksums.txt`.

The default images are `linux/amd64`. Use x86 VPS sizes, or build with
`--platform linux/arm64` for an ARM host.

## 2. Save the provider token

```sh
install -m 600 /dev/null ~/.municode-provider.token
# Paste the token into the file with an editor. Don't echo it in your shell.
```

## 3. Seed the control plane

Pick three hostnames under your domain, for example
`console.beta.example.com`, `api.beta.example.com` and
`workspaces.beta.example.com`.

```sh
"$MUNICODE" seed plan \
  --provider hetzner --region ash --size cpx21 \
  --dashboard-hostname console.beta.example.com \
  --api-hostname api.beta.example.com \
  --gateway-domain workspaces.beta.example.com \
  --bundle-dir "$BUNDLE" --trust local-build \
  --credential-file ~/.municode-provider.token
```

Plan prints the cost, an operation ID and an approval digest. It creates
nothing yet. Then apply:

```sh
"$MUNICODE" seed apply <operation> \
  --credential-file ~/.municode-provider.token --approve <approval-digest>
```

Apply creates the VPS, prints its IPv4 address and the exact DNS records, and
then keeps running while it waits for DNS. Leave it running. In your DNS
provider, create these A records without a CDN proxy, for example with
"DNS only" in Cloudflare. A short TTL, such as 60 seconds, helps if you need
to fix a record.

| Record | Value |
| --- | --- |
| `console.beta.example.com` | VPS IPv4 |
| `api.beta.example.com` | VPS IPv4 |
| `*.workspaces.beta.example.com` | VPS IPv4 |

Create the records promptly. If your workstation looks up a hostname before
its record exists, its resolver can cache the miss for a while, and seed keeps
waiting even though public DNS is correct. On macOS, clear that cache with
`sudo dscacheutil -flushcache; sudo killall -HUP mDNSResponder`.

Seed waits for DNS, then installs and verifies the services. If it stops or
times out, continue it:

```sh
"$MUNICODE" seed resume <operation> --credential-file ~/.municode-provider.token
```

When the services are healthy, seed prints the path of an owner-only file with
a one-time first-owner setup token, such as
`~/.config/municode/seed/<operation>/setup-token`. Enter the token at
`https://console.beta.example.com/setup`. Seed also registers the instance for
`deploy`, using the console hostname as its name.
If it expires, run `"$MUNICODE" seed rotate-setup-token <operation>`.

Notes:

- Choose a provider region close to you. Uploading the ~500 MB bundle to a
  distant region can be very slow. From the US east coast, Hetzner `ash`
  uploads in under a minute.
- Seed pins the VPS SSH host key the first time it connects. Run it from a
  trusted network.

## 4. First login and first workspace

1. Open `/setup` on the console host. Enter the setup token, your email,
   optionally your name, and a password. **Workspace name** is the name of
   your organization. It defaults to the part of your email before `@`, and
   you can change it. Select **Complete setup**.
2. Setup shows a one-time **recovery code**. Copy or download it and keep it
   somewhere safe; it is the only way to reset a forgotten password without
   host access. Check **I saved my recovery code** and select **Continue**.
   Setup signs you in and opens **Getting started**. If automatic sign-in
   fails, select **Continue to sign in** and sign in with the email and
   password you just set.
3. Optionally connect a GitHub App, now or later in **Settings → GitHub**.
4. Create a workspace from the dashboard. Seed has already registered your
   provider as **Default provider**, with the default plan that `seed plan`
   described. The first VM installs its toolchain on stock Ubuntu, which
   takes about 15 minutes.
5. Each workspace stores its data on its own coding VM's local disk, not on
   the control-plane VPS. To keep repository checkpoints on a provider volume
   that survives a stop, choose **Customize → Use external storage**.

To also launch workspaces on another provider account, add the account and a
plan in **Settings**. Then add an image and size profile for it to the
deployment policy, and restart the API and worker. See
[Enable an additional provider's stock Ubuntu workspace plan](control-plane.md#enable-an-additional-providers-stock-ubuntu-workspace-plan).

## Updating

To deploy a newer `main`, build a new bundle and CLI as in step 1, then:

```sh
"$MUNICODE" deploy plan --instance <name> --bundle-dir "$BUNDLE" --trust local-build
"$MUNICODE" deploy apply <operation> --approve <digest>
```

Use the new CLI from the new bundle. The instance name is the console
hostname, for example `console.beta.example.com`. Run
`"$MUNICODE" instance list` to see it.

## Clean up

Delete your workspaces from the dashboard first. Then delete the control-plane
VPS, and any leftover volumes, firewalls or IPs, in your provider console, and
remove the DNS records. Finally, remove the local registration with
`"$MUNICODE" instance remove <name>`. The seed SSH key and setup token stay in
`~/.config/municode/seed/<operation>/`. Delete that directory once you no
longer need the server.

## Known limitations

See open issues labelled `bug` in the repository. The
[operator guide](../operator.md) has the full safety model, deploy, backup and
rollback details.
