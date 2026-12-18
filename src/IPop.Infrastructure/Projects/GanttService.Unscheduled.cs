namespace IPop.Infrastructure.Projects;

/// Giving a task without dates its first span when it is dropped on the Gantt timeline.
public sealed partial class GanttService
{
    /// Working days a dropped task gets when it has no estimate.
    public const int DefaultUnscheduledDays = 3;
    private const decimal HoursPerWorkingDay = 8m;
    private const int MaxDefaultDays = 60;

    /// The task's estimate in working days (8 h each, rounded up), else <see cref="DefaultUnscheduledDays"/>.
    public static int DefaultDays(decimal? estimatedHours) => estimatedHours is > 0
        ? (int)Math.Clamp(Math.Ceiling(estimatedHours.Value / HoursPerWorkingDay), 1, MaxDefaultDays)
        : DefaultUnscheduledDays;

    /// Last day of a span of <see cref="DefaultDays"/> working days starting on (or after) <paramref name="start"/>.
    internal static DateTime DefaultDue(DateTime start, decimal? estimatedHours, IEnumerable<DateTime> holidays)
    {
        var off = holidays.Select(h => h.Date).ToHashSet();
        return WorkingDays.AddWorkingDays(start.Date, DefaultDays(estimatedHours) - 1, off.Contains);
    }
}
