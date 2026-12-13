using PayLink.Domain.Accounts;
using Xunit;

namespace PayLink.Domain.Tests;

public sealed class PhoneNumberTests
{
    [Theory]
    [InlineData("01012345678", "+201012345678")]
    [InlineData("00201012345678", "+201012345678")]
    [InlineData("+201012345678", "+201012345678")]
    [InlineData(" 010-1234-5678 ", "+201012345678")]
    [InlineData("+20 101 234 5678", "+201012345678")]
    [InlineData("0020 10-1234-5678", "+201012345678")]
    [InlineData("01123456789", "+201123456789")]
    [InlineData("+201123456789", "+201123456789")]
    [InlineData("00201123456789", "+201123456789")]
    [InlineData("01234567890", "+201234567890")]
    [InlineData("01598765432", "+201598765432")]
    public void NormalizesValidEgyptianMobileFormatsToE164(string input, string expected)
    {
        var ok = PhoneNumber.TryParse(input, out var parsed);

        Assert.True(ok);
        Assert.NotNull(parsed);
        Assert.Equal(expected, parsed.Value);
        Assert.Equal(expected, parsed.ToString());
    }

    [Fact]
    public void EquivalentFormatsProduceEqualPhoneNumbers()
    {
        var local = PhoneNumber.Parse("01012345678");
        var internationalZeroZero = PhoneNumber.Parse("00201012345678");
        var e164 = PhoneNumber.Parse("+201012345678");

        Assert.Equal(e164, local);
        Assert.Equal(e164, internationalZeroZero);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("01312345678")]
    [InlineData("01412345678")]
    [InlineData("01612345678")]
    [InlineData("01912345678")]
    [InlineData("02212345678")]
    [InlineData("0101234567")]
    [InlineData("010123456789")]
    [InlineData("+20101234567")]
    [InlineData("002010123456789")]
    [InlineData("+2001012345678")]
    [InlineData("002001012345678")]
    [InlineData("201012345678")]
    [InlineData("+441012345678")]
    [InlineData("0101234567a")]
    [InlineData("010+12345678")]
    [InlineData("++201012345678")]
    public void RejectsInvalidOrNonEgyptianPhoneNumbers(string? input)
    {
        var ok = PhoneNumber.TryParse(input, out var parsed);

        Assert.False(ok);
        Assert.Null(parsed);
    }

    [Fact]
    public void ParseThrowsOnInvalidPhoneNumber() =>
        Assert.Throws<ArgumentException>(() => PhoneNumber.Parse("01312345678"));
}
