using IPop.Application.Notifications;
using Xunit;

namespace IPop.Tests;

public sealed class ImportantOnlyRosterTests
{
    /// Every spelling BIGIS found on prod (specs/notif-build.md, "Data jabatan"), and what the owner decided.
    [Theory]
    [InlineData("DIRECTOR", "director")]
    [InlineData("PRESIDENT DIRECTOR", "director")]
    [InlineData("Direktur Utama", "director")]
    [InlineData("BOD", "director")]
    [InlineData("GM", "gm")]
    [InlineData("OPERATIONAL GM", "gm")]
    [InlineData("General  Manager", "gm")]
    [InlineData("GENERAL-MANAGER HC", "gm")]
    [InlineData("Head of ICT", "head")]
    [InlineData("MANAGER", "manager")]
    [InlineData("Finance Manager", "manager")]
    [InlineData("PLANT MGR.", "manager")]
    [InlineData("MANAGER/HC", "manager")]
    [InlineData("ASST MANAGER", null)]
    [InlineData("ASST. MANAGER", null)]
    [InlineData("ASST.MANAGER", null)]
    [InlineData("Asst. Manager 1", null)]
    [InlineData("ASSISTANT MANAGER", null)]
    [InlineData("OPERATIONAL GM ASSISTANT", null)]
    [InlineData("BOD HELPER", null)]
    [InlineData("MANAGER TESTING", null)]
    [InlineData("HC SERVICES SUPERVISOR", null)]
    [InlineData("MANAGEMENT TRAINEE", null)]
    [InlineData("HEAD OFFICE CLERK", null)]
    [InlineData("SECTION HEAD", null)]
    [InlineData("GMP OFFICER", null)]
    [InlineData("OPERATOR", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void GroupOf_WholeWordsOnly_ExceptionsFirst(string? title, string? group) => Assert.Equal(group, ImportantOnlyRoster.GroupOf(title, "ignored"));

    [Fact]
    public void HrisDecides_AndTheTitleInIPopOnlyWhenHrisHasNone()
    {
        Assert.Null(ImportantOnlyRoster.GroupOf("OPERATOR", "MANAGER"));
        Assert.Equal("manager", ImportantOnlyRoster.GroupOf("  ", "MANAGER"));
        Assert.Null(ImportantOnlyRoster.GroupOf(null, null));
    }
}
