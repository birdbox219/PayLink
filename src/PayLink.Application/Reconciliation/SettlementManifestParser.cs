using System.Globalization;
using System.Text.Json;
using PayLink.Domain.SharedKernel;

namespace PayLink.Application.Reconciliation;

/// <summary>Parses the JSON manifest format produced by PayLink biller settlement fixtures.</summary>
public static class SettlementManifestParser
{
    public static SettlementManifest ParseJson(ReadOnlySpan<byte> utf8Json)
    {
        try
        {
            using var doc = JsonDocument.Parse(utf8Json.ToArray());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new SettlementFileValidationException("Settlement manifest JSON must be an object.");

            var biller = ReadRequiredString(root, "biller");
            var fileId = ReadRequiredString(root, "fileId");
            var schemaVersion = ReadSchemaVersion(root);
            var businessDate = DateOnly.ParseExact(ReadRequiredString(root, "businessDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture);
            var coveredFrom = DateTimeOffset.Parse(ReadRequiredString(root, "coveredFromUtc"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            var coveredUntil = DateTimeOffset.Parse(ReadRequiredString(root, "coveredUntilUtc"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            var isComplete = root.TryGetProperty("complete", out var completeProp) && completeProp.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? completeProp.GetBoolean()
                : throw new SettlementFileValidationException("Manifest 'complete' flag is required.");

            if (!root.TryGetProperty("rowCount", out var rowCountProp) || !rowCountProp.TryGetInt32(out var rowCount))
                throw new SettlementFileValidationException("Manifest 'rowCount' is required.");

            var controlTotal = ReadControlTotal(root);
            var sha256 = ReadRequiredString(root, "sha256");

            return new SettlementManifest(
                biller,
                fileId,
                schemaVersion,
                businessDate,
                coveredFrom,
                coveredUntil,
                isComplete,
                rowCount,
                controlTotal,
                sha256);
        }
        catch (SettlementFileValidationException)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or OverflowException)
        {
            throw new SettlementFileValidationException($"Settlement manifest JSON is invalid: {ex.Message}");
        }
    }

    private static string ReadRequiredString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(prop.GetString()))
            throw new SettlementFileValidationException($"Manifest '{name}' is required.");
        return prop.GetString()!.Trim();
    }

    private static string ReadSchemaVersion(JsonElement root)
    {
        if (!root.TryGetProperty("schemaVersion", out var prop))
            throw new SettlementFileValidationException("Manifest 'schemaVersion' is required.");

        return prop.ValueKind switch
        {
            JsonValueKind.Number when prop.TryGetInt32(out var n) => n.ToString(CultureInfo.InvariantCulture),
            JsonValueKind.String when !string.IsNullOrWhiteSpace(prop.GetString()) => prop.GetString()!.Trim(),
            _ => throw new SettlementFileValidationException("Manifest 'schemaVersion' is invalid.")
        };
    }

    private static decimal ReadControlTotal(JsonElement root)
    {
        if (!root.TryGetProperty("principalControlTotal", out var prop))
            throw new SettlementFileValidationException("Manifest 'principalControlTotal' is required.");

        decimal value;
        if (prop.ValueKind == JsonValueKind.String)
        {
            if (!decimal.TryParse(prop.GetString(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value))
                throw new SettlementFileValidationException("Manifest 'principalControlTotal' is invalid.");
        }
        else if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDecimal(out value))
        {
        }
        else
        {
            throw new SettlementFileValidationException("Manifest 'principalControlTotal' is invalid.");
        }

        if (EgpMoney.GetScale(value) > 2)
            throw new SettlementFileValidationException("Manifest 'principalControlTotal' cannot have more than two decimal places.");

        return value;
    }
}
