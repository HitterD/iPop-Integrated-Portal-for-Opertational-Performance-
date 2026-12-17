using IPop.Web.Services;
using Xunit;

namespace IPop.Tests;

/// PeopleLinks (item 230 step B): tab tokens can stand for a user id; old NIK tokens and raw NIK links keep working.
public class PeopleLinksUserIdTests
{
    private static readonly Guid Id = Guid.Parse("12345678-1234-1234-1234-123456789abc");

    [Fact]
    public void A_user_id_token_hides_the_id_and_resolves_back()
    {
        var links = new PeopleLinks();
        var url = links.Chat(Id);
        Assert.StartsWith("/chat?p=p", url);
        Assert.DoesNotContain(Id.ToString(), url);
        var token = url["/chat?p=".Length..];
        Assert.Equal(Id, links.UserId(token));
        Assert.Equal(token, links.Token(Id.ToString().ToUpperInvariant()));     // one token per person
        Assert.Equal($"/directory/person/{token}", links.Profile(Id));
    }

    [Fact]
    public void Old_nik_tokens_and_raw_nik_links_still_resolve()
    {
        var links = new PeopleLinks();
        var token = links.Token("90001");
        Assert.Equal("90001", links.Nik(token));
        Assert.Null(links.UserId(token));                                      // caller falls back to Nik()
        Assert.Equal("90002", links.Nik("90002"));                             // bookmarked raw NIK
        Assert.Equal(Id, links.UserId(Id.ToString()));                         // hand-made raw id link
        Assert.Equal([Id], links.UserIds($"{links.Token(Id)},{token},junk"));
        Assert.Equal(["90001", Id.ToString()], links.Niks($"{token},{links.Token(Id)}"));
    }

    /// Step C: a person without a key (null NIK for a non-admin, missing id) must not take the page down.
    [Fact]
    public void Missing_keys_give_an_empty_token_instead_of_throwing()
    {
        var links = new PeopleLinks();
        Assert.Equal("", links.Token((string?)null));
        Assert.Equal("", links.Token("  "));
        Assert.Equal("", links.Token((Guid?)null));
        Assert.Equal("", links.Token((Guid?)Guid.Empty));
        Assert.Equal(links.Token(Id), links.Token((Guid?)Id));
        Assert.Equal("/directory/person/", links.Profile((string)null!));
        Assert.Equal(links.Token("90001"), links.Tokens(new string?[] { null, "90001", "" }));
        Assert.Null(links.Nik(""));
    }
}
