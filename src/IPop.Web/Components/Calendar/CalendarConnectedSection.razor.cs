using System.Net.Http.Json;
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace IPop.Web.Components.Calendar;

/// State and actions of the Connected calendars section (#110). Every change calls the API at once and then
/// <see cref="Changed"/>, so the page reloads its rail rows and feed.
public partial class CalendarConnectedSection
{
    [Inject] private AuthState Auth { get; set; } = default!;
    [Inject] private ToastService Toasts { get; set; } = default!;
    [Inject] private ConfirmService Confirm { get; set; } = default!;
    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;

    /// Fired after an account was connected, changed, synced or disconnected.
    [Parameter] public EventCallback Changed { get; set; }
    /// Fired after every reload: true when an account, a calendar or the holiday calendars need the user's attention (the tab's orange dot).
    [Parameter] public EventCallback<bool> AttentionChanged { get; set; }

    private record Problem(string? Code, string? Message);
    private record StartDto(string Url);

    private ExtAccountsInfo? info;
    private bool loadFailed, busy, formOpen, chooserOpen;
    private string? formEmail;
    private Guid? syncing;

    protected override async Task OnInitializedAsync()
    {
        keepBoth = ExternalCalendarText.ParseKeepBoth(await Auth.GetUserSettingAsync(ExternalCalendarText.KeepBothKey));
        await LoadAsync();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender) => await JS.InvokeVoidAsync("ipop.icons");

    private async Task LoadAsync()
    {
        try { info = await Auth.GetAsync<ExtAccountsInfo>("/api/calendar/external/accounts"); loadFailed = info is null; }
        catch { loadFailed = true; }
        await AttentionChanged.InvokeAsync(ExternalCalendarText.NeedsAttention(info, keepBoth));
    }

    private void ToggleChooser() => chooserOpen = !chooserOpen;
    private void CloseChooser() => chooserOpen = false;

    private void ChooseMdaemon()
    {
        if (info is { MdaemonConfigured: false }) { Toasts.Show("MDaemon is not configured by the administrator yet.", ToastKind.Info); return; }
        chooserOpen = false;
        OpenForm(null);
    }

    private async Task ChooseGoogleAsync()
    {
        if (info is { GoogleConfigured: false }) { Toasts.Show("Google Calendar is not configured by the administrator yet", ToastKind.Info); return; }
        chooserOpen = false;
        await ConnectGoogleAsync();
    }

    /// "14 events" (or what a calendar says instead of a count).
    private static string Meta(ExtAccountInfo a, ExtCalendarInfo c) =>
        a.IsInvalid || !c.Selected ? "Not syncing" : c.Status == "pending" ? "Waiting for the first sync" : ExternalCalendarText.EventCount(c.Count);

    private static RenderFragment Status(ExtAccountInfo a, ExtCalendarInfo c) => b =>
    {
        var (css, text) = a.IsInvalid ? ("off", "Paused") : !c.Selected ? ("off", "Off") : c.Status switch
        {
            "pending" => ("wait", "Pending"),
            "failed" => ("fail", c.Error is { Length: > 0 } why ? $"Failed · {why}" : "Failed"),
            _ => ("ok", "Synced"),
        };
        b.OpenElement(0, "span");
        b.AddAttribute(1, "class", "s " + css);
        if (css == "fail")
        {
            b.OpenElement(2, "i"); b.AddAttribute(3, "data-lucide", "triangle-alert"); b.AddAttribute(4, "aria-hidden", "true"); b.CloseElement();
            b.OpenElement(5, "span"); b.AddAttribute(6, "title", text); b.AddContent(7, text); b.CloseElement();
        }
        else b.AddContent(8, text);
        b.CloseElement();
    };

    private static string InvalidReason(ExtAccountInfo a) => a.Provider == "google" ? "Token expired" : "App Password rejected";

    private void OpenForm(string? email) { formEmail = email; formOpen = true; }
    private void CloseForm() { formOpen = false; formEmail = null; }

    private async Task OnMdaemonConnectedAsync(ExtAccountInfo? account)
    {
        CloseForm();
        Toasts.Show("MDaemon connected. Your calendar is in iPop now.", ToastKind.Success);
        await LoadAsync();
        await Changed.InvokeAsync();
    }

    private async Task ReconnectAsync(ExtAccountInfo a)
    {
        if (a.Provider == "google") await ConnectGoogleAsync();
        else OpenForm(a.AccountEmail);
    }

    private async Task ConnectGoogleAsync()
    {
        if (info is { GoogleConfigured: false })
        {
            Toasts.Show("Google Calendar is not configured by the administrator yet", ToastKind.Info);
            return;
        }
        busy = true;
        try
        {
            var res = await Auth.SendAsync(HttpMethod.Get, "/api/calendar/connect/google/start");
            if (res.IsSuccessStatusCode && await res.Content.ReadFromJsonAsync<StartDto>() is { } start
                && start.Url.StartsWith("https://accounts.google.com/", StringComparison.Ordinal))
            {
                Nav.NavigateTo(start.Url, forceLoad: true);
                return;
            }
            Toasts.Show(await MessageAsync(res) ?? "Couldn't start Google sign-in. Try again.", ToastKind.Error);
        }
        catch { Toasts.Show("Couldn't reach iPop. Check your connection.", ToastKind.Error); }
        finally { busy = false; }
    }

    private List<string> keepBoth = [];

    private Task ToggleCalendarAsync(ExtAccountInfo a, ExtCalendarInfo c)
    {
        var ids = a.Calendars.Where(x => x.Id == c.Id ? !x.Selected : x.Selected).Select(x => x.Id).ToList();
        return PatchAsync(a, new { selectedCalendarIds = ids }, c.Selected ? $"Sync is off for {c.Name}" : $"Sync is on for {c.Name}");
    }

    private Task SetPrivateAsync(ExtAccountInfo a, bool value) =>
        PatchAsync(a, new { defaultPrivate = value }, value ? $"{a.ProviderLabel} events are Private" : $"{a.ProviderLabel} events follow your sharing settings");

    private async Task PatchAsync(ExtAccountInfo a, object body, string done)
    {
        if (busy) return;
        busy = true;
        try
        {
            var res = await Auth.SendAsync(HttpMethod.Patch, $"/api/calendar/external/accounts/{a.Id}", body);
            if (!res.IsSuccessStatusCode) { Toasts.Show(await MessageAsync(res) ?? "Couldn't save. Try again.", ToastKind.Error); return; }
            Toasts.Show(done, ToastKind.Success);
            await LoadAsync();
            await Changed.InvokeAsync();
        }
        catch { Toasts.Show("Couldn't reach iPop. Check your connection.", ToastKind.Error); }
        finally { busy = false; }
    }

    private async Task SyncNowAsync(ExtAccountInfo a)
    {
        syncing = a.Id;
        try
        {
            var res = await Auth.SendAsync(HttpMethod.Post, $"/api/calendar/external/accounts/{a.Id}/sync");
            if (!res.IsSuccessStatusCode) Toasts.Show(await MessageAsync(res) ?? "Couldn't sync. Try again.", ToastKind.Error);
            await LoadAsync();
            await Changed.InvokeAsync();
        }
        catch { Toasts.Show("Couldn't reach iPop. Check your connection.", ToastKind.Error); }
        finally { syncing = null; }
    }

    private async Task DisconnectAsync(ExtAccountInfo a)
    {
        if (!await Confirm.AskAsync($"Disconnect {a.ProviderLabel}?",
            $"{a.AccountEmail} stops syncing and its events are removed from iPop. Nothing changes in {a.ProviderLabel}.", "Disconnect")) return;
        busy = true;
        try
        {
            var res = await Auth.SendAsync(HttpMethod.Delete, $"/api/calendar/external/accounts/{a.Id}");
            if (!res.IsSuccessStatusCode) { Toasts.Show(await MessageAsync(res) ?? "Couldn't disconnect. Try again.", ToastKind.Error); return; }
            Toasts.Show($"{a.ProviderLabel} disconnected", ToastKind.Success);
            await LoadAsync();
            await Changed.InvokeAsync();
        }
        catch { Toasts.Show("Couldn't reach iPop. Check your connection.", ToastKind.Error); }
        finally { busy = false; }
    }

    private static async Task<string?> MessageAsync(HttpResponseMessage res)
    {
        try { return (await res.Content.ReadFromJsonAsync<Problem>())?.Message; } catch { return null; }
    }
}
