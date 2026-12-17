using PayLink.Application.Payments;
using PayLink.Domain.Fees;
using PayLink.Domain.Payments;
using Xunit;

namespace PayLink.Domain.Tests;

public sealed class FeePolicyTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-12-01T00:00:00Z");

    [Fact]
    public void FeesRoundOnceAtMobileMidpointsAndSwitchAtOnePiaster()
    {
        IFeeStrategy mobile = new PercentageFeeStrategy(0.015m, 1m);
        IFeeStrategy internet = new TieredFeeStrategy(200m, 2m, 4m);
        Assert.Equal(1m, mobile.Calculate(5m));
        Assert.Equal(1.01m, mobile.Calculate(67m));
        Assert.Equal(1.58m, mobile.Calculate(105m));
        Assert.Equal(2m, internet.Calculate(200m));
        Assert.Equal(4m, internet.Calculate(200.01m));
        Assert.Equal(2.50m, new FixedFeeStrategy(2.50m).Calculate(105m));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            FeePolicy.Calculate(mobile, 67.000m, .40m, PaymentChannel.Direct, "a", Start, []));
        Assert.Equal(0m, FeePolicy.Calculate(mobile, 105m, .40m, PaymentChannel.Direct, "a", Start, []).Commission);
        Assert.Equal(.63m, FeePolicy.Calculate(mobile, 105m, .40m, PaymentChannel.RetailAgent, "a", Start, []).Commission);
        Assert.Equal(.01m, FeePolicy.Calculate(new FixedFeeStrategy(.01m), 105m, .50m,
            PaymentChannel.RetailAgent, "a", Start, []).Commission);
    }

    [Fact]
    public void InvalidTariffsAndLimitsAreRejectedBeforeActivation()
    {
        Assert.Throws<ArgumentException>(() => new TieredFeeStrategy(200m, 4m, 2m).Validate());
        Assert.Throws<ArgumentException>(() => new PercentageFeeStrategy(-.01m, 1m).Validate());
        Assert.Throws<ArgumentException>(() => new FixedFeeStrategy(2.501m).Validate());
        Assert.Throws<ArgumentException>(() => new TransactionLimits(5m, 100m, 50m, 25m, 5, 60, 600).Validate());
    }

    [Fact]
    public void ExclusiveWaiverTruncatesQuoteAndAppliesBeforeCommission()
    {
        var end = Start.AddMinutes(1);
        var waiver = new Promotion("a", Start, end);
        FeePolicy.ValidateSchedule([new("b", end, end.AddDays(1)), waiver]);
        Assert.Throws<ArgumentException>(() => FeePolicy.ValidateSchedule([waiver, new("b", end.AddTicks(-1), end.AddDays(1))]));
        Assert.Throws<ArgumentException>(() => FeePolicy.ValidateSchedule([new("b", end, end)]));
        Price At(string biller, DateTimeOffset now) => FeePolicy.Calculate(new FixedFeeStrategy(2.50m),
            100m, .40m, PaymentChannel.RetailAgent, biller, now, [waiver]);
        Assert.Equal(new Price(2.50m, 1m, null), At("b", Start));
        Assert.Equal(new Price(2.50m, 1m, null), At("a", Start.AddTicks(-1)));
        Assert.Equal(new Price(2.50m, 1m, null), At("a", end));
        var price = At("a", Start);
        Assert.Equal(new Price(0m, 0m, end), price);
        var quote = Quote.Create("q", "agent", PaymentChannel.RetailAgent, "a", "water", "meter",
            null, null, 100m, price.Fee, price.Commission, "EGP", "v1", "v1", Start, price.PromotionEndsAtUtc);
        Assert.Equal(end, quote.ExpiresAtUtc);
    }

    [Fact]
    public async Task RefusalReturnsFloatWithoutCommissionEvenOnRetry()
    {
        var harness = new PaymentTestHarness(new TestClock(Start), 500m);
        harness.Gateway.NextPayOutcome = new(BillerDispatchOutcomeKind.Refused, Reason: "Declined");
        var quote = await harness.Inquiry.InquireAsync(new BillInquiryCommand(
            "agent", PaymentChannel.RetailAgent, "electroco", "electricity", "MTR-100"));
        var auth = await harness.Authorization.AuthorizeAsync(new AuthorizePaymentCommand(
            "agent", PaymentChannel.RetailAgent, "refused", quote.QuoteId, 352.50m, "EGP", BuyerPhone: "01012345678"));
        Assert.Equal(352.50m, harness.Store.HeldBalance);
        await harness.Dispatch.DispatchAsync(auth.PaymentReference);
        await harness.Dispatch.DispatchAsync(auth.PaymentReference);
        Assert.Equal(1, harness.Gateway.PayCalls);
        Assert.Equal(0m, harness.Store.HeldBalance);
        Assert.Equal(500m, harness.Store.AvailableBalance);
    }
}
