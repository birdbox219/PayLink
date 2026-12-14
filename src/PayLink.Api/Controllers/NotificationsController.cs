using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PayLink.Application.Notifications;
using PayLink.Domain.Notifications;

namespace PayLink.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/accounts/me/devices")]
public sealed class NotificationsController(IDeliveryDestinationService destinations) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<DeliveryDestinationResponse>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> ListDevices(CancellationToken cancellationToken)
    {
        if (TryGetUserId(out var userId) is false)
        {
            return Unauthorized();
        }

        var items = await destinations.ListForUserAsync(userId, cancellationToken);
        return Ok(items.Select(DeliveryDestinationResponse.From).ToArray());
    }

    [HttpPost]
    [ProducesResponseType<DeliveryDestinationResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> RegisterDevice(
        RegisterDeviceRequest request,
        CancellationToken cancellationToken)
    {
        if (TryGetUserId(out var userId) is false)
        {
            return Unauthorized();
        }

        if (!Enum.TryParse<NotificationChannel>(request.Channel, ignoreCase: true, out var channel)
            || !Enum.IsDefined(channel)
            || string.IsNullOrWhiteSpace(request.AddressOrToken)
            || request.AddressOrToken.Trim().Length > 256)
        {
            return Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid delivery destination.");
        }

        var saved = await destinations.RegisterAsync(userId, channel, request.AddressOrToken, cancellationToken);
        var response = DeliveryDestinationResponse.From(saved);
        return Created($"/api/accounts/me/devices/{response.Id}", response);
    }

    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RemoveDevice(Guid id, CancellationToken cancellationToken)
    {
        if (TryGetUserId(out var userId) is false)
        {
            return Unauthorized();
        }

        var removed = await destinations.RemoveAsync(userId, id, cancellationToken);
        return removed ? NoContent() : NotFound();
    }

    private bool TryGetUserId(out Guid userId)
    {
        var raw = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        return Guid.TryParse(raw, out userId);
    }
}

/// <summary>Registers a mock SMS or Push delivery destination for the signed-in user.</summary>
public sealed record RegisterDeviceRequest(string Channel, string AddressOrToken);

/// <summary>Represents an enabled delivery destination belonging to a user.</summary>
public sealed record DeliveryDestinationResponse(
    Guid Id,
    string Channel,
    string AddressOrToken,
    bool Enabled,
    DateTimeOffset CreatedAtUtc)
{
    internal static DeliveryDestinationResponse From(DeliveryDestinationDto dto) =>
        new(dto.Id, dto.Channel.ToString(), dto.AddressOrToken, dto.Enabled, dto.CreatedAtUtc);
}
