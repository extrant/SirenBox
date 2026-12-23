using Dalamud.Interface.ImGuiNotification;

namespace SirenBox.Core;

public enum NotifyKind
{
    Info,
    Success,
    Warning,
    Error,
}

/// <summary>右下角的 Dalamud 通知，标题统一是"SirenBox · 模块名"。</summary>
public static class Notifier
{
    public static void Show(Configuration config, string module, string text, NotifyKind kind = NotifyKind.Info)
    {
        if (!config.Notifications)
            return;

        Plugin.Notifications.AddNotification(new Notification
        {
            Title = $"SirenBox · {module}",
            Content = text,
            Type = kind switch
            {
                NotifyKind.Success => NotificationType.Success,
                NotifyKind.Warning => NotificationType.Warning,
                NotifyKind.Error => NotificationType.Error,
                _ => NotificationType.Info,
            },
            InitialDuration = TimeSpan.FromSeconds(kind is NotifyKind.Warning or NotifyKind.Error ? 8 : 4),
        });
    }
}
