using Bunit;
using IPop.Web.Components;
using IPop.Web.Pages;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Xunit;

namespace IPop.Tests;

/// The show/hide eye on every password field (item 87). The component only flips the input's type; it never
/// touches the value, so no login or password logic changes with it.
public class PasswordInputTests
{
    private static BunitContext Ctx() { var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose; return ctx; }

    [Fact]
    public void Eye_switches_the_input_between_password_and_text_and_back()
    {
        using var ctx = Ctx();
        var cut = ctx.Render<PasswordInput>(p => p.Add(x => x.Value, "Secret123").AddUnmatched("id", "pw"));
        Assert.Equal("password", cut.Find("#pw").GetAttribute("type"));
        var eye = cut.Find("button.pw-eye");
        Assert.Equal("Show password", eye.GetAttribute("aria-label"));
        Assert.Equal("false", eye.GetAttribute("aria-pressed"));

        eye.Click();
        Assert.Equal("text", cut.Find("#pw").GetAttribute("type"));
        eye = cut.Find("button.pw-eye");
        Assert.Equal("Hide password", eye.GetAttribute("aria-label"));
        Assert.Equal("true", eye.GetAttribute("aria-pressed"));
        Assert.Equal("eye-off", eye.QuerySelector("i")!.GetAttribute("data-lucide"));

        eye.Click();
        Assert.Equal("password", cut.Find("#pw").GetAttribute("type"));
        Assert.Equal("eye", cut.Find("button.pw-eye i").GetAttribute("data-lucide"));
    }

    [Fact]
    public void Eye_is_a_focusable_button_that_does_not_submit_the_form()
    {
        using var ctx = Ctx();
        var cut = ctx.Render<PasswordInput>();
        var eye = cut.Find("button.pw-eye");
        Assert.Equal("button", eye.GetAttribute("type"));
        Assert.Null(eye.GetAttribute("tabindex"));
        Assert.Null(eye.GetAttribute("disabled"));
    }

    [Fact]
    public void Page_attributes_stay_on_the_input_and_the_value_is_untouched_by_the_eye()
    {
        using var ctx = Ctx();
        var cut = ctx.Render<PasswordInput>(p => p.Add(x => x.Value, "Secret123")
            .AddUnmatched("autocomplete", "new-password").AddUnmatched("placeholder", "Required")
            .AddUnmatched("class", "adm-email-input").AddUnmatched("disabled", true));
        var input = cut.Find("input");
        Assert.Equal("new-password", input.GetAttribute("autocomplete"));
        Assert.Equal("Required", input.GetAttribute("placeholder"));
        Assert.Contains("adm-email-input", input.GetAttribute("class"));
        Assert.True(input.HasAttribute("disabled"));
        cut.Find("button.pw-eye").Click();
        Assert.Equal("Secret123", cut.Find("input").GetAttribute("value"));
    }

    [Fact]
    public void Each_field_toggles_on_its_own()
    {
        using var ctx = Ctx();
        var a = ctx.Render<PasswordInput>(p => p.AddUnmatched("id", "a"));
        var b = ctx.Render<PasswordInput>(p => p.AddUnmatched("id", "b"));
        a.Find("button.pw-eye").Click();
        Assert.Equal("text", a.Find("#a").GetAttribute("type"));
        Assert.Equal("password", b.Find("#b").GetAttribute("type"));
    }

    [Fact]
    public void Typing_reports_every_keystroke_unless_the_page_asks_for_commit_on_change()
    {
        using var ctx = Ctx();
        string? live = null, committed = null;
        var a = ctx.Render<PasswordInput>(p => p.Add(x => x.ValueChanged, v => live = v));
        a.Find("input").Input("abc");
        Assert.Equal("abc", live);

        var b = ctx.Render<PasswordInput>(p => p.Add(x => x.CommitOnChange, true).Add(x => x.ValueChanged, v => committed = v));
        b.Find("input").Input("abc");
        Assert.Null(committed);
        b.Find("input").Change("abc");
        Assert.Equal("abc", committed);
    }

    [Fact]
    public void A_commit_on_change_page_gets_the_typed_value_when_the_eye_is_clicked()
    {
        // The browser sends no "change" for text typed before the type flips, so the eye commits it.
        using var ctx = Ctx();
        ctx.JSInterop.Setup<PasswordInput.Snap?>("ipopPw.snap", _ => true).SetResult(new PasswordInput.Snap(4, 4, "1234"));
        string? committed = null;
        var cut = ctx.Render<PasswordInput>(p => p.Add(x => x.CommitOnChange, true).Add(x => x.ValueChanged, v => committed = v));
        cut.Find("button.pw-eye").Click();
        Assert.Equal("1234", committed);
        Assert.Equal("text", cut.Find("input").GetAttribute("type"));
        Assert.Contains(ctx.JSInterop.Invocations, i => i.Identifier == "ipopPw.restore");
    }

    [Fact]
    public void The_eye_still_flips_when_password_field_js_did_not_load()
    {
        // Strict mode: the caret helper is missing, so its calls throw. Flipping the type must not depend on it.
        using var ctx = new BunitContext();
        ctx.JSInterop.SetupVoid("ipop.icons", _ => true).SetVoidResult();
        ctx.JSInterop.Setup<PasswordInput.Snap?>("ipopPw.snap", _ => true).SetException(new JSException("Could not find 'ipopPw'"));
        ctx.JSInterop.SetupVoid("ipopPw.restore", _ => true).SetException(new JSException("Could not find 'ipopPw'"));
        var cut = ctx.Render<PasswordInput>(p => p.AddUnmatched("id", "pw"));
        cut.Find("button.pw-eye").Click();
        Assert.Equal("text", cut.Find("#pw").GetAttribute("type"));
        cut.Find("button.pw-eye").Click();
        Assert.Equal("password", cut.Find("#pw").GetAttribute("type"));
    }

    [Fact]
    public void Without_the_helper_a_commit_on_change_page_still_gets_the_typed_value()
    {
        using var ctx = new BunitContext();
        ctx.JSInterop.SetupVoid("ipop.icons", _ => true).SetVoidResult();
        ctx.JSInterop.Setup<PasswordInput.Snap?>("ipopPw.snap", _ => true).SetException(new JSException("Could not find 'ipopPw'"));
        ctx.JSInterop.Setup<string?>("Reflect.get", _ => true).SetResult("1234");   // plain DOM fallback: input.value
        string? committed = null;
        var cut = ctx.Render<PasswordInput>(p => p.Add(x => x.CommitOnChange, true).Add(x => x.ValueChanged, v => committed = v));
        cut.Find("button.pw-eye").Click();
        Assert.Equal("1234", committed);
        Assert.Equal("text", cut.Find("input").GetAttribute("type"));
    }

    [Fact]
    public void Set_your_password_has_an_eye_on_both_fields_and_they_work_independently()
    {
        using var ctx = Ctx();
        ctx.Services.AddSingleton(new AuthState(new HttpClient { BaseAddress = new("http://localhost/") }, ctx.JSInterop.JSRuntime));
        var cut = ctx.Render<ForceChangePassword>();
        Assert.Equal(2, cut.FindAll("button.pw-eye").Count);
        cut.Find("#np").Input("Secret1234");
        cut.FindAll("button.pw-eye")[1].Click();
        Assert.Equal("password", cut.Find("#np").GetAttribute("type"));
        Assert.Equal("text", cut.Find("#cp").GetAttribute("type"));
        Assert.Equal("new-password", cut.Find("#np").GetAttribute("autocomplete"));
        // The checklist still follows what is typed: the eye did not disturb the binding.
        Assert.Contains("ok", cut.FindAll("ul.req li")[0].ClassName);
    }
}
