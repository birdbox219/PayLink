import { useState, type FormEvent } from "react";
import "./support-screens.css";

type Transition = {
  from: string;
  to: string;
  evidenceReference: string;
  reason: string;
  occurredAtUtc: string;
};

type LinkedPosting = {
  journalReference: string;
  bucket: string;
  signedAmount: number;
  occurredAtUtc: string;
};

type ReceiptDelivery = {
  channel: string;
  maskedDestination: string;
  status: string;
  attempts: number;
};

type OpenDiscrepancy = {
  conflictKey: string;
  conflictType: string;
  sourceReference: string;
  reason: string;
  status: string;
};

type PaymentTimeline = {
  reference: string;
  state: string;
  channel: string;
  maskedRecipientPhone: string | null;
  principal: number;
  fee: number;
  total: number;
  commission: number;
  currency: string;
  billerCode: string;
  serviceCode: string;
  externalReference: string | null;
  businessDate: string;
  createdAtUtc: string;
  transitions: Transition[];
  linkedPostings: LinkedPosting[];
  receipts: ReceiptDelivery[];
  openDiscrepancies: OpenDiscrepancy[];
};

const stateLabels: Record<string, string> = {
  Initiated: "Initiated",
  FundsHeld: "Funds Reserved (Held)",
  SentToBiller: "Processing — Sent to Biller (Funds Held)",
  Unknown: "Processing — Outcome Pending Verification (Funds Held)",
  Completed: "Paid (Completed)",
  Rejected: "Declined Before Hold (Rejected)",
  Failed: "Biller Refused (Failed)",
  Refunded: "Refused & Returned to Wallet (Refunded)",
};

/** Render inside the authenticated support/admin shell; request attaches the current access token. */
export function SupportPaymentTimeline({ request }: {
  request: (url: string, init?: RequestInit) => Promise<Response>;
}) {
  const [reference, setReference] = useState("");
  const [timeline, setTimeline] = useState<PaymentTimeline | null>(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState("");

  async function lookup(event: FormEvent) {
    event.preventDefault();
    const trimmed = reference.trim();
    if (!trimmed) {
      setError("Enter a payment reference (e.g. PL-...).");
      return;
    }

    setLoading(true);
    setError("");
    setTimeline(null);
    try {
      const response = await request(`/api/support/payments/${encodeURIComponent(trimmed)}/timeline`);
      if (!response.ok) {
        const details = await response.json().catch(() => null) as { title?: string } | null;
        throw new Error(details?.title ?? `Lookup failed (${response.status}).`);
      }
      setTimeline(await response.json() as PaymentTimeline);
    } catch (issue) {
      setError(issue instanceof Error ? issue.message : "Could not load payment timeline.");
    } finally {
      setLoading(false);
    }
  }

  return (
    <section className="support-console" aria-labelledby="timeline-heading">
      <header>
        <div>
          <small>PAYLINK SUPPORT OPERATIONS</small>
          <h1 id="timeline-heading">Payment Timeline</h1>
        </div>
      </header>

      <form className="support-search" onSubmit={(e) => void lookup(e)}>
        <label>
          Payment Reference
          <input
            value={reference}
            onChange={(e) => setReference(e.target.value)}
            placeholder="PL-..."
            required
          />
        </label>
        <button type="submit" disabled={loading}>
          {loading ? "Searching..." : "Search"}
        </button>
      </form>

      {error && <p role="alert">{error}</p>}
      {!loading && !error && !timeline && (
        <p>Search by payment reference to inspect lifecycle transitions, ledger postings, receipts, and discrepancies.</p>
      )}

      {timeline && (
        <div>
          <div className="support-grid">
            <div className="support-card">
              <strong>Status</strong>
              <div>{stateLabels[timeline.state] ?? timeline.state}</div>
              <div>Channel: {timeline.channel}</div>
              {timeline.maskedRecipientPhone && <div>Buyer Phone: {timeline.maskedRecipientPhone}</div>}
            </div>
            <div className="support-card">
              <strong>Amounts ({timeline.currency})</strong>
              <div>Principal: {timeline.principal.toFixed(2)}</div>
              <div>Fee: {timeline.fee.toFixed(2)}</div>
              <div>Total: {timeline.total.toFixed(2)}</div>
              <div>Commission: {timeline.commission.toFixed(2)}</div>
            </div>
            <div className="support-card">
              <strong>Biller & Dates</strong>
              <div>Service: {timeline.billerCode} / {timeline.serviceCode}</div>
              <div>External Ref: {timeline.externalReference ?? "—"}</div>
              <div>Cairo Date: {timeline.businessDate}</div>
            </div>
          </div>

          <h2>State Transitions</h2>
          {timeline.transitions.length === 0 ? <p>No recorded transitions.</p> : (
            <table>
              <thead>
                <tr>
                  <th>From</th>
                  <th>To</th>
                  <th>Evidence Ref</th>
                  <th>Reason</th>
                  <th>UTC Time</th>
                </tr>
              </thead>
              <tbody>
                {timeline.transitions.map((t, i) => (
                  <tr key={`${t.evidenceReference}-${i}`}>
                    <td>{t.from}</td>
                    <td>{t.to}</td>
                    <td>{t.evidenceReference}</td>
                    <td>{t.reason}</td>
                    <td>{t.occurredAtUtc}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          )}

          <h2>Linked Ledger Postings</h2>
          {timeline.linkedPostings.length === 0 ? <p>No linked postings.</p> : (
            <table>
              <thead>
                <tr>
                  <th>Journal Ref</th>
                  <th>Account Bucket</th>
                  <th>Signed Amount</th>
                  <th>Posted UTC</th>
                </tr>
              </thead>
              <tbody>
                {timeline.linkedPostings.map((p, i) => (
                  <tr key={`${p.journalReference}-${p.bucket}-${i}`}>
                    <td>{p.journalReference}</td>
                    <td>{p.bucket}</td>
                    <td>{p.signedAmount.toFixed(2)} {timeline.currency}</td>
                    <td>{p.occurredAtUtc}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          )}

          <h2>Receipt Deliveries</h2>
          {timeline.receipts.length === 0 ? <p>No receipt deliveries recorded yet.</p> : (
            <table>
              <thead>
                <tr>
                  <th>Channel</th>
                  <th>Destination</th>
                  <th>Status</th>
                  <th>Attempts</th>
                </tr>
              </thead>
              <tbody>
                {timeline.receipts.map((r, i) => (
                  <tr key={`${r.channel}-${i}`}>
                    <td>{r.channel}</td>
                    <td>{r.maskedDestination}</td>
                    <td>{r.status}</td>
                    <td>{r.attempts}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          )}

          <h2>Discrepancies</h2>
          {timeline.openDiscrepancies.length === 0 ? <p>No discrepancies linked to this payment.</p> : (
            <table>
              <thead>
                <tr>
                  <th>Conflict Key</th>
                  <th>Type</th>
                  <th>Sources</th>
                  <th>Reason</th>
                  <th>Status</th>
                </tr>
              </thead>
              <tbody>
                {timeline.openDiscrepancies.map((d) => (
                  <tr key={d.conflictKey}>
                    <td>{d.conflictKey}</td>
                    <td>{d.conflictType}</td>
                    <td>{d.sourceReference}</td>
                    <td>{d.reason}</td>
                    <td>{d.status}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          )}
        </div>
      )}
    </section>
  );
}
