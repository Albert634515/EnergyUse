using EnergyUse.Core.UnitOfWork;
using Microsoft.Data.Sqlite;

namespace EnergyUse.Core.Manager;

public static class DatabaseSetup
{
    public static void Create(string file, bool overwrite, Action<SetupNewFile> initialize)
    {
        var target = Path.GetFullPath(file);
        var directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        var staging = Path.Combine(directory, $".energy-setup-{Guid.NewGuid():N}.db");
        using (new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        try
        {
            using (var setup = new SetupNewFile(staging, pooling: false))
                initialize(setup);

            using (var connection = DatabaseBackup.Open(staging, SqliteOpenMode.ReadOnly))
                DatabaseBackup.Validate(connection);

            if (overwrite && File.Exists(target))
            {
                // Copy through SQLite so open connections and WAL files remain coherent.
                DatabaseBackup.Restore(staging, target);
            }
            else
            {
                File.Move(staging, target);
            }
        }
        finally
        {
            DatabaseBackup.DeleteStaging(staging);
        }
    }

    public static void CheckForUnexpectedTriggers(string file)
    {
        using var connection = DatabaseBackup.Open(Path.GetFullPath(file), SqliteOpenMode.ReadOnly);
        DatabaseBackup.RejectUnexpectedTriggers(connection);
    }

    public static void OpenExisting(string file)
    {
        var path = Path.GetFullPath(file);
        using var connection = DatabaseBackup.Open(path, SqliteOpenMode.ReadWrite);
        DatabaseBackup.Validate(connection);
    }
}
