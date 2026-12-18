# Backend operations

Apply migration `20261218000400_BackendCompletion` before running the updated API. Compose runs the migrator on startup. Check for a manually configured `netco` biller before upgrading an existing database. The migration reserves that code and fails on a collision to avoid replacing operator data.

## Provision staff

Set the authentication issuer, audience and an independent signing key of at least 32 bytes in the deployment environment. Use an authorized deployment shell and synthetic identities on the local stack. Each invocation creates one account and audit entry. A duplicate email or phone fails without changing the existing role. Use `Admin`, `Support` or `Auditor`. The password must be 12–128 characters.

```bash
export STAFF_ROLE=Admin STAFF_NAME='Local operator'
export STAFF_EMAIL=operator@example.org STAFF_PHONE=01012345678
read -rs -p 'New staff password ' password
printf '%s\n' "$password" | docker compose run --rm -T --no-deps \
  -e STAFF_ROLE -e STAFF_NAME -e STAFF_EMAIL -e STAFF_PHONE paylink-api --provision-staff
unset password
```

Run after the stack has migrated. Sign in through `POST /api/auth/login` using email and password. The command reads the password from stdin. Restrict access to the deployment shell and retain operator access logs for attribution.

## Client API

- `GET /api/payments?pageSize=50` returns an array, newest first. Pass the response header `X-Next-Cursor` back as the next request's `cursor`. Stop when the header is absent. Page size ranges from 1 to 100. A customer or agent can only traverse their own wallet history. Payment detail and list entries expose a safe `failureReason`.
- A velocity rejection returns HTTP 429 with `Retry-After` in seconds. Replaying the same idempotency key returns the original rejection. Use a new intent after the delay.
- `GET` and `PUT /api/accounts/me/notification-preferences` read and write the caller's preference. Send `{"emailOptIn":true}`. SMS stays mandatory. This stores consent only. The configured mock delivery channels remain SMS and push.

## NetCo file exchange

Set a separate random `NETCO_SETTLEMENT_SIGNING_KEY` of at least 32 bytes for the API and local mock. Keep it outside source control and the frontend. The local simulator requires Python 3.9+ with Cairo time zone data. Configure the same `NETCO_CUTOFF` in both environments, default 18:00 Cairo time.

1. Inquire using biller `netco`, service `internet`, an alphanumeric account and declared EGP principal. Show the unverified flag. Authorizing holds the total without a live biller call.
2. The worker checks every 30 seconds. Authorizations strictly before cutoff enter that day's batch. At cutoff or later, they enter the next batch. A late commit whose batch has already sealed rolls to the next open cutoff. An empty day has no file.
3. As Admin download `GET /api/admin/batches/netco/YYYY-MM-DD`. Preserve the UTF-8 CSV as `batch.csv` in a private working directory. Repeat downloads return the same bytes. Headers give the actual cutoff and results deadline. Treat the file as sensitive.
4. Use the mock only on synthetic data. From the repository root with the signing key exported, generate a signed mock response for the entire batch. Choose either `paid` or `refused` for a given batch. Reuse the same result on retries.

```bash
umask 077
python3 mocks/netco.py /private/path/batch.csv --outcome paid \
  > /private/path/result.json 2> /private/path/signature.header
```

5. Submit the JSON body and the generated `X-PayLink-Settlement-Signature` header to `POST /api/admin/reconciliation/netco` with Admin authentication. The signed business date identifies the batch. The signed coverage end must equal its cutoff. Each row must belong to that batch. A changed digest under the same file ID conflicts. Missing results become Unknown at 10:00 Cairo the following day. They remain held until definitive evidence arrives.

## Finance and monitoring

- Admin `GET /api/admin/reports/daily?businessDate=YYYY-MM-DD` groups activity by biller for the Cairo civil day. Refunds include principal and fee. Net fee income is gross fees less commissions and reversed fees plus reversed commissions. A release counts once. Pre-hold rejections are separate. Pending totals include holds still outstanding at day end.
- Admin `GET /api/admin/operations` returns delivery, broker, outbox, dead-letter and overdue batch counts. A broker failure yields unavailable status and null queue counts. The API liveness probe remains independent. The worker emits structured warnings when degraded. Route these warnings to the deployment's alert receiver.
- Investigate unresolved payments by reference through the support timeline. Check broker connectivity, dead-letter queues and settlement evidence before replay. Never release holds merely because processing is late.
- For centralized metrics, dashboards, alert routing, and log aggregation on a local or staging stack, add `-f compose.observability.yaml` (`Prometheus` on `127.0.0.1:9090`, `Alertmanager` on `127.0.0.1:9093`, `Loki` on `127.0.0.1:3100`, `Grafana` on `127.0.0.1:3001`) and set `GRAFANA_ADMIN_PASSWORD` privately. The internal Prometheus `/metrics` endpoint is blocked (`404`) on `paylink-web`.
- Rehearse populated database upgrades (`tests/operations/upgrade.sh`), key/webhook secret rotation (`tests/operations/rotate-secrets.sh`), passive HTTP/cookie security scans (`tests/operations/security-scan.py`), and log/RabbitMQ/backup privacy scans (`tests/operations/check-privacy.sh`) on disposable Compose projects before release promotion.
