import { useState } from "react";
import { apiJson } from "../../lib/apiClient";
import { formatEgp, formatTimestamp } from "../../lib/money";
import type { LedgerPostingResponse, WalletLedgerPageResponse } from "../../lib/types";

function adjustmentLabel(row: LedgerPostingResponse) {
  if (row.type === "AgentRecovery") return "Commission recovered from new float";
  return row.signedAmount.startsWith("-") ? "Commission reversed from float" : "Refund credited";
}

export function FloatAdjustments() {
  const [lines, setLines] = useState<LedgerPostingResponse[]>();
  const [cursor, setCursor] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [failed, setFailed] = useState(false);

  async function load(after?: string) {
    setBusy(true);
    setFailed(false);
    try {
      const page = await apiJson<WalletLedgerPageResponse>(
        "/api/wallets/me/ledger?limit=100" + (after ? "&cursor=" + encodeURIComponent(after) : ""),
      );
      const adjustments = page.items.filter(row =>
        row.bucket === "Available" && (row.type === "Refund" || row.type === "AgentRecovery"));
      setLines(previous => after && previous ? [...previous, ...adjustments] : adjustments);
      setCursor(page.nextCursor);
    } catch {
      setFailed(true);
    } finally {
      setBusy(false);
    }
  }

  return <section className="card" aria-labelledby="adjustments-heading">
    <h2 id="adjustments-heading">Refunds and commission recovery</h2>
    <p>Review float changes separately from the original sale. A refund credit is for the buyer’s cash return.</p>
    <button className="btn btn-secondary" disabled={busy} onClick={() => void load()}>
      {lines ? "Refresh adjustments" : "Review adjustments"}
    </button>
    {failed && <p role="alert">Could not read float adjustments. Please retry.</p>}
    {lines && lines.length === 0 && <p role="status">No adjustments in the entries loaded.</p>}
    {lines && lines.length > 0 && <ul>
      {lines.map(line => <li key={line.id}>
        <strong>{adjustmentLabel(line)} · {formatEgp(line.signedAmount, line.currency)}</strong>
        <div className="mono">{line.reference}</div>
        <time dateTime={line.timestamp}>{formatTimestamp(line.timestamp)}</time>
      </li>)}
    </ul>}
    {cursor && <button className="btn btn-secondary" disabled={busy} onClick={() => void load(cursor)}>
      Check next ledger page
    </button>}
  </section>;
}
