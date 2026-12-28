using Microsoft.JSInterop;
namespace IPop.Web.Pages;

public partial class Calendar
{
    internal bool phoneOptions, phoneGrid, phoneChromeHidden, monthPicker, phoneInvites;
    internal async Task SyncPhoneCalendar()
    {
        var hide = Phone.IsPhone && drawerOpen;
        if (hide == phoneChromeHidden) return;
        phoneChromeHidden = hide;
        await JS.InvokeVoidAsync("ipop.mobile.hideTabbar", hide);
    }
    internal void PhoneChanged() => _ = InvokeAsync(StateHasChanged);
    internal async Task PhonePickDay(DateTime day) { anchor = day.Date; miniMonth = new(anchor.Year, anchor.Month, 1); await EnsureLoadedAsync(); }
    internal async Task PhoneShiftWeek(int direction) { anchor = anchor.AddDays(direction * 7); miniMonth = new(anchor.Year, anchor.Month, 1); await EnsureLoadedAsync(); }
    internal async Task PhoneView(string mode) { phoneOptions = false; phoneGrid = mode is "day" or "month"; await SetViewAsync(mode); }
    internal void PhoneDrawerChanged(bool open) { if (!open) CloseDrawer(); }
}
