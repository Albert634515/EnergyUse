using EnergyUse.Core.Import;
using EnergyUse.Core.Manager;
using EnergyUse.Models;
using WinFormsEF.Views;

namespace WinFormsEF.ucControls;

public partial class ucImport : UserControl
{
    private Address CurrentAddress;
    private EnergyType CurrentEnergyType;
    private ImportPreview _preview;
    private bool _busy;
    private int _version;
    private bool _isFillingMeters;
    private readonly ImportDefinitionStore _definitionStore;
    private readonly ToolStripLabel _activeFormat = new();
    private ImportDefinition _activeDefinition;

    public ucImport(Address address, EnergyType energyType)
    {
        InitializeComponent();
        Managers.Settings.SetBaseUserControlSettings(this);
        DgImportRows.ReadOnly = true;
        DgImportRows.AllowUserToAddRows = false;
        TsbRecalculate.Text = "Reload preview";
        _definitionStore = new ImportDefinitionStore(Managers.Config.GetDbFileName());
        _activeDefinition = _definitionStore.GetActive();
        _activeFormat.Text = _activeDefinition.Name;
        ToolStrip1.Items.Add(new ToolStripSeparator());
        ToolStrip1.Items.Add(new ToolStripButton("Import formats…", WinFormsUI.Properties.Resources.settings, (_, _) => openImportFormats()));
        ToolStrip1.Items.Add(_activeFormat);
        TxtImportFile.TextChanged += (_, _) => { _version++; _preview = null; };
        ResetSelection(address, energyType);
    }

    private void tsbImport_Click(object sender, EventArgs e) => LoadData();
    private void tsbRecalculate_Click(object sender, EventArgs e) => LoadData();
    private async void tbsSave_Click(object sender, EventArgs e)
    {
        if (_busy) return;
        if (_preview == null || _preview.IsSaved)
        {
            MessageBox.Show(this, "Reload the file to prepare a current import preview.", "Import");
            return;
        }
        using var review = new ImportPreviewForm(_preview, allowSave: true);
        if (review.ShowDialog(this) != DialogResult.OK) return;
        _busy = true;
        setBusy(true);
        try
        {
            var count = await new MeterReadingImport(Managers.Config.GetDbFileName()).SaveAsync(_preview);
            MessageBox.Show(this, $"{count} readings applied. Consumption differences have been recalculated.", "Import saved");
            await loadStoredAsync();
        }
        catch (Exception ex) { MessageBox.Show(this, $"Saving was aborted.\n{ex.Message}", "Import"); }
        finally { _busy = false; setBusy(false); }
    }

    private async void cmdSelectImportFile_Click(object sender, EventArgs e)
    {
        if (_busy) return;
        using var dialog = new OpenFileDialog { Filter = _activeDefinition.FileFilter, CheckFileExists = true };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        TxtImportFile.Text = dialog.FileName;
        new LibSettings(Managers.Config.GetDbFileName()).SetLastUsedImportFile(dialog.FileName, getKey());
        await prepareAsync();
    }

    private void openImportFormats()
    {
        using var editor = new ImportDefinitionForm(_definitionStore);
        editor.ShowDialog(this);
        var active = _definitionStore.GetActive();
        if (active == _activeDefinition) return;
        var previousFile = active.Id == _activeDefinition.Id ? TxtImportFile.Text : "";
        _activeDefinition = active;
        _activeFormat.Text = active.Name;
        _version++;
        _preview = null;
        loadLastFile(new LibSettings(Managers.Config.GetDbFileName()));
        if (active.AcceptsExtension(Path.GetExtension(previousFile)))
            TxtImportFile.Text = previousFile;
    }

    private async void CboMeters_SelectionChangeCommitted(object sender, EventArgs e)
    {
        if (_isFillingMeters || _busy) return;
        _version++;
        _preview = null;
        loadLastFile(new LibSettings(Managers.Config.GetDbFileName()));
        await loadStoredAsync();
    }

    private void DgvImportRows_CellFormatting(object sender, DataGridViewCellFormattingEventArgs e) { }
    public void LoadData(Address address, EnergyType energyType) => ResetSelection(address, energyType);
    public async void LoadData() => await prepareAsync();

    private async Task prepareAsync()
    {
        if (_busy) return;
        _preview = null;
        if (CurrentAddress == null || CurrentEnergyType == null || CboMeters.SelectedItem is not Meter meter || !File.Exists(TxtImportFile.Text))
        {
            MessageBox.Show(this, "Select an existing import file, address, energy type and meter.", "Import");
            return;
        }
        var version = _version;
        _busy = true;
        setBusy(true);
        try
        {
            var source = ImportFileReader.Read(TxtImportFile.Text, _activeDefinition, CurrentEnergyType, meter);
            var preview = await new MeterReadingImport(Managers.Config.GetDbFileName()).PrepareAsync(source, CurrentAddress.Id, CurrentEnergyType.Id);
            if (version != _version) return;
            _preview = preview;
            using var review = new ImportPreviewForm(preview, allowSave: false);
            review.ShowDialog(this);
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Import", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        finally { _busy = false; setBusy(false); }
    }

    private void setBusy(bool busy)
    {
        ToolStrip1.Enabled = !busy;
        TxtImportFile.Enabled = !busy;
        CboMeters.Enabled = !busy;
        CmdSelectImportFile.Enabled = !busy;
        UseWaitCursor = busy;
    }

    private async Task loadStoredAsync()
    {
        if (CboMeters.SelectedItem is not Meter meter) return;
        try
        {
            using var work = new EnergyUse.Core.UnitOfWork.Import(Managers.Config.GetDbFileName());
            var rows = await work.MeterReadingRepo.SelectByMeterId(meter.Id);
            if (CboMeters.SelectedItem is not Meter currentMeter || currentMeter.Id != meter.Id ||
                currentMeter.AddressId != meter.AddressId || currentMeter.EnergyTypeId != meter.EnergyTypeId) return;
            bsMeterReading.DataSource = rows.OrderByDescending(row => row.RegistrationDate).ToList();
            bsMeterReading.ResetBindings(false);
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Import"); }
    }

    public async void ResetSelection(Address address, EnergyType energyType)
    {
        CurrentAddress = address;
        CurrentEnergyType = energyType;
        _version++;
        _preview = null;
        TxtImportFile.Text = "";
        try
        {
            using var work = new EnergyUse.Core.UnitOfWork.Import(Managers.Config.GetDbFileName());
            var meters = (await work.MeterRepo.SelectByAddressAndEnergyType(address.Id, energyType.Id)).ToList();
            if (address != CurrentAddress || energyType != CurrentEnergyType) return;
            _isFillingMeters = true;
            bsMeter.DataSource = meters;
            CboMeters.SelectedItem = meters.FirstOrDefault(m => m.Active) ?? meters.FirstOrDefault();
            _isFillingMeters = false;
            loadLastFile(new LibSettings(Managers.Config.GetDbFileName()));
            await loadStoredAsync();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Import"); }
        finally { _isFillingMeters = false; }
    }

    private string getKey() => _activeDefinition.LastFileSetting((CboMeters.SelectedItem as Meter)?.Id);

    private void loadLastFile(LibSettings settings)
    {
        var file = settings.GetLastUsedImportFile(_activeDefinition, (CboMeters.SelectedItem as Meter)?.Id);
        TxtImportFile.Text = _activeDefinition.AcceptsExtension(Path.GetExtension(file)) ? file : "";
    }
}
