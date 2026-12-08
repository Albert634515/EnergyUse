using EnergyUse.Common.Enums;
using EnergyUse.Common.Extensions;
using EnergyUse.Common.Libs;
using EnergyUse.Core.Context;
using EnergyUse.Core.UnitOfWork;
using EnergyUse.Models;
using EnergyUse.Models.Common;
using Microsoft.EntityFrameworkCore;
using System.Globalization;

namespace EnergyUse.Core.Manager;

public class LibPeriodicDate : IDisposable
{
    #region Properties

    private readonly EnergyUseContext _context;
    private readonly string _dbFileName;
    private Repositories.RepoAvgMeterRate _avgRepo;
    private Repositories.RepoSettings _settingsRepo;
    private Repositories.RepoMeterReading _meterReadingRepo;
    private Repositories.RepoVatTarif _vatTarifRepo;
    private Repositories.RepoCostCategories _costCategoriesRepo;
    private Repositories.RepoRate _rateRepo;
    private Repositories.RepoStaffel _staffelRepo;
    private Repositories.RepoNetting _nettingRepo;

    private List<Models.MeterReading> _meterReading;
    private List<PeriodicDataPerDay> _periodicDataList = new();

    private ParameterPeriod _parameterPeriod;
    private Models.Address? _address;
    private AvgMeterRate? _avgGeneral;
    private decimal _avgCorrectionPercentage = 1;
    private decimal _avgCorrectionPercentageReturn = 1;
    private Models.MeterReading _lastrow;
    private List<Models.Rate> _rates = new();
    private readonly Dictionary<(long RateId, long EnergySubTypeId), StaffelState> _staffelStates = new();

    #endregion

    public LibPeriodicDate(string dbFileName)
    {
        _dbFileName = dbFileName;
        _context = new EnergyUseContext(dbFileName);

        _avgRepo = new Repositories.RepoAvgMeterRate(_context);
        _settingsRepo = new Repositories.RepoSettings(_context);
        _meterReadingRepo = new Repositories.RepoMeterReading(_context);
        _vatTarifRepo = new Repositories.RepoVatTarif(_context);
        _costCategoriesRepo = new Repositories.RepoCostCategories(_context);
        _rateRepo = new Repositories.RepoRate(_context);
        _staffelRepo = new Repositories.RepoStaffel(_context);
        _nettingRepo = new Repositories.RepoNetting(_context);
    }

    public void Dispose() => _context.Dispose();

    public async Task<List<PeriodicData>> GetRangeAsync(ParameterPeriod parameterPeriod)
    {
        _parameterPeriod = parameterPeriod;
        _address = await _context.Addresses
            .AsNoTracking()
            .FirstOrDefaultAsync(address => address.Id == parameterPeriod.AddressId);
        _meterReading = new();
        _periodicDataList = new();
        _staffelStates.Clear();
        _lastrow = await getLastRow();

        await setAvgCorrectionFactor();
        await setCorrectionFactorData();
        await setNettingData();

        await getPeriodicDataAsync();

        return getData();
    }

    private async Task<Models.MeterReading> getLastRow()
    {
        var lastRow = await _meterReadingRepo.SelectLastRow(_parameterPeriod.EnergyType.Id, _parameterPeriod.AddressId);
        if (lastRow == null)
        {
            lastRow = new Models.MeterReading
            {
                RegistrationDate = DateTime.MinValue
            };
        }

        return lastRow;
    }

    private async Task getPeriodicDataAsync()
    {
        //Retrieve data per day
        _meterReading = (await _meterReadingRepo.SelectByRange(_parameterPeriod.StartRange, _parameterPeriod.EndRange, _parameterPeriod.EnergyType.Id, _parameterPeriod.AddressId, _parameterPeriod.Month, _parameterPeriod.Week, _parameterPeriod.Day)).ToList();

        convertReadingToPeriodicData();

        //Retrieve missing data
        await addMissingData();

        //Splitsen data if missing
        splitMissingPeriods();

        // Missing periods can be inserted out of sequence. Rates and settlement
        // ranges must always be calculated in chronological order.
        _periodicDataList = _periodicDataList
            .OrderBy(x => x.ValueX)
            .ToList();

        limitSettlementNetting();

        // Consumption and efficiency graphs do not require price rates.
        if (_parameterPeriod.ShowType is ShowType.Value or ShowType.AvgValue
            || _parameterPeriod.PeriodType == Period.SettlementDay)
        {
            await addRateToData();

            // Settlement costs must also be calculated for calendar days without meter data.
            addSettlementCostDays();

            await addCost();
        }

        _periodicDataList = _periodicDataList
            .OrderBy(x => x.ValueX)
            .ToList();
    }

    private void limitSettlementNetting()
    {
        if (_parameterPeriod.PeriodType != Period.SettlementDay)
            return;

        // Rebuild after splitting missing days and adding predictions, so every
        // quantity used for return credits and energy tax has the same basis.
        foreach (var day in _periodicDataList)
        {
            day.NettingPercentage = Math.Clamp(getNettingPerc(day.ValueX), 0m, 1m);
            day.NettingValueYReturnNormal = Math.Max(0m, day.ValueYReturnNormal) * day.NettingPercentage;
            day.NettingValueYReturnLow = Math.Max(0m, day.ValueYReturnLow) * day.NettingPercentage;
        }

        var eligibleLeft = _periodicDataList.Sum(day => day.NettingValueYReturnNormal + day.NettingValueYReturnLow);
        var nettingLeft = Math.Max(0m, _periodicDataList.Sum(day => day.ValueYNormal + day.ValueYLow));
        if (eligibleLeft <= nettingLeft)
            return;

        // Share the period's allowance proportionally over all eligible returns,
        // across both registers and dates, without favouring a particular rate.
        foreach (var day in _periodicDataList)
        {
            day.NettingValueYReturnNormal = allocate(day.NettingValueYReturnNormal);
            day.NettingValueYReturnLow = allocate(day.NettingValueYReturnLow);
        }

        decimal allocate(decimal eligible)
        {
            if (eligible == 0m)
                return 0m;

            var allocated = eligible == eligibleLeft
                ? nettingLeft
                : Math.Min(nettingLeft, nettingLeft * eligible / eligibleLeft);
            eligibleLeft -= eligible;
            nettingLeft -= allocated;
            return allocated;
        }
    }

    /// <summary>
    /// Set cost for each day in selection
    /// </summary>
    private async Task addCost()
    {
        var costCategoryList = await getCostCategories();
        using var libPriceRate = new LibPriceRate(_dbFileName);

        foreach (var costCategory in costCategoryList)
        {
            var vatTarifs = costCategory.CalculateVat
                ? await _vatTarifRepo.GetByCostCategoryId(costCategory.Id)
                : new List<Models.VatTarif>();
            // Validate the entire settlement period, including days without readings.
            if (_parameterPeriod.PeriodType == Period.SettlementDay)
            {
                for (var date = _parameterPeriod.StartRange.Date; date <= _parameterPeriod.EndRange.Date; date = date.AddDays(1))
                {
                    if ((!costCategory.Start.HasValue || date >= costCategory.Start.Value.Date)
                        && (!costCategory.End.HasValue || date <= costCategory.End.Value.Date))
                    {
                        await libPriceRate.GetRate(_parameterPeriod.EnergyType.Id, costCategory, date, getTariffGroupId(costCategory));
                        if (costCategory.CalculateVat)
                            VatRateSelection.Select(vatTarifs, costCategory, date);
                    }
                }
            }
            var calculationTypeId = costCategory.CalculationTypeId;
            if (calculationTypeId >= 1 && calculationTypeId <= 6)
            {

                //Loop data
                foreach (PeriodicDataPerDay periodicData in _periodicDataList)
                {
                    if (periodicData.IsCostOnly && calculationTypeId is 1 or 2)
                        continue;

                    var periodicDate = periodicData.ValueX;
                    var tarifGroupId = getTariffGroupId(costCategory);

                    if (costCategory.Start.HasValue && costCategory.Start.Value.Date > periodicDate.Date)
                        continue;

                    if (costCategory.End.HasValue && costCategory.End.Value.Date < periodicDate.Date)
                        continue;

                    bool lastAvailableVatRateUsed = false;

                    Models.VatTarif? vatTarif = null;
                    var vat = 0.0m;

                    if (costCategory.CalculateVat)
                    {
                        vatTarif = VatRateSelection.Select(vatTarifs, costCategory, periodicDate);
                        vat = vatTarif.Tarif;
                    }

                    PriceRate? priceRate = await getPriceRate(libPriceRate, costCategoryList, costCategory, periodicData, tarifGroupId);

                    var otherCost = new OtherCost
                    {
                        CostCategoryId = costCategory.Id,
                        CorrectionFactor = calculationTypeId >= 3 ? 0 : periodicData.CorrectionFactor,
                        LastAvailableRateUsed = priceRate?.LastRateUsed ?? false,
                        LastAvailableVatRateUsed = lastAvailableVatRateUsed
                    };

                    if (priceRate is not null)
                    {
                        otherCost.RateId = priceRate.RateId;
                        otherCost.Rate = priceRate.Rate;
                        otherCost.PriceAdjustmentFactor = priceRate.PriceAdjustmentFactor;
                        otherCost.Quantity = getCalculationQuantity(calculationTypeId, periodicData, priceRate);
                    }

                    if (otherCost.Quantity == 0 && calculationTypeId == 6)
                        continue;

                    if (vatTarif is not null)
                    {
                        otherCost.VatTarif = vatTarif.Tarif;
                        otherCost.VatRateId = vatTarif.Id;
                    }

                    if (priceRate?.RateTypeId == (int)RateType.Staffel
                        && calculationTypeId == 1)
                    {
                        var portions = await getStaffelPortions(
                            priceRate,
                            periodicData,
                            costCategory.EnergySubTypeId);

                        foreach (var portion in portions)
                        {
                            periodicData.OtherCosts.Add(new OtherCost
                            {
                                CostCategoryId = otherCost.CostCategoryId,
                                CorrectionFactor = otherCost.CorrectionFactor,
                                LastAvailableRateUsed = otherCost.LastAvailableRateUsed,
                                LastAvailableVatRateUsed = otherCost.LastAvailableVatRateUsed,
                                PriceAdjustmentFactor = otherCost.PriceAdjustmentFactor,
                                RateId = otherCost.RateId,
                                Rate = portion.Rate,
                                VatTarif = otherCost.VatTarif,
                                VatRateId = otherCost.VatRateId,
                                Quantity = portion.Quantity
                            });
                        }
                    }
                    else
                    {
                        periodicData.OtherCosts.Add(otherCost);
                    }
                }
            }
        }
    }

    private async Task<List<Models.CostCategory>> getCostCategories()
    {
        var categories = await _costCategoriesRepo.SelectByEnergyTypeAndRange(
            _parameterPeriod.EnergyType.Id, _parameterPeriod.StartRange, _parameterPeriod.EndRange);
        var energyTariffGroupId = _parameterPeriod.TarifGroupId > 0
            ? _parameterPeriod.TarifGroupId
            : _address?.DefaultTariffGroupId;
        var generalTariffGroupId = _address?.GeneralTariffGroupId;
        var links = await _context.TariffGroupCostCategories.AsNoTracking()
            .Where(link => link.TariffGroupId == energyTariffGroupId
                || link.TariffGroupId == generalTariffGroupId)
            .ToListAsync();
        var allowed = links.Select(link => (link.TariffGroupId, link.CostCategoryId)).ToHashSet();

        return categories.Where(category => allowed.Contains((getTariffGroupId(category), category.Id))).ToList();
    }

    private long getTariffGroupId(Models.CostCategory costCategory)
    {
        long? tariffGroupId = costCategory.TariffGroupTypeId switch
        {
            (int)TariffGroupType.GeneralCosts => _address?.GeneralTariffGroupId,
            (int)TariffGroupType.EnergyCosts => _parameterPeriod.TarifGroupId > 0
                ? _parameterPeriod.TarifGroupId
                : _address?.DefaultTariffGroupId,
            _ => null
        };

        return tariffGroupId ?? throw new InvalidOperationException(
            $"No tariff group is configured for cost category '{costCategory.Name}' " +
            $"with tariff group type {costCategory.TariffGroupTypeId}.");
    }

    private void addSettlementCostDays()
    {
        if (_parameterPeriod.PeriodType != Period.SettlementDay
            || _parameterPeriod.StartRange == DateTime.MinValue
            || _parameterPeriod.EndRange < _parameterPeriod.StartRange)
        {
            return;
        }

        var existingDates = _periodicDataList
            .Select(x => x.ValueX.Date)
            .ToHashSet();

        for (var date = _parameterPeriod.StartRange.Date;
             date <= _parameterPeriod.EndRange.Date;
             date = date.AddDays(1))
        {
            if (existingDates.Contains(date))
                continue;

            _periodicDataList.Add(new PeriodicDataPerDay
            {
                ValueX = date,
                ValueWeek = date.GetWeekNumber(),
                CorrectionFactor = 1,
                IsCostOnly = true
            });
        }
    }

    private static decimal? getCalculationQuantity(
        long calculationTypeId,
        PeriodicDataPerDay periodicData,
        PriceRate priceRate)
    {
        return calculationTypeId switch
        {
            1 => null,
            2 => periodicData.ValueMonetaryY,
            3 => 1m,
            4 => 1m / DateTime.DaysInMonth(periodicData.ValueX.Year, periodicData.ValueX.Month),
            5 => 1m / (DateTime.IsLeapYear(periodicData.ValueX.Year) ? 366m : 365m),
            6 => getContractPeriodQuantity(priceRate),
            _ => null
        };
    }

    private static decimal getContractPeriodQuantity(PriceRate priceRate)
    {
        if (priceRate.LastRateUsed
            || priceRate.StartRate == DateTime.MinValue
            || priceRate.EndRate < priceRate.StartRate)
        {
            return 0;
        }

        var contractDayCount = (priceRate.EndRate.Date - priceRate.StartRate.Date).Days + 1;
        return contractDayCount > 0 ? 1m / contractDayCount : 0;
    }

    private async Task<PriceRate> getPriceRate(LibPriceRate libPriceRate, List<Models.CostCategory> categories, Models.CostCategory costCategory, PeriodicDataPerDay periodicData, long tarifGroupId)
    {
        var priceRate = await libPriceRate.GetRate(_parameterPeriod.EnergyType.Id, costCategory, periodicData, tarifGroupId);
        if (costCategory.CalculationTypeId == 1 && costCategory.EnergySubTypeId is 3 or 4)
        {
            var low = costCategory.EnergySubTypeId == 4;
            var netting = getNetting(periodicData.ValueX);
            var nettingUsed = netting != null && netting.Rate != 0;
            var deliveryRate = low ? periodicData.RateLow : periodicData.RateNormal;
            if (nettingUsed)
            {
                // Share the netted delivery credit across return components, so it is credited once.
                var returnCategories = categories.Where(category => category.CalculationTypeId == 1
                    && category.EnergySubTypeId == costCategory.EnergySubTypeId
                    && (!category.Start.HasValue || category.Start.Value.Date <= periodicData.ValueX.Date)
                    && (!category.End.HasValue || category.End.Value.Date >= periodicData.ValueX.Date)).ToList();
                var totalReturnRate = 0m;
                foreach (var category in returnCategories)
                    totalReturnRate += Math.Abs((await libPriceRate.GetRate(_parameterPeriod.EnergyType.Id,
                        category, periodicData, getTariffGroupId(category))).Rate);
                var share = totalReturnRate == 0m
                    ? 1m / returnCategories.Count
                    : Math.Abs(priceRate.Rate) / totalReturnRate;
                deliveryRate *= share;
            }
            (priceRate.Rate, _) = calculateReturnRate(
                low ? periodicData.ValueYReturnLow : periodicData.ValueYReturnNormal,
                nettingUsed ? (low ? periodicData.NettingValueYReturnLow : periodicData.NettingValueYReturnNormal) : 0,
                deliveryRate,
                priceRate.Rate,
                nettingUsed);
        }
        return priceRate;
    }

    /// <summary>
    /// Return data per period
    /// </summary>
    /// <returns>List of data</returns>
    private List<PeriodicData> getData()
    {
        List<PeriodicData>? periodicDataList = new();

        foreach (PeriodicDataPerDay periodicDataPerDay in _periodicDataList)
        {
            var labels = GetLabels(periodicDataPerDay);

            PeriodicData? periodicData;
            if (_parameterPeriod.PeriodType == Period.Day || _parameterPeriod.PeriodType == Period.SettlementDay)
                periodicData = periodicDataList.FirstOrDefault(x => x.ValueXDate == periodicDataPerDay.ValueX);
            else if (_parameterPeriod.PeriodType == Period.Month)
                periodicData = periodicDataList.FirstOrDefault(x => x.ValueXString == labels.Item3 && x.IsPredicted == periodicDataPerDay.IsPredicted);
            else
                periodicData = periodicDataList.FirstOrDefault(x => x.ValueX == labels.Item1 && x.IsPredicted == periodicDataPerDay.IsPredicted);

            if (periodicData is null)
            {
                periodicData = new PeriodicData
                {
                    PeriodType = _parameterPeriod.PeriodType,
                    ValueX = labels.Item1,
                    ValueXDate = labels.Item2,
                    ValueXString = labels.Item3,
                    IsPredicted = periodicDataPerDay.IsPredicted,

                    // Correction factor should not be added to graph data
                    CorrectionFactor = 0
                };
                if (_parameterPeriod.PeriodType == Period.SettlementDay && periodicDataPerDay.CorrectionFactor != 1)
                    periodicData.CorrectionFactor = periodicDataPerDay.CorrectionFactor;

                periodicDataList.Add(periodicData);
            }

            //periodicData.ValueXDate = periodicDataPerDay.ValueX;
            periodicData.ValueXWeek = periodicDataPerDay.ValueWeek;
            periodicData.ValueYLow += periodicDataPerDay.ValueYLow;
            periodicData.ValueYNormal += periodicDataPerDay.ValueYNormal;
            periodicData.ValueYReturnLow += periodicDataPerDay.ValueYReturnLow;
            periodicData.ValueYReturnNormal += periodicDataPerDay.ValueYReturnNormal;

            //Calculate value left after netting/salderen
            periodicData.NettingValueYReturnLow += periodicDataPerDay.NettingValueYReturnLow;
            periodicData.NettingValueYReturnNormal += periodicDataPerDay.NettingValueYReturnNormal;

            periodicData.ValueY += periodicDataPerDay.ValueY;

            periodicData.RateLow += periodicDataPerDay.RateLow;
            periodicData.ValueYMonetaryLow += periodicDataPerDay.ValueYMonetaryLow;

            periodicData.RateNormal += periodicDataPerDay.RateNormal;
            periodicData.ValueYMonetaryNormal += periodicDataPerDay.ValueYMonetaryNormal;

            periodicData.RateReturnLow += periodicDataPerDay.RateReturnLow;
            periodicData.ValueYMonetaryReturnLow += periodicDataPerDay.ValueYMonetaryReturnLow;

            periodicData.RateReturnNormal += periodicDataPerDay.RateReturnNormal;
            periodicData.ValueYMonetaryReturnNormal += periodicDataPerDay.ValueYMonetaryReturnNormal;

            periodicData.ValueMonetaryY += periodicDataPerDay.ValueMonetaryY;

            periodicData.OtherCosts.AddRange(periodicDataPerDay.OtherCosts);
        }

        return periodicDataList;
    }

    private async Task<List<StaffelPortion>> getStaffelPortions(
        PriceRate priceRate,
        PeriodicDataPerDay periodicData,
        long energySubTypeId)
    {
        var state = await getStaffelState(priceRate.RateId, energySubTypeId);
        var remaining = getStaffelQuantity(periodicData, energySubTypeId);
        var portions = new List<StaffelPortion>();

        while (remaining > 0)
        {
            var staffel = state.Staffels.FirstOrDefault(x =>
                x.ValueFrom <= state.Used && state.Used < x.ValueTill);

            if (staffel is null)
            {
                var nextStaffel = state.Staffels.FirstOrDefault(x => x.ValueFrom > state.Used);
                var quantity = nextStaffel is null
                    ? remaining
                    : Math.Min(remaining, nextStaffel.ValueFrom - state.Used);

                portions.Add(new StaffelPortion(priceRate.Rate, quantity));
                state.Used += quantity;
                remaining -= quantity;
                continue;
            }

            var quantityInStaffel = Math.Min(remaining, staffel.ValueTill - state.Used);
            portions.Add(new StaffelPortion(staffel.StaffelValue, quantityInStaffel));
            state.Used += quantityInStaffel;
            remaining -= quantityInStaffel;
        }

        return portions;
    }

    private async Task<StaffelState> getStaffelState(long rateId, long energySubTypeId)
    {
        var key = (rateId, energySubTypeId);
        if (_staffelStates.TryGetValue(key, out var state))
            return state;

        var rate = await _rateRepo.SelectById(rateId);
        var staffels = (await _staffelRepo.SelectByRateId(rateId))
            .Where(x => x.ValueTill > x.ValueFrom)
            .OrderBy(x => x.ValueFrom)
            .ToList();

        var used = 0m;
        if (rate is not null && _parameterPeriod.StartRange.Date > rate.StartRate.Date)
        {
            var meterReadings = await _meterReadingRepo.SelectByRange(
                rate.StartRate,
                _parameterPeriod.StartRange.AddDays(-1),
                _parameterPeriod.EnergyType.Id,
                _parameterPeriod.AddressId);

            used = meterReadings.Sum(x => getStaffelQuantity(x, energySubTypeId));
        }

        state = new StaffelState(staffels, used);
        _staffelStates.Add(key, state);
        return state;
    }

    private static decimal getStaffelQuantity(PeriodicDataPerDay periodicData, long energySubTypeId)
    {
        return Math.Max(0, energySubTypeId switch
        {
            1 => periodicData.ValueYNormal,
            2 => periodicData.ValueYLow,
            3 => periodicData.ValueYReturnNormal,
            4 => periodicData.ValueYReturnLow,
            5 => periodicData.ValueYNormal + periodicData.ValueYLow
                 - periodicData.NettingValueYReturnNormal - periodicData.NettingValueYReturnLow,
            6 => periodicData.ValueYReturnNormal,
            7 => periodicData.ValueYReturnLow,
            _ => 0
        });
    }

    private static decimal getStaffelQuantity(Models.MeterReading meterReading, long energySubTypeId)
    {
        return Math.Max(0, energySubTypeId switch
        {
            1 => meterReading.DeltaNormal,
            2 => meterReading.DeltaLow,
            3 => meterReading.ReturnDeliveryDeltaNormal,
            4 => meterReading.ReturnDeliveryDeltaLow,
            5 => meterReading.DeltaNormal + meterReading.DeltaLow
                 - meterReading.ReturnDeliveryDeltaNormal - meterReading.ReturnDeliveryDeltaLow,
            6 => meterReading.ReturnDeliveryDeltaNormal,
            7 => meterReading.ReturnDeliveryDeltaLow,
            _ => 0
        });
    }

    private sealed class StaffelState(List<Models.Staffel> staffels, decimal used)
    {
        public List<Models.Staffel> Staffels { get; } = staffels;
        public decimal Used { get; set; } = used;
    }

    private sealed record StaffelPortion(decimal Rate, decimal Quantity);

    private Tuple<int, DateTime, string> GetLabels(PeriodicDataPerDay periodicDataPerDay)
    {
        DateTime labelXDate;
        string labelXString;
        int labelX;

        if (_parameterPeriod.PeriodType == Period.Day && _parameterPeriod.Day == 0)
        {
            labelX = periodicDataPerDay.ValueX.Day;
            labelXDate = periodicDataPerDay.ValueX;
            labelXString = "";
        }
        else if (_parameterPeriod.PeriodType == Period.Day && _parameterPeriod.Day > 0)
        {
            labelX = int.Parse(periodicDataPerDay.ValueX.ToString("yyyydd"));
            labelXDate = periodicDataPerDay.ValueX;
            labelXString = periodicDataPerDay.ValueX.ToString("dd yyyy");
        }
        else if (_parameterPeriod.PeriodType == Period.Week)
        {
            labelX = int.Parse($"{periodicDataPerDay.ValueX:yyyy}{periodicDataPerDay.ValueWeek.ToString().PadLeft(2, '0')}");
            labelXString = $"{periodicDataPerDay.ValueX:yyyy}{periodicDataPerDay.ValueWeek.ToString().PadLeft(2, '0')}";
            labelXDate = periodicDataPerDay.ValueX.StartOfWeek(DayOfWeek.Monday).AddDays(3);
        }
        else if (_parameterPeriod.PeriodType == Period.Month)
        {
            labelX = int.Parse(periodicDataPerDay.ValueX.ToString("yyyyMM"));
            labelXString = periodicDataPerDay.ValueX.ToString("MMM yy");
            labelXDate = new DateTime(periodicDataPerDay.ValueX.Year, periodicDataPerDay.ValueX.Month, 16);
        }
        else if (_parameterPeriod.PeriodType == Period.Year)
        {
            labelX = periodicDataPerDay.ValueX.Year;
            labelXString = periodicDataPerDay.ValueX.ToString("yyyy");
            labelXDate = new DateTime(periodicDataPerDay.ValueX.Year, 7, 15);
        }
        else if (_parameterPeriod.PeriodType == Period.SettlementDay)
        {
            labelX = int.Parse(periodicDataPerDay.ValueX.Date.ToString("yyyyMMdd"));
            labelXString = periodicDataPerDay.ValueX.ToString("yyyyMMdd");
            labelXDate = periodicDataPerDay.ValueX;
        }
        else
        {
            throw new Exception("Unknown period type");
        }

        return new Tuple<int, DateTime, string>(labelX, labelXDate, labelXString);
    }

    private async Task addRateToData()
    {
        using var libPriceRate = new LibPriceRate(_dbFileName);
        var categories = await getCostCategories();

        foreach (PeriodicDataPerDay periodicDataPerDay in _periodicDataList)
        {
            var netting = getNetting(periodicDataPerDay.ValueX);
            var nettingUsed = netting != null && netting.Rate != 0;

            if (_parameterPeriod.ShowType is ShowType.Value or ShowType.AvgValue
                || _parameterPeriod.PeriodType == Period.SettlementDay)
            {
                if (_parameterPeriod.EnergyType.HasNormalAndLow)
                {
                    periodicDataPerDay.RateLow = (await getSubtypeRate(libPriceRate, categories, periodicDataPerDay.ValueX, SubEnergyType.Low)).Rate;
                    periodicDataPerDay.ValueYMonetaryLow = periodicDataPerDay.ValueYLow * periodicDataPerDay.RateLow;
                }

                periodicDataPerDay.RateNormal = (await getSubtypeRate(libPriceRate, categories, periodicDataPerDay.ValueX, SubEnergyType.Normal)).Rate;
                periodicDataPerDay.ValueYMonetaryNormal = periodicDataPerDay.ValueYNormal * periodicDataPerDay.RateNormal;

                if (_parameterPeriod.EnergyType.HasEnergyReturn)
                {
                    if (_parameterPeriod.EnergyType.HasNormalAndLow)
                    {
                        var rateReturnLow = (await getSubtypeRate(libPriceRate, categories, periodicDataPerDay.ValueX, SubEnergyType.ReturnLow)).Rate;
                        var nettedReturnLow = nettingUsed ? periodicDataPerDay.NettingValueYReturnLow : 0;
                        (periodicDataPerDay.RateReturnLow, periodicDataPerDay.ValueYMonetaryReturnLow) =
                            calculateReturnRate(
                                periodicDataPerDay.ValueYReturnLow,
                                nettedReturnLow,
                                periodicDataPerDay.RateLow,
                                rateReturnLow,
                                nettingUsed);
                    }

                    var rateReturnNormal = (await getSubtypeRate(libPriceRate, categories, periodicDataPerDay.ValueX, SubEnergyType.ReturnNormal)).Rate;
                    var nettedReturnNormal = nettingUsed ? periodicDataPerDay.NettingValueYReturnNormal : 0;
                    (periodicDataPerDay.RateReturnNormal, periodicDataPerDay.ValueYMonetaryReturnNormal) =
                        calculateReturnRate(
                            periodicDataPerDay.ValueYReturnNormal,
                            nettedReturnNormal,
                            periodicDataPerDay.RateNormal,
                            rateReturnNormal,
                            nettingUsed);
                }

                periodicDataPerDay.ValueMonetaryY =
                    periodicDataPerDay.ValueYMonetaryLow
                    + periodicDataPerDay.ValueYMonetaryNormal
                    - periodicDataPerDay.ValueYMonetaryReturnLow
                    - periodicDataPerDay.ValueYMonetaryReturnNormal;
            }
        }
    }

    private async Task<PriceRate> getSubtypeRate(LibPriceRate priceRates, List<Models.CostCategory> categories,
        DateTime date, SubEnergyType subtype)
    {
        var result = new PriceRate();
        foreach (var category in categories.Where(category => category.CalculationTypeId == 1
            && category.EnergySubTypeId == (long)subtype
            && (!category.Start.HasValue || category.Start.Value.Date <= date.Date)
            && (!category.End.HasValue || category.End.Value.Date >= date.Date)))
        {
            var rate = await priceRates.GetRate(_parameterPeriod.EnergyType.Id, category, date, getTariffGroupId(category));
            result.Rate += subtype is SubEnergyType.ReturnNormal or SubEnergyType.ReturnLow
                ? Math.Abs(rate.Rate)
                : rate.Rate;
            result.LastRateUsed |= rate.LastRateUsed;
        }
        return result;
    }

    private static (decimal Rate, decimal MonetaryValue) calculateReturnRate(
        decimal returnedQuantity,
        decimal nettedQuantity,
        decimal deliveryRate,
        decimal returnRate,
        bool nettingUsed)
    {
        var quantity = Math.Max(0, returnedQuantity);
        var netted = Math.Clamp(nettedQuantity, 0, quantity);
        var notNetted = quantity - netted;
        var positiveReturnRate = Math.Abs(returnRate);

        var monetaryValue = (netted * deliveryRate) + (notNetted * positiveReturnRate);
        var effectiveRate = quantity == 0
            ? (nettingUsed ? deliveryRate : positiveReturnRate)
            : monetaryValue / quantity;

        return (effectiveRate, monetaryValue);
    }

    private async Task addMissingData()
    {
        AvgMeterRate? avgMeterRate = null;
        PeriodicDataPerDay periodicDataDay;

        // Add dataprediction for missing data
        if (_parameterPeriod.PredictMissingData)
        {
            await removeLastEmptyDay();

            DateTime lastDate;
            if (_periodicDataList.Count > 0)
                lastDate = _periodicDataList.Max(x => x.ValueX);
            else
                lastDate = _parameterPeriod.StartRange;

            var firstMissingDay = lastDate.AddDays(1);
            if (_parameterPeriod.PeriodType == Period.SettlementDay)
            {
                // A reading closes the preceding day and is the starting stand for its own day.
                var latestReadingDate = _lastrow.RegistrationDate.Date;
                firstMissingDay = latestReadingDate < _parameterPeriod.StartRange.Date
                    ? _parameterPeriod.StartRange.Date
                    : latestReadingDate;
                if (_periodicDataList.Any(day => day.ValueX.Date == firstMissingDay))
                    firstMissingDay = firstMissingDay.AddDays(1);
            }

            if (firstMissingDay <= _parameterPeriod.EndRange)
            {
                List<AvgMeterRate> avgByPeriodList = await getAvgByPeriodList(_parameterPeriod.EnergyType.Id, _parameterPeriod.AddressId);

                for (var day = firstMissingDay; day.Date <= _parameterPeriod.EndRange; day = day.AddDays(1))
                {
                    // Check if day is missing
                    var missingDay = _periodicDataList.Where(x => x.ValueX.Date == day.Date).FirstOrDefault();
                    if (missingDay != null)
                        continue;

                    if (_parameterPeriod.Month > 0 && day.Month != _parameterPeriod.Month)
                        continue;
                    if (_parameterPeriod.Week > 0 && day.GetWeekNumber() != _parameterPeriod.Week)
                        continue;
                    if (_parameterPeriod.Day > 0 && !(day.Month == _parameterPeriod.Month && day.Day == _parameterPeriod.Day))
                        continue;

                    if (day.Date != _lastrow.RegistrationDate.Date)
                        avgMeterRate = avgByPeriodList.Where(x => x.EnergyTypeId == _parameterPeriod.EnergyType.Id && x.Day == day.Day && x.Month == day.Month).FirstOrDefault();

                    // If not avg is found try general avg
                    if (avgMeterRate == null)
                        avgMeterRate = await getAvgGeneral();

                    if (avgMeterRate != null)
                    {
                        periodicDataDay = new PeriodicDataPerDay();
                        periodicDataDay.ValueX = day;
                        periodicDataDay.ValueWeek = day.GetWeekNumber();
                        periodicDataDay.IsPredicted = true;
                        periodicDataDay.CorrectionFactor = getCorrectionFactor(periodicDataDay.ValueX);

                        periodicDataDay.ValueYLow = avgMeterRate.AvgLow * periodicDataDay.CorrectionFactor;
                        periodicDataDay.ValueYNormal = avgMeterRate.AvgNormal * periodicDataDay.CorrectionFactor;
                        periodicDataDay.ValueYReturnLow = avgMeterRate.AvgReturnDeliveryLow * periodicDataDay.CorrectionFactor;
                        periodicDataDay.ValueYReturnNormal = avgMeterRate.AvgReturnDeliveryNormal * periodicDataDay.CorrectionFactor;

                        if (_parameterPeriod.QuantityReduction != 0)
                        {
                            periodicDataDay.ValueYReturnLow *= _parameterPeriod.QuantityReduction;
                            periodicDataDay.ValueYReturnNormal *= _parameterPeriod.QuantityReduction;
                        }

                        //Round predicted data
                        periodicDataDay.ValueYLow = Math.Round(periodicDataDay.ValueYLow, 0);
                        periodicDataDay.ValueYNormal = Math.Round(periodicDataDay.ValueYNormal, 0);
                        periodicDataDay.ValueYReturnLow = Math.Round(periodicDataDay.ValueYReturnLow, 0);
                        periodicDataDay.ValueYReturnNormal = Math.Round(periodicDataDay.ValueYReturnNormal, 0);
                        periodicDataDay.ValueY = periodicDataDay.ValueYLow + periodicDataDay.ValueYNormal - periodicDataDay.ValueYReturnLow - periodicDataDay.ValueYReturnNormal;

                        periodicDataDay.NettingPercentage = getNettingPerc(periodicDataDay.ValueX);
                        periodicDataDay.NettingValueYReturnLow = periodicDataDay.ValueYReturnLow * periodicDataDay.NettingPercentage;
                        periodicDataDay.NettingValueYReturnNormal += periodicDataDay.ValueYReturnNormal * periodicDataDay.NettingPercentage;

                        _periodicDataList.Add(periodicDataDay);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Last data in data set usualy does not have any calculated data
    /// Data is calculate from last day minus previous day
    /// </summary>
    private async Task removeLastEmptyDay()
    {
        if (_periodicDataList != null && _periodicDataList.Count > 0)
        {
            _lastrow = await _meterReadingRepo.SelectLastRow(_parameterPeriod.EnergyType.Id, _parameterPeriod.AddressId);
            if (_lastrow == null)
                return;

            PeriodicDataPerDay lastSelectedDate = _periodicDataList.OrderByDescending(o => o.ValueX).FirstOrDefault();

            var hasNoDelta = _parameterPeriod.PeriodType == Period.SettlementDay
                ? lastSelectedDate.ValueYNormal == 0 && lastSelectedDate.ValueYLow == 0
                  && lastSelectedDate.ValueYReturnNormal == 0 && lastSelectedDate.ValueYReturnLow == 0
                : lastSelectedDate.ValueY == 0;
            if (_lastrow.RegistrationDate.Date == lastSelectedDate.ValueX.Date && hasNoDelta)
                _periodicDataList.Remove(lastSelectedDate);
        }
    }

    private async Task<List<AvgMeterRate>> getAvgByPeriodList(long energyTypeId, long addressId)
    {
        var setting = await _settingsRepo.GetByKey("UseAllDataForAvg");
        if (setting != null && setting.KeyValue == "Yes")
        {
            return (await _avgRepo.SelectByAddressAndEnergyTypePerPeriod(energyTypeId, addressId)).ToList();
        }
        else
        {
            // Calculate averageFrom
            var defaultFromValue = DateTime.Now.AddYears(-2);
            setting = await _settingsRepo.GetByKey("AvgDateFromDate");
            if (setting != null && !string.IsNullOrWhiteSpace(setting.KeyValue))
            {
                defaultFromValue = DateTime.ParseExact(setting.KeyValue, "yyyyMMdd", CultureInfo.InvariantCulture);
            }

            return (await _avgRepo.SelectByAddressAndEnergyTypePerPeriodFromDate(energyTypeId, addressId, defaultFromValue)).ToList();
        }
    }

    private async Task<AvgMeterRate?> getAvgGeneral()
    {
        if (_avgGeneral == null)
        {
            _avgGeneral = await _avgRepo.SelectGeneralAvgByAddressAndEnergyType(
                _parameterPeriod.EnergyType.Id,
                _parameterPeriod.AddressId,
                _avgCorrectionPercentage,
                _avgCorrectionPercentageReturn
            );
        }

        return _avgGeneral;
    }

    private void convertReadingToPeriodicData()
    {
        PeriodicDataPerDay periodicDataDay;
        Repositories.RepoNetting? nettingRepo = new(_context);
        foreach (var meterReading in _meterReading.Where(x => x.RegistrationDate >= _parameterPeriod.StartRange))
        {
            periodicDataDay = new PeriodicDataPerDay();
            periodicDataDay.ValueX = meterReading.RegistrationDate;
            periodicDataDay.ValueWeek = meterReading.Week;
            periodicDataDay.IsPredicted = false;
            periodicDataDay.CorrectionFactor = getCorrectionFactor(periodicDataDay.ValueX);
            periodicDataDay.ValueYLow = meterReading.DeltaLow * periodicDataDay.CorrectionFactor;
            periodicDataDay.ValueYNormal = meterReading.DeltaNormal * periodicDataDay.CorrectionFactor;
            periodicDataDay.ValueYReturnLow = meterReading.ReturnDeliveryDeltaLow * periodicDataDay.CorrectionFactor;
            periodicDataDay.ValueYReturnNormal = meterReading.ReturnDeliveryDeltaNormal * periodicDataDay.CorrectionFactor;
            periodicDataDay.ValueY = periodicDataDay.ValueYLow + periodicDataDay.ValueYNormal - periodicDataDay.ValueYReturnLow - periodicDataDay.ValueYReturnNormal;

            periodicDataDay.NettingPercentage = getNettingPerc(periodicDataDay.ValueX);
            periodicDataDay.NettingValueYReturnLow = periodicDataDay.ValueYReturnLow * periodicDataDay.NettingPercentage;
            periodicDataDay.NettingValueYReturnNormal += periodicDataDay.ValueYReturnNormal * periodicDataDay.NettingPercentage;

            _periodicDataList.Add(periodicDataDay);
        }
    }

    private void splitMissingPeriods()
    {
        if (_periodicDataList.Count > 0)
        {
            PeriodicDataPerDay currentDay = _periodicDataList[_periodicDataList.Count - 1];
            var missingDataList = new List<PeriodicDataPerDay>();

            if (_periodicDataList.Count == 1)
            {
                var nextDay = new PeriodicDataPerDay();
                nextDay.ValueX = _parameterPeriod.StartRange;
                nextDay.ValueWeek = _parameterPeriod.StartRange.GetWeekNumber();
                nextDay.IsPredicted = currentDay.IsPredicted;
                missingDataList.AddRange(getMissingRange(currentDay, nextDay, _parameterPeriod.Month, _parameterPeriod.Week, _parameterPeriod.Day));
            }
            else
            {
                //Split data for missing periods
                for (int i = _periodicDataList.Count - 1; i > 0; i += -1)
                {
                    PeriodicDataPerDay nextDay = _periodicDataList[i - 1];

                    var newDays = getMissingRange(currentDay, nextDay, _parameterPeriod.Month, _parameterPeriod.Week, _parameterPeriod.Day);
                    if (newDays != null && newDays.Count > 0)
                    {
                        _periodicDataList.Remove(currentDay);
                        missingDataList.AddRange(newDays);
                    }

                    currentDay = nextDay;
                }
            }

            _periodicDataList.AddRange(missingDataList);
        }
    }

    private List<PeriodicDataPerDay> getMissingRange(PeriodicDataPerDay currentDay, PeriodicDataPerDay nextDay, int month = 0, int week = 0, int dayNo = 0)
    {
        var missingDataList = new List<PeriodicDataPerDay>();

        var dayDiff = (currentDay.ValueX.Date - nextDay.ValueX.Date).Days;
        if (dayDiff > 1)
        {
            for (int y = 0; y < dayDiff; y++)
            {
                var newDay = new PeriodicDataPerDay();
                newDay.ValueX = currentDay.ValueX.AddDays(-y);
                newDay.ValueWeek = currentDay.ValueWeek;
                newDay.IsPredicted = currentDay.IsPredicted;
                newDay.CorrectionFactor = currentDay.CorrectionFactor;
                newDay.ValueYLow = currentDay.ValueYLow / dayDiff;
                newDay.ValueYNormal = currentDay.ValueYNormal / dayDiff;
                newDay.ValueYReturnLow = currentDay.ValueYReturnLow / dayDiff;
                newDay.ValueYReturnNormal = currentDay.ValueYReturnNormal / dayDiff;
                newDay.ValueY = newDay.ValueYLow + newDay.ValueYNormal - newDay.ValueYReturnLow - newDay.ValueYReturnNormal;

                //Skip if specicific period is requested
                if (month > 0 && newDay.ValueX.Month != month)
                    continue;
                if (week > 0 && newDay.ValueX.GetWeekNumber() != week)
                    continue;
                if (dayNo > 0 && !(newDay.ValueX.Month == month && newDay.ValueX.Day == dayNo))
                    continue;

                missingDataList.Add(newDay);
            }
        }

        return missingDataList;
    }

    private List<Models.CorrectionFactor> _correctionFactors;
    private async Task setCorrectionFactorData()
    {
        var correctionFactorRepo = new Repositories.RepoCorrectionFactor(_context);
        _correctionFactors = (await correctionFactorRepo.SelectByRange(_parameterPeriod.StartRange, _parameterPeriod.EndRange, _parameterPeriod.EnergyType.Id)).ToList();
    }

    private decimal getCorrectionFactor(DateTime day)
    {
        decimal correction = 1;

        if (_correctionFactors.Count > 0)
        {
            var correctionFactor = _correctionFactors.FirstOrDefault(x => x.EnergyType.Id == _parameterPeriod.EnergyType.Id && x.StartFactor <= day && x.EndFactor >= day);
            if (correctionFactor != null)
            {
                correction = correctionFactor.Factor;
            }
        }

        return correction;
    }

    /// <summary>
    /// Set correction factor to correct avg to correct season effect of season data not available
    /// </summary>
    private async Task setAvgCorrectionFactor()
    {
        var avgCorrectionPerc = await _settingsRepo.GetByKey("AvgCorrectionPercentage");
        if (avgCorrectionPerc != null && avgCorrectionPerc.KeyValue.IsNumeric())
        {
            decimal.TryParse(avgCorrectionPerc.KeyValue, out _avgCorrectionPercentage);
            if (_avgCorrectionPercentage == 0)
                _avgCorrectionPercentage = 1;
        }

        var avgCorrectionPercReturn = await _settingsRepo.GetByKey("AvgCorrectionPercentageReturn");
        if (avgCorrectionPercReturn != null && avgCorrectionPercReturn.KeyValue.IsNumeric())
        {
            decimal.TryParse(avgCorrectionPercReturn.KeyValue, out _avgCorrectionPercentageReturn);
            if (_avgCorrectionPercentageReturn == 0)
                _avgCorrectionPercentageReturn = 1;
        }
    }

    #region Netting

    private List<Models.Netting> _nettingList;
    private async Task setNettingData()
    {
        Repositories.RepoNetting? nettingRepo = new(_context);
        _nettingList = (await nettingRepo.SelectByEnergyType(_parameterPeriod.EnergyType.Id)).ToList();
    }

    private decimal getNettingPerc(DateTime day)
    {
        var netting = getNetting(day);
        decimal nettingPerc = 1;
        if (netting != null)
            nettingPerc = (netting.Rate / 100);

        return nettingPerc;
    }

    private Models.Netting? getNetting(DateTime day)
    {
        return _nettingList.FirstOrDefault(x =>
            x.StartDate.Date <= day.Date &&
            x.EndDate.Date >= day.Date);
    }

    #endregion

    #region Efficiency

    public decimal GetEfficiencyTotal(PeriodicData periodicData, decimal totalCapacity)
    {
        int capacityDivider = getCapacityDivider(periodicData);

        decimal efficiency = 0;
        decimal totalProduced = periodicData.ValueYReturnNormal + periodicData.ValueYReturnLow;

        if (totalProduced != 0)
            efficiency = totalProduced / (totalCapacity / capacityDivider) * 100;

        return Math.Round(efficiency, 2);
    }

    public decimal GetEfficiency(PeriodicData periodicData, SubEnergyType subEnergyType, decimal totalCapacity)
    {
        decimal efficiency = 0;
        int capacityDivider = getCapacityDivider(periodicData);

        switch (subEnergyType)
        {
            case SubEnergyType.ReturnNormal:
                if (periodicData.ValueYReturnNormal != 0 && totalCapacity > 0)
                    efficiency = periodicData.ValueYReturnNormal / (totalCapacity / capacityDivider) * 100;
                break;
            case SubEnergyType.ReturnLow:
                if (periodicData.ValueYReturnLow != 0 && totalCapacity > 0)
                    efficiency = periodicData.ValueYReturnLow / (totalCapacity / capacityDivider) * 100;
                break;
            default:
                break;
        }
        return Math.Round(efficiency, 2);
    }

    private int getCapacityDivider(PeriodicData periodicData)
    {
        int capacityDivider = periodicData.PeriodType switch
        {
            Period.Day => LibDatetime.GetDaysInYear(periodicData.ValueXDate),
            Period.Week => LibDatetime.GetWeeksInYear(int.Parse(periodicData.ValueXString.Substring(0, 4))),
            Period.Month => 12,
            Period.Year => 1,
            _ => 1,
        };

        return capacityDivider;
    }

    #endregion
}
