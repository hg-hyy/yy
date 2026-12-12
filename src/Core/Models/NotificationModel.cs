namespace Core.Models;

public enum NotificationType { Info, Success, Warning, Error }

public class NotificationModel
{
    public string Title { get; set; }
    public string Message { get; set; }
    public NotificationType Type { get; set; } = NotificationType.Info;
    public DateTime Time { get; set; } = DateTime.Now;
    public bool AutoDismiss { get; set; } = true;

    public string TypeIcon => Type switch
    {
        NotificationType.Success => "\uEB4B",  // check-circle
        NotificationType.Warning => "\uEA6C",  // warning
        NotificationType.Error => "\uEA87",  // error
        _ => "\uEA71"   // info
    };

    public string TypeColor => Type switch
    {
        NotificationType.Success => "#6A9955",
        NotificationType.Warning => "#CCA700",
        NotificationType.Error => "#F44747",
        _ => "#569CD6"
    };

    public string TimeText => Time.ToString("HH:mm:ss");
}