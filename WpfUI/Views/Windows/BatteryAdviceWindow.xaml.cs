using EnergyUse.Core.BatteryAdvice;
using System.Data;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace WpfUI.Views.Windows;

public partial class BatteryAdviceWindow : Window
{
    private readonly BatteryAdviceFormModel _model;
    private readonly long? _initialAddress;
    private readonly Dictionary<AdviceField, Control> _fields = new();
    private BatteryAddress? _activeAddress;
    private DateTime? _activeDate;
    private bool _loading;
    private bool _draftChanged;
    private bool _closed;

    public BatteryAdviceWindow(long? addressId)
    {
        InitializeComponent();
        _initialAddress = addressId;
        ThroughDate.DisplayDateStart = new DateTime(1900, 1, 1);
        ThroughDate.DisplayDateEnd = DateTime.Today.AddDays(-1);
        _model = new BatteryAdviceFormModel(Managers.Config.GetDbFileName());
        ChargingHelp.Text = BatteryAdviceFormModel.ChargingHelp;
        BatteryPowerHelp.Text = BatteryAdviceFormModel.BatteryPowerHelp;
        EstimatedFieldsHelp.Text = BatteryAdviceFormModel.EstimatedFieldsHelp;
        CostHelp.Text = BatteryAdviceFormModel.CostHelp;
        EstimateHelp.Text = BatteryAdviceFormModel.EstimateHelp;

        foreach (var field in BatteryAdviceFormModel.GeneralFields)
        {
            var editor = CreateFieldEditor(field);
            var pair = new Grid { Margin = new Thickness(0, 0, 0, 4) };
            pair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
            pair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            pair.Children.Add(new Label
            {
                Content = new TextBlock { Text = field.Label, TextWrapping = TextWrapping.Wrap },
                Target = editor, VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(0, 0, 6, 0)
            });
            Grid.SetColumn(editor, 1);
            pair.Children.Add(editor);
            FieldsPanel.Children.Add(pair);
        }
        PopulateVehicleGrid();

        Closing += (_, e) => e.Cancel = !SaveCurrentDraft(_activeDate);
        Closed += (_, _) => _closed = true;
        Offers.ItemsSource = _model.Offers.DefaultView;
        Results.ItemsSource = _model.Results.DefaultView;
        foreach (var editor in _fields.Values)
        {
            if (editor is TextBox text)
                text.TextChanged += (_, _) => InvalidateAdvice();
            else if (editor is ComboBox choice)
                choice.SelectionChanged += (_, _) => InvalidateAdvice();
        }
        _model.Offers.ColumnChanged += (_, e) =>
        {
            if (e.Column?.ColumnName is "Capacity (kWh)" or "Phases")
                Dispatcher.BeginInvoke(() => RefreshOfferEstimates(e.Row));
        };
        _model.Offers.RowChanged += (_, _) => InvalidateAdvice();
        _model.Offers.RowDeleted += (_, _) => InvalidateAdvice();
    }

    private Control CreateFieldEditor(AdviceFieldDefinition field)
    {
        Control editor = field.Choices == null
            ? new TextBox { Padding = new Thickness(6, 2, 6, 2) }
            : new ComboBox { ItemsSource = field.Choices, SelectedIndex = 0 };
        if (field.Key is AdviceField.ImportPrice or AdviceField.ExportPrice && editor is TextBox rate)
            rate.LostFocus += (_, _) => rate.Text = BatteryAdviceFormModel.FormatRateInput(rate.Text);
        editor.MinHeight = 30;
        editor.VerticalContentAlignment = VerticalAlignment.Center;
        System.Windows.Automation.AutomationProperties.SetName(editor, field.Label);
        _fields.Add(field.Key, editor);
        return editor;
    }

    private void PopulateVehicleGrid()
    {
        void AddCell(FrameworkElement element, int row, int column)
        {
            element.Margin = new Thickness(0, 0, 6, 3);
            Grid.SetRow(element, row);
            Grid.SetColumn(element, column);
            VehicleGrid.Children.Add(element);
        }

        VehicleGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var headers = BatteryAdviceFormModel.VehicleHeaders;
        for (var column = 0; column < headers.Count; column++)
            AddCell(new TextBlock { Text = headers[column], TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold }, 0, column);

        var cars = BatteryAdviceFormModel.VehicleRows;
        for (var index = 0; index < cars.Count; index++)
        {
            var row = index + 1;
            var fields = cars[index].Editors;
            VehicleGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            AddCell(new TextBlock { Text = row.ToString(CultureInfo.CurrentCulture), VerticalAlignment = VerticalAlignment.Center }, row, 0);
            for (var column = 0; column < fields.Count; column++)
                AddCell(CreateFieldEditor(fields[column]), row, column + 1);
        }
    }

    private async void WindowLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= WindowLoaded;
        try
        {
            var addresses = await _model.GetAddressesAsync();
            if (_closed)
                return;
            _loading = true;
            Addresses.ItemsSource = addresses;
            Addresses.SelectedItem = addresses.FirstOrDefault(address => address.Id == _initialAddress)
                ?? addresses.FirstOrDefault(address => address.DefaultAddress) ?? addresses.FirstOrDefault();
            _loading = false;
            if (addresses.Count == 0)
                HistoryText.Text = "Add an address and an electricity meter first.";
            else
                await LoadSelectionAsync();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Could not load addresses. {ex.Message}";
        }
    }

    private async void SelectionChanged(object sender, SelectionChangedEventArgs e) => await LoadSelectionAsync();

    private async Task LoadSelectionAsync()
    {
        if (_loading || Addresses.SelectedItem is not BatteryAddress address)
            return;

        var changingAddress = _activeAddress?.Id != address.Id;
        var date = ThroughDate.SelectedDate;
        if (!SaveCurrentDraft(changingAddress ? _activeDate : date))
        {
            RestoreSelection();
            return;
        }

        _loading = true;
        InputPanel.IsEnabled = false;
        Addresses.IsEnabled = false;
        ThroughDate.IsEnabled = false;
        InvalidateAdvice();
        try
        {
            var draft = _model.GetDraft(address.Id);
            if (changingAddress)
            {
                date = draft?.ThroughDate;
                if (date < ThroughDate.DisplayDateStart || date > ThroughDate.DisplayDateEnd)
                    date = null;
                ThroughDate.SelectedDate = date;
            }

            _activeAddress = address;
            _activeDate = date;
            HistoryText.Text = "Loading meter readings and rates…";
            try
            {
                var history = await _model.LoadAsync(address.Id, date);
                if (!_closed)
                    HistoryText.Text = BatteryAdviceFormModel.DescribeHistory(address, history);
            }
            catch (Exception ex)
            {
                if (!_closed)
                    HistoryText.Text = $"Could not load meter readings. {ex.Message}";
            }

            if (!_closed)
            {
                _model.RestoreOffers(draft);
                foreach (var (field, control) in _fields)
                {
                    if (control is TextBox text)
                        text.Text = _model.DraftText(draft, field);
                    else if (control is ComboBox choice)
                        choice.SelectedIndex = draft?.Choices.GetValueOrDefault(field) ?? 0;
                }
            }
        }
        catch (Exception ex)
        {
            RestoreSelection();
            ShowValidationMessage($"Could not load saved inputs. {ex.Message}");
        }
        finally
        {
            _loading = false;
            if (!_closed)
            {
                InputPanel.IsEnabled = _activeAddress != null;
                CalculateButton.IsEnabled = _model.History?.CanAnnualize == true;
                SuggestButton.IsEnabled = CalculateButton.IsEnabled;
                Addresses.IsEnabled = true;
                ThroughDate.IsEnabled = true;
            }
        }
    }

    private void RestoreSelection()
    {
        var loading = _loading;
        _loading = true;
        Addresses.SelectedItem = _activeAddress;
        ThroughDate.SelectedDate = _activeDate;
        _loading = loading;
    }

    private bool SaveCurrentDraft(DateTime? date)
    {
        if (_loading || _activeAddress == null)
            return true;

        if (!Offers.CommitEdit(DataGridEditingUnit.Cell, true) || !Offers.CommitEdit(DataGridEditingUnit.Row, true))
        {
            ShowValidationMessage("Check the value in the quote you are editing.");
            return false;
        }

        if (!_draftChanged && date == _activeDate)
            return true;

        try
        {
            _model.SaveDraft(_activeAddress.Id, date, field => ((TextBox)_fields[field]).Text,
                field => ((ComboBox)_fields[field]).SelectedIndex);
            _draftChanged = false;
            return true;
        }
        catch (Exception ex)
        {
            ShowValidationMessage($"Could not save your inputs. {ex.Message}");
            return false;
        }
    }

    private void AddOffer(object sender, RoutedEventArgs e) => _model.AddOffer();

    private void RemoveOffer(object sender, RoutedEventArgs e)
    {
        if (Offers.SelectedItem is DataRowView selected)
            selected.Delete();
    }

    private void ConfigureColumn(object sender, DataGridAutoGeneratingColumnEventArgs e)
    {
        if (e.Column is DataGridTextColumn column)
        {
            column.Binding = new Binding($"[{e.PropertyName}]");
            column.SortMemberPath = e.PropertyName;
            if (sender == Results)
            {
                column.MinWidth = 34;
                column.Width = new DataGridLength(BatteryAdviceFormModel.ResultColumnWeight(e.PropertyName),
                    DataGridLengthUnitType.Star);
                column.CanUserResize = false;
                var textStyle = new Style(typeof(TextBlock), DataGridTextColumn.DefaultElementStyle);
                textStyle.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap));
                textStyle.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(3, 1, 3, 1)));
                column.ElementStyle = textStyle;
            }
            else
                column.MinWidth = 76;
            if (sender == Offers && BatteryAdviceFormModel.IsEstimatedOfferColumn(e.PropertyName))
            {
                column.Binding = CreateEstimateBinding(e.PropertyName);
                var cellStyle = new Style(typeof(DataGridCell));
                var empty = new DataTrigger
                {
                    Binding = new Binding($"[{e.PropertyName}]") { Converter = new BlankCellConverter() },
                    Value = true
                };
                empty.Setters.Add(new Setter(Control.BackgroundProperty, (Brush)FindResource("EstimatedCellBrush")));
                empty.Setters.Add(new Setter(Control.ForegroundProperty, Brushes.Black));
                cellStyle.Triggers.Add(empty);
                column.CellStyle = cellStyle;
            }
        }
    }

    private MultiBinding CreateEstimateBinding(string columnName)
    {
        var binding = new MultiBinding
        {
            Converter = new EstimateValueConverter(columnName),
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.LostFocus
        };
        binding.Bindings.Add(new Binding($"[{columnName}]"));
        binding.Bindings.Add(new Binding("[Capacity (kWh)]") { Mode = BindingMode.OneWay });
        binding.Bindings.Add(new Binding("[Phases]") { Mode = BindingMode.OneWay });
        binding.Bindings.Add(new Binding(nameof(ComboBox.SelectedIndex))
        {
            Source = _fields[AdviceField.ConnectionPhases], Mode = BindingMode.OneWay
        });
        binding.Bindings.Add(new Binding(nameof(TextBox.Text))
        {
            Source = _fields[AdviceField.BreakerAmps], Mode = BindingMode.OneWay
        });
        return binding;
    }

    private void RefreshOfferEstimates(DataRow row)
    {
        if (_closed)
            return;

        var item = _model.Offers.DefaultView.Cast<DataRowView>().FirstOrDefault(view => view.Row == row);
        if (item == null)
            return;

        foreach (var column in Offers.Columns)
        {
            if (BatteryAdviceFormModel.IsEstimatedOfferColumn(column.SortMemberPath)
                && column.GetCellContent(item) is TextBlock text)
                BindingOperations.GetMultiBindingExpression(text, TextBlock.TextProperty)?.UpdateTarget();
        }
    }

    private void KeepUnchangedEstimate(object sender, DataGridCellEditEndingEventArgs e)
    {
        var columnName = e.Column.SortMemberPath;
        if (e.EditAction != DataGridEditAction.Commit || !BatteryAdviceFormModel.IsEstimatedOfferColumn(columnName)
            || e.Row.Item is not DataRowView row || e.EditingElement is not TextBox editor
            || !string.IsNullOrWhiteSpace(row[columnName] as string))
            return;

        var estimate = BatteryAdviceFormModel.PreviewOfferEstimate(
            columnName, row["Capacity (kWh)"] as string, row["Phases"] as string,
            ReadChoice(AdviceField.ConnectionPhases), ReadText(AdviceField.BreakerAmps));
        if (estimate.Length > 0 && editor.Text == estimate)
            editor.SetCurrentValue(TextBox.TextProperty, "");
    }

    private void InvalidateAdvice()
    {
        if (!_loading && _activeAddress != null)
            _draftChanged = true;
        _model.Results.Rows.Clear();
        StatusText.Text = "";
    }

    private void SuggestOffer(object sender, RoutedEventArgs e)
    {
        if (!CommitOffer())
            return;

        if (_model.TrySuggest(ReadText, ReadChoice, out var suggested, out var message))
        {
            var view = _model.Offers.DefaultView.Cast<DataRowView>().First(item => item.Row == suggested);
            Offers.SelectedItem = view;
            if (Offers.IsVisible)
                Offers.ScrollIntoView(view);
            StatusText.Text = message;
            AdviceTab.IsSelected = true;
        }
        else
            ShowValidationMessage(message);
    }

    private bool CommitOffer()
    {
        if (!Offers.CommitEdit(DataGridEditingUnit.Cell, true) || !Offers.CommitEdit(DataGridEditingUnit.Row, true))
        {
            ShowValidationMessage("Check the value in the quote you are editing.");
            return false;
        }

        return true;
    }

    private string ReadText(AdviceField field) => ((TextBox)_fields[field]).Text;
    private int ReadChoice(AdviceField field) => ((ComboBox)_fields[field]).SelectedIndex;

    private void Calculate(object sender, RoutedEventArgs e)
    {
        if (!CommitOffer())
            return;

        if (_model.TryCalculate(ReadText, ReadChoice, out var message))
        {
            StatusText.Text = message;
            AdviceTab.IsSelected = true;
        }
        else
        {
            SettingsTab.IsSelected = true;
            ShowValidationMessage(message);
        }
    }

    private void ShowValidationMessage(string message) =>
        MessageBox.Show(this, message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);

    private sealed class EstimateValueConverter(string columnName) : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            if (values[0] as string is { } entered && !string.IsNullOrWhiteSpace(entered))
                return entered;

            return BatteryAdviceFormModel.PreviewOfferEstimate(columnName, values[1] as string, values[2] as string,
                values[3] is int selectedIndex ? selectedIndex : 0, values[4] as string);
        }

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
            [value, Binding.DoNothing, Binding.DoNothing, Binding.DoNothing, Binding.DoNothing];
    }

    private sealed class BlankCellConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            value is null or DBNull || value is string text && string.IsNullOrWhiteSpace(text);

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
    }
}
