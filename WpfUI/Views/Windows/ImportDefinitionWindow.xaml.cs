using System.Windows;
using System.Windows.Controls;
using EnergyUse.Core.Import;

namespace WpfUI.Views.Windows;

public partial class ImportDefinitionWindow : Window
{
    private readonly ImportDefinitionStore _store;
    private ImportDefinitionDraft _draft = new(null);
    private ImportDefinition? _selected;
    private bool _updatingSelection;
    private string? _activeId;

    public ImportDefinitionWindow(ImportDefinitionStore store)
    {
        _store = store;
        InitializeComponent();
        FileTypeField.ItemsSource = Enum.GetValues<ImportFileType>();
        SeparatorField.ItemsSource = Enum.GetValues<ImportSeparator>();
        FileTypeField.SelectionChanged += (_, _) => updateFileFields();
        Closing += (_, args) => args.Cancel = !confirmDiscard();
        reloadDefinitions();
    }

    private void reloadDefinitions(string? selectedId = null)
    {
        var active = _store.GetActive();
        var definitions = _store.Load();
        _activeId = active.Id;
        CurrentFormat.Text = $"Current format: {active.Name}";
        _updatingSelection = true;
        DefinitionSelector.ItemsSource = definitions;
        _updatingSelection = false;
        selectDefinition(definitions.FirstOrDefault(definition => definition.Id == (selectedId ?? active.Id)) ?? definitions[0]);
    }

    private void selectDefinition(ImportDefinition? definition)
    {
        _updatingSelection = true;
        DefinitionSelector.SelectedItem = definition;
        _updatingSelection = false;
        _selected = definition;
        _draft = new ImportDefinitionDraft(definition);
        DataContext = _draft;
        DeleteButton.IsEnabled = definition is { IsBuiltIn: false };
        ActivateButton.IsEnabled = definition != null && definition.Id != _activeId;
        updateFileFields();
    }

    private void DefinitionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingSelection || DefinitionSelector.SelectedItem is not ImportDefinition definition) return;
        if (confirmDiscard()) selectDefinition(definition);
        else
        {
            _updatingSelection = true;
            DefinitionSelector.SelectedItem = _selected;
            _updatingSelection = false;
        }
    }

    private void AddDefinition(object sender, RoutedEventArgs e)
    {
        if (!confirmDiscard()) return;
        selectDefinition(null);
        NameField.Focus();
    }

    private void SaveDefinition(object sender, RoutedEventArgs e) => run(() =>
    {
        var definition = _draft.Build();
        _store.Save(definition);
        reloadDefinitions(definition.Id);
    });

    private void DeleteDefinition(object sender, RoutedEventArgs e)
    {
        if (_selected is not { IsBuiltIn: false } definition ||
            MessageBox.Show(this, $"Delete the import format '{definition.Name}'?", Title,
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        run(() =>
        {
            _store.Remove(definition.Id);
            reloadDefinitions();
        });
    }

    private void ActivateDefinition(object sender, RoutedEventArgs e)
    {
        if (_selected is not { } definition) return;
        run(() =>
        {
            if (_draft.HasChanges) throw new InvalidOperationException("Save your changes before setting this format as current.");
            _store.SetActive(definition.Id);
            reloadDefinitions(definition.Id);
        });
    }

    private bool confirmDiscard() => !_draft.HasChanges ||
        MessageBox.Show(this, "Discard unsaved changes?", Title, MessageBoxButton.YesNo,
            MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private void updateFileFields()
    {
        var isExcel = FileTypeField.SelectedItem is ImportFileType.XLSX;
        SeparatorField.IsEnabled = !isExcel;
        WorksheetField.IsEnabled = isExcel;
    }

    private void run(Action action)
    {
        try { action(); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
}
