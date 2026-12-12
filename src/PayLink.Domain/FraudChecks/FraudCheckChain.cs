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
    int VelocityLimit = 5,
    decimal? DailyLimitOverride = null);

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
            var retryAfter = velocity.ExpiresAtUtc is { } exp ? exp - context.EvaluatedAtUtc : TimeSpan.FromMinutes(10);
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

/// <summary>2. Enforces rolling 60s attempt limit; the 6th distinct attempt rejects and triggers a 10-minute block.</summary>
public sealed class VelocityCheckHandler : FraudCheckHandlerBase
{
    public static readonly TimeSpan BlockDuration = TimeSpan.FromMinutes(10);

    protected override FraudCheckResult Evaluate(FraudCheckContext context)
    {
        if (context.RecentDistinctAttemptCount >= context.VelocityLimit)
        {
            return FraudCheckResult.Reject(
                FraudRejectionCode.VelocityLimitExceeded,
                $"Too many distinct payment attempts within 60 seconds; blocked for {BlockDuration.TotalMinutes:0} minutes.",
                triggerVelocityBlock: true,
                retryAfter: BlockDuration);
        }

        return FraudCheckResult.Allowed;
    }
}

/// <summary>3. Validates EGP precision and the intersection of global [5.00, 10,000.00] and service bounds.</summary>
public sealed class PrincipalBoundsCheckHandler : FraudCheckHandlerBase
{
    public const decimal GlobalMinPrincipal = 5.00m;
    public const decimal GlobalMaxPrincipal = 10_000.00m;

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

        var effectiveMin = Math.Max(GlobalMinPrincipal, context.ServiceMinPrincipal);
        var effectiveMax = Math.Min(GlobalMaxPrincipal, context.ServiceMaxPrincipal);

        if (effectiveMin > effectiveMax || context.Principal < effectiveMin || context.Principal > effectiveMax)
        {
            return FraudCheckResult.Reject(
                FraudRejectionCode.PrincipalOutOfBounds,
                $"Principal must be between {effectiveMin:F2} and {effectiveMax:F2} EGP.");
        }

        return FraudCheckResult.Allowed;
    }
}

/// <summary>4. Enforces daily Cairo-date exposure limits (Basic 5,000.00; Verified 30,000.00); equality passes.</summary>
public sealed class DailyExposureCheckHandler : FraudCheckHandlerBase
{
    public const decimal BasicDailyLimit = 5_000.00m;
    public const decimal VerifiedDailyLimit = 30_000.00m;

    protected override FraudCheckResult Evaluate(FraudCheckContext context)
    {
        var limit = context.DailyLimitOverride ?? (context.KycTier == KycTier.Verified
            ? VerifiedDailyLimit
            : BasicDailyLimit);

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
