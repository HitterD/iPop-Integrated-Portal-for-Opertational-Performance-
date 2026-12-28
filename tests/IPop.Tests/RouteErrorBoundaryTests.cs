using System.Text.Json;
using Bunit;
using IPop.Web.Layout;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// The shell's error card must never land on a page the user already left (iPop Calendar review of #138): the
/// dashboard's /api/dashboard answers garbage AFTER the user moved to /calendar and MainLayout already called
/// Recover(); the late JsonException then found the layout's one ErrorBoundary and replaced Calendar.
public class RouteErrorBoundaryTests
{
    private static readonly string Web = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "IPop.Web"));

    /// A page whose first load is a task the test completes (or faults) whenever it likes.
    private sealed class SlowPage : ComponentBase
    {
        [Inject] public Gate Gate { get; set; } = default!;
        protected override async Task OnInitializedAsync() => await Gate.Tcs.Task;
        protected override void BuildRenderTree(RenderTreeBuilder b) => b.AddMarkupContent(0, "<p id='slow'>Dashboard</p>");
    }

    private sealed class QuickPage : ComponentBase
    {
        protected override void BuildRenderTree(RenderTreeBuilder b) => b.AddMarkupContent(0, "<p id='quick'>Calendar</p>");
    }

    public sealed class Gate { public TaskCompletionSource Tcs { get; private set; } = New(); public void Reset() => Tcs = New();
        private static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously); }

    /// What MainLayout does: one boundary around the body, Recover() on every location change, the page type
    /// cascaded from the router. Navigation = new route type + a Recover() call.
    private static IRenderedComponent<CascadingValue<Type>> Shell(BunitContext ctx, Type page, out Func<RouteErrorBoundary?> boundary)
    {
        RouteErrorBoundary? b = null;
        boundary = () => b;
        RenderFragment<Type> body = t => builder =>
        {
            builder.OpenComponent<RouteErrorBoundary>(0);
            builder.AddAttribute(2, "ChildContent", (RenderFragment)(inner =>
            {
                inner.OpenElement(0, "div");
                inner.AddAttribute(1, "style", "display:contents");
                inner.OpenComponent(2, t);
                inner.CloseComponent();
                inner.CloseElement();
            }));
            builder.AddAttribute(3, "ErrorContent", (RenderFragment<Exception>)(ex => inner =>
                inner.AddMarkupContent(0, "<h2 class='card'>An error occurred in this view</h2>")));
            builder.AddComponentReferenceCapture(4, o => b = (RouteErrorBoundary)o);
            builder.CloseComponent();
        };
        return ctx.Render<CascadingValue<Type>>(p => p.Add(x => x.Name, "RoutePage").Add(x => x.Value, page).Add(x => x.ChildContent, body(page)));
    }

    private static void Navigate(IRenderedComponent<CascadingValue<Type>> shell, Type to, RouteErrorBoundary? old)
    {
        // MainLayout.OnLocationChanged runs Recover() on the boundary it holds; the router then renders the new page.
        shell.InvokeAsync(() => old?.Recover());
        RenderFragment body = builder =>
        {
            builder.OpenComponent<RouteErrorBoundary>(0);
            builder.AddAttribute(1, "ChildContent", (RenderFragment)(inner => { inner.OpenComponent(0, to); inner.CloseComponent(); }));
            builder.AddAttribute(2, "ErrorContent", (RenderFragment<Exception>)(ex => inner =>
                inner.AddMarkupContent(0, "<h2 class='card'>An error occurred in this view</h2>")));
            builder.CloseComponent();
        };
        shell.Render(p => p.Add(x => x.Value, to).Add(x => x.ChildContent, body));
    }

    [Fact]
    public void A_late_exception_from_the_page_the_user_left_does_not_replace_the_new_page()
    {
        using var ctx = new BunitContext();
        var gate = new Gate();
        ctx.Services.AddSingleton(gate);
        var shell = Shell(ctx, typeof(SlowPage), out var boundary);
        Assert.NotEmpty(shell.FindAll("#slow"));

        Navigate(shell, typeof(QuickPage), boundary());
        Assert.NotEmpty(shell.FindAll("#quick"));

        gate.Tcs.SetException(new JsonException("dashboard payload was garbage"));   // arrives after Recover()

        shell.WaitForAssertion(() => Assert.NotEmpty(shell.FindAll("#quick")), TimeSpan.FromSeconds(2));
        Assert.Empty(shell.FindAll(".card"));
    }

    [Fact]
    public void The_active_page_that_really_fails_still_shows_the_card_and_Try_again_recovers()
    {
        using var ctx = new BunitContext();
        var gate = new Gate();
        ctx.Services.AddSingleton(gate);
        var shell = Shell(ctx, typeof(SlowPage), out var boundary);

        gate.Tcs.SetException(new JsonException("active page failed"));
        shell.WaitForAssertion(() => Assert.NotEmpty(shell.FindAll(".card")));
        Assert.Empty(shell.FindAll("#slow"));

        gate.Reset();                                       // the retry loads fine this time
        shell.InvokeAsync(() => boundary()!.Recover());
        gate.Tcs.SetResult();
        shell.WaitForAssertion(() => { Assert.Empty(shell.FindAll(".card")); Assert.NotEmpty(shell.FindAll("#slow")); });
    }

    // ── the real Router + RouteView + a layout shaped like MainLayout ──
    public static int QuickInits;

    [Route("/rr-slow")]
    public sealed class RrSlow : ComponentBase
    {
        [Inject] public Gate Gate { get; set; } = default!;
        protected override async Task OnInitializedAsync() => await Gate.Tcs.Task;
        protected override void BuildRenderTree(RenderTreeBuilder b) => b.AddMarkupContent(0, "<p id='slow'>Dashboard</p>");
    }

    [Route("/rr-quick")]
    public sealed class RrQuick : ComponentBase
    {
        protected override void OnInitialized() => Interlocked.Increment(ref QuickInits);
        protected override void BuildRenderTree(RenderTreeBuilder b) => b.AddMarkupContent(0, "<p id='quick'>Calendar</p>");
    }

    public sealed class RrLayout : LayoutComponentBase
    {
        protected override void BuildRenderTree(RenderTreeBuilder b)
        {
            b.OpenComponent<RouteErrorBoundary>(0);
            b.AddAttribute(1, "ChildContent", (RenderFragment)(c => { c.OpenElement(0, "div"); c.AddContent(1, Body); c.CloseElement(); }));
            b.AddAttribute(2, "ErrorContent", (RenderFragment<Exception>)(ex => c => c.AddMarkupContent(0, "<h2 class='card'>An error occurred in this view</h2>")));
            b.CloseComponent();
        }
    }

    private sealed class Interception : INavigationInterception
    {
        public Task EnableNavigationInterceptionAsync() => Task.CompletedTask;
    }

    private sealed class NoScroll : IScrollToLocationHash
    {
        public Task RefreshScrollPositionForHash(string locationHash) => Task.CompletedTask;
    }

    [Fact]
    public void Through_the_real_router_a_late_exception_is_dropped_and_the_new_page_is_built_once()
    {
        using var ctx = new BunitContext();
        var gate = new Gate();
        ctx.Services.AddSingleton(gate);
        ctx.Services.AddSingleton<INavigationInterception>(new Interception());
        ctx.Services.AddSingleton<IScrollToLocationHash>(new NoScroll());
        var nav = ctx.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        nav.NavigateTo("/rr-slow");
        QuickInits = 0;

        RenderFragment<RouteData> found = rd => b =>
        {
            b.OpenComponent<CascadingValue<Type>>(0);
            b.AddAttribute(1, "Name", "RoutePage");
            b.AddAttribute(2, "Value", rd.PageType);
            b.AddAttribute(3, "ChildContent", (RenderFragment)(c =>
            {
                c.OpenComponent<RouteView>(0);
                c.AddAttribute(1, "RouteData", rd);
                c.AddAttribute(2, "DefaultLayout", typeof(RrLayout));
                c.CloseComponent();
            }));
            b.CloseComponent();
        };
        var cut = ctx.Render<Router>(p => p
            .Add(x => x.AppAssembly, typeof(RouteErrorBoundaryTests).Assembly)
            .Add(x => x.Found, found)
            .Add(x => x.NotFound, (RenderFragment)(b => b.AddMarkupContent(0, "<p>nf</p>"))));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#slow")));

        cut.InvokeAsync(() => nav.NavigateTo("/rr-quick"));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#quick")));
        Assert.Equal(1, QuickInits);                                   // not rebuilt by a late key change

        gate.Tcs.SetException(new JsonException("dashboard payload was garbage"));
        Thread.Sleep(300);
        Assert.NotEmpty(cut.FindAll("#quick"));
        Assert.Empty(cut.FindAll(".card"));
    }

    [Fact]
    public void MainLayout_uses_the_per_page_boundary_and_App_cascades_the_page_type()
    {
        var layout = File.ReadAllText(Path.Combine(Web, "Layout", "MainLayout.razor"));
        Assert.Contains("<RouteErrorBoundary @ref=\"errorBoundary\">", layout);
        Assert.DoesNotContain("<ErrorBoundary", layout);
        var app = File.ReadAllText(Path.Combine(Web, "App.razor"));
        Assert.Contains("Name=\"RoutePage\"", app);
        Assert.Contains("routeData.PageType", app);
    }
}
