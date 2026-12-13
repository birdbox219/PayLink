namespace PayLink.Domain.Payments;

public enum PaymentStateKind
{
    Initiated,
    FundsHeld,
    SentToBiller,
    Unknown,
    Completed,
    Rejected,
    Failed,
    Refunded
}

public sealed class InvalidPaymentTransitionException(PaymentStateKind from, string action)
    : InvalidOperationException($"Payment transition '{action}' is not allowed from state '{from}'.")
{
    public PaymentStateKind FromState { get; } = from;
    public string AttemptedAction { get; } = action;
}

/// <summary>State pattern contract enforcing the exhaustive payment transitions in SRS §3.1.</summary>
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

public abstract class PaymentStateBase : IPaymentState
{
    public abstract PaymentStateKind Kind { get; }
    public virtual bool IsTerminal => false;

    public virtual IPaymentState OnReject() => RejectTransition(nameof(OnReject));
    public virtual IPaymentState OnHoldFunds() => RejectTransition(nameof(OnHoldFunds));
    public virtual IPaymentState OnSendToBiller() => RejectTransition(nameof(OnSendToBiller));
    public virtual IPaymentState OnConfirm() => RejectTransition(nameof(OnConfirm));
    public virtual IPaymentState OnRefuse() => RejectTransition(nameof(OnRefuse));
    public virtual IPaymentState OnTimeoutOrAmbiguous() => RejectTransition(nameof(OnTimeoutOrAmbiguous));
    public virtual IPaymentState OnReleaseHold() => RejectTransition(nameof(OnReleaseHold));

    protected IPaymentState RejectTransition(string action) => throw new InvalidPaymentTransitionException(Kind, action);
}

public sealed class InitiatedState : PaymentStateBase
{
    public static readonly InitiatedState Instance = new();
    private InitiatedState() { }
    public override PaymentStateKind Kind => PaymentStateKind.Initiated;
    public override IPaymentState OnReject() => RejectedState.Instance;
    public override IPaymentState OnHoldFunds() => FundsHeldState.Instance;
}

public sealed class FundsHeldState : PaymentStateBase
{
    public static readonly FundsHeldState Instance = new();
    private FundsHeldState() { }
    public override PaymentStateKind Kind => PaymentStateKind.FundsHeld;
    public override IPaymentState OnSendToBiller() => SentToBillerState.Instance;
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

public sealed class UnknownState : PaymentStateBase
{
    public static readonly UnknownState Instance = new();
    private UnknownState() { }
    public override PaymentStateKind Kind => PaymentStateKind.Unknown;
    public override IPaymentState OnConfirm() => CompletedState.Instance;
    public override IPaymentState OnRefuse() => FailedState.Instance;
}

public sealed class FailedState : PaymentStateBase
{
    public static readonly FailedState Instance = new();
    private FailedState() { }
    public override PaymentStateKind Kind => PaymentStateKind.Failed;
    public override IPaymentState OnReleaseHold() => RefundedState.Instance;
}

public sealed class CompletedState : PaymentStateBase
{
    public static readonly CompletedState Instance = new();
    private CompletedState() { }
    public override PaymentStateKind Kind => PaymentStateKind.Completed;
    public override bool IsTerminal => true;
}

public sealed class RejectedState : PaymentStateBase
{
    public static readonly RejectedState Instance = new();
    private RejectedState() { }
    public override PaymentStateKind Kind => PaymentStateKind.Rejected;
    public override bool IsTerminal => true;
}

public sealed class RefundedState : PaymentStateBase
{
    public static readonly RefundedState Instance = new();
    private RefundedState() { }
    public override PaymentStateKind Kind => PaymentStateKind.Refunded;
    public override bool IsTerminal => true;
}

public static class PaymentStateFactory
{
    public static IPaymentState FromKind(PaymentStateKind kind) => kind switch
    {
        PaymentStateKind.Initiated => InitiatedState.Instance,
        PaymentStateKind.FundsHeld => FundsHeldState.Instance,
        PaymentStateKind.SentToBiller => SentToBillerState.Instance,
        PaymentStateKind.Unknown => UnknownState.Instance,
        PaymentStateKind.Completed => CompletedState.Instance,
        PaymentStateKind.Rejected => RejectedState.Instance,
        PaymentStateKind.Failed => FailedState.Instance,
        PaymentStateKind.Refunded => RefundedState.Instance,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported payment state.")
    };
}
