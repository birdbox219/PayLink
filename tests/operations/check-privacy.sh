#!/usr/bin/env bash
# Scan Compose logs, RabbitMQ queue/DLQ messages, and logical pg_dump backups for canary/secret leakage.
set -euo pipefail

env_file=${1:-.env}
project=${2:-}
[ -f "$env_file" ] || { echo "Missing env file: $env_file" >&2; exit 2; }

compose_args=()
[ -n "$project" ] && compose_args+=(-p "$project")
compose_args+=(--env-file "$env_file" -f compose.yaml)

tmp_env=$(mktemp)
trap 'rm -f "$tmp_env"' EXIT
cp "$env_file" "$tmp_env"

export FIXTURE_PASSWORD="${FIXTURE_PASSWORD:-Aa7!unused-privacy-check}"

echo "==> Scanning service logs"
docker compose "${compose_args[@]}" logs --no-color 2>&1 | python3 tests/operations/check-logs.py "$tmp_env"

echo "==> Scanning PostgreSQL logical backup stream (pg_dump)"
docker compose "${compose_args[@]}" exec -T postgres \
  pg_dump -U postgres -d paylink --inserts --no-owner --no-privileges 2>&1 \
  | python3 tests/operations/check-logs.py "$tmp_env"

echo "==> Scanning RabbitMQ queues and dead letters"
rmq_cid=$(docker compose "${compose_args[@]}" ps -q rabbitmq 2>/dev/null || true)
if [ -n "$rmq_cid" ]; then
  rmq_user=$(grep -E '^RABBITMQ_USER=' "$env_file" | cut -d= -f2- || echo "paylink")
  rmq_pass=$(grep -E '^RABBITMQ_PASSWORD=' "$env_file" | cut -d= -f2- || echo "paylink")
  [ -n "$rmq_user" ] || rmq_user="paylink"
  [ -n "$rmq_pass" ] || rmq_pass="paylink"
  docker exec -i "$rmq_cid" sh -c "
    rabbitmqctl list_queues name messages_ready messages_unacknowledged 2>/dev/null || true
  "
  python3 - "$tmp_env" "$rmq_cid" "$rmq_user" "$rmq_pass" <<'PY'
import json
import os
import re
import subprocess
import sys
from pathlib import Path

env_path = Path(sys.argv[1])
cid = sys.argv[2]
user = sys.argv[3]
password = sys.argv[4]

secrets = [line.partition('=')[2] for line in env_path.read_text().splitlines()
           if line.partition('=')[0].endswith(('PASSWORD', 'KEY', 'SECRET')) and len(line.partition('=')[2]) >= 12]
canaries = [os.environ['FIXTURE_PASSWORD'], 'client@example.org', 'agent@example.org', '01123456789',
            '01099999999', '01234567890', 'tok_visa_ok', 'tok_decline', 'SYNTHETIC-Approve']

out = subprocess.check_output(
    ["docker", "exec", cid, "rabbitmqadmin", "-u", user, "-p", password, "list", "queues", "name", "--format=raw_json"],
    text=True, stderr=subprocess.DEVNULL
)
queues = json.loads(out or "[]")
inspected = 0
for q in queues:
    name = q["name"]
    msgs_raw = subprocess.check_output(
        ["docker", "exec", cid, "rabbitmqadmin", "-u", user, "-p", password, "get", f"queue={name}", "count=50", "ackmode=ack_requeue_true", "--format=raw_json"],
        text=True, stderr=subprocess.DEVNULL
    )
    msgs = json.loads(msgs_raw or "[]")
    inspected += len(msgs)
    for m in msgs:
        payload = json.dumps(m)
        for val in secrets + canaries:
            if val and val in payload:
                raise SystemExit(f"Sensitive marker leaked in RabbitMQ queue {name}")
        if re.search(r'(?i)bearer\s+eyJ|paylink_(?:access|refresh)=[^;\s]+', payload):
            raise SystemExit(f"Session token leaked in RabbitMQ queue {name}")
print(f"RabbitMQ privacy scan passed ({len(queues)} queues, {inspected} queued messages peeked)")
PY
fi

echo "Privacy and backup redaction scan passed."
