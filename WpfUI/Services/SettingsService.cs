using EnergyUse.Core.Interfaces;
using EnergyUse.Core.Manager;
using EnergyUse.Core.Import;
using System.Globalization;
using WpfUI.Managers;

namespace WpfUI.Services;

public class SettingsService : ISettingsService
{
    private LibSettings Lib => new(Config.GetDbFileName());

    public string? Get(string key) => Lib.GetSetting(key)?.KeyValue;
    public void Save(string key, string value) => Lib.SaveSetting(key, value);

    public string? GetLastUsedImportFile(ImportDefinition definition, long? meterId) => Lib.GetLastUsedImportFile(definition, meterId);
    public void SaveLastUsedImportFile(string key, string file) => Lib.SetLastUsedImportFile(file, key);

    public DateTime GetDate(string key, DateTime defaultValue)
    {
        var setting = Lib.GetSetting(key);
        if (setting == null) return defaultValue;

        return DateTime.TryParseExact(setting.KeyValue, "yyyyMMdd", null,
                                        System.Globalization.DateTimeStyles.None, out var parsed)
                                        ? parsed
                                        : defaultValue;
    }
    public void SaveDate(string key, DateTime value) => Lib.SaveSetting(key, value.ToString("yyyyMMdd"));

    public decimal GetDecimal(string key, decimal defaultValue = 0)
    {
        var setting = Lib.GetSetting(key);
        if (setting == null) return defaultValue;

        return decimal.TryParse(setting.KeyValue,
                                NumberStyles.Any,
                                CultureInfo.InvariantCulture,
                                out var result)
                                ? result
                                : defaultValue;
    }

    public void SaveDecimal(string key, decimal value) => Lib.SaveSetting(key, value.ToString(CultureInfo.InvariantCulture));

    public long GetLong(string key, long defaultValue = 0)
    {
        var setting = Lib.GetSetting(key);
        if (setting == null) return defaultValue;

        return long.TryParse(setting.KeyValue, out var result) ? result : defaultValue;
    }

    public void SaveLong(string key, long value)
    {
        Lib.SaveSetting(key, value.ToString());
    }

    public int GetInteger(string key, int defaultValue = 0)
    {
        var setting = Lib.GetSetting(key);
        if (setting == null) return defaultValue;

        return int.TryParse(setting.KeyValue, out var result) ? result : defaultValue;
    }

    public void SaveInteger(string key, int value)
    {
        Lib.SaveSetting(key, value.ToString());
    }

}
