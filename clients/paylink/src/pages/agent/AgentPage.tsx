import { FloatAdjustments } from "./FloatAdjustments";
import { useEffect, useRef, useState, type FormEvent } from "react";
import { BillInquiryFlow } from "../../components/BillInquiryFlow";
import { ConfirmDialog } from "../../components/ConfirmDialog";
import { useLiveAnnouncer } from "../../components/LiveAnnouncer";
import { StatusBadge } from "../../components/StatusBadge";
import { apiJson, paymentPage } from "../../lib/apiClient";
import { useAccessibleForm } from "../../lib/formA11y";
import { clearPendingKey, fundingScope, getOrCreatePendingKey } from "../../lib/idempotency";
import { formatEgp, isValidEgpString } from "../../lib/money";
import type { AgentCashInCreatedResponse, AuthSession, PaymentResponse, WalletResponse } from "../../lib/types";

type AgentMode = "cash-in" | "bill-sale";

export function AgentPage({ session }: { session: AuthSession }) {
  const { announcePolite, announceAssertive } = useLiveAnnouncer();
  const cashInFormRef = useRef<HTMLFormElement | null>(null);
  useAccessibleForm(cashInFormRef);

  const [mode, setMode] = useState<AgentMode>("cash-in");
  const [floatWallet, setFloatWallet] = useState<WalletResponse | null>(null);
  const [sales, setSales] = useState<PaymentResponse[]>([]);
  const [selectedRef, setSelectedRef] = useState<string | null>(null);

  // Cash-in form state
  const [customerPhone, setCustomerPhone] = useState("");
  const [cashAmount, setCashAmount] = useState("");
  const [confirmCashInOpen, setConfirmCashInOpen] = useState(false);
  const [cashInReceipt, setCashInReceipt] = useState<AgentCashInCreatedResponse | null>(null);

  const [loading, setLoading] = useState(true);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [notice, setNotice] = useState("");

  const [cursor, setCursor] = useState<string | null>(null);
  const [pageError, setPageError] = useState(false);
  async function loadAgentState(after?: string) {
    setLoading(true);
    try {
      const [wallet, payments] = await Promise.all([
        apiJson<WalletResponse>("/api/wallets/me"),
        paymentPage(after),
      ]);
      setFloatWallet(wallet);
      setCursor(payments.next);
      setPageError(false);
      setSales(previous => after
        ? [...previous, ...payments.rows.filter(row => !previous.some(old => old.paymentId === row.paymentId))]
        : payments.rows);
    } catch (err: unknown) {
      setPageError(true);
      setError(err instanceof Error ? err.message : "Could not load agent float or sales.");
    } finally {
      setLoading(false);
    }
  }

  useEffect(() => {
    void loadAgentState();
  }, [session.userId]);

  function openCashInConfirm(event: FormEvent) {
    event.preventDefault();
    setError("");
    setNotice("");
    if (!customerPhone.trim()) {
      setError("Enter the customer's Egyptian mobile number.");
      return;
    }
    if (!isValidEgpString(cashAmount)) {
      setError("Enter a valid positive EGP amount (max 2 decimals).");
      return;
    }
    setConfirmCashInOpen(true);
  }

  async function submitCashIn() {
    setBusy(true);
    setError("");
    setNotice("");
    const scope = await fundingScope("agent-cash", cashAmount.trim(), customerPhone.trim());
    const key = getOrCreatePendingKey(scope);
    try {
      const created = await apiJson<AgentCashInCreatedResponse>("/api/wallets/topup/agent-cash", {
        method: "POST",
        headers: {
          "Content-Type": "application/json",
          "Idempotency-Key": key,
        },
        body: JSON.stringify({
          customerPhone: customerPhone.trim(),
          amount: cashAmount.trim(),
          currency: "EGP",
        }),
      });
      clearPendingKey(scope);
      setConfirmCashInOpen(false);
      setCashInReceipt(created);
      setCustomerPhone("");
      setCashAmount("");
      const msg = `Cash-in ${created.reference} confirmed (${formatEgp(created.amount, created.currency)}, commission ${formatEgp(created.commission, created.currency)}).`;
      setNotice(msg);
      announcePolite(msg);
      await loadAgentState();
    } catch (err: unknown) {
      setConfirmCashInOpen(false);
      const msg = err instanceof Error ? err.message : "Agent cash-in failed.";
      setError(msg);
      announceAssertive(msg);
    } finally {
      setBusy(false);
    }
  }

  return (
    <div>
      <header className="page-hero">
        <span className="eyebrow">Retail Shop Agent Console</span>
        <h1>Agent Float &amp; Walk-In Operations</h1>
        <p className="muted">
          Choose explicitly between <strong>Customer Cash-In</strong> (wallet funding, zero commission) and{" "}
          <strong>Walk-In Bill Sale</strong> (paid from your float, earns commission upon biller completion).
        </p>
      </header>

      {error && (
        <div role="alert" className="banner banner-error">
          {error}
        </div>
      )}
      {notice && (
        <div role="status" className="banner banner-status">
          {notice}
        </div>
      )}

      {loading && !floatWallet ? (
        <p aria-busy="true">Loading agent float balance...</p>
      ) : (
        floatWallet && (
          <section className="balance-grid" aria-label="Agent float balances">
            <div className="balance-card available">
              <div className="balance-label">Available Agent Float</div>
              <div className="balance-value" data-testid="agent-available-float">
                {formatEgp(floatWallet.availableBalance, floatWallet.currency)}
              </div>
              <p className="muted" style={{ marginBottom: 0 }}>
                Spendable float for customer cash-ins and retail bill sales.
              </p>
            </div>
            <div className="balance-card held">
              <div className="balance-label">Held Float (Processing — Funds Held)</div>
              <div className="balance-value" data-testid="agent-held-float">
                {formatEgp(floatWallet.heldBalance, floatWallet.currency)}
              </div>
              <p className="muted" style={{ marginBottom: 0 }}>
                Reserved for in-flight retail bill sales awaiting confirmation.
              </p>
            </div>
          </section>
        )
      )}

      <div className="tab-bar" role="tablist" aria-label="Agent operation mode">
        <button
          type="button"
          role="tab"
          aria-selected={mode === "cash-in"}
          className="tab-btn"
          onClick={() => setMode("cash-in")}
        >
          1. Agent Cash-In (Fund Customer Wallet)
        </button>
        <button
          type="button"
          role="tab"
          aria-selected={mode === "bill-sale"}
          className="tab-btn"
          onClick={() => setMode("bill-sale")}
        >
          2. Agent Bill-Sale (Walk-In Buyer)
        </button>
      </div>

      {mode === "cash-in" && (
        <section className="card" aria-labelledby="cash-in-heading">
          <span className="eyebrow">Wallet Funding · Zero Commission</span>
          <h2 id="cash-in-heading">Agent Cash-In to Customer Wallet</h2>
          <form ref={cashInFormRef} className="form-stack" onSubmit={openCashInConfirm}>
            <div className="field">
              <label htmlFor="cashin-phone">Customer Mobile Phone</label>
              <span id="cashin-phone-hint" className="field-hint">
                Registered Egyptian mobile number of the customer receiving funds (e.g. 01012345678).
              </span>
              <input
                id="cashin-phone"
                name="customerPhone"
                type="tel"
                inputMode="tel"
                required
                aria-describedby="cashin-phone-hint"
                data-error="cashin-phone-err"
                value={customerPhone}
                onChange={(e) => setCustomerPhone(e.target.value)}
              />
              <span id="cashin-phone-err" className="field-error">
                Enter the customer&apos;s mobile phone.
              </span>
            </div>

            <div className="field">
              <label htmlFor="cashin-amount">Cash-In Amount (EGP)</label>
              <span id="cashin-amt-hint" className="field-hint">
                Positive EGP amount (max 2 decimals). Transfers atomically from your float.
              </span>
              <input
                id="cashin-amount"
                name="amount"
                type="text"
                inputMode="decimal"
                pattern="^\d+(\.\d{1,2})?$"
                required
                aria-describedby="cashin-amt-hint"
                data-error="cashin-amt-err"
                value={cashAmount}
                onChange={(e) => setCashAmount(e.target.value)}
              />
              <span id="cashin-amt-err" className="field-error">
                Enter a valid positive EGP amount (max 2 decimals).
              </span>
            </div>

            <div className="button-row">
              <button type="submit" className="btn btn-primary" disabled={busy}>
                Transfer Cash-In
              </button>
            </div>
          </form>

          {cashInReceipt && (
            <div className="banner banner-status" style={{ marginTop: "1rem" }}>
              Cash-In <span className="mono">{cashInReceipt.reference}</span> confirmed · Amount:{" "}
              <span className="egp-amount">{formatEgp(cashInReceipt.amount, cashInReceipt.currency)}</span> · Commission:{" "}
              <span className="egp-amount">{formatEgp(cashInReceipt.commission, cashInReceipt.currency)}</span>
            </div>
          )}
        </section>
      )}

      {mode === "bill-sale" && (
        <BillInquiryFlow
          channel="RetailAgent"
          initialReference={selectedRef}
          onPaymentSettled={() => void loadAgentState()}
        />
      )}

      <FloatAdjustments />

      <section className="card" aria-labelledby="agent-sales-h">
        <div className="button-row" style={{ justifyContent: "space-between", marginBottom: "0.75rem" }}>
          <h2 id="agent-sales-h" style={{ margin: 0 }}>
            Agent Bill-Sale History &amp; Commissions
          </h2>
          <button type="button" className="btn" onClick={() => void loadAgentState()} disabled={loading}>
            Refresh
          </button>
        </div>

        {sales.length === 0 ? (
          <p className="muted">No retail bill sales recorded yet.</p>
        ) : (
          <div className="table-wrapper" tabIndex={0} role="region" aria-label="Agent bill sales">
            <table>
              <thead>
                <tr>
                  <th scope="col">Reference</th>
                  <th scope="col">Status</th>
                  <th scope="col">Total</th>
                  <th scope="col">Commission</th>
                  <th scope="col">Action</th>
                </tr>
              </thead>
              <tbody>
                {sales.map((item) => (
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
                    <td data-label="Commission" className="egp-amount">
                      {formatEgp(item.commission, item.currency)}
                    </td>
                    <td data-label="Action">
                      <button
                        type="button"
                        className="btn btn-secondary"
                        onClick={() => {
                          setMode("bill-sale");
                          setSelectedRef(item.reference);
                        }}
                      >
                        Inspect / Cash Return
                      </button>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
        {pageError && <p role="alert">Could not update history. Please retry.</p>}
        {cursor && <button type="button" className="btn btn-secondary" onClick={() => void loadAgentState(cursor)}>Load older payments</button>}
      </section>

      <ConfirmDialog
        open={confirmCashInOpen}
        title="Confirm Agent Cash-In"
        confirmLabel={`Send ${formatEgp(cashAmount || "0.00")}`}
        busy={busy}
        onCancel={() => setConfirmCashInOpen(false)}
        onConfirm={() => void submitCashIn()}
      >
        <p>
          Transfer <strong className="egp-amount">{formatEgp(cashAmount || "0.00")}</strong> from your Agent Float to
          customer phone <strong>{customerPhone}</strong>?
        </p>
      </ConfirmDialog>
    </div>
  );
}
