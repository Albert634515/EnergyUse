using EnergyUse.Core.Controllers;
using EnergyUse.Core.Interfaces;
using EnergyUse.Models;
using System.Collections.ObjectModel;
using System.Windows.Input;

namespace WpfUI.ViewModels;

public class PaymentsViewModel : ViewModelBase
{
    private readonly PaymentsController _controller;
    private readonly ISettingsService _settings;
    private readonly IDialogService _dialogService;

    public PaymentsViewModel(ISettingsService settings, IDialogService dialogService)
    {
        _settings = settings;
        _dialogService = dialogService;

        _controller = new PaymentsController(Managers.Config.GetDbFileName());
        _controller.Initialize();

        setAddresses();
        setPeriods();

        AddCommand = new RelayCommand(_ => addPayment());
        SaveCommand = new RelayCommand(_ => savePayment());
        CancelCommand = new RelayCommand(_ => cancelPayment());
        DeleteCommand = new RelayCommand(_ => deletePayment());
        RefreshCommand = new RelayCommand(_ => refreshPayments());
        CloseCommand = new RelayCommand(_ => CloseRequested?.Invoke());
    }

    #region Collections

    public ObservableCollection<Address> Addresses { get; set; } = new();
    public ObservableCollection<PreDefinedPeriod> PreDefinedPeriods { get; set; } = new();
    public ObservableCollection<Payment> Payments { get; set; } = new();

    #endregion

    #region Selected Items

    private Address? _selectedAddress;
    public Address? SelectedAddress
    {
        get => _selectedAddress;
        set
        {
            _selectedAddress = value;
            OnPropertyChanged();
            setPayments();
        }
    }

    private PreDefinedPeriod? _selectedPeriod;
    public PreDefinedPeriod? SelectedPeriod
    {
        get => _selectedPeriod;
        set
        {
            _selectedPeriod = value;
            OnPropertyChanged();

            if (value != null)
                _settings.Save("LastPaymentPeriodId", value.Id.ToString());

            setPayments();
        }
    }

    private Payment? _selectedPayment;
    public Payment? SelectedPayment
    {
        get => _selectedPayment;
        set { _selectedPayment = value; OnPropertyChanged(); }
    }

    #endregion

    #region Loaders

    private async void setAddresses()
    {
        var list = await _controller.UnitOfWork.AddressRepo.GetAll();
        Addresses.Clear();
        foreach (var a in list)
            Addresses.Add(a);

        if (Addresses.Any())
            SelectedAddress = Addresses.FirstOrDefault(x => x.DefaultAddress == true);
    }

    private async void setPeriods()
    {
        var list = await _controller.UnitOfWork.PreDefinedPeriodRepo.GetAllWithDatesNewestFirst();
        PreDefinedPeriods.Clear();
        foreach (var p in list)
            PreDefinedPeriods.Add(p);

        var last = _settings.Get("LastPaymentPeriodId");

        if (int.TryParse(last, out int lastId))
        {
            SelectedPeriod = PreDefinedPeriods.FirstOrDefault(p => p.Id == lastId)
                             ?? PreDefinedPeriods.FirstOrDefault();
        }
        else
        {
            SelectedPeriod = PreDefinedPeriods.FirstOrDefault();
        }
    }

    private async void setPayments()
    {
        if (SelectedAddress == null || SelectedPeriod == null)
            return;

        Payments.Clear();

        var list = await _controller.UnitOfWork.PaymentRepo.SelectByAddressAndPeriod(SelectedAddress.Id, SelectedPeriod.Id);

        foreach (var p in list)
            Payments.Add(p);

        SelectedPayment = Payments.FirstOrDefault();
    }

    private bool validateInput()
    {
        if (SelectedPayment == null)
            return false;

        if (SelectedPayment.Amount <= 0)
        {
            _dialogService.Show("Enter a valid amount", "Invalid Input");
            return false;
        }

        // Check if payment already exists for current month and year
        if (isDuplicatePayment())
        {
            var result = _dialogService.ShowYesNo("A payment already exists for this month and year, do you want to continue?", "Duplicate Payment");
            if (!result)
                return false;
        }

        return true;
    }

    private bool isDuplicatePayment()
    {
        if (SelectedPayment == null || SelectedAddress == null || SelectedPeriod == null)
            return false;

        var currentMonth = SelectedPayment.PayDate.Month;
        var currentYear = SelectedPayment.PayDate.Year;

        return Payments.Any(p => p.Id != SelectedPayment.Id &&
                                 p.PayDate.Month == currentMonth &&
                                 p.PayDate.Year == currentYear);
    }

    #endregion

    #region Commands

    public ICommand AddCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand CloseCommand { get; }

    public event Action? CloseRequested;

    private void addPayment()
    {
        if (SelectedAddress == null || SelectedPeriod == null)
            return;

        var entity = _controller.UnitOfWork.AddDefaultEntity(
            "",
            SelectedAddress.Id,
            SelectedPeriod.Id);

        Payments.Add(entity);
        SelectedPayment = entity;
    }

    private void savePayment()
    {
        if (!validateInput())
            return;

        _controller.UnitOfWork.Complete();
    }

    private void cancelPayment()
    {
        _controller.UnitOfWork.CancelChanges();
        setPayments();
    }

    private void deletePayment()
    {
        if (SelectedPayment == null)
            return;

        _controller.UnitOfWork.Delete(SelectedPayment);
        Payments.Remove(SelectedPayment);
    }

    private void refreshPayments()
    {
        setPayments();
    }

    #endregion
}
