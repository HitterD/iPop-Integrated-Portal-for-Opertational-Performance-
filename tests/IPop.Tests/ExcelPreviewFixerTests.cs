using System.IO.Compression;
using System.Text;
using IPop.Web.Components;
using Radzen.Documents.Spreadsheet;
using Xunit;

namespace IPop.Tests;

/// <summary>Files audit item 62 (P-1 … P-4, P-9): what Excel stored must win over what Radzen would work out.</summary>
public class ExcelPreviewFixerTests
{
    private const string Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    // 1x1 transparent PNG.
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    internal static byte[] Package()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, string xml) { using var w = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false)); w.Write(xml); }
            Add("[Content_Types].xml", """<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="xml" ContentType="application/xml"/><Default Extension="png" ContentType="image/png"/></Types>""");
            Add("_rels/.rels", $"""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="{Rel}/officeDocument" Target="xl/workbook.xml"/></Relationships>""");
            Add("xl/workbook.xml", $"""
                <workbook xmlns="{Main}" xmlns:r="{Rel}"><bookViews><workbookView activeTab="2"/></bookViews><sheets>
                <sheet name="Template" sheetId="1" state="hidden" r:id="rId1"/><sheet name="Other" sheetId="2" r:id="rId2"/><sheet name="Main" sheetId="3" r:id="rId3"/><sheet name="Collapsed" sheetId="4" r:id="rId4"/></sheets></workbook>
                """);
            Add("xl/_rels/workbook.xml.rels", """
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                <Relationship Id="rId1" Type="x" Target="worksheets/sheet1.xml"/><Relationship Id="rId2" Type="x" Target="worksheets/sheet2.xml"/><Relationship Id="rId3" Type="x" Target="worksheets/sheet3.xml"/><Relationship Id="rId4" Type="x" Target="worksheets/sheet4.xml"/></Relationships>
                """);
            // si 0 is rich text (two runs), si 1 has a phonetic run: Radzen counts every <t>, so "World" would be index 3.
            Add("xl/sharedStrings.xml", $"""
                <sst xmlns="{Main}"><si><r><t>Hel</t></r><r><t>lo</t></r></si><si><t>World</t><rPh sb="0" eb="1"><t>ふりがな</t></rPh></si><si><t>Plain</t></si><si><t>00123</t></si></sst>
                """);
            Add("xl/styles.xml", $"""<styleSheet xmlns="{Main}"><fonts count="1"><font><sz val="11"/><name val="Calibri"/></font></fonts><fills count="1"><fill><patternFill patternType="none"/></fill></fills><borders count="1"><border/></borders><cellXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellXfs></styleSheet>""");
            Add("xl/worksheets/sheet1.xml", $"""<worksheet xmlns="{Main}"><sheetData><row r="1"><c r="A1" t="s"><v>2</v></c></row></sheetData></worksheet>""");
            Add("xl/worksheets/sheet2.xml", $"""<worksheet xmlns="{Main}"><sheetData><row r="1"><c r="A1" t="s"><v>2</v></c></row></sheetData></worksheet>""");
            // zeroHeight: every row is hidden unless the sheet lists it without hidden; the row without r follows row 1.
            Add("xl/worksheets/sheet4.xml", $"""<worksheet xmlns="{Main}"><sheetFormatPr defaultRowHeight="15" zeroHeight="1"/><sheetData><row r="1"><c r="A1" t="s"><v>2</v></c></row><row><c r="A2" t="s"><v>2</v></c></row><row r="4" hidden="1"><c r="A4" t="s"><v>2</v></c></row></sheetData></worksheet>""");
            Add("xl/worksheets/sheet3.xml", $"""
                <worksheet xmlns="{Main}" xmlns:r="{Rel}"><cols><col min="1" max="1" width="10" customWidth="1"/><col min="2" max="2" width="10" customWidth="1"/><col min="3" max="3" width="10" customWidth="1" hidden="1"/></cols>
                <sheetData>
                <row r="1"><c r="A1" t="s"><v>0</v></c><c r="B1" t="s"><v>1</v></c><c r="C1" t="s"><v>2</v></c></row>
                <row r="2" hidden="1"><c r="A2" t="s"><v>2</v></c></row>
                <row r="3"><c r="A3"><f>NOSUCHFUNCTION(1)</f><v>42</v></c><c r="B3" t="str"><f>NOSUCHFUNCTION(2)</f><v>cached text</v></c><c r="C3" t="e"><f>1/0</f><v>#DIV/0!</v></c><c r="D3" t="b"><f>TRUE()</f><v>1</v></c></row>
                <row r="4"><c r="A4" t="inlineStr"><is><r><t>In</t></r><r><t>line</t></r><rPh sb="0" eb="1"><t>x</t></rPh></is></c><c r="B4" t="str"><f>TEXT(1,"0000")</f><v>0012</v></c><c r="C4" t="str"><f>"3/4"</f><v>3/4</v></c><c r="D4" t="str"><f>"TRUE"</f><v>TRUE</v></c><c r="E4" t="s"><v>3</v></c></row>
                </sheetData><drawing r:id="rId1"/></worksheet>
                """);
            Add("xl/worksheets/_rels/sheet3.xml.rels", $"""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="{Rel}/drawing" Target="../drawings/drawing1.xml"/></Relationships>""");
            Add("xl/drawings/drawing1.xml", $"""
                <xdr:wsDr xmlns:xdr="http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:r="{Rel}">
                <xdr:twoCellAnchor><xdr:from><xdr:col>0</xdr:col><xdr:colOff>95250</xdr:colOff><xdr:row>3</xdr:row><xdr:rowOff>0</xdr:rowOff></xdr:from><xdr:to><xdr:col>2</xdr:col><xdr:colOff>190500</xdr:colOff><xdr:row>5</xdr:row><xdr:rowOff>0</xdr:rowOff></xdr:to>
                <xdr:pic><xdr:nvPicPr><xdr:cNvPr id="2" name="Logo"/><xdr:cNvPicPr/></xdr:nvPicPr><xdr:blipFill><a:blip r:embed="rId1"/></xdr:blipFill><xdr:spPr/></xdr:pic><xdr:clientData/></xdr:twoCellAnchor></xdr:wsDr>
                """);
            Add("xl/drawings/_rels/drawing1.xml.rels", $"""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="{Rel}/image" Target="../media/image1.png"/></Relationships>""");
            using (var s = zip.CreateEntry("xl/media/image1.png").Open()) s.Write(Png);
        }
        return ms.ToArray();
    }

    private static (Workbook Wb, int Selected, Worksheet Main) Load()
    {
        var prepared = ExcelPreviewFixer.Prepare(Package());
        var wb = Workbook.LoadFromStream(new MemoryStream(prepared.Bytes));
        var selected = ExcelPreviewFixer.Apply(wb, prepared);
        return (wb, selected, wb.GetSheet("Main")!);
    }

    [Fact]
    public void Rich_text_and_phonetic_runs_do_not_shift_later_shared_strings()
    {
        var (_, _, ws) = Load();
        Assert.Equal("Hello", ws.Cells[0, 0].Value);
        Assert.Equal("World", ws.Cells[0, 1].Value);
    }

    [Fact]
    public void Cached_formula_results_replace_recalculation()
    {
        var (_, _, ws) = Load();
        Assert.Equal(42d, ws.Cells[2, 0].Value);
        Assert.Equal("cached text", ws.Cells[2, 1].Value);
        Assert.Equal("#DIV/0!", ws.Cells[2, 2].Value);
        Assert.Equal(true, ws.Cells[2, 3].Value);
        Assert.Null(ws.Cells[2, 0].Formula);
    }

    [Fact]
    public void Inline_strings_show_their_text()
    {
        var (_, _, ws) = Load();
        Assert.Equal("Inline", ws.Cells[3, 0].Value);   // rich runs joined, phonetic run left out
    }

    [Fact]
    public void Text_results_and_number_like_strings_stay_text()
    {
        var (_, _, ws) = Load();
        Assert.Equal("0012", ws.Cells[3, 1].Value);   // cached TEXT() result, not 12
        Assert.Equal("3/4", ws.Cells[3, 2].Value);    // not a date
        Assert.Equal("TRUE", ws.Cells[3, 3].Value);   // not a boolean
        Assert.Equal("00123", ws.Cells[3, 4].Value);  // plain shared string with leading zeros
        Assert.Equal(CellDataType.String, ws.Cells[3, 1].ValueType);
    }

    [Fact]
    public void Rows_are_hidden_by_default_when_the_sheet_says_zeroHeight()
    {
        var collapsed = Load().Wb.GetSheet("Collapsed")!;
        Assert.False(collapsed.Rows.IsHidden(0));
        Assert.False(collapsed.Rows.IsHidden(1));   // <row> without r is row 2
        Assert.True(collapsed.Rows.IsHidden(2));    // not listed: hidden by default
        Assert.True(collapsed.Rows.IsHidden(3));    // listed with hidden="1"
    }

    [Fact]
    public void Hidden_sheets_are_dropped_and_the_active_tab_opens()
    {
        var (wb, selected, _) = Load();
        Assert.Equal(["Other", "Main", "Collapsed"], wb.Sheets.Select(s => s.Name));
        Assert.Equal(1, selected);
    }

    [Fact]
    public void Hidden_rows_and_columns_are_hidden()
    {
        var (_, _, ws) = Load();
        Assert.True(ws.Rows.IsHidden(1));
        Assert.False(ws.Rows.IsHidden(0));
        Assert.True(ws.Columns.IsHidden(2));
        Assert.False(ws.Columns.IsHidden(1));
    }

    [Fact]
    public void Two_cell_image_gets_its_real_size()
    {
        var (_, _, ws) = Load();
        var image = Assert.Single(ws.Images);
        Assert.Equal(DrawingAnchorMode.OneCellAnchor, image.AnchorMode);
        // cols 0 and 1 (visible) minus the 10px start offset plus the 20px end offset.
        var expected = ws.Columns[0] + ws.Columns[1] - 10 + 20;
        Assert.Equal(expected, image.Width, 3);
        Assert.Equal(ws.Rows[3] + ws.Rows[4], image.Height, 3);
    }

    [Fact]
    public void Not_an_xlsx_throws_so_the_viewer_can_fall_back()
        => Assert.ThrowsAny<Exception>(() => ExcelPreviewFixer.Prepare(Encoding.UTF8.GetBytes("not a zip")));
}
