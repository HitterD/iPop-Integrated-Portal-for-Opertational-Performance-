using IPop.Web.Models;

namespace IPop.Web.Pages;

/// The photo map (AvatarPhotos, from /api/photos) is loaded by the shell in parallel with this page. On a deep link
/// (/chat/{id}, cold load) it can land after the room list, the header and the first bubbles were drawn, and nothing
/// here re-rendered when it did, so people with a photo kept their initials until some unrelated event came in
/// (BIGIS 189). One handler per page: ChatMessageRow/MessageBubble only redraw what their own check says changed.
public partial class Chat
{
    private void SubscribePhotos() => AvatarPhotos.Changed += OnPhotosChanged;

    private void UnsubscribePhotos() => AvatarPhotos.Changed -= OnPhotosChanged;

    private void OnPhotosChanged() => _ = InvokeAsync(() => { if (!_disposed) StateHasChanged(); });
}
