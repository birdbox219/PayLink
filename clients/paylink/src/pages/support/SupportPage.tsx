import { useEffect, useState, type FormEvent } from "react";
import { ConfirmDialog } from "../../components/ConfirmDialog";
import { useLiveAnnouncer } from "../../components/LiveAnnouncer";
import { SupportDiscrepancies } from "../../features/support/SupportDiscrepancies";
import { SupportPaymentTimeline } from "../../features/support/SupportPaymentTimeline";
import { apiJson, authenticatedRequest } from "../../lib/apiClient";
import { clearPendingKey, getOrCreatePendingKey } from "../../lib/idempotency";
import { formatEgp, formatTimestamp } from "../../lib/money";
import type {
  AccountRestrictionView,
  AuthSession,
  DisputeView,
  PendingKycRequestResponse,
} from "../../lib/types";

type SupportTab = "timeline" | "discrepancies" | "kyc" | "refunds" | "restrictions";

export function SupportPage({ session }: { session: AuthSession }) {
  const { announcePolite, announceAssertive } = useLiveAnnouncer();
  const isSupport = session.role === "Support";

  const [tab, setTab] = useState<SupportTab>("timeline");
  const [error, setError] = useState("");
  const [notice, setNotice] = useState("");
  const [busy, setBusy] = useState(false);

  // KYC queue state
  const [kycRequests, setKycRequests] = useState<PendingKycRequestResponse[]>([]);
  const [kycReasons, setKycReasons] = useState<Record<string, string>>({});

  // Refund queue state
  const [refundQueue, setRefundQueue] = useState<DisputeView[]>([]);
  const [refundOffset, setRefundOffset] = useState(0);
  const [selectedDispute, setSelectedDispute] = useState<DisputeView | null>(null);
  const [refundDecision, setRefundDecision] = useState<"Approve" | "Decline">("Approve");
  const [fundingBasis, setFundingBasis] = useState<"BillerReversal" | "PayLinkRedress">("BillerReversal");
  const [decisionEvidence, setDecisionEvidence] = useState("");

  // Account restrictions state
  const [lookupUserId, setLookupUserId] = useState("");
  const [restrictions, setRestrictions] = useState<AccountRestrictionView[] | null>(null);
  const [blockReason, setBlockReason] = useState("");
  const [blockExpiry, setBlockExpiry] = useState("");
  const [unblockReason, setUnblockReason] = useState("");
  const [confirmBlockAction, setConfirmBlockAction] = useState<"block" | "unblock" | null>(null);

  async function loadKycQueue() {
    if (!isSupport) return;
    setError("");
    try {
      const rows = await apiJson<PendingKycRequestResponse[]>("/api/support/kyc-requests");
      setKycRequests(rows);
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : "Could not load KYC queue.");
    }
  }

  async function loadRefundQueue(offset = refundOffset) {
    if (!isSupport) return;
    setError("");
    try {
      const rows = await apiJson<DisputeView[]>(`/api/support/refund-requests?offset=${offset}`);
      setRefundQueue(rows);
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : "Could not load refund queue.");
    }
  }

  useEffect(() => {
    if (tab === "kyc" && isSupport) {
      void loadKycQueue();
    } else if (tab === "refunds" && isSupport) {
      void loadRefundQueue(refundOffset);
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [tab, refundOffset, isSupport]);

  async function handleKycDecision(id: string, decision: "Approve" | "Decline") {
    const reason = (kycReasons[id] ?? "").trim();
    if (decision === "Decline" && !reason) {
      setError("A decline reason is required when declining a KYC request.");
      return;
    }
    setBusy(true);
    setError("");
    setNotice("");
    try {
      const result = await apiJson<{ resultingKycTier: string; decision: string }>(
        `/api/support/kyc-requests/${encodeURIComponent(id)}/decision`,
        {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ decision, ...(reason ? { reason } : {}) }),
        },
      );
      const msg = `KYC request ${id} ${result.decision} (tier: ${result.resultingKycTier}).`;
      setNotice(msg);
      announcePolite(msg);
      await loadKycQueue();
    } catch (err: unknown) {
      const msg = err instanceof Error ? err.message : "KYC decision failed.";
      setError(msg);
      announceAssertive(msg);
    } finally {
      setBusy(false);
    }
  }

  async function handleRefundDecision() {
    if (!selectedDispute) return;
    if (!decisionEvidence.trim()) {
      setError("Enter supporting evidence before approving or declining a refund.");
      return;
    }

    setBusy(true);
    setError("");
    setNotice("");
    const scope = `support-refund:${selectedDispute.disputeId}:${refundDecision}`;
    const key = getOrCreatePendingKey(scope);
    const endpoint =
      refundDecision === "Approve"
        ? `/api/support/refund-requests/${encodeURIComponent(selectedDispute.disputeId)}/approve`
        : `/api/support/refund-requests/${encodeURIComponent(selectedDispute.disputeId)}/decline`;

    try {
      const updated = await apiJson<DisputeView>(endpoint, {
        method: "POST",
        headers: {
          "Content-Type": "application/json",
          "Idempotency-Key": key,
        },
        body: JSON.stringify(
          refundDecision === "Approve"
            ? { evidence: decisionEvidence.trim(), fundingBasis }
            : { evidence: decisionEvidence.trim(), fundingBasis: null },
        ),
      });
      clearPendingKey(scope);
      setSelectedDispute(null);
      setDecisionEvidence("");
      const msg = `Refund ${updated.disputeId} ${updated.status}${updated.refundReference ? ` (ref ${updated.refundReference})` : ""}.`;
      setNotice(msg);
      announcePolite(msg);
      await loadRefundQueue(refundOffset);
    } catch (err: unknown) {
      setSelectedDispute(null);
      const msg = err instanceof Error ? err.message : "Refund decision failed.";
      setError(msg);
      announceAssertive(msg);
    } finally {
      setBusy(false);
    }
  }

  async function handleLookupRestrictions(event: FormEvent) {
    event.preventDefault();
    if (!lookupUserId.trim()) return;
    setBusy(true);
    setError("");
    setNotice("");
    try {
      const rows = await apiJson<AccountRestrictionView[]>(
        `/api/support/accounts/${encodeURIComponent(lookupUserId.trim())}/restrictions`,
      );
      setRestrictions(rows);
      announcePolite(`Loaded ${rows.length} restriction record(s).`);
    } catch (err: unknown) {
      setRestrictions(null);
      setError(err instanceof Error ? err.message : "Could not load account restrictions.");
    } finally {
      setBusy(false);
    }
  }

  async function handleBlockOrUnblock() {
    if (!lookupUserId.trim() || !confirmBlockAction) return;
    setBusy(true);
    setError("");
    setNotice("");
    try {
      if (confirmBlockAction === "block") {
        await apiJson<AccountRestrictionView>(
          `/api/support/accounts/${encodeURIComponent(lookupUserId.trim())}/block`,
          {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({
              reason: blockReason.trim(),
              expiresAtUtc: blockExpiry.trim() ? new Date(blockExpiry).toISOString() : null,
            }),
          },
        );
        setBlockReason("");
        setBlockExpiry("");
        setNotice("Manual account block applied (in-flight settlements continue safely).");
      } else {
        const res = await apiJson<{ userId: string; revokedManualBlocks: number }>(
          `/api/support/accounts/${encodeURIComponent(lookupUserId.trim())}/unblock`,
          {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ reason: unblockReason.trim() }),
          },
        );
        setUnblockReason("");
        setNotice(`Revoked ${res.revokedManualBlocks} manual block(s). Active velocity blocks remain independent.`);
      }
      setConfirmBlockAction(null);
      const refreshed = await apiJson<AccountRestrictionView[]>(
        `/api/support/accounts/${encodeURIComponent(lookupUserId.trim())}/restrictions`,
      );
      setRestrictions(refreshed);
      announcePolite("Account restrictions updated.");
    } catch (err: unknown) {
      setConfirmBlockAction(null);
      const msg = err instanceof Error ? err.message : "Account restriction update failed.";
      setError(msg);
      announceAssertive(msg);
    } finally {
      setBusy(false);
    }
  }

  return (
    <div>
      <header className="page-hero">
        <span className="eyebrow">Support Desk</span>
        <h1>Customer Support &amp; Operations</h1>
        <p className="muted">
          Look up any payment, resolve settlement mismatches, review identity upgrades, handle refund requests, and manage account blocks.
        </p>
      </header>

      <div className="tab-bar" role="tablist" aria-label="Support queues">
        <button type="button" role="tab" aria-selected={tab === "timeline"} className="tab-btn" onClick={() => setTab("timeline")}>
          Payment Timeline
        </button>
        <button type="button" role="tab" aria-selected={tab === "discrepancies"} className="tab-btn" onClick={() => setTab("discrepancies")}>
          Discrepancies
        </button>
        {isSupport && (
          <>
            <button type="button" role="tab" aria-selected={tab === "kyc"} className="tab-btn" onClick={() => setTab("kyc")}>
              KYC Queue
            </button>
            <button type="button" role="tab" aria-selected={tab === "refunds"} className="tab-btn" onClick={() => setTab("refunds")}>
              Refund Queue
            </button>
            <button type="button" role="tab" aria-selected={tab === "restrictions"} className="tab-btn" onClick={() => setTab("restrictions")}>
              Account Blocks
            </button>
          </>
        )}
      </div>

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

      {tab === "timeline" && <SupportPaymentTimeline request={authenticatedRequest} />}
      {tab === "discrepancies" && <SupportDiscrepancies request={authenticatedRequest} />}

      {tab === "kyc" && isSupport && (
        <section className="card" aria-labelledby="kyc-queue-h">
          <div className="button-row" style={{ justifyContent: "space-between", marginBottom: "0.75rem" }}>
            <h2 id="kyc-queue-h" style={{ margin: 0 }}>
              Pending Identity Upgrades (KYC)
            </h2>
            <button type="button" className="btn" onClick={() => void loadKycQueue()}>
              Refresh
            </button>
          </div>
          {kycRequests.length === 0 ? (
            <p className="muted">No pending identity upgrade requests.</p>
          ) : (
            <div className="table-wrapper" tabIndex={0} role="region" aria-label="Pending KYC requests">
              <table>
                <thead>
                  <tr>
                    <th scope="col">Customer</th>
                    <th scope="col">Current Tier</th>
                    <th scope="col">National ID / Ref</th>
                    <th scope="col">Note (required to decline)</th>
                    <th scope="col">Actions</th>
                  </tr>
                </thead>
                <tbody>
                  {kycRequests.map((req) => (
                    <tr key={req.id}>
                      <td data-label="Customer">
                        {req.subjectName} (<span className="mono">{req.subjectUserId}</span>)
                      </td>
                      <td data-label="Current Tier">{req.currentKycTier}</td>
                      <td data-label="National ID / Ref" className="mono">
                        {req.evidenceReference}
                      </td>
                      <td data-label="Note">
                        <input
                          type="text"
                          aria-label={`Decision reason for ${req.subjectName}`}
                          value={kycReasons[req.id] ?? ""}
                          onChange={(e) => setKycReasons((prev) => ({ ...prev, [req.id]: e.target.value }))}
                          placeholder="Required for decline"
                        />
                      </td>
                      <td data-label="Actions">
                        <div className="button-row">
                          <button
                            type="button"
                            className="btn btn-primary"
                            disabled={busy}
                            onClick={() => void handleKycDecision(req.id, "Approve")}
                          >
                            Approve
                          </button>
                          <button
                            type="button"
                            className="btn btn-danger"
                            disabled={busy}
                            onClick={() => void handleKycDecision(req.id, "Decline")}
                          >
                            Decline
                          </button>
                        </div>
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </section>
      )}

      {tab === "refunds" && isSupport && (
        <section className="card" aria-labelledby="refund-queue-h">
          <div className="button-row" style={{ justifyContent: "space-between", marginBottom: "0.75rem" }}>
            <h2 id="refund-queue-h" style={{ margin: 0 }}>
              Pending Refund Requests
            </h2>
            <div className="button-row">
              <button
                type="button"
                className="btn"
                disabled={refundOffset === 0}
                onClick={() => setRefundOffset((prev) => Math.max(0, prev - 50))}
              >
                Previous 50
              </button>
              <button
                type="button"
                className="btn"
                disabled={refundQueue.length < 50}
                onClick={() => setRefundOffset((prev) => prev + 50)}
              >
                Next 50
              </button>
            </div>
          </div>

          {refundQueue.length === 0 ? (
            <p className="muted">No pending refund disputes.</p>
          ) : (
            <div className="table-wrapper" tabIndex={0} role="region" aria-label="Pending refund requests">
              <table>
                <thead>
                  <tr>
                    <th scope="col">Dispute ID</th>
                    <th scope="col">Payment Ref</th>
                    <th scope="col">Channel</th>
                    <th scope="col">Refund Amount</th>
                    <th scope="col">Reason</th>
                    <th scope="col">Actions</th>
                  </tr>
                </thead>
                <tbody>
                  {refundQueue.map((item) => (
                    <tr key={item.disputeId}>
                      <td data-label="Dispute ID" className="mono">
                        {item.disputeId}
                      </td>
                      <td data-label="Payment Ref" className="mono">
                        {item.paymentReference}
                      </td>
                      <td data-label="Channel">{item.channel}</td>
                      <td data-label="Refund Amount" className="egp-amount">
                        {formatEgp(item.refundAmount, item.currency)}
                      </td>
                      <td data-label="Reason">{item.reason}</td>
                      <td data-label="Actions">
                        <div className="button-row">
                          <button
                            type="button"
                            className="btn btn-primary"
                            onClick={() => {
                              setRefundDecision("Approve");
                              setSelectedDispute(item);
                            }}
                          >
                            Approve
                          </button>
                          <button
                            type="button"
                            className="btn btn-danger"
                            onClick={() => {
                              setRefundDecision("Decline");
                              setSelectedDispute(item);
                            }}
                          >
                            Decline
                          </button>
                        </div>
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </section>
      )}

      {tab === "restrictions" && isSupport && (
        <section className="card" aria-labelledby="restrictions-h">
          <h2 id="restrictions-h">Account Blocks &amp; Restrictions</h2>
          <p className="muted">
            Paste a user&apos;s ID (from KYC Queue or Audit Events) to check or update spending blocks.
          </p>
          <form className="form-stack" onSubmit={(e) => void handleLookupRestrictions(e)}>
            <div className="field">
              <label htmlFor="restriction-user-id">User ID (UUID)</label>
              <input
                id="restriction-user-id"
                type="text"
                required
                value={lookupUserId}
                disabled={busy}
                onChange={(e) => {
                  setLookupUserId(e.target.value);
                  setRestrictions(null);
                  setBlockReason("");
                  setBlockExpiry("");
                  setUnblockReason("");
                  setError("");
                  setNotice("");
                }}
                placeholder="00000000-0000-0000-0000-000000000000"
              />
            </div>
            <div className="button-row">
              <button type="submit" className="btn btn-secondary" disabled={busy}>
                Load Restrictions
              </button>
            </div>
          </form>

          {restrictions && (
            <div style={{ marginTop: "1rem" }}>
              {restrictions.length === 0 ? (
                <p className="muted">No restrictions on record for this account.</p>
              ) : (
                <div className="table-wrapper" tabIndex={0} role="region" aria-label="Account restrictions">
                  <table>
                    <thead>
                      <tr>
                        <th scope="col">Kind</th>
                        <th scope="col">Reason</th>
                        <th scope="col">Created UTC</th>
                        <th scope="col">Expires UTC</th>
                      </tr>
                    </thead>
                    <tbody>
                      {restrictions.map((r) => (
                        <tr key={r.id}>
                          <td data-label="Kind">{r.kind}</td>
                          <td data-label="Reason">{r.reason}</td>
                          <td data-label="Created UTC">{formatTimestamp(r.createdAtUtc)}</td>
                          <td data-label="Expires UTC">{r.expiresAtUtc ? formatTimestamp(r.expiresAtUtc) : "Indefinite"}</td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                </div>
              )}

              <div className="grid-2" style={{ marginTop: "1rem" }}>
                <div className="card">
                  <h3>Apply Manual Block</h3>
                  <div className="form-stack">
                    <div className="field">
                      <label htmlFor="block-reason">Block Reason</label>
                      <input
                        id="block-reason"
                        type="text"
                        value={blockReason}
                        onChange={(e) => setBlockReason(e.target.value)}
                        placeholder="Fraud investigation..."
                      />
                    </div>
                    <div className="field">
                      <label htmlFor="block-expiry">Optional Expiry (Local Date/Time)</label>
                      <input
                        id="block-expiry"
                        type="datetime-local"
                        value={blockExpiry}
                        onChange={(e) => setBlockExpiry(e.target.value)}
                      />
                    </div>
                    <button
                      type="button"
                      className="btn btn-danger"
                      disabled={!blockReason.trim() || busy}
                      onClick={() => setConfirmBlockAction("block")}
                    >
                      Block Account
                    </button>
                  </div>
                </div>

                <div className="card">
                  <h3>Remove Manual Block</h3>
                  <p className="muted">Clears manual blocks only; active velocity blocks remain untouched.</p>
                  <div className="form-stack">
                    <div className="field">
                      <label htmlFor="unblock-reason">Unblock Reason</label>
                      <input
                        id="unblock-reason"
                        type="text"
                        value={unblockReason}
                        onChange={(e) => setUnblockReason(e.target.value)}
                        placeholder="Identity verified..."
                      />
                    </div>
                    <button
                      type="button"
                      className="btn btn-primary"
                      disabled={!unblockReason.trim() || busy}
                      onClick={() => setConfirmBlockAction("unblock")}
                    >
                      Unblock Account
                    </button>
                  </div>
                </div>
              </div>
            </div>
          )}
        </section>
      )}

      <ConfirmDialog
        open={Boolean(selectedDispute)}
        title={selectedDispute ? `${refundDecision} Refund ${selectedDispute.disputeId}` : "Refund Decision"}
        confirmLabel={refundDecision === "Approve" ? "Approve Full Refund" : "Decline Dispute"}
        destructive={refundDecision === "Decline"}
        busy={busy}
        onCancel={() => setSelectedDispute(null)}
        onConfirm={() => void handleRefundDecision()}
      >
        {selectedDispute && (
          <div className="form-stack">
            <p>
              Payment <strong className="mono">{selectedDispute.paymentReference}</strong> · Amount{" "}
              <strong className="egp-amount">{formatEgp(selectedDispute.refundAmount, selectedDispute.currency)}</strong>
            </p>
            {refundDecision === "Approve" && (
              <div className="field">
                <label htmlFor="refund-funding-basis">Funding Basis</label>
                <select
                  id="refund-funding-basis"
                  value={fundingBasis}
                  onChange={(e) => setFundingBasis(e.target.value as "BillerReversal" | "PayLinkRedress")}
                >
                  <option value="BillerReversal">Biller Reversal (provider refunded)</option>
                  <option value="PayLinkRedress">PayLink Redress (company covered)</option>
                </select>
              </div>
            )}
            <div className="field">
              <label htmlFor="refund-evidence">Decision Evidence (required)</label>
              <textarea
                id="refund-evidence"
                rows={3}
                maxLength={500}
                value={decisionEvidence}
                onChange={(e) => setDecisionEvidence(e.target.value)}
                placeholder="Document biller reversal reference or manual review evidence..."
              />
            </div>
          </div>
        )}
      </ConfirmDialog>

      <ConfirmDialog
        open={Boolean(confirmBlockAction)}
        title={confirmBlockAction === "block" ? "Confirm Manual Account Block" : "Confirm Manual Unblock"}
        confirmLabel={confirmBlockAction === "block" ? "Apply Manual Block" : "Revoke Manual Blocks"}
        destructive={confirmBlockAction === "block"}
        busy={busy}
        onCancel={() => setConfirmBlockAction(null)}
        onConfirm={() => void handleBlockOrUnblock()}
      >
        <p>
          Confirm {confirmBlockAction === "block" ? "blocking" : "unblocking"} user{" "}
          <strong className="mono">{lookupUserId}</strong>? This action is recorded in the immutable audit log.
        </p>
      </ConfirmDialog>
    </div>
  );
}
