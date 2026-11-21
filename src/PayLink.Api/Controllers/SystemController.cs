using Microsoft.AspNetCore.Mvc;

namespace PayLink.Api.Controllers;

[ApiController]
[Route("api/system")]
public sealed class SystemController : ControllerBase
{
    [HttpGet("info")]
    public SystemInfoResponse GetInfo() =>
        new("PayLink API", "Phase 1 foundation", DateTimeOffset.UtcNow);
}

/// <summary>Identifies the running PayLink service independently of database readiness.</summary>
public sealed record SystemInfoResponse(string Service, string Phase, DateTimeOffset TimestampUtc);
