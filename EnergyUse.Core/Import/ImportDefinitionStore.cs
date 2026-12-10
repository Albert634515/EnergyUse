using System.Text.Json;
using EnergyUse.Core.Context;
using EnergyUse.Models;
using Microsoft.EntityFrameworkCore;

namespace EnergyUse.Core.Import;

public sealed class ImportDefinitionStore(string databaseFile)
{
    internal const string DefinitionSetting = "ImportDefinitionsV3";
    private const string OriginalDefinitionSetting = "ImportDefinitions";
    public const string SelectionSetting = "LastImportDefinition";

    public IReadOnlyList<ImportDefinition> Load()
    {
        using var context = new EnergyUseContext(databaseFile, initializeDatabase: false);
        return readDefinitions(getDefinitionSetting(context));
    }

    public ImportDefinition GetActive()
    {
        using var context = new EnergyUseContext(databaseFile, initializeDatabase: false);
        var definitions = readDefinitions(getDefinitionSetting(context));
        var id = context.Settings.SingleOrDefault(item => item.Key == SelectionSetting)?.KeyValue;
        return definitions.FirstOrDefault(definition => definition.Id == id) ?? definitions[0];
    }

    public void SetActive(string id)
    {
        using var context = new EnergyUseContext(databaseFile, initializeDatabase: false);
        using var transaction = context.Database.BeginTransaction();
        var definitions = readDefinitions(getDefinitionSetting(context));
        if (definitions.All(definition => definition.Id != id))
            throw new InvalidOperationException("The selected import format is no longer available.");
        var setting = context.Settings.SingleOrDefault(item => item.Key == SelectionSetting);
        if (setting == null)
        {
            setting = new Setting { Key = SelectionSetting };
            context.Settings.Add(setting);
        }
        setting.KeyValue = id;
        context.SaveChanges();
        transaction.Commit();
    }

    public IReadOnlyList<ImportDefinition> Save(ImportDefinition definition)
    {
        if (string.IsNullOrWhiteSpace(definition.Name) || definition.Name.Contains('|'))
            throw new ArgumentException("Enter a name without the | character.");
        if (!Enum.IsDefined(definition.FileType) || !Enum.IsDefined(definition.Separator))
            throw new ArgumentException("Select a supported file type and separator.");
        if (definition.RowsBeforeData is < 0 or >= 1048576)
            throw new ArgumentException("Rows before data must be between 0 and 1048575.");
        var columns = definition.Columns.Mapped.ToArray();
        if (columns.Any(column => column is < 1 or > 16384) || columns.Distinct().Count() != columns.Length)
            throw new ArgumentException("Use a different, valid column for each mapped field.");

        using var context = new EnergyUseContext(databaseFile, initializeDatabase: false);
        using var transaction = context.Database.BeginTransaction();
        var setting = getDefinitionSetting(context);
        var definitions = readDefinitions(setting);
        if (definitions.Any(item => item.Id != definition.Id && string.Equals(item.Name, definition.Name, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("An import format with this name already exists.");
        var index = definitions.FindIndex(item => item.Id == definition.Id);
        if (index >= 0)
            definitions[index] = definition with { IsBuiltIn = definitions[index].IsBuiltIn };
        else
            definitions.Add(definition with { IsBuiltIn = false });

        setting.KeyValue = JsonSerializer.Serialize(definitions);
        context.SaveChanges();
        transaction.Commit();
        return definitions;
    }

    public IReadOnlyList<ImportDefinition> Remove(string id)
    {
        using var context = new EnergyUseContext(databaseFile, initializeDatabase: false);
        using var transaction = context.Database.BeginTransaction();
        var setting = getDefinitionSetting(context);
        var definitions = readDefinitions(setting);
        var definition = definitions.Find(item => item.Id == id);
        if (definition == null) return definitions;
        if (definition.IsBuiltIn)
            throw new InvalidOperationException("Built-in import formats cannot be deleted.");

        definitions.Remove(definition);
        setting.KeyValue = JsonSerializer.Serialize(definitions);
        var selection = context.Settings.SingleOrDefault(item => item.Key == SelectionSetting);
        if (selection?.KeyValue == id)
            selection.KeyValue = definitions[0].Id;

        var lastFileKeySuffix = definition.LastFileSetting(null);
        context.Settings.RemoveRange(context.Settings.Where(item => item.Key.EndsWith(lastFileKeySuffix)).ToList());
        context.SaveChanges();
        transaction.Commit();
        return definitions;
    }

    private static Setting getDefinitionSetting(EnergyUseContext context)
    {
        var stored = context.Settings.Where(item => item.Key == DefinitionSetting || item.Key == "ImportDefinitionsV2" ||
            item.Key == OriginalDefinitionSetting).OrderByDescending(item => item.Key).FirstOrDefault();
        if (stored != null) return stored;

        // Databases created before import settings were seeded can use the same defaults.
        var defaults = JsonSerializer.Serialize(EnergyUseDBInitializer.GetDefaultImportDefinitions());
        context.Database.ExecuteSqlInterpolated($"INSERT OR IGNORE INTO Settings (Key, KeyValue) VALUES ({DefinitionSetting}, {defaults})");
        return context.Settings.Single(item => item.Key == DefinitionSetting);
    }

    private static List<ImportDefinition> readDefinitions(Setting setting)
    {
        var definitions = JsonSerializer.Deserialize<List<ImportDefinition>>(setting.KeyValue)
            ?? throw new InvalidDataException("Import formats are missing.");
        if (setting.Key != OriginalDefinitionSetting) return definitions;

        // The original settings omitted the built-in formats until a definition was edited.
        var defaults = EnergyUseDBInitializer.GetDefaultImportDefinitions();
        var builtIns = defaults.Select(defaultDefinition =>
        {
            var stored = definitions.Find(definition => definition.Id == defaultDefinition.Id);
            if (stored == null) return defaultDefinition;
            var sameColumns = stored.Columns == defaultDefinition.Columns;
            var sameWorksheet = stored.IsExcel && sameColumns && stored.Worksheet == defaultDefinition.Worksheet &&
                stored.RowsBeforeData == defaultDefinition.RowsBeforeData;
            return stored with
            {
                IsBuiltIn = true,
                AllowTextExtension = defaultDefinition.AllowTextExtension,
                AllowBlankReadings = !stored.IsExcel && sameColumns && defaultDefinition.AllowBlankReadings,
                RequiredUnit = sameWorksheet ? defaultDefinition.RequiredUnit : null,
                ExpectedHeaders = sameWorksheet ? defaultDefinition.ExpectedHeaders : null,
                CultureName = sameWorksheet ? defaultDefinition.CultureName : null
            };
        });
        return builtIns.Concat(definitions.Where(definition => defaults.All(item => item.Id != definition.Id))).ToList();
    }
}
