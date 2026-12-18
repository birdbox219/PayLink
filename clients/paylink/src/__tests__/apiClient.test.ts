import { describe, expect, it, vi } from "vitest";
import {
  apiJson,
  paymentPage,
  authenticatedRequest,
  resetApiClientStateForTests,
  setSessionRedirectHandler,
} from "../lib/apiClient";
import { ApiError } from "../lib/errors";
import { loadSession, saveSession } from "../lib/session";
import type { AuthTokenResponse } from "../lib/types";

function makeSession(overrides: Partial<AuthTokenResponse> = {}): AuthTokenResponse {
  return {
    accessToken: "acc-initial",
    tokenType: "Bearer",
    accessTokenExpiresAt: new Date(Date.now() + 10 * 60_000).toISOString(),
    refreshToken: "ref-initial",
    refreshTokenExpiresAt: new Date(Date.now() + 7 * 86_400_000).toISOString(),
    userId: "11111111-1111-1111-1111-111111111111",
    role: "Customer",
    kycTier: "Basic",
    status: "Active",
    ...overrides,
  };
}

describe("authenticatedRequest & error normalization", () => {
  it("attaches Bearer token and preserves If-Match and Idempotency-Key headers", async () => {
    resetApiClientStateForTests();
    saveSession(makeSession());

    const fetchMock = vi.fn(async () => new Response(JSON.stringify({ ok: true }), { status: 200 }));
    vi.stubGlobal("fetch", fetchMock);

    await authenticatedRequest("/api/admin/billers/electroco", {
      method: "PUT",
      headers: {
        "Content-Type": "application/json",
        "If-Match": '"3"',
        "Idempotency-Key": "idem-123",
      },
      body: "{}",
    });

    expect(fetchMock).toHaveBeenCalledTimes(1);
    const [, init] = fetchMock.mock.calls[0] as unknown as [string, RequestInit];
    const headers = new Headers(init.headers);
    expect(headers.get("Authorization")).toBe("Bearer acc-initial");
    expect(headers.get("If-Match")).toBe('"3"');
    expect(headers.get("Idempotency-Key")).toBe("idem-123");
  });

  it("performs single-flight refresh on concurrent 401 responses without reusing refresh tokens", async () => {
    resetApiClientStateForTests();
    saveSession(makeSession());

    let refreshCalls = 0;
    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === "string" ? input : input.toString();
      if (url === "/api/auth/refresh") {
        refreshCalls += 1;
        return new Response(
          JSON.stringify(
            makeSession({
              accessToken: "acc-rotated",
              refreshToken: "ref-rotated",
            }),
          ),
          { status: 200 },
        );
      }

      const authHeader = new Headers(init?.headers).get("Authorization");
      if (authHeader === "Bearer acc-initial") {
        return new Response("", { status: 401 });
      }
      return new Response(JSON.stringify({ ok: true }), { status: 200 });
    });

    vi.stubGlobal("fetch", fetchMock);

    const [r1, r2] = await Promise.all([
      authenticatedRequest("/api/wallets/me"),
      authenticatedRequest("/api/payments"),
    ]);

    expect(r1.status).toBe(200);
    expect(r2.status).toBe(200);
    expect(refreshCalls).toBe(1);
    expect(loadSession()?.accessToken).toBe("acc-rotated");
    expect(loadSession()?.refreshToken).toBe("ref-rotated");
  });

  it("redirects on failed refresh", async () => {
    resetApiClientStateForTests();
    saveSession(makeSession());
    const redirects: string[] = [];
    setSessionRedirectHandler((url) => redirects.push(url));

    vi.stubGlobal(
      "fetch",
      vi.fn(async () => new Response("", { status: 401 })),
    );

    const res = await authenticatedRequest("/api/wallets/me");
    expect(res.status).toBe(401);
    expect(loadSession()).toBeNull();
    expect(redirects[0]).toContain("/index.html?reason=session_expired");
  });

  it("normalizes all 5 backend error response shapes into ApiError", async () => {
    resetApiClientStateForTests();

    const cases: Array<{ status: number; body: string; expectedMessage: string; expectedCode?: string }> = [
      {
        status: 409,
        body: JSON.stringify({ title: "Conflict", status: 409, code: "idempotency_conflict" }),
        expectedMessage: "Conflict",
        expectedCode: "idempotency_conflict",
      },
      {
        status: 400,
        body: JSON.stringify({
          title: "One or more validation errors occurred.",
          status: 400,
          errors: { Phone: ["Invalid Egyptian phone."] },
        }),
        expectedMessage: "One or more validation errors occurred.",
      },
      {
        status: 422,
        body: JSON.stringify({
          reference: "PL-99",
          state: "Rejected",
          code: "InsufficientFunds",
          message: "Insufficient balance for hold.",
        }),
        expectedMessage: "Insufficient balance for hold.",
        expectedCode: "InsufficientFunds",
      },
      {
        status: 409,
        body: JSON.stringify({ error: "Dispute already decided." }),
        expectedMessage: "Dispute already decided.",
      },
      {
        status: 400,
        body: "Supply a single Idempotency-Key of up to 128 characters.",
        expectedMessage: "Supply a single Idempotency-Key of up to 128 characters.",
      },
    ];

    for (const c of cases) {
      vi.stubGlobal("fetch", vi.fn(async () => new Response(c.body, { status: c.status })));
      await expect(apiJson("/api/test")).rejects.toMatchObject({
        name: "ApiError",
        status: c.status,
        message: c.expectedMessage,
        ...(c.expectedCode ? { code: c.expectedCode } : {}),
      });
    }

    vi.stubGlobal("fetch", vi.fn(async () => new Response("", { status: 403 })));
    await expect(apiJson("/api/test")).rejects.toBeInstanceOf(ApiError);
  });
});

describe("browser session and history", () => {
  it("only persists cookie session metadata and sets the account guard", async () => {
    const session = makeSession({tokenType: "Cookie"});
    saveSession(session);
    expect(loadSession()?.accessToken).toBeUndefined();
    expect(loadSession()?.refreshToken).toBeUndefined();
    expect(JSON.stringify(localStorage)).not.toContain("acc-initial");
    expect(JSON.stringify(localStorage)).not.toContain("ref-initial");
    const request = vi.fn(async (_url: string, _init: RequestInit) => new Response("[]", {
      headers: {"X-Next-Cursor": "page-2"},
    }));
    vi.stubGlobal("fetch", request);
    expect((await paymentPage()).next).toBe("page-2");
    const headers = new Headers(request.mock.calls[0][1].headers);
    expect(headers.get("X-PayLink-Web")).toBe("1");
    expect(headers.get("X-PayLink-User")).toBe(session.userId);
    expect(headers.has("Authorization")).toBe(false);
    await paymentPage("page-2");
    expect(request.mock.calls[1][0]).toBe("/api/payments?cursor=page-2");
  });

  it("reports the retry delay without resubmitting a rejected intent", async () => {
    const request = vi.fn(async () => new Response('{"message":"Velocity limit."}', {
      status: 429, headers: {"Retry-After": "45"},
    }));
    vi.stubGlobal("fetch", request);
    await expect(apiJson("/api/payments", {method:"POST"})).rejects.toThrow("Retry after 45 seconds.");
    expect(request).toHaveBeenCalledTimes(1);
  });

  it("keeps a cookie session on temporary refresh failure", async () => {
    saveSession(makeSession({tokenType:"Cookie", accessTokenExpiresAt: new Date(0).toISOString()}));
    vi.stubGlobal("fetch", vi.fn(async () => new Response("", {status:503})));
    await expect(apiJson("/api/wallets/me")).rejects.toMatchObject({status:503});
    expect(loadSession()?.role).toBe("Customer");
  });
});
