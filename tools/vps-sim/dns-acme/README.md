# Test DNS and Pebble ACME fixture

For current local-e2e host requirements and scenario status, see the
[local end-to-end guide](../../../docs/local-e2e.md). This fixture is synthetic
and does not qualify public DNS, certificates or a real provider.

Test-only tooling (ported from Selfrun; provenance in [../README.md](../README.md))
for the [local VPS simulator](../../../docs/specs/local-vps-simulator.md). It
needs Docker and an `openssl` CLI. Each run uses Python 3.9+ standard library
code and these pinned images:

- Pebble: `ghcr.io/letsencrypt/pebble@sha256:0c81f05d…` (image version label `2`)
- Python: `docker.io/library/python@sha256:1e1f6334…` (3.13-alpine)
- Control-plane Caddy: the `caddy` digest in `packaging/release.json`

```sh
# Start authoritative DNS + Pebble, then fetch the issuing root.
python3 -B tools/vps-sim/dns-acme/fixture.py up \
  --record console.vps-sim.example.com=IPV4 --record api.console.vps-sim.example.com=IPV4
# Check that the recorded root still belongs to the same Pebble start.
python3 -B tools/vps-sim/dns-acme/fixture.py root --state .local/artifacts/vps-sim/dns-acme/RUN
# Remove only this run's labelled containers and networks.
python3 -B tools/vps-sim/dns-acme/fixture.py down --state .local/artifacts/vps-sim/dns-acme/RUN
# Run the end-to-end check with the packaged Caddyfile, test ACME options and pinned Caddy.
python3 -B tools/vps-sim/dns-acme/fixture.py selftest
```

## Isolation and trust

- Every run has a random `vpsdnsacme-…` ID. Its containers and networks carry
  the `com.municode.vps-sim.dns-acme.run=<id>` label. Teardown removes only the
  recorded names that have that label. It never prunes and never matches
  resources by name pattern.
- Both networks are Docker `--internal`. No ports are published. Host DNS,
  the Mac trust store and browser profiles are untouched.
- DNS answers authoritatively. It returns exact A records and supports
  one-label wildcards scoped to the test zone; other names receive `NXDOMAIN`.
  It sends no AAAA records and does no recursion. Point application records at
  the application host, not the control plane.
- Pebble validates real challenges (`PEBBLE_VA_ALWAYS_VALID` is never set).
  `retryAfter` is 0 because some Caddy releases reject Pebble's HTTP-date
  `Retry-After`.
- Pebble's management API exposes CA private keys. It listens only on the
  run's separate management network. A run-generated directory CA verifies its
  HTTPS endpoint, and the fixture reads only `/roots/0`. The management API
  has no client authentication, so network isolation is its only access
  control. Keep participants off the management network.
- The directory CA (`directory-ca.pem`) is distinct from the issuing root
  (`issuer-root.pem`). Caddy trusts the directory CA through the test ACME
  option. HTTPS clients trust the issuing root only through an explicit
  `cafile`/`SSL_CERT_FILE`, in addition to public roots.
- Pebble creates a new issuing root on every start. `run.json` binds the root's
  SHA256 to the container ID and start time. After a restart, `root` fails and
  the run must be replaced. Teardown deletes the directory CA key and Caddy's
  private state. Public certificates, logs and `commands.log` remain under the
  ignored state directory.

## Control-plane Caddy

The simulator host install (#362) uses the test ACME directory and mounts its
directory CA read-only. The API and console use distinct synthetic account
identities so the pinned CertMagic client cannot overwrite one account record
when both startup certificates register in parallel (#399). The gateway's
on-demand policy reuses the console account, which is initialized before
workspace launch. Signed installs and the packaged Caddyfile are unchanged.
`selftest` applies the same overlay to `packaging/bundle/Caddyfile`, checks
with `caddy adapt` that each policy has only the test issuer and the intended
account, then obtains the API and console certificates with real challenges.
Caddy's private account data stays in disposable Docker volumes.

## Harness seam on the Lima network

`seam.py: start_for_run(context)` runs the same `dns_server.py` and the pinned
Pebble on the run's Lima user-v2 network, inside the runner VM `r`. It
creates no VM, so the manifest needs no new kind; `vps-sim down` removes the
services with `r`. It requires `context.driver.run` and `context.runner`
(`ipv4` plus `root(command, input_bytes=None, timeout=180, allowed=(0,))`), so
the harness must start the runner before this seam.

- Pebble comes from the pinned multi-arch index (the same digest as the
  Docker fixture), then the pinned `linux/arm64` manifest, then the binary,
  which is checked against a pinned SHA-256. It runs natively on arm64 with no
  Docker in the guest.
- Both run as systemd units (`municode-vps-dns.service`,
  `municode-vps-pebble.service`, user `vpsacme`, `Restart=no`) under
  `/opt/municode-vps-dnsacme`. DNS listens on `RUNNER_IPV4:53` over UDP and
  TCP. The ACME directory listens on `RUNNER_IPV4:14000`. The management API
  listens only on the runner's `127.0.0.1:15000`. Do not reuse these ports on
  `r`.
- The directory transport CA is generated in the guest, and its key never
  leaves it. The CA certificate and the issuing root are read over the
  runner's pinned root SSH. The root is fetched in the guest with `curl
  --cacert` against the directory CA. Both are saved under
  `<run>/dns-acme/` with their hashes in `dns-acme.json`. `verify_root()`
  fails if Pebble's systemd invocation changed or the root changed.
- `set_records({name: ipv4})` replaces participant A records. Only names
  inside `vps-sim.example.com` and canonical IPv4 addresses are accepted, and
  the ACME name cannot be overridden.
- After start, the seam calls `LimaRun.set_test_resolver`. VMs created later
  get a private vendor-data boothook that writes the systemd-resolved
  drop-in `/etc/systemd/resolved.conf.d/50-municode-vps-sim.conf`. The drop-in
  sets `DNS=RUNNER_IPV4` and `Domains=~vps-sim.example.com`, so only the test
  zone is routed there. Host DNS and provider user-data are not changed. VMs
  created earlier are not affected.
- `close()` clears the resolver for later VMs and stops both units.

`lima_check.py --checkout MAIN_CHECKOUT --run` is the opt-in live check. It
uses two VMs: a stand-in runner `r` with the seam's interface and one
participant. It checks guest-to-guest DNS over
53/udp+tcp, ACME on 14000, that management port 15000 is refused, a real
HTTP-01 issuance through the participant's port 80, and HTTPS on the
participant's port 443, verified with the issuing root and rejected with
public roots. It also checks the root binding and that a Pebble restart
invalidates the root. Evidence is written to the run directory as
`dns-acme-live.json`.

Docker containers in participant guests: Docker does not use the loopback
stub, so the boothook also creates the dummy link `municode-dns0` with the
address `169.254.53.53/32`, using a `municode-vps-dns0.service` unit for
reboots. It adds `DNSStubListenerExtra=169.254.53.53` and sets `"dns"` in
`/etc/docker/daemon.json`, merging with any existing keys. The default bridge
and compose networks (through `127.0.0.11`) then use the same zone-scoped
stub, so Caddy, the API and the worker resolve the ACME and app names while
public names still work. On the Lima network, `dns_server.py` also answers
names outside the zone with a non-authoritative REFUSED (`DNS_ZONE`), so any
resolver list that still includes the test DNS falls through to the public
server instead of stopping at NXDOMAIN. The live Docker check of the dummy
link is pending. An earlier attempt using a networkd `.netdev` did not create
the link.

Guest system trust for the issuing root is not handled by this seam. A
scenario installs it on `r` and the seed target and, through
`LimaRun.set_test_ca`, configures provider VMs created afterwards.

## Not verified here

The fixture runs on one Docker host. It does not prove the following:

- guest-container resolver namespaces (Lima guest routing and guest
  `systemd-resolved` are covered by `lima_check.py`, not by this fixture)
- an actual seeded Municode stack or browser flow
- application certificates
- custom-domain DoH
