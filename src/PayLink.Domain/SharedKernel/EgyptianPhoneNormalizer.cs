namespace PayLink.Domain.SharedKernel;

/// <summary>Normalizes Egyptian mobile numbers (01..., 00201..., +201...) to E.164 (+201...).</summary>
public static class EgyptianPhoneNormalizer
{
    public static string Normalize(string rawPhone)
    {
        if (string.IsNullOrWhiteSpace(rawPhone))
            throw new ArgumentException("Phone number is required.", nameof(rawPhone));

        var compact = new string(rawPhone.Where(c => !char.IsWhiteSpace(c) && c != '-' && c != '(' && c != ')').ToArray());

        string national;
        if (compact.StartsWith("+20", StringComparison.Ordinal))
            national = compact[3..];
        else if (compact.StartsWith("0020", StringComparison.Ordinal))
            national = compact[4..];
        else if (compact.StartsWith("0", StringComparison.Ordinal))
            national = compact[1..];
        else
            throw new ArgumentException("Phone number must be a valid Egyptian mobile number.", nameof(rawPhone));

        if (national.Length != 10 || !national.All(char.IsAsciiDigit) || national[0] != '1' || national[1] is not ('0' or '1' or '2' or '5'))
            throw new ArgumentException("Phone number must be a valid Egyptian mobile number.", nameof(rawPhone));

        return "+20" + national;
    }

    public static string Mask(string normalizedPhone)
    {
        if (string.IsNullOrWhiteSpace(normalizedPhone) || normalizedPhone.Length < 6)
            return "***";
        return $"{normalizedPhone[..5]}****{normalizedPhone[^2..]}";
    }
}
