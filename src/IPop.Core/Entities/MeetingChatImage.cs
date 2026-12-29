namespace IPop.Core.Entities;

/// A picture in a meeting's chat. Saved together with its message. Without foreign keys: a row whose message is gone or
/// deleted is what tells the clean-up that its files still have to be removed from storage.
public class MeetingChatImage
{
    public Guid Id { get; set; }
    public Guid MessageId { get; set; }
    public Guid MeetingId { get; set; }
    public int Position { get; set; }
    public required string FileName { get; set; }
    public long FileSize { get; set; }
    /// Read from the file's content, never from its name or the browser.
    public required string MimeType { get; set; }
    /// "local" or the NAS server, as in <see cref="ChatAttachment"/>.
    public required string StorageServer { get; set; }
    public required string StoragePath { get; set; }
    public string? ThumbnailPath { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public DateTime CreatedAt { get; set; }
}
