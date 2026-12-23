using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace IPop.Web.Components.Notifications;

/// The settings read and save themselves; the desktop and the phone markup inherit this.
public abstract class NotificationFocusBase : ComponentBase, IDisposable
{
    protected const string ImportantText = "Pop-ups only for URGENT, SIGN, mentions, meeting invitations and calls. The rest waits here, with a summary at 08:00 and 13:00.";
    protected const string HiddenText = "Pop-ups show the app and the sender, not the text. Emergency messages always show in full.";
    protected const string SenderNote = "Their URGENT mail does not count as urgent for you. To add someone, open an URGENT mail and choose “Don’t treat as urgent from this sender”.";
    private const string RulesUrl = "/api/notifications/v1/sender-rules";

    [Inject] private AuthState Auth { get; set; } = default!;
    [Inject] protected NotificationState Notifs { get; set; } = default!;
    [Inject] private ToastService Toasts { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;

    protected sealed record Sender(Guid UserId, string Name, string? Department);
    protected List<Sender>? senders;
    protected bool failed;
    protected bool saving;

    protected bool ImportantOnly => Notifs.Focus?.ImportantOnly == true;

    protected override async Task OnInitializedAsync()
    {
        Notifs.FocusChanged += OnFocusChanged;
        await Task.WhenAll(Notifs.LoadFocusAsync(), LoadSenders());
    }

    /// A sender added or removed elsewhere arrives as the same signal as a changed switch.
    private void OnFocusChanged() => _ = InvokeAsync(async () => { await LoadSenders(); StateHasChanged(); });

    protected async Task LoadSenders()
    {
        try
        {
            var res = await Auth.GetResultAsync<List<Sender>>(RulesUrl);
            failed = !res.IsOk;
            if (res.IsOk) senders = res.Value ?? [];
        }
        catch { failed = true; }
    }

    protected Task ToggleImportant() => Save(() => Notifs.SaveImportantOnlyAsync(!ImportantOnly));
    protected Task ToggleHide() => Save(() => Notifs.SaveHideContentAsync(Notifs.Focus?.HideContent != true));

    private async Task Save(Func<Task<bool>> save)
    {
        if (saving) return;
        saving = true;
        if (!await save()) Toasts.Show("Couldn’t save that setting.", ToastKind.Error);
        saving = false;
    }

    private async Task<bool> SendRule(HttpMethod method, Guid sender)
    {
        try
        {
            using var res = await Auth.SendAsync(method, $"{RulesUrl}/{sender}", null);
            return res.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    protected async Task Remove(Sender sender)
    {
        if (!await SendRule(HttpMethod.Delete, sender.UserId))
        {
            Toasts.Show("Couldn’t change this sender.", ToastKind.Error);
            return;
        }
        senders?.RemoveAll(s => s.UserId == sender.UserId);
        Toasts.ShowUndo($"URGENT mail from {IPop.Application.PersonName.First(sender.Name)} counts again", () => InvokeAsync(async () =>
        {
            if (!await SendRule(HttpMethod.Put, sender.UserId)) Toasts.Show("Couldn’t undo that.", ToastKind.Error);
            await LoadSenders();
            StateHasChanged();
        }), icon: "shield-check");
    }

    protected override async Task OnAfterRenderAsync(bool firstRender) => await JS.InvokeVoidAsync("ipop.icons");

    public void Dispose() => Notifs.FocusChanged -= OnFocusChanged;
}
