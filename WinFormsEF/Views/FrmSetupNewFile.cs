using EnergyUse.Common.Enums;
using EnergyUse.Common.Libs;
using DatabaseSetup = EnergyUse.Core.Manager.DatabaseSetup;
using SetupNewFile = EnergyUse.Core.UnitOfWork.SetupNewFile;
using EnergyUse.Models;

namespace WinFormsEF.Views;

public partial class FrmSetupNewFile : Form
{
    #region InitForm

    public FrmSetupNewFile()
    {
        InitializeComponent();
        setBaseFormSettings();
    }

    private void FrmSetupNewFile_Load(object sender, EventArgs e)
    {
        TabControl.TabPages.Remove(TabPageNewAddress);
        TabControl.TabPages.Remove(TabPageSelectEnergyTypes);
        TabControl.TabPages.Remove(TabPageSetupFile);

        bsAddress.DataSource = EnergyUse.Core.Manager.LibBaseData.GetDemoAddress(1);
    }

    #endregion

    #region ButtonEventsNavigation

    private void CmdNextSelectFile_Click(object sender, EventArgs e)
    {
        if (!ValidateFileSelect())
            return;

        if (RbNewFile.Checked)
            navigateNextTab(1);
        else
            navigateNextTab(3);
    }

    private bool ValidateFileSelect()
    {
        if (string.IsNullOrWhiteSpace(txtTargetDirectory.Text))
        {
            MessageBox.Show(this, "Selected a target directory to place the file in.");
            return false;
        }

        if (string.IsNullOrWhiteSpace(TxtNewDbFile.Text))
        {
            MessageBox.Show(this, "Enter a file name.");
            return false;
        }

        if (!string.IsNullOrWhiteSpace(TxtNewDbFile.Text) && !TxtNewDbFile.Text.EndsWith(".db"))
        {
            MessageBox.Show(this, "File name should end with the file extension .db");
            return false;
        }

        return true;
    }

    private void CmPreviousTabNewAddress_Click(object sender, EventArgs e)
    {
        navigateNextTab(0);
    }

    private void CmdNextNewAddress_Click(object sender, EventArgs e)
    {
        navigateNextTab(2);
    }

    private void CmdPreviousEnergyTypes_Click(object sender, EventArgs e)
    {
        navigateNextTab(1);
    }

    private void cmdNextNewEnergyTypes_Click(object sender, EventArgs e)
    {
        navigateNextTab(3);
    }

    private void cmdPreviousSetupFile_Click(object sender, EventArgs e)
    {
        if (RbNewFile.Checked)
            navigateNextTab(2);
        else
            navigateNextTab(0);
    }

    private void CmdCreateNewDb_Click(object sender, EventArgs e)
    {
        try
        {
            var targetFile = Path.Combine(txtTargetDirectory.Text.Trim(), TxtNewDbFile.Text.Trim());
            var currentFile = Managers.Config.GetDbFileName()?.Trim();
            var overwrite = RbNewFile.Checked && File.Exists(targetFile);
            if (!validateNewSetup(targetFile, overwrite))
                return;

            Cursor.Current = Cursors.WaitCursor;
            if (RbNewFile.Checked)
            {
                DatabaseSetup.Create(targetFile, overwrite, setup =>
                {
                    bsAddress.EndEdit();
                    var addressId = setup.AddDefaultAddress((Address)bsAddress.Current);
                    foreach (var energyType in (List<EnergyType>)bsEnergyTypes.DataSource)
                        setupMeter(setup, energyType, addressId);

                    if (ChkAddBaseData.Checked)
                        setup.AddDefaultCostCategories(getListOfNewCostCategories(setup));
                });
            }
            else
            {
                DatabaseSetup.OpenExisting(targetFile);
            }

            if (ChkSetAsDefaultFile.Checked || RbExistingFile.Checked || string.IsNullOrWhiteSpace(currentFile))
                Managers.Config.SetDbFileName(Path.GetFullPath(targetFile));

            MessageBox.Show(this, "Database has been set up.");
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Database setup failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            Cursor.Current = Cursors.Default;
        }
    }

    private void RbNewFile_CheckedChanged(object sender, EventArgs e)
    {
        LblAddBaseData.Visible = !RbExistingFile.Checked;
        ChkAddBaseData.Visible = !RbExistingFile.Checked;
        LblSetAsDefaultFile.Visible = !RbExistingFile.Checked;
        ChkSetAsDefaultFile.Visible = !RbExistingFile.Checked;

        LblSetupNewFile.Visible = !RbExistingFile.Checked;
        lblSetupFile.Visible = RbExistingFile.Checked;
        lblSetupFile.Location = LblSetupNewFile.Location;
    }

    private void CmdSelectExportDirectory_Click(object sender, EventArgs e)
    {
        FolderBrowserDialog folderDlg = new FolderBrowserDialog();
        folderDlg.ShowNewFolderButton = true;
        //folderDlg.RootFolder = txtTargetDirectory.Text;

        DialogResult result = folderDlg.ShowDialog();
        if (result == DialogResult.OK)
            txtTargetDirectory.Text = folderDlg.SelectedPath;
    }

    private void CmdSelectExportFile_Click(object sender, EventArgs e)
    {
        try
        {
            OpenFileDialog openFileDialog = new OpenFileDialog();
            openFileDialog.InitialDirectory = Path.GetDirectoryName(TxtNewDbFile.Text);
            openFileDialog.Title = "Select Energy Use Db file";
            openFileDialog.Filter = "Energy Use Db file|*.db";

            if (openFileDialog.ShowDialog() == DialogResult.OK)
            {
                txtTargetDirectory.Text = Path.GetDirectoryName(openFileDialog.FileName);
                TxtNewDbFile.Text = Path.GetFileName(openFileDialog.FileName);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message);
        }
    }

    #endregion

    #region Toolbar

    #endregion

    #region Methods

    private void navigateNextTab(int nextTabId)
    {
        TabControl.TabPages.Remove(TabControl.SelectedTab);

        if (nextTabId == 0)
            TabControl.TabPages.Add(TabPageSelectFile);
        else if (nextTabId == 1)
            TabControl.TabPages.Add(TabPageNewAddress);
        else if (nextTabId == 2)
            TabControl.TabPages.Add(TabPageSelectEnergyTypes);
        else if (nextTabId == 3)
            TabControl.TabPages.Add(TabPageSetupFile);
    }

    private void setDefaultDataDirectory()
    {
        var currentFile = Managers.Config.GetDbFileName();
        if (!string.IsNullOrWhiteSpace(currentFile))
            txtTargetDirectory.Text = Path.GetDirectoryName(LibGeneral.GetDefaultDataFile(currentFile));
        else
            txtTargetDirectory.Text = Path.Combine(System.Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "EnergyUse");
    }

    private void setDefaultDataFile()
    {
        var currentFile = Managers.Config.GetDbFileName();
        if (!string.IsNullOrWhiteSpace(currentFile))
            TxtNewDbFile.Text = Path.GetFileName(LibGeneral.GetDefaultDataFile(currentFile));
        else
            TxtNewDbFile.Text = "EnergyUse.db";
    }

    private bool validateNewSetup(string targetFile, bool overwrite)
    {

        if (RbNewFile.Checked && string.IsNullOrWhiteSpace(TxtNewDbFile.Text))
        {
            MessageBox.Show(this, "Please first select an new database filename");
            return false;
        }

        if (overwrite)
        {
            if (MessageBox.Show(this, "File already exists, overwrite?", "Overwrite?", MessageBoxButtons.YesNo) == DialogResult.No)
                return false;
        }

        if (RbExistingFile.Checked && string.IsNullOrWhiteSpace(TxtNewDbFile.Text))
        {
            MessageBox.Show(this, "Please first select an existing database filename");
            return false;
        }

        if (RbExistingFile.Checked && !File.Exists(targetFile))
        {
            MessageBox.Show(this, "The selected database file does not exist.", "File not found");
            return false;
        }

        return true;
    }

    private void setBaseFormSettings()
    {
        var sourceDb = Managers.Config.GetDbFileName();

        if (!string.IsNullOrEmpty(sourceDb) && File.Exists(sourceDb))
        {
            Managers.Settings.SetBaseFormSettings(this);
        }

        RbNewFile.Checked = true;
        setDefaultDataDirectory();
        setDefaultDataFile();
        setAddressSettingsTags();
        setDefaultEnergyTypes();
    }

    private void setDefaultEnergyTypes(bool hasNormalAndLow = true, bool hasEnergyReturn = false)
    {
        Point location = new Point(5, 20);

        var energyTypeList = EnergyUse.Core.Manager.LibBaseData.GetDefaultEnergyTypes(hasNormalAndLow, hasEnergyReturn);
        bsEnergyTypes.DataSource = energyTypeList;
        foreach (var energyType in energyTypeList)
        {
            var newLabel = new Label();
            newLabel.Text = energyType.Name;
            newLabel.Location = location;
            newLabel.Font = new Font(Label.DefaultFont, FontStyle.Bold);
            location.Y += newLabel.Height + 10;

            GbNewEnergyTypes.Controls.Add(newLabel);
        }
    }

    private static void setupMeter(SetupNewFile setup, EnergyType energyType, long addressId)
    {
        Meter meter = new Meter();
        meter.Description = $"{energyType.Name} meter";
        meter.Number = $"Meter no. for {energyType.Name}";
        meter.AddressId = addressId;
        meter.EnergyTypeId = energyType.Id;
        setup.MeterRepo.Add(meter);
        setup.Complete();
    }

    private static List<CostCategory> getListOfNewCostCategories(SetupNewFile setup)
    {
        var costCategories = new List<CostCategory>();
        var calTypePU = setup.CalculationTypeRepo.SelectByDescription("Per Unit").GetAwaiter().GetResult()!;
        var calTypePd = setup.CalculationTypeRepo.SelectByDescription("Per Day").GetAwaiter().GetResult()!;
        var energyTypeElectricity = setup.EnergyTypeRepo.SelectByName("Electricity").GetAwaiter().GetResult();
        var energySubType = setup.EnergySubTypeRepo.SelectByDescription("Normal").GetAwaiter().GetResult()!;
        var energySubTypeOther = setup.EnergySubTypeRepo.SelectByDescription("Other").GetAwaiter().GetResult()!;
        CostCategory costCategory;
        if (energyTypeElectricity != null)
        {
            costCategory = new CostCategory();
            costCategory.Name = "Energy rate normal";
            costCategory.SortOrder = 1;
            costCategory.CalculationTypeId = calTypePU.Id;
            costCategory.EnergyTypeId = energyTypeElectricity.Id;
            costCategory.EnergySubTypeId = energySubType.Id;
            costCategory.UnitId = "kWh";
            costCategory.TariffGroupTypeId = (int)TariffGroupType.EnergyCosts;
            costCategories.Add(costCategory);

            energySubType = setup.EnergySubTypeRepo.SelectByDescription("Low").GetAwaiter().GetResult()!;
            costCategory = new CostCategory();
            costCategory.Name = "Energy rate low";
            costCategory.SortOrder = 2;
            costCategory.CalculationTypeId = calTypePU.Id;
            costCategory.EnergyTypeId = energyTypeElectricity.Id;
            costCategory.EnergySubTypeId = energySubType.Id;
            costCategory.UnitId = "kWh";
            costCategory.TariffGroupTypeId = (int)TariffGroupType.EnergyCosts;
            costCategories.Add(costCategory);

            energySubType = setup.EnergySubTypeRepo.SelectByDescription("ReturnNormal").GetAwaiter().GetResult()!;
            costCategory = new CostCategory();
            costCategory.Name = "Return delivery normal rate";
            costCategory.SortOrder = 3;
            costCategory.CalculationTypeId = calTypePU.Id;
            costCategory.EnergyTypeId = energyTypeElectricity.Id;
            costCategory.EnergySubTypeId = energySubType.Id;
            costCategory.UnitId = "kWh";
            costCategory.TariffGroupTypeId = (int)TariffGroupType.EnergyCosts;
            costCategories.Add(costCategory);

            energySubType = setup.EnergySubTypeRepo.SelectByDescription("ReturnLow").GetAwaiter().GetResult()!;
            costCategory = new CostCategory();
            costCategory.Name = "Return delivery low rate";
            costCategory.SortOrder = 4;
            costCategory.CalculationTypeId = calTypePU.Id;
            costCategory.EnergyTypeId = energyTypeElectricity.Id;
            costCategory.EnergySubTypeId = energySubType.Id;
            costCategory.UnitId = "kWh";
            costCategory.TariffGroupTypeId = (int)TariffGroupType.EnergyCosts;
            costCategories.Add(costCategory);

            costCategory = new CostCategory();
            costCategory.Name = "Delivery costs";
            costCategory.SortOrder = 7;
            costCategory.CalculationTypeId = calTypePd.Id;
            costCategory.EnergyTypeId = energyTypeElectricity.Id;
            costCategory.EnergySubTypeId = energySubTypeOther.Id;
            costCategory.UnitId = "Day";
            costCategory.TariffGroupTypeId = (int)TariffGroupType.GeneralCosts;
            costCategory.CalculateVat = true;
            costCategories.Add(costCategory);

            costCategory = new CostCategory();
            costCategory.Name = "Network costs";
            costCategory.SortOrder = 8;
            costCategory.CalculationTypeId = calTypePd.Id;
            costCategory.EnergyTypeId = energyTypeElectricity.Id;
            costCategory.EnergySubTypeId = energySubTypeOther.Id;
            costCategory.UnitId = "Day";
            costCategory.TariffGroupTypeId = (int)TariffGroupType.GeneralCosts;
            costCategory.CalculateVat = true;
            costCategories.Add(costCategory);

            costCategory = new CostCategory();
            costCategory.Name = "Reduction energy tax";
            costCategory.SortOrder = 9;
            costCategory.CalculationTypeId = calTypePd.Id;
            costCategory.EnergyTypeId = energyTypeElectricity.Id;
            costCategory.EnergySubTypeId = energySubTypeOther.Id;
            costCategory.UnitId = "Day";
            costCategory.TariffGroupTypeId = (int)TariffGroupType.GeneralCosts;
            costCategory.CalculateVat = true;
            costCategories.Add(costCategory);

            costCategory = new CostCategory();
            costCategory.Name = "Energy tax";
            costCategory.SortOrder = 5;
            costCategory.CalculationTypeId = calTypePU.Id;
            costCategory.EnergyTypeId = energyTypeElectricity.Id;
            costCategory.EnergySubTypeId = energySubTypeOther.Id;
            costCategory.UnitId = "kWh";
            costCategory.TariffGroupTypeId = (int)TariffGroupType.GeneralCosts;
            costCategory.CalculateVat = true;
            costCategory.CanNotBeNegative = true;
            costCategory.NotCalculateOverReturn = true;
            costCategories.Add(costCategory);
        }

        var energyTypeGas = setup.EnergyTypeRepo.SelectByName("Gas").GetAwaiter().GetResult();
        if (energyTypeGas != null)
        {
            energySubType = setup.EnergySubTypeRepo.SelectByDescription("Normal").GetAwaiter().GetResult()!;
            costCategory = new CostCategory();
            costCategory.Name = "Energie tarief gas";
            costCategory.SortOrder = 2;
            costCategory.CalculationTypeId = calTypePU.Id;
            costCategory.EnergyTypeId = energyTypeGas.Id;
            costCategory.EnergySubTypeId = energySubType.Id;
            costCategory.UnitId = "m3";
            costCategory.TariffGroupTypeId = (int)TariffGroupType.EnergyCosts;
            costCategory.CalculateVat = true;
            costCategories.Add(costCategory);

            costCategory = new CostCategory();
            costCategory.Name = "Vaste leveringskosten";
            costCategory.SortOrder = 4;
            costCategory.CalculationTypeId = calTypePd.Id;
            costCategory.EnergyTypeId = energyTypeGas.Id;
            costCategory.EnergySubTypeId = energySubTypeOther.Id;
            costCategory.UnitId = "Day";
            costCategory.TariffGroupTypeId = (int)TariffGroupType.GeneralCosts;
            costCategory.CalculateVat = true;
            costCategories.Add(costCategory);

            costCategory = new CostCategory();
            costCategory.Name = "Netbeheerkosten";
            costCategory.SortOrder = 5;
            costCategory.CalculationTypeId = calTypePd.Id;
            costCategory.EnergyTypeId = energyTypeGas.Id;
            costCategory.EnergySubTypeId = energySubTypeOther.Id;
            costCategory.UnitId = "Day";
            costCategory.TariffGroupTypeId = (int)TariffGroupType.GeneralCosts;
            costCategory.CalculateVat = true;
            costCategories.Add(costCategory);

            costCategory = new CostCategory();
            costCategory.Name = "Opslag duurzame energie";
            costCategory.SortOrder = 3;
            costCategory.CalculationTypeId = calTypePU.Id;
            costCategory.EnergyTypeId = energyTypeGas.Id;
            costCategory.EnergySubTypeId = energySubTypeOther.Id;
            costCategory.UnitId = "m3";
            costCategory.TariffGroupTypeId = (int)TariffGroupType.GeneralCosts;
            costCategory.CalculateVat = true;
            costCategories.Add(costCategory);

            costCategory = new CostCategory();
            costCategory.Name = "Energy tax";
            costCategory.SortOrder = 2;
            costCategory.CalculationTypeId = calTypePU.Id;
            costCategory.EnergyTypeId = energyTypeGas.Id;
            costCategory.EnergySubTypeId = energySubTypeOther.Id;
            costCategory.UnitId = "m3";
            costCategory.TariffGroupTypeId = (int)TariffGroupType.GeneralCosts;
            costCategory.CalculateVat = true;
            costCategories.Add(costCategory);

            costCategory = new CostCategory();
            costCategory.Name = "Opslag duurzame energie";
            costCategory.SortOrder = 6;
            costCategory.CalculationTypeId = calTypePU.Id;
            costCategory.EnergyTypeId = energyTypeGas.Id;
            costCategory.EnergySubTypeId = energySubTypeOther.Id;
            costCategory.UnitId = "kWh";
            costCategory.TariffGroupTypeId = (int)TariffGroupType.GeneralCosts;
            costCategory.CalculateVat = true;
            costCategory.CanNotBeNegative = true;
            costCategory.NotCalculateOverReturn = true;
            costCategories.Add(costCategory);
        }

        var energyTypeWater = setup.EnergyTypeRepo.SelectByName("Water").GetAwaiter().GetResult();
        if (energyTypeWater != null)
        {
            energySubType = setup.EnergySubTypeRepo.SelectByDescription("Normal").GetAwaiter().GetResult()!;
            costCategory = new CostCategory();
            costCategory.Name = "Energie tarief water";
            costCategory.SortOrder = 3;
            costCategory.CalculationTypeId = calTypePU.Id;
            costCategory.EnergyTypeId = energyTypeWater.Id;
            costCategory.EnergySubTypeId = energySubType.Id;
            costCategory.UnitId = "m3";
            costCategory.TariffGroupTypeId = (int)TariffGroupType.EnergyCosts;
            costCategory.CalculateVat = true;
            costCategories.Add(costCategory);
        }

        return costCategories;
    }

    private void setAddressSettingsTags()
    {
        var address = (Address)bsAddresss.Current;

        txtPurchaseAmount.Tag = "PurchaseAmount_A";
        txtSubsidyAmount.Tag = "SubsidyAmount_A";
        txtQualityReductionSolarPanels.Tag = "QualityReductionSolarPanels_A";

        if (address != null && address.Id > 0)
        {
            txtPurchaseAmount.Tag = $"{txtPurchaseAmount.Tag}{address.Id}";
            txtSubsidyAmount.Tag = $"{txtSubsidyAmount.Tag}{address.Id}";
            txtQualityReductionSolarPanels.Tag = $"{txtQualityReductionSolarPanels.Tag}{address.Id}";
        }
    }

    #endregion
}
