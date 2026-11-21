using PayLink.Domain.Fees;
using Xunit;

namespace PayLink.Domain.Tests;

public sealed class PercentageFeeTests
{
    [Theory]
    [InlineData(105, 158)]
    [InlineData(67, 101)]
    [InlineData(5, 100)]
    public void MobileFeeUsesRoundedPercentageOrMinimum(int principalEgp, int expectedPiasters)
    {
        var fee = PercentageFee.Calculate(principalEgp, 0.015m, 1.00m);

        Assert.Equal(expectedPiasters / 100m, fee);
    }
}
