using EnergyUse.Common.Enums;
using EnergyUse.Core.BatteryAdvice;
using EnergyUse.Core.Context;
using EnergyUse.Models;
using Microsoft.Data.Sqlite;
using Xunit;

namespace EnergyUse.Tests;

public class BatteryAdviceTests
{
    private static readonly DateTime Day = new(2025, 1, 1);
    private static readonly DailyElectricity[] Year = [new(Day, 10, 8, 365)];
    private static readonly ElectricityPrices Prices = new(.35m, .10m);
    private static readonly ElectricalConnection Connection = new(1, 25, 1, 0);
    private static readonly BatteryOffer Offer = new("A", 4, 2, 1, .80m, 10, 700, 200, 28.5m);

    [Fact]
    public void IncludesChargingLossesMissedExportAndAllCostsInPayback()
    {
        var comparison = BatteryAdviceCalculator.Compare(Year, Prices, Connection, [], [Offer]);
        var result = Assert.Single(comparison.Estimates);

        Assert.Equal(985.50m, comparison.AnnualCostWithoutBattery);
        Assert.Equal(900m, result.Offer.Investment);
        Assert.Equal(-28.5m, result.MinimumAnnualSavings);
        Assert.Equal(300m, result.MaximumAnnualSavings);
        Assert.Equal(3m, result.EarliestPayback);
        Assert.Null(result.LatestPayback);
    }

    [Fact]
    public void CountsOnlyAddedCarChargingAndKeepsDirectSolarOutOfBatterySavings()
    {
        var existing = BatteryAdviceCalculator.Compare(Year, Prices, Connection,
            [new(1200, ChargingTime.NoExtraCharging)], [Offer]);
        Assert.Equal(985.50m, existing.AnnualCostWithoutBattery);

        var both = BatteryAdviceCalculator.Compare(Year, Prices, Connection,
            [new(730, ChargingTime.Daytime), new(1095, ChargingTime.Evening)],
            [Offer with { CapacityKwh = 10, AnnualCosts = 0 }]);
        Assert.Equal(1624.25m, both.AnnualCostWithoutBattery);
        Assert.Equal(1441.75m, both.AnnualCostWithDirectCharging);
        Assert.Equal(394.20m, Assert.Single(both.Estimates).MaximumAnnualSavings);
    }

    [Fact]
    public void RecalculatesNettedExportAfterBatteryLossesAndStillChargesExportFees()
    {
        DailyElectricity[] nettedYear = [Year[0] with { NettingFraction = 1 }];
        var prices = Prices with { ExportFee = .14m };
        var comparison = BatteryAdviceCalculator.Compare(nettedYear, prices, Connection, [],
            [Offer with { AnnualCosts = 0 }]);
        Assert.Equal(2920m, comparison.NettedExportWithoutBattery);
        Assert.Equal(664.30m, comparison.AnnualCostWithoutBattery);
        Assert.Equal(127.75m, Assert.Single(comparison.Estimates).MaximumAnnualSavings);

        var withoutFee = BatteryAdviceCalculator.Compare(nettedYear, Prices, Connection, [],
            [Offer with { AnnualCosts = 0 }]);
        Assert.Equal(255.50m, withoutFee.AnnualCostWithoutBattery);
        Assert.Equal(0m, Assert.Single(withoutFee.Estimates).MaximumAnnualSavings);
    }

    [Fact]
    public void NetsEligibleExportAcrossDaysUpToTotalImportAndCreditsTheRemainderAtTheExportRate()
    {
        DailyElectricity[] days = [new(Day, 0, 12, NettingFraction: .50m), new(Day.AddDays(1), 4, 2)];
        var comparison = BatteryAdviceCalculator.Compare(days, Prices with { ExportFee = .05m }, Connection, [], []);
        Assert.Equal(4m, comparison.NettedExportWithoutBattery);
        Assert.Equal(-.80m, comparison.AnnualCostWithoutBattery);
    }

    [Theory]
    [InlineData(1, 3, 25, 2, ConnectionFit.InverterRequiresThreePhases)]
    [InlineData(3, 3, 25, 2, ConnectionFit.IndicativeFit)]
    [InlineData(1, 1, 25, 6, ConnectionFit.PowerTooHigh)]
    [InlineData(0, 1, 25, 2, ConnectionFit.NeedsReview)]
    public void ChecksConnectionAndAvoidsPaybackForIncompatibleOffers(int phases, int inverterPhases,
        int amps, int power, ConnectionFit expected)
    {
        var comparison = BatteryAdviceCalculator.Compare(Year, Prices, new(phases, amps, 0, 0), [],
            [Offer with { Phases = inverterPhases, PowerKw = power }]);
        var result = Assert.Single(comparison.Estimates);
        Assert.Equal(expected, result.Compatibility);
        if (expected is ConnectionFit.PowerTooHigh or ConnectionFit.InverterRequiresThreePhases)
            Assert.Null(result.EarliestPayback);
    }

    [Fact]
    public void ReturnsNoPaybackForNegativeSavingsOrBeyondBatteryLifetime()
    {
        var comparison = BatteryAdviceCalculator.Compare(Year, Prices, Connection, [],
            [Offer with { AnnualCosts = 400 }, Offer with { LifetimeYears = 2 }]);
        Assert.All(comparison.Estimates, estimate => Assert.Null(estimate.EarliestPayback));
    }

    [Fact]
    public void ExcludesGapsDuplicatesResetsAndMeterChanges()
    {
        var days = BatteryAdviceData.GetDailyReadings([
            Reading(0, 20, 1), Reading(1, 24, 3), Reading(3, 40, 6),
            Reading(4, 43, 7), Reading(4, 43, 7), Reading(5, 44, 8),
            Reading(6, 1, 1), Reading(7, 2, 1, meter: 2)]);
        var day = Assert.Single(days);
        Assert.Equal(Day, day.Date);
        Assert.Equal(4m, day.Normal);
        Assert.Equal(2m, day.ReturnNormal);
    }

    [Fact]
    public async Task LoadsRatesAndMeterCoverageForSelectedAddressAndYear()
    {
        var path = Path.Combine(Path.GetTempPath(), $"EnergyUse-battery-{Guid.NewGuid():N}.sqlite");
        try
        {
            using (var db = new EnergyUseContext(path))
            {
                db.EnergyTypes.Single(type => type.Id == 1).HasNormalAndLow = false;
                db.Addresses.Add(new Address
                {
                    Id = 1, Description = "Testadres", DefaultTariffGroupId = 2, GeneralTariffGroupId = 1,
                    SolarPanelsAvailable = true, TotalCapacity = 4000
                });
                db.Meters.Add(new Meter { Id = 1, AddressId = 1, EnergyTypeId = 1, ActiveFrom = Day });
                db.MeterReadings.AddRange(Enumerable.Range(0, 366).Select(day => Reading(day, day * 3m, day * 2m)));
                db.EnergySubTypes.Add(new EnergySubType { Id = 6, Description = "Return costs normal" });
                foreach (var (subtype, group, price) in new (int, int, decimal)[]
                         { (1, 2, .30m), (5, 1, .10m), (3, 2, -.15m), (6, 2, -.05m) })
                {
                    db.CostCategories.Add(new CostCategory
                    {
                        Id = subtype, Name = $"Tarief {subtype}", EnergyTypeId = 1, EnergySubTypeId = subtype,
                        TariffGroupTypeId = group == 1 ? (int)TariffGroupType.GeneralCosts : (int)TariffGroupType.EnergyCosts,
                        CalculateVat = true
                    });
                    db.TariffGroupCostCategories.Add(new TariffGroupCostCategory { TariffGroupId = group, CostCategoryId = subtype });
                    db.Rates.Add(new Rate
                    {
                        EnergyTypeId = 1, CostCategoryId = subtype, TariffGroupId = group, RateValue = price,
                        RateTypeId = (int)RateType.FixedPrice, StartRate = Day, EndRate = Day.AddYears(1)
                    });
                    db.VatTarifs.Add(new VatTarif
                    {
                        CostCategoryId = subtype, Tarif = 21m, StartDate = Day, EndDate = Day.AddYears(1)
                    });
                }
                await db.SaveChangesAsync();
            }

            var source = new BatteryAdviceData(path);
            Assert.Equal(4000, Assert.Single(await source.GetAddressesAsync()).SolarCapacityWp);
            var history = await source.GetHistoryAsync(1, Day.AddDays(364));
            Assert.True(history.CanAnnualize);
            Assert.Equal(365, history.Days.Count);
            Assert.Equal(1095m, history.Days.Sum(day => day.Import));
            Assert.Equal(730m, history.Days.Sum(day => day.Export));
            Assert.Equal(.484m, history.ImportPrice);
            Assert.Equal(.121m, history.ExportPrice);
            Assert.Equal(.0605m, history.ExportFee);
            var partial = await source.GetHistoryAsync(1, Day.AddMonths(3));
            Assert.False(partial.CanAnnualize);

            var form = new BatteryAdviceFormModel(path);
            await form.LoadAsync(1, Day.AddDays(364));
            form.AddOffer();
            string Input(AdviceField field) => field switch
            {
                AdviceField.ImportPrice => .254m.ToString("F3"),
                AdviceField.ExportPrice => .155m.ToString("F3"),
                _ => ""
            };
            int Selection(AdviceField field) => 0;

            Assert.False(form.TryCalculate(Input, Selection, out var error));
            Assert.Contains("Capacity", error);
            Assert.Empty(form.Results.Rows);

            var quote = form.Offers.Rows[0];
            quote[1] = "5";
            quote[2] = "2";
            quote[3] = "3";
            Assert.True(form.TryCalculate(Input, Selection, out var advice));
            Assert.Contains($"{.25m:N2} €/kWh for import and {.16m:N2} €/kWh for net export", advice);
            Assert.Equal(.48m.ToString("F2"), BatteryAdviceFormModel.FormatRate(history.ImportPrice));
            Assert.Equal(.12m.ToString("F2"), BatteryAdviceFormModel.FormatRate(history.ExportPrice));
            Assert.Equal($"€ {156.95m:N2}", form.Results.Rows[0]["Electricity / yr"]);
            var estimate = form.Results.Rows[1];
            Assert.Equal($"€ {109.50m:N2} – € {156.95m:N2}", estimate["Electricity / yr"]);
            Assert.Equal($"€ {0m:N2}", form.Results.Rows[0]["Battery / yr"]);
            Assert.Equal(form.Results.Columns["Electricity / yr"]!.Ordinal + 2, form.Results.Columns["Payback"]!.Ordinal);
            Assert.Equal("No payback within 10 years", estimate["Payback"]);
            Assert.Equal($"{2m:N2}", estimate["Battery power (kW)"]);
            Assert.Equal($"€ {3000m:N2} (est.)", estimate["Purchase"]);
            Assert.Equal($"€ {1000m:N2} (est.)", estimate["Installation"]);
            Assert.Equal($"€ {4000m:N2} (est.)", estimate["Investment"]);

            quote[2] = "";
            Assert.True(form.TryCalculate(Input, Selection, out _));
            Assert.Equal($"{2.5m:N2} (est.)", form.Results.Rows[1]["Battery power (kW)"]);
            Assert.Equal("", quote[2]);

            quote[6] = 1234.125m.ToString("F3");
            quote[7] = "0";
            Assert.True(form.TryCalculate(Input, Selection, out _));
            var priced = form.Results.Rows[1];
            Assert.Equal($"€ {1234.13m:N2}", priced["Purchase"]);
            Assert.Equal($"€ {0m:N2}", priced["Installation"]);
            Assert.Equal(1234.13m.ToString("F2"), quote[6]);

            quote[8] = "50";
            Assert.True(form.TryCalculate(Input, Selection, out _));
            var withRunningCosts = form.Results.Rows[1];
            Assert.Equal($"€ {109.50m:N2} – € {156.95m:N2}", withRunningCosts["Electricity / yr"]);
            Assert.Equal($"€ {50m:N2}", withRunningCosts["Battery / yr"]);
            Assert.Equal($"€ {-50m:N2} – € {-2.55m:N2}", withRunningCosts["Net savings / yr"]);

            string CarBatteries(AdviceField field) => field switch
            {
                AdviceField.Car1Capacity => "35",
                AdviceField.Car1ChargesPerWeek => .2m.ToString(),
                AdviceField.Car2Capacity => "50",
                AdviceField.Car2ChargesPerWeek => .14m.ToString(),
                _ => Input(field)
            };
            int BothCarsChargeAtNight(AdviceField field) =>
                field is AdviceField.HybridCharging or AdviceField.ElectricCharging ? 3 : 0;
            Assert.True(form.TryCalculate(CarBatteries, BothCarsChargeAtNight, out _));
            Assert.Equal($"€ {339.45m:N2}", form.Results.Rows[0]["Electricity / yr"]);
            Assert.True(form.TryCalculate(field => field == AdviceField.HybridKwh ? "730" : CarBatteries(field),
                BothCarsChargeAtNight, out _));
            Assert.Equal($"€ {430.70m:N2}", form.Results.Rows[0]["Electricity / yr"]);
            Assert.False(form.TryCalculate(field => field == AdviceField.Car1ChargesPerWeek ? "" : CarBatteries(field),
                BothCarsChargeAtNight, out var missingFrequency));
            Assert.Contains("Car 1 full charges", missingFrequency);

            form.AddOffer();
            form.Offers.Rows[1][0] = "Unfinished quote";
            var endDate = Day.AddDays(364);
            form.SaveDraft(1, endDate, field => field switch
            {
                AdviceField.ImportPrice => .37m.ToString("F2"),
                AdviceField.ExportPrice => BatteryAdviceFormModel.FormatRate(history.ExportPrice),
                AdviceField.BreakerAmps => "25",
                AdviceField.Car1Capacity => "35",
                _ => ""
            }, field => field == AdviceField.ConnectionPhases ? 2 : 0);

            var reopened = new BatteryAdviceFormModel(path);
            var draft = Assert.IsType<BatteryAdviceDraft>(reopened.GetDraft(1));
            Assert.Equal(endDate, draft.ThroughDate);
            Assert.Equal(2, draft.Choices[AdviceField.ConnectionPhases]);
            Assert.Equal("25", draft.Fields[AdviceField.BreakerAmps]);
            Assert.Equal("35", draft.Fields[AdviceField.Car1Capacity]);
            Assert.Null(reopened.GetDraft(2));
            Assert.False(draft.Fields.ContainsKey(AdviceField.ExportPrice));
            await reopened.LoadAsync(1, draft.ThroughDate);
            Assert.Equal(.37m.ToString("F2"), reopened.DraftText(draft, AdviceField.ImportPrice));
            Assert.Equal(.12m.ToString("F2"), reopened.DraftText(draft, AdviceField.ExportPrice));
            reopened.RestoreOffers(draft);
            Assert.Equal(1234.13m.ToString("F2"), reopened.Offers.Rows[0][6]);
            Assert.Equal("Unfinished quote", reopened.Offers.Rows[1][0]);
            Assert.Equal("", reopened.Offers.Rows[1][1]);

            reopened.Offers.Rows.Clear();
            reopened.SaveDraft(1, null, _ => "", _ => 0);
            var cleared = Assert.IsType<BatteryAdviceDraft>(form.GetDraft(1));
            Assert.Null(cleared.ThroughDate);
            Assert.Empty(cleared.Offers);
            Assert.Equal("", cleared.Fields[AdviceField.ExportPrice]);

            reopened.RestoreOffers(null);
            Assert.True(reopened.TrySuggest(Input, Selection, out var suggested, out var suggestionMessage));
            Assert.NotNull(suggested);
            Assert.Single(reopened.Offers.Rows);
            Assert.Equal("Meter-based estimate", suggested["Quote"]);
            Assert.Equal(2m.ToString("F1"), suggested["Capacity (kWh)"]);
            Assert.Equal("", suggested["Battery power (kW)"]);
            Assert.Equal($"{1m:N2} (est.)", reopened.Results.Rows[1]["Battery power (kW)"]);
            var capacityText = Assert.IsType<string>(suggested["Capacity (kWh)"]);
            Assert.Equal(1m.ToString("F2"), BatteryAdviceFormModel.PreviewOfferEstimate(
                "Battery power (kW)", capacityText, "1", 0, ""));
            Assert.Equal(1650m.ToString("F2"), BatteryAdviceFormModel.PreviewOfferEstimate(
                "Purchase (€)", capacityText, "1", 0, ""));
            Assert.Equal(1000m.ToString("F2"), BatteryAdviceFormModel.PreviewOfferEstimate(
                "Installation (€)", "", "3", 0, ""));
            Assert.Equal("", BatteryAdviceFormModel.PreviewOfferEstimate(
                "Battery power (kW)", "", "1", 0, ""));
            Assert.Contains("Single-phase is assumed", suggestionMessage);

            Assert.True(reopened.TrySuggest(Input, Selection, out var repeated, out _));
            Assert.Same(suggested, repeated);
            suggested["Purchase (€)"] = "500";
            string FuseInput(AdviceField field) => field == AdviceField.BreakerAmps ? "2" : Input(field);
            int SinglePhase(AdviceField field) => field == AdviceField.ConnectionPhases ? 1 : 0;
            Assert.True(reopened.TrySuggest(FuseInput, SinglePhase, out var capped, out _));
            Assert.NotSame(suggested, capped);
            Assert.Equal("500", suggested["Purchase (€)"]);
            Assert.Equal($"{.46m:N2} (est.)", reopened.Results.Rows[1]["Battery power (kW)"]);
            Assert.Equal(.46m.ToString("F2"), BatteryAdviceFormModel.PreviewOfferEstimate(
                "Battery power (kW)", capacityText, "1", 1, "2"));
            Assert.Equal("", capped!["Battery power (kW)"]);
            capped["Battery power (kW)"] = .40m.ToString("F2");
            Assert.True(reopened.TryCalculate(FuseInput, SinglePhase, out _));
            Assert.Equal($"{.40m:N2}", reopened.Results.Rows[2]["Battery power (kW)"]);

            Assert.True(reopened.TrySuggest(_ => "", Selection, out _, out var missingRates));
            Assert.Contains("enter valid import and net export rates", missingRates);
            Assert.Empty(reopened.Results.Rows);

            Assert.False(reopened.TrySuggest(field => field == AdviceField.HybridKwh ? "1000" : Input(field),
                field => field == AdviceField.HybridCharging ? 2 : 0, out _, out var noSurplus));
            Assert.Contains("surplus export", noSurplus);

            using (var db = new EnergyUseContext(path))
            {
                db.Nettings.AddRange(
                    new Netting { EnergyTypeId = 1, StartDate = Day, EndDate = Day.AddDays(30), Rate = 100 },
                    new Netting { EnergyTypeId = 1, StartDate = Day.AddDays(31), EndDate = Day.AddDays(364), Rate = 0 });
                await db.SaveChangesAsync();
            }
            var withNetting = await source.GetHistoryAsync(1, Day.AddDays(364));
            Assert.Equal(31, withNetting.Days.Count(day => day.NettingFraction == 1m));
            Assert.Equal(334, withNetting.Days.Count(day => day.NettingFraction == 0m));
            await reopened.LoadAsync(1, Day.AddDays(364));
            Assert.True(reopened.TrySuggest(Input, Selection, out _, out var nettedAdvice));
            Assert.Contains("Net metering offsets 62 kWh", nettedAdvice);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    private static MeterReading Reading(int offset, decimal import, decimal export, int meter = 1) => new()
    {
        RegistrationDate = Day.AddDays(offset), MeterId = meter, EnergyTypeId = 1,
        RateNormal = import, ReturnDeliveryNormal = export
    };
}
