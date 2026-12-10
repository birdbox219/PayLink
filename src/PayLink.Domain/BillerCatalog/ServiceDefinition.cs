namespace PayLink.Domain.BillerCatalog;

public sealed record ServiceInputField(string Name, string Type, bool Required);

public sealed record ServiceDefinition(string Name, bool Active, string InquiryMode, decimal Minimum, decimal Maximum,
    IReadOnlyList<ServiceInputField> Fields)
{
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 120)
        {
            return "invalid_service_name";
        }

        if (InquiryMode is not ("live" or "declared" or "batch"))
        {
            return "invalid_inquiry_mode";
        }

        if (Minimum <= 0 || Maximum < Minimum || Maximum > 9_999_999_999_999_999.99m
            || decimal.Round(Minimum, 2) != Minimum || decimal.Round(Maximum, 2) != Maximum)
        {
            return "invalid_amount_bounds";
        }

        if (Fields is null || Fields.Count > 32)
        {
            return "invalid_input_fields";
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in Fields)
        {
            if (field is null || string.IsNullOrWhiteSpace(field.Name) || field.Name.Length > 64
                || !field.Name.All(character => char.IsAsciiLetterOrDigit(character) || character == '_')
                || field.Type is not ("text" or "phone" or "decimal") || !names.Add(field.Name))
            {
                return "invalid_input_fields";
            }
        }

        return null;
    }
}
