using System.Text;
using System.Text.RegularExpressions;
using Bunit;
using IPop.Application.Chat;
using IPop.Web.Components.Chat;
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Golden markup for tests/chat-on-leave.browser.cjs: the REAL DmLeave / LeavePill / DmStatusLine / MemberRow output for a partner on
/// leave (with and without a back-on day) and for one who is not, so the browser test checks the look on what Blazor renders. A mismatch
/// means the markup changed: review it, then regenerate with
///   UPDATE_CHAT_LEAVE_FIXTURE=1 dotnet test tests/IPop.Tests --filter ChatLeaveFixtureTests
public class ChatLeaveFixtureTests
{
    [Fact]
    public void Rendered_markup_matches_the_browser_fixture()
    {
        var actual = Render();
        var path = Path.Combine(RepoRoot(), "tests", "fixtures", "chat-leave.html");
        if (Environment.GetEnvironmentVariable("UPDATE_CHAT_LEAVE_FIXTURE") == "1") { File.WriteAllText(path, actual + "\n"); return; }
        Assert.True(File.Exists(path), $"missing {path}; run with UPDATE_CHAT_LEAVE_FIXTURE=1");
        Assert.Equal(File.ReadAllText(path).Trim(), actual);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "IPop.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    private static string Render()
    {
        using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddScoped<PhotoViewerState>();
        var html = new StringBuilder();
        void Case(string name, string markup) => html.Append($"<div data-case=\"{name}\">{markup}</div>");

        MemberDto Rina(string status, string? backOn) => new(new Guid(101, 0, 0, new byte[8]), "U1", "Rina Safitri", "member", status, null, null, "Finance", backOn);
        MemberDto Me() => new(new Guid(100, 0, 0, new byte[8]), "U0", "Me", "member", "on", null, null, "ICT");
        ChatRoomDto Dm(MemberDto other) => new(new Guid(900, 0, 0, new byte[8]), "dm", null, null, 2, 1, [Me(), other], "member", []);

        foreach (var (tag, backOn) in new[] { ("date", "2026-12-21"), ("nodate", (string?)null) })
        {
            var room = Dm(Rina("leave", backOn));
            Case($"header-pill-{tag}", ctx.Render<DmLeave>(p => p.Add(c => c.Room, room).Add(c => c.CurrentUserId, new Guid(100, 0, 0, new byte[8]))).Markup);
            Case($"strip-{tag}", ctx.Render<DmLeave>(p => p.Add(c => c.Room, room).Add(c => c.CurrentUserId, new Guid(100, 0, 0, new byte[8])).Add(c => c.Strip, true)).Markup);
            Case($"status-line-{tag}", ctx.Render<DmStatusLine>(p => p.Add(c => c.Status, "leave").Add(c => c.Presence, LeaveLabel.Text(backOn)).Add(c => c.JobLine, "Finance")).Markup);
            Case($"member-{tag}", ctx.Render<MemberRow>(p => p.Add(c => c.Member, Rina("leave", backOn)).Add(c => c.CurrentUserId, new Guid(100, 0, 0, new byte[8])).Add(c => c.CurrentUserRole, "member")).Markup);
            Case($"pill-full-{tag}", ctx.Render<LeavePill>(p => p.Add(c => c.Status, "leave").Add(c => c.BackOn, backOn)).Markup);
        }
        var online = Dm(Rina("on", null));
        Case("header-pill-none", ctx.Render<DmLeave>(p => p.Add(c => c.Room, online).Add(c => c.CurrentUserId, new Guid(100, 0, 0, new byte[8]))).Markup);
        Case("strip-none", ctx.Render<DmLeave>(p => p.Add(c => c.Room, online).Add(c => c.CurrentUserId, new Guid(100, 0, 0, new byte[8])).Add(c => c.Strip, true)).Markup);
        Case("member-on", ctx.Render<MemberRow>(p => p.Add(c => c.Member, Rina("on", null)).Add(c => c.CurrentUserId, new Guid(100, 0, 0, new byte[8])).Add(c => c.CurrentUserRole, "member")).Markup);
        return Normalize(html.ToString());
    }

    private static string Normalize(string html)
    {
        html = Regex.Replace(html, @" blazor:[A-Za-z:]+(=""[^""]*"")?", "");
        html = Regex.Replace(html, @"\s+", " ");
        return Regex.Replace(html, @">\s+<", "><").Trim();
    }
}
