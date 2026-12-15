using System.Text.Json;
using IPop.Application.Hub;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace IPop.Web.Components.HubUi;

public partial class HubNewTopic
{
    [Parameter] public EventCallback<HubTopicDto> OnPosted { get; set; }

    /// One saved draft (localStorage "hub.drafts", newest five). Files already uploaded come back with it.
    public sealed class Draft
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Kind { get; set; } = HubKinds.Problem;
        public string Title { get; set; } = "";
        public string Body { get; set; } = "";
        public string Due { get; set; } = "1w";
        public DateTime? DueDate { get; set; }
        public Guid? AskId { get; set; }
        public List<HubPersonDto> People { get; set; } = [];
        public List<HubSegment.Person> MentionPeople { get; set; } = [];
        public List<HubSegment.Department> MentionDepts { get; set; } = [];
        public List<HubUploadDto> Files { get; set; } = [];
        public DateTime SavedAt { get; set; }
        public bool Empty => Title.Trim().Length == 0 && Body.Trim().Length == 0 && People.Count == 0 && Files.Count == 0;
    }

    private const string Key = "hub.drafts";
    internal static readonly (string, string)[] DueChoices = [("2d", "In 2 working days"), ("1w", "In 1 week"), ("2w", "In 2 weeks"), ("none", "No date")];
    private Draft draft = new();
    private List<Draft> drafts = [];
    private HubUploads uploads = default!;
    private ActiveMentionToken? mention;
    private string? menu, error;
    private bool preview, more, posting, confirm, registered;
    private DateTime? savedAt;
    private CancellationTokenSource? saveCts;

    private string DueText => draft.DueDate is { } d ? $"Answer by {HubText.Day(d)}" : draft.Due == "none" ? "No date" : $"Answer by {HubText.Day(DueFrom(draft.Due)!.Value)}";
    private string PeopleText => draft.People.Count <= 2 ? string.Join(", ", draft.People.Select(p => HubText.First(p.Name))) : $"{HubText.First(draft.People[0].Name)} and {draft.People.Count - 1} others";
    private bool OtherDept => draft.People.Any(p => p.Department is null || S.Auth.Me?.Department is null || p.Department != S.Auth.Me.Department);

    /// Why Post topic is off, or null when it can go.
    private string? Why => draft.Title.Trim().Length < 3 ? "Write a title first"
        : draft.Body.Trim().Length < 3 ? "Write what you need from them"
        : draft.People.Count == 0 ? "Add the people who should answer"
        : !OtherDept ? "Add someone from another department"
        : uploads.Busy ? "Wait for the files to finish uploading" : null;

    internal static DateTime? DueFrom(string code) => code switch
    {
        "2d" => AddWorkingDays(DateTime.Today, 2),
        "1w" => DateTime.Today.AddDays(7),
        "2w" => DateTime.Today.AddDays(14),
        _ => null,
    };

    internal static DateTime AddWorkingDays(DateTime from, int n)
    {
        var d = from;
        while (n > 0) { d = d.AddDays(1); if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) n--; }
        return d;
    }

    protected override async Task OnInitializedAsync()
    {
        uploads = new HubUploads(S.JS, "hb-ntzone");
        uploads.Changed += () => { draft.Files = uploads.Items.Where(i => i.Done is not null).Select(i => i.Done!).ToList(); Touch(); _ = InvokeAsync(StateHasChanged); };
        S.NewTopicEscape = EscapeAsync;
        try
        {
            var raw = await S.JS.InvokeAsync<string?>("localStorage.getItem", Key);
            drafts = raw is null ? [] : JsonSerializer.Deserialize<List<Draft>>(raw) ?? [];
        }
        catch { drafts = []; }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        try
        {
            var url = new Uri(new Uri(S.ApiBase), "api/hub/files").ToString();
            if (!registered) { registered = true; await uploads.RegisterAsync(url, S.Auth.AccessToken); await S.JS.InvokeVoidAsync("ipopHub.focus", "hb-nttitle"); }
            else await uploads.UpdateAsync(url, S.Auth.AccessToken);
            if (!preview) await S.JS.InvokeVoidAsync("ipopHub.grow", "hb-ntbody");
        }
        catch (JSException) { }
        catch (InvalidOperationException) { }
    }

    private void Toggle(string m) => menu = menu == m ? null : m;
    private void CloseInner() { menu = null; }

    private async Task OnBodyAsync() { Touch(); await DetectAsync(); }

    private async Task DetectAsync()
    {
        int caret;
        try { caret = await S.JS.InvokeAsync<int>("ipopHub.caret", "hb-ntbody"); } catch (JSException) { caret = draft.Body.Length; }
        mention = ComposerMentionModel.DetectActiveAt(draft.Body, caret);
    }

    private async Task StartMentionAsync()
    {
        preview = false;
        var caret = draft.Body.Length;
        var add = caret > 0 && !char.IsWhiteSpace(draft.Body[^1]) ? " @" : "@";
        draft.Body += add;
        mention = new ActiveMentionToken(draft.Body.Length - 1, "");
        StateHasChanged();
        await Task.Delay(1);   // let the new text render first, or the caret lands on the old value
        await S.JS.InvokeVoidAsync("ipopHub.setCaret", "hb-ntbody", draft.Body.Length);
    }

    /// In a new topic, mentioning someone also adds them; a department adds everyone in it (they show as chips).
    private async Task PickMentionAsync(HubMentionBox.Pick p)
    {
        if (mention is not { } active) return;
        var name = p.Dept?.Name ?? p.Person!.Name;
        var (content, caret) = ComposerMentionModel.InsertDisplay(draft.Body, active, HubMentions.Safe(name));
        draft.Body = content;
        mention = null;
        if (p.Person is { } person)
        {
            draft.MentionPeople.Add(new HubSegment.Person(person.Id, person.Name));
            if (person.Id != S.Me && draft.People.All(x => x.Id != person.Id)) draft.People.Add(person);
        }
        else if (p.Dept is { } d)
        {
            draft.MentionDepts.Add(new HubSegment.Department(d.Id, d.Name));
            var r = await S.Api.DepartmentPeopleAsync(d.Id);
            var added = 0;
            foreach (var person2 in (r.Value ?? []).Where(x => x.Id != S.Me && draft.People.All(y => y.Id != x.Id))) { draft.People.Add(person2); added++; }
            if (added > 0) S.Toasts.Show($"{HubText.Plural(added, "person", "people")} from {d.Name} added. Take anyone off under the people chip.", ToastKind.Info);
        }
        Touch();
        StateHasChanged();
        await Task.Delay(1);   // let the new text render first, or the caret lands on the old value
        await S.JS.InvokeVoidAsync("ipopHub.setCaret", "hb-ntbody", caret);
    }

    /// Autosave, 600 ms after the last change.
    private void Touch()
    {
        error = null;
        saveCts?.Cancel();
        saveCts = new CancellationTokenSource();
        var ct = saveCts.Token;
        _ = Task.Delay(600, ct).ContinueWith(async _ => { if (!ct.IsCancellationRequested) await InvokeAsync(SaveDraftAsync); }, TaskScheduler.Default);
    }

    private async Task SaveDraftAsync()
    {
        if (draft.Empty) return;
        draft.SavedAt = DateTime.UtcNow;
        drafts.RemoveAll(d => d.Id == draft.Id);
        drafts.Insert(0, draft);
        drafts = drafts.Take(5).ToList();
        await WriteDraftsAsync();
        savedAt = draft.SavedAt;
        StateHasChanged();
    }

    private async Task WriteDraftsAsync()
    {
        try { await S.JS.InvokeVoidAsync("localStorage.setItem", Key, JsonSerializer.Serialize(drafts)); } catch { }
    }

    private async Task LoadDraft(Draft d)
    {
        menu = null;
        draft = d;
        await uploads.ClearAsync();
        foreach (var f in d.Files) uploads.Items.Add(new HubUploads.Item { Key = f.Id.ToString(), Name = f.FileName, Size = f.Size, Type = f.ContentType, Done = f, Loaded = f.Size });
        if (d.DueDate is not null || d.AskId is not null) more = true;
    }

    private async Task DeleteDraftAsync(Draft d)
    {
        drafts.Remove(d);
        if (d.Id == draft.Id) { draft = new Draft(); savedAt = null; await uploads.ClearAsync(); }
        await WriteDraftsAsync();
    }

    private Task EscapeAsync()
    {
        if (mention is not null) { mention = null; StateHasChanged(); return Task.CompletedTask; }
        if (menu is not null) { menu = null; StateHasChanged(); return Task.CompletedTask; }
        if (confirm) { confirm = false; StateHasChanged(); return Task.CompletedTask; }
        if (draft.Empty) { S.CloseDialog(); return Task.CompletedTask; }
        confirm = true;
        StateHasChanged();
        return Task.CompletedTask;
    }

    private async Task KeepAndClose() { saveCts?.Cancel(); await SaveDraftAsync(); S.CloseDialog(); }

    private async Task DiscardAsync()
    {
        saveCts?.Cancel();
        drafts.RemoveAll(d => d.Id == draft.Id);
        await WriteDraftsAsync();
        S.CloseDialog();
    }

    private async Task PostAsync()
    {
        if (Why is not null || posting) return;
        posting = true; error = null;
        var due = draft.DueDate ?? DueFrom(draft.Due);
        var body = HubMentions.ToWire(draft.Body.Trim(), [.. draft.MentionPeople, .. draft.MentionDepts]);
        var r = await S.Api.CreateAsync(new CreateHubTopicRequest(draft.Kind, draft.Title, body,
            due is { } d ? DateTime.SpecifyKind(d.Date, DateTimeKind.Utc) : null, draft.People.Select(p => p.Id).ToList(),
            uploads.Ids, draft.AskId is { } a && draft.People.Any(p => p.Id == a) ? a : null));
        posting = false;
        if (!r.Ok) { error = r.Message; return; }
        saveCts?.Cancel();
        drafts.RemoveAll(x => x.Id == draft.Id);
        await WriteDraftsAsync();
        S.Dialog = null;
        S.Toasts.Show($"Posted. {HubText.Plural(draft.People.Count, "person was", "people were")} notified on PC and phone.", ToastKind.Success);
        await OnPosted.InvokeAsync(r.Value!);
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        saveCts?.Cancel();
        if (S.NewTopicEscape == EscapeAsync) S.NewTopicEscape = null;
        await uploads.DisposeAsync();
    }
}
