using IPop.Application.Hub;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace IPop.Web.Components.HubUi;

public partial class HubComposer
{
    private string text = "";
    private readonly List<HubSegment> picked = [];
    private ActiveMentionToken? mention;
    private Guid? askTo;
    private bool sending, registered;
    private List<HubPersonDto> invite = [];
    private HubUploads uploads = default!;
    private Guid topicId;

    private bool CanPost => !sending && !uploads.Busy && (text.Trim().Length > 0 || uploads.Ids.Count > 0);

    protected override void OnInitialized()
    {
        topicId = S.Topic!.Id;
        uploads = new HubUploads(S.JS, "hb-pane");
        uploads.Changed += () => _ = InvokeAsync(StateHasChanged);
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        try
        {
            var url = new Uri(new Uri(S.ApiBase), $"api/hub/topics/{topicId}/files").ToString();
            if (!registered) { registered = true; await uploads.RegisterAsync(url, S.Auth.AccessToken); }
            else await uploads.UpdateAsync(url, S.Auth.AccessToken);
            await S.JS.InvokeVoidAsync("ipopHub.grow", "hb-compose");
        }
        catch (JSException) { }
        catch (InvalidOperationException) { }
    }

    private async Task OnInputAsync()
    {
        invite = [];
        await DetectAsync();
    }

    private async Task DetectAsync()
    {
        int caret;
        try { caret = await S.JS.InvokeAsync<int>("ipopHub.caret", "hb-compose"); } catch (JSException) { caret = text.Length; }
        mention = ComposerMentionModel.DetectActiveAt(text, caret);
    }

    private async Task StartMentionAsync()
    {
        int caret;
        try { caret = await S.JS.InvokeAsync<int>("ipopHub.caret", "hb-compose"); } catch (JSException) { caret = text.Length; }
        var before = caret > 0 && caret <= text.Length && !char.IsWhiteSpace(text[caret - 1]) ? " @" : "@";
        caret = Math.Clamp(caret, 0, text.Length);
        text = text[..caret] + before + text[caret..];
        mention = new ActiveMentionToken(caret + before.Length - 1, "");
        StateHasChanged();
        await Task.Delay(1);   // let the new text render first, or the caret lands on the old value
        await S.JS.InvokeVoidAsync("ipopHub.setCaret", "hb-compose", caret + before.Length);
    }

    private async Task PickAsync(HubMentionBox.Pick p)
    {
        if (mention is not { } active) return;
        HubSegment seg = p.Dept is { } d ? new HubSegment.Department(d.Id, d.Name) : new HubSegment.Person(p.Person!.Id, p.Person.Name);
        var (content, caret) = ComposerMentionModel.InsertDisplay(text, active, HubMentions.Safe(HubMentions.NameOf(seg)));
        text = content;
        if (!picked.Contains(seg)) picked.Add(seg);
        mention = null;
        StateHasChanged();
        await Task.Delay(1);   // let the new text render first, or the caret lands on the old value
        await S.JS.InvokeVoidAsync("ipopHub.setCaret", "hb-compose", caret);
    }

    private async Task OnKeyAsync(KeyboardEventArgs e)
    {
        if (e.Key == "Enter" && (e.CtrlKey || e.MetaKey) && CanPost) await PostAsync(false);
        else if (e.Key == "Escape" && mention is not null) mention = null;
    }

    /// People mentioned (still in the text) who aren't in the topic.
    private List<HubPersonDto> Outsiders(string wire) =>
        HubMentions.Parse(wire).OfType<HubSegment.Person>().Where(p => S.Topic!.People.All(m => m.Id != p.Id)).DistinctBy(p => p.Id)
            .Select(p => new HubPersonDto(p.Id, p.Name, null, null)).ToList();

    private string Dept(HubPersonDto p) => p.Department is { } d ? $" ({d})" : "";

    private string Wire()
    {
        var body = HubMentions.ToWire(text.Trim(), picked);
        if (S.Quote is { } q)
        {
            var by = q.Author is { } a ? HubMentions.Token(new HubSegment.Person(a.Id, a.Name)) : "a former employee";
            body = $"> {HubText.Clip(HubMentions.Plain(q.Body).ReplaceLineEndings(" "), 200)}\n— {by}\n\n{body}";
        }
        return body;
    }

    private async Task InviteAndPostAsync()
    {
        var ids = invite.Select(p => p.Id).ToList();
        var r = await S.Api.AddMembersAsync(topicId, ids);
        if (!r.Ok) { S.Toasts.Show(r.Message ?? "Couldn't invite them.", ToastKind.Error); return; }
        S.Topic = r.Value;
        await PostAsync(skipInvite: true);
    }

    private async Task PostAsync(bool skipInvite)
    {
        if (!CanPost) return;
        var wire = Wire();
        if (!skipInvite && Outsiders(wire) is { Count: > 0 } outside)
        {
            // Show their department in the prompt when we know it.
            invite = outside.Select(o => o with { Department = null }).ToList();
            var dir = await S.Api.DirectoryAsync(outside[0].Name);
            if (dir.Ok && dir.Value!.People.FirstOrDefault(x => x.Id == outside[0].Id) is { } full) invite[0] = full;
            return;
        }
        invite = [];
        sending = true;
        var to = askTo is { } a ? S.Person(a)?.Name : null;
        var parent = S.ReplyTo?.Id;
        var ok = await S.RunAsync(() => S.Api.PostAsync(topicId, new CreateHubPostRequest(wire, parent, askTo, uploads.Ids)));
        sending = false;
        if (!ok) return;
        var others = S.Topic!.People.Count - 1;
        S.Toasts.Show(to is not null ? $"Posted. {HubText.First(to)} was asked to answer." : $"Posted. {HubText.Plural(others, "person was", "people were")} notified.", ToastKind.Success);
        text = ""; picked.Clear(); askTo = null; mention = null;
        S.ReplyTo = null; S.Quote = null;
        S.FlashPost = S.Topic.Posts.LastOrDefault(p => p.Author?.Id == S.Me && p.Kind == "reply")?.Id;
        await uploads.ClearAsync();
        S.Notify();
        await S.ReloadListAsync();
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await uploads.DisposeAsync();
    }
}
