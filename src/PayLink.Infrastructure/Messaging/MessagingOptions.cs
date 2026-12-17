namespace PayLink.Infrastructure.Messaging;

public sealed class OutboxOptions
{
    public const string SectionName = "Outbox";

    public bool EnablePublisherWorker { get; set; } = true;

    public int PollIntervalSeconds { get; set; } = 2;

    public int BatchSize { get; set; } = 50;

    public int LeaseSeconds { get; set; } = 30;

    public int BaseRetrySeconds { get; set; } = 2;

    public int MaxRetrySeconds { get; set; } = 60;
}

public sealed class RabbitMqOptions
{
    public const string SectionName = "RabbitMq";

    public bool Enabled { get; set; } = true;

    public string Host { get; set; } = "localhost";

    public int Port { get; set; } = 5672;

    public string VirtualHost { get; set; } = "/";

    public string Username { get; set; } = "guest";

    public string Password { get; set; } = "guest";

    public string ExchangeName { get; set; } = "paylink.events";

    public string NotificationQueueName { get; set; } = "paylink.notifications";

    public string NotificationRetryQueueName { get; set; } = "paylink.notifications.retry";

    public string DeadLetterExchangeName { get; set; } = "paylink.dlx";

    public string NotificationDeadLetterQueueName { get; set; } = "paylink.notifications.dlq";

    public string ReconciliationQueueName { get; set; } = "paylink.reconciliation";

    public string ReconciliationRetryQueueName { get; set; } = "paylink.reconciliation.retry";

    public string ReconciliationDeadLetterQueueName { get; set; } = "paylink.reconciliation.dlq";

    public int ConsumerRetryDelayMilliseconds { get; set; } = 5000;

    public int MaxConsumerRetries { get; set; } = 3;

    public ushort PrefetchCount { get; set; } = 16;

    public int PublishConfirmTimeoutSeconds { get; set; } = 10;
}
