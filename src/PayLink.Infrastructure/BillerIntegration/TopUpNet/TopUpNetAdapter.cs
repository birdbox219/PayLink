using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using PayLink.Application.BillerIntegration;

namespace PayLink.Infrastructure.BillerIntegration.TopUpNet;

public sealed class TopUpNetAdapter(HttpClient client) : IBillerAdapter
{
    public Task<BillInquiry?> InquireAsync(string accountReference, CancellationToken cancellationToken) =>
        throw new NotSupportedException("TopUpNet uses a customer-declared principal.");

    public async Task<BillerOutcome> PayAsync(BillerPayment payment, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await client.PostAsJsonAsync("recharges", new Recharge(
                payment.PaymentReference, payment.AccountReference, payment.Principal, payment.Currency),
                cancellationToken);
            if (response.StatusCode != HttpStatusCode.Accepted)
            {
                return BillerOutcome.Unknown;
            }

            var accepted = await response.Content.ReadFromJsonAsync<Acceptance>(cancellationToken);
            return accepted?.Status == "accepted" && !string.IsNullOrWhiteSpace(accepted.ExternalReference)
                ? new BillerOutcome(BillerOutcomeKind.Pending, accepted.ExternalReference)
                : BillerOutcome.Unknown;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return BillerOutcome.Unknown;
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or IOException)
        {
            return BillerOutcome.Unknown;
        }
    }

    public Task<BillerOutcome> GetStatusAsync(string paymentReference, CancellationToken cancellationToken) =>
        Task.FromResult(BillerOutcome.Unknown);

    private sealed record Recharge(string Reference, string Phone, decimal Amount, string Currency);
    private sealed record Acceptance(string Status, string ExternalReference);
}
