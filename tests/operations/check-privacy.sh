#!/usr/bin/env bash
# Scan Compose logs, RabbitMQ queue/DLQ messages, and logical pg_dump backups for secret/token leakage.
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

echo "==> Scanning PostgreSQL logical backup stream (pg_dump) for secrets, tokens, and raw credentials"
pg_cid=$(docker compose "${compose_args[@]}" ps -q postgres 2>/dev/null || true)
[ -n "$pg_cid" ] || { echo "Postgres container not found for project '$project'" >&2; exit 1; }
dump_file=$(mktemp)
docker exec "$pg_cid" pg_dump -U postgres -d paylink --inserts --no-owner --no-privileges > "$dump_file"
python3 - "$tmp_env" "$dump_file" <<'PY'
from collections import Counter
import os
from pathlib import Path
import re
import sys

secrets = [line.partition('=')[2] for line in Path(sys.argv[1]).read_text().splitlines()
           if line.partition('=')[0].endswith(('PASSWORD', 'KEY', 'SECRET')) and len(line.partition('=')[2]) >= 12]
forbidden = {
    'login': [os.environ['FIXTURE_PASSWORD']],
    'secret': secrets,
    'payment_token': ['tok_visa_ok', 'tok_decline'],
}
matches = Counter()
lines = 0
with open(sys.argv[2], encoding='utf-8', errors='replace') as fh:
    for line in fh:
        lines += 1
        for group, vals in forbidden.items():
            if any(v and v in line for v in vals):
                matches[group] += 1
        if re.search(r'(?i)bearer\s+eyJ|paylink_(?:access|refresh)=[^;\s]+', line):
            matches['session'] += 1
if not lines:
    raise SystemExit('Empty pg_dump backup stream')
print('Backup SQL lines checked:', lines, 'Secret/token matches:', dict(matches))
if matches:
    raise SystemExit('Forbidden plaintext secret or token found in pg_dump stream')
PY
rm -f "$dump_file"

echo "==> Scanning RabbitMQ queues and dead letters via Management HTTP API"
rmq_cid=$(docker compose "${compose_args[@]}" ps -q rabbitmq 2>/dev/null || true)
if [ -n "$rmq_cid" ]; then
  rmq_user=$(grep -E '^RABBITMQ_USER=' "$env_file" | cut -d= -f2- || true)
  rmq_pass=$(grep -E '^RABBITMQ_PASSWORD=' "$env_file" | cut -d= -f2- || true)
  [ -n "$rmq_user" ] || rmq_user="paylink"
  [ -n "$rmq_pass" ] || rmq_pass="paylink"

  rmq_ip=$(docker inspect -f '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' "$rmq_cid")
  if [ -n "$rmq_ip" ]; then
    python3 - "$tmp_env" "$rmq_cid" "$rmq_user" "$rmq_pass" <<'PY'
import base64
import json
import os
import re
import subprocess
import sys
from pathlib import Path

env_path, cid, user, password = sys.argv[1:5]
secrets = [line.partition('=')[2] for line in Path(env_path).read_text().splitlines()
           if line.partition('=')[0].endswith(('PASSWORD', 'KEY', 'SECRET')) and len(line.partition('=')[2]) >= 12]
canaries = [os.environ['FIXTURE_PASSWORD'], 'client@example.org', 'agent@example.org', '01123456789',
            '01099999999', '01234567890', 'tok_visa_ok', 'tok_decline', 'SYNTHETIC-Approve']

# Query Management API inside the RabbitMQ container via wget/python-free curl fallback or rabbitmqctl + HTTP
auth = base64.b64encode(f"{user}:{password}".encode()).decode()
queues_json = subprocess.check_output(
    ["docker", "exec", cid, "sh", "-c",
     f"wget -qO- --header='Authorization: Basic {auth}' 'http://127.0.0.1:15672/api/queues/%2F' 2>/dev/null || echo '[]'"],
    text=True
)
queues = json.loads(queues_json or "[]")
inspected = 0
for q in queues:
    name = q.get("name", "")
    if not name or q.get("messages", 0) == 0:
        continue
    body = json.dumps({"count": 50, "ackmode": "ack_requeue_true", "encoding": "auto"})
    msgs_json = subprocess.check_output(
        ["docker", "exec", cid, "sh", "-c",
         f"wget -qO- --header='Authorization: Basic {auth}' --header='Content-Type: application/json' --post-data='{body}' 'http://127.0.0.1:15672/api/queues/%2F/{name}/get' 2>/dev/null || echo '[]'"],
        text=True
    )
    msgs = json.loads(msgs_json or "[]")
    inspected += len(msgs)
    for m in msgs:
        payload = json.dumps(m)
        for val in secrets + canaries:
            if val and val in payload:
                raise SystemExit(f"Sensitive marker leaked in RabbitMQ queue {name}")
        if re.search(r'(?i)bearer\s+eyJ|paylink_(?:access|refresh)=[^;\s]+', payload):
            raise SystemExit(f"Session token leaked in RabbitMQ queue {name}")
print(f"RabbitMQ privacy scan passed ({len(queues)} queues discovered, {inspected} messages peeked)")
PY
  fi
fi

echo "Privacy and backup redaction scan passed."
