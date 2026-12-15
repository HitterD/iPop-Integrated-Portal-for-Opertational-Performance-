using IPop.Application.Hub;
using Microsoft.JSInterop;

namespace IPop.Web.Components.HubUi;

/// One upload zone (the topic pane, or the New topic modal) and its files: hub-upload.js picks, drops, pastes and
/// sends them with progress; this keeps the list the composer shows and the ids it posts with.
public sealed class HubUploads(IJSRuntime js, string zoneId) : IAsyncDisposable
{
    public sealed class Item
    {
        public required string Key { get; init; }
        public required string Name { get; init; }
        public long Size { get; init; }
        public string Type { get; init; } = "";
        public string? Thumb { get; init; }
        public string How { get; init; } = "picked";
        public long Loaded { get; set; }
        public HubUploadDto? Done { get; set; }
        public string? Error { get; set; }
        public int Percent => Size <= 0 ? 0 : (int)Math.Clamp(Loaded * 100 / Size, 0, 100);
        public string Kind => HubText.KindOf(Name, Type);
    }

    public sealed record Added(string Key, string Name, long Size, string Type, string? Thumb, string How, string? Error);

    private DotNetObjectReference<HubUploads>? self;
    public List<Item> Items { get; } = [];
    public event Action? Changed;
    public string ZoneId => zoneId;

    public bool Busy => Items.Any(i => i.Done is null && i.Error is null);
    public IReadOnlyList<Guid> Ids => Items.Where(i => i.Done is not null).Select(i => i.Done!.Id).ToList();
    public bool HasErrors => Items.Any(i => i.Error is not null);

    public async Task RegisterAsync(string url, string? token)
    {
        self ??= DotNetObjectReference.Create(this);
        await js.InvokeVoidAsync("ipopHubUpload.register", zoneId, self, url, token);
    }

    public Task UpdateAsync(string url, string? token) => js.InvokeVoidAsync("ipopHubUpload.update", zoneId, url, token).AsTask();

    public Task PickAsync(bool media) => js.InvokeVoidAsync("ipopHubUpload.pick", zoneId, media).AsTask();

    public async Task RemoveAsync(Item item)
    {
        Items.Remove(item);
        if (item.Done is null && item.Error is null) await js.InvokeVoidAsync("ipopHubUpload.cancel", zoneId, item.Key);
        if (item.Thumb is not null) await js.InvokeVoidAsync("ipopHubUpload.revoke", item.Thumb);
        Changed?.Invoke();
    }

    public async Task ClearAsync()
    {
        foreach (var i in Items.Where(i => i.Thumb is not null).ToList()) await js.InvokeVoidAsync("ipopHubUpload.revoke", i.Thumb);
        Items.Clear();
        Changed?.Invoke();
    }

    [JSInvokable]
    public void OnFileAdded(Added a)
    {
        Items.Add(new Item { Key = a.Key, Name = a.Name, Size = a.Size, Type = a.Type, Thumb = a.Thumb, How = a.How, Error = a.Error });
        Changed?.Invoke();
    }

    [JSInvokable]
    public void OnFileProgress(string key, long loaded, long total)
    {
        if (Items.FirstOrDefault(i => i.Key == key) is { } it) { it.Loaded = loaded; Changed?.Invoke(); }
    }

    [JSInvokable]
    public void OnFileDone(string key, HubUploadDto dto)
    {
        if (Items.FirstOrDefault(i => i.Key == key) is { } it) { it.Done = dto; it.Loaded = it.Size; Changed?.Invoke(); }
    }

    /// A drop or paste that couldn't be taken at all (no upload address yet): say so instead of doing nothing.
    [JSInvokable]
    public void OnFileFailedAll(string message)
    {
        Items.Add(new Item { Key = "x" + Guid.NewGuid().ToString("N")[..8], Name = "Couldn’t add the files", Error = message });
        Changed?.Invoke();
    }

    [JSInvokable]
    public void OnFileFailed(string key, string message)
    {
        if (Items.FirstOrDefault(i => i.Key == key) is { } it) { it.Error = message; Changed?.Invoke(); }
    }

    public async ValueTask DisposeAsync()
    {
        try { await js.InvokeVoidAsync("ipopHubUpload.unregister", zoneId); }
        catch (JSDisconnectedException) { }
        catch (JSException) { }
        catch (InvalidOperationException) { }
        self?.Dispose();
    }
}
