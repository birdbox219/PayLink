# PayLink — Software Requirements Specification

**Baseline:** 1.1 · 21 November 2026 · Requirements for team review  
**Product:** Egyptian EGP wallet and bill-payment service for customers and retail agents  
**Delivery stack:** .NET 10 / ASP.NET Core Web API, PostgreSQL 17, React + TypeScript with Capacitor, Docker Compose, GitHub Actions  
**Design reference:** [Project structure and solution](project-structure-and-solution.md) maps these requirements to projects, persistence, provider mocks, deployment and release checks.
**How to use this document:** Sections 2–4 define rules shared by all channels. Section 5 defines what users and operators must be able to do; sections 6–9 define the interfaces and evidence by which the team can accept the system. These are requirements, not measured results.

| Names | IDs | Phase 1 lead, due 25 Nov 2026 | Phase 2 lead, due 18 Dec 2026 |
|---|---|---|---|
| Yehia Ashraf Esmat | 20240665 | Requirements & Product | Architecture |
| Mahmoud Elsayed Musa | 20240548 | Architecture | Quality & DevOps |
| Mostafa Mohamed Ahmed | 20240596 | Quality & DevOps | Requirements & Product |
| Fatma Abdallah Ashour | 20242238 | Requirements & Product | Architecture |

## 1. Problem, scope and stakeholders

When Sara sees an electricity bill for EGP 350.00 and agrees to pay EGP 352.50, she needs to know which of three things happened: her bill was paid, her money is back, or PayLink is still checking. A dropped connection is not evidence for either of the first two. The purpose of PayLink is to make that distinction correctly, even if Sara taps twice, a shop pays from its own float, or a biller does not report the result until tomorrow.

| Stakeholder | What success means |
|---|---|
| Customer | Knows the full price before authorizing it; can distinguish spendable from reserved money, find a receipt and dispute a charge. |
| Walk-in buyer | Can pay cash without a PayLink account and receive an SMS reference usable at the shop or with support. |
| Shop agent | Sees float before a sale; can cash in a customer's wallet, pay a bill from float, and verify commission separately from principal. |
| Biller / gateway | Receives the principal and a stable reference in its own protocol; both parties can identify the same transaction during settlement. |
| Support employee | Can explain any payment from its history, manage blocks and review evidence without directly editing balances. |
| Administrator / finance operator | Can price services, enable billers, reconcile files, and distinguish gross fees, commissions and reversals in daily totals. Finance operations use scoped Admin permissions. |
| Auditor | Can reconstruct a movement and identify the initiator, evidence, rule version and time. Receives a read-only, masked audit view. |
| Engineering / operations | Can recover a stopped worker, isolate an unavailable provider and demonstrate that replay did not move money twice. |

**Release boundary.** Deliver a locally deployed system with synthetic identities, simulated card funding, mock billers, and inspectable mock message deliveries. Customer web/mobile, agent terminal, and staff views use the same authoritative API. The system records amounts payable to billers; it does not execute bank settlement. Real card acquisition, national-ID verification, withdrawals, peer-to-peer transfers, foreign exchange and real SMS billing require separate contracts and are outside this release.

**Priority.** Must = release gate; Should = planned and deferrable only with an owner and documented impact; Could = elective. Safety invariants apply to every feature that ships. A discretionary feature cannot be a prerequisite for a Must: for example, a basic discrepancy report is needed for HC-07 even if the richer finance workflow is deferred.

## 2. Rules and decisions

All external amounts are EGP. `P` = bill principal, `F` = customer service fee, `T = P + F` = amount reserved, `C` = agent commission. Store posted amounts at `decimal(18,2)`; calculate percentages at higher decimal precision, then round the component **once**, half away from zero. Reject inputs with more than two decimal places or outside representable bounds. Never accept a client-calculated fee, commission, role or balance as authoritative.

| Rule | Initial configuration and boundary |
|---|---|
| Single payment | `5.00 ≤ P ≤ 10,000.00`; apply the intersection with service-specific bounds. Bounds apply to principal, not fee-inclusive total. |
| Daily limit | Basic `5,000.00`; Verified `30,000.00`. For the funding wallet, reserve `T` on the Cairo business date of authorization. Count active reservations and completed totals for that date once each. Release exposure on confirmed failure; a later discretionary refund does not restore spending allowance. Equality passes. |
| Velocity and block | Rolling `(now − 60s, now]` per funding account. Count distinct authenticated, well-formed new payment attempts, including insufficient-funds and limit refusals. The sixth rejects and sets a 10-minute block; attempts during the block do not extend it. Same-key replays are not new attempts. Default applies to agents too; a higher agent threshold requires an explicit audited role-specific override. |
| Electricity / water | `F = 2.50`. For a fixed bill use the exact inquired amount and bill identifier; no partial or excess payments. |
| Mobile top-up | `F = max(1.00, round(P × 0.015))`; e.g., `67.00 → 1.01`. Customer chooses principal for a valid mobile number. |
| Internet | `F = 2.00` through `P = 200.00`; `F = 4.00` starting at `200.01`. Customer supplies the invoice amount; mark it **unverified**, pending batch results. |
| Promotion | One selected biller at a time, `[startUtc, endUtc)`; reject overlapping windows. Override fee to zero before commission calculation. |
| Commission | `C = round(F × 0.40)` only for agent-assisted completions; no minimum. Direct payments, refusals and waived fees yield zero commission. |
| Quotes | Default validity 5 minutes, truncated at the end of a currently applicable promotion. Bind to payer, channel, service, bill identifiers, principal, fee and pricing version. Changed price requires a fresh quote and consent; never silently increase the charge. |
| Live timing | Timeout after 10s. Status inquiries for `Unknown` at absolute offsets +1, +5, +15 minutes from first uncertainty; persist due times. Exhaustion is not refusal. An accepted TopUpNet payment waits for its callback (default 15 minutes) before becoming `Unknown`. |
| Message delivery | First attempt plus **three retries per failed channel** (defaults +1, +5, +15 minutes from first failure). A succeeding channel is not retried. |
| Time | Store instants in UTC. Use DST-aware `Africa/Cairo` civil days `[local midnight, next local midnight)` for exposure, reports and batch selection. Do not assume that every business day is 24 hours. |

### Decisions where the draft left competing interpretations

| Question | Adopted decision and reason |
|---|---|
| Who funds an over-the-counter sale? | The agent receives cash and spends verified, pre-funded float; the buyer's phone is a receipt destination, not authority to debit a customer wallet. Agent cash-in transfers existing float; simulated confirmed card funding uses a clearing account. |
| Can an agent register with a higher limit? | Public registration always creates a Basic customer. Admin provisions verified agents; privileged staff accounts are provisioned separately. Phone formats `01…`, `00201…`, `+201…` normalize to one valid Egyptian mobile in E.164 before uniqueness checks. |
| Can two different keys pay the same bill? | A quote is single-use once held; for fixed bills allow at most one active or successful payment for the same biller invoice and billing period across wallets. A meter alone is not an invoice. Confirmed refusal permits a fresh quote. Prepaid recharges may be repeated deliberately with a new quote. |
| What survives a rule edit or midnight? | Revalidate eligibility and configuration at authorization. Snapshot accepted amounts, rule versions, original business date and destination then. Settlement after midnight uses the original reservation; reporting uses the date each financial posting occurred. |
| What does the second POST return? | The original persisted creation response, even if the payment has since settled. The status URL gives current state. Same key and changed intent is a conflict, never a second charge. |
| Does a missing row prove non-receipt? | Only when a validated, final, exhaustive file covers this biller, dispatch interval and reference population and the biller contract makes absence definitive. Pending, partial, late or invalid files cannot release a hold. |
| Who receives a refund and who funds it? | Release goes to the original funding wallet. Post-completion refund is a separate, full compensating transaction backed by confirmed biller reversal or documented PayLink-funded redress. Retail cash repayment to the buyer is handled at the shop and recorded, not also credited to a buyer wallet. |
| May a refund overdraw an agent who spent the commission? | No. Recover up to the available commission from float, record the shortfall as an agent receivable and recover it from future commissions with separately linked postings. Do not delay the buyer's reversal or rewrite past earnings. |
| Can an operator repair history? | Neither support nor admin may set a balance or force a terminal payment to another state. Resolve discrepancies with evidence and, where money must move, a separately authorized compensating transaction. |
| Can balance storage double as the ledger? | Wallets have no mutable balance columns. Available and Held are sums over committed entries; a wallet row exists to serialize spending. System clearing and revenue accounts are not customer wallets. |
| Which extensions are planned? | NetCo is a Should with its own file contract. SMS and push are mandatory for payment outcomes; email is an optional extra. Notification failure never changes payment success. |

For a retail reversal, assess commission recovery against the agent's **pre-refund** available float. The amount returned for the walk-in buyer must not be used to satisfy the agent's commission debt. Track cash return as `AwaitingCashReturn → CashReturned`: only the original agent may acknowledge a payout on an approved retail case. Send the buyer an SMS referencing the case and payout; acknowledgement does not post a second wallet refund.

## 3. Financial and lifecycle contract

### 3.1 Allowed transitions (exhaustive)

| From → to | Required evidence / atomic effect |
|---|---|
| `Initiated → Rejected` | Failed business check; store safe reason and attempt. No hold, dispatch or commission. |
| `Initiated → FundsHeld` | All checks pass under the spending lock; persist quote consumption, exposure, hold and durable dispatch work together. |
| `FundsHeld → SentToBiller` | Dispatcher claims the committed work for its stable reference and records the outbound attempt. For batch, dispatch means inclusion in the sealed outbound batch. Keep the hold. |
| `SentToBiller → Completed` | Matching definitive success; capture once, recognize principal payable and fee, credit commission if applicable. |
| `SentToBiller → Failed` | Definitive business refusal for this reference. A gateway error or unreadable reply alone is not refusal. |
| `SentToBiller → Unknown` | Live timeout, ambiguous transport outcome, or missing expected callback/result past its deadline. Publish “Processing – funds held.” |
| `Unknown → Completed` | Matching authenticated callback, status response or settlement evidence proves receipt. Apply the same capture as immediate success. |
| `Unknown → Failed` | Matching final refusal or definitive non-receipt under section 2. |
| `Failed → Refunded` | Release the original hold once. Record both failure and release transitions in the same database transaction when refusal is applied. |

`Completed`, `Rejected` and `Refunded` are terminal. “Processing” is a display label, not another stored state. An initial “accepted” response leaves a payment in `SentToBiller`. A rejected inquiry has no payment state. Duplicate evidence is a no-op; contrary evidence against a terminal state opens a discrepancy. Payment version, ordered transition history, ledger effects, audit evidence and outbound events for a decision commit together.

### 3.2 Posting contract

Each journal has a unique business event reference, currency, timestamp and signed lines whose sum is zero. Signs below express movement into/out of named buckets; a negative clearing line is valid. Customer and agent `Available` and `Held` must each stay nonnegative at every commit. `Held` must also equal the total of that wallet's outstanding holds. Balances use only committed lines; corrections append linked journals.

| Event | Required signed movements |
|---|---|
| Confirmed simulated card / agent float funding | `−amount` funding clearing; `+amount` recipient Available. Unique confirmed gateway reference; declined or unconfirmed funding posts nothing. |
| Agent cash-in | `−amount` agent Available; `+amount` customer Available in one transaction. No fee or commission. |
| Hold / release | Hold: `−T` payer Available, `+T` payer Held. Release is its exact inverse. |
| Capture | `−T` payer Held, `+P` biller payable, `+F` gross fee income; if `C > 0`, `−C` commission expense bucket, `+C` agent Available (subject to outstanding recovery). |
| Approved post-completion reversal | `+T` original payer Available, `−F` fee income, `−P` biller payable if recoverable, otherwise `−P` PayLink redress account. Reverse commission expense by `+C`; offset `−C` from agent Available and/or the agent-receivable control account. Recovery from future float transfers value to that control account. |

**Worked acceptance example.** An agent starts with `500.00` Available, `0.00` Held, no receivable. For `P=350.00`, `F=2.50`, `C=1.00`, a hold leaves `147.50 / 352.50`. Refusal restores `500.00 / 0.00`. Success instead leaves `148.50 / 0.00`, biller payable `350.00`, gross fee `2.50`, commission expense `1.00`, net fee `1.50`. A later full reversal with sufficient float restores `500.00 / 0.00`; history still contains the successful sale.

### 3.3 Concurrency, recovery and evidence

1. Authenticate and resolve the idempotency record **before** charging velocity, consuming a quote or applying a new rule. Scope keys to actor + operation; uniquely store the key, canonical validated intent hash, resource reference and creation response. Normalize decimal and phone representations before hashing. Serialize simultaneous claims; a rolled-back transaction cannot leave a successful replay record. Retain financial keys for the lifetime of the financial record.
2. Serialize checks and postings for a funding wallet in PostgreSQL; lock multiple wallets in ascending ID order, and use the same lock order across all writers. Serialize terminal evidence by payment ID/version. Enforce uniqueness of hold, capture, release, commission and approved refund at the database boundary. Never wait for external I/O with a wallet lock held.
3. No external call before the hold commits. Persist dispatch reference before transmission; mocks must deduplicate financial submissions by that reference. On restart before dispatch, resume durable work. After an ambiguous send, query by the same reference; resend only if the provider contract makes replay safe. Otherwise retain the hold for reconciliation. A read-only status check cannot cause another payment.
4. Persist events in an outbox in the originating transaction. Workers claim with expiring leases, acknowledge after durable processing and deduplicate by event ID + consumer. On restart, resume overdue work without resetting attempt counters. Use event ID, type/version, payment reference, occurrence time and correlation ID; fetch restricted delivery details through an authorized interface. Consumers may propose a settlement outcome; only Payment Processing applies it.

## 4. Integration contracts

| Provider | Inputs and authoritative result | Failure / recovery contract |
|---|---|---|
| ElectroCo | REST/JSON inquiry by meter → bill ID, billing period, amount; pay **principal only** with PayLink reference. Normally confirms in under 1s. | Support status by reference and final daily settlement. V2 renames fields, takes integer piasters (`350.00 → 35000`) and requires signed requests. Version selection, key use and conversion belong to the ElectroCo adapter. |
| AquaCo | SOAP-style XML over HTTP, water account/meter → invoice and exact amount; nominal 2–4s. Map business refusal codes to safe reasons. | Overpayment is a refusal; malformed XML, transport timeout and ambiguous faults are not. Query status or await settlement. |
| TopUpNet | REST/JSON recharge to normalized phone; accepted + external reference, then signed success/failure callback. | Correlate biller, payment reference, amount, currency and event ID. Enforce timestamp freshness (default 5 min) and HMAC over timestamp and raw body using biller-specific secret. Authenticated retries may carry a fresh signature. Unknown or mismatched references are quarantined, not applied. |
| NetCo | No live inquiry. Queue customer-declared amount and internet account. At configured daily Cairo cutoff (default 18:00), seal uniquely identified CSV batch; later authorizations wait for next cutoff. | Each row belongs to one batch; retries reuse identical bytes, batch ID and row references. Expect next-day results by 10:00 Cairo; overdue rows enter `Unknown`. No live status query where unsupported. |

**File contract (local mocks).** UTF-8 CSV with a header. Outbound: `batchId,paymentRef,serviceCode,accountRef,principal,currency`. Results/settlement: `paymentRef,externalRef,principal,currency,outcome`; outcome `paid` or `refused`. A trusted manifest identifies biller, file ID, schema version, business date, covered interval/batch, completeness flag, row count, principal control total and SHA-256 digest. Authenticate the upload/source independently of the digest. Reject the whole input on bad schema, invalid totals/hash, unsupported currency or contradictory rows. Identical duplicate rows count as physical rows for file validation, then match once. Preserve source identity and row numbers. Same file ID and digest returns the prior run; changed content with the same ID is quarantined. A missing file raises an alert, never an empty final settlement.

## 5. Functional requirements and acceptance criteria

Story IDs from the draft are stable; the FR column maps to the reference brief even where numbering differs. New stories have no external FR. Each row is independently verifiable; the shared rules above are part of its acceptance criteria.

### Accounts, float and catalog

| Story / source | Priority | User need | Given / When / Then |
|---|---|---|---|
| US-01 / FR-1 | Must | As a customer I can register to start a wallet. | **Given** a unique normalized phone/email, name and valid password, **when** registration commits, **then** one Active Basic customer owns one empty EGP wallet; duplicate identity returns 409 without creating either record. |
| US-02 / FR-2 | Should | As a customer I can request verification for a higher allowance. | **Given** Basic KYC, **when** I submit synthetic identity evidence, **then** one pending case is visible; only staff approval changes the tier and logs who decided. Rejection records a reason and keeps Basic. |
| US-03 / FR-3 | Must | As a payer I can explain my balance. | **Given** funding, a hold and a released payment, **when** I view my wallet, **then** separate Available/Held and cursor-paged entries with time, type, signed amount and reference reconcile to the ledger. |
| US-04 / FR-4 | Must | As a customer I can fund my wallet by card simulation or agent cash. | **Given** positive amount and new key, **when** card confirmation or funded agent cash-in succeeds, **then** post the corresponding balanced journal once. Decline, unknown confirmation, blocked initiator or insufficient float yields no credit. |
| US-05 / FR-5 | Must | As an auditor I can reconstruct every balance. | **Given** any money event, **when** committed, **then** its complete balanced journal is visible or none of it is; application credentials cannot update or delete posted lines. |
| US-06 / FR-6 | Must | As an admin I can manage billers and their services independently. | **Given** a registered adapter, **when** I create, edit or disable a biller/service with valid typed fields and bounds, **then** new catalog reads reflect the change; disabled services reject new quotes/payments and still settle prior holds. |
| US-07 / FR-7 | Must | As a payer I can discover what a service requires. | **Given** active and disabled services, **when** I browse, **then** only active offerings show category, input definitions, bounds and inquiry mode; required meter/phone fields are validated server-side. |

### Payment, pricing and risk

| Story / source | Priority | User need | Given / When / Then |
|---|---|---|---|
| US-08 / FR-8 | Must | As a payer I can see the price before consenting. | **Given** valid service inputs, **when** inquiry succeeds, **then** return quote ID, amount source, expiry, P/F/T and currency; if live inquiry times out, return no payable quote and reserve nothing. |
| US-09 / FR-9 | Must | As a customer I can settle a bill from my wallet. | **Given** my valid quote and enough money, **when** I authorize its total and the biller confirms, **then** one reference reaches Completed with one capture and receipt. |
| US-10 / FR-10 | Must | As a client I can retry without buying twice. | **Given** two concurrent or sequential submissions with the same actor, operation and key, **when** their canonical intents match, **then** both receive the original status/body/reference with one hold and logical dispatch; different intent returns 409. |
| US-11 / FR-11 | Must | As support I can trust the recorded payment state. | **Given** each state in §3.1, **when** a transition is requested, **then** only a listed edge with its evidence commits; any other leaves state, journal and transition history unchanged. |
| US-12 / FR-12 | Must | As a payer I want refused payments returned in full. | **Given** a valid payment, **when** observed by the mock, **then** a committed hold for T already exists; on definitive refusal record Failed then Refunded and restore T once. |
| US-13 / FR-13 | Must | As a payer I can wait safely for an uncertain outcome. | **Given** a live request without definitive response at 10s, **when** its deadline passes, **then** show Processing, retain T and persist status checks per §2. After three inconclusive checks leave Unknown for settlement. |
| US-14 / FR-14 | Must | As a recharge buyer I can receive the final result later. | **Given** an accepted recharge, **when** two authentic successes arrive, **then** the first captures, the duplicate is acknowledged and logged with no extra posting. A valid refusal instead releases T. |
| US-15 / FR-15 | Must | As an integrator I can add a provider without rewriting payments. | **Given** the three live mocks, **when** each native contract or ElectroCo v2 runs through the same payment port, **then** core callers receive the same normalized outcomes; a failed peer cannot consume all dispatch capacity. |
| US-16 / FR-16 | Must | As a payer I am charged the advertised fee. | **Given** the rules in §2, **when** pricing utility, mobile, tier-boundary and promo cases, **then** the quoted and posted fee agrees to the piaster; a waiver applies only to the selected biller and interval. |
| US-17 / FR-17 | Should | As an agent I can sell to a walk-in and earn commission. | **Given** verified agent float and a buyer phone, **when** the sale completes, **then** debit agent float, credit C once and show both references; refusal yields no commission. No buyer wallet is required or debited. |
| US-18 / FR-18 | Must | As a payer I know why a risk check declined me. | **Given** a valid authorization intent, **when** principal breaches effective bounds or T exceeds remaining daily capacity, **then** reject with the specific reason, no hold and no call. Two racing holds cannot jointly breach either funds or daily limit. |
| US-19 / FR-19 | Should | As a risk operator I can slow abnormal spending. | **Given** five distinct attempts in the window, **when** the sixth arrives, **then** refuse and block for ten minutes; existing settlements continue, and an expired velocity block alone no longer prevents a payment. |

### Operations, receipts and controls

| Story / source | Priority | User need | Given / When / Then |
|---|---|---|---|
| US-20 / FR-20 | Must | As support I can trace a customer reference. | **Given** a payment reference, **when** I search, **then** I see the funding channel, masked destination, snapshot amounts, transitions, external refs, linked postings, retry/receipt state and open discrepancies in time order. |
| US-21 / FR-21 | Should | As support I can restrict or restore new spending. | **Given** a reason, **when** I set or remove a named block, **then** it takes effect before the next reservation and is audited; clearing velocity cannot clear a manual block. Read-only history, refunds and pending settlements remain available. |
| US-22 / FR-24 | Should | As admin I can change prices and limits without deployment. | **Given** a current rule version, **when** I submit a valid update, **then** new checks use it and the old version remains auditable. Reject stale versions, invalid ranges and overlapping promotions without partial changes. |
| US-23 / FR-25 | Must | As an auditor I can attribute financial and privileged actions. | **Given** a posting or admin/support mutation, **when** it commits, **then** an immutable audit record links actor (or job), action, subject, UTC instant, correlation, reason and masked changes to the transaction; audit failure rolls back the action. |
| US-24 / FR-27 | Could | As a payer I can dispute a completed payment. | **Given** my Completed payment, **when** I request a full refund with a reason, **then** support may decline or approve with evidence. One approval posts the §3.2 reversal to the original payer, keeps Completed and returns a distinct refund reference. Repeated approvals cannot credit twice. |
| US-25 / FR-28 | Could | As finance I can close a business day. | **Given** a Cairo date, **when** I run the daily report, **then** it shows per-biller counts, completed principal, gross fees, commissions, refunds, net fee income and failures; reconcile postings by date, count a failure once, and show pending totals separately. |
| US-26 / FR-22 | Must | As a buyer I receive proof of success or failure. | **Given** Completed or a released refusal, **when** the event commits, **then** queue SMS and push with reference, biller, P/F/T, outcome and safe reason. Direct: both to payer; retail: SMS to buyer, push to agent. Missing device records a channel failure; receipt remains retrievable. |
| US-27 / FR-23 | Should | As support I can distinguish lost receipts from lost payments. | **Given** SMS fails but push succeeds, **when** all three SMS retries fail, **then** only SMS becomes Undelivered after four attempts; wallet and payment are unchanged. |
| US-28 / FR-26 | Should | As finance I can compare both sides of settlement. | **Given** a validated final file, **when** processed, **then** match by biller/reference, principal and currency, apply definitive outcomes once and report missing-local, missing-external, amount or status conflicts; record totals even for a zero-difference run. HC-07 detection is Must. |
| US-29 / SEC-01 | Must | As an account holder I control access to my resources. | **Given** a valid JWT, **when** an owner reads a payment or ledger, **then** only that owner's data is returned; another owner receives 403, missing/expired credentials 401, and privileged routes require the named role. |
| US-30 / SEC-02 | Must | As a biller I can submit authenticated, replay-safe evidence. | **Given** callback input, **when** signature or freshness fails, **then** return 401 with no financial effect. A valid duplicate returns 200; valid conflicting evidence is preserved for investigation and cannot overwrite a terminal state. |
| US-31 / INT-01 | Must | As finance I can detect a broken ledger. | **Given** a day's journals, **when** the integrity job runs, **then** report every nonzero journal sum, negative wallet bucket, mismatch to outstanding holds or missing audit link by reference; a clean run reports zero variance. |
| US-32 / BAT-01 | Should | As a batch operator I can settle internet payments. | **Given** held NetCo payments on either side of cutoff, **when** export and next-day import run twice, **then** each reference belongs to one batch and has at most one final posting; overdue unresolved rows remain held. |

### Additional workflows identified in analysis

| Story | Priority | User need | Given / When / Then |
|---|---|---|---|
| US-33 | Must | As a user I can sign in and end a session. | **Given** valid credentials, **when** I log in, **then** issue a short-lived access token and revocable rotating refresh credential. Logout invalidates that session; replay of a retired refresh credential revokes its token family. |
| US-34 | Must | As a payer I approve one specific price. | **Given** an expired, differently priced, already spent or foreign quote, **when** used with a new key, **then** no hold or call occurs. Return expiry/conflict or ownership error and prompt for a new inquiry where appropriate. |
| US-35 | Must | As an agent I can obtain and track working float. | **Given** an admin-provisioned agent, **when** simulated funding is confirmed, **then** credit float once against clearing. Given two cash-ins exceeding combined float, only an affordable transfer commits, with both sides sharing a reference. |
| US-36 | Must | As operations I can resume interrupted payment work. | **Given** a crash after the hold or after biller success but before local capture, **when** workers restart, **then** resume or query the stable reference under §3.3; at most one provider debit and one capture occur. |
| US-37 | Must | As support I can investigate inconsistent financial evidence. | **Given** incompatible callback/settlement evidence, **when** recorded, **then** create one open case per conflict with evidence and owner; resolution requires a reason, retains history and does not itself move money. |
| US-38 | Must | As operations I can replay asynchronous work safely. | **Given** a broker outage or consumer restart, **when** service resumes, **then** committed outbox messages are eventually delivered; repeated events produce one logical receipt per channel and one reconciliation decision. Exhausted technical failures enter a visible dead-letter queue. |
| US-39 | Should | As a customer I can recover a lost login. | **Given** a registered address, **when** recovery is requested, **then** return the same response as for an unknown address and deliver a single-use expiring reset to the registered mock channel. Success revokes existing sessions and does not change wallet ownership. |
| US-40 | Must | As a mobile user I can track a payment after disconnecting. | **Given** I authorized a payment and lost connectivity, **when** the app resumes, **then** recover by reference/history or retry the same intent/key, display current state and never invite a second charge while the first is unresolved. |
| US-41 | Should | As a recipient I can manage delivery destinations. | **Given** an authenticated device, **when** I register or remove it, **then** subsequent pushes target only current devices; optional email preference cannot disable mandatory transaction SMS. Mock delivery remains testable without a physical handset. |
| US-42 | Must | As a deployment operator I can tell why the stack cannot serve traffic. | **Given** database loss or a stopped broker, **when** probes and monitoring run, **then** database loss fails API readiness, broker loss shows backlog/degraded delivery, and liveness does not restart a healthy API solely for a downstream outage. |

## 6. Interfaces and access contract

Use OpenAPI for every HTTP operation, including error examples, security scheme, parameters, required/nullable fields, enum values and async response links. Paths in the following inventory are relative to `/api` except `/health`, `/health/live` and `/health/ready`, which are root paths. Each method/path pair is an operation; status lookup, replay and non-HTTP work are distinct contracts.

| Operation(s) | Caller | Request → result | Stories |
|---|---|---|---|
| `POST /auth/register` | Public | name, email, phone, password → 201 Basic customer | US-01 |
| `POST /auth/login`; `POST /auth/refresh`; `POST /auth/logout` | Public credentials / session holder | login or rotate → tokens; end session → 204 | US-29, US-33 |
| `POST /auth/password-reset/requests`; `POST /auth/password-reset/confirm` | Public / reset holder | address → 202; token + new password → 204 | US-39 |
| `POST /accounts/kyc/upgrade`; `GET /accounts/me/kyc` | Customer | synthetic evidence → case; read tier and latest decision | US-02 |
| `GET /support/kyc-requests`; `POST /support/kyc-requests/{id}/decision` | Support | pending queue; approve/decline + reason → decision | US-02 |
| `POST /admin/agents` | Admin | verified synthetic agent identity → account and empty float | US-35 |
| `GET /wallets/me`; `GET /wallets/me/ledger` | Customer, Agent | balances/currency; paged postings with references | US-03, US-05 |
| `POST /wallets/topup/card`; `GET /wallets/me/topups/{ref}` | Customer, Agent | amount + simulated token → funding reference/status; own lookup | US-04, US-35 |
| `POST /wallets/topup/agent-cash` | Agent | customer phone + amount → atomic transfer receipt | US-04, US-35 |
| `GET /billers`; `GET /billers/{code}/services` | Customer, Agent | active catalog and input schemas | US-07 |
| `POST /admin/billers`; `PUT /admin/billers/{code}` | Admin | validated metadata/adapter and active flag → catalog version | US-06 |
| `POST /admin/billers/{code}/services`; `PUT /admin/billers/{code}/services/{service}` | Admin | field schema, mode, bounds and active flag → service version | US-06 |
| `POST /bills/inquire` | Customer, Agent | service, fields, declared principal if applicable → quote, expiry, P/F/T | US-08, US-16, US-34 |
| `POST /payments`; `POST /agent/payments` | Customer / Agent respectively | quote ID, authorized total; agent also binds walk-in phone → payment reference and status URL | US-09–US-13, US-17–US-19 |
| `GET /payments`; `GET /payments/{reference}` | Customer, Agent | own paged payments; status, reason and receipt breakdown | US-03, US-26, US-40 |
| `POST /webhooks/{billerCode}` | Signed biller | event, outcome and correlation fields → acknowledgement after durable handling | US-14, US-30 |
| `POST /payments/{reference}/refund-requests`; `GET /payments/{reference}/refund-requests` | Funding owner | reason → case; own decisions and refund reference | US-24 |
| `GET /support/refund-requests`; `POST /support/refund-requests/{id}/approve`; `POST /support/refund-requests/{id}/decline` | Support | queue; decision + reason/evidence/funding basis → case + posting reference if approved | US-24 |
| `POST /agent/refund-requests/{id}/cash-return` | Original agent | cash-return reference → audited acknowledgement for buyer receipt | US-24 |
| `GET /support/payments/{reference}` | Support, scoped Admin | masked full timeline and evidence links | US-20 |
| `POST /support/accounts/{id}/block`; `POST /support/accounts/{id}/unblock` | Support | restriction type, reason, optional expiry → active restrictions | US-21 |
| `GET /admin/configs`; `PUT /admin/configs/{ruleKey}` | Admin | read versions; edit rule, effective window and reason → version | US-22 |
| `POST /admin/reconciliation/{billerCode}`; `GET /admin/reconciliation/runs/{id}` | Finance Admin | trusted file + manifest → 202 run ID; poll summary, rows and exceptions | US-28, US-32 |
| `GET /support/discrepancies`; `POST /support/discrepancies/{id}/resolution` | Support, Finance Admin | paged cases; evidence, assignee and disposition → audited case | US-37 |
| `GET /admin/reports/daily`; `GET /admin/reports/ledger-integrity` | Finance Admin | business date → per-biller totals or invariant violations | US-25, US-31 |
| `GET /audit/events` | Auditor, scoped Admin | paged, masked, time/entity-filtered evidence | US-23 |
| `POST /accounts/me/devices`; `DELETE /accounts/me/devices/{id}`; `PUT /accounts/me/notification-preferences` | Customer, Agent | bind/remove own device, set email opt-in → effective destinations | US-26, US-41 |
| `GET /health/live`; `GET /health/ready` (root) | Local probe | 200 live; 200 ready or 503 unavailable; no secrets | US-42 |
| `GET /health` (root) | Local probe / Compose | Phase 1 PostgreSQL-backed readiness check; retain as an alias for readiness when separate probes are introduced. Return 503 if the API is running but cannot access the required database schema. | US-42 |
| `GET /system/info` | Local operator | Service name, build/phase identifier and UTC timestamp; informational only. A static status field is not evidence of readiness. | US-42 |

**Transport conventions.** Monetary fields are decimal strings such as `"352.50"` with `"currency":"EGP"`; timestamps are ISO 8601 UTC. Never use a JavaScript binary float to compute a payable amount. Require `Idempotency-Key` on payment, top-up, cash-in, refund creation/decision and retail cash-return commands. Other decisions must enforce a unique resource version/event to prevent reapplication. Catalog/config edits require `If-Match` on existing resources (412 stale). List APIs use an opaque cursor, stable `(timestamp,id)` order, default 25 and maximum 100 rows; filters cannot enlarge access scope.

**Creation and errors.** Successful payment authorization returns **202**, a durable reference and `Location`, before external completion; replay returns that original response. A business rejection before hold returns **422** with reason and reference if a payment was initiated. Bad syntax/missing key 400; anonymous 401; unauthorized role/owner 403; nonexistent authorized lookup 404; key conflict/consumed or stale quote 409; velocity block 429 with `Retry-After`; unavailable inquiry 503/504. Disabled services return 422. Problem Details includes a stable machine code, safe message, correlation ID and field errors where relevant. An HTTP or network timeout at the client is never a refund instruction.

**Example: direct authorization**

```http
POST /api/payments
Idempotency-Key: sara-sale-001
Authorization: Bearer <session-token>
Content-Type: application/json

{"quoteId":"q-101","authorizedTotal":"352.50","currency":"EGP"}
```

```http
HTTP/1.1 202 Accepted
Location: /api/payments/PL-101
Content-Type: application/json

{"reference":"PL-101","state":"FundsHeld","statusUrl":"/api/payments/PL-101"}
```

`GET /api/payments/PL-101` may subsequently return `Unknown` with `fundsHeld:"352.50"` or `Completed` with `fundsHeld:"0.00"`. The mock saw `principal:"350.00"` in both cases.

**Client acceptance.** Customer flow: register/login → fund → browse → validate bill fields → review quote and fee → explicitly confirm → track → retrieve receipt/dispute. Agent flow adds float check, buyer phone confirmation and a distinct cash-in versus bill-sale choice. Staff queues expose only actions authorized for the signed-in role and require a reason for decisions. Every form has loading, validation, empty, unavailable and retry states; distinguish “funds reserved” from “paid” in text, not just color. Backend authorization is required even when a control is hidden.

## 7. Data ownership and delivery architecture

| Owner | Authoritative records | Interface and boundary |
|---|---|---|
| Accounts & Wallet | Users, sessions, KYC cases, restrictions, wallets, journals, ledger entries, top-ups, refund requests, agent receivables | Authenticate, authorize, reserve, capture, release, compensate. Only wallet commands append postings. Unique wallet per owner/currency. |
| Biller Catalog | Billers, services, versioned input schemas | Active offerings and validated definitions; no protocol parsing. Historical payments retain original service identity. |
| Fees & Commissions | Fee schedules, promotions, commission rule versions | Deterministic pricing Strategy; no direct wallet writes. |
| Fraud Checks | Versioned limit policies, attempt records, daily reservations | Ordered checks for block, velocity, bounds and daily exposure under the same reservation transaction. |
| Payment Processing | Quotes, payments, transitions, idempotency records, dispatch work | State model and orchestration; stable payment reference and one active hold per payment. |
| Biller Integration | Adapter configuration, external refs, callback inbox, retry jobs, batch manifests/rows | Adapter + Factory behind inquiry/pay/status interfaces; isolate provider deadlines, concurrency and configuration. |
| Notifications | Destinations/preferences, templates, delivery attempts and consumer inbox | Consume committed outcome events; deduplicate by event/channel/destination. Provider idempotency reference required in mocks for replay after send-before-ack. |
| Reconciliation | File identities, runs, normalized lines, discrepancies and resolutions | Compare files against payment snapshots, issue evidence-backed commands to Payment Processing, own case history. |
| Audit / infrastructure | Audit records, outbox and consumer checkpoints | Each business command writes evidence transactionally. Reporting reads projections or authoritative views; it cannot mutate source records. |

Persist foreign keys or stable cross-module IDs, uniqueness constraints and indexes for normalized identity, payment reference, wallet/bucket, invoice identity, business date, idempotency scope and due jobs. Store schema changes as reviewed migrations. Reject deletions of referenced financial entities; disable/version them. Only synthetic KYC, card tokens and contacts are used locally. Application logs, traces, events and audit diffs must omit passwords, tokens, signing secrets, raw identity evidence, full mobile numbers and card data. Keep financial/audit evidence and deduplication links for the dataset lifetime; purge expired reset secrets and unneeded delivery payloads after 30 days. Legal retention for real customers requires a separate policy before live onboarding.

Start with a hexagonal modular monolith: modules expose application ports, own writes and tests, and can share one PostgreSQL transaction for payment decisions. Use State for legal edges, Strategy for pricing, Chain of Responsibility for fraud, Adapter/Factory for protocols and event subscribers for receipts. In Phase 2 move Notifications and Reconciliation to durable broker-backed workers (e.g., RabbitMQ); the financial posting transaction stays local. Both forms must pass the same acceptance cases. Record decisions on architecture, communication and data ownership, comparing alternatives and failure costs.

### 7.1 Where the responsibilities live

The solution has four production projects organized **by layer**. Organize features **within** those projects by the owners in the table above. A separate deployable or class library per business module is not required.

| Project or path | Responsibility and acceptance boundary |
|---|---|
| `src/PayLink.Domain` | Owns `SharedKernel/Money`, payment states and business invariants. No dependencies on ASP.NET, EF Core, HTTP or other PayLink layers. |
| `src/PayLink.Application` | Depends on Domain. Defines use cases, transaction boundaries and ports for wallets, provider operations, events and time. Provider-specific fields and protocols do not appear in these contracts. |
| `src/PayLink.Infrastructure` | Implements the ports using EF Core 10, Npgsql/PostgreSQL 17 and provider-specific HTTP resilience. Owns `Persistence/PayLinkDbContext` and versioned migrations in `Persistence/Migrations`. Payment submissions follow §3.3 rather than a generic HTTP retry policy. |
| `src/PayLink.Api` | Controller-based API and composition root for Application and Infrastructure. Owns authentication, authorization, OpenAPI/Swagger and probes; controllers delegate posting and pricing decisions. |
| `tests/PayLink.Domain.Tests`; `tests/PayLink.Integration.Tests` | xUnit domain tests verify arithmetic, business rules and state edges; integration tests exercise the API, migrated PostgreSQL constraints, mock contracts and restart/replay behavior. NFR-04 counts provider code in its module slice, not the entire Infrastructure project as an allowed change area. |
| `mocks/PayLink.MockBillerHost` | One image, separate Compose instances. `BILLER_MODE` selects the exposed provider contract as well as its identity: e.g., AquaCo must not accept an ElectroCo payment route. Each instance has independent failure controls and reference history. |

### 7.2 Persistence baseline and required extensions

The outline names **15 initial tables**. Keep the useful mappings and extend them with migrations as workflows ship. The acceptance criterion is the behavior below, not a final table count.

| Foundation tables | Required behavior before the corresponding feature ships |
|---|---|
| `Users`, `Wallets`, `LedgerEntries` | Normalize email as well as phone before unique checks. Keep balances derived. Add journal identity and posting accounts for clearing, biller payables, fee income and agent recovery; wallet-only lines cannot express §3.2. Enforce append-only access and prohibit cascading deletion of financial history. |
| `Billers`, `FeeAndLimitConfigs` | Retain typed amounts and validated schemas; represent independently disabled services and effective-dated rule versions. A single overwriteable row per rule cannot explain historical prices. |
| `Payments`, `PaymentStateTransitions`, `PaymentRetrySchedules`, `IdempotencyRecords` | Store quote/intent, funding wallet, dates, amounts and ordered evidence. Use **one uniqueness scope: `(actor, operation, key)`** on the command record, with a link to its payment where applicable. Remove the sample's global unique payment-key constraint. Two users sending the same key for different purchases must both succeed; replay by either user must return only their own result. |
| `RefundRequests`, `NotificationDeliveries` | Link a decision to its unique compensating journal. Uniquely identify each logical receipt by event, channel and destination; preserve individual attempts independently of delivery status. |
| `ReconciliationRuns`, `ReconciliationDiscrepancies` | Persist file identity, digest, coverage, validated totals and evidence per discrepancy. A missing local or external amount is absent, not `0.00`. |
| `AuditLogs`, `OutboxMessages` | Persist correlation and event identity with the business transaction. Add worker leases and consumer checkpoints/inboxes; a publisher's processed timestamp alone cannot prove consumer completion. |

Migrations must also represent durable quotes, invoices, funding confirmations, session/recovery records, role-specific restrictions, file/batch rows and other owned records from §7 when needed. Apply the checked-in migration chain on a fresh database and on a populated previous version. Existing references and balances must survive, and an unsuccessful migration must not report readiness. Use a separate migration identity; the running API must not need permission to alter the schema or overwrite ledger history.

**Money boundary example:** `105.00 × 0.015` yields `1.58 EGP`. The domain rejects adding EGP and USD; the public API accepts EGP only and rejects `"105.001"` before it reaches a rounding constructor. Thus internal fee rounding cannot silently change a customer's entered principal.

## 8. Quality requirements and measurement

Targets apply to the local Compose reference environment using synthetic data. Record hardware, image versions, seed, mock delays, workload, UTC interval and actual numbers with each run. Default priority Must unless marked Should.

| ID | Acceptance target | Evidence to collect |
|---|---|---|
| NFR-01 Correctness | Zero duplicate captures, negative wallet buckets, unbalanced journals or orphan holds across all concurrent/replayed scenarios. | Real PostgreSQL integration tests; query every journal, bucket and payment effect after each run. |
| NFR-02 Throughput | Sustain 100 distinct valid payments/s for 60s against healthy live mocks. All 6,000 accepted, zero 5xx/deadlocks, 6,000 unique completions within 60s after input stops using prompt success callbacks. | k6/NBomber with pre-funded independent wallets, valid single-use quotes and active risk rules; report accepted **and** completed throughput, p95 and backlog. Do not count duplicates or rejected traffic. |
| NFR-03 Isolation | With one live biller timing out, all 100 eligible payments sent to a healthy peer complete; with SMS returning 503, all 100 confirmed payments remain Completed. | Inject per-provider faults; compare payment, hold and delivery records. |
| NFR-04 Extensibility | Zero production code changes outside the biller integration and its configuration for a new provider or ElectroCo v2. | Adapter contract tests and change diff; list mock/test fixture changes separately. |
| NFR-05 Audit | 100% of financial journals and privileged mutations join to immutable actor/time/reason evidence. | Assert no missing links, test failed transactions and denied UPDATE/DELETE with application credentials. |
| NFR-06 Testability | Domain line coverage **above 70%** in CI; all legal edges, disallowed terminal transitions and eight hard cases exercised. | xUnit, Testcontainers PostgreSQL, coverage report scoped to domain assemblies; missing or below-target report fails the build. |
| NFR-07 API latency (Should) | p95 ≤ 500 ms for local wallet/status reads and payment authorization excluding external dispatch, at 100 requests/s after warm-up. | Timed mixed workload with ledger history; report endpoint percentiles separately. |
| NFR-08 Recovery | No lost committed work after process/broker restart; eligible overdue jobs resume within 60s of restored dependencies. | Stop worker before and after side effects; compare IDs, postings and deliveries after restart. |
| NFR-09 Security/privacy | All role/ownership negative cases denied; zero secret or raw identity values from seeded canaries in logs, errors and broker envelopes. | Automated access matrix and output scan. Use salted adaptive password hashing, validated JWT issuer/audience/expiry, TLS outside loopback and environment-injected secrets. |
| NFR-10 Operability | Every payment traceable API → provider attempt → journal → event by reference; alert within 5 min of overdue batches, exhausted retries or undelivered backlog. | Probe tests, synthetic incident, structured logs and metrics for pending age, queue depth, provider latency, failures and ledger variance; no personal identifiers as metric labels. |
| NFR-11 Restore (Should) | Restore local data to a fresh stack within 30 min from a backup at most 24h old. Before resuming dispatch, reconcile the backup gap with provider records. | Timed restore drill with a known journal and a payment confirmed after backup; verify invariants and prevent repeat dispatch. |
| NFR-12 Usability (Should) | Complete direct payment with keyboard alone at 360px and desktop widths; all financial states, field errors and fee breakdowns readable without color; zero unlabeled controls on checkout. | Keyboard walkthrough, screen-reader status announcement and accessibility scan on quote, confirm and receipt screens. |

## 9. Acceptance matrix and release evidence

Run the financial cases against the real database and controllable biller mocks. Use a controllable clock for deadlines and Cairo date boundaries. Assert customer-visible responses, actual external call counts, state history, journal rows and audit/event counts; an HTTP 200 alone is not proof of payment.

| Case | Setup / stimulus | Required observation | Traces to |
|---|---|---|---|
| HC-01 | Same payment key twice, including simultaneous requests and a lost first response | Identical creation result, one reference, one original biller pay call, one hold and one capture. | US-09, US-10 |
| HC-02 | ElectroCo takes 12s | At 10s status is Processing/Unknown and full T remains held. Later positive evidence captures once; no new pay call. | US-11, US-13 |
| HC-03 | AquaCo returns a business refusal | Failed and Refunded recorded, Available restored, no fee/commission, SMS explains refusal. | US-12, US-26 |
| HC-04 | Two valid different bills race; wallet covers one | One reservation, one Rejected; exactly one biller call; no committed negative balance. | US-05, US-10, US-18 |
| HC-05 | SMS returns 503 throughout | Payment completes; four SMS attempts total → Undelivered; push remains delivered once. | US-26, US-27 |
| HC-06 | TopUpNet sends success twice for an agent sale | Both acknowledged, duplicate logged, one capture, one commission and one pair of logical outcome deliveries. | US-14, US-17, US-30 |
| HC-07 | Final file says paid for a locally failed/released payment | Discrepancy contains both references and original evidence; no second debit or state edit. | US-20, US-28, US-37 |
| HC-08 | Add a mock provider, then switch ElectroCo to v2 | Existing payment tests still pass; verify renamed fields, exact piasters and signatures at mock boundary and inspect change scope. | US-15, NFR-04 |
| AC-09 | Quote expires, fee changes, promotion ends or service is disabled between inquiry and authorization | Fresh consent or rejection before hold; previously held amounts never repriced. | US-06, US-16, US-34 |
| AC-10 | Concurrent holds at daily cap; retry at Cairo midnight / DST change | Equality accepted, excess rejected; pending charge attributed to original authorization day; replay does not consume next day's limit. | US-10, US-18 |
| AC-11 | Worker dies after provider commits; callback and status response race on restart | One authoritative capture, one set of postings/outcome events; accepted work survives broker downtime. | US-30, US-36, US-38 |
| AC-12 | Partial/invalid file omits an Unknown, then definitive final file covers it | First input cannot release funds; final confirmed absence releases once; re-import is a no-op. | US-13, US-28 |
| AC-13 | Agent already spent commission; staff approves refund twice | Full T returned to float once, shortfall tracked, no negative balance, same Completed sale and one approved case. | US-17, US-24, US-31 |
| AC-14 | Declined card, duplicate confirmation, simultaneous cash-ins | Only valid unique funding posts; debits and credits of each transfer commit together. | US-04, US-35 |
| AC-15 | Foreign resource, untrusted callback, stale admin edit, manual plus velocity block | Denied operation cannot move money; stale version cannot overwrite changes; removing one restriction preserves the other. | US-19, US-21, US-22, US-29, US-30 |
| AC-16 | NetCo missed cutoff, duplicate batch delivery and late result | One export identity per row; unpaid hold persists to next eligible batch/evidence; one final posting. | US-32, US-36 |

**Phase 1 acceptance — 25 November.** Review this SRS against the use-case, domain, payment/refund sequence, state and ER diagram sources. Tag the reviewed requirements, design, prompt log and runnable Compose/CI skeleton as `phase-1`. Capture only observed results.

| Foundation check | Pass condition |
|---|---|
| Clean-clone startup | README quick start brings up `paylink-api` (host port 8080), `postgres` (17, named data volume), `electroco-mock`, `aquaco-mock` and `topupnet-mock` (default local ports 5001–5003) using the root and mock multi-stage Dockerfiles. Runtime containers for the API and mocks run as non-root; credentials are supplied locally. Migrations complete before readiness; restart preserves data. |
| Operator smoke check | At `localhost:8080`, `/health` succeeds against the migrated database, `/api/system/info` identifies the build, and `/swagger` exposes the phase's API document. Verify `/health` on each mock independently. A responding mock stub proves it started; final contract tests must also exercise refusal, reference lookup, delayed callbacks and duplicate events. |
| CI and merge | `.github/workflows/ci-cd.yml` uses the checked-in solution filename consistently. `build-lint-test` restores, checks formatting, builds and runs the baseline Money tests; `docker-verify` builds images and checks the disposable Compose stack. Both checks and one teammate's approval are required before merging to protected `main` in the private repository; instructor/TAs have access. |

**Final acceptance — 18 December.** Provide one Dockerfile per runnable project component and a Compose stack for API, PostgreSQL, mocks, workers, broker and client. Every push builds, lints, tests, reports coverage and builds images. Protected `main` deploys locally, applies compatible migrations and checks readiness plus a synthetic payment. Document rollback to prior image versions without deleting volumes or replaying financial instructions. Verify clean startup using the README, tagged `final`.

The final test job must execute **both** test projects, retain results and enforce NFR-06; generating a coverage summary alone does not gate a build. A hosted runner starting and destroying a disposable stack is a smoke test. Final deployment must update the persistent local target, record the deployed image revisions and preserve its PostgreSQL volume across deploy and rollback.

The release record links story IDs to tests, observed NFR measurements, eight hard-case runs, evidence of red/green/refactor for three features, pattern notes, architecture decisions, ElectroCo change diff, deployment/rollback evidence, report and demo. The Product lead records deferred Should/Could items; Quality verifies the gates; Architecture and Integration review the money and provider contracts. Team names/IDs are administrative inputs to fill before submission.
