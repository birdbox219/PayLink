namespace PayLink.Domain.Fees;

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
