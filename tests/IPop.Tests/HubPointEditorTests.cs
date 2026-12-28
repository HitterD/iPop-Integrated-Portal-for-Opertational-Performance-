using Bunit;
using IPop.Application.Hub;
using IPop.Web.Components.HubUi;
using Microsoft.AspNetCore.Components.Web;
using Xunit;
using H = IPop.Tests.HubUiHarness;

namespace IPop.Tests;

/// Esc in the resolution point editor. hub.js leaves the key to the editor's box, so the editor has to close itself.
public class HubPointEditorTests
{
    private static (IRenderedComponent<HubResolution> Cut, HubSession S) Resolution(H h)
    {
        var s = h.Session();
        var point = new HubPointDto(Guid.NewGuid(), HubPointKinds.Decision, "Buy no more after March.", null, null, null, null, null, null, null, H.Me, DateTime.UtcNow);
        s.Topic = s.Topic! with { Resolution = new HubResolutionDto([point], [], null, []) };
        return (h.Ctx.Render<HubResolution>(p => p.AddCascadingValue(s)), s);
    }

    private static void Escape(IRenderedComponent<HubResolution> cut) =>
        cut.Find(".hb-pt.editing textarea").KeyDown(new KeyboardEventArgs { Key = "Escape" });

    [Fact]
    public void Escape_closes_the_editor_of_a_new_point()
    {
        using var h = new H();
        var (cut, s) = Resolution(h);
        cut.Find(".hb-addpt").Click();
        cut.Find(".hb-pt.editing textarea").Input("half a point");

        Escape(cut);

        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".hb-pt.editing")));
        Assert.Null(s.NewPointDraft);
    }

    [Fact]
    public void Escape_closes_the_editor_of_an_existing_point()
    {
        using var h = new H();
        var (cut, s) = Resolution(h);
        cut.Find("[aria-label=\"Edit point\"]").Click();

        Escape(cut);

        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".hb-pt.editing")));
        Assert.Null(s.EditingPoint);
        Assert.Contains("Buy no more after March.", cut.Markup);
    }

    [Fact]
    public void Escape_closes_an_open_menu_before_the_editor()
    {
        using var h = new H();
        var (cut, s) = Resolution(h);
        cut.Find(".hb-addpt").Click();
        s.Menu = "pic";

        Escape(cut);

        Assert.Null(s.Menu);
        Assert.NotNull(s.NewPointDraft);
    }
}
