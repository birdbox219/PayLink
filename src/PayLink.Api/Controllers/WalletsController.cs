using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PayLink.Application.Accounts;

namespace PayLink.Api.Controllers;

[ApiController]
[Authorize(Roles = "Customer,Agent")]
[Route("api/wallets")]
public sealed class WalletsController(IResourceReadService resourceRead) : ControllerBase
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
    [ProducesResponseType<IReadOnlyList<LedgerEntryResponse>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetMyLedger(CancellationToken cancellationToken)
    {
        if (!AccountsKycController.TryGetActorId(User, out var userId))
        {
            return Forbid();
        }

        var result = await resourceRead.GetMyLedgerAsync(userId, cancellationToken);
        return MapLedgerResult(result);
    }

    [HttpGet("{walletId:guid}/ledger")]
    [ProducesResponseType<IReadOnlyList<LedgerEntryResponse>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetWalletLedger(Guid walletId, CancellationToken cancellationToken)
    {
        if (!AccountsKycController.TryGetActorId(User, out var userId))
        {
            return Forbid();
        }

        var result = await resourceRead.GetWalletLedgerByIdAsync(userId, walletId, cancellationToken);
        return MapLedgerResult(result);
    }

    private IActionResult MapLedgerResult(ResourceReadResult<IReadOnlyList<LedgerEntryView>> result) =>
        result.Status switch
        {
            ResourceReadStatus.Succeeded => Ok(result.Value!.Select(LedgerEntryResponse.From).ToArray()),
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

public sealed record LedgerEntryResponse(
    Guid JournalId,
    int LineNo,
    string EventReference,
    string JournalKind,
    string AccountBucket,
    string SignedAmount,
    string Currency,
    Guid? PaymentId,
    DateTimeOffset PostedAt)
{
    internal static LedgerEntryResponse From(LedgerEntryView entry) =>
        new(
            entry.JournalId,
            entry.LineNo,
            entry.EventReference,
            entry.JournalKind,
            entry.AccountBucket,
            entry.SignedAmount.ToString("F2", CultureInfo.InvariantCulture),
            entry.Currency,
            entry.PaymentId,
            entry.PostedAt);
}
