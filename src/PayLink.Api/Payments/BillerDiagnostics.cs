using System.Diagnostics;

namespace PayLink.Api.Payments;

// The ElectroCo path includes the customer's meter. Record only bounded dimensions.
internal sealed class BillerDiagnostics(string provider, ILogger<BillerDiagnostics> logger) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var response = await base.SendAsync(request, cancellationToken);
            logger.LogInformation("Biller {Provider} returned {StatusCode} in {ElapsedMs} ms",
                provider, (int)response.StatusCode, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return response;
        }
        catch (Exception error)
        {
            logger.LogWarning("Biller {Provider} failed with {ErrorType} after {ElapsedMs} ms",
                provider, error.GetType().Name, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            throw;
        }
    }
}
