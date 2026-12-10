using EnergyUse.Core.Context;
using EnergyUse.Core.Import;
using OfficeOpenXml;

namespace EnergyUse.Core.Manager;

public class LibEpplus
{

    private readonly EnergyUseContext _context;
    private readonly string _dbFileName;

    public LibEpplus(string dbFileName)
    {
        _context = new EnergyUseContext(dbFileName);
        _dbFileName = dbFileName;
    }

    public async Task ExportMeterReadings(string exportFileName, Models.EnergyType eneryType, long addressId)
    {
        var meterReadingRepo = new EnergyUse.Core.Repositories.RepoMeterReading(_context);
        List<EnergyUse.Models.MeterReading> meterReadings = (await meterReadingRepo.SelectByEnergyIdAndAddressId(eneryType.Id, addressId)).ToList();
        if (meterReadings.Count == 0)
        {
            throw new Exception("No data to export");
        }

        createExportFile(meterReadings, exportFileName, eneryType);
    }

    public async Task ExportMeterReadings(string exportFileName, Models.EnergyType eneryType, long addressId, DateTime startRange, DateTime endRange)
    {
        var meterReadingRepo = new Repositories.RepoMeterReading(_context);
        List<Models.MeterReading> meterReadings = (await meterReadingRepo.SelectByRange(startRange, endRange, eneryType.Id, addressId)).ToList();
        if (meterReadings.Count == 0)
        {
            throw new Exception("No data to export");
        }

        createExportFile(meterReadings, exportFileName, eneryType);
    }

    private string createExportFile(List<Models.MeterReading> meterReadings, string exportFileName, Models.EnergyType eneryType)
    {
        FileInfo file = new FileInfo(exportFileName);
        if (file.Exists) file.Delete();

        ExcelPackage.License.SetNonCommercialPersonal("Albert634515");
        using (ExcelPackage excelPackage = new ExcelPackage())
        {
            ExcelWorksheet hoja = excelPackage.Workbook.Worksheets.Add("MeterReadings");
            hoja.Cells[1, 1].Value = "Id"; ;
            hoja.Cells[1, 2].Value = "EnergyTypeName";
            hoja.Cells[1, 3].Value = "RegistrationDate";
            hoja.Cells[1, 4].Value = "RateNormal";
            hoja.Cells[1, 5].Value = "RateLow";
            hoja.Cells[1, 6].Value = "ReturnDeliveryLow";
            hoja.Cells[1, 7].Value = "ReturnDeliveryNormal";

            hoja.Cells[2, 1].LoadFromCollection(meterReadings);

            if (eneryType.HasNormalAndLow == false)
            {
                hoja.DeleteColumn(16);
                hoja.DeleteColumn(15);
                hoja.DeleteColumn(14);
                hoja.DeleteColumn(13);
                hoja.DeleteColumn(12);
                hoja.DeleteColumn(11);
                hoja.DeleteColumn(10);
                hoja.DeleteColumn(9);
                hoja.DeleteColumn(8);
                hoja.DeleteColumn(7);
                hoja.DeleteColumn(6);
                hoja.DeleteColumn(5);
            }
            else
            {
                hoja.DeleteColumn(16);
                hoja.DeleteColumn(15);
                hoja.DeleteColumn(14);
                hoja.DeleteColumn(13);
                hoja.DeleteColumn(12);
                hoja.DeleteColumn(11);
                hoja.DeleteColumn(10);
                hoja.DeleteColumn(9);
                hoja.DeleteColumn(8);
            }

            hoja.Cells[$"C2:C{meterReadings.Count + 1}"].Style.Numberformat.Format = "dd-MM-yyyy";
            hoja.Cells.AutoFitColumns();
            excelPackage.SaveAs(file);

            return exportFileName;
        }
    }


    public List<Models.MeterReading> ImportFromCsvFile(string fileName, Models.EnergyType energyType, Models.Meter meter)
        => File.Exists(fileName)
            ? ImportFileReader.Read(fileName, new ImportDefinitionStore(_dbFileName).GetActive(), energyType, meter)
            : [];
}
