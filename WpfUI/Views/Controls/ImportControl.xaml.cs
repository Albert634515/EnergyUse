using EnergyUse.Core.Interfaces;
using EnergyUse.Models;
using Microsoft.Extensions.DependencyInjection;
using System.Windows.Controls;
using System.Windows;
using EnergyUse.Core.Import;
using WpfUI.Interfaces;
using WpfUI.ViewModels;
using WpfUI.Views.Windows;

namespace WpfUI.Views.Controls
{
    public partial class ImportControl : UserControl
    {
        public ImportControlViewModel ViewModel => (ImportControlViewModel)DataContext;

        public ImportControl(Address address, EnergyType energyType)
        {
            InitializeComponent();

            DataContext = new ImportControlViewModel(
                address,
                energyType,
                App.Services.GetRequiredService<ISettingsService>(),
                App.Services.GetRequiredService<IDialogService>(),
                App.Services.GetRequiredService<IImportService>());
        }

        private void OpenImportFormats(object sender, RoutedEventArgs e)
        {
            var store = new ImportDefinitionStore(WpfUI.Managers.Config.GetDbFileName());
            var editor = new ImportDefinitionWindow(store) { Owner = Window.GetWindow(this) };
            editor.ShowDialog();
            ViewModel.ReloadImportDefinition();
        }
    }
}
