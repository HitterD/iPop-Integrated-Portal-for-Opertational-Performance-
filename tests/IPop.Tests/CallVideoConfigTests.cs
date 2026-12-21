using System.Text.Json;
using IPop.Api.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Xunit;

namespace IPop.Tests;

/// The 1:1 video kill switch: GET /api/calls/config carries videoEnabled = Calls:Video:Enabled (env Calls__Video__Enabled),
/// true unless the server is configured off. Served by the real handler on a loopback host (same seam as
/// ChatPeopleEndpointTests), so the JSON is what a client really receives.
public class CallVideoConfigTests
{
    private static async Task<JsonElement> ConfigJsonAsync(Dictionary<string, string?> settings)
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Configuration.AddInMemoryCollection(settings);
        var app = b.Build();
        app.MapGet("/api/calls/config", CallEndpoints.Config);
        await app.StartAsync();
        try
        {
            using var c = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            var r = await c.GetAsync("/api/calls/config");
            r.EnsureSuccessStatusCode();
            return JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();
        }
        finally { await app.DisposeAsync(); }
    }

    [Fact]
    public async Task Video_is_on_by_default_next_to_the_ice_servers()
    {
        var j = await ConfigJsonAsync(new());
        Assert.True(j.GetProperty("videoEnabled").GetBoolean());
        Assert.Equal(JsonValueKind.Array, j.GetProperty("iceServers").ValueKind);
        Assert.True(j.GetProperty("ringTimeoutSeconds").GetInt32() > 0);
    }

    // Whatever an operator types in an emergency: off for false / 0 / off / no (any case, spaces), on for the rest, and the
    // endpoint (ICE servers for every call) never turns into a 500.
    [Theory]
    [InlineData("false", false)]
    [InlineData("False", false)]
    [InlineData("FALSE", false)]
    [InlineData(" false ", false)]
    [InlineData("0", false)]
    [InlineData("off", false)]
    [InlineData("OFF", false)]
    [InlineData("no", false)]
    [InlineData("No", false)]
    [InlineData("true", true)]
    [InlineData("1", true)]
    [InlineData("", true)]
    [InlineData("garbage", true)]
    public async Task The_server_switch_turns_it_off_without_a_deploy(string value, bool expected)
    {
        var j = await ConfigJsonAsync(new() { ["Calls:Video:Enabled"] = value });
        Assert.Equal(expected, j.GetProperty("videoEnabled").GetBoolean());
    }

    [Fact]
    public void Env_var_form_and_shipped_default()
    {
        // Calls__Video__Enabled is how k8s sets it: the environment provider maps "__" to ":". A unique prefix keeps the
        // process-wide variable away from every other test.
        const string prefix = "IPOP_TEST_VIDEO_SWITCH_";
        Environment.SetEnvironmentVariable(prefix + "Calls__Video__Enabled", "false");
        try { Assert.False(CallEndpoints.VideoEnabled(new ConfigurationBuilder().AddEnvironmentVariables(prefix).Build())); }
        finally { Environment.SetEnvironmentVariable(prefix + "Calls__Video__Enabled", null); }
        var shipped = new ConfigurationBuilder().AddJsonFile(Path.Combine(RepoRoot(), "src", "IPop.Api", "appsettings.json")).Build();
        Assert.Equal("True", shipped["Calls:Video:Enabled"], ignoreCase: true);
        Assert.True(CallEndpoints.VideoEnabled(shipped));
        var k8s = File.ReadAllText(Path.Combine(RepoRoot(), "deploy", "k8s", "apps", "ipop-base", "config.yaml"));
        Assert.Contains("Calls__Video__Enabled: \"true\"", k8s);   // the lever is in the API ConfigMap, easy to find
    }

    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "src", "IPop.Api", "appsettings.json"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
