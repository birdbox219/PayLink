using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PayLink.Infrastructure.Persistence;

// Only structural changes belong in the audit feed. Never serialize a request, an
// arbitrary provider payload, or a user profile, even for privileged readers.
internal static partial class AuditMask
{
    public static string Changes(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return "{}";
        using var input = JsonDocument.Parse(json);
        if (input.RootElement.ValueKind != JsonValueKind.Object) return "{}";
        var result = new Dictionary<string, JsonElement>();
        foreach (var field in input.RootElement.EnumerateObject())
        {
            var value = field.Value;
            var allowed = field.Name switch
            {
                "journalId" or "paymentId" or "reversesId" or "walletId" or "sourceFloatWalletId" or "targetWalletId" =>
                    value.ValueKind == JsonValueKind.String && value.TryGetGuid(out _),
                "version" or "lineCount" or "scheduledChecks" or "revokedManualBlocks" or "rowCount" =>
                    value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
                "active" or "manualBlockActive" or "recorded" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "kind" or "status" or "state" or "role" or "kycTier" or "currency" or "fundingBasis" or "FundingBasis" or "cashReturnStatus" =>
                    value.ValueKind == JsonValueKind.String && Code().IsMatch(value.GetString()!) && !Sensitive().IsMatch(value.GetString()!),
                _ => false
            };
            if (allowed) result[field.Name] = value;
        }

        return JsonSerializer.Serialize(result);
    }

    // Free-form comments may contain credentials or identity documents. Preserve
    // the decision category and an evidence fingerprint, not the supplied text.
    public static string Reason(string action, string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return action switch
            {
                "catalog_create" => "Admin registered a catalog item",
                "catalog_update" => "Admin revised a catalog item",
                "settlement_started" => "Validated settlement file accepted",
                "settlement_completed" => "Settlement processing finished",
                "settlement_queued" => "Validated settlement file queued",
                "settlement_evidence_recorded" => "Biller evidence received",
                _ => action
            };
        if (reason == action || reason is "Quote validated and funds held."
            or "Admin registered a catalog item" or "Admin revised a catalog item"
            or "Validated settlement file accepted" or "Settlement processing finished"
            or "Validated settlement file queued" or "Biller evidence received"
            or "Confirmed biller success; captured held funds." or "Settlement evidence confirmed completion."
            or "Recover reversed commission from incoming float." or "Agent confirmed cash return"
            or "Card funding confirmed" or "Agent cash-in confirmed" or "Balanced journal posted")
            return reason;

        var category = action switch
        {
            "account_blocked" => "Manual account restriction",
            "account_unblocked" => "Manual restriction lifted",
            "refund_approved" => "Support verified refund funding",
            "refund_declined" => "Support declined refund",
            "refund_pending" => "Payer disputed completed payment",
            "kyc_approved" => "Identity verification accepted",
            "kyc_declined" => "Identity verification declined",
            _ => action
        };
        var prefix = $"{category} evidence ";
        if (reason.StartsWith(prefix, StringComparison.Ordinal) && Digest().IsMatch(reason[prefix.Length..])) return reason;
        return prefix + Fingerprint(reason);
    }

    public static string Actor(string value) => value.Length <= 64 ? Reference(value) : $"masked-{Fingerprint(value)}";

    public static string Reference(string value) =>
        value.Length <= 128 && ReferenceFormat().IsMatch(value) && !Sensitive().IsMatch(value)
            ? value : $"masked-{Fingerprint(value)}";

    private static string Fingerprint(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..24];

    [GeneratedRegex(@"\A[A-Za-z_]{1,48}\z")]
    private static partial Regex Code();

    [GeneratedRegex(@"\A[A-F0-9]{24}\z")]
    private static partial Regex Digest();

    [GeneratedRegex(@"\A[A-Za-z0-9_:/.-]+\z")]
    private static partial Regex ReferenceFormat();

    [GeneratedRegex(@"(?i)password|bearer|secret|token|(?:^|[:/])\+?\d{10,19}(?:$|[:/])")]
    private static partial Regex Sensitive();
}
