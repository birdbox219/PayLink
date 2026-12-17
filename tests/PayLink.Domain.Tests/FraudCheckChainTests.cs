using PayLink.Domain.FraudChecks;
using PayLink.Domain.SharedKernel;
using Xunit;

namespace PayLink.Domain.Tests;

public sealed class FraudCheckChainTests
{
    [Fact]
    public void CairoDaySkipsInvalidMidnightAtDaylightSavingStart()
    {
        var date = new DateOnly(2026, 4, 24);
        var day = CairoBusinessDate.GetDayBoundsUtc(date);
        Assert.Equal(TimeSpan.FromHours(23), day.EndUtc - day.StartUtc);
        Assert.Equal(date, CairoBusinessDate.FromUtc(day.StartUtc));
        Assert.Equal(date.AddDays(-1), CairoBusinessDate.FromUtc(day.StartUtc.AddTicks(-1)));
    }

    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-10T12:00:00Z");

    [Fact]
    public void ManualBlockRejectsBeforeVelocityBoundsOrExposure()
    {
        var chain = DefaultFraudCheckChain.Create();
        var ctx = BaseContext() with
        {
            ActiveRestrictions = [new AccountRestriction(AccountRestrictionKind.ManualBlock, "Support hold")],
            RecentDistinctAttemptCount = 10,
            Principal = 1m
        };

        var result = chain.Handle(ctx);

        Assert.False(result.IsAllowed);
        Assert.Equal(FraudRejectionCode.AccountBlocked, result.RejectionCode);
        Assert.False(result.ShouldTriggerVelocityBlock);
    }

    [Fact]
    public void ActiveVelocityBlockRejectsWithoutExtendingAndExpiredBlockAllows()
    {
        var chain = DefaultFraudCheckChain.Create();
        var activeBlock = BaseContext() with
        {
            ActiveRestrictions = [new AccountRestriction(AccountRestrictionKind.VelocityBlock, "Cooling off", Now.AddMinutes(4))],
            RecentDistinctAttemptCount = 5
        };

        var blocked = chain.Handle(activeBlock);
        Assert.False(blocked.IsAllowed);
        Assert.Equal(FraudRejectionCode.VelocityLimitExceeded, blocked.RejectionCode);
        Assert.False(blocked.ShouldTriggerVelocityBlock);
        Assert.Equal(TimeSpan.FromMinutes(4), blocked.RetryAfter);

        var expiredBlock = BaseContext() with
        {
            ActiveRestrictions = [new AccountRestriction(AccountRestrictionKind.VelocityBlock, "Old block", Now.AddSeconds(-1))],
            RecentDistinctAttemptCount = 0
        };
        Assert.True(chain.Handle(expiredBlock).IsAllowed);
    }

    [Fact]
    public void SixthAttemptInWindowRejectsAndTriggersTenMinuteVelocityBlock()
    {
        var chain = DefaultFraudCheckChain.Create();

        var fifth = chain.Handle(BaseContext() with { RecentDistinctAttemptCount = 4 });
        Assert.True(fifth.IsAllowed);

        var sixth = chain.Handle(BaseContext() with { RecentDistinctAttemptCount = 5 });
        Assert.False(sixth.IsAllowed);
        Assert.Equal(FraudRejectionCode.VelocityLimitExceeded, sixth.RejectionCode);
        Assert.True(sixth.ShouldTriggerVelocityBlock);
        Assert.Equal(TimeSpan.FromMinutes(10), sixth.RetryAfter);
    }

    [Theory]
    [InlineData(4.99, 2.50, FraudRejectionCode.PrincipalOutOfBounds)]
    [InlineData(10000.01, 2.50, FraudRejectionCode.PrincipalOutOfBounds)]
    [InlineData(15.00, 2.50, FraudRejectionCode.PrincipalOutOfBounds)] // below service min 20
    [InlineData(501.00, 2.50, FraudRejectionCode.PrincipalOutOfBounds)] // above service max 500
    [InlineData(100.123, 2.50, FraudRejectionCode.InvalidAmountPrecision)]
    public void PrincipalBoundsAndPrecisionAreCheckedAgainstIntersection(decimal principal, decimal fee, FraudRejectionCode expected)
    {
        var chain = DefaultFraudCheckChain.Create();
        var ctx = BaseContext() with
        {
            Principal = principal,
            Fee = fee,
            Total = principal + fee,
            ServiceMinPrincipal = 20.00m,
            ServiceMaxPrincipal = 500.00m
        };

        var result = chain.Handle(ctx);
        Assert.False(result.IsAllowed);
        Assert.Equal(expected, result.RejectionCode);
    }

    [Fact]
    public void DailyLimitsAllowEqualityAndEnforceTierCaps()
    {
        var chain = DefaultFraudCheckChain.Create();

        var basicAtCap = chain.Handle(BaseContext() with
        {
            KycTier = KycTier.Basic,
            Principal = 100.00m,
            Fee = 2.50m,
            Total = 102.50m,
            DailyExposureUsed = 4897.50m
        });
        Assert.True(basicAtCap.IsAllowed);

        var basicOverCap = chain.Handle(BaseContext() with
        {
            KycTier = KycTier.Basic,
            Principal = 100.00m,
            Fee = 2.50m,
            Total = 102.50m,
            DailyExposureUsed = 4897.51m
        });
        Assert.False(basicOverCap.IsAllowed);
        Assert.Equal(FraudRejectionCode.DailyLimitExceeded, basicOverCap.RejectionCode);

        var verifiedAtCap = chain.Handle(BaseContext() with
        {
            KycTier = KycTier.Verified,
            Principal = 1000.00m,
            Fee = 2.50m,
            Total = 1002.50m,
            DailyExposureUsed = 28997.50m
        });
        Assert.True(verifiedAtCap.IsAllowed);
    }

    [Fact]
    public void CairoBusinessDateAndPhoneNormalizerFollowSrsRules()
    {
        // 2026-12-10 22:30 UTC is 2026-12-11 00:30 in Cairo (UTC+2 in winter).
        var lateUtc = DateTimeOffset.Parse("2026-12-10T22:30:00Z");
        Assert.Equal(new DateOnly(2026, 12, 11), CairoBusinessDate.FromUtc(lateUtc));

        var bounds = CairoBusinessDate.GetDayBoundsUtc(new DateOnly(2026, 12, 10));
        Assert.Equal(DateTimeOffset.Parse("2026-12-09T22:00:00Z"), bounds.StartUtc);
        Assert.Equal(DateTimeOffset.Parse("2026-12-10T22:00:00Z"), bounds.EndUtc);

        Assert.Equal("+201012345678", EgyptianPhoneNormalizer.Normalize("01012345678"));
        Assert.Equal("+201012345678", EgyptianPhoneNormalizer.Normalize("002010-1234-5678"));
        Assert.Equal("+201012345678", EgyptianPhoneNormalizer.Normalize("+20 101 234 5678"));
        Assert.Equal("+2010****78", EgyptianPhoneNormalizer.Mask("+201012345678"));
    }

    private static FraudCheckContext BaseContext() => new(
        "cust-1",
        "wal-1",
        KycTier.Basic,
        false,
        350.00m,
        2.50m,
        352.50m,
        "EGP",
        5.00m,
        10_000.00m,
        [],
        0,
        0.00m,
        Now, new(5m, 10000m, 5000m, 30000m, 5, 60, 600));
}
