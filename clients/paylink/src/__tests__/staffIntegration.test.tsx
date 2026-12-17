import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { BillerCatalogAdmin } from "../features/biller-catalog/BillerCatalogAdmin";
import { SupportDiscrepancies } from "../features/support/SupportDiscrepancies";
import { SupportPaymentTimeline } from "../features/support/SupportPaymentTimeline";
import { authenticatedRequest } from "../lib/apiClient";
import { saveSession } from "../lib/session";
import type { AuthTokenResponse } from "../lib/types";

function seedStaff(role: "Admin" | "Support") {
  const token: AuthTokenResponse = {
    accessToken: `${role.toLowerCase()}-jwt`,
    tokenType: "Bearer",
    accessTokenExpiresAt: new Date(Date.now() + 600_000).toISOString(),
    refreshToken: "ref",
    refreshTokenExpiresAt: new Date(Date.now() + 86_400_000).toISOString(),
    userId: "55555555-5555-5555-5555-555555555555",
    role,
    kycTier: "Verified",
    status: "Active",
  };
  saveSession(token);
}

describe("Mounted Mahmoud & Fatma staff components", () => {
  it("mounts BillerCatalogAdmin with Bearer token and preserves If-Match on PUT", async () => {
    seedStaff("Admin");
    let capturedAuth: string | null = null;
    let capturedIfMatch: string | null = null;

    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = typeof input === "string" ? input : input.toString();
        const headers = new Headers(init?.headers);
        if (url === "/api/admin/billers" && (!init?.method || init.method === "GET")) {
          return new Response(
            JSON.stringify([{ code: "electroco", name: "ElectroCo", adapter: "ElectroCo", active: true, version: 3 }]),
            { status: 200 },
          );
        }
        if (url === "/api/admin/billers/electroco/services") {
          return new Response(JSON.stringify([]), { status: 200 });
        }
        if (url === "/api/admin/billers/electroco" && init?.method === "PUT") {
          capturedAuth = headers.get("Authorization");
          capturedIfMatch = headers.get("If-Match");
          return new Response(
            JSON.stringify({ code: "electroco", name: "ElectroCo Grid", adapter: "ElectroCo", active: true, version: 4 }),
            { status: 200 },
          );
        }
        return new Response("Not found", { status: 404 });
      }),
    );

    const user = userEvent.setup();
    render(<BillerCatalogAdmin request={authenticatedRequest} />);

    await user.click(await screen.findByRole("button", { name: /ElectroCo/i }));
    const nameInput = screen.getAllByLabelText("Name")[0];
    await user.clear(nameInput);
    await user.type(nameInput, "ElectroCo Grid");
    await user.click(screen.getByRole("button", { name: "Save biller" }));

    await waitFor(() => {
      expect(capturedAuth).toBe("Bearer admin-jwt");
      expect(capturedIfMatch).toBe('"3"');
      expect(screen.getByRole("status")).toHaveTextContent("Changes saved.");
    });
  });

  it("handles numeric enums in SupportDiscrepancies and sends integer disposition on POST", async () => {
    seedStaff("Support");
    let postedDisposition: unknown = null;

    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = typeof input === "string" ? input : input.toString();
        if (url.startsWith("/api/support/discrepancies?status=Open")) {
          return new Response(
            JSON.stringify([
              {
                conflictKey: "CONF-001",
                conflictType: "LateSettlementMatch",
                billerCode: "electroco",
                paymentReference: "PL-001",
                reason: "File marked paid after local refusal",
                status: 0,
                evidenceSources: ["SettlementFile"],
                assigneeActorId: null,
                resolutionReason: null,
                openedAtUtc: "2026-12-18T00:00:00Z",
                resolvedAtUtc: null,
              },
            ]),
            { status: 200 },
          );
        }
        if (url === "/api/support/discrepancies/CONF-001/resolution" && init?.method === "POST") {
          postedDisposition = (JSON.parse(String(init.body)) as { disposition: unknown }).disposition;
          return new Response(JSON.stringify({ conflictKey: "CONF-001", status: 1 }), { status: 200 });
        }
        return new Response("Not found", { status: 404 });
      }),
    );

    const user = userEvent.setup();
    render(<SupportDiscrepancies request={authenticatedRequest} />);

    await user.click(await screen.findByRole("button", { name: "Investigate" }));
    await user.type(screen.getByLabelText(/Resolution Reason/i), "Verified manual evidence");
    await user.click(screen.getByRole("button", { name: "Record Resolution" }));

    await waitFor(() => {
      expect(postedDisposition).toBe(1);
      expect(screen.getByRole("status")).toHaveTextContent("CONF-001 resolved");
    });
  });

  it("renders numeric channel and transitions cleanly in SupportPaymentTimeline", async () => {
    seedStaff("Support");

    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: RequestInfo | URL) => {
        const url = typeof input === "string" ? input : input.toString();
        if (url === "/api/support/payments/PL-55/timeline") {
          return new Response(
            JSON.stringify({
              reference: "PL-55",
              state: "Completed",
              channel: 1,
              maskedRecipientPhone: "010****678",
              principal: 100,
              fee: 2,
              total: 102,
              commission: 0.8,
              currency: "EGP",
              billerCode: "electroco",
              serviceCode: "electricity",
              externalReference: "EXT-55",
              businessDate: "2026-12-18",
              createdAtUtc: "2026-12-18T00:00:00Z",
              transitions: [
                {
                  from: 1,
                  to: 4,
                  evidenceReference: "EXT-55",
                  reason: "Settled",
                  occurredAtUtc: "2026-12-18T00:01:00Z",
                },
              ],
              linkedPostings: [],
              receipts: [],
              openDiscrepancies: [],
            }),
            { status: 200 },
          );
        }
        return new Response("Not found", { status: 404 });
      }),
    );

    const user = userEvent.setup();
    render(<SupportPaymentTimeline request={authenticatedRequest} />);

    await user.type(screen.getByLabelText("Payment Reference"), "PL-55");
    await user.click(screen.getByRole("button", { name: "Search" }));

    expect(await screen.findByText("Channel: RetailAgent")).toBeInTheDocument();
    expect(screen.getByText("FundsHeld")).toBeInTheDocument();
    expect(screen.getByText("Completed")).toBeInTheDocument();
  });
});
