using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Npgsql;
using PayLink.Api.Health;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddControllers();
builder.Services.AddOpenApi();
builder.Services.AddSingleton<NpgsqlDataSource>(_ =>
{
    var connection = new NpgsqlConnectionStringBuilder
    {
        Host = builder.Configuration["Database:Host"] ?? "postgres",
        Database = "paylink",
        Username = "paylink_api",
        Password = builder.Configuration["Database:Password"]
            ?? throw new InvalidOperationException("Database:Password is required."),
        Timeout = 3,
        CommandTimeout = 3
    };
    return NpgsqlDataSource.Create(connection.ConnectionString);
});
builder.Services.AddHealthChecks().AddCheck<PostgresReadiness>("postgres");

var app = builder.Build();
app.MapControllers();
app.MapOpenApi();
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready");
app.MapHealthChecks("/health");
app.Run();
