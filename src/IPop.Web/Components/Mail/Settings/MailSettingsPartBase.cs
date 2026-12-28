using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace IPop.Web.Components.Mail.Settings;

/// What every part of the Mail settings panel needs: the services, a Loading flag and the lucide icon pass after each render.
public abstract class MailSettingsPartBase : ComponentBase
{
    [Inject] protected IJSRuntime JS { get; set; } = default!;
    [Inject] protected AuthState Auth { get; set; } = default!;
    [Inject] protected ToastService Toasts { get; set; } = default!;
    [Inject] protected ConfirmService Confirm { get; set; } = default!;

    protected bool Loading = true;
    protected bool Busy;

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        try { await JS.InvokeVoidAsync("ipop.icons"); } catch (JSException) { } catch (InvalidOperationException) { }
    }

    /// Runs the part's loader once; a failed read shows a toast and leaves the empty state instead of throwing.
    protected async Task LoadAsync(Func<Task> load, string failure)
    {
        Loading = true;
        try { await load(); }
        catch (Exception ex) when (ex is not OperationCanceledException) { Toasts.Show(failure, ToastKind.Error); }
        Loading = false;
    }
}
