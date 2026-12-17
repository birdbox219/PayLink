# Biller catalog and mock integrations

## Run and connect

Apply the EF migrations using the schema-owner identity before exercising catalog or callback endpoints. The API identity receives catalog read/write permissions, insert-only audit access, and read/insert access to callback evidence. Configure the team's JWT issuer, audience and signing key in the API environment; catalog reads require an authenticated user, and `/api/admin/billers` requires the Admin role. Use the configured authentication endpoints for application-issued tokens; do not use ad hoc development tokens. See [PayLink.http](../PayLink.http) for requests and version headers.

For PostgreSQL-backed integration tests, set `PAYLINK_TEST_DB_OWNER` to the connection string of a **disposable, migrated** `paylink` database on loopback, `PAYLINK_TEST_DB_PORT` to its port, and `PAYLINK_TEST_DB_API_PASSWORD` to its `paylink_api` password. The test host uses the lower-privilege login for HTTP operations; the separate owner connection is used for fixture setup and evidence queries. The `build-lint-test` job now provisions PostgreSQL 17, initializes the API role, applies EF migrations as schema owner, and fails on skipped tests. [GitHub Actions run 49091560925](https://github.com/birdbox219/PayLink/actions/runs/49091560925) passed all 49 integration tests.

The React `BillerCatalogAdmin` component accepts the authenticated shell's `request(url, init)` function. Mount it on the admin catalog route. It sends `If-Match` when editing and offers a catalog reload after a stale edit.

| Mock | Control in `.env` | Demo input |
|---|---|---|
| ElectroCo, port 5001 | `ELECTROCO_PAYMENT_DELAY_MS=12000` produces a late response while retaining the mock's payment result for status lookup. | `METER-001`, invoice `ELEC-001`, EGP 350.00 |
| AquaCo, port 5002 | `AQUACO_PAYMENT_DELAY_MS` defaults to 3000. The mock refuses an overpayment. | `WATER-001`, invoice `WATER-DEC-001`, EGP 125.00 |
| TopUpNet, port 5003 | Enable the `topupnet` Compose profile and set `TOPUPNET_SIGNING_SECRET`. Configurable delay, `TOPUPNET_REFUSE` and `TOPUPNET_DUPLICATE_CALLBACK` control delivery. | A synthetic Egyptian mobile number and a declared amount |

The TopUpNet webhook authenticates the raw body and records normalized evidence in `biller_callback_inbox` before acknowledging it. Exact replays are acknowledged without another inbox row. Conflicting payloads for an existing event go to `biller_callback_conflicts`. The Payment Processing consumer must correlate pending evidence against its payment records and apply or quarantine it; the webhook does not change payment state.

The [settlement sample](../mocks/settlement/electroco-2026-12-10.csv) and its [manifest](../mocks/settlement/electroco-2026-12-10.manifest.json) contain synthetic paid/refused rows. To exercise a conflict, make the application's local `PL-SETTLE-001` record a terminal released refusal before importing this paid row. The manifest is test data; the upload path still authenticates the source separately.

## Authenticate a settlement upload

The Finance Admin JWT authorizes the upload, but does not prove biller origin. The biller fixture producer signs the manifest with its own key. Set a separate generated key of at least 32 UTF-8 bytes per enabled biller in the API environment (for example, `Settlement__SigningKeys__electroco`, or `ELECTROCO_SETTLEMENT_SIGNING_KEY` with Compose). Keep this key off the upload client. Do not reuse callback, adapter, or JWT signing keys.

Compute HMAC-SHA-256 over these UTF-8 lines, joined by LF with no trailing LF:

1. `paylink-settlement-v1`
2. The trimmed, lowercase biller code from the route
3. Standard Base64 of the trimmed UTF-8 file ID (including padding)
4. Standard Base64 of the trimmed UTF-8 schema version (defaults to `1`)
5. Business date (`yyyy-MM-dd`)
6. Coverage start in UTC (`yyyy-MM-ddTHH:mm:ss.fffffffZ`, seven fractional digits)
7. Coverage end in the same format
8. `1` if complete, otherwise `0`
9. Row count (base-10 integer, no grouping)
10. Principal control total (base-10 decimal with `.` as separator, no grouping, exponent, or trailing fractional zeros)
11. The lowercase hexadecimal SHA-256 of the exact UTF-8 CSV bytes

Send the 64 hexadecimal HMAC characters as `X-PayLink-Settlement-Signature` with the CSV and manifest fields on `POST /api/admin/reconciliation/{billerCode}`. The request has no trusted-source Boolean. Missing keys or invalid signatures fail closed, while the CSV digest and controls are checked separately. The same authenticated file and digest can be retried without applying its payment effects twice.

## ElectroCo v2 report material

With `ELECTROCO_API_VERSION=2`, both the API adapter and mock use the key in `ELECTROCO_V2_SIGNING_SECRET`. The new wire format renames the fields, sends integer piasters, and signs method, request target, timestamp and body. The normalized `IBillerAdapter` result is unchanged. Both mock versions look up the same stable payment reference.

| Change area | Files |
|---|---|
| Provider integration | `src/PayLink.Infrastructure/BillerIntegration/ElectroCo/ElectroCoV2Adapter.cs` |
| Configuration and selection | `src/PayLink.Api/Program.cs`, `compose.yaml`, `.env.example` |
| Mock wire protocol and signature verification | `mocks/PayLink.MockBillerHost/ElectroCoRoutes.cs`, `mocks/PayLink.MockBillerHost/ElectroCoRequestSignature.cs` |
| HTTP contract verification | `tests/PayLink.Integration.Tests/ElectroCoV2ContractTests.cs` |

The v1 and v2 provider tests exercise the same normalized contract. This is the v2-specific file inventory; the final report should quote the actual v2 PR diff once it exists. Full financial acceptance depends on the Payment Processing and wallet modules.

## Team handoff

- **Yehia — accounts and web client:** Mount [`BillerCatalogAdmin`](../clients/paylink/src/features/biller-catalog/BillerCatalogAdmin.tsx) under the authenticated Admin route and pass a stable `request(url, init)` function that attaches the access token and preserves `If-Match`. The API expects the configured issuer and audience, a subject (`sub`), and the `Admin` role on admin requests. Render customer service inputs from `GET /api/billers/{code}/services`; keep EGP fields as decimal strings. Verify an admin save and stale-version reload from the real shell.
- **Fatma — payments and reconciliation:** Use [`IBillerAdapterFactory`](../src/PayLink.Application/BillerIntegration/IBillerAdapterFactory.cs) to resolve the catalog's adapter and [`IBillerAdapter`](../src/PayLink.Application/BillerIntegration/IBillerAdapter.cs) for inquiry, principal-only pay, and read-only status by stable reference. Snapshot provider and invoice identity on authorization; recheck the live catalog for new authorizations only. Consume `biller_callback_inbox` durably, correlate biller/reference/amount/currency, and quarantine mismatches. Only Payment Processing may decide capture or release; a stored webhook is not proof of settlement. Use the settlement fixture above for **HC-07** and coordinate cross-module **HC-02/03/06/08** checks with Mahmoud.
- **Mostafa — quality and deployment:** The PostgreSQL CI harness is in place. Keep the API role least-privileged and add schema readiness, individual mock health, and synthetic payment checks to the deployment pipeline. Use the `topupnet` Compose profile and inject its key on the host. The [VM smoke result](remote-development.md#phase-2-biller-deployment) is deployment evidence for the biller slice; automated deployment from `main`, rollback, throughput, and financial acceptance remain team release checks.
