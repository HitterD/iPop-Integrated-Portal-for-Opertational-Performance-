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
    private async Task SaveCredential()
    {
        credError = null;
        if (credAllSites) { await ConnectAllSites(); return; }
        credBusy = true;
        try
        {
            var res = await Auth.SendAsync(HttpMethod.Put, "/api/files/credential", new { server = credServer, username = credUser, password = credPass });
            if (!res.IsSuccessStatusCode) { credError = await CredentialErrorAsync(res); return; }
            showCred = false; credUser = ""; credPass = "";
            await LoadSiteCredentials();
            if (server != credServer) await SwitchServer(credServer); else await Reload(bypassCache: true);
        }
        finally { credBusy = false; StateHasChanged(); }
    }

    private async Task ConnectAllSites()
    {
        credBusy = true; lastConnect.Clear(); StateHasChanged();
        try
        {
            var res = await Auth.SendAsync(HttpMethod.Put, "/api/files/credential/all", new { username = credUser, password = credPass });
            if ((int)res.StatusCode == 429) { credError = TooManyAttempts; return; }
            var results = res.IsSuccessStatusCode ? await res.Content.ReadFromJsonAsync<List<SiteConnectResultDto>>() : null;
            if (results is null) { credError = "Could not reach iPop, try again."; return; }
            lastConnect = results.ToDictionary(r => r.Server);
            await LoadSiteCredentials();
            if (results.All(r => r.Status != "connected"))
            {
                // Say why when every site failed for the same reason (all blocked, all expired, …).
                var codes = results.Select(r => r.Code).Distinct().ToList();
                credError = codes.Count == 1 && codes[0] is { } only && only != "bad_credentials"
                    ? FileSiteText.CredentialError(only) : "No site accepted these credentials.";
                return;
            }
            credPass = "";
            // Everything connected: close. Partial: keep the drawer open so the per-site list shows
            // which sites still need their own sign-in.
            if (results.All(r => r.Status == "connected")) { showCred = false; credUser = ""; }
            await Reload(bypassCache: true);
        }
        finally { credBusy = false; StateHasChanged(); }
    }

    private async Task LoadSiteCredentials()
    {
        var listTask = Auth.GetAsync<List<CredentialStatusDto>>("/api/files/credentials");
        var statusTask = LoadSiteStates();
        var list = await listTask;
        if (list is not null) siteCreds = list.Where(c => c.Server is not null).ToDictionary(c => c.Server!);
        await statusTask;
    }

    /// Live per-site status (BIGIS #55 F): reading it never signs in to a NAS.
    private async Task LoadSiteStates()
    {
        var states = await Auth.GetAsync<List<SiteStatusDto>>("/api/files/status");
        if (states is not null) siteStates = states.ToDictionary(s => s.Server);
    }

    private (string Css, string Text) SiteStatus(string id) =>
        FileSiteText.SiteLine(lastConnect.GetValueOrDefault(id), siteCreds.GetValueOrDefault(id), siteStates.GetValueOrDefault(id));

    private const string TooManyAttempts = "Too many sign-in attempts. Wait a few minutes, then try again.";

    private static async Task<string> CredentialErrorAsync(HttpResponseMessage res)
    {
        if ((int)res.StatusCode == 429) return TooManyAttempts;
        FileErrorDto? body = null;
        try { body = await res.Content.ReadFromJsonAsync<FileErrorDto>(); } catch { /* proxy page, empty body */ }
        return FileSiteText.CredentialError(body?.Reason);
    }

    /// After a failed load: refresh this site's live status and keep the cause, so the page can say why
    /// (B4) and the sidebar stops saying "Loading…" (B3).
    private async Task<string> RecordSiteFailureAsync(string site)
    {
        await LoadSiteStates();
        var status = siteStates.GetValueOrDefault(site);
        siteShareErrors[site] = FileSiteText.FailureCode(status) ?? "unreachable";
        return FileSiteText.LoadErrorDetail(status);
    }

    private async Task ClearCredential()
    {
        await Auth.SendAsync(HttpMethod.Delete, $"/api/files/credential?server={credServer}", null);
        showCred = false;
        await LoadSiteCredentials();
        await Reload(bypassCache: true);
    }
}
