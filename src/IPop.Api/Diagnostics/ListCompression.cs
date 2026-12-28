using Microsoft.AspNetCore.ResponseCompression;

namespace IPop.Api.Diagnostics;

/// gzip for big list reads, one endpoint at a time (CompressList). Never for the whole API: compressing a response that
/// holds a secret next to text someone else chose leaks the secret through its size (BREACH). So nothing that can carry a token
/// or a meeting passcode may be marked: /api/auth, /connect, Chat, the notification inbox, meetings, file and media tickets.
public static class ListCompression
{
    private sealed class Marker;

    public static void AddListCompression(this IServiceCollection services) =>
        services.AddResponseCompression(o =>
        {
            o.EnableForHttps = true;   // safe because only marked endpoints get here; JSON is on by default
            // Not Brotli: at the fastest level it made these lists a third larger than gzip and cost more CPU (5,000 people: 955 KB
            // and 51 ms against 695 KB and 34 ms).
            o.Providers.Add<GzipCompressionProvider>();
        });

    /// After routing (WebApplication puts it first), so the endpoint is known.
    public static void UseListCompression(this IApplicationBuilder app) =>
        app.UseWhen(http => IsMarked(http.GetEndpoint()), branch => branch.UseResponseCompression());

    public static TBuilder CompressList<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new Marker());

    public static bool IsMarked(Endpoint? endpoint) => endpoint?.Metadata.GetMetadata<Marker>() is not null;
}
