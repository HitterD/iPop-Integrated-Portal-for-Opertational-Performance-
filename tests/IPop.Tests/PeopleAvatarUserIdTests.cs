using IPop.Application.Search;
using IPop.Web.Models;
using Xunit;

namespace IPop.Tests;

/// Item 230 step C: the server tints a person by user id, the same key the client's PersonAvatar UserId= hashes,
/// so one person has one colour on every screen and no NIK is needed to compute it.
public class PeopleAvatarUserIdTests
{
    [Theory]
    [InlineData("12345678-1234-1234-1234-123456789abc")]
    [InlineData("aaaaaaaa-0000-0000-0000-000000000001")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void Server_tint_from_a_user_id_matches_the_client_avatar_for_that_id(string raw)
    {
        var id = Guid.Parse(raw);
        Assert.Equal(AvatarPalette.For((Guid?)id), PeopleAvatar.ColorFor(id));
        Assert.Equal(PeopleAvatar.ColorFor(id), PeopleAvatar.ColorFor(Guid.Parse(raw.ToUpperInvariant())));   // deterministic, case-free
        Assert.Contains(PeopleAvatar.ColorFor(id), AvatarPalette.Colors);
    }

    [Fact]
    public void Colours_spread_over_the_palette()
    {
        var used = Enumerable.Range(0, 200).Select(i => PeopleAvatar.ColorFor(new Guid(i, 7, 7, new byte[8]))).Distinct().Count();
        Assert.True(used > 3, $"only {used} colours for 200 ids");
    }
}
