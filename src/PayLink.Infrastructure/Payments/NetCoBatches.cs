using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using PayLink.Application.Reconciliation;
using PayLink.Domain.SharedKernel;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Payments;

public sealed record NetCoSchedule(TimeOnly Cutoff)
{
    public static DateTimeOffset Instant(DateOnly date, TimeOnly time)
    {
        var local = date.ToDateTime(time);
        while (CairoBusinessDate.TimeZone.IsInvalidTime(local)) local = local.AddMinutes(1);
        return TimeZoneInfo.ConvertTimeToUtc(local, CairoBusinessDate.TimeZone);
    }

    public DateOnly BatchDay(DateTimeOffset authorization)
    {
        var day = CairoBusinessDate.FromUtc(authorization);
        return authorization < Instant(day, Cutoff) ? day : day.AddDays(1);
    }
}

public sealed record NetCoExport(string BatchId, DateTimeOffset Cutoff, DateTimeOffset Due, byte[] Csv);

public sealed class NetCoBatches(PayLinkDbContext db, NetCoSchedule schedule, TimeProvider clock) : INetCoBatchGuard
{
    public static string Id(DateOnly day) => "NC-" + day.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    public Task<NetCoExport?> GetAsync(DateOnly day, CancellationToken ct) =>
        db.Database.SqlQuery<NetCoExport>($"""
            SELECT batch_id AS "BatchId", cutoff AS "Cutoff", due AS "Due", csv AS "Csv"
            FROM netco_batches WHERE batch_id={Id(day)}
            """).SingleOrDefaultAsync(ct);

    public async Task ValidateAsync(ValidatedSettlementFile file, CancellationToken ct)
    {
        var manifest = file.Manifest;
        var batch = await GetAsync(manifest.BusinessDate, ct);
        if (batch is null || manifest.CoveredUntil != batch.Cutoff)
            throw new SettlementFileValidationException("Expected the sealed NetCo batch date and cutoff.");
        var refs = await db.Database.SqlQuery<string>($"""
            SELECT p."Reference" AS "Value" FROM netco_members m JOIN payments p ON p."Id"=m.payment_id
            WHERE m.batch_id={batch.BatchId}
            """).ToListAsync(ct);
        var members = refs.ToHashSet(StringComparer.Ordinal);
        if (file.Rows.Any(row => !members.Contains(row.PaymentReference)))
            throw new SettlementFileValidationException("Result outside the signed NetCo batch.");
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Serialize sealers, including a second worker recovering after a restart.
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(71420532)", ct);
        var last = CairoBusinessDate.FromUtc(now);
        if (now < NetCoSchedule.Instant(last, schedule.Cutoff)) last = last.AddDays(-1);
        var end = NetCoSchedule.Instant(last, schedule.Cutoff);
        var held = await db.Payments.FromSqlInterpolated($"""
            SELECT * FROM payments WHERE "BillerCode"='netco' AND "State"='FundsHeld'
                AND "CreatedAt" < {end} ORDER BY "Reference" FOR UPDATE
            """).ToListAsync(ct);

        if (held.Count > 0)
        {
            var existing = await db.Database.SqlQueryRaw<string>("""SELECT batch_id AS "Value" FROM netco_batches""").ToListAsync(ct);
            var sealedIds = existing.ToHashSet();
            DateOnly NextOpen(DateTimeOffset created)
            {
                var day = schedule.BatchDay(created);
                while (sealedIds.Contains(Id(day))) day = day.AddDays(1);
                return day;
            }
            foreach (var group in held.GroupBy(p => NextOpen(p.CreatedAt)).Where(g => g.Key <= last))
            {
                var batch = Id(group.Key);
                var cutoff = NetCoSchedule.Instant(group.Key, schedule.Cutoff);
                var due = NetCoSchedule.Instant(group.Key.AddDays(1), new TimeOnly(10, 0));
                var csv = new StringBuilder("batchId,paymentRef,serviceCode,accountRef,principal,currency\n");
                foreach (var row in group)
                    csv.Append(CultureInfo.InvariantCulture, $"{batch},{row.Reference},internet,{row.AccountReference},{row.Principal:F2},EGP\n");
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO netco_batches(batch_id,cutoff,due,csv) VALUES ({batch},{cutoff},{due},{Encoding.UTF8.GetBytes(csv.ToString())})
                    """, ct);
                foreach (var row in group)
                {
                    await db.Database.ExecuteSqlInterpolatedAsync(
                        $"INSERT INTO netco_members(payment_id,batch_id) VALUES ({row.Id},{batch})", ct);
                    await TransitionAsync(row, batch, now, false, ct);
                }
            }
            await db.SaveChangesAsync(ct);
        }

        var overdue = await db.Payments.FromSqlInterpolated($"""
            SELECT p.* FROM payments p JOIN netco_members m ON m.payment_id=p."Id"
            JOIN netco_batches b USING(batch_id) WHERE b.due <= {now} AND p."State"='SentToBiller'
            ORDER BY p."Reference" FOR UPDATE OF p
            """).ToListAsync(ct);
        foreach (var row in overdue)
            await TransitionAsync(row, $"DUE-{row.Reference}", now, true, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private async Task TransitionAsync(PaymentRow row, string evidence, DateTimeOffset now, bool overdue, CancellationToken ct)
    {
        var payment = await PostgresLedgerHelper.RehydratePaymentAsync(db, row, ct);
        var before = row.State;
        if (overdue)
        {
            payment.MarkUnknown("NetCo results overdue", evidence, now);
            row.FirstUncertainAtUtc = now;
        }
        else payment.MarkSentToBiller(evidence, now);
        row.Version = payment.Version;
        row.State = payment.StateKind.ToString();
        await PostgresLedgerHelper.AppendTransitionsAsync(db, row.Reference, payment.Transitions, ct);
        db.AuditLogs.Add(new AuditLogRow
        {
            Id = Guid.NewGuid(),
            ActorJob = "netco-batch",
            EntityType = "Payment",
            EntityRef = row.Reference,
            CorrelationId = evidence,
            Action = overdue ? "netco_overdue" : "netco_sealed",
            AtUtc = now,
            MaskedBefore = System.Text.Json.JsonSerializer.Serialize(new { state = before }),
            MaskedAfter = System.Text.Json.JsonSerializer.Serialize(new { state = row.State })
        });
    }
}
