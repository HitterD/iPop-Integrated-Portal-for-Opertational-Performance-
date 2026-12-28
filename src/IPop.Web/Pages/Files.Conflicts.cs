// Files page — name conflicts for move, copy, drag-and-drop and put back (audit item 62, B-4/B-5).
//
// Part of the Files partial class. _Imports.razor only reaches .razor files, so usings are
// restated in each part.
using System.Net.Http.Json;
using IPop.Web.Components.Files;
using IPop.Web.Services;

namespace IPop.Web.Pages;

public partial class Files
{
    private ConflictPrompt? conflictPrompt;
    private TaskCompletionSource<ConflictDecision>? conflictAnswer;

    /// <summary>Shows the conflict dialog and waits for the answer; one at a time.</summary>
    private Task<ConflictDecision> AskConflict(ConflictPrompt prompt)
    {
        conflictAnswer?.TrySetResult(new ConflictDecision(ConflictChoice.Stop, false));
        conflictAnswer = new TaskCompletionSource<ConflictDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        conflictPrompt = prompt;
        StateHasChanged();
        return conflictAnswer.Task;
    }

    private void OnConflictDecision(ConflictDecision decision)
    {
        var waiting = conflictAnswer;
        conflictAnswer = null;
        conflictPrompt = null;
        waiting?.TrySetResult(decision);
        StateHasChanged();
    }

    /// <summary>Last folder name of a path, as the dialog calls the destination ("2026"); the share name for a share root.</summary>
    private static string DestLabel(string path)
    {
        var p = path.TrimEnd('/');
        return p.Length == 0 ? "this folder" : p[(p.LastIndexOf('/') + 1)..];
    }

    private async Task<List<ConflictDto>?> CheckConflictsAsync(string site, IReadOnlyList<string> paths, string? destDir, bool move, bool namesOnly = false)
    {
        HttpResponseMessage res;
        try { res = await Auth.SendAsync(HttpMethod.Post, "/api/files/conflicts", new { server = site, paths, destDir, move, restore = destDir is null, namesOnly }); }
        catch (HttpRequestException) { throw new FilesCheckException("Could not check for files with the same name. Nothing was changed."); }
        if (!res.IsSuccessStatusCode)
            throw new FilesCheckException(await ErrorTextAsync(res, "Could not check for files with the same name. Nothing was changed."));
        return (await res.Content.ReadFromJsonAsync<ConflictsResponse>())?.Conflicts ?? [];
    }

    private async Task<List<SynoItemDto>?> ListForMergeAsync(string path)
    {
        var url = path.Contains("/#recycle", StringComparison.OrdinalIgnoreCase)
            ? $"/api/files/recycle?server={server}&path={Uri.EscapeDataString(path)}"
            : $"/api/files?server={server}&path={Uri.EscapeDataString(path)}";
        return await Auth.GetAsync<List<SynoItemDto>>(url);
    }

    private sealed record Placed(List<string> Paths, int Skipped)
    {
        public string Text(string did) => $"{Paths.Count} item{(Paths.Count == 1 ? "" : "s")} {did}." + (Skipped > 0 ? $" {Skipped} skipped." : "");
    }

    /// <summary>
    /// Decides every name clash (asking the user), then moves/copies/puts back. Returns what was placed,
    /// or null when nothing happened (stopped, check failed, or the NAS refused).
    /// </summary>
    private async Task<Placed?> PlaceWithConflictsAsync(ConflictVerb verb, IReadOnlyList<string> paths, string? destDir)
    {
        PlacementPlan plan;
        try
        {
            var flow = new FileConflictFlow((p, dest, move) => CheckConflictsAsync(server, p, dest, move), ListForMergeAsync, AskConflict);
            plan = await flow.PlanAsync(verb, paths, destDir, destDir is null ? "" : DestLabel(destDir));
        }
        catch (FilesCheckException ex) { Toasts.Show(ex.Message, ToastKind.Error); return null; }
        catch (InvalidOperationException ex) { Toasts.Show(ex.Message, ToastKind.Error); return null; }
        if (plan.Stopped) return null;

        var batches = plan.Batches.Where(b => b.Paths.Count > 0).ToList();
        if (batches.Count == 0)
        {
            Toasts.ShowDetailed("Nothing changed", plan.Skipped > 0 ? "You skipped every item." : "There was nothing to do.", ToastKind.Info, "info");
            return new Placed([], plan.Skipped);
        }
        for (var i = 0; i < batches.Count; i++)
        {
            var b = batches[i];
            var last = i == batches.Count - 1;
            var url = verb == ConflictVerb.Copy ? "/api/files/copy" : b.DestDir is null ? "/api/files/recycle/restore" : "/api/files/move";
            var res = await Auth.SendAsync(HttpMethod.Post, url, new
            {
                server, paths = b.Paths, destDir = b.DestDir, replace = b.Replace, keepBoth = b.KeepBoth, replaceWithoutBin = b.ReplaceWithoutBin,
                cleanupEmpty = last && verb != ConflictVerb.Copy ? plan.CleanupEmpty : null,
            });
            if (!res.IsSuccessStatusCode)
            {
                Toasts.Show(await ErrorTextAsync(res, "The NAS could not finish this. Some items may already have moved."), ToastKind.Error);
                await Reload(bypassCache: true);
                return null;
            }
        }
        return new Placed(batches.SelectMany(b => b.Paths).ToList(), plan.Skipped);
    }
}
