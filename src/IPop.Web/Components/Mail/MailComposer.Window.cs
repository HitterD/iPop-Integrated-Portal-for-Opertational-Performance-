using IPop.Web.Services;
using Microsoft.JSInterop;

namespace IPop.Web.Components.Mail;

/// The New Message window: remembered size (js/mail-window.js), the drag-over file count, and the people chips'
/// department / site details.
public partial class MailComposer
{
    private IEnumerable<MemberSearchRow> AllRecipientRows => toRows.Concat(ccRows).Concat(bccRows);

    /// Binds the resize handle + remembered size, and the "Release to attach N files" count. Both scripts are
    /// optional: a stale cached page without them just keeps the window as it was.
    private async Task BindWindowAsync()
    {
        try
        {
            await JS.InvokeVoidAsync("ipopMailWindow.bind", dropZoneRef);
            await JS.InvokeVoidAsync("ipopMailAttach.bindDropCount", dropZoneRef);
        }
        catch (JSException) { }
    }

    private async Task UnbindWindowAsync()
    {
        try
        {
            await JS.InvokeVoidAsync("ipopMailWindow.unbind", dropZoneRef);
            await JS.InvokeVoidAsync("ipopMailAttach.unbindDropCount", dropZoneRef);
        }
        catch (JSException) { }
    }

    /// A saved draft's recipient as a chip: the user id is the identity, details follow from Directory (HydrateRecipientsAsync).
    private static MemberSearchRow DraftRow(MailRecipient r) => new(r.Nik, r.Name, null, null, r.UserId == Guid.Empty ? null : r.UserId);

    /// A draft, a reply or a forward hands over people by name only: one Directory call fills in department,
    /// site and email so the chips (and same-name people) are told apart.
    private async Task HydrateRecipientsAsync()
    {
        if (!AllRecipientRows.Any(MailRecipientLookup.NeedsLookup)) return;
        var sess = session;
        var filled = await MailRecipientLookup.FillAsync(Auth, AllRecipientRows.ToList());
        if (sess != session) return;
        foreach (var list in new[] { toRows, ccRows, bccRows })
            for (var i = 0; i < list.Count; i++)
                if (filled.FirstOrDefault(f => MailRecipientKey.Same(f, list[i])) is { } f) list[i] = f;
        await InvokeAsync(StateHasChanged);
    }
}
