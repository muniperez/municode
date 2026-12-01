#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$repo_root"

expected_sha="${1:?Pass the tested source SHA (use git rev-parse HEAD locally).}"
tested_sha="$(git rev-parse HEAD)"
if [[ "$tested_sha" != "$expected_sha" ]]; then
  printf 'Checked out source %s does not match expected SHA %s.\n' "$tested_sha" "$expected_sha" >&2
  exit 1
fi
if [[ -n "$(git status --porcelain)" ]]; then
  printf 'PostgreSQL gate requires a clean checkout at %s.\n' "$tested_sha" >&2
  exit 1
fi

git check-ignore .local/artifacts/probe
results_dir="$repo_root/.local/artifacts/postgres-tests"
cidfile="$repo_root/.local/artifacts/postgres-container-$$.cid"
rm -rf "$results_dir"
mkdir -p "$results_dir/api" "$results_dir/worker"
if [[ -e "$cidfile" ]]; then
  printf 'Refusing to overwrite container ID file %s.\n' "$cidfile" >&2
  exit 1
fi

cleanup() {
  local exit_status=$?
  trap - EXIT
  if [[ -s "$cidfile" ]]; then
    if docker rm -fv "$(cat "$cidfile")" >/dev/null; then
      rm -f "$cidfile" || exit_status=1
    else
      printf 'Failed to remove disposable PostgreSQL container; ID retained in %s.\n' "$cidfile" >&2
      exit_status=1
    fi
  elif [[ -e "$cidfile" ]]; then
    rm -f "$cidfile" || exit_status=1
  fi
  exit "$exit_status"
}
trap cleanup EXIT
trap 'exit 129' HUP
trap 'exit 130' INT
trap 'exit 143' TERM

docker run --detach \
  --cidfile "$cidfile" \
  --publish 127.0.0.1::5432 \
  --env POSTGRES_USER=postgres \
  --env POSTGRES_DB=municode_ci \
  --env POSTGRES_HOST_AUTH_METHOD=trust \
  --mount type=volume,destination=/var/lib/postgresql/data \
  --health-cmd 'pg_isready -U postgres -d municode_ci' \
  --health-interval 2s \
  --health-timeout 2s \
  --health-retries 30 \
  postgres:16 >/dev/null

container="$(cat "$cidfile")"
for attempt in $(seq 1 60); do
  status="$(docker inspect --format '{{.State.Health.Status}}' "$container" 2>/dev/null || true)"
  if [[ "$status" == healthy ]]; then
    break
  fi
  if [[ "$status" == unhealthy ]]; then
      docker logs "$container" 2>&1 | tee "$results_dir/postgres.log" >&2
    printf 'Disposable PostgreSQL did not become healthy.\n' >&2
    exit 1
  fi
  sleep 2
done
if [[ "$status" != healthy ]]; then
  docker logs "$container" 2>&1 | tee "$results_dir/postgres.log" >&2
  printf 'Timed out waiting for disposable PostgreSQL.\n' >&2
  exit 1
fi

port="$(docker port "$container" 5432/tcp | awk -F: 'END {print $NF}')"
if [[ ! "$port" =~ ^[0-9]+$ ]]; then
  printf 'Could not determine disposable PostgreSQL port.\n' >&2
  exit 1
fi
export MUNICODE_TEST_POSTGRES_PORT="$port"
export MUNICODE_TEST_POSTGRES="Host=127.0.0.1;Port=$port;Database=municode_ci;Username=postgres;Pooling=false"

printf 'Running PostgreSQL integration tests on source revision %s.\n' "$tested_sha"
dotnet test tests/Municode.Tests/Municode.Tests.csproj \
  -c Release --filter 'Category=Postgres' \
  --logger 'trx;LogFileName=api-postgres.trx' \
  --results-directory "$results_dir/api" 2>&1 | tee "$results_dir/api.log"
dotnet test tests/Municode.Worker.Tests/Municode.Worker.Tests.csproj \
  -c Release --filter 'Category=Postgres' \
  --logger 'trx;LogFileName=worker-postgres.trx' \
  --results-directory "$results_dir/worker" 2>&1 | tee "$results_dir/worker.log"

python3 -B scripts/delivery/verify-postgres-test-results.py "$results_dir"
if [[ -n "${GITHUB_STEP_SUMMARY:-}" ]]; then
  {
    printf '\nPostgreSQL integration suite passed against source revision `%s`.\n' "$tested_sha"
    cat "$results_dir/summary.md"
  } >> "$GITHUB_STEP_SUMMARY"
fi
