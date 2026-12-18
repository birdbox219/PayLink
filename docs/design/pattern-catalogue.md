# Pattern catalogue: Five Phase 2 Design Patterns

These five patterns implement the core financial-safety, pricing, and extensibility rules from [SRS §§2–3](../requirements.md).

| Pattern | Owner | Problem Solved | Key Repository Files |
|---|---|---|---|
| **State** | Fatma | Enforces legal 8-state payment transitions and terminal immutability. | `src/PayLink.Domain/Payments/PaymentState.cs`, `Payment.cs` |
| **Chain of Responsibility** | Fatma | Deterministic pre-hold risk evaluation order (`Restriction -> Velocity -> Bounds -> Exposure`). | `src/PayLink.Domain/FraudChecks/FraudCheckChain.cs` |
| **Strategy** | Yehia | Pluggable exact-decimal fixed, percentage-floor, and tiered EGP fee calculation. | `src/PayLink.Domain/Fees/FeePolicy.cs`, `PercentageFee.cs` |
| **Adapter** | Mahmoud | Translates REST v1/v2 (piasters + HMAC), SOAP XML, and async webhooks behind `IBillerAdapter`. | `src/PayLink.Infrastructure/BillerIntegration/{ElectroCo,AquaCo,TopUpNet}/` |
| **Factory** | Mahmoud | Resolves a biller's registered adapter name dynamically without modifying Payment Processing. | `src/PayLink.Infrastructure/BillerIntegration/BillerAdapterFactory.cs` |

---

## 1. State — payment lifecycle

### Problem
A PayLink payment has eight states and nine legal transitions ([`05-state-payment.puml`](05-state-payment.puml)), each paired with specific financial and audit side effects. Using a public `Status` setter or scattered `if/else` conditionals lets a late callback, retry worker, or settlement row overwrite a terminal state (`Completed`, `Rejected`, `Refunded`), release an uncertain `Unknown` hold on timeout, or capture twice.

### Before code (unsafe conditional setter)
```csharp
public class UnsafePayment
{
    public string Status { get; set; } = "Initiated";

    public void ApplyCallback(string outcome)
    {
        if (outcome == "paid")
            Status = "Completed"; // Can overwrite Refunded/Rejected or capture twice
        else if (outcome == "refused" || outcome == "timeout")
            Status = "Refunded";  // Treats timeout as refusal and drops Unknown hold
    }
}
```

### AI refactoring prompt and answer
**Prompt:** “Model the SRS §3.1 payment lifecycle with the State pattern in `PayLink.Domain`. Reject illegal transitions, enforce terminal immutability for `Completed`, `Rejected` and `Refunded`, keep `Unknown` holding funds until definitive evidence, and require `Failed -> Refunded` to commit with hold release.”

**AI answer summary:** Define `IPaymentState` with transition methods (`OnReject`, `OnHoldFunds`, `OnSendToBiller`, `OnConfirm`, `OnRefuse`, `OnTimeoutOrAmbiguous`, `OnReleaseHold`) and a `PaymentStateBase` class that throws `InvalidPaymentTransitionException` by default. Each concrete state singleton overrides only its legal outgoing edges, and the `Payment` aggregate delegates every lifecycle mutation to `_state`, increments `Version`, and appends an immutable `PaymentTransition`.

### Team critique
- A domain State object enforces legal edges in memory, but it cannot serialize concurrent callbacks or guarantee atomic ledger writes on its own.
- Persistence (`IPaymentSettlementStore` / `IPaymentDispatchStore`) must still compare `Payment.Version` under a database transaction and commit the state transition, journal entries, audit log, and outbox event together.
- `Completed` must stay terminal even if a post-completion dispute refund is approved (`PaymentTimelineAndDisputeService` posts a separate compensating journal).
- Duplicate same-outcome evidence against a terminal state is a no-op, whereas conflicting evidence against a terminal state opens a discrepancy (`PaymentEvidenceProcessor`) rather than calling a state transition.

### Final code (`src/PayLink.Domain/Payments/PaymentState.cs` & `Payment.cs`)
```csharp
public interface IPaymentState
{
    PaymentStateKind Kind { get; }
    bool IsTerminal { get; }
    IPaymentState OnReject();
    IPaymentState OnHoldFunds();
    IPaymentState OnSendToBiller();
    IPaymentState OnConfirm();
    IPaymentState OnRefuse();
    IPaymentState OnTimeoutOrAmbiguous();
    IPaymentState OnReleaseHold();
}

public sealed class SentToBillerState : PaymentStateBase
{
    public static readonly SentToBillerState Instance = new();
    private SentToBillerState() { }
    public override PaymentStateKind Kind => PaymentStateKind.SentToBiller;
    public override IPaymentState OnConfirm() => CompletedState.Instance;
    public override IPaymentState OnRefuse() => FailedState.Instance;
    public override IPaymentState OnTimeoutOrAmbiguous() => UnknownState.Instance;
}

// In Payment aggregate:
public void FailAndRelease(string reason, string evidenceReference, string releaseReference, DateTimeOffset occurredAtUtc)
{
    var failedState = _state.OnRefuse();
    var refundedState = failedState.OnReleaseHold();
    FailureReason = reason.Trim();
    Commission = 0.00m;
    Apply(failedState, evidenceReference, reason.Trim(), occurredAtUtc);
    Apply(refundedState, releaseReference, "Released full hold to funding wallet.", occurredAtUtc);
}
```

### Folder mapping
- `src/PayLink.Domain/Payments/PaymentState.cs` — `IPaymentState`, `PaymentStateBase`, concrete states, `PaymentStateFactory`, `InvalidPaymentTransitionException`.
- `src/PayLink.Domain/Payments/Payment.cs` — `Payment` aggregate, `PaymentTransition`, `FailAndRelease`, `BlocksFixedInvoiceRepayment`.
- `src/PayLink.Application/Payments/PaymentDispatchService.cs` & `src/PayLink.Application/Reconciliation/PaymentEvidenceProcessor.cs` — command/settlement boundaries routing outcomes through `Payment` and versioned persistence ports.
- `tests/PayLink.Domain.Tests/PaymentStateMachineTests.cs` — exercises all 9 legal edges, terminal immutability, and disallowed transitions.

---

## 2. Chain of Responsibility — pre-hold fraud and limit checks

### Problem
Before consuming a quote or reserving funds, every distinct payment attempt must pass four ordered checks: active account/velocity restrictions, rolling 60-second velocity, EGP precision & principal bounds (`[5.00, 10000.00] ∩ service bounds`), and Cairo-day exposure limits (`5,000.00` Basic / `30,000.00` Verified). Putting duplicated `if` chains inside customer and agent controllers risks skipping a check, counting replays as velocity attempts, or extending an active block on every blocked retry.

### Before code (duplicated inline checks)
```csharp
if (principal < 5 || principal > 10000) return BadRequest();
if (attemptsLastMinute >= 5) { BlockFor10Min(userId); return StatusCode(429); } // Bug: runs even if already blocked or replayed!
if (dailyTotal + principal > 5000) return UnprocessableEntity();             // Bug: ignores fee F and Verified tier
```

### AI refactoring prompt and answer
**Prompt:** “Refactor payment authorization risk checks into a Chain of Responsibility in `PayLink.Domain/FraudChecks/` for account restrictions, rolling velocity, principal bounds, and Cairo daily exposure. Stop at the first rejection, allow equality on daily limits, reject over-precise EGP values, and never extend an active velocity block.”

**AI answer summary:** Introduce `IFraudCheckHandler` and `FraudCheckHandlerBase` returning `FraudCheckResult`, then chain `AccountRestrictionCheckHandler -> VelocityCheckHandler -> PrincipalBoundsCheckHandler -> DailyExposureCheckHandler` via `DefaultFraudCheckChain.Create()`.

### Team critique
- The chain is a pure domain policy; it cannot replace idempotency resolution or PostgreSQL wallet serialization.
- `PaymentAuthorizationService` must resolve `(actor, operation, idempotencyKey)` **before** executing the chain or recording an attempt, so same-key replays (HC-01) never increment velocity.
- `AccountRestrictionCheckHandler` runs *before* `VelocityCheckHandler` so an attempt arriving during an active 10-minute velocity block is rejected with `ShouldTriggerVelocityBlock = false` (no extension).
- `DailyExposureCheckHandler` checks `DailyExposureUsed + Total <= limit` (`Total = P + F`) against the `Africa/Cairo` civil date (`CairoBusinessDate`).

### Final code (`src/PayLink.Domain/FraudChecks/FraudCheckChain.cs`)
```csharp
public interface IFraudCheckHandler
{
    IFraudCheckHandler SetNext(IFraudCheckHandler next);
    FraudCheckResult Handle(FraudCheckContext context);
}

public abstract class FraudCheckHandlerBase : IFraudCheckHandler
{
    private IFraudCheckHandler? _next;

    public IFraudCheckHandler SetNext(IFraudCheckHandler next)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        return next;
    }

    public FraudCheckResult Handle(FraudCheckContext context)
    {
        var result = Evaluate(context);
        if (!result.IsAllowed) return result;
        return _next is null ? FraudCheckResult.Allowed : _next.Handle(context);
    }

    protected abstract FraudCheckResult Evaluate(FraudCheckContext context);
}

public static class DefaultFraudCheckChain
{
    public static IFraudCheckHandler Create()
    {
        var restriction = new AccountRestrictionCheckHandler();
        restriction
            .SetNext(new VelocityCheckHandler())
            .SetNext(new PrincipalBoundsCheckHandler())
            .SetNext(new DailyExposureCheckHandler());
        return restriction;
    }
}
```

### Folder mapping
- `src/PayLink.Domain/FraudChecks/FraudCheckChain.cs` — `IFraudCheckHandler`, `FraudCheckHandlerBase`, the four concrete handlers, and `DefaultFraudCheckChain`.
- `src/PayLink.Domain/SharedKernel/CairoBusinessDate.cs` — DST-aware `Africa/Cairo` civil date bounds for daily exposure.
- `src/PayLink.Application/Payments/PaymentAuthorizationService.cs` — executes idempotency first, then evaluates `DefaultFraudCheckChain` inside the serialized wallet transaction.
- `tests/PayLink.Domain.Tests/FraudCheckChainTests.cs` — verifies ordering, non-extension of active velocity blocks, 6th-attempt blocking, service-bound intersection, EGP scale rejection, and Basic/Verified equality boundaries.

---

## 3. Strategy — EGP fee, promotion, and commission calculation

### Problem
PayLink computes three completely different service fee formulas (`Fixed 2.50 EGP` for electricity/water, `1.5%` with `1.00 EGP` floor for mobile recharge, and tiered `2.00 / 4.00 EGP` at `200.00 EGP` for internet) plus UTC promotion waivers and `40%` agent commission. Hardcoding biller `switch` statements or `double` arithmetic inside payment authorization causes rounding drift and violates Open/Closed extensibility when an admin updates fee versions.

### Before code (hardcoded float switch)
```csharp
public double ComputeFee(string service, double amount)
{
    if (service == "mobile")
        return Math.Max(1.0, Math.Round(amount * 0.015, 2)); // binary float + AwayFromZero omitted
    if (service == "internet")
        return amount <= 200.0 ? 2.0 : 4.0;
    return 2.50;
}
```

### AI refactoring prompt and answer
**Prompt:** “Model PayLink’s fixed, percentage-floor, and tiered EGP fee policies in `PayLink.Domain.Fees` using the Strategy pattern, enforcing exact 2-decimal `decimal` rounding, UTC promotion windows, and agent commission calculation.”

**AI answer summary:** Extract `IFeeStrategy` with `Validate()` and `Calculate(decimal principal)`, implement `FixedFeeStrategy`, `PercentageFeeStrategy`, and `TieredFeeStrategy` as immutable records, and compose them inside `FeePolicy.Calculate(...)` using `MidpointRounding.AwayFromZero` and `EgpMoney` invariants.

### Team critique
- AI initially allowed fractional rates and overlapping promotion intervals across billers; we added `FeePolicy.ValidateRate` (max 10 fractional digits in `[0, 1]`) and `FeePolicy.ValidateSchedule` to enforce UTC non-overlapping intervals.
- Percentage multiplication runs at full `decimal` precision inside `PercentageFee.Calculate` and rounds **once** away from zero (`Math.Max(minimum, rounded)`), ensuring `105.00 * 0.015 = 1.575 -> 1.58 EGP` exactly per SRS §2.6.
- Kept quote snapshot (`QuotePricing`) persisted with each quote so subsequent admin rule updates do not alter already-quoted transactions.

### Final code (`src/PayLink.Domain/Fees/FeePolicy.cs` & `PercentageFee.cs`)
```csharp
public interface IFeeStrategy
{
    void Validate();
    decimal Calculate(decimal principal);
}

public sealed record PercentageFeeStrategy(decimal Rate, decimal Minimum) : IFeeStrategy
{
    public void Validate()
    {
        FeePolicy.ValidateRate(Rate);
        FeePolicy.ValidateAmount(Minimum);
    }

    public decimal Calculate(decimal principal) => PercentageFee.Calculate(principal, Rate, Minimum);
}

public static class PercentageFee
{
    public static decimal Calculate(decimal principal, decimal rate, decimal minimum)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(principal);
        ArgumentOutOfRangeException.ThrowIfNegative(rate);
        ArgumentOutOfRangeException.ThrowIfNegative(minimum);

        var rounded = decimal.Round(principal * rate, 2, MidpointRounding.AwayFromZero);
        return Math.Max(minimum, rounded);
    }
}
```

### Folder mapping
- `src/PayLink.Domain/Fees/FeePolicy.cs` — `IFeeStrategy`, concrete strategy records, schedule validation, and `FeePolicy.Calculate`.
- `src/PayLink.Domain/Fees/PercentageFee.cs` — exact away-from-zero percentage calculation with minimum floor.
- `tests/PayLink.Domain.Tests/FeePolicyTests.cs` & `tests/PayLink.Integration.Tests/PricingTests.cs` — verify exact rounding, promotion windows, agent commission, and optimistic-concurrency version history (`412`).

---

## 4. Adapter — biller protocol isolation & ElectroCo v2

### Problem
Each utility provider speaks a distinct wire protocol: ElectroCo (`v1` REST EGP vs `v2` renamed fields `billCode`/`amountPiasters` in integer piasters + HMAC-SHA256 headers), AquaCo (SOAP-style XML), and TopUpNet (async `202` acceptance + signed webhooks). Exposing wire DTOs or transport errors to `PaymentDispatchService` would couple core payment logic to individual providers and require touching Payment Processing for the Phase 2 ElectroCo v2 change request.

### Before code (coupled protocol conditional in payment service)
```csharp
if (billerCode == "electroco")
{
    // Direct REST call using raw DTOs and EGP fields; breaks when ElectroCo v2 changes to piasters & HMAC
    await http.PostAsJsonAsync("/v1/payments", new { reference, amount = principal });
}
else if (billerCode == "aquaco")
{
    // Inline XML building/parsing mixed into dispatch logic
}
```

### AI refactoring prompt and answer
**Prompt:** “Define an `IBillerAdapter` port in `PayLink.Application.BillerIntegration` with separate `ElectroCoV1Adapter`, `ElectroCoV2Adapter`, `AquaCoAdapter`, and `TopUpNetAdapter` classes so the ElectroCo v2 wire change affects only the ElectroCo adapter.”

**AI answer summary:** Define unified `IBillerAdapter` (`InquireAsync`, `PayAsync`, `GetStatusAsync`) returning normalized `BillInquiry` and `BillerOutcome` records (`Confirmed`, `Refused`, `Pending`, `Unknown`). Implement wire serialization, piaster conversion, XML parsing, and HMAC signing inside each adapter.

### Team critique
- Early AI drafts retried failed HTTP `POST` pay requests automatically inside `HttpClient`; we removed HTTP payment retries at the adapter boundary because retrying a timed-out payment without a read-only `GetStatusAsync` risks duplicate settlement.
- Verified at the `ElectroCoV2Adapter` boundary that `principal * 100m` is checked for whole piasters before casting, and fractional piasters are rejected immediately rather than truncated.
- Preserved identical `BillerOutcome` semantics across ElectroCo `v1` and `v2`, keeping Payment Processing, Ledger, Fraud, and Frontend completely unchanged.

### Final code (`src/PayLink.Application/BillerIntegration/IBillerAdapter.cs` & `ElectroCoV2Adapter.cs`)
```csharp
public interface IBillerAdapter
{
    Task<BillInquiry?> InquireAsync(string accountReference, CancellationToken cancellationToken);
    Task<BillerOutcome> PayAsync(BillerPayment payment, CancellationToken cancellationToken);
    Task<BillerOutcome> GetStatusAsync(string paymentReference, CancellationToken cancellationToken);
}

public sealed class ElectroCoV2Adapter(HttpClient client, string signingSecret, TimeProvider clock) : IBillerAdapter
{
    public Task<BillerOutcome> PayAsync(BillerPayment payment, CancellationToken cancellationToken)
    {
        var piasters = payment.Principal * 100m;
        if (piasters <= 0 || piasters > long.MaxValue || decimal.Truncate(piasters) != piasters)
            throw new ArgumentOutOfRangeException(nameof(payment), "Principal must be representable as whole piasters.");
        // Signs request headers and translates response into normalized BillerOutcome
        return SendSignedPaymentAsync(payment, (long)piasters, cancellationToken);
    }
}
```

### Folder mapping
- `src/PayLink.Application/BillerIntegration/IBillerAdapter.cs` — normalized provider contract (`BillInquiry`, `BillerPayment`, `BillerOutcome`).
- `src/PayLink.Infrastructure/BillerIntegration/{ElectroCo,AquaCo,TopUpNet}/` — protocol-isolated adapters and signature verifier.
- `tests/PayLink.Integration.Tests/{ElectroCoV2ContractTests,AquaCoContractTests,TopUpNetContractTests}.cs` — contract verification suites.

---

## 5. Factory — dynamic adapter resolution

### Problem
When an admin adds a new biller to the Biller Catalog (or switches an adapter configuration in `HC-08`), Payment Processing needs to resolve the configured provider name (`"ElectroCo"`, `"AquaCo"`, `"TopUpNet"`) to an `IBillerAdapter` instance without a central `switch` inside `PaymentDispatchService`, and Biller Catalog must validate that an unknown adapter name cannot be saved.

### Before code (scattered switch lookup)
```csharp
IBillerAdapter Resolve(string adapterName) => adapterName switch
{
    "ElectroCo" => new ElectroCoV1Adapter(...),
    "AquaCo" => new AquaCoAdapter(...),
    _ => throw new NotSupportedException() // Catalog cannot validate without repeating this switch
};
```

### AI refactoring prompt and answer
**Prompt:** “Create an `IBillerAdapterFactory` with `IsRegistered(string adapter)` and `Create(string adapter)` backed by keyed DI/dictionary registrations so adding a provider touches only registration and configuration.”

**AI answer summary:** Implement `BillerAdapterFactory` wrapping a case-insensitive `Dictionary<string, Func<IBillerAdapter>>` populated from DI registration entries. Catalog admin calls `IsRegistered` before persisting billers, and dispatch calls `Create` at runtime.

### Team critique
- `IsRegistered` closes the gap between catalog administration and runtime dispatch: admins cannot register an active biller pointing to a misspelled adapter name (`400 Bad Request`).
- Case-insensitive dictionary lookup prevents environment-config mismatches (`electroco` vs `ElectroCo`) while failing fast with `KeyNotFoundException` if configuration is ever corrupted.

### Final code (`src/PayLink.Infrastructure/BillerIntegration/BillerAdapterFactory.cs`)
```csharp
public sealed class BillerAdapterFactory : IBillerAdapterFactory
{
    private readonly Dictionary<string, Func<IBillerAdapter>> adapters;

    public BillerAdapterFactory(IEnumerable<KeyValuePair<string, Func<IBillerAdapter>>> registrations)
    {
        adapters = new(registrations, StringComparer.OrdinalIgnoreCase);
    }

    public bool IsRegistered(string adapter) => adapters.ContainsKey(adapter);

    public IBillerAdapter Create(string adapter) =>
        adapters.TryGetValue(adapter, out var factory)
            ? factory()
            : throw new KeyNotFoundException($"Unknown biller adapter: {adapter}.");
}
```

### Folder mapping
- `src/PayLink.Application/BillerIntegration/IBillerAdapterFactory.cs` — factory abstraction (`IsRegistered`, `Create`).
- `src/PayLink.Infrastructure/BillerIntegration/BillerAdapterFactory.cs` — case-insensitive dictionary factory implementation.
- `src/PayLink.Api/Program.cs` & `src/PayLink.Api/Controllers/BillerCatalogController.cs` — adapter registrations and catalog validation (`HC-08`).
