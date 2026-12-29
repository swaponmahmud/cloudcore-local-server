using System.IO;
using System.Text.Json;
using CloudCoreLocalServer.Services;

namespace CloudCoreLocalServer;

internal enum DatabaseServerKind
{
    MariaDb,
    MySql
}

internal sealed record Settings(string DocumentRoot, int PhpPort = 8080, int DatabasePort = 3307,
    int MySqlPort = 3308, WebServerKind WebServer = WebServerKind.Php,
    DatabaseServerKind DatabaseServer = DatabaseServerKind.MariaDb, bool AllowNetworkAccess = false)
{
    internal static Settings Load(string path, Func<string> createStarterSite, Action<string> log)
    {
        if (File.Exists(path))
        {
            try
            {
                Settings? saved = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path));
                if (saved is not null && !string.IsNullOrWhiteSpace(saved.DocumentRoot) &&
                    PortIsValid(saved.PhpPort) && PortIsValid(saved.DatabasePort) && PortIsValid(saved.MySqlPort) &&
                    Enum.IsDefined(saved.WebServer) && Enum.IsDefined(saved.DatabaseServer))
                {
                    return saved;
                }
                log("The saved settings are incomplete. Loaded the defaults.");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                log($"The saved settings could not be read. {error.Message}");
            }
        }

        return new Settings(createStarterSite());
    }

    internal void Save(string path)
    {
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(this));
        File.Move(temporary, path, overwrite: true);
    }

    internal static bool PortIsValid(int port) => port is >= 1 and <= 65535;

    internal int GetDatabasePort(DatabaseServerKind server) =>
        server == DatabaseServerKind.MySql ? MySqlPort : DatabasePort;

    internal Settings WithDatabasePort(DatabaseServerKind server, int port) =>
        server == DatabaseServerKind.MySql ? this with { MySqlPort = port } : this with { DatabasePort = port };
}
