import { useEffect, useRef, useState, type FormEvent } from "react";
import { useLiveAnnouncer } from "../../components/LiveAnnouncer";
import { apiJson, apiVoid } from "../../lib/apiClient";
import { useAccessibleForm } from "../../lib/formA11y";
import { clearPendingKey, fundingScope, getOrCreatePendingKey } from "../../lib/idempotency";
import { formatEgp, formatTimestamp, isValidEgpString } from "../../lib/money";
import type {
  AuthSession,
  DeliveryDestinationResponse,
  LedgerPostingResponse,
  MyKycResponse,
  TopUpCreatedResponse,
  TopUpLookupResponse,
  WalletLedgerPageResponse,
  WalletResponse,
} from "../../lib/types";

export function WalletPage({ session }: { session: AuthSession }) {
  function friendlyActivity(type: string): string {
    switch (type) {
      case "Funding":
      case "CardTopUp":
        return "Wallet Deposit";
      case "AgentCashIn":
        return "Agent Cash-In";
      case "Hold":
      case "PaymentHold":
        return "Payment Held";
      case "Capture":
        return "Bill Paid";
      case "Release":
        return "Hold Returned";
      case "Refund":
        return "Refund";
      case "Commission":
        return "Agent Commission";
      case "AgentRecovery":
        return "Commission Recovery";
      default:
        return type;
    }
  }
  const { announcePolite, announceAssertive } = useLiveAnnouncer();
  const topupFormRef = useRef<HTMLFormElement | null>(null);
  const kycFormRef = useRef<HTMLFormElement | null>(null);
  useAccessibleForm(topupFormRef);
  useAccessibleForm(kycFormRef);

  const [wallet, setWallet] = useState<WalletResponse | null>(null);
  const [ledgerItems, setLedgerItems] = useState<LedgerPostingResponse[]>([]);
  const [nextCursor, setNextCursor] = useState<string | null>(null);
  const [hasMore, setHasMore] = useState(false);

  const [topUpAmount, setTopUpAmount] = useState("");
  const [cardToken, setCardToken] = useState("tok_visa_ok");
  const [topUpReceipt, setTopUpReceipt] = useState<TopUpCreatedResponse | null>(null);
  const [lookupRef, setLookupRef] = useState("");
  const [lookupResult, setLookupResult] = useState<TopUpLookupResponse | null>(null);

  const [kyc, setKyc] = useState<MyKycResponse | null>(null);
  const [kycEvidence, setKycEvidence] = useState("");

  const [daily, setDaily] = useState<string>();
  const [email, setEmail] = useState<boolean>();
  const [saving, setSaving] = useState(false);
  useEffect(() => {
    const update = () => {
      void apiJson<{daily: string}>("/api/accounts/me/limits")
        .then(result => setDaily(result.daily)).catch(() => setDaily(undefined));
    };
    update();
    void apiJson<{emailOptIn: boolean}>("/api/accounts/me/notification-preferences")
      .then(result => setEmail(result.emailOptIn)).catch(() => setEmail(undefined));
    window.addEventListener("focus", update);
    return () => window.removeEventListener("focus", update);
  }, []);

  async function toggleEmail() {
    setSaving(true);
    try {
      await apiVoid("/api/accounts/me/notification-preferences", {
        method: "PUT", headers: { "Content-Type": "application/json" },
        body: JSON.stringify({emailOptIn: !email}),
      });
      setEmail(!email);
      announcePolite("Receipt preferences saved.");
    } catch {
      setError("Could not save receipt preferences. Please retry.");
    } finally {
      setSaving(false);
    }
  }

  const [devices, setDevices] = useState<DeliveryDestinationResponse[]>([]);
  const [deviceChannel, setDeviceChannel] = useState<"Sms" | "Push">("Push");
  const [deviceAddress, setDeviceAddress] = useState("");

  const [loading, setLoading] = useState(true);
  const [loadingMore, setLoadingMore] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [notice, setNotice] = useState("");

  async function loadAll() {
    setLoading(true);
    setError("");
    try {
      const [walletData, ledgerPage, deviceList] = await Promise.all([
        apiJson<WalletResponse>("/api/wallets/me"),
        apiJson<WalletLedgerPageResponse>("/api/wallets/me/ledger?limit=25"),
        apiJson<DeliveryDestinationResponse[]>("/api/accounts/me/devices"),
      ]);
      setWallet(walletData);
      setLedgerItems(ledgerPage.items);
      setNextCursor(ledgerPage.nextCursor);
      setHasMore(ledgerPage.hasMore);
      setDevices(deviceList);

      if (session.role === "Customer") {
        const kycData = await apiJson<MyKycResponse>("/api/accounts/me/kyc");
        setKyc(kycData);
      }
    } catch (err: unknown) {
      const msg = err instanceof Error ? err.message : "Could not load wallet data.";
      setError(msg);
      announceAssertive(msg);
    } finally {
      setLoading(false);
    }
  }

  useEffect(() => {
    void loadAll();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [session.userId]);

  async function loadMoreLedger() {
    if (!nextCursor) return;
    setLoadingMore(true);
    setError("");
    try {
      const page = await apiJson<WalletLedgerPageResponse>(
        `/api/wallets/me/ledger?limit=25&cursor=${encodeURIComponent(nextCursor)}`,
      );
      setLedgerItems((prev) => [...prev, ...page.items]);
      setNextCursor(page.nextCursor);
      setHasMore(page.hasMore);
      announcePolite(`Loaded ${page.items.length} older ledger entries.`);
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : "Could not load older ledger entries.");
    } finally {
      setLoadingMore(false);
    }
  }

  async function handleCardTopUp(event: FormEvent) {
    event.preventDefault();
    setError("");
    setNotice("");
    if (!isValidEgpString(topUpAmount)) {
      const msg = "Enter a valid positive EGP amount (max 2 decimals).";
      setError(msg);
      announceAssertive(msg);
      return;
    }

    const scope = await fundingScope("card-topup", topUpAmount.trim(), cardToken.trim());
    const key = getOrCreatePendingKey(scope);
    setBusy(true);
    try {
      const created = await apiJson<TopUpCreatedResponse>("/api/wallets/topup/card", {
        method: "POST",
        headers: {
          "Content-Type": "application/json",
          "Idempotency-Key": key,
        },
        body: JSON.stringify({
          amount: topUpAmount.trim(),
          currency: "EGP",
          cardToken: cardToken.trim(),
        }),
      });
      clearPendingKey(scope);
      setTopUpReceipt(created);
      setLookupRef(created.reference);
      setTopUpAmount("");
      const msg = `Deposit confirmed: ${formatEgp(created.amount, created.currency)} added (Ref ${created.reference}).`;
      setNotice(msg);
      announcePolite(msg);
      await loadAll();
    } catch (err: unknown) {
      const msg = err instanceof Error ? err.message : "Card top-up failed.";
      setError(msg);
      announceAssertive(msg);
    } finally {
      setBusy(false);
    }
  }

  async function handleLookupTopUp(event: FormEvent) {
    event.preventDefault();
    if (!lookupRef.trim()) return;
    setError("");
    setBusy(true);
    try {
      const result = await apiJson<TopUpLookupResponse>(
        `/api/wallets/me/topups/${encodeURIComponent(lookupRef.trim())}`,
      );
      setLookupResult(result);
      announcePolite(`Top-up ${result.reference} status is ${result.status}.`);
    } catch (err: unknown) {
      setLookupResult(null);
      setError(err instanceof Error ? err.message : "Top-up reference lookup failed.");
    } finally {
      setBusy(false);
    }
  }

  async function handleKycSubmit(event: FormEvent) {
    event.preventDefault();
    if (!kycEvidence.trim()) return;
    setError("");
    setNotice("");
    setBusy(true);
    try {
      await apiJson("/api/accounts/kyc/upgrade", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ evidenceReference: kycEvidence.trim() }),
      });
      setKycEvidence("");
      const msg = "KYC upgrade request submitted for Support review.";
      setNotice(msg);
      announcePolite(msg);
      const kycData = await apiJson<MyKycResponse>("/api/accounts/me/kyc");
      setKyc(kycData);
    } catch (err: unknown) {
      const msg = err instanceof Error ? err.message : "KYC request failed.";
      setError(msg);
      announceAssertive(msg);
    } finally {
      setBusy(false);
    }
  }

  async function handleAddDevice(event: FormEvent) {
    event.preventDefault();
    if (!deviceAddress.trim()) return;
    setBusy(true);
    setError("");
    try {
      const added = await apiJson<DeliveryDestinationResponse>("/api/accounts/me/devices", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ channel: deviceChannel, addressOrToken: deviceAddress.trim() }),
      });
      setDevices((prev) => [added, ...prev]);
      setDeviceAddress("");
      announcePolite(`Registered ${added.channel} notification destination.`);
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : "Could not register device.");
    } finally {
      setBusy(false);
    }
  }

  async function handleRemoveDevice(id: string) {
    setBusy(true);
    setError("");
    try {
      await apiVoid(`/api/accounts/me/devices/${encodeURIComponent(id)}`, { method: "DELETE" });
      setDevices((prev) => prev.filter((item) => item.id !== id));
      announcePolite("Notification device removed.");
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : "Could not remove device.");
    } finally {
      setBusy(false);
    }
  }

  return (
    <div>
      <header className="page-hero">
        <span className="eyebrow">{session.role === "Agent" ? "Agent Float" : "Digital Wallet"}</span>
        <h1>My Wallet</h1>
        <p className="muted">
          View your spendable balance, add money by card, and track every transaction.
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

      {loading ? (
        <p aria-busy="true">Loading wallet balances and ledger...</p>
      ) : (
        <>
          {wallet && (
            <section className="balance-grid" aria-label="Wallet balances">
              <div className="balance-card available">
                <div className="balance-label">Available Balance</div>
                <div className="balance-value" data-testid="available-balance">
                  {formatEgp(wallet.availableBalance, wallet.currency)}
                </div>
                <p className="muted" style={{ marginBottom: 0 }}>
                  {session.role === "Agent"
                    ? "Ready for customer cash-ins and walk-in bill sales."
                    : "Ready to pay bills right now."}
                </p>
              </div>
              <div className="balance-card held">
                <div className="balance-label">Pending (Held) Balance</div>
                <div className="balance-value" data-testid="held-balance">
                  {formatEgp(wallet.heldBalance, wallet.currency)}
                </div>
                <p className="muted" style={{ marginBottom: 0 }}>
                  Temporarily reserved while a biller confirms your payment.
                </p>
              </div>
            </section>
          )}

          <div className="grid-2">
            <section className="card" aria-labelledby="card-topup-h">
              <h2 id="card-topup-h">Add Money to Wallet</h2>
              <p className="muted">
                Add EGP to your wallet using a simulated test card (no real bank card required).
              </p>
              <form ref={topupFormRef} className="form-stack" onSubmit={(e) => void handleCardTopUp(e)}>
                <div className="field">
                  <label htmlFor="topup-amount">Amount (EGP)</label>
                  <span id="topup-amt-hint" className="field-hint">
                    Enter an amount in EGP (up to 2 decimal places).
                  </span>
                  <input
                    id="topup-amount"
                    name="amount"
                    type="text"
                    inputMode="decimal"
                    pattern="^\d+(\.\d{1,2})?$"
                    required
                    placeholder="e.g. 250.00"
                    aria-describedby="topup-amt-hint"
                    data-error="topup-amt-err"
                    value={topUpAmount}
                    onChange={(e) => setTopUpAmount(e.target.value)}
                  />
                  <span id="topup-amt-err" className="field-error">
                    Enter a valid EGP amount (max 2 decimals).
                  </span>
                </div>

                <div className="field">
                  <span className="field-hint">Quick test card presets:</span>
                  <div className="button-row">
                    <button
                      type="button"
                      className={`btn ${cardToken === "tok_visa_ok" ? "btn-secondary" : ""}`}
                      aria-pressed={cardToken === "tok_visa_ok"}
                      onClick={() => setCardToken("tok_visa_ok")}
                    >
                      Use Approved Card
                    </button>
                    <button
                      type="button"
                      className={`btn ${cardToken === "tok_decline" ? "btn-secondary" : ""}`}
                      aria-pressed={cardToken === "tok_decline"}
                      onClick={() => setCardToken("tok_decline")}
                    >
                      Use Declined Card
                    </button>
                  </div>
                </div>

                <div className="field">
                  <label htmlFor="card-token">Test Card Code (simulator)</label>
                  <span id="card-tok-hint" className="field-hint">
                    Leave as tok_visa_ok to add money, or switch to tok_decline to test a declined card.
                  </span>
                  <input
                    id="card-token"
                    name="cardToken"
                    type="text"
                    maxLength={128}
                    required
                    aria-describedby="card-tok-hint"
                    value={cardToken}
                    onChange={(e) => setCardToken(e.target.value)}
                  />
                </div>

                <div className="button-row">
                  <button type="submit" className="btn btn-primary" disabled={busy}>
                    {busy ? "Adding money..." : "Add Money to Wallet"}
                  </button>
                </div>
              </form>

              {topUpReceipt && (
                <div className="banner banner-info" style={{ marginTop: "0.9rem" }}>
                  Deposit {topUpReceipt.status} · Ref <span className="mono">{topUpReceipt.reference}</span> · New Available:{" "}
                  <span className="egp-amount">{formatEgp(topUpReceipt.availableBalance, topUpReceipt.currency)}</span>
                </div>
              )}
            </section>

            <section className="card" aria-labelledby="topup-lookup-h">
              <h2 id="topup-lookup-h">Check a Past Deposit</h2>
              <p className="muted">
                Paste a deposit receipt number (TOP-... or CSH-...) to check its status.
              </p>
              <form className="form-stack" onSubmit={(e) => void handleLookupTopUp(e)}>
                <div className="field">
                  <label htmlFor="lookup-ref">Deposit Reference</label>
                  <input
                    id="lookup-ref"
                    type="text"
                    value={lookupRef}
                    onChange={(e) => setLookupRef(e.target.value)}
                    placeholder="TOP-... or CSH-..."
                    required
                  />
                </div>
                <div className="button-row">
                  <button type="submit" className="btn btn-secondary" disabled={busy}>
                    Check Status
                  </button>
                </div>
              </form>

              {lookupResult && (
                <dl className="dl-grid" style={{ marginTop: "1rem" }}>
                  <dt>Reference</dt>
                  <dd className="mono">{lookupResult.reference}</dd>
                  <dt>Method</dt>
                  <dd>{lookupResult.method}</dd>
                  <dt>Amount</dt>
                  <dd className="egp-amount">{formatEgp(lookupResult.amount, lookupResult.currency)}</dd>
                  <dt>Status</dt>
                  <dd>{lookupResult.status}</dd>
                </dl>
              )}
            </section>
          </div>

          <section className="card" aria-labelledby="ledger-heading">
            <div className="button-row" style={{ justifyContent: "space-between", marginBottom: "0.75rem" }}>
              <h2 id="ledger-heading" style={{ margin: 0 }}>
                Transaction History
              </h2>
              <button type="button" className="btn" onClick={() => void loadAll()} disabled={loading}>
                Refresh
              </button>
            </div>

            {ledgerItems.length === 0 ? (
              <p className="muted">No transactions recorded yet.</p>
            ) : (
              <div className="table-wrapper" tabIndex={0} role="region" aria-label="Wallet transaction history">
                <table>
                  <thead>
                    <tr>
                      <th scope="col">Date &amp; Time</th>
                      <th scope="col">Activity</th>
                      <th scope="col">Balance</th>
                      <th scope="col">Amount</th>
                      <th scope="col">Receipt Ref</th>
                    </tr>
                  </thead>
                  <tbody>
                    {ledgerItems.map((entry) => (
                      <tr key={entry.id}>
                        <td data-label="Date & Time">{formatTimestamp(entry.timestamp)}</td>
                        <td data-label="Activity">{friendlyActivity(entry.type)}</td>
                        <td data-label="Balance">
                          <span className={`badge ${entry.bucket === "Held" ? "badge-held" : "badge-paid"}`}>
                            {entry.bucket}
                          </span>
                        </td>
                        <td data-label="Amount" className="egp-amount">
                          {formatEgp(entry.signedAmount, entry.currency)}
                        </td>
                        <td data-label="Receipt Ref" className="mono">
                          {entry.reference}
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            )}

            {hasMore && (
              <div className="button-row" style={{ marginTop: "0.85rem" }}>
                <button
                  type="button"
                  className="btn btn-secondary"
                  disabled={loadingMore}
                  onClick={() => void loadMoreLedger()}
                >
                  {loadingMore ? "Loading older entries..." : "Load Older Entries"}
                </button>
              </div>
            )}
          </section>

          <div className="grid-2">
            {session.role === "Customer" && kyc && (
              <section className="card" aria-labelledby="kyc-heading">
                <h2 id="kyc-heading">Increase Your Daily Limit (KYC)</h2>
                <p>
                  Current Tier: <strong>{kyc.kycTier}</strong> (
                  {daily ? formatEgp(daily) + "/day" : "Daily limit unavailable"})
                </p>
                <p className="muted">
                  Verify your identity to raise your daily spending limit from 5,000 EGP to 30,000 EGP.
                </p>
                {kyc.latestRequest && (
                  <div className="banner banner-info">
                    Latest Request: <strong>{kyc.latestRequest.decision}</strong> · Reference:{" "}
                    <span className="mono">{kyc.latestRequest.evidenceReference}</span>
                    {kyc.latestRequest.reason && <div>Note: {kyc.latestRequest.reason}</div>}
                  </div>
                )}
                {kyc.kycTier !== "Verified" && kyc.latestRequest?.decision !== "Pending" && (
                  <form ref={kycFormRef} className="form-stack" onSubmit={(e) => void handleKycSubmit(e)}>
                    <div className="field">
                      <label htmlFor="kyc-evidence">Egyptian National ID Number</label>
                      <input
                        id="kyc-evidence"
                        name="evidenceReference"
                        type="text"
                        maxLength={200}
                        required
                        value={kycEvidence}
                        onChange={(e) => setKycEvidence(e.target.value)}
                        placeholder="e.g. 29901011234567"
                      />
                    </div>
                    <button type="submit" className="btn btn-primary" disabled={busy}>
                      Request Limit Upgrade
                    </button>
                  </form>
                )}
              </section>
            )}

            <section className="card" aria-labelledby="devices-heading">
              <h2 id="devices-heading">Receipts &amp; Notifications</h2>
              {email === undefined ? <p>Email preferences unavailable.</p> :
                <label><input type="checkbox" checked={email} disabled={saving} onChange={() => void toggleEmail()} /> Send email receipts</label>}
              <p className="muted">SMS receipts are always sent when a payment completes or fails. Optionally add a push device or extra mobile number below.</p>
              <form className="form-stack" onSubmit={(e) => void handleAddDevice(e)}>
                <div className="field">
                  <label htmlFor="dev-channel">Channel</label>
                  <select
                    id="dev-channel"
                    value={deviceChannel}
                    onChange={(e) => setDeviceChannel(e.target.value as "Sms" | "Push")}
                  >
                    <option value="Push">Push Notification</option>
                    <option value="Sms">SMS</option>
                  </select>
                </div>
                <div className="field">
                  <label htmlFor="dev-address">Push Token or Mobile Number</label>
                  <input
                    id="dev-address"
                    type="text"
                    maxLength={256}
                    required
                    value={deviceAddress}
                    onChange={(e) => setDeviceAddress(e.target.value)}
                    placeholder="e.g. my-phone-token or 01012345678"
                  />
                </div>
                <button type="submit" className="btn btn-secondary" disabled={busy}>
                  Add Device
                </button>
              </form>

              {devices.length > 0 && (
                <ul style={{ paddingLeft: "1.1rem", marginTop: "0.85rem" }}>
                  {devices.map((d) => (
                    <li key={d.id} style={{ marginBottom: "0.4rem" }}>
                      <strong>{d.channel}</strong>: <span className="mono">{d.addressOrToken}</span>{" "}
                      <button
                        type="button"
                        className="btn"
                        style={{ minBlockSize: "34px", padding: "0.2rem 0.55rem", marginLeft: "0.5rem" }}
                        onClick={() => void handleRemoveDevice(d.id)}
                      >
                        Remove
                      </button>
                    </li>
                  ))}
                </ul>
              )}
            </section>
          </div>
        </>
      )}
    </div>
  );
}
