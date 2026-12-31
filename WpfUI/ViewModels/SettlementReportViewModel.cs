using System.Collections.ObjectModel;
using System.Text.Json;
using System.Windows.Input;
using EnergyUse.Core.Controllers;
using EnergyUse.Models;
using EnergyUse.Models.Common;
using EnergyUse.Core.Interfaces;
using System.Windows;

namespace WpfUI.ViewModels;

public class SettlementReportViewModel : ViewModelBase
{
    private readonly SelectReportParametersController _controller;
    private readonly ISettingsService _settings;
    private bool _isApplyingPredefinedPeriod;
    private bool _isChangingAddress;

    public ObservableCollection<DateSelectionViewModel> DateSelections { get; } = new();

    public IList<Address> AddressList { get; private set; } = new List<Address>();
    public IList<PreDefinedPeriod> PredefinedPeriods { get; private set; } = new List<PreDefinedPeriod>();
    public IList<SelectionItem> ReportTypes { get; private set; } = new List<SelectionItem>();

    private Address? _selectedAddress;
    public Address? SelectedAddress
    {
        get => _selectedAddress;
        set
        {
            if (!SetProperty(ref _selectedAddress, value))
                return;

            if (value != null)
            {
                // Adres onthouden
                _settings.Save("LastSelectedAddress", value.Id.ToString());

                _isChangingAddress = true;
                try
                {
                    restoreLastSelection(value.Id);
                }
                finally
                {
                    _isChangingAddress = false;
                }
            }

            OnPropertyChanged(nameof(IsValid));
        }
    }

    private PreDefinedPeriod? _selectedPredefinedPeriod;
    public PreDefinedPeriod? SelectedPredefinedPeriod
    {
        get => _selectedPredefinedPeriod;
        set
        {
            if (SetProperty(ref _selectedPredefinedPeriod, value) && value != null)
            {
                _isApplyingPredefinedPeriod = true;
                try
                {
                    applyPredefinedPeriod(value);
                }
                finally
                {
                    _isApplyingPredefinedPeriod = false;
                }
            }

            OnPropertyChanged(nameof(IsValid));
        }
    }

    private SelectionItem? _selectedReportType;
    public SelectionItem? SelectedReportType
    {
        get => _selectedReportType;
        set
        {
            if (!SetProperty(ref _selectedReportType, value))
                return;

            if (value?.Description == null)
                return;

            var report = Enum.Parse<EnergyUse.Common.Enums.ReportType>(value.Description);

            switch (report)
            {
                case EnergyUse.Common.Enums.ReportType.Rates:
                    ShowRates = true;
                    ShowRatesVisible = false;
                    break;

                case EnergyUse.Common.Enums.ReportType.SettlementCompact:
                    ShowRates = false;
                    ShowRatesVisible = true;
                    break;

                default:
                    ShowRates = true;
                    ShowRatesVisible = true;
                    break;
            }

            OnPropertyChanged(nameof(ShowRates));
            OnPropertyChanged(nameof(ShowRatesVisible));
            OnPropertyChanged(nameof(IsValid));
        }
    }

    private bool _predictMissingData = true;
    public bool PredictMissingData
    {
        get => _predictMissingData;
        set { SetProperty(ref _predictMissingData, value); OnPropertyChanged(nameof(IsValid)); }
    }

    private bool _showRates = true;
    public bool ShowRates
    {
        get => _showRates;
        set { SetProperty(ref _showRates, value); OnPropertyChanged(nameof(IsValid)); }
    }

    private bool _showRatesVisible = true;
    public bool ShowRatesVisible
    {
        get => _showRatesVisible;
        set { SetProperty(ref _showRatesVisible, value); }
    }

    public bool IsValid =>
        SelectedAddress != null &&
        SelectedReportType != null &&
        DateSelections.Any() &&
        DateSelections.All(d => d.IsValid());

    public ICommand AddDateSelectionCommand { get; }
    public ICommand ClearPredefinedPeriodCommand { get; }
    public ICommand SelectCommand { get; }
    public ICommand CancelCommand { get; }

    public event Action<bool>? closeRequested;

    public SettlementReportViewModel(ISettingsService settings)
    {
        _settings = settings;

        _controller = new SelectReportParametersController(Managers.Config.GetDbFileName());
        _controller.Initialize();

        AddDateSelectionCommand = new RelayCommand(_ =>
        {
            if (SelectedAddress != null)
                addDateSelectionForAddress(SelectedAddress.Id);
        });

        ClearPredefinedPeriodCommand = new RelayCommand(_ => clearPredefinedPeriodSelection());
        SelectCommand = new RelayCommand(_ => OnSelect(), _ => IsValid);
        CancelCommand = new RelayCommand(_ => OnCancel());
    }

    public async Task InitializeAsync(Address? currentAddress, EnergyUse.Common.Enums.ReportType defaultReport)
    {
        AddressList = (await _controller.UnitOfWork.AddressRepo.GetAll()).ToList();
        OnPropertyChanged(nameof(AddressList));

        // Eerst predefined periods laden
        PredefinedPeriods = await _controller.GetPredefinedPeriodsAsync();
        OnPropertyChanged(nameof(PredefinedPeriods));

        // Dan report types
        ReportTypes = EnergyUse.Core.Manager.LibSelectionItemList.GetReportTypeList();
        OnPropertyChanged(nameof(ReportTypes));

        // Laatst geselecteerde adres ophalen
        var saved = _settings.Get("LastSelectedAddress");
        Address? last = null;

        if (saved != null && long.TryParse(saved, out long id))
            last = AddressList.FirstOrDefault(a => a.Id == id);

        // Setting the address restores its last report selection.
        SelectedAddress = last
                        ?? currentAddress
                        ?? AddressList.FirstOrDefault(a => a.DefaultAddress == true)
                        ?? AddressList.FirstOrDefault();

        SelectedReportType = ReportTypes.FirstOrDefault(r => r.Description == defaultReport.ToString());

        OnPropertyChanged(nameof(IsValid));
    }

    private sealed record ManualPeriod(long EnergyTypeId, DateTime StartDate, DateTime EndDate, long TariffGroupId);

    private static string manualPeriodsKey(long addressId) => $"SettlementManualPeriods_A{addressId}";

    private void restoreLastSelection(long addressId)
    {
        DateSelections.Clear();
        SelectedPredefinedPeriod = null;

        var saved = _settings.Get($"{addressId}_LastPreSelectedPeriod");
        if (long.TryParse(saved, out long periodId))
            SelectedPredefinedPeriod = PredefinedPeriods.FirstOrDefault(p => p.Id == periodId);

        if (SelectedPredefinedPeriod != null)
            return;

        restoreManualPeriods(addressId);
        if (DateSelections.Count == 0)
            setDateSelectionsForAddress(addressId);
    }

    private void restoreManualPeriods(long addressId)
    {
        var saved = _settings.Get(manualPeriodsKey(addressId));
        if (string.IsNullOrWhiteSpace(saved))
            return;

        ManualPeriod[]? periods;
        try
        {
            periods = JsonSerializer.Deserialize<ManualPeriod[]>(saved);
        }
        catch (JsonException)
        {
            return;
        }

        if (periods is not { Length: > 0 })
            return;

        var energyTypes = _controller.UnitOfWork.EnergyTypeRepo.SelectByAddressId(addressId).GetAwaiter().GetResult();
        var energyTypeIds = energyTypes.Select(type => type.Id).ToHashSet();
        foreach (var period in periods)
        {
            if (period == null || !energyTypeIds.Contains(period.EnergyTypeId) || period.EndDate < period.StartDate)
                continue;

            var vm = addDateSelectionForAddress(addressId);
            vm.SetEnergyType(period.EnergyTypeId);
            vm.DateFrom = period.StartDate;
            vm.DateTill = period.EndDate;
            vm.SetTarifGroup(period.TariffGroupId);
        }
    }

    private void setDateSelectionsForAddress(long addressId)
    {
        DateSelections.Clear();

        if (addressId == 0)
        {
            OnPropertyChanged(nameof(IsValid));
            return;
        }

        int count = getDateSelectionCount(addressId);

        for (int i = 0; i < count; i++)
            addDateSelectionForAddress(addressId);

        OnPropertyChanged(nameof(IsValid));
    }

    private int getDateSelectionCount(long addressId)
    {
        var key = $"NumberOfEnergyTypesOnReport_A{addressId}";
        var saved = _settings.Get(key);

        if (saved != null && int.TryParse(saved, out int count) && count > 0)
            return count;

        var energyTypes = _controller.UnitOfWork.EnergyTypeRepo.SelectByAddressId(addressId).GetAwaiter().GetResult().ToList();
        int newCount = energyTypes.Count;

        _settings.Save(key, newCount.ToString());
        return newCount;
    }

    private DateSelectionViewModel addDateSelectionForAddress(long addressId)
    {
        var vm = new DateSelectionViewModel(onDateSelectionChanged)
        {
            EnergyTypeList = _controller.UnitOfWork.EnergyTypeRepo.SelectByAddressId(addressId).GetAwaiter().GetResult().ToList(),
            TarifGroupsList = _controller.UnitOfWork.TariffGroupRepo.GetAll().GetAwaiter().GetResult().ToList()
        };

        vm.SetTarifGroups();
        vm.SetDefaultEnergyType();

        if (SelectedAddress?.DefaultTariffGroupId is long defaultTariffGroupId)
            vm.SetTarifGroup(defaultTariffGroupId);

        vm.RemoveButtonVisible = DateSelections.Count > 0;
        vm.RemoveCommand = new RelayCommand(_ => removeDateSelection(vm));

        DateSelections.Add(vm);

        if (DateSelections.Count == 1)
            vm.RemoveButtonVisible = false;

        OnPropertyChanged(nameof(IsValid));
        return vm;
    }

    private void removeDateSelection(DateSelectionViewModel vm)
    {
        clearPredefinedPeriodAfterManualChange();
        DateSelections.Remove(vm);

        if (DateSelections.Count == 1)
            DateSelections[0].RemoveButtonVisible = false;

        OnPropertyChanged(nameof(IsValid));
    }

    private void onDateSelectionChanged()
    {
        clearPredefinedPeriodAfterManualChange();
        OnPropertyChanged(nameof(IsValid));
    }

    private void clearPredefinedPeriodAfterManualChange()
    {
        if (!_isApplyingPredefinedPeriod && !_isChangingAddress && SelectedPredefinedPeriod != null)
            clearPredefinedPeriodSelection();
    }

    private void clearPredefinedPeriodSelection() => SelectedPredefinedPeriod = null;

    private void applyPredefinedPeriod(PreDefinedPeriod period)
    {
        if (SelectedAddress == null)
            return;

        var list = _controller.UnitOfWork.PreDefinedPeriodDateRepo.GetByPeriodId(period.Id).GetAwaiter().GetResult().ToList();

        while (DateSelections.Count < list.Count)
            addDateSelectionForAddress(SelectedAddress.Id);

        while (DateSelections.Count > list.Count)
            DateSelections.RemoveAt(DateSelections.Count - 1);

        for (int i = 0; i < list.Count; i++)
        {
            var d = list[i];
            var vm = DateSelections[i];

            vm.DateFrom = d.StartDate;
            vm.DateTill = d.EndDate;

            vm.SetEnergyType(d.EnergyTypeId ?? 0);
            vm.SetTarifGroup(d.TariffGroupId ?? 0);
        }

        if (DateSelections.Count == 1)
            DateSelections[0].RemoveButtonVisible = false;

        OnPropertyChanged(nameof(IsValid));
    }

    public ParameterSelection GetSelectedParameters()
    {
        var result = new ParameterSelection
        {
            AddressId = SelectedAddress?.Id ?? 0,
            PredictMissingData = PredictMissingData,
            ShowRates = ShowRates,
            ReportType = Enum.Parse<EnergyUse.Common.Enums.ReportType>(SelectedReportType?.Description ?? "None")
        };

        result.PreSelectedPeriodId = SelectedPredefinedPeriod?.Id ?? 0;

        foreach (var vm in DateSelections)
        {
            if (!vm.IsValid())
                continue;

            result.SelectedEnergyTypeList.Add(new SelectedEnergyType
            {
                EnergyType = vm.SelectedEnergyType!,
                StartRange = vm.DateFrom ?? DateTime.Now,
                EndRange = vm.DateTill ?? DateTime.Now,
                TarifGroup = vm.SelectedTariffGroup?.Id ?? 0
            });
        }

        if (result.SelectedEnergyTypeList.Count > 0)
        {
            result.StartRange = result.SelectedEnergyTypeList.Min(x => x.StartRange);
            result.EndRange = result.SelectedEnergyTypeList.Max(x => x.EndRange);
            saveLastSelection(result);
        }

        return result;
    }

    private void saveLastSelection(ParameterSelection result)
    {
        if (result.PreSelectedPeriodId == 0)
        {
            var periods = result.SelectedEnergyTypeList.Select(selection => new ManualPeriod(
                selection.EnergyType.Id, selection.StartRange, selection.EndRange, selection.TarifGroup));
            _settings.Save(manualPeriodsKey(result.AddressId), JsonSerializer.Serialize(periods));
        }

        _settings.Save($"{result.AddressId}_LastPreSelectedPeriod", result.PreSelectedPeriodId.ToString());
    }

    private async void OnSelect()
    {
        var meterPeriodError = await getMeterPeriodError();
        if (meterPeriodError != null)
        {
            MessageBox.Show(
                meterPeriodError,
                "Settlement report",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        closeRequested?.Invoke(true);
    }

    private async Task<string?> getMeterPeriodError()
    {
        if (SelectedAddress == null)
            return "Please select an address.";

        foreach (var selection in DateSelections.Where(selection => selection.IsValid()))
        {
            var start = selection.DateFrom!.Value.Date;
            var end = selection.DateTill!.Value.Date;
            var energyType = selection.SelectedEnergyType!;
            var meters = (await _controller.UnitOfWork.MeterRepo.SelectOverlappingPeriod(
                    SelectedAddress.Id,
                    energyType.Id,
                    start,
                    end))
                .ToList();

            if (meters.Count == 0)
            {
                return $"No meter is available for {energyType.Name} in the selected period " +
                       $"{start:dd-MM-yyyy} - {end:dd-MM-yyyy}.";
            }

            if (meters.Count > 1)
            {
                return $"The selected period {start:dd-MM-yyyy} - {end:dd-MM-yyyy} for " +
                       $"{energyType.Name} overlaps multiple meters. Select a period within one meter.";
            }

            var meter = meters[0];
            if (start < meter.ActiveFrom.Date ||
                (meter.ActiveTill.HasValue && end > meter.ActiveTill.Value.Date))
            {
                var activeTill = meter.ActiveTill.HasValue
                    ? meter.ActiveTill.Value.ToString("dd-MM-yyyy")
                    : "no end date";
                return $"The selected period for {energyType.Name} must be within meter " +
                       $"'{meter.Description}' ({meter.ActiveFrom:dd-MM-yyyy} - {activeTill}).";
            }
        }

        return null;
    }

    private void OnCancel() => closeRequested?.Invoke(false);
}
