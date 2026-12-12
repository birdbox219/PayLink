namespace PayLink.Domain.SharedKernel;

/// <summary>Represents a validated EGP monetary amount rounded to at most two decimal places.</summary>
public readonly record struct EgpMoney
{
    public const string DefaultCurrency = "EGP";

    public decimal Amount { get; }
    public string Currency { get; }

    private EgpMoney(decimal amount, string currency)
    {
        Amount = amount;
        Currency = currency;
    }

    public static EgpMoney Zero => new(0.00m, DefaultCurrency);

    public static EgpMoney Create(decimal amount, string currency = DefaultCurrency, bool allowZero = true)
    {
        if (!string.Equals(currency?.Trim(), DefaultCurrency, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("PayLink supports EGP amounts only.", nameof(currency));

        if (GetScale(amount) > 2)
            throw new ArgumentOutOfRangeException(nameof(amount), "EGP amounts cannot have more than two decimal places.");

        if (amount < 0m || (!allowZero && amount == 0m))
            throw new ArgumentOutOfRangeException(nameof(amount), "Amount must be within valid nonnegative bounds.");

        return new EgpMoney(decimal.Round(amount, 2), DefaultCurrency);
    }

    public long ToPiasters() => checked((long)(Amount * 100m));

    public static int GetScale(decimal value) => (decimal.GetBits(value)[3] >> 16) & 0x7F;

    public static EgpMoney operator +(EgpMoney left, EgpMoney right)
        => Create(left.Amount + right.Amount, left.Currency);

    public static EgpMoney operator -(EgpMoney left, EgpMoney right)
        => Create(left.Amount - right.Amount, left.Currency);
}
