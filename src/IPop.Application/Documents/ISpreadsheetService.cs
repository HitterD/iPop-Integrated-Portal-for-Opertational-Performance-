namespace IPop.Application.Documents;

public interface ISpreadsheetService
{
    Task<byte[]> CreateSampleSpreadsheetAsync(string sheetName, IEnumerable<string[]> rows, CancellationToken ct = default);
    Task<byte[]> ConvertToPdfAsync(Stream excelStream, CancellationToken ct = default);
    /// Same, with <paramref name="fileName"/> picking the format (.xlsx, .xlsm, .xls, .csv).
    Task<byte[]> ConvertToPdfAsync(Stream excelStream, string fileName, CancellationToken ct = default) => ConvertToPdfAsync(excelStream, ct);
    /// Re-saves a workbook as .xlsx; <paramref name="fileName"/> picks the source format (.xls, .xlsm, .xlsx). Used to preview legacy .xls.
    Task<byte[]> ConvertToXlsxAsync(Stream excelStream, string fileName, CancellationToken ct = default) => throw new NotSupportedException();
    Task<List<string[]>> ReadSheetDataAsync(Stream excelStream, string? sheetName = null, CancellationToken ct = default);
    /// Number of worksheets; <paramref name="fileName"/> picks the format (.xlsx, .xlsm, .xls; .csv is always 1).
    Task<int> GetSheetCountAsync(Stream excelStream, string fileName, CancellationToken ct = default);
}
