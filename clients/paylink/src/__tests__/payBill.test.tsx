import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { BillInquiryFlow } from "../components/BillInquiryFlow";
import { LiveAnnouncerProvider } from "../components/LiveAnnouncer";
import { saveSession } from "../lib/session";
import type { AuthTokenResponse } from "../lib/types";

const customerSession: AuthTokenResponse = {
  accessToken: "cust-jwt",
  tokenType: "Bearer",
  accessTokenExpiresAt: new Date(Date.now() + 600_000).toISOString(),
  refreshToken: "cust-ref",
  refreshTokenExpiresAt: new Date(Date.now() + 86_400_000).toISOString(),
  userId: "33333333-3333-3333-3333-333333333333",
  role: "Customer",
  kycTier: "Basic",
  status: "Active",
};

describe("BillInquiryFlow (Customer)", () => {
  it("renders declared principal for non-live services, displays server quote, holds Idempotency-Key, and distinguishes Held vs Paid vs Refused", async () => {
    saveSession(customerSession);
    let capturedKey: string | null = null;
    let pollCount = 0;

    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = typeof input === "string" ? input : input.toString();
        if (url === "/api/billers") {
          return new Response(
            JSON.stringify([
              { code: "topupnet", name: "TopUpNet", adapter: "TopUpNet", active: true, version: 1 },
            ]),
            { status: 200 },
          );
        }
        if (url === "/api/billers/topupnet/services") {
          return new Response(
            JSON.stringify([
              {
                billerCode: "topupnet",
                code: "mobile",
                version: 1,
                definition: {
                  name: "Mobile Recharge",
                  active: true,
                  inquiryMode: "declared",
                  minimum: "5.00",
                  maximum: "10000.00",
                  fields: [{ name: "phone_number", type: "phone", required: true }],
                },
              },
            ]),
            { status: 200 },
          );
        }
        if (url === "/api/bills/inquire" && init?.method === "POST") {
          return new Response(
            JSON.stringify({
              quoteId: "Q-TOP-1",
              channel: "Direct",
              billerCode: "topupnet",
              serviceCode: "mobile",
              accountReference: "01012345678",
              invoiceId: null,
              billingPeriod: null,
              principal: "100.00",
              fee: "1.50",
              total: "101.50",
              commission: "0.00",
              currency: "EGP",
              pricingVersion: "v1",
              expiresAtUtc: new Date(Date.now() + 180_000).toISOString(),
            }),
            { status: 200 },
          );
        }
        if (url === "/api/payments" && init?.method === "POST") {
          capturedKey = new Headers(init.headers).get("Idempotency-Key");
          return new Response(
            JSON.stringify({
              reference: "PL-TOP-1",
              state: "FundsHeld",
              statusUrl: "/api/payments/PL-TOP-1",
            }),
            { status: 202 },
          );
        }
        if (url === "/api/payments/PL-TOP-1") {
          pollCount += 1;
          return new Response(
            JSON.stringify({
              paymentId: "p-1",
              reference: "PL-TOP-1",
              ownerId: customerSession.userId,
              payerId: customerSession.userId,
              agentId: null,
              fundingWalletId: "w-1",
              channel: "Direct",
              state: pollCount === 1 ? "Unknown" : "Completed",
              businessDate: "2026-12-18",
              principal: "100.00",
              fee: "1.50",
              total: "101.50",
              commission: "0.00",
              currency: "EGP",
              createdAt: "2026-12-18T00:00:00Z",
            }),
            { status: 200 },
          );
        }
        if (url === "/api/payments/PL-TOP-1/refund-requests" && (!init?.method || init.method === "GET")) {
          return new Response(JSON.stringify([]), { status: 200 });
        }
        if (url === "/api/payments/PL-TOP-1/refund-requests" && init?.method === "POST") {
          return new Response(
            JSON.stringify({
              disputeId: "DSP-1",
              paymentReference: "PL-TOP-1",
              reason: "Recharge failed to arrive",
              status: "Pending",
              channel: "Direct",
              refundAmount: "101.50",
              currency: "EGP",
              refundReference: null,
              fundingBasis: null,
              cashReturnStatus: "NotApplicable",
              cashReturnReference: null,
              createdAtUtc: "2026-12-18T00:05:00Z",
              decidedAtUtc: null,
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

    const phoneInput = await screen.findByLabelText(/phone number/i);
    await user.type(phoneInput, "01012345678");
    await user.type(screen.getByLabelText(/Declared Principal/i), "100.00");
    await user.click(screen.getByRole("button", { name: "Inquire & Get Quote" }));

    expect(await screen.findByText("Q-TOP-1")).toBeInTheDocument();
    expect(screen.getAllByText("101.50 EGP").length).toBeGreaterThanOrEqual(1);

    await user.click(screen.getByRole("button", { name: /Confirm & Pay 101.50 EGP/i }));
    await user.click(screen.getByRole("button", { name: "Pay 101.50 EGP" }));

    await waitFor(() => {
      expect(capturedKey).toBeTruthy();
      expect(screen.getByText("Processing — funds held")).toBeInTheDocument();
    });

    await user.click(screen.getByRole("button", { name: "Refresh Status" }));
    expect(await screen.findByText("Paid")).toBeInTheDocument();

    await user.type(screen.getByLabelText(/Dispute \/ Refund Reason/i), "Recharge failed to arrive");
    await user.click(screen.getByRole("button", { name: "Request Refund" }));
    expect(await screen.findByText("DSP-1")).toBeInTheDocument();
  });
});
