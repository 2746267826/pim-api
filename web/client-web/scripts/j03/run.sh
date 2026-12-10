#!/usr/bin/env bash
# Run on a disposable GitHub-hosted Linux runner, from the exact checkout under test.
set -euo pipefail
umask 077
test "${GITHUB_ACTIONS:-}" = true
test "${RUNNER_ENVIRONMENT:-}" = github-hosted
root=$(git rev-parse --show-toplevel)
cd "$root"
head=$(git rev-parse HEAD)
test "$GITHUB_SHA" = "$head"
kit=web/client-web/scripts/j03
tmp=$(mktemp -d "$RUNNER_TEMP/j03.XXXXXXXX")
api="j03-api-$GITHUB_RUN_ID-$GITHUB_RUN_ATTEMPT"
pg="j03-pg-$GITHUB_RUN_ID-$GITHUB_RUN_ATTEMPT"
cleanup() {
  docker rm -fv "$api" "$pg" >/dev/null 2>&1 || true
  rm -rf -- "$tmp"
}
trap cleanup EXIT

echo "J03 building embedded Web and API from $head"
git archive "$head" | docker build -q -f src/Pim.Api/Dockerfile \
  --build-arg "PIM_WEB_SHA=${head:0:7}" --build-arg "PIM_WEB_DISPLAY_VERSION=J03-${head:0:7}" \
  --build-arg "PIM_VERSION=1.0.0+j03.$head" --tag "$api" - > "$tmp/image"
test "$(docker image inspect --format '{{index .Config.Labels "org.pim.web-sha"}}' "$api")" = "${head:0:7}"

export POSTGRES_PASSWORD
POSTGRES_PASSWORD=$(openssl rand -hex 24)
docker run -d --name "$pg" -e POSTGRES_USER=j03 -e POSTGRES_DB=j03_test -e POSTGRES_PASSWORD \
  -p 127.0.0.1::5432 postgres:16 >/dev/null
for _ in {1..40}; do
  if docker exec "$pg" pg_isready -U j03 -d j03_test >/dev/null 2>&1; then break; fi
  sleep 1
done
port=$(docker port "$pg" 5432/tcp | cut -d: -f2)
openssl genrsa -out "$tmp/jwt.pem" 2048 2>/dev/null
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj '/CN=batch-api-j03.test' \
  -addext 'subjectAltName=DNS:batch-api-j03.test' -keyout "$tmp/provider.key" -out "$tmp/provider.crt" 2>/dev/null
export ConnectionStrings__DefaultConnection="Host=127.0.0.1;Port=$port;Database=j03_test;Username=j03;Password=$POSTGRES_PASSWORD"
docker run -d --name "$api" --network host --add-host batch-api-j03.test:127.0.0.1 \
  -v "$tmp/provider.crt:/j03-ca.pem:ro" -v "$tmp/jwt.pem:/j03-jwt.pem:ro" \
  -e SSL_CERT_FILE=/j03-ca.pem -e NO_PROXY=batch-api-j03.test,127.0.0.1,localhost \
  -e ConnectionStrings__DefaultConnection -e ASPNETCORE_ENVIRONMENT=Test \
  -e ASPNETCORE_URLS=http://127.0.0.1:15993 -e Jwt__PrivateKeyPath=/j03-jwt.pem \
  -e DataProtection__KeysPath=/j03/keys -e DisableHangfire=true \
  -e NativeNotes__Batch__AllowUnverifiedAudioBatch=true -e NativeNotes__StorageRoot=/j03/notes \
  -e ManagedStorage__Root=/j03/binary -e PIM_LOG_DIR=/j03/logs \
  -e PIM_BOOTSTRAP_LOG_PATH=/j03/private/bootstrap.jsonl --entrypoint dotnet "$api" Pim.Api.dll >/dev/null
unset POSTGRES_PASSWORD ConnectionStrings__DefaultConnection
for _ in {1..90}; do
  if curl -fsS http://127.0.0.1:15993/health >/dev/null 2>&1; then break; fi
  sleep 2
done
curl -fsS http://127.0.0.1:15993/health >/dev/null
export ACCEPTANCE_BASE=http://127.0.0.1:15993
python3 "$kit/readback.py" "$api" "$tmp"
