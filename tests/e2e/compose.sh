#!/usr/bin/env bash
# Run on the fresh CI Compose project only. Reusing an existing DB fails provisioning.
set -euo pipefail
export FIXTURE_PASSWORD="${FIXTURE_PASSWORD:-Aa7!$(openssl rand -hex 24)}"
n=0
for role in Admin Auditor Support; do
  n=$((n+1))
  printf '%s\n' "$FIXTURE_PASSWORD" | docker compose exec -T \
    -e STAFF_NAME="Test $role" -e STAFF_ROLE="$role" -e STAFF_PHONE="0101234567$n" \
    -e STAFF_EMAIL="$role@example.org" paylink-api dotnet PayLink.Api.dll --provision-staff
done
python3 tests/e2e/journeys.py
