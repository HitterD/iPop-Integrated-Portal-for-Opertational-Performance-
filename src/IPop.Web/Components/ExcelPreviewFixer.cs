using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;
using Radzen.Documents.Spreadsheet;

namespace IPop.Web.Components;

/// <summary>
/// Makes Radzen's XLSX reader show what Excel shows (Files audit item 62, P-1 … P-4, P-9, P-10).
/// Radzen 11.2.2 re-evaluates every formula and ignores the cached results, mis-numbers rich-text shared
/// strings, and ignores hidden sheets/rows/columns and the active tab. The preview is read-only, so:
/// <see cref="Prepare"/> rewrites the package before Radzen reads it (formulas stripped, shared strings flattened)
/// and <see cref="Apply"/> then restores Excel's own values and layout on the loaded workbook.
/// </summary>
public static class ExcelPreviewFixer
{
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/package/2006/relationships";

    /// <summary>What Excel stored for one sheet that Radzen does not read.</summary>
    public sealed record SheetFacts(string Name, bool Visible, HashSet<int> HiddenRows,
        List<(int First, int Last)> HiddenColumns, List<(int Row, int Column, object Value)> Cached);

    /// <summary>The package to hand to Radzen, plus the facts <see cref="Apply"/> needs afterwards.</summary>
    public sealed record Prepared(byte[] Bytes, IReadOnlyList<SheetFacts> Sheets, string? ActiveSheet);

    /// <summary>Throws when the bytes are not a readable XLSX package; callers fall back to the original bytes.</summary>
    public static Prepared Prepare(byte[] xlsx)
    {
        using var input = new ZipArchive(new MemoryStream(xlsx), ZipArchiveMode.Read);
        var workbook = Load(input, "xl/workbook.xml") ?? throw new InvalidDataException("workbook.xml not found");
        var ns = workbook.Root!.Name.Namespace;
        var targets = (Load(input, "xl/_rels/workbook.xml.rels")?.Root?.Elements(Rel + "Relationship") ?? [])
            .ToDictionary(r => (string)r.Attribute("Id")!, r => (string)r.Attribute("Target")!);

        var sheetEntries = new Dictionary<string, SheetFacts>();   // zip entry name -> facts
        var all = new List<SheetFacts>();
        var names = new List<string>();
        foreach (var s in workbook.Descendants(ns + "sheet"))
        {
            var name = (string?)s.Attribute("name");
            var id = (string?)s.Attribute(R + "id");
            if (name is null || id is null || !targets.TryGetValue(id, out var target)) continue;
            var facts = new SheetFacts(name, ((string?)s.Attribute("state") ?? "visible") == "visible", [], [], []);
            all.Add(facts);
            names.Add(name);
            sheetEntries[EntryName(target)] = facts;
        }
        var active = (int?)workbook.Descendants(ns + "workbookView").FirstOrDefault()?.Attribute("activeTab") ?? 0;

        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in input.Entries)
            {
                var target = zip.CreateEntry(entry.FullName, entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) ? CompressionLevel.Fastest : CompressionLevel.NoCompression);
                using var dest = target.Open();
                if (entry.FullName == "xl/sharedStrings.xml") Flatten(entry).Save(dest);
                else if (sheetEntries.TryGetValue(entry.FullName, out var facts)) Strip(entry, facts).Save(dest);
                else { using var src = entry.Open(); src.CopyTo(dest); }
            }
        }
        return new Prepared(output.ToArray(), all, active >= 0 && active < names.Count ? names[active] : null);
    }

    /// <summary>
    /// Re-applies Excel's view of the workbook Radzen loaded from <see cref="Prepared.Bytes"/>. Returns the index
    /// of the sheet to open (Excel's active tab, among the sheets that stay).
    /// </summary>
    public static int Apply(Workbook wb, Prepared prepared)
    {
        var keep = new List<Worksheet>();
        var drop = new List<Worksheet>();
        foreach (var facts in prepared.Sheets)
        {
            if (wb.GetSheet(facts.Name) is not { } ws) continue;
            if (!facts.Visible) { drop.Add(ws); continue; }
            keep.Add(ws);
            ApplyLayout(ws, facts);
            ReanchorImages(ws);
        }
        // A workbook with nothing visible is still better shown than blank.
        if (keep.Count > 0) foreach (var ws in drop) wb.RemoveSheet(ws);
        var activeSheet = prepared.ActiveSheet is null ? null : wb.GetSheet(prepared.ActiveSheet);
        return activeSheet is null ? 0 : Math.Max(0, wb.IndexOf(activeSheet));
    }

    private static void ApplyLayout(Worksheet ws, SheetFacts facts)
    {
        ws.Rows.BeginUpdate();
        ws.Columns.BeginUpdate();
        foreach (var r in facts.HiddenRows) if (r < ws.RowCount) ws.Rows.Hide(r);
        foreach (var (first, last) in facts.HiddenColumns)
            for (var c = first; c <= last && c < ws.ColumnCount; c++) ws.Columns.Hide(c);
        foreach (var (row, column, value) in facts.Cached)
            if (row < ws.RowCount && column < ws.ColumnCount) ws.Cells[row, column].Value = value;
        ws.Rows.EndUpdate();
        ws.Columns.EndUpdate();
    }

    /// <summary>
    /// Radzen sizes a two-cell anchor as the whole from..to rectangle plus both offsets, then clips to it; the
    /// right size is the visible cells between the anchors minus the start offset plus the end offset (P-3).
    /// </summary>
    private static void ReanchorImages(Worksheet ws)
    {
        foreach (var image in ws.Images)
        {
            if (image.AnchorMode != DrawingAnchorMode.TwoCellAnchor || image.To is not { } to) continue;
            double w = to.ColumnOffset - image.From.ColumnOffset, h = to.RowOffset - image.From.RowOffset;
            for (var c = image.From.Column; c < to.Column; c++) if (!ws.Columns.IsHidden(c)) w += ws.Columns[c];
            for (var r = image.From.Row; r < to.Row; r++) if (!ws.Rows.IsHidden(r)) h += ws.Rows[r];
            image.AnchorMode = DrawingAnchorMode.OneCellAnchor;
            image.Width = Math.Max(w, 0);
            image.Height = Math.Max(h, 0);
        }
    }

    /// <summary>One <c>&lt;t&gt;</c> per <c>&lt;si&gt;</c>: Radzen numbers the strings by counting every <c>&lt;t&gt;</c> (P-1).</summary>
    private static XDocument Flatten(ZipArchiveEntry entry)
    {
        using var s = entry.Open();
        var doc = XDocument.Load(s);
        var ns = doc.Root!.Name.Namespace;
        foreach (var si in doc.Root.Elements(ns + "si").ToList())
        {
            // Plain <t> plus rich-text runs; phonetic runs (<rPh>) are not part of the cell text.
            var text = string.Concat(si.Elements(ns + "t").Concat(si.Elements(ns + "r").Elements(ns + "t")).Select(t => t.Value));
            si.ReplaceAll(new XElement(ns + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), text));
        }
        return doc;
    }

    /// <summary>Reads hidden rows/columns and cached formula results into <paramref name="facts"/>, then drops the formulas.</summary>
    private static XDocument Strip(ZipArchiveEntry entry, SheetFacts facts)
    {
        using var s = entry.Open();
        var doc = XDocument.Load(s);
        var ns = doc.Root!.Name.Namespace;
        foreach (var row in doc.Descendants(ns + "row"))
        {
            if ((string?)row.Attribute("hidden") is "1" or "true" && (int?)row.Attribute("r") is { } rn) facts.HiddenRows.Add(rn - 1);
            foreach (var cell in row.Elements(ns + "c"))
            {
                if (cell.Element(ns + "f") is not { } f) continue;
                f.Remove();
                if (cell.Element(ns + "v") is not { } v || (string?)cell.Attribute("r") is not { } address) continue;
                var at = CellRef.Parse(address);
                var type = (string?)cell.Attribute("t") ?? "n";
                object value = type switch
                {
                    "b" => v.Value == "1",
                    "str" or "e" or "inlineStr" => v.Value,
                    _ => double.TryParse(v.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : v.Value,
                };
                facts.Cached.Add((at.Row, at.Column, value));
            }
        }
        foreach (var col in doc.Descendants(ns + "col"))
        {
            if ((string?)col.Attribute("hidden") is not ("1" or "true")) continue;
            if ((int?)col.Attribute("min") is { } min && (int?)col.Attribute("max") is { } max)
                facts.HiddenColumns.Add((min - 1, Math.Min(max - 1, 16383)));
        }
        return doc;
    }

    private static XDocument? Load(ZipArchive zip, string name)
    {
        if (zip.GetEntry(name) is not { } entry) return null;
        using var s = entry.Open();
        return XDocument.Load(s);
    }

    private static string EntryName(string target)
    {
        target = target.Replace('\\', '/').TrimStart('/');
        return target.StartsWith("xl/", StringComparison.Ordinal) ? target : "xl/" + target;
    }
}
