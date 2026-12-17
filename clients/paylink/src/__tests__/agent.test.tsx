import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { LiveAnnouncerProvider } from "../components/LiveAnnouncer";
import { saveSession } from "../lib/session";
import { AgentPage } from "../pages/agent/AgentPage";
import type { AuthSession } from "../lib/types";

const agentSession: AuthSession = {
  accessToken: "agent-jwt",
  tokenType: "Bearer",
  accessTokenExpiresAt: new Date(Date.now() + 600_000).toISOString(),
  refreshToken: "agent-ref",
  refreshTokenExpiresAt: new Date(Date.now() + 86_400_000).toISOString(),
  userId: "44444444-4444-4444-4444-444444444444",
  role: "Agent",
  kycTier: "Verified",
  status: "Active",
};

describe("AgentPage", () => {
  it("separates Cash-In from Walk-In Bill-Sale and displays earned commission", async () => {
    saveSession(agentSession);
    let hitCashIn = false;
    let postedBuyerPhone: string | undefined;

    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = typeof input === "string" ? input : input.toString();
        if (url === "/api/wallets/me") {
          return new Response(
            JSON.stringify({
              walletId: "w-ag-1",
              ownerId: agentSession.userId,
              currency: "EGP",
              availableBalance: "5000.00",
              heldBalance: "0.00",
              createdAt: "2026-12-17T00:00:00Z",
            }),
            { status: 200 },
          );
        }
        if (url === "/api/payments") {
          return new Response(JSON.stringify([]), { status: 200 });
        }
        if (url === "/api/wallets/topup/agent-cash" && init?.method === "POST") {
          hitCashIn = true;
          return new Response(
            JSON.stringify({
              reference: "CSH-100",
              method: "AgentCashIn",
              sourceFloatWalletId: "w-ag-1",
              targetWalletId: "w-cu-1",
              amount: "150.00",
              commission: "0.00",
              currency: "EGP",
              status: "Confirmed",
              journalId: "j-c1",
              createdAt: "2026-12-18T00:00:00Z",
            }),
            { status: 201 },
          );
        }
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
                  name: "Electricity Bill",
                  active: true,
                  inquiryMode: "live",
                  minimum: "5.00",
                  maximum: "10000.00",
                  fields: [{ name: "meter", type: "text", required: true }],
                },
              },
            ]),
            { status: 200 },
          );
        }
        if (url === "/api/bills/inquire") {
          return new Response(
            JSON.stringify({
              quoteId: "Q-AG-1",
              channel: "RetailAgent",
              billerCode: "electroco",
              serviceCode: "electricity",
              accountReference: "METER-001",
              invoiceId: "ELEC-001",
              billingPeriod: "2026-12",
              principal: "350.00",
              fee: "2.50",
              total: "352.50",
              commission: "1.00",
              currency: "EGP",
              pricingVersion: "v1",
              expiresAtUtc: new Date(Date.now() + 180_000).toISOString(),
            }),
            { status: 200 },
          );
        }
        if (url === "/api/agent/payments" && init?.method === "POST") {
          const parsed = JSON.parse(String(init.body)) as { buyerPhone?: string };
          postedBuyerPhone = parsed.buyerPhone;
          return new Response(
            JSON.stringify({ reference: "PL-AG-1", state: "FundsHeld", statusUrl: "/api/payments/PL-AG-1" }),
            { status: 202 },
          );
        }
        if (url === "/api/payments/PL-AG-1") {
          return new Response(
            JSON.stringify({
              paymentId: "p-ag-1",
              reference: "PL-AG-1",
              ownerId: agentSession.userId,
              payerId: agentSession.userId,
              agentId: agentSession.userId,
              fundingWalletId: "w-ag-1",
              channel: "RetailAgent",
              state: "Completed",
              businessDate: "2026-12-18",
              principal: "350.00",
              fee: "2.50",
              total: "352.50",
              commission: "1.00",
              currency: "EGP",
              createdAt: "2026-12-18T00:00:00Z",
            }),
            { status: 200 },
          );
        }
        if (url === "/api/payments/PL-AG-1/refund-requests") {
          return new Response(JSON.stringify([]), { status: 200 });
        }
        return new Response("Not found", { status: 404 });
      }),
    );

    const user = userEvent.setup();
    render(
      <LiveAnnouncerProvider>
        <AgentPage session={agentSession} />
      </LiveAnnouncerProvider>,
    );

    expect(await screen.findByTestId("agent-available-float")).toHaveTextContent("5000.00 EGP");

    // 1. Cash-In
    await user.type(screen.getByLabelText("Customer Mobile Phone"), "01099887766");
    await user.type(screen.getByLabelText("Cash-In Amount (EGP)"), "150.00");
    await user.click(screen.getByRole("button", { name: "Transfer Cash-In" }));
    await user.click(screen.getByRole("button", { name: "Send 150.00 EGP" }));
    await waitFor(() => expect(hitCashIn).toBe(true));

    // 2. Switch to Walk-In Bill-Sale
    await user.click(screen.getByRole("tab", { name: /Agent Bill-Sale/i }));
    await user.type(await screen.findByLabelText(/meter/i), "METER-001");
    await user.click(screen.getByRole("button", { name: "Inquire & Get Quote" }));

    expect(await screen.findByText("1.00 EGP")).toBeInTheDocument();
    await user.type(screen.getByLabelText(/Walk-In Buyer Mobile Phone/i), "01122334455");
    await user.click(screen.getByRole("button", { name: /Confirm & Pay 352.50 EGP/i }));
    await user.click(screen.getByRole("button", { name: "Pay 352.50 EGP" }));

    await waitFor(() => {
      expect(postedBuyerPhone).toBe("01122334455");
      expect(screen.getByText("Paid")).toBeInTheDocument();
      expect(screen.getByText("Commission Earned")).toBeInTheDocument();
    });
  });
});
