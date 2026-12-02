#!/bin/sh
# SPDX-License-Identifier: MPL-2.0
set -eu
umask 077

usage() {
    echo "Usage: seed-start.sh --release-tag TAG --release-root PATH --installation-id ID" >&2
    echo "  --dashboard-hostname HOST --api-hostname HOST --gateway-domain DOMAIN" >&2
    echo "  --bundle-sha256 SHA --setup-token-output PATH [--host-root PATH] [--policy-file PATH]" >&2
    echo "  [--management-address CIDR] [--workspace-defaults PATH] [--trust github-sigstore|local-build]" >&2
    echo "  [--test-hetzner-api URL] [--test-acme-directory URL --test-acme-directory-ca PATH" >&2
    echo "   --test-acme-directory-ca-sha256 HEX]  (local VPS simulator only; requires --trust local-build)" >&2
    exit 2
}

release_tag=
release_root=
installation_id=
dashboard_hostname=
api_hostname=
gateway_domain=
bundle_sha256=
host_root=/
policy_file=
management_address=
workspace_defaults=
setup_token_output=
trust=github-sigstore
test_hetzner_api=
test_acme_directory=
test_acme_directory_ca=
test_acme_directory_ca_sha256=
while [ "$#" -gt 0 ]; do
    case "$1" in
        --release-tag) [ "$#" -ge 2 ] || usage; release_tag=$2; shift 2 ;;
        --release-root) [ "$#" -ge 2 ] || usage; release_root=$2; shift 2 ;;
        --installation-id) [ "$#" -ge 2 ] || usage; installation_id=$2; shift 2 ;;
        --dashboard-hostname) [ "$#" -ge 2 ] || usage; dashboard_hostname=$2; shift 2 ;;
        --api-hostname) [ "$#" -ge 2 ] || usage; api_hostname=$2; shift 2 ;;
        --gateway-domain) [ "$#" -ge 2 ] || usage; gateway_domain=$2; shift 2 ;;
        --bundle-sha256) [ "$#" -ge 2 ] || usage; bundle_sha256=$2; shift 2 ;;
        --host-root) [ "$#" -ge 2 ] || usage; host_root=$2; shift 2 ;;
        --policy-file) [ "$#" -ge 2 ] || usage; policy_file=$2; shift 2 ;;
        --management-address) [ "$#" -ge 2 ] || usage; management_address=$2; shift 2 ;;
        --workspace-defaults) [ "$#" -ge 2 ] || usage; workspace_defaults=$2; shift 2 ;;
        --setup-token-output) [ "$#" -ge 2 ] || usage; setup_token_output=$2; shift 2 ;;
        --trust) [ "$#" -ge 2 ] || usage; trust=$2; shift 2 ;;
        --test-hetzner-api) [ "$#" -ge 2 ] && [ -n "$2" ] || usage; test_hetzner_api=$2; shift 2 ;;
        --test-acme-directory) [ "$#" -ge 2 ] && [ -n "$2" ] || usage; test_acme_directory=$2; shift 2 ;;
        --test-acme-directory-ca) [ "$#" -ge 2 ] && [ -n "$2" ] || usage; test_acme_directory_ca=$2; shift 2 ;;
        --test-acme-directory-ca-sha256) [ "$#" -ge 2 ] && [ -n "$2" ] || usage
            test_acme_directory_ca_sha256=$2; shift 2 ;;
        *) usage ;;
    esac
done
[ -n "$release_tag" ] && [ -n "$release_root" ] && [ -n "$installation_id" ] &&
[ -n "$dashboard_hostname" ] && [ -n "$api_hostname" ] && [ -n "$gateway_domain" ] &&
[ -n "$bundle_sha256" ] && [ -n "$setup_token_output" ] || usage
case "$trust" in
    github-sigstore|local-build) ;;
    *) usage ;;
esac
simulator="$test_hetzner_api$test_acme_directory$test_acme_directory_ca$test_acme_directory_ca_sha256"
if [ -n "$simulator" ] && [ "$trust" != local-build ]; then
    echo "Simulator settings require --trust local-build; signed installations refuse them." >&2
    exit 1
fi
case "$test_acme_directory_ca" in
    ''|/*) ;;
    *) echo "--test-acme-directory-ca must be an absolute path." >&2; exit 1 ;;
esac

case "$release_root:$host_root:$setup_token_output" in
    /*:/*:/*) ;;
    *) echo "Seed installation paths must be absolute." >&2; exit 1 ;;
esac
[ -d "$release_root" ] && [ -f "$release_root/install.sh" ] || {
    echo "The exact extracted release root is unavailable." >&2
    exit 1
}
for command in docker python3; do
    command -v "$command" >/dev/null || {
        echo "Required host command is unavailable: $command" >&2
        exit 1
    }
done
docker compose version >/dev/null

# A local build has no signed tag; install_host.py then records trust local-build.
set -- --host-root "$host_root" --bundle-sha256 "$bundle_sha256"
if [ "$trust" = local-build ]; then
    set -- "$@" --local-build
else
    set -- "$@" --verified-release-tag "$release_tag"
fi
set -- "$@" --installation-id "$installation_id" --dashboard-hostname "$dashboard_hostname" \
    --api-hostname "$api_hostname" --gateway-domain "$gateway_domain"
[ -z "$policy_file" ] || set -- "$@" --policy-file "$policy_file"
[ -z "$management_address" ] || set -- "$@" --management-address "$management_address"
[ -z "$workspace_defaults" ] || set -- "$@" --workspace-defaults "$workspace_defaults"
[ -z "$test_hetzner_api" ] || set -- "$@" --test-hetzner-api "$test_hetzner_api"
[ -z "$test_acme_directory" ] || set -- "$@" --test-acme-directory "$test_acme_directory"
[ -z "$test_acme_directory_ca" ] || set -- "$@" --test-acme-directory-ca "$test_acme_directory_ca"
[ -z "$test_acme_directory_ca_sha256" ] ||
    set -- "$@" --test-acme-directory-ca-sha256 "$test_acme_directory_ca_sha256"
"$release_root/install.sh" "$@"

if [ "$trust" = local-build ]; then
    # Load and verify the bundled images with the deploy agent's checks before Compose needs them.
    python3 -B - "$release_root" "$release_tag" <<'PY'
import json
import sys
from pathlib import Path

root = Path(sys.argv[1])
sys.path.insert(0, str(root))
try:
    import deploy_host

    manifest = json.loads((root / "release-manifest.json").read_text())
    deploy_host.require("municode-v" + manifest["version"] == sys.argv[2],
                        "The local build does not match the selected release tag.")
    try:
        deploy_host.prime_images(deploy_host.Runner(), root, manifest)
    except deploy_host.LocalImageError:
        # Reserved status maps to a fixed CLI diagnostic; never forward remote output.
        sys.exit(46)
except (ImportError, OSError, ValueError, KeyError) as error:
    sys.exit(f"Loading the local build's images failed: {error}")
PY
fi

secrets_dir="${host_root%/}/etc/municode/secrets"
compose() {
    "${host_root%/}/usr/local/sbin/municode-compose" "$@"
}

preflight_openbao_ownership() {
    existing_volumes="$(docker volume ls -q \
        --filter label=com.docker.compose.project=municode \
        --filter label=com.docker.compose.volume=openbao)"
    if [ -n "$existing_volumes" ]; then
        [ "$(printf '%s\n' "$existing_volumes" | wc -l)" -eq 1 ] || {
            echo "Pre-existing OpenBao volumes are ambiguous; refusing any Compose mutation." >&2
            exit 1
        }
        [ "$(docker volume inspect \
            --format '{{ index .Labels "com.municode.installation-id" }}' \
            "$existing_volumes")" = "$installation_id" ] || {
            echo "Pre-existing OpenBao volume ownership changed before startup." >&2
            exit 1
        }
    fi
    existing_containers="$(compose ps -aq openbao openbao-agent)"
    for container in $existing_containers; do
        [ "$(docker inspect \
            --format '{{ index .Config.Labels "com.municode.installation-id" }}' \
            "$container")" = "$installation_id" ] || {
            echo "Pre-existing OpenBao container ownership changed before startup." >&2
            exit 1
        }
    done
}
preflight_openbao_ownership
compose up -d postgres openbao

openbao_init="$secrets_dir/openbao-seed-init.json"
openbao_pending="$openbao_init.pending"
openbao_configured="$secrets_dir/openbao-seed-configured"

valid_openbao_record() {
    python3 -B - "$1" 2>/dev/null <<'PY'
import json
import sys
value = json.load(open(sys.argv[1]))
assert len(value["unseal_keys_b64"]) == 1
assert isinstance(value["root_token"], str) and value["root_token"]
PY
}

reset_unconfigured_openbao() {
    [ ! -e "$openbao_configured" ] || {
        echo "Configured OpenBao recovery material is missing; refusing to reset application data." >&2
        exit 1
    }
    volume="$(docker volume ls -q \
        --filter label=com.docker.compose.project=municode \
        --filter label=com.docker.compose.volume=openbao \
        --filter "label=com.municode.installation-id=$installation_id")"
    [ -n "$volume" ] && [ "$(printf '%s\n' "$volume" | wc -l)" -eq 1 ] || {
        echo "No unique OpenBao volume is owned by this exact installation; preserve the host." >&2
        exit 1
    }
    [ "$(docker volume inspect \
        --format '{{ index .Labels "com.municode.installation-id" }}' "$volume")" \
        = "$installation_id" ] || {
        echo "OpenBao volume ownership changed before reset." >&2
        exit 1
    }
    containers="$(compose ps -aq openbao openbao-agent)"
    owned_containers=
    for container in $containers; do
        [ "$(docker inspect \
            --format '{{ index .Config.Labels "com.municode.installation-id" }}' \
            "$container")" = "$installation_id" ] || {
            echo "OpenBao container ownership changed before reset." >&2
            exit 1
        }
        owned_containers="$owned_containers $container"
    done
    for container in $owned_containers; do
        docker rm -f "$container"
    done
    docker volume rm "$volume"
    rm -f "$openbao_init" "$openbao_pending" "$secrets_dir/openbao-unseal-key" \
        "$secrets_dir/openbao-root-token"
    compose up -d openbao
}

openbao_exec() {
    compose exec -T \
        -e BAO_ADDR=https://openbao:8200 \
        -e BAO_CACERT=/run/secrets/openbao-ca.crt \
        openbao "$@"
}

read_openbao_initialized() {
    attempt=0
    while [ "$attempt" -lt 12 ]; do
        attempt=$((attempt + 1))
        result="$(openbao_exec \
            sh -c 'bao status -format=json 2>/dev/null || true' |
            python3 -c 'import json,sys
try:
    value=json.load(sys.stdin).get("initialized")
    print("true" if value is True else "false" if value is False else "unknown")
except Exception:
    print("unknown")')"
        case "$result" in
            true|false) printf '%s\n' "$result"; return 0 ;;
        esac
        sleep "${MUNICODE_SEED_OPENBAO_READY_INTERVAL:-2}"
    done
    return 1
}
initialized="$(read_openbao_initialized)" || {
    echo "OpenBao did not return valid readiness status; no volume or recovery record was changed." >&2
    exit 1
}
if [ ! -s "$openbao_init" ]; then
    if [ -e "$openbao_pending" ]; then
        if valid_openbao_record "$openbao_pending"; then
            [ "$initialized" = "true" ] || {
                rm -f "$openbao_pending"
                initialized=false
            }
            [ ! -e "$openbao_pending" ] || {
                mv "$openbao_pending" "$openbao_init"
            }
        elif [ "$initialized" = "false" ]; then
            rm -f "$openbao_pending"
        else
            echo "OpenBao positively reports initialized but seed recovery output is invalid; preserving data for reconciliation." >&2
            exit 1
        fi
    fi
    if [ ! -s "$openbao_init" ]; then
        [ "$initialized" = "false" ] || {
            echo "OpenBao positively reports initialized but no owned seed recovery record exists; preserving data." >&2
            exit 1
        }
        openbao_exec \
            bao operator init -key-shares=1 -key-threshold=1 -format=json > "$openbao_pending"
        chmod 600 "$openbao_pending"
        valid_openbao_record "$openbao_pending" || {
            echo "OpenBao initialization output is incomplete; preserving state. Resume requires a positive readiness status and valid recovery material if initialized; otherwise operator reconciliation is required." >&2
            exit 1
        }
        mv "$openbao_pending" "$openbao_init"
    fi
elif [ "$initialized" = "false" ]; then
    reset_unconfigured_openbao
    rm -f "$openbao_init"
    openbao_exec \
        bao operator init -key-shares=1 -key-threshold=1 -format=json > "$openbao_pending"
    valid_openbao_record "$openbao_pending" || {
        echo "OpenBao initialization output is incomplete; preserving state. Resume requires a positive readiness status and valid recovery material if initialized; otherwise operator reconciliation is required." >&2
        exit 1
    }
    mv "$openbao_pending" "$openbao_init"
fi

python3 -B - "$openbao_init" "$secrets_dir/openbao-unseal-key" \
    "$secrets_dir/openbao-root-token" <<'PY'
from pathlib import Path
import json
import os
import sys

source, unseal, root = map(Path, sys.argv[1:])
value = json.loads(source.read_text())
keys = value["unseal_keys_b64"]
assert len(keys) == 1 and isinstance(value["root_token"], str) and value["root_token"]
for path, content in ((unseal, keys[0]), (root, value["root_token"])):
    path.write_text(content + "\n")
    os.chmod(path, 0o600)
PY
unseal_key="$(cat "$secrets_dir/openbao-unseal-key")"
openbao_exec bao operator unseal "$unseal_key" >/dev/null 2>&1 || true
unset unseal_key

OPENBAO_ROOT_TOKEN_FILE="$secrets_dir/openbao-root-token" \
    compose --profile maintenance run --rm openbao-configure
[ -s "$secrets_dir/openbao-approle/role-id" ] &&
[ -s "$secrets_dir/openbao-approle/secret-id" ] || {
    echo "OpenBao Municode AppRole configuration is incomplete." >&2
    exit 1
}
: > "$openbao_configured.pending"
chmod 600 "$openbao_configured.pending"
mv "$openbao_configured.pending" "$openbao_configured"
for migration in database-initialize kratos-migrate api-migrate; do
    compose up --abort-on-container-exit --exit-code-from "$migration" "$migration"
done
compose up -d

setup_token="$secrets_dir/bootstrap/setup-token"
token_rotated_this_run=false
valid_setup_token() {
    [ -f "$1" ] &&
    [ "$(stat -c %a "$1")" = "600" ] &&
    [ "$(wc -c < "$1")" -eq 65 ] &&
    grep -Eq '^[0-9a-f]{64}$' "$1"
}
if [ -e "$setup_token" ] && ! valid_setup_token "$setup_token"; then
    # Only this exact seed-owned output may be discarded; a valid one is immutable.
    rm -f "$setup_token"
fi
if ! valid_setup_token "$setup_token"; then
    printf '%s\n' \
        "{\"installationId\":\"$installation_id\",\"operationId\":\"first-owner\"}" |
        compose --profile maintenance run --rm --no-TTY api-bootstrap \
            prepare --stdin --output-file /run/municode-bootstrap/setup-token
    if [ -e "$setup_token" ] && ! valid_setup_token "$setup_token"; then
        rm -f "$setup_token"
    fi
    if ! valid_setup_token "$setup_token"; then
        printf '%s\n' \
            "{\"installationId\":\"$installation_id\",\"operationId\":\"first-owner\"}" |
            compose --profile maintenance run --rm --no-TTY api-bootstrap \
                rotate-token --stdin --output-file /run/municode-bootstrap/setup-token
        token_rotated_this_run=true
    fi
fi
valid_setup_token "$setup_token" || {
    echo "The one-time first-owner token could not be recovered safely." >&2
    exit 1
}
bootstrap_token_decision() {
    status="$(printf '%s\n' \
        "{\"installationId\":\"$installation_id\",\"operationId\":\"first-owner\"}" |
        compose --profile maintenance run --rm --no-TTY api-bootstrap status --stdin)"
    printf '%s' "$status" | python3 -c '
import datetime
import json
import sys
value = json.load(sys.stdin)
if value.get("state") != "required" or not value.get("expiresAt"):
    print("invalid")
    raise SystemExit
expires = datetime.datetime.fromisoformat(value["expiresAt"].replace("Z", "+00:00"))
minimum = datetime.datetime.now(datetime.timezone.utc) + datetime.timedelta(minutes=5)
print("fresh" if expires > minimum else "rotate")
'
}
token_decision="$(bootstrap_token_decision)" || {
    echo "First-owner setup status is unavailable; preserving the existing token." >&2
    exit 1
}
case "$token_decision" in
    fresh) ;;
    rotate)
        rm -f "$setup_token"
        printf '%s\n' \
            "{\"installationId\":\"$installation_id\",\"operationId\":\"first-owner\"}" |
            compose --profile maintenance run --rm --no-TTY api-bootstrap \
                rotate-token --stdin --output-file /run/municode-bootstrap/setup-token
        token_rotated_this_run=true
        valid_setup_token "$setup_token" || {
            echo "The expired first-owner token could not be rotated safely." >&2
            exit 1
        }
        ;;
    *) echo "First-owner setup is not in a rotatable required state; preserve and reconcile it." >&2
       exit 1 ;;
esac
install -d -m 700 "$(dirname "$setup_token_output")"
if [ -e "$setup_token_output" ]; then
    if ! valid_setup_token "$setup_token_output"; then
        rm -f "$setup_token_output"
    elif ! cmp -s "$setup_token" "$setup_token_output"; then
        [ "$token_rotated_this_run" = true ] || {
            echo "The protected setup-token output conflicts with the current admission token." >&2
            exit 1
        }
    fi
fi
cp "$setup_token" "$setup_token_output.pending"
chmod 600 "$setup_token_output.pending"
mv "$setup_token_output.pending" "$setup_token_output"

settle_interval=${MUNICODE_SEED_HEALTH_SETTLE_INTERVAL:-5}
consecutive=0
attempt=0
while [ "$attempt" -lt 6 ] && [ "$consecutive" -lt 3 ]; do
    attempt=$((attempt + 1))
    all_running=true
    for service in postgres openbao openbao-agent kratos api worker workspace-gateway caddy; do
        container="$(compose ps -q "$service")"
        if [ -z "$container" ] ||
            [ "$(docker inspect -f '{{.State.Running}}' "$container")" != "true" ]; then
            all_running=false
            break
        fi
    done
    if [ "$all_running" = true ]; then
        consecutive=$((consecutive + 1))
    else
        consecutive=0
    fi
    [ "$consecutive" -eq 3 ] || sleep "$settle_interval"
done
[ "$consecutive" -eq 3 ] || {
    echo "Required API, worker, gateway and dashboard services did not remain running through the settling window." >&2
    exit 1
}

printf '%s\n' "Municode release $release_tag is installed and running."
