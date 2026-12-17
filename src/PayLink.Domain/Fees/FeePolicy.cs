using PayLink.Domain.Payments;
using PayLink.Domain.SharedKernel;

namespace PayLink.Domain.Fees;

public interface IFeeStrategy
{
    void Validate();
    decimal Calculate(decimal principal);
}

public sealed record FixedFeeStrategy(decimal Amount) : IFeeStrategy
{
    public void Validate() => FeePolicy.ValidateAmount(Amount);
    public decimal Calculate(decimal principal) => Amount;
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

public sealed record TieredFeeStrategy(decimal Threshold, decimal LowerFee, decimal UpperFee) : IFeeStrategy
{
    public void Validate()
    {
        FeePolicy.ValidateAmount(Threshold);
        FeePolicy.ValidateAmount(LowerFee);
        FeePolicy.ValidateAmount(UpperFee);
        if (Threshold == 0 || LowerFee > UpperFee) throw new ArgumentException("Invalid fee tiers.");
    }

    public decimal Calculate(decimal principal) => principal <= Threshold ? LowerFee : UpperFee;
}

public sealed record Promotion(string BillerCode, DateTimeOffset StartUtc, DateTimeOffset EndUtc);

public sealed record Price(decimal Fee, decimal Commission, DateTimeOffset? PromotionEndsAtUtc);

public static class FeePolicy
{
    internal static void ValidateAmount(decimal amount)
    {
        // Leave headroom for principal + fee in numeric(18,2).
        if (amount is < 0 or > 4_999_999_999_999_999.99m || EgpMoney.GetScale(amount) > 2)
            throw new ArgumentException("Invalid EGP amount or precision.");
    }

    public static void ValidateRate(decimal rate)
    {
        if (rate is < 0 or > 1 || EgpMoney.GetScale(rate) > 10)
            throw new ArgumentException("Rates must be between zero and one with at most ten decimal places.");
    }

    public static void ValidateSchedule(IReadOnlyList<Promotion> windows)
    {
        DateTimeOffset? lastEnd = null;
        foreach (var window in windows.OrderBy(w => w.StartUtc))
        {
            if (string.IsNullOrWhiteSpace(window.BillerCode) || window.StartUtc.Offset != TimeSpan.Zero ||
                window.EndUtc.Offset != TimeSpan.Zero || window.StartUtc >= window.EndUtc)
                throw new ArgumentException("Supply a biller and a positive UTC interval.");
            if (window.StartUtc < lastEnd)
                throw new ArgumentException("Promotions cannot overlap, even across billers.");
            lastEnd = window.EndUtc;
        }
    }

    public static Price Calculate(IFeeStrategy strategy, decimal principal, decimal commissionRate,
        PaymentChannel channel, string biller, DateTimeOffset now, IReadOnlyList<Promotion> windows)
    {
        EgpMoney.Create(principal, allowZero: false);
        var promotion = windows.SingleOrDefault(w => w.BillerCode.Equals(biller, StringComparison.OrdinalIgnoreCase)
            && w.StartUtc <= now && now < w.EndUtc);
        var fee = promotion is null ? strategy.Calculate(principal) : 0m;
        EgpMoney.Create(fee);
        var commission = channel == PaymentChannel.RetailAgent
            ? decimal.Round(fee * commissionRate, 2, MidpointRounding.AwayFromZero)
            : 0m;
        return new Price(fee, commission, promotion?.EndUtc);
    }
}

public sealed record TransactionLimits(decimal Minimum, decimal Maximum, decimal BasicDaily, decimal VerifiedDaily,
    int VelocityLimit, int WindowSeconds, int BlockSeconds)
{
    public void Validate()
    {
        FeePolicy.ValidateAmount(Minimum);
        FeePolicy.ValidateAmount(Maximum);
        FeePolicy.ValidateAmount(BasicDaily);
        FeePolicy.ValidateAmount(VerifiedDaily);
        if (Minimum == 0 || Minimum > Maximum || Minimum > BasicDaily || BasicDaily > VerifiedDaily ||
            VelocityLimit <= 0 || WindowSeconds <= 0 || BlockSeconds <= 0)
            throw new ArgumentException("Invalid transaction limits.");
    }
}
