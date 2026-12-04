namespace IPop.Web.Models;

public record PendingAttachmentItem(
    Guid Id,
    string FileName,
    long FileSize,
    string MimeType,
    string? PreviewUrl,
    string? LocalVideoUrl = null,
    int? Width = null,
    int? Height = null,
    double? DurationSeconds = null,
    string? ThumbnailUrl = null)
{
    public IPop.Application.Chat.AttachmentDto AsDto() =>
        new(Id, FileName, FileSize, MimeType, ThumbnailUrl, Width, Height, DurationSeconds);
}
