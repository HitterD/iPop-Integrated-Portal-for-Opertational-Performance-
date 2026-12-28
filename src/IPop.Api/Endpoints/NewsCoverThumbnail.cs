using IPop.Application.News;
using IPop.Infrastructure.Files;
using IPop.Infrastructure.News;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.Processing;

namespace IPop.Api.Endpoints;

/// The card-size copy of a News cover (`?thumb=true`): made once from the original on the NAS and kept in the shared
/// attachment cache, like the Mail thumbnails. Access is decided for every request before the cache is read.
internal static class NewsCoverThumbnail
{
    /// The widest card is about 430 px, so this stays sharp on a high-density screen. Width, not the longest edge: cards
    /// crop to a landscape box, and a portrait picture would otherwise be stretched.
    public const int Width = 800;

    /// Pictures decoded at the same time: a first visit asks for a whole page of covers at once.
    private static readonly SemaphoreSlim Decoding = new(2, 2);

    public static async Task<IResult> ServeAsync(Guid id, (Guid UserId, string ContextKind, Guid ContextId) who,
        INewsComposerMediaService svc, AttachmentFileCache cache, CancellationToken ct)
    {
        if (await svc.ReadableImageTypeAsync(id, who.UserId, who.ContextKind, who.ContextId, ct) is not { } type) return Results.NotFound();
        try
        {
            // OpenAsync: with the cache volume nearly full the copy is still made, only not kept.
            var copy = await cache.OpenAsync(NewsComposerMediaService.CoverCopyKey(id), null, async c =>
            {
                var file = await svc.OpenAsync(id, who.UserId, who.ContextKind, who.ContextId, poster: false, c);
                if (file?.Content is not { } content) throw new InvalidDataException("no original");   // not an IOException: the cache would try the NAS again
                using var original = new MemoryStream();
                await using (content) await content.CopyToAsync(original, c);
                await Decoding.WaitAsync(c);
                try { return new MemoryStream(Shrink(original.ToArray())); }
                finally { Decoding.Release(); }
            }, ct);
            return Results.File(copy, IsWebp(copy) ? "image/webp" : type);
        }
        catch (InvalidDataException) { return Results.NotFound(); }   // missing, or the NAS did not answer: the card stays without a picture
    }

    /// WebP because it keeps transparency. The original comes back unchanged when a copy would lose something
    /// (animation), would not be smaller, or cannot be made.
    internal static byte[] Shrink(byte[] original)
    {
        try
        {
            var info = Image.Identify(original);
            if (info.FrameMetadataCollection.Count > 1 || (long)info.Width * info.Height > ChatEndpoints.MaxImageMegapixels * 1_000_000L) return original;
            using var image = Image.Load(original);
            image.Mutate(x => x.AutoOrient());
            if (image.Width > Width) image.Mutate(x => x.Resize(Width, 0));
            image.Metadata.ExifProfile = null;   // the turn is applied; GPS does not belong in a copy
            using var ms = new MemoryStream();
            image.SaveAsWebp(ms, new WebpEncoder { Quality = 85, FileFormat = WebpFileFormatType.Lossy });
            return ms.Length < original.Length ? ms.ToArray() : original;
        }
        catch (Exception e) when (e is ImageFormatException or ImageProcessingException or NotSupportedException) { return original; }
    }

    private static bool IsWebp(Stream s)
    {
        Span<byte> head = stackalloc byte[12];
        var read = s.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        s.Position = 0;
        return read == head.Length && head[..4].SequenceEqual("RIFF"u8) && head[8..].SequenceEqual("WEBP"u8);
    }
}
