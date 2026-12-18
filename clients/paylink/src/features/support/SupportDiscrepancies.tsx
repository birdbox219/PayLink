import { useEffect, useState, type FormEvent } from "react";
import "./support-screens.css";

type DiscrepancyDisposition =
  | "Open"
  | "ConfirmedExternalMismatch"
  | "ResolvedByManualEvidence"
  | "CompensatingRefundAuthorized";

type DiscrepancyCase = {
  conflictKey: string;
  conflictType: string;
  billerCode: string;
  paymentReference: string;
  reason: string;
  status: DiscrepancyDisposition | number;
  evidenceSources: string[];
  assigneeActorId: string | null;
  resolutionReason: string | null;
  openedAtUtc: string;
  resolvedAtUtc: string | null;
};

const INT_TO_DISPOSITION: Record<number, DiscrepancyDisposition> = {
  0: "Open",
  1: "ConfirmedExternalMismatch",
  2: "ResolvedByManualEvidence",
  3: "CompensatingRefundAuthorized",
};

const DISPOSITION_TO_INT: Record<Exclude<DiscrepancyDisposition, "Open">, number> = {
  ConfirmedExternalMismatch: 1,
  ResolvedByManualEvidence: 2,
  CompensatingRefundAuthorized: 3,
};

function normalizeDisposition(status: DiscrepancyDisposition | number): DiscrepancyDisposition {
  if (typeof status === "number") {
    return INT_TO_DISPOSITION[status] ?? "Open";
  }
  return status;
}

/** Render inside the authenticated support/admin shell; request attaches the current access token. */
export function SupportDiscrepancies({ request }: {
  request: (url: string, init?: RequestInit) => Promise<Response>;
}) {
  const [cases, setCases] = useState<DiscrepancyCase[]>([]);
  const [filter, setFilter] = useState<"ALL" | DiscrepancyDisposition>("Open");
  const [selectedKey, setSelectedKey] = useState("");
  const [disposition, setDisposition] = useState<Exclude<DiscrepancyDisposition, "Open">>("ConfirmedExternalMismatch");
  const [reason, setReason] = useState("");
  const [loading, setLoading] = useState(true);
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState("");
  const [notice, setNotice] = useState("");

  async function loadCases(activeFilter: "ALL" | DiscrepancyDisposition) {
    setLoading(true);
    setError("");
    try {
      const query = activeFilter === "ALL" ? "" : `?status=${encodeURIComponent(activeFilter)}`;
      const response = await request(`/api/support/discrepancies${query}`);
      if (!response.ok) {
        const details = await response.json().catch(() => null) as { title?: string } | null;
        throw new Error(details?.title ?? `Could not load discrepancies (${response.status}).`);
      }
      setCases(await response.json() as DiscrepancyCase[]);
    } catch (issue) {
      setError(issue instanceof Error ? issue.message : "Could not load discrepancies.");
    } finally {
      setLoading(false);
    }
  }

  useEffect(() => {
    void loadCases(filter);
  }, [filter]);

  async function resolveCase(event: FormEvent) {
    event.preventDefault();
    if (!selectedKey || !reason.trim()) {
      setError("Select an open discrepancy and provide a mandatory resolution reason.");
      return;
    }

    setSaving(true);
    setError("");
    setNotice("");
    try {
      const response = await request(
        `/api/support/discrepancies/${encodeURIComponent(selectedKey)}/resolution`,
        {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ disposition: DISPOSITION_TO_INT[disposition], reason: reason.trim() }),
        }
      );
      if (!response.ok) {
        const details = await response.json().catch(() => null) as { title?: string } | null;
        throw new Error(details?.title ?? `Resolution failed (${response.status}).`);
      }
      setNotice(`Discrepancy ${selectedKey} resolved (no ledger balances mutated).`);
      setSelectedKey("");
      setReason("");
      await loadCases(filter);
    } catch (issue) {
      setError(issue instanceof Error ? issue.message : "Could not resolve discrepancy.");
    } finally {
      setSaving(false);
    }
  }

  return (
    <section className="support-console" aria-labelledby="discrepancies-heading">
      <header>
        <div>
          <small>RECONCILIATION QUEUE</small>
          <h2 id="discrepancies-heading">Settlement Discrepancies</h2>
          <p className="muted" style={{ margin: "0.25rem 0 0" }}>
            Compare PayLink records with biller settlement files. Recording a resolution logs your decision without changing wallet balances.
          </p>
        </div>
        <label>
          Filter Status
          <select value={filter} onChange={(e) => setFilter(e.target.value as "ALL" | DiscrepancyDisposition)}>
            <option value="Open">Open</option>
            <option value="ConfirmedExternalMismatch">Confirmed External Mismatch</option>
            <option value="ResolvedByManualEvidence">Resolved by Manual Evidence</option>
            <option value="CompensatingRefundAuthorized">Compensating Refund Authorized</option>
            <option value="ALL">All</option>
          </select>
        </label>
      </header>

      {error && <p role="alert">{error}</p>}
      {notice && <p role="status">{notice}</p>}
      {loading && <p>Loading discrepancies...</p>}

      {!loading && cases.length === 0 && <p>No discrepancy cases match this filter.</p>}

      {!loading && cases.length > 0 && (
        <div className="table-wrapper" tabIndex={0} role="region" aria-label="Settlement discrepancy cases">
          <table>
            <thead>
              <tr>
                <th scope="col">Conflict Key</th>
                <th scope="col">Biller / Payment</th>
                <th scope="col">Type &amp; Reason</th>
                <th scope="col">Evidence Sources</th>
                <th scope="col">Status</th>
                <th scope="col">Action</th>
              </tr>
            </thead>
            <tbody>
              {cases.map((item) => {
                const statusName = normalizeDisposition(item.status);
                return (
                  <tr key={item.conflictKey}>
                    <td data-label="Conflict Key">{item.conflictKey}</td>
                    <td data-label="Biller / Payment">{item.billerCode} / {item.paymentReference}</td>
                    <td data-label="Type & Reason">
                      <strong>{item.conflictType}</strong>: {item.reason}
                    </td>
                    <td data-label="Evidence Sources">{item.evidenceSources.join(", ")}</td>
                    <td data-label="Status">{statusName}</td>
                    <td data-label="Action">
                      {statusName === "Open" ? (
                        <button type="button" onClick={() => { setSelectedKey(item.conflictKey); setNotice(""); setError(""); }}>
                          Investigate
                        </button>
                      ) : (
                        <span>{item.resolutionReason ?? "Resolved"}</span>
                      )}
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        </div>
      )}

      {selectedKey && (
        <form onSubmit={(e) => void resolveCase(e)}>
          <h3>Resolve Case: {selectedKey}</h3>
          <p>Note: Discrepancy resolution records evidence only and never modifies wallet balances or terminal payment states.</p>
          <label>
            Disposition
            <select
              value={disposition}
              onChange={(e) => setDisposition(e.target.value as Exclude<DiscrepancyDisposition, "Open">)}
            >
              <option value="ConfirmedExternalMismatch">Confirmed External Mismatch</option>
              <option value="ResolvedByManualEvidence">Resolved by Manual Evidence</option>
              <option value="CompensatingRefundAuthorized">Compensating Refund Authorized</option>
            </select>
          </label>
          <label>
            Resolution Reason (required)
            <textarea
              rows={3}
              value={reason}
              onChange={(e) => setReason(e.target.value)}
              placeholder="Document supporting evidence and outcome..."
              required
            />
          </label>
          <button type="submit" disabled={saving}>
            {saving ? "Recording..." : "Record Resolution"}
          </button>
          <button type="button" onClick={() => setSelectedKey("")}>
            Cancel
          </button>
        </form>
      )}
    </section>
  );
}
