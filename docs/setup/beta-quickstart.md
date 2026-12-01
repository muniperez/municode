# Beta tester quickstart: self-host from a local build

This guide seeds your own Municode control plane from a local build of `main`.
No signed release or Cosign is needed. Expect rough edges and report them as
GitHub issues.

## What you need

- A workstation with Git, Python 3.11+, the .NET 10 SDK, Node.js 22 with npm,
  OpenSSH, and Docker with Buildx running.
- An API token for Hetzner, DigitalOcean or Vultr, saved in an owner-only file.
  Seed uses it for the control-plane VPS and, by default, for coding VMs.
- A domain whose DNS you control. You add three A records during seeding.
- About 10 GB of free disk for the build.

Creating the VPS and workspaces costs money on your provider account. Seed shows
the recurring price before it creates anything.

## 1. Build the bundle

```sh
git clone https://github.com/muniperez/municode.git
cd municode
git checkout main
scripts/delivery/build-release.sh --ref HEAD
```

The build takes several minutes. Its last output line is the bundle directory,
`.local/artifacts/release/local-<rev>-<hash>/`. Save it in a variable:

```sh
BUNDLE=.local/artifacts/release/local-<rev>-<hash>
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

Apply creates the VPS and prints its IPv4 address. Create these A records
without a CDN proxy, for example with "DNS only" in Cloudflare:

| Record | Value |
| --- | --- |
| `console.beta.example.com` | VPS IPv4 |
| `api.beta.example.com` | VPS IPv4 |
| `*.workspaces.beta.example.com` | VPS IPv4 |

Seed waits for DNS, then installs and verifies the services. If it stops or
times out, continue it:

```sh
"$MUNICODE" seed resume <operation> --credential-file ~/.municode-provider.token
```

At the end, seed prints a one-time first-owner setup token, or the path of the
file where it saved the token. Enter it at `https://console.beta.example.com/setup`.
If it expires, run `"$MUNICODE" seed rotate-setup-token <operation>`.

Notes:

- Choose a provider region close to you. Uploading the ~500 MB bundle to a
  distant region can be very slow. From the US east coast, Hetzner `ash`
  uploads in under a minute.
- Seed pins the VPS SSH host key the first time it connects. Run it from a
  trusted network.

## 4. First login and first workspace

1. Open `/setup` on the console host, enter the token, create the owner account and name your workspace
   organization.
2. Optionally connect a GitHub App, now or later in **Settings → GitHub**.
3. Create a workspace from the dashboard. Seed has already registered your
   provider and a default plan. The first VM installs its toolchain on stock
   Ubuntu, which takes about 15 minutes.
4. Workspaces use the VPS's local disk unless you choose
   **Customize → Use external storage**.

## Updating

To deploy a newer `main`, build a new bundle and CLI as in step 1, then:

```sh
"$MUNICODE" deploy plan --instance <name> --bundle-dir "$BUNDLE" --trust local-build
"$MUNICODE" deploy apply <operation> --approve <digest>
```

Seed registers the instance. Run `"$MUNICODE" instance list` to see its name.

## Clean up

Delete your workspaces from the dashboard first. Then delete the control-plane
VPS, and any leftover volumes, firewalls or IPs, in your provider console, and
remove the DNS records.

## Known limitations

See open issues labelled `bug` in the repository. The
[operator guide](../operator.md) has the full safety model, deploy, backup and
rollback details.
