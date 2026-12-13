using System.IO;
using System.Windows;
using EnergyUse.Core.Manager;
using Microsoft.Data.Sqlite;
using WpfUI.Managers;

namespace WpfUI.Services
{
    public class StartupService
    {
        public bool Initialize()
        {
            return ValidateDatabase();
        }

        private bool ValidateDatabase()
        {
            var sourceDb = Config.GetDbFileName();

            if (string.IsNullOrWhiteSpace(sourceDb))
            {
                RunSetup();
            }
            else if (!File.Exists(sourceDb))
            {
                var message = Languages.GetResourceString(
                    "MainErrorDbNotExist",
                    "Current selected database in the config does not exist or is not accessible, the database needs to be set up before this program can be used."
                );

                MessageBox.Show(message, "Database Missing", MessageBoxButton.OK, MessageBoxImage.Warning);
                RunSetup();
            }

            return HasValidDatabase();
        }

        private static bool HasValidDatabase()
        {
            var sourceDb = Config.GetDbFileName();
            if (!string.IsNullOrWhiteSpace(sourceDb) && File.Exists(sourceDb))
            {
                try
                {
                    DatabaseSetup.CheckForUnexpectedTriggers(sourceDb);
                    return true;
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or SqliteException)
                {
                    MessageBox.Show(ex.Message, "Database Error", MessageBoxButton.OK, MessageBoxImage.Error);
                    Application.Current.Shutdown();
                    return false;
                }
            }

            var message = Languages.GetResourceString(
                "MainErrorDbNotSetup",
                "Database not set up or not accessible, application will be closed."
            );

            MessageBox.Show(message, "Fatal Error", MessageBoxButton.OK, MessageBoxImage.Error);
            Application.Current.Shutdown();
            return false;
        }

        private void RunSetup()
        {
            // Hier open je jouw setup window
            var setupWindow = new Views.Windows.SetupNewFileWindow(Application.Current.MainWindow);
            setupWindow.ShowDialog();
        }
    }
}