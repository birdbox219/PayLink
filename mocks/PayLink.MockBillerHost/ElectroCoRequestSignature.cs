using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace PayLink.MockBillerHost;

internal static class ElectroCoRequestSignature
{
    public static bool IsValid(HttpRequest request, string? secret, string body)
    {
        var timestamp = request.Headers["X-ElectroCo-Timestamp"].ToString();
        var signature = request.Headers["X-ElectroCo-Signature"].ToString();
        Span<byte> actual = stackalloc byte[32];
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (string.IsNullOrEmpty(secret)
            || !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var sent)
            || sent < now - 300 || sent > now + 300
            || Convert.FromHexString(signature.AsSpan(), actual, out _, out var written)
                != System.Buffers.OperationStatus.Done || written != actual.Length)
        {
            return false;
        }

        var target = request.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>()?.RawTarget;
        var message = Encoding.UTF8.GetBytes($"{request.Method}\n{target}\n{timestamp}\n{body}");
        return CryptographicOperations.FixedTimeEquals(actual, HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), message));
    }
}
