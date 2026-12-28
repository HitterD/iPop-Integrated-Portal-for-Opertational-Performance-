using System.Net.Http.Json;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.JSInterop;
using IPop.Application.Notifications;
using IPop.Application.Realtime;

namespace IPop.Web.Services;

/// Icons, colours, labels and redirect targets per notification type.
public partial class NotificationState
{
    public static string GetRedirectUrl(ShellNotificationItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.TargetUrl))
        {
            return IPop.Application.Notifications.OpenTarget.Safe(item.TargetUrl);
        }

        return GetRedirectUrl(item.Type);
    }

    public static string GetRedirectUrl(string type)
    {
        return type.ToLowerInvariant() switch
        {
            "chat" => "/chat",
            "mail" => "/mail",
            "project" => "/projects",
            "news" => "/news",
            _ => "/notifications/inbox"
        };
    }

    public static string ClassifyEventType(string eventType)
    {
        var e = (eventType ?? "").ToLowerInvariant();
        if (e.StartsWith("chat.") || e == "chat") return "chat";
        if (e.StartsWith("mail.") || e == "mail") return "mail";
        if (e.StartsWith("news.") || e.StartsWith("memo.") || e == "news") return "news";
        if (e.StartsWith("project.") || e.StartsWith("task.") || e == "project") return "project";
        return "system";
    }

    public static (string Bg, string Color, string Icon) GetVisual(string type, string? title = null)
    {
        var e = (type ?? "").ToLowerInvariant();
        var t = (title ?? "").ToLowerInvariant();
        if (t.Contains("mention") || t.Contains("menyebut") || e.Contains("mention"))
            return ("#FFF3E0", "#FF9800", "at-sign");
        if (t.Contains("meeting") || t.Contains("rapat") || t.Contains("kalender") || e.Contains("meeting") || e.Contains("call"))
            return ("#E8F1FE", "#0A84FF", "calendar");
        if (e.StartsWith("chat.") || e == "chat" || t.Contains("message") || t.Contains("pesan") || t.Contains("chat"))
            return ("#E4F4EA", "#1C7A44", "message-circle");
        if (e.StartsWith("mail.") || e == "mail" || t.Contains("email") || t.Contains("surel") || t.Contains("mail"))
            return ("#E8F8F0", "#2E9E5B", "mail");
        if (e.StartsWith("news.") || e.StartsWith("memo.") || e == "news" || t.Contains("news") || t.Contains("memo") || t.Contains("berita"))
            return ("#FFF4E5", "#FF9F0A", "newspaper");
        if (e.StartsWith("project.") || e.StartsWith("task.") || e == "project" || t.Contains("project") || t.Contains("task") || t.Contains("tugas"))
            return ("#F2E7FE", "#7657C4", "kanban");
        return ("#F2F2F4", "#8E8E93", "bell");
    }

    public static string GetTypeIcon(string type, string? title = null) => GetVisual(type, title).Icon;

    public static (string Bg, string Color) GetTypeColors(string type, string? title = null)
    {
        var v = GetVisual(type, title);
        return (v.Bg, v.Color);
    }

    public static string GetTypeLabel(string type, string? title = null)
    {
        var icon = GetVisual(type, title).Icon;
        return icon switch
        {
            "at-sign" => "Mentions",
            "message-circle" => "Chat",
            "mail" => "Mail",
            "calendar" => "Meetings",
            "newspaper" => "News & Memos",
            "kanban" => "Projects",
            _ => "System"
        };
    }
}
