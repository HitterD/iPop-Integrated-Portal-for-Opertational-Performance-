using Microsoft.AspNetCore.Components;

namespace IPop.Web.Components.HubUi;

/// Base for every Hub piece: gets the page's <see cref="HubSession"/> and re-renders when it changes.
public abstract class HubPart : ComponentBase, IDisposable
{
    [CascadingParameter] public HubSession S { get; set; } = default!;
    private HubSession? _bound;

    protected override void OnParametersSet()
    {
        if (ReferenceEquals(_bound, S)) return;
        if (_bound is not null) _bound.Changed -= Refresh;
        _bound = S;
        if (S is not null) S.Changed += Refresh;
    }

    private void Refresh() => _ = InvokeAsync(StateHasChanged);

    public virtual void Dispose()
    {
        if (_bound is not null) _bound.Changed -= Refresh;
        GC.SuppressFinalize(this);
    }
}
