const EGP_DECIMAL_PATTERN = /^\d+(?:\.\d{1,2})?$/;

/** Validate EGP money input using string grammar only (rejects >2 decimals and negative values). */
export function isValidEgpString(value: string, allowZero = false): boolean {
  const trimmed = value.trim();
  if (!EGP_DECIMAL_PATTERN.test(trimmed)) {
    return false;
  }
  const piasters = toPiastersBigInt(trimmed);
  return allowZero ? piasters >= 0n : piasters > 0n;
}

/** Exact string-to-piasters conversion without IEEE-754 floating-point arithmetic. */
export function toPiastersBigInt(value: string): bigint {
  const trimmed = value.trim();
  const negative = trimmed.startsWith("-");
  const unsigned = negative ? trimmed.slice(1) : trimmed;
  const [wholePart = "0", fracPart = ""] = unsigned.split(".");
  const paddedFrac = `${fracPart}00`.slice(0, 2);
  const piasters = BigInt(wholePart || "0") * 100n + BigInt(paddedFrac || "0");
  return negative ? -piasters : piasters;
}

export function compareEgpStrings(left: string, right: string): number {
  const a = toPiastersBigInt(left);
  const b = toPiastersBigInt(right);
  if (a < b) return -1;
  if (a > b) return 1;
  return 0;
}

export function formatEgp(amount: string | number, currency = "EGP"): string {
  if (typeof amount === "number") {
    return `${amount.toFixed(2)} ${currency}`;
  }
  const trimmed = amount.trim();
  if (!trimmed) return `0.00 ${currency}`;
  const negative = trimmed.startsWith("-");
  const unsigned = negative ? trimmed.slice(1) : trimmed;
  const [whole = "0", frac] = unsigned.split(".");
  const normalized = frac === undefined ? `${whole}.00` : `${whole}.${`${frac}00`.slice(0, 2)}`;
  return `${negative ? "-" : ""}${normalized} ${currency}`;
}

/** Format an ISO-8601 timestamp into readable UTC date/time (`YYYY-MM-DD HH:MM UTC`). */
export function formatTimestamp(iso: string): string {
  const ms = Date.parse(iso);
  if (Number.isNaN(ms)) return iso;
  const formatted = new Date(ms).toISOString();
  return `${formatted.slice(0, 10)} ${formatted.slice(11, 16)} UTC`;
}
