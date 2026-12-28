using IPop.Api;
using IPop.Api.Endpoints;
using IPop.Api.Sso;
using IPop.Application.Files;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Regression for 9404a5a1: the OnlyOffice endpoints take an <see cref="IMemoryCache"/>, which only the OIDC branch
/// registered, so with <c>Oidc:Enabled=false</c> (staging) the API died while building its endpoints. The repo has no
/// full-Program test host (it needs Postgres), so this boots a real Kestrel host with the same SSO and OnlyOffice
/// registration calls Program.cs makes (AddIPopCoreServices + AddIPopSso), and the other services the endpoint asks for stubbed.
public sealed class OnlyOfficeStartupTests
{
    [Theory]
    [InlineData("false")]
    [InlineData(null)]    // key absent, as on a fresh install
    public async Task Api_starts_and_the_onlyoffice_endpoints_build_when_oidc_is_off(string? oidcEnabled)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        if (oidcEnabled is not null) builder.Configuration["Oidc:Enabled"] = oidcEnabled;

        builder.Services.AddIPopCoreServices();
        SsoSetup.AddIPopSso(builder.Services, builder.Configuration);   // no-op while Oidc is off; used to be the only IMemoryCache source

        // Everything else the endpoint delegates ask for. Only registration matters at build time; nothing is invoked.
        builder.Services.AddAuthorization();
        builder.Services.AddHttpClient();
        builder.Services.AddDbContext<IPopDbContext>(o => o.UseSqlite("Data Source=:memory:"));
        builder.Services.AddSingleton<IFileAccessService>(_ => throw new InvalidOperationException("not used at startup"));

        await using var app = builder.Build();
        app.MapOnlyOffice();
        await app.StartAsync();   // minimal-API parameter binding is validated when endpoints are built

        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).ToList();
        Assert.Equal(3, endpoints.Count(e => e.DisplayName?.Contains("/api/onlyoffice") == true));
        Assert.NotNull(app.Services.GetService<IMemoryCache>());
        await app.StopAsync();
    }
}
