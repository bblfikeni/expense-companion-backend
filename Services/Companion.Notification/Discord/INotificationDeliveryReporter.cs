namespace Companion.Notification;

public interface INotificationDeliveryReporter
{
    void QueueDelivered(Guid eventId, string subject);
}
