# Biller catalog and mock integrations

## Run and connect

Apply the EF migrations using the schema-owner identity before exercising catalog or callback endpoints. The API identity receives catalog read/write permissions, insert-only audit access, and read/insert access to callback evidence. Configure the team's JWT issuer, audience and signing key in the API environment; catalog reads require an authenticated user, and `/api/admin/billers` requires the Admin role. The API does not issue development tokens. See [PayLink.http](../PayLink.http) for requests and version headers.

For PostgreSQL-backed integration tests, set `PAYLINK_TEST_DB_OWNER` to the connection string of a **disposable, migrated** `paylink` database on loopback, `PAYLINK_TEST_DB_PORT` to its port, and `PAYLINK_TEST_DB_API_PASSWORD` to its `paylink_api` password. The tests use the lower-privilege login for HTTP operations and the owner only to assert stored evidence.

The React `BillerCatalogAdmin` component accepts the authenticated shell's `request(url, init)` function. Mount it on the admin catalog route. It sends `If-Match` when editing and offers a catalog reload after a stale edit.

| Mock | Control in `.env` | Demo input |
|---|---|---|
| ElectroCo, port 5001 | `ELECTROCO_PAYMENT_DELAY_MS=12000` produces a late response while retaining the mock's payment result for status lookup. | `METER-001`, invoice `ELEC-001`, EGP 350.00 |
| AquaCo, port 5002 | `AQUACO_PAYMENT_DELAY_MS` defaults to 3000. The mock refuses an overpayment. | `WATER-001`, invoice `WATER-DEC-001`, EGP 125.00 |
| TopUpNet, port 5003 | Enable the `topupnet` Compose profile and set `TOPUPNET_SIGNING_SECRET`. Configurable delay, `TOPUPNET_REFUSE` and `TOPUPNET_DUPLICATE_CALLBACK` control delivery. | A synthetic Egyptian mobile number and a declared amount |

The TopUpNet webhook authenticates the raw body and records normalized evidence in `biller_callback_inbox` before acknowledging it. Exact replays are acknowledged without another inbox row. Conflicting payloads for an existing event go to `biller_callback_conflicts`. The Payment Processing consumer must correlate pending evidence against its payment records and apply or quarantine it; the webhook does not change payment state.

The [settlement sample](../mocks/settlement/electroco-2026-12-10.csv) and its [manifest](../mocks/settlement/electroco-2026-12-10.manifest.json) contain synthetic paid/refused rows. To exercise a conflict, make the application's local `PL-SETTLE-001` record a terminal released refusal before importing this paid row. The manifest is test data; the upload path still authenticates the source separately.

## ElectroCo v2 report material

With `ELECTROCO_API_VERSION=2`, both the API adapter and mock use the key in `ELECTROCO_V2_SIGNING_SECRET`. The new wire format renames the fields, sends integer piasters, and signs method, request target, timestamp and body. The normalized `IBillerAdapter` result is unchanged. Both mock versions look up the same stable payment reference.

| Change area | Files |
|---|---|
| Provider integration | `src/PayLink.Infrastructure/BillerIntegration/ElectroCo/ElectroCoV2Adapter.cs` |
| Configuration and selection | `src/PayLink.Api/Program.cs`, `compose.yaml`, `.env.example` |
| Mock wire protocol and signature verification | `mocks/PayLink.MockBillerHost/ElectroCoRoutes.cs`, `mocks/PayLink.MockBillerHost/ElectroCoRequestSignature.cs` |
| HTTP contract verification | `tests/PayLink.Integration.Tests/ElectroCoV2ContractTests.cs` |

The v1 and v2 provider tests exercise the same normalized contract. This is the v2-specific file inventory; the final report should quote the actual v2 PR diff once it exists. Full financial acceptance depends on the Payment Processing and wallet modules.
