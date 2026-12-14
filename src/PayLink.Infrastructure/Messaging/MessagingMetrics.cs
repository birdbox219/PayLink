using System.Diagnostics.Metrics;

namespace PayLink.Infrastructure.Messaging;

public sealed class MessagingMetrics : IDisposable
{
    public const string MeterName = "PayLink.Messaging";

    private readonly Meter meter = new(MeterName);

    public Counter<long> OutboxPublished { get; }
    public Counter<long> OutboxPublishFailures { get; }
    public Counter<long> ConsumerAcked { get; }
    public Counter<long> ConsumerRetried { get; }
    public Counter<long> ConsumerDeadLettered { get; }

    public MessagingMetrics()
    {
        OutboxPublished = meter.CreateCounter<long>("paylink.outbox.published");
        OutboxPublishFailures = meter.CreateCounter<long>("paylink.outbox.publish_failures");
        ConsumerAcked = meter.CreateCounter<long>("paylink.consumer.ack");
        ConsumerRetried = meter.CreateCounter<long>("paylink.consumer.retry");
        ConsumerDeadLettered = meter.CreateCounter<long>("paylink.consumer.dlq");
    }

    public void Dispose() => meter.Dispose();
}
