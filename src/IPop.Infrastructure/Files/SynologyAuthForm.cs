namespace IPop.Infrastructure.Files;

/// <summary>The SYNO.API.Auth login request as an application/x-www-form-urlencoded body (BIGIS #55 B8).</summary>
public static class SynologyAuthForm
{
    public static FormUrlEncodedContent Login(string account, string password) => new(
    [
        new("api", "SYNO.API.Auth"),
        new("version", "3"),
        new("method", "login"),
        new("account", account),
        new("passwd", password),
        new("session", "FileStation"),
        new("format", "sid"),
    ]);

    public static FormUrlEncodedContent Logout(string sid) => new(
    [
        new("api", "SYNO.API.Auth"),
        new("version", "3"),
        new("method", "logout"),
        new("session", "FileStation"),
        new("_sid", sid),
    ]);
}
