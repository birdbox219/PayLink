using System.Diagnostics.CodeAnalysis;

namespace PayLink.Domain.Accounts;

/// <summary>
/// Normalizes email addresses to trimmed lowercase canonical form before uniqueness checks.
/// </summary>
public sealed record EmailAddress
{
    public const int MaxLength = 254;
    private const int MaxLocalLength = 64;

    public string Value { get; }

    private EmailAddress(string value) => Value = value;

    public static bool TryParse(string? input, [NotNullWhen(true)] out EmailAddress? emailAddress)
    {
        emailAddress = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var trimmed = input.Trim();
        if (trimmed.Length > MaxLength)
        {
            return false;
        }

        var atIndex = trimmed.IndexOf('@');
        if (atIndex <= 0 || atIndex == trimmed.Length - 1 || trimmed.IndexOf('@', atIndex + 1) >= 0)
        {
            return false;
        }

        var local = trimmed.AsSpan(0, atIndex);
        var domain = trimmed.AsSpan(atIndex + 1);

        if (!IsValidLocalPart(local) || !IsValidDomainPart(domain))
        {
            return false;
        }

        emailAddress = new EmailAddress(trimmed.ToLowerInvariant());
        return true;
    }

    public static EmailAddress Parse(string input) =>
        TryParse(input, out var emailAddress)
            ? emailAddress
            : throw new ArgumentException("Invalid email address.", nameof(input));

    public override string ToString() => Value;

    private static bool IsValidLocalPart(ReadOnlySpan<char> local)
    {
        if (local.Length is 0 or > MaxLocalLength || local[0] == '.' || local[^1] == '.')
        {
            return false;
        }

        var previousDot = false;
        foreach (var character in local)
        {
            if (character == '.')
            {
                if (previousDot)
                {
                    return false;
                }

                previousDot = true;
                continue;
            }

            previousDot = false;
            if (!IsAllowedLocalCharacter(character))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsAllowedLocalCharacter(char character) =>
        char.IsAsciiLetterOrDigit(character)
        || character is '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '/' or '=' or '?' or '^' or '_'
            or '`' or '{' or '|' or '}' or '~';

    private static bool IsValidDomainPart(ReadOnlySpan<char> domain)
    {
        if (domain.Length is < 3 or > 253 || domain[0] == '.' || domain[^1] == '.')
        {
            return false;
        }

        var labelCount = 0;
        var start = 0;
        for (var i = 0; i <= domain.Length; i++)
        {
            if (i != domain.Length && domain[i] != '.')
            {
                continue;
            }

            var label = domain[start..i];
            if (!IsValidDomainLabel(label))
            {
                return false;
            }

            labelCount++;
            if (i == domain.Length && !IsValidTopLevelDomain(label))
            {
                return false;
            }

            start = i + 1;
        }

        return labelCount >= 2;
    }

    private static bool IsValidDomainLabel(ReadOnlySpan<char> label)
    {
        if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-')
        {
            return false;
        }

        foreach (var character in label)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character != '-')
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValidTopLevelDomain(ReadOnlySpan<char> tld)
    {
        if (tld.Length < 2)
        {
            return false;
        }

        foreach (var character in tld)
        {
            if (!char.IsAsciiLetter(character))
            {
                return false;
            }
        }

        return true;
    }
}
