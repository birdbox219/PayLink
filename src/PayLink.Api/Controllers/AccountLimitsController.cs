using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Api.Controllers;

[ApiController]
[Authorize(Roles = "Customer,Agent")]
[Route("api/accounts/me/limits")]
public sealed class AccountLimitsController(PayLinkDbContext db) : ControllerBase
{
    [HttpGet]
    [ResponseCache(NoStore = true)]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        if (!AccountsKycController.TryGetActorId(User, out var actor)) return Forbid();
        var limit = await db.Database.SqlQuery<Limit>($"""
            SELECT "KycLevel" AS "Tier", settings->>CASE WHEN "KycLevel"='Verified'
                THEN 'verifiedDaily' ELSE 'basicDaily' END AS "Daily"
            FROM users CROSS JOIN pricing_rules WHERE "Id"={actor} AND rule_key='limits'
            ORDER BY version DESC LIMIT 1
            """).SingleOrDefaultAsync(ct);
        return limit is null ? NotFound() : Ok(limit);
    }

    public sealed record Limit(string Tier, string Daily);
}
