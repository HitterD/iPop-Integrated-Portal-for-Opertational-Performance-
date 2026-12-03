using IPop.Application.Chat;
using IPop.Web.Services;

namespace IPop.Web.Pages;

public partial class Chat
{
    private List<AttachmentDto> roomAttachments = [];
    private List<RoomMediaItemDto> roomMediaItems = [];
    private Guid? roomMediaLoadedFor;

    private IReadOnlyList<AttachmentDto> AllRoomAttachments =>
        ChatSvc.ActiveMessages.AsEnumerable().Reverse().SelectMany(m => m.Attachments)
            .Concat(roomAttachments)
            .DistinctBy(a => a.Id)
            .ToList();

    private IReadOnlyList<RoomMediaItemDto> AllRoomMediaItems
    {
        get
        {
            var fromMessages = ChatSvc.ActiveMessages
                .Where(m => !m.IsDeleted && m.Attachments.Count > 0)
                .SelectMany(m => m.Attachments
                    .Where(ChatAttachments.IsVisualMedia)
                    .Select(a => new RoomMediaItemDto(
                        a, m.Id, m.SenderId, m.SenderName, m.SenderNik,
                        null, m.CreatedAt,
                        string.IsNullOrWhiteSpace(m.Content) || m.Content.Trim() == "(attachment)" ? null : m.Content)));

            return roomMediaItems
                .AsEnumerable()
                .Reverse()
                .Concat(fromMessages)
                .DistinctBy(x => x.Attachment.Id)
                .ToList();
        }
    }

    private AttachmentDto? viewerAttachment;
    private IReadOnlyList<AttachmentDto>? viewerSiblings;
    private IReadOnlyList<RoomMediaItemDto>? viewerMediaItems;

    private async Task LoadRoomAttachmentsAsync()
    {
        if (ChatSvc.ActiveRoomId is not { } roomId) return;
        try
        {
            var items = await Auth.GetAsync<List<AttachmentDto>>($"/api/chat/rooms/{roomId}/attachments");
            if (ChatSvc.ActiveRoomId != roomId) return;
            roomAttachments = items ?? [];
            StateHasChanged();
        }
        catch { }
    }

    private async Task LoadRoomMediaAsync()
    {
        if (ChatSvc.ActiveRoomId is not { } roomId) return;
        try
        {
            var items = await Auth.GetAsync<List<RoomMediaItemDto>>($"/api/chat/rooms/{roomId}/media?take=300");
            if (ChatSvc.ActiveRoomId != roomId) return;
            roomMediaItems = items ?? [];
            roomMediaLoadedFor = roomId;
            if (viewerAttachment is not null && ChatAttachments.IsVisualMedia(viewerAttachment))
            {
                var merged = AllRoomMediaItems;
                if (merged.Any(m => m.Attachment.Id == viewerAttachment.Id))
                {
                    viewerMediaItems = merged;
                    viewerSiblings = merged.Select(m => m.Attachment).ToList();
                }
            }
            StateHasChanged();
        }
        catch { }
    }

    private void OpenAttachment(AttachmentDto att, IReadOnlyList<AttachmentDto> siblings)
    {
        if (ChatAttachments.IsVisualMedia(att))
        {
            if (ChatSvc.ActiveRoomId is { } rid && roomMediaLoadedFor != rid)
                _ = LoadRoomMediaAsync();

            var media = AllRoomMediaItems;
            if (media.Any(m => m.Attachment.Id == att.Id))
            {
                viewerMediaItems = media;
                viewerSiblings = media.Select(m => m.Attachment).ToList();
            }
            else
            {
                viewerMediaItems = null;
                viewerSiblings = siblings;
            }
        }
        else
        {
            viewerMediaItems = null;
            viewerSiblings = siblings;
        }

        if (viewerAttachment is null && ChatAttachments.IsImage(att)) MicroArmZoom();
        viewerAttachment = att;
    }

    private void CloseAttachment()
    {
        viewerAttachment = null;
        viewerSiblings = null;
        viewerMediaItems = null;
    }

    private async Task ViewerJumpToMessage(Guid messageId)
    {
        CloseAttachment();
        await TryJumpToMessage(messageId);
    }

    private void ViewerReply(Guid messageId)
    {
        CloseAttachment();
        StartReply(messageId);
    }

    private Task ViewerReact((Guid MessageId, string Emoji) payload) =>
        QuickReact(payload.MessageId, payload.Emoji);

    private void ViewerForward(Guid messageId)
    {
        CloseAttachment();
        StartForward(messageId);
    }

    private Task ViewerTogglePin(Guid messageId) =>
        PinMessage(messageId);
}
