using System.Reflection;
using Xunit;

namespace IPop.Tests;

/// <summary>"Open full view" (Files audit item 62): which files get the read-only ONLYOFFICE button, and where it points.</summary>
public class FilesFullViewTests
{
    private static readonly Type Page = typeof(IPop.Web.Pages.Files);

    [Theory]
    [InlineData("a.xlsx", true)]
    [InlineData("a.XLS", true)]
    [InlineData("a.docx", true)]
    [InlineData("a.doc", true)]
    [InlineData("a.pptx", true)]
    [InlineData("a.ppt", true)]
    [InlineData("a.pdf", false)]
    [InlineData("a.csv", false)]
    [InlineData("a.png", false)]
    public void Full_view_is_offered_for_xlsx_xls_docx_doc_pptx_ppt_only(string name, bool expected)
    {
        var m = Page.GetMethod("IsFullViewable", BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.Equal(expected, (bool)m.Invoke(null, [name])!);
    }
}
