// Projects page, phone: the quick chips above the List (theme B1). Same switches as the "My tasks" / "Overdue only" boxes in the Project sheet.
namespace IPop.Web.Pages;

public partial class Projects
{
    private void SetPhoneQuickFilter(string chip)
    {
        myTasksOnly = chip == "mine";
        overdueOnly = chip == "late";
    }
}
