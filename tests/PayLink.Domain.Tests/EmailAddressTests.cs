using PayLink.Domain.Accounts;
using Xunit;

namespace PayLink.Domain.Tests;

public sealed class EmailAddressTests
{
    [Theory]
    [InlineData("Sara.Ahmed@Example.COM", "sara.ahmed@example.com")]
    [InlineData("  USER+paylink@Sub.Domain.EG  ", "user+paylink@sub.domain.eg")]
    [InlineData("a@b.co", "a@b.co")]
    public void NormalizesValidEmailsToTrimmedLowercase(string input, string expected)
    {
        var ok = EmailAddress.TryParse(input, out var parsed);

        Assert.True(ok);
        Assert.NotNull(parsed);
        Assert.Equal(expected, parsed.Value);
        Assert.Equal(expected, parsed.ToString());
    }

    [Fact]
    public void EquivalentCasingAndWhitespaceProduceEqualEmailAddresses()
    {
        var first = EmailAddress.Parse("  Sara@PayLink.EG ");
        var second = EmailAddress.Parse("sara@paylink.eg");

        Assert.Equal(second, first);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-an-email")]
    [InlineData("@example.com")]
    [InlineData("sara@")]
    [InlineData("sara@@example.com")]
    [InlineData("sara@localhost")]
    [InlineData("sara ahmed@example.com")]
    [InlineData("sara@exam ple.com")]
    [InlineData(".sara@example.com")]
    [InlineData("sara.@example.com")]
    [InlineData("sara..ahmed@example.com")]
    [InlineData("sara@.example.com")]
    [InlineData("sara@example.com.")]
    [InlineData("sara@example..com")]
    [InlineData("sara@-example.com")]
    [InlineData("sara@example-.com")]
    [InlineData("sara@example.12")]
    [InlineData("sara@example.c")]
    public void RejectsInvalidEmailAddresses(string? input)
    {
        var ok = EmailAddress.TryParse(input, out var parsed);

        Assert.False(ok);
        Assert.Null(parsed);
    }

    [Fact]
    public void RejectsEmailExceedingMaximumLength()
    {
        var overlong = $"{new string('a', 64)}@{new string('b', 190)}.com";

        Assert.False(EmailAddress.TryParse(overlong, out _));
        Assert.Throws<ArgumentException>(() => EmailAddress.Parse(overlong));
    }
}
