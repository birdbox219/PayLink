import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { LiveAnnouncerProvider } from "../components/LiveAnnouncer";
import { saveSession } from "../lib/session";
import { WalletPage } from "../pages/wallet/WalletPage";
import type { AuthSession } from "../lib/types";

const customerSession: AuthSession = {
  accessToken: "cust-token",
  tokenType: "Bearer",
  accessTokenExpiresAt: new Date(Date.now() + 600_000).toISOString(),
  refreshToken: "cust-refresh",
  refreshTokenExpiresAt: new Date(Date.now() + 86_400_000).toISOString(),
  userId: "22222222-2222-2222-2222-222222222222",
  role: "Customer",
  kycTier: "Basic",
  status: "Active",
};

describe("WalletPage", () => {
  it("renders Available vs Held balances, paginates ledger via nextCursor, and submits card top-up with Idempotency-Key", async () => {
    saveSession(customerSession);
    let topUpIdemKey: string | null = null;

    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = typeof input === "string" ? input : input.toString();
        if (url === "/api/wallets/me") {
          return new Response(
            JSON.stringify({
              walletId: "w-1",
              ownerId: customerSession.userId,
              currency: "EGP",
              availableBalance: "500.00",
              heldBalance: "125.00",
              createdAt: "2026-12-17T00:00:00Z",
            }),
            { status: 200 },
          );
        }
        if (url === "/api/wallets/me/ledger?limit=25") {
          return new Response(
            JSON.stringify({
              walletId: "w-1",
              currency: "EGP",
              availableBalance: "500.00",
              heldBalance: "125.00",
              items: [
                {
                  id: "led-1",
                  timestamp: "2026-12-17T10:00:00Z",
                  type: "CardTopUp",
                  bucket: "Available",
                  signedAmount: "500.00",
                  currency: "EGP",
                  reference: "TOP-001",
                  journalId: "j-1",
                  lineNo: 1,
                  paymentId: null,
                },
              ],
              nextCursor: "cursor-page-2",
              hasMore: true,
              limit: 25,
            }),
            { status: 200 },
          );
        }
        if (url === "/api/wallets/me/ledger?limit=25&cursor=cursor-page-2") {
          return new Response(
            JSON.stringify({
              walletId: "w-1",
              currency: "EGP",
              availableBalance: "500.00",
              heldBalance: "125.00",
              items: [
                {
                  id: "led-0",
                  timestamp: "2026-12-16T09:00:00Z",
                  type: "PaymentHold",
                  bucket: "Held",
                  signedAmount: "125.00",
                  currency: "EGP",
                  reference: "PL-000",
                  journalId: "j-0",
                  lineNo: 2,
                  paymentId: "p-0",
                },
              ],
              nextCursor: null,
              hasMore: false,
              limit: 25,
            }),
            { status: 200 },
          );
        }
        if (url === "/api/accounts/me/devices") {
          return new Response(JSON.stringify([]), { status: 200 });
        }
        if (url === "/api/accounts/me/kyc") {
          return new Response(
            JSON.stringify({ userId: customerSession.userId, kycTier: "Basic", latestRequest: null }),
            { status: 200 },
          );
        }
        if (url === "/api/wallets/topup/card" && init?.method === "POST") {
          topUpIdemKey = new Headers(init.headers).get("Idempotency-Key");
          return new Response(
            JSON.stringify({
              reference: "TOP-777",
              walletId: "w-1",
              method: "Card",
              amount: "200.00",
              currency: "EGP",
              status: "Confirmed",
              gatewayReference: "CGW-777",
              journalId: "j-7",
              availableBalance: "700.00",
              createdAt: "2026-12-17T11:00:00Z",
            }),
            { status: 201 },
          );
        }
        return new Response("Not found", { status: 404 });
      }),
    );

    const user = userEvent.setup();
    render(
      <LiveAnnouncerProvider>
        <WalletPage session={customerSession} />
      </LiveAnnouncerProvider>,
    );

    expect(await screen.findByTestId("available-balance")).toHaveTextContent("500.00 EGP");
    expect(screen.getByTestId("held-balance")).toHaveTextContent("125.00 EGP");
    expect(screen.getByText("TOP-001")).toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Load Older Entries" }));
    expect(await screen.findByText("PL-000")).toBeInTheDocument();

    await user.type(screen.getByLabelText("Amount (EGP)"), "200.00");
    await user.click(screen.getByRole("button", { name: "Fund Wallet via Card" }));

    await waitFor(() => {
      expect(topUpIdemKey).toBeTruthy();
      expect(screen.getByRole("status")).toHaveTextContent("TOP-777");
    });
  });
});
