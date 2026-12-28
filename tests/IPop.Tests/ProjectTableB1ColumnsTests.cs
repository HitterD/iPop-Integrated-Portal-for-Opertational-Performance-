using IPop.Application.Projects;
using IPop.Web.Components.Projects;
using Xunit;

namespace IPop.Tests;

/// Theme B1: the column rules of the Projects Table, as pure functions (no browser, no render).
public class ProjectTableB1ColumnsTests
{
    private static readonly ProjectFieldDto Vendor = new(Guid.NewGuid(), Guid.NewGuid(), "Vendor", "Label", ["A", "B"], 0, ["#00c875", "#e2445c"]);
    private static readonly ProjectFieldDto Cost = new(Guid.NewGuid(), Vendor.ProjectId, "Cost", "Number", [], 1);
    private static readonly ProjectFieldDto[] Fields = [Vendor, Cost];

    private static List<string> Keys(IEnumerable<TableColumn> cols) => cols.Select(c => c.Key).ToList();

    [Fact]
    public void Default_order_is_the_built_ins_then_the_fields_and_Task_is_always_first()
    {
        Assert.Equal(["task", "owner", "status", "due", "timeline", "priority", "progress", ProjectTableColumns.FieldKey(Vendor.Id), ProjectTableColumns.FieldKey(Cost.Id)],
            Keys(ProjectTableColumns.Ordered(Fields, new())));
        var odd = new TableColumnPrefs { Order = ["status", "task", "progress", "gone-key"] };
        var ordered = Keys(ProjectTableColumns.Ordered(Fields, odd));
        Assert.Equal("task", ordered[0]);
        Assert.Equal("status", ordered[1]);
        Assert.Equal("progress", ordered[2]);
        Assert.DoesNotContain("gone-key", ordered);
        Assert.Equal(9, ordered.Count); // a column missing from the saved order still shows
    }

    [Fact]
    public void Task_and_Status_cannot_be_hidden_every_other_column_can()
    {
        var prefs = new TableColumnPrefs { Hidden = ["task", "status", "owner", "progress"] };
        Assert.False(ProjectTableColumns.IsHidden(prefs, "task"));
        Assert.False(ProjectTableColumns.IsHidden(prefs, "status"));
        Assert.True(ProjectTableColumns.IsHidden(prefs, "owner"));
        var visible = Keys(ProjectTableColumns.Visible(Fields, prefs));
        Assert.Contains("task", visible);
        Assert.Contains("status", visible);
        Assert.DoesNotContain("owner", visible);
        Assert.DoesNotContain("progress", visible);
        Assert.True(ProjectTableColumns.IsLocked("task") && ProjectTableColumns.IsLocked("status") && !ProjectTableColumns.IsLocked("due"));
    }

    [Fact]
    public void Move_steps_over_hidden_columns_and_never_in_front_of_Task()
    {
        var prefs = new TableColumnPrefs { Hidden = ["owner"] };
        // Owner is hidden, so "Move left" for Due hops over it and lands before Status.
        Assert.True(ProjectTableColumns.Move(Fields, prefs, "due", -1));
        Assert.Equal(["task", "owner", "due", "status"], Keys(ProjectTableColumns.Ordered(Fields, prefs)).Take(4));
        Assert.False(ProjectTableColumns.Move(Fields, prefs, "due", -1)); // now right after Task
        Assert.False(ProjectTableColumns.Move(Fields, prefs, "task", 1));
        Assert.False(ProjectTableColumns.Move(Fields, new(), "owner", -1)); // owner is the 2nd column: nothing goes in front of Task
        var p2 = new TableColumnPrefs();
        Assert.True(ProjectTableColumns.Move(Fields, p2, "owner", 1));
        Assert.Equal(["task", "status", "owner"], Keys(ProjectTableColumns.Ordered(Fields, p2)).Take(3));
        Assert.False(ProjectTableColumns.Move(Fields, p2, ProjectTableColumns.FieldKey(Cost.Id), 1)); // last column stays
    }

    [Fact]
    public void Place_drops_before_or_after_a_target_and_refuses_Task_and_no_ops()
    {
        var prefs = new TableColumnPrefs();
        var ordered = ProjectTableColumns.Ordered(Fields, prefs);
        Assert.False(ProjectTableColumns.Place(ordered, prefs, "task", "status", true));
        Assert.False(ProjectTableColumns.Place(ordered, prefs, "owner", "owner", false));
        Assert.False(ProjectTableColumns.Place(ordered, prefs, "owner", "status", false)); // already right before it
        Assert.True(ProjectTableColumns.Place(ordered, prefs, "progress", "task", false)); // "before Task" still lands at 1
        Assert.Equal(["task", "progress", "owner"], prefs.Order.Take(3));
        Assert.True(ProjectTableColumns.Place(ProjectTableColumns.Ordered(Fields, prefs), prefs, "owner", "due", true));
        var after = prefs.Order;
        Assert.True(after.IndexOf("owner") > after.IndexOf("due"));
    }

    [Fact]
    public void Template_has_one_track_per_visible_column_and_widths_are_clamped()
    {
        var prefs = new TableColumnPrefs { Hidden = ["owner"], Widths = { ["due"] = 9000, ["priority"] = 10 } };
        var cols = ProjectTableColumns.Visible(Fields, prefs);
        var t = ProjectTableColumns.Template(cols, prefs);
        Assert.DoesNotContain("pv2cw-owner", t);
        Assert.Contains("var(--pv2cw-task, minmax(240px, 1fr))", t);
        Assert.Contains($"var(--pv2cw-due, {ProjectTableColumns.MaxWidth}px)", t);
        Assert.Contains($"var(--pv2cw-priority, {ProjectTableColumns.MinWidth}px)", t);
        Assert.Contains("var(--pv2cw-status, 132px)", t);
        Assert.StartsWith("grid-template-columns: 6px 34px", t);
        Assert.Contains("min-width: calc(", t);
    }

    [Fact]
    public void Preferences_round_trip_and_the_old_field_only_shape_still_reads()
    {
        var prefs = new TableColumnPrefs { Order = ["task", "due", "status"], Hidden = ["owner", "status", "task"], Widths = { ["task"] = 5000, ["due"] = 140 } };
        var back = ProjectTableColumns.Parse(ProjectTableColumns.Serialize(prefs));
        Assert.Equal(["task", "due", "status"], back.Order);
        Assert.Equal(["owner"], back.Hidden); // locked columns are never saved as hidden
        Assert.Equal(ProjectTableColumns.MaxWidth, back.Widths["task"]);
        Assert.Equal(140, back.Widths["due"]);

        var legacy = ProjectTableColumns.Parse($"{{\"Hidden\":[\"{Cost.Id}\"],\"Widths\":{{\"{Vendor.Id}\":200}}}}");
        Assert.Contains(ProjectTableColumns.FieldKey(Cost.Id), legacy.Hidden);
        Assert.Equal(200, legacy.Widths[ProjectTableColumns.FieldKey(Vendor.Id)]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    public void Unreadable_preferences_fall_back_to_the_defaults(string? json)
    {
        var p = ProjectTableColumns.Parse(json);
        Assert.Empty(p.Order);
        Assert.Empty(p.Hidden);
        Assert.Empty(p.Widths);
    }
}
