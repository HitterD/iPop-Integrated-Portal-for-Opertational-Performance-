using System.Security.Cryptography;
using System.Text;
using IPop.Core.Entities;
using IPop.Infrastructure.Files;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace IPop.Infrastructure.Chat;

/// Local copies of chat thumbnails and files, in a folder of their own: <c>Chat:CacheDir</c>, at most <c>Chat:CacheMaxMb</c>
/// (3072). The rules are those of <see cref="AttachmentFileCache"/>: gone after 7 days unread, no writes on a nearly full
/// volume, and no idea of permissions, so callers check access BEFORE every read. Videos have the media cache.
/// The key is the stored path, not the attachment: a forwarded message points at the same file.
public sealed class ChatFileCache(IConfiguration config)
{
    private readonly AttachmentFileCache _files = new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Attachments:CacheDir"] = config["Chat:CacheDir"] ?? Path.Combine(Path.GetTempPath(), "ipop-chat-cache"),
        ["Attachments:CacheMaxMb"] = config["Chat:CacheMaxMb"],
        ["Cache:MinFreeMb"] = config["Cache:MinFreeMb"],
    }).Build());

    public Task<Stream> OpenAsync(string server, string path, long? size, Func<CancellationToken, Task<Stream>> download, CancellationToken ct) =>
        _files.OpenAsync(Key(server, path), size, download, ct);

    /// Keeps bytes already in hand (a thumbnail just uploaded). Never fails: without a copy the file comes from the NAS.
    public async Task KeepAsync(string server, string path, byte[] bytes, CancellationToken ct)
    {
        try { await _files.GetAsync(Key(server, path), _ => Task.FromResult<Stream>(new MemoryStream(bytes)), ct); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// Drops both copies. A file still used by a forwarded message is simply read from the NAS once more.
    public void Remove(ChatAttachment a)
    {
        _files.Remove(Key(a.SynologyServer, a.SynologyPath));
        if (!string.IsNullOrEmpty(a.ThumbnailPath)) _files.Remove(Key(a.SynologyServer, a.ThumbnailPath));
    }

    /// For a copy written by a download that was under way while its message was deleted.
    public async Task RemoveDeletedSinceAsync(IPopDbContext db, DateTime since, CancellationToken ct)
    {
        foreach (var a in await db.ChatAttachments.AsNoTracking()
            .Where(a => a.MessageId != null && a.Message.IsDeleted && a.Message.DeletedAt >= since).ToListAsync(ct))
            Remove(a);
    }

    private static string Key(string server, string path) =>
        "chat-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(server + "|" + path)));
}
