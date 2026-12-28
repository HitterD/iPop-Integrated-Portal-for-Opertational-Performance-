// News composer: the audience picker. "user" targets are keyed by user id, never the NIK (item 241).
using IPop.Web.Components.News;
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.JSInterop;
using System.Net.Http.Json;
using AppDtos = IPop.Application.News;

namespace IPop.Web.Pages;

public partial class NewsCompose
{
    // ─────────────────────────────────────────────────────────────────────────────
    // Audience
    // ─────────────────────────────────────────────────────────────────────────────

    private string AudienceHint => formTargets.Count == 0
        ? "No audience selected — the post goes to all employees."
        : $"{formTargets.Count} {(formTargets.Count == 1 ? "group" : "groups")} selected.";

    private void OnAddTargetKind(string? kind) => targetKind = kind ?? "";

    private void AddTypedTarget()
    {
        var kind = targetKind.Trim().ToLowerInvariant();
        var val = targetValue.Trim();
        if (kind is "department" or "role")
        {
            if (!string.IsNullOrWhiteSpace(val) && formTargets.All(t => t.Kind != kind || t.Value != val))
                formTargets.Add(new AppDtos.NewsTargetInput(kind, val));
        }
        else if (kind == "all" && formTargets.All(t => t.Kind != "all"))
        {
            formTargets.Add(new AppDtos.NewsTargetInput("all", null));
        }
        targetValue = "";
        targetKind = "";
        _ = MarkDirty();
    }

    private void OnPickMember(MemberSearchRow r)
    {
        // Keyed by user id (the server also takes a NIK from older clients, but this page never sends one).
        if (r.UserId is not { } id) return;
        var key = id.ToString("D");
        userNames[key] = r.Name;
        if (formTargets.All(t => t.Kind != "user" || !string.Equals(t.Value, key, StringComparison.OrdinalIgnoreCase)))
            formTargets.Add(new AppDtos.NewsTargetInput("user", key, r.Name, NewsUiHelper.Hint(r.Email, r.Site)));
        targetKind = "";
        _ = MarkDirty();
    }

    private void RemoveTarget(AppDtos.NewsTargetInput t)
    {
        formTargets.Remove(t);
        _ = MarkDirty();
    }

    /// A "user" chip shows the name the server (or the picker) gave it; two chosen people with the
    /// same name also show their email or site, never a NIK.
    private string TargetLabel(AppDtos.NewsTargetInput t) => t.Kind switch
    {
        "all" => "All employees",
        "user" => NewsUiHelper.PersonLabel(UserTargetName(t), t.Hint,
            NewsUiHelper.TwinNames(formTargets.Where(x => x.Kind == "user").Select(UserTargetName))),
        "department" => $"Dept: {t.Value}",
        "role" => $"Role: {t.Value}",
        _ => $"{t.Kind}: {t.Value}"
    };

    private string UserTargetName(AppDtos.NewsTargetInput t) => t.Label ?? userNames.GetValueOrDefault(t.Value ?? "", "Employee");
}
