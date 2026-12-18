namespace PayLink.MockBillerHost;

public static class MockBillerRoutes
{
    public static void Configure(WebApplicationBuilder builder)
    {
        // Hosting request-start and finish messages include the raw meter in the URL.
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
        if (string.Equals(builder.Configuration["BILLER_MODE"], "TopUpNet", StringComparison.OrdinalIgnoreCase))
        {
            builder.Services.AddHttpClient("TopUpNetCallback");
            builder.Services.AddSingleton<TopUpNetMock>();
            builder.Services.AddHostedService(services => services.GetRequiredService<TopUpNetMock>());
        }
    }

    public static void Map(WebApplication app)
    {
        app.MapGet("/health", () => Results.Ok());
        var mode = app.Configuration["BILLER_MODE"] ?? "ElectroCo";
        switch (mode.ToUpperInvariant())
        {
            case "ELECTROCO":
                ElectroCoRoutes.Map(app);
                break;
            case "AQUACO":
                AquaCoRoutes.Map(app);
                break;
            case "TOPUPNET":
                app.Services.GetRequiredService<TopUpNetMock>().Map(app);
                break;
            default:
                throw new InvalidOperationException($"Unsupported mock biller mode: {mode}.");
        }
    }
}
