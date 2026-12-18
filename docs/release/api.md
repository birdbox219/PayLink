# Using the PayLink API

The default local Compose API serves [OpenAPI](http://127.0.0.1:8080/openapi/v1.json) and [Swagger UI](http://127.0.0.1:8080/swagger/index.html). The restricted staging proxy only exposes the client, health probes and API routes. The [contract snapshot](../../tests/e2e/api.txt) lists response codes and selected request shapes. See the [role table](../../tests/PayLink.Integration.Tests/controller-access.txt) for controller policies and [security report](security.md) for ownership checks.

## Authentication

Use a disposable synthetic account. Never paste an access token, cookie or signed body in an issue or log. API callers post a JSON object with `identifier` and `password` to `/api/auth/login`. Without the browser header, use the returned access token in the Bearer authorization scheme. Serialize refresh calls and replace the refresh token on success. End the session through `/api/auth/logout`.

The web client sends `X-PayLink-Web: 1` on same-origin requests. The browser manages the HttpOnly cookies. Send the login response's user ID in `X-PayLink-User` on protected requests. When another tab signs into a different account, return to login. Never replay an earlier account's financial intent against a new session.

## Synthetic direct payment

1. Sign in as the funded test customer. Discover the enabled catalog through `GET /api/billers` and `GET /api/billers/topupnet/services`. The TopUpNet mock profile must be running for the outcome callback.
2. Send `POST /api/bills/inquire` with JSON and verify the total before showing the confirmation dialog.

```json
{"billerCode":"topupnet","serviceCode":"mobile","accountReference":"01012345678","declaredPrincipal":"67.00"}
```

3. For the default rule and no promotion, expect a fee of 1.01 EGP and a total of 68.01. Use the actual quote ID and confirmed total. Send `POST /api/payments` with a new `Idempotency-Key` and the following body, substituting the quote ID.

```json
{"quoteId":"<quoteId>","authorizedTotal":68.01,"currency":"EGP"}
```

4. An HTTP 202 acknowledges creation. Keep the returned reference and retrieve `GET /api/payments/{reference}` for the current state. If the response is lost, retry with the identical body and key. A changed intent with that key produces a conflict. A confirmed price change requires a new quote and explicit consent. A timeout can leave funds held. Never assume a release until a final refusal is recorded.
5. Retrieve `GET /api/payments?pageSize=25`. If the server returns `X-Next-Cursor`, URL-encode that value in the next request as `&cursor=...`. Stop when the cursor is absent. Use separate cursors for payment, ledger and audit history. Reset them when changing filters.

## Error and evidence handling

| Result | Handling |
|---|---|
| 400 | Correct validation errors and preserve the entered nonsecret fields. |
| 401 | Check the failed proof. A rejected settlement signature requires a valid source file. An expired session requires refresh or login. |
| 403 or 404 | Check the signed-in role, ownership and reference. Avoid revealing another account's details. |
| 409 | Check intent, duplicate invoice, quote and current resource state before resubmission. |
| 412 | Reload the latest version and compare edits before retrying an administrative update. |
| 422 | Show the business refusal and check the recorded payment or funding result. |
| 429 | Observe Retry-After. Do not repeatedly create new intents during the restriction. |

For refund and batch evidence, see [compensation](../design/07-completed-refund.puml), [settlement](../design/08-outcome-evidence.puml) and the [operator guide](../backend-operations.md). An agent-assisted sale uses `/api/agent/payments` with a buyer phone. Only the verified agent funds it.
