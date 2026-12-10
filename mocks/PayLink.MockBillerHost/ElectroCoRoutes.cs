using System.Collections.Concurrent;

namespace PayLink.MockBillerHost;

internal static class ElectroCoRoutes
{
    private const string DemoMeter = "METER-001";
    private static readonly Invoice DemoInvoice = new("ELEC-001", "2026-12", 350m, "EGP");

    public static void Map(WebApplication app)
    {
        var payments = new ConcurrentDictionary<string, Payment>(StringComparer.Ordinal);
        var delay = app.Configuration.GetValue<int>("ElectroCo:PaymentDelayMilliseconds");
        ArgumentOutOfRangeException.ThrowIfNegative(delay);
        var routes = app.MapGroup("/v1");

        routes.MapGet("/invoices/{meter}", (string meter) =>
            meter == DemoMeter ? Results.Ok(DemoInvoice) : Results.NotFound());

        routes.MapPost("/payments", async (PaymentRequest request, CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.Reference))
            {
                return Results.BadRequest();
            }

            var payment = payments.GetOrAdd(request.Reference, _ => new Payment(request, Decide(request)));
            if (payment.Request != request)
            {
                return Results.Conflict();
            }

            await Task.Delay(delay, cancellationToken);
            return Results.Ok(payment.Result);
        });

        routes.MapGet("/payments/{reference}", (string reference) =>
            payments.TryGetValue(reference, out var payment)
                ? Results.Ok(payment.Result)
                : Results.NotFound());
        MapVersionTwo(app, payments, delay);
    }

    private static void MapVersionTwo(WebApplication app, ConcurrentDictionary<string, Payment> payments, int delay)
    {
        var secret = app.Configuration["ElectroCo:V2SigningSecret"];
        var routes = app.MapGroup("/v2");
        routes.MapGet("/bills/{meter}", (HttpRequest request, string meter) =>
        {
            if (!ElectroCoRequestSignature.IsValid(request, secret, ""))
            {
                return Results.Unauthorized();
            }

            return meter == DemoMeter
                ? Results.Ok(new
                {
                    billCode = DemoInvoice.InvoiceId,
                    cycle = DemoInvoice.BillingPeriod,
                    amountPiasters = (long)(DemoInvoice.Amount * 100),
                    currencyCode = DemoInvoice.Currency
                })
                : Results.NotFound();
        });
        routes.MapPost("/collections", async (HttpRequest request, CancellationToken cancellationToken) =>
        {
            using var reader = new StreamReader(request.Body);
            var body = await reader.ReadToEndAsync(cancellationToken);
            if (!ElectroCoRequestSignature.IsValid(request, secret, body))
            {
                return Results.Unauthorized();
            }

            V2PaymentRequest? collection;
            try
            {
                collection = System.Text.Json.JsonSerializer.Deserialize<V2PaymentRequest>(
                    body, System.Text.Json.JsonSerializerOptions.Web);
            }
            catch (System.Text.Json.JsonException)
            {
                return Results.BadRequest();
            }

            if (collection is null || string.IsNullOrWhiteSpace(collection.MerchantReference))
            {
                return Results.BadRequest();
            }

            var intent = new PaymentRequest(collection.MerchantReference, collection.MeterCode, collection.BillCode,
                collection.Cycle, collection.AmountPiasters / 100m, collection.CurrencyCode);
            var payment = payments.GetOrAdd(intent.Reference, _ => new Payment(intent, Decide(intent)));
            if (payment.Request != intent)
            {
                return Results.Conflict();
            }

            await Task.Delay(delay, cancellationToken);
            return VersionTwoResult(payment.Result);
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(16_384));
        routes.MapGet("/collections/{reference}", (HttpRequest request, string reference) =>
        {
            if (!ElectroCoRequestSignature.IsValid(request, secret, ""))
            {
                return Results.Unauthorized();
            }

            return payments.TryGetValue(reference, out var payment)
                ? VersionTwoResult(payment.Result)
                : Results.NotFound();
        });
    }

    private static IResult VersionTwoResult(PaymentResult result) =>
        Results.Ok(new { resultCode = result.Status, providerReference = result.ExternalReference, reasonCode = result.Reason });

    private static PaymentResult Decide(PaymentRequest request)
    {
        var matchesInvoice = request.Meter == DemoMeter
            && request.InvoiceId == DemoInvoice.InvoiceId
            && request.BillingPeriod == DemoInvoice.BillingPeriod
            && request.Amount == DemoInvoice.Amount
            && request.Currency == DemoInvoice.Currency;
        var reference = $"EC-{request.Reference}";
        return matchesInvoice
            ? new PaymentResult("paid", reference, null)
            : new PaymentResult("refused", reference, "invoice_mismatch");
    }

    private sealed record Invoice(string InvoiceId, string BillingPeriod, decimal Amount, string Currency);
    private sealed record PaymentRequest(string Reference, string Meter, string InvoiceId, string BillingPeriod,
        decimal Amount, string Currency);
    private sealed record V2PaymentRequest(string MerchantReference, string MeterCode, string BillCode, string Cycle,
        long AmountPiasters, string CurrencyCode);
    private sealed record PaymentResult(string Status, string ExternalReference, string? Reason);
    private sealed record Payment(PaymentRequest Request, PaymentResult Result);
}
