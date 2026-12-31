#nullable enable
using EnergyUse.Core.BatteryAdvice;
using System.Data;

namespace WinFormsEF.Views;

public sealed class frmBatteryAdvice : Form
{
    private readonly BatteryAdviceFormModel _model;
    private readonly long? _initialAddress;
    private readonly Dictionary<AdviceField, Control> _fields = new();
    private readonly FlowLayoutPanel _quoteActions = new() { AutoSize = true, Dock = DockStyle.Top };
    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill };
    private readonly TabPage _adviceTab = new("Advice");
    private readonly TabPage _settingsTab = new("Settings");
    private BatteryAddress? _activeAddress;
    private DateTime? _activeDate;
    private bool _loading;
    private bool _draftChanged;
    private readonly ComboBox _addresses = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
    private readonly DateTimePicker _throughDate = new()
    {
        Format = DateTimePickerFormat.Short, ShowCheckBox = true, Width = 145,
        MinDate = new DateTime(1900, 1, 1), MaxDate = DateTime.Today.AddDays(-1), Checked = false
    };
    private readonly Label _history = new() { AutoSize = true };
    private readonly Label _status = new() { AutoSize = true };
    private static readonly Color EstimatedCellColor = Color.FromArgb(255, 242, 204);
    private readonly Button _calculate = new() { Text = "Calculate", AutoSize = true, Enabled = false };
    private readonly Button _suggest = new() { Text = "Suggest from meter data", AutoSize = true, Enabled = false };
    private readonly DataGridView _offers = MakeGrid(false, 155);
    private readonly DataGridView _results = MakeGrid(true, 168);

    public frmBatteryAdvice(long? addressId)
    {
        Text = "Home Battery Advice";
        Icon = WinFormsUI.Properties.Resources.battery_icon;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(1100, 820);
        MinimumSize = new Size(620, 480);
        AutoScaleMode = AutoScaleMode.Dpi;

        _initialAddress = addressId;
        _model = new BatteryAdviceFormModel(Managers.Config.GetDbFileName());
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Padding = new Padding(12)
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        Controls.Add(root);

        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        var layout = new TableLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top,
            ColumnCount = 1, Padding = new Padding(12)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        scroll.Controls.Add(layout);
        _settingsTab.Controls.Add(scroll);

        var selection = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Top, ColumnCount = 2 };
        selection.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        selection.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var selectionInputs = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, RowCount = 2 };
        selectionInputs.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 80));
        selectionInputs.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 230));
        selectionInputs.Controls.Add(new Label { Text = "Address", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
        selectionInputs.Controls.Add(_addresses, 1, 0);
        selectionInputs.Controls.Add(new Label { Text = "Period end", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 1);
        _throughDate.AccessibleDescription = "Unchecked uses the latest meter readings.";
        selectionInputs.Controls.Add(_throughDate, 1, 1);
        selection.Controls.Add(selectionInputs, 0, 0);
        _history.Anchor = AnchorStyles.Left;
        _history.Margin = new Padding(8, 3, 3, 3);
        selection.Controls.Add(_history, 1, 0);
        root.Controls.Add(selection, 0, 0);
        var settingsGroups = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top
        };
        var connectionGroup = new GroupBox
        {
            Text = "Connection and rates", Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(310, 0)
        };
        var fieldPanel = new FlowLayoutPanel
        {
            AutoSize = true, Dock = DockStyle.Top, FlowDirection = FlowDirection.TopDown, WrapContents = false
        };
        connectionGroup.Controls.Add(fieldPanel);
        settingsGroups.Controls.Add(connectionGroup);
        layout.Controls.Add(settingsGroups);
        var editorHeight = Math.Max(_addresses.PreferredHeight, _throughDate.PreferredHeight);
        var editorSize = new Size(0, editorHeight);
        _addresses.MinimumSize = editorSize;
        _throughDate.MinimumSize = editorSize;
        foreach (var field in BatteryAdviceFormModel.GeneralFields)
        {
            var group = new TableLayoutPanel
            {
                Width = 288, Height = Math.Max(editorHeight, Font.Height * 2) + 4, ColumnCount = 2, RowCount = 1,
                Margin = new Padding(3, 1, 3, 2)
            };
            group.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 130));
            group.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            group.Controls.Add(new Label
            {
                Text = field.Label, AutoSize = true, MaximumSize = new Size(124, 0), Anchor = AnchorStyles.Left,
                Margin = new Padding(3, 0, 3, 0)
            }, 0, 0);
            group.Controls.Add(CreateFieldEditor(field, editorHeight), 1, 0);
            fieldPanel.Controls.Add(group);
        }

        var chargingHelp = new Label
        {
            Text = BatteryAdviceFormModel.ChargingHelp, AutoSize = true, MaximumSize = new Size(474, 0)
        };
        var powerHelp = new Label { Text = BatteryAdviceFormModel.BatteryPowerHelp, AutoSize = true, Margin = new Padding(3, 10, 3, 3) };
        var costHelp = new Label { Text = BatteryAdviceFormModel.CostHelp, AutoSize = true };
        var estimateHelp = new Label { Text = BatteryAdviceFormModel.EstimateHelp, AutoSize = true };
        settingsGroups.Controls.Add(CreateVehicleGroup(chargingHelp, editorHeight));
        layout.Controls.Add(powerHelp);
        layout.Controls.Add(costHelp);
        var estimatedHelp = new Label
        {
            Text = BatteryAdviceFormModel.EstimatedFieldsHelp, AutoSize = true, Padding = new Padding(6, 3, 6, 3),
            BackColor = EstimatedCellColor, ForeColor = Color.Black
        };
        layout.Controls.Add(estimatedHelp);
        _offers.AccessibleName = "Battery quotes";
        _offers.CellFormatting += FormatOfferCell;
        _offers.CellParsing += KeepUnchangedEstimate;
        _offers.CellValueChanged += (_, e) =>
        {
            if (e.RowIndex >= 0)
                _offers.InvalidateRow(e.RowIndex);
        };
        layout.Controls.Add(_offers);

        var add = new Button { Text = "Add quote", AutoSize = true };
        add.Click += (_, _) => _model.AddOffer();
        var remove = new Button { Text = "Remove quote", AutoSize = true };
        remove.Click += (_, _) =>
        {
            if (_offers.EndEdit() && _offers.CurrentRow?.DataBoundItem is DataRowView selected)
                selected.Delete();
        };
        var buttons = new[] { add, remove, _suggest, _calculate };
        var buttonSize = new Size(0, buttons.Max(button => button.GetPreferredSize(Size.Empty).Height));
        foreach (var button in buttons)
            button.MinimumSize = buttonSize;

        _quoteActions.Controls.Add(add);
        _quoteActions.Controls.Add(remove);
        layout.Controls.Add(_quoteActions);
        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top };
        actions.Controls.Add(_calculate);
        actions.Controls.Add(_suggest);
        var adviceLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(8)
        };
        adviceLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        adviceLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        adviceLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        adviceLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        adviceLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        adviceLayout.Controls.Add(actions, 0, 0);
        adviceLayout.Controls.Add(_status, 0, 1);
        _results.Dock = DockStyle.Fill;
        _results.AccessibleName = "Battery quote comparison";
        _results.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        _results.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
        _results.ColumnHeadersDefaultCellStyle.WrapMode = DataGridViewTriState.True;
        _results.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
        _results.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCellsExceptHeaders;
        _results.AllowUserToResizeColumns = false;
        _results.ScrollBars = ScrollBars.Vertical;
        _results.DataBindingComplete += (_, _) =>
        {
            foreach (DataGridViewColumn column in _results.Columns)
            {
                column.MinimumWidth = 34;
                column.FillWeight = BatteryAdviceFormModel.ResultColumnWeight(column.DataPropertyName);
            }
        };
        adviceLayout.Controls.Add(_results, 0, 2);
        adviceLayout.Controls.Add(estimateHelp, 0, 3);
        _adviceTab.Controls.Add(adviceLayout);
        _tabs.TabPages.Add(_adviceTab);
        _tabs.TabPages.Add(_settingsTab);
        root.Controls.Add(_tabs, 0, 1);

        void WrapLabels()
        {
            var limit = new Size(Math.Max(300, root.ClientSize.Width - 64), 0);
            _history.MaximumSize = new Size(Math.Max(160, limit.Width - selectionInputs.PreferredSize.Width - 8), 0);
            foreach (var label in new[] { _status, powerHelp, costHelp, estimatedHelp, estimateHelp })
                label.MaximumSize = limit;
        }

        root.Resize += (_, _) => WrapLabels();
        WrapLabels();
        SetInputEnabled(false);
        FormClosing += (_, e) => e.Cancel = e.Cancel || !SaveCurrentDraft(_activeDate);
        _offers.DataSource = _model.Offers.DefaultView;
        _results.DataSource = _model.Results.DefaultView;
        _model.Offers.RowChanged += (_, _) => InvalidateAdvice();
        _model.Offers.RowDeleted += (_, _) => InvalidateAdvice();
        _calculate.Click += Calculate;
        _suggest.Click += SuggestOffer;
        Shown += LoadAddresses;
    }

    private Control CreateFieldEditor(AdviceFieldDefinition field, int height)
    {
        Control editor;
        if (field.Choices == null)
        {
            var text = new TextBox { AutoSize = false };
            text.TextChanged += (_, _) => InvalidateAdvice();
            if (field.Key is AdviceField.ImportPrice or AdviceField.ExportPrice)
                text.Leave += (_, _) => text.Text = BatteryAdviceFormModel.FormatRateInput(text.Text);
            editor = text;
        }
        else
        {
            var choice = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, DataSource = field.Choices };
            choice.SelectedIndexChanged += (_, _) => InvalidateAdvice();
            editor = choice;
        }

        editor.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        editor.MinimumSize = new Size(0, height);
        editor.Margin = new Padding(3, 0, 3, 2);
        editor.Height = height;
        editor.AccessibleName = field.Label;
        _fields.Add(field.Key, editor);
        return editor;
    }

    private GroupBox CreateVehicleGroup(Label help, int editorHeight)
    {
        var headers = BatteryAdviceFormModel.VehicleHeaders;
        var cars = BatteryAdviceFormModel.VehicleRows;
        var grid = new TableLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Anchor = AnchorStyles.Left,
            ColumnCount = headers.Count, RowCount = cars.Count + 1
        };
        foreach (var width in new[] { 38, 146, 90, 94, 94 })
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, width));

        for (var column = 0; column < headers.Count; column++)
            grid.Controls.Add(new Label { Text = headers[column], AutoSize = true, Anchor = AnchorStyles.Left }, column, 0);

        for (var index = 0; index < cars.Count; index++)
        {
            var row = index + 1;
            var fields = cars[index].Editors;
            grid.Controls.Add(new Label { Text = row.ToString(), AutoSize = true, Anchor = AnchorStyles.Left }, 0, row);
            for (var column = 0; column < fields.Count; column++)
                grid.Controls.Add(CreateFieldEditor(fields[column], editorHeight), column + 1, row);
        }

        var content = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Top, ColumnCount = 1 };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        content.Controls.Add(grid);
        content.Controls.Add(help);
        var group = new GroupBox
        {
            Text = "Home charging", Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(500, 0)
        };
        group.Controls.Add(content);
        return group;
    }

    private static DataGridView MakeGrid(bool readOnly, int height) => new()
    {
        Dock = DockStyle.Top, ReadOnly = readOnly, Height = height, MultiSelect = false,
        AllowUserToAddRows = false, AllowUserToDeleteRows = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.AllCells, RowHeadersVisible = false
    };

    private async void LoadAddresses(object? sender, EventArgs e)
    {
        Shown -= LoadAddresses;
        try
        {
            var addresses = await _model.GetAddressesAsync();
            if (IsDisposed)
                return;
            _addresses.DisplayMember = nameof(BatteryAddress.Name);
            _addresses.DataSource = addresses;
            _addresses.SelectedItem = addresses.FirstOrDefault(address => address.Id == _initialAddress)
                ?? addresses.FirstOrDefault(address => address.DefaultAddress) ?? addresses.FirstOrDefault();
            _addresses.SelectedIndexChanged += SelectionChanged;
            _throughDate.ValueChanged += SelectionChanged;
            if (addresses.Count == 0)
                _history.Text = "Add an address and an electricity meter first.";
            else
                await LoadSelectionAsync();
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
                _status.Text = $"Could not load addresses. {ex.Message}";
        }
    }

    private async void SelectionChanged(object? sender, EventArgs e) => await LoadSelectionAsync();

    private async Task LoadSelectionAsync()
    {
        if (_loading || _addresses.SelectedItem is not BatteryAddress address)
            return;

        var changingAddress = _activeAddress?.Id != address.Id;
        DateTime? date = _throughDate.Checked ? _throughDate.Value.Date : null;
        if (!SaveCurrentDraft(changingAddress ? _activeDate : date))
        {
            RestoreSelection();
            return;
        }

        _loading = true;
        SetInputEnabled(false);
        _addresses.Enabled = false;
        _throughDate.Enabled = false;
        InvalidateAdvice();
        try
        {
            var draft = _model.GetDraft(address.Id);
            if (changingAddress)
            {
                date = draft?.ThroughDate;
                if (date < _throughDate.MinDate || date > _throughDate.MaxDate)
                    date = null;
                SetThroughDate(date);
            }

            _activeAddress = address;
            _activeDate = date;
            _history.Text = "Loading meter readings and rates…";
            try
            {
                var history = await _model.LoadAsync(address.Id, date);
                if (!IsDisposed)
                    _history.Text = BatteryAdviceFormModel.DescribeHistory(address, history);
            }
            catch (Exception ex)
            {
                if (!IsDisposed)
                    _history.Text = $"Could not load meter readings. {ex.Message}";
            }

            if (!IsDisposed)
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
            if (!IsDisposed)
            {
                SetInputEnabled(_activeAddress != null);
                _addresses.Enabled = true;
                _throughDate.Enabled = true;
            }
        }
    }

    private void SetThroughDate(DateTime? date)
    {
        _throughDate.Value = date ?? _throughDate.MaxDate;
        _throughDate.Checked = date.HasValue;
    }

    private void RestoreSelection()
    {
        var loading = _loading;
        _loading = true;
        _addresses.SelectedItem = _activeAddress;
        SetThroughDate(_activeDate);
        _loading = loading;
    }

    private void SetInputEnabled(bool enabled)
    {
        foreach (var field in _fields.Values)
            field.Enabled = enabled;
        _offers.Enabled = enabled;
        _quoteActions.Enabled = enabled;
        _calculate.Enabled = enabled && _model.History?.CanAnnualize == true;
        _suggest.Enabled = _calculate.Enabled;
    }

    private bool SaveCurrentDraft(DateTime? date)
    {
        if (_loading || _activeAddress == null)
            return true;

        if (!CommitOffer())
            return false;

        if (!_draftChanged && date == _activeDate)
            return true;

        try
        {
            _model.SaveDraft(_activeAddress.Id, date, field => _fields[field].Text,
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

    private void InvalidateAdvice()
    {
        if (!_loading && _activeAddress != null)
            _draftChanged = true;
        _model.Results.Rows.Clear();
        _status.Text = "";
        _offers.Invalidate();
    }

    private void FormatOfferCell(object? sender, DataGridViewCellFormattingEventArgs e)
    {
        if (!TryGetEstimate(e.RowIndex, e.ColumnIndex, out var estimate))
            return;

        e.CellStyle.BackColor = EstimatedCellColor;
        e.CellStyle.ForeColor = Color.Black;
        e.Value = estimate;
        e.FormattingApplied = true;
    }

    private void KeepUnchangedEstimate(object? sender, DataGridViewCellParsingEventArgs e)
    {
        if (TryGetEstimate(e.RowIndex, e.ColumnIndex, out var estimate) && Equals(e.Value, estimate))
        {
            e.Value = "";
            e.ParsingApplied = true;
        }
    }

    private bool TryGetEstimate(int rowIndex, int columnIndex, out string estimate)
    {
        estimate = "";
        if (rowIndex < 0 || columnIndex < 0)
            return false;

        var columnName = _offers.Columns[columnIndex].DataPropertyName;
        if (!BatteryAdviceFormModel.IsEstimatedOfferColumn(columnName)
            || _offers.Rows[rowIndex].DataBoundItem is not DataRowView row
            || !string.IsNullOrWhiteSpace(row[columnName] as string))
            return false;

        estimate = BatteryAdviceFormModel.PreviewOfferEstimate(
            columnName, row["Capacity (kWh)"] as string, row["Phases"] as string,
            ReadChoice(AdviceField.ConnectionPhases), ReadText(AdviceField.BreakerAmps));
        return true;
    }

    private string ReadText(AdviceField field) => _fields[field].Text;
    private int ReadChoice(AdviceField field) => ((ComboBox)_fields[field]).SelectedIndex;

    private void SuggestOffer(object? sender, EventArgs e)
    {
        if (!CommitOffer())
            return;

        if (_model.TrySuggest(ReadText, ReadChoice, out var suggested, out var message))
        {
            var row = _offers.Rows.Cast<DataGridViewRow>().FirstOrDefault(item =>
                item.DataBoundItem is DataRowView view && view.Row == suggested);
            if (row != null && _offers.Visible)
                _offers.CurrentCell = row.Cells[0];
            _status.Text = message;
            _tabs.SelectedTab = _adviceTab;
        }
        else
            ShowValidationMessage(message);
    }

    private bool CommitOffer()
    {
        if (!_offers.EndEdit())
        {
            ShowValidationMessage("Check the value in the quote you are editing.");
            return false;
        }
        BindingContext?[_model.Offers.DefaultView]?.EndCurrentEdit();
        return true;
    }

    private void Calculate(object? sender, EventArgs e)
    {
        if (!CommitOffer())
            return;

        if (_model.TryCalculate(ReadText, ReadChoice, out var message))
        {
            _status.Text = message;
            _tabs.SelectedTab = _adviceTab;
        }
        else
        {
            _tabs.SelectedTab = _settingsTab;
            ShowValidationMessage(message);
        }
    }

    private void ShowValidationMessage(string message) =>
        MessageBox.Show(this, message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
}
