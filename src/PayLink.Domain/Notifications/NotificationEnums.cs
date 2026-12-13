namespace PayLink.Domain.Notifications;

public enum NotificationChannel
{
    Sms = 1,
    Push = 2
}

public enum NotificationDeliveryStatus
{
    Pending = 1,
    Sending = 2,
    Retrying = 3,
    Delivered = 4,
    Undelivered = 5
}

public enum NotificationOutcomeKind
{
    Completed = 1,
    Refused = 2
}
