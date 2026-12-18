import { useEffect, useId, useRef, useState, type FormEvent } from "react";
import { apiJson } from "../lib/apiClient";
import { ApiError } from "../lib/errors";
import { useAccessibleForm } from "../lib/formA11y";
import { clearPendingKey, getOrCreatePendingKey, rememberPaymentReference } from "../lib/idempotency";
import { compareEgpStrings, formatEgp, isValidEgpString } from "../lib/money";
import { describePaymentState } from "../lib/paymentLabels";
import type {
  BillInquiryRequest,
  BillInquiryResponse,
  CatalogBiller,
  CatalogServiceResponse,
  DisputeView,
  PaymentCreationResponse,
  PaymentResponse,
} from "../lib/types";
import { ConfirmDialog } from "./ConfirmDialog";
import { useLiveAnnouncer } from "./LiveAnnouncer";
import { StatusBadge } from "./StatusBadge";

type BillInquiryFlowProps = {
  channel: "Direct" | "RetailAgent";
  initialReference?: string | null;
  onPaymentSettled?: () => void;
};

function formatCountdown(expiresAtUtc: string, nowMs: number): { label: string; expired: boolean } {
  const targetMs = Date.parse(expiresAtUtc);
  if (Number.isNaN(targetMs)) return { label: "Unknown", expired: false };
  const remainingSec = Math.max(0, Math.floor((targetMs - nowMs) / 1000));
  if (remainingSec <= 0) return { label: "Expired — re-inquire required", expired: true };
  const mins = Math.floor(remainingSec / 60);
  const secs = remainingSec % 60;
  return { label: `${mins}:${String(secs).padStart(2, "0")}`, expired: false };
}

export function BillInquiryFlow({ channel, initialReference, onPaymentSettled }: BillInquiryFlowProps) {
  const { announcePolite, announceAssertive } = useLiveAnnouncer();
  const inquiryFormRef = useRef<HTMLFormElement | null>(null);
  useAccessibleForm(inquiryFormRef);

  const [billers, setBillers] = useState<CatalogBiller[]>([]);
  const [selectedBiller, setSelectedBiller] = useState("");
  const [services, setServices] = useState<CatalogServiceResponse[]>([]);
  const [selectedServiceCode, setSelectedServiceCode] = useState("");
  const [fieldValues, setFieldValues] = useState<Record<string, string>>({});
  const [declaredPrincipal, setDeclaredPrincipal] = useState("");
  const [buyerPhone, setBuyerPhone] = useState("");

  const [quote, setQuote] = useState<BillInquiryResponse | null>(null);
  const [nowMs, setNowMs] = useState(() => Date.now());
  const [confirmOpen, setConfirmOpen] = useState(false);
  const [idempotencyKey, setIdempotencyKey] = useState("");

  const [activePayment, setActivePayment] = useState<PaymentResponse | null>(null);
  const receiptRef = useRef<string | null>(null);
  const [disputes, setDisputes] = useState<DisputeView[]>([]);
  const [refundReason, setRefundReason] = useState("");
  const [cashReturnRef, setCashReturnRef] = useState("");

  const [loadingCatalog, setLoadingCatalog] = useState(true);
  const [inquiring, setInquiring] = useState(false);
  const [submittingPayment, setSubmittingPayment] = useState(false);
  const [submittingRefund, setSubmittingRefund] = useState(false);
  const [error, setError] = useState("");
  const [notice, setNotice] = useState("");

  const titleId = useId();
  const step = activePayment ? 4 : quote ? 3 : selectedServiceCode ? 2 : 1;

  // Load active billers
  useEffect(() => {
    let active = true;
    setLoadingCatalog(true);
    apiJson<CatalogBiller[]>("/api/billers")
      .then((rows) => {
        if (!active) return;
        setBillers(rows);
        if (rows.length > 0) {
          setSelectedBiller((prev) => prev || rows[0].code);
        }
      })
      .catch((err: unknown) => {
        if (!active) return;
        setError(err instanceof Error ? err.message : "Could not load billers.");
      })
      .finally(() => {
        if (active) setLoadingCatalog(false);
      });
    return () => {
      active = false;
    };
  }, []);

  // Load active services for selected biller
  useEffect(() => {
    if (!selectedBiller) return;
    let active = true;
    setServices([]);
    setSelectedServiceCode("");
    setQuote(null);
    apiJson<CatalogServiceResponse[]>(`/api/billers/${encodeURIComponent(selectedBiller)}/services`)
      .then((rows) => {
        if (!active) return;
        setServices(rows);
        if (rows.length > 0) {
          setSelectedServiceCode(rows[0].code);
          const defaults: Record<string, string> = {};
          rows[0].definition.fields.forEach((f) => {
            defaults[f.name] = "";
          });
          setFieldValues(defaults);
        }
      })
      .catch((err: unknown) => {
        if (!active) return;
        setError(err instanceof Error ? err.message : "Could not load services.");
      });
    return () => {
      active = false;
    };
  }, [selectedBiller]);

  const currentService = services.find((svc) => svc.code === selectedServiceCode) ?? null;

  // Update live quote expiry countdown
  useEffect(() => {
    if (!quote) return;
    const timer = window.setInterval(() => setNowMs(Date.now()), 1000);
    return () => window.clearInterval(timer);
  }, [quote]);

  // Load initial payment reference if requested (disconnect recovery)
  useEffect(() => {
    if (!initialReference) return;
    void loadPaymentStatus(initialReference);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [initialReference]);

  // Poll non-terminal payment status
  useEffect(() => {
    if (!activePayment) return;
    const presentation = describePaymentState(activePayment.state);
    if (presentation.isTerminal) {
      onPaymentSettled?.();
      return;
    }

    const timer = window.setInterval(() => {
      void loadPaymentStatus(activePayment.reference, true);
    }, 2500);
    return () => window.clearInterval(timer);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [activePayment?.reference, activePayment?.state]);

  async function loadPaymentStatus(reference: string, silent = false) {
    if (silent && receiptRef.current !== reference) return;
    if (receiptRef.current !== reference) {
      receiptRef.current = reference;
      setDisputes([]);
      setRefundReason("");
      setCashReturnRef("");
      setActivePayment(null);
    }
    try {
      const payment = await apiJson<PaymentResponse>(`/api/payments/${encodeURIComponent(reference)}`);
      if (receiptRef.current !== reference) return;
      setActivePayment(payment);
      const info = describePaymentState(payment.state);
      if (!silent || info.isTerminal) {
        announcePolite(`Payment ${payment.reference} status: ${info.label}`);
      }
      if (payment.state === "Completed") {
        await loadRefundRequests(payment.reference);
      }
    } catch (err: unknown) {
      if (!silent) {
        setError(err instanceof Error ? err.message : "Could not fetch payment status.");
      }
    }
  }

  async function loadRefundRequests(reference: string) {
    try {
      const rows = await apiJson<DisputeView[]>(`/api/payments/${encodeURIComponent(reference)}/refund-requests`);
      if (receiptRef.current === reference) setDisputes(rows);
    } catch {
      if (receiptRef.current === reference) setError("Cannot load refund history. Refresh status before requesting a refund.");
    }
  }

  function handleServiceChange(code: string) {
    setSelectedServiceCode(code);
    setQuote(null);
    setDeclaredPrincipal("");
    setError("");
    const svc = services.find((item) => item.code === code);
    const defaults: Record<string, string> = {};
    svc?.definition.fields.forEach((f) => {
      defaults[f.name] = "";
    });
    setFieldValues(defaults);
  }

  async function handleInquire(event: FormEvent) {
    event.preventDefault();
    if (!currentService) return;
    setError("");
    setNotice("");

    const primaryField = currentService.definition.fields[0];
    const accountReference = primaryField ? (fieldValues[primaryField.name] ?? "").trim() : "";
    if (!accountReference) {
      const msg = "Enter the required account or meter reference.";
      setError(msg);
      announceAssertive(msg);
      return;
    }

    const requiresDeclared = currentService.definition.inquiryMode !== "live";
    if (requiresDeclared) {
      if (!isValidEgpString(declaredPrincipal)) {
        const msg = "Enter a valid positive EGP amount with at most 2 decimals.";
        setError(msg);
        announceAssertive(msg);
        return;
      }
      if (
        compareEgpStrings(declaredPrincipal, currentService.definition.minimum) < 0 ||
        compareEgpStrings(declaredPrincipal, currentService.definition.maximum) > 0
      ) {
        const msg = `Amount must be between ${currentService.definition.minimum} and ${currentService.definition.maximum} EGP.`;
        setError(msg);
        announceAssertive(msg);
        return;
      }
    }

    setInquiring(true);
    try {
      const payload: BillInquiryRequest = {
        billerCode: selectedBiller,
        serviceCode: currentService.code,
        accountReference,
        ...(requiresDeclared || declaredPrincipal.trim()
          ? { declaredPrincipal: declaredPrincipal.trim() }
          : {}),
      };
      const result = await apiJson<BillInquiryResponse>("/api/bills/inquire", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(payload),
      });
      receiptRef.current = null;
      setDisputes([]);
      setQuote(result);
      setNowMs(Date.now());
      setActivePayment(null);
      setDisputes([]);
      const key = getOrCreatePendingKey(`pay:${result.quoteId}`);
      setIdempotencyKey(key);
      announcePolite(`Quote ready: total ${formatEgp(result.total, result.currency)}.`);
    } catch (err: unknown) {
      const msg = err instanceof Error ? err.message : "Bill inquiry failed.";
      setError(msg);
      announceAssertive(msg);
    } finally {
      setInquiring(false);
    }
  }

  function openConfirmation() {
    if (!quote || submittingPayment) return;
    if (formatCountdown(quote.expiresAtUtc, Date.now()).expired) {
      const msg = "This quote has expired. Request a new quote before confirming payment.";
      setError(msg);
      announceAssertive(msg);
      return;
    }
    if (channel === "RetailAgent" && !buyerPhone.trim()) {
      const msg = "Enter the walk-in buyer's Egyptian mobile number before confirming.";
      setError(msg);
      announceAssertive(msg);
      return;
    }
    const key = getOrCreatePendingKey(`pay:${quote.quoteId}`);
    setIdempotencyKey(key);
    setConfirmOpen(true);
  }

  async function confirmAndPay() {
    if (!quote || submittingPayment) return;
    setSubmittingPayment(true);
    setError("");
    setNotice("");

    const key = idempotencyKey || getOrCreatePendingKey(`pay:${quote.quoteId}`);
    const endpoint = channel === "RetailAgent" ? "/api/agent/payments" : "/api/payments";

    try {
      const created = await apiJson<PaymentCreationResponse>(endpoint, {
        method: "POST",
        headers: {
          "Content-Type": "application/json",
          "Idempotency-Key": key,
        },
        body: JSON.stringify({
          quoteId: quote.quoteId,
          authorizedTotal: quote.total,
          currency: quote.currency,
          ...(channel === "RetailAgent" ? { buyerPhone: buyerPhone.trim() } : {}),
        }),
      });

      clearPendingKey(`pay:${quote.quoteId}`);
      setQuote(null);
      rememberPaymentReference({
        reference: created.reference,
        billerCode: quote.billerCode,
        serviceCode: quote.serviceCode,
        total: quote.total,
        channel,
      });

      setConfirmOpen(false);
      setNotice(`Payment ${created.reference} submitted (${describePaymentState(created.state).label}).`);
      announcePolite(`Payment ${created.reference} submitted: Processing — funds held.`);
      await loadPaymentStatus(created.reference);
    } catch (err: unknown) {
      setConfirmOpen(false);
      if (err instanceof ApiError && err.reference) {
        rememberPaymentReference({
          reference: err.reference,
          billerCode: quote.billerCode,
          serviceCode: quote.serviceCode,
          total: quote.total,
          channel,
        });
        await loadPaymentStatus(err.reference);
      }
      const invalidQuote = err instanceof ApiError && !err.reference &&
        ["Expired", "ServiceDisabled", "PriceConsentMismatch", "price_changed", "quote_not_found"].includes(err.code ?? "");
      if (invalidQuote) {
        clearPendingKey(`pay:${quote.quoteId}`);
        setQuote(null);
        setIdempotencyKey("");
      }
      const msg = invalidQuote ? "This quote is no longer valid. Check the service and request a new quote."
        : err instanceof Error ? err.message : "Payment authorization failed.";
      setError(msg);
      announceAssertive(msg);
    } finally {
      setSubmittingPayment(false);
    }
  }

  async function handleRefundRequest(event: FormEvent) {
    event.preventDefault();
    if (!activePayment || !refundReason.trim()) return;
    setSubmittingRefund(true);
    setError("");
    setNotice("");

    const scope = `refund:${activePayment.reference}`;
    const key = getOrCreatePendingKey(scope);
    try {
      const created = await apiJson<DisputeView>(
        `/api/payments/${encodeURIComponent(activePayment.reference)}/refund-requests`,
        {
          method: "POST",
          headers: {
            "Content-Type": "application/json",
            "Idempotency-Key": key,
          },
          body: JSON.stringify({ reason: refundReason.trim() }),
        },
      );
      clearPendingKey(scope);
      setDisputes((prev) => [created, ...prev.filter((d) => d.disputeId !== created.disputeId)]);
      setRefundReason("");
      const msg = `Refund dispute ${created.disputeId} submitted (${created.status}).`;
      setNotice(msg);
      announcePolite(msg);
    } catch (err: unknown) {
      const msg = err instanceof Error ? err.message : "Could not submit refund request.";
      setError(msg);
      announceAssertive(msg);
    } finally {
      setSubmittingRefund(false);
    }
  }

  async function handleCashReturn(disputeId: string) {
    if (!cashReturnRef.trim()) {
      setError("Enter a cash-return receipt reference for the walk-in buyer.");
      return;
    }
    setSubmittingRefund(true);
    setError("");
    const scope = `cash-return:${disputeId}`;
    const key = getOrCreatePendingKey(scope);
    try {
      const updated = await apiJson<DisputeView>(
        `/api/agent/refund-requests/${encodeURIComponent(disputeId)}/cash-return`,
        {
          method: "POST",
          headers: {
            "Content-Type": "application/json",
            "Idempotency-Key": key,
          },
          body: JSON.stringify({ cashReturnReference: cashReturnRef.trim() }),
        },
      );
      clearPendingKey(scope);
      setDisputes((prev) => prev.map((d) => (d.disputeId === updated.disputeId ? updated : d)));
      setCashReturnRef("");
      const msg = `Cash return confirmed for dispute ${updated.disputeId}.`;
      setNotice(msg);
      announcePolite(msg);
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : "Cash-return confirmation failed.");
    } finally {
      setSubmittingRefund(false);
    }
  }

  const countdown = quote ? formatCountdown(quote.expiresAtUtc, nowMs) : null;

  return (
    <section className="card" aria-labelledby={titleId}>
      <span className="eyebrow">{channel === "RetailAgent" ? "Walk-In Customer Sale" : "Bill Payment"}</span>
      <h2 id={titleId}>{channel === "RetailAgent" ? "Pay a Bill for a Walk-In Buyer" : "Choose a Biller & Check Your Bill"}</h2>

      <nav className="step-nav" aria-label="Payment progress">
        <ol>
          <li className={`step-item${step > 1 ? " done" : ""}`} aria-current={step === 1 ? "step" : undefined}>
            1. Pick Biller
          </li>
          <li className={`step-item${step > 2 ? " done" : ""}`} aria-current={step === 2 ? "step" : undefined}>
            2. Enter Details
          </li>
          <li className={`step-item${step > 3 ? " done" : ""}`} aria-current={step === 3 ? "step" : undefined}>
            3. Review Price
          </li>
          <li className="step-item" aria-current={step === 4 ? "step" : undefined}>
            4. Receipt
          </li>
        </ol>
      </nav>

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

      {loadingCatalog ? (
        <p aria-busy="true">Loading active biller catalog...</p>
      ) : billers.length === 0 ? (
        <p className="muted">No active billers are currently available.</p>
      ) : (
        <form ref={inquiryFormRef} className="form-stack" onSubmit={(e) => void handleInquire(e)}>
          <div className="grid-2">
            <div className="field">
              <label htmlFor={`biller-${channel}`}>Biller</label>
              <select
                id={`biller-${channel}`}
                value={selectedBiller}
                onChange={(e) => setSelectedBiller(e.target.value)}
              >
                {billers.map((biller) => (
                  <option key={biller.code} value={biller.code}>
                    {biller.name}
                  </option>
                ))}
              </select>
            </div>

            <div className="field">
              <label htmlFor={`service-${channel}`}>Service</label>
              <select
                id={`service-${channel}`}
                value={selectedServiceCode}
                onChange={(e) => handleServiceChange(e.target.value)}
              >
                {services.map((svc) => (
                  <option key={svc.code} value={svc.code}>
                    {svc.definition.name}
                  </option>
                ))}
              </select>
            </div>
          </div>

          {currentService && (
            <>
              <div className="banner banner-info">
                {currentService.definition.inquiryMode === "live"
                  ? "Live bill lookup — we fetch your exact bill amount due from the provider."
                  : currentService.definition.inquiryMode === "declared"
                    ? "Custom amount — enter the amount you want to pay below."
                    : "Daily batch biller — settled in the nightly provider file."}{" "}
                Limit:{" "}
                <span className="egp-amount">{formatEgp(currentService.definition.minimum)}</span> –{" "}
                <span className="egp-amount">{formatEgp(currentService.definition.maximum)}</span>
              </div>

              {currentService.definition.fields.map((field) => {
                const inputId = `field-${channel}-${currentService.code}-${field.name}`;
                const errorId = `${inputId}-err`;
                const inputType = field.type === "phone" ? "tel" : "text";
                const inputMode = field.type === "phone" ? "tel" : field.type === "decimal" ? "decimal" : "text";
                const pattern = field.type === "decimal" ? "^\\d+(\\.\\d{1,2})?$" : undefined;
                const displayField = field.name.replace(/_/g, " ").replace(/\b\w/g, (ch) => ch.toUpperCase());

                return (
                  <div className="field" key={field.name}>
                    <label htmlFor={inputId}>
                      {displayField} {field.required ? "*" : "(optional)"}
                    </label>
                    <span className="field-hint">
                      {field.type === "phone"
                        ? "Egyptian mobile number, e.g. 01012345678"
                        : field.type === "decimal"
                          ? "Amount in EGP (up to 2 decimal places)"
                          : "Enter the exact meter or account number (e.g. METER-001 or WATER-001)"}
                    </span>
                    <input
                      id={inputId}
                      name={field.name}
                      type={inputType}
                      inputMode={inputMode}
                      pattern={pattern}
                      required={field.required}
                      value={fieldValues[field.name] ?? ""}
                      data-error={errorId}
                      onChange={(e) =>
                        setFieldValues((prev) => ({
                          ...prev,
                          [field.name]: e.target.value,
                        }))
                      }
                    />
                    <span id={errorId} className="field-error">
                      Please enter a valid {displayField.toLowerCase()}.
                    </span>
                  </div>
                );
              })}

              {currentService.definition.inquiryMode !== "live" && (
                <div className="field">
                  <label htmlFor={`principal-${channel}`}>Payment Amount (EGP) *</label>
                  <span id={`principal-hint-${channel}`} className="field-hint">
                    Enter between {currentService.definition.minimum} and {currentService.definition.maximum} EGP (up to 2 decimal places).
                  </span>
                  <input
                    id={`principal-${channel}`}
                    name="declaredPrincipal"
                    type="text"
                    inputMode="decimal"
                    pattern="^\d+(\.\d{1,2})?$"
                    required
                    aria-describedby={`principal-hint-${channel}`}
                    data-error={`principal-err-${channel}`}
                    value={declaredPrincipal}
                    onChange={(e) => setDeclaredPrincipal(e.target.value)}
                  />
                  <span id={`principal-err-${channel}`} className="field-error">
                    Enter an EGP amount with at most 2 decimal places.
                  </span>
                </div>
              )}

              <div className="button-row">
                <button type="submit" className="btn btn-primary" disabled={inquiring}>
                  {inquiring ? "Checking bill..." : "Check Bill & Fee"}
                </button>
              </div>
            </>
          )}
        </form>
      )}

      {quote && (
        <section className="card card-accent" style={{ marginTop: "1.25rem" }} aria-labelledby={`quote-h-${channel}`}>
          <span className="eyebrow">Price Summary</span>
          <h3 id={`quote-h-${channel}`}>Review Your Total Before Paying</h3>

          <dl className="dl-grid">
            <dt>Account / Meter</dt>
            <dd>{quote.accountReference}</dd>
            {quote.invoiceId && (
              <>
                <dt>Invoice / Period</dt>
                <dd>
                  {quote.invoiceId} ({quote.billingPeriod ?? "—"})
                </dd>
              </>
            )}
            <dt>Bill Amount</dt>
            <dd className="egp-amount">{formatEgp(quote.principal, quote.currency)}</dd>
            <dt>Service Fee</dt>
            <dd className="egp-amount">{formatEgp(quote.fee, quote.currency)}</dd>
            <dt>Total to Pay</dt>
            <dd className="egp-amount">{formatEgp(quote.total, quote.currency)}</dd>
            {channel === "RetailAgent" && (
              <>
                <dt>Your Commission</dt>
                <dd className="egp-amount">{formatEgp(quote.commission, quote.currency)}</dd>
              </>
            )}
            {quote.unverified && <><dt>Verification</dt><dd>Daily batch payment. Funds stay reserved until nightly settlement.</dd></>}
            <dt>Quote Valid For</dt>
            <dd>
              <strong>{countdown?.label}</strong>
            </dd>
          </dl>

          <details style={{ marginTop: "0.75rem" }}>
            <summary className="muted">Technical reference</summary>
            <dl className="dl-grid" style={{ marginTop: "0.5rem" }}>
              <dt>Quote ID</dt>
              <dd className="mono">{quote.quoteId}</dd>
              <dt>Idempotency Key</dt>
              <dd className="mono">{idempotencyKey}</dd>
            </dl>
          </details>

          {channel === "RetailAgent" && (
            <div className="field" style={{ marginTop: "0.9rem" }}>
              <label htmlFor={`buyer-phone-${channel}`}>Walk-In Buyer Mobile Phone *</label>
              <span className="field-hint">
                We send the buyer&apos;s SMS receipt to this number. Your agent float pays the bill.
              </span>
              <input
                id={`buyer-phone-${channel}`}
                type="tel"
                inputMode="tel"
                autoComplete="tel"
                required
                value={buyerPhone}
                onChange={(e) => setBuyerPhone(e.target.value)}
                placeholder="01012345678"
              />
            </div>
          )}

          <div className="button-row" style={{ marginTop: "1rem" }}>
            <button
              type="button"
              className="btn btn-primary"
              disabled={Boolean(countdown?.expired) || submittingPayment}
              onClick={openConfirmation}
            >
              Confirm &amp; Pay {formatEgp(quote.total, quote.currency)}
            </button>
          </div>
        </section>
      )}

      {activePayment && (
        <section className="card" style={{ marginTop: "1.25rem" }} aria-labelledby={`receipt-h-${channel}`}>
          <div className="button-row" style={{ justifyContent: "space-between", marginBottom: "0.75rem" }}>
            <div>
              <span className="eyebrow">Payment Status &amp; Receipt</span>
              <h3 id={`receipt-h-${channel}`} className="mono">
                {activePayment.reference}
              </h3>
            </div>
            <StatusBadge state={activePayment.state} />
          </div>

          <p>{activePayment.failureReason || describePaymentState(activePayment.state).detail}</p>
          {activePayment.externalReference && <p>Biller reference <strong className="mono">{activePayment.externalReference}</strong></p>}

          <dl className="dl-grid">
            <dt>Bill Amount</dt>
            <dd className="egp-amount">{formatEgp(activePayment.principal, activePayment.currency)}</dd>
            <dt>Service Fee</dt>
            <dd className="egp-amount">{formatEgp(activePayment.fee, activePayment.currency)}</dd>
            <dt>Total Paid</dt>
            <dd className="egp-amount">{formatEgp(activePayment.total, activePayment.currency)}</dd>
            {activePayment.channel === "RetailAgent" && (
              <>
                <dt>Commission Earned</dt>
                <dd className="egp-amount">{formatEgp(activePayment.commission, activePayment.currency)}</dd>
              </>
            )}
            <dt>Business Date</dt>
            <dd>{activePayment.businessDate}</dd>
          </dl>

          <div className="button-row" style={{ marginTop: "0.85rem" }}>
            <button
              type="button"
              className="btn btn-secondary"
              onClick={() => void loadPaymentStatus(activePayment.reference)}
            >
              Refresh Status
            </button>
          </div>

          {activePayment.state === "Completed" && (
            <div style={{ marginTop: "1.25rem", borderTop: "1px solid var(--border)", paddingTop: "1rem" }}>
              <h4>Request a Refund</h4>
              <p className="muted">
                If the biller did not apply your payment, explain what happened and Support will review your request.
              </p>
              <form className="form-stack" onSubmit={(e) => void handleRefundRequest(e)}>
                <div className="field">
                  <label htmlFor={`refund-reason-${channel}`}>Refund Reason</label>
                  <textarea
                    id={`refund-reason-${channel}`}
                    rows={2}
                    maxLength={500}
                    required
                    value={refundReason}
                    onChange={(e) => setRefundReason(e.target.value)}
                    placeholder="Describe what went wrong (e.g. recharge did not arrive)..."
                  />
                </div>
                <div className="button-row">
                  <button type="submit" className="btn" disabled={submittingRefund}>
                    {submittingRefund ? "Submitting..." : "Request Refund"}
                  </button>
                </div>
              </form>

              {disputes.length > 0 && (
                <div style={{ marginTop: "0.9rem" }}>
                  <h5>Submitted Refund Requests</h5>
                  {disputes.map((d) => (
                    <div key={d.disputeId} className="banner banner-info" style={{ fontWeight: 500 }}>
                      <div>
                        <strong className="mono">{d.disputeId}</strong> · Status: <strong>{d.status}</strong> · Amount:{" "}
                        <span className="egp-amount">{formatEgp(d.refundAmount, d.currency)}</span>
                      </div>
                      <div>Reason: {d.reason}</div>
                      {d.refundReference && <div>Refund reference <strong className="mono">{d.refundReference}</strong></div>}
                      {d.cashReturnReference && <div>Cash return reference <strong className="mono">{d.cashReturnReference}</strong></div>}
                      {d.cashReturnStatus !== "NotApplicable" && (
                        <div>Cash Return Status: {d.cashReturnStatus}</div>
                      )}
                      {channel === "RetailAgent" && d.cashReturnStatus === "AwaitingCashReturn" && (
                        <div className="button-row" style={{ marginTop: "0.5rem" }}>
                          <input
                            type="text"
                            aria-label="Cash return reference"
                            value={cashReturnRef}
                            onChange={(e) => setCashReturnRef(e.target.value)}
                            placeholder="Cash receipt ref (e.g. CASH-RET-01)"
                          />
                          <button
                            type="button"
                            className="btn btn-primary"
                            disabled={submittingRefund}
                            onClick={() => void handleCashReturn(d.disputeId)}
                          >
                            Confirm Cash Returned
                          </button>
                        </div>
                      )}
                    </div>
                  ))}
                </div>
              )}
            </div>
          )}
        </section>
      )}

      <ConfirmDialog
        open={confirmOpen}
        title="Confirm Bill Payment"
        confirmLabel={quote ? `Pay ${formatEgp(quote.total, quote.currency)}` : "Confirm"}
        busy={submittingPayment}
        onCancel={() => setConfirmOpen(false)}
        onConfirm={() => void confirmAndPay()}
      >
        {quote && (
          <p>
            Pay <strong className="egp-amount">{formatEgp(quote.total, quote.currency)}</strong> (
            {formatEgp(quote.principal, quote.currency)} bill + {formatEgp(quote.fee, quote.currency)} fee) for{" "}
            <strong>
              {billers.find((b) => b.code === quote.billerCode)?.name ?? quote.billerCode}
            </strong>{" "}
            account <strong>{quote.accountReference}</strong>? Your funds will be held until the biller confirms.
          </p>
        )}
      </ConfirmDialog>
    </section>
  );
}
