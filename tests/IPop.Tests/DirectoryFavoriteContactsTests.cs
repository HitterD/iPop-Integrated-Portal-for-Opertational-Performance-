using System.Net;
using System.Reflection;
using System.Text.Json;
using IPop.Web.Services;
using Microsoft.JSInterop;
using Xunit;

namespace IPop.Tests;

/// FavoriteContacts (item 230 step B): user-id keyed (favorites?by=id, localStorage v2), with the NIK path
/// kept as compat for call-sites not moved yet and a lossless v1 → v2 cache migration.
public class DirectoryFavoriteContactsTests
{
    private static readonly Guid IdA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid IdB = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
    private static readonly Guid C1 = Guid.Parse("c1c1c1c1-0000-0000-0000-000000000001");
    private static readonly Guid C2 = Guid.Parse("c2c2c2c2-0000-0000-0000-000000000002");

    private sealed class Storage : IJSRuntime
    {
        public Dictionary<string, string> Values { get; } = [];
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, default, args);
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            object? result = null;
            if (identifier == "localStorage.getItem") result = Values.GetValueOrDefault((string)args![0]!);
            if (identifier == "localStorage.setItem") Values[(string)args![0]!] = (string)args[1]!;
            if (identifier == "localStorage.removeItem") Values.Remove((string)args![0]!);
            return ValueTask.FromResult(result is null ? default! : (TValue)result);
        }
    }

    private sealed class Server : HttpMessageHandler
    {
        public string[] Ids = [];
        public string[] Niks = [];
        public bool Down;
        public TaskCompletionSource? Mutation;
        public List<string> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.PathAndQuery;
            Requests.Add($"{request.Method} {path}");
            if (Down) return new(HttpStatusCode.ServiceUnavailable);
            if (request.Method == HttpMethod.Get)
                return Json(path.EndsWith("?by=id") ? Ids : Niks);
            if (Mutation is not null) await Mutation.Task;
            return Json(new { nik = "N-" + path.Split('/').Last(), userId = C2, favorite = request.Method == HttpMethod.Put });
        }
        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body)) };
    }

    private static void Account(AuthState auth, string? nik, Guid? id) => typeof(AuthState).GetProperty(nameof(AuthState.Me))!.SetValue(auth,
        nik is null ? null : new DirectoryEmployeeDto(nik, nik, null, null, null, null, null, null, "", null, null, "off", UserId: id));

    private static (Storage, Server, AuthState, FavoriteContacts) Make()
    {
        var storage = new Storage(); var server = new Server();
        var auth = new AuthState(new HttpClient(server) { BaseAddress = new Uri("https://example.test") }, storage);
        return (storage, server, auth, new FavoriteContacts(storage, auth));
    }

    [Fact]
    public async Task Loads_by_user_id_and_caches_v2_per_account()
    {
        var (storage, server, auth, contacts) = Make();
        server.Ids = [C1.ToString()];
        Account(auth, "A", IdA); await contacts.EnsureLoadedAsync();
        Assert.True(contacts.IsFavorite(C1)); Assert.True(contacts.IsFavorite(C1.ToString().ToUpperInvariant()));
        Assert.Contains("GET /api/directory/favorites?by=id", server.Requests);
        Assert.DoesNotContain("GET /api/directory/favorites", server.Requests);    // no NIK list unless a NIK caller asks

        Account(auth, "B", IdB); Assert.Empty(contacts.All); server.Ids = [C2.ToString()];
        await contacts.EnsureLoadedAsync(); Assert.False(contacts.IsFavorite(C1)); Assert.True(contacts.IsFavorite(C2));
        Assert.Equal(JsonSerializer.Serialize(new[] { C1.ToString() }), storage.Values[$"ipop.directory.favorites.v2.{IdA}"]);
        Assert.Contains($"ipop.directory.favorites.v2.{IdB}", storage.Values.Keys);
        Assert.DoesNotContain(storage.Values.Values, v => v.Contains("\"A\"") || v.Contains("\"B\""));   // no NIK in the v2 cache
        Account(auth, null, null); Assert.Empty(contacts.All);
    }

    [Fact]
    public async Task V1_cache_is_kept_offline_and_replaced_by_v2_once_the_server_answers()
    {
        var (storage, server, auth, contacts) = Make();
        storage.Values["ipop.directory.favorites.v1.A"] = JsonSerializer.Serialize(new[] { "N-1" });
        Account(auth, "A", IdA);

        server.Down = true;
        await contacts.EnsureLoadedAsync();
        Assert.True(contacts.IsFavorite("N-1"));                                     // offline: the old NIK cache still answers
        Assert.Contains("ipop.directory.favorites.v1.A", storage.Values.Keys);      // and is not dropped

        // Next page load, server back.
        var auth2 = new AuthState(new HttpClient(new Server { Ids = [C1.ToString()] }) { BaseAddress = new Uri("https://example.test") }, storage);
        var fresh = new FavoriteContacts(storage, auth2);
        Account(auth2, "A", IdA);
        await fresh.EnsureLoadedAsync();
        Assert.True(fresh.IsFavorite(C1));
        Assert.DoesNotContain("ipop.directory.favorites.v1.A", storage.Values.Keys);
        Assert.Equal(JsonSerializer.Serialize(new[] { C1.ToString() }), storage.Values[$"ipop.directory.favorites.v2.{IdA}"]);
    }

    [Fact]
    public async Task Toggle_by_user_id_sends_the_id_and_notifies_after_the_server()
    {
        var (_, server, auth, contacts) = Make(); Account(auth, "A", IdA);
        server.Mutation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await contacts.EnsureLoadedAsync();
        var changed = 0; contacts.Changed += () => changed++;
        var toggle = contacts.ToggleAsync(C1); Assert.Equal(0, changed);
        server.Mutation.SetResult(); Assert.True(await toggle); Assert.Equal(1, changed);
        Assert.Contains($"PUT /api/directory/favorites/{C1}", server.Requests);
        Assert.True(contacts.IsFavorite(C1));
    }

    [Fact]
    public async Task Nik_callers_still_work_and_keep_the_id_set_in_step()
    {
        var (_, server, auth, contacts) = Make(); Account(auth, "A", IdA);
        server.Niks = ["N-1"];
        await contacts.EnsureLoadedAsync();
        _ = contacts.IsFavorite("N-1");                                             // first NIK ask starts the legacy read
        Assert.True(await contacts.ToggleAsync("N-2"));
        Assert.True(contacts.IsFavorite("N-1"));
        Assert.True(contacts.IsFavorite("N-2"));
        Assert.True(contacts.IsFavorite(C2));                                       // id from the PUT response
        Assert.Contains("PUT /api/directory/favorites/N-2", server.Requests);
    }

    /// Step C: an older server ignores ?by=id and answers NIKs. They must not land in the v2 id cache and the
    /// v1 cache must survive for the next load.
    [Fact]
    public async Task Nik_answer_to_the_id_read_is_not_stored_as_ids_and_keeps_v1()
    {
        var (storage, server, auth, contacts) = Make();
        storage.Values["ipop.directory.favorites.v1.A"] = JsonSerializer.Serialize(new[] { "N-1" });
        server.Ids = ["N-1", "N-2"]; server.Niks = ["N-1", "N-2"];   // an old server answers NIKs on both reads
        Account(auth, "A", IdA);

        await contacts.EnsureLoadedAsync();

        Assert.Empty(contacts.All);
        Assert.DoesNotContain($"ipop.directory.favorites.v2.{IdA}", storage.Values.Keys);
        Assert.Contains("ipop.directory.favorites.v1.A", storage.Values.Keys);
        Assert.True(contacts.IsFavorite("N-1"));                                     // the NIK answer still serves NIK callers
    }

    [Fact]
    public async Task A_stale_v2_cache_holding_niks_is_filtered_to_ids()
    {
        var (storage, server, auth, contacts) = Make();
        storage.Values[$"ipop.directory.favorites.v2.{IdA}"] = JsonSerializer.Serialize(new[] { "N-9", C1.ToString() });
        server.Down = true;
        Account(auth, "A", IdA);
        await contacts.EnsureLoadedAsync();
        Assert.Equal([C1.ToString("D")], contacts.All);
    }

    [Fact]
    public void Split_ids_keeps_only_guids_as_ids()
    {
        var (ids, other) = FavoriteContacts.SplitIds([C1.ToString().ToUpperInvariant(), "90001", "", null, " N-2 "]);
        Assert.Equal([C1.ToString("D")], ids);
        Assert.Equal(["90001", "N-2"], other.Order());
    }
}
