namespace PayLink.Application.Accounts;

public sealed record LedgerFinding(string Issue, string Reference, string? Bucket, decimal Actual, decimal Expected);

public sealed record LedgerIntegrityReport(DateOnly BusinessDate, IReadOnlyList<LedgerFinding> Findings)
{
    public bool IsClean => Findings.Count == 0;
    // Absolute EGP discrepancies cannot cancel each other. Missing links are non-monetary.
    public decimal Variance => Findings.Sum(f => Math.Abs(f.Actual - f.Expected));
}

public interface ILedgerIntegrityJob
{
    Task<LedgerIntegrityReport> RunAsync(DateOnly businessDate, CancellationToken cancellationToken);
}
