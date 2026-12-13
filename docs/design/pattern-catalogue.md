# Pattern catalogue: State and Chain of Responsibility

These two patterns encode the core financial-safety rules of Payment Processing and Fraud Checks from [SRS §§2–3](../requirements.md).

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
