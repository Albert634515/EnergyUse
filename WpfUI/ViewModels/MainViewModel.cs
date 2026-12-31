using EnergyUse.Core.Controllers;
using EnergyUse.Core.Interfaces;
using EnergyUse.Models;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using WpfUI.Interfaces;
using WpfUI.Managers;
using WpfUI.Services;
using WpfUI.Views.Controls;
using WpfUI.Views.Windows;

namespace WpfUI.ViewModels;

public class MainViewModel : ViewModelBase
{
    private readonly MainController _controller;
    private BatteryAdviceWindow? _batteryAdvice;
    private readonly ISettingsService _settings;
    private ILanguageService _LanguageService { get; set; }

    public MainViewModel()
    {
        _settings = new SettingsService();
        _LanguageService = new LanguageService();
        _controller = new MainController(Config.GetDbFileName());
        _controller.Initialize();

        setInitialSettings();
        setAddresses();
        setLastViews();

        // Toolbar + Menu commands
        ShowLeftDataCommand = new RelayCommand(_ => setDataControl());
        ShowLeftImportCommand = new RelayCommand(_ => setDataImport());
        ShowLeftUsageGraphCommand = new RelayCommand(_ => setChartUsageControl());
        ShowLeftCompareGraphCommand = new RelayCommand(_ => setChartCompare());
        ShowLeftRatesGraphCommand = new RelayCommand(_ => setRatesControl());

        PdfReportCommand = new RelayCommand(async _ => await getSettlementReport());
        RateReportCommand = new RelayCommand(async _ => await getRateReport());
        PaybackCommand = new RelayCommand(_ => new PayBackTimeWindow(Application.Current.MainWindow).ShowDialog());
        BatteryAdviceCommand = new RelayCommand(_ => ShowBatteryAdvice());
        RecalculateCommand = new RelayCommand(_ => recalculateCurrentSelection());
        RecalculateAllCommand = new RelayCommand(_ => recalculateAll());

        RefreshCommand = new RelayCommand(_ => refreshViews(false));
        CloseCommand = new RelayCommand(_ => Application.Current.Shutdown());

        // Settings menu
        SettingsGeneralCommand = new RelayCommand(_ => new SettingsWindow(Application.Current.MainWindow).ShowDialog());
        SettingsEnergyTypesCommand = new RelayCommand(_ => new EnergyTypesWindow(Application.Current.MainWindow).ShowDialog());
        SettingsAddressesCommand = new RelayCommand(_ => new AddressesWindow(Application.Current.MainWindow).ShowDialog());
        SettingsMetersCommand = new RelayCommand(_ => new MetersWindow(Application.Current.MainWindow).ShowDialog());
        SettingsCostCategoriesCommand = new RelayCommand(_ => new CostCategoriesWindow(Application.Current.MainWindow).ShowDialog());
        SettingsTariffGroupsCommand = new RelayCommand(_ => new TarifGroupsWindow(Application.Current.MainWindow).ShowDialog());
        SettingsRatesCommand = new RelayCommand(_ => new RatesWindow(Application.Current.MainWindow).ShowDialog());
        SettingsPredefinedPeriodsCommand = new RelayCommand(_ => new PredefinedPeriodsWindow(Application.Current.MainWindow).ShowDialog());
        SettingsCorrectionFactorsCommand = new RelayCommand(_ => new CorrectionFactorsWindow(Application.Current.MainWindow).ShowDialog());
        SettingsNettingCommand = new RelayCommand(_ => new NettingWindow(Application.Current.MainWindow).ShowDialog());
        SettingsVatTariffsCommand = new RelayCommand(_ => new VatTariffsWindow(Application.Current.MainWindow).ShowDialog());
        SettingsCalculatedUnitPriceCommand = new RelayCommand(_ => new CalculatedUnitPriceWindow(Application.Current.MainWindow).ShowDialog());
        SettingsPaymentsCommand = new RelayCommand(_ => new PaymentsWindow(Application.Current.MainWindow).ShowDialog());

        // Import / Export
        BackupRestoreCommand = new RelayCommand(_ => new BackUpAndRestoreWindow(Application.Current.MainWindow).ShowDialog());
        ExportRatesCommand = new RelayCommand(_ => new ExportWindow(Application.Current.MainWindow).ShowDialog());

        // Misc
        SetupNewFileCommand = new RelayCommand(_ => new SetupNewFileWindow(Application.Current.MainWindow).ShowDialog());
        //CreateDemoDataCommand = new RelayCommand(_ => new CreateDemoDataWindow().ShowDialog());
        InfoCommand = new RelayCommand(_ => new InfoWindow(Application.Current.MainWindow).ShowDialog());
    }

    #region Address + EnergyType

    public ObservableCollection<Address> Addresses { get; } = new();
    public ObservableCollection<EnergyType> EnergyTypes { get; } = new();

    private Address? _selectedAddress;
    public Address? SelectedAddress
    {
        get => _selectedAddress;
        set
        {
            if (SetProperty(ref _selectedAddress, value))
            {
                _settings.Save("SelectedAddress", value?.Id.ToString() ?? "");
                setEnergyTypes();
                refreshViews(true);
            }
        }
    }

    private EnergyType? _selectedEnergyType;
    public EnergyType? SelectedEnergyType
    {
        get => _selectedEnergyType;
        set
        {
            if (SetProperty(ref _selectedEnergyType, value))
            {
                _settings.Save("SelectedEnergyType", value?.Id.ToString() ?? "");
                refreshViews(false);
            }
        }
    }

    private async void setAddresses()
    {
        var list = await _controller.GetAllAddresses();
        Addresses.Clear();

        foreach (var a in list)
            Addresses.Add(a);

        var saved = _settings.Get("SelectedAddress");

        if (Addresses.Any())
            SelectedAddress =
                Addresses.FirstOrDefault(x => x.Id.ToString() == saved)
                ?? Addresses.FirstOrDefault(x => x.DefaultAddress == true)
                ?? Addresses.FirstOrDefault();
    }

    private async void setEnergyTypes()
    {
        EnergyTypes.Clear();

        if (SelectedAddress == null)
            return;

        var list = await _controller.GetEnergyTypesByAddressId(SelectedAddress.Id);
        foreach (var e in list)
            EnergyTypes.Add(e);

        var saved = _settings.Get("SelectedEnergyType");

        if (EnergyTypes.Any())
            SelectedEnergyType = EnergyTypes.FirstOrDefault(x => x.Id.ToString() == saved)
                              ?? EnergyTypes.FirstOrDefault(x => x.DefaultType)
                              ?? EnergyTypes.FirstOrDefault();
    }

    #endregion

    #region Views

    private object? _leftView;
    private string _leftViewKey = "ucData";
    public object? LeftView
    {
        get => _leftView;
        set => SetProperty(ref _leftView, value);
    }

    private object? _rightView;
    public object? RightView
    {
        get => _rightView;
        set => SetProperty(ref _rightView, value);
    }

    private void saveLeftView(string key) => _settings.Save("LastLeftView", key);
    private void saveRightView(string key) => _settings.Save("LastRightView", key);

    private void setLastViews()
    {
        var left = _settings.Get("LastLeftView") ?? "ucData";
        var right = _settings.Get("LastRightView") ?? "ucChartDefaultLiveCharts";

        setLeftView(left);
        setRightView(right);
    }

    private void setLeftView(string key)
    {
        switch (key)
        {
            case "ucData":
                setDataControl();
                break;
            case "ucImport":
                setDataImport();
                break;
        }
    }

    private void setRightView(string key)
    {
        switch (key)
        {
            case "ucChartDefaultLiveCharts":
                setChartUsageControl();
                break;
            case "ucChartCompareLiveCharts":
                setChartCompare();
                break;
            case "ucChartRatesLiveCharts":
                setRatesControl();
                break;
        }
    }

    private void setDataControl()
    {
        if (SelectedAddress == null || SelectedEnergyType == null)
            return;

        restoreLeftWidth("ucData");
        LeftView = new DataControl(SelectedAddress, SelectedEnergyType);
        saveLeftView("ucData");
    }

    private void setDataImport()
    {
        if (SelectedAddress == null || SelectedEnergyType == null)
            return;

        restoreLeftWidth("ucImport");
        LeftView = new ImportControl(SelectedAddress, SelectedEnergyType);
        saveLeftView("ucImport");
    }

    private void setChartUsageControl()
    {
        if (SelectedAddress == null || SelectedEnergyType == null)
            return;

        RightView = new ChartDefaultLiveChartsControl(
            SelectedAddress,
            SelectedEnergyType,
            EnergyTypes.ToList()
        );
        saveRightView("ucChartDefaultLiveCharts");
    }

    private void setChartCompare()
    {
        if (SelectedAddress == null || SelectedEnergyType == null)
            return;

        RightView = new ChartCompareLiveChartsControl(
            SelectedAddress,
            SelectedEnergyType,
            _LanguageService
        );
        saveRightView("ucChartCompareLiveCharts");
    }

    private void setRatesControl()
    {
        if (SelectedAddress == null || SelectedEnergyType == null)
            return;

        RightView = new ChartRatesLiveChartsControl(
            SelectedAddress,
            SelectedEnergyType
        );
        saveRightView("ucChartRatesLiveCharts");
    }

    private void refreshViews(bool addressChanged)
    {
        if (SelectedAddress == null || SelectedEnergyType == null)
            return;

        if (LeftView is IRefreshable left)
            left.Refresh(SelectedAddress, SelectedEnergyType, addressChanged);

        if (RightView is IRefreshable right)
            right.Refresh(SelectedAddress, SelectedEnergyType, addressChanged);
    }

    #endregion

    #region Splitter

    private GridLength _leftWidth;
    public GridLength LeftWidth
    {
        get => _leftWidth;
        set
        {
            if (SetProperty(ref _leftWidth, value))
                _settings.Save($"{_leftViewKey}MainSplitter", value.Value.ToString(CultureInfo.InvariantCulture));
        }
    }

    private void setInitialSettings()
    {
        var leftViewKey = _settings.Get("LastLeftView") ?? "ucData";
        restoreLeftWidth(leftViewKey);
    }

    private void restoreLeftWidth(string leftViewKey)
    {
        _leftViewKey = leftViewKey;

        var saved = _settings.Get($"{leftViewKey}MainSplitter");
        if (!double.TryParse(saved, NumberStyles.Float, CultureInfo.InvariantCulture, out var width))
            width = 360;

        SetProperty(ref _leftWidth, new GridLength(width, GridUnitType.Pixel), nameof(LeftWidth));
    }

    #endregion

    #region Commands

    public ICommand ShowLeftDataCommand { get; }
    public ICommand ShowLeftImportCommand { get; }
    public ICommand ShowLeftUsageGraphCommand { get; }
    public ICommand ShowLeftCompareGraphCommand { get; }
    public ICommand ShowLeftRatesGraphCommand { get; }

    public ICommand PdfReportCommand { get; }
    public ICommand RateReportCommand { get; }
    public ICommand PaybackCommand { get; }
    public ICommand BatteryAdviceCommand { get; }

    private void ShowBatteryAdvice()
    {
        if (_batteryAdvice is { } existing)
        {
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        var main = Application.Current.MainWindow;
        var advice = new BatteryAdviceWindow(SelectedAddress?.Id) { Owner = main };
        _batteryAdvice = advice;
        void CloseAdvice(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            if (e.Cancel)
                return;
            advice.Close();
            e.Cancel = _batteryAdvice != null;
        }

        main.Closing += CloseAdvice;
        advice.Closed += (_, _) =>
        {
            main.Closing -= CloseAdvice;
            _batteryAdvice = null;
        };
        advice.Show();
    }
    public ICommand RecalculateCommand { get; }
    public ICommand RecalculateAllCommand { get; }

    public ICommand RefreshCommand { get; }
    public ICommand CloseCommand { get; }

    public ICommand SettingsGeneralCommand { get; }
    public ICommand SettingsEnergyTypesCommand { get; }
    public ICommand SettingsAddressesCommand { get; }
    public ICommand SettingsMetersCommand { get; }
    public ICommand SettingsCostCategoriesCommand { get; }
    public ICommand SettingsTariffGroupsCommand { get; }
    public ICommand SettingsRatesCommand { get; }
    public ICommand SettingsPredefinedPeriodsCommand { get; }
    public ICommand SettingsCorrectionFactorsCommand { get; }
    public ICommand SettingsNettingCommand { get; }
    public ICommand SettingsVatTariffsCommand { get; }
    public ICommand SettingsCalculatedUnitPriceCommand { get; }
    public ICommand SettingsPaymentsCommand { get; }

    public ICommand BackupRestoreCommand { get; }
    public ICommand ExportRatesCommand { get; }

    public ICommand SetupNewFileCommand { get; }
    //public ICommand CreateDemoDataCommand { get; }
    public ICommand InfoCommand { get; }

    #endregion

    #region Methods

    private async Task getSettlementReport()
    {
        if (_selectedAddress == null)
            return;

        var parameters = await SettlementReportWindow.ShowDialogAsync(Application.Current.MainWindow,
                                                                      _selectedAddress,
                                                                      EnergyUse.Common.Enums.ReportType.SettlementSplitByType
                                                                     );

        if (parameters == null)
            return;

        try
        {
            Mouse.OverrideCursor = Cursors.Wait;

            var fileName = await _controller.GetReportPdfAsync(parameters);

            if (!string.IsNullOrWhiteSpace(fileName))
            {
                Process.Start(new ProcessStartInfo(fileName)
                {
                    UseShellExecute = true
                });
            }
        }
        catch (EnergyUse.Core.Manager.RateValidationException ex)
        {
            MessageBox.Show(ex.Message, "Tariefcontrole", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    private async Task getRateReport()
    {
        if (SelectedAddress == null)
            return;

        var parameters = await SettlementReportWindow.ShowDialogAsync(
            Application.Current.MainWindow,
            SelectedAddress,
            EnergyUse.Common.Enums.ReportType.Rates
        );

        if (parameters == null)
            return;

        try
        {
            Mouse.OverrideCursor = Cursors.Wait;

            var fileName = await _controller.GetReportPdfAsync(parameters);

            if (!string.IsNullOrWhiteSpace(fileName))
            {
                Process.Start(new ProcessStartInfo(fileName)
                {
                    UseShellExecute = true
                });
            }
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    private void recalculateCurrentSelection()
    {
        MessageBox.Show("Recalculate nog te implementeren in WPF");
    }

    private async void recalculateAll()
    {
        if (SelectedAddress == null || SelectedEnergyType == null)
            return;

        var msg = $"Wil je alle data opnieuw berekenen voor energietype '{SelectedEnergyType.Name}'?";
        if (MessageBox.Show(msg, "Alles herberekenen", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
        {
            try
            {
                await _controller.RecalculateReadingsDiffPreviousDay(
                    DateTime.MinValue,
                    DateTime.MinValue,
                    SelectedEnergyType.Id,
                    SelectedAddress.Id);

                refreshViews(false);
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Alles herberekenen", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    #endregion
}
