# PayLink design pack

Open any `.puml` below in VS Code and run **PlantUML: Preview Current Diagram** (`Alt+D` on Windows). Use **PlantUML: Export Current Diagram** and select **SVG** for a zoomable report figure, especially for the ER diagram. The source of the rules is the [software requirements specification](../requirements.md).

For the .NET project layout, module ownership and deployment topology, see the [project structure and solution](../project-structure-and-solution.md).

Pattern rationale and quality-attribute analysis: [State and Chain of Responsibility](pattern-catalogue.md), [performance, availability and modifiability](quality-attributes-analysis.md). Coordinated architecture decisions are in [docs/adr](../adr/README.md).

| Diagram | What to review | Requirements |
|---|---|---|
| [01 · Use cases](01-use-cases.puml) | Who initiates, funds, operates and receives each service. Lines show participation, not blanket access to staff APIs. | SRS §§1, 5–6 |
| [02 · Domain classes](02-domain-classes.puml) | Why a quote, payment, hold, journal and refund request have separate identities and lifetimes. | §§2–3, 7 |
| [03 · Pay a bill](03-sequence-pay-bill.puml) | Follow one quote and its stable reference. The 202 response acknowledges a reservation, not biller success. | US-08–13, US-16, US-26; HC-01/02/04 |
| [04 · Refund a failed payment](04-sequence-refund-failed-payment.puml) | Which evidence permits a release, which wallet receives it, and how the buyer finds out. | US-12–14, US-26–28, US-37; HC-03/05/07 |
| [05 · Payment lifecycle](05-state-payment.puml) | The nine legal state-to-state transitions. Duplicate evidence is not a transition. | §3.1; US-11–14 |
| [06 · Database ER](06-er-database.puml) | The 15 foundation tables and the records needed for balanced posting, scoped replay, batch settlement and asynchronous work. | §§3, 4, 7.2 |

[Completed-sale refunds](07-completed-refund.puml) cover US-24 and AC-13. [Outcome evidence and delivery](08-outcome-evidence.puml) covers US-14, US-26–28, US-30, US-32 and US-38.

### Reading the logical schema

- **One authorization:** claim `(actor, operation, key)` first. A rejected attempt can reference an unspent quote; `Holds.quote_id` is unique for the lifetime of the quote. For fixed bills, also enforce unique `Payments.invoice_id` among `FundsHeld`, `SentToBiller`, `Unknown` and `Completed` rows. Different quotes or wallets cannot bypass that guard.
- **One financial effect:** use a deterministic unique journal event reference per business effect. The capture journal includes fee and commission lines. Require at least two lines per posted journal and a zero signed sum; reject updates/deletes of posted journals, entries, transitions and audit records. System accounts have no wallet; a wallet has exactly one Available and one Held account, unique by `(wallet_id, kind)`.
- **Risk without a mutable balance:** count distinct initiated payment attempts by funding wallet/time for velocity. Sum outstanding and captured holds by wallet and original Cairo authorization date for daily exposure. Serialize authorization per wallet, and perform both exposure and ledger checks before commit. Discretionary refunds do not remove captured holds from historical exposure.
- **Historical evidence:** pricing and limit versions are immutable; store the effective versions on each payment. Correlate conflicts even when a file row has no local payment. Index open conflicts by unique conflict key; correlate approved retail refunds and recovery postings to the original refund reference.
- **Delivery:** publish only committed outbox rows. `ConsumerInbox` records handled events, not just received ones. A unique logical delivery may have four attempts; any exhausted channel leaves the financial decision unchanged.
