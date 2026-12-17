using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PayLink.Application.Accounts;

namespace PayLink.Api.Controllers;

[ApiController]
[Authorize(Roles = "Customer,Agent")]
[Route("api/wallets")]
public sealed class WalletsController(
    IResourceReadService resourceRead,
    IWalletTopUpService topUpService) : ControllerBase
{
    [HttpGet("me")]
    [ProducesResponseType<WalletResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetMyWallet(CancellationToken cancellationToken)
    {
        if (!AccountsKycController.TryGetActorId(User, out var userId))
        {
            return Forbid();
        }

        var result = await resourceRead.GetMyWalletAsync(userId, cancellationToken);
        return result.Status switch
        {
            ResourceReadStatus.Succeeded => Ok(WalletResponse.From(result.Value!)),
            ResourceReadStatus.Forbidden => Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: result.ErrorMessage ?? "Forbidden.",
                extensions: new Dictionary<string, object?> { ["code"] = result.ErrorCode ?? "forbidden_resource" }),
            _ => Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: result.ErrorMessage ?? "Wallet was not found.",
                extensions: new Dictionary<string, object?> { ["code"] = result.ErrorCode ?? "wallet_not_found" })
        };
    }

    [HttpGet("me/ledger")]
    [ProducesResponseType<WalletLedgerPageResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetMyLedger(
        [FromQuery] string? cursor = null,
        [FromQuery] int? limit = null,
        CancellationToken cancellationToken = default)
    {
        if (!AccountsKycController.TryGetActorId(User, out var userId))
        {
            return Forbid();
        }

        var result = await resourceRead.GetMyLedgerPageAsync(userId, cursor, limit, cancellationToken);
        return MapLedgerPageResult(result);
    }

    [HttpGet("{walletId:guid}/ledger")]
    [ProducesResponseType<WalletLedgerPageResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetWalletLedger(
        Guid walletId,
        [FromQuery] string? cursor = null,
        [FromQuery] int? limit = null,
        CancellationToken cancellationToken = default)
    {
        if (!AccountsKycController.TryGetActorId(User, out var userId))
        {
            return Forbid();
        }

        var result = await resourceRead.GetWalletLedgerPageByIdAsync(userId, walletId, cursor, limit, cancellationToken);
        return MapLedgerPageResult(result);
    }

    [HttpPost("topup/card")]
    [ProducesResponseType<TopUpCreatedResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> TopUpByCard(
        CardTopUpRequest request,
        CancellationToken cancellationToken)
    {
        if (!AccountsKycController.TryGetActorId(User, out var userId))
        {
            return Forbid();
        }

        var idempotencyKey = Request.Headers["Idempotency-Key"].ToString();
        var result = await topUpService.TopUpByCardAsync(
            new CardTopUpCommand(
                ActorUserId: userId,
                IdempotencyKey: idempotencyKey,
                Amount: request.Amount,
                Currency: request.Currency,
                CardToken: request.CardToken,
                CorrelationId: HttpContext.TraceIdentifier),
            cancellationToken);

        return MapTopUpOperationResult(result);
    }

    [HttpPost("topup/agent-cash")]
    [Authorize(Roles = "Agent")]
    [ProducesResponseType<AgentCashInCreatedResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> AgentCashIn(
        AgentCashInRequest request,
        CancellationToken cancellationToken)
    {
        if (!AccountsKycController.TryGetActorId(User, out var agentId))
        {
            return Forbid();
        }

        var idempotencyKey = Request.Headers["Idempotency-Key"].ToString();
        var result = await topUpService.AgentCashInAsync(
            new AgentCashInCommand(
                AgentUserId: agentId,
                IdempotencyKey: idempotencyKey,
                CustomerPhone: request.CustomerPhone,
                Amount: request.Amount,
                Currency: request.Currency,
                CorrelationId: HttpContext.TraceIdentifier),
            cancellationToken);

        return MapTopUpOperationResult(result);
    }

    [HttpGet("me/topups/{reference}")]
    [ProducesResponseType<TopUpLookupResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetMyTopUp(string reference, CancellationToken cancellationToken)
    {
        if (!AccountsKycController.TryGetActorId(User, out var userId))
        {
            return Forbid();
        }

        var result = await topUpService.GetMyTopUpAsync(userId, reference, cancellationToken);
        return result.Status switch
        {
            ResourceReadStatus.Succeeded => Ok(TopUpLookupResponse.From(result.Value!)),
            ResourceReadStatus.Forbidden => Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: result.ErrorMessage ?? "Forbidden.",
                extensions: new Dictionary<string, object?> { ["code"] = result.ErrorCode ?? "forbidden_resource" }),
            _ => Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: result.ErrorMessage ?? "Top-up was not found.",
                extensions: new Dictionary<string, object?> { ["code"] = result.ErrorCode ?? "topup_not_found" })
        };
    }

    private IActionResult MapTopUpOperationResult(TopUpOperationResult result)
    {
        if (result.ResponseBodyJson is not null)
        {
            if (result.StatusCode == StatusCodes.Status201Created && !string.IsNullOrWhiteSpace(result.Location))
            {
                Response.Headers.Location = result.Location;
            }

            var contentType = result.StatusCode >= 400 ? "application/problem+json" : "application/json";
            return new ContentResult
            {
                StatusCode = result.StatusCode,
                ContentType = contentType,
                Content = result.ResponseBodyJson
            };
        }

        var extensions = new Dictionary<string, object?>
        {
            ["code"] = result.ErrorCode ?? "topup_error"
        };
        if (result.FieldErrors is not null)
        {
            extensions["errors"] = result.FieldErrors;
        }

        return Problem(
            statusCode: result.StatusCode,
            title: result.ErrorMessage ?? "Wallet top-up could not be completed.",
            extensions: extensions);
    }

    private IActionResult MapLedgerPageResult(ResourceReadResult<WalletLedgerPage> result) =>
        result.Status switch
        {
            ResourceReadStatus.Succeeded => Ok(WalletLedgerPageResponse.From(result.Value!)),
            ResourceReadStatus.ValidationFailed => Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: result.ErrorMessage ?? "Invalid ledger query.",
                extensions: new Dictionary<string, object?> { ["code"] = result.ErrorCode ?? "validation_failed" }),
            ResourceReadStatus.Forbidden => Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: result.ErrorMessage ?? "Forbidden.",
                extensions: new Dictionary<string, object?> { ["code"] = result.ErrorCode ?? "forbidden_resource" }),
            _ => Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: result.ErrorMessage ?? "Wallet was not found.",
                extensions: new Dictionary<string, object?> { ["code"] = result.ErrorCode ?? "wallet_not_found" })
        };
}

/// <summary>Wallet balance snapshot derived solely from committed ledger postings.</summary>
public sealed record WalletResponse(
    Guid WalletId,
    Guid OwnerId,
    string Currency,
    string AvailableBalance,
    string HeldBalance,
    DateTimeOffset CreatedAt)
{
    internal static WalletResponse From(WalletSummary wallet) =>
        new(
            wallet.WalletId,
            wallet.OwnerId,
            wallet.Currency,
            wallet.AvailableBalance.ToString("F2", CultureInfo.InvariantCulture),
            wallet.HeldBalance.ToString("F2", CultureInfo.InvariantCulture),
            wallet.CreatedAt);
}

/// <summary>Cursor-paged wallet ledger postings ordered by (timestamp, id) with derived Available and Held totals.</summary>
public sealed record WalletLedgerPageResponse(
    Guid WalletId,
    string Currency,
    string AvailableBalance,
    string HeldBalance,
    IReadOnlyList<LedgerPostingResponse> Items,
    string? NextCursor,
    bool HasMore,
    int Limit)
{
    internal static WalletLedgerPageResponse From(WalletLedgerPage page) =>
        new(
            page.Wallet.WalletId,
            page.Wallet.Currency,
            page.Wallet.AvailableBalance.ToString("F2", CultureInfo.InvariantCulture),
            page.Wallet.HeldBalance.ToString("F2", CultureInfo.InvariantCulture),
            page.Items.Select(LedgerPostingResponse.From).ToArray(),
            page.NextCursor,
            page.HasMore,
            page.Limit);
}

/// <summary>Single immutable ledger posting entry explaining wallet balance changes.</summary>
public sealed record LedgerPostingResponse(
    string Id,
    DateTimeOffset Timestamp,
    string Type,
    string Bucket,
    string SignedAmount,
    string Currency,
    string Reference,
    Guid JournalId,
    int LineNo,
    Guid? PaymentId)
{
    internal static LedgerPostingResponse From(LedgerEntryView entry) =>
        new(
            entry.Id,
            entry.PostedAt,
            entry.JournalKind,
            entry.AccountBucket,
            entry.SignedAmount.ToString("F2", CultureInfo.InvariantCulture),
            entry.Currency,
            entry.EventReference,
            entry.JournalId,
            entry.LineNo,
            entry.PaymentId);
}

/// <summary>Simulated card top-up payload requiring a positive 2-decimal EGP string and card token.</summary>
public sealed record CardTopUpRequest(string Amount, string? Currency, string CardToken);

/// <summary>Agent cash-in payload transferring pre-funded float to a customer's wallet.</summary>
public sealed record AgentCashInRequest(string CustomerPhone, string Amount, string? Currency = "EGP");

/// <summary>Confirmed simulated card top-up response.</summary>
public sealed record TopUpCreatedResponse(
    string Reference,
    Guid WalletId,
    string Method,
    string Amount,
    string Currency,
    string Status,
    string GatewayReference,
    Guid JournalId,
    string AvailableBalance,
    DateTimeOffset CreatedAt);

/// <summary>Confirmed agent cash-in transfer response.</summary>
public sealed record AgentCashInCreatedResponse(
    string Reference,
    string Method,
    Guid SourceFloatWalletId,
    Guid TargetWalletId,
    string Amount,
    string Commission,
    string Currency,
    string Status,
    Guid JournalId,
    DateTimeOffset CreatedAt);

/// <summary>Owner-scoped lookup response for a wallet top-up.</summary>
public sealed record TopUpLookupResponse(
    string Reference,
    Guid WalletId,
    Guid? SourceFloatWalletId,
    string Method,
    string Amount,
    string Currency,
    string Status,
    string? GatewayReference,
    Guid? JournalId,
    DateTimeOffset CreatedAt)
{
    internal static TopUpLookupResponse From(TopUpRecordView view) =>
        new(
            view.Reference,
            view.TargetWalletId,
            view.SourceFloatId,
            view.Method,
            view.Amount.ToString("F2", CultureInfo.InvariantCulture),
            view.Currency,
            view.Status,
            view.GatewayReference,
            view.JournalId,
            view.CreatedAt);
}
