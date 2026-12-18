import { Configuration } from "./Configuration";
import { Finance, cairoToday } from "./Finance";
import { useState, type FormEvent } from "react";
import { useLiveAnnouncer } from "../../components/LiveAnnouncer";
import { BillerCatalogAdmin } from "../../features/biller-catalog/BillerCatalogAdmin";
import { apiJson, authenticatedRequest } from "../../lib/apiClient";
import { parseApiError } from "../../lib/errors";
import { formatEgp } from "../../lib/money";
import type {
  AuditEventView,
  AuthSession,
  LedgerIntegrityReport,
  RegisterResponse,
} from "../../lib/types";

type AdminTab = "catalog" | "agents" | "integrity" | "audit" | "finance" | "configuration";

export function AdminPage({ session }: { session: AuthSession }) {
  const { announcePolite, announceAssertive } = useLiveAnnouncer();
  const isAdmin = session.role === "Admin";

  const [tab, setTab] = useState<AdminTab>(isAdmin ? "catalog" : "audit");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [notice, setNotice] = useState("");

  // Provision Agent state
  const [agentName, setAgentName] = useState("");
  const [agentEmail, setAgentEmail] = useState("");
  const [agentPhone, setAgentPhone] = useState("");
  const [agentPassword, setAgentPassword] = useState("");
  const [provisionedAgent, setProvisionedAgent] = useState<RegisterResponse | null>(null);

  // Ledger Integrity state
  const [businessDate, setBusinessDate] = useState(cairoToday);
  const [integrityReport, setIntegrityReport] = useState<LedgerIntegrityReport | null>(null);

  // Audit Events state
  const [auditEvents, setAuditEvents] = useState<AuditEventView[]>([]);
  const [auditEntityType, setAuditEntityType] = useState("");
  const [auditEntityRef, setAuditEntityRef] = useState("");
  const [auditCorrelationId, setAuditCorrelationId] = useState("");
  const [auditFrom, setAuditFrom] = useState("");
  const [auditTo, setAuditTo] = useState("");
  const [auditEmpty, setAuditEmpty] = useState(false);
  const [nextAuditCursor, setNextAuditCursor] = useState<string | null>(null);

  async function handleProvisionAgent(event: FormEvent) {
    event.preventDefault();
    setBusy(true);
    setError("");
    setNotice("");
    try {
      const created = await apiJson<RegisterResponse>("/api/admin/agents", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          name: agentName.trim(),
          email: agentEmail.trim(),
          phone: agentPhone.trim(),
          password: agentPassword,
        }),
      });
      setProvisionedAgent(created);
      setAgentName("");
      setAgentEmail("");
      setAgentPhone("");
      setAgentPassword("");
      const msg = `Provisioned Agent ${created.name} (wallet ${created.wallet.walletId}).`;
      setNotice(msg);
      announcePolite(msg);
    } catch (err: unknown) {
      const msg = err instanceof Error ? err.message : "Agent provisioning failed.";
      setError(msg);
      announceAssertive(msg);
    } finally {
      setBusy(false);
    }
  }

  async function handleIntegrityCheck(event: FormEvent) {
    event.preventDefault();
    setBusy(true);
    setError("");
    setNotice("");
    try {
      const report = await apiJson<LedgerIntegrityReport>(
        `/api/admin/reports/ledger-integrity?businessDate=${encodeURIComponent(businessDate)}`,
      );
      setIntegrityReport(report);
      announcePolite(
        `Integrity report for ${report.businessDate}: ${report.isClean ? "Clean" : `${report.findings.length} finding(s)`}.`,
      );
    } catch (err: unknown) {
      const msg = err instanceof Error ? err.message : "Ledger integrity check failed.";
      setError(msg);
      announceAssertive(msg);
    } finally {
      setBusy(false);
    }
  }

  async function fetchAuditEvents(cursor?: string | null) {
    setBusy(true);
    setError("");
    try {
      const params = new URLSearchParams({ limit: "25" });
      if (auditFrom && auditTo && auditFrom >= auditTo) {
        throw new Error("Start time must precede end time.");
      }
      if (auditFrom) params.set("fromUtc", new Date(auditFrom + "Z").toISOString());
      if (auditTo) params.set("toUtc", new Date(auditTo + "Z").toISOString());
      if (auditEntityType.trim()) params.set("entityType", auditEntityType.trim());
      if (auditEntityRef.trim()) params.set("entityRef", auditEntityRef.trim());
      if (auditCorrelationId.trim()) params.set("correlationId", auditCorrelationId.trim());
      if (cursor) params.set("cursor", cursor);

      const response = await authenticatedRequest(`/api/audit/events?${params.toString()}`);
      if (!response.ok) {
        throw await parseApiError(response);
      }
      const rows = (await response.json()) as AuditEventView[];
      const nextCursor = response.headers.get("X-Next-Cursor");
      setAuditEvents((prev) => (cursor ? [...prev, ...rows] : rows));
      setNextAuditCursor(nextCursor);
      setAuditEmpty(!cursor && rows.length === 0);
      announcePolite(`Loaded ${rows.length} audit event(s).`);
    } catch (err: unknown) {
      const msg = err instanceof Error ? err.message : "Could not load audit events.";
      setError(msg);
      announceAssertive(msg);
    } finally {
      setBusy(false);
    }
  }

  return (
    <div>
      <header className="page-hero">
        <span className="eyebrow">{isAdmin ? "Administration" : "Read-Only Audit"}</span>
        <h1>{isAdmin ? "Admin Dashboard" : "Audit Log Viewer"}</h1>
        <p className="muted">
          {isAdmin
            ? "Manage billers and services, create retail agents, update fees and limits, run daily finance reports, and check ledger integrity."
            : "Search and inspect every financial posting and administrative change in PayLink."}
        </p>
      </header>

      <div className="tab-bar" role="tablist" aria-label="Administration views">
        {isAdmin && (
          <>
            <button type="button" role="tab" aria-selected={tab === "catalog"} className="tab-btn" onClick={() => setTab("catalog")}>
              Biller Catalog
            </button>
            <button type="button" role="tab" aria-selected={tab === "agents"} className="tab-btn" onClick={() => setTab("agents")}>
              Provision Agent
            </button>
            <button type="button" role="tab" aria-selected={tab === "integrity"} className="tab-btn" onClick={() => setTab("integrity")}>
              Ledger Integrity
            </button>
            <button type="button" role="tab" aria-selected={tab === "configuration"} className="tab-btn" onClick={() => setTab("configuration")}>Configuration</button>
            <button type="button" role="tab" aria-selected={tab === "finance"} className="tab-btn" onClick={() => setTab("finance")}>Finance</button>
          </>
        )}
        <button type="button" role="tab" aria-selected={tab === "audit"} className="tab-btn" onClick={() => setTab("audit")}>
          Audit Events
        </button>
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

      {isAdmin && tab === "configuration" && <Configuration />}
      {isAdmin && tab === "finance" && <Finance />}
      {tab === "catalog" && isAdmin && <BillerCatalogAdmin request={authenticatedRequest} />}

      {tab === "agents" && isAdmin && (
        <section className="card" aria-labelledby="provision-agent-h">
          <h2 id="provision-agent-h">Create Retail Agent</h2>
          <p className="muted">
            Creates a verified shop agent account with its own EGP float wallet for cash-ins and walk-in bill sales.
          </p>
          <form className="form-stack" onSubmit={(e) => void handleProvisionAgent(e)}>
            <div className="grid-2">
              <div className="field">
                <label htmlFor="ag-name">Agent Name</label>
                <input id="ag-name" type="text" required placeholder="e.g. Ahmed Shop" value={agentName} onChange={(e) => setAgentName(e.target.value)} />
              </div>
              <div className="field">
                <label htmlFor="ag-email">Agent Email</label>
                <input id="ag-email" type="email" required placeholder="e.g. shop@example.org" value={agentEmail} onChange={(e) => setAgentEmail(e.target.value)} />
              </div>
              <div className="field">
                <label htmlFor="ag-phone">Egyptian Mobile</label>
                <input id="ag-phone" type="tel" required placeholder="01012345678" value={agentPhone} onChange={(e) => setAgentPhone(e.target.value)} />
              </div>
              <div className="field">
                <label htmlFor="ag-pw">Initial Password (8+ chars)</label>
                <input id="ag-pw" type="password" minLength={8} required value={agentPassword} onChange={(e) => setAgentPassword(e.target.value)} />
              </div>
            </div>
            <div className="button-row">
              <button type="submit" className="btn btn-primary" disabled={busy}>
                {busy ? "Creating..." : "Create Agent"}
              </button>
            </div>
          </form>

          {provisionedAgent && (
            <div className="banner banner-status" style={{ marginTop: "1rem" }}>
              Agent <strong className="mono">{provisionedAgent.userId}</strong> created · Float Wallet{" "}
              <span className="mono">{provisionedAgent.wallet.walletId}</span> ({formatEgp(provisionedAgent.wallet.availableBalance)})
            </div>
          )}
        </section>
      )}

      {tab === "integrity" && isAdmin && (
        <section className="card" aria-labelledby="integrity-h">
          <h2 id="integrity-h">Daily Ledger Integrity Check</h2>
          <p className="muted">
            Checks that every journal balances to zero, no wallet balance is negative, and held balances match active pending payments.
          </p>
          <form className="form-stack" onSubmit={(e) => void handleIntegrityCheck(e)}>
            <div className="field" style={{ maxWidth: "18rem" }}>
              <label htmlFor="cairo-date">Cairo Business Date</label>
              <input id="cairo-date" type="date" required value={businessDate} onChange={(e) => setBusinessDate(e.target.value)} />
            </div>
            <div className="button-row">
              <button type="submit" className="btn btn-primary" disabled={busy}>
                {busy ? "Checking..." : "Run Integrity Check"}
              </button>
            </div>
          </form>

          {integrityReport && (
            <div style={{ marginTop: "1rem" }}>
              <div className={`banner ${integrityReport.isClean ? "banner-status" : "banner-error"}`}>
                Date: <strong>{integrityReport.businessDate}</strong> · Status:{" "}
                <strong>{integrityReport.isClean ? "Clean (0 anomalies)" : "Anomalies Detected"}</strong> · Variance:{" "}
                <span className="egp-amount">{formatEgp(integrityReport.variance)}</span>
              </div>
              {integrityReport.findings.length > 0 && (
                <div className="table-wrapper" tabIndex={0} role="region" aria-label="Integrity findings">
                  <table>
                    <thead>
                      <tr>
                        <th scope="col">Issue</th>
                        <th scope="col">Reference</th>
                        <th scope="col">Bucket</th>
                        <th scope="col">Actual</th>
                        <th scope="col">Expected</th>
                      </tr>
                    </thead>
                    <tbody>
                      {integrityReport.findings.map((f, idx) => (
                        <tr key={`${f.reference}-${idx}`}>
                          <td data-label="Issue">{f.issue}</td>
                          <td data-label="Reference" className="mono">{f.reference}</td>
                          <td data-label="Bucket">{f.bucket ?? "—"}</td>
                          <td data-label="Actual" className="egp-amount">{formatEgp(f.actual)}</td>
                          <td data-label="Expected" className="egp-amount">{formatEgp(f.expected)}</td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                </div>
              )}
            </div>
          )}
        </section>
      )}

      {tab === "audit" && (
        <section className="card" aria-labelledby="audit-h">
          <h2 id="audit-h">Audit Log</h2>
          <p className="muted">
            Filter by entity type (for example Payment or Wallet), reference (PL-...), correlation ID, or UTC time window.
          </p>
          <form
            className="form-stack"
            onChange={() => {
              setAuditEvents([]);
              setNextAuditCursor(null);
              setAuditEmpty(false);
              setError("");
            }}
            onSubmit={(e) => {
              e.preventDefault();
              void fetchAuditEvents(null);
            }}
          >
            <div className="grid-2">
              <div className="field">
                <label htmlFor="audit-entity-type">Entity Type (optional)</label>
                <input disabled={busy} id="audit-entity-type" type="text" value={auditEntityType} onChange={(e) => setAuditEntityType(e.target.value)} />
              </div>
              <div className="field">
                <label htmlFor="audit-entity-ref">Entity Ref (optional)</label>
                <input disabled={busy} id="audit-entity-ref" type="text" value={auditEntityRef} onChange={(e) => setAuditEntityRef(e.target.value)} />
              </div>
              <div className="field">
                <label htmlFor="audit-corr">Correlation ID (optional)</label>
                <input disabled={busy} id="audit-corr" type="text" value={auditCorrelationId} onChange={(e) => setAuditCorrelationId(e.target.value)} />
              </div>
              <div className="field">
                <label htmlFor="audit-from">From (UTC)</label>
                <input disabled={busy} id="audit-from" type="datetime-local" value={auditFrom} onChange={(e) => setAuditFrom(e.target.value)} />
              </div>
              <div className="field">
                <label htmlFor="audit-to">To (UTC)</label>
                <input disabled={busy} id="audit-to" type="datetime-local" value={auditTo} onChange={(e) => setAuditTo(e.target.value)} />
              </div>
            </div>
            <div className="button-row">
              <button type="submit" className="btn btn-primary" disabled={busy}>
                {busy ? "Querying..." : "Query Audit Log"}
              </button>
            </div>
          </form>

          {auditEmpty && <p role="status">No matching audit events.</p>}
          {auditEvents.length > 0 && (
            <div className="table-wrapper" tabIndex={0} role="region" aria-label="Audit events" style={{ marginTop: "1rem" }}>
              <table>
                <thead>
                  <tr>
                    <th scope="col">UTC Time</th>
                    <th scope="col">Entity</th>
                    <th scope="col">Action</th>
                    <th scope="col">Actor</th>
                    <th scope="col">Reason</th>
                    <th scope="col">Evidence</th>
                  </tr>
                </thead>
                <tbody>
                  {auditEvents.map((ev) => (
                    <tr key={ev.id}>
                      <td data-label="UTC Time">{ev.atUtc}</td>
                      <td data-label="Entity">
                        {ev.entityType}: <span className="mono">{ev.entityRef}</span>
                      </td>
                      <td data-label="Action">{ev.action}</td>
                      <td data-label="Actor" className="mono">{ev.actorJob ?? ev.actorUserId ?? "—"}</td>
                      <td data-label="Reason">{ev.reason ?? "—"}</td>
                      <td data-label="Evidence">
                        <details>
                          <summary>Masked changes</summary>
                          <div>Correlation ID: {ev.correlationId ?? "—"}</div>
                          <div>Before: {ev.maskedBefore ?? "—"}</div>
                          <div>After: {ev.maskedAfter ?? "—"}</div>
                        </details>
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}

          {nextAuditCursor && (
            <div className="button-row" style={{ marginTop: "0.85rem" }}>
              <button type="button" className="btn btn-secondary" disabled={busy} onClick={() => void fetchAuditEvents(nextAuditCursor)}>
                Load Next Audit Page
              </button>
            </div>
          )}
        </section>
      )}
    </div>
  );
}
