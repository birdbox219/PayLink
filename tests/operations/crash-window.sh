#!/usr/bin/env bash
# Rehearse an abrupt API crash (SIGKILL) right after provider acceptance/commit before PayLink local completion.
set -euo pipefail
umask 077

dir=$(mktemp -d)
db="pl-crash-$(openssl rand -hex 6)"
api=src/PayLink.Api/bin/Release/net10.0/PayLink.Api.dll
mock=mocks/PayLink.MockBillerHost/bin/Release/net10.0/PayLink.MockBillerHost.dll

read -r api_port topup_port db_port < <(python3 -c '
import socket
ports = []
for _ in range(3):
    s = socket.socket()
    s.bind(("127.0.0.1", 0))
    ports.append(s.getsockname()[1])
    s.close()
print(*ports)
')

export API_PORT=$api_port
export POSTGRES_PASSWORD=$(openssl rand -hex 32)
export PAYLINK_API_PASSWORD=$(openssl rand -hex 32)
export Database__Host=127.0.0.1 Database__Port=$db_port Database__Password="$PAYLINK_API_PASSWORD"
export Authentication__Issuer=crash-rehearsal Authentication__Audience=crash-rehearsal Authentication__SigningKey=$(openssl rand -hex 32)
export Logging__LogLevel__Default=Warning
export RabbitMq__Enabled=false Outbox__EnablePublisherWorker=false Notifications__EnableBackgroundWorker=false
export Observability__EnableBackgroundMetrics=false
export Billers__TopUpNet__BaseUrl="http://127.0.0.1:${topup_port}/"
export Billers__TopUpNet__SigningSecret=$(openssl rand -hex 32)

pid=""
topup_pid=""
cleanup() {
  [ -n "$pid" ] && kill -9 "$pid" 2>/dev/null || true
  [ -n "$topup_pid" ] && kill -9 "$topup_pid" 2>/dev/null || true
  docker rm -fv "$db" >/dev/null 2>&1 || true
  rm -rf -- "$dir"
}
trap cleanup EXIT

docker run -d --name "$db" -p "127.0.0.1:${db_port}:5432" \
  -e POSTGRES_DB=paylink -e POSTGRES_PASSWORD -e PAYLINK_API_PASSWORD postgres:17-alpine >/dev/null

sql=(docker exec -i "$db" psql -X -At -v ON_ERROR_STOP=1 -U postgres -d paylink)
ready() {
  for _ in $(seq 1 60); do
    if "$@" >/dev/null 2>&1; then return 0; fi
    sleep 1
  done
  echo "Readiness timeout" >&2
  return 1
}

ready docker exec "$db" pg_isready -h 127.0.0.1 -U postgres -d paylink
"${sql[@]}" < infra/postgres/01-api-role.sql >/dev/null
Database__Username=postgres Database__Password="$POSTGRES_PASSWORD" dotnet "$api" --migrate >/dev/null

BILLER_MODE=TopUpNet \
  TopUpNet__CallbackUrl="http://127.0.0.1:${api_port}/api/webhooks/topupnet" \
  TopUpNet__CallbackDelayMilliseconds=5000 \
  TopUpNet__DuplicateCallback=true \
  TopUpNet__SigningSecret="$Billers__TopUpNet__SigningSecret" \
  dotnet "$mock" --urls "http://127.0.0.1:${topup_port}" >"$dir/topup.log" 2>&1 &
topup_pid=$!

start_api() {
  Payments__EnableBackgroundWorker=true Payments__PollIntervalSeconds=1 \
    dotnet "$api" --urls "http://127.0.0.1:${api_port}" >>"$dir/api.log" 2>&1 &
  pid=$!
  ready curl -fsS "http://127.0.0.1:${api_port}/health/ready"
}

start_api

# Register user, fund 500 EGP, authorize TopUpNet 100 EGP (101.50 total), and wait until dispatched (SentToBiller).
ref=$(python3 - "$api_port" <<'PY'
import json, os, sys, time, urllib.request
base = f"http://127.0.0.1:{sys.argv[1]}/api/"
pw = "Crash!Pass123456"
def call(path, data=None, token="", key=None):
    h = {"Content-Type": "application/json"}
    if token: h["Authorization"] = "Bearer " + token
    if key: h["Idempotency-Key"] = key
    req = urllib.request.Request(base + path, json.dumps(data).encode() if data is not None else None, h)
    with urllib.request.urlopen(req, timeout=15) as r:
        return json.load(r)

call("auth/register", {"name": "Crash User", "email": "crash@example.org", "phone": "01055550001", "password": pw})
tok = call("auth/login", {"identifier": "crash@example.org", "password": pw})["accessToken"]
call("wallets/topup/card", {"amount": "500.00", "currency": "EGP", "cardToken": "tok_visa_ok"}, tok, "crash-topup-1")
q = call("bills/inquire", {"billerCode": "topupnet", "serviceCode": "mobile", "accountReference": "01012345678", "declaredPrincipal": "100.00"}, tok)
created = call("payments", {"quoteId": q["quoteId"], "authorizedTotal": q["total"], "currency": "EGP"}, tok, "crash-pay-1")
ref = created["reference"]
for _ in range(40):
    st = call(f"payments/{ref}", token=tok)["state"]
    if st == "SentToBiller":
        print(ref)
        break
    time.sleep(0.1)
else:
    raise SystemExit(f"Expected SentToBiller before crash, got {st}")
PY
)

echo "==> Simulating SIGKILL crash after provider accepted ($ref) and before local confirmation"
kill -9 "$pid"
wait "$pid" 2>/dev/null || true
pid=""

# Restart API cleanly; TopUpNet's delayed + duplicate callbacks will hit restarted API (or settle once).
start_api

python3 - "$api_port" "$ref" <<'PY'
import json, sys, time, urllib.request
base, ref = f"http://127.0.0.1:{sys.argv[1]}/api/", sys.argv[2]
def call(path, data=None, token=""):
    h = {"Content-Type": "application/json"}
    if token: h["Authorization"] = "Bearer " + token
    req = urllib.request.Request(base + path, json.dumps(data).encode() if data is not None else None, h)
    with urllib.request.urlopen(req, timeout=15) as r:
        return json.load(r)
tok = call("auth/login", {"identifier": "crash@example.org", "password": "Crash!Pass123456"})["accessToken"]
for _ in range(30):
    p = call(f"payments/{ref}", token=tok)
    if p["state"] == "Completed":
        w = call("wallets/me", token=tok)
        assert w["availableBalance"] == "398.50" and w["heldBalance"] == "0.00", w
        break
    time.sleep(0.5)
else:
    raise SystemExit(f"Payment {ref} did not recover to Completed after restart")
PY

captures=$("${sql[@]}" -c "SELECT count(*) FROM journals WHERE \"EventReference\"='CAP-$ref';")
[ "$captures" = "1" ] || { echo "Expected 1 capture journal, got $captures"; exit 1; }
"${sql[@]}" < tests/operations/check.sql
echo "Crash-after-provider-commit rehearsal passed cleanly ($ref)."
