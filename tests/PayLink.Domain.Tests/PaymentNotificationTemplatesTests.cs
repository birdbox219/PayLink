using PayLink.Application.Notifications;
using PayLink.Domain.Notifications;
using Xunit;

namespace PayLink.Domain.Tests;

public sealed class PaymentNotificationTemplatesTests
{
    private readonly PaymentNotificationTemplates templates = new();

    [Fact]
    public void CompletedReceiptIncludesAllFinancialAndLifecycleFields()
    {
        var timestamp = new DateTimeOffset(2026, 12, 13, 10, 15, 30, TimeSpan.Zero);
        var notification = new PaymentOutcomeNotification(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "PL-101",
            NotificationOutcomeKind.Completed,
            "ElectroCo Electricity",
            350.00m,
            2.50m,
            352.50m,
            "EGP",
            "Completed",
            timestamp,
            Guid.NewGuid(),
            SmsDestination: "+201001234567");

        var rendered = templates.Render(notification);

        Assert.Equal(PaymentNotificationTemplates.CompletedTemplateCode, rendered.TemplateCode);
        Assert.Contains("PL-101", rendered.Title);
        Assert.Contains("PL-101", rendered.Body);
        Assert.Contains("ElectroCo Electricity", rendered.Body);
        Assert.Contains("350.00", rendered.Body);
        Assert.Contains("2.50", rendered.Body);
        Assert.Contains("352.50", rendered.Body);
        Assert.Contains("EGP", rendered.Body);
        Assert.Contains("Completed", rendered.Body);
        Assert.Contains("2026-12-13 10:15:30 UTC", rendered.Body);
    }

    [Fact]
    public void RefusedNoticeStatesPaymentWasRefusedAndNoFundsWereCharged()
    {
        var timestamp = new DateTimeOffset(2026, 12, 13, 10, 20, 0, TimeSpan.Zero);
        var notification = new PaymentOutcomeNotification(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "PL-102",
            NotificationOutcomeKind.Refused,
            "AquaCo Water",
            125.00m,
            2.50m,
            127.50m,
            "EGP",
            "Refunded",
            timestamp,
            Guid.NewGuid(),
            SmsDestination: "+201001234567",
            RefusalReason: "overpayment");

        var rendered = templates.Render(notification);

        Assert.Equal(PaymentNotificationTemplates.RefusedTemplateCode, rendered.TemplateCode);
        Assert.Contains("refused", rendered.Title, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("refused", rendered.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("No funds were charged", rendered.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("overpayment", rendered.Body);
        Assert.Contains("PL-102", rendered.Body);
        Assert.DoesNotContain("Total paid:", rendered.Body, StringComparison.OrdinalIgnoreCase);
    }
}
