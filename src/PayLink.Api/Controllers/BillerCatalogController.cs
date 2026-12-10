using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PayLink.Application.BillerCatalog;
using PayLink.Domain.BillerCatalog;

namespace PayLink.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/billers")]
public sealed class BillerCatalogController(IBillerCatalog catalog) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<CatalogBiller>>> List(CancellationToken cancellationToken) =>
        Ok(await catalog.ListBillersAsync(false, cancellationToken));

    [HttpGet("{biller}/services")]
    public async Task<ActionResult<IReadOnlyList<CatalogServiceResponse>>> ListServices(string biller, CancellationToken cancellationToken)
    {
        var services = await catalog.ListServicesAsync(biller, false, cancellationToken);
        return services is null ? NotFound() : Ok(services.Select(CatalogServiceResponse.From));
    }
}

[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/admin/billers")]
public sealed class BillerCatalogAdminController(IBillerCatalog catalog) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<CatalogBiller>>> List(CancellationToken cancellationToken) =>
        Ok(await catalog.ListBillersAsync(true, cancellationToken));

    [HttpGet("{biller}")]
    public async Task<ActionResult<CatalogBiller>> Get(string biller, CancellationToken cancellationToken)
    {
        var billers = await catalog.ListBillersAsync(true, cancellationToken);
        var item = billers.SingleOrDefault(item => item.Code == biller);
        if (item is null)
        {
            return NotFound();
        }

        WriteVersion(item.Version);
        return Ok(item);
    }

    [HttpGet("{biller}/services")]
    public async Task<ActionResult<IReadOnlyList<CatalogServiceResponse>>> ListServices(string biller, CancellationToken cancellationToken)
    {
        var services = await catalog.ListServicesAsync(biller, true, cancellationToken);
        return services is null ? NotFound() : Ok(services.Select(CatalogServiceResponse.From));
    }

    [HttpGet("{biller}/services/{service}")]
    public async Task<ActionResult<CatalogServiceResponse>> GetService(string biller, string service, CancellationToken cancellationToken)
    {
        var services = await catalog.ListServicesAsync(biller, true, cancellationToken);
        var item = services?.SingleOrDefault(item => item.Code == service);
        if (item is null)
        {
            return NotFound();
        }

        WriteVersion(item.Version);
        return Ok(CatalogServiceResponse.From(item));
    }

    [HttpPost]
    public Task<IActionResult> Create(SaveBillerRequest request, CancellationToken cancellationToken) =>
        SaveBiller(request.Code, request, null, cancellationToken);

    [HttpPut("{biller}")]
    public Task<IActionResult> Update(string biller, SaveBillerRequest request, CancellationToken cancellationToken) =>
        TryGetVersion(out var version)
            ? SaveBiller(biller, request, version, cancellationToken)
            : Task.FromResult<IActionResult>(Problem(statusCode: 428, title: "A strong If-Match version is required."));

    [HttpPost("{biller}/services")]
    public Task<IActionResult> CreateService(string biller, SaveServiceRequest request, CancellationToken cancellationToken) =>
        SaveService(biller, request.Code, request, null, cancellationToken);

    [HttpPut("{biller}/services/{service}")]
    public Task<IActionResult> UpdateService(string biller, string service, SaveServiceRequest request,
        CancellationToken cancellationToken) =>
        TryGetVersion(out var version)
            ? SaveService(biller, service, request, version, cancellationToken)
            : Task.FromResult<IActionResult>(Problem(statusCode: 428, title: "A strong If-Match version is required."));

    private async Task<IActionResult> SaveBiller(string code, SaveBillerRequest request, long? version,
        CancellationToken cancellationToken)
    {
        if (!IsCode(code) || code != request.Code || string.IsNullOrWhiteSpace(request.Name)
            || request.Name.Length > 120 || string.IsNullOrWhiteSpace(request.Adapter))
        {
            return Problem(statusCode: 400, title: "Invalid biller definition.");
        }

        if (Actor() is not { } actor)
        {
            return Forbid();
        }

        var item = new CatalogBiller(code, request.Name, request.Adapter, request.Active, (version ?? 0) + 1);
        var result = await catalog.SaveBillerAsync(item, version, actor, cancellationToken);
        if (result != CatalogWriteResult.Saved)
        {
            return WriteError(result);
        }

        WriteVersion(item.Version);
        return version is null ? CreatedAtAction(nameof(Get), new { biller = code }, item) : Ok(item);
    }

    private async Task<IActionResult> SaveService(string biller, string service, SaveServiceRequest request,
        long? version, CancellationToken cancellationToken)
    {
        if (!IsCode(biller) || !IsCode(service) || service != request.Code || request.Definition is null)
        {
            return Problem(statusCode: 400, title: "Invalid service definition.");
        }

        if (request.Definition.ToDomain() is not { } definition)
        {
            return Problem(statusCode: 400, title: "Amount bounds must be decimal strings in EGP.");
        }

        if (definition.Validate() is { } error)
        {
            return Problem(statusCode: 400, title: "Invalid service definition.", extensions:
                new Dictionary<string, object?> { ["code"] = error });
        }

        if (Actor() is not { } actor)
        {
            return Forbid();
        }

        var item = new CatalogService(biller, service, definition, (version ?? 0) + 1);
        var result = await catalog.SaveServiceAsync(item, version, actor, cancellationToken);
        if (result != CatalogWriteResult.Saved)
        {
            return WriteError(result);
        }

        WriteVersion(item.Version);
        var response = CatalogServiceResponse.From(item);
        return version is null ? CreatedAtAction(nameof(GetService), new { biller, service }, response) : Ok(response);
    }

    private ObjectResult WriteError(CatalogWriteResult result) =>
        result switch
        {
            CatalogWriteResult.Missing => Problem(statusCode: 404, title: "Catalog resource not found."),
            CatalogWriteResult.Duplicate => Problem(statusCode: 409, title: "Catalog code already exists."),
            CatalogWriteResult.Stale => Problem(statusCode: 412, title: "Catalog version is stale."),
            _ => Problem(statusCode: 400, title: "Adapter is not registered or cannot be changed.")
        };

    private string? Actor() => User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
        ?? User.FindFirst("sub")?.Value;

    private bool TryGetVersion(out long version)
    {
        var value = Request.Headers.IfMatch.ToString();
        version = 0;
        return value.Length >= 3 && value[0] == '"' && value[^1] == '"'
            && long.TryParse(value.AsSpan(1, value.Length - 2), NumberStyles.None, CultureInfo.InvariantCulture, out version)
            && version > 0 && version < long.MaxValue;
    }

    private void WriteVersion(long version) => Response.Headers.ETag = $"\"{version.ToString(CultureInfo.InvariantCulture)}\"";

    private static bool IsCode(string code) =>
        code is { Length: > 0 and <= 64 } && code.All(character =>
            character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');
}

/// <summary>Defines a biller and its registered integration.</summary>
public sealed record SaveBillerRequest(string Code, string Name, string Adapter, bool Active);

/// <summary>Defines the inputs, active flag and price boundaries for a service.</summary>
public sealed record SaveServiceRequest(string Code, ServiceDefinitionDto Definition);

/// <summary>A service definition with exact decimal-string EGP bounds.</summary>
public sealed record ServiceDefinitionDto(string Name, bool Active, string InquiryMode, string Minimum, string Maximum,
    IReadOnlyList<ServiceInputField> Fields)
{
    internal ServiceDefinition? ToDomain() =>
        decimal.TryParse(Minimum, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var minimum)
        && decimal.TryParse(Maximum, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var maximum)
            ? new(Name, Active, InquiryMode, minimum, maximum, Fields)
            : null;
}

/// <summary>A catalog service and its current edit version.</summary>
public sealed record CatalogServiceResponse(string BillerCode, string Code, ServiceDefinitionDto Definition, long Version)
{
    internal static CatalogServiceResponse From(CatalogService service)
    {
        var definition = service.Definition;
        return new(service.BillerCode, service.Code,
            new(definition.Name, definition.Active, definition.InquiryMode,
                definition.Minimum.ToString("F2", CultureInfo.InvariantCulture),
                definition.Maximum.ToString("F2", CultureInfo.InvariantCulture), definition.Fields), service.Version);
    }
}
