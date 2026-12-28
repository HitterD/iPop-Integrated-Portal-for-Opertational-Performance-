// Files page — honest per-site NAS status (BIGIS #55): live state from the API, checks when the page opens,
// the action that fixes each state (sign in, try again, contact ICT), and the topbar subtitle.
//
// Part of the Files partial class. _Imports.razor only reaches .razor files, so usings are restated in each part.
using System.Net.Http.Json;
using IPop.Web.Components.Files;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

public partial class Files
{
    private readonly HashSet<string> siteChecking = new();

    private static readonly Dictionary<string, string> SiteNames = new()
    {
        ["spj"] = "SJA Sepanjang", ["krw"] = "SJA Karawang", ["jtb"] = "Jatibening", ["smg"] = "SJA Semarang",
    };

    private string? SiteUser(string id) =>
        siteStates.GetValueOrDefault(id)?.Username ?? siteCreds.GetValueOrDefault(id)?.Username;

    private NasSiteView SiteView(string id) => NasSiteView.For(
        NasSiteView.KeyFor(siteStates.GetValueOrDefault(id), siteCreds.GetValueOrDefault(id), siteChecking.Contains(id)),
        SiteLabel(id), SiteUser(id), siteStates.GetValueOrDefault(id));

    /// Dot css + short text for the existing places that still read it (dots, phone list, search scope).
    private (string Css, string Text) SiteStatus(string id)
    {
        var v = SiteView(id);
        return (v.Css, v.Title);
    }

    private int ProblemCount => Servers.Count(s => SiteView(s.Id).IsProblem);

    private IReadOnlyList<NasSignInPanel.Site> PanelSites =>
        Servers.Select(s => new NasSignInPanel.Site(s.Id, s.Label, SiteView(s.Id))).ToList();

    /// Sign-in-able sites whose status nobody checked yet in this API process: check them now (the user opened
    /// Files). Each check may sign in once, subject to the per-NAS brake and the random pause.
    private Task CheckUnknownSitesAsync(string? except = null) =>
        Task.WhenAll(Servers.Where(s => s.Id != except && SiteView(s.Id).IsChecking && !siteChecking.Contains(s.Id)).Select(s => CheckSiteAsync(s.Id)));

    private async Task CheckSiteAsync(string id)
    {
        if (!siteChecking.Add(id)) return;
        await InvokeAsync(StateHasChanged);
        SiteStatusDto? st = null;
        string? ipopCause = null;
        try
        {
            var res = await Auth.SendAsync(HttpMethod.Post, $"/api/files/status/check?server={id}", null);
            if (res.IsSuccessStatusCode) st = await res.Content.ReadFromJsonAsync<SiteStatusDto>();
            else ipopCause = NasSiteView.IpopCause((int)res.StatusCode);   // iPop's own answer, not the NAS's (audit C-2)
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or TaskCanceledException or System.Text.Json.JsonException)
        {
            ipopCause = NasSiteView.IpopCause((ex as HttpRequestException)?.StatusCode is { } code ? (int)code : null, ex);
        }
        finally
        {
            // A check iPop could not run is "Couldn't check (iPop error)"; one that timed out or still says
            // unchecked is never an endless "Checking…" (BIGIS #55 review).
            siteStates[id] = NasSiteView.AfterCheck(id, st, ipopCause);
            siteChecking.Remove(id);
            UpdateSiteSubtitle();
            await InvokeAsync(StateHasChanged);
        }
    }

    /// The sidebar, centre, dialog and phone list all route their action buttons here.
    private async Task SiteActionAsync(string kind, string id)
    {
        switch (kind)
        {
            case "signin": OpenSignIn(id); break;
            case "ict": await ContactIctAsync(id); break;
            case "copy": await CopyIctDetailsAsync(id); break;
            case "other": if (Servers.FirstOrDefault(s => s.Id != id && SiteView(s.Id).IsOk) is { } other) await GoTo(other.Id, "/"); break;
            default: await RetrySiteAsync(id); break;
        }
    }

    private async Task RetrySiteAsync(string id)
    {
        siteStates.Remove(id);
        await CheckSiteAsync(id);
        if (id == server && SiteView(id).IsOk) await ForceRefresh();
    }

    /// The dialog opens only from a button, never by itself (approved mockup).
    private void OpenSignIn(string? id)
    {
        credAllSites = id is null;
        if (id is not null) credServer = id;
        credError = null; credResult = null; credFormMode = false;
        showCred = true;
    }

    private (string Title, string Description) IctTicket(string id) =>
        SiteView(id).IctTicket(SiteLabel(id), SiteNames.GetValueOrDefault(id, SiteLabel(id)),
            Servers.FirstOrDefault(s => s.Id == id)?.Host ?? id, siteStates.GetValueOrDefault(id)?.CheckedAtUtc, DateTime.UtcNow);

    /// Contact ICT: a new ticket in iPop's iDesk form (/tickets/new, sent to the iDesk configured on the API),
    /// pre-filled through the URL; the same text goes to the clipboard in case a draft is kept instead.
    private async Task ContactIctAsync(string id)
    {
        var (title, description) = IctTicket(id);
        await TryCopyAsync($"{title}\n\n{description}");
        Nav.NavigateTo($"/tickets/new?title={Uri.EscapeDataString(title)}&description={Uri.EscapeDataString(description)}");
    }

    private async Task CopyIctDetailsAsync(string id)
    {
        var (title, description) = IctTicket(id);
        Toasts.Show(await TryCopyAsync($"{title}\n\n{description}") ? "Details copied." : "Couldn't copy. Use Contact ICT instead.",
            ToastKind.Info);
    }

    private async Task<bool> TryCopyAsync(string text)
    {
        try { await JS.InvokeVoidAsync("navigator.clipboard.writeText", text); return true; }
        catch (JSException) { return false; }
    }

    /// "KRW · Not answering" instead of "Connected as …" from a stored row.
    private void UpdateSiteSubtitle()
    {
        if (isStarredView || isRecentView) return;
        var v = SiteView(server);
        Layout.SetSubtitle($"{serverLabel} · " + (v.IsOk ? $"Signed in as {SiteUser(server)}" : v.Title));
    }

    /// A working site to offer when the current one is not answering ("Open JTB").
    private string? OtherWorkingSite => Servers.FirstOrDefault(s => s.Id != server && SiteView(s.Id).IsOk)?.Label;

    private string CredTitle => credAllSites ? "Connect to all sites" : $"Connect {SiteLabel(credServer)}";

    /// The sign-in panel, shared by the desktop drawer and the phone sheet.
    private RenderFragment CredPanel(bool phone) => b =>
    {
        b.OpenComponent<NasSignInPanel>(0);
        b.AddAttribute(1, nameof(NasSignInPanel.Sites), PanelSites);
        b.AddAttribute(2, nameof(NasSignInPanel.Selected), credAllSites ? null : credServer);
        b.AddAttribute(3, nameof(NasSignInPanel.Title), CredTitle);
        b.AddAttribute(4, nameof(NasSignInPanel.SummaryUser), Servers.Select(x => SiteUser(x.Id)).FirstOrDefault(u => !string.IsNullOrEmpty(u)));
        b.AddAttribute(5, nameof(NasSignInPanel.Username), credUser);
        b.AddAttribute(6, nameof(NasSignInPanel.UsernameChanged), EventCallback.Factory.Create<string>(this, v => credUser = v));
        b.AddAttribute(7, nameof(NasSignInPanel.Password), credPass);
        b.AddAttribute(8, nameof(NasSignInPanel.PasswordChanged), EventCallback.Factory.Create<string>(this, v => credPass = v));
        b.AddAttribute(9, nameof(NasSignInPanel.Busy), credBusy);
        b.AddAttribute(10, nameof(NasSignInPanel.Error), credError);
        b.AddAttribute(11, nameof(NasSignInPanel.Result), credResult);
        b.AddAttribute(12, nameof(NasSignInPanel.FormMode), credFormMode);
        b.AddAttribute(13, nameof(NasSignInPanel.Phone), phone);
        b.AddAttribute(14, nameof(NasSignInPanel.OnTab), EventCallback.Factory.Create<string?>(this, id =>
        {
            credAllSites = id is null;
            if (id is not null) credServer = id;
            credError = null; credResult = null;
        }));
        b.AddAttribute(15, nameof(NasSignInPanel.OnAction), EventCallback.Factory.Create<(string Kind, string Site)>(this, a => SiteActionAsync(a.Kind, a.Site)));
        b.AddAttribute(16, nameof(NasSignInPanel.OnSubmit), EventCallback.Factory.Create(this, SaveCredential));
        b.AddAttribute(17, nameof(NasSignInPanel.OnClose), EventCallback.Factory.Create(this, () => { showCred = false; credResult = null; credFormMode = false; }));
        b.AddAttribute(18, nameof(NasSignInPanel.OnDisconnect), EventCallback.Factory.Create(this, ClearCredential));
        b.AddAttribute(19, nameof(NasSignInPanel.OnUseDifferentAccount), EventCallback.Factory.Create(this, () => credFormMode = true));
        b.CloseComponent();
    };
}
