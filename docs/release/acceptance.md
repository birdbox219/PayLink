# PayLink role guides and acceptance scripts

**Candidate pending. No human session or approval has been recorded.** Use this worksheet for #90–98 and #101. The facilitator records a role representative, decision owner, commit SHA, image digests, environment, UTC date, browser, viewport, accessibility needs and agreed session length. Use pseudonymous participant IDs. Offer keyboard, screen reader, zoom, breaks and an alternative input method. Have the participant explain the result before giving hints.

## Before inviting participants

1. Freeze a single revision. Link passing CI, security review, performance and restore reports. Verify the web and API revisions, HTTPS, readiness and a clean Cairo integrity report. If evidence is missing, mark the session exploratory.
2. Use an isolated synthetic database. Provision separate Admin, Support and Auditor logins following [staff setup](../backend-operations.md). Finance needs a supervised Admin session because the server has no Finance-only role. Confirm that broader access is acceptable before proceeding. Never share passwords.
3. Prepare fresh invoices, an empty customer wallet, an approved agent, test reset inbox, KYC fixture, an open discrepancy and two different completed payments awaiting review. Use the local mocks only. Keep a separate refusal fixture and a delayed response fixture. Use a fresh snapshot for each independent script or record all preceding balances. Stop if real data appears.
4. Record each case separately using [results.csv](results.csv). Keep only redacted screenshots or sanitized counts in access-controlled storage. Exclude credentials, names, addresses, phones, raw files, session data and device tokens. Record the evidence owner and deletion date. Do not publish session recordings.

## Customer · #92

- **C1 · US-01,02,33,39.** Register a fresh synthetic identity. Sign out and request password recovery for a known and unknown address. Compare the messages. Use the mock inbox code once, try it again and sign in with the replacement password. Submit a KYC evidence reference under Wallet. Expect indistinguishable recovery responses, rejected reuse and a pending upgrade. After Support approves, refresh and compare the daily limit with the current verified rule.
- **C2 · US-03,04,07–10,40.** At 360px, fund 700.00 EGP with the approved simulated card. Use only the keyboard to select ElectroCo and METER-001. Verify 350.00 principal, 2.50 fee and 352.50 total. Cancel once and check unchanged balance. Confirm, disconnect after submission, reconnect and inspect Recent Payments. Check a single receipt, both references and 347.50 available on completion. Explain which funds are spendable. Repeat with a fresh invoice at desktop width.
- **C3 · US-12–14,24,26,41.** Use a refusing provider and verify full release, then a delayed one and check that pending funds stay held. Inspect a completed receipt, request a full refund with a reason and return after Support review. Verify the original remains completed and the approved refund has a separate reference. Toggle email, reload and confirm mandatory SMS remains active.

## Agent · #93

- **G1 · US-35.** Fund 500.00 float. Cash in 10.00 to the test customer. Verify 490.00 remaining, a 10.00 customer credit, one reference and zero commission. Attempt a transfer beyond available float and verify no second credit.
- **G2 · US-17,24.** Choose Walk-In Buyer, AquaCo and WATER-001. Enter an unregistered synthetic buyer phone. With default rules verify 127.50 total, a separate biller reference, 1.00 commission and 363.50 final float. Repeat with a refusing fixture and check no commission. Request a refund on the completed sale. After approval, return cash, enter the cash receipt reference and check acknowledgment cannot post twice.

## Admin · #94

- **A1 · US-06,35.** Provision an agent with a unique phone. Verify login and float access. Disable a test service, check discovery from another session, restore it and repeat with the biller. Verify unrelated services remain available.
- **A2 · US-16,22,34.** Open Configuration in two tabs. With a hold already pending, change the daily limit and record a reason. Try saving the old tab. Expect a stale version warning, preserved history and unchanged hold. Schedule a single UTC waiver. Reject a second overlapping window. Compare quotes just inside and outside the interval and at another biller. Verify zero waived commission. Restore values through a new version.

## Support · #95

- **S1 · US-02,20,21,27.** Review the customer evidence and decide KYC with a reason. Trace a reference through transitions, postings and receipt attempts. Block spending, verify a fresh payment is refused while an existing hold settles, then lift the block and recheck spending.
- **S2 · US-24,37.** Decline one pending request with evidence. Approve a distinct one using verified reversal evidence or documented redress. Check no financial change on decline and exactly one compensation on replay. Resolve the seeded discrepancy with evidence. Compare journals before and after to confirm that marking it reviewed moved no money.

## Finance · #96

- **F1 · US-25,31,42.** Select the Cairo date under Finance. Compare biller counts, principal, fees, commissions, refund reversals and pending amounts with known postings. Net fee income equals gross fees less commissions and reversed fees plus reversed commissions. Check backlog and integrity. Explain how to investigate a supplied missing-audit finding by reference. Never damage a ledger to create a finding.
- **F2 · US-28,32.** Download an eligible NetCo batch, follow [file exchange](../backend-operations.md), submit the manifest with a wrong signature and check no change. Import the signed result twice. Inspect the run ID, digest, duplicate and discrepancy counts. Check one settlement and continued holds for unresolved rows.

## Auditor · #97

- **R1 · US-05,23,29.** Search Audit Events by payment reference and correlation. Follow a posting and a privileged change to actor, subject, UTC time, reason and masked changes. Compare access with an Admin session. Verify no edit controls and an authorization denial on the protected configuration endpoint. Review the transactional audit rollback test and confirm neither side of a failed change persisted.

## Defects and release decision

Record observed behavior, confusion, assistance and time. Use Pass, Fail or Blocked only after observation. Money loss, privacy exposure or duplicate settlement stops all sessions. A blocked critical workflow prevents promotion. For minor wording or visual defects record impact and owner. Link each failure to its issue, fix and new build. Repeat the failed step and affected financial and role checks on the new build, retaining both results. Require a dated decision from the authorized owner before any release. No response means pending.
