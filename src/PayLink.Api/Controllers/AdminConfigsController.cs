using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PayLink.Application.Payments;

namespace PayLink.Api.Controllers;

[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/admin/configs")]
public sealed class AdminConfigsController(IRuleConfigurationStore rules) : ControllerBase
{
    public sealed record UpdateRule(JsonElement Value, [Required, MaxLength(500)] string Reason);

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] bool history, CancellationToken ct) =>
        Ok(await rules.ListAsync(history, ct));

    [HttpPut("{ruleKey}")]
    public async Task<IActionResult> Update(string ruleKey, UpdateRule body, CancellationToken ct)
    {
        if (!AccountsKycController.TryGetActorId(User, out var actor)) return Unauthorized();
        var tag = Request.Headers.IfMatch.ToString();
        if (tag.Length == 0) return StatusCode(428);
        if (tag.Length < 3 || tag[0] != '"' || tag[^1] != '"' ||
            !int.TryParse(tag.AsSpan(1, tag.Length - 2), NumberStyles.None, CultureInfo.InvariantCulture, out var version)
            || version < 1) return BadRequest("Expected a quoted configuration version.");
        try
        {
            var updated = await rules.UpdateAsync(ruleKey, version, body.Value, body.Reason.Trim(), actor,
                HttpContext.TraceIdentifier, ct);
            Response.Headers.ETag = $"\"{updated.Version}\"";
            return Ok(updated);
        }
        catch (UnknownRuleException) { return NotFound(); }
        catch (StaleRuleException) { return StatusCode(412); }
        catch (JsonException) { return BadRequest("Invalid configuration structure."); }
        catch (ArgumentException ex) { return UnprocessableEntity(ex.Message); }
    }
}
