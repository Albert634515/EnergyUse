using EnergyUse.Common.Enums;
using EnergyUse.Core.Context;
using EnergyUse.Core.Manager;
using EnergyUse.Core.Repositories;
using EnergyUse.Models;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace EnergyUse.Core.BatteryAdvice;

public record BatteryAddress(long Id, string Name, bool DefaultAddress, bool SolarPanels, long SolarCapacityWp);

public record BatteryHistory(DateTime? Start, DateTime? End, IReadOnlyList<DailyElectricity> Days,
    bool CanAnnualize, decimal? ImportPrice, decimal? ExportPrice, string ImportSource, string ExportSource,
    decimal ExportFee = 0);

public sealed class BatteryAdviceData(string databasePath)
{
    internal BatteryAdviceDraft? GetDraft(long addressId)
    {
        using var db = new EnergyUseContext(databasePath, initializeDatabase: false);
        var setting = new RepoSettings(db).GetByKey(DraftKey(addressId)).GetAwaiter().GetResult();
        return setting == null ? null : JsonSerializer.Deserialize<BatteryAdviceDraft>(setting.KeyValue);
    }

    internal void SaveDraft(long addressId, BatteryAdviceDraft draft)
    {
        using var db = new EnergyUseContext(databasePath, initializeDatabase: false);
        var payload = JsonSerializer.Serialize(draft);
        db.Database.ExecuteSqlInterpolated($"""
            INSERT INTO Settings ("Key", KeyValue) VALUES ({DraftKey(addressId)}, {payload})
            ON CONFLICT ("Key") DO UPDATE SET KeyValue = excluded.KeyValue
            WHERE Settings.KeyValue <> excluded.KeyValue
            """);
    }

    private static string DraftKey(long addressId) => FormattableString.Invariant($"BatteryAdvice:{addressId}");

    public async Task<List<BatteryAddress>> GetAddressesAsync()
    {
        using var db = new EnergyUseContext(databasePath, initializeDatabase: false);
        return await db.Addresses.AsNoTracking().OrderBy(address => address.Description)
            .Select(address => new BatteryAddress(address.Id, address.Description ?? address.Street ?? address.Id.ToString(),
                address.DefaultAddress == true, address.SolarPanelsAvailable, address.TotalCapacity))
            .ToListAsync().ConfigureAwait(false);
    }

    public async Task<BatteryHistory> GetHistoryAsync(long addressId, DateTime? throughDate = null)
    {
        using var db = new EnergyUseContext(databasePath, initializeDatabase: false);
        var address = await db.Addresses.AsNoTracking().SingleAsync(item => item.Id == addressId).ConfigureAwait(false);
        var meterTypes = await db.Meters.Where(meter => meter.AddressId == addressId && meter.EnergyType!.UnitId == "kWh")
            .Select(meter => meter.EnergyType!).Distinct().ToListAsync().ConfigureAwait(false);
        var energyType = meterTypes.OrderByDescending(type => type.Id == 1)
            .ThenByDescending(type => type.DefaultType).ThenBy(type => type.Id).FirstOrDefault();

        if (energyType == null)
            return new(null, null, [], false, null, null, "", "");

        var query = db.MeterReadings.AsNoTracking().Where(reading => reading.Meter!.AddressId == addressId
            && reading.Meter.EnergyTypeId == energyType.Id && reading.RegistrationDate < DateTime.Today.AddDays(1));
        var last = throughDate.HasValue
            ? throughDate.Value.Date.AddDays(1)
            : await query.MaxAsync(reading => (DateTime?)reading.RegistrationDate).ConfigureAwait(false);
        var start = last?.Date.AddYears(-1);
        var end = last?.Date.AddDays(-1);
        List<MeterReading> readings = start.HasValue && last.HasValue
            ? await query.Where(reading => reading.RegistrationDate >= start.Value
                && reading.RegistrationDate < last.Value.Date.AddDays(1)).ToListAsync().ConfigureAwait(false)
            : [];

        var pairs = GetDailyReadings(readings);
        var days = new List<DailyElectricity>();
        var canAnnualize = start.HasValue;
        if (start.HasValue && end.HasValue)
        {
            var netting = (await new RepoNetting(db).SelectByEnergyType(energyType.Id).ConfigureAwait(false)).ToArray();
            var calendar = Enumerable.Range(0, (end.Value - start.Value).Days + 1)
                .Select(offset => start.Value.AddDays(offset)).ToLookup(date => date.Month);
            var measured = pairs.ToLookup(pair => pair.Date.Month);
            foreach (var month in calendar)
            {
                var count = measured[month.Key].Count();
                // Require a minimum of half the days in every calendar month to cover each season.
                canAnnualize &= count * 2 >= month.Count();
                if (count > 0)
                    days.AddRange(measured[month.Key].Select(pair => new DailyElectricity(pair.Date,
                        pair.Normal + pair.Low, pair.ReturnNormal + pair.ReturnLow, (decimal)month.Count() / count,
                        NettingFraction(netting, pair.Date))));
            }
        }

        var prices = await GetPricesAsync(db, address, energyType, pairs, end ?? DateTime.Today).ConfigureAwait(false);
        return new(start, end, days, canAnnualize, prices.Import, prices.Export, prices.ImportSource, prices.ExportSource,
            prices.ExportFee);
    }

    private static decimal NettingFraction(IReadOnlyList<Netting> periods, DateTime date)
    {
        var rate = periods.FirstOrDefault(period => period.StartDate.Date <= date && period.EndDate.Date >= date)?.Rate ?? 0;
        return Math.Clamp(rate / 100, 0, 1);
    }

    internal record MeterDay(DateTime Date, decimal Normal, decimal Low, decimal ReturnNormal, decimal ReturnLow);

    internal static List<MeterDay> GetDailyReadings(IEnumerable<MeterReading> readings)
    {
        var dates = readings.GroupBy(reading => reading.RegistrationDate.Date)
            .ToDictionary(group => group.Key, group => group.Count() == 1 ? group.Single() : null);
        var days = new List<MeterDay>();
        foreach (var (date, reading) in dates.OrderBy(pair => pair.Key))
        {
            if (reading == null || !dates.TryGetValue(date.AddDays(1), out var next)
                || next == null || next.MeterId != reading.MeterId)
                continue;

            var normal = next.RateNormal - reading.RateNormal;
            var low = next.RateLow - reading.RateLow;
            var returnNormal = next.ReturnDeliveryNormal - reading.ReturnDeliveryNormal;
            var returnLow = next.ReturnDeliveryLow - reading.ReturnDeliveryLow;
            if (normal >= 0 && low >= 0 && returnNormal >= 0 && returnLow >= 0)
                days.Add(new(date, normal, low, returnNormal, returnLow));
        }
        return days;
    }

    private static async Task<(decimal? Import, decimal? Export, string ImportSource, string ExportSource, decimal ExportFee)> GetPricesAsync(
        EnergyUseContext db, Address address, EnergyType type, IReadOnlyList<MeterDay> days, DateTime date)
    {
        decimal? import = null;
        decimal? export = null;
        decimal exportFee = 0;
        var importSource = "";
        var exportSource = "";
        try
        {
            var dates = await db.PreDefinedPeriodDates.AsNoTracking().Where(item => item.EnergyTypeId == type.Id)
                .ToListAsync().ConfigureAwait(false);
            var groups = await db.TariffGroups.AsNoTracking().ToListAsync().ConfigureAwait(false);
            var period = PayBackTariffSelection.Select(date, date, type.Id, address.DefaultTariffGroupId ?? 0, dates, groups).Single();
            var generalGroup = address.GeneralTariffGroupId ?? 0;
            var links = await db.TariffGroupCostCategories.AsNoTracking()
                .Where(link => link.TariffGroupId == period.TariffGroupId || link.TariffGroupId == generalGroup)
                .ToListAsync().ConfigureAwait(false);
            var allowed = links.Select(link => (link.TariffGroupId, link.CostCategoryId)).ToHashSet();
            var categories = await db.CostCategories.AsNoTracking().Include(category => category.VatTarifs)
                .Where(category => category.EnergyTypeId == type.Id && category.CalculationTypeId == 1)
                .ToListAsync().ConfigureAwait(false);
            var rates = await db.Rates.AsNoTracking().Where(rate => rate.EnergyTypeId == type.Id
                && (rate.TariffGroupId == period.TariffGroupId || rate.TariffGroupId == generalGroup))
                .ToListAsync().ConfigureAwait(false);

            var applicable = categories
                .Where(category => (!category.Start.HasValue || category.Start.Value.Date <= date)
                    && (!category.End.HasValue || category.End.Value.Date >= date))
                .Select(category => (Category: category, Group: category.TariffGroupTypeId switch
                {
                    (int)TariffGroupType.GeneralCosts => generalGroup,
                    (int)TariffGroupType.EnergyCosts => period.TariffGroupId,
                    _ => 0
                }))
                .Where(item => allowed.Contains((item.Group, item.Category.Id)))
                .ToLookup(item => item.Category.EnergySubTypeId);

            decimal? Sum(params long[] subTypes)
            {
                var selected = subTypes.SelectMany(subType => applicable[subType]).ToArray();
                if (selected.Length == 0)
                    return null;
                decimal sum = 0;
                foreach (var (category, group) in selected)
                {
                    try
                    {
                        var price = RateSelection.Select(rates, type.Id, category.Id, category.Name, date, group);
                        // Older flat prices can have the default (unknown) rate type.
                        if (price.RateTypeId is not ((int)RateType.FixedPrice or (int)RateType.UnKnown))
                            return null;
                        var vat = category.CalculateVat ? VatRateSelection.Select(category.VatTarifs, category, date).Tarif : 0;
                        // Settlement treats delivery credits as positive regardless of the stored sign.
                        var amount = category.EnergySubTypeId is (long)SubEnergyType.ReturnNormal or (long)SubEnergyType.ReturnLow
                            ? Math.Abs(price.Rate)
                            : price.Rate;
                        sum += amount * (1 + vat / 100);
                    }
                    catch (RateValidationException)
                    {
                        return null;
                    }
                }
                return sum;
            }

            var importExtra = applicable[5].Any() ? Sum(5) : 0m;
            var exportNormal = applicable[3].Any() || applicable[6].Any() ? Sum(3, 6) : null;
            var exportLow = applicable[4].Any() || applicable[7].Any() ? Sum(4, 7) : null;
            import = Weighted(Sum(1), Sum(2), days.Sum(day => day.Normal), days.Sum(day => day.Low), type.HasNormalAndLow)
                + importExtra;
            var returnNormalKwh = days.Sum(day => day.ReturnNormal);
            var returnLowKwh = days.Sum(day => day.ReturnLow);
            export = Weighted(exportNormal, exportLow, returnNormalKwh, returnLowKwh, type.HasNormalAndLow);
            var signedFeeNormal = applicable[6].Any() ? Sum(6) : 0m;
            var signedFeeLow = applicable[7].Any() ? Sum(7) : 0m;
            exportFee = -(Weighted(signedFeeNormal, signedFeeLow, returnNormalKwh, returnLowKwh, type.HasNormalAndLow) ?? 0m);
            importSource = exportSource = $"{period.TariffGroupName}, as of {date:d}";
        }
        catch (RateValidationException)
        {
            // An ambiguous contract does not prevent entering a quote with explicit prices.
        }

        if (!import.HasValue)
        {
            try
            {
                var price = await new RepoCalculatedUnitPrice(db).GetByYear(date.Year, type.Id).ConfigureAwait(false);
                import = price?.Price;
                importSource = $"Calculated unit price for {date.Year}";
            }
            catch (RateValidationException)
            {
                // Leave conflicting stored prices blank for manual entry.
            }
        }

        return (import, export, importSource, exportSource, exportFee);
    }

    private static decimal? Weighted(decimal? normal, decimal? low, decimal normalKwh, decimal lowKwh, bool dualRate)
    {
        if (!dualRate)
            return normal;
        if (normalKwh + lowKwh == 0)
            return normal == low ? normal : null;
        return ((normalKwh == 0 ? 0 : normal * normalKwh) + (lowKwh == 0 ? 0 : low * lowKwh))
            / (normalKwh + lowKwh);
    }
}
