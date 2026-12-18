# Security verification record

Scope covers synthetic identities and local loopback services. Independent review and deployed TLS checks remain open. Use the CI revision and match each claim to the corresponding artifact.

| Control | Verification | Remaining review |
|---|---|---|
| Browser token storage | AuthSessionApiTests checks Secure, HttpOnly, Strict, no token fields and account binding. Chromium checks refresh after removing the access cookie and logout. | Confirm proxy headers and certificate trust on the intended host. |
| Privileges | The auditor browser has one read-only tab and gets 403 on Admin configuration. ResourceAuthorizationApiTests covers owner boundaries. | Review each new endpoint and negative case against the full access matrix. |
| Data at rest in browser | Cookie metadata is allowlisted. Retry scopes exclude raw funding token and buyer phone. History is tab and user scoped. | Inspect shared-device behavior and expiration under actual browser policy. |
| Financial changes | TransactionalAuditTests and RefundAndIntegrityTests cover audit rollback and balanced compensations. | Review exported evidence and human finance reconciliation. |
| Diagnostics | E2E reports role, failure location and axe selectors. No HAR or token bundle is published. | Validate production log sinks, broker payloads, dead letters and backup access. |
| Secrets | Local generator uses independent random keys, private mode and exclusive file creation. The staging override exposes only 8443 on loopback. | Rehearse rotation on an isolated host. Do not promote local mock settings. |

Use synthetic canaries for each identifier class. Run customer, support and refund journeys and compare application logs, access logs, browser storage, error responses and exported artifacts with the canaries. Record only the source and number of matches. Inspect each match in a private workspace. Stop distribution if a secret, raw payment credential or unmasked identity appears. Remove the source of disclosure, rotate exposed credentials, repeat the same scenario and attach a dated result before approval.

### Local canary check

After the successful Chromium run, eight markers covering the test password, two phone numbers, email, simulated card token, both cookie assignments and bearer JWT prefix had zero matches in API, ElectroCo, AquaCo, Vite, startup and browser result logs. A scan of built JavaScript found the expected public simulated-card success token in the wallet bundle. No other markers matched. These samples exclude RabbitMQ contents, hosted sinks and external deployment logs.

The local staging gateway served a certificate for localhost signed by its own CA. The readiness request used the exported root certificate. Chromium used a temporary isolated trust store and Playwright used the same CA for intercepted requests. The browser checked Secure cookies, customer and agent payments, support approvals, the agent cash return, configuration conflict, finance, auditor access and logout. The local exercise resumed checkout on the funded account after fixing internal proxy routing and test CA trust. It establishes local behavior only.
