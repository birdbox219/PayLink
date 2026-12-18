import { useState, type FormEvent } from "react";
import { formatTimestamp } from "../../lib/money";
import "./support-screens.css";

type Transition = {
  from: string | number;
  to: string | number;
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
  channel: string | number;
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

const INT_TO_STATE: Record<number, string> = {
  0: "Initiated",
  1: "FundsHeld",
  2: "SentToBiller",
  3: "Unknown",
  4: "Completed",
  5: "Rejected",
  6: "Failed",
  7: "Refunded",
};

const INT_TO_CHANNEL: Record<number, string> = {
  0: "Direct",
  1: "RetailAgent",
};

function formatStateValue(value: string | number): string {
  return typeof value === "number" ? (INT_TO_STATE[value] ?? String(value)) : value;
}

function formatChannelValue(value: string | number): string {
  return typeof value === "number" ? (INT_TO_CHANNEL[value] ?? String(value)) : value;
}

const stateLabels: Record<string, string> = {
  Initiated: "Initiated",
  FundsHeld: "Processing — funds held (FundsHeld)",
  SentToBiller: "Processing — funds held (SentToBiller)",
  Unknown: "Processing — funds held (Unknown)",
  Completed: "Paid (Completed)",
  Rejected: "Declined Before Hold (Rejected)",
  Failed: "Refused — funds returned (Failed)",
  Refunded: "Refused — funds returned (Refunded)",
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
          <small>PAYMENT LOOKUP</small>
          <h2 id="timeline-heading">Payment Timeline</h2>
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
        <p>Search by payment reference (PL-...) to view every status change, wallet movement, receipt delivery, and any mismatch.</p>
      )}

      {timeline && (
        <div>
          <div className="support-grid">
            <div className="support-card">
              <strong>Status</strong>
              <div className="mono">{timeline.reference}</div>
              <div>{stateLabels[timeline.state] ?? timeline.state}</div>
              <div>Channel: {formatChannelValue(timeline.channel)}</div>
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
              <strong>Biller &amp; Dates</strong>
              <div>Service: {timeline.billerCode} / {timeline.serviceCode}</div>
              <div>External Ref: {timeline.externalReference ?? "—"}</div>
              <div>Cairo Date: {timeline.businessDate}</div>
            </div>
          </div>

          <h3>State Transitions</h3>
          {timeline.transitions.length === 0 ? <p>No recorded transitions.</p> : (
            <div className="table-wrapper" tabIndex={0} role="region" aria-label="Payment state transitions">
              <table>
                <thead>
                  <tr>
                    <th scope="col">From</th>
                    <th scope="col">To</th>
                    <th scope="col">Evidence Ref</th>
                    <th scope="col">Reason</th>
                    <th scope="col">UTC Time</th>
                  </tr>
                </thead>
                <tbody>
                  {timeline.transitions.map((t, i) => (
                    <tr key={`${t.evidenceReference}-${i}`}>
                      <td data-label="From">{formatStateValue(t.from)}</td>
                      <td data-label="To">{formatStateValue(t.to)}</td>
                      <td data-label="Evidence Ref">{t.evidenceReference}</td>
                      <td data-label="Reason">{t.reason}</td>
                      <td data-label="UTC Time">{formatTimestamp(t.occurredAtUtc)}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}

          <h3>Linked Ledger Postings</h3>
          {timeline.linkedPostings.length === 0 ? <p>No linked postings.</p> : (
            <div className="table-wrapper" tabIndex={0} role="region" aria-label="Linked ledger postings">
              <table>
                <thead>
                  <tr>
                    <th scope="col">Journal Ref</th>
                    <th scope="col">Account Bucket</th>
                    <th scope="col">Signed Amount</th>
                    <th scope="col">Posted UTC</th>
                  </tr>
                </thead>
                <tbody>
                  {timeline.linkedPostings.map((p, i) => (
                    <tr key={`${p.journalReference}-${p.bucket}-${i}`}>
                      <td data-label="Journal Ref">{p.journalReference}</td>
                      <td data-label="Account Bucket">{p.bucket}</td>
                      <td data-label="Signed Amount">{p.signedAmount.toFixed(2)} {timeline.currency}</td>
                      <td data-label="Posted UTC">{formatTimestamp(p.occurredAtUtc)}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}

          <h3>Receipt Deliveries</h3>
          {timeline.receipts.length === 0 ? <p>No receipt deliveries recorded yet.</p> : (
            <div className="table-wrapper" tabIndex={0} role="region" aria-label="Receipt deliveries">
              <table>
                <thead>
                  <tr>
                    <th scope="col">Channel</th>
                    <th scope="col">Destination</th>
                    <th scope="col">Status</th>
                    <th scope="col">Attempts</th>
                  </tr>
                </thead>
                <tbody>
                  {timeline.receipts.map((r, i) => (
                    <tr key={`${r.channel}-${i}`}>
                      <td data-label="Channel">{r.channel}</td>
                      <td data-label="Destination">{r.maskedDestination}</td>
                      <td data-label="Status">{r.status}</td>
                      <td data-label="Attempts">{r.attempts}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}

          <h3>Discrepancies</h3>
          {timeline.openDiscrepancies.length === 0 ? <p>No discrepancies linked to this payment.</p> : (
            <div className="table-wrapper" tabIndex={0} role="region" aria-label="Linked discrepancies">
              <table>
                <thead>
                  <tr>
                    <th scope="col">Conflict Key</th>
                    <th scope="col">Type</th>
                    <th scope="col">Sources</th>
                    <th scope="col">Reason</th>
                    <th scope="col">Status</th>
                  </tr>
                </thead>
                <tbody>
                  {timeline.openDiscrepancies.map((d) => (
                    <tr key={d.conflictKey}>
                      <td data-label="Conflict Key">{d.conflictKey}</td>
                      <td data-label="Type">{d.conflictType}</td>
                      <td data-label="Sources">{d.sourceReference}</td>
                      <td data-label="Reason">{d.reason}</td>
                      <td data-label="Status">{d.status}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </div>
      )}
    </section>
  );
}
