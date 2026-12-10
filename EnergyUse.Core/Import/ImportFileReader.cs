using System.Globalization;
using System.Text;
using EnergyUse.Models;
using OfficeOpenXml;

namespace EnergyUse.Core.Import;

public static class ImportFileReader
{
    private static readonly string[] CsvDateHeaders = ["Date", "RegistrationDate", "OpnameDatum", "Datum"];

    public static List<MeterReading> Read(string fileName, ImportDefinition definition, EnergyType energyType, Meter? meter)
    {
        if (!definition.AcceptsExtension(Path.GetExtension(fileName)))
            throw new InvalidDataException($"Select a {definition.Extension} file for {definition.Name}.");
        if (definition.RequiredUnit != null && !string.Equals(energyType.UnitId, definition.RequiredUnit, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"{definition.Name} requires an energy type measured in {definition.RequiredUnit}.");

        if (!definition.IsExcel)
            return ReadCsv(fileName, definition, energyType, meter);

        ExcelPackage.License.SetNonCommercialPersonal("Albert634515");
        using var stream = File.OpenRead(fileName);
        using var workbook = new ExcelPackage(stream);
        var worksheet = string.IsNullOrEmpty(definition.Worksheet)
            ? workbook.Workbook.Worksheets.FirstOrDefault()
            : workbook.Workbook.Worksheets[definition.Worksheet];
        if (worksheet == null)
            throw new InvalidDataException(string.IsNullOrEmpty(definition.Worksheet)
                ? "The Excel file has no worksheets."
                : $"{definition.Name} requires the worksheet '{definition.Worksheet}'.");
        return readRows(worksheet, definition, energyType, meter);
    }

    private static List<MeterReading> ReadCsv(string fileName, ImportDefinition definition, EnergyType energyType, Meter? meter)
    {
        ExcelPackage.License.SetNonCommercialPersonal("Albert634515");
        using var package = new ExcelPackage();
        var sheet = package.Workbook.Worksheets.Add("Import");
        var format = new ExcelTextFormat
        {
            Delimiter = definition.Delimiter,
            Culture = new CultureInfo(CultureInfo.CurrentCulture.Name),
            Encoding = new UTF8Encoding(),
            EOL = "\n"
        };
        format.Culture.DateTimeFormat.ShortDatePattern = "yyyy-MM-dd";
        var csv = File.ReadAllText(fileName, format.Encoding).Replace("\r\n", "\n").Replace('\r', '\n');
        sheet.Cells["A1"].LoadFromText(csv, format);
        return readRows(sheet, definition, energyType, meter);
    }

    private static List<MeterReading> readRows(ExcelWorksheet sheet, ImportDefinition definition, EnergyType energyType, Meter? meter)
    {
        var columns = definition.Columns;
        var isDelimited = !definition.IsExcel;
        var culture = definition.CultureName == null ? CultureInfo.CurrentCulture : CultureInfo.GetCultureInfo(definition.CultureName);
        if (definition.ExpectedHeaders != null &&
            !columns.Mapped.Select(column => sheet.Cells[definition.RowsBeforeData, column].Text.Trim())
                .SequenceEqual(definition.ExpectedHeaders.Split('|'), StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException($"Unexpected {definition.Name} column headers on row {definition.RowsBeforeData}.");

        List<MeterReading> readings = [];
        var firstNonEmptyRow = true;
        var lastRow = sheet.Dimension?.End.Row ?? 0;
        var lastColumn = sheet.Dimension?.End.Column ?? 1;
        for (var row = definition.RowsBeforeData + 1; row <= lastRow; row++)
        {
            if (sheet.Cells[row, 1, row, lastColumn].All(cell => string.IsNullOrWhiteSpace(cell.Text)))
                continue;

            var date = sheet.Cells[row, columns.Date];
            var isHeader = isDelimited && definition.RowsBeforeData == 0 && firstNonEmptyRow &&
                CsvDateHeaders.Contains(date.Text.Trim(), StringComparer.OrdinalIgnoreCase);
            firstNonEmptyRow = false;
            if (isHeader) continue;

            try
            {
                if (string.IsNullOrWhiteSpace(date.Text))
                    throw new FormatException("A date is required.");
                var reading = isDelimited ? new CsvMeterReading { SourceRow = row } : new SourceMeterReading { SourceRow = row };
                reading.Id = 0;
                reading.EnergyTypeId = energyType.Id;
                reading.MeterId = meter?.Id;
                reading.RegistrationDate = definition.IsExcel && date.Value is double serial
                    ? DateTime.FromOADate(serial + (sheet.Workbook.Date1904 ? 1462 : 0))
                    : Convert.ToDateTime(date.Value, culture);
                reading.RateNormal = readValue(columns.RateNormal, required: true);
                reading.RateLow = readValue(columns.RateLow, required: !definition.AllowBlankReadings);
                reading.ReturnDeliveryNormal = readValue(columns.ReturnNormal, required: !definition.AllowBlankReadings);
                reading.ReturnDeliveryLow = readValue(columns.ReturnLow, required: !definition.AllowBlankReadings);
                if (definition.SkipZeroReadings && reading.RateNormal == 0 && reading.RateLow == 0 &&
                    reading.ReturnDeliveryNormal == 0 && reading.ReturnDeliveryLow == 0)
                    continue;

                readings.Add(reading);
            }
            catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException or ArgumentException)
            {
                var formatName = definition.FileType == ImportFileType.CSV ? "CSV" : definition.Name;
                throw new InvalidDataException($"Invalid {formatName} data on source row {row}: {ex.Message}", ex);
            }

            decimal readValue(int? column, bool required)
            {
                if (!column.HasValue) return 0;
                var cell = sheet.Cells[row, column.Value];
                if (required && string.IsNullOrWhiteSpace(cell.Text))
                    throw new FormatException($"A meter reading is required in cell {cell.Address}.");
                return Convert.ToDecimal(cell.Value, culture);
            }
        }
        return readings;
    }
}
