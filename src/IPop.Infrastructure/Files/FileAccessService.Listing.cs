using IPop.Application.Files;

namespace IPop.Infrastructure.Files;

// Paged folder listing (audit item 62, F-1). Kept apart from FileAccessService.cs, which the NAS-status work edits.
public partial class FileAccessService
{
    public Task<IReadOnlyList<SynoItem>> BrowseFolderAsync(Guid userId, string server, string path, CancellationToken ct)
        => BrowseAsync(server, userId, (sid, c) => gateway.ListFolderAsync(server, sid, path, c), ct);

    public Task<SynoListPage> ListFolderPageAsync(Guid userId, string server, string path, int offset, int limit, CancellationToken ct)
        => BrowseAsync(server, userId, async (sid, c) =>
            gateway is IPagedSynologyGateway paged
                ? await paged.ListFolderPageAsync(server, sid, path, offset, limit, c)
                : SynoListPage.Slice(await gateway.ListFolderAsync(server, sid, path, c), offset, limit), ct);
}
