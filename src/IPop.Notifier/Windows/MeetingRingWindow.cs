using System.Text.Json.Nodes;
using IPop.Notifier.Core;

namespace IPop.Notifier.Windows;

/// The meeting ring card (Ui/meeting-ring.html): the web's incoming-call card with Decline and Join. It never takes
/// the keyboard and stays on top until answered, closed or the ring ends.
public sealed class MeetingRingWindow : HtmlWindow
{
    private static readonly Size CardSize = new(380, 190);
    private readonly MeetingRing ring;
    private readonly bool hideContent;
    /// "join" | "decline" | "dismiss" (closed by the person).
    public event Action<string>? Answered;

    public MeetingRingWindow(MeetingRing ring, bool hideContent) : base("meeting-ring.html", CardSize, noActivate: true, showInTaskbar: false)
    {
        this.ring = ring;
        this.hideContent = hideContent;
        Text = "Meeting invitation";
        TopMost = true;
        FitStandardSize(CardSize);
        PlaceBottomRight(WorkArea());
    }

    protected override void OnReady() => Send(new
    {
        type = "ring",
        from = ring.FromName ?? "A colleague",
        title = hideContent ? null : ring.Title,
        room = hideContent ? null : ring.RoomName,
        people = ring.People,
    });

    protected override void HandleMessage(string type, JsonNode? msg)
    {
        switch (type)
        {
            case "join" or "decline":
                Answered?.Invoke(type);
                break;
            case "close":
                Answered?.Invoke("dismiss");
                break;
            default:
                base.HandleMessage(type, msg);
                break;
        }
    }
}
