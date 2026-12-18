# Local payment results

The release build ran on a four-CPU, 16 GiB Linux executor using PostgreSQL 17 and RabbitMQ 4 containers. The API and TopUpNet mock ran on loopback, with a 10 ms configured callback delay. The delay is a mock setting. It does not measure provider round-trip time. Independent wallets started with 500.00 EGP, each paying four distinct mobile destinations. No risk or database checks were disabled.

## Sustained run

On 18 December 2026 at 09:10:38 UTC the corrected k6 1.7.1 workload scheduled 100 authorizations/s for 60 seconds. It recorded 6,000 accepted requests, zero failed requests, zero dropped iterations and a 187.32 ms authorization p95. The sample at 09:11:40 showed 4,845 completed and 1,155 pending. By 09:11:49 PostgreSQL had 6,000 unique completions, 6,000 holds, 6,000 captures and no pending items. The periodic samples independently confirm completion by 09:11:50 and zero deadlocks. The snapshot checks found no negative wallet buckets, duplicate captures, hold mismatches or unbalanced journals.

[Generator summary](sustained.json) · [PostgreSQL samples](sustained-drain.txt) · [Ledger checks](sustained-ledger.txt)

Delivery was still draining after payment completion. The initial operations check showed 4,100 unpublished events, 1,514 undelivered notifications, 370 queued, zero dead letters and no overdue batches. Payment throughput does not establish notification delivery latency.

The original audit lookup hit the five-second timeout on this dataset. Splitting direct and payment-level evidence into equivalent absence checks returned zero findings in 124 ms as the restricted PostgreSQL role. A separate application test on a loopback restore with dispatch disabled returned a clean report with zero findings in 3.04 seconds including cold start of the query. Streaming the backup into a new database and verifying all 13,500 journals took seven seconds. The [settlement gap drill](../readiness.md#settlement-gap-drill) independently exercises provider confirmation after backup.

## Earlier trials

| Trial | Observed result | Follow-up |
|---|---|---|
| Serial dispatch | 6,000 accepted, 3,763 completed by cutoff after excluding four warm-ups | Read oldest eligible holds in bounded batches with independent transactions |
| Six concurrent dispatches during competing workload | 518 HTTP failures in 5,773 requests and database connection exhaustion | Cap pool at 24 and use three concurrent dispatches |
| First bounded rerun | Extra arrival at the 60 s boundary aborted the load generator, leaving 5,995 completions | Guard the fixed schedule at exactly 6,000 without changing acceptance thresholds |
| Concurrent image build and .NET tests | 5,905 accepted, 96 dropped iterations, 1.05 s p95 | Keep build activity separate from capacity measurement |

These are local measurements. See the [failure drills](../readiness.md#local-recovery-rehearsal) for independent provider and interruption results. Local capacity cannot establish performance on a shared deployment.

## Mixed requests

Following the sustained workload, 2,000 additional mobile payments each triggered one wallet read and one payment status read. Across 6,000 requests in one minute, the [mixed results](mixed.json) show no failed HTTP requests or dropped iterations. Authorization p95 was 85.14 ms, wallet p95 10.32 ms and status p95 7.29 ms. The database reached 8,000 unique completed payments and 8,000 captures with no remaining holds or imbalance.

## Independent warmed repeats

These runs used the API and mock binaries from 40ae7cc. The fixture now primes settlement on four separate wallets and starts 200 virtual users before the timed burst. An earlier cold repeat with 100 preallocated users dropped 48 arrivals. All 5,952 accepted authorizations settled, but p95 was 742.13 ms and that trial failed. The earlier cold spike also failed with 12 missed arrivals. Keep testing cold starts separately from steady state.

| Profile | Accepted and completed | Authorization p95 | Pending at first post-run sample | Time from first sample to zero | Evidence |
|---|---:|---:|---:|---:|---|
| Stress ramp to 150/s | 5,299 | 136.07 ms | 776 | 6 s | [k6](stress-warm.json) · [SQL](stress-warm.txt) |
| Spike to 150/s | 1,854 | 306.31 ms | 0 | 0 s | [k6](spike-warm.json) · [SQL](spike-warm.txt) |
| 100/s for one minute | 6,000 | 137.89 ms | 1,093 | 10 s | [k6](sustained-warm.json) · [SQL](sustained-warm.txt) |

No scheduled arrivals were missed and no HTTP errors or database deadlocks were observed in these three repeats. Four additional warm-ups appear in each ledger total. The sustained run averaged 100 accepted payments/s and approximately 86 completions/s over input and drain. All three passed the financial invariant checks. The stress test showed the dispatch backlog growing, without reaching a hard saturation limit in this ramp. Rates beyond 150/s have not been validated.

## Thirty-minute soak

At 09:35:05 UTC on 18 December 2026 the local runner began a 30-minute test of the 40ae7cc API and mock builds with the warmed fixture. The test ran at one payment per second against a separate database and broker. Builds and browser checks shared the host for part of this run. Interpret it as a stability check. It predates the final response-cache and diagnostic changes. An earlier interrupted attempt ended after 34 seconds and contributed no data to this result.

The runner issued a fresh login, inquiry and authorization for each payment. All 5,400 HTTP requests succeeded. Authorization p95 was 87.08 ms with a maximum of 1.18 seconds. No arrivals were dropped. A final generator iteration at the boundary performed no HTTP requests. All 1,800 measured payments had completed by the first drain sample at 10:05:05 UTC. The four separate warm-ups account for the 1,804 unique references, holds and captures in SQL. The integrity checks passed with zero pending holds, duplicate captures, negative buckets, unbalanced journals or deadlocks.

| Interval | Samples | Mean API RSS | Peak API RSS | Peak database sessions | Most payments awaiting completion at a sample |
|---|---:|---:|---:|---:|---:|
| First five minutes | 30 | 231.6 MiB | 267.6 MiB | 11 | 0 |
| Final five minutes | 29 | 201.8 MiB | 206.1 MiB | 4 | 1 |
| Full measured interval | 177 | 218.3 MiB | 267.6 MiB | 11 | 1 |

Samples were roughly ten seconds apart. API memory and database sessions remained within the predeclared local budgets of 1 GiB and 30 sessions. The broker was available in all samples. No dead letters, late outbox records or late deliveries appeared. Unpublished records peaked at three in the samples. A separate final query after the last delivery found zero.

All 1,804 SMS notifications were delivered. No simulated push devices were registered in this profile, so all 1,804 push outcomes were terminal failures under US-26. The operational view correctly indicated degraded delivery. This run does not demonstrate successful push delivery. The [fault-isolation exercise](../readiness.md#local-recovery-rehearsal) used registered devices.

[k6 summary](soak.json) · [Ledger and channel totals](soak-ledger.txt) · [API and database samples](soak-resources.csv) · [Broker and delivery samples](soak-operations.csv)

## Final instrumented candidate repeats (Ubuntu VM, 4 CPU / 7.7 GiB RAM)

On 18 December 2026 (`11:10–11:13 UTC`), the final OpenTelemetry- and Prometheus-instrumented candidate (`PayLink.Api` with `/metrics` and `OperationalMetricsWorker` active, default `Logging__LogLevel__Default=Warning`) ran `smoke`, `sustained` (100 authorizations/s for 60 s), and `stress` (ramp up to 150/s) using containerized `grafana/k6:1.0.0` against isolated Compose stacks on a four-CPU, 7.7 GiB Ubuntu 24.04 host (`TopUpNet` callback delay `10 ms`).

| Profile | Accepted and completed | Authorization avg | Authorization p95 | Failed / Dropped | Evidence |
|---|---:|---:|---:|---:|---|
| Sustained (100/s for 60 s) | 6,000 | 37.20 ms | 97.80 ms | 0 / 0 | [k6](sustained-otel.json) |
| Stress ramp to 150/s | 5,299 | 35.72 ms | 80.52 ms | 0 / 0 | [k6](stress-otel.json) |

Both runs drained all unique completions within one second of the load end boundary with zero PostgreSQL deadlocks and passing `tests/operations/check.sql` ledger invariants (`6,004` captures/holds including four warm-ups for sustained; `5,303` captures/holds for stress). On the stress run, Prometheus `/metrics` matched SQL counts exactly (`paylink_payment_authorizations_total{channel="Direct",status_code="202"} = 5303`, `paylink_biller_dispatch_total{biller="TopUpNet",outcome="2xx"} = 5303`, 5,290 of 5,303 provider HTTP dispatches `<= 5 ms`). Rates above 150/s remain unvalidated and production capacity depends on real external biller latency.
