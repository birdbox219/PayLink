using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Api.Controllers;

[ApiController]
[Authorize(Roles = "Customer,Agent")]
[Route("api/accounts/me/notification-preferences")]
public sealed class PreferencesController(PayLinkDbContext db) : ControllerBase
{
    public sealed record Preferences([property: System.Text.Json.Serialization.JsonRequired] bool EmailOptIn);

    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        if (!AccountsKycController.TryGetActorId(User, out var actor)) return Forbid();
        var enabled = await db.Database.SqlQuery<bool?>($"""SELECT email_opt_in AS "Value" FROM users WHERE "Id"={actor}""")
            .SingleOrDefaultAsync(ct);
        return enabled is null ? NotFound() : Ok(new { emailOptIn = enabled, mandatorySms = true });
    }

    [HttpPut]
    public async Task<IActionResult> Update(Preferences preferences, CancellationToken ct)
    {
        if (!AccountsKycController.TryGetActorId(User, out var actor)) return Forbid();
        var rows = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE users SET email_opt_in={preferences.EmailOptIn} WHERE "Id"={actor}""", ct);
        return rows == 0 ? NotFound() : Ok(new { preferences.EmailOptIn, mandatorySms = true });
    }
}
