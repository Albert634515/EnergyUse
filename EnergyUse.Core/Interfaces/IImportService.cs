using EnergyUse.Core.Interfaces;
using EnergyUse.Models;
using EnergyUse.Core.Import;

public interface IImportService
{
    Task<ImportPreview> ImportAsync(string fileName,
                                        Address address,
                                        EnergyType energyType,
                                        Meter selectedMeter,
                                        ImportDefinition definition);
    Task<int> SaveAsync(ImportPreview preview);
}
