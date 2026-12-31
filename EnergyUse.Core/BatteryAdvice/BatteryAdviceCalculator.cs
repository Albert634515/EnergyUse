namespace EnergyUse.Core.BatteryAdvice;

public enum ChargingTime { NoExtraCharging, Daytime, Evening }
public enum ConnectionFit { IndicativeFit, NeedsReview, InverterRequiresThreePhases, ChargerRequiresThreePhases, PowerTooHigh }

public record DailyElectricity(DateTime Date, decimal Import, decimal Export, decimal Weight = 1, decimal NettingFraction = 0);
public record ElectricityPrices(decimal Import, decimal Export, decimal ExportFee = 0);
public record VehicleCharging(decimal AdditionalKwhPerYear, ChargingTime Time);
public record ElectricalConnection(int Phases, decimal BreakerAmps, int ChargerPhases, decimal ChargerKw);
public record BatteryOffer(string Name, decimal CapacityKwh, decimal PowerKw, int Phases,
    decimal Efficiency, int LifetimeYears, decimal Purchase, decimal Installation, decimal AnnualCosts)
{
    public bool PowerEstimated { get; init; }
    public bool PurchaseEstimated { get; init; }
    public bool InstallationEstimated { get; init; }
    public decimal Investment => Purchase + Installation;
}

public record BatteryEstimate(BatteryOffer Offer, ConnectionFit Compatibility, decimal MinimumAnnualSavings,
    decimal MaximumAnnualSavings, decimal? EarliestPayback, decimal? LatestPayback);

public record BatteryComparison(decimal AnnualCostWithoutBattery, decimal? AnnualCostWithDirectCharging,
    IReadOnlyList<BatteryEstimate> Estimates, decimal NettedExportWithoutBattery);

public static class BatteryAdviceCalculator
{
    // Day totals do not give the sequence or the within-day duration of import and export.
    // The favorable scenario assumes one useful cycle, with six solar hours and 18 other hours.
    public static BatteryComparison Compare(IReadOnlyList<DailyElectricity> days, ElectricityPrices prices,
        ElectricalConnection connection, IReadOnlyList<VehicleCharging> vehicles, IReadOnlyList<BatteryOffer> offers)
    {
        if (days.Count == 0)
            throw new ArgumentException("No usable daily meter readings are available.", nameof(days));

        var totalDays = days.Sum(day => day.Weight);
        var (daytimeCharging, eveningCharging) = AdditionalChargingPerDay(vehicles, totalDays);

        var totals = AnnualTotals(days, day => (day.Import + daytimeCharging + eveningCharging, day.Export));
        var baseline = ElectricityCost(totals, prices);

        // Vehicles get first use of solar surplus when direct charging helps the same annual bill.
        var directCandidate = daytimeCharging > 0
            ? ElectricityCost(AnnualTotals(days, day =>
            {
                var direct = DirectSolar(day, daytimeCharging, connection.ChargerKw);
                return (day.Import + daytimeCharging + eveningCharging - direct, day.Export - direct);
            }), prices)
            : (decimal?)null;
        var useDirectCharging = directCandidate <= baseline;
        var directCost = directCandidate.HasValue ? Math.Min(baseline, directCandidate.Value) : (decimal?)null;
        var referenceCost = directCost ?? baseline;

        var results = offers.Select(offer =>
        {
            var compatibility = CheckConnection(connection, offer);
            var grossSavings = compatibility is ConnectionFit.PowerTooHigh or ConnectionFit.InverterRequiresThreePhases or ConnectionFit.ChargerRequiresThreePhases
                ? 0
                : SavingsWithBattery(offer);

            var minimum = -offer.AnnualCosts;
            var maximum = grossSavings - offer.AnnualCosts;
            return new BatteryEstimate(offer, compatibility, minimum, maximum, Payback(offer, maximum), Payback(offer, minimum));
        }).ToArray();

        return new BatteryComparison(baseline, directCost, results, totals.NettedExport);

        decimal SavingsWithBattery(BatteryOffer offer)
        {
            var shifted = AnnualTotals(days, day =>
            {
                var direct = useDirectCharging ? DirectSolar(day, daytimeCharging, connection.ChargerKw) : 0;
                var export = day.Export - direct;
                var input = Math.Min(export, offer.PowerKw * 6);
                input = Math.Min(input, offer.CapacityKwh / offer.Efficiency);
                input = Math.Min(input, Math.Min(day.Import + eveningCharging, offer.PowerKw * 18) / offer.Efficiency);
                return (day.Import + daytimeCharging + eveningCharging - direct - input * offer.Efficiency, export - input);
            });
            return Math.Max(0, referenceCost - ElectricityCost(shifted, prices));
        }
    }

    private static (decimal Import, decimal Export, decimal NettedExport) AnnualTotals(
        IReadOnlyList<DailyElectricity> days, Func<DailyElectricity, (decimal Import, decimal Export)> quantities)
    {
        decimal annualImport = 0;
        decimal annualExport = 0;
        decimal eligibleExport = 0;
        foreach (var day in days)
        {
            var (import, export) = quantities(day);
            annualImport += import * day.Weight;
            annualExport += export * day.Weight;
            eligibleExport += export * day.Weight * day.NettingFraction;
        }

        return (annualImport, annualExport, Math.Min(annualImport, eligibleExport));
    }

    private static decimal ElectricityCost((decimal Import, decimal Export, decimal NettedExport) totals,
        ElectricityPrices prices)
    {
        // Netted export offsets the import price. A per-kWh export fee still applies to all export.
        var unnettedExport = totals.Export - totals.NettedExport;
        return (totals.Import - totals.NettedExport) * prices.Import - unnettedExport * prices.Export
            + totals.NettedExport * prices.ExportFee;
    }

    internal static decimal AverageShiftableEnergy(IReadOnlyList<DailyElectricity> days,
        IReadOnlyList<VehicleCharging> vehicles, decimal chargerKw, decimal efficiency)
    {
        var totalDays = days.Sum(day => day.Weight);
        if (totalDays == 0)
            return 0;

        var (daytime, evening) = AdditionalChargingPerDay(vehicles, totalDays);
        return days.Sum(day =>
        {
            var available = day.Export - DirectSolar(day, daytime, chargerKw);
            return Math.Min(day.Import + evening, available * efficiency) * day.Weight;
        }) / totalDays;
    }

    private static (decimal Daytime, decimal Evening) AdditionalChargingPerDay(
        IReadOnlyList<VehicleCharging> vehicles, decimal totalDays) =>
        (vehicles.Where(car => car.Time == ChargingTime.Daytime).Sum(car => car.AdditionalKwhPerYear) / totalDays,
         vehicles.Where(car => car.Time == ChargingTime.Evening).Sum(car => car.AdditionalKwhPerYear) / totalDays);

    private static decimal DirectSolar(DailyElectricity day, decimal charging, decimal chargerKw) =>
        Math.Min(day.Export, chargerKw > 0 ? Math.Min(charging, chargerKw * 6) : charging);

    private static decimal? Payback(BatteryOffer offer, decimal annualSavings) =>
        annualSavings > 0 && offer.Investment <= annualSavings * offer.LifetimeYears
            ? offer.Investment / annualSavings
            : null;

    private static ConnectionFit CheckConnection(ElectricalConnection connection, BatteryOffer offer)
    {
        if (connection.Phases == 1 && (offer.Phases == 3 || connection.ChargerPhases == 3))
            return offer.Phases == 3 ? ConnectionFit.InverterRequiresThreePhases : ConnectionFit.ChargerRequiresThreePhases;

        if (connection.Phases == 0 || connection.BreakerAmps == 0)
            return ConnectionFit.NeedsReview;

        var maxKwPerPhase = connection.BreakerAmps * 230 / 1000;
        var batteryKwPerPhase = offer.PowerKw / offer.Phases;
        var chargerKwPerPhase = connection.ChargerKw / Math.Max(1, connection.ChargerPhases);
        if (batteryKwPerPhase > maxKwPerPhase
            || (connection.ChargerPhases > 0 && chargerKwPerPhase > maxKwPerPhase))
            return ConnectionFit.PowerTooHigh;

        if (connection.ChargerKw > 0 && (connection.ChargerPhases == 0
            || batteryKwPerPhase + chargerKwPerPhase > maxKwPerPhase
            || (connection.Phases == 3 && (offer.Phases == 1 || connection.ChargerPhases == 1))))
            return ConnectionFit.NeedsReview;

        return ConnectionFit.IndicativeFit;
    }
}
