using System.Globalization;
using System.Text.Json.Serialization;
using OfficeOpenXml;

namespace EnergyUse.Core.Import;

public enum ImportFileType { CSV, TXT, XLSX }
public enum ImportSeparator { Semicolon, Comma, Tab, Pipe }

public sealed record ImportDefinition(string Id, string Name, ImportFileType FileType, ImportColumns Columns)
{
    public ImportSeparator Separator { get; init; }
    public int RowsBeforeData { get; init; }
    public string Worksheet { get; init; } = "";
    public bool SkipZeroReadings { get; init; }
    [JsonInclude]
    public bool IsBuiltIn { get; internal init; }
    public bool AllowTextExtension { get; init; }
    public bool AllowBlankReadings { get; init; }
    public string? ExpectedHeaders { get; init; }
    public string? RequiredUnit { get; init; }
    public string? CultureName { get; init; }

    [JsonIgnore]
    public string Extension => $".{FileType.ToString().ToLowerInvariant()}";
    [JsonIgnore]
    public string FileFilter => acceptsCsvAndTxt
        ? $"{Name} (*.csv, *.txt)|*.csv;*.txt"
        : $"{Name} (*{Extension})|*{Extension}";

    internal bool IsExcel => FileType == ImportFileType.XLSX;
    private bool acceptsCsvAndTxt => AllowTextExtension && FileType == ImportFileType.CSV;

    internal char Delimiter => Separator switch
    {
        ImportSeparator.Comma => ',',
        ImportSeparator.Tab => '\t',
        ImportSeparator.Pipe => '|',
        _ => ';'
    };

    public bool AcceptsExtension(string extension) =>
        string.Equals(extension, Extension, StringComparison.OrdinalIgnoreCase) ||
        (acceptsCsvAndTxt && string.Equals(extension, ".txt", StringComparison.OrdinalIgnoreCase));

    public string LastFileSetting(long? meterId) => $"{meterId}LastImportFile.{Id}";
}

public sealed record ImportColumns(int Date, int RateNormal, int? RateLow = null, int? ReturnNormal = null, int? ReturnLow = null)
{
    internal IEnumerable<int> Mapped => new int?[] { Date, RateNormal, RateLow, ReturnNormal, ReturnLow }.OfType<int>();
}

public sealed class ImportDefinitionDraft
{
    private readonly string _id;
    private readonly ImportDefinition? _original;

    public ImportDefinitionDraft(ImportDefinition? definition)
    {
        _original = definition;
        _id = definition?.Id ?? Guid.NewGuid().ToString("N");
        Name = definition?.Name ?? "";
        FileType = definition?.FileType ?? ImportFileType.CSV;
        Separator = definition?.Separator ?? ImportSeparator.Semicolon;
        Worksheet = definition?.Worksheet ?? "";
        RowsBeforeData = (definition?.RowsBeforeData ?? 1).ToString(CultureInfo.InvariantCulture);
        DateColumn = columnName(definition?.Columns.Date ?? 1);
        RateNormalColumn = columnName(definition?.Columns.RateNormal ?? 2);
        RateLowColumn = columnName(definition?.Columns.RateLow);
        ReturnNormalColumn = columnName(definition?.Columns.ReturnNormal);
        ReturnLowColumn = columnName(definition?.Columns.ReturnLow);
        SkipZeroReadings = definition?.SkipZeroReadings ?? false;
    }

    public string Name { get; set; }
    public ImportFileType FileType { get; set; }
    public ImportSeparator Separator { get; set; }
    public string Worksheet { get; set; }
    public string RowsBeforeData { get; set; }
    public string DateColumn { get; set; }
    public string RateNormalColumn { get; set; }
    public string RateLowColumn { get; set; }
    public string ReturnNormalColumn { get; set; }
    public string ReturnLowColumn { get; set; }
    public bool SkipZeroReadings { get; set; }

    public bool HasChanges
    {
        get
        {
            var original = new ImportDefinitionDraft(_original);
            return (Name, FileType, Separator, Worksheet, RowsBeforeData, DateColumn, RateNormalColumn, RateLowColumn,
                    ReturnNormalColumn, ReturnLowColumn, SkipZeroReadings) !=
                   (original.Name, original.FileType, original.Separator, original.Worksheet, original.RowsBeforeData,
                    original.DateColumn, original.RateNormalColumn, original.RateLowColumn, original.ReturnNormalColumn,
                    original.ReturnLowColumn, original.SkipZeroReadings);
        }
    }

    public ImportDefinition Build()
    {
        var date = parseColumn(DateColumn, "Date") ?? throw new ArgumentException("Enter a column for Date.");
        var normal = parseColumn(RateNormalColumn, "Normal reading") ?? throw new ArgumentException("Enter a column for Normal reading.");
        if (!int.TryParse(RowsBeforeData, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rows))
            throw new ArgumentException("Enter a whole number for Rows before data.");

        var columns = new ImportColumns(date, normal, parseColumn(RateLowColumn, "Low reading"),
            parseColumn(ReturnNormalColumn, "Return normal"), parseColumn(ReturnLowColumn, "Return low"));
        var worksheet = FileType == ImportFileType.XLSX ? Worksheet.Trim() : "";
        var sameWorkbookLayout = FileType == ImportFileType.XLSX && _original?.FileType == FileType &&
            _original.Columns == columns && _original.Worksheet == worksheet && _original.RowsBeforeData == rows;
        return new ImportDefinition(_id, Name.Trim(), FileType, columns)
        {
            Separator = FileType == ImportFileType.XLSX ? ImportSeparator.Semicolon : Separator,
            Worksheet = worksheet,
            RowsBeforeData = rows,
            SkipZeroReadings = SkipZeroReadings,
            IsBuiltIn = _original?.IsBuiltIn == true,
            AllowTextExtension = _original?.AllowTextExtension == true,
            AllowBlankReadings = _original?.AllowBlankReadings == true && _original.Columns == columns && FileType != ImportFileType.XLSX,
            ExpectedHeaders = sameWorkbookLayout ? _original?.ExpectedHeaders : null,
            RequiredUnit = sameWorkbookLayout ? _original?.RequiredUnit : null,
            CultureName = sameWorkbookLayout ? _original?.CultureName : null
        };
    }

    private static string columnName(int? column) => column.HasValue ? ExcelCellAddress.GetColumnLetter(column.Value) : "";

    private static int? parseColumn(string input, string field)
    {
        var value = input.Trim().ToUpperInvariant();
        if (value.Length == 0) return null;
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var column) && column is >= 1 and <= 16384)
            return column;
        if (value.Length <= 3 && value.All(letter => letter is >= 'A' and <= 'Z'))
        {
            column = value.Aggregate(0, (index, letter) => index * 26 + letter - 'A' + 1);
            if (column <= 16384) return column;
        }
        throw new ArgumentException($"Enter a column from A to XFD or 1 to 16384 for {field}.");
    }
}
