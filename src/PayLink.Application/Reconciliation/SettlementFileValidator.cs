using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace PayLink.Application.Reconciliation;

public sealed record SettlementManifest(
    string BillerCode,
    string FileId,
    string SchemaVersion,
    DateOnly BusinessDate,
    DateTimeOffset CoveredFrom,
    DateTimeOffset CoveredUntil,
    bool IsComplete,
    int RowCount,
    decimal PrincipalControlTotal,
    string Sha256Digest);

public sealed record ValidatedSettlementRow(
    int SourceRowNumber,
    string PaymentReference,
    string? ExternalReference,
    decimal Principal,
    string Currency,
    SettlementOutcome Outcome);

public sealed record ValidatedSettlementFile(SettlementManifest Manifest, int PhysicalRowCount, IReadOnlyList<ValidatedSettlementRow> Rows, string Sha256Digest);

public sealed class SettlementFileValidationException(string message) : Exception(message);

/// <summary>Validates the complete trusted-file envelope before any row reaches Payment Processing.</summary>
public sealed class SettlementFileValidator
{
    private static readonly string[] ExpectedHeader = ["paymentRef", "externalRef", "principal", "currency", "outcome"];
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public ValidatedSettlementFile Validate(ReadOnlySpan<byte> content, SettlementManifest manifest, bool sourceAuthenticated)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (!sourceAuthenticated) throw Invalid("The settlement source is not authenticated.");
        if (string.IsNullOrWhiteSpace(manifest.BillerCode) || string.IsNullOrWhiteSpace(manifest.FileId)) throw Invalid("Biller and file identifiers are required.");
        if (manifest.SchemaVersion != "1") throw Invalid("Unsupported settlement schema version.");
        if (manifest.CoveredUntil <= manifest.CoveredFrom) throw Invalid("Settlement coverage interval is invalid.");
        if (manifest.RowCount < 0 || manifest.PrincipalControlTotal < 0) throw Invalid("Manifest row count and control total cannot be negative.");
        if (manifest.Sha256Digest.Length != 64 || !manifest.Sha256Digest.All(Uri.IsHexDigit)) throw Invalid("Manifest SHA-256 digest is malformed.");

        var actualDigest = SHA256.HashData(content);
        var expectedDigest = Convert.FromHexString(manifest.Sha256Digest);
        if (!CryptographicOperations.FixedTimeEquals(actualDigest, expectedDigest)) throw Invalid("Settlement file digest does not match its manifest.");

        string csv;
        try { csv = StrictUtf8.GetString(content); }
        catch (DecoderFallbackException) { throw Invalid("Settlement file is not valid UTF-8."); }

        var records = ParseCsv(csv);
        if (records.Count == 0 || !records[0].SequenceEqual(ExpectedHeader, StringComparer.Ordinal)) throw Invalid("Settlement header does not match schema version 1.");

        var physicalCount = records.Count - 1;
        if (physicalCount != manifest.RowCount) throw Invalid("Physical settlement row count does not match its manifest.");

        decimal total = 0;
        var unique = new Dictionary<string, ValidatedSettlementRow>(StringComparer.Ordinal);
        for (var index = 1; index < records.Count; index++)
        {
            var fields = records[index];
            var rowNumber = index + 1;
            if (fields.Count != ExpectedHeader.Length) throw Invalid($"Row {rowNumber} has the wrong number of columns.");
            var paymentRef = fields[0].Trim();
            var externalRef = string.IsNullOrWhiteSpace(fields[1]) ? null : fields[1].Trim();
            if (paymentRef.Length == 0) throw Invalid($"Row {rowNumber} has no payment reference.");
            if (!decimal.TryParse(fields[2], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var principal)
                || principal < 5 || principal > 10_000 || DecimalScale(principal) > 2)
                throw Invalid($"Row {rowNumber} has an invalid EGP principal.");
            var currency = fields[3].Trim();
            if (!string.Equals(currency, "EGP", StringComparison.Ordinal)) throw Invalid($"Row {rowNumber} uses an unsupported currency.");
            var outcome = fields[4].Trim().ToLowerInvariant() switch
            {
                "paid" => SettlementOutcome.Paid,
                "refused" => SettlementOutcome.Refused,
                _ => throw Invalid($"Row {rowNumber} has an unsupported outcome.")
            };

            total += principal; // Physical duplicate rows remain part of the signed control total.
            var row = new ValidatedSettlementRow(rowNumber, paymentRef, externalRef, principal, currency, outcome);
            if (unique.TryGetValue(paymentRef, out var previous))
            {
                if (previous.ExternalReference != row.ExternalReference || previous.Principal != row.Principal
                    || previous.Currency != row.Currency || previous.Outcome != row.Outcome)
                    throw Invalid($"Rows for payment {paymentRef} contain contradictory settlement evidence.");
            }
            else
            {
                unique.Add(paymentRef, row);
            }
        }

        if (total != manifest.PrincipalControlTotal) throw Invalid("Principal control total does not match the manifest.");
        return new ValidatedSettlementFile(manifest, physicalCount, unique.Values.ToArray(), Convert.ToHexString(actualDigest));
    }

    private static SettlementFileValidationException Invalid(string message) => new(message);

    private static int DecimalScale(decimal value) => (decimal.GetBits(value)[3] >> 16) & 0x7F;

    private static List<List<string>> ParseCsv(string csv)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        var quoteClosed = false;
        for (var i = 0; i < csv.Length; i++)
        {
            var ch = csv[i];
            if (quoted)
            {
                if (ch == '"' && i + 1 < csv.Length && csv[i + 1] == '"') { field.Append('"'); i++; }
                else if (ch == '"') { quoted = false; quoteClosed = true; }
                else field.Append(ch);
            }
            else if (quoteClosed && ch is not (',' or '\r' or '\n')) throw Invalid("Settlement CSV has characters after a closing quote.");
            else if (ch == '"' && field.Length == 0) quoted = true;
            else if (ch == '"') throw Invalid("Settlement CSV contains a quote inside an unquoted field.");
            else if (ch == ',') { row.Add(field.ToString()); field.Clear(); quoteClosed = false; }
            else if (ch is '\r' or '\n')
            {
                row.Add(field.ToString()); field.Clear();
                if (row.Count > 1 || row[0].Length > 0 || i < csv.Length - 1) rows.Add(row);
                row = [];
                quoteClosed = false;
                if (ch == '\r' && i + 1 < csv.Length && csv[i + 1] == '\n') i++;
            }
            else field.Append(ch);
        }
        if (quoted) throw Invalid("Settlement CSV contains an unterminated quoted field.");
        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            rows.Add(row);
        }
        return rows;
    }
}
