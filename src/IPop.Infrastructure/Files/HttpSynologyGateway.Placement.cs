using System.Text.Json;
using IPop.Application.Files;

namespace IPop.Infrastructure.Files;

// Calls the conflict, restore and Recycle Bin flows need (audit item 62, B-4/B-5/B-9).
public partial class HttpSynologyGateway
{
    /// How long a request waits for a copy/move task. The browser gives up on /api/files after 90 s, so a longer job
    /// is left running on the NAS and the call throws <see cref="StillRunning"/>: it is never reported as done.
    public const int StillRunning = 9001;
    internal static TimeSpan CopyMoveWait = TimeSpan.FromSeconds(60); // not readonly: a test shortens it
    private static readonly TimeSpan CopyMovePoll = TimeSpan.FromMilliseconds(400);

    /// <summary>A JSON list, the form DSM's own web UI sends: a name with a comma in it stays one path.</summary>
    internal static string PathList(IEnumerable<string> paths) => JsonSerializer.Serialize(paths);

    public async Task CopyMoveAndWaitAsync(string server, string sid, IEnumerable<string> paths, string destDir, bool removeSrc, bool overwrite, CancellationToken ct)
    {
        var url = $"{BaseFor(server)}/webapi/entry.cgi?api=SYNO.FileStation.CopyMove&version=3&method=start"
            + $"&path={Uri.EscapeDataString(PathList(paths))}&dest_folder_path={Uri.EscapeDataString(destDir)}"
            + $"&remove_src={removeSrc.ToString().ToLowerInvariant()}&overwrite={overwrite.ToString().ToLowerInvariant()}&_sid={Uri.EscapeDataString(sid)}";
        var started = await GetCheckedAsync(url, ct);
        var taskId = JsonSerializer.Deserialize<TaskStartResp>(started, _jsonOpts)?.Data?.TaskId;
        if (string.IsNullOrEmpty(taskId)) return; // an older DSM that finishes inside the call

        var statusUrl = $"{BaseFor(server)}/webapi/entry.cgi?api=SYNO.FileStation.CopyMove&version=3&method=status"
            + $"&taskid={Uri.EscapeDataString(taskId)}&_sid={Uri.EscapeDataString(sid)}";
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(CopyMoveWait);
        try
        {
            while (true)
            {
                var data = JsonSerializer.Deserialize<TaskStatusResp>(await GetCheckedAsync(statusUrl, budget.Token), _jsonOpts)?.Data;
                if (data?.Errors is { Count: > 0 } errors)
                    throw new SynoException($"Synology error {errors[0].Code}", errors[0].Code);
                if (data?.Finished == true) return;
                await Task.Delay(CopyMovePoll, budget.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The job continues on the NAS, but nobody has confirmed it finished: say so instead of "done".
            throw new SynoException("The NAS is still working on this. It keeps going in the background: check the folder in a minute before trying again.", StillRunning);
        }
    }

    public async Task EnsureFolderAsync(string server, string sid, string folderPath, CancellationToken ct)
    {
        var path = folderPath.TrimEnd('/');
        var slash = path.LastIndexOf('/');
        if (slash <= 0) return; // a share root, or nothing: not ours to create
        var url = $"{BaseFor(server)}/webapi/entry.cgi?api=SYNO.FileStation.CreateFolder&version=2&method=create"
            + $"&folder_path={Uri.EscapeDataString(path[..slash])}&name={Uri.EscapeDataString(path[(slash + 1)..])}&force_parent=true&_sid={Uri.EscapeDataString(sid)}";
        await GetCheckedAsync(url, ct);
    }

    public async Task DeleteManyAsync(string server, string sid, IReadOnlyList<string> paths, CancellationToken ct)
    {
        if (paths.Count == 0) return;
        var url = $"{BaseFor(server)}/webapi/entry.cgi?api=SYNO.FileStation.Delete&version=2&method=delete"
            + $"&path={Uri.EscapeDataString(PathList(paths))}&_sid={Uri.EscapeDataString(sid)}";
        await GetCheckedAsync(url, ct);
    }

    private record TaskStartResp(bool Success, TaskStartData? Data);
    private record TaskStartData([property: System.Text.Json.Serialization.JsonPropertyName("taskid")] string? TaskId);
    private record TaskStatusResp(bool Success, TaskStatusData? Data);
    private record TaskStatusData(bool Finished, List<TaskError>? Errors);
    private record TaskError([property: System.Text.Json.Serialization.JsonPropertyName("code")] int Code);
}
