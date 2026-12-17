using PayLink.Domain.Fees;
using PayLink.Domain.SharedKernel;

namespace PayLink.Domain.FraudChecks;

public enum KycTier
{
    Basic,
    Verified
}

public enum AccountRestrictionKind
{
    ManualBlock,
    VelocityBlock
}

public sealed record AccountRestriction(
    AccountRestrictionKind Kind,
    string Reason,
    DateTimeOffset? ExpiresAtUtc = null)
{
    public bool IsActive(DateTimeOffset atUtc) => ExpiresAtUtc is null || atUtc < ExpiresAtUtc.Value;
}

public enum FraudRejectionCode
{
    None,
    AccountBlocked,
    VelocityLimitExceeded,
    InvalidAmountPrecision,
    PrincipalOutOfBounds,
    DailyLimitExceeded
}

public sealed record FraudCheckContext(
    string ActorId,
    string FundingWalletId,
    KycTier KycTier,
    bool IsAgent,
    decimal Principal,
    decimal Fee,
    decimal Total,
    string Currency,
    decimal ServiceMinPrincipal,
    decimal ServiceMaxPrincipal,
    IReadOnlyList<AccountRestriction> ActiveRestrictions,
    int RecentDistinctAttemptCount,
    decimal DailyExposureUsed,
    DateTimeOffset EvaluatedAtUtc,
    TransactionLimits Limits);

public sealed record FraudCheckResult(
    bool IsAllowed,
    FraudRejectionCode RejectionCode,
    string? Reason = null,
    bool ShouldTriggerVelocityBlock = false,
    TimeSpan? RetryAfter = null)
{
    public static FraudCheckResult Allowed { get; } = new(true, FraudRejectionCode.None);

    public static FraudCheckResult Reject(
        FraudRejectionCode code,
        string reason,
        bool triggerVelocityBlock = false,
        TimeSpan? retryAfter = null) => new(false, code, reason, triggerVelocityBlock, retryAfter);
}

/// <summary>Chain of Responsibility handler for ordered pre-hold payment risk checks.</summary>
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
        ArgumentNullException.ThrowIfNull(context);
        var result = Evaluate(context);
        if (!result.IsAllowed)
            return result;

        return _next is null ? FraudCheckResult.Allowed : _next.Handle(context);
    }

    protected abstract FraudCheckResult Evaluate(FraudCheckContext context);
}

/// <summary>1. Blocks payments when an active manual or velocity restriction is present; expired velocity blocks pass.</summary>
public sealed class AccountRestrictionCheckHandler : FraudCheckHandlerBase
{
    protected override FraudCheckResult Evaluate(FraudCheckContext context)
    {
        var manual = context.ActiveRestrictions.FirstOrDefault(r =>
            r.Kind == AccountRestrictionKind.ManualBlock && r.IsActive(context.EvaluatedAtUtc));
        if (manual is not null)
        {
            return FraudCheckResult.Reject(FraudRejectionCode.AccountBlocked, manual.Reason);
        }

        var velocity = context.ActiveRestrictions.FirstOrDefault(r =>
            r.Kind == AccountRestrictionKind.VelocityBlock && r.IsActive(context.EvaluatedAtUtc));
        if (velocity is not null)
        {
            var retryAfter = velocity.ExpiresAtUtc is { } exp ? exp - context.EvaluatedAtUtc : TimeSpan.FromSeconds(context.Limits.BlockSeconds);
            // Attempts during an existing velocity block are rejected without extending the block.
            return FraudCheckResult.Reject(
                FraudRejectionCode.VelocityLimitExceeded,
                velocity.Reason,
                triggerVelocityBlock: false,
                retryAfter: retryAfter > TimeSpan.Zero ? retryAfter : TimeSpan.Zero);
        }

        return FraudCheckResult.Allowed;
    }
}

/// <summary>2. Enforces the configured rolling attempt limit and block duration.</summary>
public sealed class VelocityCheckHandler : FraudCheckHandlerBase
{

    protected override FraudCheckResult Evaluate(FraudCheckContext context)
    {
        if (context.RecentDistinctAttemptCount >= context.Limits.VelocityLimit)
        {
            return FraudCheckResult.Reject(
                FraudRejectionCode.VelocityLimitExceeded,
                $"Too many distinct payment attempts within {context.Limits.WindowSeconds} seconds. Blocked for {context.Limits.BlockSeconds} seconds.",
                triggerVelocityBlock: true,
                retryAfter: TimeSpan.FromSeconds(context.Limits.BlockSeconds));
        }

        return FraudCheckResult.Allowed;
    }
}

/// <summary>3. Validates EGP precision and the intersection of global and service bounds.</summary>
public sealed class PrincipalBoundsCheckHandler : FraudCheckHandlerBase
{

    protected override FraudCheckResult Evaluate(FraudCheckContext context)
    {
        if (!string.Equals(context.Currency, EgpMoney.DefaultCurrency, StringComparison.OrdinalIgnoreCase)
            || EgpMoney.GetScale(context.Principal) > 2
            || EgpMoney.GetScale(context.Fee) > 2
            || EgpMoney.GetScale(context.Total) > 2)
        {
            return FraudCheckResult.Reject(
                FraudRejectionCode.InvalidAmountPrecision,
                "Amounts must be in EGP with at most two decimal places.");
        }

        var effectiveMin = Math.Max(context.Limits.Minimum, context.ServiceMinPrincipal);
        var effectiveMax = Math.Min(context.Limits.Maximum, context.ServiceMaxPrincipal);

        if (effectiveMin > effectiveMax || context.Principal < effectiveMin || context.Principal > effectiveMax)
        {
            return FraudCheckResult.Reject(
                FraudRejectionCode.PrincipalOutOfBounds,
                $"Principal must be between {effectiveMin:F2} and {effectiveMax:F2} EGP.");
        }

        return FraudCheckResult.Allowed;
    }
}

/// <summary>4. Enforces daily Cairo-date exposure limits; equality passes.</summary>
public sealed class DailyExposureCheckHandler : FraudCheckHandlerBase
{

    protected override FraudCheckResult Evaluate(FraudCheckContext context)
    {
        var limit = context.KycTier == KycTier.Verified
            ? context.Limits.VerifiedDaily
            : context.Limits.BasicDaily;

        if (context.DailyExposureUsed + context.Total > limit)
        {
            return FraudCheckResult.Reject(
                FraudRejectionCode.DailyLimitExceeded,
                $"Daily limit of {limit:F2} EGP would be exceeded.");
        }

        return FraudCheckResult.Allowed;
    }
}

public static class DefaultFraudCheckChain
{
    public static IFraudCheckHandler Create()
    {
        var restriction = new AccountRestrictionCheckHandler();
        var velocity = new VelocityCheckHandler();
        var bounds = new PrincipalBoundsCheckHandler();
        var exposure = new DailyExposureCheckHandler();

        restriction
            .SetNext(velocity)
            .SetNext(bounds)
            .SetNext(exposure);

        return restriction;
    }
}
