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
    /// What the composer is answering (Guid.Empty = the topic) and the unsent text for the others.
    private Guid target;
    private readonly Dictionary<Guid, (string Text, HubSegment[] Picked, Guid? AskTo, HubPostDto? Quote)> drafts = [];

    /// Each target keeps its own unsent text, so Back never turns a reply to one person into a reply to everyone.
    private void SwitchTarget()
    {
        var now = S.Focus ?? Guid.Empty;
        if (now == target) return;
        drafts[target] = (text, picked.ToArray(), askTo, S.Quote);
        var next = drafts.GetValueOrDefault(now);
        target = uploads.Target = now;
        text = next.Text ?? "";
        picked.Clear(); picked.AddRange(next.Picked ?? []);
        askTo = next.AskTo;
        S.Quote = next.Quote;
        mention = null; invite = [];
    }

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
        if (e.Key == "Enter" && (e.CtrlKey || e.MetaKey) && CanPost) await PostAsync();
        else if (e.Key == "Escape" && mention is not null) mention = null;
    }

    /// People mentioned (still in the text) who aren't in the topic.
    private List<HubPersonDto> Outsiders(string wire) =>
        HubMentions.Parse(wire).OfType<HubSegment.Person>().Where(p => S.Topic!.People.All(m => m.Id != p.Id)).DistinctBy(p => p.Id)
            .Select(p => new HubPersonDto(p.Id, p.Name, null, null)).ToList();

    private string Dept(HubPersonDto p) => p.Department is { } d ? $" ({d})" : "";

    private string Wire() => HubMentions.ToWire(text.Trim(), picked);

    /// What one press of Post sends, taken before anything is awaited: the view can change while it is on its way.
    private sealed record Outgoing(Guid From, string Wire, Guid? AskUserId, Guid? Quoted, List<HubUploads.Item> Files);

    private Outgoing Take() => new(target, Wire(), askTo, S.Quote?.Id, uploads.Current.ToList());

    private async Task PostAsync()
    {
        if (!CanPost) return;
        var send = Take();
        if (Outsiders(send.Wire) is not { Count: > 0 } outside) { await SendAsync(send); return; }
        // Show their department in the prompt when we know it.
        var prompt = invite = outside.Select(o => o with { Department = null }).ToList();
        var dir = await S.Api.DirectoryAsync(outside[0].Name);
        // Gone meanwhile (typing, another view): nothing to fill in.
        if (ReferenceEquals(invite, prompt) && dir.Ok && dir.Value!.People.FirstOrDefault(x => x.Id == outside[0].Id) is { } full) prompt[0] = full;
    }

    private async Task PostWithoutInvitingAsync()
    {
        if (CanPost) await SendAsync(Take());
    }

    private async Task InviteAndPostAsync()
    {
        if (!CanPost) return;
        var send = Take();
        var ids = invite.Select(p => p.Id).ToList();
        sending = true;
        var r = await S.Api.AddMembersAsync(topicId, ids);
        if (!r.Ok) { sending = false; S.Toasts.Show(r.Message ?? "Couldn't invite them.", ToastKind.Error); return; }
        S.Topic = r.Value;
        await SendAsync(send);
    }

    private async Task SendAsync(Outgoing send)
    {
        sending = true;
        if (send.From == target) invite = [];
        var to = send.AskUserId is { } a ? S.Person(a)?.Name : null;
        var parent = send.From == Guid.Empty ? (Guid?)null : send.From;
        var ok = await S.RunAsync(() => S.Api.PostAsync(topicId, new CreateHubPostRequest(send.Wire, parent, send.AskUserId,
            send.Files.Where(f => f.Done is not null).Select(f => f.Done!.Id).ToList(), QuotedPostId: send.Quoted)));
        sending = false;
        if (!ok) return;
        var others = S.Topic!.People.Count - 1;
        S.Toasts.Show(to is not null ? $"Posted. {HubText.First(to)} was asked to answer." : $"Posted. {HubText.Plural(others, "person was", "people were")} notified.", ToastKind.Success);
        // Another view was opened meanwhile: its text stays and nothing jumps.
        if (send.From != target) drafts.Remove(send.From);
        else
        {
            text = ""; picked.Clear(); askTo = null; mention = null;
            S.Quote = null;
            if (S.Topic.Posts.LastOrDefault(p => p.Author?.Id == S.Me && p.Kind == "reply") is { } sent) S.Reveal(sent.Id);
        }
        await uploads.ClearAsync(send.Files);
        S.Notify();
        await S.ReloadListAsync();
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await uploads.DisposeAsync();
    }
}
