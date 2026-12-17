using System.Security.Cryptography;
using System.Text;
using PayLink.Application.Reconciliation;
using Xunit;

namespace PayLink.Domain.Tests;

public sealed class SettlementFileValidatorTests
{
    [Fact]
    public void ValidatesManifestAndMatchesIdenticalPhysicalDuplicateOnlyOnce()
    {
        const string csv = "paymentRef,externalRef,principal,currency,outcome\r\npay-1,ext-1,350.00,EGP,paid\r\npay-1,ext-1,350.00,EGP,paid\r\n";
        var bytes = Encoding.UTF8.GetBytes(csv);
        var validator = new SettlementFileValidator();

        var validated = validator.Validate(bytes, ManifestFor(bytes, rowCount: 2, total: 700m), sourceAuthenticated: true);

        Assert.Equal(2, validated.PhysicalRowCount);
        Assert.Single(validated.Rows);
        Assert.Equal(350m, validated.Rows[0].Principal);
        Assert.Equal(2, validated.Rows[0].SourceRowNumber);
    }

    [Fact]
    public void RejectsContradictoryRowsForSamePayment()
    {
        const string csv = "paymentRef,externalRef,principal,currency,outcome\npay-1,ext-1,350.00,EGP,paid\npay-1,ext-2,350.00,EGP,refused\n";
        var bytes = Encoding.UTF8.GetBytes(csv);
        var validator = new SettlementFileValidator();

        Assert.Throws<SettlementFileValidationException>(() => validator.Validate(
            bytes, ManifestFor(bytes, rowCount: 2, total: 700m), sourceAuthenticated: true));
    }

    [Fact]
    public void RejectsUnauthenticatedUploadEvenWhenDigestMatches()
    {
        const string csv = "paymentRef,externalRef,principal,currency,outcome\npay-1,ext-1,350.00,EGP,paid\n";
        var bytes = Encoding.UTF8.GetBytes(csv);
        var validator = new SettlementFileValidator();

        Assert.Throws<SettlementFileValidationException>(() => validator.Validate(
            bytes, ManifestFor(bytes, rowCount: 1, total: 350m), sourceAuthenticated: false));
    }

    [Fact]
    public void RejectsWrongHashOrControlTotal()
    {
        const string csv = "paymentRef,externalRef,principal,currency,outcome\npay-1,ext-1,350.00,EGP,paid\n";
        var bytes = Encoding.UTF8.GetBytes(csv);
        var manifest = ManifestFor(bytes, rowCount: 1, total: 350m) with { Sha256Digest = new string('0', 64), PrincipalControlTotal = 351m };

        Assert.Throws<SettlementFileValidationException>(() => new SettlementFileValidator().Validate(bytes, manifest, true));
    }

    [Fact]
    public void RejectsOverPrecisePrincipalEvenWhenItsNumericValueRoundsToTwoPlaces()
    {
        const string csv = "paymentRef,externalRef,principal,currency,outcome\npay-1,ext-1,350.000,EGP,paid\n";
        var bytes = Encoding.UTF8.GetBytes(csv);

        Assert.Throws<SettlementFileValidationException>(() => new SettlementFileValidator().Validate(
            bytes, ManifestFor(bytes, rowCount: 1, total: 350m), sourceAuthenticated: true));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("2")]
    [InlineData("wrong")]
    public void RejectsOutcomesOutsideTheWireContract(string outcome)
    {
        var csv = $"paymentRef,externalRef,principal,currency,outcome\npay-1,ext-1,350.00,EGP,{outcome}\n";
        var bytes = Encoding.UTF8.GetBytes(csv);

        Assert.Throws<SettlementFileValidationException>(() => new SettlementFileValidator().Validate(
            bytes, ManifestFor(bytes, rowCount: 1, total: 350m), sourceAuthenticated: true));
    }

    private static SettlementManifest ManifestFor(byte[] bytes, int rowCount, decimal total) => new(
        "ELECTRO", "file-1", "1", new DateOnly(2026, 12, 10), DateTimeOffset.Parse("2026-12-10T00:00:00Z"),
        DateTimeOffset.Parse("2026-12-11T00:00:00Z"), true, rowCount, total, Convert.ToHexString(SHA256.HashData(bytes)));
}
