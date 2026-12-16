using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PayLink.Application.Reconciliation;
using PayLink.Domain.SharedKernel;
using PayLink.Infrastructure.Reconciliation;

namespace PayLink.Api.Controllers;

[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/admin")]
public sealed class AdminOperationsController(
    SettlementFileReconciliationService reconciliationService,
    PostgresReconciliationStore reconciliationStore,
    PostgresAdminOperationsStore adminStore,
    TimeProvider clock) : ControllerBase
{
    [HttpPost("reconciliation/{billerCode}")]
    [ProducesResponseType<SettlementRunSummary>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> RunReconciliation(
        string billerCode,
        [FromBody] RunSettlementReconciliationRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(billerCode) || string.IsNullOrWhiteSpace(request.FileId))
        {
            return Problem(
                statusCode: StatusCodes.Status422UnprocessableEntity,
                title: "Biller code and file id are required.",
                extensions: new Dictionary<string, object?> { ["code"] = "invalid_settlement_request" });
        }

        byte[] content;
        try
        {
            content = !string.IsNullOrEmpty(request.ContentBase64)
                ? Convert.FromBase64String(request.ContentBase64)
                : Encoding.UTF8.GetBytes(request.CsvContent ?? string.Empty);
        }
        catch (FormatException)
        {
            return Problem(
                statusCode: StatusCodes.Status422UnprocessableEntity,
                title: "ContentBase64 is not valid base64.",
                extensions: new Dictionary<string, object?> { ["code"] = "invalid_settlement_content" });
        }

        var manifest = new SettlementManifest(
            billerCode.Trim(),
            request.FileId.Trim(),
            request.SchemaVersion,
            request.BusinessDate,
            request.CoveredFrom,
            request.CoveredUntil,
            request.IsComplete,
            request.RowCount,
            request.PrincipalControlTotal,
            request.Sha256Digest);

        try
        {
            var summary = await reconciliationService.ReconcileAsync(
                content,
                manifest,
                request.SourceAuthenticated,
                cancellationToken);
            return Ok(summary);
        }
        catch (SettlementFileIdentityConflictException ex)
        {
            return Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: ex.Message,
                extensions: new Dictionary<string, object?> { ["code"] = "settlement_file_conflict" });
        }
        catch (SettlementFileValidationException ex)
        {
            return Problem(
                statusCode: StatusCodes.Status422UnprocessableEntity,
                title: ex.Message,
                extensions: new Dictionary<string, object?> { ["code"] = "settlement_validation_failed" });
        }
    }

    [HttpGet("reconciliation/runs/{runId}")]
    [ProducesResponseType<SettlementRunSummary>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetRun(string runId, CancellationToken cancellationToken)
    {
        var summary = await reconciliationStore.GetRunSummaryAsync(runId, cancellationToken);
        return summary is null
            ? Problem(statusCode: StatusCodes.Status404NotFound, title: "Reconciliation run was not found.")
            : Ok(summary);
    }

    [HttpGet("configs")]
    [ProducesResponseType<IReadOnlyList<PricingRuleConfigSummary>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListConfigs(CancellationToken cancellationToken) =>
        Ok(await adminStore.ListConfigsAsync(cancellationToken));

    [HttpPut("configs/{*ruleKey}")]
    [ProducesResponseType<PricingRuleConfigSummary>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> UpsertConfig(
        string ruleKey,
        [FromBody] UpsertPricingRuleConfigRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(ruleKey) || string.IsNullOrWhiteSpace(request.Scope))
        {
            return Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: "Scope and ruleKey are required.");
        }

        string normalizedJson;
        try
        {
            using var parsed = JsonDocument.Parse(request.ConfigJson.GetRawText());
            normalizedJson = parsed.RootElement.GetRawText();
        }
        catch (JsonException)
        {
            return Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: "ConfigJson must be valid JSON.");
        }

        AccountsKycController.TryGetActorId(User, out var actorId);
        var updated = await adminStore.UpsertConfigAsync(
            request.Scope,
            ruleKey,
            normalizedJson,
            request.Reason,
            actorId == Guid.Empty ? null : actorId,
            HttpContext.TraceIdentifier,
            request.EffectiveFrom,
            request.EffectiveUntil,
            cancellationToken);

        return Ok(updated);
    }

    [HttpGet("reports/daily")]
    [ProducesResponseType<DailyOperationsSummary>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetDailyReport(
        [FromQuery] DateOnly? businessDate,
        CancellationToken cancellationToken)
    {
        var date = businessDate ?? CairoBusinessDate.FromUtc(clock.GetUtcNow());
        return Ok(await adminStore.GetDailyReportAsync(date, cancellationToken));
    }

    [HttpGet("reports/ledger-integrity")]
    [ProducesResponseType<LedgerIntegritySummary>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetLedgerIntegrity(CancellationToken cancellationToken) =>
        Ok(await adminStore.GetLedgerIntegrityAsync(cancellationToken));
}

[ApiController]
[Authorize(Roles = "Support,Admin")]
[Route("api/support")]
public sealed class SupportOperationsController(
    DiscrepancyResolutionService discrepancyService,
    PostgresAdminOperationsStore adminStore,
    TimeProvider clock) : ControllerBase
{
    [HttpGet("discrepancies")]
    [ProducesResponseType<IReadOnlyList<DiscrepancyCase>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListDiscrepancies(
        [FromQuery] DiscrepancyResolutionDisposition? status,
        CancellationToken cancellationToken)
    {
        var items = await discrepancyService.ListAsync(status, cancellationToken);
        return Ok(items);
    }

    [HttpPost("discrepancies/{conflictKey}/resolution")]
    [ProducesResponseType<DiscrepancyCase>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ResolveDiscrepancy(
        string conflictKey,
        [FromBody] ResolveDiscrepancyRequest request,
        CancellationToken cancellationToken)
    {
        var actorId = AccountsKycController.TryGetActorId(User, out var uid)
            ? uid.ToString("D")
            : "support";

        try
        {
            var resolved = await discrepancyService.ResolveAsync(
                conflictKey,
                actorId,
                request.Disposition,
                request.Reason,
                cancellationToken);
            return Ok(resolved);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return Problem(statusCode: StatusCodes.Status404NotFound, title: ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return Problem(statusCode: StatusCodes.Status409Conflict, title: ex.Message);
        }
        catch (ArgumentException ex)
        {
            return Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: ex.Message);
        }
    }

    [HttpPost("accounts/{userId:guid}/block")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> BlockAccount(
        Guid userId,
        [FromBody] AccountBlockRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            return Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: "Block reason is required.");
        }

        AccountsKycController.TryGetActorId(User, out var actorId);
        var found = await adminStore.BlockUserAccountAsync(
            userId,
            request.Reason,
            request.EndAtUtc,
            actorId == Guid.Empty ? null : actorId,
            HttpContext.TraceIdentifier,
            cancellationToken);

        return found
            ? Ok(new { userId, status = "Blocked", blockedAtUtc = clock.GetUtcNow() })
            : Problem(statusCode: StatusCodes.Status404NotFound, title: "User was not found.");
    }

    [HttpPost("accounts/{userId:guid}/unblock")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UnblockAccount(
        Guid userId,
        [FromBody] AccountUnblockRequest request,
        CancellationToken cancellationToken)
    {
        AccountsKycController.TryGetActorId(User, out var actorId);
        var reason = string.IsNullOrWhiteSpace(request.Reason) ? "Support cleared restriction." : request.Reason.Trim();
        var cleared = await adminStore.UnblockUserAccountAsync(
            userId,
            reason,
            actorId == Guid.Empty ? null : actorId,
            HttpContext.TraceIdentifier,
            cancellationToken);

        return cleared > 0
            ? Ok(new { userId, clearedCount = cleared, clearedAtUtc = clock.GetUtcNow() })
            : Problem(statusCode: StatusCodes.Status404NotFound, title: "No active restrictions found for user.");
    }
}

public sealed record RunSettlementReconciliationRequest(
    string FileId,
    string SchemaVersion,
    DateOnly BusinessDate,
    DateTimeOffset CoveredFrom,
    DateTimeOffset CoveredUntil,
    bool IsComplete,
    int RowCount,
    decimal PrincipalControlTotal,
    string Sha256Digest,
    string? CsvContent = null,
    string? ContentBase64 = null,
    bool SourceAuthenticated = true);

public sealed record UpsertPricingRuleConfigRequest(
    string Scope,
    JsonElement ConfigJson,
    string Reason,
    DateTimeOffset? EffectiveFrom = null,
    DateTimeOffset? EffectiveUntil = null);

public sealed record ResolveDiscrepancyRequest(
    DiscrepancyResolutionDisposition Disposition,
    string Reason);

public sealed record AccountBlockRequest(
    string Reason,
    DateTimeOffset? EndAtUtc = null);

public sealed record AccountUnblockRequest(string? Reason = null);
