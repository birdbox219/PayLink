import { useEffect, useState } from "react";
import { BillInquiryFlow } from "../../components/BillInquiryFlow";
import { StatusBadge } from "../../components/StatusBadge";
import { paymentPage } from "../../lib/apiClient";
import { getRememberedPayments, type RememberedPayment } from "../../lib/idempotency";
import { formatEgp } from "../../lib/money";
import type { AuthSession, PaymentResponse } from "../../lib/types";

export function PayBillPage({ session: _session }: { session: AuthSession }) {
  const [selectedRef, setSelectedRef] = useState<string | null>(null);
  const [history, setHistory] = useState<PaymentResponse[]>([]);
  const [remembered, setRemembered] = useState<RememberedPayment[]>(() => getRememberedPayments());
  const [loadingHistory, setLoadingHistory] = useState(true);

  const [cursor, setCursor] = useState<string | null>(null);
  const [pageError, setPageError] = useState(false);
  async function loadHistory(after?: string) {
    setLoadingHistory(true);
    try {
      const payments = await paymentPage(after);
      setCursor(payments.next);
      setPageError(false);
      setHistory(previous => after
        ? [...previous, ...payments.rows.filter(row => !previous.some(old => old.paymentId === row.paymentId))]
        : payments.rows);
      setRemembered(getRememberedPayments());
    } catch {
      setPageError(true);
      // Keep local remembered references even if history refresh hits a transient issue
      setRemembered(getRememberedPayments());
    } finally {
      setLoadingHistory(false);
    }
  }

  useEffect(() => {
    void loadHistory();
  }, []);

  const missingLocally = remembered.filter(
    (r) => r.channel === "Direct" && !history.some((h) => h.reference === r.reference),
  );

  return (
    <div>
      <header className="page-hero">
        <span className="eyebrow">Direct Customer Payment</span>
        <h1>Pay a Bill</h1>
        <p className="muted">
          Inquire first to receive a server-priced quote, then confirm to hold funds and dispatch to the biller.
        </p>
      </header>

      <BillInquiryFlow
        channel="Direct"
        initialReference={selectedRef}
        onPaymentSettled={() => void loadHistory()}
      />

      <section className="card" aria-labelledby="recent-payments-h">
        <div className="button-row" style={{ justifyContent: "space-between", marginBottom: "0.75rem" }}>
          <h2 id="recent-payments-h" style={{ margin: 0 }}>
            Recent Payments &amp; Recovery
          </h2>
          <button type="button" className="btn" onClick={() => void loadHistory()} disabled={loadingHistory}>
            Refresh History
          </button>
        </div>

        {missingLocally.length > 0 && (
          <div className="banner banner-info">
            Recovered local pending reference(s):{" "}
            {missingLocally.map((item) => (
              <button
                key={item.reference}
                type="button"
                className="btn"
                style={{ marginInlineStart: "0.5rem" }}
                onClick={() => setSelectedRef(item.reference)}
              >
                Check {item.reference}
              </button>
            ))}
          </div>
        )}

        {loadingHistory ? (
          <p aria-busy="true">Loading payment history...</p>
        ) : history.length === 0 ? (
          <p className="muted">No bill payments recorded yet.</p>
        ) : (
          <div className="table-wrapper" tabIndex={0} role="region" aria-label="Payment history">
            <table>
              <thead>
                <tr>
                  <th scope="col">Reference</th>
                  <th scope="col">Status</th>
                  <th scope="col">Total</th>
                  <th scope="col">Cairo Date</th>
                  <th scope="col">Action</th>
                </tr>
              </thead>
              <tbody>
                {history.map((item) => (
                  <tr key={item.paymentId}>
                    <td data-label="Reference" className="mono">
                      {item.reference}
                    </td>
                    <td data-label="Status">
                      <StatusBadge state={item.state} />
                    </td>
                    <td data-label="Total" className="egp-amount">
                      {formatEgp(item.total, item.currency)}
                    </td>
                    <td data-label="Cairo Date">{item.businessDate}</td>
                    <td data-label="Action">
                      <button
                        type="button"
                        className="btn btn-secondary"
                        onClick={() => setSelectedRef(item.reference)}
                      >
                        Inspect / Receipt
                      </button>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
        {pageError && <p role="alert">Could not update history. Please retry.</p>}
        {cursor && <button type="button" className="btn btn-secondary" onClick={() => void loadHistory(cursor)}>Load older payments</button>}
      </section>
    </div>
  );
}
