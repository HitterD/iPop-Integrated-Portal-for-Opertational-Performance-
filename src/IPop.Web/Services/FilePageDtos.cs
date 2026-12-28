using System.Text.Json;
using System.Text.Json.Serialization;

namespace IPop.Web.Services;

/// <summary>GET /api/files/page: one page of a folder. Ask again from <c>NextOffset</c> while <c>HasMore</c> (audit item 62, F-1).</summary>
public record FilePageDto(List<SynoItemDto>? Items, int Total, int NextOffset, bool HasMore);

/// <summary>Source-generated reader: reflection JSON in WASM is several times slower on listings this size.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(FilePageDto))]
internal sealed partial class FilePageJson : JsonSerializerContext;

/// <summary>A listing kept in the browser (IndexedDB): what the folder looked like the last time it was opened.</summary>
public sealed record PersistedListing(List<SynoItemDto> Items, string? Etag, int Total, long SavedAt);
