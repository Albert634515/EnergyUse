using EnergyUse.Core.Context;
using EnergyUse.Core.Import;
using EnergyUse.Core.Manager;
using EnergyUse.Models;
using Microsoft.Data.Sqlite;
using System.IO.Compression;
using Xunit;

namespace EnergyUse.Tests;

public class MeterReadingImportTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"energy-import-{Guid.NewGuid():N}");
    private string database => Path.Combine(_directory, "test.db");
    private MeterReadingImport importer => new(database);
    private ImportDefinition greenChoice => new ImportDefinitionStore(database).Load()
        .Single(definition => definition.Id == "GreenChoice");
    private ImportDefinition eneco => new ImportDefinitionStore(database).Load().Single(definition => definition.Id == "Eneco");
    private static readonly DateTime day = new(2026, 1, 10);

    public MeterReadingImportTests()
    {
        Directory.CreateDirectory(_directory);
        using var context = new EnergyUseContext(database);
        context.Addresses.Add(new Address { Id = 1, Description = "Import address", DefaultTariffGroupId = 1, GeneralTariffGroupId = 1 });
        context.Meters.Add(new Meter { Id = 1, Description = "Meter one", AddressId = 1, EnergyTypeId = 1, ActiveFrom = day.AddYears(-1) });
        context.SaveChanges();
    }

    [Fact]
    public async Task PreviewClassifiesRowsWithoutChangingDatabase()
    {
        add(0, 100);
        add(1, 110);
        var preview = await prepare(row(0, 100), row(1, 115), row(2, 120));
        Assert.Equal(1, preview.NewCount);
        Assert.Equal(1, preview.ChangedCount);
        Assert.Equal(1, preview.UnchangedCount);
        Assert.Equal(0, preview.ConflictCount);
        using var verify = new EnergyUseContext(database);
        Assert.Equal(2, verify.MeterReadings.Count());
        Assert.Equal(110, verify.MeterReadings.Single(r => r.RegistrationDate == day.AddDays(1)).RateNormal);
    }

    [Fact]
    public async Task ConflictingCsvRowsRequireExplicitChoiceAndSaveChosenValuesOnly()
    {
        var preview = await prepare(row(0, 100), row(0, 200));
        var conflict = Assert.Single(preview.Rows);
        Assert.Equal(ImportStatus.Conflict, conflict.Status);
        Assert.Equal("2, 3", conflict.SourceRows);
        Assert.Equal(1, preview.UnresolvedCount);
        await Assert.ThrowsAsync<InvalidOperationException>(() => importer.SaveAsync(preview));
        conflict.SelectedChoice = conflict.Choices[2];
        Assert.Equal(1, await importer.SaveAsync(preview));
        using var verify = new EnergyUseContext(database);
        var saved = Assert.Single(verify.MeterReadings);
        Assert.Equal(200, saved.RateNormal);
        Assert.Equal(1, saved.MeterId);
        Assert.Equal(1, saved.EnergyTypeId);
    }

    [Fact]
    public async Task IdenticalCsvRowsAreVisibleButInsertedOnlyOnceAndReimportIsUnchanged()
    {
        var preview = await prepare(row(0, 100), row(0, 100));
        Assert.Equal(2, preview.SourceCount);
        Assert.Equal(1, preview.ExtraSourceRows);
        Assert.Equal(1, preview.NewCount);
        Assert.Equal(1, await importer.SaveAsync(preview));
        var repeated = await prepare(row(0, 100), row(0, 100));
        Assert.Equal(1, repeated.UnchangedCount);
        Assert.Equal(0, await importer.SaveAsync(repeated));
        using var verify = new EnergyUseContext(database);
        Assert.Single(verify.MeterReadings);
    }

    [Fact]
    public async Task SkippedChangesPreserveStoredReadings()
    {
        add(0, 100);
        var preview = await prepare(row(0, 200), row(1, 300), row(1, 400));
        foreach (var item in preview.Rows) item.SelectedChoice = item.Choices[0];
        Assert.Equal(0, await importer.SaveAsync(preview));
        using var verify = new EnergyUseContext(database);
        Assert.Equal(100, Assert.Single(verify.MeterReadings).RateNormal);
    }

    [Fact]
    public async Task ExistingDuplicateDayIsBlockedAndNeverSilentlyOverwritten()
    {
        add(0, 100);
        add(0, 200);
        var preview = await prepare(row(0, 300), row(2, 400));
        Assert.Equal(2, preview.ConflictCount);
        Assert.All(preview.Rows, item => Assert.Single(item.Choices));
        foreach (var item in preview.Rows) item.SelectedChoice = item.Choices[0];
        Assert.Equal(0, await importer.SaveAsync(preview));
        using var verify = new EnergyUseContext(database);
        Assert.Equal(new[] { 100m, 200m }, verify.MeterReadings.OrderBy(item => item.Id).Select(item => item.RateNormal));
    }

    [Fact]
    public async Task HistoricalCorrectionRecalculatesNeighboursBeyondCsvRangeAndAllCounters()
    {
        add(-1, 90);
        add(0, 100);
        add(1, 130);
        var preview = await prepare(row(0, 110));
        Assert.Equal(1, await importer.SaveAsync(preview));
        using var verify = new EnergyUseContext(database);
        var stored = verify.MeterReadings.OrderBy(item => item.RegistrationDate).ToList();
        Assert.Equal(new[] { 20m, 20m, 0m }, stored.Select(item => item.DeltaNormal));
        Assert.Equal(new[] { 40m, 40m, 0m }, stored.Select(item => item.DeltaLow));
        Assert.Equal(new[] { 60m, 60m, 0m }, stored.Select(item => item.ReturnDeliveryDeltaNormal));
        Assert.Equal(new[] { 80m, 80m, 0m }, stored.Select(item => item.ReturnDeliveryDeltaLow));
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("inserted")]
    [InlineData("meter period")]
    public async Task DatabaseChangesSincePreviewAbortSave(string change)
    {
        add(0, 100);
        var preview = await prepare(row(0, 200), row(1, 300));
        using (var other = new EnergyUseContext(database))
        {
            if (change == "changed") other.MeterReadings.Single().RateNormal = 999;
            else if (change == "inserted") other.MeterReadings.Add(storedRow(1, 999));
            else other.Meters.Single().ActiveTill = day;
            other.SaveChanges();
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => importer.SaveAsync(preview));
        using var verify = new EnergyUseContext(database);
        Assert.DoesNotContain(verify.MeterReadings, item => item.RateNormal == 200 || item.RateNormal == 300);
    }

    [Fact]
    public async Task MissingAndOverlappingMetersAppearAsConflicts()
    {
        using (var context = new EnergyUseContext(database))
        {
            context.Meters.Single().ActiveTill = day.AddDays(1);
            context.Meters.Add(new Meter { Id = 2, Description = "Overlap", AddressId = 1, EnergyTypeId = 1, ActiveFrom = day, ActiveTill = day.AddDays(1) });
            context.SaveChanges();
        }
        var preview = await prepare(row(0, 100), row(3, 200));
        Assert.Equal(2, preview.ConflictCount);
        Assert.All(preview.Rows, item => Assert.Single(item.Choices));
    }

    [Fact]
    public async Task FileAcrossMeterReplacementUsesCorrectMeterAndDoesNotLinkDeltasAcrossMeters()
    {
        using (var context = new EnergyUseContext(database))
        {
            context.Meters.Single().ActiveTill = day;
            context.Meters.Add(new Meter { Id = 2, Description = "Replacement", AddressId = 1, EnergyTypeId = 1, ActiveFrom = day.AddDays(1) });
            context.SaveChanges();
        }
        var preview = await prepare(row(0, 1000), row(1, 10));
        Assert.Equal(new long?[] { 1, 2 }, preview.Rows.Select(item => item.MeterId));
        Assert.Equal(2, await importer.SaveAsync(preview));
        using var verify = new EnergyUseContext(database);
        Assert.All(verify.MeterReadings, item => Assert.Equal(0, item.DeltaNormal));
    }

    [Fact]
    public async Task SaveCannotBeRepeatedAndNegativeCountersAreRejected()
    {
        var preview = await prepare(row(0, 100));
        await importer.SaveAsync(preview);
        await Assert.ThrowsAsync<InvalidOperationException>(() => importer.SaveAsync(preview));
        await Assert.ThrowsAsync<InvalidDataException>(() => prepare(row(1, -100)));
    }

    [Fact]
    public async Task TransactionRollsBackAllRowsIfDatabaseRejectsOneInsert()
    {
        using (var db = new SqliteConnection($"Data Source={database}"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "CREATE TRIGGER RejectImport BEFORE INSERT ON MeterReadings WHEN NEW.RateNormal > 150 BEGIN SELECT RAISE(ABORT, 'test rejection'); END";
            command.ExecuteNonQuery();
        }
        var preview = await prepare(row(0, 100), row(1, 200));
        await Assert.ThrowsAnyAsync<Exception>(() => importer.SaveAsync(preview));
        using var verify = new EnergyUseContext(database);
        Assert.Empty(verify.MeterReadings);
        Assert.False(preview.IsSaved);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    public async Task CsvKeepsBlankLinePositionsAndReportsMalformedRow(string newline)
    {
        var file = Path.Combine(_directory, "import.csv");
        File.WriteAllText(file, string.Join(newline, "Date;Normal;Low;ReturnNormal;ReturnLow", "2026-01-10;100;0;0;0", ";;;;", "2026-01-11;110;0;0;0", ""));
        var source = ImportFileReader.Read(file, greenChoice, new EnergyType { Id = 1 }, new Meter { Id = 1 });
        Assert.Equal(2, source.Count);
        var preview = await prepare(source.ToArray());
        Assert.Equal(new[] { "2", "4" }, preview.Rows.Select(item => item.SourceRows));
        File.WriteAllText(file, "Date;Normal\n2026-01-10;invalid\n");
        Assert.Contains("2", Assert.Throws<InvalidDataException>(() => ImportFileReader.Read(file, greenChoice, new EnergyType(), new Meter())).Message);
    }

    [Theory]
    [InlineData("\n", false)]
    [InlineData("\r\n", false)]
    [InlineData("\r", false)]
    [InlineData("\n", true)]
    [InlineData("\r\n", true)]
    [InlineData("\r", true)]
    public async Task CsvImportsEveryReadingWithOrWithoutHeader(string newline, bool hasHeader)
    {
        var lines = new[]
        {
            "2026-11-18;6158;5481;6137;2515",
            "2026-11-17;6141;5477;6137;2515",
            "2026-11-16;6120;5471;6137;2515",
            "2026-11-15;6120;5450;6137;2515",
            "2026-11-14;6120;5438;6137;2513",
            "2026-11-13;6113;5433;6131;2513",
            "2026-11-12;6098;5430;6129;2513"
        };
        var file = Path.Combine(_directory, "readings.txt");
        var content = string.Join(newline, lines);
        if (hasHeader) content = "OpnameDatum;StandNormaal;StandDal;TerugleveringNormaal;TerugleveringDal" + newline + content;
        File.WriteAllText(file, content);
        var source = ImportFileReader.Read(file, greenChoice, new EnergyType { Id = 1 }, new Meter { Id = 1 });
        Assert.Equal(7, source.Count);
        Assert.Equal(new DateTime(2026, 11, 18), source[0].RegistrationDate);
        Assert.Equal(6158m, source[0].RateNormal);
        Assert.Equal(5481m, source[0].RateLow);
        Assert.Equal(6137m, source[0].ReturnDeliveryNormal);
        Assert.Equal(2515m, source[0].ReturnDeliveryLow);
        var preview = await prepare(source.ToArray());
        Assert.Equal(7, preview.SourceCount);
        Assert.Equal(hasHeader ? "2" : "1", preview.Rows.Last().SourceRows);
        Assert.Equal(7, await importer.SaveAsync(preview));
        using var verify = new EnergyUseContext(database);
        Assert.Equal(7, verify.MeterReadings.Count());
        Assert.Equal(6158m, verify.MeterReadings.Single(r => r.RegistrationDate == new DateTime(2026, 11, 18)).RateNormal);
    }

    [Fact]
    public async Task EnecoImportsCumulativeRegistersAndSkipsRowsWithoutReadings()
    {
        var file = Path.Combine(_directory, "eneco.xlsx");
        OfficeOpenXml.ExcelPackage.License.SetNonCommercialPersonal("Albert634515");
        using (var workbook = new OfficeOpenXml.ExcelPackage())
        {
            var sheet = workbook.Workbook.Worksheets.Add("Standen per dag");
            sheet.Cells[1, 2].Value = "Stroom [kWh]";
            sheet.Cells["A2"].LoadFromArrays(new object[][]
            {
                ["Datum", "Meterstand laagtarief (El 1)", "Meterstand hoogtarief (El 2)", "Verbruik laag tarief",
                 "Verbruik hoog tarief", "Geschat?", "Meterstand laagtarief (El 3)", "Meterstand hoogtarief (El 4)",
                 "Teruglevering laag tarief", "Teruglevering hoog tarief", "Geschat?"],
                [day.ToOADate(), 100.5, 200, 1, 2, "N", 0, 40, 4, 5, "N"],
                [day.AddDays(1).ToOADate(), 0, 0, 102, 203, "N", 0, 0, 0, 45, "N"],
                [day.AddDays(2).ToOADate(), 103, 210, 1, 7, "N", 0, 45, 0, 0, "N"]
            });
            workbook.SaveAs(new FileInfo(file));
        }

        var energyType = new EnergyType { Id = 1, UnitId = "kWh" };
        var source = ImportFileReader.Read(file, eneco, energyType, new Meter { Id = 1 });
        var preview = await prepare(source.ToArray());
        Assert.Equal(new[] { "3", "5" }, preview.Rows.Select(item => item.SourceRows));
        Assert.Equal(2, await importer.SaveAsync(preview));

        using var verify = new EnergyUseContext(database);
        var readings = verify.MeterReadings.OrderBy(item => item.RegistrationDate).ToArray();
        Assert.Equal(new[] { day, day.AddDays(2) }, readings.Select(item => item.RegistrationDate));
        Assert.Equal((200m, 100.5m, 40m, 0m), (readings[0].RateNormal, readings[0].RateLow,
            readings[0].ReturnDeliveryNormal, readings[0].ReturnDeliveryLow));
        Assert.Equal((210m, 103m, 45m, 0m), (readings[1].RateNormal, readings[1].RateLow,
            readings[1].ReturnDeliveryNormal, readings[1].ReturnDeliveryLow));
        Assert.Throws<InvalidDataException>(() => ImportFileReader.Read(file, greenChoice, energyType, null));
    }

    [Fact]
    public void CustomImportFormatCanBeAddedEditedAndUsedAfterReload()
    {
        var store = new ImportDefinitionStore(database);
        Assert.Equal(new[] { "GreenChoice", "Eneco" }, store.Load().Select(definition => definition.Name));
        var draft = new ImportDefinitionDraft(null)
        {
            Name = "Gas meter",
            FileType = ImportFileType.TXT,
            Separator = ImportSeparator.Tab,
            RowsBeforeData = "2",
            DateColumn = "C",
            RateNormalColumn = "1"
        };
        var added = draft.Build();
        store.Save(added);
        var meter = new Meter { Id = 17 };
        var energyType = new EnergyType { Id = 2, UnitId = "m3" };
        var textFile = Path.Combine(_directory, "custom.txt");
        File.WriteAllText(textFile, "Report\r\nReading\tDescription\tRecorded\r\n125\tGas\t2026-01-10\r\n");
        var saved = new ImportDefinitionStore(database).Load().Single(definition => definition.Id == added.Id);
        var fromText = Assert.Single(ImportFileReader.Read(textFile, saved, energyType, meter));
        Assert.Equal((day, 125m, 0m), (fromText.RegistrationDate, fromText.RateNormal, fromText.RateLow));
        Assert.Equal(3, Assert.IsType<CsvMeterReading>(fromText).SourceRow);

        var edit = new ImportDefinitionDraft(saved)
        {
            Name = "Gas export",
            FileType = ImportFileType.XLSX,
            Worksheet = "Gas readings",
            RowsBeforeData = "0",
            DateColumn = "A",
            RateNormalColumn = "D"
        };
        store.Save(edit.Build());
        var updated = new ImportDefinitionStore(database).Load().Single(definition => definition.Id == added.Id);
        Assert.Equal("Gas export", updated.Name);
        Assert.Equal(saved.LastFileSetting(meter.Id), updated.LastFileSetting(meter.Id));
        Assert.Throws<InvalidDataException>(() => ImportFileReader.Read(textFile, updated, energyType, meter));

        var excelFile = Path.Combine(_directory, "custom.xlsx");
        OfficeOpenXml.ExcelPackage.License.SetNonCommercialPersonal("Albert634515");
        using (var workbook = new OfficeOpenXml.ExcelPackage())
        {
            workbook.Workbook.Worksheets.Add("Summary");
            var sheet = workbook.Workbook.Worksheets.Add("Gas readings");
            sheet.Cells[1, 1].Value = day.ToOADate();
            sheet.Cells[1, 4].Value = 134.75;
            workbook.SaveAs(new FileInfo(excelFile));
        }
        var fromExcel = Assert.Single(ImportFileReader.Read(excelFile, updated, energyType, meter));
        Assert.Equal((day, 134.75m, 0m), (fromExcel.RegistrationDate, fromExcel.RateNormal, fromExcel.RateLow));
    }

    [Fact]
    public void SeededFormatsAndOriginalSettingsCanBeReadWithoutRewritingHistory()
    {
        var savedGreenChoice = new ImportDefinition("GreenChoice", "Edited CSV", ImportFileType.CSV, new(3, 1));
        var custom = new ImportDefinition("custom", "My import", ImportFileType.TXT, new(2, 1));
        var file = Path.Combine(_directory, "edited-columns.csv");
        using (var context = new EnergyUseContext(database))
        {
            var seeded = context.Settings.Single(setting => setting.Key == "ImportDefinitionsV3");
            Assert.Contains("GreenChoice", seeded.KeyValue);
            Assert.Contains("Eneco", seeded.KeyValue);
            context.Settings.Remove(seeded);
            context.Settings.Add(new Setting { Key = "ImportDefinitions",
                KeyValue = System.Text.Json.JsonSerializer.Serialize(new[] { savedGreenChoice, custom }) });
            context.Settings.Add(new Setting { Key = "1LastImportFile", KeyValue = file });
            context.Settings.Single(setting => setting.Key == ImportDefinitionStore.SelectionSetting).KeyValue = custom.Id;
            context.SaveChanges();
        }

        var store = new ImportDefinitionStore(database);
        Assert.Equal(custom, store.GetActive());
        var renamed = greenChoice;
        Assert.True(renamed.IsBuiltIn);
        Assert.Equal(savedGreenChoice.Columns, renamed.Columns);
        Assert.Equal(savedGreenChoice.Name, renamed.Name);
        store.SetActive(renamed.Id);

        File.WriteAllText(file, "125;ignored;2026-01-10");
        var active = new ImportDefinitionStore(database).GetActive();
        var lastFile = new LibSettings(database).GetLastUsedImportFile(active, 1);
        Assert.Equal(file, lastFile);
        var reading = Assert.Single(ImportFileReader.Read(lastFile, active, new EnergyType(), null));
        Assert.Equal((day, 125m), (reading.RegistrationDate, reading.RateNormal));
        Assert.Equal(renamed.Id, active.Id);
        using var verify = new EnergyUseContext(database);
        Assert.DoesNotContain(verify.Settings, setting => setting.Key == "ImportDefinitionsV3");
        Assert.Contains("Edited CSV", verify.Settings.Single(setting => setting.Key == "ImportDefinitions").KeyValue);
        Assert.Equal(file, verify.Settings.Single(setting => setting.Key == "1LastImportFile").KeyValue);
    }

    [Fact]
    public void LastUsedFilePrefersDefinitionSpecificPathsAndReadsLegacyPathsInPlace()
    {
        var store = new ImportDefinitionStore(database);
        var renamed = greenChoice with { Name = "Renamed GreenChoice" };
        store.Save(renamed);
        store.SetActive(eneco.Id);
        var otherFormatKey = eneco.LastFileSetting(1);
        using (var context = new EnergyUseContext(database))
        {
            context.Settings.Single(setting => setting.Key == "ImportDefinitionsV3").Key = "ImportDefinitionsV2";
            context.Settings.AddRange(
                new Setting { Key = "1LastImportFile", KeyValue = "meter-1.csv" },
                new Setting { Key = "2LastImportFile", KeyValue = "meter-2.csv" },
                new Setting { Key = "LastImportFile", KeyValue = "without-meter.csv" },
                new Setting { Key = "3LastImportFile", KeyValue = "old-meter-3.csv" },
                new Setting { Key = renamed.LastFileSetting(3), KeyValue = "new-meter-3.csv" },
                new Setting { Key = "4LastImportFile", KeyValue = "meter-4.csv" },
                new Setting { Key = renamed.LastFileSetting(4), KeyValue = "" },
                new Setting { Key = otherFormatKey, KeyValue = "meter-1.xlsx" });
            context.SaveChanges();
        }

        Assert.Equal("Eneco", store.GetActive().Id);
        Assert.Equal(renamed, greenChoice);
        var settings = new LibSettings(database);
        Assert.Equal("meter-1.csv", settings.GetLastUsedImportFile(renamed, 1));
        Assert.Equal("meter-2.csv", settings.GetLastUsedImportFile(renamed, 2));
        Assert.Equal("without-meter.csv", settings.GetLastUsedImportFile(renamed, null));
        Assert.Equal("new-meter-3.csv", settings.GetLastUsedImportFile(renamed, 3));
        Assert.Equal("meter-4.csv", settings.GetLastUsedImportFile(renamed, 4));
        Assert.Equal("meter-1.xlsx", settings.GetLastUsedImportFile(eneco, 1));
        Assert.Empty(settings.GetLastUsedImportFile(eneco, 2));
        Assert.Equal("old-meter-3.csv", settings.GetLastUsedImportFile("3LastImportFile"));
        Assert.Equal("meter-1.csv", settings.GetLastUsedImportFile("1LastImportFile"));
        Assert.Empty(settings.GetLastUsedImportFile(renamed.LastFileSetting(1)));
        using var verify = new EnergyUseContext(database);
        Assert.DoesNotContain(verify.Settings, setting => setting.Key == "ImportDefinitionsV3");
    }

    [Fact]
    public void DatabaseWithoutImportDefinitionsGetsTheSeedDefaultsAndKeepsItsLastFile()
    {
        using (var context = new EnergyUseContext(database))
        {
            context.Settings.Remove(context.Settings.Single(setting => setting.Key == "ImportDefinitionsV3"));
            context.Settings.Add(new Setting { Key = "1LastImportFile", KeyValue = "meter-1.csv" });
            context.SaveChanges();
        }

        var active = new ImportDefinitionStore(database).GetActive();
        Assert.Equal("GreenChoice", active.Id);
        Assert.Equal("meter-1.csv", new LibSettings(database).GetLastUsedImportFile(active, 1));
        using var verify = new EnergyUseContext(database);
        Assert.Contains("GreenChoice", verify.Settings.Single(setting => setting.Key == "ImportDefinitionsV3").KeyValue);
        Assert.DoesNotContain(verify.Settings, setting => setting.Key == active.LastFileSetting(1));
    }

    [Fact]
    public void PresetEditsKeepTheirIdentityAndValidationPreservesTheSavedDefinition()
    {
        var store = new ImportDefinitionStore(database);
        var draft = new ImportDefinitionDraft(greenChoice) { Name = "My CSV", RateNormalColumn = "F" };
        store.Save(draft.Build());
        var renamed = store.Load().Single(definition => definition.Id == greenChoice.Id);
        Assert.Equal("My CSV", renamed.Name);
        Assert.Equal(6, renamed.Columns.RateNormal);
        Assert.Equal(greenChoice.LastFileSetting(1), renamed.LastFileSetting(1));

        draft.Name = "eneco";
        Assert.Throws<ArgumentException>(() => store.Save(draft.Build()));
        draft.Name = "My CSV";
        draft.RateNormalColumn = "A";
        Assert.Throws<ArgumentException>(() => store.Save(draft.Build()));
        Assert.Throws<InvalidOperationException>(() => store.Remove(renamed.Id));
        Assert.Throws<InvalidOperationException>(() => store.Remove(eneco.Id));
        Assert.Equal(renamed, store.Load().Single(definition => definition.Id == renamed.Id));
    }

    [Fact]
    public void RemovingCustomFormatClearsItsSelectionAndFileHistoryOnly()
    {
        var store = new ImportDefinitionStore(database);
        var removed = new ImportDefinitionDraft(null) { Name = "Remove this format" }.Build();
        var kept = new ImportDefinitionDraft(null) { Name = "Keep this format" }.Build();
        store.Save(removed);
        store.Save(kept);
        store.SetActive(removed.Id);
        add(0, 100);
        var file = Path.Combine(_directory, "readings.csv");
        File.WriteAllText(file, "2026-01-10;100");
        using (var context = new EnergyUseContext(database))
        {
            context.Settings.AddRange(
                new Setting { Key = removed.LastFileSetting(1), KeyValue = file },
                new Setting { Key = removed.LastFileSetting(2), KeyValue = file },
                new Setting { Key = kept.LastFileSetting(1), KeyValue = file });
            context.SaveChanges();
        }

        Assert.Equal(new[] { greenChoice, eneco, kept }, store.Remove(removed.Id));
        Assert.DoesNotContain(new ImportDefinitionStore(database).Load(), definition => definition.Id == removed.Id);
        using var verify = new EnergyUseContext(database);
        Assert.Equal(greenChoice.Id,
            verify.Settings.Single(setting => setting.Key == ImportDefinitionStore.SelectionSetting).KeyValue);
        Assert.DoesNotContain(verify.Settings, setting => setting.Key.EndsWith(removed.LastFileSetting(null)));
        Assert.Equal(file, verify.Settings.Single(setting => setting.Key == kept.LastFileSetting(1)).KeyValue);
        Assert.True(File.Exists(file));
        Assert.Equal(100m, Assert.Single(verify.MeterReadings).RateNormal);
    }

    [Theory]
    [InlineData(ImportFileType.CSV)]
    [InlineData(ImportFileType.TXT)]
    [InlineData(ImportFileType.XLSX)]
    public void ImportRejectsFilesOverTheSizeLimit(ImportFileType fileType)
    {
        var definition = new ImportDefinition("test", "Test", fileType, new ImportColumns(1, 2));
        var file = Path.Combine(_directory, "oversize" + definition.Extension);
        using (var stream = File.Create(file))
            stream.SetLength(16 * 1024 * 1024 + 1);

        var error = Assert.Throws<InvalidDataException>(() => ImportFileReader.Read(file, definition, new EnergyType(), null));
        Assert.Contains("16 MiB", error.Message);
    }

    [Theory]
    [InlineData('\n', 100_001, "line limit")]
    [InlineData(';', 1_000_000, "field limit")]
    public void CsvRejectsInputOverTheParsingLimits(char character, int count, string message)
    {
        var file = Path.Combine(_directory, "import.csv");
        File.WriteAllText(file, new string(character, count));

        var error = Assert.Throws<InvalidDataException>(() => ImportFileReader.Read(file, greenChoice, new EnergyType(), null));
        Assert.Contains(message, error.Message);
    }

    [Fact]
    public void ExcelRejectsWorkbookOverTheUncompressedSizeLimit()
    {
        var file = Path.Combine(_directory, "oversize.xlsx");
        using (var archive = ZipFile.Open(file, ZipArchiveMode.Create))
        using (var part = archive.CreateEntry("data.bin").Open())
        {
            var buffer = new byte[1024 * 1024];
            for (var index = 0; index < 65; index++)
                part.Write(buffer);
        }

        var definition = new ImportDefinition("test", "Test", ImportFileType.XLSX, new ImportColumns(1, 2));
        var error = Assert.Throws<InvalidDataException>(() => ImportFileReader.Read(file, definition, new EnergyType(), null));
        Assert.Contains("uncompressed size limit", error.Message);
    }

    [Fact]
    public void ExcelRejectsWorksheetOverTheRowLimit()
    {
        var file = Path.Combine(_directory, "import.xlsx");
        OfficeOpenXml.ExcelPackage.License.SetNonCommercialPersonal("Albert634515");
        using (var package = new OfficeOpenXml.ExcelPackage())
        {
            var sheet = package.Workbook.Worksheets.Add("Readings");
            sheet.Cells[100_001, 1].Value = day;
            package.SaveAs(new FileInfo(file));
        }

        var definition = new ImportDefinition("test", "Test", ImportFileType.XLSX, new ImportColumns(1, 2));
        var error = Assert.Throws<InvalidDataException>(() => ImportFileReader.Read(file, definition, new EnergyType(), null));
        Assert.Contains("row limit", error.Message);
    }

    [Fact]
    public void CsvReportsMalformedFirstDataRowInsteadOfSkippingIt()
    {
        var file = Path.Combine(_directory, "invalid.csv");
        File.WriteAllText(file, "2026-11-18;invalid;5481;6137;2515\n2026-11-17;6141;5477;6137;2515");
        var error = Assert.Throws<InvalidDataException>(() => ImportFileReader.Read(file, greenChoice, new EnergyType(), new Meter()));
        Assert.Contains("source row 1:", error.Message);
    }

    [Fact]
    public async Task RecalculationPreservesUnrelatedHistoricalDeltas()
    {
        add(-10, 50);
        add(-1, 90);
        add(0, 100);
        using (var context = new EnergyUseContext(database))
        {
            context.MeterReadings.Single(r => r.RegistrationDate == day.AddDays(-10)).DeltaNormal = 777;
            context.SaveChanges();
        }
        await importer.SaveAsync(await prepare(row(0, 110)));
        using var verify = new EnergyUseContext(database);
        Assert.Equal(777, verify.MeterReadings.Single(r => r.RegistrationDate == day.AddDays(-10)).DeltaNormal);
        Assert.Equal(20, verify.MeterReadings.Single(r => r.RegistrationDate == day.AddDays(-1)).DeltaNormal);
    }

    [Fact]
    public void CsvParsesDutchDecimalValuesAndAcceptsEmptyFile()
    {
        var file = Path.Combine(_directory, "decimal.csv");
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("nl-NL");
            File.WriteAllText(file, "Date;Normal;Low;ReturnNormal;ReturnLow\r\n2026-01-10;123,45;6,7;8,9;0\r\n");
            var reading = Assert.Single(ImportFileReader.Read(file, greenChoice, new EnergyType(), new Meter()));
            Assert.Equal(123.45m, reading.RateNormal);
            Assert.Equal(6.7m, reading.RateLow);
            File.WriteAllText(file, "");
            Assert.Empty(ImportFileReader.Read(file, greenChoice, new EnergyType(), new Meter()));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = culture; }
    }

    [Fact]
    public async Task DuplicateDayAcrossPhysicalMetersForSameAddressAndEnergyTypeIsBlocked()
    {
        add(0, 100);
        using (var context = new EnergyUseContext(database))
        {
            context.Meters.Add(new Meter { Id = 2, Description = "Old meter", AddressId = 1, EnergyTypeId = 1,
                ActiveFrom = day.AddYears(-2), ActiveTill = day.AddYears(-1).AddDays(-1) });
            var duplicate = storedRow(0, 200);
            duplicate.MeterId = 2;
            duplicate.RegistrationDate = day.AddHours(12);
            context.MeterReadings.Add(duplicate);
            context.SaveChanges();
        }
        var preview = await prepare(row(0, 300), row(1, 400));
        Assert.Equal(2, preview.ConflictCount);
        Assert.Contains("meter 1", preview.Rows[0].ExistingValues);
        Assert.Contains("meter 2", preview.Rows[0].ExistingValues);
        Assert.All(preview.Rows, item => Assert.Single(item.Choices));
        await Assert.ThrowsAsync<InvalidOperationException>(() => importer.SaveAsync(preview));
        foreach (var item in preview.Rows) item.SelectedChoice = item.Choices[0];
        Assert.Equal(0, await importer.SaveAsync(preview));
        using var verify = new EnergyUseContext(database);
        Assert.Equal(2, verify.MeterReadings.Count());
    }

    [Fact]
    public async Task ExistingDayOnDifferentPhysicalMeterCannotBeInsertedAgainOrSilentlyReassigned()
    {
        using (var context = new EnergyUseContext(database))
        {
            context.Meters.Add(new Meter { Id = 2, Description = "Old meter", AddressId = 1, EnergyTypeId = 1,
                ActiveFrom = day.AddYears(-2), ActiveTill = day.AddYears(-1).AddDays(-1) });
            var existing = storedRow(0, 100);
            existing.MeterId = 2;
            context.MeterReadings.Add(existing);
            context.SaveChanges();
        }
        var preview = await prepare(row(0, 200));
        var conflict = Assert.Single(preview.Rows);
        Assert.Equal(ImportStatus.Conflict, conflict.Status);
        Assert.Contains("another meter", conflict.Reason);
        conflict.SelectedChoice = Assert.Single(conflict.Choices);
        Assert.Equal(0, await importer.SaveAsync(preview));
        using var verify = new EnergyUseContext(database);
        Assert.Equal(2, Assert.Single(verify.MeterReadings).MeterId);
    }

    [Fact]
    public async Task SameDayAtOtherAddressOrForOtherEnergyTypeIsNotDuplicate()
    {
        using (var context = new EnergyUseContext(database))
        {
            context.Addresses.Add(new Address { Id = 2, Description = "Other address", DefaultTariffGroupId = 1, GeneralTariffGroupId = 1 });
            context.Meters.Add(new Meter { Id = 2, Description = "Other address meter", AddressId = 2, EnergyTypeId = 1, ActiveFrom = day.AddYears(-1) });
            context.Meters.Add(new Meter { Id = 3, Description = "Other energy type", AddressId = 1, EnergyTypeId = 3, ActiveFrom = day.AddYears(-1) });
            var otherAddress = storedRow(0, 100);
            otherAddress.MeterId = 2;
            var otherEnergy = storedRow(0, 200);
            otherEnergy.MeterId = 3;
            otherEnergy.EnergyTypeId = 3;
            context.MeterReadings.AddRange(otherAddress, otherEnergy);
            context.SaveChanges();
        }
        var preview = await prepare(row(0, 300));
        Assert.Equal(1, preview.NewCount);
        Assert.Equal(0, preview.ConflictCount);
        Assert.Equal(1, await importer.SaveAsync(preview));
        using var verify = new EnergyUseContext(database);
        Assert.Equal(3, verify.MeterReadings.Count());
    }

    [Fact]
    public async Task CombinedOverviewKeepsStoredHistoryAndUsesOriginalImportConflictChoices()
    {
        add(-1, 90);
        add(0, 100);
        var preview = await prepare(row(0, 110), row(1, 120), row(1, 130));
        using var context = new EnergyUseContext(database);
        var stored = context.MeterReadings.ToList();
        var overview = ImportOverview.Merge(stored, preview.Rows);
        Assert.Equal(3, overview.Count);
        Assert.Equal(2, preview.Rows.Count);
        Assert.Single(overview.Where(item => item.Date == day));
        var history = Assert.Single(overview.Where(item => item.Date == day.AddDays(-1)));
        Assert.Equal("Stored", history.StatusText);
        Assert.False(history.CanChoose);
        var conflict = Assert.Single(overview.Where(item => item.Status == ImportStatus.Conflict));
        Assert.Same(preview.Rows[1], conflict);
        Assert.Null(conflict.RateNormal);
        var changed = Assert.Single(overview.Where(item => item.Status == ImportStatus.Changed));
        Assert.Equal(110m, changed.RateNormal);
        changed.SelectedChoice = changed.Choices[0];
        Assert.Equal(100m, changed.RateNormal);
        changed.SelectedChoice = changed.Choices[1];
        await Assert.ThrowsAsync<InvalidOperationException>(() => importer.SaveAsync(preview));
        conflict.SelectedChoice = conflict.Choices[2];
        Assert.Equal(130m, conflict.RateNormal);
        Assert.Equal(0, preview.UnresolvedCount);
        Assert.Equal(2, await importer.SaveAsync(preview));
        using var verify = new EnergyUseContext(database);
        Assert.Equal(3, verify.MeterReadings.Count());
        Assert.Equal(90, verify.MeterReadings.Single(item => item.RegistrationDate == day.AddDays(-1)).RateNormal);
        Assert.Equal(130, verify.MeterReadings.Single(item => item.RegistrationDate == day.AddDays(1)).RateNormal);
    }

    [Fact]
    public void CombinedOverviewPreservesExistingDuplicateRecordsAsVisibleConflicts()
    {
        var first = storedRow(0, 100);
        first.Id = 10;
        var second = storedRow(0, 200);
        second.Id = 20;
        second.MeterId = 2;
        var overview = ImportOverview.Merge([first, second], []);
        Assert.Equal(2, overview.Count);
        Assert.All(overview, item =>
        {
            Assert.Equal("Conflict", item.StatusText);
            Assert.False(item.CanChoose);
        });
    }

    private Task<ImportPreview> prepare(params MeterReading[] source) => importer.PrepareAsync(source, 1, 1);
    private static MeterReading row(int offset, decimal normal) => new()
    {
        RegistrationDate = day.AddDays(offset), RateNormal = normal, RateLow = normal * 2,
        ReturnDeliveryNormal = normal * 3, ReturnDeliveryLow = normal * 4
    };
    private static MeterReading storedRow(int offset, decimal normal)
    {
        var reading = row(offset, normal);
        reading.MeterId = 1;
        reading.EnergyTypeId = 1;
        return reading;
    }
    private void add(int offset, decimal normal)
    {
        using var context = new EnergyUseContext(database);
        context.MeterReadings.Add(storedRow(offset, normal));
        context.SaveChanges();
    }
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_directory, recursive: true);
    }
}
