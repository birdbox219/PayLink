using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PayLink.Application.BillerIntegration;

namespace PayLink.Infrastructure.BillerIntegration.ElectroCo;

public sealed class ElectroCoV2Adapter(HttpClient client, string signingSecret, TimeProvider clock) : IBillerAdapter
{
    private readonly byte[] key = Encoding.UTF8.GetBytes(!string.IsNullOrWhiteSpace(signingSecret)
        ? signingSecret : throw new ArgumentException("A signing secret is required.", nameof(signingSecret)));

    public async Task<BillInquiry?> InquireAsync(string accountReference, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, $"v2/bills/{Uri.EscapeDataString(accountReference)}",
            "", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        var invoice = await response.Content.ReadFromJsonAsync<Invoice>(cancellationToken);
        if (invoice is null || string.IsNullOrWhiteSpace(invoice.BillCode)
            || string.IsNullOrWhiteSpace(invoice.Cycle) || invoice.AmountPiasters <= 0 || invoice.CurrencyCode != "EGP")
        {
            throw new InvalidDataException("ElectroCo returned an invalid invoice.");
        }

        return new BillInquiry(invoice.BillCode, invoice.Cycle, invoice.AmountPiasters / 100m, invoice.CurrencyCode);
    }

    public Task<BillerOutcome> PayAsync(BillerPayment payment, CancellationToken cancellationToken)
    {
        var piasters = payment.Principal * 100m;
        if (piasters <= 0 || piasters > long.MaxValue || decimal.Truncate(piasters) != piasters)
        {
            throw new ArgumentOutOfRangeException(nameof(payment), "Principal must be representable as whole piasters.");
        }

        var body = JsonSerializer.Serialize(new
        {
            merchantReference = payment.PaymentReference,
            meterCode = payment.AccountReference,
            billCode = payment.InvoiceId,
            cycle = payment.BillingPeriod,
            amountPiasters = (long)piasters,
            currencyCode = payment.Currency
        });
        return ReadOutcomeAsync(HttpMethod.Post, "v2/collections", body, cancellationToken);
    }

    public Task<BillerOutcome> GetStatusAsync(string paymentReference, CancellationToken cancellationToken) =>
        ReadOutcomeAsync(HttpMethod.Get, $"v2/collections/{Uri.EscapeDataString(paymentReference)}", "", cancellationToken);

    private async Task<BillerOutcome> ReadOutcomeAsync(
        HttpMethod method, string path, string body, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await SendAsync(method, path, body, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return BillerOutcome.Unknown;
            }

            var payment = await response.Content.ReadFromJsonAsync<PaymentResult>(cancellationToken);
            if (payment is null || string.IsNullOrWhiteSpace(payment.ProviderReference))
            {
                return BillerOutcome.Unknown;
            }

            return payment.ResultCode switch
            {
                "paid" => new BillerOutcome(BillerOutcomeKind.Confirmed, payment.ProviderReference),
                "refused" => new BillerOutcome(BillerOutcomeKind.Refused, payment.ProviderReference,
                    payment.ReasonCode == "invoice_mismatch" ? "invoice_mismatch" : "biller_refused"),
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

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string path, string body, CancellationToken cancellationToken)
    {
        var address = new Uri(client.BaseAddress ?? throw new InvalidOperationException("ElectroCo base URL is required."), path);
        using var request = new HttpRequestMessage(method, address);
        if (method == HttpMethod.Post)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        var timestamp = clock.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var message = Encoding.UTF8.GetBytes($"{method}\n{address.PathAndQuery}\n{timestamp}\n{body}");
        request.Headers.Add("X-ElectroCo-Timestamp", timestamp);
        request.Headers.Add("X-ElectroCo-Signature", Convert.ToHexStringLower(HMACSHA256.HashData(key, message)));
        return await client.SendAsync(request, cancellationToken);
    }

    private sealed record Invoice(string BillCode, string Cycle, long AmountPiasters, string CurrencyCode);
    private sealed record PaymentResult(string ResultCode, string ProviderReference, string? ReasonCode);
}
