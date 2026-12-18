# Security verification record

Scope covers synthetic identities and local loopback services. Independent review and deployed TLS checks remain open. Use the CI revision and match each claim to the corresponding artifact.

| Control | Verification | Remaining review |
|---|---|---|
| Browser token storage | AuthSessionApiTests checks Secure, HttpOnly, Strict, no token fields and account binding. Chromium checks refresh after removing the access cookie and logout. `security-scan.py` verifies cookie flags over HTTP/HTTPS. | Confirm proxy headers and certificate trust on the intended host. |
| Security headers & surface exposure | [Nginx](../../clients/paylink/nginx.conf) and [Caddyfile](../../infra/staging/Caddyfile) enforce `CSP`, `X-Frame-Options: DENY`, `X-Content-Type-Options: nosniff`, `Referrer-Policy: no-referrer`, `Permissions-Policy`, `Cross-Origin-Opener-Policy`, `HSTS` (TLS), `Cache-Control: no-store` on `/api/*`, and block `/metrics` (`404`) at the web edge. | Confirm external edge TLS termination and WAF policy on production domain. |
| Privileges | The auditor browser has one read-only tab and gets 403 on Admin configuration. ResourceAuthorizationApiTests covers owner boundaries. | Review exceptional ownership rules and independently verify privileged access. |
| Data at rest in browser | Cookie metadata is allowlisted. Retry scopes exclude raw funding token and buyer phone. History is tab and user scoped. | Inspect shared-device behavior and expiration under actual browser policy. |
| Financial changes | TransactionalAuditTests and RefundAndIntegrityTests cover audit rollback and balanced compensations. | Review exported evidence and human finance reconciliation. |
| Diagnostics & privacy | E2E reports redacted role/step/axe selectors with no HAR or token bundles. [check-privacy.sh](../../tests/operations/check-privacy.sh) scans logs, RabbitMQ queue payloads, and logical `pg_dump` backups for secrets and tokens. | Validate production log sinks and encrypted backup storage access controls. |
| Secrets & supply chain | [local-secrets.sh](../../scripts/local-secrets.sh) uses independent 256-bit keys; [rotate-secrets.sh](../../tests/operations/rotate-secrets.sh) rehearses JWT signing key and provider webhook secret rotation. CI `security` job checks NuGet vulnerabilities (`0` vulnerable), `npm audit --omit=dev` (`0` high/critical), and secret hygiene. | Rehearse rotation on target staging host. Do not promote local mock settings. |

Use synthetic canaries for each identifier class. Run customer, support and refund journeys and compare application logs, access logs, browser storage, error responses and exported artifacts with the canaries. Record only the source and number of matches. Inspect each match in a private workspace. Stop distribution if a secret, raw payment credential or unmasked identity appears. Remove the source of disclosure, rotate exposed credentials, repeat the same scenario and attach a dated result before approval.

### Local canary check

After the successful Chromium run, eight markers covering the test password, two phone numbers, email, simulated card token, both cookie assignments and bearer JWT prefix had zero matches in API, ElectroCo, AquaCo, Vite, startup and browser result logs. A scan of built JavaScript found the expected public simulated-card success token in the wallet bundle. No other markers matched. These samples exclude RabbitMQ contents, hosted sinks and external deployment logs.

The local staging gateway served a certificate for localhost signed by its own CA. The readiness request used the exported root certificate. Chromium used a temporary isolated trust store and Playwright used the same CA for intercepted requests. The browser checked Secure cookies, customer and agent payments, support approvals, the agent cash return, configuration conflict, finance, auditor access and logout. The local exercise resumed checkout on the funded account after fixing internal proxy routing and test CA trust. It establishes local behavior only.

## Controller policy verification

The [reviewed route list](../../tests/PayLink.Integration.Tests/controller-access.txt) uses ASP.NET Core route templates and effective role intersections. Run `dotnet test tests/PayLink.Integration.Tests --filter FullyQualifiedName~ControllerAccessMatrix` for a local test host. A new or changed role, path or verb requires a reviewed matrix change. The test checks 62 controller operations. For all 54 operations protected by the bearer middleware, an anonymous request and an expired token must receive 401. Every excluded role must receive 403. Responses must forbid storage, including failures.

| Policy | Operations | Scope |
|---|---:|---|
| Admin | 17 | Catalog, pricing, agents, integrity, finance and batch operations |
| Admin or Auditor | 1 | Audit evidence |
| Support or Admin | 4 | Timeline and discrepancies |
| Support | 8 | Identity, restriction and refund decisions |
| Customer or Agent | 13 | Payment, wallet and preferences within account scope |
| Customer | 3 | Customer payment and KYC |
| Agent | 3 | Assisted sales, float and cash returns |
| All authenticated roles | 5 | Catalog and own devices |
| NoBearer | 8 | System information, account lifecycle and signed provider event |

NoBearer describes the routing policy only. Refresh, logout, recovery and provider events use their own proof or validation rules. Runtime role denials do not establish ownership. See [resource isolation](../../tests/PayLink.Integration.Tests/ResourceAuthorizationApiTests.cs), [session binding](../../tests/PayLink.Integration.Tests/AuthSessionApiTests.cs) and [browser checks](../../tests/e2e/journeys.py). Finance operates through Admin. No separate finance privilege set exists.

The browser regression also checks that changing a restriction lookup clears the previous user's controls and reason. This protects the operator from carrying an unintended decision across accounts. The server still enforces authorization. The synthetic KYC sequence checks decline, resubmission and approval. A supervised operator must review the permission boundary before production access.

## Local canary retest

The first HTTPS run on 18 December 2026 failed with four matching lines in the service logs. A synthetic meter identifier appeared in two outbound HTTP diagnostics and two inbound request diagnostics at the simulation host. A raw utility identifier can expose account information, so this blocked the rollout test. The API now records provider, duration and status or error type without its URI. The mock filters the framework's informational request-start and finish messages.

The same browser scenarios and outage tests then passed with zero matches across 7,966 service log lines. The [scanner](../../tests/operations/check-logs.py) checks the generated login password, deployment secrets, selected identity, KYC and payment fixtures, cookie values and bearer patterns. It emits counts only. CI fails on any match or an empty stream. This result covers the exercised service logs. Broker payloads, external log sinks, retained backups, traces and independent security review remain separate checks.
