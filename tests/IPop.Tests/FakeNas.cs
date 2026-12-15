using System.Text;
using IPop.Application.Files;
using IPop.Infrastructure.Files;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace IPop.Tests;

/// An in-memory DSM for the Files conflict tests: a tree per share, a Recycle Bin on shares that have a
/// "#recycle" folder, and the older DSM behaviour where a copy/move onto a taken name is skipped without an error.
internal sealed class FakeNas : ISynologyGateway
{
    private sealed record Node(bool IsDir, string Content, long Mtime);

    private readonly Dictionary<string, Node> _nodes = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Calls { get; } = [];
    public int DeleteManyCalls { get; private set; }
    public HashSet<string> FailDelete { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> FailDownload { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, Exception> DownloadThrows { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// Shares whose "#recycle" folder is still there but whose bin is switched off: a delete there is permanent.
    public HashSet<string> BinOff { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// Deletes of anything but the bin probe do not reach the bin (the bin answers "yes" to the probe, then loses files).
    public bool BinLosesRealFiles { get; set; }
    /// Runs just before a copy/move touches the tree: a test uses it to create a file "meanwhile" (a racer).
    public Action<string, IReadOnlyList<string>>? BeforeCopyMove { get; set; }
    /// After the copy/move ran, throw "still running" for this destination (DSM's job outlived the wait).
    public Func<string, bool>? StillRunningFor { get; set; }
    /// Shares where an ordinary user may not create anything at the share root (only inside sub-folders).
    public HashSet<string> NoCreateAtRoot { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int ProbeCount => Calls.Count(c => c.StartsWith("ensure") && c.Contains(".ipop-bin-probe"));
    public HashSet<string> FailRename { get; } = new(StringComparer.OrdinalIgnoreCase);

    public FakeNas Share(string name, bool bin = false)
    {
        _nodes["/" + name] = new Node(true, "", 0);
        if (bin) _nodes[$"/{name}/#recycle"] = new Node(true, "", 0);
        return this;
    }

    public FakeNas Dir(string path) { MakeDirs(path); return this; }

    public FakeNas File(string path, string content = "x", long mtime = 1000)
    {
        MakeDirs(FilePaths.ParentOf(path));
        _nodes[FilePaths.Normalize(path)] = new Node(false, content, mtime);
        return this;
    }

    public bool Exists(string path) => _nodes.ContainsKey(FilePaths.Normalize(path));
    public string Text(string path) => _nodes[FilePaths.Normalize(path)].Content;
    public IEnumerable<string> Under(string folder) => _nodes.Keys.Where(k => FilePaths.IsSameOrUnder(k, folder) && !FilePaths.SamePath(k, folder)).Order();

    private void MakeDirs(string path)
    {
        var cur = "";
        foreach (var part in FilePaths.Normalize(path).Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            cur += "/" + part;
            if (!_nodes.ContainsKey(cur)) _nodes[cur] = new Node(true, "", 0);
        }
    }

    private static SynoException Missing() => new("No such file or directory", 408);

    private void Remove(string path)
    {
        foreach (var k in _nodes.Keys.Where(k => FilePaths.IsSameOrUnder(k, path)).ToList()) _nodes.Remove(k);
    }

    private void CopyTree(string from, string to)
    {
        foreach (var k in _nodes.Keys.Where(k => FilePaths.IsSameOrUnder(k, from)).ToList())
            _nodes[to + k[FilePaths.Normalize(from).Length..]] = _nodes[k];
    }

    public Task<string> AuthAsync(string server, string username, string password, CancellationToken ct) => Task.FromResult("sid");
    public Task<IReadOnlyList<string>> ListSharesAsync(string server, string sid, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<string>>(_nodes.Keys.Where(k => k.Count(c => c == '/') == 1).ToList());

    public Task<IReadOnlyList<SynoItem>> ListFolderAsync(string server, string sid, string path, CancellationToken ct)
    {
        Calls.Add("list " + path);
        var p = FilePaths.Normalize(path);
        if (!_nodes.TryGetValue(p, out var n) || !n.IsDir) throw Missing();
        var kids = _nodes.Where(kv => FilePaths.SamePath(FilePaths.ParentOf(kv.Key), p) && kv.Key != p)
            .Select(kv => new SynoItem(FilePaths.NameOf(kv.Key), kv.Key, kv.Value.IsDir, kv.Value.Content.Length, kv.Value.Mtime)).ToList();
        return Task.FromResult<IReadOnlyList<SynoItem>>(kids);
    }

    public Task<Stream> DownloadAsync(string server, string sid, string path, CancellationToken ct)
    {
        if (FailDownload.Contains(path)) throw new SynoException("Synology error 105", 105);
        if (DownloadThrows.TryGetValue(path, out var boom)) throw boom;
        if (!_nodes.TryGetValue(FilePaths.Normalize(path), out var n)) throw Missing();
        return Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(n.Content)));
    }

    public Task UploadAsync(string server, string sid, string dir, string filename, Stream content, CancellationToken ct)
        => UploadAsync(server, sid, dir, filename, content, true, ct);

    public Task UploadAsync(string server, string sid, string dir, string filename, Stream content, bool overwrite, CancellationToken ct)
    {
        Calls.Add($"upload {dir}/{filename} overwrite={overwrite}");
        var target = FilePaths.Combine(dir, filename);
        if (_nodes.ContainsKey(target) && !overwrite) throw new SynoException("exists", 414);
        using var reader = new StreamReader(content, Encoding.UTF8, leaveOpen: true);
        File(target, reader.ReadToEnd(), 5000);
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string server, string sid, string path, CancellationToken ct) => DeleteManyAsync(server, sid, [path], ct, single: true);

    public Task DeleteManyAsync(string server, string sid, IReadOnlyList<string> paths, CancellationToken ct) => DeleteManyAsync(server, sid, paths, ct, single: false);

    private Task DeleteManyAsync(string server, string sid, IReadOnlyList<string> paths, CancellationToken ct, bool single)
    {
        if (!single) DeleteManyCalls++;
        foreach (var raw in paths)
        {
            var p = FilePaths.Normalize(raw);
            Calls.Add("delete " + p);
            if (FailDelete.Contains(p)) throw new SynoException("Synology error 407", 407);
            if (!_nodes.ContainsKey(p)) throw Missing();
        }
        foreach (var raw in paths)
        {
            var p = FilePaths.Normalize(raw);
            var share = FilePaths.ShareOf(p);
            var bin = share + "/#recycle";
            var inBin = FilePaths.IsSameOrUnder(p, bin);
            var probe = FilePaths.NameOf(p).StartsWith(".ipop-bin-probe", StringComparison.Ordinal);
            if (_nodes.ContainsKey(bin) && !inBin && !BinOff.Contains(share.TrimStart('/')) && (probe || !BinLosesRealFiles))
            {
                var mirror = bin + p[share.Length..];
                MakeDirs(FilePaths.ParentOf(mirror));
                Remove(mirror);
                CopyTree(p, mirror);
            }
            Remove(p);
        }
        return Task.CompletedTask;
    }

    public Task RenameAsync(string server, string sid, string path, string name, CancellationToken ct)
    {
        Calls.Add($"rename {path} -> {name}");
        if (FailRename.Contains(FilePaths.NameOf(path))) throw new SynoException("Synology error 1100", 1100);
        var p = FilePaths.Normalize(path);
        var to = FilePaths.Combine(FilePaths.ParentOf(p), name);
        if (!_nodes.ContainsKey(p)) throw Missing();
        if (_nodes.ContainsKey(to)) throw new SynoException("exists", 414);
        CopyTree(p, to);
        Remove(p);
        return Task.CompletedTask;
    }

    public Task CreateFolderAsync(string server, string sid, string folderPath, string name, CancellationToken ct)
    {
        MakeDirs(FilePaths.Combine(folderPath, name));
        return Task.CompletedTask;
    }

    public Task EnsureFolderAsync(string server, string sid, string folderPath, CancellationToken ct)
    {
        Calls.Add("ensure " + folderPath);
        if (FilePaths.ParentOf(folderPath) == FilePaths.ShareOf(folderPath) && NoCreateAtRoot.Contains(FilePaths.ShareOf(folderPath).TrimStart('/')))
            throw new SynoException("Synology error 407", 407);
        MakeDirs(folderPath);
        return Task.CompletedTask;
    }

    public Task CopyMoveAsync(string server, string sid, IEnumerable<string> paths, string destDir, bool removeSrc, bool overwrite, CancellationToken ct)
        => CopyMoveAndWaitAsync(server, sid, paths, destDir, removeSrc, overwrite, ct);

    public Task CopyMoveAndWaitAsync(string server, string sid, IEnumerable<string> paths, string destDir, bool removeSrc, bool overwrite, CancellationToken ct)
    {
        var dest = FilePaths.Normalize(destDir);
        paths = paths.ToList();
        Calls.Add($"{(removeSrc ? "move" : "copy")} {string.Join("|", paths)} -> {dest} overwrite={overwrite}");
        BeforeCopyMove?.Invoke(dest, paths.ToList());
        if (!_nodes.TryGetValue(dest, out var d) || !d.IsDir) throw Missing();
        foreach (var raw in paths)
        {
            var src = FilePaths.Normalize(raw);
            if (!_nodes.ContainsKey(src)) throw Missing();
            var target = FilePaths.Combine(dest, FilePaths.NameOf(src));
            if (_nodes.ContainsKey(target) && !overwrite) continue; // older DSM: skipped, no error
            CopyTree(src, target);
            if (removeSrc) Remove(src);
        }
        if (StillRunningFor?.Invoke(dest) == true) throw new SynoException("still running", HttpSynologyGateway.StillRunning);
        return Task.CompletedTask;
    }

    public Task<SynoShareLink> CreateSharingLinkAsync(string server, string sid, string path, string? password, int? expiresInDays, CancellationToken ct)
        => Task.FromResult(new SynoShareLink("l", "u", path, null, false));
    public Task<IReadOnlyList<SynoShareLink>> ListSharingLinksAsync(string server, string sid, CancellationToken ct) => Task.FromResult<IReadOnlyList<SynoShareLink>>([]);
    public Task DeleteSharingLinkAsync(string server, string sid, string id, CancellationToken ct) => Task.CompletedTask;
    public Task<SynoStorageInfo> GetStorageInfoAsync(string server, string sid, CancellationToken ct) => Task.FromResult(new SynoStorageInfo(server, 1, 2, 1));

    /// A signed-in service over this NAS, plus the placement logic on top of it.
    public static (FileAccessService Svc, FilePlacement Place, Guid UserId, TestDb Db) Connect(FakeNas nas, BinProbeCache? cache = null)
    {
        var db = new TestDb();
        var user = db.AddUser("USER1");
        var svc = new FileAccessService(db.Db, nas, new EphemeralDataProtectionProvider(), new ConfigurationBuilder().Build(), NullLogger<FileAccessService>.Instance);
        svc.SetCredentialAsync(user.Id, "spj", "alice", "secret", default).GetAwaiter().GetResult();
        nas.Calls.Clear();
        return (svc, new FilePlacement(svc, cache ?? new BinProbeCache()), user.Id, db); // a fresh cache per test: no state shared between tests
    }
}
