import { useEffect, useState, type FormEvent } from "react";
import { apiJson } from "../../lib/apiClient";

type Promotion = { billerCode: string; startUtc: string; endUtc: string };
type Rule = {
  ruleKey: string;
  version: number;
  value: Record<string, number | Promotion[]>;
  changedAt: string;
  reason: string;
  actorId: string | null;
};

export function Configuration() {
  const [rules, setRules] = useState<Rule[]>([]);
  const [key, setKey] = useState("");
  const [error, setError] = useState("");
  const [message, setMessage] = useState("");
  const [busy, setBusy] = useState(false);
  const [billers, setBillers] = useState<string[]>([]);
  const history = rules.filter(row => row.ruleKey === (key || rules[0]?.ruleKey));
  const active = history[0];

  async function reload() {
    setBusy(true);
    setError("");
    setMessage("");
    try {
      setRules(await apiJson<Rule[]>("/api/admin/configs?history=true"));
    } catch {
      setError("Cannot read rule versions. Retry loading.");
    } finally {
      setBusy(false);
    }
  }

  useEffect(() => {
    void reload();
    void apiJson<{code: string}[]>("/api/admin/billers")
      .then(items => setBillers(items.map(item => item.code)))
      .catch(() => setError("Biller list unavailable. Reload this page before adding a promotion."));
  }, []);

  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const fields = new FormData(event.currentTarget);
    const reason = String(fields.get("reason")).trim();
    if (!reason) return setError("Enter a reason for the change.");
    setBusy(true);
    setError("");
    setMessage("");
    try {
      const value = active.ruleKey === "promotions"
        ? { windows: fields.getAll("biller").map((billerCode, index) => ({
          billerCode,
          startUtc: new Date(fields.getAll("start")[index] + "Z").toISOString(),
          endUtc: new Date(fields.getAll("end")[index] + "Z").toISOString(),
        })) }
        : Object.fromEntries(Object.keys(active.value).map(field => [field, Number(fields.get(field))]));
      const updated = await apiJson<Rule>("/api/admin/configs/" + encodeURIComponent(active.ruleKey), {
        method: "PUT",
        headers: { "If-Match": '"' + active.version + '"', "Content-Type": "application/json" },
        body: JSON.stringify({value, reason}),
      });
      setRules(previous => [updated, ...previous]);
      setMessage("Saved version " + updated.version);
    } catch (err) {
      setError(err instanceof Error ? err.message : "Save failed. Reload versions before retrying.");
    } finally {
      setBusy(false);
    }
  }

  const ruleDescriptions: Record<string, string> = {
    "fees.electricity": "Service fee charged for electricity bills.",
    "fees.water": "Service fee charged for water bills.",
    "fees.mobile": "Percentage fee and minimum fee floor for mobile top-ups.",
    "fees.internet": "Tiered fee thresholds for internet bills.",
    "limits": "Single-payment min/max, Basic & Verified daily limits, and fraud velocity lockouts.",
    "commission": "Share of the service fee paid to agents on walk-in sales.",
    "promotions": "Scheduled zero-fee promotional windows by biller (UTC).",
  };

  function formatFieldLabel(field: string): string {
    if (field === "rate") return "Rate (decimal, e.g. 0.015 = 1.5%)";
    if (field === "velocityLimit") return "Max Payments per Window";
    const spaced = field.replace(/[A-Z]/g, " $&").replace(/^[a-z]/, (c) => c.toUpperCase());
    return /Seconds$/.test(field) ? `${spaced.replace(/ Seconds$/, "")} (seconds)` : `${spaced} (EGP)`;
  }

  return <section className="card">
    <h2>Pricing, Fees &amp; Limits</h2>
    <p className="muted">Update fees, daily spending limits, agent commission, or promotional zero-fee windows without redeploying.</p>
    <div className="field">
      <label>Rule
        <select aria-label="Rule" disabled={busy} value={active?.ruleKey ?? ""} onChange={event => {
          setKey(event.target.value);
          setError("");
          setMessage("");
        }}>
          {[...new Set(rules.map(row => row.ruleKey))].map(id => <option key={id}>{id}</option>)}
        </select>
      </label>
      {active && <span className="field-hint">{ruleDescriptions[active.ruleKey] ?? "Configure active rule parameters."}</span>}
      <button className="btn btn-secondary" disabled={busy} onClick={reload}>Reload versions</button>
    </div>
    {error && <p role="alert">{error}</p>}
    <p role="status">{message}</p>
    {active && <>
      <form key={active.ruleKey + active.version} className="form-stack" onSubmit={save}>
        <h3>Active version {active.version}</h3>
        {Object.entries(active.value).map(([field, value]) => Array.isArray(value)
          ? <Windows key={field} initial={value} billers={billers} />
          : <label className="field" key={field}>{formatFieldLabel(field)}
            <input name={field} type="number" required min="0" defaultValue={value}
              step={field === "rate" ? "any" : /Seconds|velocityLimit/.test(field) ? "1" : "0.01"} />
          </label>)}
        <label className="field">Reason for change<input name="reason" required maxLength={500} placeholder="Why are you changing this rule?" /></label>
        <button className="btn btn-primary" disabled={busy}>Save new version</button>
      </form>
      <h3>Version history</h3>
      {history.map(item => <details key={item.version}>
        <summary>v{item.version} · {item.changedAt} · {item.reason}</summary>
        <p>Actor {item.actorId ?? "System"}</p>
        <code className="mono">{JSON.stringify(item.value)}</code>
      </details>)}
    </>}
  </section>;
}

function Windows({initial, billers}: {initial: Promotion[]; billers: string[]}) {
  const [rows, setRows] = useState(() => initial.map((row, id) => ({...row, id: String(id)})));
  return <>
    <p>Waivers apply from the start instant up to, but excluding, the end. Windows cannot overlap.</p>
    {rows.map(row => <fieldset key={row.id}>
      <legend>Fee waiver</legend>
      <label className="field">Biller<select required name="biller" defaultValue={row.billerCode}>
        <option value="">Select biller</option>
        {[...new Set([...billers, row.billerCode])].filter(Boolean).map(code => <option key={code}>{code}</option>)}
      </select></label>
      {(["start", "end"] as const).map(name => {
        const instant = name === "start" ? row.startUtc : row.endUtc;
        return <label key={name} className="field">{name} (UTC)
          <input type="datetime-local" name={name} required step="any"
            defaultValue={instant ? new Date(instant).toISOString().slice(0, -1) : ""} />
        </label>;
      })}
      <button type="button" className="btn btn-secondary" onClick={() => setRows(rows.filter(item => item !== row))}>Remove waiver</button>
    </fieldset>)}
    <button type="button" className="btn btn-secondary" disabled={!billers.length}
      onClick={() => setRows([...rows, {id: crypto.randomUUID(), billerCode: "", startUtc: "", endUtc: ""}])}>Add waiver</button>
  </>;
}
