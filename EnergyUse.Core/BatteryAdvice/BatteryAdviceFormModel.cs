using System.Data;
using System.Globalization;

namespace EnergyUse.Core.BatteryAdvice;

public enum AdviceField
{
    ConnectionPhases, BreakerAmps, ChargerPhases, ChargerKw,
    // These keys are retained for vehicle inputs saved by older versions of the form.
    HybridCharging, HybridKwh, ElectricCharging, ElectricKwh,
    ImportPrice, ExportPrice, Car1Capacity, Car1ChargesPerWeek, Car2Capacity, Car2ChargesPerWeek
}

public record AdviceFieldDefinition(AdviceField Key, string Label, string[]? Choices = null);

public sealed record VehicleAdviceFields(AdviceFieldDefinition Charging, AdviceFieldDefinition Capacity,
    AdviceFieldDefinition ChargesPerWeek, AdviceFieldDefinition AnnualConsumption)
{
    public IReadOnlyList<AdviceFieldDefinition> Editors => [Charging, Capacity, ChargesPerWeek, AnnualConsumption];
}

public sealed record BatteryAdviceDraft(DateTime? ThroughDate, Dictionary<AdviceField, string> Fields,
    Dictionary<AdviceField, int> Choices, string[][] Offers);

public sealed class BatteryAdviceFormModel(string databasePath)
{
    private static readonly string[] PhaseChoices = ["Unknown", "Single-phase", "Three-phase"];
    private static readonly string[] ChargingChoices = ["No home charging", "In meter data", "Extra daytime", "Extra evening/night"];

    private const decimal DefaultEfficiency = .90m;
    private const int DefaultLifetimeYears = 10;
    private const decimal EquipmentBaseCost = 750m;
    private const decimal EquipmentCostPerKwh = 450m;
    private const decimal SinglePhaseInstallation = 750m;
    private const decimal ThreePhaseInstallation = 1000m;

    public static IReadOnlyList<AdviceFieldDefinition> GeneralFields { get; } =
    [
        new(AdviceField.ConnectionPhases, "Grid connection", PhaseChoices),
        new(AdviceField.BreakerAmps, "Main fuse (A per phase)"),
        new(AdviceField.ChargerPhases, "Charger phases", PhaseChoices),
        new(AdviceField.ChargerKw, "EV charger power (kW)"),
        new(AdviceField.ImportPrice, "Import (€/kWh incl. VAT)"),
        new(AdviceField.ExportPrice, "Net export (€/kWh)")
    ];

    public static IReadOnlyList<string> VehicleHeaders { get; } =
        ["Car", "Charging", "Battery (kWh)", "Full charges / wk", "Extra kWh / yr"];

    public static IReadOnlyList<VehicleAdviceFields> VehicleRows { get; } =
    [
        new(new(AdviceField.HybridCharging, "Car 1 charging", ChargingChoices),
            new(AdviceField.Car1Capacity, "Car 1 battery (kWh)"),
            new(AdviceField.Car1ChargesPerWeek, "Car 1 full charges / wk"),
            new(AdviceField.HybridKwh, "Car 1 extra (kWh/yr)")),
        new(new(AdviceField.ElectricCharging, "Car 2 charging", ChargingChoices),
            new(AdviceField.Car2Capacity, "Car 2 battery (kWh)"),
            new(AdviceField.Car2ChargesPerWeek, "Car 2 full charges / wk"),
            new(AdviceField.ElectricKwh, "Car 2 extra (kWh/yr)"))
    ];

    private static readonly IReadOnlyList<AdviceFieldDefinition> Fields =
        [.. GeneralFields, .. VehicleRows.SelectMany(vehicle => vehicle.Editors)];

    public const string ChargingHelp =
        "For extra home charging, enter the car battery size and equivalent full charges per week. Two half charges count as one full charge. "
        + "Enter extra kWh per year if you already know it. Select ‘In meter data’ when home charging is already included in the readings.";
    public const string BatteryPowerHelp =
        "Capacity (kWh) is how much energy the battery can store. Battery power (kW) is how fast it can charge or discharge. "
        + "Use the inverter's continuous AC rating if available. A blank power uses half the capacity as kW, limited by the known connection.";
    public const string EstimatedFieldsHelp =
        "Yellow cells show estimates when enough details are available. Type your own value to override an estimate, or clear it to restore the estimate.";
    public static string CostHelp =>
        $"Enter quote prices including VAT and any electrical upgrades. Blank prices use estimates: "
        + $"{Money(EquipmentBaseCost)} plus {Money(EquipmentCostPerKwh)}/kWh for equipment, and "
        + $"{Money(SinglePhaseInstallation)} for single-phase or {Money(ThreePhaseInstallation)} for three-phase installation. "
        + "Enter recurring battery costs such as maintenance or subscriptions under Battery costs / yr. This field defaults to zero.";
    public const string EstimateHelp =
        "Electricity / yr is the cost of imported electricity minus export revenue. Battery / yr covers recurring expenses such as maintenance and subscriptions. "
        + "Daily readings do not show when charging is possible. The range goes from no usable storage to one favorable cycle per day. "
        + "The calculation uses the saved netting settings for the selected period and constant unit prices. "
        + "It excludes fixed electricity charges, tiered rates and battery degradation.";

    private readonly BatteryAdviceData _data = new(databasePath);

    public BatteryHistory? History { get; private set; }
    public DataTable Offers { get; } = MakeTable("Quote", "Capacity (kWh)", "Battery power (kW)", "Phases",
        "Efficiency (%)", "Life (years)", "Purchase (€)", "Installation (€)", "Battery costs / yr (€)");
    public DataTable Results { get; } = MakeTable("Scenario", "Grid connection", "Capacity (kWh)", "Battery power (kW)", "Purchase", "Installation", "Investment",
        "Electricity / yr", "Battery / yr", "Payback", "Net savings / yr");

    public static int ResultColumnWeight(string name) => name switch
    {
        "Electricity / yr" or "Payback" or "Net savings / yr" => 115,
        "Grid connection" or "Scenario" => 100,
        "Battery / yr" => 80,
        _ => 75
    };

    public Task<List<BatteryAddress>> GetAddressesAsync() => _data.GetAddressesAsync();

    public BatteryAdviceDraft? GetDraft(long addressId) => _data.GetDraft(addressId);

    public void SaveDraft(long addressId, DateTime? throughDate, Func<AdviceField, string> input,
        Func<AdviceField, int> selection)
    {
        var fields = Fields.Where(field => field.Choices == null)
            .Select(field => (field.Key, Value: input(field.Key)))
            .Where(field => field.Value != SuggestedText(field.Key))
            .ToDictionary(field => field.Key, field => field.Value);
        var choices = Fields.Where(field => field.Choices != null)
            .ToDictionary(field => field.Key, field => selection(field.Key));
        var offers = Offers.Rows.Cast<DataRow>().Select(row =>
            row.ItemArray.Select(value => Convert.ToString(value, CultureInfo.CurrentCulture) ?? "").ToArray()).ToArray();

        _data.SaveDraft(addressId, new BatteryAdviceDraft(throughDate?.Date, fields, choices, offers));
    }

    public void RestoreOffers(BatteryAdviceDraft? draft)
    {
        Offers.Rows.Clear();
        if (draft == null)
            AddOffer();
        else
            foreach (var values in draft.Offers)
                Offers.Rows.Add(values);
    }

    public string DraftText(BatteryAdviceDraft? draft, AdviceField field) =>
        draft?.Fields.GetValueOrDefault(field) ?? SuggestedText(field);

    private string SuggestedText(AdviceField field) => field switch
    {
        AdviceField.ImportPrice => FormatRate(History?.ImportPrice),
        AdviceField.ExportPrice => FormatRate(History?.ExportPrice),
        _ => ""
    };

    public async Task<BatteryHistory> LoadAsync(long addressId, DateTime? throughDate = null)
    {
        History = null;
        History = await _data.GetHistoryAsync(addressId, throughDate);
        return History;
    }

    public void AddOffer() => Offers.Rows.Add(OfferValues($"Quote {Offers.Rows.Count + 1}", "", 1));

    public static bool IsEstimatedOfferColumn(string columnName) =>
        columnName is "Battery power (kW)" or "Purchase (€)" or "Installation (€)";

    public static string PreviewOfferEstimate(string columnName, string? capacityText, string? phasesText,
        int connectionSelection, string? breakerText)
    {
        var hasCapacity = TryParseNumber(capacityText, out var capacity) && capacity is >= 0.001m and <= 10000;
        var hasPhases = TryParseNumber(phasesText, out var phases) && phases is 1 or 3;
        var breaker = TryParseNumber(breakerText, out var amps) && amps is >= 0 and <= 1000 ? amps : 0;
        var connection = new ElectricalConnection(PhaseCount(connectionSelection), breaker, 0, 0);
        return columnName switch
        {
            "Battery power (kW)" when hasCapacity && hasPhases => EstimatePower(capacity, (int)phases, connection).ToString("F2"),
            "Purchase (€)" when hasCapacity => EstimatePurchase(capacity).ToString("F2"),
            "Installation (€)" when hasPhases => EstimateInstallation((int)phases).ToString("F2"),
            _ => ""
        };
    }

    private static string[] OfferValues(string name, string capacity, int phases) =>
        [name, capacity, "", phases.ToString(), (DefaultEfficiency * 100).ToString("F0"),
            DefaultLifetimeYears.ToString(), "", "", 0m.ToString("F2")];

    public static string DescribeHistory(BatteryAddress address, BatteryHistory history)
    {
        var solar = address.SolarPanels ? $"Solar panels: {address.SolarCapacityWp:N0} Wp." : "No solar panels registered.";
        if (!history.Start.HasValue || !history.End.HasValue)
            return $"{solar} No electricity meter readings are available.";

        var days = (history.End.Value - history.Start.Value).Days + 1;
        var coverage = history.CanAnnualize
            ? history.Days.Count == days ? "All days are covered." : "Missing days are estimated by calendar month."
            : "An annual estimate needs usable readings for at least half the days in each calendar month.";
        var import = history.ImportPrice.HasValue ? history.ImportSource : "enter manually";
        var export = history.ExportPrice.HasValue ? history.ExportSource : "enter manually, including zero if applicable";
        return $"{history.Start:d} to {history.End:d} · {history.Days.Count} of {days} days. {solar}\n"
            + $"Recorded: {history.Days.Sum(day => day.Import):N0} kWh imported and {history.Days.Sum(day => day.Export):N0} kWh exported. {coverage}\n"
            + $"Suggested import rate: {import}. Suggested export rate: {export}.";
    }

    public static string FormatRate(decimal? rate) => rate.HasValue ? RoundMoney(rate.Value).ToString("F2") : "";

    public static string FormatRateInput(string input) =>
        TryParseNumber(input, out var rate) && rate is >= -100 and <= 100 ? FormatRate(rate) : input;

    public bool TryCalculate(Func<AdviceField, string> input, Func<AdviceField, int> selection, out string message)
    {
        Results.Rows.Clear();
        if (History is not { CanAnnualize: true } history)
        {
            message = "Select an address and period with enough daily readings for an annual estimate.";
            return false;
        }
        if (Offers.Rows.Count == 0)
        {
            message = "Add at least one battery quote.";
            return false;
        }

        var errors = new List<string>();
        var (connection, cars) = ReadUsage(input, selection, errors);
        var prices = ReadPrices(input, errors, history.ExportFee);
        var offers = Offers.Rows.Cast<DataRow>().Select((row, index) => ReadOffer(row, index + 1, connection, errors)).ToArray();
        if (errors.Count > 0)
        {
            message = errors[0];
            return false;
        }

        for (var index = 0; index < offers.Length; index++)
        {
            var offer = offers[index];
            var row = Offers.Rows[index];
            if (!offer.PurchaseEstimated)
                row[6] = offer.Purchase.ToString("F2");
            if (!offer.InstallationEstimated)
                row[7] = offer.Installation.ToString("F2");
            row[8] = offer.AnnualCosts.ToString("F2");
        }

        message = RenderComparison(history, prices, connection, cars, offers);
        return true;
    }

    public bool TrySuggest(Func<AdviceField, string> input, Func<AdviceField, int> selection,
        out DataRow? suggestedRow, out string message)
    {
        suggestedRow = null;
        if (History is not { CanAnnualize: true } history)
        {
            message = "Select an address and period with enough daily readings for an annual estimate.";
            return false;
        }

        var errors = new List<string>();
        var (connection, cars) = ReadUsage(input, selection, errors);
        if (errors.Count > 0)
        {
            message = errors[0];
            return false;
        }

        var average = BatteryAdviceCalculator.AverageShiftableEnergy(history.Days, cars, connection.ChargerKw, DefaultEfficiency);
        if (average == 0)
        {
            message = "The selected readings do not show daily import and surplus export that a battery could shift.";
            return false;
        }

        var capacity = Math.Min(10000m, Math.Ceiling(average * 2) / 2);
        var phases = connection.Phases == 3 ? 3 : 1;
        var values = OfferValues("Meter-based estimate", capacity.ToString("F1"), phases);
        suggestedRow = Offers.Rows.Cast<DataRow>().FirstOrDefault(row => values.SequenceEqual(row.ItemArray));
        if (suggestedRow == null)
        {
            var placeholder = Offers.Rows.Cast<DataRow>().Select((row, index) => (row, index))
                .FirstOrDefault(item => OfferValues($"Quote {item.index + 1}", "", 1).SequenceEqual(item.row.ItemArray)).row;
            if (placeholder == null)
                suggestedRow = Offers.Rows.Add(values);
            else
            {
                placeholder.ItemArray = values;
                suggestedRow = placeholder;
            }
        }
        var offer = ReadOffer(suggestedRow, Offers.Rows.IndexOf(suggestedRow) + 1, connection, errors);
        var explanation = $"Suggested {capacity:N1} kWh and {offer.PowerKw:N2} kW, based on average daily energy that could be shifted.";
        if (connection.Phases == 0)
            explanation += " Single-phase is assumed until you select a grid connection.";

        var prices = ReadPrices(input, errors, history.ExportFee);
        Results.Rows.Clear();
        message = errors.Count == 0
            ? $"{explanation} {RenderComparison(history, prices, connection, cars, [offer])}"
            : $"{explanation} To calculate savings, enter valid import and net export rates.";
        return true;
    }

    private static (ElectricalConnection Connection, VehicleCharging[] Cars) ReadUsage(Func<AdviceField, string> input,
        Func<AdviceField, int> selection, List<string> errors)
    {
        decimal Read(AdviceField field, decimal min, decimal max, bool optional = false) =>
            Number(input(field), Label(field), min, max, errors, optional) ?? 0;
        int Phases(AdviceField field) => PhaseCount(selection(field));
        VehicleCharging Vehicle(VehicleAdviceFields row)
        {
            var chargingTime = selection(row.Charging.Key) switch
            {
                2 => ChargingTime.Daytime,
                3 => ChargingTime.Evening,
                _ => ChargingTime.NoExtraCharging
            };
            if (chargingTime == ChargingTime.NoExtraCharging)
                return new(0, chargingTime);

            var annualInput = input(row.AnnualConsumption.Key);
            if (!string.IsNullOrWhiteSpace(annualInput))
            {
                var annualKwh = Number(annualInput, row.AnnualConsumption.Label, 0.001m, 100000, errors, optional: false) ?? 0;
                return new(annualKwh, chargingTime);
            }

            var batteryKwh = Read(row.Capacity.Key, 0.1m, 500);
            var fullChargesPerWeek = Read(row.ChargesPerWeek.Key, 0.01m, 14);
            return new(batteryKwh * fullChargesPerWeek / 7 * 365, chargingTime);
        }

        var connection = new ElectricalConnection(Phases(AdviceField.ConnectionPhases),
            Read(AdviceField.BreakerAmps, 0, 1000, optional: true), Phases(AdviceField.ChargerPhases),
            Read(AdviceField.ChargerKw, 0, 1000, optional: true));
        var cars = VehicleRows.Select(Vehicle).ToArray();
        return (connection, cars);
    }

    private static ElectricityPrices ReadPrices(Func<AdviceField, string> input, List<string> errors, decimal exportFee)
    {
        decimal Rate(AdviceField field) => RoundMoney(Number(input(field), Label(field), -100, 100, errors, false) ?? 0);
        return new ElectricityPrices(Rate(AdviceField.ImportPrice), Rate(AdviceField.ExportPrice), exportFee);
    }

    private string RenderComparison(BatteryHistory history, ElectricityPrices prices, ElectricalConnection connection,
        IReadOnlyList<VehicleCharging> cars, IReadOnlyList<BatteryOffer> offers)
    {
        var comparison = BatteryAdviceCalculator.Compare(history.Days, prices, connection, cars, offers);
        var baseline = comparison.AnnualCostWithDirectCharging ?? comparison.AnnualCostWithoutBattery;
        Results.Rows.Add("Without battery", "", "", "", Money(0), Money(0), Money(0),
            Money(comparison.AnnualCostWithoutBattery), Money(0), "", "");
        if (comparison.AnnualCostWithDirectCharging is decimal direct)
            Results.Rows.Add("Without battery · direct solar charging", "", "", "", Money(0), Money(0), Money(0),
                Money(direct), Money(0), "", Money(comparison.AnnualCostWithoutBattery - direct));

        foreach (var estimate in comparison.Estimates)
        {
            var offer = estimate.Offer;
            var earliest = estimate.EarliestPayback;
            var latest = estimate.LatestPayback;
            var outsideLife = $"no payback within {offer.LifetimeYears} years";
            var payback = earliest.HasValue
                ? $"{earliest:N1} years – {(latest.HasValue ? $"{latest:N1} years" : outsideLife)}"
                : $"No payback within {offer.LifetimeYears} years";
            var power = offer.PowerEstimated ? $"{offer.PowerKw:N2} (est.)" : $"{offer.PowerKw:N2}";
            var minimumElectricityCost = baseline - (estimate.MaximumAnnualSavings + offer.AnnualCosts);
            var maximumElectricityCost = baseline - (estimate.MinimumAnnualSavings + offer.AnnualCosts);
            Results.Rows.Add(offer.Name, CompatibilityLabel(estimate.Compatibility), offer.CapacityKwh.ToString("0.###"), power,
                Money(offer.Purchase, offer.PurchaseEstimated),
                Money(offer.Installation, offer.InstallationEstimated), Money(offer.Investment, offer.PurchaseEstimated || offer.InstallationEstimated),
                Range(minimumElectricityCost, maximumElectricityCost), Money(offer.AnnualCosts),
                payback, Range(estimate.MinimumAnnualSavings, estimate.MaximumAnnualSavings));
        }

        var possible = comparison.Estimates.Where(estimate => estimate.EarliestPayback.HasValue)
            .OrderBy(estimate => estimate.EarliestPayback).FirstOrDefault();
        var usedPrices = $"Rates used: {prices.Import:N2} €/kWh for import and {prices.Export:N2} €/kWh for net export.";
        var advice = possible == null
            ? "No quote pays back within the stated battery life, even in the favorable scenario."
            : $"Shortest possible payback: {possible.Offer.Name} ({possible.EarliestPayback:N1} years).";
        var netting = comparison.NettedExportWithoutBattery > 0
            ? $" Net metering offsets {comparison.NettedExportWithoutBattery:N0} kWh of exported electricity in the no-battery scenario."
            : " No export was offset by net metering in the no-battery scenario.";
        return $"{advice} {usedPrices}{netting}";
    }

    private static string CompatibilityLabel(ConnectionFit fit) => fit switch
    {
        ConnectionFit.IndicativeFit => "Likely compatible",
        ConnectionFit.InverterRequiresThreePhases => "Inverter needs three phases",
        ConnectionFit.ChargerRequiresThreePhases => "Charger needs three phases",
        ConnectionFit.PowerTooHigh => "Exceeds connection capacity",
        _ => "Installer check needed"
    };

    private static BatteryOffer ReadOffer(DataRow row, int number, ElectricalConnection connection, List<string> errors)
    {
        string Read(int column) => Convert.ToString(row[column], CultureInfo.CurrentCulture)?.Trim() ?? "";
        decimal? Value(int column, decimal min, decimal max, bool optional = false) =>
            Number(Read(column), $"Quote {number} – {row.Table.Columns[column].ColumnName}", min, max, errors, optional);
        var name = Read(0);
        if (name.Length == 0)
            errors.Add($"Enter a name for quote {number}.");
        var capacity = Value(1, 0.001m, 10000) ?? 0;
        var power = Value(2, 0.001m, 10000, optional: true);
        var phases = Value(3, 1, 3) ?? 0;
        if (phases != 0 && phases is not (1 or 3))
            errors.Add($"Quote {number} – enter 1 or 3 phases.");
        var efficiency = Value(4, 0.01m, 100) ?? 0;
        var years = Value(5, 1, 100) ?? 0;
        if (years != decimal.Truncate(years))
            errors.Add($"Quote {number} – enter battery life in whole years.");

        var purchase = Value(6, 0, 10000000, optional: true);
        var installation = Value(7, 0, 10000000, optional: true);
        var annualCosts = Value(8, 0, 10000000, optional: true) ?? 0;
        var offer = new BatteryOffer(name, capacity, power ?? EstimatePower(capacity, (int)phases, connection),
            (int)phases, efficiency / 100, (int)years,
            purchase.HasValue ? RoundMoney(purchase.Value) : EstimatePurchase(capacity),
            installation.HasValue ? RoundMoney(installation.Value) : EstimateInstallation((int)phases),
            RoundMoney(annualCosts))
        {
            PowerEstimated = power == null,
            PurchaseEstimated = purchase == null,
            InstallationEstimated = installation == null
        };
        if (offer.Investment == 0)
            errors.Add($"Quote {number} – enter a purchase or installation cost greater than zero.");
        return offer;
    }

    private static int PhaseCount(int selection) => selection switch { 1 => 1, 2 => 3, _ => 0 };
    private static decimal EstimatePurchase(decimal capacity) => RoundMoney(EquipmentBaseCost + EquipmentCostPerKwh * capacity);
    private static decimal EstimateInstallation(int phases) => phases == 3 ? ThreePhaseInstallation : SinglePhaseInstallation;

    private static decimal EstimatePower(decimal capacity, int phases, ElectricalConnection connection)
    {
        var power = RoundMoney(capacity / 2);
        if (connection.BreakerAmps > 0 && phases > 0 && phases <= connection.Phases)
        {
            var connectionLimit = connection.BreakerAmps * 230 / 1000 * phases;
            power = Math.Min(power, Math.Floor(connectionLimit * 100) / 100);
        }
        return Math.Max(0.01m, power);
    }

    private static decimal? Number(string value, string label, decimal min, decimal max, List<string> errors, bool optional)
    {
        if (optional && string.IsNullOrWhiteSpace(value))
            return null;
        if (TryParseNumber(value, out var number) && number >= min && number <= max)
            return number;
        errors.Add($"{label}: enter a number between {min} and {max}.");
        return null;
    }

    private static bool TryParseNumber(string? value, out decimal number) =>
        decimal.TryParse(value, NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite
            | NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.CurrentCulture, out number);

    private static string Label(AdviceField field) => Fields.Single(item => item.Key == field).Label;
    private static decimal RoundMoney(decimal value) => decimal.Round(value, 2, MidpointRounding.AwayFromZero);
    private static string Money(decimal value, bool estimated = false) => $"€ {RoundMoney(value):N2}{(estimated ? " (est.)" : "")}";
    private static string Range(decimal min, decimal max) => RoundMoney(min) == RoundMoney(max) ? Money(min) : $"{Money(min)} – {Money(max)}";

    private static DataTable MakeTable(params string[] columns)
    {
        var table = new DataTable { Locale = CultureInfo.CurrentCulture };
        foreach (var column in columns)
            table.Columns.Add(column);
        return table;
    }
}
