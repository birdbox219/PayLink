using PayLink.Domain.BillerCatalog;
using Xunit;

namespace PayLink.Domain.Tests;

public sealed class ServiceDefinitionTests
{
    private static readonly ServiceDefinition Valid = new("Electricity", true, "live", 5m, 10_000m,
        [new("meter", "text", true)]);

    [Fact]
    public void AcceptsDefinedInquiryModeWithExactOrderedBounds() => Assert.Null(Valid.Validate());

    [Fact]
    public void RejectsInvertedAndOverPreciseBounds()
    {
        Assert.Equal("invalid_amount_bounds", (Valid with { Maximum = 4m }).Validate());
        Assert.Equal("invalid_amount_bounds", (Valid with { Minimum = 5.001m }).Validate());
    }

    [Fact]
    public void RejectsUnknownInquiryModeAndAmbiguousFieldNames()
    {
        Assert.Equal("invalid_inquiry_mode", (Valid with { InquiryMode = "live-ish" }).Validate());
        Assert.Equal("invalid_input_fields", (Valid with
        {
            Fields = [new("meter", "text", true), new("Meter", "text", false)]
        }).Validate());
    }
}
