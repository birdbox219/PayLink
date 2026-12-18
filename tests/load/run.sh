#!/usr/bin/env bash
# Use a fresh synthetic database for each profile. Never persist the generated credentials.
set -euo pipefail
export PROFILE=${1:-sustained}
case "$PROFILE" in
  smoke) count=4 ;;
  sustained) count=6000 ;;
  mixed) count=2000 ;;
  spike) count=1900 ;;
  stress) count=5340 ;;
  soak) count=1800 ;;
  *) echo "Unknown profile" >&2; exit 2 ;;
esac
umask 077
dir=$(mktemp -d)
trap 'rm -f "$dir/intents.json"; rmdir "$dir"' EXIT
export INTENTS="$dir/intents.json"
db=${DB_CONTAINER:-$(docker compose ps -q postgres)}
sql=(docker exec -i "$db" psql -X -v ON_ERROR_STOP=1 -At -U postgres -d paylink)
[[ "$("${sql[@]}" -c 'SELECT count(*) FROM payments')" == 0 ]] || { echo 'Expected a fresh database'; exit 1; }
python3 tests/load/prepare.py "$count" "$INTENTS"
for attempt in {1..30}; do
  if [[ $("${sql[@]}" -c "SELECT count(*) FROM payments WHERE \"State\"='Completed'") == 4 ]]; then break; fi
  if (( attempt == 30 )); then echo 'Warm-up did not settle'; exit 1; fi
  sleep 1
done
result=0
if command -v k6 >/dev/null 2>&1; then
  k6 run --no-usage-report --summary-export="${PROFILE}-summary.json" tests/load/payments.js || result=$?
else
  k6_work=$(mktemp -d)
  cp "$INTENTS" "$k6_work/intents.json"
  docker run --rm --network host --user "$(id -u):$(id -g)" \
    -e PROFILE="$PROFILE" -e API_PORT="${API_PORT:-8080}" -e INTENTS=/work/intents.json \
    -v "$k6_work:/work" -v "$PWD/tests/load:/load:ro" \
    grafana/k6:1.0.0 run --no-usage-report --summary-export="/work/${PROFILE}-summary.json" /load/payments.js || result=$?
  [ -f "$k6_work/${PROFILE}-summary.json" ] && cp "$k6_work/${PROFILE}-summary.json" "${PROFILE}-summary.json"
  rm -rf -- "$k6_work"
fi
deadline=$((SECONDS + 60))
while :; do
  counts=$("${sql[@]}" -c "SELECT count(*),count(distinct \"Reference\") FILTER (WHERE \"State\"='Completed') FROM payments")
  IFS='|' read -r accepted completed <<< "$counts"
  accepted=$((accepted-4))
  completed=$((completed-4))
  echo "$(date -u +%FT%TZ) payments=$accepted unique_completed=$completed"
  if (( completed == accepted || SECONDS >= deadline )); then break; fi
  sleep 1
done
"${sql[@]}" <tests/operations/check.sql
[[ "$("${sql[@]}" -c "SELECT deadlocks FROM pg_stat_database WHERE datname='paylink'")" == 0 ]]
(( accepted > 0 && completed == accepted ))
case "$PROFILE" in
  spike|stress) ;;
  *) (( completed == count )) ;;
esac
exit "$result"
