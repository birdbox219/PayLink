using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace PayLink.Infrastructure.BillerIntegration.TopUpNet;

public sealed class TopUpNetCallbackVerifier(string signingSecret, TimeProvider clock)
{
    private readonly byte[] key = Encoding.UTF8.GetBytes(!string.IsNullOrWhiteSpace(signingSecret)
        ? signingSecret : throw new ArgumentException("A signing secret is required.", nameof(signingSecret)));

    public bool Verify(string timestamp, string signature, ReadOnlySpan<byte> body)
    {
        Span<byte> actual = stackalloc byte[32];
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        if (!long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var sent)
            || sent < now - 300 || sent > now + 300
            || Convert.FromHexString(signature.AsSpan(), actual, out _, out var written) != OperationStatus.Done
            || written != actual.Length)
        {
            return false;
        }

        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        hmac.AppendData(Encoding.UTF8.GetBytes($"{timestamp}."));
        hmac.AppendData(body);
        return CryptographicOperations.FixedTimeEquals(actual, hmac.GetHashAndReset());
    }
}
