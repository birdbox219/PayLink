const IDEM_PREFIX = "paylink.idem.";
const RECENT_PAYMENTS_KEY = "paylink.recent-payments.v1";

export type RememberedPayment = {
  reference: string;
  billerCode: string;
  serviceCode: string;
  total: string;
  channel: "Direct" | "RetailAgent";
  savedAtUtc: string;
};

export function generateIdempotencyKey(): string {
  if (typeof crypto !== "undefined" && typeof crypto.randomUUID === "function") {
    return crypto.randomUUID();
  }
  return `idem-${Date.now()}-${Math.random().toString(36).slice(2, 12)}`;
}

/**
 * Generates and persists a scoped `Idempotency-Key` in localStorage prior to submitting
 * a money mutation so retries or network drops replay the exact same key (`US-10`, `US-40`).
 */
export function getOrCreatePendingKey(scope: string): string {
  const storageKey = `${IDEM_PREFIX}${scope}`;
  try {
    const existing = window.localStorage.getItem(storageKey);
    if (existing && existing.trim().length > 0) {
      return existing;
    }
    const created = generateIdempotencyKey();
    window.localStorage.setItem(storageKey, created);
    return created;
  } catch {
    return generateIdempotencyKey();
  }
}

export function clearPendingKey(scope: string): void {
  try {
    window.localStorage.removeItem(`${IDEM_PREFIX}${scope}`);
  } catch {
    // Ignore storage unavailability
  }
}

export function rememberPaymentReference(entry: Omit<RememberedPayment, "savedAtUtc">): void {
  try {
    const existing = getRememberedPayments().filter((item) => item.reference !== entry.reference);
    const next: RememberedPayment[] = [
      { ...entry, savedAtUtc: new Date().toISOString() },
      ...existing,
    ].slice(0, 15);
    window.localStorage.setItem(RECENT_PAYMENTS_KEY, JSON.stringify(next));
  } catch {
    // Ignore storage unavailability
  }
}

export function getRememberedPayments(): RememberedPayment[] {
  try {
    const raw = window.localStorage.getItem(RECENT_PAYMENTS_KEY);
    if (!raw) return [];
    const parsed: unknown = JSON.parse(raw);
    return Array.isArray(parsed) ? (parsed as RememberedPayment[]) : [];
  } catch {
    return [];
  }
}
