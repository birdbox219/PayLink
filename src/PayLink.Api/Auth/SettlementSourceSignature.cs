using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using PayLink.Application.Reconciliation;

namespace PayLink.Api.Auth;

/// <summary>Authenticates biller-controlled settlement manifests before they can affect payment state.</summary>
internal static class SettlementSourceSignature
{
    internal const string HeaderName = "X-PayLink-Settlement-Signature";

    internal static bool IsAuthentic(SettlementManifest manifest, string? signature, IConfiguration configuration)
    {
        if (manifest.BillerCode.Length is 0 or > 64
            || !manifest.BillerCode.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_')
            || signature is not { Length: 64 }
            || !signature.All(Uri.IsHexDigit))
        {
            return false;
        }

        var secret = configuration[$"Settlement:SigningKeys:{manifest.BillerCode}"];
        if (string.IsNullOrWhiteSpace(secret) || Encoding.UTF8.GetByteCount(secret) < 32)
        {
            return false;
        }

        var invariant = CultureInfo.InvariantCulture;
        var signedText = string.Join("\n",
            "paylink-settlement-v1",
            manifest.BillerCode,
            Convert.ToBase64String(Encoding.UTF8.GetBytes(manifest.FileId)),
            Convert.ToBase64String(Encoding.UTF8.GetBytes(manifest.SchemaVersion)),
            manifest.BusinessDate.ToString("yyyy-MM-dd", invariant),
            manifest.CoveredFrom.UtcDateTime.ToString("O", invariant),
            manifest.CoveredUntil.UtcDateTime.ToString("O", invariant),
            manifest.IsComplete ? "1" : "0",
            manifest.RowCount.ToString(invariant),
            manifest.PrincipalControlTotal.ToString("0.############################", invariant),
            manifest.Sha256Digest.ToLowerInvariant());

        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(signedText));
        return CryptographicOperations.FixedTimeEquals(expected, Convert.FromHexString(signature));
    }
}
