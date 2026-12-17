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
  status: DiscrepancyDisposition;
  evidenceSources: string[];
  assigneeActorId: string | null;
  resolutionReason: string | null;
  openedAtUtc: string;
  resolvedAtUtc: string | null;
};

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
          body: JSON.stringify({ disposition, reason: reason.trim() }),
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
          <small>PAYLINK SUPPORT &amp; RECONCILIATION</small>
          <h1 id="discrepancies-heading">Settlement Discrepancies</h1>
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
        <table>
          <thead>
            <tr>
              <th>Conflict Key</th>
              <th>Biller / Payment</th>
              <th>Type &amp; Reason</th>
              <th>Evidence Sources</th>
              <th>Status</th>
              <th>Action</th>
            </tr>
          </thead>
          <tbody>
            {cases.map((item) => (
              <tr key={item.conflictKey}>
                <td>{item.conflictKey}</td>
                <td>{item.billerCode} / {item.paymentReference}</td>
                <td>
                  <strong>{item.conflictType}</strong>: {item.reason}
                </td>
                <td>{item.evidenceSources.join(", ")}</td>
                <td>{item.status}</td>
                <td>
                  {item.status === "Open" ? (
                    <button type="button" onClick={() => { setSelectedKey(item.conflictKey); setNotice(""); setError(""); }}>
                      Investigate
                    </button>
                  ) : (
                    <span>{item.resolutionReason ?? "Resolved"}</span>
                  )}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      )}

      {selectedKey && (
        <form onSubmit={(e) => void resolveCase(e)}>
          <h2>Resolve Case: {selectedKey}</h2>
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
