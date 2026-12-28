using System.Text;
using IPop.Notifier.Core;
using Xunit;

namespace IPop.Tests;

/// The Notifier reads its own user id from the access token ("sub"), so popups can tell my messages from other people's by id
/// when the server stops sending NIKs (office rule: NIK is admin-only).
public class NotifierTokenUserTests
{
    private static string B64(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static string Jwt(string payload) => $"{B64("{\"alg\":\"HS256\"}")}.{B64(payload)}.sig";

    [Fact]
    public void Reads_the_sub_claim()
    {
        var id = Guid.NewGuid();
        Assert.Equal(id, TokenUser.IdOf(Jwt($"{{\"sub\":\"{id}\",\"nik\":\"0001\"}}")));
    }

    [Fact]
    public void Reads_the_long_name_identifier_claim_too()
    {
        var id = Guid.NewGuid();
        Assert.Equal(id, TokenUser.IdOf(Jwt($"{{\"http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier\":\"{id}\"}}")));
    }

    [Fact]
    public void Handles_payloads_that_need_base64_padding_and_url_safe_characters()
    {
        var id = Guid.NewGuid();
        // A name with characters that make the base64 url-safe ('-' / '_') and the length need padding.
        Assert.Equal(id, TokenUser.IdOf(Jwt($"{{\"sub\":\"{id}\",\"name\":\"Ünï ??>>~~ Çode\"}}")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-token")]
    [InlineData("a.b")]
    [InlineData("a..c")]
    [InlineData("a.%%%.c")]
    public void Anything_that_is_not_a_token_gives_no_id(string? jwt) => Assert.Null(TokenUser.IdOf(jwt));

    [Fact]
    public void A_token_without_a_guid_sub_gives_no_id()
    {
        Assert.Null(TokenUser.IdOf(Jwt("{\"sub\":\"0001\"}")));
        Assert.Null(TokenUser.IdOf(Jwt("{\"nik\":\"0001\"}")));
        Assert.Null(TokenUser.IdOf(Jwt("[1,2]")));
        Assert.Null(TokenUser.IdOf(Jwt("{\"sub\":42}")));
    }
}
