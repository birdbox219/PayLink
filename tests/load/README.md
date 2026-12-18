# Local payment workload

Use k6 1.7.1, Python 3 and a fresh synthetic stack dedicated to measurement. Stop builds and browser tests before measuring. Keep default pricing, funding and velocity checks. Record CPU quota, RAM, image versions, release SHA, broker health and UTC start. Never reuse fixture files, tokens or the database. The runner uses loopback and does not accept a remote URL.

```bash
bash scripts/local-secrets.sh
TOPUPNET_CALLBACK_DELAY_MS=10 docker compose --profile topupnet up --build -d
curl -fsS http://127.0.0.1:8080/health/ready
bash tests/load/run.sh sustained
```

Set API_PORT and DB_CONTAINER only to address a separate local test stack. Use an independent project per profile. Start with smoke for fixture validation. Warm the measured service through the registration, login, top-up and inquiry traffic. Capture the generated summary and terminal output. Keep secrets out of evidence. Compare the end of input with the first sample where unique completions equal accepted requests. Run the Cairo ledger integrity check, inspect notification backlog and compare provider attempts before teardown.

| Profile | Scheduled work | Pass criteria |
|---|---|---|
| smoke | Four single-use payments | All four completed |
| sustained | 100 authorizations/s for 60 s | 6,000 accepted, 6,000 distinct completions within 60 s of end of input |
| mixed | 100 payments per three seconds, each followed by wallet and status reads | 2,000 completions, 6,000 requests, p95 under 500 ms for each endpoint |
| stress | Ten-second ramps from 5/s through 25, 50, 75, 100, 125 and 150/s, back to 5/s | Identify first failed threshold and verify drain |
| spike | Baseline 5/s, one-second rise to 150/s, hold 10 s, one-second fall, 30 s recovery | No dropped iterations or duplicate captures, recover within 60 s |
| soak | 1/s for 30 minutes with fresh login and quote before each authorization | 1,800 completions and stable resources |

Funding uses 500.00 EGP per wallet with at most four 68.01 EGP payments each. The principal is 67.00 and fee 1.01. Each sale uses a distinct mobile destination, quote and key. Credentials exist in the runner's private temporary directory until cleanup. The current runner uses a fresh database so counts do not include other clients.

Treat any HTTP failure, duplicate capture, ledger variance or deadlock as a failure. Abort stress on a financial invariant violation or sustained resource exhaustion. Sample CPU, memory, open connections, queue depth and late deliveries every ten seconds. Compare the first and last five minutes of soak, investigate increasing memory or remaining work, and attach sanitized evidence to the issue. An authorization response alone cannot establish settlement throughput.

Before the timed workload, four additional warm-up payments on separate wallets must settle. The runner excludes these from reported profile counts and includes them in the database integrity checks. The ramp profiles measure actual scheduled arrivals, with spare fixtures for scheduling boundaries. For the local soak, sample every ten seconds. Use a 1 GiB API RSS ceiling, 30 database sessions including observers and fixtures, and a 60-second backlog drain budget. Investigate sustained growth even below those ceilings. These local diagnostic budgets do not establish production capacity.

For aggregate delivery samples, provision a synthetic Admin on the same isolated stack, set STAFF_EMAIL and FIXTURE_PASSWORD privately, and run `python3 tests/load/observe.py 185 >health.csv` alongside the soak. The observer uses the same API_PORT, samples every ten seconds and renews access if needed. This workload intentionally has no registered push device. Verify that missing destinations produce a terminal push failure and that SMS completes. See the separate outage drill for registered push devices.
