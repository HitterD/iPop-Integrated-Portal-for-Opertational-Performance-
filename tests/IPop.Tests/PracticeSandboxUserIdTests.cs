using IPop.Web.Services;
using Xunit;

namespace IPop.Tests;

/// Practice sample data (item 230 step B): "you" carry your real user id, favorites answer ?by=id with ids.
public class PracticeSandboxUserIdTests
{
    private static readonly Guid MyId = Guid.Parse("99999999-0000-0000-0000-000000000001");

    [Fact]
    public void Sample_me_is_the_signed_in_user_id_and_favorites_by_id_are_ids()
    {
        var d = new PracticeSandbox.Data("me-nik", "Me", "member", MyId);
        Assert.Equal(MyId, d.Me.Id);

        var ids = Assert.IsType<string[]>(d.Get("calls", "/api/directory/favorites?by=id"));
        Assert.Equal([d.Rina.Id.ToString("D"), d.Dimas.Id.ToString("D")], ids);
        Assert.Equal([d.Rina.Nik, d.Dimas.Nik], Assert.IsType<string[]>(d.Get("calls", "/api/directory/favorites")));   // legacy

        Assert.Equal("Rina Putri", d.PersonName(d.Rina.Id.ToString()));
        Assert.Equal("Rina Putri", d.PersonName(d.Rina.Nik));
    }
}
