#!/usr/bin/env bash
# Only a local synthetic PostgreSQL 17 container. No ports, API or dispatch on the restored copy.
set -euo pipefail
source_db=${1:?Pass the synthetic source container name}
[[ "$(docker inspect -f '{{.Config.Image}}' "$source_db")" == postgres:17-alpine ]] || exit 2
name="paylink-restore-$(openssl rand -hex 6)"
export POSTGRES_PASSWORD="$(openssl rand -hex 32)" PAYLINK_API_PASSWORD="$(openssl rand -hex 32)"
docker run --rm -d --network none --name "$name" -e POSTGRES_DB=paylink \
  -e POSTGRES_PASSWORD -e PAYLINK_API_PASSWORD postgres:17-alpine >/dev/null
trap 'docker stop "$name" >/dev/null' EXIT
for i in {1..60}; do
  if docker exec "$name" pg_isready -h 127.0.0.1 -U postgres -d paylink >/dev/null; then break; fi
  sleep 1
done
sql=(docker exec -i "$name" psql -X -v ON_ERROR_STOP=1 -U postgres -d paylink)
"${sql[@]}" <infra/postgres/01-api-role.sql
docker exec "$source_db" pg_dump -Fc -U postgres -d paylink |
  docker exec -i "$name" pg_restore --exit-on-error --single-transaction -U postgres -d paylink
"${sql[@]}" <tests/operations/check.sql
echo "Restore and financial checks took $SECONDS seconds"
(( SECONDS < 1800 ))
