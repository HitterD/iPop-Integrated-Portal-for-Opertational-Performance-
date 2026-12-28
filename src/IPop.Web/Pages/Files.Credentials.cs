// Files page — NAS sign-in: one account for every site, per-site status, disconnect.
//
// Part of the Files partial class. The class was split by responsibility out of a single
// ~1,300-line @code block; members were moved verbatim, never renamed or re-scoped.
// _Imports.razor only reaches .razor files, so usings are restated in each part.
using System.Net.Http.Json;
using IPop.Application.Files;
using IPop.Web.Components;
using IPop.Web.Layout;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

public partial class Files
{
    private NasSignInResult? credResult;
    private bool credFormMode;

    private async Task SaveCredential()
    {
        credError = null; credResult = null;
        if (credAllSites) { await ConnectAllSites(); return; }
        credBusy = true;
        try
        {
            var res = await Auth.SendAsync(HttpMethod.Put, "/api/files/credential", new { server = credServer, username = credUser, password = credPass });
            if (!res.IsSuccessStatusCode) { credError = await CredentialErrorAsync(res); await LoadSiteStates(); return; }
            showCred = false; credUser = ""; credPass = "";
            await FileStateService.ClearPersistedServerAsync(JS, credServer);   // listings of the previous NAS account
            await LoadSiteCredentials();
            if (server != credServer) await SwitchServer(credServer); else await Reload(bypassCache: true);
        }
        finally { credBusy = false; StateHasChanged(); }
    }

    /// "Sign in on all sites" tries only sites where a password can help; blocked, not answering and
    /// code-protected sites are skipped (approved mockup). With every site fine, it re-signs the working ones
    /// ("Use a different account…").
    private async Task ConnectAllSites()
    {
        var targets = Servers.Where(s => SiteView(s.Id).CanSignIn).Select(s => s.Id).ToList();
        if (targets.Count == 0) targets = Servers.Where(s => SiteView(s.Id).IsOk).Select(s => s.Id).ToList();
        if (targets.Count == 0) { credError = "No site can be signed in to right now."; return; }

        credBusy = true; lastConnect.Clear(); StateHasChanged();
        try
        {
            var res = await Auth.SendAsync(HttpMethod.Put, "/api/files/credential/all", new { username = credUser, password = credPass, servers = targets });
            if ((int)res.StatusCode == 429) { credError = TooManyAttempts; return; }
            var results = res.IsSuccessStatusCode ? await res.Content.ReadFromJsonAsync<List<SiteConnectResultDto>>() : null;
            if (results is null) { credError = "Could not reach iPop, try again."; return; }
            lastConnect = results.ToDictionary(r => r.Server);
            foreach (var r in results.Where(r => r.Status == "connected")) await FileStateService.ClearPersistedServerAsync(JS, r.Server);
            await LoadSiteCredentials();
            var signedIn = results.Where(r => r.Status == "connected").Select(r => SiteLabel(r.Server)).ToList();
            // Sites this attempt failed on say why from the attempt itself (a typo doesn't change their stored
            // status); untried sites keep their own state.
            var broken = Servers.Select(s => (s.Id, View: lastConnect.TryGetValue(s.Id, out var r) && r.Status != "connected"
                    ? NasSiteView.For(NasSiteView.KeyForCode(r.Code), SiteLabel(s.Id), null)
                    : SiteView(s.Id)))
                .Where(x => x.View.IsProblem).Select(x => (SiteLabel(x.Id), x.View)).ToList();
            credResult = NasSiteView.Result(signedIn, broken, Servers.Length, credUser.Trim());
            if (signedIn.Count == 0) return;
            credPass = ""; credFormMode = false;
            await Reload(bypassCache: true);
        }
        finally { credBusy = false; StateHasChanged(); }
    }

    private async Task LoadSiteCredentials()
    {
        var listTask = Auth.GetAsync<List<CredentialStatusDto>>("/api/files/credentials");
        var statusTask = LoadSiteStates();
        var list = await listTask;
        if (list is not null) { siteCreds = list.Where(c => c.Server is not null).ToDictionary(c => c.Server!); siteCredsLoaded = true; }
        await statusTask;
        UpdateSiteSubtitle();
    }

    /// Live per-site status (BIGIS #55 F): reading it never signs in to a NAS.
    private async Task LoadSiteStates()
    {
        var states = await Auth.GetAsync<List<SiteStatusDto>>("/api/files/status");
        if (states is not null) siteStates = states.ToDictionary(s => s.Server);
    }

    private const string TooManyAttempts = "Too many sign-in attempts. Wait a few minutes, then try again.";

    private static async Task<string> CredentialErrorAsync(HttpResponseMessage res)
    {
        if ((int)res.StatusCode == 429) return TooManyAttempts;
        FileErrorDto? body = null;
        try { body = await res.Content.ReadFromJsonAsync<FileErrorDto>(); } catch { /* proxy page, empty body */ }
        return FileSiteText.CredentialError(body?.Reason);
    }

    /// After a failed load: refresh the live status so the sidebar and centre name the cause (B3/B4).
    private async Task<string?> RecordSiteFailureAsync(string site)
    {
        await LoadSiteStates();
        UpdateSiteSubtitle();
        return SiteView(site).IsProblem ? null : "The NAS answered with an error. Try again.";
    }

    private async Task ClearCredential()
    {
        await Auth.SendAsync(HttpMethod.Delete, $"/api/files/credential?server={credServer}", null);
        showCred = false;
        await FileStateService.ClearPersistedServerAsync(JS, credServer);
        await LoadSiteCredentials();
        await Reload(bypassCache: true);
    }
}
