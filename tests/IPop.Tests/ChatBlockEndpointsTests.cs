using System.Net;
using System.Net.Http.Json;
using IPop.Core.Entities;
using Xunit;
using static IPop.Tests.ChatNikPrivacyWorld;

namespace IPop.Tests;

/// "Block contact" was removed (owner, 2026-12-28). A tab still running the web app from before that keeps calling these three: opening a private chat
/// reads the list (it must get a list, and an empty one), "Unblock contact" is true already, and "Block contact" must not claim it worked.
public class ChatBlockEndpointsTests
{
    [Fact]
    public async Task An_older_web_page_gets_an_empty_list_a_true_unblock_and_a_refused_block_and_the_table_is_left_alone()
    {
        using var w = new ChatNikPrivacyWorld();
        w.T.Db.UserBlocks.Add(new UserBlock { UserId = w.Me.Id, BlockedUserId = w.Ra.Id, CreatedAt = DateTime.UtcNow });
        w.T.Db.SaveChanges();
        var (app, c) = await w.StartAsync();
        try
        {
            var list = await c.SendAsync(Req(HttpMethod.Get, "/api/chat/blocked-users", MeNik));
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            Assert.Empty((await list.Content.ReadFromJsonAsync<List<Guid>>())!);
            Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(Req(HttpMethod.Delete, $"/api/chat/users/{w.Ra.Id}/block", MeNik))).StatusCode);
            Assert.Equal(HttpStatusCode.Gone, (await c.SendAsync(Req(HttpMethod.Post, $"/api/chat/users/{w.Bu.Id}/block", MeNik))).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/chat/blocked-users")).StatusCode);
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
        var row = Assert.Single(w.T.Verify().UserBlocks);
        Assert.Equal((w.Me.Id, w.Ra.Id), (row.UserId, row.BlockedUserId));
    }
}
