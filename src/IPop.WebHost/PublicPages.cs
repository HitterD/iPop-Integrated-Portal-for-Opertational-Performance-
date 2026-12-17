namespace IPop.WebHost;

/// Public pages anyone can open without signing in: /about (home page) and /privacy (privacy policy). Google's OAuth
/// verification and its crawlers read them, so they are plain static HTML from wwwroot (about.html, privacy.html),
/// not Blazor routes that need WebAssembly (and a sign-in redirect) to render. Mapped before the SPA fallback,
/// with and without a trailing slash; the service worker leaves these paths alone (sw.js NEVER).
public static class PublicPages
{
    public static readonly IReadOnlyDictionary<string, string> Files = new Dictionary<string, string>
    {
        ["/about"] = "about.html",
        ["/privacy"] = "privacy.html",
    };

    public static void Map(WebApplication app)
    {
        foreach (var (route, file) in Files)
        {
            RequestDelegate page = async ctx =>
            {
                var info = app.Environment.WebRootFileProvider.GetFileInfo(file);
                if (!info.Exists) { ctx.Response.StatusCode = StatusCodes.Status404NotFound; return; }
                ctx.Response.ContentType = "text/html; charset=utf-8";
                // Five minutes: wording changes show quickly, and the page is cheap to serve.
                ctx.Response.Headers.CacheControl = "public, max-age=300";
                ctx.Response.ContentLength = info.Length;
                if (HttpMethods.IsHead(ctx.Request.Method)) return;
                await using var stream = info.CreateReadStream();
                await stream.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
            };
            app.MapMethods(route, ["GET", "HEAD"], page).AllowAnonymous();
        }
    }
}
