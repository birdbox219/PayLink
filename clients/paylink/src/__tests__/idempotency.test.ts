import { describe, expect, it } from "vitest";
import {
  clearPendingKey,
  getOrCreatePendingKey,
  getRememberedPayments,
  rememberPaymentReference,
} from "../lib/idempotency";
import { compareEgpStrings, formatEgp, isValidEgpString } from "../lib/money";

describe("idempotency & exact EGP string helpers", () => {
  it("persists and replays the same Idempotency-Key until cleared", () => {
    const first = getOrCreatePendingKey("pay:Q-100");
    const second = getOrCreatePendingKey("pay:Q-100");
    expect(second).toBe(first);
    expect(first.length).toBeGreaterThan(8);

    clearPendingKey("pay:Q-100");
    const third = getOrCreatePendingKey("pay:Q-100");
    expect(third).not.toBe(first);
  });

  it("records remembered payments for disconnect recovery", () => {
    rememberPaymentReference({
      reference: "PL-001",
      billerCode: "electroco",
      serviceCode: "electricity",
      total: "352.50",
      channel: "Direct",
    });
    rememberPaymentReference({
      reference: "PL-002",
      billerCode: "aquaco",
      serviceCode: "water",
      total: "127.50",
      channel: "Direct",
    });
    const list = getRememberedPayments();
    expect(list.map((x) => x.reference)).toEqual(["PL-002", "PL-001"]);
  });

  it("validates and compares EGP decimal strings without floating-point rounding", () => {
    expect(isValidEgpString("350.00")).toBe(true);
    expect(isValidEgpString("5")).toBe(true);
    expect(isValidEgpString("10.123")).toBe(false);
    expect(isValidEgpString("0.00")).toBe(false);
    expect(isValidEgpString("-5.00")).toBe(false);

    expect(compareEgpStrings("5.00", "10000.00")).toBe(-1);
    expect(compareEgpStrings("350.10", "350.1")).toBe(0);
    expect(formatEgp("350")).toBe("350.00 EGP");
  });
});
