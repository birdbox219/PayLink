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

(cd "$scratch" && bash "$PWD/scripts/local-secrets.sh" .env)
cat >> "$scratch/.env" <<EOF
COMPOSE_PROFILES=topupnet
RABBITMQ_USER=paylink
TOPUPNET_CALLBACK_DELAY_MS=200
GRAFANA_ADMIN_USER=admin
GRAFANA_ADMIN_PASSWORD=$(openssl rand -hex 16)
EOF
grafana_pw=$(grep '^GRAFANA_ADMIN_PASSWORD=' "$scratch/.env" | cut -d= -f2-)

"${base[@]}" up -d --build

for _ in $(seq 1 45); do
  if curl -fsS --max-time 4 http://127.0.0.1:8080/health/ready | grep -Fx Healthy >/dev/null \
    && curl -fsS --max-time 4 http://127.0.0.1:9090/-/ready >/dev/null \
    && curl -fsS --max-time 4 http://127.0.0.1:9093/-/ready >/dev/null \
    && curl -fsS --max-time 4 http://127.0.0.1:3100/ready >/dev/null \
    && curl -fsS --max-time 4 http://127.0.0.1:3001/api/health >/dev/null; then
    break
  fi
  sleep 2
done

echo "==> Checking /metrics isolation and PayLink metrics"
curl -fsS http://127.0.0.1:8080/metrics | grep -q 'paylink_outbox_pending'
web_metrics_code=$(curl -s -o /dev/null -w '%{http_code}' http://127.0.0.1:3000/metrics)
[ "$web_metrics_code" = "404" ] || { echo "Expected 404 on :3000/metrics, got $web_metrics_code"; exit 1; }

echo "==> Verifying Prometheus target up & queryable"
for _ in $(seq 1 20); do
  if curl -fsS 'http://127.0.0.1:9090/api/v1/query?query=up{job="paylink-api"}' | grep -q '"value":\[[^]]*,"1"\]'; then
    break
  fi
  sleep 2
done
curl -fsS 'http://127.0.0.1:9090/api/v1/query?query=paylink_outbox_pending' | grep -q '"status":"success"'

echo "==> Verifying Alertmanager alert ingestion & acknowledgement silence"
python3 - <<'PY'
import datetime, json, urllib.request
now = datetime.datetime.now(datetime.timezone.utc)
end = now + datetime.timedelta(minutes=10)
alert = [{
    "labels": {"alertname": "PayLinkTestAlarm", "severity": "warning"},
    "annotations": {"summary": "Synthetic alertmanager verification"},
    "startsAt": now.isoformat(),
    "endsAt": end.isoformat(),
}]
req = urllib.request.Request("http://127.0.0.1:9093/api/v2/alerts", json.dumps(alert).encode(), {"Content-Type": "application/json"})
with urllib.request.urlopen(req, timeout=10) as r:
    assert r.status == 200
silence = {
    "matchers": [{"name": "alertname", "value": "PayLinkTestAlarm", "isRegex": False}],
    "startsAt": now.isoformat(),
    "endsAt": end.isoformat(),
    "createdBy": "obs-verify",
    "comment": "Acknowledged synthetic alert",
}
sreq = urllib.request.Request("http://127.0.0.1:9093/api/v2/silences", json.dumps(silence).encode(), {"Content-Type": "application/json"})
with urllib.request.urlopen(sreq, timeout=10) as r:
    assert r.status == 200 and json.load(r).get("silenceID")
PY

echo "==> Verifying Loki log ingestion"
loki_ok=0
for _ in $(seq 1 20); do
  if curl -fsS 'http://127.0.0.1:3100/loki/api/v1/label/service/values' | grep -q 'paylink-api'; then
    loki_ok=1
    break
  fi
  sleep 2
done
[ "$loki_ok" = "1" ] || { echo "Loki did not ingest paylink-api label in time"; exit 1; }

echo "==> Verifying Grafana provisioned dashboard"
curl -fsS -u "admin:${grafana_pw}" http://127.0.0.1:3001/api/dashboards/uid/paylink-ops | grep -q 'PayLink Operations'

echo "Observability stack verification passed."
