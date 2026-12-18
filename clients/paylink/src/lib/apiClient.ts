import { parseApiError } from "./errors";
import { clearSession, loadSession, saveSession } from "./session";
import type { AuthSession, AuthTokenResponse } from "./types";

let refreshInFlight: Promise<AuthSession | null> | null = null;
let onSessionExpiredRedirect: (url: string) => void = (url) => {
  window.location.assign(url);
};

/** Allow tests to intercept redirects on unrecoverable session expiry. */
export function setSessionRedirectHandler(handler: (url: string) => void): void {
  onSessionExpiredRedirect = handler;
}

export function resetApiClientStateForTests(): void {
  refreshInFlight = null;
  onSessionExpiredRedirect = (url) => {
    window.location.assign(url);
  };
}

function isTokenExpiringSoon(expiresAtIso: string, bufferMs = 30_000): boolean {
  const parsed = Date.parse(expiresAtIso);
  if (Number.isNaN(parsed)) return false;
  return parsed - Date.now() <= bufferMs;
}

async function performSingleFlightRefresh(): Promise<AuthSession | null> {
  if (refreshInFlight) {
    return refreshInFlight;
  }

  const original = loadSession();
  if (!original) return null;
  const rotate = async () => {
    const current = loadSession();
    if (!current || current.userId !== original.userId) {
      return null;
    }

    if (current.accessTokenExpiresAt !== original.accessTokenExpiresAt) return current;
    try {
      const response = await fetch("/api/auth/refresh", {
        method: "POST",
        headers: { "Content-Type": "application/json", "X-PayLink-Web": "1" },
        body: JSON.stringify({ refreshToken: current.refreshToken ?? "" }),
      });

      if (!response.ok) {
        if ([400, 401, 403].includes(response.status)) clearSession();
        return null;
      }

      const rotated = (await response.json()) as AuthTokenResponse;
      if (rotated.userId !== original.userId || loadSession()?.userId !== original.userId) return null;
      return saveSession(rotated);
    } catch {
      return null;
    }
  };
  const rotation = async () => navigator.locks ? await navigator.locks.request("paylink-session", rotate) : rotate();
  refreshInFlight = rotation().finally(() => { refreshInFlight = null; });

  return refreshInFlight;
}

function isAuthEndpoint(url: string): boolean {
  return url.startsWith("/api/auth/");
}

/**
 * Authenticated fetch helper matching `BillerCatalogAdmin` and `Support*` callback signature.
 * Preserves all caller headers (`If-Match`, `Idempotency-Key`, `Content-Type`),
 * attaches `Authorization: Bearer <accessToken>`, and deduplicates refresh calls.
 */
export async function authenticatedRequest(url: string, init?: RequestInit): Promise<Response> {
  if (!url.startsWith("/api/") || new URL(url, location.origin).origin !== location.origin)
    throw new Error("Only same-origin API calls are supported.");
  let session = loadSession();

  if (session && !isAuthEndpoint(url) && isTokenExpiringSoon(session.accessTokenExpiresAt)) {
    const refreshed = await performSingleFlightRefresh();
    if (refreshed) {
      session = refreshed;
    }
  }

  const buildHeaders = (activeSession: AuthSession | null): Headers => {
    const headers = new Headers(init?.headers);
    headers.set("X-PayLink-Web", "1");
    if (activeSession) headers.set("X-PayLink-User", activeSession.userId);
    if (activeSession?.accessToken && !headers.has("Authorization")) {
      headers.set("Authorization", `Bearer ${activeSession.accessToken}`);
    }
    return headers;
  };

  let response = await fetch(url, {
    ...init,
    headers: buildHeaders(session),
  });

  if (response.status === 401 && session && !isAuthEndpoint(url)) {
    const latest = loadSession();
    let refreshed: AuthSession | null = null;

    if (latest && latest.userId !== session.userId) return response;
    if (latest && (latest.accessToken !== session.accessToken || latest.accessTokenExpiresAt !== session.accessTokenExpiresAt)) {
      refreshed = latest;
    } else {
      refreshed = await performSingleFlightRefresh();
    }

    if (refreshed) {
      response = await fetch(url, {
        ...init,
        headers: buildHeaders(refreshed),
      });
    } else if (!loadSession()) {
      const returnTo = encodeURIComponent(window.location.pathname + window.location.search);
      onSessionExpiredRedirect(`/index.html?reason=session_expired&next=${returnTo}`);
    }
  }

  return response;
}

export async function apiJson<T>(url: string, init?: RequestInit): Promise<T> {
  const response = await authenticatedRequest(url, init);
  if (!response.ok) {
    throw await parseApiError(response);
  }
  return (await response.json()) as T;
}

export async function apiVoid(url: string, init?: RequestInit): Promise<void> {
  const response = await authenticatedRequest(url, init);
  if (!response.ok) {
    throw await parseApiError(response);
  }
}

export async function logoutSession(): Promise<void> {
  const session = loadSession();
  try {
    if (session) {
      await fetch("/api/auth/logout", {
        method: "POST",
        headers: {
          "Content-Type": "application/json",
          "X-PayLink-Web": "1",
          "X-PayLink-User": session.userId,
          ...(session.accessToken ? { Authorization: `Bearer ${session.accessToken}` } : {}),
        },
        body: JSON.stringify({ refreshToken: session.refreshToken }),
      });
    }
  } catch {
    // Clearing local session is always safe even if network fails during logout
  } finally {
    clearSession();
    onSessionExpiredRedirect("/index.html");
  }
}

export async function paymentPage(cursor?: string) {
  const response = await authenticatedRequest("/api/payments" + (cursor ? "?cursor=" + encodeURIComponent(cursor) : ""));
  if (!response.ok) throw await parseApiError(response);
  return {
    rows: await response.json() as import("./types").PaymentResponse[],
    next: response.headers.get("X-Next-Cursor"),
  };
}
