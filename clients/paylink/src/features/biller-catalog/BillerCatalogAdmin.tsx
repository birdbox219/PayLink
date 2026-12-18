import { useEffect, useState, type FormEvent } from "react";
import "./biller-catalog.css";

type Biller = { code: string; name: string; adapter: string; active: boolean; version: number };
type InputField = { name: string; type: "text" | "phone" | "decimal"; required: boolean };
type Definition = {
  name: string; active: boolean; inquiryMode: "live" | "declared" | "batch";
  minimum: string; maximum: string; fields: InputField[];
};
type Service = { code: string; version: number; definition: Definition };

const path = "/api/admin/billers";
const blankBiller: Biller = { code: "", name: "", adapter: "", active: true, version: 0 };
const blankService: Service = {
  code: "", version: 0,
  definition: { name: "", active: true, inquiryMode: "live", minimum: "5.00", maximum: "10000.00", fields: [] },
};

/** Render inside the authenticated admin shell; request attaches the current access token. */
export function BillerCatalogAdmin({ request }: {
  request: (url: string, init?: RequestInit) => Promise<Response>;
}) {
  const [billers, setBillers] = useState<Biller[]>([]);
  const [services, setServices] = useState<Service[]>([]);
  const [biller, setBiller] = useState(blankBiller);
  const [service, setService] = useState(blankService);
  const [error, setError] = useState("");
  const [notice, setNotice] = useState("");
  const [loading, setLoading] = useState(true);
  const [saving, setSaving] = useState(false);
  const billerCode = biller.version ? biller.code : "";

  async function read<T>(url: string, signal?: AbortSignal): Promise<T> {
    const response = await request(url, { signal });
    if (!response.ok) throw new Error(await describe(response));
    return response.json() as Promise<T>;
  }

  useEffect(() => {
    const controller = new AbortController();
    request(path, { signal: controller.signal }).then(async (response) => {
      if (!response.ok) throw new Error(await describe(response));
      const rows: Biller[] = await response.json();
      if (!controller.signal.aborted) setBillers(rows);
    }).catch((issue: Error) => {
      if (!controller.signal.aborted) setError(issue.message);
    }).finally(() => {
      if (!controller.signal.aborted) setLoading(false);
    });
    return () => controller.abort();
  }, [request]);

  useEffect(() => {
    if (!billerCode) return;
    const controller = new AbortController();
    request(`${path}/${encodeURIComponent(billerCode)}/services`, { signal: controller.signal })
      .then(async (response) => {
        if (!response.ok) throw new Error(await describe(response));
        const rows: Service[] = await response.json();
        if (!controller.signal.aborted) setServices(rows);
      }).catch((issue: Error) => {
        if (!controller.signal.aborted) setError(issue.message);
      });
    return () => controller.abort();
  }, [billerCode, request]);

  function selectBiller(item: Biller) {
    if (billerCode !== item.code) setServices([]);
    setBiller(item);
    setService(blankService);
  }

  async function save<T extends { code: string; version: number }>(event: FormEvent, base: string, item: T,
    apply: (saved: T) => void) {
    event.preventDefault();
    setError("");
    setNotice("");
    setSaving(true);
    try {
      const url = item.version ? `${base}/${encodeURIComponent(item.code)}` : base;
      const headers = new Headers({ "Content-Type": "application/json" });
      if (item.version) headers.set("If-Match", `"${item.version}"`);
      const response = await request(url, {
        method: item.version ? "PUT" : "POST", headers, body: JSON.stringify(item),
      });
      if (!response.ok) throw new Error(await describe(response));
      apply(await response.json() as T);
      setNotice("Changes saved.");
    } catch (issue) {
      setError(issue instanceof Error ? issue.message : "Could not save changes.");
    } finally {
      setSaving(false);
    }
  }

  async function reload() {
    setLoading(true);
    setError("");
    setNotice("");
    try {
      const rows = await read<Biller[]>(path);
      setBillers(rows);
      setBiller(rows.find((row) => row.code === billerCode) ?? blankBiller);
      setServices(billerCode ? await read<Service[]>(`${path}/${encodeURIComponent(billerCode)}/services`) : []);
      setService(blankService);
    } catch (issue) {
      setError(issue instanceof Error ? issue.message : "Could not reload the catalog.");
    } finally {
      setLoading(false);
    }
  }

  function updateDefinition(change: Partial<Definition>) {
    setService({ ...service, definition: { ...service.definition, ...change } });
  }

  return <section className="catalog-console" aria-label="Biller catalog administration">
    <header>
      <div><small>CATALOG MANAGEMENT</small><h2>Biller catalog</h2></div>
      <button type="button" onClick={reload} disabled={saving || loading}>Reload catalog</button>
    </header>
    {error && <p role="alert">{error}</p>}
    <p role="status">{loading ? "Loading catalog…" : notice}</p>
    <div className="catalog-columns">
      <aside aria-label="Billers">
        <button type="button" disabled={saving} onClick={() => selectBiller(blankBiller)}>New biller</button>
        <ul>{billers.map((item) => <li key={item.code}>
          <button type="button" disabled={saving} aria-pressed={billerCode === item.code} onClick={() => selectBiller(item)}>
            {item.name} <small>{item.active ? "Active" : "Disabled"}</small>
          </button>
        </li>)}</ul>
      </aside>
      <div>
        <form onSubmit={(event) => save(event, path, biller, (saved) => {
          setBiller(saved);
          setBillers((rows) => [...rows.filter((row) => row.code !== saved.code), saved]
            .sort((left, right) => left.code.localeCompare(right.code)));
        })}>
          <fieldset disabled={saving || loading}>
            <legend>{biller.version ? "Edit biller" : "New biller"}</legend>
            <label>Code
              <small className="field-hint">Lowercase letters, numbers, and hyphens (e.g. electroco)</small>
              <input required pattern="[a-z0-9-]+" maxLength={64} readOnly={!!biller.version}
                value={biller.code} onChange={(event) => setBiller({ ...biller, code: event.target.value })} /></label>
            <label>Name
              <small className="field-hint">Display name shown to customers and agents</small>
              <input required maxLength={120} value={biller.name}
                onChange={(event) => setBiller({ ...biller, name: event.target.value })} /></label>
            <label>Registered adapter
              <small className="field-hint">Must match a backend integration adapter: ElectroCo, AquaCo, TopUpNet, or NetCo</small>
              <input required readOnly={!!biller.version} value={biller.adapter}
                onChange={(event) => setBiller({ ...biller, adapter: event.target.value })} /></label>
            <label><input type="checkbox" checked={biller.active}
              onChange={(event) => setBiller({ ...biller, active: event.target.checked })} /> Active (visible for new payments)</label>
            <button type="submit">Save biller</button>
          </fieldset>
        </form>
        {billerCode && <>
          <label>Service
            <small className="field-hint">Select a service to edit, or choose &quot;New service&quot; to add one.</small>
            <select value={service.version ? service.code : ""} disabled={saving}
              onChange={(event) => setService(services.find((item) => item.code === event.target.value) ?? blankService)}>
              <option value="">New service</option>
              {services.map((item) => <option key={item.code} value={item.code}>
                {item.definition.name}{item.definition.active ? "" : " (disabled)"}
              </option>)}
            </select></label>
          <form onSubmit={(event) => save(event, `${path}/${encodeURIComponent(billerCode)}/services`, service, (saved) => {
            setService(saved);
            setServices((rows) => [...rows.filter((row) => row.code !== saved.code), saved]);
          })}>
            <fieldset disabled={saving || loading}>
              <legend>{service.version ? "Edit service" : "New service"}</legend>
              <label>Code<input required pattern="[a-z0-9-]+" maxLength={64} readOnly={!!service.version}
                value={service.code} onChange={(event) => setService({ ...service, code: event.target.value })} /></label>
              <label>Name<input required maxLength={120} value={service.definition.name}
                onChange={(event) => updateDefinition({ name: event.target.value })} /></label>
              <label>Inquiry mode<select value={service.definition.inquiryMode}
                onChange={(event) => updateDefinition({ inquiryMode: event.target.value as Definition["inquiryMode"] })}>
                <option value="live">Live (fetch exact bill from provider)</option>
                <option value="declared">Declared (customer enters amount)</option>
                <option value="batch">Batch (daily settlement file)</option>
              </select></label>
              <label>Minimum EGP<input required inputMode="decimal" pattern="[0-9]+([.][0-9]{1,2})?" value={service.definition.minimum}
                onChange={(event) => updateDefinition({ minimum: event.target.value })} /></label>
              <label>Maximum EGP<input required inputMode="decimal" pattern="[0-9]+([.][0-9]{1,2})?" value={service.definition.maximum}
                onChange={(event) => updateDefinition({ maximum: event.target.value })} /></label>
              <label><input type="checkbox" checked={service.definition.active}
                onChange={(event) => updateDefinition({ active: event.target.checked })} /> Active (available to customers)</label>
              <h3>Required inputs</h3>
              <p className="field-hint">Define customer inputs shown on the Pay Bill form (letters, numbers, and underscores, e.g. meter_number).</p>
              {service.definition.fields.map((field, index) => {
                const update = (change: Partial<InputField>) => updateDefinition({
                  fields: service.definition.fields.map((item, position) => position === index ? { ...item, ...change } : item),
                });
                return <div className="catalog-field" key={index}>
                  <label>Field name<input required pattern="[a-zA-Z0-9_]+" maxLength={64} value={field.name}
                    onChange={(event) => update({ name: event.target.value })} /></label>
                  <label>Type<select value={field.type} onChange={(event) => update({ type: event.target.value as InputField["type"] })}>
                    <option value="text">Text</option><option value="phone">Phone</option><option value="decimal">Decimal</option>
                  </select></label>
                  <label><input type="checkbox" checked={field.required}
                    onChange={(event) => update({ required: event.target.checked })} /> Required</label>
                  <button type="button" onClick={() => updateDefinition({
                    fields: service.definition.fields.filter((_, position) => position !== index),
                  })}>Remove</button>
                </div>;
              })}
              <button type="button" onClick={() => updateDefinition({
                fields: [...service.definition.fields, { name: "", type: "text", required: true }],
              })}>Add field</button>
              <button type="submit">Save service</button>
            </fieldset>
          </form>
        </>}
      </div>
    </div>
  </section>;
}

async function describe(response: Response): Promise<string> {
  if (response.status === 412) return "Another admin updated this item. Reload the catalog before trying again.";
  if (response.status === 401 || response.status === 403) return "An authorized admin session is required.";
  const problem = await response.json().catch(() => null);
  return problem?.title ?? `Catalog request failed (${response.status}).`;
}
