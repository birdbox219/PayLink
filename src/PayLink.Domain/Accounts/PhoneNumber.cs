using System.Diagnostics.CodeAnalysis;

namespace PayLink.Domain.Accounts;

/// <summary>
/// Normalizes valid Egyptian mobile numbers (<c>01...</c>, <c>00201...</c>, <c>+201...</c>) to E.164 (<c>+201XXXXXXXXX</c>).
/// </summary>
public sealed record PhoneNumber
{
    public string Value { get; }

    private PhoneNumber(string value) => Value = value;

    public static bool TryParse(string? input, [NotNullWhen(true)] out PhoneNumber? phoneNumber)
    {
        phoneNumber = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var trimmed = input.Trim();
        var buffer = new char[trimmed.Length];
        var length = 0;

        for (var i = 0; i < trimmed.Length; i++)
        {
            var character = trimmed[i];
            if (character is ' ' or '-')
            {
                continue;
            }

            if (character == '+')
            {
                if (length != 0)
                {
                    return false;
                }

                buffer[length++] = character;
                continue;
            }

            if (!char.IsAsciiDigit(character))
            {
                return false;
            }

            buffer[length++] = character;
        }

        var compact = buffer.AsSpan(0, length);
        ReadOnlySpan<char> national;

        if (compact.StartsWith("+20", StringComparison.Ordinal))
        {
            national = compact[3..];
        }
        else if (compact.StartsWith("0020", StringComparison.Ordinal))
        {
            national = compact[4..];
        }
        else if (compact.StartsWith("01", StringComparison.Ordinal))
        {
            national = compact[1..];
        }
        else
        {
            return false;
        }

        if (!IsValidEgyptianMobileSubscriber(national))
        {
            return false;
        }

        phoneNumber = new PhoneNumber(string.Concat("+20", national));
        return true;
    }

    public static PhoneNumber Parse(string input) =>
        TryParse(input, out var phoneNumber)
            ? phoneNumber
            : throw new ArgumentException("Invalid Egyptian mobile phone number.", nameof(input));

    public override string ToString() => Value;

    private static bool IsValidEgyptianMobileSubscriber(ReadOnlySpan<char> national)
    {
        if (national.Length != 10 || national[0] != '1')
        {
            return false;
        }

        if (national[1] is not ('0' or '1' or '2' or '5'))
        {
            return false;
        }

        for (var i = 2; i < national.Length; i++)
        {
            if (!char.IsAsciiDigit(national[i]))
            {
                return false;
            }
        }

        return true;
    }
}
