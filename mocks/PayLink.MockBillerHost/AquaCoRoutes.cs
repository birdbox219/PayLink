using System.Collections.Concurrent;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace PayLink.MockBillerHost;

internal static class AquaCoRoutes
{
    private const string Account = "WATER-001";
    private const string Invoice = "WATER-DEC-001";
    private const string Period = "2026-12";
    private const decimal Principal = 125m;

    public static void Map(WebApplication app)
    {
        var payments = new ConcurrentDictionary<string, Payment>(StringComparer.Ordinal);
        var delay = app.Configuration.GetValue("AquaCo:PaymentDelayMilliseconds", 3000);
        ArgumentOutOfRangeException.ThrowIfNegative(delay);
        app.MapPost("/soap", async (HttpRequest request, CancellationToken cancellationToken) =>
        {
            XElement? operation;
            try
            {
                using var reader = XmlReader.Create(request.Body, new XmlReaderSettings
                {
                    Async = true,
                    DtdProcessing = DtdProcessing.Prohibit,
                    MaxCharactersInDocument = 16_384
                });
                var envelope = await XElement.LoadAsync(reader, LoadOptions.None, cancellationToken);
                operation = envelope.Name == "Envelope" ? envelope.Element("Body")?.Elements().FirstOrDefault() : null;
            }
            catch (XmlException)
            {
                return Results.BadRequest();
            }

            if (operation is null)
            {
                return Results.BadRequest();
            }

            switch (operation.Name.LocalName)
            {
                case "inquire":
                    return (string?)operation.Element("account") == Account
                        ? Soap(new XElement("invoice", new XElement("id", Invoice), new XElement("period", Period),
                            new XElement("amount", Principal.ToString("F2", CultureInfo.InvariantCulture)),
                            new XElement("currency", "EGP")))
                        : Results.NotFound();
                case "status":
                    var lookup = (string?)operation.Element("reference");
                    return lookup is not null && payments.TryGetValue(lookup, out var existing)
                        ? Soap(existing.Result)
                        : Results.NotFound();
                case "pay":
                    var reference = (string?)operation.Element("reference");
                    if (string.IsNullOrWhiteSpace(reference) || !decimal.TryParse(
                            (string?)operation.Element("amount"), NumberStyles.AllowDecimalPoint,
                            CultureInfo.InvariantCulture, out var amount))
                    {
                        return Results.BadRequest();
                    }

                    var intent = new Intent((string?)operation.Element("account"), (string?)operation.Element("invoice"),
                        (string?)operation.Element("period"), amount, (string?)operation.Element("currency"));
                    var payment = payments.GetOrAdd(reference, _ => new Payment(intent, Decide(reference, intent)));
                    if (payment.Intent != intent)
                    {
                        return Results.Conflict();
                    }

                    await Task.Delay(delay, cancellationToken);
                    return Soap(payment.Result);
                default:
                    return Results.BadRequest();
            }
        });
    }

    private static XElement Decide(string reference, Intent intent)
    {
        var code = intent switch
        {
            { Account: Account, Invoice: Invoice, Period: Period, Currency: "EGP", Amount: Principal } => "PAID",
            { Account: Account, Invoice: Invoice, Period: Period, Currency: "EGP", Amount: > Principal } => "OVERPAYMENT",
            _ => "INVOICE_MISMATCH"
        };
        return new XElement("paymentResult", new XElement("code", code),
            new XElement("externalReference", $"AQ-{reference}"));
    }

    private static IResult Soap(XElement payload) => Results.Text(
        new XElement("Envelope", new XElement("Body", new XElement(payload))).ToString(SaveOptions.DisableFormatting),
        "text/xml");

    private sealed record Intent(string? Account, string? Invoice, string? Period, decimal Amount, string? Currency);
    private sealed record Payment(Intent Intent, XElement Result);
}
