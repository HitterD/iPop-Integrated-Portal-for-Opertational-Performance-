namespace IPop.Web.Services;

public enum MailUploadState { Uploading, Done, Failed }

/// One file the person offered for a mail: uploading (with its own progress), attached, or refused / failed with a reason.
public sealed class MailUploadItem(string name, long size)
{
    public Guid Key { get; } = Guid.NewGuid();
    public string Name { get; } = name;
    public long Size { get; } = size;
    public int Percent { get; set; }
    public MailUploadState State { get; set; } = MailUploadState.Uploading;
    public string? Error { get; set; }
    public MailAttachment? Attachment { get; set; }
}

/// The files of one inline composer, in the order they were offered. MailUploadBridge reports into it (queue, per-file
/// progress, done / failed); Send waits while anything is uploading.
public sealed class MailUploadList
{
    public sealed record Planned(string Name, long Size, string? Error);

    private readonly List<MailUploadItem> items = [];
    private List<MailUploadItem> batch = [];

    public IReadOnlyList<MailUploadItem> Items => items;
    public event Action? Changed;

    public bool Busy => items.Any(i => i.State == MailUploadState.Uploading);
    public IReadOnlyList<MailAttachment> Attached => items.Where(i => i.State == MailUploadState.Done).Select(i => i.Attachment!).ToList();
    public int FailedCount => items.Count(i => i.State == MailUploadState.Failed);
    public bool IsEmpty => items.Count == 0;

    /// A batch was offered: every file gets a row; the ones refused up front are failed at once.
    public void Queue(IReadOnlyList<Planned> plan)
    {
        batch = [];
        foreach (var p in plan)
        {
            var item = new MailUploadItem(p.Name, p.Size);
            if (p.Error is not null) { item.State = MailUploadState.Failed; item.Error = p.Error; }
            batch.Add(item);
            items.Add(item);
        }
        Changed?.Invoke();
    }

    public void Progress(int index, long loaded)
    {
        if (index < 0 || index >= batch.Count) return;
        var item = batch[index];
        item.Percent = item.Size <= 0 ? 0 : (int)Math.Clamp(loaded * 100 / item.Size, 0, 99);
        Changed?.Invoke();
    }

    public void Done(int index, MailAttachment? attachment, string? error)
    {
        if (index < 0 || index >= batch.Count) return;
        var item = batch[index];
        item.Percent = 100;
        item.Attachment = attachment;
        item.State = attachment is not null && error is null ? MailUploadState.Done : MailUploadState.Failed;
        item.Error = error;
        Changed?.Invoke();
    }

    /// Restores files that were already attached (a draft kept while switching mail).
    public void AddAttached(IEnumerable<MailAttachment> files)
    {
        foreach (var a in files.Where(a => items.All(i => i.Attachment?.Id != a.Id)))
            items.Add(new MailUploadItem(a.FileName, a.FileSize) { State = MailUploadState.Done, Percent = 100, Attachment = a });
        Changed?.Invoke();
    }

    /// The upload call itself broke: whatever was still going is failed, so Send is not stuck waiting.
    public void FailUploading(string error)
    {
        foreach (var i in items.Where(i => i.State == MailUploadState.Uploading)) { i.State = MailUploadState.Failed; i.Error = error; }
        Changed?.Invoke();
    }

    public void Remove(MailUploadItem item)
    {
        if (items.Remove(item)) Changed?.Invoke();
    }

    public void RemoveFailed()
    {
        if (items.RemoveAll(i => i.State == MailUploadState.Failed) > 0) Changed?.Invoke();
    }

    public void Clear()
    {
        items.Clear();
        batch = [];
        Changed?.Invoke();
    }
}
