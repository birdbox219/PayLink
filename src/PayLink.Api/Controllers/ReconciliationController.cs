using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PayLink.Api.Auth;
using PayLink.Application.Events;
using PayLink.Application.Reconciliation;
using PayLink.Infrastructure.Reconciliation;

namespace PayLink.Api.Controllers;

[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/admin/reconciliation")]
public sealed class ReconciliationController(
    SettlementFileReconciliationService reconciliationService,
    SettlementFileValidator validator,
    INetCoBatchGuard batches,
    PostgresReconciliationStores reconciliationStores,
    IOutboxWriter outboxWriter,
    IConfiguration configuration,
    TimeProvider clock) : ControllerBase
{
    [HttpPost("{billerCode}")]
    [ProducesResponseType<SettlementRunSummary>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RunSettlement(
        string billerCode,
        RunSettlementRequest request,
        [FromQuery] string? mode = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.FileId)
            || string.IsNullOrWhiteSpace(request.Sha256Digest)
            || string.IsNullOrWhiteSpace(request.CsvContent))
        {
            return Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "FileId, Sha256Digest, and CsvContent are required.",
                extensions: new Dictionary<string, object?> { ["code"] = "validation_failed" });
        }

        var manifest = new SettlementManifest(
            BillerCode: billerCode.Trim().ToLowerInvariant(),
            FileId: request.FileId.Trim(),
            SchemaVersion: string.IsNullOrWhiteSpace(request.SchemaVersion) ? "1" : request.SchemaVersion.Trim(),
            BusinessDate: request.BusinessDate,
            CoveredFrom: request.CoveredFrom,
            CoveredUntil: request.CoveredUntil,
            IsComplete: request.IsComplete,
            RowCount: request.RowCount,
            PrincipalControlTotal: request.PrincipalControlTotal,
            Sha256Digest: request.Sha256Digest.Trim());

        var signatures = Request.Headers[SettlementSourceSignature.HeaderName];
        if (signatures.Count != 1 || !SettlementSourceSignature.IsAuthentic(manifest, signatures[0], configuration))
        {
            return Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                title: "Invalid settlement source authentication.",
                extensions: new Dictionary<string, object?> { ["code"] = "invalid_settlement_source" });
        }

        try
        {
            var bytes = Encoding.UTF8.GetBytes(request.CsvContent);
            // The caller's authenticated Admin identity is the trust boundary for this local upload.
            // Never let the request body assert that its own settlement source is trusted.
            const bool sourceAuthenticated = true;
            if (string.Equals(mode, "broker", StringComparison.OrdinalIgnoreCase))
            {
                var validated = validator.Validate(bytes, manifest, sourceAuthenticated);
                if (manifest.BillerCode == "netco") await batches.ValidateAsync(validated, cancellationToken);
                var eventId = Guid.NewGuid();
                var payload = new SettlementFileOutboxPayload(
                    manifest.BillerCode,
                    manifest.FileId,
                    manifest.SchemaVersion,
                    manifest.BusinessDate,
                    manifest.CoveredFrom,
                    manifest.CoveredUntil,
                    manifest.IsComplete,
                    manifest.RowCount,
                    manifest.PrincipalControlTotal,
                    manifest.Sha256Digest,
                    Convert.ToBase64String(bytes),
                    sourceAuthenticated);
                var envelope = OutboxEventFactory.CreateSettlementFileReady(
                    eventId,
                    HttpContext.TraceIdentifier,
                    payload,
                    clock.GetUtcNow());
                await outboxWriter.EnqueueAsync(envelope, cancellationToken);
                return Accepted(new
                {
                    status = "QueuedForBroker",
                    eventId,
                    billerCode = manifest.BillerCode,
                    fileId = manifest.FileId
                });
            }

            var summary = await reconciliationService.ReconcileAsync(
                bytes,
                manifest,
                sourceAuthenticated: true,
                cancellationToken: cancellationToken);

            return Ok(summary);
        }
        catch (SettlementFileIdentityConflictException ex)
        {
            return Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: ex.Message,
                extensions: new Dictionary<string, object?> { ["code"] = "file_identity_conflict" });
        }
        catch (SettlementFileValidationException ex)
        {
            return Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: ex.Message,
                extensions: new Dictionary<string, object?> { ["code"] = "invalid_settlement_file" });
        }
    }

    [HttpGet("runs/{runId}")]
    [ProducesResponseType<SettlementRunSummary>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetRun(string runId, CancellationToken cancellationToken)
    {
        var summary = await reconciliationStores.FindRunByIdAsync(runId, cancellationToken);
        return summary is null
            ? Problem(statusCode: StatusCodes.Status404NotFound, title: "Settlement run was not found.")
            : Ok(summary);
    }
}

[ApiController]
[Authorize(Roles = "Support,Admin")]
[Route("api/support/discrepancies")]
public sealed class SupportDiscrepanciesController(DiscrepancyResolutionService discrepancyService) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<DiscrepancyCase>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyList<DiscrepancyCase>>> List(
        [FromQuery] DiscrepancyResolutionDisposition? status = null,
        CancellationToken cancellationToken = default)
    {
        var items = await discrepancyService.ListAsync(status, cancellationToken);
        return Ok(items);
    }

    [HttpPost("{conflictKey}/resolution")]
    [ProducesResponseType<DiscrepancyCase>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Resolve(
        string conflictKey,
        ResolveDiscrepancyRequest request,
        CancellationToken cancellationToken)
    {
        if (!AccountsKycController.TryGetActorId(User, out var actorId))
        {
            return Forbid();
        }

        try
        {
            var updated = await discrepancyService.ResolveAsync(
                Uri.UnescapeDataString(conflictKey),
                actorId.ToString("D"),
                request.Disposition,
                request.Reason,
                cancellationToken);

            return Ok(updated);
        }
        catch (ArgumentException ex)
        {
            return Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: ex.Message,
                extensions: new Dictionary<string, object?> { ["code"] = "validation_failed" });
        }
        catch (InvalidOperationException ex)
        {
            var status = ex.Message.Contains("already resolved", StringComparison.OrdinalIgnoreCase)
                ? StatusCodes.Status409Conflict
                : StatusCodes.Status404NotFound;
            return Problem(
                statusCode: status,
                title: ex.Message,
                extensions: new Dictionary<string, object?> { ["code"] = status == 409 ? "discrepancy_already_resolved" : "discrepancy_not_found" });
        }
    }
}

public sealed record RunSettlementRequest(
    string FileId,
    string SchemaVersion,
    DateOnly BusinessDate,
    DateTimeOffset CoveredFrom,
    DateTimeOffset CoveredUntil,
    bool IsComplete,
    int RowCount,
    decimal PrincipalControlTotal,
    string Sha256Digest,
    string CsvContent);

public sealed record ResolveDiscrepancyRequest(
    DiscrepancyResolutionDisposition Disposition,
    string Reason);
