using System.Globalization;
using System.Net;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using PayLink.Application.BillerIntegration;

namespace PayLink.Infrastructure.BillerIntegration.AquaCo;

public sealed class AquaCoAdapter(HttpClient client) : IBillerAdapter
{
    public async Task<BillInquiry?> InquireAsync(string accountReference, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(new XElement("inquire", new XElement("account", accountReference)),
            cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        var invoice = await ReadBodyAsync(response, cancellationToken);
        var id = (string?)invoice?.Element("id");
        var period = (string?)invoice?.Element("period");
        if (invoice?.Name != "invoice" || string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(period)
            || (string?)invoice.Element("currency") != "EGP"
            || !decimal.TryParse((string?)invoice.Element("amount"), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var principal)
            || principal <= 0 || decimal.Round(principal, 2) != principal)
        {
            throw new InvalidDataException("AquaCo returned an invalid invoice.");
        }

        return new BillInquiry(id, period, principal, "EGP");
    }

    public Task<BillerOutcome> PayAsync(BillerPayment payment, CancellationToken cancellationToken) =>
        ReadOutcomeAsync(new XElement("pay", new XElement("account", payment.AccountReference),
            new XElement("invoice", payment.InvoiceId), new XElement("period", payment.BillingPeriod),
            new XElement("amount", payment.Principal.ToString(CultureInfo.InvariantCulture)),
            new XElement("currency", payment.Currency), new XElement("reference", payment.PaymentReference)),
            cancellationToken);

    public Task<BillerOutcome> GetStatusAsync(string paymentReference, CancellationToken cancellationToken) =>
        ReadOutcomeAsync(new XElement("status", new XElement("reference", paymentReference)), cancellationToken);

    private async Task<BillerOutcome> ReadOutcomeAsync(XElement operation, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await SendAsync(operation, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return BillerOutcome.Unknown;
            }

            var result = await ReadBodyAsync(response, cancellationToken);
            var reference = (string?)result?.Element("externalReference");
            if (result?.Name != "paymentResult" || string.IsNullOrWhiteSpace(reference))
            {
                return BillerOutcome.Unknown;
            }

            return (string?)result.Element("code") switch
            {
                "PAID" => new BillerOutcome(BillerOutcomeKind.Confirmed, reference),
                "OVERPAYMENT" => new BillerOutcome(BillerOutcomeKind.Refused, reference, "overpayment"),
                "INVOICE_MISMATCH" => new BillerOutcome(BillerOutcomeKind.Refused, reference, "invoice_mismatch"),
                _ => BillerOutcome.Unknown
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return BillerOutcome.Unknown;
        }
        catch (Exception exception) when (exception is HttpRequestException or XmlException or IOException)
        {
            return BillerOutcome.Unknown;
        }
    }

    private async Task<HttpResponseMessage> SendAsync(XElement operation, CancellationToken cancellationToken)
    {
        using var content = new StringContent(
            new XElement("Envelope", new XElement("Body", operation)).ToString(SaveOptions.DisableFormatting),
            Encoding.UTF8, "text/xml");
        return await client.PostAsync("soap", content, cancellationToken);
    }

    private static async Task<XElement?> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            Async = true,
            DtdProcessing = DtdProcessing.Prohibit,
            MaxCharactersInDocument = 16_384
        });
        var envelope = await XElement.LoadAsync(reader, LoadOptions.None, cancellationToken);
        return envelope.Name == "Envelope" ? envelope.Element("Body")?.Elements().FirstOrDefault() : null;
    }
}
