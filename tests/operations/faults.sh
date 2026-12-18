#!/usr/bin/env bash
# Local synthetic stack created by this process only. No shared Compose project.
set -euo pipefail
umask 077
dir=$(mktemp -d)
db="pl-fault-$(openssl rand -hex 6)"
broker="$db-broker"
api=src/PayLink.Api/bin/Release/net10.0/PayLink.Api.dll
mock=mocks/PayLink.MockBillerHost/bin/Release/net10.0/PayLink.MockBillerHost.dll
export API_PORT=18190
for port in 18190 18191 18193 55615 55616; do
  if (echo >"/dev/tcp/127.0.0.1/$port") 2>/dev/null; then echo "Port $port busy"; exit 2; fi
done
export POSTGRES_PASSWORD=$(openssl rand -hex 32) PAYLINK_API_PASSWORD=$(openssl rand -hex 32)
export Database__Host=127.0.0.1 Database__Port=55615 Database__Password="$PAYLINK_API_PASSWORD"
export Authentication__Issuer=local Authentication__Audience=local Authentication__SigningKey=$(openssl rand -hex 32)
export Logging__LogLevel__Default=Warning
export RabbitMq__Enabled=true RabbitMq__Host=127.0.0.1 RabbitMq__Port=55616
export RabbitMq__Username=paylink RabbitMq__Password=$(openssl rand -hex 32)
export Billers__ElectroCo__BaseUrl=http://127.0.0.1:18191/ Billers__TopUpNet__BaseUrl=http://127.0.0.1:18193/
export Billers__TopUpNet__SigningSecret=$(openssl rand -hex 32)
export Notifications__MockSms__FailAll=true Notifications__MockSms__FailureReason=sms_503
cleanup() {
  jobs -pr | xargs -r kill 2>/dev/null || true
  docker rm -fv "$broker" "$db" >/dev/null 2>&1 || true
  rm -f "$dir"/{api,topup,electro}.log
  rmdir "$dir"
}
trap cleanup EXIT
docker run -d --name "$db" -p 127.0.0.1:55615:5432 -e POSTGRES_DB=paylink -e POSTGRES_PASSWORD -e PAYLINK_API_PASSWORD postgres:17-alpine >/dev/null
docker run -d --name "$broker" -p 127.0.0.1:55616:5672 -e RABBITMQ_DEFAULT_USER=paylink \
  -e RABBITMQ_DEFAULT_PASS="$RabbitMq__Password" rabbitmq:4-management-alpine >/dev/null
sql=(docker exec -i "$db" psql -X -At -v ON_ERROR_STOP=1 -U postgres -d paylink)
ready() {
  for _ in {1..60}; do
    if "$@" >/dev/null 2>&1; then return; fi
    sleep 1
  done
  echo 'Readiness timeout' >&2
  return 1
}
ready docker exec "$db" pg_isready -h 127.0.0.1 -U postgres -d paylink
"${sql[@]}" <infra/postgres/01-api-role.sql
Database__Username=postgres Database__Password="$POSTGRES_PASSWORD" dotnet "$api" --migrate
BILLER_MODE=ElectroCo ElectroCo__PaymentDelayMilliseconds=12000 dotnet "$mock" --urls http://127.0.0.1:18191 >"$dir/electro.log" 2>&1 &
BILLER_MODE=TopUpNet TopUpNet__CallbackUrl=http://127.0.0.1:18190/api/webhooks/topupnet \
  TopUpNet__CallbackDelayMilliseconds=10 TopUpNet__DuplicateCallback=true TopUpNet__SigningSecret="$Billers__TopUpNet__SigningSecret" \
  dotnet "$mock" --urls http://127.0.0.1:18193 >"$dir/topup.log" 2>&1 &
start_api() {
  Payments__EnableBackgroundWorker=$1 dotnet "$api" --urls http://127.0.0.1:18190 >>"$dir/api.log" 2>&1 &
  pid=$!
  ready curl -fsS http://127.0.0.1:18190/health/ready
}
start_api false
python3 -B tests/load/faults.py
[[ $("${sql[@]}" -c "SELECT count(*) FROM payments WHERE \"State\"='FundsHeld'") == 101 ]]
kill "$pid"
wait "$pid" || true
docker restart "$db" >/dev/null
ready docker exec "$db" pg_isready -h 127.0.0.1 -U postgres -d paylink
started=$SECONDS
start_api true
until [[ $("${sql[@]}" -c "SELECT count(*) FROM payments WHERE \"State\"='Completed' AND \"BillerCode\"='topupnet'") == 100 ]]; do
  (( SECONDS-started < 60 )) || exit 1
  sleep 1
done
echo "100 healthy peer completions after $((SECONDS-started)) seconds"
docker restart "$broker" >/dev/null
ready docker exec "$broker" rabbitmq-diagnostics -q ping
started=$SECONDS
until [[ $("${sql[@]}" -c "SELECT count(distinct \"PaymentId\") FROM notification_deliveries WHERE \"Channel\"='Push' AND \"Status\"='Delivered'") -ge 100 ]]; do
  (( SECONDS-started < 60 )) || exit 1
  sleep 1
done
"${sql[@]}" -c 'SELECT "Channel","Status","AttemptCount",count(*) FROM notification_deliveries GROUP BY 1,2,3'
[[ $("${sql[@]}" -c "SELECT count(distinct \"PaymentId\") FROM notification_deliveries WHERE \"Channel\"='Sms' AND \"Status\" IN ('Retrying','Undelivered')") -ge 100 ]]
"${sql[@]}" <tests/operations/check.sql
