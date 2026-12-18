#!/usr/bin/env bash
# Verify Prometheus scraping, Alertmanager routing/silencing, Loki log ingestion, and Grafana dashboards.
set -euo pipefail
umask 077

scratch=$(mktemp -d)
project="paylink-obs-$(openssl rand -hex 6)"
base=(docker compose -p "$project" --env-file "$scratch/.env" --profile topupnet -f compose.yaml -f compose.observability.yaml)

cleanup() {
  "${base[@]}" down -v >/dev/null 2>&1 || true
  rm -rf -- "$scratch"
}
trap cleanup EXIT

read -r api_port web_port prom_port am_port loki_port graf_port < <(python3 -c '
import socket
ports = []
for _ in range(6):
    s = socket.socket()
    s.bind(("127.0.0.1", 0))
    ports.append(s.getsockname()[1])
    s.close()
print(*ports)
')

here=$PWD
(cd "$scratch" && bash "$here/scripts/local-secrets.sh" .env)
cat >> "$scratch/.env" <<EOF
COMPOSE_PROFILES=topupnet
RABBITMQ_USER=paylink
TOPUPNET_CALLBACK_DELAY_MS=200
GRAFANA_ADMIN_USER=admin
GRAFANA_ADMIN_PASSWORD=$(openssl rand -hex 16)
EOF
grafana_pw=$(grep '^GRAFANA_ADMIN_PASSWORD=' "$scratch/.env" | cut -d= -f2-)

cat > "$scratch/ports.yaml" <<EOF
services:
  postgres:
    ports: !reset []
  rabbitmq:
    ports: !reset []
  electroco-mock:
    ports: !reset []
  aquaco-mock:
    ports: !reset []
  topupnet-mock:
    ports: !reset []
  paylink-api:
    ports: !override
      - "127.0.0.1:${api_port}:8080"
  paylink-web:
    ports: !override
      - "127.0.0.1:${web_port}:8080"
  prometheus:
    ports: !override
      - "127.0.0.1:${prom_port}:9090"
  alertmanager:
    ports: !override
      - "127.0.0.1:${am_port}:9093"
  loki:
    ports: !override
      - "127.0.0.1:${loki_port}:3100"
  grafana:
    ports: !override
      - "127.0.0.1:${graf_port}:3000"
EOF

stack=("${base[@]}" -f "$scratch/ports.yaml")
"${stack[@]}" up -d --build

for _ in $(seq 1 45); do
  if curl -fsS --max-time 4 "http://127.0.0.1:${api_port}/health/ready" | grep -Fx Healthy >/dev/null \
    && curl -fsS --max-time 4 "http://127.0.0.1:${prom_port}/-/ready" >/dev/null \
    && curl -fsS --max-time 4 "http://127.0.0.1:${am_port}/-/ready" >/dev/null \
    && curl -fsS --max-time 4 "http://127.0.0.1:${loki_port}/ready" >/dev/null \
    && curl -fsS --max-time 4 "http://127.0.0.1:${graf_port}/api/health" >/dev/null; then
    break
  fi
  sleep 2
done

echo "==> Checking /metrics isolation and PayLink metrics"
curl -fsS "http://127.0.0.1:${api_port}/metrics" | grep -q 'paylink_outbox_pending'
web_metrics_code=$(curl -s -o /dev/null -w '%{http_code}' "http://127.0.0.1:${web_port}/metrics")
[ "$web_metrics_code" = "404" ] || { echo "Expected 404 on web /metrics, got $web_metrics_code"; exit 1; }

echo "==> Verifying security headers via check against web edge"
python3 tests/operations/security-scan.py --base "http://127.0.0.1:${web_port}" --check-auth

echo "==> Verifying Prometheus target up & queryable"
for _ in $(seq 1 20); do
  if curl -fsS "http://127.0.0.1:${prom_port}/api/v1/query?query=up%7Bjob%3D%22paylink-api%22%7D" | grep -q '"value":\[[^]]*,"1"\]'; then
    break
  fi
  sleep 2
done
curl -fsS "http://127.0.0.1:${prom_port}/api/v1/query?query=paylink_outbox_pending" | grep -q '"status":"success"'

echo "==> Verifying Alertmanager alert ingestion & acknowledgement silence"
python3 - "$am_port" <<'PY'
import datetime, json, sys, urllib.request
am_port = sys.argv[1]
now = datetime.datetime.now(datetime.timezone.utc)
end = now + datetime.timedelta(minutes=10)
alert = [{
    "labels": {"alertname": "PayLinkTestAlarm", "severity": "warning"},
    "annotations": {"summary": "Synthetic alertmanager verification"},
    "startsAt": now.isoformat(),
    "endsAt": end.isoformat(),
}]
req = urllib.request.Request(f"http://127.0.0.1:{am_port}/api/v2/alerts", json.dumps(alert).encode(), {"Content-Type": "application/json"})
with urllib.request.urlopen(req, timeout=10) as r:
    assert r.status == 200
silence = {
    "matchers": [{"name": "alertname", "value": "PayLinkTestAlarm", "isRegex": False}],
    "startsAt": now.isoformat(),
    "endsAt": end.isoformat(),
    "createdBy": "obs-verify",
    "comment": "Acknowledged synthetic alert",
}
sreq = urllib.request.Request(f"http://127.0.0.1:{am_port}/api/v2/silences", json.dumps(silence).encode(), {"Content-Type": "application/json"})
with urllib.request.urlopen(sreq, timeout=10) as r:
    assert r.status == 200 and json.load(r).get("silenceID")
PY

echo "==> Verifying Loki log ingestion"
loki_ok=0
for _ in $(seq 1 20); do
  if curl -fsS "http://127.0.0.1:${loki_port}/loki/api/v1/label/service/values" | grep -q 'paylink-api'; then
    loki_ok=1
    break
  fi
  sleep 2
done
[ "$loki_ok" = "1" ] || { echo "Loki did not ingest paylink-api label in time"; exit 1; }

echo "==> Verifying Grafana provisioned dashboard"
curl -fsS -u "admin:${grafana_pw}" "http://127.0.0.1:${graf_port}/api/dashboards/uid/paylink-ops" | grep -q 'PayLink Operations'

echo "==> Verifying extended log + pg_dump + RabbitMQ privacy scan"
bash tests/operations/check-privacy.sh "$scratch/.env" "$project"

echo "Observability, security-scan, and privacy verification passed."
