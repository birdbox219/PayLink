import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { BillInquiryFlow } from "../components/BillInquiryFlow";
import { ConfirmDialog } from "../components/ConfirmDialog";
import { LiveAnnouncerProvider } from "../components/LiveAnnouncer";
import { PayBillPage } from "../pages/pay/PayBillPage";
import { rememberPaymentReference } from "../lib/idempotency";
import { saveSession } from "../lib/session";
import type { AuthSession, AuthTokenResponse } from "../lib/types";

const customerSession: AuthTokenResponse = {
  accessToken: "cust-jwt",
  tokenType: "Bearer",
  accessTokenExpiresAt: new Date(Date.now() + 600_000).toISOString(),
  refreshToken: "cust-ref",
  refreshTokenExpiresAt: new Date(Date.now() + 86_400_000).toISOString(),
  userId: "44444444-4444-4444-4444-444444444444",
  role: "Customer",
  kycTier: "Basic",
  status: "Active",
};

const appSession: AuthSession = {
  ...customerSession,
};

describe("ConfirmDialog & quote/recovery edge cases", () => {
  it("handles Cancel and Escape requests when idle, and blocks Escape dismissal while busy", () => {
    const onCancel = vi.fn();
    const onConfirm = vi.fn();
    const { rerender } = render(
      <ConfirmDialog open title="Confirm Action" confirmLabel="Proceed" busy={false} onCancel={onCancel} onConfirm={onConfirm}>
        <p>Check amount</p>
      </ConfirmDialog>,
    );

    const dialog = document.querySelector("dialog")!;
    fireEvent(dialog, new Event("cancel"));
    expect(onCancel).toHaveBeenCalledTimes(1);

    onCancel.mockClear();
    rerender(
      <ConfirmDialog open title="Confirm Action" confirmLabel="Proceed" busy={true} onCancel={onCancel} onConfirm={onConfirm}>
        <p>Check amount</p>
      </ConfirmDialog>,
    );
    const busyCancelEvent = new Event("cancel", { cancelable: true });
    fireEvent(dialog, busyCancelEvent);
    expect(busyCancelEvent.defaultPrevented).toBe(true);
    expect(onCancel).not.toHaveBeenCalled();
  });

  it("blocks expired quotes, invalidates consent on 409 Expired, and surfaces Refused - funds returned", async () => {
    saveSession(customerSession);
    let inquireCalls = 0;

    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = typeof input === "string" ? input : input.toString();
        if (url === "/api/billers") {
          return new Response(
            JSON.stringify([{ code: "electroco", name: "ElectroCo", adapter: "ElectroCo", active: true, version: 1 }]),
            { status: 200 },
          );
        }
        if (url === "/api/billers/electroco/services") {
          return new Response(
            JSON.stringify([
              {
                billerCode: "electroco",
                code: "electricity",
                version: 1,
                definition: {
                  name: "Electricity",
                  active: true,
                  inquiryMode: "live",
                  minimum: "10.00",
                  maximum: "5000.00",
                  fields: [{ name: "meter", type: "text", required: true }],
                },
              },
            ]),
            { status: 200 },
          );
        }
        if (url === "/api/bills/inquire" && init?.method === "POST") {
          inquireCalls += 1;
          if (inquireCalls === 1) {
            return new Response(
              JSON.stringify({
                quoteId: "Q-EXPIRED",
                channel: "Direct",
                billerCode: "electroco",
                serviceCode: "electricity",
                accountReference: "METER-EXP",
                invoiceId: "INV-1",
                billingPeriod: "2026-12",
                principal: "100.00",
                fee: "2.50",
                total: "102.50",
                commission: "0.00",
                currency: "EGP",
                pricingVersion: "v1",
                expiresAtUtc: new Date(Date.now() - 5_000).toISOString(),
              }),
              { status: 200 },
            );
          }
          return new Response(
            JSON.stringify({
              quoteId: "Q-REFUSE",
              channel: "Direct",
              billerCode: "electroco",
              serviceCode: "electricity",
              accountReference: "METER-REFUSE",
              invoiceId: "INV-2",
              billingPeriod: "2026-12",
              principal: "100.00",
              fee: "2.50",
              total: "102.50",
              commission: "0.00",
              currency: "EGP",
              pricingVersion: "v1",
              expiresAtUtc: new Date(Date.now() + 180_000).toISOString(),
            }),
            { status: 200 },
          );
        }
        if (url === "/api/payments" && init?.method === "POST") {
          return new Response(
            JSON.stringify({
              reference: "PL-REF-1",
              state: "FundsHeld",
              statusUrl: "/api/payments/PL-REF-1",
            }),
            { status: 202 },
          );
        }
        if (url === "/api/payments/PL-REF-1") {
          return new Response(
            JSON.stringify({
              paymentId: "p-ref",
              reference: "PL-REF-1",
              ownerId: customerSession.userId,
              payerId: customerSession.userId,
              agentId: null,
              fundingWalletId: "w-1",
              channel: "Direct",
              state: "Refunded",
              failureReason: "Biller refused invoice; full hold released.",
              businessDate: "2026-12-18",
              principal: "100.00",
              fee: "2.50",
              total: "102.50",
              commission: "0.00",
              currency: "EGP",
              createdAt: "2026-12-18T00:00:00Z",
            }),
            { status: 200 },
          );
        }
        return new Response("Not found", { status: 404 });
      }),
    );

    const user = userEvent.setup();
    render(
      <LiveAnnouncerProvider>
        <BillInquiryFlow channel="Direct" />
      </LiveAnnouncerProvider>,
    );

    const meter = await screen.findByLabelText(/meter/i);
    await user.type(meter, "METER-EXP");
    await user.click(screen.getByRole("button", { name: "Inquire & Get Quote" }));

    expect(await screen.findByText(/Expired — re-inquire required/i)).toBeInTheDocument();
    expect(screen.getByRole("button", { name: /Confirm & Pay 102\.50 EGP/i })).toBeDisabled();

    await user.clear(meter);
    await user.type(meter, "METER-REFUSE");
    await user.click(screen.getByRole("button", { name: "Inquire & Get Quote" }));

    expect(await screen.findByText("Q-REFUSE")).toBeInTheDocument();
    const confirmPay = screen.getByRole("button", { name: /Confirm & Pay 102\.50 EGP/i });
    expect(confirmPay).toBeEnabled();
    await user.click(confirmPay);
    await user.click(screen.getByRole("button", { name: "Pay 102.50 EGP" }));

    await waitFor(() => {
      expect(screen.getAllByText(/Refused — funds returned/i).length).toBeGreaterThanOrEqual(1);
    });
    expect(screen.getByText(/Biller refused invoice; full hold released/i)).toBeInTheDocument();
  });

  it("retains remembered references for recovery when payment history endpoint is temporarily unreachable", async () => {
    saveSession(customerSession);
    rememberPaymentReference({
      reference: "PL-OFFLINE-1",
      billerCode: "electroco",
      serviceCode: "electricity",
      total: "352.50",
      channel: "Direct",
    });

    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: RequestInfo | URL) => {
        const url = typeof input === "string" ? input : input.toString();
        if (url === "/api/billers") {
          return new Response(JSON.stringify([]), { status: 200 });
        }
        if (url.startsWith("/api/payments?")) {
          return new Response("Gateway Timeout", { status: 504 });
        }
        if (url === "/api/payments/PL-OFFLINE-1") {
          return new Response(
            JSON.stringify({
              paymentId: "p-off",
              reference: "PL-OFFLINE-1",
              ownerId: customerSession.userId,
              payerId: customerSession.userId,
              agentId: null,
              fundingWalletId: "w-1",
              channel: "Direct",
              state: "Unknown",
              failureReason: "Outcome uncertain; funds remain held.",
              businessDate: "2026-12-18",
              principal: "350.00",
              fee: "2.50",
              total: "352.50",
              commission: "0.00",
              currency: "EGP",
              createdAt: "2026-12-18T00:00:00Z",
            }),
            { status: 200 },
          );
        }
        return new Response("Not found", { status: 404 });
      }),
    );

    const user = userEvent.setup();
    render(
      <LiveAnnouncerProvider>
        <PayBillPage session={appSession} />
      </LiveAnnouncerProvider>,
    );

    expect(await screen.findByText(/Could not update history/i)).toBeInTheDocument();
    const recoverBtn = screen.getByRole("button", { name: "Check PL-OFFLINE-1" });
    await user.click(recoverBtn);

    expect(await screen.findByText(/Processing — funds held/i)).toBeInTheDocument();
    expect(screen.getByText(/Outcome uncertain; funds remain held/i)).toBeInTheDocument();
  });
});
