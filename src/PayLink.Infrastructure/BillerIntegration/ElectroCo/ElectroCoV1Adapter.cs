using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using PayLink.Application.BillerIntegration;

namespace PayLink.Infrastructure.BillerIntegration.ElectroCo;

public sealed class ElectroCoV1Adapter(HttpClient client) : IBillerAdapter
{
    public async Task<BillInquiry?> InquireAsync(string accountReference, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(
            $"v1/invoices/{Uri.EscapeDataString(accountReference)}", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        var invoice = await response.Content.ReadFromJsonAsync<Invoice>(cancellationToken);
        if (invoice is null || string.IsNullOrWhiteSpace(invoice.InvoiceId)
            || string.IsNullOrWhiteSpace(invoice.BillingPeriod) || invoice.Amount <= 0
            || invoice.Currency != "EGP" || decimal.Round(invoice.Amount, 2) != invoice.Amount)
        {
            throw new InvalidDataException("ElectroCo returned an invalid invoice.");
        }

        return new BillInquiry(invoice.InvoiceId, invoice.BillingPeriod, invoice.Amount, invoice.Currency);
    }

    public Task<BillerOutcome> PayAsync(BillerPayment payment, CancellationToken cancellationToken) =>
        ReadOutcomeAsync(
            token => client.PostAsJsonAsync("v1/payments", new PaymentRequest(
                payment.PaymentReference, payment.AccountReference, payment.InvoiceId,
                payment.BillingPeriod, payment.Principal, payment.Currency), token),
            cancellationToken);

    public Task<BillerOutcome> GetStatusAsync(string paymentReference, CancellationToken cancellationToken) =>
        ReadOutcomeAsync(token => client.GetAsync(
            $"v1/payments/{Uri.EscapeDataString(paymentReference)}", token), cancellationToken);

    private static async Task<BillerOutcome> ReadOutcomeAsync(
        Func<CancellationToken, Task<HttpResponseMessage>> send, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await send(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return BillerOutcome.Unknown;
            }

            var result = await response.Content.ReadFromJsonAsync<PaymentResult>(cancellationToken);
            if (result is null || string.IsNullOrWhiteSpace(result.ExternalReference))
            {
                return BillerOutcome.Unknown;
            }

            return result.Status switch
            {
                "paid" => new BillerOutcome(BillerOutcomeKind.Confirmed, result.ExternalReference),
                "refused" => new BillerOutcome(BillerOutcomeKind.Refused, result.ExternalReference,
                    result.Reason == "invoice_mismatch" ? "invoice_mismatch" : "biller_refused"),
                _ => BillerOutcome.Unknown
            };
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

    private sealed record Invoice(string InvoiceId, string BillingPeriod, decimal Amount, string Currency);
    private sealed record PaymentRequest(string Reference, string Meter, string? InvoiceId, string? BillingPeriod,
        decimal Amount, string Currency);
    private sealed record PaymentResult(string Status, string ExternalReference, string? Reason);
}
