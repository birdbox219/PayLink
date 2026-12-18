import { useState } from "react";
import { apiJson, authenticatedRequest } from "../../lib/apiClient";
import { parseApiError } from "../../lib/errors";
import { formatEgp } from "../../lib/money";

type Metrics = Record<string, number | string | null | boolean>;
type Report = { businessDate: string; billers: Metrics[] };
type Status = { broker: string; queued: number | null; deadLetters: number | null; degraded: boolean; backlog: Metrics };

export function cairoToday() {
  return new Intl.DateTimeFormat("sv-SE", {timeZone: "Africa/Cairo"}).format(new Date());
}

function Figures({data, daily = false}: {data: Metrics; daily?: boolean}) {
  return <dl className="finance-data">
    {Object.entries(data).map(([name, value]) => <div key={name}>
      <dt>{name.replace(/[A-Z]/g, " $&").replace(/^[a-z]/, (c) => c.toUpperCase())}</dt>
      <dd>{daily && typeof value === "number" && !name.endsWith("Count")
        ? formatEgp(value) : String(value ?? "Unavailable")}</dd>
    </div>)}
  </dl>;
}

export function Finance() {
  const [date, setDate] = useState(cairoToday);
  const [report, setReport] = useState<Report>();
  const [status, setStatus] = useState<Status>();
  const [run, setRun] = useState<Metrics>();
  const [runId, setRunId] = useState("");
  const [error, setError] = useState("");
  const [busy, setBusy] = useState(false);

  async function perform(action: () => Promise<void>) {
    setBusy(true);
    setError("");
    try {
      await action();
    } catch (err) {
      setError(err instanceof Error ? err.message : "Request failed. Check the latest status.");
    } finally {
      setBusy(false);
    }
  }

  async function download() {
    const response = await authenticatedRequest("/api/admin/batches/netco/" + date);
    if (!response.ok) throw await parseApiError(response);
    const link = document.createElement("a");
    link.href = URL.createObjectURL(await response.blob());
    link.download = response.headers.get("Content-Disposition")?.match(/filename="?([\w.-]+\.csv)/i)?.[1] ?? "netco-" + date + ".csv";
    link.click();
    setTimeout(() => URL.revokeObjectURL(link.href), 1000);
  }

  return <section className="form-stack" aria-busy={busy}>
    {error && <p className="banner" role="alert">{error}</p>}
    <div className="card form-stack">
      <h2>Daily close</h2>
      <p className="muted">View bill totals, fees earned, commissions, and download NetCo batch files by Cairo date.</p>
      <label className="field">Cairo business date<input type="date" value={date} disabled={busy}
        onChange={event => { setDate(event.target.value); setReport(undefined); }} /></label>
      <button className="btn btn-primary" disabled={!date || busy} onClick={() => perform(async () => {
        setReport(undefined);
        setReport(await apiJson<Report>("/api/admin/reports/daily?businessDate=" + date));
      })}>Load daily totals</button>
      <button className="btn btn-secondary" disabled={!date || busy} onClick={() => perform(download)}>Download NetCo batch</button>
      {report && <div role="status">
        <h3>Totals for {report.businessDate}</h3>
        {!report.billers.length && <p>No activity for this day.</p>}
        {report.billers.map(({billerCode, ...metrics}) => <section key={String(billerCode)}>
          <h4>{billerCode}</h4><Figures data={metrics} daily />
        </section>)}
      </div>}
    </div>
    <div className="card form-stack">
      <h2>Settlement results</h2>
      <p className="muted">Upload a signed biller settlement manifest (JSON) and its 64-character hex HMAC signature.</p>
      <form className="form-stack" onSubmit={event => {
        event.preventDefault();
        const form = event.currentTarget;
        const data = new FormData(form);
        void perform(async () => {
          setRun(undefined);
          const result = await apiJson<Metrics>("/api/admin/reconciliation/" + encodeURIComponent(String(data.get("code"))), {
            method: "POST",
            headers: {"Content-Type": "application/json", "X-PayLink-Settlement-Signature": String(data.get("signature"))},
            body: data.get("file") as File,
          });
          setRun(result);
          setRunId(String(result.runId));
          form.reset();
        });
      }}>
        <label className="field">Biller code<input name="code" defaultValue="netco" required pattern="[a-zA-Z0-9_\\-]+" /></label>
        <label className="field">Signed manifest (JSON)<input type="file" name="file" accept=".json" required /></label>
        <label className="field">Signature (64 hex characters)<input name="signature" required autoComplete="off" pattern="[A-Fa-f0-9]{64}" /></label>
        <button className="btn btn-primary" disabled={busy}>Import settlement</button>
      </form>
      <form className="form-stack" onSubmit={event => {
        event.preventDefault();
        void perform(async () => {
          setRun(undefined);
          setRun(await apiJson<Metrics>("/api/admin/reconciliation/runs/" + encodeURIComponent(runId.trim())));
        });
      }}>
        <label className="field">Run ID<input value={runId} onChange={event => setRunId(event.target.value)} required /></label>
        <button className="btn btn-secondary" disabled={busy || !runId.trim()}>Inspect run</button>
      </form>
      {run && <Figures data={run} />}
    </div>
    <div className="card">
      <h2>Delivery and system health</h2>
      <p className="muted">Inspect RabbitMQ queue depth, pending outbox/notification retries, and overdue settlement batches.</p>
      <button className="btn btn-secondary" disabled={busy} onClick={() => perform(async () => {
        setStatus(undefined);
        setStatus(await apiJson<Status>("/api/admin/operations"));
      })}>Check operations</button>
      {status && <div role="status"><h3>{status.degraded ? "Degraded" : "Healthy"} · Broker {status.broker}</h3>
        <Figures data={{queued: status.queued, deadLetters: status.deadLetters, ...status.backlog}} />
      </div>}
    </div>
  </section>;
}
