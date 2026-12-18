# Requirements and verification index

[Specification](../requirements.md) · [Human scripts](acceptance.md) · [Release gates](readiness.md)

Each row identifies a related check and its review issue. A link does not certify every acceptance condition. Use the CI artifacts for the candidate SHA, attach separate measurement reports and obtain human decisions before closing the related gates.

| ID | Requirement or scenario | Related check | Issue | Human case |
|---|---|---|---|---|
| US-01 | As a customer I can register to start a wallet. | [CustomerRegistrationApiTests](../../tests/PayLink.Integration.Tests/CustomerRegistrationApiTests.cs) | [#49](https://github.com/birdbox219/PayLink/issues/49) | C1 |
| US-02 | As a customer I can request verification for a higher allowance. | [KycUpgradeApiTests](../../tests/PayLink.Integration.Tests/KycUpgradeApiTests.cs) | [#51](https://github.com/birdbox219/PayLink/issues/51) | C1 |
| US-03 | As a payer I can explain my balance. | [WalletLedgerApiTests](../../tests/PayLink.Integration.Tests/WalletLedgerApiTests.cs) | [#51](https://github.com/birdbox219/PayLink/issues/51) | C2 |
| US-04 | As a customer I can fund my wallet by card simulation or agent cash. | [WalletTopUpApiTests](../../tests/PayLink.Integration.Tests/WalletTopUpApiTests.cs) | [#51](https://github.com/birdbox219/PayLink/issues/51) | C2 |
| US-05 | As an auditor I can reconstruct every balance. | [LedgerJournalIntegrationTests](../../tests/PayLink.Integration.Tests/LedgerJournalIntegrationTests.cs) | [#66](https://github.com/birdbox219/PayLink/issues/66) | R1 |
| US-06 | As an admin I can manage billers and their services independently. | [BillerCatalogApiTests](../../tests/PayLink.Integration.Tests/BillerCatalogApiTests.cs) | [#58](https://github.com/birdbox219/PayLink/issues/58) | A1 |
| US-07 | As a payer I can discover what a service requires. | [ServiceDefinitionTests](../../tests/PayLink.Domain.Tests/ServiceDefinitionTests.cs) | [#52](https://github.com/birdbox219/PayLink/issues/52) | C2 |
| US-08 | As a payer I can see the price before consenting. | [PricingTests](../../tests/PayLink.Integration.Tests/PricingTests.cs) | [#52](https://github.com/birdbox219/PayLink/issues/52) | C2 |
| US-09 | As a customer I can settle a bill from my wallet. | [PaymentRuntimeIntegrationTests](../../tests/PayLink.Integration.Tests/PaymentRuntimeIntegrationTests.cs) | [#53](https://github.com/birdbox219/PayLink/issues/53) | C2 |
| US-10 | As a client I can retry without buying twice. | [PaymentCreationIdempotencyTests](../../tests/PayLink.Domain.Tests/PaymentCreationIdempotencyTests.cs) | [#48](https://github.com/birdbox219/PayLink/issues/48) | C2 |
| US-11 | As support I can trust the recorded payment state. | [PaymentStateMachineTests](../../tests/PayLink.Domain.Tests/PaymentStateMachineTests.cs) | [#59](https://github.com/birdbox219/PayLink/issues/59) | S1 |
| US-12 | As a payer I want refused payments returned in full. | [PaymentDispatchTimelineAndDisputeTests](../../tests/PayLink.Domain.Tests/PaymentDispatchTimelineAndDisputeTests.cs) | [#53](https://github.com/birdbox219/PayLink/issues/53) | C3 |
| US-13 | As a payer I can wait safely for an uncertain outcome. | [PaymentDispatchTimelineAndDisputeTests](../../tests/PayLink.Domain.Tests/PaymentDispatchTimelineAndDisputeTests.cs) | [#53](https://github.com/birdbox219/PayLink/issues/53) | C3 |
| US-14 | As a recharge buyer I can receive the final result later. | [TopUpNetContractTests](../../tests/PayLink.Integration.Tests/TopUpNetContractTests.cs) | [#68](https://github.com/birdbox219/PayLink/issues/68) | C3 |
| US-15 | As an integrator I can add a provider without rewriting payments. | [ElectroCoV2ContractTests](../../tests/PayLink.Integration.Tests/ElectroCoV2ContractTests.cs) | [#65](https://github.com/birdbox219/PayLink/issues/65) | - |
| US-16 | As a payer I am charged the advertised fee. | [FeePolicyTests](../../tests/PayLink.Domain.Tests/FeePolicyTests.cs) | [#52](https://github.com/birdbox219/PayLink/issues/52) | A2 |
| US-17 | As an agent I can sell to a walk-in and earn commission. | [AgentFloatAndCashInApiTests](../../tests/PayLink.Integration.Tests/AgentFloatAndCashInApiTests.cs) | [#56](https://github.com/birdbox219/PayLink/issues/56) | G2 |
| US-18 | As a payer I know why a risk check declined me. | [FraudCheckChainTests](../../tests/PayLink.Domain.Tests/FraudCheckChainTests.cs) | [#53](https://github.com/birdbox219/PayLink/issues/53) | S1 |
| US-19 | As a risk operator I can slow abnormal spending. | [BackendCompletionTests](../../tests/PayLink.Integration.Tests/BackendCompletionTests.cs) | [#66](https://github.com/birdbox219/PayLink/issues/66) | S1 |
| US-20 | As support I can trace a customer reference. | [PaymentRuntimeIntegrationTests](../../tests/PayLink.Integration.Tests/PaymentRuntimeIntegrationTests.cs) | [#59](https://github.com/birdbox219/PayLink/issues/59) | S1 |
| US-21 | As support I can restrict or restore new spending. | [ResourceAuthorizationApiTests](../../tests/PayLink.Integration.Tests/ResourceAuthorizationApiTests.cs) | [#59](https://github.com/birdbox219/PayLink/issues/59) | S1 |
| US-22 | As admin I can change prices and limits without deployment. | [PricingTests](../../tests/PayLink.Integration.Tests/PricingTests.cs) | [#58](https://github.com/birdbox219/PayLink/issues/58) | A2 |
| US-23 | As an auditor I can attribute financial and privileged actions. | [TransactionalAuditTests](../../tests/PayLink.Integration.Tests/TransactionalAuditTests.cs) | [#62](https://github.com/birdbox219/PayLink/issues/62) | R1 |
| US-24 | As a payer I can dispute a completed payment. | [RefundAndIntegrityTests](../../tests/PayLink.Integration.Tests/RefundAndIntegrityTests.cs) | [#60](https://github.com/birdbox219/PayLink/issues/60) | S2 |
| US-25 | As finance I can close a business day. | [BackendCompletionTests](../../tests/PayLink.Integration.Tests/BackendCompletionTests.cs) | [#61](https://github.com/birdbox219/PayLink/issues/61) | F1 |
| US-26 | As a buyer I receive proof of success or failure. | [NotificationsIntegrationTests](../../tests/PayLink.Integration.Tests/NotificationsIntegrationTests.cs) | [#54](https://github.com/birdbox219/PayLink/issues/54) | C3 |
| US-27 | As support I can distinguish lost receipts from lost payments. | [NotificationsIntegrationTests](../../tests/PayLink.Integration.Tests/NotificationsIntegrationTests.cs) | [#59](https://github.com/birdbox219/PayLink/issues/59) | S1 |
| US-28 | As finance I can compare both sides of settlement. | [SettlementFileReconciliationTests](../../tests/PayLink.Domain.Tests/SettlementFileReconciliationTests.cs) | [#61](https://github.com/birdbox219/PayLink/issues/61) | F2 |
| US-29 | As an account holder I control access to my resources. | [ResourceAuthorizationApiTests](../../tests/PayLink.Integration.Tests/ResourceAuthorizationApiTests.cs) | [#80](https://github.com/birdbox219/PayLink/issues/80) | R1 |
| US-30 | As a biller I can submit authenticated, replay-safe evidence. | [TopUpNetContractTests](../../tests/PayLink.Integration.Tests/TopUpNetContractTests.cs) | [#65](https://github.com/birdbox219/PayLink/issues/65) | F2 |
| US-31 | As finance I can detect a broken ledger. | [RefundAndIntegrityTests](../../tests/PayLink.Integration.Tests/RefundAndIntegrityTests.cs) | [#61](https://github.com/birdbox219/PayLink/issues/61) | F1 |
| US-32 | As a batch operator I can settle internet payments. | [BackendCompletionTests](../../tests/PayLink.Integration.Tests/BackendCompletionTests.cs) | [#61](https://github.com/birdbox219/PayLink/issues/61) | F2 |
| US-33 | As a user I can sign in and end a session. | [AuthSessionApiTests](../../tests/PayLink.Integration.Tests/AuthSessionApiTests.cs) | [#50](https://github.com/birdbox219/PayLink/issues/50) | C1 |
| US-34 | As a payer I approve one specific price. | [PaymentAuthorizationAndHc01Tests](../../tests/PayLink.Domain.Tests/PaymentAuthorizationAndHc01Tests.cs) | [#52](https://github.com/birdbox219/PayLink/issues/52) | A2 |
| US-35 | As an agent I can obtain and track working float. | [AgentProvisioningApiTests](../../tests/PayLink.Integration.Tests/AgentProvisioningApiTests.cs) | [#55](https://github.com/birdbox219/PayLink/issues/55) | G1 |
| US-36 | As operations I can resume interrupted payment work. | [PaymentRuntimeIntegrationTests](../../tests/PayLink.Integration.Tests/PaymentRuntimeIntegrationTests.cs) | [#78](https://github.com/birdbox219/PayLink/issues/78) | F2 |
| US-37 | As support I can investigate inconsistent financial evidence. | [SettlementEvidenceProcessorTests](../../tests/PayLink.Domain.Tests/SettlementEvidenceProcessorTests.cs) | [#59](https://github.com/birdbox219/PayLink/issues/59) | S2 |
| US-38 | As operations I can replay asynchronous work safely. | [RabbitMqMessagingIntegrationTests](../../tests/PayLink.Integration.Tests/RabbitMqMessagingIntegrationTests.cs) | [#78](https://github.com/birdbox219/PayLink/issues/78) | F2 |
| US-39 | As a customer I can recover a lost login. | [PasswordResetApiTests](../../tests/PayLink.Integration.Tests/PasswordResetApiTests.cs) | [#49](https://github.com/birdbox219/PayLink/issues/49) | C1 |
| US-40 | As a mobile user I can track a payment after disconnecting. | [PaymentCreationIdempotencyTests](../../tests/PayLink.Domain.Tests/PaymentCreationIdempotencyTests.cs) | [#53](https://github.com/birdbox219/PayLink/issues/53) | C2 |
| US-41 | As a recipient I can manage delivery destinations. | [BackendCompletionTests](../../tests/PayLink.Integration.Tests/BackendCompletionTests.cs) | [#54](https://github.com/birdbox219/PayLink/issues/54) | C3 |
| US-42 | As a deployment operator I can tell why the stack cannot serve traffic. | [BackendCompletionTests](../../tests/PayLink.Integration.Tests/BackendCompletionTests.cs) | [#86](https://github.com/birdbox219/PayLink/issues/86) | F1 |
| NFR-01 | Correctness | [LedgerJournalIntegrationTests](../../tests/PayLink.Integration.Tests/LedgerJournalIntegrationTests.cs) | [#66](https://github.com/birdbox219/PayLink/issues/66) | — |
| NFR-02 | Throughput | [payments](../../tests/load/payments.js) | [#74](https://github.com/birdbox219/PayLink/issues/74) | — |
| NFR-03 | Isolation | [PaymentDispatchTimelineAndDisputeTests](../../tests/PayLink.Domain.Tests/PaymentDispatchTimelineAndDisputeTests.cs) | [#77](https://github.com/birdbox219/PayLink/issues/77) | — |
| NFR-04 | Extensibility | [ElectroCoV2ContractTests](../../tests/PayLink.Integration.Tests/ElectroCoV2ContractTests.cs) | [#65](https://github.com/birdbox219/PayLink/issues/65) | — |
| NFR-05 | Audit | [TransactionalAuditTests](../../tests/PayLink.Integration.Tests/TransactionalAuditTests.cs) | [#62](https://github.com/birdbox219/PayLink/issues/62) | — |
| NFR-06 | Testability | [ci-cd](../../.github/workflows/ci-cd.yml) | [#72](https://github.com/birdbox219/PayLink/issues/72) | — |
| NFR-07 | API latency (Should) | [payments](../../tests/load/payments.js) | [#74](https://github.com/birdbox219/PayLink/issues/74) | — |
| NFR-08 | Recovery | [RabbitMqMessagingIntegrationTests](../../tests/PayLink.Integration.Tests/RabbitMqMessagingIntegrationTests.cs) | [#78](https://github.com/birdbox219/PayLink/issues/78) | — |
| NFR-09 | Security/privacy | [ResourceAuthorizationApiTests](../../tests/PayLink.Integration.Tests/ResourceAuthorizationApiTests.cs) | [#80](https://github.com/birdbox219/PayLink/issues/80) | — |
| NFR-10 | Operability | [BackendCompletionTests](../../tests/PayLink.Integration.Tests/BackendCompletionTests.cs) | [#86](https://github.com/birdbox219/PayLink/issues/86) | — |
| NFR-11 | Restore (Should) | [restore](../../tests/operations/restore.sh) | [#87](https://github.com/birdbox219/PayLink/issues/87) | — |
| NFR-12 | Usability (Should) | [journeys](../../tests/e2e/journeys.py) | [#71](https://github.com/birdbox219/PayLink/issues/71) | — |
| HC-01 | Same payment key twice, including simultaneous requests and a lost first response | [PaymentRuntimeIntegrationTests](../../tests/PayLink.Integration.Tests/PaymentRuntimeIntegrationTests.cs) | [#66](https://github.com/birdbox219/PayLink/issues/66) | — |
| HC-02 | ElectroCo takes 12s | [PaymentDispatchTimelineAndDisputeTests](../../tests/PayLink.Domain.Tests/PaymentDispatchTimelineAndDisputeTests.cs) | [#66](https://github.com/birdbox219/PayLink/issues/66) | — |
| HC-03 | AquaCo returns a business refusal | [AquaCoContractTests](../../tests/PayLink.Integration.Tests/AquaCoContractTests.cs) | [#66](https://github.com/birdbox219/PayLink/issues/66) | — |
| HC-04 | Two valid different bills race; wallet covers one | [PaymentAuthorizationAndHc01Tests](../../tests/PayLink.Domain.Tests/PaymentAuthorizationAndHc01Tests.cs) | [#66](https://github.com/birdbox219/PayLink/issues/66) | — |
| HC-05 | SMS returns 503 throughout | [NotificationsIntegrationTests](../../tests/PayLink.Integration.Tests/NotificationsIntegrationTests.cs) | [#66](https://github.com/birdbox219/PayLink/issues/66) | — |
| HC-06 | TopUpNet sends success twice for an agent sale | [TopUpNetContractTests](../../tests/PayLink.Integration.Tests/TopUpNetContractTests.cs) | [#66](https://github.com/birdbox219/PayLink/issues/66) | — |
| HC-07 | Final file says paid for a locally failed/released payment | [PaymentRuntimeIntegrationTests](../../tests/PayLink.Integration.Tests/PaymentRuntimeIntegrationTests.cs) | [#66](https://github.com/birdbox219/PayLink/issues/66) | — |
| HC-08 | Add a mock provider, then switch ElectroCo to v2 | [ElectroCoV2ContractTests](../../tests/PayLink.Integration.Tests/ElectroCoV2ContractTests.cs) | [#66](https://github.com/birdbox219/PayLink/issues/66) | — |
| AC-09 | Quote expires, fee changes, promotion ends or service is disabled between inquiry and authorization | [PricingTests](../../tests/PayLink.Integration.Tests/PricingTests.cs) | [#66](https://github.com/birdbox219/PayLink/issues/66) | — |
| AC-10 | Concurrent holds at daily cap; retry at Cairo midnight / DST change | [FraudCheckChainTests](../../tests/PayLink.Domain.Tests/FraudCheckChainTests.cs) | [#66](https://github.com/birdbox219/PayLink/issues/66) | — |
| AC-11 | Worker dies after provider commits; callback and status response race on restart | [PaymentDispatchTimelineAndDisputeTests](../../tests/PayLink.Domain.Tests/PaymentDispatchTimelineAndDisputeTests.cs) | [#66](https://github.com/birdbox219/PayLink/issues/66) | — |
| AC-12 | Partial/invalid file omits an Unknown, then definitive final file covers it | [SettlementFileReconciliationTests](../../tests/PayLink.Domain.Tests/SettlementFileReconciliationTests.cs) | [#66](https://github.com/birdbox219/PayLink/issues/66) | — |
| AC-13 | Agent already spent commission; staff approves refund twice | [RefundAndIntegrityTests](../../tests/PayLink.Integration.Tests/RefundAndIntegrityTests.cs) | [#66](https://github.com/birdbox219/PayLink/issues/66) | — |
| AC-14 | Declined card, duplicate confirmation, simultaneous cash-ins | [AgentFloatAndCashInApiTests](../../tests/PayLink.Integration.Tests/AgentFloatAndCashInApiTests.cs) | [#66](https://github.com/birdbox219/PayLink/issues/66) | — |
| AC-15 | Foreign resource, untrusted callback, stale admin edit, manual plus velocity block | [ResourceAuthorizationApiTests](../../tests/PayLink.Integration.Tests/ResourceAuthorizationApiTests.cs) | [#66](https://github.com/birdbox219/PayLink/issues/66) | — |
| AC-16 | NetCo missed cutoff, duplicate batch delivery and late result | [BackendCompletionTests](../../tests/PayLink.Integration.Tests/BackendCompletionTests.cs) | [#66](https://github.com/birdbox219/PayLink/issues/66) | — |
