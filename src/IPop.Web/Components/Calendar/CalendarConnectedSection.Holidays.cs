using IPop.Web.Models;
using IPop.Web.Services;

namespace IPop.Web.Components.Calendar;

/// Two holiday calendars on at once (Google "Holidays in Indonesia" + "Hari libur di Indonesia"): "Keep one" asks which to keep inline and
/// turns the others off with the normal calendar switch (PATCH), "Keep both" remembers that choice in the user's settings.
public partial class CalendarConnectedSection
{
    private Guid? pickAccount;
    private string? pickChoice;

    private void StartKeepOne(ExtAccountInfo a, List<ExtCalendarInfo> dups) { pickAccount = a.Id; pickChoice = dups[0].Id; }
    private void CancelKeepOne() { pickAccount = null; pickChoice = null; }

    private async Task KeepOneAsync(ExtAccountInfo a, List<ExtCalendarInfo> dups)
    {
        if (dups.FirstOrDefault(d => d.Id == pickChoice) is not { } keep) return;
        var drop = dups.Where(d => d.Id != keep.Id).Select(d => d.Id).ToHashSet();
        var ids = a.Calendars.Where(c => c.Selected && !drop.Contains(c.Id)).Select(c => c.Id).ToList();
        CancelKeepOne();
        await PatchAsync(a, new { selectedCalendarIds = ids }, $"Keeping {keep.Name}. The other holiday calendar stopped syncing.");
    }

    private async Task KeepBothAsync(ExtAccountInfo a, List<ExtCalendarInfo> dups)
    {
        var key = ExternalCalendarText.HolidayPairKey(a.Id, dups);
        if (!keepBoth.Contains(key)) keepBoth.Add(key);
        await Auth.SetUserSettingAsync(ExternalCalendarText.KeepBothKey, System.Text.Json.JsonSerializer.Serialize(keepBoth));
        Toasts.Show("Both holiday calendars stay on.", ToastKind.Success);
        await AttentionChanged.InvokeAsync(ExternalCalendarText.NeedsAttention(info, keepBoth));
    }

    private static string HolidayNames(List<ExtCalendarInfo> dups) =>
        dups.Count == 2 ? $"{dups[0].Name} and {dups[1].Name}" : string.Join(", ", dups.Take(dups.Count - 1).Select(d => d.Name)) + " and " + dups[^1].Name;

    private static string HolidayLanguage(ExtCalendarInfo c) =>
        c.Name.TrimStart().StartsWith("Hari libur", StringComparison.OrdinalIgnoreCase) || c.Name.TrimStart().StartsWith("Libur", StringComparison.OrdinalIgnoreCase)
            ? "Names in Indonesian" : "Names in English";
}
