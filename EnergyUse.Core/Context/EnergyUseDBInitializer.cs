using Microsoft.EntityFrameworkCore;

using System.Text.Json;
using EnergyUse.Core.Import;
using EnergyUse.Models;

namespace EnergyUse.Core.Context;

public static class EnergyUseDBInitializer
{
    internal const string DefaultImportDefinitionId = "GreenChoice";

    public static void Seed(this ModelBuilder modelBuilder)
    {
        var units = Manager.LibBaseData.GetDefaultUnit();
        modelBuilder.Entity<Models.Unit>().HasData(units);

        var calculationTypes = Manager.LibBaseData.GetDefaultCalculationTypes();
        modelBuilder.Entity<Models.CalculationType>().HasData(calculationTypes);

        var energySubTypes = Manager.LibBaseData.GetDefaultEnergySubTypes();
        modelBuilder.Entity<Models.EnergySubType>().HasData(energySubTypes);

        var tariffGroups = Manager.LibBaseData.GetDefaultTariffGroup();
        modelBuilder.Entity<Models.TariffGroup>().HasData(tariffGroups);

        var energyTypes = Manager.LibBaseData.GetDefaultEnergyTypes(); 
        modelBuilder.Entity<Models.EnergyType>().HasData(energyTypes);

        modelBuilder.Entity<Setting>().HasData(
            new Setting { Id = 1, Key = ImportDefinitionStore.DefinitionSetting, KeyValue = JsonSerializer.Serialize(GetDefaultImportDefinitions()) },
            new Setting { Id = 2, Key = ImportDefinitionStore.SelectionSetting, KeyValue = DefaultImportDefinitionId });
    }

    internal static ImportDefinition[] GetDefaultImportDefinitions() =>
    [
        new(DefaultImportDefinitionId, "GreenChoice", ImportFileType.CSV, new(1, 2, 3, 4, 5))
        {
            IsBuiltIn = true, AllowTextExtension = true, AllowBlankReadings = true
        },
        new("Eneco", "Eneco", ImportFileType.XLSX, new(1, 3, 2, 8, 7))
        {
            IsBuiltIn = true, Worksheet = "Standen per dag", RowsBeforeData = 2, SkipZeroReadings = true,
            RequiredUnit = "kWh", CultureName = "nl-NL",
            ExpectedHeaders = "Datum|Meterstand hoogtarief (El 2)|Meterstand laagtarief (El 1)|Meterstand hoogtarief (El 4)|Meterstand laagtarief (El 3)"
        }
    ];
}
