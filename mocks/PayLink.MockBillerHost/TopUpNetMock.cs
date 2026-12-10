using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace PayLink.MockBillerHost;

internal sealed class TopUpNetMock(
    IConfiguration configuration,
    IHttpClientFactory clients,
    ILogger<TopUpNetMock> logger) : BackgroundService
{
    private readonly Uri callbackUrl = new(configuration["TopUpNet:CallbackUrl"]
        ?? throw new InvalidOperationException("TopUpNet:CallbackUrl is required."));
    private readonly byte[] secret = Encoding.UTF8.GetBytes(configuration["TopUpNet:SigningSecret"]
        ?? throw new InvalidOperationException("TopUpNet:SigningSecret is required."));
    private readonly int delay = configuration.GetValue("TopUpNet:CallbackDelayMilliseconds", 120_000);
    private readonly bool duplicate = configuration.GetValue<bool>("TopUpNet:DuplicateCallback");
    private readonly bool refuse = configuration.GetValue<bool>("TopUpNet:Refuse");
    private readonly Channel<Recharge> queue = Channel.CreateBounded<Recharge>(1024);
    private readonly Dictionary<string, Recharge> history = new(StringComparer.Ordinal);
    private readonly object gate = new();

    public void Map(WebApplication app)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(delay);
        if (secret.Length == 0)
        {
            throw new InvalidOperationException("TopUpNet:SigningSecret cannot be empty.");
        }

        app.MapPost("/recharges", (Recharge recharge) =>
        {
            if (string.IsNullOrWhiteSpace(recharge.Reference) || string.IsNullOrWhiteSpace(recharge.Phone)
                || recharge.Amount <= 0 || decimal.Round(recharge.Amount, 2) != recharge.Amount
                || recharge.Currency != "EGP")
            {
                return Results.BadRequest();
            }

            lock (gate)
            {
                if (history.TryGetValue(recharge.Reference, out var previous))
                {
                    return previous == recharge ? Accepted(recharge.Reference) : Results.Conflict();
                }

                if (!queue.Writer.TryWrite(recharge))
                {
                    return Results.StatusCode((int)HttpStatusCode.ServiceUnavailable);
                }

                history.Add(recharge.Reference, recharge);
            }

            return Accepted(recharge.Reference);
        });
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Parallel.ForEachAsync(queue.Reader.ReadAllAsync(stoppingToken),
            new ParallelOptions { MaxDegreeOfParallelism = 32, CancellationToken = stoppingToken },
            DeliverAsync);

    private async ValueTask DeliverAsync(Recharge recharge, CancellationToken cancellationToken)
    {
        await Task.Delay(delay, cancellationToken);
        var reference = $"TN-{recharge.Reference}";
        var body = JsonSerializer.Serialize(new
        {
            eventId = reference,
            paymentReference = recharge.Reference,
            externalReference = reference,
            principal = recharge.Amount,
            currency = recharge.Currency,
            outcome = refuse ? "failed" : "success"
        });
        using var client = clients.CreateClient("TopUpNetCallback");
        await SendAsync(client, body, cancellationToken);
        if (duplicate)
        {
            await SendAsync(client, body, cancellationToken);
        }
    }

    private async Task SendAsync(HttpClient client, string body, CancellationToken cancellationToken)
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var signature = Convert.ToHexStringLower(HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes($"{timestamp}.{body}")));
        using var request = new HttpRequestMessage(HttpMethod.Post, callbackUrl);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        request.Headers.Add("X-TopUpNet-Timestamp", timestamp);
        request.Headers.Add("X-TopUpNet-Signature", signature);
        try
        {
            using var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("TopUpNet callback was declined with status {StatusCode}.", response.StatusCode);
            }
        }
        catch (HttpRequestException)
        {
            logger.LogWarning("TopUpNet callback could not reach the receiver.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("TopUpNet callback delivery timed out.");
        }
    }

    private static IResult Accepted(string reference) =>
        Results.Accepted(value: new { status = "accepted", externalReference = $"TN-{reference}" });

    private sealed record Recharge(string Reference, string Phone, decimal Amount, string Currency);
}
