using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using IPop.Application.Realtime;
using Microsoft.JSInterop;

namespace IPop.Web.Services;

/// <summary>/api/onlyoffice/kept-edits: the edits of an ONLYOFFICE save that did not reach the NAS.</summary>
public record KeptEditDto(Guid Id, string FileName, string Server, string Folder, string Reason, string State,
    DateTime RefusedAt, DateTime ExpiresAt, bool SharedEdit, DateTime? DownloadedAt = null, string? Key = null)
{
    public bool HasCopy => State == "available";
    public string Until => ExpiresAt.ToLocalTime().ToString("d MMMM yyyy", CultureInfo.InvariantCulture);
}

/// <summary>Did the Save this person pressed in ONLYOFFICE reach the NAS? (event documentSave) <c>Key</c>: which document.</summary>
public record DocumentSaveDto(string? Key, bool Saved);

/// <summary>Where the download button is: ready, downloading, done or failed.</summary>
public static class KeptDownload
{
    public const string Ready = "ready", Downloading = "downloading", Done = "done", Failed = "failed";
    public const string FailedText = "The download didn’t finish. Your copy is still available.";
    public static string For(KeptEditDto? item) => item?.DownloadedAt is null ? Ready : Done;
}

public static class KeptEditCopies
{
    private const string Url = "/api/onlyoffice/kept-edits";

    /// <summary>The item, or null with <c>Gone</c> when it does not exist for this person, or not when iPop could not say.</summary>
    public static async Task<(KeptEditDto? Item, bool Gone)> GetAsync(AuthState auth, Guid id)
    {
        try
        {
            using var res = await auth.SendAsync(HttpMethod.Get, $"{Url}/{id:D}");
            return res.IsSuccessStatusCode ? (await res.Content.ReadFromJsonAsync<KeptEditDto>(), false) : (null, res.StatusCode == HttpStatusCode.NotFound);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException) { return (null, false); }
    }

    public static async Task<List<KeptEditDto>> ListAsync(AuthState auth)
    {
        try
        {
            using var res = await auth.SendAsync(HttpMethod.Get, Url);
            return res.IsSuccessStatusCode ? await res.Content.ReadFromJsonAsync<List<KeptEditDto>>() ?? [] : [];
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException) { return []; }
    }

    /// <summary>
    /// Fetches the copy and hands it to the browser. False when it did not arrive in full; the caller then asks for the item
    /// again, because the copy may be gone.
    /// </summary>
    public static async Task<bool> DownloadAsync(AuthState auth, IJSRuntime js, Guid id, string fileName)
    {
        try
        {
            using var res = await auth.SendAsync(HttpMethod.Get, $"{Url}/{id:D}/download");
            if (!res.IsSuccessStatusCode) return false;
            var name = res.Content.Headers.ContentDisposition is { } d ? d.FileNameStar ?? d.FileName?.Trim('"') ?? fileName : fileName;
            using var stream = new DotNetStreamReference(new MemoryStream(await res.Content.ReadAsByteArrayAsync()));
            await using var module = await js.InvokeAsync<IJSObjectReference>("import", FileState.FastModule);
            await module.InvokeVoidAsync("saveStream", stream, name);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or JSException) { return false; }
        // Only so that "Downloaded" is still there after a reload.
        try { using var _ = await auth.SendAsync(HttpMethod.Post, $"{Url}/{id:D}/downloaded"); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
        return true;
    }

    public static IDisposable OnChanged(AuthState auth, Action<KeptEditDto> handler) => auth.On(RealtimeEvents.EditsKept, handler);

    public static IDisposable OnSave(AuthState auth, Action<DocumentSaveDto> handler) => auth.On(RealtimeEvents.DocumentSave, handler);

    public static string Why(string reason) => reason switch
    {
        "account_changed" => "Your NAS account changed before your edits were saved.",
        "signed_out" => "Your NAS account was disconnected before your edits were saved.",
        "no_access" => "Your NAS account can’t change this file, so your edits weren’t saved.",
        _ => "The NAS didn’t accept the file, so your edits weren’t saved.",
    };
}
