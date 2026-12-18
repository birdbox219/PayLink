using System.Diagnostics;
using PayLink.Api.Observability;

namespace PayLink.Api.Payments;

// The ElectroCo path includes the customer's meter. Record only bounded dimensions.
internal sealed class BillerDiagnostics(
    string provider,
    ILogger<BillerDiagnostics> logger,
    PayLinkTelemetry telemetry) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var response = await base.SendAsync(request, cancellationToken);
            var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var outcome = (int)response.StatusCode switch
            {
                >= 200 and < 300 => "2xx",
                >= 400 and < 500 => "4xx",
                _ => "5xx"
            };
            telemetry.RecordBillerDispatch(provider, outcome, elapsedMs);
            logger.LogInformation("Biller {Provider} returned {StatusCode} in {ElapsedMs} ms",
                provider, (int)response.StatusCode, elapsedMs);
            return response;
        }
        catch (Exception error)
        {
            var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            telemetry.RecordBillerDispatch(provider, error.GetType().Name, elapsedMs);
            logger.LogWarning("Biller {Provider} failed with {ErrorType} after {ElapsedMs} ms",
                provider, error.GetType().Name, elapsedMs);
            throw;
        }
    }
}
