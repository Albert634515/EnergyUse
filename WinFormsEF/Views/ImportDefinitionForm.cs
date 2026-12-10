using EnergyUse.Core.Import;

using Resources = WinFormsUI.Properties.Resources;

namespace WinFormsEF.Views;

internal sealed class ImportDefinitionForm : Form
{
    public ImportDefinitionForm(ImportDefinitionStore store)
    {
        var draft = new ImportDefinitionDraft(null);
        ImportDefinition? selected = null;
        Text = "Import formats";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        ShowInTaskbar = false;
        MinimizeBox = false;
        MaximizeBox = false;
        AutoScaleMode = AutoScaleMode.Font;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        MinimumSize = new Size(520, 0);

        var layout = new TableLayoutPanel
        {
            ColumnCount = 2,
            AutoSize = true,
            Dock = DockStyle.Fill,
            Padding = new Padding(12)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        Controls.Add(layout);

        var toolbar = new ToolStrip { ImageScalingSize = new Size(20, 20), GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.Fill };
        var addButton = new ToolStripButton("Add", Resources.plus_sign_24x24);
        var saveButton = new ToolStripButton("Save", Resources.tick_mark_24x24);
        var deleteButton = new ToolStripButton("Delete", Resources.delete_24x24);
        var activateButton = new ToolStripButton("Set as current", Resources.settings);
        toolbar.Items.AddRange([addButton, saveButton, deleteButton, new ToolStripSeparator(), activateButton]);
        addFullWidth(toolbar);
        var definitions = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, DisplayMember = nameof(ImportDefinition.Name) };
        addField("&Definition", definitions);
        var current = new Label { AutoSize = true, Margin = new Padding(3, 5, 3, 10) };
        addFullWidth(current);
        string? activeId = null;

        var name = addText("&Name", draft.Name);
        var fileType = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        fileType.Items.AddRange(Enum.GetValues<ImportFileType>().Cast<object>().ToArray());
        fileType.SelectedItem = draft.FileType;
        addField("&File type", fileType);

        var separator = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        separator.Items.AddRange(Enum.GetValues<ImportSeparator>().Cast<object>().ToArray());
        separator.SelectedItem = draft.Separator;
        addField("&Separator (CSV/TXT)", separator);
        var worksheet = addText("&Worksheet (XLSX)", draft.Worksheet);
        worksheet.PlaceholderText = "First worksheet if left blank";
        var rowsBeforeData = addText("Ro&ws before data", draft.RowsBeforeData);

        addFullWidth(new Label
        {
            AutoSize = true, MaximumSize = new Size(460, 0), Margin = new Padding(3, 10, 3, 4),
            Text = "Use a column letter (A, B, …) or number (1, 2, …). Date and normal reading are required."
        });
        var date = addText("&Date", draft.DateColumn);
        var normal = addText("N&ormal reading", draft.RateNormalColumn);
        var low = addText("&Low reading", draft.RateLowColumn);
        var returnNormal = addText("&Return normal", draft.ReturnNormalColumn);
        var returnLow = addText("Re&turn low", draft.ReturnLowColumn);
        addFullWidth(new Label { AutoSize = true, Text = "Unmapped optional readings are imported as zero." });
        var skipZero = new CheckBox { AutoSize = true, Text = "Skip rows with all readings equal to zero", Checked = draft.SkipZeroReadings };
        addFullWidth(skipZero);

        var actions = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill,
            WrapContents = false, Margin = new Padding(0, 8, 0, 0)
        };
        var closeButton = new Button { AutoSize = true, Text = "Close", DialogResult = DialogResult.Cancel };
        actions.Controls.Add(closeButton);
        addFullWidth(actions);
        CancelButton = closeButton;
        ActiveControl = definitions;

        fileType.SelectedIndexChanged += (_, _) => updateFileFields();
        reloadDefinitions();
        definitions.SelectionChangeCommitted += (_, _) =>
        {
            if (confirmDiscard()) selectDefinition(definitions.SelectedItem as ImportDefinition);
            else definitions.SelectedItem = selected;
        };
        FormClosing += (_, args) => args.Cancel = !confirmDiscard();
        addButton.Click += (_, _) =>
        {
            if (!confirmDiscard()) return;
            selectDefinition(null);
            name.Focus();
        };
        saveButton.Click += (_, _) => run(() =>
        {
            updateDraft();
            var definition = draft.Build();
            store.Save(definition);
            reloadDefinitions(definition.Id);
        });
        deleteButton.Click += (_, _) =>
        {
            if (selected is not { IsBuiltIn: false } definition ||
                MessageBox.Show(this, $"Delete the import format '{definition.Name}'?", Text,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            run(() =>
            {
                store.Remove(definition.Id);
                reloadDefinitions();
            });
        };
        activateButton.Click += (_, _) => run(() =>
        {
            if (selected == null) return;
            updateDraft();
            if (draft.HasChanges) throw new InvalidOperationException("Save your changes before setting this format as current.");
            store.SetActive(selected.Id);
            reloadDefinitions(selected.Id);
        });

        void reloadDefinitions(string? selectedId = null)
        {
            var active = store.GetActive();
            activeId = active.Id;
            current.Text = $"Current format: {active.Name}";
            var items = store.Load();
            definitions.Items.Clear();
            definitions.Items.AddRange(items.ToArray());
            selectDefinition(items.FirstOrDefault(definition => definition.Id == (selectedId ?? active.Id)) ?? items[0]);
        }

        void selectDefinition(ImportDefinition? definition)
        {
            selected = definition;
            definitions.SelectedItem = definition;
            draft = new ImportDefinitionDraft(definition);
            name.Text = draft.Name;
            fileType.SelectedItem = draft.FileType;
            separator.SelectedItem = draft.Separator;
            worksheet.Text = draft.Worksheet;
            rowsBeforeData.Text = draft.RowsBeforeData;
            date.Text = draft.DateColumn;
            normal.Text = draft.RateNormalColumn;
            low.Text = draft.RateLowColumn;
            returnNormal.Text = draft.ReturnNormalColumn;
            returnLow.Text = draft.ReturnLowColumn;
            skipZero.Checked = draft.SkipZeroReadings;
            deleteButton.Enabled = definition is { IsBuiltIn: false };
            activateButton.Enabled = definition != null && definition.Id != activeId;
            updateFileFields();
        }

        bool confirmDiscard()
        {
            updateDraft();
            return !draft.HasChanges || MessageBox.Show(this, "Discard unsaved changes?", Text,
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }

        void updateDraft()
        {
            draft.Name = name.Text;
            draft.FileType = (ImportFileType)fileType.SelectedItem!;
            draft.Separator = (ImportSeparator)separator.SelectedItem!;
            draft.Worksheet = worksheet.Text;
            draft.RowsBeforeData = rowsBeforeData.Text;
            draft.DateColumn = date.Text;
            draft.RateNormalColumn = normal.Text;
            draft.RateLowColumn = low.Text;
            draft.ReturnNormalColumn = returnNormal.Text;
            draft.ReturnLowColumn = returnLow.Text;
            draft.SkipZeroReadings = skipZero.Checked;
        }

        void run(Action action)
        {
            try { action(); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }

        TextBox addText(string label, string value)
        {
            var input = new TextBox { Text = value };
            addField(label, input);
            return input;
        }

        void addField(string label, Control input)
        {
            var row = layout.RowCount++;
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(new Label { AutoSize = true, Anchor = AnchorStyles.Left, Text = label, TabIndex = row * 2 }, 0, row);
            input.AccessibleName = label.Replace("&", "");
            input.TabIndex = row * 2 + 1;
            input.Dock = DockStyle.Fill;
            layout.Controls.Add(input, 1, row);
        }

        void addFullWidth(Control control)
        {
            var row = layout.RowCount++;
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            control.TabIndex = row * 2;
            layout.Controls.Add(control, 0, row);
            layout.SetColumnSpan(control, 2);
        }

        void updateFileFields()
        {
            var isExcel = fileType.SelectedItem is ImportFileType.XLSX;
            separator.Enabled = !isExcel;
            worksheet.Enabled = isExcel;
        }
    }
}
